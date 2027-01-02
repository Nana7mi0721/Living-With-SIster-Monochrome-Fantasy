//! Page IDs, UVs, pixels and the content revision outlive the device. Device loss
//! invalidates only residency: every used region is queued once for lazy replay.

use std::collections::VecDeque;
use std::sync::{Arc, Weak};
use std::time::Instant;

use lwsmf_format::astc::{expected_payload_bytes, WolfAstcHeader, MAX_DIMENSION};
use wgpu::{AstcBlock, AstcChannel, TextureFormat};

use crate::UploadBudget;

pub const MAX_PAGE_DIM: u32 = 1024;
pub type AtlasRevision = u64;
type Region = [u32; 4];

#[derive(Debug, thiserror::Error, PartialEq, Eq)]
pub enum AtlasError {
    #[error("texture dimensions are zero or exceed the format or device limit")]
    InvalidSize,
    #[error("invalid texture payload or block geometry")]
    InvalidPayload,
    #[error("native ASTC is unavailable on this device")]
    UnsupportedAstc,
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct AtlasEntry {
    pub atlas_page: u32,
    pub rect: Region,
    pub src_uv: [f32; 4],
}

#[derive(Default)]
struct Shelf {
    right: u32,
    top: u32,
    bottom: u32,
}

impl Shelf {
    fn place(&mut self, width: u32, height: u32) -> Option<Region> {
        let (left, top) = if self.right + width <= MAX_PAGE_DIM {
            (self.right, self.top)
        } else {
            (0, self.bottom)
        };
        if top + height > MAX_PAGE_DIM {
            return None;
        }
        self.right = left + width;
        self.top = top;
        self.bottom = self.bottom.max(top + height);
        Some([left, top, width, height])
    }
}

struct Resident {
    texture: wgpu::Texture,
    binding: wgpu::BindGroup,
}

struct Page {
    format: TextureFormat,
    size: [u32; 2],
    pixels: Vec<u8>,
    shelf: Option<Shelf>,
    used: Region,
    dirty: Option<Region>,
    resident: Option<Resident>,
}

fn union(first: Region, second: Region) -> Region {
    let left = first[0].min(second[0]);
    let top = first[1].min(second[1]);
    [
        left,
        top,
        (first[0] + first[2]).max(second[0] + second[2]) - left,
        (first[1] + first[3]).max(second[1] + second[3]) - top,
    ]
}

fn extent(width: u32, height: u32) -> wgpu::Extent3d {
    wgpu::Extent3d {
        width,
        height,
        depth_or_array_layers: 1,
    }
}

impl Page {
    fn allocate(
        &self,
        device: &wgpu::Device,
        layout: &wgpu::BindGroupLayout,
        sampler: &wgpu::Sampler,
    ) -> Resident {
        let texture = device.create_texture(&wgpu::TextureDescriptor {
            label: Some("atlas page"),
            size: extent(self.size[0], self.size[1]),
            mip_level_count: 1,
            sample_count: 1,
            dimension: wgpu::TextureDimension::D2,
            format: self.format,
            usage: wgpu::TextureUsages::TEXTURE_BINDING | wgpu::TextureUsages::COPY_DST,
            view_formats: &[],
        });
        let view = texture.create_view(&Default::default());
        let binding = device.create_bind_group(&wgpu::BindGroupDescriptor {
            label: Some("atlas binding"),
            layout,
            entries: &[
                wgpu::BindGroupEntry {
                    binding: 0,
                    resource: wgpu::BindingResource::TextureView(&view),
                },
                wgpu::BindGroupEntry {
                    binding: 1,
                    resource: wgpu::BindingResource::Sampler(sampler),
                },
            ],
        });
        Resident { texture, binding }
    }

    fn upload(
        &mut self,
        device: &wgpu::Device,
        queue: &wgpu::Queue,
        layout: &wgpu::BindGroupLayout,
        sampler: &wgpu::Sampler,
    ) {
        let [left, top, width, height] = self.dirty.take().expect("queued pages are dirty");
        if self.resident.is_none() {
            self.resident = Some(self.allocate(device, layout, sampler));
        }
        let resident = self.resident.as_ref().unwrap();
        let (block_width, block_height) = self.format.block_dimensions();
        let bytes = self.format.block_copy_size(None).unwrap();
        let pitch = self.size[0] / block_width * bytes;
        let offset = top / block_height * pitch + left / block_width * bytes;
        queue.write_texture(
            wgpu::TexelCopyTextureInfo {
                origin: wgpu::Origin3d {
                    x: left,
                    y: top,
                    z: 0,
                },
                ..resident.texture.as_image_copy()
            },
            &self.pixels[offset as usize..],
            wgpu::TexelCopyBufferLayout {
                offset: 0,
                bytes_per_row: Some(pitch),
                rows_per_image: None,
            },
            extent(width, height),
        );
    }
}

pub struct PagedAtlas {
    max_texture_dim: u32,
    astc: bool,
    owner: Weak<wgpu::BindGroupLayout>,
    revision: AtlasRevision,
    pages: Vec<Page>,
    pending: VecDeque<usize>,
}

impl Default for PagedAtlas {
    fn default() -> Self {
        Self::new(wgpu::Features::empty())
    }
}

impl PagedAtlas {
    pub fn new(features: wgpu::Features) -> Self {
        Self::with_limits(features, 8192)
    }

    pub fn with_limits(features: wgpu::Features, max_texture_dim: u32) -> Self {
        Self {
            max_texture_dim,
            astc: features.contains(wgpu::Features::TEXTURE_COMPRESSION_ASTC),
            owner: Weak::new(),
            revision: 0,
            pages: Vec::new(),
            pending: VecDeque::new(),
        }
    }

    pub fn empty_like(&self) -> Self {
        Self {
            max_texture_dim: self.max_texture_dim,
            astc: self.astc,
            revision: self.revision,
            ..Self::default()
        }
    }

    pub fn supports_astc(&self) -> bool {
        self.astc
    }

    pub fn revision(&self) -> AtlasRevision {
        self.revision
    }

    pub fn page_count(&self) -> usize {
        self.pages.len()
    }

    pub fn allocated_bytes(&self) -> usize {
        self.pages.iter().map(|page| page.pixels.len()).sum()
    }

    pub fn page_format(&self, page: u32) -> Option<TextureFormat> {
        self.pages.get(page as usize).map(|page| page.format)
    }

    pub fn dirty_region(&self, page: u32) -> Option<Region> {
        self.pages.get(page as usize)?.dirty
    }

    pub fn pending_uploads(&self) -> usize {
        self.pending.len()
    }

    pub fn clear_preserving_revision(&mut self) {
        self.owner = Weak::new();
        self.pending.clear();
        for (index, page) in self.pages.iter_mut().enumerate() {
            page.resident = None;
            page.dirty = Some(page.used);
            self.pending.push_back(index);
        }
    }

    fn validate_size(&self, width: u32, height: u32) -> Result<(), AtlasError> {
        if width == 0 || height == 0 || width.max(height) > self.max_texture_dim {
            return Err(AtlasError::InvalidSize);
        }
        Ok(())
    }

    fn record(&mut self, index: usize, rect: Region, upload: Region) -> AtlasEntry {
        let page = &mut self.pages[index];
        self.revision += 1;
        page.used = union(page.used, upload);
        if page.dirty.is_none() {
            self.pending.push_back(index);
        }
        page.dirty = Some(page.dirty.map_or(upload, |dirty| union(dirty, upload)));
        let src_uv = std::array::from_fn(|axis| rect[axis] as f32 / page.size[axis % 2] as f32);
        AtlasEntry {
            atlas_page: index as u32,
            rect,
            src_uv,
        }
    }

    pub fn insert_rgba8(
        &mut self,
        width: u32,
        height: u32,
        pixels: &[u8],
    ) -> Result<AtlasEntry, AtlasError> {
        self.validate_size(width, height)?;
        let bytes = (width as usize)
            .checked_mul(height as usize)
            .and_then(|count| count.checked_mul(4));
        if bytes != Some(pixels.len()) {
            return Err(AtlasError::InvalidPayload);
        }
        if width.max(height) > MAX_PAGE_DIM || self.max_texture_dim < MAX_PAGE_DIM {
            return Ok(self.dedicated(
                TextureFormat::Rgba8Unorm,
                [width, height],
                [width, height],
                pixels,
            ));
        }
        let slot =
            self.pages.iter_mut().enumerate().find_map(|(index, page)| {
                Some((index, page.shelf.as_mut()?.place(width, height)?))
            });
        let (index, rect) = slot.unwrap_or_else(|| {
            let mut shelf = Shelf::default();
            let rect = shelf.place(width, height).unwrap();
            self.pages.push(Page {
                format: TextureFormat::Rgba8Unorm,
                size: [MAX_PAGE_DIM; 2],
                pixels: vec![0; (MAX_PAGE_DIM * MAX_PAGE_DIM * 4) as usize],
                shelf: Some(shelf),
                used: [0; 4],
                dirty: None,
                resident: None,
            });
            (self.pages.len() - 1, rect)
        });
        let output = &mut self.pages[index].pixels;
        for (row, data) in pixels.chunks_exact(width as usize * 4).enumerate() {
            let offset = ((rect[1] + row as u32) * MAX_PAGE_DIM + rect[0]) as usize * 4;
            output[offset..offset + data.len()].copy_from_slice(data);
        }
        Ok(self.record(index, rect, rect))
    }

    /// `blocks` excludes the container header. Padded edge texels are not part of the UV rectangle.
    pub fn insert_astc(
        &mut self,
        header: WolfAstcHeader,
        blocks: &[u8],
    ) -> Result<AtlasEntry, AtlasError> {
        let WolfAstcHeader {
            width,
            height,
            block_size,
            flags,
        } = header;
        self.validate_size(width, height)?;
        if width.max(height) > MAX_DIMENSION {
            return Err(AtlasError::InvalidSize);
        }
        let block = match block_size {
            4 => AstcBlock::B4x4,
            6 => AstcBlock::B6x6,
            _ => return Err(AtlasError::InvalidPayload),
        };
        let size = [width, height].map(|dim| dim.next_multiple_of(u32::from(block_size)));
        self.validate_size(size[0], size[1])?;
        if flags > 3 || blocks.len() != expected_payload_bytes(width, height, block_size) {
            return Err(AtlasError::InvalidPayload);
        }
        if !self.astc {
            return Err(AtlasError::UnsupportedAstc);
        }
        let channel = if header.srgb() {
            AstcChannel::UnormSrgb
        } else {
            AstcChannel::Unorm
        };
        Ok(self.dedicated(
            TextureFormat::Astc { block, channel },
            [width, height],
            size,
            blocks,
        ))
    }

    fn dedicated(
        &mut self,
        format: TextureFormat,
        [width, height]: [u32; 2],
        size: [u32; 2],
        data: &[u8],
    ) -> AtlasEntry {
        let used = [0, 0, size[0], size[1]];
        self.pages.push(Page {
            format,
            size,
            pixels: data.to_vec(),
            shelf: None,
            used,
            dirty: None,
            resident: None,
        });
        self.record(self.pages.len() - 1, [0, 0, width, height], used)
    }

    pub(crate) fn binding(&self, index: u32) -> Option<&wgpu::BindGroup> {
        let page = self.pages.get(index as usize)?;
        page.resident.as_ref().map(|resident| &resident.binding)
    }

    pub(crate) fn upload_pending(
        &mut self,
        device: &wgpu::Device,
        queue: &wgpu::Queue,
        layout: &Arc<wgpu::BindGroupLayout>,
        sampler: &wgpu::Sampler,
        budget: UploadBudget,
    ) -> Result<usize, AtlasError> {
        let start = Instant::now();
        let owner = Arc::downgrade(layout);
        if !self.owner.ptr_eq(&owner) {
            let limit = device.limits().max_texture_dimension_2d;
            if self
                .pages
                .iter()
                .any(|page| page.size[0].max(page.size[1]) > limit)
            {
                return Err(AtlasError::InvalidSize);
            }
            let astc = device
                .features()
                .contains(wgpu::Features::TEXTURE_COMPRESSION_ASTC);
            if !astc && self.astc && self.pages.iter().any(|page| page.format.is_compressed()) {
                return Err(AtlasError::UnsupportedAstc);
            }
            if self.pages.iter().any(|page| page.resident.is_some()) {
                self.clear_preserving_revision();
            }
            self.astc = astc;
            self.max_texture_dim = self.max_texture_dim.min(limit);
            self.owner = owner;
        }
        let mut uploaded = 0;
        while budget.permits(start.elapsed(), self.pending.len(), uploaded) {
            let index = self.pending.pop_front().unwrap();
            self.pages[index].upload(device, queue, layout, sampler);
            uploaded += 1;
        }
        Ok(uploaded)
    }
}

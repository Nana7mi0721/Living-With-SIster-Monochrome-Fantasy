//! The base and native-DPI passes share one single-sample color target. Painter's
//! order replaces depth, and the overlay loads the base rather than clearing it.
//! Only the GPU state depends on the device; neither the surface nor CPU caches do.

use std::future::poll_fn;
use std::ops::Range;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{mpsc, Arc};
use std::task::Poll;
use std::time::Duration;

use crate::shaders::{Instance, Pipelines};
use crate::text_gpu::TextGpu;
use crate::{Batch, BlendMode, DrawList, PagedAtlas, RichTextCache, UploadBudget};

const CAPTURE_FORMAT: wgpu::TextureFormat = wgpu::TextureFormat::Rgba8Unorm;
type Result<T> = std::result::Result<T, RenderError>;

#[derive(Debug, thiserror::Error)]
pub enum RenderError {
    #[error("no compatible GPU adapter")]
    NoAdapter,
    #[error("device request failed: {0}")]
    Device(#[from] wgpu::RequestDeviceError),
    #[error("device lost during rendering")]
    DeviceLost,
    #[error("unsupported surface")]
    UnsupportedSurface,
    #[error("surface unavailable: {0}")]
    Surface(#[from] wgpu::SurfaceError),
    #[error("frame exceeds device limits or has zero extent")]
    InvalidSize,
    #[error("unknown atlas page {0}")]
    MissingPage(u32),
    #[error(transparent)]
    Atlas(#[from] crate::AtlasError),
    #[error("frame deferred until remaining atlas uploads complete")]
    UploadsPending,
    #[error("readback failed: {0}")]
    Readback(#[from] wgpu::BufferAsyncError),
    #[error("text preparation failed: {0}")]
    PrepareText(#[from] glyphon::PrepareError),
    #[error("text rendering failed: {0}")]
    RenderText(#[from] glyphon::RenderError),
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum PreferredBackend {
    #[default]
    Auto,
    Gl,
    Vulkan,
    Dx12,
    Metal,
}

impl PreferredBackend {
    pub fn instance(self) -> wgpu::Instance {
        let backends = match self {
            Self::Auto => wgpu::Backends::all(),
            Self::Gl => wgpu::Backends::GL,
            Self::Vulkan => wgpu::Backends::VULKAN,
            Self::Dx12 => wgpu::Backends::DX12,
            Self::Metal => wgpu::Backends::METAL,
        };
        wgpu::Instance::new(&wgpu::InstanceDescriptor {
            backends,
            ..Default::default()
        })
    }
}

pub struct RenderSurface<'window> {
    surface: wgpu::Surface<'window>,
    config: wgpu::SurfaceConfiguration,
    generation: Arc<AtomicBool>,
}

impl RenderSurface<'_> {
    pub fn resize(&mut self, renderer: &Renderer, width: u32, height: u32) -> Result<()> {
        renderer.gpu.validate_size([width, height])?;
        self.config.width = width;
        self.config.height = height;
        self.configure(&renderer.gpu);
        Ok(())
    }

    fn configure(&mut self, gpu: &Gpu) {
        self.surface.configure(&gpu.device, &self.config);
        self.generation = gpu.lost.clone();
    }

    fn acquire(&mut self, gpu: &Gpu) -> Result<wgpu::SurfaceTexture> {
        if !Arc::ptr_eq(&self.generation, &gpu.lost) {
            self.configure(gpu);
        }
        match self.surface.get_current_texture() {
            Err(wgpu::SurfaceError::Lost | wgpu::SurfaceError::Outdated) => {
                self.configure(gpu);
                Ok(self.surface.get_current_texture()?)
            }
            result => Ok(result?),
        }
    }
}

struct Target {
    format: wgpu::TextureFormat,
    pipelines: Pipelines,
    text: TextGpu,
}

impl Target {
    fn new(
        device: &wgpu::Device,
        queue: &wgpu::Queue,
        layout: &wgpu::BindGroupLayout,
        format: wgpu::TextureFormat,
    ) -> Self {
        Self {
            format,
            pipelines: Pipelines::new(device, layout, format),
            text: TextGpu::new(device, queue, format),
        }
    }
}

struct Gpu {
    device: wgpu::Device,
    queue: wgpu::Queue,
    lost: Arc<AtomicBool>,
    layout: Arc<wgpu::BindGroupLayout>,
    sampler: wgpu::Sampler,
    vertex: Option<wgpu::Buffer>,
    target: Target,
}

impl Gpu {
    fn new(adapter: &wgpu::Adapter, format: wgpu::TextureFormat) -> Result<Self> {
        let features = adapter.features() & wgpu::Features::TEXTURE_COMPRESSION_ASTC;
        let descriptor = wgpu::DeviceDescriptor {
            required_features: features,
            required_limits: wgpu::Limits::downlevel_defaults().using_resolution(adapter.limits()),
            ..Default::default()
        };
        let (device, queue) = pollster::block_on(adapter.request_device(&descriptor, None))?;
        let lost = Arc::new(AtomicBool::new(false));
        let signal = lost.clone();
        device.set_device_lost_callback(move |_, _| signal.store(true, Ordering::Release));
        let layout = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
            label: Some("atlas page"),
            entries: &[
                wgpu::BindGroupLayoutEntry {
                    binding: 0,
                    visibility: wgpu::ShaderStages::FRAGMENT,
                    ty: wgpu::BindingType::Texture {
                        sample_type: wgpu::TextureSampleType::Float { filterable: true },
                        view_dimension: wgpu::TextureViewDimension::D2,
                        multisampled: false,
                    },
                    count: None,
                },
                wgpu::BindGroupLayoutEntry {
                    binding: 1,
                    visibility: wgpu::ShaderStages::FRAGMENT,
                    ty: wgpu::BindingType::Sampler(wgpu::SamplerBindingType::Filtering),
                    count: None,
                },
            ],
        });
        let sampler = device.create_sampler(&wgpu::SamplerDescriptor::default());
        let target = Target::new(&device, &queue, &layout, format);
        Ok(Self {
            device,
            queue,
            lost,
            layout: Arc::new(layout),
            sampler,
            vertex: None,
            target,
        })
    }

    fn validate_size(&self, size: [u32; 2]) -> Result<()> {
        let limit = self.device.limits().max_texture_dimension_2d;
        if size.iter().all(|dim| (1..=limit).contains(dim)) {
            Ok(())
        } else {
            Err(RenderError::InvalidSize)
        }
    }

    fn write_instances(&mut self, instances: &[Instance]) -> Result<()> {
        if instances.is_empty() {
            return Ok(());
        }
        let bytes = bytemuck::cast_slice(instances);
        let size = bytes.len() as u64;
        let limit = self.device.limits().max_buffer_size;
        if size > limit {
            return Err(RenderError::InvalidSize);
        }
        if self
            .vertex
            .as_ref()
            .is_none_or(|buffer| buffer.size() < size)
        {
            self.vertex = Some(self.device.create_buffer(&wgpu::BufferDescriptor {
                label: Some("2D instances"),
                size: size.next_power_of_two().min(limit),
                usage: wgpu::BufferUsages::VERTEX | wgpu::BufferUsages::COPY_DST,
                mapped_at_creation: false,
            }));
        }
        self.queue
            .write_buffer(self.vertex.as_ref().unwrap(), 0, bytes);
        Ok(())
    }
}

enum Primitive {
    Quads(BlendMode, u32, Range<u32>),
    Rect(u32),
    Text(usize),
}

struct Draw {
    clip: [u32; 4],
    primitive: Primitive,
}

fn clip_rect(scissor: Option<[u32; 4]>, scale: f32, [width, height]: [u32; 2]) -> Option<[u32; 4]> {
    let Some([left, top, span, rows]) = scissor else {
        return Some([0, 0, width, height]);
    };
    if span == 0 || rows == 0 {
        return None;
    }
    let right = ((left.saturating_add(span) as f32 * scale).ceil() as u32).min(width);
    let bottom = ((top.saturating_add(rows) as f32 * scale).ceil() as u32).min(height);
    let left = (left as f32 * scale) as u32;
    let top = (top as f32 * scale) as u32;
    (right > left && bottom > top).then(|| [left, top, right - left, bottom - top])
}

pub struct Renderer {
    instance: wgpu::Instance,
    adapter: wgpu::Adapter,
    gpu: Gpu,
    atlas: PagedAtlas,
    text_cache: RichTextCache,
    base_scale: f32,
    pub upload_budget: UploadBudget,
}

impl Renderer {
    pub fn new(backend: PreferredBackend) -> Result<Self> {
        Self::from_instance(backend.instance(), None)
    }

    pub fn from_instance(
        instance: wgpu::Instance,
        surface: Option<&wgpu::Surface<'_>>,
    ) -> Result<Self> {
        let adapter = pollster::block_on(instance.request_adapter(&wgpu::RequestAdapterOptions {
            compatible_surface: surface,
            ..Default::default()
        }))
        .ok_or(RenderError::NoAdapter)?;
        let gpu = Gpu::new(&adapter, CAPTURE_FORMAT)?;
        let atlas = PagedAtlas::with_limits(
            gpu.device.features(),
            gpu.device.limits().max_texture_dimension_2d,
        );
        Ok(Self {
            instance,
            adapter,
            gpu,
            atlas,
            text_cache: RichTextCache::new(256),
            base_scale: 1.0,
            upload_budget: UploadBudget::default(),
        })
    }

    pub fn instance(&self) -> &wgpu::Instance {
        &self.instance
    }

    pub fn adapter(&self) -> &wgpu::Adapter {
        &self.adapter
    }

    pub fn atlas(&self) -> &PagedAtlas {
        &self.atlas
    }

    pub fn atlas_mut(&mut self) -> &mut PagedAtlas {
        &mut self.atlas
    }

    pub fn text_cache(&self) -> &RichTextCache {
        &self.text_cache
    }

    pub fn text_cache_mut(&mut self) -> &mut RichTextCache {
        &mut self.text_cache
    }

    /// Physical pixels per game pixel. Overlay coordinates always remain physical.
    pub fn set_base_scale(&mut self, scale: f32) {
        if scale.is_finite() && scale > 0.0 {
            self.base_scale = scale;
        }
    }

    pub fn attach_surface<'window>(
        &self,
        surface: wgpu::Surface<'window>,
        width: u32,
        height: u32,
    ) -> Result<RenderSurface<'window>> {
        self.gpu.validate_size([width, height])?;
        let mut config = surface
            .get_default_config(&self.adapter, width, height)
            .ok_or(RenderError::UnsupportedSurface)?;
        let unorm = config.format.remove_srgb_suffix();
        if surface
            .get_capabilities(&self.adapter)
            .formats
            .contains(&unorm)
        {
            config.format = unorm;
        }
        surface.configure(&self.gpu.device, &config);
        Ok(RenderSurface {
            surface,
            config,
            generation: self.gpu.lost.clone(),
        })
    }

    pub fn recreate_device(&mut self) -> Result<()> {
        let replacement = Gpu::new(&self.adapter, self.gpu.target.format)?;
        self.atlas.clear_preserving_revision();
        self.gpu = replacement;
        Ok(())
    }

    pub fn handle_device_lost(&mut self) -> Result<()> {
        self.recreate_device()
    }

    pub fn upload_pending(&mut self, budget: UploadBudget) -> Result<usize> {
        if self.gpu.lost.load(Ordering::Acquire) {
            self.handle_device_lost()?;
        }
        let gpu = &self.gpu;
        Ok(self
            .atlas
            .upload_pending(&gpu.device, &gpu.queue, &gpu.layout, &gpu.sampler, budget)?)
    }

    fn prepare(
        &mut self,
        list: &DrawList,
        size: [u32; 2],
        format: wgpu::TextureFormat,
    ) -> Result<[Vec<Draw>; 2]> {
        let gpu = &mut self.gpu;
        if gpu.target.format != format {
            gpu.target = Target::new(&gpu.device, &gpu.queue, &gpu.layout, format);
        }
        gpu.target.text.begin(&gpu.queue, size);
        let mut passes = [Vec::new(), Vec::new()];
        let mut instances = Vec::new();
        for batch in list.batches() {
            let (overlay, scissor) = match &batch {
                Batch::Quads(group) => (group[0].overlay, group[0].scissor),
                Batch::Rect(rect) => (rect.overlay, rect.scissor),
                Batch::Text(text) => (text.overlay, text.scissor),
            };
            let scale = if overlay { 1.0 } else { self.base_scale };
            let Some(clip) = clip_rect(scissor, scale, size) else {
                continue;
            };
            let to_clip = [2.0 * scale / size[0] as f32, -2.0 * scale / size[1] as f32];
            let start = instances.len() as u32;
            let primitive = match batch {
                Batch::Quads(group) => {
                    let page = group[0].atlas_page;
                    if self.atlas.dirty_region(page).is_some() {
                        gpu.queue.submit([]);
                        return Err(RenderError::UploadsPending);
                    }
                    if self.atlas.binding(page).is_none() {
                        return Err(RenderError::MissingPage(page));
                    }
                    instances.extend(group.iter().map(|quad| Instance::quad(quad, to_clip)));
                    Primitive::Quads(group[0].blend, page, start..instances.len() as u32)
                }
                Batch::Rect(rect) => {
                    instances.push(Instance::rect(rect, to_clip));
                    Primitive::Rect(start)
                }
                Batch::Text(text) => Primitive::Text(gpu.target.text.prepare(
                    &gpu.device,
                    &gpu.queue,
                    &mut self.text_cache,
                    text,
                    scale,
                    clip,
                )?),
            };
            passes[overlay as usize].push(Draw { clip, primitive });
        }
        gpu.write_instances(&instances)?;
        Ok(passes)
    }

    fn encode(
        &self,
        view: &wgpu::TextureView,
        passes: [Vec<Draw>; 2],
    ) -> Result<wgpu::CommandEncoder> {
        let gpu = &self.gpu;
        let mut encoder = gpu.device.create_command_encoder(&Default::default());
        for (index, draws) in passes.into_iter().enumerate() {
            if index == 1 && draws.is_empty() {
                continue;
            }
            let load = if index == 0 {
                wgpu::LoadOp::Clear(wgpu::Color::TRANSPARENT)
            } else {
                wgpu::LoadOp::Load
            };
            let mut pass = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
                label: Some(if index == 0 { "game" } else { "native overlay" }),
                color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                    view,
                    resolve_target: None,
                    ops: wgpu::Operations {
                        load,
                        store: wgpu::StoreOp::Store,
                    },
                })],
                ..Default::default()
            });
            for draw in draws {
                let [left, top, width, height] = draw.clip;
                pass.set_scissor_rect(left, top, width, height);
                match draw.primitive {
                    Primitive::Quads(blend, page, range) => {
                        pass.set_pipeline(&gpu.target.pipelines.quads[blend as usize]);
                        pass.set_bind_group(0, self.atlas.binding(page).unwrap(), &[]);
                        pass.set_vertex_buffer(0, gpu.vertex.as_ref().unwrap().slice(..));
                        pass.draw(0..4, range);
                    }
                    Primitive::Rect(start) => {
                        pass.set_pipeline(&gpu.target.pipelines.rect);
                        pass.set_vertex_buffer(0, gpu.vertex.as_ref().unwrap().slice(..));
                        pass.draw(0..4, start..start + 1);
                    }
                    Primitive::Text(index) => gpu.target.text.render(index, &mut pass)?,
                }
            }
        }
        Ok(encoder)
    }

    /// A deferred frame leaves the last presented image intact, never partially resident.
    pub fn render_surface(
        &mut self,
        surface: &mut RenderSurface<'_>,
        list: &DrawList,
    ) -> Result<()> {
        self.upload_pending(self.upload_budget)?;
        let size = [surface.config.width, surface.config.height];
        let passes = self.prepare(list, size, surface.config.format)?;
        let frame = surface.acquire(&self.gpu)?;
        let view = frame.texture.create_view(&Default::default());
        let encoder = self.encode(&view, passes)?;
        self.gpu.queue.submit([encoder.finish()]);
        frame.present();
        Ok(())
    }

    /// Capture is a synchronization point: drain pending pages before reading straight RGBA.
    pub fn render_offscreen_rgba8(
        &mut self,
        width: u32,
        height: u32,
        list: &DrawList,
    ) -> Result<image::RgbaImage> {
        self.gpu.validate_size([width, height])?;
        let pitch = (width * 4).next_multiple_of(wgpu::COPY_BYTES_PER_ROW_ALIGNMENT);
        let bytes = u64::from(pitch) * u64::from(height);
        if bytes > self.gpu.device.limits().max_buffer_size {
            return Err(RenderError::InvalidSize);
        }
        self.upload_pending(UploadBudget {
            limit: Duration::MAX,
        })?;
        let passes = self.prepare(list, [width, height], CAPTURE_FORMAT)?;
        let gpu = &self.gpu;
        let size = wgpu::Extent3d {
            width,
            height,
            depth_or_array_layers: 1,
        };
        let texture = gpu.device.create_texture(&wgpu::TextureDescriptor {
            label: Some("offscreen"),
            size,
            mip_level_count: 1,
            sample_count: 1,
            dimension: wgpu::TextureDimension::D2,
            format: CAPTURE_FORMAT,
            usage: wgpu::TextureUsages::RENDER_ATTACHMENT | wgpu::TextureUsages::COPY_SRC,
            view_formats: &[],
        });
        let staging = gpu.device.create_buffer(&wgpu::BufferDescriptor {
            label: Some("readback"),
            size: bytes,
            usage: wgpu::BufferUsages::MAP_READ | wgpu::BufferUsages::COPY_DST,
            mapped_at_creation: false,
        });
        let view = texture.create_view(&Default::default());
        let mut encoder = self.encode(&view, passes)?;
        encoder.copy_texture_to_buffer(
            texture.as_image_copy(),
            wgpu::TexelCopyBufferInfo {
                buffer: &staging,
                layout: wgpu::TexelCopyBufferLayout {
                    offset: 0,
                    bytes_per_row: Some(pitch),
                    rows_per_image: None,
                },
            },
            size,
        );
        gpu.queue.submit([encoder.finish()]);
        let slice = staging.slice(..);
        map_for_read(&gpu.device, &slice)?;
        let mut image = image::RgbaImage::new(width, height);
        {
            let mapped = slice.get_mapped_range();
            for (row, source) in image
                .chunks_exact_mut(width as usize * 4)
                .zip(mapped.chunks_exact(pitch as usize))
            {
                row.copy_from_slice(&source[..row.len()]);
            }
        }
        staging.unmap();
        for pixel in image.pixels_mut() {
            let alpha = u32::from(pixel[3]);
            if (1..255).contains(&alpha) {
                for channel in &mut pixel.0[..3] {
                    *channel = ((u32::from(*channel) * 255 + alpha / 2) / alpha).min(255) as u8;
                }
            }
        }
        Ok(image)
    }
}

fn map_for_read(device: &wgpu::Device, slice: &wgpu::BufferSlice<'_>) -> Result<()> {
    let (sender, receiver) = mpsc::channel();
    let mut request = Some(sender);
    pollster::block_on(poll_fn(|context| {
        if let Some(sender) = request.take() {
            let waker = context.waker().clone();
            slice.map_async(wgpu::MapMode::Read, move |result| {
                let _ = sender.send(result);
                waker.wake();
            });
            device.poll(wgpu::Maintain::Wait);
        }
        match receiver.try_recv() {
            Ok(result) => Poll::Ready(result.map_err(RenderError::Readback)),
            Err(mpsc::TryRecvError::Disconnected) => Poll::Ready(Err(RenderError::DeviceLost)),
            Err(mpsc::TryRecvError::Empty) => Poll::Pending,
        }
    }))
}

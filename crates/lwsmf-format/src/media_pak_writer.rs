//! WOLFMPK1 CRCs cover plaintext bodies, not alignment gaps. Bodies and the EOF
//! index use absolute XOR offsets, while the header and padding stay plaintext.

use crate::common::{crc32, folded, valid_relative_path};
use crate::delta;
use crate::media_pak::{
    check_dimensions, xor_bytes, ALIGNMENT, HEADER_SIZE, INDEX_FIXED, MAGIC, MAX_ENTRY_BYTES,
    MAX_INDEX_BYTES,
};
use crate::{Error, Result};
use image::{codecs::png::PngEncoder, ExtendedColorType, ImageEncoder, Rgba, RgbaImage};
use std::collections::btree_map::{BTreeMap, Entry};

fn path_length(path: &str) -> Result<u16> {
    let length = u16::try_from(path.len()).map_err(|_| Error::Limit("UTF-8 path length"))?;
    if !valid_relative_path(path) || path.trim() != path {
        return Err(Error::Invalid("pack relative path"));
    }
    Ok(length)
}

/// Emit entries in folded lookup order while preserving their original spelling.
#[derive(Default)]
pub struct MediaPakWriter {
    entries: BTreeMap<String, (String, Vec<u8>)>,
    data_size: u64,
    index_size: u64,
}

impl MediaPakWriter {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn add_entry(&mut self, path: &str, bytes: &[u8]) -> Result<()> {
        let length = path_length(path)?;
        let size = bytes.len() as u64;
        if size > MAX_ENTRY_BYTES {
            return Err(Error::Limit("pack entry size"));
        }
        let index_size = self.index_size + INDEX_FIXED + u64::from(length);
        if index_size > MAX_INDEX_BYTES {
            return Err(Error::Limit("pack index size"));
        }
        let Entry::Vacant(slot) = self.entries.entry(folded(path)) else {
            return Err(Error::Invalid("duplicate pack entry"));
        };
        slot.insert((path.to_owned(), bytes.to_vec()));
        self.index_size = index_size;
        self.data_size += size.next_multiple_of(ALIGNMENT);
        Ok(())
    }

    pub fn finish(self) -> Result<Vec<u8>> {
        let index_offset = HEADER_SIZE as u64 + self.data_size;
        let size = usize::try_from(index_offset + self.index_size)
            .map_err(|_| Error::Limit("pack size"))?;
        let mut pack = Vec::new();
        pack.try_reserve_exact(size)
            .map_err(|_| Error::Limit("pack size"))?;
        pack.extend_from_slice(MAGIC);
        pack.extend_from_slice(&1u16.to_le_bytes());
        pack.extend_from_slice(&0u16.to_le_bytes());
        pack.extend_from_slice(&(self.entries.len() as u32).to_le_bytes());
        pack.extend_from_slice(&index_offset.to_le_bytes());
        pack.extend_from_slice(&self.index_size.to_le_bytes());
        pack.resize(index_offset as usize, 0);

        let mut offset = HEADER_SIZE;
        for (path, bytes) in self.entries.into_values() {
            let body = &mut pack[offset..offset + bytes.len()];
            body.copy_from_slice(&bytes);
            xor_bytes(body, offset as u64);

            pack.extend_from_slice(&(path.len() as u16).to_le_bytes());
            pack.extend_from_slice(&(offset as u64).to_le_bytes());
            pack.extend_from_slice(&(bytes.len() as u64).to_le_bytes());
            pack.extend_from_slice(&crc32(&bytes).to_le_bytes());
            pack.extend_from_slice(path.as_bytes());
            offset += bytes.len().next_multiple_of(ALIGNMENT as usize);
        }
        xor_bytes(&mut pack[index_offset as usize..], index_offset);
        Ok(pack)
    }
}

/// Encode the specified target rectangle over the base. Pixels outside it retain
/// the base image. The CRC binds to the encoded base entry, including prior deltas.
pub fn encode_delta_rect(
    mode: u8,
    base_path: &str,
    base_raw_bytes: &[u8],
    base_img: &RgbaImage,
    target_img: &RgbaImage,
    origin: (u32, u32),
    patch: (u32, u32),
) -> Result<Vec<u8>> {
    if !(1..=3).contains(&mode) {
        return Err(Error::Invalid("WOLFDLT2 mode"));
    }
    let path_len = path_length(base_path)?;
    let (width, height) = target_img.dimensions();
    check_dimensions((width, height))?;
    if base_img.dimensions() != (width, height) {
        return Err(Error::Dimensions { width, height });
    }
    if patch.0 == 0
        || patch.1 == 0
        || patch.0 > width
        || patch.1 > height
        || origin.0 > width - patch.0
        || origin.1 > height - patch.1
    {
        return Err(Error::Invalid("WOLFDLT2 rectangle"));
    }

    let mut pixels = RgbaImage::new(patch.0, patch.1);
    for (column, row, pixel) in pixels.enumerate_pixels_mut() {
        let position = (origin.0 + column, origin.1 + row);
        let base = base_img[position];
        let target = target_img[position];
        *pixel = match mode {
            2 if base == target => Rgba([0; 4]),
            2 if target[3] == 0 => return Err(Error::Invalid("transparent masked change")),
            3 => Rgba(std::array::from_fn(|channel| {
                let diff = target[channel].wrapping_sub(base[channel]) as i8;
                ((diff << 1) ^ (diff >> 7)) as u8
            })),
            _ => target,
        };
    }

    let mut payload = Vec::with_capacity(delta::HEADER_SIZE + base_path.len());
    payload.extend_from_slice(delta::MAGIC);
    payload.extend_from_slice(&[mode, 0]);
    payload.extend_from_slice(&path_len.to_le_bytes());
    for value in [width, height, origin.0, origin.1, patch.0, patch.1] {
        payload.extend_from_slice(&(value as u16).to_le_bytes());
    }
    payload.extend_from_slice(&crc32(base_raw_bytes).to_le_bytes());
    payload.extend_from_slice(base_path.as_bytes());
    PngEncoder::new(&mut payload)
        .write_image(pixels.as_raw(), patch.0, patch.1, ExtendedColorType::Rgba8)
        .map_err(|_| Error::Invalid("delta PNG encoding"))?;
    Ok(payload)
}

//! Deltas reference encoded base bytes by CRC. Their inline patch must be a single image.

use crate::common::{valid_relative_path, Reader};
use crate::{Error, Result};
use image::RgbaImage;

pub const MAGIC: &[u8; 8] = b"WOLFDLT2";
pub const HEADER_SIZE: usize = 28;
pub const MAX_DELTA_DEPTH: usize = 3;

#[derive(Debug, Clone)]
pub struct WolfDeltaHeader<'a> {
    pub mode: u8,
    pub flags: u8,
    pub base_path: &'a str,
    pub canvas: (u32, u32),
    pub origin: (u32, u32),
    pub patch: (u32, u32),
    pub base_crc32: u32,
    pub patch_offset: usize,
}

impl<'a> WolfDeltaHeader<'a> {
    pub fn parse(payload: &'a [u8]) -> Result<Self> {
        let mut reader = Reader(payload);
        if reader.take(8)? != MAGIC {
            return Err(Error::Invalid("WOLFDLT2 magic"));
        }
        let mode = reader.byte()?;
        let flags = reader.byte()?;
        if !(1..=3).contains(&mode) || flags != 0 {
            return Err(Error::Invalid("WOLFDLT2 mode or flags"));
        }
        let length = reader.u16()? as usize;
        let mut pair = || -> Result<_> { Ok((u32::from(reader.u16()?), u32::from(reader.u16()?))) };
        let canvas = pair()?;
        let origin = pair()?;
        let patch = pair()?;
        let base_crc32 = reader.u32()?;
        let base_path = reader.text(length)?;
        if !valid_relative_path(base_path)
            || patch.0 == 0
            || patch.1 == 0
            || origin.0 + patch.0 > canvas.0
            || origin.1 + patch.1 > canvas.1
            || reader.0.is_empty()
            || reader.0.starts_with(MAGIC)
        {
            return Err(Error::Invalid("WOLFDLT2 path, rectangle or patch"));
        }
        Ok(Self {
            mode,
            flags,
            base_path,
            canvas,
            origin,
            patch,
            base_crc32,
            patch_offset: HEADER_SIZE + length,
        })
    }

    pub fn apply(&self, canvas: &mut RgbaImage, patch: &RgbaImage) -> Result<()> {
        if self.canvas != canvas.dimensions()
            || self.patch != patch.dimensions()
            || self.origin.0 > self.canvas.0
            || self.patch.0 > self.canvas.0 - self.origin.0
            || self.origin.1 > self.canvas.1
            || self.patch.1 > self.canvas.1 - self.origin.1
            || !(1..=3).contains(&self.mode)
        {
            return Err(Error::Invalid("delta dimensions or mode"));
        }
        for (column, row, source) in patch.enumerate_pixels() {
            let dest = canvas.get_pixel_mut(self.origin.0 + column, self.origin.1 + row);
            match self.mode {
                2 if source[3] == 0 => continue,
                3 => {
                    for (channel, &encoded) in dest.0.iter_mut().zip(&source.0) {
                        let diff = (encoded >> 1) ^ (encoded & 1).wrapping_neg();
                        *channel = channel.wrapping_add(diff);
                    }
                }
                _ => *dest = *source,
            }
        }
        Ok(())
    }
}

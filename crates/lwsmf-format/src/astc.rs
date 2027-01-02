//! Each rounded-up ASTC block consumes exactly 16 bytes, including edge blocks.

use crate::{common::Reader, Error, Result};

pub const MAGIC: &[u8; 8] = b"WOLFASTC";
pub const HEADER_SIZE: usize = 20;
pub const MAX_DIMENSION: u32 = 8192;

pub fn expected_payload_bytes(width: u32, height: u32, block_size: u8) -> usize {
    if !matches!(block_size, 4 | 6)
        || !(1..=MAX_DIMENSION).contains(&width)
        || !(1..=MAX_DIMENSION).contains(&height)
    {
        return 0;
    }
    let block = u32::from(block_size);
    (width.div_ceil(block) * height.div_ceil(block) * 16) as usize
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct WolfAstcHeader {
    pub width: u32,
    pub height: u32,
    pub block_size: u8,
    pub flags: u8,
}

impl WolfAstcHeader {
    pub fn parse(payload: &[u8]) -> Result<Self> {
        let mut reader = Reader(payload);
        if reader.take(8)? != MAGIC || reader.byte()? != 1 {
            return Err(Error::Invalid("WOLFASTC header"));
        }
        let block_size = reader.byte()?;
        let flags = reader.byte()?;
        if flags > 3 || reader.byte()? != 0 {
            return Err(Error::Invalid("WOLFASTC flags"));
        }
        let width = reader.u32()?;
        let height = reader.u32()?;
        let expected = expected_payload_bytes(width, height, block_size);
        if expected == 0 || reader.0.len() != expected {
            return Err(Error::Invalid("WOLFASTC geometry or size"));
        }
        Ok(Self {
            width,
            height,
            block_size,
            flags,
        })
    }

    pub fn has_alpha(self) -> bool {
        self.flags & 1 != 0
    }
    pub fn srgb(self) -> bool {
        self.flags & 2 != 0
    }
}

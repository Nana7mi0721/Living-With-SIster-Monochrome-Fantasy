use crate::{Error, Result};

pub const MAX_DIMENSION: i32 = 4096;

#[derive(Debug, Clone)]
pub struct Terrain {
    width: i32,
    height: i32,
    blocked: Vec<u8>,
}

impl Terrain {
    pub fn new(width: i32, height: i32) -> Result<Self> {
        if !(0..=MAX_DIMENSION).contains(&width) || !(0..=MAX_DIMENSION).contains(&height) {
            return Err(Error::Invalid("terrain dimensions"));
        }
        Ok(Self {
            width,
            height,
            blocked: vec![0; (width * height) as usize],
        })
    }
    pub fn from_layers(
        width: i32,
        height: i32,
        layers: &[Vec<u32>],
        passability: &[u32],
    ) -> Result<Self> {
        let mut terrain = Self::new(width, height)?;
        for layer in layers {
            if layer.len() < terrain.blocked.len() {
                continue;
            }
            for (mask, &raw) in terrain.blocked.iter_mut().zip(layer) {
                if raw == u32::MAX {
                    continue;
                }
                let chip = if raw >= 100_000 { raw / 100_000 } else { raw };
                if let Some(&word) = passability.get(chip as usize) {
                    *mask |= Self::mask_for(word);
                }
            }
        }
        Ok(terrain)
    }
    pub fn mask_for(word: u32) -> u8 {
        if word & 4 == 0 {
            return ((word >> 4) & 15) as u8;
        }
        [0x30, 0xa0, 0x50, 0xc0]
            .into_iter()
            .enumerate()
            .fold(0, |mask, (step, corners)| {
                mask | (u8::from(word & corners == 0) << step)
            })
    }
    fn index(&self, x: i32, y: i32) -> Option<usize> {
        ((0..self.width).contains(&x) && (0..self.height).contains(&y))
            .then(|| (y * self.width + x) as usize)
    }
    pub fn set_tile_blocked(&mut self, x: i32, y: i32, bits: u8) {
        if let Some(index) = self.index(x, y) {
            self.blocked[index] = bits & 15;
        }
    }
    pub fn blocked_mask(&self, x: i32, y: i32) -> u8 {
        self.index(x, y).map_or(15, |index| self.blocked[index])
    }
    pub fn is_solid_cell(&self, x: i32, y: i32) -> bool {
        self.blocked_mask(x, y) == 15
    }
    pub fn is_blocked(&self, x: i32, y: i32, step: i32) -> bool {
        (0..4).contains(&step)
            && self
                .index(x, y)
                .is_some_and(|index| self.blocked[index] & (1 << step) != 0)
    }
}

use crate::{
    terrain::{Terrain, MAX_DIMENSION},
    Error, Result,
};
use lwsmf_format::{json_artifact, lwsbin::ParsedMap};
use serde::Deserialize;
use std::path::Path;

#[derive(Deserialize)]
struct Document {
    tilesets: Vec<Set>,
    maps: Vec<Entry>,
}
#[derive(Deserialize)]
struct Set {
    index: i32,
    passability: String,
    #[serde(default)]
    autotiles: Vec<String>,
}
#[derive(Deserialize)]
struct Entry {
    id: i32,
    width: i32,
    height: i32,
    tileset_id: i32,
    #[serde(default)]
    layers: Vec<String>,
}

#[derive(Default)]
pub struct MapTileData {
    sets: Vec<(i32, Vec<u32>)>,
    maps: Vec<Tiles>,
}
struct Tiles {
    id: i32,
    width: i32,
    height: i32,
    tileset: i32,
    layers: Vec<Vec<u32>>,
}

fn words(encoded: &str, limit: usize) -> Result<Vec<u32>> {
    let invalid = Error::Invalid("tile encoding");
    let bytes = encoded.as_bytes();
    if !bytes.len().is_multiple_of(4) || bytes.len() > (limit * 4).div_ceil(3) * 4 {
        return Err(invalid);
    }
    let mut words = Vec::new();
    let mut buffer = 0u64;
    let mut bits = 0;
    let mut padding = 0;
    for &byte in bytes {
        let digit = match byte {
            b'A'..=b'Z' => byte - b'A',
            b'a'..=b'z' => byte - b'a' + 26,
            b'0'..=b'9' => byte - b'0' + 52,
            b'+' => 62,
            b'/' => 63,
            b'=' if padding < 2 => {
                padding += 1;
                continue;
            }
            _ => return Err(invalid),
        };
        if padding > 0 {
            return Err(invalid);
        }
        buffer = (buffer << 6) | u64::from(digit);
        bits += 6;
        if bits >= 32 {
            bits -= 32;
            words.push(((buffer >> bits) as u32).swap_bytes());
            buffer &= (1 << bits) - 1;
        }
    }
    if bits != padding * 2 || buffer != 0 || words.len() > limit {
        return Err(invalid);
    }
    Ok(words)
}

impl MapTileData {
    pub fn load(path: &Path) -> Result<Self> {
        Self::parse(&json_artifact::read(path)?)
    }
    pub fn parse(bytes: &[u8]) -> Result<Self> {
        let doc: Document =
            serde_json::from_slice(bytes).map_err(|_| Error::Invalid("tile JSON"))?;
        if doc.tilesets.len() > 1024 || doc.maps.len() > 4096 {
            return Err(Error::Invalid("tile counts"));
        }
        let mut data = Self::default();
        for set in doc.tilesets {
            if set.autotiles.len() > 128 {
                return Err(Error::Invalid("autotile count"));
            }
            data.sets.push((set.index, words(&set.passability, 65536)?));
        }
        for entry in doc.maps {
            if entry.layers.len() > 8
                || ![entry.width, entry.height]
                    .iter()
                    .all(|dim| (0..=MAX_DIMENSION).contains(dim))
            {
                return Err(Error::Invalid("tile dimensions"));
            }
            let count = (entry.width * entry.height) as usize;
            let mut layers = Vec::new();
            for encoded in entry.layers {
                let layer = words(&encoded, count)?;
                if !layer.is_empty() && layer.len() != count {
                    return Err(Error::Invalid("tile layer length"));
                }
                layers.push(layer);
            }
            data.maps.push(Tiles {
                id: entry.id,
                width: entry.width,
                height: entry.height,
                tileset: entry.tileset_id,
                layers,
            });
        }
        Ok(data)
    }
    pub fn build_terrain(&self, map: &ParsedMap) -> Option<Terrain> {
        let entry = self
            .maps
            .iter()
            .find(|entry| entry.id == map.id && !entry.layers.is_empty())?;
        let (_, passability) = self.sets.iter().find(|(id, _)| *id == entry.tileset)?;
        let width = if map.width > 0 {
            map.width
        } else {
            entry.width
        };
        let height = if map.height > 0 {
            map.height
        } else {
            entry.height
        };
        Terrain::from_layers(width, height, &entry.layers, passability).ok()
    }
}

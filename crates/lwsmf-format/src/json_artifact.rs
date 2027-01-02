//! Ties favor Brotli; an explicit compressed path never falls back to plain JSON.

use crate::common::{bounded_read, open_regular, regular_metadata};
use crate::{Error, Result};
use std::path::{Path, PathBuf};

pub const DEFAULT_MAX_DECOMPRESSED_BYTES: usize = 256 * 1024 * 1024;

fn is_brotli(path: &Path) -> bool {
    path.extension()
        .is_some_and(|extension| extension.eq_ignore_ascii_case("br"))
}

pub fn resolve_path(path: impl AsRef<Path>) -> Result<PathBuf> {
    resolve(path.as_ref())
}

fn resolve(path: &Path) -> Result<PathBuf> {
    let plain = regular_metadata(path);
    if !is_brotli(path) {
        let mut compressed = path.as_os_str().to_owned();
        compressed.push(".br");
        let compressed = PathBuf::from(compressed);
        match regular_metadata(&compressed) {
            Ok(metadata) => match plain {
                Err(Error::NotFound) => return Ok(compressed),
                Ok(ref file) if metadata.modified()? >= file.modified()? => return Ok(compressed),
                _ => {}
            },
            Err(Error::NotFound) => {}
            Err(error) => return Err(error),
        }
    }
    plain.map(|_| path.to_owned())
}

pub fn read_bounded(path: impl AsRef<Path>, limit: usize) -> Result<Vec<u8>> {
    read_path(path.as_ref(), limit)
}

fn read_path(path: &Path, limit: usize) -> Result<Vec<u8>> {
    if limit == 0 {
        return Err(Error::Invalid("artifact limit"));
    }
    let resolved = resolve(path)?;
    let file = open_regular(&resolved)?;
    if is_brotli(&resolved) {
        bounded_read(brotli::Decompressor::new(file, 65536), limit)
    } else {
        bounded_read(file, limit)
    }
}

pub fn read(path: impl AsRef<Path>) -> Result<Vec<u8>> {
    read_path(path.as_ref(), DEFAULT_MAX_DECOMPRESSED_BYTES)
}

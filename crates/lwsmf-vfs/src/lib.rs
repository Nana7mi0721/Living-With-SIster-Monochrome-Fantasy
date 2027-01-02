#![forbid(unsafe_code)]

//! Layered Mod virtual filesystem, bounded ZIP64 inspection, capability-rooted
//! file I/O, and crash-safe atomic file writes for LWSMF.

pub mod atomic_io;
pub mod mod_config;
pub mod mod_vfs;
pub mod regular_io;
pub mod zip_reader;

pub use mod_vfs::{inspect_zip_archive, ModVfs};

pub const MAX_ENTRY_READ_BYTES: usize = 64 * 1024 * 1024;
pub const MAX_EMBEDDED_WOLF_BYTES: usize = 128 * 1024 * 1024;
pub const MAX_TOTAL_EMBEDDED_WOLF_BYTES: usize = 256 * 1024 * 1024;
pub const MAX_NESTED_PATCH_TOTAL_BYTES: usize = 256 * 1024 * 1024;
pub const MAX_ZIP_ENTRIES: usize = 100_000;

#[derive(Debug, thiserror::Error)]
pub enum Error {
    #[error("invalid {0}")]
    Invalid(&'static str),
    #[error("{0} exceeds limit")]
    Limit(&'static str),
    #[error("I/O error: {0:?}")]
    Io(std::io::ErrorKind),
    #[error(transparent)]
    Format(#[from] lwsmf_format::Error),
}

impl From<std::io::Error> for Error {
    fn from(error: std::io::Error) -> Self {
        Self::Io(error.kind())
    }
}

pub type Result<T> = std::result::Result<T, Error>;

/// Returns the crate version sourced from Cargo metadata.
pub const fn version() -> &'static str {
    env!("CARGO_PKG_VERSION")
}

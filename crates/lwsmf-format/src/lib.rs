#![forbid(unsafe_code)]

//! Binary container, asset pack, program binary, and database parsers for LWSMF.

pub mod astc;
pub mod common;
pub mod database;
pub mod deflate;
pub mod delta;
pub mod error;
pub mod json_artifact;
pub mod lwsbin;
pub mod media_pak;
pub mod media_pak_writer;
pub mod pixel_diff;
pub mod wolf_archive;
pub mod wolf_project;

pub use error::{Error, Result};

/// Returns the crate version sourced from Cargo metadata.
pub const fn version() -> &'static str {
    env!("CARGO_PKG_VERSION")
}

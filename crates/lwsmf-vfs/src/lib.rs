#![forbid(unsafe_code)]

//! Layered Mod virtual filesystem, bounded ZIP64 inspection, capability-rooted
//! file I/O, and crash-safe atomic file writes for LWSMF.

/// Returns the crate version sourced from Cargo metadata.
pub const fn version() -> &'static str {
    env!("CARGO_PKG_VERSION")
}

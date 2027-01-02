#![forbid(unsafe_code)]

//! Binary container, asset pack, program binary, and database parsers for LWSMF.

/// Returns the crate version sourced from Cargo metadata.
pub const fn version() -> &'static str {
    env!("CARGO_PKG_VERSION")
}

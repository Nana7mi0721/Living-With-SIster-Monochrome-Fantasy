#![forbid(unsafe_code)]

//! Headless RPG session runtime, database overlay, map/terrain/auto-events,
//! battle wiring, streaming program loader, and game-specific patches for LWSMF.

/// Returns the crate version sourced from Cargo metadata.
pub const fn version() -> &'static str {
    env!("CARGO_PKG_VERSION")
}

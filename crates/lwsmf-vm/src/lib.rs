#![forbid(unsafe_code)]

//! WOLF RPG bytecode virtual machine, variable store, deterministic RNG,
//! text macro expander, and host interface for LWSMF.

/// Returns the crate version sourced from Cargo metadata.
pub const fn version() -> &'static str {
    env!("CARGO_PKG_VERSION")
}

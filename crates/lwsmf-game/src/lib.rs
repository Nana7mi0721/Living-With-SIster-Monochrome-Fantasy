#![forbid(unsafe_code)]

//! Headless RPG session runtime, database overlay, map/terrain/auto-events,
//! battle wiring, streaming program loader, and game-specific patches for LWSMF.

pub mod auto_events;
pub mod battle_wiring;
pub mod database;
mod error;
pub mod map_runtime;
pub mod map_tile_data;
pub mod patches;
pub mod picture_state;
pub mod program_loader;
pub mod route_driver;
pub mod session;
pub mod session_host;
pub mod terrain;

pub use database::GameDatabase;
pub use error::{Error, Result};
pub use program_loader::ProgramLoader;
pub use session::GameSession;

/// Returns the crate version sourced from Cargo metadata.
pub const fn version() -> &'static str {
    env!("CARGO_PKG_VERSION")
}

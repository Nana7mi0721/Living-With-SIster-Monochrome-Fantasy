#![deny(unsafe_code)]

//! Pure Rust cross-platform shell for LWSMF: winit host, compositional native-DPI
//! overlays, scene-to-DrawList bridge, frame-rate-independent touch/gamepad input,
//! zero-copy system fonts, async redacted flight recorder, LAN/save/mod workflows,
//! and C/mobile host FFI entrypoints.

pub mod app;
mod archive;
pub mod assets;
pub mod bench;
pub mod config;
pub mod flight_recorder;
pub mod input;
pub mod overlays;
pub mod platform_ffi;
pub mod scene_bridge;
pub mod session_save;

#[derive(Debug, thiserror::Error)]
pub enum Error {
    #[error("file operation failed")]
    Io(#[from] std::io::Error),
    #[error("invalid shell data")]
    Json(#[from] serde_json::Error),
    #[error("invalid {0}")]
    Invalid(&'static str),
    #[error("file unavailable")]
    Vfs(#[from] lwsmf_vfs::Error),
    #[error("save operation failed")]
    Save(#[from] lwsmf_save::Error),
    #[error("game data unavailable")]
    Game(#[from] lwsmf_game::Error),
    #[error("media unavailable")]
    Format(#[from] lwsmf_format::Error),
    #[error("texture unavailable")]
    Atlas(#[from] lwsmf_render::AtlasError),
    #[error("rendering unavailable")]
    Render(#[from] lwsmf_render::RenderError),
    #[error("audio unavailable")]
    Audio(#[from] lwsmf_audio::AudioError),
    #[error("transfer failed")]
    Lan(#[from] lwsmf_lan::LanError),
}

pub type Result<T> = std::result::Result<T, Error>;

pub const fn version() -> &'static str {
    env!("CARGO_PKG_VERSION")
}

#![forbid(unsafe_code)]

//! Pure Rust 2D `wgpu` batch renderer: multi-page RGBA8/ASTC `PagedAtlas`,
//! four blend modes (Normal/Add/Sub/Mul), Z-layered + native-DPI overlay passes,
//! 2D SDF + scissor UI primitives, `glyphon` rich-text shaping cache, and
//! `Device`/`Surface` decoupled `DeviceLost` recovery for LWSMF.

pub mod atlas;
pub mod draw_list;
pub mod renderer;
pub mod rich_text;
mod shaders;
mod text_gpu;
pub mod upload_budget;

pub use atlas::{AtlasEntry, AtlasError, AtlasRevision, PagedAtlas, MAX_PAGE_DIM};
pub use draw_list::{Batch, BlendMode, DrawCommand, DrawList, DrawQuad, SdfRect, TextDraw};
pub use renderer::{PreferredBackend, RenderError, RenderSurface, Renderer};
pub use rich_text::{parse_rich_text, RichTextCache, SpanKind, TextSpan};
pub use upload_budget::UploadBudget;

/// Returns the crate version sourced from Cargo metadata.
pub const fn version() -> &'static str {
    env!("CARGO_PKG_VERSION")
}

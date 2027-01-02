#![forbid(unsafe_code)]

//! Synchronous `std::net` LAN save transfer HTTP server, multipart streaming parser,
//! UDP peer discovery protocol, auth failure backoff, and upload UI templates for LWSMF.

pub mod auth;
pub mod client;
pub mod discovery;
pub mod error;
pub mod http;
pub mod multipart;
pub mod network;
pub mod protection;
pub mod server;
pub mod storage;
pub mod template;

pub use client::LanPeerClient;
pub use error::{LanError, Result};
pub use server::{LanSaveUploadServer, ServerConfig};
pub use storage::{TransferMode, TransferStorage};

/// Returns the crate version sourced from Cargo metadata.
pub const fn version() -> &'static str {
    env!("CARGO_PKG_VERSION")
}

#![forbid(unsafe_code)]

//! Headless WOLF audio with independent streaming music and ambience channels.

mod command;
mod decoder;
mod engine;
mod error;
mod mixer;
#[cfg(feature = "device-output")]
mod output;
mod ring_buffer;
mod se_cache;
mod stream_track;

pub use command::{LoopPoint, SoundAction, SoundChannel, SoundCmd};
pub use engine::AudioEngine;
pub use error::{AudioError, Result};
pub use mixer::{AudioMixer, MAX_VOICES};
#[cfg(feature = "device-output")]
pub use output::DeviceOutput;
pub use se_cache::{DecodedSe, SeCache, MAX_SE_BYTES, MAX_SE_ENTRIES};
pub use stream_track::StreamTrack;
pub use symphonia::core::io::MediaSource;

type Frame = [f32; 2];

/// Returns the crate version sourced from Cargo metadata.
pub const fn version() -> &'static str {
    env!("CARGO_PKG_VERSION")
}

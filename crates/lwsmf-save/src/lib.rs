#![forbid(unsafe_code)]

//! Four-format save codecs (LWSMF JSON, WOLF `.sav`, HBOX `.rpgsave`, Unity R24 `.wsv`),
//! save slot store, migrator, audit report, and crash-safe `SaveBatchTransaction` for LWSMF.

pub mod audit;
pub mod contracts;
pub mod error;
pub mod hbox;
pub mod lz_string;
pub mod migrator;
pub mod model;
pub mod native_json;
pub mod r24_wsv;
pub mod registry;
pub mod slot_store;
pub mod transaction;
pub mod wolf_sav;

pub use audit::{SaveAuditReport, SaveAuditSource};
pub use contracts::{
    SaveExportContext, SaveExportResult, SaveFormatAdapter, SaveImportContext, SaveImportResult,
    SaveIssue, SaveIssueKind, SaveMatch, SaveProbeContext, SaveProbeResult,
};
pub use error::{Error, Result};
pub use model::*;
pub use native_json::SaveCodec;
pub use registry::SaveFormatRegistry;
pub use slot_store::{SaveReadResult, SaveSlotSource, SaveSlotStore};
pub use transaction::SaveBatchTransaction;

/// Returns the crate version sourced from Cargo metadata.
pub const fn version() -> &'static str {
    env!("CARGO_PKG_VERSION")
}

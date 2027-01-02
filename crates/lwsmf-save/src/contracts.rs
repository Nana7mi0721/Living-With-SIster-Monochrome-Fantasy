//! Format-neutral probe/import/export contracts.

use crate::audit::SaveAuditReport;
use crate::model::{SaveLossManifest, SaveState};

pub const NATIVE_JSON: &str = "native.json";
pub const STEAM_WOLF: &str = "steam.wolf";
pub const DLSITE_WOLF: &str = "dlsite.wolf";
pub const HBOX_RMMV: &str = "hbox.rmmv";
pub const R24_WSV: &str = "r24.wsv";
pub const R24_Z1: &str = "r24.z1";

#[derive(Clone, Copy, Debug, Default, Eq, PartialEq, Ord, PartialOrd)]
pub enum SaveMatch {
    #[default]
    None,
    Possible,
    Exact,
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum SaveIssueKind {
    NotRecognized,
    UnsupportedVersion,
    Truncated,
    BadMagic,
    BadChecksum,
    BadEncoding,
    InvalidField,
    UnsupportedContainer,
    MissingAssetMap,
    ValidationFailed,
    IoError,
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum SaveIssueSeverity {
    Info,
    Warning,
    Error,
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub struct SaveIssue {
    pub kind: SaveIssueKind,
    pub field: String,
    pub offset: Option<u64>,
    pub severity: SaveIssueSeverity,
    pub recoverable: bool,
    pub message: String,
}

impl SaveIssue {
    pub fn error(kind: SaveIssueKind, message: impl Into<String>) -> Self {
        Self {
            kind,
            field: String::new(),
            offset: None,
            severity: SaveIssueSeverity::Error,
            recoverable: false,
            message: message.into(),
        }
    }
}

#[derive(Clone, Debug, Default, Eq, PartialEq)]
pub struct SaveProvenance {
    pub format_id: String,
    pub format_label: String,
    pub source_version: Option<i32>,
    pub is_system: bool,
    pub is_bundle: bool,
    pub bundle_slots: Vec<i32>,
    pub file_name: String,
}

#[derive(Clone, Debug)]
pub struct SaveProbeContext {
    pub file_name: String,
    pub max_bytes: usize,
}
impl Default for SaveProbeContext {
    fn default() -> Self {
        Self {
            file_name: String::new(),
            max_bytes: MAX_SAVE_BYTES,
        }
    }
}

#[derive(Clone, Debug, Default)]
pub struct SaveProbeResult {
    pub match_kind: SaveMatch,
    pub format_id: String,
    pub format_label: String,
    pub source_version: Option<i32>,
    pub is_system: bool,
    pub is_bundle: bool,
    pub is_importable: bool,
    pub bundle_slots: Vec<i32>,
    pub summary: String,
    pub losses: Vec<String>,
    pub issues: Vec<SaveIssue>,
    pub reason: String,
}
impl SaveProbeResult {
    pub fn none(reason: impl Into<String>) -> Self {
        Self {
            match_kind: SaveMatch::None,
            is_importable: false,
            reason: reason.into(),
            ..Self::default()
        }
    }
}

#[derive(Clone, Debug)]
pub struct SaveImportContext {
    pub slot_index: i32,
    pub is_system: bool,
    pub map_id: i32,
    pub map_file: String,
    pub file_name: String,
    pub common_variables: Option<std::collections::BTreeMap<i32, i32>>,
    pub max_bytes: usize,
}
impl Default for SaveImportContext {
    fn default() -> Self {
        Self {
            slot_index: 1,
            is_system: false,
            map_id: 1005,
            map_file: "SampleMapA.mps".to_owned(),
            file_name: String::new(),
            common_variables: None,
            max_bytes: MAX_SAVE_BYTES,
        }
    }
}

#[derive(Clone, Debug, Default)]
pub struct SaveImportResult {
    pub ok: bool,
    pub state: Option<SaveState>,
    pub provenance: SaveProvenance,
    pub issues: Vec<SaveIssue>,
    pub losses: SaveLossManifest,
    pub opaque_payload: Option<Vec<u8>>,
    pub audit: Option<SaveAuditReport>,
    pub error: String,
}
impl SaveImportResult {
    pub fn fail(message: impl Into<String>, kind: SaveIssueKind) -> Self {
        let message = message.into();
        Self {
            ok: false,
            error: message.clone(),
            issues: vec![SaveIssue::error(kind, message)],
            ..Self::default()
        }
    }
}

#[derive(Clone, Debug)]
pub struct SaveExportContext {
    pub slot_number: i32,
    pub is_system: bool,
    pub title: String,
    pub target_version: Option<u16>,
}
impl Default for SaveExportContext {
    fn default() -> Self {
        Self {
            slot_number: 1,
            is_system: false,
            title: String::new(),
            target_version: None,
        }
    }
}

#[derive(Clone, Debug, Default)]
pub struct SaveExportResult {
    pub ok: bool,
    pub payload: Vec<u8>,
    pub source_version: Option<i32>,
    pub issues: Vec<SaveIssue>,
    pub losses: SaveLossManifest,
    pub error: String,
}
impl SaveExportResult {
    pub fn fail(message: impl Into<String>) -> Self {
        Self {
            error: message.into(),
            ..Self::default()
        }
    }
}

pub const MAX_SAVE_BYTES: usize = 8 * 1024 * 1024;

pub trait SaveFormatAdapter: Send + Sync {
    fn format_id(&self) -> &'static str;
    fn format_label(&self) -> &'static str;
    fn probe_order(&self) -> i32;
    fn probe(&self, payload: &[u8], context: &SaveProbeContext) -> SaveProbeResult;
    fn import(&self, payload: &[u8], context: &SaveImportContext) -> SaveImportResult;
    fn export(&self, state: &SaveState, context: &SaveExportContext) -> SaveExportResult;
}

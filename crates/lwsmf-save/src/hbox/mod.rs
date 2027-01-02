//! HBOX `.rpgsave` is an ASCII LZ-String Base64 JSON payload. JsonEx metadata
//! is ignored for mapping but preserved as opaque bytes on import.

mod mapping;
pub mod var_map;

use crate::audit::SaveAuditSource;
use crate::contracts::*;
use crate::lz_string;
use crate::migrator;
use crate::model::*;
use serde_json::Value;

pub use mapping::{apply_variables, build_slot_json, make_variables};

pub const RMMV_VERSION: i32 = 161;
pub const MAX_OPAQUE_TEMPLATE_BYTES: usize = 5 * 1024 * 1024;

#[derive(Clone, Copy, Debug, Default)]
pub struct HboxRmmvSaveAdapter;
pub type HboxAdapter = HboxRmmvSaveAdapter;

impl HboxRmmvSaveAdapter {
    pub fn build_slot_json(state: &SaveState) -> crate::Result<String> {
        Ok(serde_json::to_string(&build_slot_json(state))?)
    }
    pub fn encode_slot(state: &SaveState) -> crate::Result<Vec<u8>> {
        Ok(lz_string::compress_to_base64(&Self::build_slot_json(state)?).into_bytes())
    }
    pub fn decode_json(payload: &[u8]) -> crate::Result<String> {
        let text = std::str::from_utf8(payload).map_err(|_| crate::Error::Encoding)?;
        lz_string::decompress_from_base64(text, 4 * 1024 * 1024)
            .ok_or(crate::Error::Invalid("HBOX LZ-String payload"))
    }
    pub fn import_slot_json(text: &str, context: &SaveImportContext) -> SaveImportResult {
        let root: Value = match serde_json::from_str(text) {
            Ok(root) => root,
            Err(_) => {
                return SaveImportResult::fail("malformed HBOX JSON", SaveIssueKind::InvalidField)
            }
        };
        let values = match mapping::variable_array(&root) {
            Some(values) => values,
            None => {
                return SaveImportResult::fail(
                    "HBOX slot JSON missing variables._data array",
                    SaveIssueKind::InvalidField,
                )
            }
        };
        let mut state = SaveState {
            saved_at: now_text(),
            play_frames: root
                .get("system")
                .and_then(|value| value.get("_framesOnSave"))
                .and_then(mapping::read_int)
                .unwrap_or(0)
                .max(0) as i64,
            map_id: context.map_id,
            map_file: context.map_file.clone(),
            vars: vec![0; 800],
            source_format: Some(HBOX_RMMV.to_owned()),
            source_version: Some(RMMV_VERSION),
            opaque_payload_base64: Some(base64_encode(text.as_bytes())),
            loss_manifest: Some(SaveLossManifest {
                categories: vec![
                    "hbox_switches".into(),
                    "hbox_vars_unmapped".into(),
                    "map_position".into(),
                ],
                details: vec!["Only confirmed WOLF variable slots are mapped".into()],
            }),
            ..SaveState::default()
        };
        mapping::apply_variables(&mut state, values);
        let state = migrator::normalize(state, None);
        let audit = crate::audit::SaveAuditReport {
            source_kind: SaveAuditSource::RetailImport,
            ..Default::default()
        };
        SaveImportResult {
            ok: true,
            state: Some(state.clone()),
            provenance: SaveProvenance {
                format_id: HBOX_RMMV.to_owned(),
                format_label: "HBOX RPG Maker MV".to_owned(),
                source_version: Some(RMMV_VERSION),
                is_system: context.is_system,
                file_name: context.file_name.clone(),
                ..Default::default()
            },
            losses: state.loss_manifest.clone().unwrap_or_default(),
            opaque_payload: Some(text.as_bytes().to_vec()),
            audit: Some(audit),
            ..Default::default()
        }
    }
}

impl SaveFormatAdapter for HboxRmmvSaveAdapter {
    fn format_id(&self) -> &'static str {
        HBOX_RMMV
    }
    fn format_label(&self) -> &'static str {
        "HBOX RPG Maker MV"
    }
    fn probe_order(&self) -> i32 {
        40
    }
    fn probe(&self, payload: &[u8], context: &SaveProbeContext) -> SaveProbeResult {
        if payload.len() > context.max_bytes || payload.is_empty() {
            return SaveProbeResult::none("");
        }
        let text = match std::str::from_utf8(payload) {
            Ok(text) => text,
            Err(_) => return SaveProbeResult::none(""),
        };
        let json = match lz_string::decompress_from_base64(text.trim(), 4 * 1024 * 1024) {
            Some(json) => json,
            None => return SaveProbeResult::none(""),
        };
        let root: Value = match serde_json::from_str(&json) {
            Ok(root) => root,
            Err(_) => return SaveProbeResult::none(""),
        };
        if mapping::variable_array(&root).is_none() {
            return SaveProbeResult::none("");
        }
        SaveProbeResult {
            match_kind: SaveMatch::Exact,
            format_id: HBOX_RMMV.to_owned(),
            format_label: self.format_label().to_owned(),
            source_version: Some(RMMV_VERSION),
            is_importable: true,
            summary: "HBOX RPG Maker MV slot".to_owned(),
            ..Default::default()
        }
    }
    fn import(&self, payload: &[u8], context: &SaveImportContext) -> SaveImportResult {
        match Self::decode_json(payload) {
            Ok(text) => Self::import_slot_json(&text, context),
            Err(error) => SaveImportResult::fail(error.to_string(), SaveIssueKind::InvalidField),
        }
    }
    fn export(&self, state: &SaveState, _context: &SaveExportContext) -> SaveExportResult {
        match Self::encode_slot(state) {
            Ok(payload) => SaveExportResult {
                ok: true,
                payload,
                source_version: Some(RMMV_VERSION),
                losses: SaveLossManifest {
                    categories: vec!["hbox_switches".into(), "hbox_vars_unmapped".into()],
                    details: vec!["Only confirmed WOLF variable slots are written".into()],
                },
                ..Default::default()
            },
            Err(error) => SaveExportResult::fail(error.to_string()),
        }
    }
}

fn base64_encode(bytes: &[u8]) -> String {
    let mut out = String::new();
    for chunk in bytes.chunks(3) {
        let n = (chunk[0] as u32) << 16
            | (chunk.get(1).copied().unwrap_or(0) as u32) << 8
            | chunk.get(2).copied().unwrap_or(0) as u32;
        const BASE64_CHARS: &[u8] =
            b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
        out.push(BASE64_CHARS[(n >> 18 & 63) as usize] as char);
        out.push(BASE64_CHARS[(n >> 12 & 63) as usize] as char);
        out.push(if chunk.len() > 1 {
            BASE64_CHARS[(n >> 6 & 63) as usize] as char
        } else {
            '='
        });
        out.push(if chunk.len() > 2 {
            BASE64_CHARS[(n & 63) as usize] as char
        } else {
            '='
        });
    }
    out
}
fn now_text() -> String {
    "1970-01-01T00:00:00Z".to_owned()
}

//! WOLF retail save adapters for Steam 140 and DLsite 141/142.

mod exporter;
mod importer;
pub mod transfer;

use crate::contracts::*;
use crate::model::SaveState;

pub use exporter::{export_bytes, export_system_bytes};
pub use importer::import_bytes;

#[derive(Clone, Copy, Debug)]
pub struct WolfSaveAdapter {
    pub format: &'static str,
    pub version: u16,
}
pub const STEAM_ADAPTER: WolfSaveAdapter = WolfSaveAdapter {
    format: STEAM_WOLF,
    version: 0x8c,
};
pub const DLSITE_ADAPTER: WolfSaveAdapter = WolfSaveAdapter {
    format: DLSITE_WOLF,
    version: 0x8e,
};

impl SaveFormatAdapter for WolfSaveAdapter {
    fn format_id(&self) -> &'static str {
        self.format
    }
    fn format_label(&self) -> &'static str {
        if self.format == STEAM_WOLF {
            "Steam WOLF (140)"
        } else {
            "DLsite WOLF (142)"
        }
    }
    fn probe_order(&self) -> i32 {
        if self.format == STEAM_WOLF {
            20
        } else {
            30
        }
    }
    fn probe(&self, payload: &[u8], context: &SaveProbeContext) -> SaveProbeResult {
        if payload.len() > context.max_bytes {
            return SaveProbeResult::none("payload limit");
        }
        match importer::import_bytes(payload, 1, false) {
            Ok((state, version, _))
                if (self.format == STEAM_WOLF && version <= 0x8c)
                    || (self.format == DLSITE_WOLF && version >= 0x8d) =>
            {
                SaveProbeResult {
                    match_kind: SaveMatch::Exact,
                    format_id: self.format.into(),
                    format_label: self.format_label().into(),
                    source_version: Some(version as i32),
                    is_importable: true,
                    summary: format!("WOLF map {}", state.map_id),
                    ..Default::default()
                }
            }
            _ => SaveProbeResult::none("not a supported WOLF save"),
        }
    }
    fn import(&self, payload: &[u8], context: &SaveImportContext) -> SaveImportResult {
        match importer::import_bytes(payload, context.slot_index, true) {
            Ok((mut state, version, _)) => {
                state.source_format = Some(self.format.into());
                state.source_version = Some(version as i32);
                SaveImportResult {
                    ok: true,
                    state: Some(state),
                    provenance: SaveProvenance {
                        format_id: self.format.into(),
                        format_label: self.format_label().into(),
                        source_version: Some(version as i32),
                        is_system: context.is_system,
                        file_name: context.file_name.clone(),
                        ..Default::default()
                    },
                    audit: Some(crate::audit::SaveAuditReport {
                        source_kind: crate::audit::SaveAuditSource::RetailImport,
                        ..Default::default()
                    }),
                    ..Default::default()
                }
            }
            Err(error) => SaveImportResult::fail(error.to_string(), SaveIssueKind::InvalidField),
        }
    }
    fn export(&self, state: &SaveState, context: &SaveExportContext) -> SaveExportResult {
        let export = if context.is_system {
            exporter::export_system_bytes
        } else {
            exporter::export_bytes
        };
        match export(
            state,
            context.target_version.unwrap_or(self.version),
            &context.title,
        ) {
            Ok(payload) => SaveExportResult {
                ok: true,
                payload,
                source_version: Some(self.version as i32),
                ..Default::default()
            },
            Err(error) => SaveExportResult::fail(error.to_string()),
        }
    }
}

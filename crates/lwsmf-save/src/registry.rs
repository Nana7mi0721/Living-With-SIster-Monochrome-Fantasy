//! Deterministic content-first format dispatch.

use crate::contracts::*;
use crate::hbox::HboxRmmvSaveAdapter;
use crate::model::SaveState;
use crate::native_json::NativeJsonSaveAdapter;
use crate::r24_wsv::R24WsvSaveAdapter;
use crate::wolf_sav::{DLSITE_ADAPTER, STEAM_ADAPTER};

pub struct SaveFormatRegistry;
impl SaveFormatRegistry {
    pub fn adapters() -> Vec<Box<dyn SaveFormatAdapter>> {
        vec![
            Box::new(NativeJsonSaveAdapter),
            Box::new(STEAM_ADAPTER),
            Box::new(DLSITE_ADAPTER),
            Box::new(R24WsvSaveAdapter),
            Box::new(HboxRmmvSaveAdapter),
        ]
    }
    pub fn by_id(id: &str) -> Option<Box<dyn SaveFormatAdapter>> {
        Self::adapters()
            .into_iter()
            .find(|adapter| adapter.format_id() == id)
    }
    pub fn probe(
        payload: &[u8],
        context: Option<&SaveProbeContext>,
    ) -> (Option<Box<dyn SaveFormatAdapter>>, SaveProbeResult) {
        let context = context.cloned().unwrap_or_default();
        let mut best = SaveProbeResult::none("not recognized");
        let mut selected: Option<Box<dyn SaveFormatAdapter>> = None;
        for adapter in Self::adapters() {
            let result = adapter.probe(payload, &context);
            if result.match_kind > best.match_kind
                || (result.match_kind == best.match_kind
                    && result.match_kind != SaveMatch::None
                    && adapter.probe_order()
                        < selected
                            .as_deref()
                            .map_or(i32::MAX, |item| item.probe_order()))
            {
                best = result;
                selected = Some(adapter);
            }
        }
        (selected, best)
    }
    pub fn import(payload: &[u8], context: Option<&SaveImportContext>) -> SaveImportResult {
        let context = context.cloned().unwrap_or_default();
        let (adapter, probe) = Self::probe(
            payload,
            Some(&SaveProbeContext {
                file_name: context.file_name.clone(),
                max_bytes: context.max_bytes,
            }),
        );
        match adapter {
            Some(adapter) if probe.is_importable => adapter.import(payload, &context),
            _ => SaveImportResult::fail("save format not recognized", SaveIssueKind::NotRecognized),
        }
    }
    pub fn export(
        format_id: &str,
        state: &SaveState,
        context: Option<&SaveExportContext>,
    ) -> SaveExportResult {
        match Self::by_id(format_id) {
            Some(adapter) => adapter.export(state, &context.cloned().unwrap_or_default()),
            None => SaveExportResult::fail(format!("unsupported save format: {format_id}")),
        }
    }
}

pub fn is_system_file_name(file_name: &str) -> bool {
    let name = file_name.rsplit(['/', '\\']).next().unwrap_or(file_name);
    matches!(
        name.to_ascii_lowercase().as_str(),
        "system.json" | "system.sav" | "rpg common"
    )
}

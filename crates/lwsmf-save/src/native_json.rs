//! Native JSON is UTF-8, bounded, schema-tagged data. Decode normalizes a
//! clone and validates collection sizes before exposing it to callers.

use crate::audit::{SaveAuditReport, SaveAuditSource};
use crate::contracts::*;
use crate::migrator;
use crate::model::*;

pub const MAX_INSTANCES: usize = 4096;
pub const MAX_TOTAL_SELF_BANKS: usize = 8192;
pub const MAX_EXPANDED_BANK_SLOTS: usize = 4_096_000;
pub const MAX_BANK_STRING_CHARS: usize = 32 * 1024 * 1024;
pub const MAX_PICTURES: usize = 256;
pub const MAX_AUDIO: usize = 3;
pub const MAX_PART1_BITMAP_WORDS: usize = 65_536;
pub const MAX_PART2_TRAILER_BYTES: usize = 4096;
pub const MAX_SOURCE_FORMAT_LENGTH: usize = 64;
pub const MAX_LOSS_ENTRIES: usize = 256;
pub const MAX_LOSS_ENTRY_LENGTH: usize = 256;

pub struct SaveCodec;

impl SaveCodec {
    pub fn to_json(state: &SaveState) -> crate::Result<String> {
        Ok(String::from_utf8(Self::to_bytes(state)?).expect("serde_json always emits UTF-8"))
    }
    pub fn from_json(json: &str, report: Option<&mut SaveAuditReport>) -> crate::Result<SaveState> {
        if json.len() > MAX_SAVE_BYTES {
            return Err(crate::Error::Limit(MAX_SAVE_BYTES));
        }
        let mut state: SaveState = serde_json::from_str(json)?;
        if state.schema != SaveState::SCHEMA {
            return Err(crate::Error::Invalid("schema"));
        }
        if state.schema_version < 0 || state.schema_version > SaveState::VERSION {
            return Err(crate::Error::Invalid("schema_version"));
        }
        state = migrator::normalize(state, report);
        validate(&state)?;
        Ok(state)
    }
    pub fn from_bytes(
        bytes: &[u8],
        report: Option<&mut SaveAuditReport>,
    ) -> crate::Result<SaveState> {
        if bytes.is_empty() {
            return Err(crate::Error::Invalid("empty save"));
        }
        if bytes.len() > MAX_SAVE_BYTES {
            return Err(crate::Error::Limit(MAX_SAVE_BYTES));
        }
        let bytes = bytes.strip_prefix(&[0xef, 0xbb, 0xbf]).unwrap_or(bytes);
        let text = std::str::from_utf8(bytes).map_err(|_| crate::Error::Encoding)?;
        Self::from_json(text, report)
    }
    pub fn to_bytes(state: &SaveState) -> crate::Result<Vec<u8>> {
        validate(state)?;
        let bytes = serde_json::to_vec_pretty(state)?;
        if bytes.len() > MAX_SAVE_BYTES {
            return Err(crate::Error::Limit(MAX_SAVE_BYTES));
        }
        Ok(bytes)
    }
    pub fn validate(state: &SaveState) -> crate::Result<()> {
        validate(state)
    }
}

pub fn validate(state: &SaveState) -> crate::Result<()> {
    if state.schema != SaveState::SCHEMA {
        return Err(crate::Error::Invalid("schema"));
    }
    if !(1..=SaveState::VERSION).contains(&state.schema_version) {
        return Err(crate::Error::Invalid("schema_version"));
    }
    if state.play_frames < 0 || state.map_id < 0 {
        return Err(crate::Error::Invalid("negative state counter"));
    }
    if state.vars.len() > MAX_EXPANDED_BANK_SLOTS
        || state.sys_vars.len() > MAX_EXPANDED_BANK_SLOTS
        || state.str_vars.len() > MAX_EXPANDED_BANK_SLOTS
        || state.sys_str_vars.len() > MAX_EXPANDED_BANK_SLOTS
    {
        return Err(crate::Error::Bounds("variable bank"));
    }
    if state.instances.len() > MAX_INSTANCES {
        return Err(crate::Error::Bounds("instances"));
    }
    if state.pictures.len() > MAX_PICTURES {
        return Err(crate::Error::Bounds("pictures"));
    }
    if state.audio.len() > MAX_AUDIO {
        return Err(crate::Error::Bounds("audio"));
    }
    if state
        .self_vars
        .len()
        .saturating_add(state.common_self.len())
        .saturating_add(state.map_events.len())
        .saturating_add(state.instances.len())
        > MAX_TOTAL_SELF_BANKS
    {
        return Err(crate::Error::Bounds("self banks"));
    }
    if let Some(words) = &state.part1_bitmap_words {
        if words.len() > MAX_PART1_BITMAP_WORDS {
            return Err(crate::Error::Bounds("part1 bitmap"));
        }
    }
    if let Some(format) = &state.source_format {
        if format.len() > MAX_SOURCE_FORMAT_LENGTH || !format.is_ascii() {
            return Err(crate::Error::Invalid("source_format"));
        }
    }
    if let Some(loss) = &state.loss_manifest {
        if loss.categories.len() > MAX_LOSS_ENTRIES
            || loss.details.len() > MAX_LOSS_ENTRIES
            || loss
                .categories
                .iter()
                .chain(loss.details.iter())
                .any(|item| item.len() > MAX_LOSS_ENTRY_LENGTH)
        {
            return Err(crate::Error::Bounds("loss manifest"));
        }
    }
    validate_self_banks(&state.self_vars)?;
    validate_self_banks(&state.common_self)?;
    for event in &state.map_events {
        validate_self(&event.self_vars)?;
    }
    for instance in &state.instances {
        if instance.pc < 0 || instance.pc > 10_000_000 {
            return Err(crate::Error::Bounds("program counter"));
        }
        validate_self(&instance.self_vars)?;
    }
    for picture in &state.pictures {
        if picture.file.len() > 32 * 1024
            || picture.text.len() > 32 * 1024
            || picture.args.len() > 1024
        {
            return Err(crate::Error::Bounds("picture"));
        }
    }
    for text in state.str_vars.iter().chain(state.sys_str_vars.iter()) {
        if text.len() > MAX_BANK_STRING_CHARS {
            return Err(crate::Error::Bounds("string variable"));
        }
    }
    Ok(())
}

fn validate_self_banks(banks: &[EventSelfVars]) -> crate::Result<()> {
    for bank in banks {
        validate_self(bank)?;
    }
    Ok(())
}
fn validate_self(bank: &EventSelfVars) -> crate::Result<()> {
    if bank.id < 0 || bank.nums.len() > 4096 || bank.strings.len() > 4096 {
        return Err(crate::Error::Bounds("self variable bank"));
    }
    if bank
        .num_map
        .as_ref()
        .is_some_and(|map| map.keys().any(|key| *key < 0 || *key >= 4096))
        || bank
            .str_map
            .as_ref()
            .is_some_and(|map| map.keys().any(|key| *key < 0 || *key >= 4096))
    {
        return Err(crate::Error::Bounds("self variable map"));
    }
    Ok(())
}

pub struct NativeJsonSaveAdapter;
impl SaveFormatAdapter for NativeJsonSaveAdapter {
    fn format_id(&self) -> &'static str {
        NATIVE_JSON
    }
    fn format_label(&self) -> &'static str {
        "LWSMF Native JSON"
    }
    fn probe_order(&self) -> i32 {
        10
    }
    fn probe(&self, payload: &[u8], context: &SaveProbeContext) -> SaveProbeResult {
        let bytes = payload.strip_prefix(&[0xef, 0xbb, 0xbf]).unwrap_or(payload);
        if bytes.len() > context.max_bytes
            || bytes.iter().find(|byte| !byte.is_ascii_whitespace()) != Some(&b'{')
        {
            return SaveProbeResult::none("");
        }
        match SaveCodec::from_bytes(bytes, None) {
            Ok(state) => SaveProbeResult {
                match_kind: SaveMatch::Exact,
                format_id: NATIVE_JSON.to_owned(),
                format_label: format!("{} (v{})", self.format_label(), state.schema_version),
                source_version: Some(state.schema_version),
                is_system: is_system_file(&context.file_name, &state),
                is_importable: true,
                summary: progress_summary(&state.vars, state.play_frames),
                losses: state
                    .loss_manifest
                    .as_ref()
                    .map_or_else(Vec::new, |loss| loss.categories.clone()),
                ..SaveProbeResult::default()
            },
            Err(_) => SaveProbeResult::none("native save JSON failed validation"),
        }
    }
    fn import(&self, payload: &[u8], context: &SaveImportContext) -> SaveImportResult {
        let mut audit = SaveAuditReport {
            source_kind: SaveAuditSource::NativeMain,
            ..SaveAuditReport::default()
        };
        match SaveCodec::from_bytes(payload, Some(&mut audit)) {
            Ok(mut state) => {
                state
                    .source_format
                    .get_or_insert_with(|| NATIVE_JSON.to_owned());
                state.source_version.get_or_insert(state.schema_version);
                SaveImportResult {
                    ok: true,
                    losses: state.loss_manifest.clone().unwrap_or_default(),
                    provenance: SaveProvenance {
                        format_id: NATIVE_JSON.to_owned(),
                        format_label: self.format_label().to_owned(),
                        source_version: Some(state.schema_version),
                        is_system: context.is_system || is_system_file(&context.file_name, &state),
                        file_name: context.file_name.clone(),
                        ..SaveProvenance::default()
                    },
                    state: Some(state),
                    audit: Some(audit),
                    ..SaveImportResult::default()
                }
            }
            Err(error) => {
                SaveImportResult::fail(error.to_string(), SaveIssueKind::ValidationFailed)
            }
        }
    }
    fn export(&self, state: &SaveState, _context: &SaveExportContext) -> SaveExportResult {
        match SaveCodec::to_bytes(state) {
            Ok(payload) => SaveExportResult {
                ok: true,
                payload,
                source_version: Some(state.schema_version),
                ..SaveExportResult::default()
            },
            Err(error) => SaveExportResult::fail(error.to_string()),
        }
    }
}

fn is_system_file(file_name: &str, state: &SaveState) -> bool {
    let file = file_name.rsplit(['/', '\\']).next().unwrap_or(file_name);
    file.eq_ignore_ascii_case("system.json") || (state.map_id == 0 && state.map_file.is_empty())
}
pub fn progress_summary(vars: &[i32], frames: i64) -> String {
    let day = vars.first().copied().unwrap_or(0);
    format!(
        "Day {day} ({:02}:{:02}:{:02})",
        frames.max(0) / 3600 / 60,
        frames.max(0) / 60 % 60,
        frames.max(0) % 60
    )
}

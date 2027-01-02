use crate::{file_parts, write_output, CliResult};
use lwsmf_format::common::{redact, safe_log_filename};
use lwsmf_save::contracts::{
    DLSITE_WOLF, HBOX_RMMV, MAX_SAVE_BYTES, NATIVE_JSON, R24_WSV, STEAM_WOLF,
};
use lwsmf_save::{SaveExportContext, SaveFormatRegistry, SaveImportContext, SaveProbeContext};
use lwsmf_vfs::regular_io;
use serde_json::json;
use std::path::{Path, PathBuf};

#[derive(Debug, clap::ValueEnum, Clone, Copy)]
enum Target {
    Json,
    Steam,
    Dlsite,
    Hbox,
    R24,
}

impl Target {
    fn registry_id(self) -> &'static str {
        match self {
            Self::Json => NATIVE_JSON,
            Self::Steam => STEAM_WOLF,
            Self::Dlsite => DLSITE_WOLF,
            Self::Hbox => HBOX_RMMV,
            Self::R24 => R24_WSV,
        }
    }
}

fn public_id(id: &str) -> &str {
    match id {
        NATIVE_JSON => "lwsmf.native.json",
        HBOX_RMMV => "hbox.rmmv.rpgsave",
        R24_WSV => "r24.unity.wsv",
        other => redact(other),
    }
}

#[derive(Debug, clap::Args)]
pub struct Convert {
    #[arg(long = "in")]
    input: PathBuf,
    #[arg(long, value_enum)]
    to: Target,
    #[arg(long)]
    out: PathBuf,
    #[arg(long, default_value = "")]
    title: String,
    #[arg(long)]
    system: bool,
}

fn read_save(path: &Path) -> CliResult<(Vec<u8>, SaveImportContext)> {
    let (parent, name) = file_parts(path)?;
    let bytes = regular_io::read_all_bytes_bounded(parent, name, MAX_SAVE_BYTES)
        .map_err(|_| "unreadable or oversized save")?;
    let context = SaveImportContext {
        file_name: safe_log_filename(&name.to_string_lossy(), "save").to_owned(),
        ..Default::default()
    };
    Ok((bytes, context))
}

pub fn probe(path: &Path) -> CliResult {
    let (bytes, mut context) = read_save(path)?;
    let (_, probe) = SaveFormatRegistry::probe(
        &bytes,
        Some(&SaveProbeContext {
            file_name: context.file_name.clone(),
            ..Default::default()
        }),
    );
    context.is_system = probe.is_system;
    let imported = SaveFormatRegistry::import(&bytes, Some(&context));
    let importable = probe.is_importable && imported.ok && imported.state.is_some();
    let losses = if imported.losses.categories.is_empty() {
        probe.losses
    } else {
        imported.losses.categories
    };
    let summary = match imported.state.as_ref() {
        Some(state) if probe.format_id == NATIVE_JSON => format!(
            "Day {} ({} frames)",
            state.vars.first().copied().unwrap_or_default(),
            state.play_frames
        ),
        _ => probe.summary,
    };
    println!(
        "{}",
        json!({
            "format_id": public_id(&probe.format_id),
            "registry_id": redact(&probe.format_id),
            "label": redact(&probe.format_label),
            "version": probe.source_version,
            "importable": importable,
            "summary": redact(&summary),
            "losses": losses.iter().map(|loss| redact(loss)).collect::<Vec<_>>(),
            "file_name": "<REDACTED>",
        })
    );
    if !importable {
        return Err("unrecognized or invalid save".into());
    }
    Ok(())
}

pub fn convert(options: Convert) -> CliResult {
    let (bytes, mut context) = read_save(&options.input)?;
    context.is_system = options.system;
    let imported = SaveFormatRegistry::import(&bytes, Some(&context));
    let state = imported
        .state
        .filter(|_| imported.ok)
        .ok_or("unrecognized or invalid save")?;
    let target = options.to.registry_id();
    let exported = SaveFormatRegistry::export(
        target,
        &state,
        Some(&SaveExportContext {
            title: options.title,
            is_system: options.system,
            ..Default::default()
        }),
    );
    if !exported.ok || !(1..=MAX_SAVE_BYTES).contains(&exported.payload.len()) {
        return Err("save export failed or exceeded size limit".into());
    }
    write_output(&options.out, &exported.payload)?;
    println!(
        "save.convert from={} to={} bytes={} losses={}",
        public_id(&imported.provenance.format_id),
        public_id(target),
        exported.payload.len(),
        imported.losses.categories.len() + exported.losses.categories.len()
    );
    Ok(())
}

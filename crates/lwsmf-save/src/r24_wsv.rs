//! R24 text is line-oriented and deliberately tolerant of unknown keys. Z1/B1
//! envelopes add bounded gzip and CRC-32 over the compressed bytes.

use crate::audit::{SaveAuditReport, SaveAuditSource};
use crate::contracts::*;
use crate::model::*;
use flate2::{read::GzDecoder, write::GzEncoder, Compression};
use lwsmf_format::common::crc32;
use std::collections::BTreeMap;
use std::io::{Read, Write};

pub const FORMAT_VERSION: i32 = 1;
pub const MAX_SINGLE_DECOMPRESSED_BYTES: usize = 4 * 1024 * 1024;
pub const MAX_BUNDLE_DECOMPRESSED_BYTES: usize = 32 * 1024 * 1024;
pub const MAX_WSV_TEXT_BYTES: usize = 4 * 1024 * 1024;
const VAR_BASE: i32 = 2_000_000;
const STR_BASE: i32 = 3_000_000;
const SYS_BASE: i32 = 9_000_000;
const SYS_STR_OFFSET: i32 = 100_000;

#[derive(Clone, Debug, Default, PartialEq)]
pub struct R24WsvDocument {
    pub event: i32,
    pub has_event: bool,
    pub pc: i32,
    pub hub: i32,
    pub rounds: i32,
    pub time: String,
    pub play_seconds: i32,
    pub created: String,
    pub scene: i32,
    pub bgm: String,
    pub bgm_volume: i32,
    pub title: String,
    pub db: BTreeMap<String, String>,
    pub sv: BTreeMap<i32, i32>,
    pub numbers: BTreeMap<i32, i32>,
    pub strings: BTreeMap<i32, String>,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct R24BundleDocument {
    pub declared_count: usize,
    pub crc32_hex: String,
    pub slots: BTreeMap<i32, R24WsvDocument>,
    pub skipped_slots: Vec<i32>,
    pub skipped_slot_zero: bool,
}

#[derive(Clone, Copy, Debug, Default)]
pub struct R24WsvSaveAdapter;

impl R24WsvSaveAdapter {
    pub fn compute_crc32(data: &[u8]) -> u32 {
        crc32(data)
    }
    pub fn compute_crc32_hex(data: &[u8]) -> String {
        format!("{:08x}", crc32(data))
    }
    pub fn compress_gzip(data: &[u8]) -> crate::Result<Vec<u8>> {
        let mut encoder = GzEncoder::new(Vec::new(), Compression::default());
        encoder.write_all(data)?;
        Ok(encoder.finish()?)
    }
    pub fn decompress_gzip_bounded(data: &[u8], max_bytes: usize) -> crate::Result<Vec<u8>> {
        let decoder = GzDecoder::new(data);
        let mut output = Vec::new();
        decoder
            .take(max_bytes as u64 + 1)
            .read_to_end(&mut output)?;
        if output.len() > max_bytes {
            return Err(crate::Error::Limit(max_bytes));
        }
        Ok(output)
    }
    pub fn detect_envelope_kind(payload: &[u8]) -> &'static str {
        let text = std::str::from_utf8(payload)
            .unwrap_or("")
            .trim_start_matches('\u{feff}')
            .trim_start();
        if text.starts_with("WOLFSAVE-B1")
            && text
                .as_bytes()
                .get(11)
                .is_none_or(|byte| byte.is_ascii_whitespace())
        {
            "b1"
        } else if text.starts_with("WOLFSAVE-Z1")
            && text
                .as_bytes()
                .get(11)
                .is_none_or(|byte| byte.is_ascii_whitespace())
        {
            "z1"
        } else if text.starts_with("WOLFSAVE 1")
            && text
                .as_bytes()
                .get(10)
                .is_none_or(|byte| byte.is_ascii_whitespace())
        {
            "wsv"
        } else {
            ""
        }
    }
    pub fn parse_wsv(text: &str) -> crate::Result<R24WsvDocument> {
        parse_wsv(text)
    }
    pub fn serialize_wsv(document: &R24WsvDocument) -> String {
        serialize_wsv(document)
    }
    pub fn parse_z1(text: &str) -> crate::Result<(i32, R24WsvDocument)> {
        parse_envelope(text, "WOLFSAVE-Z1", MAX_SINGLE_DECOMPRESSED_BYTES)
            .and_then(|(slot, body)| Ok((slot, parse_wsv(&body)?)))
    }
    pub fn serialize_z1(slot: i32, document: &R24WsvDocument) -> crate::Result<String> {
        if slot <= 0 {
            return Err(crate::Error::Invalid("R24 slot"));
        }
        serialize_envelope(
            "WOLFSAVE-Z1",
            slot,
            &serialize_wsv(document),
            MAX_SINGLE_DECOMPRESSED_BYTES,
        )
    }
    pub fn parse_b1(text: &str) -> crate::Result<R24BundleDocument> {
        parse_b1(text)
    }
    pub fn serialize_b1(slots: &BTreeMap<i32, R24WsvDocument>) -> crate::Result<String> {
        let valid: Vec<_> = slots.iter().filter(|(slot, _)| **slot >= 1).collect();
        if valid.is_empty() {
            return Err(crate::Error::Invalid("R24 bundle has no manual slots"));
        }
        let mut package = String::from("WOLFSAVE-PKG 1\n");
        for (slot, doc) in valid {
            package.push_str(&format!("=slot {slot}\n{}", serialize_wsv(doc)));
        }
        serialize_envelope_with_count(
            "WOLFSAVE-B1",
            slots.iter().filter(|(slot, _)| **slot >= 1).count(),
            &package,
            MAX_BUNDLE_DECOMPRESSED_BYTES,
        )
    }
    pub fn from_save_state(state: &SaveState) -> R24WsvDocument {
        from_save_state(state)
    }
    pub fn to_save_state(document: &R24WsvDocument, context: &SaveImportContext) -> SaveState {
        to_save_state(document, context)
    }
}

impl SaveFormatAdapter for R24WsvSaveAdapter {
    fn format_id(&self) -> &'static str {
        R24_WSV
    }
    fn format_label(&self) -> &'static str {
        "Unity R24 (.wsv / WOLFSAVE)"
    }
    fn probe_order(&self) -> i32 {
        35
    }
    fn probe(&self, payload: &[u8], context: &SaveProbeContext) -> SaveProbeResult {
        if payload.len() > context.max_bytes {
            return SaveProbeResult::none("payload limit");
        }
        match Self::detect_envelope_kind(payload) {
            "wsv" => match std::str::from_utf8(payload)
                .ok()
                .and_then(|text| parse_wsv(text).ok())
            {
                Some(_) => SaveProbeResult {
                    match_kind: SaveMatch::Exact,
                    format_id: R24_WSV.into(),
                    format_label: self.format_label().into(),
                    source_version: Some(1),
                    is_importable: true,
                    summary: "Unity R24 single slot".into(),
                    ..Default::default()
                },
                None => SaveProbeResult::none("invalid R24 text"),
            },
            "z1" | "b1" => SaveProbeResult {
                match_kind: SaveMatch::Exact,
                format_id: R24_WSV.into(),
                format_label: self.format_label().into(),
                source_version: Some(1),
                is_bundle: Self::detect_envelope_kind(payload) == "b1",
                is_importable: true,
                ..Default::default()
            },
            _ => SaveProbeResult::none(""),
        }
    }
    fn import(&self, payload: &[u8], context: &SaveImportContext) -> SaveImportResult {
        let text = match std::str::from_utf8(payload) {
            Ok(text) => text,
            Err(_) => {
                return SaveImportResult::fail(
                    "R24 payload is not valid UTF-8",
                    SaveIssueKind::BadEncoding,
                )
            }
        };
        let kind = Self::detect_envelope_kind(payload);
        let document = match kind {
            "wsv" => parse_wsv(text),
            "z1" => Self::parse_z1(text).map(|(_, document)| document),
            "b1" => Err(crate::Error::Invalid("R24 bundle requires bundle import")),
            _ => Err(crate::Error::Invalid("R24 header")),
        };
        match document {
            Ok(document) => {
                let state = to_save_state(&document, context);
                let audit = SaveAuditReport {
                    source_kind: SaveAuditSource::RetailImport,
                    ..Default::default()
                };
                SaveImportResult {
                    ok: true,
                    state: Some(state),
                    provenance: SaveProvenance {
                        format_id: R24_WSV.into(),
                        format_label: self.format_label().into(),
                        source_version: Some(1),
                        file_name: context.file_name.clone(),
                        ..Default::default()
                    },
                    audit: Some(audit),
                    ..Default::default()
                }
            }
            Err(error) => SaveImportResult::fail(error.to_string(), SaveIssueKind::InvalidField),
        }
    }
    fn export(&self, state: &SaveState, _context: &SaveExportContext) -> SaveExportResult {
        SaveExportResult {
            ok: true,
            payload: serialize_wsv(&from_save_state(state)).into_bytes(),
            source_version: Some(1),
            ..Default::default()
        }
    }
}

fn parse_wsv(text: &str) -> crate::Result<R24WsvDocument> {
    if text.len() > MAX_WSV_TEXT_BYTES
        || text
            .trim_start_matches('\u{feff}')
            .lines()
            .next()
            .map(str::trim)
            != Some("WOLFSAVE 1")
    {
        return Err(crate::Error::Invalid("R24 WSV header"));
    }
    let mut document = R24WsvDocument {
        hub: -1,
        bgm_volume: 70,
        ..Default::default()
    };
    let mut recognized = false;
    for line in text
        .trim_start_matches('\u{feff}')
        .replace("\r\n", "\n")
        .replace('\r', "\n")
        .lines()
        .skip(1)
    {
        let parts: Vec<_> = line.split_whitespace().collect();
        if parts.len() < 2 {
            continue;
        }
        match parts[0] {
            "event" => {
                document.event = parts[1]
                    .parse()
                    .map_err(|_| crate::Error::Invalid("R24 event"))?;
                document.has_event = true;
                recognized = true;
            }
            "pc" => {
                document.pc = parts[1]
                    .parse()
                    .map_err(|_| crate::Error::Invalid("R24 pc"))?;
                recognized = true;
            }
            "hub" => {
                document.hub = parts[1]
                    .parse()
                    .map_err(|_| crate::Error::Invalid("R24 hub"))?;
                recognized = true;
            }
            "rounds" => {
                document.rounds = parts[1]
                    .parse()
                    .map_err(|_| crate::Error::Invalid("R24 rounds"))?;
                recognized = true;
            }
            "play" => {
                document.play_seconds = parts[1].parse::<i32>().unwrap_or(0).max(0);
                recognized = true;
            }
            "scene" => {
                document.scene = parts[1]
                    .parse()
                    .map_err(|_| crate::Error::Invalid("R24 scene"))?;
                recognized = true;
            }
            "bgmvol" => {
                document.bgm_volume = parts[1].parse::<i32>().unwrap_or(70).clamp(0, 100);
                recognized = true;
            }
            "time" if parts.len() >= 3 => {
                document.time = format!("{} {}", parts[1], parts[2]);
                recognized = true;
            }
            "created" if parts.len() >= 3 => {
                document.created = format!("{} {}", parts[1], parts[2]);
                recognized = true;
            }
            "bgm" => {
                document.bgm = decode_b64_utf8(parts[1])?;
                recognized = true;
            }
            "db" if parts.len() >= 3 => {
                document
                    .db
                    .insert(parts[1].into(), decode_b64_utf8(parts[2])?);
                recognized = true;
            }
            "s" if parts.len() >= 3 => {
                document.strings.insert(
                    parts[1]
                        .parse()
                        .map_err(|_| crate::Error::Invalid("R24 string key"))?,
                    decode_b64_utf8(parts[2])?,
                );
                recognized = true;
            }
            "n" if parts.len() >= 3 => {
                document.numbers.insert(
                    parts[1]
                        .parse()
                        .map_err(|_| crate::Error::Invalid("R24 number key"))?,
                    parts[2]
                        .parse()
                        .map_err(|_| crate::Error::Invalid("R24 number value"))?,
                );
                recognized = true;
            }
            "sv" if parts.len() >= 3 => {
                document.sv.insert(
                    parts[1]
                        .parse()
                        .map_err(|_| crate::Error::Invalid("R24 self key"))?,
                    parts[2]
                        .parse()
                        .map_err(|_| crate::Error::Invalid("R24 self value"))?,
                );
                recognized = true;
            }
            "title" => {
                document.title = decode_b64_utf8(parts[1]).unwrap_or_default();
            }
            _ => {}
        }
    }
    if !recognized {
        return Err(crate::Error::Invalid("R24 has no save data"));
    }
    Ok(document)
}

fn serialize_wsv(document: &R24WsvDocument) -> String {
    let time = if document.time.is_empty() {
        "1970-01-01 00:00:00"
    } else {
        &document.time
    };
    let created = if document.created.is_empty() {
        time
    } else {
        &document.created
    };
    let mut output = format!("WOLFSAVE 1\nevent {}\npc {}\nhub {}\nrounds {}\ntime {time}\nplay {}\ncreated {created}\nscene {}\n", document.event, document.pc, document.hub, document.rounds, document.play_seconds.max(0), document.scene);
    for (key, value) in &document.db {
        if !key.is_empty() && !key.contains(' ') {
            output.push_str(&format!("db {key} {}\n", encode_b64(value.as_bytes())));
        }
    }
    if !document.bgm.is_empty() {
        output.push_str(&format!(
            "bgm {}\nbgmvol {}\n",
            encode_b64(document.bgm.as_bytes()),
            document.bgm_volume.clamp(0, 100)
        ));
    }
    for (key, value) in &document.sv {
        output.push_str(&format!("sv {key} {value}\n"));
    }
    for (key, value) in &document.numbers {
        output.push_str(&format!("n {key} {value}\n"));
    }
    for (key, value) in &document.strings {
        if !value.is_empty() {
            output.push_str(&format!("s {key} {}\n", encode_b64(value.as_bytes())));
        }
    }
    output
}

fn parse_envelope(text: &str, header: &str, max_bytes: usize) -> crate::Result<(i32, String)> {
    let parts: Vec<_> = text
        .trim_start_matches('\u{feff}')
        .split_whitespace()
        .collect();
    if parts.len() != 4 || parts[0] != header {
        return Err(crate::Error::Invalid("R24 envelope header"));
    }
    let slot = parts[1]
        .parse::<i32>()
        .map_err(|_| crate::Error::Invalid("R24 slot"))?;
    if slot <= 0 {
        return Err(crate::Error::Invalid("R24 slot"));
    }
    let expected =
        u32::from_str_radix(parts[2], 16).map_err(|_| crate::Error::Invalid("R24 CRC"))?;
    let compressed = decode_b64(parts[3].as_bytes())?;
    if crc32(&compressed) != expected {
        return Err(crate::Error::Checksum);
    }
    let body = String::from_utf8(R24WsvSaveAdapter::decompress_gzip_bounded(
        &compressed,
        max_bytes,
    )?)
    .map_err(|_| crate::Error::Encoding)?;
    Ok((slot, body))
}
fn serialize_envelope(
    header: &str,
    slot: i32,
    body: &str,
    max_bytes: usize,
) -> crate::Result<String> {
    let compressed = R24WsvSaveAdapter::compress_gzip(body.as_bytes())?;
    if body.len() > max_bytes {
        return Err(crate::Error::Limit(max_bytes));
    }
    Ok(format!(
        "{header} {slot} {:08x} {}",
        crc32(&compressed),
        encode_b64(&compressed)
    ))
}
fn serialize_envelope_with_count(
    header: &str,
    count: usize,
    body: &str,
    max_bytes: usize,
) -> crate::Result<String> {
    let compressed = R24WsvSaveAdapter::compress_gzip(body.as_bytes())?;
    if body.len() > max_bytes {
        return Err(crate::Error::Limit(max_bytes));
    }
    Ok(format!(
        "{header} {count} {:08x} {}",
        crc32(&compressed),
        encode_b64(&compressed)
    ))
}
fn parse_b1(text: &str) -> crate::Result<R24BundleDocument> {
    let parts: Vec<_> = text
        .trim_start_matches('\u{feff}')
        .split_whitespace()
        .collect();
    if parts.len() != 4 || parts[0] != "WOLFSAVE-B1" {
        return Err(crate::Error::Invalid("R24 B1 header"));
    }
    let count = parts[1]
        .parse::<usize>()
        .map_err(|_| crate::Error::Invalid("R24 bundle count"))?;
    let expected =
        u32::from_str_radix(parts[2], 16).map_err(|_| crate::Error::Invalid("R24 CRC"))?;
    let compressed = decode_b64(parts[3].as_bytes())?;
    if crc32(&compressed) != expected {
        return Err(crate::Error::Checksum);
    }
    let body = String::from_utf8(R24WsvSaveAdapter::decompress_gzip_bounded(
        &compressed,
        MAX_BUNDLE_DECOMPRESSED_BYTES,
    )?)
    .map_err(|_| crate::Error::Encoding)?;
    let mut result = R24BundleDocument {
        declared_count: count,
        crc32_hex: format!("{expected:08x}"),
        ..Default::default()
    };
    let mut current: Option<i32> = None;
    let mut lines = String::new();
    for line in body.lines().skip(1) {
        if let Some(slot) = line.strip_prefix("=slot ") {
            if let Some(slot_num) = current.take() {
                if slot_num == 0 {
                    result.skipped_slot_zero = true;
                    result.skipped_slots.push(0);
                } else {
                    result.slots.insert(slot_num, parse_wsv(&lines)?);
                }
            }
            current = Some(
                slot.parse()
                    .map_err(|_| crate::Error::Invalid("R24 slot header"))?,
            );
            lines.clear();
        } else if current.is_some() {
            lines.push_str(line);
            lines.push('\n');
        }
    }
    if let Some(slot_num) = current {
        if slot_num == 0 {
            result.skipped_slot_zero = true;
            result.skipped_slots.push(0);
        } else {
            result.slots.insert(slot_num, parse_wsv(&lines)?);
        }
    }
    if result.slots.is_empty() {
        return Err(crate::Error::Invalid("R24 bundle has no manual slots"));
    }
    if count != result.slots.len() && !(result.skipped_slot_zero && count == result.slots.len() + 1)
    {
        return Err(crate::Error::Invalid("R24 bundle count"));
    }
    Ok(result)
}

fn from_save_state(state: &SaveState) -> R24WsvDocument {
    let hour = state.vars.get(4).copied().unwrap_or(0);
    let v62 = state.vars.get(62).copied().unwrap_or(0);
    let v64 = state.vars.get(64).copied().unwrap_or(0);
    let hub = if (5..=16).contains(&hour) { 251 } else { 245 };
    let mut document = R24WsvDocument {
        event: hub,
        has_event: true,
        hub,
        play_seconds: (state.play_frames.max(0) / 60).min(i32::MAX as i64) as i32,
        scene: if v62 >= 1 {
            2
        } else if v64 == 1 {
            1
        } else {
            0
        },
        time: "1970-01-01 00:00:00".into(),
        created: "1970-01-01 00:00:00".into(),
        bgm_volume: 70,
        ..Default::default()
    };
    for (id, value) in state.vars.iter().enumerate().take(65_536) {
        if *value != 0 {
            document.numbers.insert(VAR_BASE + id as i32, *value);
        }
    }
    for (id, value) in state.sys_vars.iter().enumerate().take(65_536) {
        if *value != 0 {
            document.numbers.insert(SYS_BASE + id as i32, *value);
        }
    }
    for (id, value) in state.str_vars.iter().enumerate().take(65_536) {
        if !value.is_empty() {
            document.strings.insert(STR_BASE + id as i32, value.clone());
        }
    }
    for (id, value) in state.sys_str_vars.iter().enumerate().take(65_536) {
        if !value.is_empty() {
            document
                .strings
                .insert(SYS_BASE + SYS_STR_OFFSET + id as i32, value.clone());
        }
    }
    if let Some(audio) = state
        .audio
        .iter()
        .find(|audio| (audio.channel == 0 || audio.channel == 1) && !audio.file.is_empty())
    {
        document.bgm = audio.file.replace('\\', "/");
        document.bgm_volume = audio.volume.clamp(0, 100);
    }
    document
}
fn to_save_state(document: &R24WsvDocument, context: &SaveImportContext) -> SaveState {
    let mut state = SaveState {
        play_frames: document.play_seconds.max(0) as i64 * 60,
        map_id: context.map_id,
        map_file: context.map_file.clone(),
        vars: vec![0; 800],
        source_format: Some(R24_WSV.into()),
        source_version: Some(1),
        ..Default::default()
    };
    for (key, value) in &document.numbers {
        if (VAR_BASE..VAR_BASE + 65_536).contains(key) {
            let id = (*key - VAR_BASE) as usize;
            if id >= state.vars.len() {
                state.vars.resize(id + 1, 0);
            }
            state.vars[id] = *value;
        } else if (SYS_BASE..SYS_BASE + 65_536).contains(key) {
            let id = (*key - SYS_BASE) as usize;
            if id >= state.sys_vars.len() {
                state.sys_vars.resize(id + 1, 0);
            }
            state.sys_vars[id] = *value;
        }
    }
    for (key, value) in &document.strings {
        if (STR_BASE..STR_BASE + 65_536).contains(key) {
            let id = (*key - STR_BASE) as usize;
            if id >= state.str_vars.len() {
                state.str_vars.resize(id + 1, String::new());
            }
            state.str_vars[id] = value.clone();
        } else if (SYS_BASE + SYS_STR_OFFSET..SYS_BASE + SYS_STR_OFFSET + 65_536).contains(key) {
            let id = (*key - SYS_BASE - SYS_STR_OFFSET) as usize;
            if id >= state.sys_str_vars.len() {
                state.sys_str_vars.resize(id + 1, String::new());
            }
            state.sys_str_vars[id] = value.clone();
        }
    }
    if !document.bgm.is_empty() {
        state.audio.push(SavedAudio {
            channel: 0,
            file: document.bgm.clone(),
            volume: document.bgm_volume,
            ..Default::default()
        });
    }
    state
}
fn encode_b64(bytes: &[u8]) -> String {
    let mut output = String::new();
    const BASE64_CHARS: &[u8] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    for chunk in bytes.chunks(3) {
        let n = (chunk[0] as u32) << 16
            | (chunk.get(1).copied().unwrap_or(0) as u32) << 8
            | chunk.get(2).copied().unwrap_or(0) as u32;
        output.push(BASE64_CHARS[(n >> 18 & 63) as usize] as char);
        output.push(BASE64_CHARS[(n >> 12 & 63) as usize] as char);
        output.push(if chunk.len() > 1 {
            BASE64_CHARS[(n >> 6 & 63) as usize] as char
        } else {
            '='
        });
        output.push(if chunk.len() > 2 {
            BASE64_CHARS[(n & 63) as usize] as char
        } else {
            '='
        });
    }
    output
}
fn decode_b64_utf8(text: &str) -> crate::Result<String> {
    if text.is_empty() {
        return Ok(String::new());
    }
    String::from_utf8(decode_b64(text.as_bytes())?).map_err(|_| crate::Error::Invalid("R24 UTF-8"))
}

fn decode_b64(bytes: &[u8]) -> crate::Result<Vec<u8>> {
    if bytes.is_empty() || !bytes.len().is_multiple_of(4) {
        return Err(crate::Error::Invalid("base64"));
    }
    const BASE64_CHARS: &[u8] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    let mut out = Vec::new();
    for chunk in bytes.chunks_exact(4) {
        let mut value = [0u32; 4];
        for i in 0..4 {
            value[i] = if chunk[i] == b'=' {
                0
            } else {
                BASE64_CHARS
                    .iter()
                    .position(|candidate| *candidate == chunk[i])
                    .ok_or(crate::Error::Invalid("base64"))? as u32
            };
        }
        let n = value[0] << 18 | value[1] << 12 | value[2] << 6 | value[3];
        out.push((n >> 16) as u8);
        if chunk[2] != b'=' {
            out.push((n >> 8) as u8);
        }
        if chunk[3] != b'=' {
            out.push(n as u8);
        }
    }
    Ok(out)
}

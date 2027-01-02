use crate::zip_reader::is_safe_archive_entry_path;
use crate::{Error, Result};
use encoding_rs::{EUC_KR, GBK, SHIFT_JIS};
use std::collections::BTreeMap;

const ASSET_DIRS: &[&str] = &[
    "systemgraphic",
    "hword",
    "systemfile",
    "picture",
    "dlc_data",
    "cg",
    "hscene",
    "cutin",
    "1.4.0",
    "kagura",
    "charachip",
    "ficon",
    "battleeffect",
    "enemygraphic",
    "mapchip",
    "bgm",
    "bgs",
    "se",
    "sound",
    "movie",
    "hair",
    "basicdata",
    "mapdata",
    "japanese",
    "english",
    "chinese",
    "korean",
    "thai",
    "spanish",
    "french",
    "russian",
    "german",
    "succubus",
];
const LANGUAGES: &[&str] = &[
    "chinese",
    "korean",
    "thai",
    "spanish",
    "french",
    "russian",
    "german",
    "vietnamese",
    "portuguese",
    "italian",
    "indonesian",
];
pub(super) const TEXTURES: &[&str] = &["png", "jpg", "jpeg", "bmp", "webp"];
pub(super) const AUDIO: &[&str] = &["ogg", "mp3", "wav"];
pub(super) const FONTS: &[&str] = &["ttf", "otf"];

pub(super) fn leaf(path: &str) -> &str {
    path.rsplit('/').next().unwrap_or_default()
}

pub(super) fn extension(path: &str) -> &str {
    leaf(path).rsplit_once('.').map_or("", |(_, suffix)| suffix)
}

pub(super) fn stem(path: &str) -> &str {
    path.rsplit_once('.')
        .filter(|(_, suffix)| !suffix.contains('/'))
        .map_or(path, |(base, _)| base)
}

pub(super) fn ignored(path: &str) -> bool {
    let name = leaf(path);
    path.split('/')
        .next()
        .is_some_and(|top| top.eq_ignore_ascii_case("__macosx"))
        || name.starts_with("._")
        || matches!(
            name.to_ascii_lowercase().as_str(),
            ".ds_store" | "thumbs.db" | "desktop.ini"
        )
}

pub(super) fn strip_data(lower: &str) -> &str {
    if lower == "data" {
        ""
    } else {
        lower.strip_prefix("data/").unwrap_or(lower)
    }
}

pub fn normalize_logical_path(path: &str) -> String {
    if path.contains(['\0', '\r', '\n', ':']) {
        return String::new();
    }
    let slashed = path.replace('\\', "/");
    let mut parts = Vec::new();
    for part in slashed.trim().trim_start_matches("./").split('/') {
        if matches!(part, "." | "..") {
            return String::new();
        }
        if !part.is_empty() {
            parts.push(part);
        }
    }
    strip_data(&parts.join("/").to_lowercase()).into()
}

pub(super) fn script(key: &str) -> bool {
    (key.starts_with("mapdata/") && key.ends_with(".mps"))
        || matches!(
            key.strip_prefix("basicdata/").unwrap_or(key),
            "commonevent.dat"
                | "database.dat"
                | "cdatabase.dat"
                | "sysdatabase.dat"
                | "tilesetdata.dat"
                | "database.project"
                | "cdatabase.project"
                | "sysdatabase.project"
        )
}

pub fn is_script_override_path(path: &str) -> bool {
    script(&normalize_logical_path(path))
}

fn script_hint(key: &str) -> bool {
    script(key)
        || key.ends_with(".wolf")
        || (key.ends_with(".dat") && (key.starts_with("basicdata/") || !key.contains('/')))
}

pub fn decode_text_bytes(bytes: &[u8]) -> String {
    decode_text_with_fallbacks(bytes, &[SHIFT_JIS, GBK, EUC_KR])
}

pub fn decode_text_with_fallbacks(
    bytes: &[u8],
    fallbacks: &[&'static encoding_rs::Encoding],
) -> String {
    let bytes = bytes.strip_prefix(b"\xef\xbb\xbf").unwrap_or(bytes);
    let decoded = std::str::from_utf8(bytes)
        .map(std::borrow::Cow::Borrowed)
        .unwrap_or_else(|_| {
            fallbacks
                .iter()
                .find_map(|encoding| {
                    encoding.decode_without_bom_handling_and_without_replacement(bytes)
                })
                .unwrap_or_else(|| SHIFT_JIS.decode_without_bom_handling(bytes).0)
        });
    decoded.replace("\r\n", "\n").replace('\r', "\n")
}

fn save(name: &str) -> bool {
    matches!(extension(name), "sav" | "rpgsave")
        || matches!(name, "system.json" | "hbox_localstorage.json")
        || (name.ends_with(".json") && (name.starts_with("save_") || name.starts_with("slot_")))
}

pub(super) fn strip_wrappers(paths: &mut [&str]) {
    for _ in 0..3 {
        let Some((top, _)) = paths.first().and_then(|path| path.split_once('/')) else {
            break;
        };
        let folded = top.to_lowercase();
        if folded == "data"
            || ASSET_DIRS.contains(&folded.as_str())
            || !paths.iter().all(|path| {
                path.split_once('/')
                    .is_some_and(|(prefix, _)| prefix.to_lowercase() == folded)
            })
        {
            break;
        }
        for path in paths.iter_mut() {
            *path = path.split_once('/').unwrap().1;
        }
    }
}

pub(super) fn patch_root(path: &str) -> Option<&str> {
    let mut prefix = 0;
    for part in path.split('/') {
        if prefix + part.len() == path.len() {
            break;
        }
        if part.eq_ignore_ascii_case("data") {
            return Some(&path[..prefix.saturating_sub(1)]);
        }
        prefix += part.len() + 1;
    }
    None
}

pub fn detect_nested_patch_data_dirs(paths: &[&str]) -> Vec<String> {
    let mut roots = BTreeMap::new();
    for prefix in paths.iter().filter_map(|path| patch_root(path)) {
        roots.entry(prefix.to_lowercase()).or_insert(prefix);
    }
    if roots.len() < 2 {
        return Vec::new();
    }
    roots.remove("");
    roots.into_values().map(String::from).collect()
}

#[derive(Debug, Default, Clone)]
pub struct ModZipInspectionResult {
    pub is_mod_zip: bool,
    pub has_save_signature: bool,
    pub has_mod_signature: bool,
    pub has_script_changes: bool,
    pub is_likely_language_pack: bool,
    pub entry_count: usize,
    pub font_names: Vec<String>,
    pub nested_patch_dirs: Vec<String>,
}

pub(super) fn inspect(paths: &[&str]) -> Result<ModZipInspectionResult> {
    if paths.is_empty() {
        return Err(Error::Invalid("empty mod"));
    }
    let mut info = ModZipInspectionResult {
        entry_count: paths.len(),
        nested_patch_dirs: detect_nested_patch_data_dirs(paths),
        ..Default::default()
    };
    let (mut basic, mut maps, mut story, mut language) = (false, false, false, false);
    for path in paths {
        if !is_safe_archive_entry_path(path) {
            return Err(Error::Invalid("mod path"));
        }
        let lower = path.to_lowercase();
        let key = strip_data(&lower);
        let name = leaf(key);
        basic |= name == "basicdata.wolf";
        maps |= name == "mapdata.wolf";
        story |= name == "story.ini";
        info.has_save_signature |= save(name);
        info.has_script_changes |= script_hint(key);
        if FONTS.contains(&extension(name)) && info.font_names.len() < 8 {
            info.font_names.push(name.into());
        }
        info.has_mod_signature |= matches!(name, "commonevent.dat" | "database.dat" | "game.dat");
        if let Some((top, _)) = key.split_once('/') {
            language |= LANGUAGES.contains(&top);
            info.has_mod_signature |= ASSET_DIRS.contains(&top);
        }
    }
    let font = !info.font_names.is_empty();
    info.has_mod_signature |= story || font || info.has_script_changes;
    info.is_mod_zip = info.has_mod_signature && !info.has_save_signature;
    info.is_likely_language_pack =
        !maps && (story || (basic && (language || (font && paths.len() <= 8))));
    Ok(info)
}

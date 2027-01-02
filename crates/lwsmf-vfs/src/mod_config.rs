//! A corrupt config must not silently reactivate disabled mods or scripts.

use crate::{atomic_io, regular_io, Error, Result};
use serde::{Deserialize, Serialize};
use std::collections::{BTreeMap, HashSet};
use std::io::{ErrorKind, Write};
use std::path::Path;
use std::time::{SystemTime, UNIX_EPOCH};

pub const CONFIG_FILE_NAME: &str = "mods_config.json";
pub const SAFE_BOOT_MARKER: &str = ".booting";
pub const MAX_CONFIG_BYTES: usize = 1024 * 1024;
pub const CURRENT_SCHEMA_VERSION: i32 = 1;

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default)]
pub struct ModEntryDto {
    pub id: String,
    pub name: String,
    pub source_path: String,
    pub enabled: bool,
    pub order: i32,
    pub ignore_scripts: bool,
}

impl Default for ModEntryDto {
    fn default() -> Self {
        Self {
            id: String::new(),
            name: String::new(),
            source_path: String::new(),
            enabled: true,
            order: 0,
            ignore_scripts: false,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default)]
pub struct ModConfigFileDto {
    pub schema_version: i32,
    pub mods: Vec<ModEntryDto>,
}

impl Default for ModConfigFileDto {
    fn default() -> Self {
        Self {
            schema_version: CURRENT_SCHEMA_VERSION,
            mods: Vec::new(),
        }
    }
}

pub fn is_windows_reserved_name(name: &str) -> bool {
    let head = name
        .split('.')
        .next()
        .unwrap_or_default()
        .trim()
        .to_ascii_uppercase();
    matches!(head.as_str(), "CON" | "PRN" | "AUX" | "NUL")
        || matches!(
            head.as_bytes(),
            [b'C', b'O', b'M', b'1'..=b'9'] | [b'L', b'P', b'T', b'1'..=b'9']
        )
}

pub fn is_safe_relative_source_path(name: &str) -> bool {
    !name.is_empty()
        && name.trim() == name
        && !name.starts_with('.')
        && !name.ends_with('.')
        && !name.contains(['/', '\\', ':', '\0'])
        && !is_windows_reserved_name(name)
}

fn strip_zip(name: &str) -> &str {
    if name.to_ascii_lowercase().ends_with(".zip") {
        &name[..name.len() - 4]
    } else {
        name
    }
}

fn truncate_utf16(value: &str, limit: usize) -> String {
    let mut length = 0;
    value
        .chars()
        .take_while(|letter| {
            length += letter.len_utf16();
            length <= limit
        })
        .collect()
}

pub fn sanitize_mod_file_name(raw: &str, require_zip_extension: bool) -> String {
    let leaf = raw
        .rsplit(['/', '\\'])
        .next()
        .unwrap_or_default()
        .trim()
        .trim_end_matches('.');
    let stem = strip_zip(leaf);
    let extension = if stem != leaf || require_zip_extension {
        ".zip"
    } else {
        ""
    };
    let cleaned: String = stem
        .chars()
        .map(|letter| {
            if letter.is_control() || ":*?\"<>|".contains(letter) {
                '_'
            } else {
                letter
            }
        })
        .collect();
    let shortened = truncate_utf16(cleaned.trim().trim_matches('.'), 120 - extension.len());
    let result = shortened.trim_end_matches(['.', ' ']);
    let result = if result.trim().is_empty() || is_windows_reserved_name(result) {
        "mod"
    } else {
        result
    };
    format!("{result}{extension}")
}

pub fn make_mod_id(source: &str) -> String {
    let mut slug = String::new();
    for letter in strip_zip(source).to_lowercase().chars() {
        if letter.is_ascii_alphanumeric()
            || matches!(letter, '-' | '_')
            || (!letter.is_ascii() && !letter.is_control() && !letter.is_whitespace())
        {
            slug.push(letter);
        } else if !slug.is_empty() && !slug.ends_with('_') {
            slug.push('_');
        }
    }
    let id = slug.trim_matches('_');
    if id.is_empty() {
        "mod".into()
    } else {
        id.into()
    }
}

fn metadata(value: &str, limit: usize) -> String {
    let filtered: String = value
        .trim()
        .chars()
        .filter(|letter| !letter.is_control() && !matches!(letter, '/' | '\\'))
        .collect();
    truncate_utf16(&filtered, limit).trim().to_owned()
}

fn normalize_orders(entries: &mut [ModEntryDto]) {
    let count = entries.len();
    for (index, entry) in entries.iter_mut().enumerate() {
        entry.order = (count - index) as i32;
    }
}

pub fn sanitize(config: &ModConfigFileDto) -> ModConfigFileDto {
    let mut result = ModConfigFileDto::default();
    let mut sources = HashSet::new();
    let mut ids = HashSet::new();
    let mut suffixes = BTreeMap::new();
    for entry in &config.mods {
        let source = &entry.source_path;
        if !is_safe_relative_source_path(source) || !sources.insert(source.to_lowercase()) {
            continue;
        }
        let mut base = metadata(&entry.id, 128);
        if base.is_empty() {
            base = make_mod_id(source);
        }
        let mut id = base.clone();
        let suffix = suffixes.entry(base.to_lowercase()).or_insert(1);
        while !ids.insert(id.to_lowercase()) {
            *suffix += 1;
            id = format!("{base}_{suffix}");
        }
        let mut name = metadata(&entry.name, 256);
        if name.is_empty() {
            name = strip_zip(source).into();
        }
        result.mods.push(ModEntryDto {
            id,
            name,
            ..entry.clone()
        });
    }
    result.mods.sort_by_cached_key(|entry| {
        (
            std::cmp::Reverse(entry.order),
            entry.source_path.to_lowercase(),
        )
    });
    normalize_orders(&mut result.mods);
    result
}

fn timestamp() -> u128 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_millis()
}

fn backup_corrupt(mods_dir: &Path, bytes: &[u8]) -> Result<()> {
    let dir = regular_io::root(mods_dir)?;
    let backup = format!("{CONFIG_FILE_NAME}.corrupt.{}", timestamp());
    let mut file = dir.open_with(
        backup,
        cap_std::fs::OpenOptions::new().write(true).create_new(true),
    )?;
    file.write_all(bytes)?;
    file.sync_all()?;
    Ok(())
}

pub fn load(mods_dir: &Path) -> Result<ModConfigFileDto> {
    load_config(mods_dir, true)
}

pub fn load_read_only(mods_dir: &Path) -> Result<ModConfigFileDto> {
    load_config(mods_dir, false)
}

fn load_config(mods_dir: &Path, backup: bool) -> Result<ModConfigFileDto> {
    let bytes = match atomic_io::retry(&[15, 45, 75], || {
        regular_io::read_all_bytes_bounded(mods_dir, Path::new(CONFIG_FILE_NAME), MAX_CONFIG_BYTES)
    }) {
        Err(Error::Io(ErrorKind::NotFound)) => return Ok(ModConfigFileDto::default()),
        result => result?,
    };
    let raw = bytes.strip_prefix(b"\xef\xbb\xbf").unwrap_or(&bytes);
    match serde_json::from_slice(raw) {
        Ok(config) => Ok(sanitize(&config)),
        Err(_) => {
            if backup {
                let _ = backup_corrupt(mods_dir, &bytes);
            }
            Err(Error::Invalid("mod config"))
        }
    }
}

pub fn save(mods_dir: &Path, config: &ModConfigFileDto) -> Result<()> {
    let mut bytes =
        serde_json::to_vec_pretty(&sanitize(config)).map_err(|_| Error::Invalid("mod config"))?;
    bytes.push(b'\n');
    if bytes.len() > MAX_CONFIG_BYTES {
        return Err(Error::Limit("mod config"));
    }
    std::fs::create_dir_all(mods_dir)?;
    atomic_io::write_bytes(mods_dir, Path::new(CONFIG_FILE_NAME), &bytes)
}

pub fn sync_with_directory(
    mods_dir: &Path,
    existing: Option<&ModConfigFileDto>,
) -> Result<ModConfigFileDto> {
    let root = match regular_io::root(mods_dir) {
        Err(Error::Io(ErrorKind::NotFound)) => return Ok(ModConfigFileDto::default()),
        result => result?,
    };
    let (mut config, corrupt) = match existing
        .map(sanitize)
        .map(Ok)
        .unwrap_or_else(|| load(mods_dir))
    {
        Err(Error::Invalid("mod config") | Error::Limit(_)) => (ModConfigFileDto::default(), true),
        result => (result?, false),
    };
    let mut disk = BTreeMap::new();
    for item in root.entries()? {
        let item = item?;
        let Ok(name) = item.file_name().into_string() else {
            continue;
        };
        if !is_safe_relative_source_path(&name) {
            continue;
        }
        let key = name.to_lowercase();
        let path = Path::new(&name);
        if regular_io::child_dir(&root, path).is_ok()
            || (key.ends_with(".zip") && regular_io::check_target(&root, path).unwrap_or(false))
        {
            disk.insert(key, name);
        }
    }
    config.mods.retain_mut(|entry| {
        if let Some(actual) = disk.remove(&entry.source_path.to_lowercase()) {
            entry.source_path = actual;
            true
        } else {
            false
        }
    });
    config
        .mods
        .extend(disk.into_values().map(|source_path| ModEntryDto {
            source_path,
            enabled: !corrupt,
            ignore_scripts: corrupt,
            ..Default::default()
        }));
    normalize_orders(&mut config.mods);
    Ok(sanitize(&config))
}

pub fn has_safe_boot_marker(mods_dir: &Path) -> Result<bool> {
    match regular_io::root(mods_dir) {
        Ok(dir) => regular_io::check_target(&dir, Path::new(SAFE_BOOT_MARKER)),
        Err(Error::Io(ErrorKind::NotFound)) => Ok(false),
        Err(err) => Err(err),
    }
}

fn marker_stamp() -> String {
    let now = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default();
    let seconds = now.as_secs();
    let mut days = seconds / 86400;
    let mut year = 1970u64;
    let february = loop {
        let leap =
            year.is_multiple_of(4) && (!year.is_multiple_of(100) || year.is_multiple_of(400));
        let length = if leap { 366 } else { 365 };
        if days < length {
            break if leap { 29 } else { 28 };
        }
        days -= length;
        year += 1;
    };
    let mut month = 1;
    for length in [31, february, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31] {
        if days < length {
            break;
        }
        days -= length;
        month += 1;
    }
    format!(
        "{year:04}-{month:02}-{:02}T{:02}:{:02}:{:02}.{:07}+00:00\n",
        days + 1,
        seconds / 3600 % 24,
        seconds / 60 % 60,
        seconds % 60,
        now.subsec_nanos() / 100
    )
}

pub fn write_safe_boot_marker(mods_dir: &Path) -> Result<()> {
    std::fs::create_dir_all(mods_dir)?;
    atomic_io::write_text(mods_dir, Path::new(SAFE_BOOT_MARKER), &marker_stamp())
}

pub fn clear_safe_boot_marker(mods_dir: &Path) -> Result<()> {
    let _locks = atomic_io::acquire_path_locks(&[&mods_dir.join(SAFE_BOOT_MARKER)]);
    if !has_safe_boot_marker(mods_dir)? {
        return Ok(());
    }
    let dir = regular_io::root(mods_dir)?;
    atomic_io::retry(&[20, 50, 100], || match dir.remove_file(SAFE_BOOT_MARKER) {
        Err(err) if err.kind() != ErrorKind::NotFound => Err(err.into()),
        _ => Ok(()),
    })?;
    atomic_io::sync_dir(&dir);
    Ok(())
}

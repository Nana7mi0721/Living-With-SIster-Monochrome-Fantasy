//! Layers are built privately, then indexed highest priority first. A failed
//! mount cannot publish half a layer or alter the winning script profile.

mod layer;
mod layout;

pub use layer::inspect_zip_archive;
pub use layout::{
    decode_text_bytes, decode_text_with_fallbacks, detect_nested_patch_data_dirs,
    is_script_override_path, normalize_logical_path, ModZipInspectionResult,
};

use crate::{mod_config, Error, Result, MAX_ENTRY_READ_BYTES};
use layer::{Layer, Record};
use layout::{extension, leaf, script, stem, AUDIO, FONTS, TEXTURES};
use lwsmf_format::common::safe_log_filename;
use sha2::{Digest, Sha256};
use std::collections::{BTreeMap, HashMap};
use std::path::Path;

#[derive(Clone, Copy)]
struct Id {
    rank: usize,
    index: usize,
}

#[derive(Debug)]
pub struct ModMountSummary {
    pub name: String,
    pub is_zip: bool,
    pub file_count: usize,
    pub winning_files: usize,
    pub overridden_count: usize,
    pub has_scripts: bool,
    pub effective_scripts: bool,
    pub inspection: ModZipInspectionResult,
}

#[derive(Debug)]
pub struct ModFontMatch {
    pub mod_name: String,
    pub logical_path: String,
    pub file_name: String,
    pub bytes: Vec<u8>,
}

#[derive(Debug, Default)]
pub struct Verification {
    pub entries: usize,
    pub bytes: u64,
    pub embedded_wolves: usize,
    pub script_profile_hash: String,
}

#[derive(Default)]
pub struct ModVfs {
    layers: Vec<Layer>,
    summaries: Vec<ModMountSummary>,
    files: BTreeMap<String, Id>,
    textures: HashMap<String, Id>,
    audio: HashMap<String, Id>,
    bare_textures: HashMap<String, Option<Id>>,
    fonts: Vec<Id>,
    wolf_bytes: usize,
}

fn font_token(name: &str) -> String {
    name.to_lowercase()
        .chars()
        .filter(|letter| !letter.is_whitespace() && !matches!(letter, '-' | '_' | ','))
        .collect()
}

fn source_name(path: &Path) -> String {
    safe_log_filename(&path.to_string_lossy(), "mod").to_owned()
}

impl ModVfs {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn mount_path(&mut self, path: &Path, ignore_scripts: bool) -> Result<()> {
        self.mount(path, source_name(path), None, ignore_scripts)
    }

    pub fn mount_patch(&mut self, path: &Path, patch: &str, ignore_scripts: bool) -> Result<()> {
        self.mount(path, source_name(path), Some(patch), ignore_scripts)
    }

    pub fn mount_config(
        &mut self,
        mods_dir: &Path,
        config: &mod_config::ModConfigFileDto,
        skip_all: bool,
    ) -> Result<()> {
        if skip_all {
            return Ok(());
        }
        let root = crate::regular_io::root(mods_dir)?;
        let mut pending = Vec::new();
        let mut used = self.wolf_bytes;
        for entry in mod_config::sanitize(config)
            .mods
            .into_iter()
            .filter(|entry| entry.enabled)
        {
            let layer = Layer::open(
                Some(&root),
                Path::new(&entry.source_path),
                entry.name,
                None,
                entry.ignore_scripts,
                used,
            )?;
            used += layer.wolf_bytes;
            pending.push((layer, entry.ignore_scripts));
        }
        for (layer, ignore_scripts) in pending {
            self.publish(layer, ignore_scripts);
        }
        Ok(())
    }

    fn mount(
        &mut self,
        path: &Path,
        name: String,
        patch: Option<&str>,
        ignore_scripts: bool,
    ) -> Result<()> {
        let layer = Layer::open(None, path, name, patch, ignore_scripts, self.wolf_bytes)?;
        self.publish(layer, ignore_scripts);
        Ok(())
    }

    fn publish(&mut self, layer: Layer, ignore_scripts: bool) {
        self.wolf_bytes += layer.wolf_bytes;
        let rank = self.layers.len();
        let mut winning_files = 0;
        let mut overridden_count = 0;
        for (index, record) in layer.records.iter().enumerate() {
            let id = Id { rank, index };
            let key = &record.key;
            let ext = extension(key);
            let base = stem(key);
            let exact = *self.files.entry(key.clone()).or_insert(id);
            if exact.rank == rank && exact.index != index {
                continue;
            }
            let winner = if TEXTURES.contains(&ext) {
                let bare = self
                    .bare_textures
                    .entry(leaf(base).into())
                    .or_insert(Some(id));
                if let Some(previous) = *bare {
                    if previous.rank == rank && stem(&layer.records[previous.index].key) != base {
                        *bare = None;
                    }
                }
                *self.textures.entry(base.into()).or_insert(id)
            } else if AUDIO.contains(&ext) {
                *self.audio.entry(base.into()).or_insert(id)
            } else {
                if FONTS.contains(&ext) {
                    self.fonts.push(id);
                }
                exact
            };
            if winner.rank == rank {
                winning_files += 1;
            } else {
                overridden_count += 1;
            }
        }
        self.summaries.push(ModMountSummary {
            name: layer.name.clone(),
            is_zip: layer.is_zip(),
            file_count: layer.records.len(),
            winning_files,
            overridden_count,
            has_scripts: layer.has_scripts,
            effective_scripts: layer.has_scripts && !ignore_scripts,
            inspection: layer.info.clone(),
        });
        self.layers.push(layer);
    }

    pub fn summaries(&self) -> &[ModMountSummary] {
        &self.summaries
    }
    pub fn file_count(&self) -> usize {
        self.files.len()
    }

    fn record(&self, id: Id) -> &Record {
        &self.layers[id.rank].records[id.index]
    }

    fn read(&self, id: Id, limit: usize) -> Result<Vec<u8>> {
        self.layers[id.rank].read(self.record(id), limit.min(MAX_ENTRY_READ_BYTES))
    }

    pub fn has_file(&self, path: &str) -> bool {
        self.files.contains_key(&normalize_logical_path(path))
    }

    pub fn has_dir(&self, path: &str) -> bool {
        let prefix = format!("{}/", normalize_logical_path(path));
        self.files
            .range(prefix.clone()..)
            .next()
            .is_some_and(|(key, _)| key.starts_with(&prefix))
    }

    pub fn list_logical_paths_with_prefix(&self, path: &str) -> Vec<&str> {
        let mut prefix = normalize_logical_path(path);
        if !prefix.is_empty() {
            prefix.push('/');
        }
        self.files
            .range(prefix.clone()..)
            .map(|(key, _)| key.as_str())
            .take_while(|key| key.starts_with(&prefix))
            .collect()
    }

    pub fn entry_size(&self, path: &str) -> Option<u64> {
        self.files
            .get(&normalize_logical_path(path))
            .map(|id| self.record(*id).size)
    }

    pub fn read_bytes(&self, path: &str) -> Result<Vec<u8>> {
        let id = self
            .files
            .get(&normalize_logical_path(path))
            .ok_or(lwsmf_format::Error::NotFound)?;
        self.read(*id, MAX_ENTRY_READ_BYTES)
    }

    pub fn read_text_file(&self, path: &str, max_bytes: usize) -> Result<String> {
        if path.chars().any(char::is_control) {
            return Err(Error::Invalid("text path"));
        }
        let id = self
            .files
            .get(&normalize_logical_path(path))
            .ok_or(lwsmf_format::Error::NotFound)?;
        let limit = if max_bytes == 0 {
            MAX_ENTRY_READ_BYTES
        } else {
            max_bytes
        };
        Ok(decode_text_bytes(&self.read(*id, limit)?))
    }

    fn media(&self, key: &str, extensions: &[&str], index: &HashMap<String, Id>) -> Option<Id> {
        let has_extension = extensions.contains(&extension(key));
        let base = if has_extension { stem(key) } else { key };
        let best = *index.get(base)?;
        if has_extension {
            if let Some(exact) = self.files.get(key).filter(|exact| exact.rank <= best.rank) {
                return Some(*exact);
            }
        }
        Some(best)
    }

    fn texture(&self, path: &str) -> Option<Id> {
        let key = normalize_logical_path(path);
        if key.is_empty() {
            return None;
        }
        if let Some(id) = self.media(&key, TEXTURES, &self.textures) {
            return Some(id);
        }
        if key.starts_with("picture/word_effect") {
            if let Some(id) = self.media(&format!("hword/{}", leaf(&key)), TEXTURES, &self.textures)
            {
                return Some(id);
            }
        }
        let base = if TEXTURES.contains(&extension(&key)) {
            stem(&key)
        } else {
            &key
        };
        *self.bare_textures.get(leaf(base))?
    }

    pub fn resolve_texture_key(&self, path: &str) -> Option<&str> {
        Some(&self.record(self.texture(path)?).key)
    }

    pub fn resolve_audio_key(&self, path: &str) -> Option<&str> {
        let id = self.media(&normalize_logical_path(path), AUDIO, &self.audio)?;
        Some(&self.record(id).key)
    }

    pub fn find_primary_font(&self, preferred: Option<&str>) -> Result<Option<ModFontMatch>> {
        let target = font_token(preferred.unwrap_or_default());
        let mut prefix = None;
        let mut primary = None;
        let mut best = None;
        for &id in &self.fonts {
            let key = self.record(id).key.as_str();
            let priority = (id.rank, key.matches('/').count(), key);
            if best.is_none_or(|current| priority < current) {
                primary = Some(id);
                best = Some(priority);
            }
            if !target.is_empty() {
                let token = font_token(stem(leaf(key)));
                if token == target {
                    prefix = Some(id);
                    break;
                }
                if token.starts_with(&target) || target.starts_with(&token) {
                    prefix.get_or_insert(id);
                }
            }
        }
        let Some(id) = prefix.or(primary) else {
            return Ok(None);
        };
        let bytes = self.read(id, MAX_ENTRY_READ_BYTES)?;
        if bytes.is_empty() {
            return Ok(None);
        }
        let key = &self.record(id).key;
        Ok(Some(ModFontMatch {
            mod_name: self.layers[id.rank].name.clone(),
            logical_path: key.clone(),
            file_name: leaf(key).to_owned(),
            bytes,
        }))
    }

    pub fn script_profile_hash(&self) -> Result<String> {
        let mut records: Vec<_> = self.files.iter().filter(|(key, _)| script(key)).collect();
        if records.is_empty() {
            return Ok(String::new());
        }
        records.sort_unstable_by(|(left, _), (right, _)| {
            left.encode_utf16().cmp(right.encode_utf16())
        });
        let mut profile = Sha256::new();
        profile.update(b"lwsmf-script-profile-v2\n");
        for (key, &id) in records {
            profile.update(key.as_bytes());
            profile.update([0]);
            profile.update(self.record(id).size.to_le_bytes());
            profile.update(Sha256::digest(self.read(id, MAX_ENTRY_READ_BYTES)?));
        }
        let digest = profile.finalize();
        Ok(format!(
            "{:016x}",
            u64::from_be_bytes(digest[..8].try_into().unwrap())
        ))
    }

    pub fn verify_all(&self) -> Result<Verification> {
        let mut result = Verification::default();
        for layer in &self.layers {
            result.embedded_wolves += layer.wolf_count();
            for record in &layer.records {
                result.bytes += layer.read(record, MAX_ENTRY_READ_BYTES)?.len() as u64;
                result.entries += 1;
            }
        }
        result.script_profile_hash = self.script_profile_hash()?;
        Ok(result)
    }
}

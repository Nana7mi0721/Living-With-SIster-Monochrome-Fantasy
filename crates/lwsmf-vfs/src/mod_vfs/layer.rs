use super::layout::{self, ModZipInspectionResult};
use crate::zip_reader::{is_safe_archive_entry_path, ZipReader};
use crate::{
    regular_io, Error, Result, MAX_EMBEDDED_WOLF_BYTES, MAX_ENTRY_READ_BYTES,
    MAX_NESTED_PATCH_TOTAL_BYTES, MAX_TOTAL_EMBEDDED_WOLF_BYTES, MAX_ZIP_ENTRIES,
};
use cap_std::fs::Dir;
use lwsmf_format::wolf_archive::WolfArchiveReader;
use std::collections::HashMap;
use std::io::Cursor;
use std::path::{Path, PathBuf};
use std::sync::Mutex;

enum Source {
    Loose(Dir),
    Zip(ZipReader),
}

enum Locator {
    Loose(PathBuf),
    Zip(usize),
    Wolf(usize, String),
}

pub(super) struct Record {
    pub key: String,
    pub size: u64,
    locator: Locator,
}

fn directory_files(root: &Dir) -> Result<Vec<Record>> {
    let mut items = Vec::new();
    let mut pending = vec![PathBuf::new()];
    let mut count = 0;
    while let Some(relative) = pending.pop() {
        let dir = regular_io::walk_dir(root, &relative, false)?;
        for entry in dir.entries()? {
            let name = entry?.file_name();
            let path = relative.join(&name);
            let key = path
                .to_str()
                .ok_or(Error::Invalid("mod filename"))?
                .replace('\\', "/");
            count += 1;
            if key.len() > 4096 || count > MAX_ZIP_ENTRIES {
                return Err(Error::Limit("mod directory"));
            }
            if !is_safe_archive_entry_path(&key) {
                return Err(Error::Invalid("mod path"));
            }
            if layout::ignored(&key) {
                continue;
            }
            let metadata = dir.symlink_metadata(&name)?;
            if metadata.is_dir() {
                pending.push(path);
            } else {
                if !regular_io::check_target(&dir, Path::new(&name))? {
                    return Err(Error::Invalid("missing mod file"));
                }
                items.push(Record {
                    key,
                    size: metadata.len(),
                    locator: Locator::Loose(path),
                });
            }
        }
    }
    Ok(items)
}

fn zip_files(zip: &ZipReader) -> Vec<Record> {
    zip.entries()
        .iter()
        .enumerate()
        .filter(|(_, entry)| !layout::ignored(&entry.name))
        .map(|(index, entry)| Record {
            key: entry.name.clone(),
            size: entry.size,
            locator: Locator::Zip(index),
        })
        .collect()
}

pub fn inspect_zip_archive(path: &Path) -> Result<ModZipInspectionResult> {
    let zip = ZipReader::open(path)?;
    let mut paths: Vec<_> = zip
        .entries()
        .iter()
        .map(|entry| entry.name.as_str())
        .filter(|name| !layout::ignored(name))
        .collect();
    layout::strip_wrappers(&mut paths);
    layout::inspect(&paths)
}

fn prepare(items: &mut Vec<Record>, patch: Option<&str>) -> Result<ModZipInspectionResult> {
    items.sort_by_cached_key(|item| item.key.to_lowercase());
    let mut paths: Vec<_> = items.iter().map(|item| item.key.as_str()).collect();
    layout::strip_wrappers(&mut paths);
    let info = layout::inspect(&paths)?;
    let selected = patch.map(|name| name.replace('\\', "/").to_lowercase());
    if let Some(name) = &selected {
        if !info
            .nested_patch_dirs
            .iter()
            .any(|prefix| prefix.to_lowercase() == *name)
        {
            return Err(Error::Invalid("nested patch"));
        }
    }
    let mut budgets = HashMap::new();
    let mut keys = Vec::with_capacity(paths.len());
    for (path, item) in paths.into_iter().zip(items.iter()) {
        let lower = path.to_lowercase();
        let prefix = layout::patch_root(&lower).unwrap_or("");
        if selected.as_ref().is_some_and(|name| name != prefix) {
            keys.push(String::new());
            continue;
        }
        if !prefix.is_empty() && !info.nested_patch_dirs.is_empty() {
            let remaining = budgets
                .entry(prefix.to_owned())
                .or_insert(MAX_NESTED_PATCH_TOTAL_BYTES as u64);
            *remaining = remaining
                .checked_sub(item.size)
                .ok_or(Error::Limit("nested patch"))?;
        }
        let key = if selected.is_some() {
            &lower[prefix.len() + 6..]
        } else {
            layout::strip_data(&lower)
        };
        keys.push(key.to_owned());
    }
    for (item, key) in items.iter_mut().zip(keys) {
        item.key = key;
    }
    items.retain(|item| !item.key.is_empty());
    if items.is_empty() {
        return Err(Error::Invalid("empty mod"));
    }
    Ok(info)
}

type Wolf = Mutex<WolfArchiveReader<Cursor<Vec<u8>>>>;

pub(super) struct Layer {
    source: Source,
    wolves: Vec<Wolf>,
    pub records: Vec<Record>,
    pub info: ModZipInspectionResult,
    pub wolf_bytes: usize,
    pub has_scripts: bool,
    pub name: String,
}

impl Layer {
    pub fn open(
        parent: Option<&Dir>,
        path: &Path,
        name: String,
        patch: Option<&str>,
        ignore_scripts: bool,
        used: usize,
    ) -> Result<Self> {
        let is_dir = match parent {
            Some(dir) => dir.symlink_metadata(path)?.is_dir(),
            None => std::fs::symlink_metadata(path)?.is_dir(),
        };
        let (source, mut items) = if is_dir {
            let dir = match parent {
                Some(dir) => regular_io::child_dir(dir, path)?,
                None => regular_io::root(path)?,
            };
            let items = directory_files(&dir)?;
            (Source::Loose(dir), items)
        } else if path
            .extension()
            .is_some_and(|ext| ext.eq_ignore_ascii_case("zip"))
        {
            let zip = match parent {
                Some(dir) => ZipReader::from_file(regular_io::open_relative(dir, path)?)?,
                None => ZipReader::open(path)?,
            };
            let items = zip_files(&zip);
            (Source::Zip(zip), items)
        } else {
            return Err(Error::Invalid("mod source"));
        };
        let info = prepare(&mut items, patch)?;
        let mut layer = Self {
            source,
            wolves: Vec::new(),
            records: Vec::new(),
            info,
            wolf_bytes: 0,
            has_scripts: false,
            name,
        };
        let mut archives = Vec::new();
        let mut remaining = (MAX_TOTAL_EMBEDDED_WOLF_BYTES - used) as u64;
        for item in items {
            if item.key.ends_with(".wolf") {
                if item.size == 0 || item.size > MAX_EMBEDDED_WOLF_BYTES as u64 {
                    return Err(Error::Limit("embedded archive"));
                }
                remaining = remaining
                    .checked_sub(item.size)
                    .ok_or(Error::Limit("embedded archives"))?;
                archives.push(item);
            } else {
                layer.register(item, ignore_scripts)?;
            }
        }
        for archive in archives {
            let budget = (MAX_TOTAL_EMBEDDED_WOLF_BYTES - used - layer.wolf_bytes)
                .min(MAX_EMBEDDED_WOLF_BYTES);
            let bytes = layer.read(&archive, budget)?;
            layer.wolf_bytes += bytes.len();
            let reader = WolfArchiveReader::from_reader(Cursor::new(bytes))?;
            let prefix = layout::stem(&archive.key);
            for entry in reader.entries() {
                if !is_safe_archive_entry_path(&entry.relative_path) {
                    return Err(Error::Invalid("embedded archive path"));
                }
                let key = format!(
                    "{prefix}/{}",
                    entry.relative_path.replace('\\', "/").to_lowercase()
                );
                layer.register(
                    Record {
                        key: layout::strip_data(&key).into(),
                        size: entry.data_size,
                        locator: Locator::Wolf(layer.wolves.len(), entry.relative_path.clone()),
                    },
                    ignore_scripts,
                )?;
            }
            layer.wolves.push(Mutex::new(reader));
        }
        Ok(layer)
    }

    pub fn is_zip(&self) -> bool {
        matches!(self.source, Source::Zip(_))
    }

    pub fn wolf_count(&self) -> usize {
        self.wolves.len()
    }

    fn register(&mut self, item: Record, ignore_scripts: bool) -> Result<()> {
        if layout::script(&item.key) {
            self.has_scripts = true;
            if ignore_scripts {
                return Ok(());
            }
        }
        if self.records.len() >= MAX_ZIP_ENTRIES || item.key.len() > 4096 {
            return Err(Error::Limit("mod index"));
        }
        if item.size > MAX_ENTRY_READ_BYTES as u64 {
            return Err(Error::Limit("mod entry"));
        }
        self.records.push(item);
        Ok(())
    }

    pub fn read(&self, record: &Record, limit: usize) -> Result<Vec<u8>> {
        if record.size > limit as u64 {
            return Err(Error::Limit("mod entry"));
        }
        let bytes = match (&self.source, &record.locator) {
            (Source::Loose(root), Locator::Loose(rel)) => regular_io::read_bounded(
                regular_io::open_relative(root, rel)?,
                record.size as usize,
            )?,
            (Source::Zip(zip), Locator::Zip(index)) => zip.read_bounded(*index, limit)?,
            (_, Locator::Wolf(index, name)) => self.wolves[*index]
                .lock()
                .map_err(|_| Error::Invalid("embedded archive"))?
                .read(name)?,
            _ => return Err(Error::Invalid("mod locator")),
        };
        if bytes.len() as u64 != record.size {
            return Err(Error::Invalid("changed mod entry size"));
        }
        Ok(bytes)
    }
}

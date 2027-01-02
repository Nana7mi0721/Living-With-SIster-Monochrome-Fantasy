//! A transaction holds process-local path stripes and a cross-process lease,
//! writes each replacement atomically, and restores every prior byte set when
//! a hook or replacement fails.

use crate::model::SaveState;
use crate::native_json::SaveCodec;
use fs4::fs_std::FileExt;
use lwsmf_vfs::atomic_io::{acquire_path_locks, write_bytes_coalesced};
use std::collections::{BTreeMap, BTreeSet};
use std::fs::{self, File, OpenOptions};
use std::hash::{DefaultHasher, Hash, Hasher};
use std::path::{Path, PathBuf};
use std::sync::{Mutex, MutexGuard};
use std::thread;
use std::time::Duration;

static DIR_STRIPES: [Mutex<()>; 64] = [const { Mutex::new(()) }; 64];

fn acquire_dir_locks(directories: &[PathBuf]) -> Vec<MutexGuard<'static, ()>> {
    let mut indices = BTreeSet::new();
    for directory in directories {
        let canonical = fs::canonicalize(directory)
            .or_else(|_| std::path::absolute(directory))
            .unwrap_or_else(|_| directory.clone());
        let mut hasher = DefaultHasher::new();
        #[cfg(windows)]
        let canonical = PathBuf::from(canonical.to_string_lossy().to_lowercase());
        canonical.hash(&mut hasher);
        indices.insert(hasher.finish() as usize % DIR_STRIPES.len());
    }
    indices
        .into_iter()
        .map(|index| {
            DIR_STRIPES[index]
                .lock()
                .unwrap_or_else(|err| err.into_inner())
        })
        .collect()
}

#[derive(Clone, Debug)]
struct PendingWrite {
    path: PathBuf,
    bytes: Vec<u8>,
    rotate_backup: bool,
}

pub struct SaveBatchTransaction {
    entries: Vec<PendingWrite>,
}
impl Default for SaveBatchTransaction {
    fn default() -> Self {
        Self::new()
    }
}
impl SaveBatchTransaction {
    pub fn new() -> Self {
        Self {
            entries: Vec::new(),
        }
    }
    pub fn stage_save<P: AsRef<Path>>(&mut self, path: P, state: &SaveState) -> crate::Result<()> {
        self.stage_save_inner(path.as_ref(), state)
    }
    fn stage_save_inner(&mut self, path: &Path, state: &SaveState) -> crate::Result<()> {
        self.stage_save_bytes_inner(path, &SaveCodec::to_bytes(state)?)
    }
    pub fn stage_save_bytes<P: AsRef<Path>>(&mut self, path: P, bytes: &[u8]) -> crate::Result<()> {
        self.stage_save_bytes_inner(path.as_ref(), bytes)
    }
    fn stage_save_bytes_inner(&mut self, path: &Path, bytes: &[u8]) -> crate::Result<()> {
        if bytes.is_empty() || bytes.len() > crate::contracts::MAX_SAVE_BYTES {
            return Err(crate::Error::Limit(crate::contracts::MAX_SAVE_BYTES));
        }
        self.stage_inner(path, bytes, true);
        Ok(())
    }
    pub fn stage_bytes<P: AsRef<Path>>(&mut self, path: P, bytes: &[u8]) -> crate::Result<()> {
        self.stage_bytes_inner(path.as_ref(), bytes)
    }
    fn stage_bytes_inner(&mut self, path: &Path, bytes: &[u8]) -> crate::Result<()> {
        if bytes.is_empty() {
            return Err(crate::Error::Invalid("empty transaction entry"));
        }
        self.stage_inner(path, bytes, false);
        Ok(())
    }
    fn stage_inner(&mut self, path: &Path, bytes: &[u8], rotate_backup: bool) {
        let path = fs::canonicalize(path.parent().unwrap_or_else(|| Path::new(".")))
            .unwrap_or_else(|_| {
                path.parent()
                    .unwrap_or_else(|| Path::new("."))
                    .to_path_buf()
            })
            .join(path.file_name().unwrap_or_default());
        if let Some(entry) = self.entries.iter_mut().find(|entry| entry.path == path) {
            entry.bytes = bytes.to_vec();
            entry.rotate_backup = rotate_backup;
        } else {
            self.entries.push(PendingWrite {
                path,
                bytes: bytes.to_vec(),
                rotate_backup,
            });
        }
    }
    pub fn commit(&mut self) -> crate::Result<()> {
        self.commit_with_hook(|_| Ok(()))
    }
    pub fn commit_with_hook<F>(&mut self, mut hook: F) -> crate::Result<()>
    where
        F: FnMut(&Path) -> crate::Result<()>,
    {
        if self.entries.is_empty() {
            return Ok(());
        }
        let directories: Vec<PathBuf> = self
            .entries
            .iter()
            .filter_map(|entry| entry.path.parent().map(Path::to_path_buf))
            .collect();
        let _dir_locks = acquire_dir_locks(&directories);
        let _leases = DirectoryLeases::acquire(&directories)?;
        let mut old = BTreeMap::new();
        for entry in &self.entries {
            if let Some(parent) = entry.path.parent() {
                fs::create_dir_all(parent)?;
            }
            if entry.path.is_file() {
                old.insert(entry.path.clone(), fs::read(&entry.path)?);
            }
            if entry.rotate_backup {
                let backup = backup_path(&entry.path);
                if backup.is_file() {
                    old.insert(backup.clone(), fs::read(backup)?);
                }
            }
        }
        let mut replacements: Vec<(PathBuf, Vec<u8>)> = Vec::new();
        for entry in &self.entries {
            hook(&entry.path)?;
            if entry.rotate_backup {
                if let Some(bytes) = old.get(&entry.path) {
                    replacements.push((backup_path(&entry.path), bytes.clone()));
                }
            }
            replacements.push((entry.path.clone(), entry.bytes.clone()));
        }
        let refs: Vec<(&Path, &[u8])> = replacements
            .iter()
            .map(|(path, bytes)| (path.as_path(), bytes.as_slice()))
            .collect();
        let root = common_root(&self.entries);
        if let Err(error) = write_bytes_coalesced(&root, &refs) {
            rollback(&old, &replacements);
            return Err(crate::Error::Transaction(error.to_string()));
        }
        self.entries.clear();
        Ok(())
    }
    pub fn recover_pending_transactions<P: AsRef<Path>>(path: P) -> crate::Result<()> {
        let path = path.as_ref();
        if !path.is_dir() {
            return Ok(());
        }
        for entry in fs::read_dir(path)? {
            let entry = entry?;
            let name = entry.file_name();
            let name = name.to_string_lossy();
            if name.starts_with(".lwsmf.") && name.ends_with(".tmp") && entry.path().is_file() {
                let _ = fs::remove_file(entry.path());
            }
        }
        Ok(())
    }
}

fn backup_path(path: &Path) -> PathBuf {
    let mut backup = path.as_os_str().to_os_string();
    backup.push(".bak");
    PathBuf::from(backup)
}
fn common_root(entries: &[PendingWrite]) -> PathBuf {
    entries
        .iter()
        .filter_map(|entry| entry.path.parent())
        .min_by_key(|path| path.components().count())
        .map(Path::to_path_buf)
        .unwrap_or_else(|| PathBuf::from("."))
}
fn rollback(old: &BTreeMap<PathBuf, Vec<u8>>, replacements: &[(PathBuf, Vec<u8>)]) {
    let paths = replacements
        .iter()
        .map(|(path, _)| path.as_path())
        .collect::<Vec<_>>();
    let _locks = acquire_path_locks(&paths);
    for (path, _) in replacements {
        if let Some(bytes) = old.get(path) {
            let _ = fs::write(path, bytes);
        } else {
            let _ = fs::remove_file(path);
        }
    }
}

struct DirectoryLeases {
    files: Vec<File>,
}
impl DirectoryLeases {
    fn acquire(directories: &[PathBuf]) -> crate::Result<Self> {
        let mut paths: Vec<_> = directories.iter().collect();
        paths.sort();
        paths.dedup();
        let mut files = Vec::new();
        for directory in paths {
            fs::create_dir_all(directory)?;
            let path = directory.join(".savebatch.lock");
            let file = OpenOptions::new()
                .create(true)
                .truncate(false)
                .read(true)
                .write(true)
                .open(path)?;
            let mut locked = false;
            for delay in [15, 45, 75, 150, 200] {
                match file.try_lock_exclusive() {
                    Ok(true) => {
                        locked = true;
                        break;
                    }
                    Ok(false) => {
                        std::thread::sleep(std::time::Duration::from_millis(delay));
                    }
                    Err(_) => thread::sleep(Duration::from_millis(delay)),
                }
            }
            if !locked {
                return Err(crate::Error::Transaction(
                    "save directory lock contention".into(),
                ));
            }
            files.push(file);
        }
        Ok(Self { files })
    }
}
impl Drop for DirectoryLeases {
    fn drop(&mut self) {
        for file in &self.files {
            let _ = FileExt::unlock(file);
        }
    }
}

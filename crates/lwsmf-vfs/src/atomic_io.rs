//! A synced sibling is published with one rename. Multi-path operations acquire
//! each stripe once in ascending order, independent of caller path order.

use crate::{regular_io, Error, Result};
use cap_std::fs::{Dir, OpenOptions};
use std::collections::{btree_map::Entry, BTreeMap, BTreeSet};
use std::hash::{BuildHasher, DefaultHasher, Hash, Hasher, RandomState};
use std::io::{ErrorKind, Write};
use std::path::Path;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Mutex, MutexGuard};
use std::time::Duration;

static STRIPES: [Mutex<()>; 64] = [const { Mutex::new(()) }; 64];
static NEXT_TEMP: AtomicU64 = AtomicU64::new(0);
const RETRY_MS: &[u64] = if cfg!(windows) {
    &[25, 50, 100, 150, 200]
} else {
    &[15, 45, 75]
};

fn stripe(path: &Path) -> usize {
    let absolute = std::path::absolute(path).unwrap_or_else(|_| path.to_owned());
    let mut hasher = DefaultHasher::new();
    #[cfg(windows)]
    let absolute = std::path::PathBuf::from(absolute.to_string_lossy().to_lowercase());
    absolute.hash(&mut hasher);
    hasher.finish() as usize % STRIPES.len()
}

#[must_use]
pub struct PathLocks {
    _guards: Vec<MutexGuard<'static, ()>>,
}

pub fn acquire_path_locks(paths: &[&Path]) -> PathLocks {
    lock_stripes(paths.iter().map(|path| stripe(path)).collect())
}

fn lock_stripes(indices: BTreeSet<usize>) -> PathLocks {
    PathLocks {
        _guards: indices
            .into_iter()
            .map(|index| STRIPES[index].lock().unwrap_or_else(|err| err.into_inner()))
            .collect(),
    }
}

pub(crate) fn retry<T>(delays: &[u64], mut operation: impl FnMut() -> Result<T>) -> Result<T> {
    for delay in delays {
        match operation() {
            Err(Error::Io(kind)) if kind != ErrorKind::NotFound => {
                std::thread::sleep(Duration::from_millis(*delay));
            }
            result => return result,
        }
    }
    operation()
}

pub(crate) fn sync_dir(dir: &Dir) {
    #[cfg(unix)]
    if let Ok(handle) = dir.try_clone() {
        let _ = handle.into_std_file().sync_all();
    }
    #[cfg(not(unix))]
    let _ = dir;
}

fn replace(parent: &Dir, leaf: &Path, bytes: &[u8]) -> Result<()> {
    let mut options = OpenOptions::new();
    options.write(true).create_new(true);
    #[cfg(unix)]
    {
        use cap_std::fs::OpenOptionsExt;
        options.mode(0o600);
    }
    for _ in 0..64 {
        let counter = NEXT_TEMP.fetch_add(1, Ordering::Relaxed);
        let nonce = RandomState::new().hash_one(counter);
        let temp = format!(".lwsmf.{}.{nonce}.tmp", std::process::id());
        if leaf == Path::new(&temp) {
            continue;
        }
        let mut file = match parent.open_with(&temp, &options) {
            Err(err) if err.kind() == ErrorKind::AlreadyExists => continue,
            result => result?,
        };
        let written = file.write_all(bytes).and_then(|()| file.sync_all());
        drop(file);
        let published = written.map_err(Error::from).and_then(|()| {
            retry(RETRY_MS, || {
                regular_io::check_target(parent, leaf)?;
                if !regular_io::check_target(parent, Path::new(&temp))? {
                    return Err(Error::Invalid("missing temporary file"));
                }
                parent.rename(&temp, parent, leaf)?;
                Ok(())
            })
        });
        if published.is_err() {
            let _ = parent.remove_file(&temp);
        }
        return published;
    }
    Err(Error::Io(ErrorKind::AlreadyExists))
}

pub fn write_bytes(verified_root: &Path, path: &Path, bytes: &[u8]) -> Result<()> {
    write_bytes_coalesced(verified_root, &[(path, bytes)])
}

/// Each replacement is atomic, not the batch. Earlier renames still need a
/// directory sync if a later write fails.
pub fn write_bytes_coalesced(verified_root: &Path, items: &[(&Path, &[u8])]) -> Result<()> {
    if items.is_empty() {
        return Ok(());
    }
    let mut targets = Vec::with_capacity(items.len());
    let mut indices = BTreeSet::new();
    for &(path, bytes) in items {
        let rel = regular_io::relative(verified_root, path)?;
        let parent = rel.parent().ok_or(Error::Invalid("file parent"))?;
        let leaf = rel.file_name().ok_or(Error::Invalid("file name"))?;
        targets.push((parent, Path::new(leaf), bytes));
        indices.insert(stripe(&verified_root.join(rel)));
    }

    let _locks = lock_stripes(indices);
    let root = regular_io::root(verified_root)?;
    let mut parents = BTreeMap::new();
    for &(parent, leaf, _) in &targets {
        let dir = match parents.entry(parent) {
            Entry::Occupied(entry) => entry.into_mut(),
            Entry::Vacant(entry) => entry.insert(regular_io::walk_dir(&root, parent, true)?),
        };
        regular_io::check_target(dir, leaf)?;
    }

    let result = targets
        .into_iter()
        .try_for_each(|(parent, leaf, bytes)| replace(&parents[parent], leaf, bytes));
    for dir in parents.values() {
        sync_dir(dir);
    }
    result
}

pub fn write_text(verified_root: &Path, path: &Path, text: &str) -> Result<()> {
    write_bytes(verified_root, path, text.as_bytes())
}

//! Only the verified root is ambient. Descendants are single-component opens
//! relative to pinned directories; ancestors above the root are never inspected.

use crate::{Error, Result};
use cap_std::fs::{Dir, Metadata, MetadataExt, OpenOptions, OpenOptionsExt};
use std::fs::File;
use std::io::{ErrorKind, Read};
use std::path::{Component, Path};

pub(crate) fn root(verified_root: &Path) -> Result<Dir> {
    let verified_root = verified_root.components().as_path();
    let metadata = std::fs::symlink_metadata(verified_root)?;
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        if metadata.file_attributes() & 0x440 != 0 {
            return Err(Error::Invalid("root directory"));
        }
    }
    if !metadata.is_dir() {
        return Err(Error::Invalid("root directory"));
    }
    let dir = Dir::open_ambient_dir(verified_root, cap_std::ambient_authority())?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::MetadataExt as StdMetadataExt;
        let opened = dir.dir_metadata()?;
        if (metadata.dev(), metadata.ino()) != (opened.dev(), opened.ino()) {
            return Err(Error::Invalid("changed root directory"));
        }
    }
    Ok(dir)
}

pub(crate) fn relative<'path>(verified_root: &Path, path: &'path Path) -> Result<&'path Path> {
    let rel = if path.is_absolute() {
        path.strip_prefix(verified_root)
            .map_err(|_| Error::Invalid("root boundary"))?
    } else {
        path
    };
    if rel.file_name().is_none()
        || rel.as_os_str().as_encoded_bytes().contains(&b':')
        || !rel
            .components()
            .all(|part| matches!(part, Component::Normal(_)))
    {
        return Err(Error::Invalid("relative path"));
    }
    Ok(rel)
}

fn check_type(metadata: &Metadata, directory: bool) -> Result<()> {
    #[cfg(windows)]
    if metadata.file_attributes() & 0x440 != 0 {
        return Err(Error::Invalid("reparse point or device"));
    }
    let valid = if directory {
        metadata.is_dir()
    } else {
        metadata.is_file()
    };
    if !valid {
        return Err(Error::Invalid("file type"));
    }
    Ok(())
}

fn check_opened(before: &Metadata, opened: &Metadata) -> Result<()> {
    check_type(opened, before.is_dir())?;
    #[cfg(unix)]
    if (before.dev(), before.ino()) != (opened.dev(), opened.ino()) {
        return Err(Error::Invalid("changed file"));
    }
    Ok(())
}

pub(crate) fn child_dir(parent: &Dir, name: &Path) -> Result<Dir> {
    let before = parent.symlink_metadata(name)?;
    check_type(&before, true)?;
    let child = Dir::from_std_file(parent.open_with(name, &read_options(true))?.into_std());
    check_opened(&before, &child.dir_metadata()?)?;
    Ok(child)
}

pub(crate) fn parent_dir(root: &Dir, rel: &Path, create: bool) -> Result<Dir> {
    walk_dir(
        root,
        rel.parent().ok_or(Error::Invalid("file parent"))?,
        create,
    )
}

pub(crate) fn walk_dir(root: &Dir, rel: &Path, create: bool) -> Result<Dir> {
    let mut dir = root.try_clone()?;
    for part in rel.components() {
        let Component::Normal(name) = part else {
            return Err(Error::Invalid("file parent"));
        };
        if create {
            match dir.create_dir(name) {
                Err(err) if err.kind() != ErrorKind::AlreadyExists => return Err(err.into()),
                _ => {}
            }
        }
        dir = child_dir(&dir, Path::new(name))?;
    }
    Ok(dir)
}

pub(crate) fn check_target(dir: &Dir, leaf: &Path) -> Result<bool> {
    match dir.symlink_metadata(leaf) {
        Ok(metadata) => check_type(&metadata, false).map(|_| true),
        Err(err) if err.kind() == ErrorKind::NotFound => Ok(false),
        Err(err) => Err(err.into()),
    }
}

fn read_options(directory: bool) -> OpenOptions {
    let mut options = OpenOptions::new();
    options.read(true);
    #[cfg(windows)]
    {
        const OPEN_REPARSE_POINT: u32 = 0x0020_0000;
        const BACKUP_SEMANTICS: u32 = 0x0200_0000;
        options.custom_flags(OPEN_REPARSE_POINT | if directory { BACKUP_SEMANTICS } else { 0 });
    }
    #[cfg(any(target_os = "linux", target_os = "android"))]
    {
        const NONBLOCK: i32 = 0x800;
        let (no_follow, directory_flag) = if cfg!(any(target_arch = "arm", target_arch = "aarch64"))
        {
            (0x8000, 0x4000)
        } else {
            (0x20000, 0x10000)
        };
        options.custom_flags(no_follow | NONBLOCK | if directory { directory_flag } else { 0 });
    }
    #[cfg(any(target_vendor = "apple", target_os = "freebsd"))]
    {
        const NO_FOLLOW: i32 = 0x100;
        const NONBLOCK: i32 = 4;
        let directory_flag = if cfg!(target_vendor = "apple") {
            0x100000
        } else {
            0x20000
        };
        options.custom_flags(NO_FOLLOW | NONBLOCK | if directory { directory_flag } else { 0 });
    }
    options
}

pub(crate) fn open_relative(dir: &Dir, rel: &Path) -> Result<File> {
    let parent = parent_dir(dir, rel, false)?;
    let name = rel.file_name().ok_or(Error::Invalid("file name"))?;
    let before = parent.symlink_metadata(name)?;
    check_type(&before, false)?;
    let file = parent.open_with(name, &read_options(false))?;
    check_opened(&before, &file.metadata()?)?;
    Ok(file.into_std())
}

pub fn open_read(verified_root: &Path, path: &Path) -> Result<File> {
    let rel = relative(verified_root, path)?;
    open_relative(&root(verified_root)?, rel)
}

pub fn is_regular_file(verified_root: &Path, path: &Path) -> bool {
    open_read(verified_root, path).is_ok()
}

pub(crate) fn read_bounded(file: File, limit: usize) -> Result<Vec<u8>> {
    let size = file.metadata()?.len();
    if size > limit as u64 {
        return Err(Error::Limit("file size"));
    }
    let mut bytes = Vec::with_capacity((size as usize).min(65536));
    file.take((limit as u64).saturating_add(1))
        .read_to_end(&mut bytes)?;
    if bytes.len() > limit {
        return Err(Error::Limit("file size"));
    }
    Ok(bytes)
}

pub fn read_all_bytes_bounded(verified_root: &Path, path: &Path, limit: usize) -> Result<Vec<u8>> {
    read_bounded(open_read(verified_root, path)?, limit)
}

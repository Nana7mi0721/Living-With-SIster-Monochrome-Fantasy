//! Check spans before slicing and regular files before allocating or seeking.

use crate::{Error, Result};
use std::fs::File;
use std::io::{Read, Seek, SeekFrom};
use std::path::Path;

pub fn crc32(bytes: &[u8]) -> u32 {
    crc32fast::hash(bytes)
}

pub fn redact(text: &str) -> &str {
    let lower = text.to_ascii_lowercase();
    if text.chars().any(char::is_control)
        || text.contains(['/', '\\', ':', '=', '?'])
        || [
            "%2f",
            "%5c",
            "token",
            "authorization",
            "cookie",
            "password",
            "api_key",
            "pin ",
        ]
        .iter()
        .any(|pattern| lower.contains(pattern))
    {
        "<REDACTED>"
    } else {
        text
    }
}

pub fn safe_log_filename<'a>(path: &'a str, fallback: &'a str) -> &'a str {
    let name = path.rsplit(['/', '\\']).next().unwrap_or_default();
    if name.trim().is_empty() || matches!(name, "." | "..") || name.len() > 255 {
        fallback
    } else {
        redact(name)
    }
}

pub fn valid_relative_path(path: &str) -> bool {
    path.encode_utf16().count() <= u16::MAX as usize
        && !path.contains(['\0', '\\', ':'])
        && !path.split('/').any(|part| matches!(part, "" | "." | ".."))
}

pub(crate) fn folded(name: &str) -> String {
    name.chars()
        .map(|letter| {
            let mut upper = letter.to_uppercase();
            let first = upper.next().unwrap_or(letter);
            if upper.next().is_some() {
                letter
            } else {
                first
            }
        })
        .collect()
}

pub(crate) fn regular_metadata(path: &Path) -> Result<std::fs::Metadata> {
    match std::fs::symlink_metadata(path) {
        Ok(metadata) if metadata.is_file() => Ok(metadata),
        Ok(_) => Err(Error::Invalid("file type")),
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => Err(Error::NotFound),
        Err(error) => Err(error.into()),
    }
}

pub(crate) fn open_regular(path: &Path) -> Result<File> {
    regular_metadata(path)?;
    let file = File::open(path)?;
    if !file.metadata()?.is_file() {
        return Err(Error::Invalid("file type"));
    }
    Ok(file)
}

pub(crate) fn bounded_read(reader: impl Read, limit: usize) -> Result<Vec<u8>> {
    let mut output = Vec::new();
    reader
        .take((limit as u64).saturating_add(1))
        .read_to_end(&mut output)?;
    if output.len() > limit {
        return Err(Error::Limit("artifact size"));
    }
    Ok(output)
}

pub(crate) fn read_at(
    stream: &mut (impl Read + Seek),
    offset: u64,
    size: usize,
) -> Result<Vec<u8>> {
    stream.seek(SeekFrom::Start(offset))?;
    let mut result = vec![0; size];
    stream.read_exact(&mut result)?;
    Ok(result)
}

pub(crate) struct Reader<'a>(pub &'a [u8]);

impl<'a> Reader<'a> {
    pub fn take(&mut self, len: usize) -> Result<&'a [u8]> {
        let (part, rest) = self
            .0
            .split_at_checked(len)
            .ok_or(Error::Invalid("truncated field"))?;
        self.0 = rest;
        Ok(part)
    }
    pub fn text(&mut self, len: usize) -> Result<&'a str> {
        std::str::from_utf8(self.take(len)?).map_err(|_| Error::Invalid("UTF-8"))
    }
    pub fn byte(&mut self) -> Result<u8> {
        Ok(self.take(1)?[0])
    }
    pub fn u16(&mut self) -> Result<u16> {
        Ok(u16::from_le_bytes(self.take(2)?.try_into().unwrap()))
    }
    pub fn u32(&mut self) -> Result<u32> {
        Ok(u32::from_le_bytes(self.take(4)?.try_into().unwrap()))
    }
    pub fn u64(&mut self) -> Result<u64> {
        Ok(u64::from_le_bytes(self.take(8)?.try_into().unwrap()))
    }
    pub fn finish(self) -> Result<()> {
        if self.0.is_empty() {
            Ok(())
        } else {
            Err(Error::Invalid("trailing bytes"))
        }
    }
}

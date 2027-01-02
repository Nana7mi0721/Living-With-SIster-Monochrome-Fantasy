//! Validate the end records before allocating an index. Neither a declared
//! length nor a valid CRC grants permission to inflate past a caller's budget.

use crate::{
    mod_config, regular_io, Error, Result, MAX_EMBEDDED_WOLF_BYTES, MAX_ENTRY_READ_BYTES,
    MAX_ZIP_ENTRIES,
};
use encoding_rs::{Encoding, EUC_KR, GBK, SHIFT_JIS, UTF_8};
use lwsmf_format::{common::crc32, deflate::inflate_raw_deflate};
use std::collections::HashSet;
use std::fs::File;
use std::io::{BufReader, Read, Seek, SeekFrom};
use std::path::Path;
use std::sync::Mutex;

const INVALID: Error = Error::Invalid("ZIP structure");
const MAX_DIRECTORY_BYTES: u64 = 64 * 1024 * 1024;
const UTF8_FLAG: u16 = 0x0800;

pub fn is_safe_archive_entry_path(path: &str) -> bool {
    if path.contains(['\0', ':', '\n', '\r']) {
        return false;
    }
    let name = path.strip_suffix(['/', '\\']).unwrap_or(path);
    !name.is_empty()
        && name.split(['/', '\\']).all(|segment| {
            !segment.is_empty()
                && !segment.ends_with(['.', ' '])
                && !mod_config::is_windows_reserved_name(segment)
        })
}

fn word(bytes: &[u8], offset: usize) -> u16 {
    u16::from_le_bytes(bytes[offset..offset + 2].try_into().unwrap())
}

fn dword(bytes: &[u8], offset: usize) -> u32 {
    u32::from_le_bytes(bytes[offset..offset + 4].try_into().unwrap())
}

fn wide(bytes: &[u8], offset: usize) -> u64 {
    u64::from_le_bytes(bytes[offset..offset + 8].try_into().unwrap())
}

fn read_at(file: &mut File, offset: u64, bytes: &mut [u8]) -> Result<()> {
    file.seek(SeekFrom::Start(offset))?;
    file.read_exact(bytes)?;
    Ok(())
}

struct Directory {
    count: u64,
    size: u64,
    offset: u64,
}

fn zip64(file: &mut File, end: u64) -> Result<(Directory, u64)> {
    let mut locator = [0; 20];
    read_at(file, end.checked_sub(20).ok_or(INVALID)?, &mut locator)?;
    let offset = wide(&locator, 8);
    if &locator[..4] != b"PK\x06\x07"
        || dword(&locator, 4) != 0
        || dword(&locator, 16) != 1
        || offset > end.checked_sub(76).ok_or(INVALID)?
    {
        return Err(INVALID);
    }
    let mut header = [0; 56];
    read_at(file, offset, &mut header)?;
    if &header[..4] != b"PK\x06\x06"
        || wide(&header, 4) != end - offset - 32
        || wide(&header, 16) != 0
        || wide(&header, 24) != wide(&header, 32)
    {
        return Err(INVALID);
    }
    Ok((
        Directory {
            count: wide(&header, 32),
            size: wide(&header, 40),
            offset: wide(&header, 48),
        },
        offset,
    ))
}

fn preflight(file: &mut File) -> Result<Directory> {
    let length = file.metadata()?.len();
    if length < 22 {
        return Err(INVALID);
    }
    let mut tail = vec![0; length.min(65535 + 22) as usize];
    let base = length - tail.len() as u64;
    read_at(file, base, &mut tail)?;
    let index = (0..=tail.len() - 22)
        .rev()
        .find(|&index| {
            &tail[index..index + 4] == b"PK\x05\x06"
                && index + 22 + word(&tail, index + 20) as usize == tail.len()
        })
        .ok_or(INVALID)?;
    let header = &tail[index..];
    let end = base + index as u64;
    let disk = word(header, 4);
    let start_disk = word(header, 6);
    let count = word(header, 10);
    let size = dword(header, 12);
    let offset = dword(header, 16);
    if !matches!(disk, 0 | u16::MAX)
        || !matches!(start_disk, 0 | u16::MAX)
        || word(header, 8) != count
    {
        return Err(Error::Invalid("multi-disk ZIP"));
    }
    let (directory, limit) = if disk == u16::MAX
        || start_disk == u16::MAX
        || count == u16::MAX
        || size == u32::MAX
        || offset == u32::MAX
    {
        let (actual, limit) = zip64(file, end)?;
        if (count != u16::MAX && actual.count != u64::from(count))
            || (size != u32::MAX && actual.size != u64::from(size))
            || (offset != u32::MAX && actual.offset != u64::from(offset))
        {
            return Err(INVALID);
        }
        (actual, limit)
    } else {
        (
            Directory {
                count: count.into(),
                size: size.into(),
                offset: offset.into(),
            },
            end,
        )
    };
    if directory.count > MAX_ZIP_ENTRIES as u64 {
        return Err(Error::Limit("ZIP entry count"));
    }
    if directory.size > MAX_DIRECTORY_BYTES {
        return Err(Error::Limit("ZIP directory"));
    }
    if directory.size < directory.count * 46
        || directory.offset > limit
        || directory.size != limit - directory.offset
    {
        return Err(INVALID);
    }
    Ok(directory)
}

fn expand_sizes(fields: [u32; 3], mut extra: &[u8]) -> Result<[u64; 3]> {
    let mut lengths = fields.map(u64::from);
    if !fields.contains(&u32::MAX) {
        return Ok(lengths);
    }
    while extra.len() >= 4 {
        let tag = word(extra, 0);
        let size = word(extra, 2) as usize;
        let mut data = extra.get(4..4 + size).ok_or(INVALID)?;
        if tag == 1 {
            for (field, length) in fields.into_iter().zip(&mut lengths) {
                if field == u32::MAX {
                    if data.len() < 8 {
                        return Err(INVALID);
                    }
                    *length = wide(data, 0);
                    data = &data[8..];
                }
            }
            return Ok(lengths);
        }
        extra = &extra[4 + size..];
    }
    Err(INVALID)
}

struct CentralEntry {
    name: Vec<u8>,
    flags: u16,
    method: u16,
    crc: u32,
    size: u64,
    packed: u64,
    offset: u64,
}

fn read_directory(file: &mut File, directory: &Directory) -> Result<Vec<CentralEntry>> {
    file.seek(SeekFrom::Start(directory.offset))?;
    let mut reader = BufReader::new(file.take(directory.size));
    let mut entries = Vec::with_capacity(directory.count as usize);
    let mut remaining = directory.size;
    for _ in 0..directory.count {
        let mut header = [0; 46];
        reader.read_exact(&mut header)?;
        let flags = word(&header, 8);
        let method = word(&header, 10);
        let attributes = dword(&header, 38);
        if &header[..4] != b"PK\x01\x02"
            || word(&header, 34) != 0
            || flags & !0x080e != 0
            || !matches!(method, 0 | 8)
            || attributes & 0x440 != 0
            || !matches!(attributes >> 28, 0 | 4 | 8)
        {
            return Err(INVALID);
        }
        let name_len = word(&header, 28) as usize;
        let extra_len = word(&header, 30) as usize;
        let comment_len = word(&header, 32) as usize;
        remaining = remaining
            .checked_sub((46 + name_len + extra_len + comment_len) as u64)
            .ok_or(INVALID)?;
        if name_len == 0 || name_len > 4096 {
            return Err(Error::Invalid("ZIP name length"));
        }
        let mut name = vec![0; name_len];
        reader.read_exact(&mut name)?;
        let mut extra = vec![0; extra_len];
        reader.read_exact(&mut extra)?;
        let skipped = std::io::copy(
            &mut reader.by_ref().take(comment_len as u64),
            &mut std::io::sink(),
        )?;
        if skipped != comment_len as u64 {
            return Err(INVALID);
        }
        let [size, packed, offset] = expand_sizes(
            [dword(&header, 24), dword(&header, 20), dword(&header, 42)],
            &extra,
        )?;
        if (method == 0 && packed != size) || offset >= directory.offset {
            return Err(INVALID);
        }
        entries.push(CentralEntry {
            name,
            flags,
            method,
            crc: dword(&header, 16),
            size,
            packed,
            offset,
        });
    }
    if remaining != 0 {
        return Err(INVALID);
    }
    Ok(entries)
}

fn name_encoding(entries: &[CentralEntry]) -> &'static Encoding {
    let samples: Vec<_> = entries
        .iter()
        .filter(|entry| entry.flags & UTF8_FLAG == 0 && !entry.name.is_ascii())
        .take(1024)
        .collect();
    [UTF_8, SHIFT_JIS, GBK, EUC_KR]
        .into_iter()
        .find(|encoding| {
            samples.iter().all(|entry| {
                encoding
                    .decode_without_bom_handling_and_without_replacement(&entry.name)
                    .is_some()
            })
        })
        .unwrap_or(SHIFT_JIS)
}

impl CentralEntry {
    fn data_offset(&self, file: &mut File, limit: u64) -> Result<u64> {
        if self.offset > limit || limit - self.offset < 30 {
            return Err(INVALID);
        }
        let mut header = [0; 30];
        read_at(file, self.offset, &mut header)?;
        let extra_len = word(&header, 28) as usize;
        let skip = (self.name.len() + extra_len) as u64;
        if &header[..4] != b"PK\x03\x04"
            || word(&header, 6) != self.flags
            || word(&header, 8) != self.method
            || word(&header, 26) as usize != self.name.len()
            || skip > limit - self.offset - 30
            || self.packed > limit - self.offset - 30 - skip
        {
            return Err(INVALID);
        }
        let mut local_name = vec![0; self.name.len()];
        file.read_exact(&mut local_name)?;
        if local_name != self.name {
            return Err(INVALID);
        }
        if self.flags & 8 == 0 {
            let mut extra = vec![0; extra_len];
            file.read_exact(&mut extra)?;
            let lengths = expand_sizes([dword(&header, 22), dword(&header, 18), 0], &extra)?;
            if dword(&header, 14) != self.crc || lengths != [self.size, self.packed, 0] {
                return Err(INVALID);
            }
        }
        Ok(self.offset + 30 + skip)
    }
}

#[derive(Debug)]
pub struct ZipEntry {
    pub name: String,
    pub size: u64,
    packed: u64,
    start: u64,
    crc: u32,
    method: u16,
}

pub struct ZipReader {
    file: Mutex<File>,
    entries: Vec<ZipEntry>,
}

impl ZipReader {
    pub fn open(path: &Path) -> Result<Self> {
        let path = std::path::absolute(path)?;
        let parent = path.parent().ok_or(INVALID)?;
        Self::from_file(regular_io::open_read(parent, &path)?)
    }

    pub(crate) fn from_file(mut file: File) -> Result<Self> {
        let directory = preflight(&mut file)?;
        let mut central = read_directory(&mut file, &directory)?;
        let fallback = name_encoding(&central);
        central.sort_unstable_by_key(|entry| entry.offset);
        let mut entries = Vec::new();
        let mut seen = HashSet::new();
        for (index, entry) in central.iter().enumerate() {
            let encoding = if entry.flags & UTF8_FLAG != 0 {
                UTF_8
            } else {
                fallback
            };
            let decoded = encoding
                .decode_without_bom_handling_and_without_replacement(&entry.name)
                .ok_or(Error::Invalid("ZIP filename encoding"))?;
            if !is_safe_archive_entry_path(&decoded) {
                return Err(Error::Invalid("ZIP entry path"));
            }
            let limit = central
                .get(index + 1)
                .map_or(directory.offset, |next| next.offset);
            let start = entry.data_offset(&mut file, limit)?;
            let name = decoded.replace('\\', "/");
            if name.ends_with('/') {
                if entry.size != 0 {
                    return Err(INVALID);
                }
                continue;
            }
            if !seen.insert(name.to_lowercase()) {
                return Err(Error::Invalid("duplicate ZIP entry"));
            }
            entries.push(ZipEntry {
                name,
                size: entry.size,
                packed: entry.packed,
                start,
                crc: entry.crc,
                method: entry.method,
            });
        }
        Ok(Self {
            file: Mutex::new(file),
            entries,
        })
    }

    pub fn entries(&self) -> &[ZipEntry] {
        &self.entries
    }

    pub fn read(&self, index: usize) -> Result<Vec<u8>> {
        self.read_bounded(index, MAX_ENTRY_READ_BYTES)
    }

    pub(crate) fn read_bounded(&self, index: usize, limit: usize) -> Result<Vec<u8>> {
        let entry = self.entries.get(index).ok_or(INVALID)?;
        let limit = limit.min(MAX_EMBEDDED_WOLF_BYTES);
        if entry.size > limit as u64 || entry.packed > (limit + limit / 64 + 65536) as u64 {
            return Err(Error::Limit("ZIP entry size"));
        }
        let mut data = vec![0; entry.packed as usize];
        {
            let mut file = self.file.lock().map_err(|_| Error::Invalid("ZIP reader"))?;
            read_at(&mut file, entry.start, &mut data)?;
        }
        if entry.method == 8 {
            return Ok(inflate_raw_deflate(
                &data,
                limit,
                Some(entry.size as usize),
                Some(entry.crc),
            )?);
        }
        if crc32(&data) != entry.crc {
            return Err(lwsmf_format::Error::Crc.into());
        }
        Ok(data)
    }
}

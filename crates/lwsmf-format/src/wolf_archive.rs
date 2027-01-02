//! Directory offsets are table-relative. Limit the graph walk independently of the number of files emitted.

mod compression;
mod keys;
pub use compression::{huffman_decode, lz_decode};
pub use keys::*;

use crate::common::{folded, open_regular, read_at, Reader};
use crate::{Error, Result};
use compression::{huffman_bounded, lz_bounded};
use std::collections::{HashMap, HashSet};
use std::fs::File;
use std::io::{Read, Seek, SeekFrom};
use std::path::Path;
use std::sync::Arc;

pub const MAX_ENTRY_BYTES: usize = 64 * 1024 * 1024;
pub const MAX_ENTRIES: usize = 200_000;
pub const MAX_NAME_BYTES: usize = 2048;
pub const MAX_TOTAL_NAME_BYTES: usize = 32 * 1024 * 1024;

#[derive(Debug)]
pub struct WolfArchiveEntry {
    pub relative_path: String,
    pub data_address: u64,
    pub data_size: u64,
    pub press_data_size: Option<u64>,
    pub huff_press_data_size: Option<u64>,
    pub upper_name_bytes: Vec<u8>,
    pub ancestor_upper_name_bytes: Arc<[Arc<[u8]>]>,
}

impl WolfArchiveEntry {
    fn file_key(&self, key: &[u8]) -> [u8; 7] {
        let mut combined = key.to_vec();
        combined.extend_from_slice(&self.upper_name_bytes);
        for directory in self.ancestor_upper_name_bytes.iter() {
            combined.extend_from_slice(directory);
        }
        key_create_v8(&combined)
    }
}

#[derive(Debug)]
pub struct ArchiveHeader {
    pub version: u16,
    pub char_code_format: u32,
    pub flags: u32,
    pub huffman_encode_kb: u8,
    data_start: u64,
    file_table: usize,
    dir_table: usize,
    head_size: usize,
}

fn word(reader: &mut Reader<'_>, wide: bool) -> Result<u64> {
    if wide {
        reader.u64()
    } else {
        Ok(u64::from(reader.u32()?))
    }
}

fn offset(value: u64) -> Result<usize> {
    usize::try_from(value).map_err(|_| Error::Invalid("DXArchive offset"))
}

impl ArchiveHeader {
    fn read(stream: &mut (impl Read + Seek), length: u64) -> Result<(Self, Vec<u8>)> {
        let bytes = read_at(stream, 0, length.min(64) as usize)?;
        let mut reader = Reader(&bytes);
        if reader.take(2)? != b"DX" {
            return Err(Error::Invalid("DXArchive magic"));
        }
        let version = reader.u16()?;
        let wide = version == 8;
        if !(6..=8).contains(&version) || (wide && length < 64) {
            return Err(Error::Invalid("DXArchive header"));
        }
        let head_size = reader.u32()? as usize;
        let data_start = word(&mut reader, wide)?;
        let names = word(&mut reader, wide)?;
        let file_table = offset(word(&mut reader, wide)?)?;
        let dir_table = offset(word(&mut reader, wide)?)?;
        let mut char_code_format = reader.u32()?;
        if !wide && char_code_format == 0 {
            char_code_format = 932;
        }
        let flags = if wide { reader.u32()? } else { 0 };
        let huffman_encode_kb = if wide { reader.byte()? } else { 255 };
        if !(1..=MAX_ENTRY_BYTES).contains(&head_size)
            || names >= length
            || file_table > dir_table
            || dir_table > head_size
        {
            return Err(Error::Invalid("DXArchive table bounds"));
        }
        let raw_size = if wide {
            offset(length - names)?
        } else {
            head_size
        };
        if raw_size > MAX_ENTRY_BYTES || raw_size as u64 > length - names {
            return Err(Error::Invalid("DXArchive head size"));
        }
        let raw = read_at(stream, names, raw_size)?;
        Ok((
            Self {
                version,
                char_code_format,
                flags,
                huffman_encode_kb,
                data_start,
                file_table,
                dir_table,
                head_size,
            },
            raw,
        ))
    }

    fn directory(&self, raw: &[u8], key: &[u8]) -> Result<Vec<WolfArchiveEntry>> {
        let mut data = raw.to_vec();
        if self.version == 8 {
            if !key.is_empty() {
                key_conv_v8(&mut data, &key_create_v8(key), 0);
            }
            if self.flags & 2 == 0 {
                let limit = MAX_ENTRY_BYTES.min(self.head_size * 2 + 65536);
                let steps = (data.len() * 8).min(4096.max(limit * 16));
                data = lz_bounded(&huffman_bounded(&data, limit, steps)?, Some(self.head_size))?;
            }
        } else {
            key_conv_v6(&mut data, key, 0);
        }
        if data.len() != self.head_size {
            return Err(Error::Invalid("DXArchive directory length"));
        }
        let mut walk = Walk {
            header: self,
            data: &data,
            visited: HashSet::new(),
            entries: Vec::new(),
            steps: MAX_ENTRIES * 2,
            name_bytes: 0,
        };
        walk.directory(0, "", &Arc::from([]), 0)?;
        Ok(walk.entries)
    }
}

struct Walk<'a> {
    header: &'a ArchiveHeader,
    data: &'a [u8],
    visited: HashSet<usize>,
    entries: Vec<WolfArchiveEntry>,
    steps: usize,
    name_bytes: usize,
}

fn nul_position(bytes: &[u8], unit: usize) -> usize {
    bytes
        .chunks_exact(unit)
        .position(|chunk| chunk.iter().all(|byte| *byte == 0))
        .unwrap_or(bytes.len() / unit)
        * unit
}

impl Walk<'_> {
    fn name(&self, address: usize) -> Result<(String, Vec<u8>)> {
        let mut reader = Reader(
            self.data
                .get(address..self.header.file_table)
                .ok_or(Error::Invalid("name address"))?,
        );
        let size = reader.u16()? as usize * 4;
        let parity = reader.u16()?;
        if !(1..=MAX_NAME_BYTES).contains(&size) {
            return Err(Error::Invalid("name block size"));
        }
        let unit = if self.header.char_code_format == 1200 {
            2
        } else {
            1
        };
        let block = reader.take(size)?;
        let upper = &block[..nul_position(block, unit)];
        if upper
            .iter()
            .fold(0u16, |sum, &byte| sum.wrapping_add(u16::from(byte)))
            != parity
        {
            return Err(Error::Invalid("DXArchive name parity"));
        }
        let original = &reader.0[..MAX_NAME_BYTES.min(reader.0.len())];
        let length = nul_position(original, unit);
        if length >= MAX_NAME_BYTES {
            return Err(Error::Limit("DXArchive filename"));
        }
        let encoding = match self.header.char_code_format {
            65001 => encoding_rs::UTF_8,
            1200 => encoding_rs::UTF_16LE,
            _ => encoding_rs::SHIFT_JIS,
        };
        let name = encoding.decode_without_bom_handling(&original[..length]).0;
        if matches!(name.as_ref(), "" | "." | "..")
            || name
                .chars()
                .any(|letter| letter < ' ' || matches!(letter, '/' | '\\'))
        {
            return Err(Error::Invalid("DXArchive segment"));
        }
        Ok((name.into_owned(), upper.to_vec()))
    }

    fn directory(
        &mut self,
        address: usize,
        prefix: &str,
        ancestors: &Arc<[Arc<[u8]>]>,
        depth: usize,
    ) -> Result<()> {
        if depth > 64 || !self.visited.insert(address) {
            return Err(Error::Invalid("DXArchive nesting or cycle"));
        }
        let wide = self.header.version == 8;
        let directories = &self.data[self.header.dir_table..];
        let mut record = Reader(
            directories
                .get(address..)
                .ok_or(Error::Invalid("directory address"))?,
        );
        record.take(if wide { 16 } else { 8 })?;
        let count = offset(word(&mut record, wide)?)?;
        let first = offset(word(&mut record, wide)?)?;
        if count > MAX_ENTRIES
            || (!wide && count > MAX_ENTRIES - self.entries.len())
            || count >= self.steps
        {
            return Err(Error::Limit("DXArchive traversal"));
        }
        self.steps -= count + 1;
        let table = &self.data[self.header.file_table..self.header.dir_table];
        let mut files = Reader(
            table
                .get(first..)
                .ok_or(Error::Invalid("file table address"))?,
        );
        if count > files.0.len() / if wide { 72 } else { 44 } {
            return Err(Error::Invalid("file table extent"));
        }
        let sentinel = if wide { u64::MAX } else { u64::from(u32::MAX) };
        for _ in 0..count {
            if self.entries.len() == MAX_ENTRIES {
                return Err(Error::Limit("DXArchive entries"));
            }
            let name_at = offset(word(&mut files, wide)?)?;
            let attributes = word(&mut files, wide)?;
            files.take(24)?;
            let data_address = word(&mut files, wide)?;
            let data_size = word(&mut files, wide)?;
            let press = word(&mut files, wide)?;
            let huff = if wide { files.u64()? } else { sentinel };
            let (name, upper) = self.name(name_at)?;
            let relative_path = if prefix.is_empty() {
                name.clone()
            } else {
                format!("{prefix}/{name}")
            };
            let units = relative_path.encode_utf16().count();
            self.name_bytes += 2 * (name.encode_utf16().count() + units) + upper.len();
            if units > MAX_NAME_BYTES || self.name_bytes > MAX_TOTAL_NAME_BYTES {
                return Err(Error::Limit("DXArchive paths"));
            }
            if attributes & 16 != 0 {
                let mut next = Vec::new();
                if wide {
                    next.push(Arc::from(upper));
                    next.extend_from_slice(ancestors);
                }
                self.directory(
                    offset(data_address)?,
                    &relative_path,
                    &Arc::from(next),
                    depth + 1,
                )?;
            } else {
                self.entries.push(WolfArchiveEntry {
                    relative_path,
                    data_address,
                    data_size,
                    press_data_size: (press != sentinel).then_some(press),
                    huff_press_data_size: (huff != sentinel).then_some(huff),
                    upper_name_bytes: upper,
                    ancestor_upper_name_bytes: ancestors.clone(),
                });
            }
        }
        Ok(())
    }
}

pub struct WolfArchiveReader<Source = File> {
    stream: Source,
    length: u64,
    header: ArchiveHeader,
    key: &'static [u8],
    entries: Vec<WolfArchiveEntry>,
    by_path: HashMap<String, usize>,
}

impl WolfArchiveReader {
    pub fn open(path: impl AsRef<Path>) -> Result<Self> {
        Self::open_path(path.as_ref())
    }

    fn open_path(path: &Path) -> Result<Self> {
        Self::from_reader(open_regular(path)?)
    }
}

impl<Source: Read + Seek> WolfArchiveReader<Source> {
    pub fn from_reader(mut stream: Source) -> Result<Self> {
        let length = stream.seek(SeekFrom::End(0))?;
        let (header, raw) = ArchiveHeader::read(&mut stream, length)?;
        let mut error = Error::Invalid("DXArchive directory");
        for key in keys::candidates(header.version, header.flags) {
            match header.directory(&raw, key) {
                Ok(mut entries) => {
                    let mut by_path = HashMap::new();
                    entries.retain(|entry| {
                        let index = by_path.len();
                        *by_path.entry(folded(&entry.relative_path)).or_insert(index) == index
                    });
                    return Ok(Self {
                        stream,
                        length,
                        header,
                        key,
                        entries,
                        by_path,
                    });
                }
                Err(reason) => error = reason,
            }
        }
        Err(error)
    }

    pub fn header(&self) -> &ArchiveHeader {
        &self.header
    }
    pub fn is_encrypted(&self) -> bool {
        !self.key.is_empty()
    }
    pub fn entries(&self) -> &[WolfArchiveEntry] {
        &self.entries
    }

    fn lookup(&self, name: &str) -> Result<usize> {
        let key = folded(name.replace('\\', "/").trim_start_matches('/'));
        self.by_path.get(&key).copied().ok_or(Error::NotFound)
    }

    pub fn find(&self, name: &str) -> Option<&WolfArchiveEntry> {
        self.lookup(name).ok().map(|index| &self.entries[index])
    }

    pub fn read(&mut self, name: &str) -> Result<Vec<u8>> {
        let entry = &self.entries[self.lookup(name)?];
        let size = offset(entry.data_size)?;
        let packed = offset(entry.press_data_size.unwrap_or(entry.data_size))?;
        let first = offset(entry.huff_press_data_size.unwrap_or(packed as u64))?;
        if size.max(packed).max(first) > MAX_ENTRY_BYTES {
            return Err(Error::Limit("DXArchive entry size"));
        }
        if size == 0 {
            return Ok(Vec::new());
        }
        let start = self
            .header
            .data_start
            .checked_add(entry.data_address)
            .ok_or(Error::Invalid("entry address"))?;
        let edge = self.header.huffman_encode_kb as usize * 1024;
        let split = entry.huff_press_data_size.is_some()
            && self.header.huffman_encode_kb != 255
            && packed > edge * 2;
        let middle = if split { packed - edge * 2 } else { 0 };
        if start > self.length || (first + middle) as u64 > self.length - start {
            return Err(Error::Invalid("entry extent"));
        }
        let mut bytes = read_at(&mut self.stream, start, first + middle)?;
        if self.is_encrypted() {
            if self.header.version == 8 {
                key_conv_v8(&mut bytes, &entry.file_key(self.key), size as i64);
            } else {
                key_conv_v6(&mut bytes, self.key, 0);
            }
        }
        if entry.huff_press_data_size.is_some() {
            let limit = packed - middle;
            let decoded = huffman_bounded(&bytes[..first], limit, 65536.max(limit * 64))?;
            if split {
                if decoded.len() != limit || (limit == 0 && entry.press_data_size.is_none()) {
                    return Err(Error::Invalid("Huffman edges"));
                }
                bytes = [&decoded[..edge], &bytes[first..], &decoded[edge..]].concat();
            } else {
                bytes = decoded;
            }
        }
        if entry.press_data_size.is_some() {
            bytes = lz_bounded(&bytes, Some(size))?;
        }
        if bytes.len() != size {
            return Err(Error::Invalid("decoded entry size"));
        }
        Ok(bytes)
    }
}

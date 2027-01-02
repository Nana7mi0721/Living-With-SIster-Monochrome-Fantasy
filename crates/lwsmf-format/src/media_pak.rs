//! The index ends at EOF. Absolute stream positions, not read boundaries, select XOR blocks.

use crate::astc::{self, WolfAstcHeader};
use crate::common::{crc32, folded, open_regular, read_at, valid_relative_path, Reader};
use crate::delta::{self, WolfDeltaHeader, MAX_DELTA_DEPTH};
use crate::{Error, Result};
use image::{ImageDecoder, ImageFormat, ImageReader, Limits, RgbaImage};
use sha2::{Digest, Sha256};
use std::collections::BTreeMap;
use std::fs::File;
use std::io::{Cursor, Read, Seek, SeekFrom};
use std::path::Path;

const MIB: u64 = 1024 * 1024;
pub(crate) const MAGIC: &[u8; 8] = b"WOLFMPK1";
pub(crate) const HEADER_SIZE: usize = 32;
pub(crate) const ALIGNMENT: u64 = 16;
pub(crate) const INDEX_FIXED: u64 = 22;
pub(crate) const MAX_INDEX_BYTES: u64 = 64 * MIB;
pub(crate) const MAX_ENTRY_BYTES: u64 = 256 * MIB;
const MAX_DECODED_DIMENSION: u32 = 16_384;
const MAX_DECODED_PIXELS: u32 = 33_554_432;
const EXTENSIONS: [&str; 5] = ["png", "jpg", "bmp", "jpeg", "webp"];
const SEED: [u64; 4] = [
    0x0ca56318d74b2e9f,
    0x26905dc28a3571e4,
    0x39d8a157be04f36b,
    0x9a2db07516ef4c82,
];
const GOLDEN: u64 = 0x9e3779b97f4a7c15;

pub fn xor_bytes(mut bytes: &mut [u8], mut offset: u64) {
    while !bytes.is_empty() {
        let mut state = (offset / 64).wrapping_mul(GOLDEN);
        for word in SEED {
            state = state.wrapping_add(word).wrapping_mul(GOLDEN);
            state ^= state >> 29;
        }
        let mut stream = [0; 64];
        for chunk in stream.chunks_exact_mut(8) {
            state = state.wrapping_add(GOLDEN);
            let mut value = (state ^ (state >> 30)).wrapping_mul(0xbf58476d1ce4e5b9);
            value = (value ^ (value >> 27)).wrapping_mul(0x94d049bb133111eb);
            chunk.copy_from_slice(&(value ^ (value >> 31)).to_le_bytes());
        }
        let mask = &stream[(offset % 64) as usize..];
        let len = mask.len().min(bytes.len());
        for (byte, &key) in bytes[..len].iter_mut().zip(mask) {
            *byte ^= key;
        }
        bytes = &mut bytes[len..];
        offset = offset.wrapping_add(len as u64);
    }
}

#[derive(Debug)]
pub struct Entry {
    pub path: String,
    pub offset: u64,
    pub size: usize,
    pub crc32: u32,
}

#[derive(Debug, Default)]
pub struct Summary {
    pub entries: usize,
    pub bytes: u64,
    pub images: usize,
    pub deltas: usize,
    pub astc: usize,
    pub decoded: usize,
    pub sha256: String,
}

pub struct MediaPakReader<Source = File> {
    stream: Source,
    entries: Vec<Entry>,
    by_path: BTreeMap<String, usize>,
}

impl MediaPakReader {
    pub fn open(path: impl AsRef<Path>) -> Result<Self> {
        Self::open_path(path.as_ref())
    }

    fn open_path(path: &Path) -> Result<Self> {
        Self::from_reader(open_regular(path)?)
    }
}

impl<Source: Read + Seek> MediaPakReader<Source> {
    pub fn from_reader(mut stream: Source) -> Result<Self> {
        let length = stream.seek(SeekFrom::End(0))?;
        let header = read_at(&mut stream, 0, HEADER_SIZE)?;
        let mut reader = Reader(&header);
        if reader.take(8)? != MAGIC || reader.u16()? != 1 || reader.u16()? != 0 {
            return Err(Error::Invalid("WOLFMPK1 header"));
        }
        let count = reader.u32()?;
        let index = reader.u64()?;
        let length_index = reader.u64()?;
        if index < HEADER_SIZE as u64
            || index % ALIGNMENT != 0
            || index.checked_add(length_index) != Some(length)
            || length_index > MAX_INDEX_BYTES
            || u64::from(count) > length_index / INDEX_FIXED
        {
            return Err(Error::Invalid("pack index bounds"));
        }
        let mut bytes = read_at(&mut stream, index, length_index as usize)?;
        xor_bytes(&mut bytes, index);
        let mut reader = Reader(&bytes);
        let mut entries = Vec::new();
        let mut by_path = BTreeMap::new();
        for _ in 0..count {
            let path_len = reader.u16()? as usize;
            let offset = reader.u64()?;
            let size = reader.u64()?;
            let crc32 = reader.u32()?;
            let path = reader.text(path_len)?;
            if offset < HEADER_SIZE as u64
                || offset % ALIGNMENT != 0
                || offset > index
                || size > index - offset
                || size > MAX_ENTRY_BYTES
            {
                return Err(Error::Invalid("pack entry extent"));
            }
            if !valid_relative_path(path) || by_path.insert(folded(path), entries.len()).is_some() {
                return Err(Error::Invalid("pack entry path or duplicate"));
            }
            entries.push(Entry {
                path: path.to_owned(),
                size: size as usize,
                offset,
                crc32,
            });
        }
        reader.finish()?;
        Ok(Self {
            stream,
            entries,
            by_path,
        })
    }

    pub fn entries(&self) -> &[Entry] {
        &self.entries
    }

    pub fn has_dir(&self, dir: &str) -> bool {
        let prefix = folded(dir.trim().replace('\\', "/").trim_matches('/')) + "/";
        self.by_path
            .range(prefix.clone()..)
            .next()
            .is_some_and(|(path, _)| path.starts_with(&prefix))
    }

    fn lookup(&self, name: &str) -> Result<usize> {
        let key = folded(&name.trim().replace('\\', "/"));
        if key.is_empty() {
            return Err(Error::NotFound);
        }
        if let Some(&index) = self.by_path.get(&key) {
            return Ok(index);
        }
        if !key.rsplit('/').next().unwrap_or_default().contains('.') {
            for extension in EXTENSIONS {
                if let Some(&index) = self
                    .by_path
                    .get(&format!("{key}.{}", extension.to_ascii_uppercase()))
                {
                    return Ok(index);
                }
            }
        }
        Err(Error::NotFound)
    }

    pub fn find(&self, name: &str) -> Option<&Entry> {
        self.lookup(name).ok().map(|index| &self.entries[index])
    }

    fn read_index(&mut self, index: usize) -> Result<Vec<u8>> {
        let entry = &self.entries[index];
        let mut bytes = read_at(&mut self.stream, entry.offset, entry.size)?;
        xor_bytes(&mut bytes, entry.offset);
        if crc32(&bytes) != entry.crc32 {
            return Err(Error::Crc);
        }
        Ok(bytes)
    }

    pub fn read(&mut self, name: &str) -> Result<Vec<u8>> {
        self.read_index(self.lookup(name)?)
    }

    pub fn read_astc(&mut self, name: &str) -> Result<(WolfAstcHeader, Vec<u8>)> {
        let normalized = name.trim().replace('\\', "/");
        let stem = normalized
            .rsplit_once('.')
            .filter(|(_, suffix)| !suffix.contains('/'))
            .map_or(normalized.as_str(), |(stem, _)| stem);
        for candidate in [
            normalized.clone(),
            format!("{normalized}.astc"),
            format!("{stem}.astc"),
        ] {
            if let Ok(index) = self.lookup(&candidate) {
                let bytes = self.read_index(index)?;
                if bytes.starts_with(astc::MAGIC) || candidate.ends_with(".astc") {
                    return Ok((WolfAstcHeader::parse(&bytes)?, bytes));
                }
            }
        }
        Err(Error::NotFound)
    }

    fn delta_base(&self, header: &WolfDeltaHeader<'_>) -> Result<usize> {
        check_dimensions(header.canvas)?;
        let base = self.lookup(header.base_path)?;
        if self.entries[base].crc32 != header.base_crc32 {
            return Err(Error::Crc);
        }
        Ok(base)
    }

    pub fn read_image(&mut self, name: &str) -> Result<RgbaImage> {
        let index = self.lookup(name)?;
        let bytes = self.read_index(index)?;
        self.decode(index, bytes)
    }

    fn decode(&mut self, mut index: usize, mut bytes: Vec<u8>) -> Result<RgbaImage> {
        let mut patches = Vec::new();
        let mut patch_bytes = 0;
        let mut expected = None;
        let mut ancestors = Vec::new();
        while bytes.starts_with(delta::MAGIC) {
            if patches.len() == MAX_DELTA_DEPTH {
                return Err(Error::Limit("delta depth"));
            }
            ancestors.push(index);
            let header = WolfDeltaHeader::parse(&bytes)?;
            index = self.delta_base(&header)?;
            if ancestors.contains(&index) || expected.is_some_and(|size| size != header.canvas) {
                return Err(Error::Invalid("delta cycle or base dimensions"));
            }
            expected = Some(header.canvas);
            let canvas = rgba_bytes(header.canvas);
            let patch = rgba_bytes(header.patch);
            let workspace = if canvas <= 8 * MIB {
                2 * canvas + patch
            } else {
                canvas
            };
            patch_bytes += patch;
            if canvas + patch_bytes + workspace > 384 * MIB {
                return Err(Error::Limit("image decode budget"));
            }
            let pixels = decode_image(&bytes[header.patch_offset..], "", Some(header.patch))?;
            patches.push((
                WolfDeltaHeader {
                    base_path: "",
                    ..header
                },
                pixels,
            ));
            drop(bytes);
            bytes = self.read_index(index)?;
        }
        if bytes.starts_with(astc::MAGIC) {
            return Err(Error::Invalid("ASTC as RGBA base"));
        }
        let mut canvas = decode_image(&bytes, &self.entries[index].path, expected)?;
        for (header, patch) in patches.into_iter().rev() {
            header.apply(&mut canvas, &patch)?;
        }
        Ok(canvas)
    }

    /// SHA-256 covers the concatenated plaintext entry bodies in on-disk index order.
    pub fn inspect(&mut self, decode_all: bool) -> Result<Summary> {
        let mut summary = Summary {
            entries: self.entries.len(),
            ..Summary::default()
        };
        let mut digest = Sha256::new();
        let mut bases = vec![None; self.entries.len()];
        let mut compressed = vec![false; self.entries.len()];
        let mut failures = 0;
        let mut first_failure = None;
        for index in 0..self.entries.len() {
            let bytes = self.read_index(index)?;
            digest.update(&bytes);
            summary.bytes += bytes.len() as u64;
            let path = &self.entries[index].path;
            if bytes.starts_with(astc::MAGIC) || path.to_ascii_lowercase().ends_with(".astc") {
                WolfAstcHeader::parse(&bytes)?;
                compressed[index] = true;
                summary.astc += 1;
                continue;
            } else if bytes.starts_with(delta::MAGIC) {
                bases[index] = Some(self.delta_base(&WolfDeltaHeader::parse(&bytes)?)?);
                summary.deltas += 1;
            } else if image_format(&bytes, path).is_some() {
                summary.images += 1;
            } else {
                continue;
            }
            if decode_all {
                match self.decode(index, bytes) {
                    Ok(_) => summary.decoded += 1,
                    Err(reason) => {
                        failures += 1;
                        first_failure.get_or_insert((index, reason));
                    }
                }
            }
        }
        for mut base in bases.iter().copied() {
            let mut depth = 0;
            while let Some(index) = base {
                depth += 1;
                if depth > MAX_DELTA_DEPTH || compressed[index] {
                    return Err(Error::Invalid("delta base chain"));
                }
                base = bases[index];
            }
        }
        if let Some((index, reason)) = first_failure {
            return Err(Error::Decode {
                failed: failures,
                index,
                reason: Box::new(reason),
            });
        }
        summary.sha256 = format!("{:x}", digest.finalize());
        Ok(summary)
    }
}

fn rgba_bytes((width, height): (u32, u32)) -> u64 {
    u64::from(width) * u64::from(height) * 4
}

pub(crate) fn check_dimensions((width, height): (u32, u32)) -> Result<()> {
    if !(1..=MAX_DECODED_DIMENSION).contains(&width)
        || !(1..=MAX_DECODED_DIMENSION).contains(&height)
        || width * height > MAX_DECODED_PIXELS
    {
        return Err(Error::Dimensions { width, height });
    }
    Ok(())
}

fn image_format(bytes: &[u8], path: &str) -> Option<ImageFormat> {
    if bytes.starts_with(b"RIFF") && bytes.get(8..12) == Some(b"WEBP") {
        return Some(ImageFormat::WebP);
    }
    if bytes.starts_with(b"\x89PNG") && bytes.len() >= 8 {
        return Some(ImageFormat::Png);
    }
    if bytes.starts_with(b"\xff\xd8\xff") {
        return Some(ImageFormat::Jpeg);
    }
    if bytes.starts_with(b"BM") {
        return Some(ImageFormat::Bmp);
    }
    match path.rsplit_once('.')?.1.to_ascii_lowercase().as_str() {
        "png" => Some(ImageFormat::Png),
        "jpg" | "jpeg" => Some(ImageFormat::Jpeg),
        "webp" => Some(ImageFormat::WebP),
        "bmp" => Some(ImageFormat::Bmp),
        "tga" => Some(ImageFormat::Tga),
        _ => None,
    }
}

fn jpeg_dimensions(mut reader: Reader<'_>) -> Result<(u32, u32)> {
    let invalid = || Error::Invalid("JPEG marker stream");
    if reader.take(2)? != b"\xff\xd8" {
        return Err(invalid());
    }
    loop {
        if reader.byte()? != 255 {
            return Err(invalid());
        }
        while reader.0.first() == Some(&255) {
            reader.byte()?;
        }
        let marker = reader.byte()?;
        match marker {
            0 | 0xd9 | 0xda => return Err(invalid()),
            1 | 0xd0..=0xd8 => continue,
            _ => {}
        }
        let length = reader.u16()?.swap_bytes() as usize;
        if length < 2 {
            return Err(invalid());
        }
        if matches!(marker, 0xc0..=0xc3 | 0xc5..=0xc7 | 0xc9..=0xcb | 0xcd..=0xcf) {
            if length < 7 {
                return Err(invalid());
            }
            reader.byte()?;
            let height = reader.u16()?.swap_bytes();
            return Ok((reader.u16()?.swap_bytes().into(), height.into()));
        }
        reader.take(length - 2)?;
    }
}

fn header_dimensions(bytes: &[u8], format: ImageFormat) -> Result<(u32, u32)> {
    let mut reader = Reader(bytes);
    let dimensions = match format {
        ImageFormat::WebP => {
            reader.take(12)?;
            let chunk = reader.take(4)?;
            reader.take(4)?;
            match chunk {
                b"VP8X" => {
                    reader.take(4)?;
                    let mut dimension = || -> Result<_> {
                        Ok((u32::from(reader.u16()?) | u32::from(reader.byte()?) << 16) + 1)
                    };
                    (dimension()?, dimension()?)
                }
                b"VP8L" if reader.byte()? == 0x2f => {
                    let grid = reader.u32()?;
                    ((grid & 0x3fff) + 1, ((grid >> 14) & 0x3fff) + 1)
                }
                b"VP8 " if reader.take(3)?[0] & 1 == 0 && reader.take(3)? == b"\x9d\x01\x2a" => (
                    (reader.u16()? & 0x3fff).into(),
                    (reader.u16()? & 0x3fff).into(),
                ),
                _ => return Err(Error::Invalid("WebP header")),
            }
        }
        ImageFormat::Png => {
            if reader.take(8)? != b"\x89PNG\r\n\x1a\n" || &reader.take(8)?[4..] != b"IHDR" {
                return Err(Error::Invalid("PNG header"));
            }
            (reader.u32()?.swap_bytes(), reader.u32()?.swap_bytes())
        }
        ImageFormat::Bmp => {
            reader.take(14)?;
            match reader.u32()? {
                12 => (reader.u16()?.into(), reader.u16()?.into()),
                40.. => (reader.u32()?, (reader.u32()? as i32).unsigned_abs()),
                _ => return Err(Error::Invalid("BMP header")),
            }
        }
        ImageFormat::Jpeg => jpeg_dimensions(reader)?,
        ImageFormat::Tga if bytes.len() >= 18 => {
            reader.take(12)?;
            (reader.u16()?.into(), reader.u16()?.into())
        }
        _ => return Err(Error::Invalid("image header")),
    };
    check_dimensions(dimensions)?;
    Ok(dimensions)
}

fn decode_image(bytes: &[u8], path: &str, expected: Option<(u32, u32)>) -> Result<RgbaImage> {
    let format = image_format(bytes, path).ok_or(Error::Invalid("image format"))?;
    let dimensions = header_dimensions(bytes, format)?;
    if expected.is_some_and(|size| dimensions != size) {
        return Err(Error::Invalid("delta image dimensions"));
    }
    let mut reader = ImageReader::with_format(Cursor::new(bytes), format);
    let mut limits = Limits::default();
    limits.max_image_width = Some(MAX_DECODED_DIMENSION);
    limits.max_image_height = Some(MAX_DECODED_DIMENSION);
    limits.max_alloc = Some(384 * MIB);
    reader.limits(limits);
    let decoder = reader
        .into_decoder()
        .map_err(|_| Error::Invalid("image header"))?;
    if decoder.dimensions() != dimensions {
        return Err(Error::Invalid("image dimension mismatch"));
    }
    let image =
        image::DynamicImage::from_decoder(decoder).map_err(|_| Error::Invalid("image data"))?;
    Ok(image.into_rgba8())
}

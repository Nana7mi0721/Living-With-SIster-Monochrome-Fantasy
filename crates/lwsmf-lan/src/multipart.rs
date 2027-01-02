//! Only a bounded delimiter prefix survives a read. File limits depend on magic, not the
//! extension or part headers. The caller may commit only after the complete body validates.

use crate::http::{fields, line, MAX_HEADER_BYTES};
use crate::protection::{decode, sanitize_filename, zip_magic};
use crate::storage::{FileInfo, UploadBatch, MAX_FILES, REGULAR_LIMIT};
use crate::{LanError, Result, TransferMode};
use std::collections::HashMap;
use std::io::{BufRead, BufReader, Read};

pub const MAX_FIELD_BYTES: usize = 64 << 10;
pub const MAX_FIELDS: usize = 32;
pub const MAX_BOUNDARY: usize = 128;

fn parameters<'a>(raw: &'a str, expected: &str) -> Result<HashMap<String, &'a str>> {
    let (kind, rest) = raw.split_once(';').unwrap_or((raw, ""));
    if !kind.trim().eq_ignore_ascii_case(expected) || raw.len() > MAX_HEADER_BYTES {
        return Err(LanError::Invalid);
    }
    let mut params = HashMap::new();
    let mut quoted = false;
    let mut start = 0;
    for (offset, byte) in rest.bytes().chain(*b";").enumerate() {
        match byte {
            b'"' => quoted = !quoted,
            b';' if !quoted => {
                let segment = rest[start..offset].trim();
                start = offset + 1;
                let (key, value) = segment.split_once('=').ok_or(LanError::Invalid)?;
                let key = key.trim().to_ascii_lowercase();
                let value = value.trim();
                let value = value
                    .strip_prefix('"')
                    .and_then(|tail| tail.strip_suffix('"'))
                    .unwrap_or(value);
                if key.is_empty() || value.contains('"') || params.insert(key, value).is_some() {
                    return Err(LanError::Invalid);
                }
            }
            _ => {}
        }
    }
    if quoted {
        return Err(LanError::Invalid);
    }
    Ok(params)
}

pub fn boundary(content_type: &str) -> Result<&str> {
    let params = parameters(content_type, "multipart/form-data")?;
    let value = params.get("boundary").ok_or(LanError::Invalid)?;
    if value.is_empty()
        || value.len() > MAX_BOUNDARY
        || !value.bytes().all(|byte| (32..=126).contains(&byte))
    {
        return Err(LanError::Invalid);
    }
    Ok(value)
}

fn filename(disposition: &str) -> Result<Option<String>> {
    let params = parameters(disposition, "form-data")?;
    let extended = params
        .get("filename*")
        .map(|raw| {
            let encoded = raw.split_once("''").map_or(*raw, |(_, value)| value);
            decode(encoded, false)
        })
        .transpose()?;
    let name = extended
        .as_deref()
        .filter(|name| !name.is_empty())
        .or_else(|| params.get("filename").copied());
    name.filter(|value| !value.is_empty())
        .map(sanitize_filename)
        .transpose()
}

fn copy_part(
    input: &mut dyn BufRead,
    delimiter: &[u8],
    emit: &mut dyn FnMut(&[u8]) -> Result<()>,
) -> Result<bool> {
    let mut matched = 0;
    loop {
        let data = input.fill_buf()?;
        if data.is_empty() {
            return Err(LanError::Invalid);
        }
        if matched == delimiter.len() {
            if matches!(data[0], b'-' | b'\r') {
                let mut suffix = [0; 2];
                input.read_exact(&mut suffix)?;
                match &suffix {
                    b"--" => return Ok(true),
                    b"\r\n" => return Ok(false),
                    _ => return Err(LanError::Invalid),
                }
            }
            emit(delimiter)?;
            matched = 0;
            continue;
        }
        if matched == 0 && data[0] != b'\r' {
            let len = data
                .iter()
                .position(|&byte| byte == b'\r')
                .unwrap_or(data.len());
            emit(&data[..len])?;
            input.consume(len);
        } else if data[0] == delimiter[matched] {
            matched += 1;
            input.consume(1);
        } else {
            emit(&delimiter[..matched])?;
            matched = 0;
        }
    }
}

pub fn parse(
    input: &mut dyn Read,
    content_type: &str,
    mode: TransferMode,
    batch: &mut dyn UploadBatch,
) -> Result<usize> {
    let boundary = boundary(content_type)?;
    let first = format!("--{boundary}");
    let delimiter = format!("\r\n{first}");
    let mut reader = BufReader::with_capacity(64 << 10, input.take(mode.request_limit() + 1));
    let mut preamble = MAX_HEADER_BYTES;
    while line(&mut reader, &mut preamble)? != first {}
    let mut file_count = 0;
    let mut field_count = 0;
    loop {
        let headers = fields(&mut reader, MAX_HEADER_BYTES, 32)?;
        if headers.contains_key("transfer-encoding")
            || headers.contains_key("content-transfer-encoding")
        {
            return Err(LanError::Invalid);
        }
        let disposition = headers
            .get("content-disposition")
            .ok_or(LanError::Invalid)?;
        let last = if let Some(name) = filename(disposition)? {
            file_count += 1;
            if file_count > MAX_FILES
                || (mode == TransferMode::Mod && !name.to_ascii_lowercase().ends_with(".zip"))
            {
                return Err(LanError::Invalid);
            }
            let mime = headers
                .get("content-type")
                .filter(|value| !value.is_empty())
                .map_or("application/octet-stream", String::as_str);
            let mut output = batch.open_file(FileInfo {
                name: &name,
                content_type: mime,
            })?;
            let mut size = 0;
            let mut head = Vec::with_capacity(4);
            let last = copy_part(&mut reader, delimiter.as_bytes(), &mut |data| {
                head.extend_from_slice(&data[..data.len().min(4 - head.len())]);
                let limit = if zip_magic(&head) {
                    mode.zip_limit()
                } else {
                    REGULAR_LIMIT
                };
                if mode == TransferMode::Mod && head.len() == 4 && !zip_magic(&head) {
                    return Err(LanError::Invalid);
                }
                size += data.len() as u64;
                if size > limit {
                    return Err(LanError::TooLarge);
                }
                output.write_all(data)?;
                Ok(())
            })?;
            if size == 0 || (mode == TransferMode::Mod && !zip_magic(&head)) {
                return Err(LanError::Invalid);
            }
            output.flush()?;
            last
        } else {
            field_count += 1;
            if field_count > MAX_FIELDS {
                return Err(LanError::Invalid);
            }
            let mut size = 0;
            copy_part(&mut reader, delimiter.as_bytes(), &mut |data| {
                size += data.len();
                if size > MAX_FIELD_BYTES {
                    return Err(LanError::Invalid);
                }
                Ok(())
            })?
        };
        if last {
            break;
        }
    }
    if !reader.fill_buf()?.is_empty() {
        let mut end = [0; 2];
        reader.read_exact(&mut end)?;
        if end != *b"\r\n" || !reader.fill_buf()?.is_empty() {
            return Err(LanError::Invalid);
        }
    }
    if reader.get_ref().limit() == 0 {
        return Err(LanError::TooLarge);
    }
    if file_count == 0 {
        return Err(LanError::Invalid);
    }
    Ok(file_count)
}

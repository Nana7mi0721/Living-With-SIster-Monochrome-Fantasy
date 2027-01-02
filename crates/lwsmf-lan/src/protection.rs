//! Pairing is header-only on API routes. Neither cookies nor a browser-supplied Host grant access.

use crate::{LanError, Result};
use lwsmf_vfs::mod_config::is_windows_reserved_name;
use sha2::{Digest, Sha256};
use std::net::SocketAddrV4;

pub fn token_matches(expected: &str, provided: &str) -> bool {
    if expected.is_empty() || provided.is_empty() {
        return false;
    }
    let left = Sha256::digest(expected.as_bytes());
    let right = Sha256::digest(provided.as_bytes());
    let mut difference = 0;
    for (first, second) in left.iter().zip(right) {
        difference |= std::hint::black_box(first ^ second);
    }
    difference == 0
}

pub fn valid_pin(pin: &str) -> bool {
    pin.len() == 6 && pin.bytes().all(|byte| byte.is_ascii_digit())
}

pub fn check_origin(
    local: SocketAddrV4,
    host: &str,
    origin: Option<&str>,
    fetch_site: Option<&str>,
) -> Result<()> {
    let mut authority = local.ip().to_string();
    if local.port() != 80 {
        authority = local.to_string();
    }
    if host != authority && host != local.to_string() {
        return Err(LanError::Forbidden);
    }
    if origin.is_some_and(|value| value != format!("http://{authority}"))
        || fetch_site.is_some_and(|value| !matches!(value, "same-origin" | "none"))
    {
        return Err(LanError::Forbidden);
    }
    Ok(())
}

pub(crate) fn decode(raw: &str, plus_space: bool) -> Result<String> {
    let mut decoded = Vec::with_capacity(raw.len());
    let mut bytes = raw.bytes();
    while let Some(byte) = bytes.next() {
        decoded.push(match byte {
            b'%' => {
                let mut digit = || {
                    bytes
                        .next()
                        .and_then(|part| char::from(part).to_digit(16))
                        .ok_or(LanError::Invalid)
                };
                (digit()? * 16 + digit()?) as u8
            }
            b'+' if plus_space => b' ',
            _ => byte,
        });
    }
    let value = String::from_utf8(decoded).map_err(|_| LanError::Invalid)?;
    if value.chars().any(char::is_control) {
        return Err(LanError::Invalid);
    }
    Ok(value)
}

pub(crate) fn encode(raw: &str) -> String {
    const HEX: &[u8] = b"0123456789ABCDEF";
    let mut output = String::new();
    for byte in raw.bytes() {
        if byte.is_ascii_alphanumeric() || b"-._~".contains(&byte) {
            output.push(char::from(byte));
        } else {
            output.push('%');
            output.push(HEX[(byte >> 4) as usize] as char);
            output.push(HEX[(byte & 15) as usize] as char);
        }
    }
    output
}

pub fn sanitize_filename(raw: &str) -> Result<String> {
    let name = raw.trim();
    if name.is_empty()
        || name.ends_with('.')
        || raw.contains("..")
        || raw.chars().any(char::is_control)
        || raw.contains(['/', '\\', ':', '<', '>', '"', '|', '?', '*'])
        || is_windows_reserved_name(name)
    {
        return Err(LanError::Invalid);
    }
    if name.len() <= 200 {
        return Ok(name.to_owned());
    }
    let extension = name
        .rfind('.')
        .filter(|&offset| offset > 0 && name.len() - offset <= 32)
        .map_or("", |offset| &name[offset..]);
    let mut end = 200 - extension.len();
    while !name.is_char_boundary(end) {
        end -= 1;
    }
    let stem = name[..end].trim_end_matches(['.', ' ']);
    if stem.is_empty() || is_windows_reserved_name(stem) {
        return Err(LanError::Invalid);
    }
    Ok(format!("{stem}{extension}"))
}

pub fn safe_mod_name(name: &str) -> bool {
    name.encode_utf16().count() <= 128
        && !name.starts_with('.')
        && name.len() >= 5
        && name.to_ascii_lowercase().ends_with(".zip")
        && !name[..name.len() - 4].ends_with(['.', ' '])
        && sanitize_filename(name).is_ok_and(|clean| clean == name)
}

pub fn native_save(name: &str) -> bool {
    let lower = name.to_ascii_lowercase();
    let slot = |digits: &str| {
        digits.bytes().all(|byte| byte.is_ascii_digit())
            && matches!(digits.parse::<u8>(), Ok(1..=99))
    };
    match lower.as_str() {
        "quicksave.json" | "system.json" | "system2.json" => true,
        _ => {
            if let Some(digits) = lower
                .strip_prefix("save_")
                .and_then(|tail| tail.strip_suffix(".json"))
            {
                return digits.len() == 2 && slot(digits);
            }
            lower
                .strip_prefix("save")
                .and_then(|tail| {
                    tail.strip_suffix(".jpg")
                        .or_else(|| tail.strip_suffix(".jpeg"))
                })
                .is_some_and(|digits| digits.len() <= 2 && slot(digits))
        }
    }
}

pub fn zip_magic(bytes: &[u8]) -> bool {
    matches!(
        bytes.get(..4),
        Some(b"PK\x03\x04" | b"PK\x05\x06" | b"PK\x07\x08")
    )
}

//! RPG Maker MV LZ-String over UTF-16 code units and standard Base64.

use std::collections::{HashMap, HashSet};

pub const DEFAULT_MAX_OUTPUT_CHARS: usize = 4 * 1024 * 1024;
const BASE64: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

pub struct LzStringCodec;

impl LzStringCodec {
    pub fn compress_to_base64(input: &str) -> String {
        compress_to_base64(input)
    }

    pub fn decompress_from_base64(input: &str, max_output_chars: usize) -> Option<String> {
        decompress_from_base64(input, max_output_chars)
    }
}

pub fn compress_to_base64(input: &str) -> String {
    let units = input.encode_utf16().collect::<Vec<_>>();
    let words = compress_units(&units);
    let mut bytes = Vec::with_capacity(words.len() * 2);
    for word in words {
        bytes.extend_from_slice(&word.to_be_bytes());
    }
    encode_base64(&bytes)
}

pub fn decompress_from_base64(input: &str, max_output_chars: usize) -> Option<String> {
    if input.is_empty() || max_output_chars == 0 || input.len() > 16 * 1024 * 1024 {
        return None;
    }
    let clean = input
        .chars()
        .filter(|ch| !matches!(ch, ' ' | '\t' | '\r' | '\n'))
        .collect::<String>();
    if clean.is_empty() || clean.len() % 4 != 0 || clean.len() / 4 * 3 > 8 * 1024 * 1024 {
        return None;
    }
    let raw = decode_base64(clean.as_bytes())?;
    if raw.is_empty() || raw.len() % 2 != 0 {
        return None;
    }
    let units = raw
        .chunks_exact(2)
        .map(|pair| u16::from_be_bytes([pair[0], pair[1]]))
        .collect::<Vec<_>>();
    decompress_units(&units, max_output_chars)
}

struct BitWriter {
    enlarge_in: usize,
    num_bits: usize,
    result: Vec<u16>,
    bit_buffer: u32,
    bit_count: usize,
}

impl BitWriter {
    fn write_bits(&mut self, mut value: usize, count: usize) {
        for _ in 0..count {
            self.bit_buffer = (self.bit_buffer << 1) | (value as u32 & 1);
            if self.bit_count == 15 {
                self.result.push(self.bit_buffer as u16);
                self.bit_buffer = 0;
                self.bit_count = 0;
            } else {
                self.bit_count += 1;
            }
            value >>= 1;
        }
    }

    fn emit_token(
        &mut self,
        node: usize,
        pending_singles: &mut HashSet<usize>,
        first_chars: &[u16],
    ) {
        if pending_singles.remove(&node) {
            let first = first_chars[node] as usize;
            if first < 256 {
                self.write_bits(0, self.num_bits);
                self.write_bits(first, 8);
            } else {
                self.write_bits(1, self.num_bits);
                self.write_bits(first, 16);
            }
            self.enlarge_in -= 1;
            if self.enlarge_in == 0 {
                self.enlarge_in = 1usize << self.num_bits;
                self.num_bits += 1;
            }
        } else {
            self.write_bits(node, self.num_bits);
        }
        self.enlarge_in -= 1;
        if self.enlarge_in == 0 {
            self.enlarge_in = 1usize << self.num_bits;
            self.num_bits += 1;
        }
    }
}

fn compress_units(input: &[u16]) -> Vec<u16> {
    let mut edges = HashMap::<(usize, u16), usize>::with_capacity(input.len().clamp(64, 4096));
    let mut pending_singles = HashSet::<usize>::new();
    let mut first_chars = vec![0u16; 3];
    let mut dictionary_size = 3usize;
    let mut writer = BitWriter {
        enlarge_in: 2,
        num_bits: 2,
        result: Vec::with_capacity(input.len().max(16) / 4),
        bit_buffer: 0,
        bit_count: 0,
    };

    let mut current = 0usize;
    for &unit in input {
        let single = if let Some(&node) = edges.get(&(0, unit)) {
            node
        } else {
            let node = dictionary_size;
            dictionary_size += 1;
            edges.insert((0, unit), node);
            first_chars.push(unit);
            pending_singles.insert(node);
            node
        };
        if current == 0 {
            current = single;
            continue;
        }
        if let Some(&node) = edges.get(&(current, unit)) {
            current = node;
            continue;
        }
        writer.emit_token(current, &mut pending_singles, &first_chars);
        edges.insert((current, unit), dictionary_size);
        first_chars.push(first_chars[current]);
        dictionary_size += 1;
        current = single;
    }
    if current != 0 {
        writer.emit_token(current, &mut pending_singles, &first_chars);
    }
    writer.write_bits(2, writer.num_bits);
    loop {
        writer.bit_buffer <<= 1;
        if writer.bit_count == 15 {
            writer.result.push(writer.bit_buffer as u16);
            break;
        }
        writer.bit_count += 1;
    }
    writer.result
}

fn decompress_units(units: &[u16], max_output_chars: usize) -> Option<String> {
    if units.is_empty() {
        return None;
    }
    let max_dictionary_entries = max_output_chars.clamp(64, 512 * 1024);
    let max_dictionary_chars = (max_output_chars as u64).saturating_mul(4).max(1024);
    let mut dictionary = vec![None::<Vec<u16>>; 3];
    let mut dictionary_chars = 0u64;
    let mut dictionary_count = 3usize;
    let mut enlarge_in = 4usize;
    let mut num_bits = 3usize;
    let mut position = 0x8000u16;
    let mut index = 1usize;
    let mut current = units[0];
    let mut overread = false;

    fn read_bits(
        count: usize,
        position: &mut u16,
        index: &mut usize,
        current: &mut u16,
        units: &[u16],
        overread: &mut bool,
    ) -> usize {
        let mut value = 0usize;
        let mut power = 1usize;
        for _ in 0..count {
            if *position == 0 {
                if *index >= units.len() {
                    *overread = true;
                    return 0;
                }
                *current = units[*index];
                *index += 1;
                *position = 0x8000;
            }
            if *current & *position != 0 {
                value |= power;
            }
            *position >>= 1;
            power <<= 1;
        }
        value
    }

    fn add_entry(
        dictionary: &mut Vec<Option<Vec<u16>>>,
        dictionary_count: &mut usize,
        dictionary_chars: &mut u64,
        entry: Vec<u16>,
        max_entries: usize,
        max_chars: u64,
    ) -> Option<usize> {
        if *dictionary_count >= max_entries
            || entry.len() as u64 > max_chars.saturating_sub(*dictionary_chars)
        {
            return None;
        }
        if *dictionary_count == dictionary.len() {
            dictionary.push(None);
        }
        let entry_index = *dictionary_count;
        *dictionary_count += 1;
        *dictionary_chars += entry.len() as u64;
        dictionary[entry_index] = Some(entry);
        Some(entry_index)
    }

    let code = read_bits(
        2,
        &mut position,
        &mut index,
        &mut current,
        units,
        &mut overread,
    );
    if overread {
        return None;
    }
    let first = match code {
        0 => vec![read_bits(
            8,
            &mut position,
            &mut index,
            &mut current,
            units,
            &mut overread,
        ) as u16],
        1 => vec![read_bits(
            16,
            &mut position,
            &mut index,
            &mut current,
            units,
            &mut overread,
        ) as u16],
        2 => return Some(String::new()),
        _ => return None,
    };
    if overread || first.len() > max_output_chars {
        return None;
    }
    add_entry(
        &mut dictionary,
        &mut dictionary_count,
        &mut dictionary_chars,
        first.clone(),
        max_dictionary_entries,
        max_dictionary_chars,
    )?;
    let mut output = first.clone();
    let mut previous = first;
    loop {
        if num_bits >= 30 {
            return None;
        }
        let mut code = read_bits(
            num_bits,
            &mut position,
            &mut index,
            &mut current,
            units,
            &mut overread,
        );
        if overread {
            return None;
        }
        let mut entry = match code {
            0 | 1 => {
                let bits = if code == 0 { 8 } else { 16 };
                let unit = read_bits(
                    bits,
                    &mut position,
                    &mut index,
                    &mut current,
                    units,
                    &mut overread,
                ) as u16;
                if overread {
                    return None;
                }
                let value = vec![unit];
                code = add_entry(
                    &mut dictionary,
                    &mut dictionary_count,
                    &mut dictionary_chars,
                    value.clone(),
                    max_dictionary_entries,
                    max_dictionary_chars,
                )?;
                enlarge_in = enlarge_in.checked_sub(1)?;
                value
            }
            2 => break,
            value if value < dictionary_count => dictionary[value].clone()?,
            value if value == dictionary_count => {
                let mut value = previous.clone();
                value.push(previous[0]);
                value
            }
            _ => return None,
        };
        if enlarge_in == 0 {
            enlarge_in = 1usize << num_bits;
            num_bits += 1;
        }
        if output.len().saturating_add(entry.len()) > max_output_chars {
            return None;
        }
        output.extend_from_slice(&entry);
        let mut new_entry = previous.clone();
        new_entry.push(entry[0]);
        add_entry(
            &mut dictionary,
            &mut dictionary_count,
            &mut dictionary_chars,
            new_entry,
            max_dictionary_entries,
            max_dictionary_chars,
        )?;
        enlarge_in = enlarge_in.checked_sub(1)?;
        previous = std::mem::take(&mut entry);
        if enlarge_in == 0 {
            enlarge_in = 1usize << num_bits;
            num_bits += 1;
        }
    }
    String::from_utf16(&output).ok()
}

fn encode_base64(bytes: &[u8]) -> String {
    let mut output = String::with_capacity(bytes.len().div_ceil(3) * 4);
    for chunk in bytes.chunks(3) {
        let value = (chunk[0] as u32) << 16
            | (chunk.get(1).copied().unwrap_or(0) as u32) << 8
            | chunk.get(2).copied().unwrap_or(0) as u32;
        output.push(BASE64[(value >> 18 & 63) as usize] as char);
        output.push(BASE64[(value >> 12 & 63) as usize] as char);
        output.push(if chunk.len() > 1 {
            BASE64[(value >> 6 & 63) as usize] as char
        } else {
            '='
        });
        output.push(if chunk.len() > 2 {
            BASE64[(value & 63) as usize] as char
        } else {
            '='
        });
    }
    output
}

fn decode_base64(bytes: &[u8]) -> Option<Vec<u8>> {
    let mut output = Vec::with_capacity(bytes.len() / 4 * 3);
    for (chunk_index, chunk) in bytes.chunks_exact(4).enumerate() {
        let last = chunk_index + 1 == bytes.len() / 4;
        if chunk[0] == b'=' || chunk[1] == b'=' {
            return None;
        }
        let first = base64_value(chunk[0])?;
        let second = base64_value(chunk[1])?;
        let third = match chunk[2] {
            b'=' if last && chunk[3] == b'=' => 0,
            b'=' => return None,
            value => base64_value(value)?,
        };
        let fourth = match chunk[3] {
            b'=' if last => 0,
            b'=' => return None,
            value => base64_value(value)?,
        };
        if chunk[2] == b'=' && (second & 0x0f) != 0 {
            return None;
        }
        if chunk[3] == b'=' && chunk[2] != b'=' && (third & 0x03) != 0 {
            return None;
        }
        let value = (first << 18) | (second << 12) | (third << 6) | fourth;
        output.push((value >> 16) as u8);
        if chunk[2] != b'=' {
            output.push((value >> 8) as u8);
        }
        if chunk[3] != b'=' {
            output.push(value as u8);
        }
    }
    Some(output)
}

fn base64_value(byte: u8) -> Option<u32> {
    BASE64
        .iter()
        .position(|candidate| *candidate == byte)
        .map(|position| position as u32)
}

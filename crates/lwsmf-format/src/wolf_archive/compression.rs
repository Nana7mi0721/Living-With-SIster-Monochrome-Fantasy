//! DXLib stores the Huffman header MSB first and the body LSB first. Equal weights favor lower node IDs.

use super::MAX_ENTRY_BYTES;
use crate::{common::Reader, Error, Result};
use std::cmp::Reverse;
use std::collections::BinaryHeap;

struct Bits<'a> {
    data: &'a [u8],
    position: usize,
}

impl Bits<'_> {
    fn msb(&mut self, count: usize) -> Result<usize> {
        if count > 32 {
            return Err(Error::Invalid("Huffman field width"));
        }
        let mut value = 0;
        for _ in 0..count {
            let byte = *self
                .data
                .get(self.position / 8)
                .ok_or(Error::Invalid("Huffman header"))?;
            value = value << 1 | ((byte >> (7 - self.position % 8)) & 1) as usize;
            self.position += 1;
        }
        Ok(value)
    }
}

pub fn huffman_decode(input: &[u8]) -> Result<Vec<u8>> {
    huffman_bounded(input, MAX_ENTRY_BYTES, usize::MAX)
}

pub(super) fn huffman_bounded(input: &[u8], limit: usize, steps: usize) -> Result<Vec<u8>> {
    let mut bits = Bits {
        data: input,
        position: 0,
    };
    let width = bits.msb(6)? + 1;
    let size = bits.msb(width)?;
    if size > limit.min(MAX_ENTRY_BYTES) {
        return Err(Error::Limit("Huffman output"));
    }
    let width = bits.msb(6)? + 1;
    bits.msb(width)?;
    let mut nodes = BinaryHeap::with_capacity(256);
    let mut weight = 0u16;
    for symbol in 0..256usize {
        let width = (bits.msb(3)? + 1) * 2;
        let minus = bits.msb(1)? != 0;
        let diff = bits.msb(width)? as u16;
        weight = if symbol != 0 && minus {
            weight.wrapping_sub(diff)
        } else {
            weight.wrapping_add(diff)
        };
        nodes.push(Reverse((u32::from(weight), symbol)));
    }
    let body = &input[bits.position.div_ceil(8)..];
    if size > body.len().saturating_mul(8) {
        return Err(Error::Invalid("truncated Huffman body"));
    }
    let mut children = [[0; 2]; 255];
    for (index, pair) in children.iter_mut().enumerate() {
        let Reverse((left_weight, left)) = nodes.pop().unwrap();
        let Reverse((right_weight, right)) = nodes.pop().unwrap();
        *pair = [left, right];
        nodes.push(Reverse((left_weight + right_weight, index + 256)));
    }
    let mut output = Vec::with_capacity(size);
    let mut position = 0;
    for _ in 0..size {
        let mut node = 510;
        while node >= 256 {
            if position >= steps {
                return Err(Error::Limit("Huffman steps"));
            }
            let byte = *body
                .get(position / 8)
                .ok_or(Error::Invalid("Huffman body"))?;
            node = children[node - 256][((byte >> (position % 8)) & 1) as usize];
            position += 1;
        }
        output.push(node as u8);
    }
    Ok(output)
}

pub fn lz_decode(input: &[u8]) -> Result<Vec<u8>> {
    lz_bounded(input, None)
}

pub(super) fn lz_bounded(input: &[u8], expected: Option<usize>) -> Result<Vec<u8>> {
    let mut header = Reader(input);
    let size = header.u32()? as usize;
    let end = header.u32()? as usize;
    let marker = header.byte()?;
    if size > MAX_ENTRY_BYTES || expected.is_some_and(|len| size != len) {
        return Err(Error::Invalid("LZ output size"));
    }
    let mut reader = Reader(input.get(9..end).ok_or(Error::Invalid("LZ extent"))?);
    let mut output = Vec::with_capacity(size);
    while !reader.0.is_empty() {
        if output.len() == size {
            return Err(Error::Invalid("LZ overflow"));
        }
        let byte = reader.byte()?;
        if byte != marker {
            output.push(byte);
            continue;
        }
        let next = reader.byte()?;
        if next == marker {
            output.push(marker);
            continue;
        }
        let code = next - u8::from(next > marker);
        let mut run = (code >> 3) as usize;
        if code & 4 != 0 {
            run |= (reader.byte()? as usize) << 5;
        }
        run += 4;
        let distance = match code & 3 {
            0 => reader.byte()? as usize,
            1 => reader.u16()? as usize,
            2 => reader.u16()? as usize | (reader.byte()? as usize) << 16,
            _ => return Err(Error::Invalid("LZ distance width")),
        } + 1;
        if distance > output.len() || run > size - output.len() {
            return Err(Error::Invalid("LZ back-reference"));
        }
        for _ in 0..run {
            output.push(output[output.len() - distance]);
        }
    }
    if output.len() != size {
        return Err(Error::Invalid("LZ output length"));
    }
    Ok(output)
}

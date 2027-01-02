use lwsmf_format::common::crc32;
use lwsmf_format::wolf_archive::*;
use std::io::Cursor;

fn lz(size: u32, body: &[u8]) -> Vec<u8> {
    let mut data = size.to_le_bytes().to_vec();
    data.extend((9 + body.len() as u32).to_le_bytes());
    data.push(255);
    data.extend(body);
    data
}

fn literal(data: &[u8]) -> Vec<u8> {
    let mut body = Vec::new();
    for &byte in data {
        body.push(byte);
        if byte == 255 {
            body.push(byte);
        }
    }
    lz(data.len() as u32, &body)
}

fn huffman(bytes: &[u8]) -> Vec<u8> {
    let mut bits = Vec::new();
    for _ in 0..2 {
        for (number, width) in [(15, 6), (bytes.len(), 16)] {
            for bit in (0..width).rev() {
                bits.push(((number >> bit) & 1) as u8);
            }
        }
    }
    bits.resize((bits.len() + 256 * 6).next_multiple_of(8), 0);
    let mut encoded: Vec<_> = bits
        .chunks_exact(8)
        .map(|chunk| chunk.iter().fold(0u8, |value, bit| value << 1 | bit))
        .collect();
    encoded.extend(bytes.iter().map(|byte| byte.reverse_bits()));
    encoded
}

#[test]
fn huffman_equal_weights_and_bit_order_are_stable() {
    let bytes: Vec<_> = (0..=255).collect();
    let encoded = huffman(&bytes);
    assert_eq!(huffman_decode(&encoded).unwrap(), bytes);
    assert!(huffman_decode(&huffman(b"")).unwrap().is_empty());
    for end in [0, 3, 100, encoded.len() - 1] {
        assert!(huffman_decode(&encoded[..end]).is_err());
    }
    assert!(huffman_decode(&[255; 512]).is_err());
}

#[test]
fn lz_all_distance_widths_overlap_and_escape() {
    for width in 0..=2 {
        let mut bytes = vec![65, 66, 255, 16 + width, 1];
        bytes.resize(bytes.len() + width as usize, 0);
        assert_eq!(lz_decode(&lz(8, &bytes)).unwrap(), b"ABABABAB");
    }
    assert_eq!(
        lz_decode(&lz(37, &[255, 255, 255, 4, 1, 0])).unwrap(),
        vec![255; 37]
    );
    for input in [
        lz(1, &[255]),
        lz(5, &[1, 255, 3]),
        lz(4, &[255, 0, 0]),
        lz(2, &[1, 255, 0, 0]),
        lz(2, &[1]),
        lz(u32::MAX, &[]),
    ] {
        assert!(lz_decode(&input).is_err());
    }
}

#[test]
fn key_bytes_follow_even_and_odd_crc_and_signed_position() {
    let result = key_create_v8(b"a");
    assert_eq!(&result[..4], &crc32(b"aXIAC").to_le_bytes());
    assert_eq!(&result[4..], &crc32(b"DLBR").to_le_bytes()[..3]);
    let mut bytes = [0; 4];
    key_conv_v6(&mut bytes, b"abc", -1);
    assert_eq!(&bytes, b"cabc");
    key_conv_v8(&mut bytes, b"bad", 2);
    assert_eq!(&bytes, b"cabc");
}

fn push(bytes: &mut Vec<u8>, value: u64, wide: bool) {
    bytes.extend(&value.to_le_bytes()[..if wide { 8 } else { 4 }]);
}

fn names(head: &mut Vec<u8>, upper: &[u8], original: &[u8]) {
    let size = (upper.len() + 1).next_multiple_of(4);
    head.extend(((size / 4) as u16).to_le_bytes());
    head.extend(
        upper
            .iter()
            .fold(0u16, |sum, &byte| sum.wrapping_add(u16::from(byte)))
            .to_le_bytes(),
    );
    head.extend(upper);
    head.resize(head.len() + size - upper.len(), 0);
    head.extend(original);
    head.push(0);
}

fn archive(version: u16, key: &[u8], cp932: bool, compressed: bool, split: bool) -> Vec<u8> {
    let wide = version == 8;
    let mut head = Vec::new();
    names(&mut head, b"DIR", b"Dir");
    let name_pos = head.len() as u64;
    let upper = if cp932 {
        b"\x82\xa0".as_slice()
    } else {
        "雪".as_bytes()
    };
    names(&mut head, upper, upper);
    let file_pos = head.len() as u64;
    let plain = if split {
        vec![65; 2400]
    } else {
        b"hello".to_vec()
    };
    let mut payload = if compressed {
        literal(&plain)
    } else {
        plain.clone()
    };
    let press = if compressed {
        payload.len() as u64
    } else {
        u64::MAX
    };
    let mut huff = u64::MAX;
    if wide && (compressed || split) {
        if split {
            let edge = huffman(&[&payload[..1024], &payload[payload.len() - 1024..]].concat());
            huff = edge.len() as u64;
            payload = [edge.as_slice(), &payload[1024..payload.len() - 1024]].concat();
        } else {
            payload = huffman(&payload);
            huff = payload.len() as u64;
        }
    }
    for (name, attribute, address) in [(0, 16, if wide { 32 } else { 16 }), (name_pos, 0, 0)] {
        push(&mut head, name, wide);
        push(&mut head, attribute, wide);
        head.extend([0; 24]);
        for value in [address, plain.len() as u64, press] {
            push(&mut head, value, wide);
        }
        if wide {
            push(&mut head, huff, true);
        }
    }
    let dir_pos = head.len() as u64;
    for first in [0, if wide { 72 } else { 44 }] {
        for value in [0, 0, 1, first] {
            push(&mut head, value, wide);
        }
    }
    let start = if wide { 64 } else { 28 };
    let mut header = b"DX".to_vec();
    header.extend(version.to_le_bytes());
    header.extend((head.len() as u32).to_le_bytes());
    for value in [start, start + payload.len() as u64, file_pos, dir_pos] {
        push(&mut header, value, wide);
    }
    header.extend(if cp932 { 932u32 } else { 65001u32 }.to_le_bytes());
    if wide {
        let flags = u32::from(key.is_empty()) | (u32::from(!compressed) << 1) | (314 << 16);
        header.extend(flags.to_le_bytes());
        header.push(if split { 1 } else { 255 });
        header.resize(64, 0);
        if compressed {
            head = huffman(&literal(&head));
        }
        if !key.is_empty() {
            key_conv_v8(&mut head, &key_create_v8(key), 0);
            let combined = [key, upper, b"DIR"].concat();
            key_conv_v8(&mut payload, &key_create_v8(&combined), plain.len() as i64);
        }
    } else {
        key_conv_v6(&mut head, key, 0);
        key_conv_v6(&mut payload, key, 0);
    }
    [header, payload, head].concat()
}

#[test]
fn archive_legacy_versions_decode_cp932_directories_and_lz() {
    for version in [6, 7] {
        for key in [KEY_V201, KEY_V210, KEY_V220, KEY_V2225, &[]] {
            let data = archive(version, key, true, true, false);
            let mut reader = WolfArchiveReader::from_reader(Cursor::new(data)).unwrap();
            assert_eq!(reader.header().version, version);
            assert_eq!(reader.is_encrypted(), !key.is_empty());
            assert_eq!(reader.read("/dIr\\あ").unwrap(), b"hello");
        }
    }
}

#[test]
fn archive_v8_compressed_header_split_edges_and_ancestor_keys() {
    for key in [KEY_V314, &[]] {
        for compressed in [true, false] {
            for split in [true, false] {
                let data = archive(8, key, false, compressed, split);
                let mut reader = WolfArchiveReader::from_reader(Cursor::new(data)).unwrap();
                assert_eq!(reader.entries().len(), 1);
                assert_eq!(
                    reader.read("dir/雪").unwrap(),
                    if split {
                        vec![65; 2400]
                    } else {
                        b"hello".to_vec()
                    }
                );
            }
        }
    }
}

#[test]
fn archive_bounds_parity_and_cycles_are_checked() {
    let data = archive(8, &[], false, false, false);
    let head = 64 + 5;
    let file = head + 24;
    for position in [0, 2, 7, 23, 31, 39, head + 2, head + 14, file + 40] {
        let mut bad = data.clone();
        bad[position] ^= 255;
        assert!(WolfArchiveReader::from_reader(Cursor::new(bad)).is_err());
    }
    let mut cycle = data.clone();
    cycle[file + 40] = 0;
    assert!(WolfArchiveReader::from_reader(Cursor::new(cycle)).is_err());
    let mut oversized = data;
    oversized[file + 72 + 48 + 3] = 5;
    assert!(WolfArchiveReader::from_reader(Cursor::new(oversized))
        .unwrap()
        .read("dir/雪")
        .is_err());
}

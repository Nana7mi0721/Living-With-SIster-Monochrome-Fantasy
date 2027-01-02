use image::{ImageFormat, Rgba, RgbaImage};
use lwsmf_format::astc::{expected_payload_bytes, WolfAstcHeader};
use lwsmf_format::common::crc32;
use lwsmf_format::delta::WolfDeltaHeader;
use lwsmf_format::media_pak::{xor_bytes, MediaPakReader};
use lwsmf_format::Error;
use std::io::Cursor;

const TINY: &[u8] = include_bytes!("../../../../godot/tests/fixtures/media_pack_tiny.pak");
const DELTA: &[u8] = include_bytes!("../../../../godot/tests/fixtures/media_pack_delta_tiny.pak");

fn pack(entries: &[(&str, &[u8])]) -> Vec<u8> {
    let mut bytes = b"WOLFMPK1\x01\0\0\0".to_vec();
    bytes.extend((entries.len() as u32).to_le_bytes());
    bytes.resize(32, 0);
    let mut index = Vec::new();
    for &(name, data) in entries {
        index.extend((name.len() as u16).to_le_bytes());
        index.extend((bytes.len() as u64).to_le_bytes());
        index.extend((data.len() as u64).to_le_bytes());
        index.extend(crc32(data).to_le_bytes());
        index.extend(name.as_bytes());
        bytes.extend(data);
        bytes.resize(bytes.len().next_multiple_of(16), 0);
    }
    let offset = bytes.len() as u64;
    bytes[16..24].copy_from_slice(&offset.to_le_bytes());
    bytes[24..32].copy_from_slice(&(index.len() as u64).to_le_bytes());
    bytes.extend(index);
    xor_bytes(&mut bytes[32..], 32);
    bytes
}

fn png(channels: [u8; 4]) -> Vec<u8> {
    let mut buffer = Cursor::new(Vec::new());
    RgbaImage::from_pixel(1, 1, Rgba(channels))
        .write_to(&mut buffer, ImageFormat::Png)
        .unwrap();
    buffer.into_inner()
}

fn delta(name: &[u8], base: &[u8], mode: u8, patch: &[u8]) -> Vec<u8> {
    let mut bytes = b"WOLFDLT2".to_vec();
    bytes.extend([mode, 0]);
    for size in [name.len() as u16, 1, 1, 0, 0, 1, 1] {
        bytes.extend(size.to_le_bytes());
    }
    bytes.extend(crc32(base).to_le_bytes());
    bytes.extend(name);
    bytes.extend(patch);
    bytes
}

fn astc() -> Vec<u8> {
    let mut bytes = b"WOLFASTC\x01\x06\x03\0".to_vec();
    bytes.extend(7u32.to_le_bytes());
    bytes.extend(6u32.to_le_bytes());
    bytes.resize(52, 0);
    bytes
}

#[test]
fn astc_checks_exact_rounded_grid_and_flags() {
    let bytes = astc();
    let header = WolfAstcHeader::parse(&bytes).unwrap();
    assert!(header.srgb() && header.has_alpha());
    assert_eq!(expected_payload_bytes(7, 6, 6), 32);
    assert_eq!(expected_payload_bytes(8192, 8192, 4), 67_108_864);
    assert_eq!(expected_payload_bytes(8193, 1, 4), 0);
    assert_eq!(expected_payload_bytes(1, 0, 4), 0);
    for (position, value) in [(0, 0), (8, 2), (9, 5), (10, 4), (11, 1), (15, 128), (16, 0)] {
        let mut bad = bytes.clone();
        bad[position] = value;
        assert!(WolfAstcHeader::parse(&bad).is_err());
    }
    for end in 0..bytes.len() {
        assert!(WolfAstcHeader::parse(&bytes[..end]).is_err());
    }
    let mut reader =
        MediaPakReader::from_reader(Cursor::new(pack(&[("sky.astc", &bytes)]))).unwrap();
    assert_eq!(reader.read_astc("SKY.png").unwrap().0, header);
    assert_eq!(reader.inspect(true).unwrap().astc, 1);
    assert!(reader.read_image("sky.astc").is_err());
}

#[test]
fn tiny_fixture_verifies_real_stream_and_lookup() {
    let mut reader = MediaPakReader::from_reader(Cursor::new(TINY)).unwrap();
    assert!(reader.has_dir(" /PICTURE/ "));
    assert!(!reader.has_dir("pic"));
    assert_eq!(reader.read(" picture\\Face01 ").unwrap().len(), 85);
    assert!(reader.find("picture/Face01.jpg").is_none());
    assert_eq!(reader.read("se/TEST.WAV").unwrap().len(), 60);
    let summary = reader.inspect(true).unwrap();
    assert_eq!(
        (summary.entries, summary.images, summary.decoded),
        (3, 2, 2)
    );
    assert_eq!(
        summary.sha256,
        "a4091494783f0ae4fce3eb274cade06aa3aa6b6cf181ce9ad10a12b233bdfbc5"
    );
}

#[test]
fn variant_fixture_checks_encoded_base_crc_independently_of_entry_crc() {
    let mut reader = MediaPakReader::from_reader(Cursor::new(DELTA)).unwrap();
    let base = reader.read_image("Picture/base").unwrap();
    let variant = reader.read_image("Picture/variant").unwrap();
    assert_eq!(base.dimensions(), variant.dimensions());
    assert_ne!(base, variant);
    assert!(reader.read("Picture/bad_crc").is_ok());
    assert!(matches!(
        reader.read_image("Picture/bad_crc"),
        Err(Error::Crc)
    ));
    assert!(matches!(reader.inspect(false), Err(Error::Crc)));
}

#[test]
fn absolute_offsets_are_independent_of_chunking() {
    let mut bytes = vec![0; 280];
    xor_bytes(&mut bytes, 29);
    for (index, chunk) in bytes.chunks_mut(13).enumerate() {
        xor_bytes(chunk, 29 + (index * 13) as u64);
    }
    assert_eq!(bytes, vec![0; 280]);
}

#[test]
fn probes_follow_priority_and_preserve_explicit_extensions() {
    let bytes = pack(&[
        ("a.webp", b"a"),
        ("a.jpeg", b"b"),
        ("a.bmp", b"c"),
        ("a.jpg", b"d"),
        ("a.png", b"e"),
        ("a.b/c.webp", b"f"),
    ]);
    let mut reader = MediaPakReader::from_reader(Cursor::new(bytes)).unwrap();
    assert_eq!(reader.read("a").unwrap(), b"e");
    assert_eq!(reader.read("a.b/c").unwrap(), b"f");
    assert_eq!(reader.read("a.bmp").unwrap(), b"c");
}

#[test]
fn malformed_index_header_and_body_fail_closed() {
    for position in [0, 8, 10, 12, 16, 23, 24, 31] {
        let mut bad = TINY.to_vec();
        bad[position] ^= 1;
        assert!(MediaPakReader::from_reader(Cursor::new(bad)).is_err());
    }
    for bad in [
        pack(&[("a", b""), ("A", b"")]),
        pack(&[("a/../b", b"")]),
        [TINY, b"x"].concat(),
    ] {
        assert!(MediaPakReader::from_reader(Cursor::new(bad)).is_err());
    }
    let mut bytes = pack(&[("a", b"b")]);
    for position in [48, 50, 61, 70] {
        let mut bad = bytes.clone();
        bad[position] ^= 255;
        assert!(MediaPakReader::from_reader(Cursor::new(bad)).is_err());
    }
    bytes[32] ^= 1;
    assert!(matches!(
        MediaPakReader::from_reader(Cursor::new(bytes))
            .unwrap()
            .read("a"),
        Err(Error::Crc)
    ));
}

#[test]
fn delta_rejects_invalid_names_flags_spans_and_nested_payloads() {
    for name in [
        b"".as_slice(),
        b"/abs",
        b"\\x",
        b"a:b",
        b"a//b",
        b"a/.",
        b"../b",
        b"a\0b",
        b"\xff",
    ] {
        assert!(WolfDeltaHeader::parse(&delta(name, b"", 1, b"x")).is_err());
    }
    for patch in [b"".as_slice(), b"WOLFDLT2"] {
        assert!(WolfDeltaHeader::parse(&delta(b"a", b"", 1, patch)).is_err());
    }
    for (index, value) in [
        (8, 4),
        (9, 1),
        (10, 99),
        (12, 0),
        (16, 1),
        (20, 0),
        (23, 255),
    ] {
        let mut bad = delta(b"a", b"", 1, b"x");
        bad[index] = value;
        assert!(WolfDeltaHeader::parse(&bad).is_err());
    }
}

#[test]
fn dense_masked_and_zigzag_apply_to_all_rgba_channels() {
    let base = png([255, 0, 128, 1]);
    for (mode, source, expected) in [
        (1, [3, 4, 5, 0], [3, 4, 5, 0]),
        (2, [1, 2, 3, 0], [255, 0, 128, 1]),
        (2, [3, 4, 5, 1], [3, 4, 5, 1]),
        (3, [2, 1, 255, 3], [0, 255, 0, 255]),
    ] {
        let variant = delta(b"BASE", &base, mode, &png(source));
        let bytes = pack(&[("base.png", &base), ("variant.png", &variant)]);
        let mut reader = MediaPakReader::from_reader(Cursor::new(bytes)).unwrap();
        assert_eq!(reader.read_image("variant").unwrap().as_raw(), &expected);
        assert_eq!(reader.inspect(true).unwrap().decoded, 2);
    }
}

#[test]
fn delta_chain_allows_three_levels_and_rejects_astc_bases() {
    let root = png([0; 4]);
    let first = delta(b"root", &root, 1, &root);
    let second = delta(b"first", &first, 1, &root);
    let third = delta(b"second", &second, 1, &root);
    let fourth = delta(b"third", &third, 1, &root);
    let bytes = pack(&[
        ("root", &root),
        ("first", &first),
        ("second", &second),
        ("third", &third),
        ("fourth", &fourth),
    ]);
    let mut reader = MediaPakReader::from_reader(Cursor::new(bytes)).unwrap();
    assert!(reader.read_image("third").is_ok());
    assert!(reader.read_image("fourth").is_err());
    assert!(reader.inspect(false).is_err());
    let bad = delta(b"base", &astc(), 1, &root);
    let mut reader =
        MediaPakReader::from_reader(Cursor::new(pack(&[("base", &astc()), ("bad", &bad)])))
            .unwrap();
    assert!(reader.read_image("bad").is_err());
    assert!(reader.inspect(false).is_err());
}

#[test]
fn oversized_image_headers_fail_before_pixel_allocation() {
    let mut strip = Cursor::new(Vec::new());
    RgbaImage::new(9216, 1)
        .write_to(&mut strip, ImageFormat::Png)
        .unwrap();
    let mut oversized = png([0; 4]);
    oversized[16..20].copy_from_slice(&16385u32.to_be_bytes());
    let mut pixels = oversized.clone();
    pixels[16..20].copy_from_slice(&8192u32.to_be_bytes());
    pixels[20..24].copy_from_slice(&8192u32.to_be_bytes());
    let mut reader = MediaPakReader::from_reader(Cursor::new(pack(&[
        ("strip.png", strip.get_ref()),
        ("wide.png", &oversized),
        ("area.png", &pixels),
    ])))
    .unwrap();
    assert_eq!(reader.read_image("strip").unwrap().dimensions(), (9216, 1));
    assert!(matches!(
        reader.read_image("wide"),
        Err(Error::Dimensions {
            width: 16385,
            height: 1
        })
    ));
    assert!(matches!(
        reader.read_image("area"),
        Err(Error::Dimensions {
            width: 8192,
            height: 8192
        })
    ));
    assert!(matches!(
        reader.inspect(true),
        Err(Error::Decode { failed: 2, .. })
    ));
}

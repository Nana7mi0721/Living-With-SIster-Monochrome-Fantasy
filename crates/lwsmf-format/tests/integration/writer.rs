use image::{ImageFormat, Rgba, RgbaImage};
use lwsmf_format::common::crc32;
use lwsmf_format::delta::WolfDeltaHeader;
use lwsmf_format::media_pak::MediaPakReader;
use lwsmf_format::media_pak_writer::{encode_delta_rect, MediaPakWriter};
use lwsmf_format::pixel_diff::compare_rgba8;
use lwsmf_format::Error;
use std::io::Cursor;

fn png(image: &RgbaImage) -> Vec<u8> {
    let mut buffer = Cursor::new(Vec::new());
    image.write_to(&mut buffer, ImageFormat::Png).unwrap();
    buffer.into_inner()
}

#[test]
fn loose_entries_are_sorted_aligned_and_independent_of_insertion_order() {
    let entries = [
        ("Sound/clip.bin", &[42u8; 83][..]),
        ("data/空.bin", &[][..]),
        ("a.bin", &b"abc"[..]),
    ];
    let mut writer = MediaPakWriter::new();
    let mut reverse = MediaPakWriter::new();
    for (path, data) in entries {
        writer.add_entry(path, data).unwrap();
    }
    for (path, data) in entries.into_iter().rev() {
        reverse.add_entry(path, data).unwrap();
    }
    let pack = writer.finish().unwrap();
    assert_eq!(pack, reverse.finish().unwrap());
    assert_eq!(&pack[..12], b"WOLFMPK1\x01\0\0\0");
    assert_ne!(&pack[32..35], b"abc");
    assert_eq!(&pack[35..48], &[0; 13]);
    let index = u64::from_le_bytes(pack[16..24].try_into().unwrap());
    assert_eq!(index, 144);
    let mut reader = MediaPakReader::from_reader(Cursor::new(pack)).unwrap();
    let summary = reader.inspect(true).unwrap();
    assert_eq!(
        (summary.entries, summary.bytes, summary.decoded),
        (3, 86, 0)
    );
    assert_eq!(reader.entries()[0].path, "a.bin");
    assert_eq!(reader.entries()[1].path, "data/空.bin");
    assert_eq!(reader.entries()[2].path, "Sound/clip.bin");
    for (path, data) in entries {
        let entry = reader.find(path).unwrap();
        assert_eq!(entry.offset % 16, 0);
        assert_eq!(entry.crc32, crc32(data));
        assert_eq!(reader.read(path).unwrap(), data);
    }
}

#[test]
fn failed_inserts_do_not_change_the_original_entry_or_index() {
    let mut writer = MediaPakWriter::new();
    writer.add_entry("Dir/É.bin", b"original").unwrap();
    for path in [
        "dir/é.BIN",
        "",
        "../a",
        "a/./b",
        "a//b",
        "a/..",
        "/abs",
        "a:b",
        "a\\b",
        "a\0b",
    ] {
        assert!(writer.add_entry(path, b"bad").is_err());
    }
    assert!(matches!(
        writer.add_entry(&"界".repeat(22_000), b""),
        Err(Error::Limit(_))
    ));
    let mut reader = MediaPakReader::from_reader(Cursor::new(writer.finish().unwrap())).unwrap();
    assert_eq!(reader.inspect(true).unwrap().entries, 1);
    assert_eq!(reader.read("dir/é.bin").unwrap(), b"original");
}

#[test]
fn empty_pack_has_only_a_header_and_an_empty_index_at_eof() {
    let pack = MediaPakWriter::new().finish().unwrap();
    assert_eq!(pack.len(), 32);
    assert_eq!(&pack[16..24], &32u64.to_le_bytes());
    assert_eq!(&pack[24..], &[0; 8]);
    let mut reader = MediaPakReader::from_reader(Cursor::new(pack)).unwrap();
    assert_eq!(reader.inspect(true).unwrap().entries, 0);
}

#[test]
fn all_delta_modes_round_trip_offset_rectangles_losslessly() {
    let base = RgbaImage::from_pixel(6, 4, Rgba([254, 0, 128, 90]));
    let bytes = png(&base);
    let path = "Picture/原画.png";
    let mut writer = MediaPakWriter::new();
    writer.add_entry(path, &bytes).unwrap();
    let mut targets = Vec::new();
    for mode in 1..=3 {
        let mut target = base.clone();
        target.put_pixel(2, 1, Rgba([1, 255, 0, 90]));
        target.put_pixel(5, 3, Rgba([17, 127, 255, 1]));
        if mode != 2 {
            target.put_pixel(3, 2, Rgba([200, 101, 2, 0]));
        }
        let payload =
            encode_delta_rect(mode, path, &bytes, &base, &target, (2, 1), (4, 3)).unwrap();
        let header = WolfDeltaHeader::parse(&payload).unwrap();
        assert_eq!((header.mode, header.flags), (mode, 0));
        assert_eq!(header.base_path, path);
        assert_eq!(header.base_crc32, crc32(&bytes));
        assert_eq!(header.canvas, (6, 4));
        assert_eq!(header.origin, (2, 1));
        assert_eq!(header.patch, (4, 3));
        assert_eq!(header.patch_offset, 28 + path.len());
        let patch =
            image::load_from_memory_with_format(&payload[header.patch_offset..], ImageFormat::Png)
                .unwrap()
                .into_rgba8();
        assert_eq!(patch.dimensions(), (4, 3));
        match mode {
            1 => assert_eq!(patch[(1, 1)], Rgba([200, 101, 2, 0])),
            2 => {
                assert_eq!(patch[(1, 1)][3], 0);
                assert_eq!(patch[(3, 2)], Rgba([17, 127, 255, 1]));
            }
            3 => assert_eq!(patch[(0, 0)], Rgba([6, 1, 255, 0])),
            _ => unreachable!(),
        }
        let name = format!("Picture/variant{mode}.png");
        writer.add_entry(&name, &payload).unwrap();
        targets.push((name, target));
    }

    let mut reader = MediaPakReader::from_reader(Cursor::new(writer.finish().unwrap())).unwrap();
    let summary = reader.inspect(true).unwrap();
    assert_eq!((summary.images, summary.deltas, summary.decoded), (1, 3, 4));
    for (name, target) in targets {
        let decoded = reader.read_image(&name).unwrap();
        let report = compare_rgba8(&target, &decoded, 0).unwrap();
        assert_eq!(report.differing_pixels, 0);
        assert_eq!(report.max_channel_delta, 0);
        assert_eq!(report.mean_abs_error, 0.0);
    }
}

#[test]
fn masked_mode_rejects_changes_to_transparent_pixels_including_hidden_rgb() {
    let base = RgbaImage::new(1, 1);
    let bytes = png(&base);
    let encode = |target| encode_delta_rect(2, "base", &bytes, &base, target, (0, 0), (1, 1));
    assert!(encode(&base).is_ok());
    let target = RgbaImage::from_pixel(1, 1, Rgba([1, 0, 0, 0]));
    assert!(encode(&target).is_err());
}

#[test]
fn delta_rejects_invalid_modes_paths_and_overflowing_rectangles() {
    let base = RgbaImage::new(3, 2);
    let bytes = png(&base);
    let encode = |mode, path: &str, origin, patch| {
        encode_delta_rect(mode, path, &bytes, &base, &base, origin, patch)
    };
    for mode in [0, 4, 255] {
        assert!(encode(mode, "base", (0, 0), (1, 1)).is_err());
    }
    for path in ["", "../base", "a\\b", &"界".repeat(22_000)] {
        assert!(encode(1, path, (0, 0), (1, 1)).is_err());
    }
    for (origin, patch) in [
        ((0, 0), (0, 1)),
        ((0, 0), (1, 0)),
        ((2, 1), (2, 1)),
        ((1, 1), (1, 2)),
        ((u32::MAX, 0), (1, 1)),
        ((0, 1), (1, u32::MAX)),
    ] {
        assert!(encode(3, "base", origin, patch).is_err());
    }
    let other = RgbaImage::new(2, 3);
    assert!(matches!(
        encode_delta_rect(1, "base", &bytes, &base, &other, (0, 0), (1, 1)),
        Err(Error::Dimensions { .. })
    ));
}

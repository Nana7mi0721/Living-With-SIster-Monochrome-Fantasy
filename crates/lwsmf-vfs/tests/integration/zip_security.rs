use super::temp;
use flate2::{write::DeflateEncoder, Compression};
use lwsmf_format::common::crc32;
use lwsmf_vfs::{zip_reader::*, Error, MAX_ENTRY_READ_BYTES};
use std::{fs, io::Write, path::Path};

fn words(bytes: &mut Vec<u8>, fields: &[u16]) {
    for field in fields {
        bytes.extend(field.to_le_bytes());
    }
}

fn dwords(bytes: &mut Vec<u8>, fields: &[u32]) {
    for field in fields {
        bytes.extend(field.to_le_bytes());
    }
}

fn finish64(bytes: &mut Vec<u8>, count: u64, size: u64, start: u64) {
    let end = bytes.len() as u64;
    bytes.extend(b"PK\x06\x06");
    bytes.extend(44u64.to_le_bytes());
    words(bytes, &[45, 45]);
    for value in [0, count, count, size, start] {
        bytes.extend(value.to_le_bytes());
    }
    bytes.extend(b"PK\x06\x07");
    dwords(bytes, &[0]);
    bytes.extend(end.to_le_bytes());
    dwords(bytes, &[1]);
    bytes.extend(b"PK\x05\x06");
    words(bytes, &[0, 0, u16::MAX, u16::MAX]);
    dwords(bytes, &[u32::MAX, u32::MAX]);
    words(bytes, &[0]);
}

fn archive(files: &[(&[u8], &[u8], u16)], deflate: bool, zip64: bool) -> Vec<u8> {
    let mut bytes = Vec::new();
    let mut central = Vec::new();
    for &(name, data, flags) in files {
        let offset = bytes.len() as u32;
        let packed = if deflate {
            let mut encoder = DeflateEncoder::new(Vec::new(), Compression::fast());
            encoder.write_all(data).unwrap();
            encoder.finish().unwrap()
        } else {
            data.to_vec()
        };
        let mut extra = Vec::new();
        let sizes = if zip64 {
            words(&mut extra, &[1, 16]);
            extra.extend((data.len() as u64).to_le_bytes());
            extra.extend((packed.len() as u64).to_le_bytes());
            [u32::MAX; 2]
        } else {
            [packed.len() as u32, data.len() as u32]
        };
        let mut header = Vec::new();
        words(&mut header, &[45, flags, if deflate { 8 } else { 0 }, 0, 0]);
        dwords(&mut header, &[crc32(data), sizes[0], sizes[1]]);
        words(&mut header, &[name.len() as u16, extra.len() as u16]);
        bytes.extend(b"PK\x03\x04");
        bytes.extend(&header);
        bytes.extend(name);
        bytes.extend(&extra);
        bytes.extend(packed);
        central.extend(b"PK\x01\x02");
        words(&mut central, &[45]);
        central.extend(header);
        words(&mut central, &[0, 0, 0]);
        dwords(&mut central, &[0, offset]);
        central.extend(name);
        central.extend(extra);
    }
    let start = bytes.len() as u32;
    let size = central.len() as u32;
    let count = files.len() as u16;
    bytes.extend(central);
    if zip64 {
        finish64(&mut bytes, count.into(), size.into(), start.into());
    } else {
        bytes.extend(b"PK\x05\x06");
        words(&mut bytes, &[0, 0, count, count]);
        dwords(&mut bytes, &[size, start]);
        words(&mut bytes, &[0]);
    }
    bytes
}

pub(super) fn write_zip(path: &Path, files: &[(&str, &[u8])]) {
    let files: Vec<_> = files
        .iter()
        .map(|&(name, data)| (name.as_bytes(), data, 0x800))
        .collect();
    fs::write(path, archive(&files, true, false)).unwrap();
}

fn open(bytes: &[u8]) -> lwsmf_vfs::Result<ZipReader> {
    let dir = temp();
    let path = dir.path().join("mod.zip");
    fs::write(&path, bytes).unwrap();
    ZipReader::open(&path)
}

#[test]
fn zip64_rejects_excess_count_before_reading_the_directory() {
    for count in [100_001, u64::MAX] {
        let mut bytes = Vec::new();
        finish64(&mut bytes, count, 0, 0);
        assert!(matches!(open(&bytes), Err(Error::Limit("ZIP entry count"))));
    }
    let bytes = archive(&[(b"Data/file", b"payload", 0)], true, true);
    assert_eq!(open(&bytes).unwrap().read(0).unwrap(), b"payload");
    let mut bad = bytes.clone();
    let locator_offset = bad.len() - 34;
    bad[locator_offset..locator_offset + 8].fill(255);
    assert!(open(&bad).is_err());
}

#[test]
fn zip64_accepts_each_eocd_sentinel_in_isolation() {
    let mut bytes = archive(&[(b"Data/file", b"payload", 0)], true, true);
    let end = bytes.len() - 22;
    let wide = end - 20 - 56;
    bytes[end + 8..end + 12].copy_from_slice(&[1, 0, 1, 0]);
    bytes.copy_within(wide + 40..wide + 44, end + 12);
    bytes.copy_within(wide + 48..wide + 52, end + 16);

    for field in [4..6, 6..8, 8..12, 12..16, 16..20] {
        let mut single = bytes.clone();
        single[end..][field].fill(0xff);
        assert_eq!(open(&single).unwrap().read(0).unwrap(), b"payload");
        single[end - 20] = 0;
        assert!(open(&single).is_err());
    }
}

#[test]
fn directory_count_truncation_and_local_header_conflicts_fail_closed() {
    let bytes = archive(&[(b"Data/file", b"payload", 0)], false, false);
    let end = bytes.len() - 22;
    for length in [0, 21, 22, end, bytes.len() - 1] {
        assert!(open(&bytes[..length]).is_err());
    }
    for offset in [6, 14, 30, end + 4, end + 8, end + 12, end + 16] {
        let mut bad = bytes.clone();
        bad[offset] ^= 1;
        assert!(open(&bad).is_err());
    }
    let mut hidden = bytes.clone();
    hidden[end + 8..end + 12].fill(0);
    assert!(open(&hidden).is_err());
    let mut corrupt = bytes;
    corrupt[39] ^= 1;
    assert!(matches!(
        open(&corrupt).unwrap().read(0),
        Err(Error::Format(lwsmf_format::Error::Crc))
    ));
}

#[test]
fn forged_small_size_stops_deflate_at_the_declared_ceiling() {
    let mut bytes = archive(&[(b"file", &vec![0; 2 * 1024 * 1024], 0)], true, false);
    let central = bytes.len() - 22 - 46 - 4;
    for declared in [1, MAX_ENTRY_READ_BYTES as u32 + 1] {
        for offset in [22, central + 24] {
            bytes[offset..offset + 4].copy_from_slice(&declared.to_le_bytes());
        }
        let result = open(&bytes).unwrap().read(0);
        if declared == 1 {
            assert!(matches!(
                result,
                Err(Error::Format(lwsmf_format::Error::Limit(
                    "inflated ZIP size"
                )))
            ));
        } else {
            assert!(matches!(result, Err(Error::Limit(_))));
        }
    }
}

#[test]
fn normalized_archive_paths_reject_aliases_devices_and_zip_slip() {
    for name in [
        "",
        "/file",
        "\\file",
        "../file",
        "a/./b",
        "a//b",
        "C:file",
        "a\0b",
        "a/COM2.png",
        "a/PRN",
        "a/b.",
        "a /b",
        "a//",
        "x\\..\\b",
    ] {
        assert!(!is_safe_archive_entry_path(name));
        assert!(open(&archive(&[(name.as_bytes(), b"", 0)], false, false)).is_err());
    }
    assert!(is_safe_archive_entry_path("Folder/"));
    assert!(open(&archive(
        &[(b"Data/A", b"", 0), (b"data\\a", b"", 0)],
        false,
        false
    ))
    .is_err());
}

#[test]
fn explicit_utf8_names_are_not_part_of_legacy_encoding_detection() {
    let bytes = archive(
        &[
            (b"Data/\x82\xa0.png", b"one", 0),
            ("Data/雪.png".as_bytes(), b"two", 0x800),
        ],
        false,
        false,
    );
    let zip = open(&bytes).unwrap();
    assert_eq!(zip.entries()[0].name, "Data/あ.png");
    assert_eq!(zip.entries()[1].name, "Data/雪.png");
    assert!(open(&archive(&[(b"\x82\xa0", b"", 0x800)], false, false)).is_err());
}

#[test]
fn cumulative_limits_reject_oversized_plans_before_any_payload_read() {
    let dir = temp();
    let path = dir.path().join("pack.zip");
    for (names, size, expected) in [
        (
            vec!["a.wolf", "b.wolf", "c.wolf"],
            90u32 << 20,
            "embedded archives",
        ),
        (
            vec![
                "Data/base",
                "Fix/Data/a",
                "Fix/Data/b",
                "Fix/Data/c",
                "Fix/Data/d",
                "Fix/Data/e",
            ],
            60u32 << 20,
            "nested patch",
        ),
    ] {
        let files: Vec<_> = names
            .iter()
            .map(|name| (name.as_bytes(), b"".as_slice(), 0))
            .collect();
        let mut bytes = archive(&files, true, false);
        for index in 0..bytes.len() - 4 {
            let offset = match &bytes[index..index + 4] {
                b"PK\x01\x02" => index + 24,
                b"PK\x03\x04" => index + 22,
                _ => continue,
            };
            bytes[offset..offset + 4].copy_from_slice(&size.to_le_bytes());
        }
        fs::write(&path, bytes).unwrap();
        let mut vfs = lwsmf_vfs::ModVfs::new();
        assert!(
            matches!(vfs.mount_path(&path,false),Err(Error::Limit(reason)) if reason == expected)
        );
        assert!(vfs.summaries().is_empty());
    }
}

#[test]
fn verification_includes_overridden_records_and_rechecks_loose_sizes() {
    let dir = temp();
    let high = dir.path().join("high");
    let low = dir.path().join("low.zip");
    fs::create_dir_all(high.join("Picture")).unwrap();
    let image = high.join("Picture/a.png");
    fs::write(&image, b"ok").unwrap();
    let name = b"Picture/a.png";
    let mut bytes = archive(&[(name, b"low", 0)], false, false);
    bytes[30 + name.len()] ^= 1;
    fs::write(&low, bytes).unwrap();
    let mut vfs = lwsmf_vfs::ModVfs::new();
    vfs.mount_path(&high, false).unwrap();
    vfs.mount_path(&low, false).unwrap();
    assert_eq!(vfs.read_bytes("picture/a.png").unwrap(), b"ok");
    assert!(matches!(
        vfs.verify_all(),
        Err(Error::Format(lwsmf_format::Error::Crc))
    ));
    fs::write(image, b"longer").unwrap();
    assert!(vfs.read_bytes("picture/a.png").is_err());
}

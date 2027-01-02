use flate2::{write::DeflateEncoder, Compression};
use lwsmf_format::common::{crc32, redact, safe_log_filename};
use lwsmf_format::database::GameDatabase;
use lwsmf_format::deflate::inflate_raw_deflate;
use lwsmf_format::media_pak::MediaPakReader;
use lwsmf_format::{json_artifact, wolf_project, Error};
use std::fs::{self, File};
use std::io::Write;
use std::time::{Duration, SystemTime};

#[test]
fn regular_open_distinguishes_directories_from_missing_files() {
    let directory = tempfile::tempdir_in(env!("CARGO_MANIFEST_DIR")).unwrap();
    assert!(matches!(
        MediaPakReader::open(directory.path()),
        Err(Error::Invalid("file type"))
    ));
    assert!(matches!(
        MediaPakReader::open(directory.path().join("absent")),
        Err(Error::NotFound)
    ));
}

#[cfg(any(unix, windows))]
#[test]
fn regular_open_rejects_leaf_symlinks_even_when_dangling() {
    #[cfg(unix)]
    use std::os::unix::fs::symlink as symlink_file;
    #[cfg(windows)]
    use std::os::windows::fs::symlink_file;

    let directory = tempfile::tempdir_in(env!("CARGO_MANIFEST_DIR")).unwrap();
    let target = directory.path().join("regular");
    let link = directory.path().join("linked.json");
    fs::write(&target, b"{}").unwrap();
    let created = symlink_file(&target, &link);
    #[cfg(windows)]
    if matches!(&created, Err(error) if error.raw_os_error() == Some(1314)) {
        eprintln!("Windows symlink creation privilege unavailable");
        return;
    }
    created.unwrap();
    assert!(matches!(
        MediaPakReader::open(&link),
        Err(Error::Invalid("file type"))
    ));
    assert!(matches!(
        json_artifact::read(&link),
        Err(Error::Invalid("file type"))
    ));
    fs::remove_file(target).unwrap();
    assert!(matches!(
        MediaPakReader::open(&link),
        Err(Error::Invalid("file type"))
    ));
}

fn compress(bytes: &[u8]) -> Vec<u8> {
    let mut writer = DeflateEncoder::new(Vec::new(), Compression::fast());
    writer.write_all(bytes).unwrap();
    writer.finish().unwrap()
}

#[test]
fn raw_deflate_accepts_exact_limit_and_empty_stream() {
    assert_eq!(crc32(b"123456789"), 0xcbf43926);
    let bytes = vec![66; 131072];
    let data = compress(&bytes);
    assert_eq!(
        inflate_raw_deflate(&data, bytes.len(), Some(bytes.len()), Some(crc32(&bytes))).unwrap(),
        bytes
    );
    assert_eq!(
        inflate_raw_deflate(&data, bytes.len(), None, None).unwrap(),
        bytes
    );
    assert!(inflate_raw_deflate(&compress(b""), 0, Some(0), Some(0))
        .unwrap()
        .is_empty());
}

#[test]
fn zip_bomb_truncation_and_forged_directory_fail_closed() {
    let data = compress(&vec![0; 1 << 20]);
    assert!(inflate_raw_deflate(&data, 100, None, None).is_err());
    assert!(inflate_raw_deflate(&data, 1 << 20, Some(8), None).is_err());
    assert!(inflate_raw_deflate(&data, 1 << 20, Some(usize::MAX), None).is_err());
    assert!(inflate_raw_deflate(&data, 2 << 20, Some(2 << 20), None).is_err());
    assert!(inflate_raw_deflate(&data[..data.len() - 1], 1 << 20, None, None).is_err());
    assert!(matches!(
        inflate_raw_deflate(&data, 1 << 20, None, Some(1)),
        Err(Error::Crc)
    ));
    assert!(inflate_raw_deflate(&[255; 5], 10, None, None).is_err());
}

#[test]
fn brotli_resolution_honors_ties_explicit_path_and_hard_cap() {
    let directory = tempfile::tempdir_in(env!("CARGO_MANIFEST_DIR")).unwrap();
    let plain = directory.path().join("database.json");
    let br = directory.path().join("database.json.br");
    let mut data = Vec::new();
    {
        let mut writer = brotli::CompressorWriter::new(&mut data, 4096, 4, 18);
        writer.write_all(&vec![7; 100_000]).unwrap();
    }
    fs::write(&br, &data).unwrap();
    assert_eq!(
        json_artifact::read_bounded(&plain, 100_000).unwrap(),
        vec![7; 100_000]
    );
    assert!(json_artifact::read_bounded(&br, 99_999).is_err());
    assert!(json_artifact::read_bounded(&br, 0).is_err());
    fs::write(&plain, b"{}").unwrap();
    let modified = SystemTime::now() - Duration::from_secs(120);
    for file in [&plain, &br] {
        File::options()
            .write(true)
            .open(file)
            .unwrap()
            .set_modified(modified)
            .unwrap();
    }
    assert_eq!(json_artifact::resolve_path(&plain).unwrap(), br);
    File::options()
        .write(true)
        .open(&plain)
        .unwrap()
        .set_modified(modified + Duration::from_secs(60))
        .unwrap();
    assert_eq!(json_artifact::read(&plain).unwrap(), b"{}");
    assert_eq!(json_artifact::resolve_path(&br).unwrap(), br);
    fs::write(&br, &data[..data.len() / 2]).unwrap();
    assert!(json_artifact::read(&br).is_err());
}

fn name(data: &mut Vec<u8>, text: &str) {
    data.extend((text.len() as u32 + 1).to_le_bytes());
    data.extend(text.as_bytes());
    data.push(0);
}

fn project(count: u32) -> Vec<u8> {
    let mut data = count.to_le_bytes().to_vec();
    name(&mut data, "A—B");
    data.extend(2u32.to_le_bytes());
    name(&mut data, "値");
    name(&mut data, "A　B");
    data.extend(1u32.to_le_bytes());
    name(&mut data, "Row");
    name(&mut data, "");
    data.extend(1u32.to_le_bytes());
    data.push(8);
    data.extend(0u32.to_le_bytes());
    data.extend(1u32.to_le_bytes());
    data.extend(1u32.to_le_bytes());
    name(&mut data, "Choice");
    for number in [1u32, 1, 7, 1, 7] {
        data.extend(number.to_le_bytes());
    }
    data
}

#[test]
fn project_only_attaches_complete_utf8_types() {
    let data = project(2);
    assert_eq!(wolf_project::parse(&data, 2).unwrap().len(), 1);
    assert!(wolf_project::parse(&data, 1).is_err());
    for end in 4..data.len() {
        assert!(wolf_project::parse(&data[..end], 2).unwrap().is_empty());
    }
    for index in [6, 8, 13, 17] {
        let mut bad = data.clone();
        bad[index] = 255;
        assert!(wolf_project::parse(&bad, 2).unwrap().is_empty());
    }
}

#[test]
fn database_uses_typed_offsets_raw_fallback_and_normalized_labels() {
    let bytes = br#"{"cdata":{"types":[{"fields":[{"kind":"num","index":1},{"kind":"str","index":0}],
        "rows":[{"numbers":[1,-5],"strings":["text"]}]}]},"system":{"types":[{}]},"game":{},"map_tree":{},"tilesets":[{}]}"#;
    let directory = tempfile::tempdir_in(env!("CARGO_MANIFEST_DIR")).unwrap();
    let path = directory.path().join("database.json");
    fs::write(&path, bytes).unwrap();
    fs::write(directory.path().join("cDATABASE.project"), project(1)).unwrap();
    fs::write(directory.path().join("SysDatabase.project"), project(1)).unwrap();
    let database = GameDatabase::load(path, Some(directory.path())).unwrap();
    database.validate().unwrap();
    assert!(
        database.has_game_metadata()
            && database.has_map_tree_metadata()
            && database.has_tilesets_metadata()
    );
    let cdata = database.cdata.unwrap();
    assert_eq!(cdata.resolve_labels(9, 8, " A-B\0", "A B"), (0, 1));
    assert_eq!(
        database.system.unwrap().resolve_labels(9, 8, "A-B", ""),
        (9, 8)
    );
    let table = &cdata.types[0];
    assert_eq!((table.fields[0].raw, table.fields[1].raw), (1001, 2000));
    assert_eq!(table.number(0, 0), Some(-5));
    assert_eq!(table.text(0, 1), Some("text"));
    assert_eq!(table.text(0, 0), None);
    assert_eq!(table.number(1, 0), None);
    assert!(GameDatabase::parse(br#"{"cdata":{"type_count":5}}"#)
        .unwrap()
        .validate()
        .is_err());
    assert!(GameDatabase::parse(b"{").is_err());
}

#[test]
fn diagnostics_strip_paths_and_untrusted_secrets() {
    assert_eq!(
        safe_log_filename("folder\\nested/data.json", "artifact"),
        "data.json"
    );
    assert_eq!(safe_log_filename("folder/", "artifact"), "artifact");
    for text in [
        "token=sample",
        "pin=test",
        "Cookie: sample",
        "folder%2Ffile",
        "dir\\name",
        "label\nline",
    ] {
        assert_eq!(redact(text), "<REDACTED>");
    }
}

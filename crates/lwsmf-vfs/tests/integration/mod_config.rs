use super::temp;
use lwsmf_vfs::mod_config::*;
use std::fs;

#[test]
fn source_names_cannot_be_device_paths_or_traversals() {
    for bad in [
        "", " .", "..", ".hidden", "a/b", "a\\b", "a:b", "a\0", "name ", "NUL.zip", "cOm1.txt",
        "lpt9",
    ] {
        assert!(!is_safe_relative_source_path(bad));
    }
    assert!(is_safe_relative_source_path("Language Pack.zip"));
    assert!(is_windows_reserved_name("aux .dat"));
    assert!(!is_windows_reserved_name("com10"));
    assert_eq!(sanitize_mod_file_name("a\\b/CON.zip", false), "mod.zip");
    assert_eq!(sanitize_mod_file_name("a/雪*?b.ZIP", true), "雪__b.zip");
    assert_eq!(
        sanitize_mod_file_name(&"雪".repeat(200), true)
            .encode_utf16()
            .count(),
        120
    );
    assert_eq!(make_mod_id("My Pack 雪.zip"), "my_pack_雪");
}

#[test]
fn config_sanitizes_deduplicates_and_preserves_priority_and_flags() {
    let dir = temp();
    let root = dir.path();
    fs::write(
        root.join(CONFIG_FILE_NAME),
        br#"{"schema_version":42,"mods":[
        {"source_path":"low.zip","id":"my/id","enabled":false},
        {"source_path":"High","id":"myid","order":15,"ignore_scripts":true},
        {"source_path":"HIGH"},{"source_path":"../escape"}]}"#,
    )
    .unwrap();
    let config = load(root).unwrap();
    assert_eq!(config.schema_version, 1);
    assert_eq!(config.mods.len(), 2);
    assert_eq!(config.mods[0].id, "myid_2");
    assert_eq!(config.mods[0].order, 2);
    assert!(config.mods[0].enabled && config.mods[0].ignore_scripts);
    assert!(!config.mods[1].enabled);
    fs::create_dir(root.join("high")).unwrap();
    fs::write(root.join("new.zip"), []).unwrap();
    let synced = sync_with_directory(root, Some(&config)).unwrap();
    assert_eq!(synced.mods.len(), 2);
    assert_eq!(synced.mods[0].source_path, "high");
    assert!(synced.mods[0].ignore_scripts);
    assert_eq!(synced.mods[1].name, "new");
    save(root, &synced).unwrap();
    let raw = fs::read(root.join(CONFIG_FILE_NAME)).unwrap();
    assert!(raw.starts_with(b"{") && raw.ends_with(b"\n"));
    assert_eq!(load(root).unwrap(), synced);
}

#[test]
fn corruption_and_overflow_disable_disk_discoveries() {
    let dir = temp();
    let root = dir.path();
    fs::create_dir(root.join("pack")).unwrap();
    for bytes in [b"{".to_vec(), vec![0; MAX_CONFIG_BYTES + 1]] {
        fs::write(root.join(CONFIG_FILE_NAME), bytes).unwrap();
        assert!(load_read_only(root).is_err());
        let synced = sync_with_directory(root, None).unwrap();
        assert_eq!(synced.mods.len(), 1);
        assert!(!synced.mods[0].enabled);
        assert!(synced.mods[0].ignore_scripts);
    }
}

#[test]
fn marker_survives_config_save_and_clears_idempotently() {
    let dir = temp();
    let root = &dir.path().join("mods");
    assert!(!has_safe_boot_marker(root).unwrap());
    write_safe_boot_marker(root).unwrap();
    save(root, &ModConfigFileDto::default()).unwrap();
    assert!(has_safe_boot_marker(root).unwrap());
    let stamp = fs::read_to_string(root.join(SAFE_BOOT_MARKER)).unwrap();
    assert_eq!(stamp.len(), 34);
    assert!(stamp.ends_with("+00:00\n"));
    assert_eq!(&stamp[10..11], "T");
    assert!(fs::read(root.join(SAFE_BOOT_MARKER))
        .unwrap()
        .ends_with(b"\n"));
    clear_safe_boot_marker(root).unwrap();
    clear_safe_boot_marker(root).unwrap();
    assert!(!has_safe_boot_marker(root).unwrap());
}

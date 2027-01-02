use super::{temp, zip_security::write_zip};
use encoding_rs::{EUC_KR, GBK, SHIFT_JIS};
use lwsmf_vfs::{mod_config, mod_vfs::*, MAX_EMBEDDED_WOLF_BYTES, MAX_ENTRY_READ_BYTES};
use std::fs;

fn wolf(name: &str, contents: &[u8]) -> Vec<u8> {
    let upper = name.to_ascii_uppercase();
    let size = (name.len() + 1).next_multiple_of(4);
    let mut head = ((size / 4) as u16).to_le_bytes().to_vec();
    head.extend(upper.bytes().map(u16::from).sum::<u16>().to_le_bytes());
    head.extend(upper.as_bytes());
    head.resize(4 + size, 0);
    head.extend(name.as_bytes());
    head.push(0);
    let table = head.len() as u32;
    head.extend([0; 36]);
    head.extend((contents.len() as u32).to_le_bytes());
    head.extend(u32::MAX.to_le_bytes());
    let directory = head.len() as u32;
    for field in [0u32, 0, 1, 0] {
        head.extend(field.to_le_bytes());
    }
    let mut bytes = b"DX\x06\x00".to_vec();
    for field in [
        head.len() as u32,
        28,
        28 + contents.len() as u32,
        table,
        directory,
        65001,
    ] {
        bytes.extend(field.to_le_bytes());
    }
    bytes.extend(contents);
    bytes.extend(head);
    bytes
}

#[test]
fn first_layer_wins_across_extensions_and_exact_ties_keep_the_requested_format() {
    let dir = temp();
    let high = dir.path().join("high");
    let low = dir.path().join("low.zip");
    let root = high.join("Wrapper/Version/Data");
    for folder in ["Picture", "BGM", "HWord", "CG"] {
        fs::create_dir_all(root.join(folder)).unwrap();
    }
    for name in [
        "Picture/Hero.webp",
        "BGM/intro.ogg",
        "Picture/tie.png",
        "Picture/tie.jpg",
        "HWord/word_effect_a.bmp",
        "CG/tie.png",
        "Main-Font.ttf",
        "CG/Bold.otf",
    ] {
        fs::write(root.join(name), b"high").unwrap();
    }
    write_zip(
        &low,
        &[
            ("Pack/Data/Picture/hero.png", b"low"),
            ("Pack/Data/Bgm/intro.mp3", b"low"),
            ("Pack/Data/other.ttf", b"font"),
        ],
    );
    let mut vfs = ModVfs::new();
    vfs.mount_path(&high, false).unwrap();
    vfs.mount_path(&low, false).unwrap();
    assert_eq!(
        vfs.resolve_texture_key("./DATA\\Picture/Hero.png"),
        Some("picture/hero.webp")
    );
    assert_eq!(
        vfs.resolve_texture_key("other/hero"),
        Some("picture/hero.webp")
    );
    assert_eq!(
        vfs.resolve_texture_key("picture/tie.png"),
        Some("picture/tie.png")
    );
    assert_eq!(vfs.resolve_texture_key("tie"), None);
    assert_eq!(
        vfs.resolve_texture_key("Picture/word_effect_a.png"),
        Some("hword/word_effect_a.bmp")
    );
    assert_eq!(
        vfs.resolve_audio_key("bgm/intro.mp3"),
        Some("bgm/intro.ogg")
    );
    assert!(vfs.has_dir("Data/Picture/"));
    assert_eq!(vfs.read_bytes("Picture/Hero.png").unwrap(), b"low");
    assert_eq!(vfs.summaries()[1].overridden_count, 2);
    assert_eq!(
        vfs.find_primary_font(None).unwrap().unwrap().file_name,
        "main-font.ttf"
    );
    assert_eq!(
        vfs.find_primary_font(Some("Bo_ld"))
            .unwrap()
            .unwrap()
            .file_name,
        "bold.otf"
    );
    assert_eq!(
        vfs.find_primary_font(Some("Other")).unwrap().unwrap().bytes,
        b"font"
    );
    assert_eq!(vfs.verify_all().unwrap().entries, 11);
}

#[test]
fn nested_patch_is_selectable_without_extracting_or_overriding_the_base_implicitly() {
    let dir = temp();
    let zip = dir.path().join("pack.zip");
    write_zip(
        &zip,
        &[
            ("__MACOSX/file", b"ignore"),
            ("Wrapper/Data/Picture/A.png", b"base"),
            ("Wrapper/Fix/Data/Picture/A.png", b"fixed"),
            ("Wrapper/Fix/Data/MapData/m.mps", b"map"),
        ],
    );
    let info = inspect_zip_archive(&zip).unwrap();
    assert!(info.is_mod_zip);
    assert_eq!(info.entry_count, 3);
    assert_eq!(info.nested_patch_dirs, ["Fix"]);
    let mut vfs = ModVfs::new();
    assert!(vfs.mount_patch(&zip, "../Fix", false).is_err());
    vfs.mount_path(&zip, false).unwrap();
    assert_eq!(vfs.read_bytes("picture/a.png").unwrap(), b"base");
    assert!(vfs.script_profile_hash().unwrap().is_empty());
    let mut patched = ModVfs::new();
    patched.mount_patch(&zip, "fix", false).unwrap();
    patched.mount_path(&zip, false).unwrap();
    assert_eq!(patched.read_bytes("picture/a.png").unwrap(), b"fixed");
    assert_eq!(
        patched.list_logical_paths_with_prefix("Data/MapData"),
        ["mapdata/m.mps"]
    );
    assert_eq!(fs::read_dir(dir.path()).unwrap().count(), 1);
}

#[test]
fn loose_and_zipped_wolves_expand_below_the_archive_stem_after_loose_entries() {
    let dir = temp();
    let archive = wolf("Database.dat", b"data");
    let zip = dir.path().join("mod.zip");
    write_zip(
        &zip,
        &[
            ("Data/BasicData.wolf", &archive),
            ("Data/Story.ini", b"text"),
        ],
    );
    let loose = dir.path().join("loose");
    fs::create_dir_all(loose.join("Data/BasicData")).unwrap();
    fs::write(loose.join("Data/BasicData.wolf"), &archive).unwrap();
    for path in [&loose, &zip] {
        let mut vfs = ModVfs::new();
        vfs.mount_path(path, false).unwrap();
        assert!(vfs.has_dir("basicdata"));
        assert!(!vfs.has_file("basicdata.wolf"));
        assert_eq!(
            vfs.read_bytes("Data/BasicData/database.dat").unwrap(),
            b"data"
        );
        assert_eq!(vfs.verify_all().unwrap().embedded_wolves, 1);
        assert_eq!(vfs.script_profile_hash().unwrap(), "7c0721e55c595afb");
        let mut ignored = ModVfs::new();
        ignored.mount_path(path, true).unwrap();
        assert!(ignored.summaries()[0].has_scripts && !ignored.summaries()[0].effective_scripts);
        assert!(ignored.script_profile_hash().unwrap().is_empty());
        assert!(!ignored.has_file("basicdata/database.dat"));
    }
    fs::write(loose.join("Data/BasicData/Database.dat"), b"more").unwrap();
    let mut vfs = ModVfs::new();
    vfs.mount_path(&loose, false).unwrap();
    assert_eq!(vfs.read_bytes("basicdata/database.dat").unwrap(), b"more");
    assert_ne!(vfs.script_profile_hash().unwrap(), "7c0721e55c595afb");
}

#[test]
fn config_priority_and_ignored_scripts_apply_only_to_actual_overrides() {
    let dir = temp();
    let root = dir.path();
    for name in ["first", "second"] {
        let basic = root.join(name).join("BasicData");
        fs::create_dir_all(&basic).unwrap();
        for file in ["Database.dat", "Game.dat", "CDatabase.project"] {
            fs::write(basic.join(file), name).unwrap();
        }
    }
    fs::write(root.join(mod_config::CONFIG_FILE_NAME), br#"{"mods":[{"source_path":"first"},{"source_path":"second","order":9,"ignore_scripts":true},{"source_path":"missing","enabled":false}]}"#).unwrap();
    let config = mod_config::load(root).unwrap();
    let mut vfs = ModVfs::new();
    vfs.mount_config(root, &config, true).unwrap();
    assert_eq!(vfs.file_count(), 0);
    vfs.mount_config(root, &config, false).unwrap();
    assert_eq!(vfs.read_bytes("BasicData/Game.dat").unwrap(), b"second");
    assert_eq!(
        vfs.read_bytes("BasicData/CDatabase.project").unwrap(),
        b"first"
    );
    assert_eq!(vfs.read_bytes("BasicData/Database.dat").unwrap(), b"first");
    let original = vfs.script_profile_hash().unwrap();
    fs::write(root.join("second/BasicData/Database.dat"), b"unused").unwrap();
    assert_eq!(vfs.script_profile_hash().unwrap(), original);
    fs::write(root.join("first/BasicData/Database.dat"), b"other").unwrap();
    assert_ne!(vfs.script_profile_hash().unwrap(), original);
}

#[test]
fn inspection_distinguishes_saves_language_packs_and_map_overrides() {
    let dir = temp();
    let path = dir.path().join("test.zip");
    write_zip(
        &path,
        &[
            ("Data/Story.ini", b""),
            ("Data/MyFont.ttf", b""),
            ("Data/Save/slot_1.json", b"{}"),
        ],
    );
    let info = inspect_zip_archive(&path).unwrap();
    assert!(info.has_save_signature && info.has_mod_signature && !info.is_mod_zip);
    assert!(info.is_likely_language_pack);
    assert_eq!(info.font_names, ["myfont.ttf"]);
    write_zip(
        &path,
        &[("Data/Story.ini", b""), ("Data/MapData.wolf", b"invalid")],
    );
    let info = inspect_zip_archive(&path).unwrap();
    assert!(info.has_script_changes && !info.is_likely_language_pack);
    let mut vfs = ModVfs::new();
    assert!(vfs.mount_path(&path, false).is_err());
    assert_eq!(vfs.file_count(), 0);
}

#[test]
fn bounded_text_reads_use_strict_utf8_then_legacy_decoders_and_normalize_lines() {
    assert_eq!(
        decode_text_bytes(b"\xef\xbb\xbfok\r\nnext\rend"),
        "ok\nnext\nend"
    );
    assert_eq!(decode_text_bytes(&SHIFT_JIS.encode("あいう").0), "あいう");
    assert_eq!(decode_text_bytes(&GBK.encode("你好世界").0), "你好世界");
    assert_eq!(
        decode_text_with_fallbacks(&EUC_KR.encode("안녕하세요").0, &[SHIFT_JIS, EUC_KR]),
        "안녕하세요"
    );
    let dir = temp();
    fs::write(dir.path().join("Story.ini"), b"line\r").unwrap();
    let mut vfs = ModVfs::new();
    vfs.mount_path(dir.path(), false).unwrap();
    assert!(vfs.read_text_file("story.ini", 4).is_err());
    assert_eq!(vfs.read_text_file("story.ini", 5).unwrap(), "line\n");
    for bad in [
        "../story.ini",
        "data/../story.ini",
        "story.ini\n",
        "C:story.ini",
    ] {
        assert!(vfs.read_text_file(bad, 5).is_err());
    }
}

#[test]
fn oversized_files_are_rejected_before_mount_publication() {
    for (name, limit) in [
        ("file.png", MAX_ENTRY_READ_BYTES),
        ("basicdata.wolf", MAX_EMBEDDED_WOLF_BYTES),
    ] {
        let dir = temp();
        fs::File::create(dir.path().join(name))
            .unwrap()
            .set_len(limit as u64 + 1)
            .unwrap();
        let mut vfs = ModVfs::new();
        assert!(vfs.mount_path(dir.path(), false).is_err());
        assert_eq!(vfs.file_count(), 0);
    }
}

#[test]
fn configured_mounts_are_atomic_when_a_later_zip_is_invalid() {
    let dir = temp();
    let root = dir.path();
    fs::create_dir(root.join("first")).unwrap();
    fs::write(root.join("first/story.ini"), b"story").unwrap();
    let zip = root.join("second.zip");
    fs::write(&zip, b"invalid").unwrap();
    let config = mod_config::sync_with_directory(root, None).unwrap();
    assert_eq!(config.mods.len(), 2);
    let mut vfs = ModVfs::new();
    assert!(vfs.mount_config(root, &config, false).is_err());
    assert!(vfs.summaries().is_empty());
    assert_eq!(vfs.file_count(), 0);
    write_zip(&zip, &[("Data/Picture/item.png", b"image")]);
    vfs.mount_config(root, &config, false).unwrap();
    assert_eq!(vfs.verify_all().unwrap().entries, 2);
}

#[test]
fn loose_patch_and_script_hash_are_independent_of_archive_order() {
    let dir = temp();
    let root = dir.path().join("loose");
    fs::create_dir_all(root.join("Data")).unwrap();
    fs::write(root.join("Data/story.ini"), b"story").unwrap();
    let files: [(&str, &[u8]); 2] = [
        ("Data/MapData/z.mps", b"map"),
        ("Data/BasicData/Database.dat", b"db"),
    ];
    for (name, bytes) in files {
        let path = root.join("Fix").join(name);
        fs::create_dir_all(path.parent().unwrap()).unwrap();
        fs::write(path, bytes).unwrap();
    }
    let mut loose = ModVfs::new();
    loose.mount_patch(&root, "Fix", false).unwrap();
    let path = dir.path().join("pack.zip");
    write_zip(&path, &files);
    let mut zipped = ModVfs::new();
    zipped.mount_path(&path, false).unwrap();
    assert_eq!(loose.file_count(), 2);
    let hash = loose.script_profile_hash().unwrap();
    assert_eq!(hash.len(), 16);
    assert_eq!(hash, zipped.script_profile_hash().unwrap());
}

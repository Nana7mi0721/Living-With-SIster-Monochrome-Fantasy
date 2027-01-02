#![forbid(unsafe_code)]

use image::{Rgba, RgbaImage};
use lwsmf_save::{SaveCodec, SaveState};
use serde_json::{json, Value};
use sha2::{Digest, Sha256};
use std::fs;
use std::path::Path;
use std::process::{Command, Output};

fn cli() -> Command {
    Command::new(env!("CARGO_BIN_EXE_lwsmf-cli"))
}

#[test]
fn route_writes_a_scripted_trace_without_external_game_assets() {
    let temp = tempfile::tempdir().unwrap();
    let root = temp.path();
    fs::write(root.join("database.json"), b"{}").unwrap();
    let programs = json!({"common_events":[],"maps":[{"id":9,"file":"TitleMap.mps","events":[{"id":2,"slots":[
        {"op":121,"params":[2000001,4,0,4]},
        {"op":250,"params":[18,97,0,4096,2000002]},
        {"op":180,"params":[10]}
    ]}]}]});
    fs::write(root.join("programs.json"), programs.to_string()).unwrap();
    let out = root.join("results/trace.json");
    let output = cli()
        .args(["route", "--game-data"])
        .arg(root)
        .args(["--frames", "2", "--out"])
        .arg(&out)
        .output()
        .unwrap();
    assert!(
        output.status.success(),
        "{}",
        String::from_utf8_lossy(&output.stderr)
    );
    let doc: serde_json::Value = serde_json::from_slice(&fs::read(out).unwrap()).unwrap();
    assert_eq!(doc["schema"], "wolf.route");
    assert_eq!(doc["schema_version"], 1);
    assert_eq!(doc["route"], "title_newgame_map1005");
    assert_eq!(doc["frames"], 2);
    assert_eq!(doc["total_steps"], 3);
    assert_eq!(
        doc["steps"][0],
        json!({"step":1,"frame":1,"map_id":-1,"event_id":2,"pc":0,"op":121,"vars":{"1":4},"str_vars":{},"effects":[]})
    );
    assert_eq!(doc["steps"][1]["vars"]["2"], 32);
    assert_eq!(doc["steps"][1]["effects"][0]["kind"], "database");
}

#[test]
fn invalid_routes_do_not_replace_existing_output_or_echo_paths() {
    let temp = tempfile::tempdir().unwrap();
    let out = temp.path().join("previous.json");
    fs::write(&out, b"previous").unwrap();
    for args in [
        ["route", "--frames", "0"].as_slice(),
        &["route-full"],
        &["route-full", "--live-semantics"],
    ] {
        let result = cli()
            .args(args)
            .arg("--game-data")
            .arg(temp.path().join("missing-game-directory"))
            .arg("--out")
            .arg(&out)
            .output()
            .unwrap();
        assert_eq!(result.status.code(), Some(1));
        assert!(!String::from_utf8_lossy(&result.stderr).contains("missing-game-directory"));
        assert_eq!(fs::read(&out).unwrap(), b"previous");
    }
}

#[test]
fn inspect_verifies_plaintext_digest_and_rejects_bad_base() {
    let output = cli()
        .args([
            "inspect-pak",
            "../../godot/tests/fixtures/media_pack_tiny.pak",
            "--decode-all",
        ])
        .output()
        .unwrap();
    assert!(output.status.success());
    let summary = String::from_utf8(output.stdout).unwrap();
    assert!(summary.contains("decoded=2 sha256=a4091494"));
    let output = cli()
        .args([
            "inspect-pak",
            "../../godot/tests/fixtures/media_pack_delta_tiny.pak",
            "--decode-all",
        ])
        .output()
        .unwrap();
    assert!(!output.status.success());
    assert!(String::from_utf8_lossy(&output.stderr).contains("CRC32"));
}

fn write_game_data(root: &std::path::Path) {
    let database = br#"{"cdata":{"types":[{"fields":[],"rows":[{}]}]}}"#;
    let mut binary = b"LWSBIN01".to_vec();
    binary.extend(1u32.to_le_bytes());
    binary.resize(28, 0);
    for _ in 0..4 {
        binary.extend(60u64.to_le_bytes());
    }
    let manifest = json!({"schema":"wolf.manifest","schema_version":1,"assets":[],"counts":{"maps":0,"common_events":0,"slots":0},
        "artifacts":{"database":{"path":"database.json","bytes":database.len(),"sha256":format!("{:x}",Sha256::digest(database))},
            "programs":{"path":"programs.lwsbin","bytes":binary.len(),"sha256":format!("{:x}",Sha256::digest(&binary))}}});
    fs::write(root.join("manifest.json"), manifest.to_string()).unwrap();
    fs::write(root.join("database.json"), database).unwrap();
    fs::write(root.join("programs.lwsbin"), binary).unwrap();
}

#[test]
fn verify_assets_checks_mod_layers_and_redacts_failures() {
    let directory = tempfile::tempdir_in(env!("CARGO_MANIFEST_DIR")).unwrap();
    let root = directory.path();
    write_game_data(root);
    let high = root.join("first");
    let low = root.join("second");
    let managed = root.join("managed");
    for path in [&high, &low, &managed.join("third")] {
        fs::create_dir_all(path.join("Data/BasicData")).unwrap();
        fs::write(path.join("Data/BasicData/Database.dat"), b"data").unwrap();
    }
    let verify = || {
        let mut command = cli();
        command
            .args(["verify-assets", "--game-data"])
            .arg(root)
            .arg("--mod-path")
            .arg(&high)
            .arg("--mod-path")
            .arg(&low)
            .arg("--mods-dir")
            .arg(&managed);
        command
    };
    let output = verify().output().unwrap();
    assert!(
        output.status.success(),
        "{}",
        String::from_utf8_lossy(&output.stderr)
    );
    let report = String::from_utf8(output.stdout).unwrap();
    assert!(report.contains("mods=3 entries=3 files=1 bytes=12"));
    assert!(report.contains("script_profile_hash="));
    assert!(!report.contains("script_profile_hash=-"));
    assert!(report.contains("script_profile_hash=7c0721e55c595afb"));
    let broken = root.join("untrusted-directory.zip");
    fs::write(&broken, b"not an archive").unwrap();
    let output = verify().arg("--mod-path").arg(broken).output().unwrap();
    assert!(!output.status.success());
    let error = String::from_utf8_lossy(&output.stderr);
    assert!(!error.contains("untrusted-directory"));
    assert!(!error.contains(root.to_str().unwrap()));
    assert!(!String::from_utf8_lossy(&output.stdout).contains("assets verified"));
    fs::write(managed.join("mods_config.json"), b"{").unwrap();
    assert!(!verify().output().unwrap().status.success());
    assert_eq!(fs::read_dir(&managed).unwrap().count(), 2);
}

#[test]
fn database_and_manifest_require_valid_structure_and_hashes() {
    let directory = tempfile::tempdir_in(env!("CARGO_MANIFEST_DIR")).unwrap();
    let root = directory.path();
    write_game_data(root);
    let verify = || {
        cli()
            .args(["verify-assets", "--game-data"])
            .arg(root)
            .output()
            .unwrap()
    };
    assert!(verify().status.success());
    let output = cli()
        .arg("dump-db")
        .arg(root.join("database.json"))
        .arg("--project-dir")
        .arg(root)
        .output()
        .unwrap();
    assert!(output.status.success());
    assert!(String::from_utf8_lossy(&output.stdout).contains("cdata tables=1 rows=1 fields=0"));
    fs::write(root.join("database.json"), b"{}").unwrap();
    assert!(!verify().status.success());
    fs::write(root.join("manifest.json"), b"{}").unwrap();
    assert!(!verify().status.success());
}

#[test]
fn failures_do_not_echo_private_paths() {
    for command in ["inspect-pak", "dump-db", "unknown"] {
        let output = cli()
            .args([command, "untrusted-directory/missing"])
            .output()
            .unwrap();
        assert!(!output.status.success());
        assert!(!String::from_utf8_lossy(&output.stderr).contains("untrusted-directory"));
    }
    assert!(cli().arg("--version").output().unwrap().status.success());
}

fn success(command: &mut Command) -> String {
    let output = command.output().unwrap();
    assert!(
        output.status.success(),
        "{}",
        String::from_utf8_lossy(&output.stderr)
    );
    String::from_utf8(output.stdout).unwrap()
}

fn assert_private_failure(output: &Output, root: &Path) {
    assert_eq!(output.status.code(), Some(1));
    for stream in [&output.stdout, &output.stderr] {
        let text = String::from_utf8_lossy(stream);
        assert!(!text.contains(root.to_str().unwrap()));
        assert!(!text.contains("private-input"));
    }
}

#[test]
fn synthetic_capture_renders_distinct_rgba_frames_with_matching_digests() {
    let temp = tempfile::tempdir().unwrap();
    let out = temp.path().join("renders");
    let summary = success(
        cli()
            .args([
                "capture",
                "--synthetic-scene",
                "--width",
                "320",
                "--height",
                "180",
                "--frames",
                "60,10,10",
                "--out-dir",
            ])
            .arg(&out),
    );
    assert!(summary.contains("frames=2"));
    let text = fs::read_to_string(out.join("manifest.json")).unwrap();
    assert!(!text.contains(temp.path().to_str().unwrap()));
    let doc: Value = serde_json::from_str(&text).unwrap();
    let frames = doc["frames"].as_array().unwrap();
    assert_eq!(frames.len(), 2);
    for (report, frame) in frames.iter().zip([10, 60]) {
        let file = format!("frame_{frame}.png");
        let bytes = fs::read(out.join(&file)).unwrap();
        let image = image::load_from_memory_with_format(&bytes, image::ImageFormat::Png)
            .unwrap()
            .into_rgba8();
        assert_eq!(image.dimensions(), (320, 180));
        assert!(image.pixels().any(|pixel| pixel != image.get_pixel(0, 0)));
        assert_eq!(report["frame"], frame);
        assert_eq!(report["file"], file);
        assert_eq!(report["width"], 320);
        assert_eq!(report["height"], 180);
        assert_eq!(report["sha256"], format!("{:x}", Sha256::digest(&bytes)));
        assert!(report["active_pictures"].as_u64().unwrap() >= 2);
        assert_eq!(report["non_transparent_ratio"], 1.0);
    }
    assert_ne!(frames[0]["sha256"], frames[1]["sha256"]);
}

#[test]
fn capture_selects_named_scenes_and_rejects_invalid_arguments_privately() {
    let temp = tempfile::tempdir().unwrap();
    let out = temp.path().join("private-input");
    let capture = || {
        let mut command = cli();
        command
            .args(["capture", "--synthetic-scene", "--out-dir"])
            .arg(&out);
        command
    };
    for args in [
        ["--width", "0"],
        ["--height", "0"],
        ["--frames", ""],
        ["--frames", "10,,60"],
        ["--frames", "10,bad"],
        ["--frames", "10,"],
    ] {
        let output = capture().args(args).output().unwrap();
        assert_eq!(output.status.code(), Some(2));
        assert!(!output.stderr.is_empty());
        for stream in [&output.stderr, &output.stdout] {
            let text = String::from_utf8_lossy(stream);
            assert!(!text.contains("private-input"));
            assert!(!text.contains(temp.path().to_str().unwrap()));
        }
        assert!(!out.exists());
    }
    success(capture().args(["--scenes", "title"]));
    let manifest: Value =
        serde_json::from_slice(&fs::read(out.join("manifest.json")).unwrap()).unwrap();
    let frames = manifest["frames"].as_array().unwrap();
    assert_eq!(frames.len(), 1);
    assert_eq!(frames[0]["scene"], "title");
    assert_eq!(frames[0]["frame"], 10);
    assert!(out.join("frame_10.png").is_file());
}

#[test]
fn title_capture_resolves_mixed_case_packed_images_and_overlays() {
    let temp = tempfile::tempdir().unwrap();
    let root = temp.path();
    fs::write(root.join("database.json"), b"{}").unwrap();
    let programs = json!({"common_events":[],"maps":[{"id":9,"file":"TitleMap.mps","events":[{"id":2,"slots":[
        {"op":150,"params":[0,70001,0,1,1,1,255,12,20,100],"strings":["pIcTuRe\\FACE01"]},
        {"op":150,"params":[48,2,0,200,60,1,255,160,120,100]},
        {"op":150,"params":[32,3,0,160,48,1,255,180,130,100],"strings":["\\c[1]Window"]},
        {"op":101,"strings":["Dialogue"]},
        {"op":180,"params":[10]}
    ]}]}]});
    fs::write(root.join("programs.json"), programs.to_string()).unwrap();
    let pak = "../../godot/tests/fixtures/media_pack_tiny.pak";
    let mut reader = lwsmf_format::media_pak::MediaPakReader::open(pak).unwrap();
    let face = reader.read_image("Picture/Face01").unwrap();
    let capture = || {
        let mut command = cli();
        command
            .args(["capture", "--scenes", "title", "--game-data"])
            .arg(root)
            .arg("--out-dir")
            .arg(root);
        command
    };
    success(capture().args(["--media-pak", pak]));
    let manifest: Value =
        serde_json::from_slice(&fs::read(root.join("manifest.json")).unwrap()).unwrap();
    assert_eq!(manifest["frames"][0]["scene"], "title");
    assert_eq!(manifest["frames"][0]["active_pictures"], 3);
    let png = root.join("frame_1.png");
    let image = image::open(&png).unwrap().into_rgba8();
    assert!(image.get_pixel(240, 150)[3] > 0);
    assert!(image.get_pixel(400, 480)[3] > 0);
    for (column, row, pixel) in face.enumerate_pixels() {
        assert_eq!(image.get_pixel(12 + column, 20 + row)[3], pixel[3]);
    }
    assert_eq!(image.get_pixel(80, 60)[3], 0);
    success(&mut capture());
    assert_eq!(
        image::open(png).unwrap().into_rgba8().get_pixel(80, 60)[3],
        255
    );
}

#[test]
fn diff_image_enforces_each_threshold_and_writes_a_heatmap_on_failure() {
    let temp = tempfile::tempdir().unwrap();
    let root = temp.path();
    let expected = root.join("reference.png");
    let actual = root.join("private-input.png");
    let heatmap = root.join("diff/result.png");
    let mut pixels = RgbaImage::from_pixel(10, 10, Rgba([80; 4]));
    pixels.save(&expected).unwrap();
    pixels.save(&actual).unwrap();
    let diff = || {
        let mut command = cli();
        command
            .args(["diff-image", "--expected"])
            .arg(&expected)
            .arg("--actual")
            .arg(&actual);
        command
    };
    assert!(success(&mut diff()).contains("diff.image pass=true mean_abs=0.000000 max_delta=0"));
    pixels.get_pixel_mut(3, 4)[3] += 16;
    pixels.save(&actual).unwrap();
    assert!(
        success(&mut diff()).contains("pass=true mean_abs=0.040000 max_delta=16 diff_ratio=0.01")
    );
    for args in [
        ["--max-mean-abs", "0.039"],
        ["--max-channel-delta", "15"],
        ["--max-diff-ratio", "0.009"],
    ] {
        let output = diff()
            .args(args)
            .arg("--out-diff")
            .arg(&heatmap)
            .output()
            .unwrap();
        assert_private_failure(&output, root);
        assert!(String::from_utf8_lossy(&output.stdout).contains("diff.image pass=false"));
    }
    let difference = image::open(heatmap).unwrap().into_rgba8();
    assert_eq!(difference.dimensions(), (10, 10));
    assert_eq!(difference.get_pixel(3, 4).0, [255, 0, 255, 255]);
    assert_ne!(difference.get_pixel(0, 0), difference.get_pixel(3, 4));
}

#[test]
fn diff_image_rejects_mismatched_dimensions_and_malformed_pngs_privately() {
    let temp = tempfile::tempdir().unwrap();
    let root = temp.path();
    let expected = root.join("reference.png");
    let actual = root.join("private-input.png");
    RgbaImage::new(12, 10).save(&expected).unwrap();
    RgbaImage::new(10, 12).save(&actual).unwrap();
    let diff = || {
        cli()
            .args(["diff-image", "--expected"])
            .arg(&expected)
            .arg("--actual")
            .arg(&actual)
            .output()
            .unwrap()
    };
    let mismatch = diff();
    assert_private_failure(&mismatch, root);
    assert!(String::from_utf8_lossy(&mismatch.stderr).contains("dimensions mismatch"));
    fs::write(&actual, b"not a PNG").unwrap();
    assert_private_failure(&diff(), root);
}

fn probe_save(path: &Path) -> Value {
    let report = success(cli().args(["probe-save", "--in"]).arg(path));
    assert!(!report.contains(path.parent().unwrap().to_str().unwrap()));
    let doc: Value = serde_json::from_str(&report).unwrap();
    assert_eq!(doc["importable"], true);
    assert!(doc["version"].is_number());
    assert!(!doc["label"].as_str().unwrap().is_empty());
    assert!(!doc["summary"].as_str().unwrap().is_empty());
    assert!(doc["losses"].is_array());
    doc
}

#[test]
fn probe_native_save_reports_progress_privately_and_rejects_corruption() {
    let temp = tempfile::tempdir().unwrap();
    let input = temp.path().join("private-input.json");
    let state = SaveState {
        vars: vec![7],
        play_frames: 3600,
        ..Default::default()
    };
    fs::write(&input, SaveCodec::to_bytes(&state).unwrap()).unwrap();
    let valid = probe_save(&input);
    assert_eq!(valid["format_id"], "lwsmf.native.json");
    assert_eq!(valid["importable"], true);
    assert_eq!(valid["summary"], "Day 7 (3600 frames)");
    assert_eq!(valid["file_name"], "<REDACTED>");
    assert!(!valid.to_string().contains("private-input"));

    fs::write(&input, b"{\"schema\":").unwrap();
    let corrupt = cli()
        .args(["probe-save", "--in"])
        .arg(&input)
        .output()
        .unwrap();
    assert_private_failure(&corrupt, temp.path());
    let invalid: Value = serde_json::from_slice(&corrupt.stdout).unwrap();
    assert_eq!(invalid["importable"], false);
    assert_eq!(invalid["file_name"], "<REDACTED>");
}

#[test]
fn save_conversion_preserves_progression_across_retail_formats() {
    let temp = tempfile::tempdir().unwrap();
    let mut state = SaveState {
        map_id: 1005,
        map_file: "SampleMapA.mps".into(),
        vars: vec![0; 800],
        play_frames: 12345,
        ..Default::default()
    };
    state.vars[7] = 999;
    state.vars[519] = 42;
    let mut input = temp.path().join("cookie.json");
    fs::write(&input, SaveCodec::to_bytes(&state).unwrap()).unwrap();
    let first = probe_save(&input);
    assert_eq!(first["format_id"], "lwsmf.native.json");
    assert_eq!(first["file_name"], "<REDACTED>");
    for (target, id) in [
        ("dlsite", "dlsite.wolf"),
        ("hbox", "hbox.rmmv.rpgsave"),
        ("r24", "r24.unity.wsv"),
        ("json", "lwsmf.native.json"),
        ("steam", "steam.wolf"),
    ] {
        let out = temp.path().join("converted").join(target);
        let summary = success(
            cli()
                .args(["convert-save", "--in"])
                .arg(&input)
                .args(["--title", "Slot A", "--to", target, "--out"])
                .arg(&out),
        );
        assert!(summary.contains(&format!("to={id}")));
        assert!(summary.contains("losses="));
        assert!(!summary.contains(temp.path().to_str().unwrap()));
        let bytes = fs::read(&out).unwrap();
        assert!(!bytes.is_empty());
        assert_eq!(probe_save(&out)["format_id"], id);
        if target == "json" {
            let restored = SaveCodec::from_bytes(&bytes, None).unwrap();
            assert_eq!(restored.vars[7], 999);
            assert_eq!(restored.vars[519], 42);
            assert_eq!(restored.play_frames, 12300);
        }
        input = out;
    }
}

#[test]
fn invalid_and_oversized_saves_never_replace_output_or_disclose_paths() {
    let temp = tempfile::tempdir().unwrap();
    let root = temp.path();
    let input = root.join("private-input.sav");
    let out = root.join("previous.json");
    fs::write(&out, b"previous").unwrap();
    fs::write(&input, b"corrupt").unwrap();
    for oversized in [false, true] {
        if oversized {
            fs::File::create(&input)
                .unwrap()
                .set_len(lwsmf_save::contracts::MAX_SAVE_BYTES as u64 + 1)
                .unwrap();
        }
        let probe = cli()
            .args(["probe-save", "--in"])
            .arg(&input)
            .output()
            .unwrap();
        assert_private_failure(&probe, root);
        let convert = cli()
            .args(["convert-save", "--in"])
            .arg(&input)
            .args(["--to", "json", "--out"])
            .arg(&out)
            .output()
            .unwrap();
        assert_private_failure(&convert, root);
        assert_eq!(fs::read(&out).unwrap(), b"previous");
    }
}

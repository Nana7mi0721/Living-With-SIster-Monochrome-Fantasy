#![forbid(unsafe_code)]

use serde_json::json;
use sha2::{Digest, Sha256};
use std::fs;
use std::process::Command;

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

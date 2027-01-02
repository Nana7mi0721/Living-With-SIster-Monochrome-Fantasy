#![forbid(unsafe_code)]

use serde_json::json;
use sha2::{Digest, Sha256};
use std::fs;
use std::process::Command;

fn cli() -> Command {
    Command::new(env!("CARGO_BIN_EXE_lwsmf-cli"))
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

#[test]
fn database_and_manifest_require_valid_structure_and_hashes() {
    let directory = tempfile::tempdir_in(env!("CARGO_MANIFEST_DIR")).unwrap();
    let root = directory.path();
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

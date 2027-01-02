use super::{sample_state, temp_dir};
use lwsmf_save::audit::{SaveAuditReport, SaveAuditSource};
use lwsmf_save::native_json::SaveCodec;
use lwsmf_save::slot_store::{SaveSlotSource, SaveSlotStore};

#[test]
fn native_json_round_trip_and_unicode_are_lossless() {
    let state = sample_state();
    let bytes = SaveCodec::to_bytes(&state).expect("encode");
    let decoded = SaveCodec::from_bytes(&bytes, None).expect("decode");
    assert_eq!(decoded.vars[519], 42);
    assert_eq!(decoded.str_vars[3], "雪と姉妹");
    assert_eq!(decoded.db_overlays, state.db_overlays);
}

#[test]
fn native_json_migrates_old_schema_and_records_audit() {
    let mut json = serde_json::to_value(sample_state()).expect("value");
    json["schema_version"] = serde_json::json!(1);
    json["play_frames"] = serde_json::json!(-4);
    json["map_id"] = serde_json::json!(-5);
    let mut audit = SaveAuditReport {
        source_kind: SaveAuditSource::NativeMain,
        ..SaveAuditReport::default()
    };
    let state = SaveCodec::from_json(
        &serde_json::to_string(&json).expect("json"),
        Some(&mut audit),
    )
    .expect("migrate");
    assert_eq!(state.schema_version, 3);
    assert_eq!(state.play_frames, 0);
    assert_eq!(state.map_id, 0);
    assert_eq!(audit.migrated_from_schema, Some(1));
}

#[test]
fn corrupt_main_uses_valid_backup_and_oversized_shape_fails_closed() {
    let dir = temp_dir();
    let store = SaveSlotStore::new(dir.path());
    let path = store.slot_path(1);
    std::fs::create_dir_all(dir.path()).expect("directory");
    std::fs::write(&path, b"not json").expect("corrupt main");
    std::fs::write(
        format!("{}.bak", path.display()),
        SaveCodec::to_bytes(&sample_state()).expect("backup"),
    )
    .expect("backup");
    let read = store.read_slot(1);
    assert_eq!(read.source, SaveSlotSource::Backup);
    assert!(read.state.is_some());

    let mut state = sample_state();
    state.vars = vec![0; lwsmf_save::native_json::MAX_EXPANDED_BANK_SLOTS + 1];
    assert!(SaveCodec::to_bytes(&state).is_err());
}

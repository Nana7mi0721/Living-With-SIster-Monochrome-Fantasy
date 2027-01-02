use super::{sample_state, temp_dir};
use lwsmf_save::native_json::SaveCodec;
use lwsmf_save::{SaveBatchTransaction, SaveSlotStore};
use std::sync::Arc;
use std::thread;

#[test]
fn transaction_rolls_back_when_hook_rejects_commit() {
    let dir = temp_dir();
    let path = dir.path().join("slot.json");
    std::fs::write(&path, b"old").expect("old");
    let mut transaction = SaveBatchTransaction::new();
    transaction.stage_bytes(&path, b"new").expect("stage");
    assert!(transaction
        .commit_with_hook(|_| Err(lwsmf_save::Error::Transaction("injected".into())))
        .is_err());
    assert_eq!(std::fs::read(&path).expect("read"), b"old");
}

#[test]
fn concurrent_slot_writers_publish_only_valid_json() {
    let dir = temp_dir();
    let store = Arc::new(SaveSlotStore::new(dir.path()));
    thread::scope(|scope| {
        for iteration in 0..32 {
            let store = Arc::clone(&store);
            scope.spawn(move || {
                let mut state = sample_state();
                for round in 0..16 {
                    state.play_frames = iteration * 16 + round;
                    store.write_slot(1, &state).expect("write slot");
                    assert!(store.read_slot(1).ok());
                }
            });
        }
    });
    let bytes = std::fs::read(store.slot_path(1)).expect("slot");
    assert!(SaveCodec::from_bytes(&bytes, None).is_ok());
}

#[test]
fn slot_store_rotates_backup_and_lists_slots() {
    let dir = temp_dir();
    let store = SaveSlotStore::new(dir.path());
    store.write_slot(1, &sample_state()).expect("first");
    let mut changed = sample_state();
    changed.play_frames = 999;
    store.write_slot(1, &changed).expect("second");
    assert!(store.slot_path(1).with_extension("json.bak").is_file());
    assert_eq!(store.list_slots().expect("slots"), vec![1]);
}

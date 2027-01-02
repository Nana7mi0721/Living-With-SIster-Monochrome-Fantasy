use lwsmf_shell::flight_recorder::FlightRecorder;
use lwsmf_vfs::zip_reader::ZipReader;
use serde_json::Value;
use std::{fs, sync::mpsc, thread, time::Duration};

fn messages(data: &[u8]) -> Vec<String> {
    std::str::from_utf8(data)
        .unwrap()
        .lines()
        .map(|line| {
            let event: Value = serde_json::from_str(line).unwrap();
            assert!(event["ms"].is_u64());
            event["message"].as_str().unwrap().to_owned()
        })
        .collect()
}

#[test]
fn recorder_redacts_paths_and_credential_fields_before_persistence() {
    let root = tempfile::tempdir().unwrap();
    let recorder = FlightRecorder::new(root.path(), 8).unwrap();
    for message in [
        "Scene loaded",
        "saves/private.json",
        r"Mods\local",
        "Authorization",
        "password",
        "PIN hidden",
    ] {
        recorder.record(message);
        recorder.flush().unwrap();
    }
    let log = fs::read(root.path().join("flight.jsonl")).unwrap();
    let entries = messages(&log);
    assert_eq!(entries.len(), 6);
    assert_eq!(entries[0], "Scene loaded");
    assert!(entries[1..].iter().all(|message| message == "<REDACTED>"));
}

#[test]
fn burst_producer_finishes_without_waiting_for_disk_and_counts_overflow() {
    let root = tempfile::tempdir().unwrap();
    let recorder = FlightRecorder::new(root.path(), 2).unwrap();
    let (sender, receiver) = mpsc::channel();
    let producer = thread::spawn(move || {
        for _ in 0..20_000 {
            recorder.record("Frame");
        }
        sender.send(recorder.dropped()).unwrap();
        recorder
    });
    let dropped = receiver
        .recv_timeout(Duration::from_secs(5))
        .expect("producer stalled");
    assert!(dropped > 0);
    let recorder = producer.join().unwrap();
    recorder.flush().unwrap();
    recorder.record("Last event");
    let entries = messages(&recorder.flush().unwrap());
    assert!(entries.len() <= 2);
    assert_eq!(entries.last().unwrap(), "Last event");
}

#[test]
fn diagnostic_directory_and_zip_contain_the_same_sanitized_snapshot() {
    let root = tempfile::tempdir().unwrap();
    let recorder = FlightRecorder::new(root.path(), 8).unwrap();
    recorder.record("private/save.json");
    let directory = root.path().join("diagnostics");
    let archive = root.path().join("diagnostics.zip");
    recorder.export_diagnostic_bundle(&directory).unwrap();
    recorder.export_diagnostic_bundle(&archive).unwrap();
    let log = fs::read(directory.join("flight.jsonl")).unwrap();
    assert_eq!(messages(&log), ["<REDACTED>"]);
    let summary: Value =
        serde_json::from_slice(&fs::read(directory.join("summary.json")).unwrap()).unwrap();
    assert_eq!(summary["version"], lwsmf_shell::version());
    assert_eq!(summary["dropped"], 0);
    let zip = ZipReader::open(&archive).unwrap();
    assert_eq!(zip.entries().len(), 2);
    for name in ["flight.jsonl", "summary.json"] {
        let index = zip
            .entries()
            .iter()
            .position(|entry| entry.name == name)
            .unwrap();
        assert_eq!(
            zip.read(index).unwrap(),
            fs::read(directory.join(name)).unwrap()
        );
    }
}

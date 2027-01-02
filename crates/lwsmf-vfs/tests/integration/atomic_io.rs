use super::temp;
use lwsmf_vfs::atomic_io::*;
use std::{
    fs,
    path::Path,
    sync::{mpsc, Arc, Barrier},
    thread,
    time::Duration,
};

#[test]
fn synced_utf8_replacement_leaves_only_the_destination() {
    let dir = temp();
    let name = Path::new("nested/text");
    write_bytes(dir.path(), name, b"original").unwrap();
    write_text(dir.path(), name, "雪\n").unwrap();
    assert_eq!(fs::read(dir.path().join(name)).unwrap(), "雪\n".as_bytes());
    assert_eq!(fs::read_dir(dir.path().join("nested")).unwrap().count(), 1);
    assert!(write_text(dir.path(), Path::new("nested"), "").is_err());
    assert!(write_text(dir.path(), Path::new("../escape"), "").is_err());
}

#[test]
fn batch_replaces_files_across_shared_and_distinct_parents() {
    let dir = temp();
    let root = dir.path();
    let items: &[(&Path, &[u8])] = &[
        (Path::new("shared/first"), b"one"),
        (Path::new("other/second"), b"two"),
        (Path::new("shared/third"), b"three"),
    ];
    for &(path, _) in items {
        write_bytes(root, path, b"original").unwrap();
    }
    write_bytes_coalesced(root, items).unwrap();
    for &(path, expected) in items {
        assert_eq!(fs::read(root.join(path)).unwrap(), expected);
    }
    assert_eq!(fs::read_dir(root.join("shared")).unwrap().count(), 2);
    assert_eq!(fs::read_dir(root.join("other")).unwrap().count(), 1);
}

#[test]
fn batch_validates_later_paths_and_targets_before_replacing_files() {
    let dir = temp();
    let root = dir.path();
    let first = Path::new("nested/first");
    write_bytes(root, first, b"original").unwrap();
    for invalid in [Path::new("../escape"), Path::new("nested")] {
        let result = write_bytes_coalesced(root, &[(first, b"changed"), (invalid, b"bad")]);
        assert!(result.is_err());
        assert_eq!(fs::read(root.join(first)).unwrap(), b"original");
    }
}

#[test]
fn reversed_and_repeated_path_sets_do_not_deadlock() {
    let dir = temp();
    let (sender, receiver) = mpsc::channel();
    let barrier = Arc::new(Barrier::new(2));
    let mut workers = Vec::new();
    for reverse in [true, false] {
        let root = dir.path().to_owned();
        let sender = sender.clone();
        let barrier = barrier.clone();
        workers.push(thread::spawn(move || {
            let names: Vec<_> = (0..130)
                .map(|number| root.join(number.to_string()))
                .collect();
            let mut paths: Vec<_> = names.iter().map(|name| name.as_path()).collect();
            paths.push(paths[0]);
            if reverse {
                paths.reverse();
            }
            barrier.wait();
            for _ in 0..20 {
                let _locks = acquire_path_locks(&paths);
                thread::yield_now();
            }
            sender.send(()).unwrap();
        }));
    }
    for _ in 0..2 {
        receiver.recv_timeout(Duration::from_secs(10)).unwrap();
    }
    for worker in workers {
        worker.join().unwrap();
    }
}

#[test]
fn concurrent_writers_never_publish_mixed_output() {
    let dir = temp();
    thread::scope(|scope| {
        for byte in 1..=4 {
            let root = dir.path();
            scope.spawn(move || write_bytes(root, Path::new("item"), &vec![byte; 8192]).unwrap());
        }
    });
    let result = fs::read(dir.path().join("item")).unwrap();
    assert_eq!(result.len(), 8192);
    assert!(result.iter().all(|&byte| byte == result[0]));
}

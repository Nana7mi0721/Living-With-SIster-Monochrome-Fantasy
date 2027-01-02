use super::temp;
use lwsmf_vfs::{atomic_io, regular_io::*};
use std::fs;
use std::path::Path;

#[test]
fn root_accepts_relative_and_contained_absolute_paths_only() {
    let dir = temp();
    let root = dir.path().join("root");
    fs::create_dir_all(root.join("data")).unwrap();
    fs::write(root.join("data/a"), b"read").unwrap();
    fs::write(dir.path().join("other"), b"other").unwrap();
    assert_eq!(
        read_all_bytes_bounded(&root, Path::new("data/a"), 4).unwrap(),
        b"read"
    );
    assert!(open_read(&root, &root.join("data/a")).is_ok());
    assert!(read_all_bytes_bounded(&root, Path::new("data/a"), 3).is_err());
    for path in [
        root.clone(),
        root.join("data"),
        dir.path().join("other"),
        root.join("../other"),
        "../other".into(),
        "data/../data/a".into(),
    ] {
        assert!(open_read(&root, &path).is_err());
    }
}

#[cfg(unix)]
fn directory_link(target: &Path, link: &Path) {
    std::os::unix::fs::symlink(target, link).unwrap();
}

#[cfg(windows)]
fn directory_link(target: &Path, link: &Path) {
    if std::os::windows::fs::symlink_dir(target, link).is_err() {
        let result = std::process::Command::new("cmd")
            .args(["/d", "/c", "mklink", "/J"])
            .arg(link)
            .arg(target)
            .output()
            .unwrap();
        assert!(result.status.success());
    }
}

#[test]
fn linked_ancestors_above_the_capability_are_not_walked() {
    let dir = temp();
    let physical = dir.path().join("physical");
    fs::create_dir_all(physical.join("root")).unwrap();
    fs::write(physical.join("root/item"), b"ok").unwrap();
    let alias = dir.path().join("alias");
    directory_link(&physical, &alias);
    let root = alias.join("root");
    assert_eq!(
        read_all_bytes_bounded(&root, &root.join("item"), 2).unwrap(),
        b"ok"
    );
}

#[test]
fn internal_directory_links_are_rejected_even_if_the_target_is_contained() {
    let dir = temp();
    let root = dir.path().join("root");
    fs::create_dir_all(root.join("data")).unwrap();
    for (name, target) in [
        ("outside", dir.path().to_owned()),
        ("inside", root.join("data")),
    ] {
        fs::write(target.join("item"), b"old").unwrap();
        directory_link(&target, &root.join(name));
        let rel = Path::new(name).join("item");
        assert!(open_read(&root, &rel).is_err());
        assert!(atomic_io::write_bytes(&root, &rel, b"new").is_err());
        assert_eq!(fs::read(target.join("item")).unwrap(), b"old");
    }
}

#[cfg(unix)]
#[test]
fn searchable_parent_does_not_need_directory_read_access() {
    use std::os::unix::fs::PermissionsExt;
    let dir = temp();
    let parent = dir.path().join("parent");
    let root = parent.join("root");
    fs::create_dir_all(&root).unwrap();
    fs::write(root.join("item"), b"ok").unwrap();
    fs::set_permissions(&parent, fs::Permissions::from_mode(0o711)).unwrap();
    assert!(open_read(&root, Path::new("item")).is_ok());
    fs::set_permissions(&parent, fs::Permissions::from_mode(0o100)).unwrap();
    let result = open_read(&root, Path::new("item"));
    fs::set_permissions(&parent, fs::Permissions::from_mode(0o700)).unwrap();
    assert!(result.is_ok());
}

#[cfg(unix)]
#[test]
fn linked_leaves_dangling_links_and_sockets_are_not_regular_files() {
    use std::os::unix::{fs::symlink, net::UnixListener};
    let dir = temp();
    let root = dir.path();
    fs::write(root.join("item"), b"ok").unwrap();
    symlink("item", root.join("alias")).unwrap();
    symlink("absent", root.join("dangling")).unwrap();
    let _socket = UnixListener::bind(root.join("socket")).unwrap();
    for name in ["alias", "dangling", "socket"] {
        assert!(open_read(root, Path::new(name)).is_err());
        assert!(atomic_io::write_text(root, Path::new(name), "new").is_err());
    }
}

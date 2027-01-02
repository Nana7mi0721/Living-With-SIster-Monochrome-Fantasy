use lwsmf_lan::auth::{AuthFailureTracker, Policy, MAX_TRACKED_CLIENTS};
use lwsmf_lan::protection::{
    check_origin, native_save, safe_mod_name, sanitize_filename, token_matches, valid_pin,
};
use lwsmf_lan::storage::FileInfo;
use lwsmf_lan::{template, LanError, TransferMode};
use std::net::{Ipv4Addr, SocketAddrV4};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::Arc;

const LOCAL: Ipv4Addr = Ipv4Addr::LOCALHOST;

fn make_tracker(threshold: u32, global: u32) -> (AuthFailureTracker, Arc<AtomicU64>) {
    let now = Arc::new(AtomicU64::new(0));
    let clock = now.clone();
    let policy = Policy {
        per_client_threshold: threshold,
        global_threshold: global,
        ..Default::default()
    };
    (
        AuthFailureTracker::new(policy, move || clock.load(Ordering::Relaxed)),
        now,
    )
}

#[test]
fn zero_thresholds_behave_like_one_for_lockout_and_global_throttle() {
    for (per_client, global, retry_ms, lock_ms) in [
        (0, 30, 60_000, 60_000),
        (10, 0, 2_000, 0),
        (0, 0, 60_000, 60_000),
    ] {
        let (mut tracker, _) = make_tracker(per_client, global);
        let (mut reference, _) = make_tracker(per_client.max(1), global.max(1));
        let failure = tracker.register_failure(LOCAL);
        assert_eq!(failure, reference.register_failure(LOCAL));
        assert_eq!(failure.retry_after_ms, retry_ms);
        assert_eq!(tracker.remaining_lockout_ms(LOCAL), lock_ms);
    }
}

#[test]
fn lockout_expires_at_deadline_and_tier_survives_until_success() {
    let (mut tracker, clock) = make_tracker(2, 30);
    for factor in [1, 2, 4, 8, 8] {
        assert_eq!(tracker.register_failure(LOCAL).retry_after_ms, 0);
        let duration = factor * 60_000;
        assert_eq!(tracker.register_failure(LOCAL).retry_after_ms, duration);
        clock.fetch_add(duration - 1, Ordering::Relaxed);
        assert_eq!(tracker.register_failure(LOCAL).retry_after_ms, 1);
        clock.fetch_add(1, Ordering::Relaxed);
        assert_eq!(tracker.remaining_lockout_ms(LOCAL), 0);
    }
    tracker.reset(LOCAL);
    assert_eq!(tracker.register_failure(LOCAL).consecutive, 1);
    assert_eq!(tracker.register_failure(LOCAL).retry_after_ms, 60_000);
}

#[test]
fn global_throttle_is_sliding_and_does_not_lock_other_clients() {
    let (mut tracker, clock) = make_tracker(10, 2);
    tracker.register_failure(LOCAL);
    clock.store(100, Ordering::Relaxed);
    let remote = Ipv4Addr::new(10, 0, 0, 2);
    assert_eq!(tracker.register_failure(remote).retry_after_ms, 2000);
    assert_eq!(tracker.remaining_lockout_ms(remote), 0);
    tracker.reset(remote);
    clock.store(60_000, Ordering::Relaxed);
    assert_eq!(tracker.register_failure(LOCAL).global, 2);
    clock.store(120_000, Ordering::Relaxed);
    assert_eq!(tracker.register_failure(remote).retry_after_ms, 0);
}

#[test]
fn table_pressure_evicts_oldest_unlocked_but_preserves_active_locks() {
    let (mut tracker, _) = make_tracker(2, 5000);
    let ip = |index: usize| Ipv4Addr::from(0x0a000001 + index as u32);
    for index in 0..MAX_TRACKED_CLIENTS {
        tracker.register_failure(ip(index));
    }
    tracker.register_failure(ip(0));
    tracker.register_failure(LOCAL);
    assert_eq!(tracker.register_failure(ip(1)).consecutive, 1);
    assert_eq!(tracker.tracked_clients(), MAX_TRACKED_CLIENTS);
    assert_eq!(tracker.remaining_lockout_ms(ip(0)), 60_000);
    let (mut tracker, clock) = make_tracker(1, 5000);
    for index in 0..MAX_TRACKED_CLIENTS {
        tracker.register_failure(ip(index));
    }
    assert_eq!(tracker.register_failure(LOCAL).retry_after_ms, 5000);
    assert_eq!(tracker.remaining_lockout_ms(ip(0)), 60_000);
    clock.store(60_000, Ordering::Relaxed);
    assert_eq!(tracker.register_failure(LOCAL).retry_after_ms, 60_000);
    assert_eq!(tracker.tracked_clients(), 1);
    tracker.clear();
    assert_eq!(tracker.tracked_clients(), 0);
}

#[test]
fn fixed_digest_comparison_rejects_empty_prefix_and_suffix_mismatches() {
    assert!(token_matches("sample-token", "sample-token"));
    assert!(!token_matches("", ""));
    for other in [
        "",
        "sample",
        "sample-token!",
        "Sample-token",
        "sample-tokeN",
    ] {
        assert!(!token_matches("sample-token", other));
    }
    assert!(valid_pin("000001"));
    assert!(!valid_pin("１２３４５６"));
    assert!(!valid_pin("00000\n"));
}

#[test]
fn browser_authority_must_match_local_socket() {
    let addr = SocketAddrV4::new(LOCAL, 8000);
    let host = addr.to_string();
    assert!(check_origin(
        addr,
        &host,
        Some("http://127.0.0.1:8000"),
        Some("same-origin")
    )
    .is_ok());
    assert!(check_origin(addr, &host, None, None).is_ok());
    for origin in [
        "null",
        "https://127.0.0.1:8000",
        "http://127.0.0.1:8001",
        "http://other.invalid",
    ] {
        assert_eq!(
            check_origin(addr, &host, Some(origin), None),
            Err(LanError::Forbidden)
        );
    }
    assert!(check_origin(addr, "other.invalid", None, None).is_err());
    assert!(check_origin(addr, &host, None, Some("cross-site")).is_err());
}

#[test]
fn filenames_are_bounded_leaf_names_and_never_diagnostics() {
    for raw in [
        "../bad.zip",
        "a\\b",
        "..",
        "nul.zip",
        "con",
        "name.",
        "a:b",
        "a\0",
        "evil\r\n",
    ] {
        assert!(sanitize_filename(raw).is_err());
    }
    let cut = sanitize_filename(&format!("{}.zip", "名".repeat(100))).unwrap();
    assert!(cut.len() <= 200 && cut.ends_with(".zip"));
    assert!(safe_mod_name("蓝.zip"));
    assert!(!safe_mod_name(".hidden.zip"));
    for name in [
        "save_01.json",
        "Save99.JPEG",
        "system2.json",
        "quicksave.json",
    ] {
        assert!(native_save(name));
    }
    for name in [
        "save_00.json",
        "save000.jpg",
        "system.json.bak",
        "bg_resume.json",
    ] {
        assert!(!native_save(name));
    }
    let info = FileInfo {
        name: "private/sample-token",
        content_type: "sample-cookie",
    };
    assert!(!format!("{info:?}").contains("sample"));
    let error = LanError::from(std::io::Error::other("private/sample-token"));
    assert!(!format!("{error:?} {error}").contains("sample"));
}

#[test]
fn template_escapes_markup_and_binds_scripts_and_styles_to_fresh_nonce() {
    let page = template::render(TransferMode::Save, "<script>\"'&").unwrap();
    assert!(page.html.contains("&lt;script&gt;&quot;&#39;&amp;"));
    assert!(!page.html.contains("<script>"));
    assert!(page.html.contains("history.replaceState"));
    assert!(!page.csp.contains("unsafe-inline"));
    let nonce = page
        .csp
        .split("'nonce-")
        .nth(1)
        .unwrap()
        .split('\'')
        .next()
        .unwrap();
    assert_eq!(page.html.matches(&format!("nonce=\"{nonce}\"")).count(), 2);
    let other = template::render(TransferMode::Mod, "").unwrap();
    assert!(!other.csp.contains(nonce));
    assert!(other.html.contains("accept=\".zip\""));
}

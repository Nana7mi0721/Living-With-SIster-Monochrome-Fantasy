use lwsmf_shell::{
    bench::{BenchScenario, ImoutoBench},
    platform_ffi::{
        lwsmf_shell_ios_main, lwsmf_shell_on_audio_focus, lwsmf_shell_on_lifecycle,
        lwsmf_shell_set_insets, lwsmf_shell_set_lan_ipv4_hint, lwsmf_shell_version,
        AppLifecycleEvent, PlatformHostHooks, SafeAreaInsets,
    },
};
use std::{ffi::c_char, net::Ipv4Addr};

#[test]
fn all_bench_scenarios_report_finite_timings_and_workload_counts() {
    use BenchScenario::{S3a, S3b, S1, S2};
    for (scenario, pages) in [(S1, 1), (S2, 1), (S3a, 2), (S3b, 4)] {
        let bench = ImoutoBench::new(scenario);
        let metrics = bench.measure(None).unwrap();
        assert_eq!(metrics.scenario, scenario);
        assert!(!metrics.gpu);
        assert_eq!(metrics.frames, bench.frames);
        assert!(metrics.draw_batches > 0);
        assert_eq!(metrics.atlas_pages, pages);
        assert!(metrics.p95_ms <= metrics.p99_ms);
        let report = serde_json::to_value(metrics).unwrap();
        for field in ["avg_ms", "p95_ms", "p99_ms", "one_percent_low_fps", "score"] {
            let number = report[field].as_f64().unwrap();
            assert!(number.is_finite() && number > 0., "{scenario:?}: {field}");
        }
    }
}

#[test]
fn native_entry_points_match_the_version_and_ios_host_signatures() {
    let version: extern "C" fn() -> *const c_char = lwsmf_shell_version;
    assert!(!version().is_null());
    assert_eq!(version(), version());
    let _: extern "C" fn(i32, *const *const c_char) -> i32 = lwsmf_shell_ios_main;
    #[cfg(not(target_os = "ios"))]
    assert_eq!(lwsmf_shell_ios_main(0, std::ptr::null()), -1);
}

#[test]
fn host_callbacks_validate_wifi_hints_and_deliver_lifecycle_events_in_order() {
    use AppLifecycleEvent::{
        AudioFocusChanged, BackPressed, InsetsChanged, MemoryWarning, Resumed, Suspended,
    };
    let hooks = PlatformHostHooks::global();
    let previous = std::mem::take(&mut *hooks.lock().unwrap());
    let private = Ipv4Addr::new(192, 168, 4, 9);
    assert!(lwsmf_shell_set_lan_ipv4_hint(u32::from(private)));
    assert!(!lwsmf_shell_set_lan_ipv4_hint(u32::from(Ipv4Addr::new(
        8, 8, 8, 8
    ))));
    assert!(!lwsmf_shell_set_lan_ipv4_hint(u32::from(
        Ipv4Addr::LOCALHOST
    )));
    assert_eq!(hooks.lock().unwrap().lan_ipv4_hint, Some(private));
    assert!(lwsmf_shell_set_lan_ipv4_hint(0));
    let insets = SafeAreaInsets {
        left: 3,
        top: 24,
        right: 7,
        bottom: 12,
    };
    lwsmf_shell_set_insets(3, 24, 7, 12);
    lwsmf_shell_on_audio_focus(false);
    for tag in [0, 2, u32::MAX, 1, 3] {
        lwsmf_shell_on_lifecycle(tag);
    }
    lwsmf_shell_on_audio_focus(true);
    let mut received = std::mem::replace(&mut *hooks.lock().unwrap(), previous);
    assert_eq!(received.lan_ipv4_hint, None);
    assert_eq!(received.insets, insets);
    assert_eq!(
        received.drain().collect::<Vec<_>>(),
        [
            InsetsChanged(insets),
            AudioFocusChanged(false),
            Suspended,
            MemoryWarning,
            Resumed,
            BackPressed,
            AudioFocusChanged(true)
        ]
    );
    assert_eq!(received.drain().count(), 0);
}

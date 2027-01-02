use lwsmf_shell::{
    input::{InputAction, InputState},
    scene_bridge::Viewport,
};
use std::time::{Duration, Instant};

#[test]
fn long_press_starts_at_380_ms_and_release_never_clicks() {
    let mut input = InputState::default();
    let start = Instant::now();
    input.touch_start(1, [100., 200.], start);
    input.tick(start + Duration::from_millis(379));
    assert!(!input.fast_forward);
    let threshold = start + Duration::from_millis(380);
    input.tick(threshold);
    assert!(input.fast_forward);
    assert_eq!(
        input.touch_end(1, [100., 200.], Viewport::new(1024, 576), threshold),
        None
    );
    assert!(!input.fast_forward);
}

#[test]
fn orphan_timeout_is_fifteen_seconds_since_last_contact() {
    let mut input = InputState::default();
    let start = Instant::now();
    input.touch_start(1, [100., 200.], start);
    let last = start + Duration::from_secs(2);
    input.touch_move(1, [101., 200.], 1024., last);
    input.tick(last + Duration::from_millis(14999));
    assert_eq!(input.contacts(), 1);
    assert!(input.fast_forward);
    input.tick(last + Duration::from_secs(15));
    assert_eq!(input.contacts(), 0);
    assert!(!input.fast_forward);
}

#[test]
fn inward_swipes_fire_once_from_either_edge() {
    let now = Instant::now();
    let mut input = InputState::default();
    for (origin, end) in [(4., 100.), (1020., 920.)] {
        input.touch_start(1, [origin, 90.], now);
        assert_eq!(
            input.touch_move(1, [end, 90.], 1024., now),
            Some(InputAction::Drawer)
        );
        assert_eq!(input.touch_move(1, [end, 91.], 1024., now), None);
        assert_eq!(
            input.touch_end(1, [end, 91.], Viewport::new(1024, 576), now),
            None
        );
    }
}

#[test]
fn only_single_taps_inside_the_virtual_viewport_click() {
    let now = Instant::now();
    let view = Viewport::new(800, 650);
    let mut input = InputState::default();
    let center = [400., 325.];
    input.touch_start(1, center, now);
    input.touch_start(2, center, now);
    assert_eq!(input.touch_end(2, center, view, now), None);
    assert_eq!(input.touch_end(1, center, view, now), None);
    input.touch_start(3, [400., 10.], now);
    assert_eq!(input.touch_end(3, [400., 10.], view, now), None);
    input.touch_start(4, center, now);
    assert_eq!(
        input.touch_end(4, center, view, now),
        Some(InputAction::Click([512., 288.]))
    );
}

#[test]
fn analog_motion_uses_elapsed_time_and_releases_at_150_ms_without_drift() {
    let start = Instant::now();
    let move_cursor = |intervals: u64| {
        let mut state = InputState::default();
        for index in 0..=intervals {
            state.analog(
                [1., 0.],
                0.2,
                start + Duration::from_millis(100 * index / intervals),
            );
        }
        state
    };
    let mut input = move_cursor(1);
    assert_eq!(input.cursor, move_cursor(10).cursor);
    assert_eq!(input.cursor, [572., 288.]);
    input.analog([0.1, 0.], 0.2, start + Duration::from_millis(249));
    assert!(input.gamepad_active);
    input.tick(start + Duration::from_millis(250));
    assert!(!input.gamepad_active);
    assert_eq!(input.cursor, [572., 288.]);
}

#[test]
fn back_prioritizes_top_overlay_then_dialogue_then_drawer() {
    assert_eq!(InputState::back(true, true), InputAction::CloseOverlay);
    assert_eq!(InputState::back(true, false), InputAction::CloseOverlay);
    assert_eq!(InputState::back(false, true), InputAction::CancelDialogue);
    assert_eq!(InputState::back(false, false), InputAction::Drawer);
}

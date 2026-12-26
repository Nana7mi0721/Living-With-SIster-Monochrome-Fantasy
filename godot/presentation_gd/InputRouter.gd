class_name InputRouter
extends Node
## Unified input for the GDScript presentation layer.
##
## Classifies mouse, wheel, and keyboard events in one place: right click is cancel, the
## wheel pages lists, and only a real InputEventMouseMotion moves the hover cursor.

signal action_pressed
signal cancel_pressed
signal move_pressed(dx: int, dy: int)
signal wheel_pressed(direction: int)   # -1 up, +1 down
signal hover_changed(position: Vector2)
signal key_event(keycode: int, pressed: bool)
signal touch_sidebar_swipe(open: bool)
signal touch_mode_changed(active: bool)
signal touch_ui_hide_toggled
signal joy_backlog_toggled
signal joy_cg_hide_toggled
signal joy_drawer_toggled
signal joy_audio_settings_toggled
signal joy_mute_toggled
signal joy_connection_notice(connected: bool, device_name: String)
signal joy_activity(device: int)
signal virtual_cursor_updated(pos: Vector2, visible: bool, alpha: float, pressed: bool)
signal virtual_cursor_emulated_event(event: InputEvent)

const LOGICAL_RECT := Rect2(Vector2.ZERO, Vector2(1024.0, 576.0))
const TOUCH_TAP_MAX_DIST := 24.0
const TOUCH_DOUBLE_TAP_MAX_MS := 320
const TOUCH_DOUBLE_TAP_MAX_DIST := 48.0
const TOUCH_TWO_FINGER_MAX_DIST := 36.0
const TOUCH_TWO_FINGER_SWIPE_MIN_DY := 56.0
const TOUCH_PINCH_MIN_START_DIST := 120.0
const TOUCH_PINCH_IN_MAX_RATIO := 0.65
const TOUCH_PINCH_MAX_MS := 600
const TOUCH_SWIPE_MIN_DX := 56.0
const TOUCH_WHEEL_STEP_PX := 48.0
const TOUCH_PULSE_TTL_FRAMES := 4
const WHEEL_PULSE_TTL_FRAMES := 12
const CONFIRM_HOLD_DELAY_FRAMES := 21
const CONFIRM_HOLD_REPEAT_FRAMES := 3
const CONFIRM_HOLD_GAP_GRACE_FRAMES := 15
const CONFIRM_HOLD_PULSE_TTL_FRAMES := 2
const TOUCH_POINTER_HOLD_DELAY_FRAMES := 12
const TOUCH_HOLD_CANCEL_DIST := 32.0
const TOUCH_ORPHAN_TIMEOUT_MS := 15000
const JOY_AXIS_DEADZONE := 0.45
const JOY_TAKEOVER_THRESHOLD := 0.35
const JOY_STICK_ENTER := 0.50
const JOY_STICK_EXIT := 0.30
const JOY_STICK_MAP_ENTER := 0.30
const JOY_STICK_MAP_EXIT := 0.20
const JOY_STICK_DOMINANCE_RATIO := 1.25
const JOY_REPEAT_INITIAL_DELAY_SEC := 0.40
const JOY_REPEAT_INTERVAL_SEC := 0.10
const JOY_REPEAT_FAST_AFTER_SEC := 1.50
const JOY_REPEAT_FAST_INTERVAL_SEC := 0.055
const JOY_TRIGGER_ON := 0.50
const JOY_TRIGGER_OFF := 0.25
const JOY_TRIGGER_ANDROID_PEAK := 0.90
const JOY_TRIGGER_ANDROID_STUCK_MIN := 0.45
const JOY_TRIGGER_ANDROID_STUCK_MAX := 0.55
const JOY_TRIGGER_ANDROID_STUCK_MS := 150
const JOY_TRIGGER_ANDROID_ON := 0.78
const JOY_TRIGGER_ANDROID_OFF := 0.62
const JOY_TRIGGER_ANDROID_RECOVER := 0.15
const JOY_CURSOR_INNER_DEADZONE := 0.18
const JOY_CURSOR_OUTER_DEADZONE := 0.95
const JOY_CURSOR_MIN_SPEED := 85.0
const JOY_CURSOR_MAX_SPEED := 620.0
const JOY_CURSOR_IDLE_HIDE_SEC := 2.5
const JOY_CURSOR_FADE_OUT_SEC := 0.25
const JOY_CURSOR_MOUSE_TAKEOVER_PX := 6.0
const JOY_CURSOR_SENS_MIN := 0.5
const JOY_CURSOR_SENS_MAX := 2.0
const JOY_CANCEL_BACK_DEDUP_MS := 100


class TouchPoint extends RefCounted:
	var start: Vector2
	var pos: Vector2
	var prev_pos: Vector2
	var max_dist: float
	var started_ms: int
	var updated_ms: int

	func _init(p_pos: Vector2, p_now_ms: int) -> void:
		start = p_pos
		pos = p_pos
		prev_pos = p_pos
		max_dist = 0.0
		started_ms = p_now_ms
		updated_ms = p_now_ms

	func update(p_pos: Vector2, p_now_ms: int) -> float:
		prev_pos = pos
		pos = p_pos
		updated_ms = p_now_ms
		var dist := start.distance_to(p_pos)
		if dist > max_dist:
			max_dist = dist
		return max_dist


class TouchSession extends RefCounted:
	enum Phase {
		IDLE,
		TRACKING,
		DRAGGING,
		POINTER_HOLD,
		CONFIRM_HOLD,
		HOVER_DRAG,
		CONSUMED,
	}

	var phase: Phase = Phase.IDLE
	var points: Dictionary = {}
	var max_fingers := 0
	var peak_dist := 0.0
	var scroll_accum := 0.0
	var pointer_hold_frames := 0
	var two_finger_start_dist := 0.0
	var two_finger_start_ms := -1

	func reset() -> void:
		phase = Phase.IDLE
		points.clear()
		max_fingers = 0
		peak_dist = 0.0
		scroll_accum = 0.0
		pointer_hold_frames = 0
		two_finger_start_dist = 0.0
		two_finger_start_ms = -1

	func is_hold_phase() -> bool:
		return phase == Phase.POINTER_HOLD or phase == Phase.CONFIRM_HOLD

	func is_pointer_held() -> bool:
		return phase == Phase.POINTER_HOLD

	func is_confirm_held() -> bool:
		return phase == Phase.CONFIRM_HOLD

	func has_active_points() -> bool:
		return not points.is_empty()

	## Register a finger press with same-index re-entry self-heal and non-hold orphan eviction.
	## Active POINTER_HOLD and CONFIRM_HOLD phases never evict stationary points on timeout.
	func press_point(index: int, pos: Vector2, now_ms: int, orphan_timeout_ms: int) -> bool:
		if points.has(index):
			points.erase(index)
			if points.is_empty():
				reset()
		if not points.is_empty() and not is_hold_phase():
			var stale_indices: Array = []
			for existing_idx in points.keys():
				var pt: TouchPoint = points[existing_idx]
				if now_ms - pt.updated_ms > orphan_timeout_ms:
					stale_indices.append(existing_idx)
			for stale_idx in stale_indices:
				points.erase(stale_idx)
			if points.is_empty():
				reset()
		var first_finger := points.is_empty()
		points[index] = TouchPoint.new(pos, now_ms)
		if first_finger:
			phase = Phase.TRACKING
			max_fingers = 1
			peak_dist = 0.0
			scroll_accum = 0.0
			pointer_hold_frames = 0
			two_finger_start_dist = 0.0
			two_finger_start_ms = -1
		else:
			max_fingers = maxi(max_fingers, points.size())
			if points.size() == 2:
				var entries: Array = points.values()
				two_finger_start_dist = (entries[0] as TouchPoint).pos.distance_to((entries[1] as TouchPoint).pos)
				two_finger_start_ms = now_ms
			else:
				two_finger_start_dist = 0.0
				two_finger_start_ms = -1
			if is_hold_phase() or phase == Phase.HOVER_DRAG:
				phase = Phase.CONSUMED
				pointer_hold_frames = 0
		return first_finger

	func update_point(index: int, pos: Vector2, now_ms: int) -> TouchPoint:
		if not points.has(index):
			return null
		var pt: TouchPoint = points[index]
		var max_d := pt.update(pos, now_ms)
		if max_d > peak_dist:
			peak_dist = max_d
		return pt

	func release_point(index: int, pos: Vector2, now_ms: int) -> bool:
		if not points.has(index):
			return false
		var pt: TouchPoint = points[index]
		var max_d := pt.update(pos, now_ms)
		if max_d > peak_dist:
			peak_dist = max_d
		points.erase(index)
		return true

	func is_hold_steady(sidebar_open: bool, tap_max_dist: float, hold_cancel_dist: float) -> bool:
		if sidebar_open or points.size() != 1 or max_fingers != 1:
			return false
		if is_hold_phase():
			return peak_dist < hold_cancel_dist
		return phase == Phase.TRACKING and peak_dist < tap_max_dist

	func cancel_pointer_hold() -> void:
		pointer_hold_frames = 0
		if phase == Phase.POINTER_HOLD:
			phase = Phase.CONSUMED if not points.is_empty() else Phase.IDLE

	func cancel_confirm_hold() -> void:
		if phase == Phase.CONFIRM_HOLD:
			phase = Phase.CONSUMED if not points.is_empty() else Phase.IDLE

	func cancel_active_hold() -> void:
		pointer_hold_frames = 0
		if is_hold_phase():
			phase = Phase.CONSUMED if not points.is_empty() else Phase.IDLE

# Host mask bits, mirrored from core_cs/KeyCodes.cs so the VM can read them directly.
const MASK_OK := 1
const MASK_CANCEL := 2
const MASK_SUB := 4
const MASK_UP := 16
const MASK_DOWN := 32
const MASK_LEFT := 64
const MASK_RIGHT := 128

const ACTION_KEYS: Array[int] = [KEY_Z, KEY_ENTER, KEY_KP_ENTER, KEY_SPACE]
const CANCEL_KEYS: Array[int] = [KEY_X, KEY_ESCAPE, KEY_BACKSPACE]
const SUB_KEYS: Array[int] = [KEY_C, KEY_SHIFT]
const UP_KEYS: Array[int] = [KEY_UP, KEY_W]
const DOWN_KEYS: Array[int] = [KEY_DOWN, KEY_S]
const LEFT_KEYS: Array[int] = [KEY_LEFT, KEY_A]
const RIGHT_KEYS: Array[int] = [KEY_RIGHT, KEY_D]

## Last hover position in 1024x576 logical coordinates.
var hover_position := Vector2.ZERO
## False until the first real mouse event, so pictures never hover at (0,0) before input.
var mouse_seen := false
## Mouse buttons held right now; opcode 124 fields 7/8/9 and EngineState(7/8/9) read them.
var pointer_pressed := false
var right_pressed := false
var middle_pressed := false
## How many mouse-motion events actually moved the hover cursor.
var hover_updates := 0
## "none" before any input, then "keyboard", "mouse", "touch", or "joypad".
var last_input_source := "none"
## Tests and scripted playthroughs set this to bypass the real Input singleton.
var scripted_key_mask := -1
## Touch gesture state and host hints.
var input_blocked := false:
	set(value):
		if input_blocked == value:
			return
		input_blocked = value
		if value:
			_on_input_blocked_enabled()
		else:
			_reconcile_pointer_buttons()
var touch_mode := false
var touch_scroll_enabled := false
var sidebar_open_hint := false
var modal_open_hint := false:
	set(value):
		modal_open_hint = value
		if not value:
			_joy_modal_mouse_entered_notified = false
var joy_map_move_hint := false
var gamepad_swap_confirm_cancel := false:
	set(value):
		if gamepad_swap_confirm_cancel == value:
			return
		gamepad_swap_confirm_cancel = value
		_realign_joy_confirm_after_swap()
var virtual_cursor_sensitivity := 1.0:
	set(value):
		virtual_cursor_sensitivity = clampf(value, JOY_CURSOR_SENS_MIN, JOY_CURSOR_SENS_MAX)
var active_joypad_id: int = -1
var logical_joy_dir := Vector2i.ZERO
var virtual_cursor_visible := false
var virtual_cursor_alpha := 0.0
var virtual_cursor_position := Vector2(512.0, 288.0)
var virtual_cursor_emulated_dispatches := 0
var android_platform_override := -1
var mobile_double_tap_cancel_enabled := _default_mobile_double_tap_enabled()
var blank_space_predicate: Callable = Callable()
var empirical_blank_verifier: Callable = Callable()
var touch_action_tap_recorder: Callable = Callable()
var touch_tap_hover_only_predicate: Callable = Callable()
var ui_touch_consumer: Callable = Callable()
var clock_msec_override := -1
## One-frame press latches plus consumable multi-frame touch/cancel pulses.
var _wheel_bits := 0
var _wheel_dir := 0
var _click_latch := false
var _right_click_latch := false
var _middle_click_latch := false
var _touch_ok_ttl := 0
var _touch_cancel_ttl := 0
var _wheel_pulse_dir := 0
var _wheel_pulse_ttl := 0
## A newly entered event must not consume the click/key that opened it.
var _action_entry_suppressed := false
var _touch_session := TouchSession.new()
var _touch_down_hover_only := false
var _last_blank_tap_ms := -1
var _last_blank_tap_pos := Vector2.ZERO
var _last_blank_tap_empirical := false
## Dedicated hold-to-advance state for dialogue and playback fast-forward.
var _hold_action_keys: Dictionary = {}
var _hold_mouse_left := false
var _hold_joy_ok := false
var _joy_ok_btn_held := false
var _joy_rt_fast_forward_held := false
var _joy_cursor_pointer_click := false
var _joy_virtual_left_held := false
var _joy_virtual_left_rt := false
var _joy_virtual_left_r3 := false
var _joy_virtual_right_held := false
var _joy_emulated_left_rt := false
var _joy_emulated_left_r3 := false
var _joy_emulated_right_lt := false
var _joy_held_buttons: Dictionary = {}
var _joy_dpad_held: Dictionary = {}
var _joy_shoulder_held: Dictionary = {}
var _joy_release_scratch: Array = []
var _joy_connected_ids: Dictionary = {}
var _joy_known_names: Dictionary = {}
var _joy_axis_x := 0.0
var _joy_axis_y := 0.0
var _joy_stick_dir := Vector2i.ZERO
var _joy_dir_hold_sec := 0.0
var _joy_dir_repeat_accum := 0.0
var _joy_dir_repeating := false
var _joy_shoulder_dir := 0
var _joy_shoulder_hold_sec := 0.0
var _joy_shoulder_repeat_accum := 0.0
var _joy_shoulder_repeating := false
var _joy_triggers: Array[Dictionary] = [
	{"pressed": false, "raw": 0.0, "saw_full_press": false, "stuck_since_ms": -1, "stuck_elapsed_sec": 0.0, "elevated": false},
	{"pressed": false, "raw": 0.0, "saw_full_press": false, "stuck_since_ms": -1, "stuck_elapsed_sec": 0.0, "elevated": false},
]
var _joy_right_axis := Vector2.ZERO
var _joy_cursor_velocity := Vector2.ZERO
var _joy_cursor_idle_sec := 0.0
var _joy_cursor_fading_out := false
var _joy_cursor_fade_elapsed := 0.0
var _joy_modal_mouse_entered_notified := false
var _mouse_takeover_accum_px := 0.0
var _last_real_mouse_pos := Vector2(-1.0, -1.0)
var _last_joy_cancel_ms := -1
var _confirm_hold_frames := 0
var _confirm_hold_cooldown := 0
var _confirm_hold_gap_frames := 0
var _confirm_hold_engaged := false
var _confirm_hold_blocked := false
var _last_pointer_reconcile_frame := -1
var _last_joy_reconcile_frame := -1
var _joy_connected_frame := -1
var _joy_connected_snapshot: Array[int] = []


func _ready() -> void:
	_sync_initial_connected_joypads()
	if not Input.joy_connection_changed.is_connected(_on_joy_connection_changed):
		Input.joy_connection_changed.connect(_on_joy_connection_changed)


func _exit_tree() -> void:
	if Input.joy_connection_changed.is_connected(_on_joy_connection_changed):
		Input.joy_connection_changed.disconnect(_on_joy_connection_changed)


func _notification(what: int) -> void:
	if what == NOTIFICATION_APPLICATION_PAUSED \
			or what == NOTIFICATION_APPLICATION_FOCUS_OUT \
			or what == NOTIFICATION_WM_WINDOW_FOCUS_OUT:
		clear_touch_state()
		clear_joypad_state()
		clear_confirm_hold()
		pointer_pressed = false
		right_pressed = false
		middle_pressed = false
		_click_latch = false
		_right_click_latch = false
		_middle_click_latch = false
		_wheel_bits = 0
		_wheel_dir = 0
		_wheel_pulse_dir = 0
		_wheel_pulse_ttl = 0
		_touch_ok_ttl = 0
		_touch_cancel_ttl = 0
		_joy_cursor_pointer_click = false
		clear_suppression()


func _unhandled_input(event: InputEvent) -> void:
	if handle_event(event) and is_inside_tree():
		var vp := get_viewport()
		if vp != null:
			vp.set_input_as_handled()


func is_pointer_input() -> bool:
	return last_input_source == "mouse" or last_input_source == "touch" \
		or (last_input_source == "joypad" and _joy_cursor_pointer_click)


func joy_confirm_button() -> int:
	return JOY_BUTTON_B if gamepad_swap_confirm_cancel else JOY_BUTTON_A


func joy_cancel_button() -> int:
	return JOY_BUTTON_A if gamepad_swap_confirm_cancel else JOY_BUTTON_B


func record_joy_cancel_timestamp() -> void:
	_last_joy_cancel_ms = _now_msec()


func should_dedup_system_go_back() -> bool:
	if _last_joy_cancel_ms < 0:
		return false
	var elapsed := _now_msec() - _last_joy_cancel_ms
	return elapsed >= 0 and elapsed < JOY_CANCEL_BACK_DEDUP_MS


func set_touch_mode_from_host(active: bool) -> void:
	_set_touch_mode(active)


func _is_android_platform() -> bool:
	if android_platform_override >= 0:
		return android_platform_override == 1
	return OS.has_feature("android")


func _is_headless_runtime() -> bool:
	return DisplayServer.get_name() == "headless" or OS.has_feature("headless")


func _sync_initial_connected_joypads() -> void:
	if _is_headless_runtime():
		return
	for dev_id in Input.get_connected_joypads():
		_joy_connected_ids[dev_id] = true
		var dev_name := Input.get_joy_name(dev_id).strip_edges()
		if not dev_name.is_empty():
			_joy_known_names[dev_id] = dev_name


func _on_joy_connection_changed(device: int, connected: bool) -> void:
	handle_joy_connection_changed(device, connected)


func handle_joy_connection_changed(device: int, connected: bool, device_name_override: String = "") -> void:
	if device < 0:
		return
	_joy_connected_frame = -1
	var dev_name := device_name_override.strip_edges()
	if dev_name.is_empty():
		dev_name = Input.get_joy_name(device).strip_edges()
	if dev_name.is_empty() and _joy_known_names.has(device):
		dev_name = str(_joy_known_names[device])
	if dev_name.is_empty():
		dev_name = "手柄 #%d" % (device + 1)
	if connected:
		var already := _joy_connected_ids.has(device)
		_joy_connected_ids[device] = true
		_joy_known_names[device] = dev_name
		if not already:
			joy_connection_notice.emit(true, dev_name)
		return
	var was_known := _joy_connected_ids.has(device) or device == active_joypad_id
	_joy_connected_ids.erase(device)
	if not _is_headless_runtime():
		Input.stop_joy_vibration(device)
	if device == active_joypad_id:
		clear_joypad_state()
		active_joypad_id = -1
	elif active_joypad_id == -1 and (has_joypad_button_held() or logical_joy_dir != Vector2i.ZERO or _joy_cursor_velocity != Vector2.ZERO or virtual_cursor_visible):
		clear_joypad_state()
	if was_known:
		joy_connection_notice.emit(false, dev_name)


func joy_connected_count() -> int:
	return _joy_connected_ids.size()


func is_joy_device_connected(device: int) -> bool:
	return _joy_connected_ids.has(device)


func is_joy_trigger_pressed(is_right: bool) -> bool:
	return bool(_joy_triggers[1 if is_right else 0]["pressed"])


func is_joy_trigger_elevated(is_right: bool) -> bool:
	return bool(_joy_triggers[1 if is_right else 0]["elevated"])


func virtual_cursor_velocity() -> Vector2:
	return _joy_cursor_velocity


func has_active_joypad_motion_or_repeat() -> bool:
	return logical_joy_dir != Vector2i.ZERO \
		or _joy_shoulder_dir != 0 \
		or _joy_cursor_velocity != Vector2.ZERO \
		or virtual_cursor_visible \
		or _joy_triggers[0]["stuck_since_ms"] >= 0 \
		or _joy_triggers[1]["stuck_since_ms"] >= 0


static func compute_virtual_cursor_velocity(stick: Vector2, sensitivity: float = 1.0) -> Vector2:
	var mag := stick.length()
	if mag <= JOY_CURSOR_INNER_DEADZONE:
		return Vector2.ZERO
	var r := clampf((mag - JOY_CURSOR_INNER_DEADZONE) / (JOY_CURSOR_OUTER_DEADZONE - JOY_CURSOR_INNER_DEADZONE), 0.0, 1.0)
	var sens := clampf(sensitivity, JOY_CURSOR_SENS_MIN, JOY_CURSOR_SENS_MAX)
	var speed := (JOY_CURSOR_MIN_SPEED + (JOY_CURSOR_MAX_SPEED - JOY_CURSOR_MIN_SPEED) * (r * r)) * sens
	return (stick / mag) * speed


func trigger_action_pulse(source: String = "touch") -> void:
	last_input_source = source
	_click_latch = true
	if source == "touch":
		_touch_ok_ttl = TOUCH_PULSE_TTL_FRAMES
	action_pressed.emit()


## Emit an edge click pulse for non-dialogue playback fast-forward without altering hover_position.
func emit_confirm_hold_pulse() -> void:
	last_input_source = "touch"
	_click_latch = true
	_touch_ok_ttl = CONFIRM_HOLD_PULSE_TTL_FRAMES
	action_pressed.emit()


func trigger_cancel_pulse(source: String = "touch") -> void:
	_click_latch = false
	_touch_ok_ttl = 0
	pointer_pressed = false
	_touch_session.cancel_pointer_hold()
	last_input_source = source
	_right_click_latch = true
	if source == "touch":
		_touch_cancel_ttl = TOUCH_PULSE_TTL_FRAMES
	cancel_pressed.emit()


func consume_touch_ok() -> void:
	_click_latch = false
	_touch_ok_ttl = 0


func consume_touch_cancel() -> void:
	_right_click_latch = false
	_touch_cancel_ttl = 0


func trigger_wheel_pulse(page_direction: int, ttl_frames: int = WHEEL_PULSE_TTL_FRAMES) -> void:
	if page_direction == 0:
		_wheel_pulse_dir = 0
		_wheel_pulse_ttl = 0
		return
	# CE131 mask=771 maps +1 (wheel up) to previous page and -1 (wheel down) to next page.
	_wheel_pulse_dir = 1 if page_direction < 0 else -1
	_wheel_pulse_ttl = maxi(1, ttl_frames)


func consume_wheel_pulse() -> void:
	_wheel_pulse_dir = 0
	_wheel_pulse_ttl = 0


func clear_wheel_latches() -> void:
	_wheel_bits = 0
	_wheel_dir = 0


func has_active_touches() -> bool:
	return _touch_session.has_active_points()


func active_touch_count() -> int:
	return _touch_session.points.size()


func touch_phase() -> TouchSession.Phase:
	return _touch_session.phase


static func _default_mobile_double_tap_enabled() -> bool:
	return OS.has_feature("mobile") or OS.has_feature("android") or OS.has_feature("ios")


func _now_msec() -> int:
	return clock_msec_override if clock_msec_override >= 0 else Time.get_ticks_msec()


func reset_double_tap_state() -> void:
	_last_blank_tap_ms = -1
	_last_blank_tap_pos = Vector2.ZERO
	_last_blank_tap_empirical = false


func clear_touch_state() -> void:
	_touch_session.reset()
	_touch_down_hover_only = false


func _reset_joy_triggers() -> void:
	for i in range(2):
		_joy_triggers[i] = {
			"pressed": false,
			"raw": 0.0,
			"saw_full_press": false,
			"stuck_since_ms": -1,
			"stuck_elapsed_sec": 0.0,
			"elevated": false,
		}


func _sync_hold_joy_ok() -> void:
	_hold_joy_ok = _joy_ok_btn_held or _joy_rt_fast_forward_held


func hide_virtual_cursor() -> void:
	var was_visible := virtual_cursor_visible
	var released_holds := _release_virtual_cursor_holds()
	virtual_cursor_visible = false
	virtual_cursor_alpha = 0.0
	_joy_cursor_idle_sec = 0.0
	_joy_cursor_fading_out = false
	_joy_cursor_fade_elapsed = 0.0
	_mouse_takeover_accum_px = 0.0
	if was_visible or released_holds:
		virtual_cursor_updated.emit(virtual_cursor_position, false, 0.0, false)


func _release_virtual_cursor_holds() -> bool:
	var released := false
	if _joy_emulated_left_rt:
		_release_virtual_left_click("rt")
		released = true
	if _joy_emulated_left_r3:
		_release_virtual_left_click("r3")
		released = true
	if _joy_emulated_right_lt:
		_release_virtual_right_click()
		released = true
	if _joy_virtual_left_held:
		_joy_virtual_left_held = false
		_joy_virtual_left_rt = false
		_joy_virtual_left_r3 = false
		pointer_pressed = false
		_joy_cursor_pointer_click = false
		released = true
		_emit_virtual_cursor_pointer_release(MOUSE_BUTTON_LEFT)
	if _joy_virtual_right_held:
		_joy_virtual_right_held = false
		right_pressed = false
		released = true
		_emit_virtual_cursor_pointer_release(MOUSE_BUTTON_RIGHT)
	return released


func _emit_virtual_cursor_pointer_release(button_index: int) -> void:
	var mb := InputEventMouseButton.new()
	mb.button_index = button_index
	mb.pressed = false
	mb.position = virtual_cursor_position
	mb.global_position = virtual_cursor_position
	if modal_open_hint:
		_push_emulated_modal_event(mb)
		return
	mb.device = InputEvent.DEVICE_ID_EMULATION
	virtual_cursor_emulated_dispatches += 1
	virtual_cursor_emulated_event.emit(mb)


static func _clamp_virtual_cursor_pos(pos: Vector2) -> Vector2:
	return pos.clamp(Vector2.ZERO, LOGICAL_RECT.size - Vector2.ONE)


func _wake_virtual_cursor() -> void:
	if not virtual_cursor_visible:
		virtual_cursor_position = _clamp_virtual_cursor_pos(hover_position) if mouse_seen else Vector2(512.0, 288.0)
		virtual_cursor_visible = true
		_mouse_takeover_accum_px = 0.0
		_last_real_mouse_pos = Vector2(-1.0, -1.0)
	_joy_cursor_idle_sec = 0.0
	_joy_cursor_fading_out = false
	_joy_cursor_fade_elapsed = 0.0
	virtual_cursor_alpha = 1.0
	virtual_cursor_updated.emit(virtual_cursor_position, true, 1.0, _joy_virtual_left_held or _joy_emulated_left_rt or _joy_emulated_left_r3)


func _reset_joypad_controls(hide_cursor: bool) -> void:
	if active_joypad_id >= 0 and not _is_headless_runtime():
		Input.stop_joy_vibration(active_joypad_id)
	# Dispatch emulated mouse releases BEFORE clearing emulated flags so modal UI never sticks pressed.
	if _joy_emulated_left_rt:
		_release_virtual_left_click("rt")
	if _joy_emulated_left_r3:
		_release_virtual_left_click("r3")
	if _joy_emulated_right_lt:
		_release_virtual_right_click()
	_joy_held_buttons.clear()
	_joy_dpad_held.clear()
	_joy_shoulder_held.clear()
	_joy_axis_x = 0.0
	_joy_axis_y = 0.0
	_joy_stick_dir = Vector2i.ZERO
	logical_joy_dir = Vector2i.ZERO
	_joy_ok_btn_held = false
	_joy_rt_fast_forward_held = false
	_hold_joy_ok = false
	var had_virtual_pointer := _joy_cursor_pointer_click or _joy_virtual_left_held or _joy_virtual_right_held
	_joy_cursor_pointer_click = false
	if _joy_virtual_left_held:
		_joy_virtual_left_held = false
		pointer_pressed = false
	_joy_virtual_left_rt = false
	_joy_virtual_left_r3 = false
	if _joy_virtual_right_held:
		_joy_virtual_right_held = false
		right_pressed = false
	if had_virtual_pointer:
		_click_latch = false
		_right_click_latch = false
	_joy_emulated_left_rt = false
	_joy_emulated_left_r3 = false
	_joy_emulated_right_lt = false
	_joy_dir_hold_sec = 0.0
	_joy_dir_repeat_accum = 0.0
	_joy_dir_repeating = false
	_joy_shoulder_dir = 0
	_joy_shoulder_hold_sec = 0.0
	_joy_shoulder_repeat_accum = 0.0
	_joy_shoulder_repeating = false
	_reset_joy_triggers()
	_joy_right_axis = Vector2.ZERO
	_joy_cursor_velocity = Vector2.ZERO
	if hide_cursor:
		hide_virtual_cursor()


func _realign_joy_confirm_after_swap() -> void:
	_joy_ok_btn_held = false
	_sync_hold_joy_ok()
	_joy_held_buttons.erase(JOY_BUTTON_A)
	_joy_held_buttons.erase(JOY_BUTTON_B)
	if _action_entry_suppressed:
		_click_latch = false
		release_action_suppression_if_free()


func _on_input_blocked_enabled() -> void:
	if _joy_emulated_left_rt:
		_release_virtual_left_click("rt")
	if _joy_emulated_left_r3:
		_release_virtual_left_click("r3")
	if _joy_emulated_right_lt:
		_release_virtual_right_click()
	_click_latch = false
	_right_click_latch = false
	_middle_click_latch = false
	_touch_ok_ttl = 0
	_touch_cancel_ttl = 0
	_touch_session.cancel_active_hold()
	_joy_rt_fast_forward_held = false
	_sync_hold_joy_ok()
	_reconcile_pointer_buttons()


func clear_joypad_state() -> void:
	_reset_joypad_controls(true)


func has_joypad_button_held() -> bool:
	return _hold_joy_ok \
		or not _joy_held_buttons.is_empty() \
		or not _joy_dpad_held.is_empty() \
		or not _joy_shoulder_held.is_empty() \
		or _joy_virtual_left_held \
		or _joy_virtual_right_held \
		or _joy_emulated_left_rt \
		or _joy_emulated_left_r3 \
		or _joy_emulated_right_lt


func clear_confirm_hold() -> void:
	_hold_action_keys.clear()
	_hold_mouse_left = false
	_joy_ok_btn_held = false
	_joy_rt_fast_forward_held = false
	_hold_joy_ok = false
	_touch_session.cancel_confirm_hold()
	_confirm_hold_frames = 0
	_confirm_hold_cooldown = 0
	_confirm_hold_gap_frames = 0
	_confirm_hold_engaged = false
	_confirm_hold_blocked = false


func is_confirm_hold_candidate() -> bool:
	if _hold_mouse_left or not _hold_action_keys.is_empty() or _hold_joy_ok:
		return true
	return _is_touch_hold_steady()


func is_confirm_hold_pointer_held() -> bool:
	return _hold_mouse_left or _touch_session.is_confirm_held() or _touch_session.has_active_points()


func is_touch_hold_active() -> bool:
	return _touch_session.is_confirm_held()


func is_touch_pointer_held() -> bool:
	return _touch_session.is_pointer_held()


func _is_touch_hold_steady() -> bool:
	return _touch_session.is_hold_steady(sidebar_open_hint, TOUCH_TAP_MAX_DIST, TOUCH_HOLD_CANCEL_DIST)


## Promote a steady single-finger press outside dialogue/choice/modal UIs to sustained OK hold
## (e.g. holding a skill icon to fill its learn gauge), suppressing the release tap once active.
func step_touch_pointer_hold(eligible: bool) -> void:
	if not eligible or not _is_touch_hold_steady() or _touch_session.is_confirm_held():
		_touch_session.cancel_pointer_hold()
		return
	if _touch_session.is_pointer_held():
		return
	_touch_session.pointer_hold_frames += 1
	if _touch_session.pointer_hold_frames >= TOUCH_POINTER_HOLD_DELAY_FRAMES:
		_touch_session.phase = TouchSession.Phase.POINTER_HOLD
		last_input_source = "touch"
		reset_double_tap_state()
		if OS.has_feature("mobile"):
			Input.vibrate_handheld(18)


## Step fixed-rate (60Hz) hold-to-confirm for dialogue and event/battle playback fast-forward.
## Returns true on frames that should advance the open MessageWindow or emit a playback pulse.
func step_confirm_hold(hold_eligible: bool, stop_barrier: bool) -> bool:
	_reconcile_pointer_buttons()
	var pc_held := _hold_mouse_left or not _hold_action_keys.is_empty() or _hold_joy_ok
	var touch_steady := _is_touch_hold_steady()
	if not pc_held and not touch_steady:
		_confirm_hold_frames = 0
		_confirm_hold_cooldown = 0
		_confirm_hold_gap_frames = 0
		_confirm_hold_engaged = false
		_confirm_hold_blocked = false
		_touch_session.cancel_confirm_hold()
		return false
	if stop_barrier:
		_confirm_hold_blocked = true
		_confirm_hold_engaged = false
		_confirm_hold_frames = 0
		_confirm_hold_cooldown = 0
		_confirm_hold_gap_frames = 0
		if _touch_session.is_confirm_held():
			_click_latch = false
			_touch_ok_ttl = 0
		_touch_session.cancel_confirm_hold()
		return false
	if _confirm_hold_blocked:
		return false
	if not hold_eligible:
		# Short inter-line transitions pause without resetting or blocking; longer gaps reset cleanly.
		_confirm_hold_gap_frames += 1
		if _confirm_hold_gap_frames > CONFIRM_HOLD_GAP_GRACE_FRAMES:
			_confirm_hold_frames = 0
			_confirm_hold_cooldown = 0
			_confirm_hold_engaged = false
			_touch_session.cancel_confirm_hold()
		elif _confirm_hold_engaged:
			_confirm_hold_cooldown = 0
		return false
	_confirm_hold_gap_frames = 0
	if not _confirm_hold_engaged:
		_confirm_hold_frames += 1
		if _confirm_hold_frames >= CONFIRM_HOLD_DELAY_FRAMES:
			_confirm_hold_engaged = true
			_confirm_hold_cooldown = CONFIRM_HOLD_REPEAT_FRAMES
			if touch_steady and not pc_held:
				_touch_session.phase = TouchSession.Phase.CONFIRM_HOLD
				last_input_source = "touch"
				reset_double_tap_state()
			return true
		return false
	_confirm_hold_cooldown -= 1
	if _confirm_hold_cooldown <= 0:
		_confirm_hold_cooldown = CONFIRM_HOLD_REPEAT_FRAMES
		return true
	return false


func _set_touch_mode(active: bool) -> void:
	if not active:
		_touch_session.cancel_pointer_hold()
	if touch_mode == active:
		return
	touch_mode = active
	touch_mode_changed.emit(active)


## Route one event. Returns true when the event was consumed.
func handle_event(event: InputEvent) -> bool:
	if input_blocked:
		_handle_blocked_release_event(event)
		return true
	if event is InputEventScreenTouch:
		return _handle_screen_touch(event as InputEventScreenTouch)

	if event is InputEventScreenDrag:
		return _handle_screen_drag(event as InputEventScreenDrag)

	if event is InputEventJoypadButton:
		return _handle_joypad_button(event as InputEventJoypadButton)

	if event is InputEventJoypadMotion:
		return _handle_joypad_motion(event as InputEventJoypadMotion)

	if event is InputEventMouseMotion:
		var mm := event as InputEventMouseMotion
		if mm.device == InputEvent.DEVICE_ID_EMULATION:
			return false
		var clamped := mm.position.clamp(Vector2.ZERO, LOGICAL_RECT.size)
		var took_over_virtual := false
		if virtual_cursor_visible:
			var step_dist := mm.relative.length()
			if step_dist <= 0.0:
				var ref_pos := _last_real_mouse_pos if _last_real_mouse_pos.x >= 0.0 else virtual_cursor_position
				step_dist = clamped.distance_to(ref_pos)
			_last_real_mouse_pos = clamped
			_mouse_takeover_accum_px += step_dist
			if _mouse_takeover_accum_px <= JOY_CURSOR_MOUSE_TAKEOVER_PX:
				return false
			hide_virtual_cursor()
			took_over_virtual = true
		else:
			_last_real_mouse_pos = clamped
		if not took_over_virtual and mouse_seen and clamped.distance_squared_to(hover_position) < 1.0:
			return false
		last_input_source = "mouse"
		_set_touch_mode(false)
		reset_double_tap_state()
		_joy_cursor_pointer_click = false
		mouse_seen = true
		hover_position = clamped
		hover_updates += 1
		hover_changed.emit(hover_position)
		return false

	if event is InputEventMouseButton:
		var mb := event as InputEventMouseButton
		if mb.device == InputEvent.DEVICE_ID_EMULATION:
			return false
		last_input_source = "mouse"
		_set_touch_mode(false)
		reset_double_tap_state()
		_joy_cursor_pointer_click = false
		var in_bounds := LOGICAL_RECT.has_point(mb.position) or (DisplayServer.get_name() == "headless" and mb.position.x > 4096.0 and mb.position.y > 4096.0)
		var clamped := mb.position.clamp(Vector2.ZERO, LOGICAL_RECT.size)
		_last_real_mouse_pos = clamped
		if not mb.pressed:
			# Always release held flags even if the pointer moved into letterbox bars.
			match mb.button_index:
				MOUSE_BUTTON_LEFT:
					pointer_pressed = false
					_hold_mouse_left = false
					if _action_entry_suppressed:
						_click_latch = false
						release_action_suppression_if_free()
				MOUSE_BUTTON_RIGHT:
					right_pressed = false
				MOUSE_BUTTON_MIDDLE:
					middle_pressed = false
			if in_bounds:
				mouse_seen = true
				hover_position = clamped
			return false
		if virtual_cursor_visible:
			hide_virtual_cursor()
		if not in_bounds:
			return false
		mouse_seen = true
		hover_position = clamped
		match mb.button_index:
			MOUSE_BUTTON_LEFT:
				pointer_pressed = true
				_hold_mouse_left = true
				_click_latch = true
				action_pressed.emit()
			MOUSE_BUTTON_RIGHT:
				right_pressed = true
				_right_click_latch = true
				cancel_pressed.emit()
			MOUSE_BUTTON_MIDDLE:
				middle_pressed = true
				_middle_click_latch = true
			MOUSE_BUTTON_WHEEL_UP:
				_wheel_bits |= MASK_UP
				_wheel_dir = clampi(_wheel_dir + 1, -12, 12)
				wheel_pressed.emit(-1)
			MOUSE_BUTTON_WHEEL_DOWN:
				_wheel_bits |= MASK_DOWN
				_wheel_dir = clampi(_wheel_dir - 1, -12, 12)
				wheel_pressed.emit(1)
			_:
				return false
		return true

	if event is InputEventKey and not event.pressed:
		_hold_action_keys.erase(event.keycode)
		key_event.emit(event.keycode, false)
		if _action_entry_suppressed and event.keycode in ACTION_KEYS:
			_click_latch = false
			release_action_suppression_if_free()
		return false

	# OS repeat drives cursor stepping; decide/cancel keys ignore echo to prevent double-confirm.
	if event is InputEventKey and event.pressed and (not event.echo or _is_direction(event.keycode)):
		last_input_source = "keyboard"
		_set_touch_mode(false)
		reset_double_tap_state()
		_joy_cursor_pointer_click = false
		if virtual_cursor_visible:
			hide_virtual_cursor()
		key_event.emit(event.keycode, true)
		if event.keycode in ACTION_KEYS:
			_hold_action_keys[event.keycode] = true
			action_pressed.emit()
			return true
		if event.keycode in CANCEL_KEYS:
			cancel_pressed.emit()
			return true
		match event.keycode:
			KEY_UP, KEY_W:
				if event.keycode == KEY_W and (event.shift_pressed or event.ctrl_pressed or event.alt_pressed):
					return false
				move_pressed.emit(0, -1)
				return true
			KEY_DOWN, KEY_S:
				if event.keycode == KEY_S and (event.shift_pressed or event.ctrl_pressed or event.alt_pressed):
					return false
				move_pressed.emit(0, 1)
				return true
			KEY_LEFT, KEY_A:
				if event.keycode == KEY_A and (event.shift_pressed or event.ctrl_pressed or event.alt_pressed):
					return false
				move_pressed.emit(-1, 0)
				return true
			KEY_RIGHT, KEY_D:
				if event.keycode == KEY_D and (event.shift_pressed or event.ctrl_pressed or event.alt_pressed):
					return false
				move_pressed.emit(1, 0)
				return true
		return false
	return false


func _handle_blocked_release_event(event: InputEvent) -> void:
	if event is InputEventKey:
		var ke := event as InputEventKey
		if not ke.pressed:
			_hold_action_keys.erase(ke.keycode)
			if _action_entry_suppressed and ke.keycode in ACTION_KEYS:
				_click_latch = false
				release_action_suppression_if_free()
		return
	if event is InputEventMouseButton:
		var mb := event as InputEventMouseButton
		if mb.device == InputEvent.DEVICE_ID_EMULATION or mb.pressed:
			return
		match mb.button_index:
			MOUSE_BUTTON_LEFT:
				pointer_pressed = false
				_hold_mouse_left = false
				if _action_entry_suppressed:
					_click_latch = false
					release_action_suppression_if_free()
			MOUSE_BUTTON_RIGHT:
				right_pressed = false
			MOUSE_BUTTON_MIDDLE:
				middle_pressed = false
		return
	if event is InputEventJoypadButton:
		var jb := event as InputEventJoypadButton
		if jb.pressed:
			return
		if active_joypad_id >= 0 and jb.device != active_joypad_id:
			return
		_joy_held_buttons.erase(jb.button_index)
		if jb.button_index in [JOY_BUTTON_DPAD_UP, JOY_BUTTON_DPAD_DOWN, JOY_BUTTON_DPAD_LEFT, JOY_BUTTON_DPAD_RIGHT]:
			_joy_dpad_held.erase(jb.button_index)
			_recompute_logical_joy_dir(false)
		elif jb.button_index in [JOY_BUTTON_LEFT_SHOULDER, JOY_BUTTON_RIGHT_SHOULDER]:
			_joy_shoulder_held.erase(jb.button_index)
			_recompute_joy_shoulder_repeat()
		elif jb.button_index == joy_confirm_button() or jb.button_index in [JOY_BUTTON_A, JOY_BUTTON_B]:
			if jb.button_index == joy_confirm_button():
				_joy_ok_btn_held = false
				_sync_hold_joy_ok()
				if _action_entry_suppressed:
					_click_latch = false
					release_action_suppression_if_free()
		elif jb.button_index == JOY_BUTTON_RIGHT_STICK:
			_release_virtual_left_click("r3")
		return
	if event is InputEventJoypadMotion:
		var jm := event as InputEventJoypadMotion
		if active_joypad_id >= 0 and jm.device != active_joypad_id:
			return
		if jm.axis == JOY_AXIS_TRIGGER_LEFT or jm.axis == JOY_AXIS_TRIGGER_RIGHT:
			var trig_idx := 0 if jm.axis == JOY_AXIS_TRIGGER_LEFT else 1
			var st: Dictionary = _joy_triggers[trig_idx]
			var raw_val := clampf(jm.axis_value, 0.0, 1.0)
			st["raw"] = raw_val
			var release_th: float = JOY_TRIGGER_ANDROID_OFF if bool(st["elevated"]) else JOY_TRIGGER_OFF
			if bool(st["pressed"]) and raw_val <= release_th:
				st["pressed"] = false
				if trig_idx == 1:
					_joy_rt_fast_forward_held = false
					_sync_hold_joy_ok()
					_release_virtual_left_click("rt")
				else:
					_release_virtual_right_click()
		elif jm.axis == JOY_AXIS_LEFT_X or jm.axis == JOY_AXIS_LEFT_Y:
			var enter_th := JOY_STICK_MAP_ENTER if joy_map_move_hint else JOY_STICK_ENTER
			var exit_th := JOY_STICK_MAP_EXIT if joy_map_move_hint else JOY_STICK_EXIT
			if absf(jm.axis_value) < exit_th:
				if jm.axis == JOY_AXIS_LEFT_X:
					_joy_axis_x = 0.0
				else:
					_joy_axis_y = 0.0
				_joy_stick_dir = _resolve_left_stick_dir(_joy_axis_x, _joy_axis_y, _joy_stick_dir, enter_th, exit_th)
				_recompute_logical_joy_dir(false)
		elif jm.axis == JOY_AXIS_RIGHT_X or jm.axis == JOY_AXIS_RIGHT_Y:
			if absf(jm.axis_value) <= JOY_CURSOR_INNER_DEADZONE:
				if jm.axis == JOY_AXIS_RIGHT_X:
					_joy_right_axis.x = 0.0
				else:
					_joy_right_axis.y = 0.0
				if _joy_right_axis.length() <= JOY_CURSOR_INNER_DEADZONE:
					_joy_right_axis = Vector2.ZERO
				_joy_cursor_velocity = compute_virtual_cursor_velocity(_joy_right_axis, virtual_cursor_sensitivity)
		return
	if event is InputEventScreenTouch:
		var st := event as InputEventScreenTouch
		if st.pressed:
			return
		if st.canceled:
			reset_double_tap_state()
			clear_touch_state()
			return
		var clamped := st.position.clamp(Vector2.ZERO, LOGICAL_RECT.size)
		_touch_session.release_point(st.index, clamped, _now_msec())
		if not _touch_session.has_active_points():
			reset_double_tap_state()
			clear_touch_state()


func _handle_screen_touch(st: InputEventScreenTouch) -> bool:
	_set_touch_mode(true)
	_joy_cursor_pointer_click = false
	if virtual_cursor_visible:
		hide_virtual_cursor()
	var clamped := st.position.clamp(Vector2.ZERO, LOGICAL_RECT.size)
	if ui_touch_consumer.is_valid() and bool(ui_touch_consumer.call(clamped)):
		clear_touch_state()
		clear_confirm_hold()
		reset_double_tap_state()
		return false
	var now_ms := _now_msec()
	if st.pressed:
		var first_finger := _touch_session.press_point(st.index, clamped, now_ms, TOUCH_ORPHAN_TIMEOUT_MS)
		if first_finger:
			if not _hold_mouse_left and _hold_action_keys.is_empty() and not _hold_joy_ok:
				_confirm_hold_frames = 0
				_confirm_hold_cooldown = 0
				_confirm_hold_gap_frames = 0
				_confirm_hold_engaged = false
				_confirm_hold_blocked = false
			# Snapshot before updating hover_position so buttons revealed mid-tap cannot misfire on release.
			_touch_down_hover_only = touch_tap_hover_only_predicate.is_valid() \
				and bool(touch_tap_hover_only_predicate.call(clamped))
		else:
			_touch_down_hover_only = false
			reset_double_tap_state()
		if _touch_session.points.size() == 1:
			hover_position = clamped
			mouse_seen = true
		last_input_source = "touch"
		# While the quick drawer is open, return false so drawer buttons/scrim still receive taps
		# while InputRouter tracks the touch sequence for swipe-left / two-finger swipe-up close.
		return not sidebar_open_hint

	if st.canceled:
		clear_touch_state()
		reset_double_tap_state()
		return true
	_touch_session.release_point(st.index, clamped, now_ms)
	if not _touch_session.has_active_points():
		if sidebar_open_hint:
			reset_double_tap_state()
			clear_touch_state()
			return false
		if _touch_session.phase == TouchSession.Phase.TRACKING:
			if _touch_session.max_fingers == 1 and _touch_session.peak_dist < TOUCH_TAP_MAX_DIST:
				_dispatch_single_finger_tap(clamped, now_ms)
			elif _touch_session.max_fingers == 2 and _touch_session.peak_dist < TOUCH_TWO_FINGER_MAX_DIST:
				reset_double_tap_state()
				last_input_source = "touch"
				_right_click_latch = true
				_touch_cancel_ttl = TOUCH_PULSE_TTL_FRAMES
				cancel_pressed.emit()
			else:
				reset_double_tap_state()
		else:
			reset_double_tap_state()
		clear_touch_state()
	return true


func _dispatch_single_finger_tap(clamped: Vector2, now_ms: int) -> void:
	var was_down_hover_only := _touch_down_hover_only
	_touch_down_hover_only = false
	var is_det_blank: bool = mobile_double_tap_cancel_enabled and blank_space_predicate.is_valid() and bool(blank_space_predicate.call(clamped))
	if is_det_blank:
		if _last_blank_tap_ms >= 0 and not _last_blank_tap_empirical and (now_ms - _last_blank_tap_ms) <= TOUCH_DOUBLE_TAP_MAX_MS and clamped.distance_to(_last_blank_tap_pos) <= TOUCH_DOUBLE_TAP_MAX_DIST:
			reset_double_tap_state()
			hover_position = clamped
			mouse_seen = true
			trigger_cancel_pulse("touch")
		else:
			_last_blank_tap_ms = now_ms
			_last_blank_tap_pos = clamped
			_last_blank_tap_empirical = false
			_click_latch = false
			_touch_ok_ttl = 0
			hover_position = clamped
			mouse_seen = true
			last_input_source = "touch"
		return
	if mobile_double_tap_cancel_enabled and _last_blank_tap_ms >= 0 and _last_blank_tap_empirical and (now_ms - _last_blank_tap_ms) <= TOUCH_DOUBLE_TAP_MAX_MS and clamped.distance_to(_last_blank_tap_pos) <= TOUCH_DOUBLE_TAP_MAX_DIST and empirical_blank_verifier.is_valid() and bool(empirical_blank_verifier.call(clamped)):
		reset_double_tap_state()
		hover_position = clamped
		mouse_seen = true
		trigger_cancel_pulse("touch")
		return
	reset_double_tap_state()
	hover_position = clamped
	mouse_seen = true
	last_input_source = "touch"
	# Two-step battle touch: tapping outside active skill buttons moves hover only.
	if was_down_hover_only or (touch_tap_hover_only_predicate.is_valid() and bool(touch_tap_hover_only_predicate.call(clamped))):
		return
	var arm_empirical := false
	if mobile_double_tap_cancel_enabled and touch_action_tap_recorder.is_valid():
		arm_empirical = bool(touch_action_tap_recorder.call(clamped))
	if arm_empirical:
		_last_blank_tap_ms = now_ms
		_last_blank_tap_pos = clamped
		_last_blank_tap_empirical = true
	_click_latch = true
	_touch_ok_ttl = TOUCH_PULSE_TTL_FRAMES
	action_pressed.emit()


func _handle_screen_drag(sd: InputEventScreenDrag) -> bool:
	_set_touch_mode(true)
	_joy_cursor_pointer_click = false
	if virtual_cursor_visible:
		hide_virtual_cursor()
	var clamped := sd.position.clamp(Vector2.ZERO, LOGICAL_RECT.size)
	if ui_touch_consumer.is_valid() and bool(ui_touch_consumer.call(clamped)):
		clear_touch_state()
		clear_confirm_hold()
		reset_double_tap_state()
		return false
	var now_ms := _now_msec()
	var pt: TouchPoint = _touch_session.update_point(sd.index, clamped, now_ms)
	if pt == null:
		return true
	if _touch_session.points.size() > 1 or pt.max_dist >= TOUCH_TAP_MAX_DIST:
		reset_double_tap_state()
	if _touch_session.is_hold_phase() and _touch_session.peak_dist >= TOUCH_HOLD_CANCEL_DIST:
		var was_pointer_hold := _touch_session.is_pointer_held()
		_touch_session.cancel_active_hold()
		_confirm_hold_blocked = true
		if was_pointer_hold and _touch_session.points.size() == 1:
			_touch_session.phase = TouchSession.Phase.HOVER_DRAG

	# Two-finger vertical swipe opens/closes quick drawer; when drawer is closed,
	# two-finger swipe-up or pinch-in toggles CG UI hide without conflicting with drawer close.
	if _touch_session.points.size() == 2 and _touch_session.phase == TouchSession.Phase.TRACKING:
		var entries: Array = _touch_session.points.values()
		var p0: TouchPoint = entries[0]
		var p1: TouchPoint = entries[1]
		var d0: Vector2 = p0.pos - p0.start
		var d1: Vector2 = p1.pos - p1.start
		if d0.y >= TOUCH_TWO_FINGER_SWIPE_MIN_DY and d1.y >= TOUCH_TWO_FINGER_SWIPE_MIN_DY \
				and absf(d0.y) > absf(d0.x) * 1.25 and absf(d1.y) > absf(d1.x) * 1.25:
			_touch_session.phase = TouchSession.Phase.CONSUMED
			reset_double_tap_state()
			touch_sidebar_swipe.emit(true)
			return true
		if d0.y <= -TOUCH_TWO_FINGER_SWIPE_MIN_DY and d1.y <= -TOUCH_TWO_FINGER_SWIPE_MIN_DY \
				and absf(d0.y) > absf(d0.x) * 1.25 and absf(d1.y) > absf(d1.x) * 1.25:
			_touch_session.phase = TouchSession.Phase.CONSUMED
			reset_double_tap_state()
			if sidebar_open_hint:
				touch_sidebar_swipe.emit(false)
			else:
				touch_ui_hide_toggled.emit()
			return true
		if not sidebar_open_hint \
				and _touch_session.two_finger_start_dist >= TOUCH_PINCH_MIN_START_DIST \
				and _touch_session.two_finger_start_ms >= 0 \
				and (now_ms - _touch_session.two_finger_start_ms) <= TOUCH_PINCH_MAX_MS:
			var cur_dist := p0.pos.distance_to(p1.pos)
			if cur_dist <= _touch_session.two_finger_start_dist * TOUCH_PINCH_IN_MAX_RATIO:
				_touch_session.phase = TouchSession.Phase.CONSUMED
				reset_double_tap_state()
				touch_ui_hide_toggled.emit()
				return true

	if _touch_session.points.size() == 1 and _touch_session.phase != TouchSession.Phase.CONSUMED:
		if _touch_session.phase == TouchSession.Phase.TRACKING or _touch_session.phase == TouchSession.Phase.HOVER_DRAG:
			hover_position = clamped
			mouse_seen = true
			last_input_source = "touch"
			if _touch_session.phase == TouchSession.Phase.TRACKING:
				var dx := clamped.x - pt.start.x
				var dy := clamped.y - pt.start.y
				if sidebar_open_hint and dx <= -TOUCH_SWIPE_MIN_DX and absf(dx) > absf(dy) * 1.25:
					_touch_session.phase = TouchSession.Phase.CONSUMED
					reset_double_tap_state()
					touch_sidebar_swipe.emit(false)
					return true
		if touch_scroll_enabled and (_touch_session.phase == TouchSession.Phase.TRACKING or _touch_session.phase == TouchSession.Phase.DRAGGING):
			var step_dy := pt.pos.y - pt.prev_pos.y
			_touch_session.scroll_accum += step_dy
			if absf(_touch_session.scroll_accum) >= TOUCH_WHEEL_STEP_PX:
				_touch_session.phase = TouchSession.Phase.DRAGGING
				reset_double_tap_state()
				while _touch_session.scroll_accum <= -TOUCH_WHEEL_STEP_PX:
					_touch_session.scroll_accum += TOUCH_WHEEL_STEP_PX
					_wheel_bits |= MASK_DOWN
					_wheel_dir = clampi(_wheel_dir - 1, -12, 12)
					wheel_pressed.emit(1)
				while _touch_session.scroll_accum >= TOUCH_WHEEL_STEP_PX:
					_touch_session.scroll_accum -= TOUCH_WHEEL_STEP_PX
					_wheel_bits |= MASK_UP
					_wheel_dir = clampi(_wheel_dir + 1, -12, 12)
					wheel_pressed.emit(-1)
				return true
	return true


static func _is_direction(keycode: int) -> bool:
	return keycode in [KEY_UP, KEY_DOWN, KEY_LEFT, KEY_RIGHT, KEY_W, KEY_A, KEY_S, KEY_D]


## Bit mask of keys/buttons held right now, for opcode 123 (KeyCodes layout).
func held_mask(allow_mouse: bool = true) -> int:
	if input_blocked:
		return 0
	_reconcile_pointer_buttons()
	var mask := scripted_key_mask if scripted_key_mask >= 0 else _physical_mask()
	mask |= _wheel_bits
	if allow_mouse:
		if pointer_pressed or _touch_session.is_pointer_held() or _click_latch or _touch_ok_ttl > 0:
			mask |= MASK_OK
		if right_pressed or _right_click_latch or _touch_cancel_ttl > 0:
			mask |= MASK_CANCEL
	else:
		mask &= ~(MASK_OK | MASK_CANCEL)
	if _action_entry_suppressed:
		mask &= ~MASK_OK
	return mask


func _activate_joypad_device(device: int) -> void:
	if device < 0:
		return
	_joy_connected_ids[device] = true
	if active_joypad_id != device:
		if active_joypad_id >= 0:
			_reset_joypad_controls(false)
		active_joypad_id = device


func _emit_joy_wheel_page(direction: int) -> void:
	if direction == 0:
		return
	if not modal_open_hint:
		if direction < 0:
			_wheel_bits |= MASK_UP
			_wheel_dir = clampi(_wheel_dir + 1, -12, 12)
		else:
			_wheel_bits |= MASK_DOWN
			_wheel_dir = clampi(_wheel_dir - 1, -12, 12)
		trigger_wheel_pulse(direction)
	wheel_pressed.emit(direction)


func _recompute_joy_shoulder_repeat() -> void:
	var lb := _joy_shoulder_held.has(JOY_BUTTON_LEFT_SHOULDER)
	var rb := _joy_shoulder_held.has(JOY_BUTTON_RIGHT_SHOULDER)
	var next_dir := (-1 if lb else 0) + (1 if rb else 0)
	if next_dir != _joy_shoulder_dir:
		_joy_shoulder_dir = next_dir
		_joy_shoulder_hold_sec = 0.0
		_joy_shoulder_repeat_accum = 0.0
		_joy_shoulder_repeating = false


static func _resolve_left_stick_neutral(ax: float, ay: float, enter_th: float) -> Vector2i:
	var abs_x := absf(ax)
	var abs_y := absf(ay)
	if abs_x < enter_th and abs_y < enter_th:
		return Vector2i.ZERO
	var sign_x := 1 if ax > 0.0 else (-1 if ax < 0.0 else 0)
	var sign_y := 1 if ay > 0.0 else (-1 if ay < 0.0 else 0)
	if abs_x >= enter_th and abs_y < enter_th:
		return Vector2i(sign_x, 0)
	if abs_y >= enter_th and abs_x < enter_th:
		return Vector2i(0, sign_y)
	if abs_x >= abs_y * JOY_STICK_DOMINANCE_RATIO:
		return Vector2i(sign_x, 0)
	if abs_y >= abs_x * JOY_STICK_DOMINANCE_RATIO:
		return Vector2i(0, sign_y)
	return Vector2i.ZERO


static func _resolve_left_stick_dir(ax: float, ay: float, current_dir: Vector2i, enter_th: float, exit_th: float) -> Vector2i:
	if current_dir == Vector2i.ZERO:
		return _resolve_left_stick_neutral(ax, ay, enter_th)
	var abs_x := absf(ax)
	var abs_y := absf(ay)
	var sign_x := 1 if ax > 0.0 else (-1 if ax < 0.0 else 0)
	var sign_y := 1 if ay > 0.0 else (-1 if ay < 0.0 else 0)
	if current_dir.x != 0:
		if sign_x == current_dir.x and abs_x >= exit_th:
			if abs_y >= enter_th and abs_y >= abs_x * JOY_STICK_DOMINANCE_RATIO:
				return Vector2i(0, sign_y)
			return current_dir
		return _resolve_left_stick_neutral(ax, ay, enter_th)
	if sign_y == current_dir.y and abs_y >= exit_th:
		if abs_x >= enter_th and abs_x >= abs_y * JOY_STICK_DOMINANCE_RATIO:
			return Vector2i(sign_x, 0)
		return current_dir
	return _resolve_left_stick_neutral(ax, ay, enter_th)


func _compute_dpad_socd_dir() -> Vector2i:
	var dx := (1 if _joy_dpad_held.has(JOY_BUTTON_DPAD_RIGHT) else 0) - (1 if _joy_dpad_held.has(JOY_BUTTON_DPAD_LEFT) else 0)
	var dy := (1 if _joy_dpad_held.has(JOY_BUTTON_DPAD_DOWN) else 0) - (1 if _joy_dpad_held.has(JOY_BUTTON_DPAD_UP) else 0)
	return Vector2i(dx, dy)


func _recompute_logical_joy_dir(emit_on_change: bool) -> void:
	var next_dir := _compute_dpad_socd_dir() if not _joy_dpad_held.is_empty() else _joy_stick_dir
	if next_dir == logical_joy_dir:
		return
	var prev_dir := logical_joy_dir
	logical_joy_dir = next_dir
	_joy_dir_hold_sec = 0.0
	_joy_dir_repeat_accum = 0.0
	_joy_dir_repeating = false
	if emit_on_change and next_dir != Vector2i.ZERO:
		if next_dir.x != 0 and next_dir.x != prev_dir.x:
			move_pressed.emit(next_dir.x, 0)
		if next_dir.y != 0 and next_dir.y != prev_dir.y:
			move_pressed.emit(0, next_dir.y)


func _emit_logical_dir_repeat() -> void:
	if logical_joy_dir == Vector2i.ZERO:
		return
	if logical_joy_dir.x != 0 and logical_joy_dir.y == 0:
		move_pressed.emit(logical_joy_dir.x, 0)
	elif logical_joy_dir.y != 0 and logical_joy_dir.x == 0:
		move_pressed.emit(0, logical_joy_dir.y)
	else:
		move_pressed.emit(logical_joy_dir.x, logical_joy_dir.y)


func _push_emulated_modal_event(ev: InputEvent) -> void:
	ev.device = InputEvent.DEVICE_ID_EMULATION
	virtual_cursor_emulated_dispatches += 1
	virtual_cursor_emulated_event.emit(ev)
	if not is_inside_tree():
		return
	var vp := get_viewport()
	if vp == null:
		return
	if not _joy_modal_mouse_entered_notified:
		vp.notify_mouse_entered()
		_joy_modal_mouse_entered_notified = true
	vp.push_input(ev, true)


func _press_virtual_left_click(source: String) -> void:
	_joy_cursor_idle_sec = 0.0
	_joy_cursor_fading_out = false
	_joy_cursor_fade_elapsed = 0.0
	virtual_cursor_alpha = 1.0
	if modal_open_hint:
		if source == "rt":
			_joy_emulated_left_rt = true
		else:
			_joy_emulated_left_r3 = true
		var mb := InputEventMouseButton.new()
		mb.button_index = MOUSE_BUTTON_LEFT
		mb.pressed = true
		mb.position = virtual_cursor_position
		mb.global_position = virtual_cursor_position
		mb.button_mask = MOUSE_BUTTON_MASK_LEFT
		_push_emulated_modal_event(mb)
		virtual_cursor_updated.emit(virtual_cursor_position, true, 1.0, true)
		return
	if source == "rt":
		_joy_virtual_left_rt = true
	else:
		_joy_virtual_left_r3 = true
	_joy_virtual_left_held = true
	_joy_cursor_pointer_click = true
	mouse_seen = true
	hover_position = virtual_cursor_position
	pointer_pressed = true
	_click_latch = true
	last_input_source = "joypad"
	virtual_cursor_updated.emit(virtual_cursor_position, true, 1.0, true)
	action_pressed.emit()


func _release_virtual_left_click(source: String) -> void:
	var was_emulated := _joy_emulated_left_rt if source == "rt" else _joy_emulated_left_r3
	if source == "rt":
		_joy_emulated_left_rt = false
		_joy_virtual_left_rt = false
	else:
		_joy_emulated_left_r3 = false
		_joy_virtual_left_r3 = false
	if was_emulated and not _joy_emulated_left_rt and not _joy_emulated_left_r3:
		var mb := InputEventMouseButton.new()
		mb.button_index = MOUSE_BUTTON_LEFT
		mb.pressed = false
		mb.position = virtual_cursor_position
		mb.global_position = virtual_cursor_position
		_push_emulated_modal_event(mb)
	if _joy_virtual_left_held and not _joy_virtual_left_rt and not _joy_virtual_left_r3:
		_joy_virtual_left_held = false
		pointer_pressed = false
		if _action_entry_suppressed:
			_click_latch = false
			release_action_suppression_if_free()
	if virtual_cursor_visible:
		virtual_cursor_updated.emit(virtual_cursor_position, true, virtual_cursor_alpha, _joy_virtual_left_held or _joy_emulated_left_rt or _joy_emulated_left_r3)


func _press_virtual_right_click() -> void:
	_joy_cursor_idle_sec = 0.0
	_joy_cursor_fading_out = false
	_joy_cursor_fade_elapsed = 0.0
	virtual_cursor_alpha = 1.0
	if modal_open_hint:
		_joy_emulated_right_lt = true
		var mb := InputEventMouseButton.new()
		mb.button_index = MOUSE_BUTTON_RIGHT
		mb.pressed = true
		mb.position = virtual_cursor_position
		mb.global_position = virtual_cursor_position
		mb.button_mask = MOUSE_BUTTON_MASK_RIGHT
		_push_emulated_modal_event(mb)
		return
	_joy_virtual_right_held = true
	_joy_cursor_pointer_click = true
	mouse_seen = true
	hover_position = virtual_cursor_position
	right_pressed = true
	_right_click_latch = true
	last_input_source = "joypad"
	cancel_pressed.emit()


func _release_virtual_right_click() -> void:
	if _joy_emulated_right_lt:
		_joy_emulated_right_lt = false
		var mb := InputEventMouseButton.new()
		mb.button_index = MOUSE_BUTTON_RIGHT
		mb.pressed = false
		mb.position = virtual_cursor_position
		mb.global_position = virtual_cursor_position
		_push_emulated_modal_event(mb)
	if _joy_virtual_right_held:
		_joy_virtual_right_held = false
		right_pressed = false


func _on_joy_trigger_edge(trig_idx: int, pressed: bool, device: int) -> bool:
	if pressed:
		last_input_source = "joypad"
		_set_touch_mode(false)
		reset_double_tap_state()
		joy_activity.emit(device)
		if trig_idx == 1:  # RT
			if virtual_cursor_visible:
				_press_virtual_left_click("rt")
				return true
			if not modal_open_hint:
				_joy_cursor_pointer_click = false
				_joy_rt_fast_forward_held = true
				_sync_hold_joy_ok()
				return true
			return false
		else:  # LT
			if virtual_cursor_visible:
				_press_virtual_right_click()
				return true
			if modal_open_hint:
				_joy_cursor_pointer_click = false
				wheel_pressed.emit(-1)
				return true
			return false
	# Released
	if trig_idx == 1:  # RT
		if _joy_virtual_left_rt or _joy_emulated_left_rt:
			_release_virtual_left_click("rt")
		if _joy_rt_fast_forward_held:
			_joy_rt_fast_forward_held = false
			_sync_hold_joy_ok()
			if _action_entry_suppressed:
				_click_latch = false
				release_action_suppression_if_free()
	else:  # LT
		if _joy_virtual_right_held or _joy_emulated_right_lt:
			_release_virtual_right_click()
	return false


func _update_joy_trigger(trig_idx: int, raw_value: float, device: int) -> bool:
	var val := clampf(raw_value, 0.0, 1.0)
	var trig: Dictionary = _joy_triggers[trig_idx]
	trig["raw"] = val
	if _is_android_platform():
		if bool(trig["elevated"]):
			if val < JOY_TRIGGER_ANDROID_RECOVER:
				trig["elevated"] = false
				trig["saw_full_press"] = false
				trig["stuck_since_ms"] = -1
				trig["stuck_elapsed_sec"] = 0.0
		else:
			if val > JOY_TRIGGER_ANDROID_PEAK:
				trig["saw_full_press"] = true
				trig["stuck_since_ms"] = -1
				trig["stuck_elapsed_sec"] = 0.0
			elif bool(trig["saw_full_press"]) and val >= JOY_TRIGGER_ANDROID_STUCK_MIN and val <= JOY_TRIGGER_ANDROID_STUCK_MAX:
				var now := _now_msec()
				if int(trig["stuck_since_ms"]) < 0:
					trig["stuck_since_ms"] = now
					trig["stuck_elapsed_sec"] = 0.0
				elif (now - int(trig["stuck_since_ms"])) >= JOY_TRIGGER_ANDROID_STUCK_MS:
					trig["elevated"] = true
					trig["saw_full_press"] = false
					trig["stuck_since_ms"] = -1
					trig["stuck_elapsed_sec"] = 0.0
			else:
				trig["stuck_since_ms"] = -1
				trig["stuck_elapsed_sec"] = 0.0
	var t_on := JOY_TRIGGER_ANDROID_ON if bool(trig["elevated"]) else JOY_TRIGGER_ON
	var t_off := JOY_TRIGGER_ANDROID_OFF if bool(trig["elevated"]) else JOY_TRIGGER_OFF
	var was_pressed := bool(trig["pressed"])
	var next_pressed := was_pressed
	if not was_pressed and val >= t_on:
		next_pressed = true
	elif was_pressed and val <= t_off:
		next_pressed = false
		if not bool(trig["elevated"]) and val < JOY_TRIGGER_ANDROID_STUCK_MIN:
			trig["saw_full_press"] = false
	if next_pressed != was_pressed:
		trig["pressed"] = next_pressed
		return _on_joy_trigger_edge(trig_idx, next_pressed, device)
	return false


func _step_android_trigger_stuck(delta: float) -> void:
	if not _is_android_platform():
		return
	var now := _now_msec()
	for trig_idx in range(2):
		var trig: Dictionary = _joy_triggers[trig_idx]
		if bool(trig["elevated"]) or not bool(trig["saw_full_press"]) or int(trig["stuck_since_ms"]) < 0:
			continue
		var elapsed_sec := float(trig["stuck_elapsed_sec"]) + delta
		trig["stuck_elapsed_sec"] = elapsed_sec
		var elapsed_ms := now - int(trig["stuck_since_ms"])
		if elapsed_ms >= JOY_TRIGGER_ANDROID_STUCK_MS or elapsed_sec * 1000.0 + 0.001 >= float(JOY_TRIGGER_ANDROID_STUCK_MS):
			trig["elevated"] = true
			trig["saw_full_press"] = false
			trig["stuck_since_ms"] = -1
			trig["stuck_elapsed_sec"] = 0.0
			if bool(trig["pressed"]) and float(trig["raw"]) <= JOY_TRIGGER_ANDROID_OFF:
				trig["pressed"] = false
				_on_joy_trigger_edge(trig_idx, false, active_joypad_id)


## Time-driven repeat for whitelisted joypad directions and LB/RB paging (framerate-independent).
func step_joypad_repeat(delta: float) -> void:
	if input_blocked or delta <= 0.0:
		return
	_step_android_trigger_stuck(delta)
	if logical_joy_dir != Vector2i.ZERO:
		var remaining := delta
		var emitted := 0
		while remaining > 0.0 and emitted < 8:
			if not _joy_dir_repeating:
				var need := JOY_REPEAT_INITIAL_DELAY_SEC - _joy_dir_hold_sec
				if remaining + 1e-6 < need:
					_joy_dir_hold_sec += remaining
					break
				var step_dt := maxf(0.0, need)
				_joy_dir_hold_sec += step_dt
				remaining -= step_dt
				_joy_dir_repeating = true
				_joy_dir_repeat_accum = 0.0
				_emit_logical_dir_repeat()
				emitted += 1
			else:
				var interval := JOY_REPEAT_FAST_INTERVAL_SEC if _joy_dir_hold_sec >= JOY_REPEAT_FAST_AFTER_SEC else JOY_REPEAT_INTERVAL_SEC
				var need := interval - _joy_dir_repeat_accum
				if remaining + 1e-6 < need:
					_joy_dir_hold_sec += remaining
					_joy_dir_repeat_accum += remaining
					break
				var step_dt := maxf(0.0, need)
				_joy_dir_hold_sec += step_dt
				remaining -= step_dt
				_joy_dir_repeat_accum = 0.0
				_emit_logical_dir_repeat()
				emitted += 1
	if _joy_shoulder_dir != 0:
		var s_remaining := delta
		var s_emitted := 0
		while s_remaining > 0.0 and s_emitted < 8:
			if not _joy_shoulder_repeating:
				var s_need := JOY_REPEAT_INITIAL_DELAY_SEC - _joy_shoulder_hold_sec
				if s_remaining + 1e-6 < s_need:
					_joy_shoulder_hold_sec += s_remaining
					break
				var s_step := maxf(0.0, s_need)
				_joy_shoulder_hold_sec += s_step
				s_remaining -= s_step
				_joy_shoulder_repeating = true
				_joy_shoulder_repeat_accum = 0.0
				_emit_joy_wheel_page(_joy_shoulder_dir)
				s_emitted += 1
			else:
				var s_interval := JOY_REPEAT_FAST_INTERVAL_SEC if _joy_shoulder_hold_sec >= JOY_REPEAT_FAST_AFTER_SEC else JOY_REPEAT_INTERVAL_SEC
				var s_need := s_interval - _joy_shoulder_repeat_accum
				if s_remaining + 1e-6 < s_need:
					_joy_shoulder_hold_sec += s_remaining
					_joy_shoulder_repeat_accum += s_remaining
					break
				var s_step := maxf(0.0, s_need)
				_joy_shoulder_hold_sec += s_step
				s_remaining -= s_step
				_joy_shoulder_repeat_accum = 0.0
				_emit_joy_wheel_page(_joy_shoulder_dir)
				s_emitted += 1


## Integrate right-stick virtual cursor motion, 1024x576 clamping, dual-track dispatch, and idle fade-out.
func step_virtual_cursor(delta: float) -> void:
	if input_blocked or delta <= 0.0:
		return
	var vel := compute_virtual_cursor_velocity(_joy_right_axis, virtual_cursor_sensitivity)
	_joy_cursor_velocity = vel
	if vel != Vector2.ZERO:
		_wake_virtual_cursor()
		var next_pos := _clamp_virtual_cursor_pos(virtual_cursor_position + vel * delta)
		var moved_delta := next_pos - virtual_cursor_position
		virtual_cursor_position = next_pos
		if not modal_open_hint:
			hover_position = next_pos
			mouse_seen = true
			if moved_delta.length_squared() > 0.0:
				hover_updates += 1
				hover_changed.emit(hover_position)
		else:
			hover_position = next_pos
			mouse_seen = true
			var mm := InputEventMouseMotion.new()
			mm.position = next_pos
			mm.global_position = next_pos
			mm.relative = moved_delta
			var btn_mask := 0
			if _joy_emulated_left_rt or _joy_emulated_left_r3:
				btn_mask |= MOUSE_BUTTON_MASK_LEFT
			if _joy_emulated_right_lt:
				btn_mask |= MOUSE_BUTTON_MASK_RIGHT
			mm.button_mask = btn_mask
			_push_emulated_modal_event(mm)
		virtual_cursor_updated.emit(virtual_cursor_position, true, 1.0, _joy_virtual_left_held or _joy_emulated_left_rt or _joy_emulated_left_r3)
		return
	if not virtual_cursor_visible:
		return
	if _joy_virtual_left_held or _joy_virtual_right_held or _joy_emulated_left_rt or _joy_emulated_left_r3 or _joy_emulated_right_lt:
		_joy_cursor_idle_sec = 0.0
		_joy_cursor_fading_out = false
		_joy_cursor_fade_elapsed = 0.0
		virtual_cursor_alpha = 1.0
		return
	if not _joy_cursor_fading_out:
		_joy_cursor_idle_sec += delta
		if _joy_cursor_idle_sec + 1e-6 >= JOY_CURSOR_IDLE_HIDE_SEC:
			_joy_cursor_fading_out = true
			_joy_cursor_fade_elapsed = maxf(0.0, _joy_cursor_idle_sec - JOY_CURSOR_IDLE_HIDE_SEC)
			if _joy_cursor_fade_elapsed + 1e-6 >= JOY_CURSOR_FADE_OUT_SEC:
				hide_virtual_cursor()
			else:
				virtual_cursor_alpha = clampf(1.0 - (_joy_cursor_fade_elapsed / JOY_CURSOR_FADE_OUT_SEC), 0.0, 1.0)
				virtual_cursor_updated.emit(virtual_cursor_position, true, virtual_cursor_alpha, false)
	else:
		_joy_cursor_fade_elapsed += delta
		if _joy_cursor_fade_elapsed + 1e-6 >= JOY_CURSOR_FADE_OUT_SEC:
			hide_virtual_cursor()
		else:
			virtual_cursor_alpha = clampf(1.0 - (_joy_cursor_fade_elapsed / JOY_CURSOR_FADE_OUT_SEC), 0.0, 1.0)
			virtual_cursor_updated.emit(virtual_cursor_position, true, virtual_cursor_alpha, false)


func _handle_joypad_button(jb: InputEventJoypadButton) -> bool:
	var confirm_btn := joy_confirm_button()
	var cancel_btn := joy_cancel_button()
	if not jb.pressed:
		if active_joypad_id >= 0 and jb.device != active_joypad_id:
			return false
		_joy_held_buttons.erase(jb.button_index)
		if jb.button_index in [JOY_BUTTON_DPAD_UP, JOY_BUTTON_DPAD_DOWN, JOY_BUTTON_DPAD_LEFT, JOY_BUTTON_DPAD_RIGHT]:
			_joy_dpad_held.erase(jb.button_index)
			_recompute_logical_joy_dir(true)
		elif jb.button_index in [JOY_BUTTON_LEFT_SHOULDER, JOY_BUTTON_RIGHT_SHOULDER]:
			_joy_shoulder_held.erase(jb.button_index)
			_recompute_joy_shoulder_repeat()
		elif jb.button_index == confirm_btn:
			_joy_ok_btn_held = false
			_sync_hold_joy_ok()
			if _action_entry_suppressed:
				_click_latch = false
				release_action_suppression_if_free()
		elif jb.button_index == JOY_BUTTON_RIGHT_STICK:
			_release_virtual_left_click("r3")
		return false
	_activate_joypad_device(jb.device)
	last_input_source = "joypad"
	joy_activity.emit(jb.device)
	_set_touch_mode(false)
	reset_double_tap_state()
	if jb.button_index == confirm_btn:
		_joy_cursor_pointer_click = false
		if modal_open_hint:
			return false
		_joy_held_buttons[confirm_btn] = true
		_joy_ok_btn_held = true
		_sync_hold_joy_ok()
		action_pressed.emit()
		return true
	if jb.button_index == cancel_btn:
		_joy_cursor_pointer_click = false
		record_joy_cancel_timestamp()
		if not modal_open_hint:
			_joy_held_buttons[cancel_btn] = true
		cancel_pressed.emit()
		return true
	match jb.button_index:
		JOY_BUTTON_DPAD_UP, JOY_BUTTON_DPAD_DOWN, JOY_BUTTON_DPAD_LEFT, JOY_BUTTON_DPAD_RIGHT:
			_joy_cursor_pointer_click = false
			_joy_dpad_held[jb.button_index] = true
			if not modal_open_hint:
				_joy_held_buttons[jb.button_index] = true
			_recompute_logical_joy_dir(true)
			return not modal_open_hint
		JOY_BUTTON_LEFT_SHOULDER:
			_joy_cursor_pointer_click = false
			_joy_shoulder_held[JOY_BUTTON_LEFT_SHOULDER] = true
			_recompute_joy_shoulder_repeat()
			_emit_joy_wheel_page(-1)
			return true
		JOY_BUTTON_RIGHT_SHOULDER:
			_joy_cursor_pointer_click = false
			_joy_shoulder_held[JOY_BUTTON_RIGHT_SHOULDER] = true
			_recompute_joy_shoulder_repeat()
			_emit_joy_wheel_page(1)
			return true
		JOY_BUTTON_Y:
			_joy_cursor_pointer_click = false
			joy_backlog_toggled.emit()
			return true
		JOY_BUTTON_X:
			_joy_cursor_pointer_click = false
			if modal_open_hint:
				return true
			joy_cg_hide_toggled.emit()
			return true
		JOY_BUTTON_START:
			_joy_cursor_pointer_click = false
			joy_drawer_toggled.emit()
			return true
		JOY_BUTTON_BACK:
			_joy_cursor_pointer_click = false
			joy_audio_settings_toggled.emit()
			return true
		JOY_BUTTON_LEFT_STICK:
			_joy_cursor_pointer_click = false
			joy_mute_toggled.emit()
			return true
		JOY_BUTTON_RIGHT_STICK:
			if virtual_cursor_visible:
				_press_virtual_left_click("r3")
				return true
			return false
		_:
			return false


func _handle_joypad_motion(jm: InputEventJoypadMotion) -> bool:
	if jm.axis not in [
		JOY_AXIS_LEFT_X,
		JOY_AXIS_LEFT_Y,
		JOY_AXIS_RIGHT_X,
		JOY_AXIS_RIGHT_Y,
		JOY_AXIS_TRIGGER_LEFT,
		JOY_AXIS_TRIGGER_RIGHT,
	]:
		return false
	if jm.device != active_joypad_id:
		if _is_android_platform() and jm.axis in [JOY_AXIS_TRIGGER_LEFT, JOY_AXIS_TRIGGER_RIGHT] \
				and absf(jm.axis_value) >= JOY_TRIGGER_ANDROID_STUCK_MIN and absf(jm.axis_value) <= JOY_TRIGGER_ANDROID_STUCK_MAX:
			return false
		if absf(jm.axis_value) <= JOY_TAKEOVER_THRESHOLD:
			return false
		_activate_joypad_device(jm.device)
	match jm.axis:
		JOY_AXIS_LEFT_X, JOY_AXIS_LEFT_Y:
			if jm.axis == JOY_AXIS_LEFT_X:
				_joy_axis_x = jm.axis_value
			else:
				_joy_axis_y = jm.axis_value
			var enter_th := JOY_STICK_MAP_ENTER if joy_map_move_hint else JOY_STICK_ENTER
			var exit_th := JOY_STICK_MAP_EXIT if joy_map_move_hint else JOY_STICK_EXIT
			var next_stick := _resolve_left_stick_dir(_joy_axis_x, _joy_axis_y, _joy_stick_dir, enter_th, exit_th)
			if next_stick == _joy_stick_dir:
				return false
			_joy_stick_dir = next_stick
			if not _joy_dpad_held.is_empty():
				return false
			if next_stick != Vector2i.ZERO:
				last_input_source = "joypad"
				_set_touch_mode(false)
				reset_double_tap_state()
				_joy_cursor_pointer_click = false
				joy_activity.emit(jm.device)
			_recompute_logical_joy_dir(true)
			return next_stick != Vector2i.ZERO and not modal_open_hint
		JOY_AXIS_RIGHT_X, JOY_AXIS_RIGHT_Y:
			if jm.axis == JOY_AXIS_RIGHT_X:
				_joy_right_axis.x = jm.axis_value
			else:
				_joy_right_axis.y = jm.axis_value
			_joy_cursor_velocity = compute_virtual_cursor_velocity(_joy_right_axis, virtual_cursor_sensitivity)
			if _joy_cursor_velocity != Vector2.ZERO:
				last_input_source = "joypad"
				_set_touch_mode(false)
				reset_double_tap_state()
				joy_activity.emit(jm.device)
				_wake_virtual_cursor()
				return true
			return false
		JOY_AXIS_TRIGGER_LEFT:
			return _update_joy_trigger(0, jm.axis_value, jm.device)
		JOY_AXIS_TRIGGER_RIGHT:
			return _update_joy_trigger(1, jm.axis_value, jm.device)
		_:
			return false


func _joypad_mask() -> int:
	if modal_open_hint:
		return 0
	var mask := 0
	if _joy_held_buttons.has(joy_confirm_button()):
		mask |= MASK_OK
	if _joy_held_buttons.has(joy_cancel_button()):
		mask |= MASK_CANCEL
	if logical_joy_dir.y < 0:
		mask |= MASK_UP
	elif logical_joy_dir.y > 0:
		mask |= MASK_DOWN
	if logical_joy_dir.x < 0:
		mask |= MASK_LEFT
	elif logical_joy_dir.x > 0:
		mask |= MASK_RIGHT
	return mask


func _physical_mask() -> int:
	var mask := 0
	if _any_pressed(ACTION_KEYS):
		mask |= MASK_OK
	if _any_pressed(CANCEL_KEYS):
		mask |= MASK_CANCEL
	if _any_pressed(SUB_KEYS):
		mask |= MASK_SUB
	if _any_pressed(UP_KEYS):
		mask |= MASK_UP
	if _any_pressed(DOWN_KEYS):
		mask |= MASK_DOWN
	if _any_pressed(LEFT_KEYS):
		mask |= MASK_LEFT
	if _any_pressed(RIGHT_KEYS):
		mask |= MASK_RIGHT
	mask |= _joypad_mask()
	return mask


static func _any_pressed(keys: Array) -> bool:
	for key in keys:
		if Input.is_key_pressed(key):
			return true
	return false


## Signed wheel notch, +1 up and -1 down, for mask 771 polls.
func wheel_notch() -> int:
	if input_blocked:
		return 0
	if _wheel_dir != 0:
		return _wheel_dir
	return _wheel_pulse_dir if _wheel_pulse_ttl > 0 else 0


## Button state for one frame: true when physically held or clicked within this tick.
func left_frame_pressed() -> bool:
	if input_blocked:
		return false
	_reconcile_pointer_buttons()
	return not _action_entry_suppressed and (pointer_pressed or _touch_session.is_pointer_held() or _click_latch or _touch_ok_ttl > 0)


func right_frame_pressed() -> bool:
	if input_blocked:
		return false
	_reconcile_pointer_buttons()
	return right_pressed or _right_click_latch or _touch_cancel_ttl > 0


func middle_frame_pressed() -> bool:
	if input_blocked:
		return false
	_reconcile_pointer_buttons()
	return middle_pressed or _middle_click_latch


func click_latched() -> bool:
	return _click_latch or _touch_ok_ttl > 0


## A physical click may drive exactly one VM menu. Drop only the one-frame OK latch;
## keep held state so a fresh release/press pair still behaves like the device.
func clear_click_latch() -> void:
	_click_latch = false
	_touch_ok_ttl = 0


## Drop the action that opened a new event, and keep masking it until the device releases.
func suppress_action_until_release() -> void:
	_action_entry_suppressed = true
	_click_latch = false
	_touch_ok_ttl = 0


func action_entry_suppressed() -> bool:
	return _action_entry_suppressed


func _reconcile_pointer_buttons(force_physical_check: bool = false) -> void:
	if not force_physical_check and (DisplayServer.get_name() == "headless" or OS.has_feature("headless") or scripted_key_mask >= 0):
		return
	# Several systems poll the router inside a single frame, so the physical state
	# only has to be reconciled once per rendered frame.
	if not force_physical_check:
		var frame := Engine.get_process_frames()
		if frame == _last_pointer_reconcile_frame:
			return
		_last_pointer_reconcile_frame = frame
	if pointer_pressed and not _joy_virtual_left_held and not Input.is_mouse_button_pressed(MOUSE_BUTTON_LEFT):
		pointer_pressed = false
	if _hold_mouse_left and not Input.is_mouse_button_pressed(MOUSE_BUTTON_LEFT):
		_hold_mouse_left = false
	if not _hold_action_keys.is_empty() and not _any_pressed(ACTION_KEYS):
		_hold_action_keys.clear()
	if right_pressed and not _joy_virtual_right_held and not Input.is_mouse_button_pressed(MOUSE_BUTTON_RIGHT):
		right_pressed = false
	if middle_pressed and not Input.is_mouse_button_pressed(MOUSE_BUTTON_MIDDLE):
		middle_pressed = false
	_reconcile_joypad_held_state(force_physical_check)
	_reconcile_touch_session_state()


func _connected_joypad_ids() -> Array[int]:
	var frame := Engine.get_process_frames()
	if frame != _joy_connected_frame:
		_joy_connected_frame = frame
		_joy_connected_snapshot = Input.get_connected_joypads()
	return _joy_connected_snapshot


func _reconcile_joypad_held_state(force: bool = false) -> void:
	if not force:
		var frame := Engine.get_process_frames()
		if frame == _last_joy_reconcile_frame:
			return
		_last_joy_reconcile_frame = frame
	if active_joypad_id < 0:
		if has_joypad_button_held() or logical_joy_dir != Vector2i.ZERO or _joy_cursor_velocity != Vector2.ZERO or virtual_cursor_visible:
			_reset_joypad_controls(true)
		return
	if not _connected_joypad_ids().has(active_joypad_id):
		_joy_connected_ids.erase(active_joypad_id)
		_reset_joypad_controls(true)
		active_joypad_id = -1
		return
	_release_stale_joy_buttons(_joy_held_buttons)
	var dpad_changed := _release_stale_joy_buttons(_joy_dpad_held)
	if dpad_changed:
		_recompute_logical_joy_dir(false)
	var shoulder_changed := _release_stale_joy_buttons(_joy_shoulder_held)
	if shoulder_changed:
		_recompute_joy_shoulder_repeat()
	if _joy_ok_btn_held and not Input.is_joy_button_pressed(active_joypad_id, joy_confirm_button()):
		_joy_ok_btn_held = false
		_sync_hold_joy_ok()
	if (_joy_virtual_left_r3 or _joy_emulated_left_r3) and not Input.is_joy_button_pressed(active_joypad_id, JOY_BUTTON_RIGHT_STICK):
		_release_virtual_left_click("r3")
	for trig_idx in [0, 1]:
		var st: Dictionary = _joy_triggers[trig_idx]
		if bool(st["pressed"]):
			var axis := JOY_AXIS_TRIGGER_LEFT if trig_idx == 0 else JOY_AXIS_TRIGGER_RIGHT
			var raw_val := clampf(Input.get_joy_axis(active_joypad_id, axis), 0.0, 1.0)
			var release_th: float = JOY_TRIGGER_ANDROID_OFF if bool(st["elevated"]) else JOY_TRIGGER_OFF
			if raw_val <= release_th:
				st["pressed"] = false
				st["raw"] = raw_val
				if trig_idx == 1:
					_joy_rt_fast_forward_held = false
					_sync_hold_joy_ok()
					_release_virtual_left_click("rt")
				else:
					_release_virtual_right_click()
	_joy_axis_x = Input.get_joy_axis(active_joypad_id, JOY_AXIS_LEFT_X)
	_joy_axis_y = Input.get_joy_axis(active_joypad_id, JOY_AXIS_LEFT_Y)
	var enter_th := JOY_STICK_MAP_ENTER if joy_map_move_hint else JOY_STICK_ENTER
	var exit_th := JOY_STICK_MAP_EXIT if joy_map_move_hint else JOY_STICK_EXIT
	var next_stick := _resolve_left_stick_dir(_joy_axis_x, _joy_axis_y, _joy_stick_dir, enter_th, exit_th)
	if next_stick != _joy_stick_dir:
		_joy_stick_dir = next_stick
		_recompute_logical_joy_dir(false)
	_joy_right_axis = Vector2(
		Input.get_joy_axis(active_joypad_id, JOY_AXIS_RIGHT_X),
		Input.get_joy_axis(active_joypad_id, JOY_AXIS_RIGHT_Y)
	)
	if _joy_right_axis.length() <= JOY_CURSOR_INNER_DEADZONE:
		_joy_right_axis = Vector2.ZERO
	_joy_cursor_velocity = compute_virtual_cursor_velocity(_joy_right_axis, virtual_cursor_sensitivity)


## Drops the entries the pad no longer reports. The stale keys are collected in a
## reusable buffer so the per-frame state does not copy the key set.
func _release_stale_joy_buttons(held: Dictionary) -> bool:
	var changed := false
	_joy_release_scratch.clear()
	for btn_raw in held:
		if not Input.is_joy_button_pressed(active_joypad_id, int(btn_raw)):
			_joy_release_scratch.append(btn_raw)
	for btn_raw in _joy_release_scratch:
		held.erase(btn_raw)
		changed = true
	return changed


const TOUCH_HOLD_ORPHAN_TIMEOUT_MS := 30000


func _reconcile_touch_session_state() -> void:
	if not _touch_session.has_active_points():
		return
	var timeout_ms := TOUCH_HOLD_ORPHAN_TIMEOUT_MS if _touch_session.is_hold_phase() else TOUCH_ORPHAN_TIMEOUT_MS
	var now_ms := _now_msec()
	var stale: Array = []
	for idx in _touch_session.points.keys():
		var pt: TouchPoint = _touch_session.points[idx]
		if now_ms - pt.updated_ms > timeout_ms:
			stale.append(idx)
	for idx in stale:
		_touch_session.points.erase(idx)
	if not _touch_session.has_active_points():
		clear_touch_state()
		clear_confirm_hold()


func reconcile_pointer_buttons(force_physical_check: bool = false) -> void:
	_reconcile_pointer_buttons(force_physical_check)
	if _action_entry_suppressed and not _click_latch and not pointer_pressed and not _touch_session.is_pointer_held():
		var key_held := (scripted_key_mask & MASK_OK) != 0 if scripted_key_mask >= 0 else (_any_pressed(ACTION_KEYS) or _hold_joy_ok or _joy_held_buttons.has(joy_confirm_button()))
		if not key_held:
			_action_entry_suppressed = false


func action_input_held() -> bool:
	_reconcile_pointer_buttons()
	if pointer_pressed or _touch_session.is_pointer_held() or _click_latch or _touch_ok_ttl > 0 or _hold_joy_ok or _joy_held_buttons.has(joy_confirm_button()):
		return true
	if scripted_key_mask >= 0:
		return (scripted_key_mask & MASK_OK) != 0
	return _any_pressed(ACTION_KEYS)


func release_action_suppression_if_free() -> void:
	if not _action_entry_suppressed:
		return
	if action_input_held():
		return
	_action_entry_suppressed = false
	_click_latch = false


## Clear one-frame press/wheel latches and decay consumable multi-frame touch pulses.
func clear_frame_latches() -> void:
	_wheel_bits = 0
	_wheel_dir = 0
	_click_latch = false
	_right_click_latch = false
	_middle_click_latch = false
	_touch_ok_ttl = maxi(0, _touch_ok_ttl - 1)
	_touch_cancel_ttl = maxi(0, _touch_cancel_ttl - 1)
	_wheel_pulse_ttl = maxi(0, _wheel_pulse_ttl - 1)
	if _wheel_pulse_ttl == 0:
		_wheel_pulse_dir = 0
	release_action_suppression_if_free()


## Clear entry-suppression guard (e.g. on focus loss when key/mouse release may be missed).
func clear_suppression() -> void:
	_action_entry_suppressed = false
	reset_double_tap_state()


## Clear mouse button held state, touch gesture state, and click latches (keeps wheel state untouched).
func clear_pointer_latches(preserve_confirm_hold: bool = false) -> void:
	_release_virtual_cursor_holds()
	pointer_pressed = false
	right_pressed = false
	middle_pressed = false
	_click_latch = false
	_right_click_latch = false
	_middle_click_latch = false
	_touch_ok_ttl = 0
	_touch_cancel_ttl = 0
	_wheel_pulse_dir = 0
	_wheel_pulse_ttl = 0
	if not preserve_confirm_hold:
		clear_touch_state()
		clear_joypad_state()
		clear_confirm_hold()
	clear_suppression()

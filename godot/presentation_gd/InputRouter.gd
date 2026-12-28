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

const _TouchSessionTracker := preload("res://presentation_gd/TouchSessionTracker.gd")
const _GamepadCursorHelper := preload("res://presentation_gd/GamepadCursorHelper.gd")

const TouchPoint := _TouchSessionTracker.TouchPoint
const TouchSession := _TouchSessionTracker.TouchSession

const LOGICAL_RECT := Rect2(Vector2.ZERO, Vector2(1024.0, 576.0))
const TOUCH_TAP_MAX_DIST := _TouchSessionTracker.TOUCH_TAP_MAX_DIST
const TOUCH_DOUBLE_TAP_MAX_MS := _TouchSessionTracker.TOUCH_DOUBLE_TAP_MAX_MS
const TOUCH_DOUBLE_TAP_MAX_DIST := _TouchSessionTracker.TOUCH_DOUBLE_TAP_MAX_DIST
const TOUCH_TWO_FINGER_MAX_DIST := _TouchSessionTracker.TOUCH_TWO_FINGER_MAX_DIST
const TOUCH_TWO_FINGER_SWIPE_MIN_DY := _TouchSessionTracker.TOUCH_TWO_FINGER_SWIPE_MIN_DY
const TOUCH_PINCH_MIN_START_DIST := _TouchSessionTracker.TOUCH_PINCH_MIN_START_DIST
const TOUCH_PINCH_IN_MAX_RATIO := _TouchSessionTracker.TOUCH_PINCH_IN_MAX_RATIO
const TOUCH_PINCH_MAX_MS := _TouchSessionTracker.TOUCH_PINCH_MAX_MS
const TOUCH_SWIPE_MIN_DX := _TouchSessionTracker.TOUCH_SWIPE_MIN_DX
const TOUCH_WHEEL_STEP_PX := _TouchSessionTracker.TOUCH_WHEEL_STEP_PX
const TOUCH_PULSE_TTL_FRAMES := _TouchSessionTracker.TOUCH_PULSE_TTL_FRAMES
const WHEEL_PULSE_TTL_FRAMES := 12
const CONFIRM_HOLD_DELAY_FRAMES := 21
const CONFIRM_HOLD_REPEAT_FRAMES := 3
const CONFIRM_HOLD_GAP_GRACE_FRAMES := 15
const CONFIRM_HOLD_PULSE_TTL_FRAMES := 2
const TOUCH_POINTER_HOLD_DELAY_FRAMES := _TouchSessionTracker.TOUCH_POINTER_HOLD_DELAY_FRAMES
const TOUCH_HOLD_CANCEL_DIST := _TouchSessionTracker.TOUCH_HOLD_CANCEL_DIST
const TOUCH_ORPHAN_TIMEOUT_MS := _TouchSessionTracker.TOUCH_ORPHAN_TIMEOUT_MS
const TOUCH_HOLD_ORPHAN_TIMEOUT_MS := _TouchSessionTracker.TOUCH_HOLD_ORPHAN_TIMEOUT_MS
const JOY_AXIS_DEADZONE := _GamepadCursorHelper.JOY_AXIS_DEADZONE
const JOY_TAKEOVER_THRESHOLD := _GamepadCursorHelper.JOY_TAKEOVER_THRESHOLD
const JOY_STICK_ENTER := _GamepadCursorHelper.JOY_STICK_ENTER
const JOY_STICK_EXIT := _GamepadCursorHelper.JOY_STICK_EXIT
const JOY_STICK_MAP_ENTER := _GamepadCursorHelper.JOY_STICK_MAP_ENTER
const JOY_STICK_MAP_EXIT := _GamepadCursorHelper.JOY_STICK_MAP_EXIT
const JOY_STICK_DOMINANCE_RATIO := _GamepadCursorHelper.JOY_STICK_DOMINANCE_RATIO
const JOY_REPEAT_INITIAL_DELAY_SEC := _GamepadCursorHelper.JOY_REPEAT_INITIAL_DELAY_SEC
const JOY_REPEAT_INTERVAL_SEC := _GamepadCursorHelper.JOY_REPEAT_INTERVAL_SEC
const JOY_REPEAT_FAST_AFTER_SEC := _GamepadCursorHelper.JOY_REPEAT_FAST_AFTER_SEC
const JOY_REPEAT_FAST_INTERVAL_SEC := _GamepadCursorHelper.JOY_REPEAT_FAST_INTERVAL_SEC
const JOY_TRIGGER_ON := _GamepadCursorHelper.JOY_TRIGGER_ON
const JOY_TRIGGER_OFF := _GamepadCursorHelper.JOY_TRIGGER_OFF
const JOY_TRIGGER_ANDROID_PEAK := _GamepadCursorHelper.JOY_TRIGGER_ANDROID_PEAK
const JOY_TRIGGER_ANDROID_STUCK_MIN := _GamepadCursorHelper.JOY_TRIGGER_ANDROID_STUCK_MIN
const JOY_TRIGGER_ANDROID_STUCK_MAX := _GamepadCursorHelper.JOY_TRIGGER_ANDROID_STUCK_MAX
const JOY_TRIGGER_ANDROID_STUCK_MS := _GamepadCursorHelper.JOY_TRIGGER_ANDROID_STUCK_MS
const JOY_TRIGGER_ANDROID_ON := _GamepadCursorHelper.JOY_TRIGGER_ANDROID_ON
const JOY_TRIGGER_ANDROID_OFF := _GamepadCursorHelper.JOY_TRIGGER_ANDROID_OFF
const JOY_TRIGGER_ANDROID_RECOVER := _GamepadCursorHelper.JOY_TRIGGER_ANDROID_RECOVER
const JOY_CURSOR_INNER_DEADZONE := _GamepadCursorHelper.JOY_CURSOR_INNER_DEADZONE
const JOY_CURSOR_OUTER_DEADZONE := _GamepadCursorHelper.JOY_CURSOR_OUTER_DEADZONE
const JOY_CURSOR_MIN_SPEED := _GamepadCursorHelper.JOY_CURSOR_MIN_SPEED
const JOY_CURSOR_MAX_SPEED := _GamepadCursorHelper.JOY_CURSOR_MAX_SPEED
const JOY_CURSOR_IDLE_HIDE_SEC := _GamepadCursorHelper.JOY_CURSOR_IDLE_HIDE_SEC
const JOY_CURSOR_FADE_OUT_SEC := _GamepadCursorHelper.JOY_CURSOR_FADE_OUT_SEC
const JOY_CURSOR_MOUSE_TAKEOVER_PX := _GamepadCursorHelper.JOY_CURSOR_MOUSE_TAKEOVER_PX
const JOY_CURSOR_SENS_MIN := _GamepadCursorHelper.JOY_CURSOR_SENS_MIN
const JOY_CURSOR_SENS_MAX := _GamepadCursorHelper.JOY_CURSOR_SENS_MAX
const JOY_CANCEL_BACK_DEDUP_MS := _GamepadCursorHelper.JOY_CANCEL_BACK_DEDUP_MS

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
			_gamepad_helper.modal_mouse_entered_notified = false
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
var _gamepad_helper := _GamepadCursorHelper.new()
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
var _joy_axis_x := 0.0
var _joy_axis_y := 0.0
var _joy_stick_dir := Vector2i.ZERO
var _joy_right_axis := Vector2.ZERO
var _joy_cursor_velocity := Vector2.ZERO
var _last_joy_cancel_ms := -1
var _confirm_hold_frames := 0
var _confirm_hold_cooldown := 0
var _confirm_hold_gap_frames := 0
var _confirm_hold_engaged := false
var _confirm_hold_blocked := false
var _last_pointer_reconcile_frame := -1
var _last_joy_reconcile_frame := -1


func _ready() -> void:
	_gamepad_helper.sync_initial_connected_joypads(_is_headless_runtime())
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


func _on_joy_connection_changed(device: int, connected: bool) -> void:
	handle_joy_connection_changed(device, connected)


func handle_joy_connection_changed(device: int, connected: bool, device_name_override: String = "") -> void:
	_gamepad_helper.handle_connection_changed(self, device, connected, device_name_override)


func joy_connected_count() -> int:
	return _gamepad_helper.connected_ids.size()


func is_joy_device_connected(device: int) -> bool:
	return _gamepad_helper.connected_ids.has(device)


func is_joy_trigger_pressed(is_right: bool) -> bool:
	return _gamepad_helper.is_trigger_pressed(is_right)


func is_joy_trigger_elevated(is_right: bool) -> bool:
	return _gamepad_helper.is_trigger_elevated(is_right)


func virtual_cursor_velocity() -> Vector2:
	return _joy_cursor_velocity


func has_active_joypad_motion_or_repeat() -> bool:
	return logical_joy_dir != Vector2i.ZERO \
		or _joy_cursor_velocity != Vector2.ZERO \
		or virtual_cursor_visible \
		or _gamepad_helper.has_pending_repeat_or_stuck()


static func compute_virtual_cursor_velocity(stick: Vector2, sensitivity: float = 1.0) -> Vector2:
	return _GamepadCursorHelper.compute_virtual_cursor_velocity(stick, sensitivity)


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


func _sync_hold_joy_ok() -> void:
	_hold_joy_ok = _joy_ok_btn_held or _joy_rt_fast_forward_held


func hide_virtual_cursor() -> void:
	_gamepad_helper.hide_virtual_cursor(self)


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
		_gamepad_helper.release_virtual_left_click(self, "rt")
	if _joy_emulated_left_r3:
		_gamepad_helper.release_virtual_left_click(self, "r3")
	if _joy_emulated_right_lt:
		_gamepad_helper.release_virtual_right_click(self)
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
	_gamepad_helper.reset_controls(self, true)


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
	if _TouchSessionTracker.step_pointer_hold(_touch_session, eligible, _is_touch_hold_steady()):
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
		return _gamepad_helper.handle_joypad_button(self, event as InputEventJoypadButton)
	if event is InputEventJoypadMotion:
		return _gamepad_helper.handle_joypad_motion(self, event as InputEventJoypadMotion)

	if event is InputEventMouseMotion:
		var mm := event as InputEventMouseMotion
		if mm.device == InputEvent.DEVICE_ID_EMULATION:
			return false
		var clamped := mm.position.clamp(Vector2.ZERO, LOGICAL_RECT.size)
		var took_over_virtual := false
		if virtual_cursor_visible:
			if not _gamepad_helper.update_mouse_takeover(mm, clamped, true, virtual_cursor_position):
				return false
			hide_virtual_cursor()
			took_over_virtual = true
		else:
			_gamepad_helper.last_real_mouse_pos = clamped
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
		_gamepad_helper.last_real_mouse_pos = clamped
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
		_gamepad_helper.handle_blocked_joypad_button(self, event as InputEventJoypadButton)
		return
	if event is InputEventJoypadMotion:
		_gamepad_helper.handle_blocked_joypad_motion(self, event as InputEventJoypadMotion)
		return
	if event is InputEventScreenTouch:
		if _TouchSessionTracker.handle_blocked_release(_touch_session, event as InputEventScreenTouch, LOGICAL_RECT, _now_msec()):
			reset_double_tap_state()
			clear_touch_state()


func _handle_screen_touch(st: InputEventScreenTouch) -> bool:
	_set_touch_mode(true)
	_joy_cursor_pointer_click = false
	if virtual_cursor_visible:
		hide_virtual_cursor()
	var clamped := st.position.clamp(Vector2.ZERO, LOGICAL_RECT.size)
	if ui_touch_consumer.is_valid() and bool(ui_touch_consumer.call(clamped)):
		if not _touch_session.release_finger(st.index) and not _touch_session.has_active_points():
			clear_touch_state()
		elif not _touch_session.has_active_points():
			_touch_down_hover_only = false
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
		clear_confirm_hold()
		reset_double_tap_state()
		return true
	_touch_session.release_point(st.index, clamped, now_ms)
	if not _touch_session.has_active_points():
		if sidebar_open_hint:
			reset_double_tap_state()
			clear_touch_state()
			return false
		var tap_kind := _TouchSessionTracker.classify_release_tap(_touch_session, sidebar_open_hint)
		if tap_kind == &"single_tap":
			_dispatch_single_finger_tap(clamped, now_ms)
		elif tap_kind == &"two_finger_tap":
			reset_double_tap_state()
			last_input_source = "touch"
			_right_click_latch = true
			_touch_cancel_ttl = TOUCH_PULSE_TTL_FRAMES
			cancel_pressed.emit()
		else:
			reset_double_tap_state()
		clear_touch_state()
	return true


func _dispatch_single_finger_tap(clamped: Vector2, now_ms: int) -> void:
	var was_down_hover_only := _touch_down_hover_only
	_touch_down_hover_only = false
	var is_det_blank: bool = mobile_double_tap_cancel_enabled and blank_space_predicate.is_valid() and bool(blank_space_predicate.call(clamped))
	if is_det_blank:
		if not _last_blank_tap_empirical and _TouchSessionTracker.is_double_tap_hit(_last_blank_tap_ms, _last_blank_tap_pos, now_ms, clamped):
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
	if mobile_double_tap_cancel_enabled and _last_blank_tap_empirical and _TouchSessionTracker.is_double_tap_hit(_last_blank_tap_ms, _last_blank_tap_pos, now_ms, clamped) and empirical_blank_verifier.is_valid() and bool(empirical_blank_verifier.call(clamped)):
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
		if not _touch_session.release_finger(sd.index) and not _touch_session.has_active_points():
			clear_touch_state()
		elif not _touch_session.has_active_points():
			_touch_down_hover_only = false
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

	var two_finger_gesture := _TouchSessionTracker.evaluate_two_finger_gesture(_touch_session, now_ms, sidebar_open_hint)
	if two_finger_gesture != &"":
		reset_double_tap_state()
		if two_finger_gesture == &"sidebar_open":
			touch_sidebar_swipe.emit(true)
		elif two_finger_gesture == &"sidebar_close":
			touch_sidebar_swipe.emit(false)
		else:
			touch_ui_hide_toggled.emit()
		return true

	if _touch_session.points.size() == 1 and _touch_session.phase != TouchSession.Phase.CONSUMED:
		if _touch_session.phase == TouchSession.Phase.TRACKING or _touch_session.phase == TouchSession.Phase.HOVER_DRAG:
			hover_position = clamped
			mouse_seen = true
			last_input_source = "touch"
			if _TouchSessionTracker.evaluate_sidebar_swipe_left(_touch_session, pt, clamped, sidebar_open_hint):
				reset_double_tap_state()
				touch_sidebar_swipe.emit(false)
				return true
		if touch_scroll_enabled and (_touch_session.phase == TouchSession.Phase.TRACKING or _touch_session.phase == TouchSession.Phase.DRAGGING):
			var steps := _TouchSessionTracker.consume_scroll_steps(_touch_session, pt)
			if steps != 0:
				reset_double_tap_state()
				while steps < 0:
					steps += 1
					_wheel_bits |= MASK_DOWN
					_wheel_dir = clampi(_wheel_dir - 1, -12, 12)
					wheel_pressed.emit(1)
				while steps > 0:
					steps -= 1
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


## Time-driven repeat for whitelisted joypad directions and LB/RB paging (framerate-independent).
func step_joypad_repeat(delta: float) -> void:
	_gamepad_helper.step_repeat(self, delta)


## Integrate right-stick virtual cursor motion, 1024x576 clamping, dual-track dispatch, and idle fade-out.
func step_virtual_cursor(delta: float) -> void:
	_gamepad_helper.step_virtual_cursor(self, delta)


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
	_gamepad_helper.reconcile_joypad_held_state(self, force_physical_check)
	if _TouchSessionTracker.reconcile_stale_points(_touch_session, _now_msec()):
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
	_gamepad_helper.release_virtual_cursor_holds(self)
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

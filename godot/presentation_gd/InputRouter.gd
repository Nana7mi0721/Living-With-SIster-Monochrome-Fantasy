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
var input_blocked := false
var touch_mode := false
var touch_scroll_enabled := false
var sidebar_open_hint := false
var modal_open_hint := false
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
var _joy_held_buttons: Dictionary = {}
var _joy_axis_x := 0.0
var _joy_axis_y := 0.0
var _joy_stick_dir := Vector2i.ZERO
var _confirm_hold_frames := 0
var _confirm_hold_cooldown := 0
var _confirm_hold_gap_frames := 0
var _confirm_hold_engaged := false
var _confirm_hold_blocked := false


func _notification(what: int) -> void:
	if what == NOTIFICATION_APPLICATION_PAUSED \
			or what == NOTIFICATION_APPLICATION_FOCUS_OUT \
			or what == NOTIFICATION_WM_WINDOW_FOCUS_OUT:
		clear_touch_state()
		clear_joypad_state()


func _unhandled_input(event: InputEvent) -> void:
	if handle_event(event) and is_inside_tree():
		var vp := get_viewport()
		if vp != null:
			vp.set_input_as_handled()


func is_pointer_input() -> bool:
	return last_input_source == "mouse" or last_input_source == "touch"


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


func clear_joypad_state() -> void:
	_joy_held_buttons.clear()
	_joy_axis_x = 0.0
	_joy_axis_y = 0.0
	_joy_stick_dir = Vector2i.ZERO
	_hold_joy_ok = false


func has_joypad_button_held() -> bool:
	return _hold_joy_ok or not _joy_held_buttons.is_empty()


func clear_confirm_hold() -> void:
	_hold_action_keys.clear()
	_hold_mouse_left = false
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
		if mouse_seen and clamped.distance_squared_to(hover_position) < 1.0:
			return false
		_set_touch_mode(false)
		reset_double_tap_state()
		mouse_seen = true
		hover_position = clamped
		hover_updates += 1
		last_input_source = "mouse"
		hover_changed.emit(hover_position)
		return false

	if event is InputEventMouseButton:
		var mb := event as InputEventMouseButton
		if mb.device == InputEvent.DEVICE_ID_EMULATION:
			return false
		_set_touch_mode(false)
		reset_double_tap_state()
		var in_bounds := LOGICAL_RECT.has_point(mb.position) or (DisplayServer.get_name() == "headless" and mb.position.x > 4096.0 and mb.position.y > 4096.0)
		var clamped := mb.position.clamp(Vector2.ZERO, LOGICAL_RECT.size)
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
				last_input_source = "mouse"
			return false
		if not in_bounds:
			return false
		mouse_seen = true
		hover_position = clamped
		last_input_source = "mouse"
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
		_set_touch_mode(false)
		reset_double_tap_state()
		last_input_source = "keyboard"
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
				move_pressed.emit(0, -1)
				return true
			KEY_DOWN, KEY_S:
				move_pressed.emit(0, 1)
				return true
			KEY_LEFT, KEY_A:
				if event.keycode == KEY_A and event.shift_pressed:
					return false
				move_pressed.emit(-1, 0)
				return true
			KEY_RIGHT, KEY_D:
				move_pressed.emit(1, 0)
				return true
		return false
	return false


func _handle_screen_touch(st: InputEventScreenTouch) -> bool:
	_set_touch_mode(true)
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


func _handle_joypad_button(jb: InputEventJoypadButton) -> bool:
	if not jb.pressed:
		_joy_held_buttons.erase(jb.button_index)
		if jb.button_index == JOY_BUTTON_A:
			_hold_joy_ok = false
			if _action_entry_suppressed:
				_click_latch = false
				release_action_suppression_if_free()
		return false
	_set_touch_mode(false)
	reset_double_tap_state()
	last_input_source = "joypad"
	match jb.button_index:
		JOY_BUTTON_A:
			if modal_open_hint:
				return false
			_joy_held_buttons[JOY_BUTTON_A] = true
			_hold_joy_ok = true
			action_pressed.emit()
			return true
		JOY_BUTTON_B:
			if not modal_open_hint:
				_joy_held_buttons[JOY_BUTTON_B] = true
			cancel_pressed.emit()
			return true
		JOY_BUTTON_DPAD_UP:
			if not modal_open_hint:
				_joy_held_buttons[JOY_BUTTON_DPAD_UP] = true
			move_pressed.emit(0, -1)
			return not modal_open_hint
		JOY_BUTTON_DPAD_DOWN:
			if not modal_open_hint:
				_joy_held_buttons[JOY_BUTTON_DPAD_DOWN] = true
			move_pressed.emit(0, 1)
			return not modal_open_hint
		JOY_BUTTON_DPAD_LEFT:
			if not modal_open_hint:
				_joy_held_buttons[JOY_BUTTON_DPAD_LEFT] = true
			move_pressed.emit(-1, 0)
			return not modal_open_hint
		JOY_BUTTON_DPAD_RIGHT:
			if not modal_open_hint:
				_joy_held_buttons[JOY_BUTTON_DPAD_RIGHT] = true
			move_pressed.emit(1, 0)
			return not modal_open_hint
		JOY_BUTTON_LEFT_SHOULDER:
			if not modal_open_hint:
				_wheel_bits |= MASK_UP
				_wheel_dir = clampi(_wheel_dir + 1, -12, 12)
				trigger_wheel_pulse(-1)
			wheel_pressed.emit(-1)
			return true
		JOY_BUTTON_RIGHT_SHOULDER:
			if not modal_open_hint:
				_wheel_bits |= MASK_DOWN
				_wheel_dir = clampi(_wheel_dir - 1, -12, 12)
				trigger_wheel_pulse(1)
			wheel_pressed.emit(1)
			return true
		JOY_BUTTON_Y:
			joy_backlog_toggled.emit()
			return true
		JOY_BUTTON_X:
			if modal_open_hint:
				return true
			joy_cg_hide_toggled.emit()
			return true
		JOY_BUTTON_START:
			joy_drawer_toggled.emit()
			return true
		JOY_BUTTON_BACK:
			joy_audio_settings_toggled.emit()
			return true
		_:
			return false


func _handle_joypad_motion(jm: InputEventJoypadMotion) -> bool:
	if jm.axis == JOY_AXIS_LEFT_X:
		_joy_axis_x = jm.axis_value
	elif jm.axis == JOY_AXIS_LEFT_Y:
		_joy_axis_y = jm.axis_value
	else:
		return false
	var next_x := -1 if _joy_axis_x <= -JOY_AXIS_DEADZONE else (1 if _joy_axis_x >= JOY_AXIS_DEADZONE else 0)
	var next_y := -1 if _joy_axis_y <= -JOY_AXIS_DEADZONE else (1 if _joy_axis_y >= JOY_AXIS_DEADZONE else 0)
	var next_dir := Vector2i(next_x, next_y)
	if next_dir == _joy_stick_dir:
		return false
	var prev_dir := _joy_stick_dir
	_joy_stick_dir = next_dir
	if next_dir != Vector2i.ZERO:
		_set_touch_mode(false)
		reset_double_tap_state()
		last_input_source = "joypad"
		if next_dir.x != 0 and next_dir.x != prev_dir.x:
			move_pressed.emit(next_dir.x, 0)
		if next_dir.y != 0 and next_dir.y != prev_dir.y:
			move_pressed.emit(0, next_dir.y)
		return not modal_open_hint
	return false


func _joypad_mask() -> int:
	if modal_open_hint:
		return 0
	var mask := 0
	if _joy_held_buttons.has(JOY_BUTTON_A):
		mask |= MASK_OK
	if _joy_held_buttons.has(JOY_BUTTON_B):
		mask |= MASK_CANCEL
	if _joy_held_buttons.has(JOY_BUTTON_DPAD_UP) or _joy_stick_dir.y < 0:
		mask |= MASK_UP
	if _joy_held_buttons.has(JOY_BUTTON_DPAD_DOWN) or _joy_stick_dir.y > 0:
		mask |= MASK_DOWN
	if _joy_held_buttons.has(JOY_BUTTON_DPAD_LEFT) or _joy_stick_dir.x < 0:
		mask |= MASK_LEFT
	if _joy_held_buttons.has(JOY_BUTTON_DPAD_RIGHT) or _joy_stick_dir.x > 0:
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
	if _any_pressed([KEY_UP, KEY_W]):
		mask |= MASK_UP
	if _any_pressed([KEY_DOWN, KEY_S]):
		mask |= MASK_DOWN
	if _any_pressed([KEY_LEFT, KEY_A]):
		mask |= MASK_LEFT
	if _any_pressed([KEY_RIGHT, KEY_D]):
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
	if pointer_pressed and not Input.is_mouse_button_pressed(MOUSE_BUTTON_LEFT):
		pointer_pressed = false
	if _hold_mouse_left and not Input.is_mouse_button_pressed(MOUSE_BUTTON_LEFT):
		_hold_mouse_left = false
	if not _hold_action_keys.is_empty() and not _any_pressed(ACTION_KEYS):
		_hold_action_keys.clear()
	if right_pressed and not Input.is_mouse_button_pressed(MOUSE_BUTTON_RIGHT):
		right_pressed = false
	if middle_pressed and not Input.is_mouse_button_pressed(MOUSE_BUTTON_MIDDLE):
		middle_pressed = false


func reconcile_pointer_buttons(force_physical_check: bool = false) -> void:
	_reconcile_pointer_buttons(force_physical_check)
	if _action_entry_suppressed and not _click_latch and not pointer_pressed and not _touch_session.is_pointer_held():
		var key_held := (scripted_key_mask & MASK_OK) != 0 if scripted_key_mask >= 0 else (_any_pressed(ACTION_KEYS) or _hold_joy_ok or _joy_held_buttons.has(JOY_BUTTON_A))
		if not key_held:
			_action_entry_suppressed = false


func action_input_held() -> bool:
	_reconcile_pointer_buttons()
	if pointer_pressed or _touch_session.is_pointer_held() or _click_latch or _touch_ok_ttl > 0 or _hold_joy_ok or _joy_held_buttons.has(JOY_BUTTON_A):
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

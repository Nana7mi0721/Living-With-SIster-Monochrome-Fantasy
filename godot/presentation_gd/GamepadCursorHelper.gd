class_name GamepadCursorHelper
extends RefCounted
## Gamepad repeat timers, trigger hysteresis, and virtual cursor controller for InputRouter.

const LOGICAL_RECT := Rect2(Vector2.ZERO, Vector2(1024.0, 576.0))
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
const CURSOR_CANCEL_POSITION := Vector2(-10000, -10000)
const JOY_CURSOR_SENS_MIN := 0.5
const JOY_CURSOR_SENS_MAX := 2.0
const JOY_CANCEL_BACK_DEDUP_MS := 100
const _MASK_UP := 16
const _MASK_DOWN := 32

var connected_ids: Dictionary = {}
var known_names: Dictionary = {}
var release_scratch: Array = []
var dir_hold_sec := 0.0
var dir_repeat_accum := 0.0
var dir_repeating := false
var shoulder_dir := 0
var shoulder_hold_sec := 0.0
var shoulder_repeat_accum := 0.0
var shoulder_repeating := false
var triggers: Array[Dictionary] = [
	_new_trigger_state(),
	_new_trigger_state(),
]
var cursor_idle_sec := 0.0
var cursor_fading_out := false
var cursor_fade_elapsed := 0.0
var modal_mouse_entered_notified := false
var mouse_takeover_accum_px := 0.0
var last_real_mouse_pos := Vector2(-1.0, -1.0)
var connected_frame := -1
var connected_snapshot: Array[int] = []


static func _new_trigger_state() -> Dictionary:
	return {
		"pressed": false,
		"raw": 0.0,
		"saw_full_press": false,
		"stuck_since_ms": -1,
		"stuck_elapsed_sec": 0.0,
		"elevated": false,
	}


static func compute_virtual_cursor_velocity(stick: Vector2, sensitivity: float = 1.0) -> Vector2:
	var mag := stick.length()
	if mag <= JOY_CURSOR_INNER_DEADZONE:
		return Vector2.ZERO
	var r := clampf((mag - JOY_CURSOR_INNER_DEADZONE) / (JOY_CURSOR_OUTER_DEADZONE - JOY_CURSOR_INNER_DEADZONE), 0.0, 1.0)
	var sens := clampf(sensitivity, JOY_CURSOR_SENS_MIN, JOY_CURSOR_SENS_MAX)
	var speed := (JOY_CURSOR_MIN_SPEED + (JOY_CURSOR_MAX_SPEED - JOY_CURSOR_MIN_SPEED) * (r * r)) * sens
	return (stick / mag) * speed


static func clamp_virtual_cursor_pos(pos: Vector2) -> Vector2:
	return pos.clamp(Vector2.ZERO, LOGICAL_RECT.size - Vector2.ONE)


static func resolve_left_stick_neutral(ax: float, ay: float, enter_th: float) -> Vector2i:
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


static func resolve_left_stick_dir(ax: float, ay: float, current_dir: Vector2i, enter_th: float, exit_th: float) -> Vector2i:
	if current_dir == Vector2i.ZERO:
		return resolve_left_stick_neutral(ax, ay, enter_th)
	var abs_x := absf(ax)
	var abs_y := absf(ay)
	var sign_x := 1 if ax > 0.0 else (-1 if ax < 0.0 else 0)
	var sign_y := 1 if ay > 0.0 else (-1 if ay < 0.0 else 0)
	if current_dir.x != 0:
		if sign_x == current_dir.x and abs_x >= exit_th:
			if abs_y >= enter_th and abs_y >= abs_x * JOY_STICK_DOMINANCE_RATIO:
				return Vector2i(0, sign_y)
			return current_dir
		return resolve_left_stick_neutral(ax, ay, enter_th)
	if sign_y == current_dir.y and abs_y >= exit_th:
		if abs_x >= enter_th and abs_x >= abs_y * JOY_STICK_DOMINANCE_RATIO:
			return Vector2i(sign_x, 0)
		return current_dir
	return resolve_left_stick_neutral(ax, ay, enter_th)


static func compute_dpad_socd_dir(dpad_held: Dictionary) -> Vector2i:
	var dx := (1 if dpad_held.has(JOY_BUTTON_DPAD_RIGHT) else 0) - (1 if dpad_held.has(JOY_BUTTON_DPAD_LEFT) else 0)
	var dy := (1 if dpad_held.has(JOY_BUTTON_DPAD_DOWN) else 0) - (1 if dpad_held.has(JOY_BUTTON_DPAD_UP) else 0)
	return Vector2i(dx, dy)


static func _make_mouse_button(button_index: int, pressed: bool, pos: Vector2, button_mask: int = 0) -> InputEventMouseButton:
	var mb := InputEventMouseButton.new()
	mb.button_index = button_index
	mb.pressed = pressed
	mb.position = pos
	mb.global_position = pos
	if button_mask != 0:
		mb.button_mask = button_mask
	return mb


func reset_triggers() -> void:
	for i in range(2):
		triggers[i] = _new_trigger_state()


func reset_dir_repeat() -> void:
	dir_hold_sec = 0.0
	dir_repeat_accum = 0.0
	dir_repeating = false


func reset_shoulder_repeat() -> void:
	shoulder_dir = 0
	shoulder_hold_sec = 0.0
	shoulder_repeat_accum = 0.0
	shoulder_repeating = false


func reset_cursor_fade() -> void:
	cursor_idle_sec = 0.0
	cursor_fading_out = false
	cursor_fade_elapsed = 0.0


func is_trigger_pressed(is_right: bool) -> bool:
	return bool(triggers[1 if is_right else 0]["pressed"])


func is_trigger_elevated(is_right: bool) -> bool:
	return bool(triggers[1 if is_right else 0]["elevated"])


func has_pending_repeat_or_stuck() -> bool:
	return shoulder_dir != 0 \
		or int(triggers[0]["stuck_since_ms"]) >= 0 \
		or int(triggers[1]["stuck_since_ms"]) >= 0


func sync_initial_connected_joypads(is_headless: bool) -> void:
	if is_headless:
		return
	for dev_id in Input.get_connected_joypads():
		connected_ids[dev_id] = true
		var dev_name := Input.get_joy_name(dev_id).strip_edges()
		if not dev_name.is_empty():
			known_names[dev_id] = dev_name


func handle_connection_changed(router: Node, device: int, connected: bool, device_name_override: String = "") -> void:
	if device < 0:
		return
	connected_frame = -1
	var dev_name := device_name_override.strip_edges()
	if dev_name.is_empty():
		dev_name = Input.get_joy_name(device).strip_edges()
	if dev_name.is_empty() and known_names.has(device):
		dev_name = str(known_names[device])
	if dev_name.is_empty():
		dev_name = "手柄 #%d" % (device + 1)
	if connected:
		var already := connected_ids.has(device)
		connected_ids[device] = true
		known_names[device] = dev_name
		if not already:
			router.joy_connection_notice.emit(true, dev_name)
		return
	var active_id: int = router.active_joypad_id
	var was_known := connected_ids.has(device) or device == active_id
	connected_ids.erase(device)
	if not router._is_headless_runtime():
		Input.stop_joy_vibration(device)
	if device == active_id:
		router.clear_joypad_state()
		router.active_joypad_id = -1
	elif active_id == -1 and (
		router.has_joypad_button_held()
		or router.logical_joy_dir != Vector2i.ZERO
		or router._joy_cursor_velocity != Vector2.ZERO
		or router.virtual_cursor_visible
	):
		router.clear_joypad_state()
	if was_known:
		router.joy_connection_notice.emit(false, dev_name)


func update_mouse_takeover(mm: InputEventMouseMotion, clamped: Vector2, cursor_visible: bool, cursor_pos: Vector2) -> bool:
	if not cursor_visible:
		last_real_mouse_pos = clamped
		return false
	var step_dist := mm.relative.length()
	if step_dist <= 0.0:
		var ref_pos := last_real_mouse_pos if last_real_mouse_pos.x >= 0.0 else cursor_pos
		step_dist = clamped.distance_to(ref_pos)
	last_real_mouse_pos = clamped
	mouse_takeover_accum_px += step_dist
	return mouse_takeover_accum_px > JOY_CURSOR_MOUSE_TAKEOVER_PX


func hide_virtual_cursor(router: Node) -> void:
	var was_visible: bool = router.virtual_cursor_visible
	var released_holds := release_virtual_cursor_holds(router)
	router.virtual_cursor_visible = false
	router.virtual_cursor_alpha = 0.0
	reset_cursor_fade()
	mouse_takeover_accum_px = 0.0
	if was_visible or released_holds:
		router.virtual_cursor_updated.emit(router.virtual_cursor_position, false, 0.0, false)


func wake_virtual_cursor(router: Node) -> void:
	if not router.virtual_cursor_visible:
		router.virtual_cursor_position = clamp_virtual_cursor_pos(router.hover_position) if router.mouse_seen else Vector2(512.0, 288.0)
		router.virtual_cursor_visible = true
		mouse_takeover_accum_px = 0.0
		last_real_mouse_pos = Vector2(-1.0, -1.0)
	reset_cursor_fade()
	router.virtual_cursor_alpha = 1.0
	var pressed: bool = router._joy_virtual_left_held or router._joy_emulated_left_rt or router._joy_emulated_left_r3
	router.virtual_cursor_updated.emit(router.virtual_cursor_position, true, 1.0, pressed)


func _cancel_emulated_clicks(router: Node) -> bool:
	var released := false
	if router._joy_emulated_left_rt:
		release_virtual_left_click(router, "rt", true)
		released = true
	if router._joy_emulated_left_r3:
		release_virtual_left_click(router, "r3", true)
		released = true
	if router._joy_emulated_right_lt:
		release_virtual_right_click(router, true)
		released = true
	return released


func release_virtual_cursor_holds(router: Node) -> bool:
	var released := _cancel_emulated_clicks(router)
	if router._joy_virtual_left_held:
		router._joy_virtual_left_held = false
		router._joy_virtual_left_rt = false
		router._joy_virtual_left_r3 = false
		router.pointer_pressed = false
		router._joy_cursor_pointer_click = false
		released = true
		_emit_virtual_cursor_pointer_release(router, MOUSE_BUTTON_LEFT)
	if router._joy_virtual_right_held:
		router._joy_virtual_right_held = false
		router.right_pressed = false
		released = true
		_emit_virtual_cursor_pointer_release(router, MOUSE_BUTTON_RIGHT)
	return released


func _release_modal_button(router: Node, button_index: int, cancel: bool) -> void:
	if not cancel and not router.input_blocked:
		push_emulated_modal_event(router, _make_mouse_button(button_index, false, router.virtual_cursor_position))
		return
	# BaseButton tracks the captured pointer's hit area on motion before release.
	var motion := InputEventMouseMotion.new()
	motion.position = CURSOR_CANCEL_POSITION
	motion.global_position = CURSOR_CANCEL_POSITION
	push_emulated_modal_event(router, motion)
	var mb := _make_mouse_button(button_index, false, CURSOR_CANCEL_POSITION)
	mb.canceled = true
	push_emulated_modal_event(router, mb)


func _emit_virtual_cursor_pointer_release(router: Node, button_index: int) -> void:
	if router.modal_open_hint:
		_release_modal_button(router, button_index, true)
		return
	var mb := _make_mouse_button(button_index, false, CURSOR_CANCEL_POSITION)
	mb.canceled = true
	mb.device = InputEvent.DEVICE_ID_EMULATION
	router.virtual_cursor_emulated_dispatches += 1
	router.virtual_cursor_emulated_event.emit(mb)


func push_emulated_modal_event(router: Node, ev: InputEvent) -> void:
	ev.device = InputEvent.DEVICE_ID_EMULATION
	router.virtual_cursor_emulated_dispatches += 1
	router.virtual_cursor_emulated_event.emit(ev)
	if not router.is_inside_tree():
		return
	var vp := router.get_viewport()
	if vp == null:
		return
	if not modal_mouse_entered_notified:
		vp.notify_mouse_entered()
		modal_mouse_entered_notified = true
	vp.push_input(ev, true)


func press_virtual_left_click(router: Node, source: String) -> void:
	reset_cursor_fade()
	router.virtual_cursor_alpha = 1.0
	if router.modal_open_hint:
		if source == "rt":
			router._joy_emulated_left_rt = true
		else:
			router._joy_emulated_left_r3 = true
		var mb := _make_mouse_button(MOUSE_BUTTON_LEFT, true, router.virtual_cursor_position, MOUSE_BUTTON_MASK_LEFT)
		push_emulated_modal_event(router, mb)
		router.virtual_cursor_updated.emit(router.virtual_cursor_position, true, 1.0, true)
		return
	if source == "rt":
		router._joy_virtual_left_rt = true
	else:
		router._joy_virtual_left_r3 = true
	router._joy_virtual_left_held = true
	router._joy_cursor_pointer_click = true
	router.mouse_seen = true
	router.hover_position = router.virtual_cursor_position
	router.pointer_pressed = true
	router._click_latch = true
	router.last_input_source = "joypad"
	router.virtual_cursor_updated.emit(router.virtual_cursor_position, true, 1.0, true)
	router.action_pressed.emit()


func release_virtual_left_click(router: Node, source: String, cancel: bool = false) -> void:
	var was_emulated: bool = router._joy_emulated_left_rt if source == "rt" else router._joy_emulated_left_r3
	if source == "rt":
		router._joy_emulated_left_rt = false
		router._joy_virtual_left_rt = false
	else:
		router._joy_emulated_left_r3 = false
		router._joy_virtual_left_r3 = false
	if was_emulated and not router._joy_emulated_left_rt and not router._joy_emulated_left_r3:
		_release_modal_button(router, MOUSE_BUTTON_LEFT, cancel)
	if router._joy_virtual_left_held and not router._joy_virtual_left_rt and not router._joy_virtual_left_r3:
		router._joy_virtual_left_held = false
		router.pointer_pressed = false
		if router._action_entry_suppressed:
			router._click_latch = false
			router.release_action_suppression_if_free()
	if router.virtual_cursor_visible:
		var pressed: bool = router._joy_virtual_left_held or router._joy_emulated_left_rt or router._joy_emulated_left_r3
		router.virtual_cursor_updated.emit(router.virtual_cursor_position, true, router.virtual_cursor_alpha, pressed)


func press_virtual_right_click(router: Node) -> void:
	reset_cursor_fade()
	router.virtual_cursor_alpha = 1.0
	if router.modal_open_hint:
		router._joy_emulated_right_lt = true
		var mb := _make_mouse_button(MOUSE_BUTTON_RIGHT, true, router.virtual_cursor_position, MOUSE_BUTTON_MASK_RIGHT)
		push_emulated_modal_event(router, mb)
		return
	router._joy_virtual_right_held = true
	router._joy_cursor_pointer_click = true
	router.mouse_seen = true
	router.hover_position = router.virtual_cursor_position
	router.right_pressed = true
	router._right_click_latch = true
	router.last_input_source = "joypad"
	router.cancel_pressed.emit()


func release_virtual_right_click(router: Node, cancel: bool = false) -> void:
	if router._joy_emulated_right_lt:
		router._joy_emulated_right_lt = false
		_release_modal_button(router, MOUSE_BUTTON_RIGHT, cancel)
	if router._joy_virtual_right_held:
		router._joy_virtual_right_held = false
		router.right_pressed = false


func reset_controls(router: Node, hide_cursor: bool) -> void:
	if router.active_joypad_id >= 0 and not router._is_headless_runtime():
		Input.stop_joy_vibration(router.active_joypad_id)
	_cancel_emulated_clicks(router)
	router._joy_held_buttons.clear()
	router._joy_dpad_held.clear()
	router._joy_shoulder_held.clear()
	router._joy_axis_x = 0.0
	router._joy_axis_y = 0.0
	router._joy_stick_dir = Vector2i.ZERO
	router.logical_joy_dir = Vector2i.ZERO
	router._joy_ok_btn_held = false
	router._joy_rt_fast_forward_held = false
	router._hold_joy_ok = false
	var had_virtual_pointer: bool = router._joy_cursor_pointer_click or router._joy_virtual_left_held or router._joy_virtual_right_held
	router._joy_cursor_pointer_click = false
	if router._joy_virtual_left_held:
		router._joy_virtual_left_held = false
		router.pointer_pressed = false
	router._joy_virtual_left_rt = false
	router._joy_virtual_left_r3 = false
	if router._joy_virtual_right_held:
		router._joy_virtual_right_held = false
		router.right_pressed = false
	if had_virtual_pointer:
		router._click_latch = false
		router._right_click_latch = false
	reset_dir_repeat()
	reset_shoulder_repeat()
	reset_triggers()
	router._joy_right_axis = Vector2.ZERO
	router._joy_cursor_velocity = Vector2.ZERO
	if hide_cursor:
		hide_virtual_cursor(router)


func activate_device(router: Node, device: int) -> void:
	if device < 0:
		return
	connected_ids[device] = true
	if router.active_joypad_id != device:
		if router.active_joypad_id >= 0:
			reset_controls(router, false)
		router.active_joypad_id = device


func recompute_shoulder_repeat(shoulder_held: Dictionary) -> void:
	var lb := shoulder_held.has(JOY_BUTTON_LEFT_SHOULDER)
	var rb := shoulder_held.has(JOY_BUTTON_RIGHT_SHOULDER)
	var next_dir := (-1 if lb else 0) + (1 if rb else 0)
	if next_dir != shoulder_dir:
		shoulder_dir = next_dir
		shoulder_hold_sec = 0.0
		shoulder_repeat_accum = 0.0
		shoulder_repeating = false


func recompute_logical_dir(router: Node, emit_on_change: bool) -> void:
	var next_dir := compute_dpad_socd_dir(router._joy_dpad_held) if not router._joy_dpad_held.is_empty() else (router._joy_stick_dir as Vector2i)
	if next_dir == router.logical_joy_dir:
		return
	var prev_dir: Vector2i = router.logical_joy_dir
	router.logical_joy_dir = next_dir
	reset_dir_repeat()
	if emit_on_change and next_dir != Vector2i.ZERO:
		if next_dir.x != 0 and next_dir.x != prev_dir.x:
			router.move_pressed.emit(next_dir.x, 0)
		if next_dir.y != 0 and next_dir.y != prev_dir.y:
			router.move_pressed.emit(0, next_dir.y)


func emit_wheel_page(router: Node, direction: int) -> void:
	if direction == 0:
		return
	if not router.modal_open_hint:
		if direction < 0:
			router._wheel_bits |= _MASK_UP
			router._wheel_dir = clampi(router._wheel_dir + 1, -12, 12)
		else:
			router._wheel_bits |= _MASK_DOWN
			router._wheel_dir = clampi(router._wheel_dir - 1, -12, 12)
		router.trigger_wheel_pulse(direction)
	router.wheel_pressed.emit(direction)


func _emit_logical_dir_repeat(router: Node) -> void:
	var dir: Vector2i = router.logical_joy_dir
	if dir == Vector2i.ZERO:
		return
	if dir.x != 0 and dir.y == 0:
		router.move_pressed.emit(dir.x, 0)
	elif dir.y != 0 and dir.x == 0:
		router.move_pressed.emit(0, dir.y)
	else:
		router.move_pressed.emit(dir.x, dir.y)


func on_trigger_edge(router: Node, trig_idx: int, pressed: bool, device: int) -> bool:
	if pressed:
		router.last_input_source = "joypad"
		router._set_touch_mode(false)
		router.reset_double_tap_state()
		router.joy_activity.emit(device)
		if trig_idx == 1:
			if router.virtual_cursor_visible:
				press_virtual_left_click(router, "rt")
				return true
			if not router.modal_open_hint:
				router._joy_cursor_pointer_click = false
				router._joy_rt_fast_forward_held = true
				router._sync_hold_joy_ok()
				return true
			return false
		if router.virtual_cursor_visible:
			press_virtual_right_click(router)
			return true
		if router.modal_open_hint:
			router._joy_cursor_pointer_click = false
			router.wheel_pressed.emit(-1)
			return true
		return false
	if trig_idx == 1:
		if router._joy_virtual_left_rt or router._joy_emulated_left_rt:
			release_virtual_left_click(router, "rt")
		if router._joy_rt_fast_forward_held:
			router._joy_rt_fast_forward_held = false
			router._sync_hold_joy_ok()
			if router._action_entry_suppressed:
				router._click_latch = false
				router.release_action_suppression_if_free()
	else:
		if router._joy_virtual_right_held or router._joy_emulated_right_lt:
			release_virtual_right_click(router)
	return false


func update_trigger(router: Node, trig_idx: int, raw_value: float, device: int) -> bool:
	var val := clampf(raw_value, 0.0, 1.0)
	var trig: Dictionary = triggers[trig_idx]
	trig["raw"] = val
	if router._is_android_platform():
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
				var now: int = router._now_msec()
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
		return on_trigger_edge(router, trig_idx, next_pressed, device)
	return false


func step_android_trigger_stuck(router: Node, delta: float) -> void:
	if not router._is_android_platform():
		return
	var now: int = router._now_msec()
	for trig_idx in range(2):
		var trig: Dictionary = triggers[trig_idx]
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
				on_trigger_edge(router, trig_idx, false, router.active_joypad_id)


func _step_repeat_channel(delta: float, is_shoulder: bool, router: Node) -> void:
	var remaining := delta
	var emitted := 0
	while remaining > 0.0 and emitted < 8:
		var repeating := shoulder_repeating if is_shoulder else dir_repeating
		var hold_sec := shoulder_hold_sec if is_shoulder else dir_hold_sec
		var accum := shoulder_repeat_accum if is_shoulder else dir_repeat_accum
		if not repeating:
			var need := JOY_REPEAT_INITIAL_DELAY_SEC - hold_sec
			if remaining + 1e-6 < need:
				hold_sec += remaining
				if is_shoulder:
					shoulder_hold_sec = hold_sec
				else:
					dir_hold_sec = hold_sec
				break
			var step_dt := maxf(0.0, need)
			hold_sec += step_dt
			remaining -= step_dt
			repeating = true
			accum = 0.0
		else:
			var interval := JOY_REPEAT_FAST_INTERVAL_SEC if hold_sec >= JOY_REPEAT_FAST_AFTER_SEC else JOY_REPEAT_INTERVAL_SEC
			var need := interval - accum
			if remaining + 1e-6 < need:
				hold_sec += remaining
				accum += remaining
				if is_shoulder:
					shoulder_hold_sec = hold_sec
					shoulder_repeat_accum = accum
				else:
					dir_hold_sec = hold_sec
					dir_repeat_accum = accum
				break
			var step_dt := maxf(0.0, need)
			hold_sec += step_dt
			remaining -= step_dt
			accum = 0.0
		if is_shoulder:
			shoulder_hold_sec = hold_sec
			shoulder_repeat_accum = accum
			shoulder_repeating = repeating
			emit_wheel_page(router, shoulder_dir)
		else:
			dir_hold_sec = hold_sec
			dir_repeat_accum = accum
			dir_repeating = repeating
			_emit_logical_dir_repeat(router)
		emitted += 1


func step_repeat(router: Node, delta: float) -> void:
	if router.input_blocked or delta <= 0.0:
		return
	step_android_trigger_stuck(router, delta)
	if router.logical_joy_dir != Vector2i.ZERO:
		_step_repeat_channel(delta, false, router)
	if shoulder_dir != 0:
		_step_repeat_channel(delta, true, router)


func step_virtual_cursor(router: Node, delta: float) -> void:
	if router.input_blocked or delta <= 0.0:
		return
	var vel := compute_virtual_cursor_velocity(router._joy_right_axis, router.virtual_cursor_sensitivity)
	router._joy_cursor_velocity = vel
	if vel != Vector2.ZERO:
		wake_virtual_cursor(router)
		var cur_pos: Vector2 = router.virtual_cursor_position
		var next_pos := clamp_virtual_cursor_pos(cur_pos + vel * delta)
		var moved_delta := next_pos - cur_pos
		router.virtual_cursor_position = next_pos
		if not router.modal_open_hint:
			router.hover_position = next_pos
			router.mouse_seen = true
			if moved_delta.length_squared() > 0.0:
				router.hover_updates += 1
				router.hover_changed.emit(router.hover_position)
		else:
			router.hover_position = next_pos
			router.mouse_seen = true
			var mm := InputEventMouseMotion.new()
			mm.position = next_pos
			mm.global_position = next_pos
			mm.relative = moved_delta
			var btn_mask := 0
			if router._joy_emulated_left_rt or router._joy_emulated_left_r3:
				btn_mask |= MOUSE_BUTTON_MASK_LEFT
			if router._joy_emulated_right_lt:
				btn_mask |= MOUSE_BUTTON_MASK_RIGHT
			mm.button_mask = btn_mask
			push_emulated_modal_event(router, mm)
		var pressed: bool = router._joy_virtual_left_held or router._joy_emulated_left_rt or router._joy_emulated_left_r3
		router.virtual_cursor_updated.emit(router.virtual_cursor_position, true, 1.0, pressed)
		return
	if not router.virtual_cursor_visible:
		return
	if router._joy_virtual_left_held or router._joy_virtual_right_held or router._joy_emulated_left_rt or router._joy_emulated_left_r3 or router._joy_emulated_right_lt:
		reset_cursor_fade()
		router.virtual_cursor_alpha = 1.0
		return
	if not cursor_fading_out:
		cursor_idle_sec += delta
		if cursor_idle_sec + 1e-6 >= JOY_CURSOR_IDLE_HIDE_SEC:
			cursor_fading_out = true
			cursor_fade_elapsed = maxf(0.0, cursor_idle_sec - JOY_CURSOR_IDLE_HIDE_SEC)
			if cursor_fade_elapsed + 1e-6 >= JOY_CURSOR_FADE_OUT_SEC:
				hide_virtual_cursor(router)
			else:
				router.virtual_cursor_alpha = clampf(1.0 - (cursor_fade_elapsed / JOY_CURSOR_FADE_OUT_SEC), 0.0, 1.0)
				router.virtual_cursor_updated.emit(router.virtual_cursor_position, true, router.virtual_cursor_alpha, false)
	else:
		cursor_fade_elapsed += delta
		if cursor_fade_elapsed + 1e-6 >= JOY_CURSOR_FADE_OUT_SEC:
			hide_virtual_cursor(router)
		else:
			router.virtual_cursor_alpha = clampf(1.0 - (cursor_fade_elapsed / JOY_CURSOR_FADE_OUT_SEC), 0.0, 1.0)
			router.virtual_cursor_updated.emit(router.virtual_cursor_position, true, router.virtual_cursor_alpha, false)


func handle_blocked_joypad_button(router: Node, jb: InputEventJoypadButton) -> void:
	if jb.pressed:
		return
	if router.active_joypad_id >= 0 and jb.device != router.active_joypad_id:
		return
	router._joy_held_buttons.erase(jb.button_index)
	if jb.button_index in [JOY_BUTTON_DPAD_UP, JOY_BUTTON_DPAD_DOWN, JOY_BUTTON_DPAD_LEFT, JOY_BUTTON_DPAD_RIGHT]:
		router._joy_dpad_held.erase(jb.button_index)
		recompute_logical_dir(router, false)
	elif jb.button_index in [JOY_BUTTON_LEFT_SHOULDER, JOY_BUTTON_RIGHT_SHOULDER]:
		router._joy_shoulder_held.erase(jb.button_index)
		recompute_shoulder_repeat(router._joy_shoulder_held)
	elif jb.button_index == router.joy_confirm_button() or jb.button_index in [JOY_BUTTON_A, JOY_BUTTON_B]:
		if jb.button_index == router.joy_confirm_button():
			router._joy_ok_btn_held = false
			router._sync_hold_joy_ok()
			if router._action_entry_suppressed:
				router._click_latch = false
				router.release_action_suppression_if_free()
	elif jb.button_index == JOY_BUTTON_RIGHT_STICK:
		release_virtual_left_click(router, "r3")


func handle_blocked_joypad_motion(router: Node, jm: InputEventJoypadMotion) -> void:
	if router.active_joypad_id >= 0 and jm.device != router.active_joypad_id:
		return
	if jm.axis == JOY_AXIS_TRIGGER_LEFT or jm.axis == JOY_AXIS_TRIGGER_RIGHT:
		var trig_idx := 0 if jm.axis == JOY_AXIS_TRIGGER_LEFT else 1
		var st: Dictionary = triggers[trig_idx]
		var raw_val := clampf(jm.axis_value, 0.0, 1.0)
		st["raw"] = raw_val
		var release_th: float = JOY_TRIGGER_ANDROID_OFF if bool(st["elevated"]) else JOY_TRIGGER_OFF
		if bool(st["pressed"]) and raw_val <= release_th:
			st["pressed"] = false
			if trig_idx == 1:
				router._joy_rt_fast_forward_held = false
				router._sync_hold_joy_ok()
				release_virtual_left_click(router, "rt")
			else:
				release_virtual_right_click(router)
	elif jm.axis == JOY_AXIS_LEFT_X or jm.axis == JOY_AXIS_LEFT_Y:
		var enter_th := JOY_STICK_MAP_ENTER if router.joy_map_move_hint else JOY_STICK_ENTER
		var exit_th := JOY_STICK_MAP_EXIT if router.joy_map_move_hint else JOY_STICK_EXIT
		if absf(jm.axis_value) < exit_th:
			if jm.axis == JOY_AXIS_LEFT_X:
				router._joy_axis_x = 0.0
			else:
				router._joy_axis_y = 0.0
			router._joy_stick_dir = resolve_left_stick_dir(router._joy_axis_x, router._joy_axis_y, router._joy_stick_dir, enter_th, exit_th)
			recompute_logical_dir(router, false)
	elif jm.axis == JOY_AXIS_RIGHT_X or jm.axis == JOY_AXIS_RIGHT_Y:
		if absf(jm.axis_value) <= JOY_CURSOR_INNER_DEADZONE:
			if jm.axis == JOY_AXIS_RIGHT_X:
				router._joy_right_axis.x = 0.0
			else:
				router._joy_right_axis.y = 0.0
			if router._joy_right_axis.length() <= JOY_CURSOR_INNER_DEADZONE:
				router._joy_right_axis = Vector2.ZERO
			router._joy_cursor_velocity = compute_virtual_cursor_velocity(router._joy_right_axis, router.virtual_cursor_sensitivity)


func handle_joypad_button(router: Node, jb: InputEventJoypadButton) -> bool:
	var confirm_btn: int = router.joy_confirm_button()
	var cancel_btn: int = router.joy_cancel_button()
	if not jb.pressed:
		if router.active_joypad_id >= 0 and jb.device != router.active_joypad_id:
			return false
		router._joy_held_buttons.erase(jb.button_index)
		if jb.button_index in [JOY_BUTTON_DPAD_UP, JOY_BUTTON_DPAD_DOWN, JOY_BUTTON_DPAD_LEFT, JOY_BUTTON_DPAD_RIGHT]:
			router._joy_dpad_held.erase(jb.button_index)
			recompute_logical_dir(router, true)
		elif jb.button_index in [JOY_BUTTON_LEFT_SHOULDER, JOY_BUTTON_RIGHT_SHOULDER]:
			router._joy_shoulder_held.erase(jb.button_index)
			recompute_shoulder_repeat(router._joy_shoulder_held)
		elif jb.button_index == confirm_btn:
			router._joy_ok_btn_held = false
			router._sync_hold_joy_ok()
			if router._action_entry_suppressed:
				router._click_latch = false
				router.release_action_suppression_if_free()
		elif jb.button_index == JOY_BUTTON_RIGHT_STICK:
			release_virtual_left_click(router, "r3")
		return false
	activate_device(router, jb.device)
	router.last_input_source = "joypad"
	router.joy_activity.emit(jb.device)
	router._set_touch_mode(false)
	router.reset_double_tap_state()
	if jb.button_index == confirm_btn:
		router._joy_cursor_pointer_click = false
		if router.modal_open_hint:
			return false
		router._joy_held_buttons[confirm_btn] = true
		router._joy_ok_btn_held = true
		router._sync_hold_joy_ok()
		router.action_pressed.emit()
		return true
	if jb.button_index == cancel_btn:
		router._joy_cursor_pointer_click = false
		router.record_joy_cancel_timestamp()
		if not router.modal_open_hint:
			router._joy_held_buttons[cancel_btn] = true
		router.cancel_pressed.emit()
		return true
	match jb.button_index:
		JOY_BUTTON_DPAD_UP, JOY_BUTTON_DPAD_DOWN, JOY_BUTTON_DPAD_LEFT, JOY_BUTTON_DPAD_RIGHT:
			router._joy_cursor_pointer_click = false
			router._joy_dpad_held[jb.button_index] = true
			if not router.modal_open_hint:
				router._joy_held_buttons[jb.button_index] = true
			recompute_logical_dir(router, true)
			return not router.modal_open_hint
		JOY_BUTTON_LEFT_SHOULDER:
			router._joy_cursor_pointer_click = false
			router._joy_shoulder_held[JOY_BUTTON_LEFT_SHOULDER] = true
			recompute_shoulder_repeat(router._joy_shoulder_held)
			emit_wheel_page(router, -1)
			return true
		JOY_BUTTON_RIGHT_SHOULDER:
			router._joy_cursor_pointer_click = false
			router._joy_shoulder_held[JOY_BUTTON_RIGHT_SHOULDER] = true
			recompute_shoulder_repeat(router._joy_shoulder_held)
			emit_wheel_page(router, 1)
			return true
		JOY_BUTTON_Y:
			router._joy_cursor_pointer_click = false
			router.joy_backlog_toggled.emit()
			return true
		JOY_BUTTON_X:
			router._joy_cursor_pointer_click = false
			if router.modal_open_hint:
				return true
			router.joy_cg_hide_toggled.emit()
			return true
		JOY_BUTTON_START:
			router._joy_cursor_pointer_click = false
			router.joy_drawer_toggled.emit()
			return true
		JOY_BUTTON_BACK:
			router._joy_cursor_pointer_click = false
			router.joy_audio_settings_toggled.emit()
			return true
		JOY_BUTTON_LEFT_STICK:
			router._joy_cursor_pointer_click = false
			router.joy_mute_toggled.emit()
			return true
		JOY_BUTTON_RIGHT_STICK:
			if router.virtual_cursor_visible:
				press_virtual_left_click(router, "r3")
				return true
			return false
		_:
			return false


func handle_joypad_motion(router: Node, jm: InputEventJoypadMotion) -> bool:
	if jm.axis not in [
		JOY_AXIS_LEFT_X,
		JOY_AXIS_LEFT_Y,
		JOY_AXIS_RIGHT_X,
		JOY_AXIS_RIGHT_Y,
		JOY_AXIS_TRIGGER_LEFT,
		JOY_AXIS_TRIGGER_RIGHT,
	]:
		return false
	if jm.device != router.active_joypad_id:
		if router._is_android_platform() and jm.axis in [JOY_AXIS_TRIGGER_LEFT, JOY_AXIS_TRIGGER_RIGHT] \
				and absf(jm.axis_value) >= JOY_TRIGGER_ANDROID_STUCK_MIN and absf(jm.axis_value) <= JOY_TRIGGER_ANDROID_STUCK_MAX:
			return false
		if absf(jm.axis_value) <= JOY_TAKEOVER_THRESHOLD:
			return false
		activate_device(router, jm.device)
	match jm.axis:
		JOY_AXIS_LEFT_X, JOY_AXIS_LEFT_Y:
			if jm.axis == JOY_AXIS_LEFT_X:
				router._joy_axis_x = jm.axis_value
			else:
				router._joy_axis_y = jm.axis_value
			var enter_th := JOY_STICK_MAP_ENTER if router.joy_map_move_hint else JOY_STICK_ENTER
			var exit_th := JOY_STICK_MAP_EXIT if router.joy_map_move_hint else JOY_STICK_EXIT
			var next_stick := resolve_left_stick_dir(router._joy_axis_x, router._joy_axis_y, router._joy_stick_dir, enter_th, exit_th)
			if next_stick == router._joy_stick_dir:
				return false
			router._joy_stick_dir = next_stick
			if not router._joy_dpad_held.is_empty():
				return false
			if next_stick != Vector2i.ZERO:
				router.last_input_source = "joypad"
				router._set_touch_mode(false)
				router.reset_double_tap_state()
				router._joy_cursor_pointer_click = false
				router.joy_activity.emit(jm.device)
			recompute_logical_dir(router, true)
			return next_stick != Vector2i.ZERO and not router.modal_open_hint
		JOY_AXIS_RIGHT_X, JOY_AXIS_RIGHT_Y:
			if jm.axis == JOY_AXIS_RIGHT_X:
				router._joy_right_axis.x = jm.axis_value
			else:
				router._joy_right_axis.y = jm.axis_value
			router._joy_cursor_velocity = compute_virtual_cursor_velocity(router._joy_right_axis, router.virtual_cursor_sensitivity)
			if router._joy_cursor_velocity != Vector2.ZERO:
				router.last_input_source = "joypad"
				router._set_touch_mode(false)
				router.reset_double_tap_state()
				router.joy_activity.emit(jm.device)
				wake_virtual_cursor(router)
				return true
			return false
		JOY_AXIS_TRIGGER_LEFT:
			return update_trigger(router, 0, jm.axis_value, jm.device)
		JOY_AXIS_TRIGGER_RIGHT:
			return update_trigger(router, 1, jm.axis_value, jm.device)
		_:
			return false


func connected_joypad_ids() -> Array[int]:
	var frame := Engine.get_process_frames()
	if frame != connected_frame:
		connected_frame = frame
		connected_snapshot = Input.get_connected_joypads()
	return connected_snapshot


func release_stale_buttons(device_id: int, held: Dictionary) -> bool:
	var changed := false
	release_scratch.clear()
	for btn_raw in held:
		if not Input.is_joy_button_pressed(device_id, int(btn_raw)):
			release_scratch.append(btn_raw)
	for btn_raw in release_scratch:
		held.erase(btn_raw)
		changed = true
	return changed


func reconcile_joypad_held_state(router: Node, force: bool = false) -> void:
	if not force:
		var frame := Engine.get_process_frames()
		if frame == router._last_joy_reconcile_frame:
			return
		router._last_joy_reconcile_frame = frame
	var active_id: int = router.active_joypad_id
	if active_id < 0:
		if router.has_joypad_button_held() \
				or router.logical_joy_dir != Vector2i.ZERO \
				or router._joy_cursor_velocity != Vector2.ZERO \
				or router.virtual_cursor_visible:
			reset_controls(router, true)
		return
	if not connected_joypad_ids().has(active_id):
		connected_ids.erase(active_id)
		reset_controls(router, true)
		router.active_joypad_id = -1
		return
	release_stale_buttons(active_id, router._joy_held_buttons)
	if release_stale_buttons(active_id, router._joy_dpad_held):
		recompute_logical_dir(router, false)
	if release_stale_buttons(active_id, router._joy_shoulder_held):
		recompute_shoulder_repeat(router._joy_shoulder_held)
	if router._joy_ok_btn_held and not Input.is_joy_button_pressed(active_id, router.joy_confirm_button()):
		router._joy_ok_btn_held = false
		router._sync_hold_joy_ok()
	if (router._joy_virtual_left_r3 or router._joy_emulated_left_r3) and not Input.is_joy_button_pressed(active_id, JOY_BUTTON_RIGHT_STICK):
		release_virtual_left_click(router, "r3")
	for trig_idx in [0, 1]:
		var st: Dictionary = triggers[trig_idx]
		if bool(st["pressed"]):
			var axis := JOY_AXIS_TRIGGER_LEFT if trig_idx == 0 else JOY_AXIS_TRIGGER_RIGHT
			var raw_val := clampf(Input.get_joy_axis(active_id, axis), 0.0, 1.0)
			var release_th: float = JOY_TRIGGER_ANDROID_OFF if bool(st["elevated"]) else JOY_TRIGGER_OFF
			if raw_val <= release_th:
				st["pressed"] = false
				st["raw"] = raw_val
				if trig_idx == 1:
					router._joy_rt_fast_forward_held = false
					router._sync_hold_joy_ok()
					release_virtual_left_click(router, "rt")
				else:
					release_virtual_right_click(router)
	router._joy_axis_x = Input.get_joy_axis(active_id, JOY_AXIS_LEFT_X)
	router._joy_axis_y = Input.get_joy_axis(active_id, JOY_AXIS_LEFT_Y)
	var enter_th := JOY_STICK_MAP_ENTER if router.joy_map_move_hint else JOY_STICK_ENTER
	var exit_th := JOY_STICK_MAP_EXIT if router.joy_map_move_hint else JOY_STICK_EXIT
	var next_stick := resolve_left_stick_dir(router._joy_axis_x, router._joy_axis_y, router._joy_stick_dir, enter_th, exit_th)
	if next_stick != router._joy_stick_dir:
		router._joy_stick_dir = next_stick
		recompute_logical_dir(router, false)
	router._joy_right_axis = Vector2(
		Input.get_joy_axis(active_id, JOY_AXIS_RIGHT_X),
		Input.get_joy_axis(active_id, JOY_AXIS_RIGHT_Y)
	)
	if router._joy_right_axis.length() <= JOY_CURSOR_INNER_DEADZONE:
		router._joy_right_axis = Vector2.ZERO
	router._joy_cursor_velocity = compute_virtual_cursor_velocity(router._joy_right_axis, router.virtual_cursor_sensitivity)

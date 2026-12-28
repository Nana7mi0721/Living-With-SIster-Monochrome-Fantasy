class_name TouchSessionTracker
extends RefCounted
## Embedded touch session model and cohesive touch-gesture helpers for InputRouter.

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
const TOUCH_POINTER_HOLD_DELAY_FRAMES := 12
const TOUCH_HOLD_CANCEL_DIST := 32.0
const TOUCH_ORPHAN_TIMEOUT_MS := 15000
const TOUCH_HOLD_ORPHAN_TIMEOUT_MS := 30000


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

	func release_finger(index: int) -> bool:
		if not points.has(index):
			return false
		points.erase(index)
		if points.is_empty():
			reset()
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


static func is_double_tap_hit(last_ms: int, last_pos: Vector2, now_ms: int, clamped: Vector2) -> bool:
	return last_ms >= 0 \
		and (now_ms - last_ms) <= TOUCH_DOUBLE_TAP_MAX_MS \
		and clamped.distance_to(last_pos) <= TOUCH_DOUBLE_TAP_MAX_DIST


static func step_pointer_hold(session: TouchSession, eligible: bool, hold_steady: bool) -> bool:
	if not eligible or not hold_steady or session.is_confirm_held():
		session.cancel_pointer_hold()
		return false
	if session.is_pointer_held():
		return false
	session.pointer_hold_frames += 1
	if session.pointer_hold_frames >= TOUCH_POINTER_HOLD_DELAY_FRAMES:
		session.phase = TouchSession.Phase.POINTER_HOLD
		return true
	return false


static func handle_blocked_release(session: TouchSession, st: InputEventScreenTouch, logical_rect: Rect2, now_ms: int) -> bool:
	if st.pressed:
		return false
	if st.canceled:
		return true
	var clamped := st.position.clamp(Vector2.ZERO, logical_rect.size)
	session.release_point(st.index, clamped, now_ms)
	return not session.has_active_points()


static func classify_release_tap(session: TouchSession, sidebar_open: bool) -> StringName:
	if sidebar_open or session.phase != TouchSession.Phase.TRACKING:
		return &""
	if session.max_fingers == 1 and session.peak_dist < TOUCH_TAP_MAX_DIST:
		return &"single_tap"
	if session.max_fingers == 2 and session.peak_dist < TOUCH_TWO_FINGER_MAX_DIST:
		return &"two_finger_tap"
	return &""


## Evaluate two-finger vertical swipe or pinch-in. Sets phase to CONSUMED when matched.
static func evaluate_two_finger_gesture(session: TouchSession, now_ms: int, sidebar_open: bool) -> StringName:
	if session.points.size() != 2 or session.phase != TouchSession.Phase.TRACKING:
		return &""
	var entries: Array = session.points.values()
	var p0: TouchPoint = entries[0]
	var p1: TouchPoint = entries[1]
	var d0: Vector2 = p0.pos - p0.start
	var d1: Vector2 = p1.pos - p1.start
	if d0.y >= TOUCH_TWO_FINGER_SWIPE_MIN_DY and d1.y >= TOUCH_TWO_FINGER_SWIPE_MIN_DY \
			and absf(d0.y) > absf(d0.x) * 1.25 and absf(d1.y) > absf(d1.x) * 1.25:
		session.phase = TouchSession.Phase.CONSUMED
		return &"sidebar_open"
	if d0.y <= -TOUCH_TWO_FINGER_SWIPE_MIN_DY and d1.y <= -TOUCH_TWO_FINGER_SWIPE_MIN_DY \
			and absf(d0.y) > absf(d0.x) * 1.25 and absf(d1.y) > absf(d1.x) * 1.25:
		session.phase = TouchSession.Phase.CONSUMED
		return &"sidebar_close" if sidebar_open else &"ui_hide"
	if not sidebar_open \
			and session.two_finger_start_dist >= TOUCH_PINCH_MIN_START_DIST \
			and session.two_finger_start_ms >= 0 \
			and (now_ms - session.two_finger_start_ms) <= TOUCH_PINCH_MAX_MS:
		var cur_dist := p0.pos.distance_to(p1.pos)
		if cur_dist <= session.two_finger_start_dist * TOUCH_PINCH_IN_MAX_RATIO:
			session.phase = TouchSession.Phase.CONSUMED
			return &"ui_hide"
	return &""


static func evaluate_sidebar_swipe_left(session: TouchSession, pt: TouchPoint, clamped: Vector2, sidebar_open: bool) -> bool:
	if not sidebar_open or session.phase != TouchSession.Phase.TRACKING:
		return false
	var dx := clamped.x - pt.start.x
	var dy := clamped.y - pt.start.y
	if dx <= -TOUCH_SWIPE_MIN_DX and absf(dx) > absf(dy) * 1.25:
		session.phase = TouchSession.Phase.CONSUMED
		return true
	return false


## Accumulate vertical drag distance and return signed wheel step count (+up, -down).
static func consume_scroll_steps(session: TouchSession, pt: TouchPoint) -> int:
	var step_dy := pt.pos.y - pt.prev_pos.y
	session.scroll_accum += step_dy
	if absf(session.scroll_accum) < TOUCH_WHEEL_STEP_PX:
		return 0
	session.phase = TouchSession.Phase.DRAGGING
	var steps := 0
	while session.scroll_accum <= -TOUCH_WHEEL_STEP_PX:
		session.scroll_accum += TOUCH_WHEEL_STEP_PX
		steps -= 1
	while session.scroll_accum >= TOUCH_WHEEL_STEP_PX:
		session.scroll_accum -= TOUCH_WHEEL_STEP_PX
		steps += 1
	return steps


## Evict stale touch points and return true when the session has become empty.
static func reconcile_stale_points(session: TouchSession, now_ms: int) -> bool:
	if not session.has_active_points():
		return false
	var timeout_ms := TOUCH_HOLD_ORPHAN_TIMEOUT_MS if session.is_hold_phase() else TOUCH_ORPHAN_TIMEOUT_MS
	var stale: Array = []
	for idx in session.points.keys():
		var pt: TouchPoint = session.points[idx]
		if now_ms - pt.updated_ms > timeout_ms:
			stale.append(idx)
	for idx in stale:
		session.points.erase(idx)
	if not stale.is_empty():
		session.max_fingers = maxi(session.max_fingers, 3) if session.has_active_points() else 0
	return not session.has_active_points()

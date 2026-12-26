extends Node
## The router is the only place input is classified.
## Asserts right-click == cancel, the wheel pages, and a resting mouse never steals the
## hover cursor from the keyboard (DECISIONS D-09).

var _router: InputRouter
var _action := 0
var _cancel := 0
var _wheel: Array[int] = []
var _moves: Array[Vector2i] = []
var _hovers := 0


func _ready() -> void:
	if get_meta("_unified_runner", false):
		return
	var ok: bool = await run_suite()
	get_tree().quit(0 if ok else 1)


func run_suite() -> bool:
	print("INPUT_ROUTER_TEST_START")
	var failures: Array[String] = []
	_router = InputRouter.new()
	add_child(_router)
	_router.action_pressed.connect(func() -> void: _action += 1)
	_router.cancel_pressed.connect(func() -> void: _cancel += 1)
	_router.wheel_pressed.connect(func(direction: int) -> void: _wheel.append(direction))
	_router.move_pressed.connect(func(dx: int, dy: int) -> void: _moves.append(Vector2i(dx, dy)))
	_router.hover_changed.connect(func(_p: Vector2) -> void: _hovers += 1)

	# 1. A keyboard press is classified as action and records "keyboard".
	_router.handle_event(_key(KEY_Z))
	if _action != 1:
		failures.append("KEY_Z should emit action_pressed (got %d)" % _action)
	if _router.last_input_source != "keyboard":
		failures.append("KEY_Z should set last_input_source=keyboard (got %s)" % _router.last_input_source)

	# 2. A resting mouse -- no motion event -- must not touch the hover cursor.
	var hovers_before := _hovers
	if _router.hover_updates != 0:
		failures.append("hover_updates should stay 0 without mouse motion (got %d)" % _router.hover_updates)
	if _router.mouse_seen:
		failures.append("mouse_seen should stay false before any mouse event")
	if _hovers != hovers_before:
		failures.append("hover signal fired without motion")

	# 3. Right click is cancel, not action.
	var actions_before := _action
	_router.handle_event(_mouse(MOUSE_BUTTON_RIGHT))
	if _cancel != 1:
		failures.append("right click should emit cancel_pressed (got %d)" % _cancel)
	if _action != actions_before:
		failures.append("right click must not emit action_pressed")

	# 3b. Right and middle presses expose held state for opcode 124 fields 8/9; releases clear it.
	if not _router.right_pressed:
		failures.append("right press should latch right_pressed")
	var right_release := _mouse(MOUSE_BUTTON_RIGHT)
	right_release.pressed = false
	_router.handle_event(right_release)
	if _router.right_pressed:
		failures.append("right release should clear right_pressed")
	_router.handle_event(_mouse(MOUSE_BUTTON_MIDDLE))
	if not _router.middle_pressed:
		failures.append("middle press should latch middle_pressed")
	var middle_release := _mouse(MOUSE_BUTTON_MIDDLE)
	middle_release.pressed = false
	_router.handle_event(middle_release)
	if _router.middle_pressed:
		failures.append("middle release should clear middle_pressed")

	# 4. Left click is action; the wheel pages up/down.
	_router.handle_event(_mouse(MOUSE_BUTTON_LEFT))
	if _action != actions_before + 1:
		failures.append("left click should emit action_pressed")
	_router.handle_event(_mouse(MOUSE_BUTTON_WHEEL_UP))
	_router.handle_event(_mouse(MOUSE_BUTTON_WHEEL_DOWN))
	if _wheel != [-1, 1]:
		failures.append("wheel should emit [-1, 1] (got %s)" % str(_wheel))

	# 5. Escape is cancel on the keyboard path.
	_router.handle_event(_key(KEY_ESCAPE))
	if _cancel != 2:
		failures.append("ESC should emit cancel_pressed (got %d)" % _cancel)

	# 6. Arrows become movement, and a real motion event finally moves the hover.
	_router.handle_event(_key(KEY_LEFT))
	if not _moves.has(Vector2i(-1, 0)):
		failures.append("KEY_LEFT should emit move(-1, 0) (got %s)" % str(_moves))
	var motion := InputEventMouseMotion.new()
	motion.position = Vector2(320, 240)
	_router.handle_event(motion)
	if _router.hover_updates != 1:
		failures.append("one motion event should count exactly one hover update (got %d)" % _router.hover_updates)
	if _router.last_input_source != "mouse":
		failures.append("motion should set last_input_source=mouse")
	if not _router.mouse_seen:
		failures.append("motion should set mouse_seen")
	if _hovers != hovers_before + 1:
		failures.append("motion should emit hover_changed once")

	# 7. Key code mapping lives in C# (core_cs/KeyCodes.cs); VmController.KeyCodeForPoll is
	# the only copy the GDScript layer sees.
	var bridge := VmController.new()
	if bridge.KeyCodeForPoll(0, InputRouter.MASK_OK, 0, 0) != 10:
		failures.append("MASK_OK should map to key code 10")
	if bridge.KeyCodeForPoll(0, InputRouter.MASK_CANCEL, 0, 0) != 11:
		failures.append("MASK_CANCEL should map to key code 11")
	if bridge.KeyCodeForPoll(0, InputRouter.MASK_UP | InputRouter.MASK_RIGHT, 0, 0) != 9:
		failures.append("up+right should map to key code 9")
	if bridge.KeyCodeForPoll(0, 0, 0, 0) != 0:
		failures.append("empty mask should map to key code 0")

	# 8. A wheel notch is a one-frame press: 123 polls see MASK_UP plus the signed notch,
	# and both latches expire with the frame that saw them.
	_router.clear_frame_latches()
	_router.handle_event(_mouse(MOUSE_BUTTON_WHEEL_UP))
	if (_router.held_mask() & InputRouter.MASK_UP) == 0:
		failures.append("a wheel-up notch should press MASK_UP for one frame")
	if _router.wheel_notch() != 1:
		failures.append("wheel up should be notch +1 (got %d)" % _router.wheel_notch())
	if bridge.KeyCodeForPoll(771, _router.held_mask(), 0, _router.wheel_notch()) != 1:
		failures.append("mask 771 should answer with the signed notch")
	_router.clear_frame_latches()
	if _router.wheel_notch() != 0 or (_router.held_mask() & InputRouter.MASK_UP) != 0:
		failures.append("wheel latches must expire after one frame")
	_router.handle_event(_mouse(MOUSE_BUTTON_WHEEL_DOWN))
	if _router.wheel_notch() != -1:
		failures.append("wheel down should be notch -1 (got %d)" % _router.wheel_notch())
	_router.clear_frame_latches()

	# 9. Held left button keeps MASK_OK set across clear_frame_latches() until release,
	# while suppressing entry still blocks OK until release or clear_suppression().
	_router.handle_event(_mouse(MOUSE_BUTTON_LEFT))
	if (_router.held_mask() & InputRouter.MASK_OK) == 0:
		failures.append("left click should latch MASK_OK for the VM")
	_router.clear_frame_latches()
	if (_router.held_mask() & InputRouter.MASK_OK) == 0:
		failures.append("held left button must keep MASK_OK set across frames")
	var left_release := _mouse(MOUSE_BUTTON_LEFT)
	left_release.pressed = false
	_router.handle_event(left_release)
	_router.clear_frame_latches()
	if (_router.held_mask() & InputRouter.MASK_OK) != 0:
		failures.append("releasing left button must clear MASK_OK")

	# 10. Any mask other than 771 ignores the notch and reports the held bits; opcode 125
	# auto keys are merged into the same C# lookup.
	if bridge.KeyCodeForPoll(0, InputRouter.MASK_OK, 0, 1) != 10:
		failures.append("mask 0 should report the held keys, not the notch")
	if bridge.KeyCodeForPoll(0, 0, InputRouter.MASK_CANCEL, 0) != 11:
		failures.append("auto keys should merge into the held bits")

	# 11. OS key repeat is the WOLF cursor repeat: an echoed direction key still steps,
	# but an echoed decide key must not confirm twice (audit K4).
	var echo_move := _key(KEY_RIGHT)
	echo_move.echo = true
	var moves: Array = []
	_router.move_pressed.connect(func(dx: int, dy: int) -> void: moves.append(Vector2i(dx, dy)))
	_router.handle_event(echo_move)
	if moves.is_empty() or moves[0] != Vector2i(1, 0):
		failures.append("an echoed direction key should still step the cursor")
	var echo_ok := _key(KEY_Z)
	echo_ok.echo = true
	var confirms: Array = []
	_router.action_pressed.connect(func() -> void: confirms.append(1))
	_router.handle_event(echo_ok)
	if not confirms.is_empty():
		failures.append("an echoed decide key must not confirm twice")

	# 12. The held right button is WOLF's cancel key: opcode-123 polls must see MASK_CANCEL
	# through the one-frame latch, and releasing the button must clear it.
	_router.handle_event(_mouse(MOUSE_BUTTON_RIGHT))
	if (_router.held_mask() & InputRouter.MASK_CANCEL) == 0:
		failures.append("a right click should latch MASK_CANCEL for the VM")
	_router.clear_frame_latches()
	if (_router.held_mask() & InputRouter.MASK_CANCEL) == 0:
		failures.append("a held right button should keep MASK_CANCEL set")
	var release := _mouse(MOUSE_BUTTON_RIGHT)
	release.pressed = false
	_router.handle_event(release)
	_router.clear_frame_latches()
	if (_router.held_mask() & InputRouter.MASK_CANCEL) != 0:
		failures.append("releasing the right button must clear MASK_CANCEL")

	# 13. Spacebar confirms like Enter/Z; sub-pixel mouse jitter (<1px) does not
	# emit spurious hover updates after the cursor is active.
	var cancel_before_space := _cancel
	var action_before_space := _action
	_router.handle_event(_key(KEY_SPACE))
	if _action != action_before_space + 1 or _cancel != cancel_before_space:
		failures.append("KEY_SPACE should emit action_pressed, not cancel_pressed")
	var subpixel := InputEventMouseMotion.new()
	subpixel.position = _router.hover_position + Vector2(0.4, 0.4)
	var updates_before := _router.hover_updates
	var hovers_before_subpixel := _hovers
	_router.handle_event(subpixel)
	if _router.hover_updates != updates_before or _hovers != hovers_before_subpixel:
		failures.append("sub-pixel motion (<1px) should not emit hover_changed")

	# 14. A newly entered event masks the opening click until physical release.
	_router.clear_pointer_latches()
	_router.clear_frame_latches()
	_router.handle_event(_mouse(MOUSE_BUTTON_LEFT))
	if not _router.click_latched():
		failures.append("test setup must latch the opening click")
	_router.suppress_action_until_release()
	if not _router.action_entry_suppressed():
		failures.append("event entry must arm the action suppression")
	if (_router.held_mask() & InputRouter.MASK_OK) != 0:
		failures.append("event entry must mask the opening click for 123")
	if _router.left_frame_pressed():
		failures.append("event entry must mask the opening click for 124")
	var suppress_release := _mouse(MOUSE_BUTTON_LEFT)
	suppress_release.pressed = false
	_router.handle_event(suppress_release)
	if _router.action_entry_suppressed():
		failures.append("releasing the opening click must end action suppression")
	_router.handle_event(_mouse(MOUSE_BUTTON_LEFT))
	if (_router.held_mask() & InputRouter.MASK_OK) == 0 or not _router.left_frame_pressed():
		failures.append("a fresh click after release must reach the next poll")
	_router.suppress_action_until_release()
	_router.clear_suppression()
	if _router.action_entry_suppressed():
		failures.append("clear_suppression() must clear entry suppression after focus loss")
	var final_left_release := _mouse(MOUSE_BUTTON_LEFT)
	final_left_release.pressed = false
	_router.handle_event(final_left_release)

	# 15. Fast click (press + release before advance_frame / suppress_action_until_release)
	# must release entry suppression cleanly on clear_frame_latches() without swallowing the next click.
	_router.clear_pointer_latches()
	_router.clear_frame_latches()
	_router.handle_event(_mouse(MOUSE_BUTTON_LEFT))
	var fast_release := _mouse(MOUSE_BUTTON_LEFT)
	fast_release.pressed = false
	_router.handle_event(fast_release)
	_router.suppress_action_until_release()
	if not _router.action_entry_suppressed():
		failures.append("fast-click entry must arm suppression for the current frame")
	_router.clear_frame_latches()
	if _router.action_entry_suppressed():
		failures.append("clear_frame_latches() must drop entry suppression once no button/key is held")
	_router.handle_event(_mouse(MOUSE_BUTTON_LEFT))
	if (_router.held_mask() & InputRouter.MASK_OK) == 0 or not _router.left_frame_pressed():
		failures.append("next click after a fast click must not be swallowed")
	_router.clear_pointer_latches()

	# 16. Cancel-only mask 160 ignores MASK_OK while accepting MASK_CANCEL;
	#     mask 145 (OK + dirs) accepts MASK_OK and ignores MASK_CANCEL.
	if bridge.KeyCodeForPoll(160, InputRouter.MASK_OK, 0, 0) != 0:
		failures.append("cancel-only mask 160 must ignore MASK_OK")
	if bridge.KeyCodeForPoll(160, InputRouter.MASK_CANCEL, 0, 0) != 11:
		failures.append("cancel-only mask 160 must accept MASK_CANCEL")
	if bridge.KeyCodeForPoll(145, InputRouter.MASK_CANCEL, 0, 0) != 0:
		failures.append("mask 145 must ignore MASK_CANCEL")
	if bridge.KeyCodeForPoll(145, InputRouter.MASK_OK, 0, 0) != 10:
		failures.append("mask 145 must accept MASK_OK")

	# 17. Physical button reconciliation clears stuck pointer_pressed when mouse-up was swallowed by UI.
	_router.clear_pointer_latches()
	_router.clear_frame_latches()
	_router.handle_event(_mouse(MOUSE_BUTTON_LEFT))
	_router.suppress_action_until_release()
	_router.clear_frame_latches()
	if not _router.pointer_pressed or not _router.action_entry_suppressed():
		failures.append("test setup must leave pointer_pressed and suppression latched")
	_router.reconcile_pointer_buttons(true)
	if _router.pointer_pressed or _router.action_entry_suppressed():
		failures.append("reconcile_pointer_buttons must clear stuck pointer_pressed and suppression when physical button is up")

	# 18. Wheel notch accumulates within one frame and clamps to [-12, 12].
	_router.clear_pointer_latches()
	_router.clear_frame_latches()
	_router.handle_event(_mouse(MOUSE_BUTTON_WHEEL_UP))
	_router.handle_event(_mouse(MOUSE_BUTTON_WHEEL_UP))
	_router.handle_event(_mouse(MOUSE_BUTTON_WHEEL_UP))
	if _router.wheel_notch() != 3:
		failures.append("3 wheel-up events in one frame should accumulate to +3 (got %d)" % _router.wheel_notch())
	for _i in range(20):
		_router.handle_event(_mouse(MOUSE_BUTTON_WHEEL_UP))
	if _router.wheel_notch() != 12:
		failures.append("wheel-up accumulation must clamp at 12 (got %d)" % _router.wheel_notch())
	_router.clear_frame_latches()
	for _i in range(20):
		_router.handle_event(_mouse(MOUSE_BUTTON_WHEEL_DOWN))
	if _router.wheel_notch() != -12:
		failures.append("wheel-down accumulation must clamp at -12 (got %d)" % _router.wheel_notch())
	_router.clear_frame_latches()

	# 19. Touch mode transitions and single-finger tap (< 24px vs >= 24px).
	var mode_events: Array[bool] = []
	_router.touch_mode_changed.connect(func(active: bool) -> void: mode_events.append(active))
	var swipe_events: Array[bool] = []
	_router.touch_sidebar_swipe.connect(func(open: bool) -> void: swipe_events.append(open))

	var tap_actions_before := _action
	_router.handle_event(_touch(0, Vector2(300, 200), true))
	if not _router.touch_mode or mode_events != [true]:
		failures.append("screen touch must activate touch_mode and emit touch_mode_changed(true)")
	if not _router.is_pointer_input() or _router.last_input_source != "touch":
		failures.append("screen touch must set last_input_source=touch and is_pointer_input()=true")
	_router.handle_event(_drag(0, Vector2(310, 205)))
	_router.handle_event(_touch(0, Vector2(310, 205), false))
	if _action != tap_actions_before + 1 or not _router.click_latched():
		failures.append("single-finger tap (< 24px) must emit action_pressed and latch click")
	if (_router.held_mask() & InputRouter.MASK_OK) == 0:
		failures.append("single-finger tap must set MASK_OK")
	# Multi-frame consumable touch TTL survives Wait(1)/Wait(2) frames, clears after 3 frames or immediately on consume.
	_router.clear_frame_latches()
	if (_router.held_mask() & InputRouter.MASK_OK) == 0:
		failures.append("single-finger tap MASK_OK must survive first unconsumed frame for Wait(1) menus")
	_router.consume_touch_ok()
	if (_router.held_mask() & InputRouter.MASK_OK) != 0:
		failures.append("consume_touch_ok() must clear MASK_OK immediately")

	# Drag >= 24px must NOT fire a tap on release.
	tap_actions_before = _action
	_router.handle_event(_touch(0, Vector2(300, 200), true))
	_router.handle_event(_drag(0, Vector2(330, 200)))
	_router.handle_event(_touch(0, Vector2(330, 200), false))
	if _action != tap_actions_before or _router.click_latched():
		failures.append("touch drag >= 24px must not fire tap action_pressed")

	# 20. Two-finger tap (< 36px) emits cancel; >= 36px does not.
	var two_cancel_before := _cancel
	_router.handle_event(_touch(0, Vector2(200, 200), true))
	_router.handle_event(_touch(1, Vector2(260, 220), true))
	_router.handle_event(_drag(0, Vector2(210, 205)))
	_router.handle_event(_touch(0, Vector2(210, 205), false))
	if _cancel != two_cancel_before:
		failures.append("two-finger cancel must wait until last finger lifts")
	_router.handle_event(_touch(1, Vector2(262, 222), false))
	if _cancel != two_cancel_before + 1 or (_router.held_mask() & InputRouter.MASK_CANCEL) == 0:
		failures.append("two-finger tap (< 36px) must emit cancel_pressed and latch MASK_CANCEL")
	_router.consume_touch_cancel()
	_router.clear_frame_latches()

	two_cancel_before = _cancel
	_router.handle_event(_touch(0, Vector2(200, 200), true))
	_router.handle_event(_touch(1, Vector2(260, 220), true))
	_router.handle_event(_drag(0, Vector2(250, 200)))
	_router.handle_event(_touch(0, Vector2(250, 200), false))
	_router.handle_event(_touch(1, Vector2(260, 220), false))
	if _cancel != two_cancel_before:
		failures.append("two-finger drag >= 36px must not emit cancel_pressed")

	# 21. Two-finger swipe down opens sidebar (avoiding Android left-edge back conflict); left swipe closes it.
	_router.sidebar_open_hint = false
	_router.handle_event(_touch(0, Vector2(30, 250), true))
	_router.handle_event(_drag(0, Vector2(100, 255)))
	_router.handle_event(_touch(0, Vector2(100, 255), false))
	if not swipe_events.is_empty():
		failures.append("single-finger left-edge swipe must not open sidebar (Android back conflict), got %s" % str(swipe_events))
	_router.handle_event(_touch(0, Vector2(400, 120), true))
	_router.handle_event(_touch(1, Vector2(500, 120), true))
	_router.handle_event(_drag(0, Vector2(405, 190)))
	_router.handle_event(_drag(1, Vector2(505, 190)))
	_router.handle_event(_touch(0, Vector2(405, 190), false))
	_router.handle_event(_touch(1, Vector2(505, 190), false))
	if swipe_events != [true]:
		failures.append("two-finger swipe down (dy>=56) must emit touch_sidebar_swipe(true) (got %s)" % str(swipe_events))

	_router.sidebar_open_hint = true
	_router.handle_event(_touch(0, Vector2(200, 250), true))
	_router.handle_event(_drag(0, Vector2(130, 252)))
	_router.handle_event(_touch(0, Vector2(130, 252), false))
	if swipe_events != [true, false]:
		failures.append("leftward swipe with sidebar_open_hint must emit touch_sidebar_swipe(false) (got %s)" % str(swipe_events))
	_router.sidebar_open_hint = false

	# 22. Vertical drag scroll when touch_scroll_enabled = true.
	_router.touch_scroll_enabled = true
	_wheel.clear()
	_router.clear_frame_latches()
	_router.handle_event(_touch(0, Vector2(500, 300), true))
	_router.handle_event(_drag(0, Vector2(500, 240))) # dy = -60 -> wheel down (+1), notch -1
	_router.handle_event(_drag(0, Vector2(500, 190))) # dy = -50 -> total rem -62 -> another +1
	_router.handle_event(_touch(0, Vector2(500, 190), false))
	if _wheel != [1, 1] or _router.wheel_notch() != -2 or (_router.held_mask() & InputRouter.MASK_DOWN) == 0:
		failures.append("upward vertical touch scroll must emit wheel down (+1) and accumulate notch -2 (wheel=%s notch=%d)" % [str(_wheel), _router.wheel_notch()])
	_router.clear_frame_latches()
	_wheel.clear()
	_router.handle_event(_touch(0, Vector2(500, 200), true))
	_router.handle_event(_drag(0, Vector2(500, 260))) # dy = +60 -> wheel up (-1), notch +1
	_router.handle_event(_touch(0, Vector2(500, 260), false))
	if _wheel != [-1] or _router.wheel_notch() != 1 or (_router.held_mask() & InputRouter.MASK_UP) == 0:
		failures.append("downward vertical touch scroll must emit wheel up (-1) and notch +1 (wheel=%s notch=%d)" % [str(_wheel), _router.wheel_notch()])
	_router.touch_scroll_enabled = false
	_router.clear_frame_latches()

	# 23. clear_touch_state() drops active fingers so release does not fire tap;
	#     desktop mouse/key switches touch_mode back to false.
	tap_actions_before = _action
	_router.handle_event(_touch(0, Vector2(400, 300), true))
	_router.clear_touch_state()
	_router.handle_event(_touch(0, Vector2(400, 300), false))
	if _action != tap_actions_before:
		failures.append("clear_touch_state() must cancel pending tap on release")
	_router.handle_event(_key(KEY_SPACE))
	if _router.touch_mode or _router.is_pointer_input() or mode_events != [true, false]:
		failures.append("keyboard event must clear touch_mode and emit touch_mode_changed(false)")

	# 24. PictureStage save/load page arrows (12004/12005) expand hitboxes to >= 44x64 around center.
	var stage := PictureStage.new(null)
	add_child(stage)
	stage.draw_picture(12004, 0, "", "<", [0, 20, 24, 1, 255, 100, 200, 100, 0], 1, 2)
	stage.draw_picture(12005, 0, "", ">", [0, 20, 24, 1, 255, 924, 200, 100, 0], 1, 2)
	var rect_prev := stage.picture_rect(12004)
	var rect_next := stage.picture_rect(12005)
	if rect_prev.size.x < 44.0 or rect_prev.size.y < 64.0 or not rect_prev.get_center().is_equal_approx(Vector2(100, 200)):
		failures.append("arrow 12004 hitbox must expand to >= 44x64 keeping center (got %s)" % str(rect_prev))
	if rect_next.size.x < 44.0 or rect_next.size.y < 64.0 or not rect_next.get_center().is_equal_approx(Vector2(924, 200)):
		failures.append("arrow 12005 hitbox must expand to >= 44x64 keeping center (got %s)" % str(rect_next))
	if stage.picture_state(12004, 8, Vector2(80, 170)) != 1 or stage.picture_state(12005, 8, Vector2(944, 230)) != 1:
		failures.append("expanded arrow hitboxes must register hits in picture_state(..., 8, pointer)")
	stage.queue_free()

	# 25. held_mask(false) strips keyboard MASK_OK and MASK_CANCEL while keeping directional bits.
	_router.clear_pointer_latches()
	_router.clear_frame_latches()
	_router.scripted_key_mask = InputRouter.MASK_OK | InputRouter.MASK_CANCEL | InputRouter.MASK_UP
	if (_router.held_mask(true) & (InputRouter.MASK_OK | InputRouter.MASK_CANCEL)) != (InputRouter.MASK_OK | InputRouter.MASK_CANCEL):
		failures.append("held_mask(true) must preserve scripted MASK_OK | MASK_CANCEL")
	var masked_off := _router.held_mask(false)
	if (masked_off & (InputRouter.MASK_OK | InputRouter.MASK_CANCEL)) != 0 or (masked_off & InputRouter.MASK_UP) == 0:
		failures.append("held_mask(false) must strip MASK_OK and MASK_CANCEL while preserving MASK_UP (got %d)" % masked_off)
	_router.scripted_key_mask = -1

	# 26. Mobile blank-space double-tap cancels without emitting action; desktop default never double-tap cancels.
	_router.clear_pointer_latches()
	_router.clear_frame_latches()
	if not OS.has_feature("mobile") and not OS.has_feature("android") and not OS.has_feature("ios"):
		if _router.mobile_double_tap_cancel_enabled:
			failures.append("desktop default mobile_double_tap_cancel_enabled must be false")
	_router.blank_space_predicate = func(pos: Vector2) -> bool: return pos.x < 500.0
	_router.clock_msec_override = 1000
	var dt_actions_before: int = _action
	var dt_cancels_before: int = _cancel
	_router.mobile_double_tap_cancel_enabled = false
	_tap_once(Vector2(100, 100))
	_router.clock_msec_override = 1150
	_tap_once(Vector2(110, 100))
	if _action != dt_actions_before + 2 or _cancel != dt_cancels_before:
		failures.append("disabled mobile_double_tap_cancel_enabled must emit actions and never double-tap cancel (actions=%d cancels=%d)" % [_action - dt_actions_before, _cancel - dt_cancels_before])
	_router.clear_frame_latches()

	_router.mobile_double_tap_cancel_enabled = true
	_router.reset_double_tap_state()
	dt_actions_before = _action
	dt_cancels_before = _cancel
	_router.clock_msec_override = 2000
	_tap_once(Vector2(100, 100))
	if _action != dt_actions_before or _cancel != dt_cancels_before or _router.click_latched() or (_router.held_mask() & (InputRouter.MASK_OK | InputRouter.MASK_CANCEL)) != 0:
		failures.append("first mobile blank tap must not emit action/cancel or latch MASK_OK/MASK_CANCEL")
	_router.clock_msec_override = 2250
	_tap_once(Vector2(120, 110))
	if _cancel != dt_cancels_before + 1 or _action != dt_actions_before or _router.click_latched() or (_router.held_mask() & InputRouter.MASK_CANCEL) == 0 or (_router.held_mask() & InputRouter.MASK_OK) != 0:
		failures.append("second blank tap within 320ms and 48px must emit cancel and latch MASK_CANCEL without action")
	_router.clear_frame_latches()

	dt_actions_before = _action
	dt_cancels_before = _cancel
	_router.clock_msec_override = 3000
	_tap_once(Vector2(100, 100))
	_router.clock_msec_override = 3321
	_tap_once(Vector2(105, 100))
	if _cancel != dt_cancels_before or _action != dt_actions_before:
		failures.append("blank tap after > 320ms must not trigger cancel or action")
	_router.clear_frame_latches()

	_router.reset_double_tap_state()
	dt_actions_before = _action
	dt_cancels_before = _cancel
	_router.clock_msec_override = 4000
	_tap_once(Vector2(100, 100))
	_router.clock_msec_override = 4100
	_tap_once(Vector2(150, 100))
	if _cancel != dt_cancels_before or _action != dt_actions_before:
		failures.append("blank tap > 48px away must not trigger cancel or action")
	_router.clear_frame_latches()

	_router.reset_double_tap_state()
	dt_actions_before = _action
	dt_cancels_before = _cancel
	_router.clock_msec_override = 5000
	_tap_once(Vector2(100, 100))
	_router.clock_msec_override = 5100
	_tap_once(Vector2(600, 100))
	if _action != dt_actions_before + 1 or _cancel != dt_cancels_before or not _router.click_latched() or (_router.held_mask() & InputRouter.MASK_OK) == 0:
		failures.append("non-blank single tap must emit action and latch MASK_OK")
	_router.clear_frame_latches()
	_router.clock_msec_override = 5150
	_tap_once(Vector2(100, 100))
	if _cancel != dt_cancels_before:
		failures.append("non-blank tap must reset pending blank double-tap state")

	# Empirical blank double-tap: first non-deterministic tap always triggers action;
	# second tap cancels only when empirical_blank_verifier confirms first tap was a no-op.
	_router.reset_double_tap_state()
	_router.clear_frame_latches()
	var emp_state := {"recorded": 0, "allow_cancel": false}
	_router.touch_action_tap_recorder = func(_pos: Vector2) -> bool:
		emp_state["recorded"] = int(emp_state["recorded"]) + 1
		return true
	_router.empirical_blank_verifier = func(_pos: Vector2) -> bool:
		return bool(emp_state["allow_cancel"])
	dt_actions_before = _action
	dt_cancels_before = _cancel
	_router.clock_msec_override = 6000
	_tap_once(Vector2(620, 220))
	if _action != dt_actions_before + 1 or _cancel != dt_cancels_before or int(emp_state["recorded"]) != 1:
		failures.append("first non-deterministic tap must emit action and invoke recorder")
	_router.clear_frame_latches()
	_router.clock_msec_override = 6120
	_tap_once(Vector2(625, 225))
	if _action != dt_actions_before + 2 or _cancel != dt_cancels_before:
		failures.append("second tap must emit action when empirical verifier rejects blank cancel")
	_router.clear_frame_latches()
	emp_state["allow_cancel"] = true
	_router.clock_msec_override = 6220
	_tap_once(Vector2(625, 225))
	if _cancel != dt_cancels_before + 1 or _action != dt_actions_before + 2 or _router.click_latched() or (_router.held_mask() & InputRouter.MASK_CANCEL) == 0 or (_router.held_mask() & InputRouter.MASK_OK) != 0:
		failures.append("second tap must emit cancel without action when empirical verifier confirms no-op")
	_router.clear_frame_latches()
	_router.touch_action_tap_recorder = Callable()
	_router.empirical_blank_verifier = Callable()
	# Touch-emulated mouse events (DEVICE_ID_EMULATION = -1) must be ignored so touch does not double-fire.
	_tap_once(Vector2(200, 200))
	var emu_acts := _action
	var emu_hovers := _router.hover_updates
	var emu_motion := InputEventMouseMotion.new()
	emu_motion.device = InputEvent.DEVICE_ID_EMULATION
	emu_motion.position = Vector2(210, 210)
	_router.handle_event(emu_motion)
	var emu_mb := _mouse(MOUSE_BUTTON_LEFT)
	emu_mb.device = InputEvent.DEVICE_ID_EMULATION
	emu_mb.position = Vector2(210, 210)
	_router.handle_event(emu_mb)
	if not _router.touch_mode or _action != emu_acts or _router.hover_updates != emu_hovers:
		failures.append("emulated mouse events from touch must be ignored by InputRouter")

	_router.clear_frame_latches()
	_router.clock_msec_override = -1
	_router.blank_space_predicate = Callable()
	_router.mobile_double_tap_cancel_enabled = false
	_router.reset_double_tap_state()

	# 27. Save-page arrow wheel pulse TTL + PictureStage triangle visibility / alpha blend.
	_router.clear_pointer_latches()
	_router.clear_frame_latches()
	_router.trigger_wheel_pulse(-1, 2)
	if _router.wheel_notch() != 1:
		failures.append("trigger_wheel_pulse(-1) must map to +1 (wheel up / prev page), got %d" % _router.wheel_notch())
	if (_router.held_mask(true) & (InputRouter.MASK_UP | InputRouter.MASK_DOWN)) != 0:
		failures.append("trigger_wheel_pulse must not set directional cursor bits in held_mask")
	_router.trigger_wheel_pulse(1, 2)
	if _router.wheel_notch() != -1:
		failures.append("trigger_wheel_pulse(1) must map to -1 (wheel down / next page), got %d" % _router.wheel_notch())
	_router.consume_wheel_pulse()
	if _router.wheel_notch() != 0:
		failures.append("consume_wheel_pulse() must clear pending wheel_notch")
	_router.trigger_wheel_pulse(-1, 2)
	_router.clear_frame_latches()
	if _router.wheel_notch() != 1:
		failures.append("wheel pulse with ttl=2 must survive 1 clear_frame_latches()")
	_router.clear_frame_latches()
	if _router.wheel_notch() != 0:
		failures.append("wheel pulse with ttl=2 must expire after 2 clear_frame_latches()")

	var arrow_stage := PictureStage.new(null)
	add_child(arrow_stage)
	arrow_stage.draw_picture(12004, 0, "<TRI-LEFT>", "", [0, 16, 20, 0, 255, 8, 130, 100, 0, 0, 8, 0, 0, 50, 50, 100], 0, 3, [], {"blend": 1})
	arrow_stage.draw_picture(12005, 0, "<TRI-RIGHT>", "", [0, 16, 20, 0, 255, 312, 130, 100, 0, 0, 8, 0, 0, 50, 50, 100], 0, 3, [], {"blend": 1})
	if not arrow_stage.is_picture_visible(12004) or not arrow_stage.is_picture_visible(12005):
		failures.append("drawn 12004/12005 save-page triangles must report is_picture_visible=true")
	var node_12005: Control = arrow_stage._pictures.get(12005, null)
	if node_12005 == null or node_12005.material != null:
		failures.append("save-page arrow 12005 must override additive blend with normal alpha blend (material == null)")
	arrow_stage.set_save_arrow_hover(12005)
	if node_12005.scale.x <= 1.05:
		failures.append("hovering 12005 must enlarge arrow node cleanly (got %s)" % str(node_12005.scale))
	arrow_stage.set_save_arrow_hover(0)
	if not is_equal_approx(node_12005.scale.x, 1.0):
		failures.append("clearing save arrow hover must restore default scale (got %s)" % str(node_12005.scale))
	arrow_stage.draw_picture(12004, 2, "", "", [0], 0, 3)
	if arrow_stage.is_picture_visible(12004):
		failures.append("erased 12004 save-page arrow must report is_picture_visible=false")
	arrow_stage.queue_free()

	# 28. Touch OK/Cancel pulses deliver EngineState(7/8) 2 -> 1 -> 0 so picture menus
	#     polling held==1 (CE245/CE251/CE310) confirm and cancel reliably on mobile.
	_router.clear_pointer_latches()
	_router.clear_frame_latches()
	bridge.ResetPointer()
	_tap_once(Vector2(500, 260))
	bridge.SetPointerPressed(_router.left_frame_pressed())
	bridge.BeginFrameInput()
	var es7_f1: int = bridge.EngineStateBridge(7)
	var obs_ok_f1: bool = bridge.ConsumeOkObserved()
	_router.clear_frame_latches()
	if es7_f1 != 2 or obs_ok_f1 or not _router.left_frame_pressed():
		failures.append("touch tap frame 1 must return EngineState(7)=2 without consuming held pulse (val=%d obs=%s left=%s)" % [es7_f1, str(obs_ok_f1), str(_router.left_frame_pressed())])
	bridge.SetPointerPressed(_router.left_frame_pressed())
	bridge.BeginFrameInput()
	var es7_f2: int = bridge.EngineStateBridge(7)
	var obs_ok_f2: bool = bridge.ConsumeOkObserved()
	if obs_ok_f2:
		_router.consume_touch_ok()
	_router.clear_frame_latches()
	if es7_f2 != 1 or not obs_ok_f2 or _router.left_frame_pressed():
		failures.append("touch tap frame 2 must return EngineState(7)=1 and consume pulse (val=%d obs=%s left=%s)" % [es7_f2, str(obs_ok_f2), str(_router.left_frame_pressed())])
	bridge.SetPointerPressed(_router.left_frame_pressed())
	bridge.BeginFrameInput()
	if bridge.EngineStateBridge(7) != 0:
		failures.append("touch tap frame 3 must return EngineState(7)=0 after consumption")

	_router.trigger_cancel_pulse("touch")
	bridge.SetPointerRightPressed(_router.right_frame_pressed())
	bridge.BeginFrameInput()
	var es8_f1: int = bridge.EngineStateBridge(8)
	var obs_cancel_f1: bool = bridge.ConsumeCancelObserved()
	_router.clear_frame_latches()
	if es8_f1 != 2 or obs_cancel_f1 or not _router.right_frame_pressed():
		failures.append("touch cancel frame 1 must return EngineState(8)=2 without consuming held pulse (val=%d obs=%s)" % [es8_f1, str(obs_cancel_f1)])
	bridge.SetPointerRightPressed(_router.right_frame_pressed())
	bridge.BeginFrameInput()
	var es8_f2: int = bridge.EngineStateBridge(8)
	var obs_cancel_f2: bool = bridge.ConsumeCancelObserved()
	if obs_cancel_f2:
		_router.consume_touch_cancel()
	_router.clear_frame_latches()
	if es8_f2 != 1 or not obs_cancel_f2 or _router.right_frame_pressed():
		failures.append("touch cancel frame 2 must return EngineState(8)=1 and consume pulse (val=%d obs=%s)" % [es8_f2, str(obs_cancel_f2)])

	# 29. PC (Enter / LMB) and Mobile (1-finger touch) hold-to-confirm fast-forward state machine.
	_router.clear_pointer_latches()
	_router.clear_frame_latches()
	_router.handle_event(_key(KEY_ENTER))
	var key_ticks: Array[int] = []
	for f in range(1, 29):
		if _router.step_confirm_hold(true, false):
			key_ticks.append(f)
	if key_ticks != [21, 24, 27]:
		failures.append("Enter hold must fire on frames [21, 24, 27] (got %s)" % str(key_ticks))
	if _router.step_confirm_hold(true, true):
		failures.append("stop_barrier must immediately halt confirm hold")
	if _router.step_confirm_hold(true, false):
		failures.append("confirm hold must remain blocked after stop_barrier until physical release")
	var enter_up := _key(KEY_ENTER)
	enter_up.pressed = false
	_router.handle_event(enter_up)
	_router.step_confirm_hold(false, false)

	_router.handle_event(_mouse(MOUSE_BUTTON_LEFT))
	_router.clear_pointer_latches(true)
	var lmb_ticks: Array[int] = []
	for f in range(1, 26):
		if _router.step_confirm_hold(true, false):
			lmb_ticks.append(f)
	if lmb_ticks != [21, 24]:
		failures.append("LMB hold must survive clear_pointer_latches(true) and fire on [21, 24] (got %s)" % str(lmb_ticks))
	var lmb_up := _mouse(MOUSE_BUTTON_LEFT)
	lmb_up.pressed = false
	_router.handle_event(lmb_up)
	_router.step_confirm_hold(false, false)

	_router.mobile_double_tap_cancel_enabled = true
	_router.blank_space_predicate = func(_p: Vector2) -> bool: return true
	var hold_actions_before := _action
	var hold_cancels_before := _cancel
	_router.handle_event(_touch(0, Vector2(400, 300), true))
	var touch_ticks: Array[int] = []
	for f in range(1, 26):
		if _router.step_confirm_hold(true, false):
			touch_ticks.append(f)
	if touch_ticks != [21, 24] or not _router.is_touch_hold_active():
		failures.append("mobile 1-finger touch hold must fire on [21, 24] and activate touch_hold (got %s active=%s)" % [str(touch_ticks), str(_router.is_touch_hold_active())])
	_router.handle_event(_touch(0, Vector2(400, 300), false))
	if _action != hold_actions_before or _cancel != hold_cancels_before:
		failures.append("releasing an active mobile touch hold must not emit tap action or double-tap cancel")

	# Non-dialogue long press on blank space must NOT engage hold and must keep tap/double-tap intact.
	_router.clock_msec_override = 9000
	_router.handle_event(_touch(0, Vector2(400, 300), true))
	var non_dlg_fired := false
	for _f in range(30):
		if _router.step_confirm_hold(false, false):
			non_dlg_fired = true
	if non_dlg_fired or _router.is_touch_hold_active():
		failures.append("touch hold outside dialogue must never activate")
	_router.handle_event(_touch(0, Vector2(400, 300), false))
	_router.clock_msec_override = 9150
	_tap_once(Vector2(405, 300))
	if _cancel != hold_cancels_before + 1:
		failures.append("blank-space double-tap cancel must stay intact when dialogue_eligible=false")
	_router.clock_msec_override = -1
	_router.blank_space_predicate = Callable()
	_router.mobile_double_tap_cancel_enabled = false
	_router.clear_pointer_latches()
	_router.clear_frame_latches()

	# 30. Touch pointer hold (non-dialogue long press, e.g. skill learn gauge) holds OK continuously
	#     across EngineState(7) == 2 -> 1 -> 1 -> 0 and suppresses the release tap.
	_router.clear_pointer_latches()
	_router.clear_frame_latches()
	bridge.ResetPointer()
	var ptr_hold_actions := _action
	_router.handle_event(_touch(0, Vector2(640, 280), true))
	for _f in range(InputRouter.TOUCH_POINTER_HOLD_DELAY_FRAMES - 1):
		_router.step_touch_pointer_hold(true)
	if _router.is_touch_pointer_held() or (_router.held_mask() & InputRouter.MASK_OK) != 0:
		failures.append("touch pointer hold must not engage before TOUCH_POINTER_HOLD_DELAY_FRAMES")
	_router.step_touch_pointer_hold(true)
	if not _router.is_touch_pointer_held() or (_router.held_mask() & InputRouter.MASK_OK) == 0 or not _router.left_frame_pressed():
		failures.append("touch pointer hold must engage at delay threshold and drive MASK_OK + left_frame_pressed")
	bridge.SetPointerPressed(_router.left_frame_pressed())
	bridge.BeginFrameInput()
	var hold_es7_1: int = bridge.EngineStateBridge(7)
	var hold_obs_1: bool = bridge.ConsumeOkObserved()
	_router.clear_frame_latches()
	bridge.SetPointerPressed(_router.left_frame_pressed())
	bridge.BeginFrameInput()
	var hold_es7_2: int = bridge.EngineStateBridge(7)
	var hold_obs_2: bool = bridge.ConsumeOkObserved()
	if hold_obs_2:
		_router.consume_touch_ok()
	_router.clear_frame_latches()
	_router.step_touch_pointer_hold(true)
	bridge.SetPointerPressed(_router.left_frame_pressed())
	bridge.BeginFrameInput()
	var hold_es7_3: int = bridge.EngineStateBridge(7)
	if hold_es7_1 != 2 or hold_obs_1 or hold_es7_2 != 1 or not hold_obs_2 or hold_es7_3 != 1 or not _router.is_touch_pointer_held():
		failures.append("touch pointer hold must sustain EngineState(7) 2->1->1 across ConsumeOkObserved (got %d,%d,%d)" % [hold_es7_1, hold_es7_2, hold_es7_3])
	_router.handle_event(_touch(0, Vector2(640, 280), false))
	_router.step_touch_pointer_hold(true)
	_router.clear_frame_latches()
	bridge.SetPointerPressed(_router.left_frame_pressed())
	bridge.BeginFrameInput()
	if _router.is_touch_pointer_held() or (_router.held_mask() & InputRouter.MASK_OK) != 0 or bridge.EngineStateBridge(7) != 0 or _action != ptr_hold_actions:
		failures.append("releasing touch pointer hold must stop MASK_OK/EngineState(7) without firing a release tap")

	# Drag >= TOUCH_HOLD_CANCEL_DIST must cancel an active touch pointer hold into HOVER_DRAG,
	# keeping hover_position live on subsequent drags without emitting clicks.
	var hover_drag_actions := _action
	_router.handle_event(_touch(0, Vector2(640, 280), true))
	for _f in range(InputRouter.TOUCH_POINTER_HOLD_DELAY_FRAMES):
		_router.step_touch_pointer_hold(true)
	var cancel_drag_pos := Vector2(640 + InputRouter.TOUCH_HOLD_CANCEL_DIST + 4.0, 280)
	_router.handle_event(_drag(0, cancel_drag_pos))
	if _router.is_touch_pointer_held() or _router.touch_phase() != InputRouter.TouchSession.Phase.HOVER_DRAG:
		failures.append("dragging past TOUCH_HOLD_CANCEL_DIST must transition POINTER_HOLD to HOVER_DRAG (held=%s phase=%d)" % [str(_router.is_touch_pointer_held()), _router.touch_phase()])
	if not _router.hover_position.is_equal_approx(cancel_drag_pos) or (_router.held_mask() & InputRouter.MASK_OK) != 0 or _router.left_frame_pressed():
		failures.append("HOVER_DRAG transition must update hover_position without holding OK")
	var follow_drag_pos := Vector2(720, 310)
	_router.handle_event(_drag(0, follow_drag_pos))
	if not _router.hover_position.is_equal_approx(follow_drag_pos) or _router.touch_phase() != InputRouter.TouchSession.Phase.HOVER_DRAG:
		failures.append("HOVER_DRAG must keep updating hover_position on subsequent drags (pos=%s phase=%d)" % [str(_router.hover_position), _router.touch_phase()])
	_router.handle_event(_touch(0, follow_drag_pos, false))
	if _action != hover_drag_actions or _router.touch_phase() != InputRouter.TouchSession.Phase.IDLE:
		failures.append("releasing HOVER_DRAG must return to IDLE without emitting a click (actions=%d phase=%d)" % [_action - hover_drag_actions, _router.touch_phase()])
	_router.clear_pointer_latches()
	_router.clear_frame_latches()

	# 31. Same-index re-entry after dropped touch_up self-heals single tap and pointer hold cleanly.
	_router.clear_pointer_latches()
	_router.clear_frame_latches()
	_router.clock_msec_override = 1000
	var reentry_actions := _action
	var reentry_cancels := _cancel
	_router.handle_event(_touch(0, Vector2(300, 200), true))
	# Simulate OS swallowing touch_up(0), then finger 0 pressing again at a new position.
	_router.clock_msec_override = 1200
	_router.handle_event(_touch(0, Vector2(420, 260), true))
	if _router.active_touch_count() != 1 or _router.touch_phase() != InputRouter.TouchSession.Phase.TRACKING:
		failures.append("same-index re-entry must self-heal to 1 active touch in TRACKING (count=%d phase=%d)" % [_router.active_touch_count(), _router.touch_phase()])
	_router.handle_event(_touch(0, Vector2(420, 260), false))
	if _action != reentry_actions + 1 or _cancel != reentry_cancels or _router.touch_phase() != InputRouter.TouchSession.Phase.IDLE:
		failures.append("same-index re-entry release must fire single tap without phantom 2-finger cancel (actions=%d cancels=%d phase=%d)" % [_action - reentry_actions, _cancel - reentry_cancels, _router.touch_phase()])
	_router.consume_touch_ok()
	_router.clear_frame_latches()

	# Dropped touch_up during POINTER_HOLD recovers cleanly on same-index re-entry and can hold again.
	reentry_actions = _action
	_router.clock_msec_override = 2000
	_router.handle_event(_touch(0, Vector2(640, 280), true))
	for _f in range(InputRouter.TOUCH_POINTER_HOLD_DELAY_FRAMES):
		_router.step_touch_pointer_hold(true)
	if not _router.is_touch_pointer_held() or _router.touch_phase() != InputRouter.TouchSession.Phase.POINTER_HOLD:
		failures.append("test setup must enter POINTER_HOLD before simulated dropped touch_up")
	_router.clock_msec_override = 2400
	_router.handle_event(_touch(0, Vector2(650, 290), true))
	if _router.is_touch_pointer_held() or _router.active_touch_count() != 1 or _router.touch_phase() != InputRouter.TouchSession.Phase.TRACKING:
		failures.append("same-index re-entry after dropped POINTER_HOLD must reset to fresh TRACKING (held=%s count=%d phase=%d)" % [str(_router.is_touch_pointer_held()), _router.active_touch_count(), _router.touch_phase()])
	for _f in range(InputRouter.TOUCH_POINTER_HOLD_DELAY_FRAMES):
		_router.step_touch_pointer_hold(true)
	if not _router.is_touch_pointer_held() or (_router.held_mask() & InputRouter.MASK_OK) == 0:
		failures.append("fresh hold after same-index re-entry must reach POINTER_HOLD cleanly")
	_router.handle_event(_touch(0, Vector2(650, 290), false))
	if _router.is_touch_pointer_held() or _router.touch_phase() != InputRouter.TouchSession.Phase.IDLE or _action != reentry_actions:
		failures.append("releasing recovered POINTER_HOLD must return to IDLE without extra tap")
	_router.clear_pointer_latches()
	_router.clear_frame_latches()

	# 32. Stationary POINTER_HOLD and CONFIRM_HOLD lasting >20s are never evicted or reset.
	_router.clock_msec_override = 10000
	_router.handle_event(_touch(0, Vector2(640, 280), true))
	for _f in range(InputRouter.TOUCH_POINTER_HOLD_DELAY_FRAMES):
		_router.step_touch_pointer_hold(true)
	_router.clock_msec_override = 35000 # 25s stationary without drag updates
	for _f in range(5):
		_router.step_touch_pointer_hold(true)
	if not _router.is_touch_pointer_held() or _router.touch_phase() != InputRouter.TouchSession.Phase.POINTER_HOLD or _router.active_touch_count() != 1 or not _router.left_frame_pressed():
		failures.append("stationary POINTER_HOLD >20s must never be evicted or reset (held=%s phase=%d count=%d)" % [str(_router.is_touch_pointer_held()), _router.touch_phase(), _router.active_touch_count()])
	# Even when a second finger presses during a >20s POINTER_HOLD, the stationary hold finger is not orphan-swept.
	var hold20_actions := _action
	_router.handle_event(_touch(1, Vector2(200, 200), true))
	if _router.active_touch_count() != 2 or _router.touch_phase() != InputRouter.TouchSession.Phase.CONSUMED:
		failures.append("second finger press during >20s POINTER_HOLD must keep both points and transition to CONSUMED (count=%d phase=%d)" % [_router.active_touch_count(), _router.touch_phase()])
	_router.handle_event(_touch(1, Vector2(200, 200), false))
	_router.handle_event(_touch(0, Vector2(640, 280), false))
	if _action != hold20_actions or _router.touch_phase() != InputRouter.TouchSession.Phase.IDLE:
		failures.append("releasing fingers after interrupted >20s POINTER_HOLD must return to IDLE without phantom tap")
	_router.clear_pointer_latches()
	_router.clear_frame_latches()

	_router.clock_msec_override = 40000
	_router.handle_event(_touch(0, Vector2(400, 300), true))
	for _f in range(InputRouter.CONFIRM_HOLD_DELAY_FRAMES):
		_router.step_confirm_hold(true, false)
	_router.clock_msec_override = 65000 # 25s stationary CONFIRM_HOLD
	var hold20_advances := 0
	for _f in range(InputRouter.CONFIRM_HOLD_REPEAT_FRAMES * 2):
		if _router.step_confirm_hold(true, false):
			hold20_advances += 1
	if not _router.is_touch_hold_active() or _router.touch_phase() != InputRouter.TouchSession.Phase.CONFIRM_HOLD or hold20_advances != 2:
		failures.append("stationary CONFIRM_HOLD >20s must stay active and keep advancing dialogue (active=%s phase=%d adv=%d)" % [str(_router.is_touch_hold_active()), _router.touch_phase(), hold20_advances])
	_router.handle_event(_touch(0, Vector2(400, 300), false))
	_router.clear_pointer_latches()
	_router.clear_frame_latches()

	# 33. Stale non-hold orphan finger (>15s) is swept on new press; fresh finger (<=15s) is kept;
	#     FOCUS_OUT and APPLICATION_PAUSED atomically reset TouchSession.
	var sweep_actions := _action
	var sweep_cancels := _cancel
	_router.clock_msec_override = 100000
	_router.handle_event(_touch(0, Vector2(200, 200), true))
	_router.clock_msec_override = 100000 + InputRouter.TOUCH_ORPHAN_TIMEOUT_MS + 1000
	_router.handle_event(_touch(1, Vector2(500, 280), true))
	if _router.active_touch_count() != 1 or _router.touch_phase() != InputRouter.TouchSession.Phase.TRACKING:
		failures.append("abandoned non-hold finger >15s must be swept when new finger presses (count=%d phase=%d)" % [_router.active_touch_count(), _router.touch_phase()])
	_router.handle_event(_touch(1, Vector2(500, 280), false))
	if _action != sweep_actions + 1 or _cancel != sweep_cancels:
		failures.append("after orphan sweep, new single finger must emit tap action without 2-finger cancel (actions=%d cancels=%d)" % [_action - sweep_actions, _cancel - sweep_cancels])
	_router.consume_touch_ok()
	_router.clear_frame_latches()

	sweep_cancels = _cancel
	_router.clock_msec_override = 130000
	_router.handle_event(_touch(0, Vector2(200, 200), true))
	_router.clock_msec_override = 130000 + InputRouter.TOUCH_ORPHAN_TIMEOUT_MS # exact boundary is not stale
	_router.handle_event(_touch(1, Vector2(260, 220), true))
	if _router.active_touch_count() != 2:
		failures.append("non-stale finger at exact 15s boundary must not be swept (count=%d)" % _router.active_touch_count())
	_router.handle_event(_touch(0, Vector2(200, 200), false))
	_router.handle_event(_touch(1, Vector2(260, 220), false))
	if _cancel != sweep_cancels + 1:
		failures.append("2-finger tap with non-stale first finger must still emit cancel_pressed")
	_router.consume_touch_cancel()
	_router.clear_frame_latches()

	_router.handle_event(_touch(0, Vector2(640, 280), true))
	for _f in range(InputRouter.TOUCH_POINTER_HOLD_DELAY_FRAMES):
		_router.step_touch_pointer_hold(true)
	_router.notification(Node.NOTIFICATION_APPLICATION_PAUSED)
	if _router.has_active_touches() or _router.is_touch_pointer_held() or _router.touch_phase() != InputRouter.TouchSession.Phase.IDLE:
		failures.append("NOTIFICATION_APPLICATION_PAUSED must atomically reset TouchSession to IDLE")
	_router.handle_event(_touch(0, Vector2(640, 280), true))
	_router.notification(Node.NOTIFICATION_APPLICATION_FOCUS_OUT)
	if _router.has_active_touches() or _router.touch_phase() != InputRouter.TouchSession.Phase.IDLE:
		failures.append("NOTIFICATION_APPLICATION_FOCUS_OUT must atomically reset TouchSession to IDLE")
	_router.clock_msec_override = -1
	_router.clear_pointer_latches()
	_router.clear_frame_latches()

	# 34. Two-step hover-only predicate suppresses touch confirmation outside skill buttons
	#     while allowing confirmation on matching slots and desktop left clicks.
	_router.touch_tap_hover_only_predicate = func(pt: Vector2) -> bool:
		return pt.x < 400.0
	var gate_actions_before := _action
	_tap_once(Vector2(200, 300))
	if _action != gate_actions_before or _router.click_latched() or (_router.held_mask() & InputRouter.MASK_OK) != 0:
		failures.append("hover-only touch tap must suppress action_pressed, click_latch, and MASK_OK")
	if not _router.hover_position.is_equal_approx(Vector2(200, 300)) or not _router.mouse_seen or _router.last_input_source != "touch":
		failures.append("hover-only touch tap must still update hover_position, mouse_seen, and last_input_source")
	if _router.touch_phase() != InputRouter.TouchSession.Phase.IDLE or _router.has_active_touches():
		failures.append("hover-only touch tap release must reset TouchSession to IDLE (phase=%d active=%s)" % [_router.touch_phase(), str(_router.has_active_touches())])
	_router.clear_frame_latches()
	_tap_once(Vector2(450, 300))
	if _action != gate_actions_before + 1 or not _router.click_latched() or not _router.hover_position.is_equal_approx(Vector2(450, 300)):
		failures.append("touch tap inside skill area must emit action_pressed and latch click")
	if _router.touch_phase() != InputRouter.TouchSession.Phase.IDLE:
		failures.append("touch tap release must reset TouchSession to IDLE (phase=%d)" % _router.touch_phase())
	_router.consume_touch_ok()
	_router.clear_frame_latches()
	var desktop_actions_before := _action
	_router.handle_event(_mouse(MOUSE_BUTTON_LEFT))
	if _action != desktop_actions_before + 1:
		failures.append("desktop left click must bypass touch_tap_hover_only_predicate")
	var desktop_up := _mouse(MOUSE_BUTTON_LEFT)
	desktop_up.pressed = false
	_router.handle_event(desktop_up)
	_router.touch_tap_hover_only_predicate = Callable()
	_router.clear_pointer_latches()
	_router.clear_frame_latches()

	# 35. Battle press-time hover-only snapshot prevents mid-tap revealed skill buttons from misfiring.
	var skill_visible := [false]
	_router.touch_tap_hover_only_predicate = func(_pt: Vector2) -> bool:
		return not bool(skill_visible[0])
	var snap_actions_before := _action
	_router.handle_event(_touch(0, Vector2(380, 320), true))
	# Simulate Map1005 Ev7 drawing skill slot 3200 under the finger before release.
	skill_visible[0] = true
	_router.handle_event(_touch(0, Vector2(380, 320), false))
	if _action != snap_actions_before or _router.click_latched() or (_router.held_mask() & InputRouter.MASK_OK) != 0:
		failures.append("tap pressed while hover-only must not confirm when skill button appears before release")
	if not _router.hover_position.is_equal_approx(Vector2(380, 320)) or _router.touch_phase() != InputRouter.TouchSession.Phase.IDLE:
		failures.append("mid-tap hover-only release must still keep hover_position and return to IDLE")
	_router.clear_frame_latches()
	# Second tap when skill button is already visible at press-down confirms normally.
	_tap_once(Vector2(380, 320))
	if _action != snap_actions_before + 1 or not _router.click_latched():
		failures.append("tap pressed while skill button is already visible must emit action_pressed and latch click")
	_router.consume_touch_ok()
	_router.clear_frame_latches()
	# Multi-touch and clear_touch_state reset press-time snapshot cleanly.
	skill_visible[0] = false
	_router.handle_event(_touch(0, Vector2(380, 320), true))
	_router.handle_event(_touch(1, Vector2(420, 320), true))
	_router.handle_event(_touch(0, Vector2(380, 320), false))
	_router.handle_event(_touch(1, Vector2(420, 320), false))
	_router.consume_touch_cancel()
	_router.clear_frame_latches()
	skill_visible[0] = true
	var after_multi_actions := _action
	_tap_once(Vector2(380, 320))
	if _action != after_multi_actions + 1:
		failures.append("multi-touch must reset press-time hover-only snapshot for subsequent taps")
	_router.touch_tap_hover_only_predicate = Callable()
	_router.clear_pointer_latches()
	_router.clear_frame_latches()

	# 36. Confirm-hold transition-frame grace period pauses without resetting or locking;
	#     long gaps (>15 frames) reset cleanly without locking; genuine stop_barrier still locks.
	_router.clear_pointer_latches()
	_router.clear_frame_latches()
	_router.handle_event(_touch(0, Vector2(400, 300), true))
	# Hold 10 frames before a 5-frame inter-line gap; must resume from 10 and fire after 11 more frames.
	for _f in range(10):
		if _router.step_confirm_hold(true, false):
			failures.append("confirm hold must not fire during initial 10 frames")
	for _g in range(5):
		if _router.step_confirm_hold(false, false):
			failures.append("confirm hold must not fire during 5-frame transition gap")
	var resume_tick := -1
	for f in range(1, 15):
		if _router.step_confirm_hold(true, false):
			resume_tick = f
			break
	if resume_tick != 11 or not _router.is_touch_hold_active():
		failures.append("5-frame pre-engage gap must preserve confirm-hold progress and fire on frame 11 (got %d active=%s)" % [resume_tick, str(_router.is_touch_hold_active())])
	# After engaging, a 5-frame gap pauses and seamlessly resumes on the first eligible frame.
	for _g in range(5):
		if _router.step_confirm_hold(false, false):
			failures.append("engaged confirm hold must pause during 5-frame transition gap")
	if not _router.is_touch_hold_active() or not _router.step_confirm_hold(true, false):
		failures.append("engaged confirm hold must stay active and resume immediately after 5-frame gap")
	# Genuine stop_barrier halts, clears confirm-hold click pulse TTL, and locks until release.
	_router.emit_confirm_hold_pulse()
	if _router.step_confirm_hold(true, true):
		failures.append("stop_barrier must immediately halt active confirm hold")
	if _router.is_touch_hold_active() or _router.click_latched() or _router.left_frame_pressed():
		failures.append("stop_barrier during active touch confirm hold must cancel hold and clear pulse latch")
	if _router.step_confirm_hold(true, false):
		failures.append("confirm hold must stay locked after stop_barrier until release")
	_router.handle_event(_touch(0, Vector2(400, 300), false))
	_router.clear_pointer_latches()
	_router.clear_frame_latches()

	# Long non-eligible gap (>15 frames) without stop_barrier resets count without permanently blocking.
	_router.handle_event(_key(KEY_ENTER))
	for _f in range(10):
		_router.step_confirm_hold(true, false)
	for _g in range(InputRouter.CONFIRM_HOLD_GAP_GRACE_FRAMES + 1):
		_router.step_confirm_hold(false, false)
	var after_long_gap_tick := -1
	for f in range(1, InputRouter.CONFIRM_HOLD_DELAY_FRAMES + 5):
		if _router.step_confirm_hold(true, false):
			after_long_gap_tick = f
			break
	if after_long_gap_tick != InputRouter.CONFIRM_HOLD_DELAY_FRAMES:
		failures.append("gap >15 frames without stop_barrier must reset count without locking (got %d)" % after_long_gap_tick)
	var gap_enter_up := _key(KEY_ENTER)
	gap_enter_up.pressed = false
	_router.handle_event(gap_enter_up)
	_router.step_confirm_hold(false, false)
	_router.clear_pointer_latches()
	_router.clear_frame_latches()

	# 37. emit_confirm_hold_pulse emits action_pressed with 2-frame TTL (2->1->0) without moving hover_position.
	bridge.ResetPointer()
	_router.hover_position = Vector2(123, 234)
	_router.mouse_seen = true
	var pulse_actions_before := _action
	_router.emit_confirm_hold_pulse()
	if _action != pulse_actions_before + 1 or _router.last_input_source != "touch" or not _router.click_latched():
		failures.append("emit_confirm_hold_pulse must emit action_pressed, set touch source, and latch click")
	if not _router.hover_position.is_equal_approx(Vector2(123, 234)):
		failures.append("emit_confirm_hold_pulse must not alter hover_position (got %s)" % str(_router.hover_position))
	bridge.SetPointerPressed(_router.left_frame_pressed())
	bridge.BeginFrameInput()
	var pulse_es7_1: int = bridge.EngineStateBridge(7)
	_router.clear_frame_latches()
	bridge.SetPointerPressed(_router.left_frame_pressed())
	bridge.BeginFrameInput()
	var pulse_es7_2: int = bridge.EngineStateBridge(7)
	_router.clear_frame_latches()
	bridge.SetPointerPressed(_router.left_frame_pressed())
	bridge.BeginFrameInput()
	var pulse_es7_3: int = bridge.EngineStateBridge(7)
	if pulse_es7_1 != 2 or pulse_es7_2 != 1 or pulse_es7_3 != 0:
		failures.append("emit_confirm_hold_pulse must deliver EngineState(7) 2->1->0 across 2-frame TTL (got %d,%d,%d)" % [pulse_es7_1, pulse_es7_2, pulse_es7_3])
	_router.clear_pointer_latches()
	_router.clear_frame_latches()

	# 38. clear_wheel_latches clears frame wheel bits and notch immediately.
	_router.touch_scroll_enabled = true
	_router.handle_event(_touch(0, Vector2(500, 300), true))
	_router.handle_event(_drag(0, Vector2(500, 300 - InputRouter.TOUCH_WHEEL_STEP_PX - 4.0)))
	if _router.wheel_notch() == 0 or (_router.held_mask() & (InputRouter.MASK_UP | InputRouter.MASK_DOWN)) == 0:
		failures.append("test setup must latch wheel bits on touch scroll drag")
	_router.clear_wheel_latches()
	if _router.wheel_notch() != 0 or (_router.held_mask() & (InputRouter.MASK_UP | InputRouter.MASK_DOWN)) != 0:
		failures.append("clear_wheel_latches must clear wheel_notch and wheel mask bits for the current frame")
	_router.handle_event(_touch(0, Vector2(500, 240), false))
	_router.touch_scroll_enabled = false
	_router.clear_pointer_latches()
	_router.clear_frame_latches()

	# 39. Pinch-in and two-finger swipe-up emit touch_ui_hide_toggled strictly when drawer is closed.
	var ui_hide_events: Array[int] = []
	var sidebar_events: Array[bool] = []
	_router.touch_ui_hide_toggled.connect(func() -> void: ui_hide_events.append(1))
	_router.touch_sidebar_swipe.connect(func(open_flag: bool) -> void: sidebar_events.append(open_flag))
	var cancel_before_pinch := _cancel
	_router.sidebar_open_hint = false
	_router.clock_msec_override = 10000
	_router.handle_event(_touch(0, Vector2(300, 300), true))
	_router.handle_event(_touch(1, Vector2(600, 300), true))
	_router.clock_msec_override = 10200
	_router.handle_event(_drag(0, Vector2(410, 300)))
	_router.handle_event(_drag(1, Vector2(490, 300)))
	_router.handle_event(_touch(0, Vector2(410, 300), false))
	_router.handle_event(_touch(1, Vector2(490, 300), false))
	if ui_hide_events.size() != 1 or _cancel != cancel_before_pinch:
		failures.append("pinch-in must emit touch_ui_hide_toggled once without cancel (hide=%d cancel=%d)" % [ui_hide_events.size(), _cancel - cancel_before_pinch])
	# Pinch slower than 600ms must not trigger.
	_router.clock_msec_override = 11000
	_router.handle_event(_touch(0, Vector2(300, 300), true))
	_router.handle_event(_touch(1, Vector2(600, 300), true))
	_router.clock_msec_override = 11700
	_router.handle_event(_drag(0, Vector2(410, 300)))
	_router.handle_event(_drag(1, Vector2(490, 300)))
	_router.handle_event(_touch(0, Vector2(410, 300), false))
	_router.handle_event(_touch(1, Vector2(490, 300), false))
	if ui_hide_events.size() != 1:
		failures.append("slow pinch (>600ms) must not emit touch_ui_hide_toggled (got %d)" % ui_hide_events.size())
	# Two-finger swipe-up with drawer closed emits touch_ui_hide_toggled (never sidebar close).
	sidebar_events.clear()
	_router.sidebar_open_hint = false
	_router.clock_msec_override = 12000
	_router.handle_event(_touch(0, Vector2(400, 380), true))
	_router.handle_event(_touch(1, Vector2(520, 380), true))
	_router.clock_msec_override = 12120
	_router.handle_event(_drag(0, Vector2(400, 300)))
	_router.handle_event(_drag(1, Vector2(520, 300)))
	_router.handle_event(_touch(0, Vector2(400, 300), false))
	_router.handle_event(_touch(1, Vector2(520, 300), false))
	if ui_hide_events.size() != 2 or not sidebar_events.is_empty():
		failures.append("two-finger swipe-up with drawer closed must emit touch_ui_hide_toggled only (hide=%d sidebar=%s)" % [ui_hide_events.size(), str(sidebar_events)])
	# Two-finger swipe-up with drawer open closes drawer and MUST NOT emit touch_ui_hide_toggled.
	sidebar_events.clear()
	_router.sidebar_open_hint = true
	_router.clock_msec_override = 13000
	_router.handle_event(_touch(0, Vector2(400, 380), true))
	_router.handle_event(_touch(1, Vector2(520, 380), true))
	_router.clock_msec_override = 13120
	_router.handle_event(_drag(0, Vector2(400, 300)))
	_router.handle_event(_drag(1, Vector2(520, 300)))
	_router.handle_event(_touch(0, Vector2(400, 300), false))
	_router.handle_event(_touch(1, Vector2(520, 300), false))
	if ui_hide_events.size() != 2 or sidebar_events != [false]:
		failures.append("two-finger swipe-up with drawer open must close drawer without toggling CG UI hide (hide=%d sidebar=%s)" % [ui_hide_events.size(), str(sidebar_events)])
	_router.sidebar_open_hint = false
	_router.clock_msec_override = -1
	_router.clear_pointer_latches()
	_router.clear_frame_latches()

	# 40. Native joypad support (B3): D-pad, left-stick 0.45 deadzone, A/B confirm-hold,
	#     LB/RB wheel paging, Y/X/Start/Back shortcut signals, Shift+A passthrough, and modal isolation.
	var joy_backlog := [0]
	var joy_cg := [0]
	var joy_drawer := [0]
	var joy_audio := [0]
	_router.joy_backlog_toggled.connect(func() -> void: joy_backlog[0] += 1)
	_router.joy_cg_hide_toggled.connect(func() -> void: joy_cg[0] += 1)
	_router.joy_drawer_toggled.connect(func() -> void: joy_drawer[0] += 1)
	_router.joy_audio_settings_toggled.connect(func() -> void: joy_audio[0] += 1)

	# D-pad four directions + held mask + release.
	_moves.clear()
	_router.handle_event(_joy_btn(JOY_BUTTON_DPAD_UP, true))
	if _router.last_input_source != "joypad" or _router.is_pointer_input() or (_router.held_mask() & InputRouter.MASK_UP) == 0 or not _moves.has(Vector2i(0, -1)):
		failures.append("JOY_BUTTON_DPAD_UP must set joypad source, MASK_UP, and move(0,-1)")
	_router.handle_event(_joy_btn(JOY_BUTTON_DPAD_UP, false))
	if (_router.held_mask() & InputRouter.MASK_UP) != 0:
		failures.append("releasing JOY_BUTTON_DPAD_UP must clear MASK_UP")

	# Left stick deadzone 0.45: 0.44 ignored, 0.50 activates MASK_RIGHT + move(1,0), 0.10 releases.
	_moves.clear()
	_router.handle_event(_joy_axis(JOY_AXIS_LEFT_X, 0.44))
	if (_router.held_mask() & InputRouter.MASK_RIGHT) != 0 or not _moves.is_empty():
		failures.append("left stick 0.44 (< 0.45 deadzone) must not trigger MASK_RIGHT or move")
	_router.handle_event(_joy_axis(JOY_AXIS_LEFT_X, 0.50))
	if (_router.held_mask() & InputRouter.MASK_RIGHT) == 0 or _moves != [Vector2i(1, 0)]:
		failures.append("left stick 0.50 (>= 0.45) must set MASK_RIGHT and emit move(1,0)")
	_router.handle_event(_joy_axis(JOY_AXIS_LEFT_X, 0.80))
	if _moves.size() != 1:
		failures.append("sustained left stick motion without direction change must not spam move_pressed")
	_router.handle_event(_joy_axis(JOY_AXIS_LEFT_X, 0.10))
	if (_router.held_mask() & InputRouter.MASK_RIGHT) != 0:
		failures.append("returning left stick inside deadzone must clear MASK_RIGHT")

	# JOY_BUTTON_A -> MASK_OK + action_pressed + confirm-hold; JOY_BUTTON_B -> MASK_CANCEL + cancel_pressed.
	var joy_act_before := _action
	_router.handle_event(_joy_btn(JOY_BUTTON_A, true))
	if _action != joy_act_before + 1 or (_router.held_mask() & InputRouter.MASK_OK) == 0 or not _router.is_confirm_hold_candidate():
		failures.append("JOY_BUTTON_A must emit action_pressed, set MASK_OK, and arm confirm-hold")
	var joy_hold_fired := false
	for _jf in range(InputRouter.CONFIRM_HOLD_DELAY_FRAMES):
		if _router.step_confirm_hold(true, false):
			joy_hold_fired = true
	if not joy_hold_fired:
		failures.append("holding JOY_BUTTON_A must trigger step_confirm_hold fast-forward")
	_router.handle_event(_joy_btn(JOY_BUTTON_A, false))
	if (_router.held_mask() & InputRouter.MASK_OK) != 0 or _router.is_confirm_hold_candidate():
		failures.append("releasing JOY_BUTTON_A must clear MASK_OK and confirm-hold")

	var joy_can_before := _cancel
	_router.handle_event(_joy_btn(JOY_BUTTON_B, true))
	if _cancel != joy_can_before + 1 or (_router.held_mask() & InputRouter.MASK_CANCEL) == 0:
		failures.append("JOY_BUTTON_B must emit cancel_pressed and set MASK_CANCEL")
	_router.handle_event(_joy_btn(JOY_BUTTON_B, false))
	if (_router.held_mask() & InputRouter.MASK_CANCEL) != 0:
		failures.append("releasing JOY_BUTTON_B must clear MASK_CANCEL")

	# LB / RB -> wheel paging pulse (+1/-1 notch and wheel_pressed -1/+1).
	_wheel.clear()
	_router.clear_frame_latches()
	_router.handle_event(_joy_btn(JOY_BUTTON_LEFT_SHOULDER, true))
	if _wheel != [-1] or _router.wheel_notch() != 1 or (_router.held_mask() & InputRouter.MASK_UP) == 0:
		failures.append("LB must emit wheel_pressed(-1), wheel_notch=+1, and MASK_UP (got wheel=%s notch=%d)" % [str(_wheel), _router.wheel_notch()])
	_router.clear_frame_latches()
	_router.consume_wheel_pulse()
	_router.handle_event(_joy_btn(JOY_BUTTON_RIGHT_SHOULDER, true))
	if _wheel != [-1, 1] or _router.wheel_notch() != -1 or (_router.held_mask() & InputRouter.MASK_DOWN) == 0:
		failures.append("RB must emit wheel_pressed(+1), wheel_notch=-1, and MASK_DOWN (got wheel=%s notch=%d)" % [str(_wheel), _router.wheel_notch()])
	_router.consume_wheel_pulse()
	_router.clear_frame_latches()

	# Y / X / Start / Back shortcut signals.
	_router.handle_event(_joy_btn(JOY_BUTTON_Y, true))
	_router.handle_event(_joy_btn(JOY_BUTTON_X, true))
	_router.handle_event(_joy_btn(JOY_BUTTON_START, true))
	_router.handle_event(_joy_btn(JOY_BUTTON_BACK, true))
	if joy_backlog[0] != 1 or joy_cg[0] != 1 or joy_drawer[0] != 1 or joy_audio[0] != 1:
		failures.append("Y/X/Start/Back must emit dedicated joy shortcut signals (got %d,%d,%d,%d)" % [joy_backlog[0], joy_cg[0], joy_drawer[0], joy_audio[0]])

	# Modal isolation: with modal_open_hint=true, joypad buttons/stick must NOT leak into VM mask/wheel,
	# X (CG hide) is blocked, while B (cancel), Y/Start/Back, and DPAD/LB navigation still emit.
	_router.modal_open_hint = true
	_router.clear_pointer_latches()
	_router.clear_frame_latches()
	var modal_act_before := _action
	var modal_can_before := _cancel
	var modal_cg_before: int = joy_cg[0]
	_router.handle_event(_joy_btn(JOY_BUTTON_A, true))
	_router.handle_event(_joy_btn(JOY_BUTTON_DPAD_DOWN, true))
	_router.handle_event(_joy_axis(JOY_AXIS_LEFT_Y, 0.85))
	_router.handle_event(_joy_btn(JOY_BUTTON_LEFT_SHOULDER, true))
	_router.handle_event(_joy_btn(JOY_BUTTON_X, true))
	_router.handle_event(_joy_btn(JOY_BUTTON_B, true))
	if _action != modal_act_before or _router.held_mask() != 0 or _router.wheel_notch() != 0:
		failures.append("modal_open_hint=true must isolate joypad from VM held_mask/wheel_notch/action_pressed (mask=%d notch=%d)" % [_router.held_mask(), _router.wheel_notch()])
	if joy_cg[0] != modal_cg_before:
		failures.append("modal_open_hint=true must block JOY_BUTTON_X CG hide toggle")
	if _cancel != modal_can_before + 1:
		failures.append("modal_open_hint=true must still allow JOY_BUTTON_B cancel_pressed to close modal")
	_router.modal_open_hint = false
	_router.clear_pointer_latches()
	_router.clear_frame_latches()

	# Shift+A passes through InputRouter untouched so GameRoot can toggle Auto-Read without moving left.
	_moves.clear()
	var shift_a := _key(KEY_A)
	shift_a.shift_pressed = true
	if _router.handle_event(shift_a) or not _moves.is_empty():
		failures.append("Shift+A must pass through InputRouter without emitting left move")
	_router.handle_event(_key(KEY_A))
	if _moves != [Vector2i(-1, 0)]:
		failures.append("plain KEY_A must still emit left move (-1,0)")

	# 41. G2: Multi-joypad single-active takeover (Last-Active-Input) + <=0.35 drift anti-hijack.
	_router.clear_pointer_latches()
	_router.clear_frame_latches()
	_router.active_joypad_id = -1
	_moves.clear()
	_router.handle_event(_joy_btn(JOY_BUTTON_DPAD_RIGHT, true, 1))
	if _router.active_joypad_id != 1 or _router.logical_joy_dir != Vector2i(1, 0):
		failures.append("device 1 button press must take over active_joypad_id=1 (never hardcode device 0)")
	# Device 2 low-amplitude drift <= 0.35 must be ignored and must not hijack active_joypad_id.
	_router.handle_event(_joy_axis(JOY_AXIS_LEFT_Y, 0.34, 2))
	if _router.active_joypad_id != 1 or _router.logical_joy_dir != Vector2i(1, 0):
		failures.append("device 2 drift 0.34 (<=0.35) must not hijack active_joypad_id=1 or alter logical_joy_dir")
	# Non-active device 2 button release must not clear device 1 held state.
	_router.handle_event(_joy_btn(JOY_BUTTON_DPAD_RIGHT, false, 2))
	if _router.logical_joy_dir != Vector2i(1, 0):
		failures.append("non-active device release must not clear active device held direction")
	# Device 2 deflection > 0.35 (e.g. 0.65) takes over and clears device 1's stale state.
	_router.handle_event(_joy_axis(JOY_AXIS_LEFT_Y, 0.65, 2))
	if _router.active_joypad_id != 2 or _router.logical_joy_dir != Vector2i(0, 1) or (_router.held_mask() & InputRouter.MASK_RIGHT) != 0:
		failures.append("device 2 deflection 0.65 (>0.35) must take over active_joypad_id=2 and clear device 1 state (id=%d dir=%s mask=%d)" % [_router.active_joypad_id, str(_router.logical_joy_dir), _router.held_mask()])
	_router.clear_pointer_latches()

	# 42. G3: Left-stick axial hysteresis (0.50/0.30, map 0.30/0.20, 1.25x dominance) + D-Pad priority / SOCD.
	_router.active_joypad_id = 0
	_router.joy_map_move_hint = false
	_moves.clear()
	_router.handle_event(_joy_axis(JOY_AXIS_LEFT_X, 0.49))
	if _router.logical_joy_dir != Vector2i.ZERO or not _moves.is_empty():
		failures.append("left stick 0.49 (<0.50 enter) must stay neutral")
	_router.handle_event(_joy_axis(JOY_AXIS_LEFT_X, 0.52))
	if _router.logical_joy_dir != Vector2i(1, 0) or _moves != [Vector2i(1, 0)]:
		failures.append("left stick 0.52 (>=0.50 enter) must activate (1,0)")
	_router.handle_event(_joy_axis(JOY_AXIS_LEFT_X, 0.34))
	if _router.logical_joy_dir != Vector2i(1, 0):
		failures.append("left stick 0.34 (>=0.30 exit hysteresis) must stay (1,0)")
	_router.handle_event(_joy_axis(JOY_AXIS_LEFT_X, 0.28))
	if _router.logical_joy_dir != Vector2i.ZERO:
		failures.append("left stick 0.28 (<0.30 exit hysteresis) must return neutral")
	# Diagonal dominance 1.25x prevents accidental menu column slip.
	_moves.clear()
	_router.handle_event(_joy_axis(JOY_AXIS_LEFT_X, 0.0))
	_router.handle_event(_joy_axis(JOY_AXIS_LEFT_Y, 0.0))
	_router.handle_event(_joy_axis(JOY_AXIS_LEFT_X, 0.80))
	_router.handle_event(_joy_axis(JOY_AXIS_LEFT_Y, 0.70))
	if _router.logical_joy_dir != Vector2i(1, 0) or _moves != [Vector2i(1, 0)]:
		failures.append("diagonal tilt (0.80, 0.70) below 1.25x dominance must hold (1,0) without double move (dir=%s moves=%s)" % [str(_router.logical_joy_dir), str(_moves)])
	_router.handle_event(_joy_axis(JOY_AXIS_LEFT_X, 0.55))
	_router.handle_event(_joy_axis(JOY_AXIS_LEFT_Y, 0.80))
	if _router.logical_joy_dir != Vector2i(0, 1) or _moves != [Vector2i(1, 0), Vector2i(0, 1)]:
		failures.append("dominant vertical push (0.55, 0.80 >= 1.25x) must switch cleanly to (0,1)")
	# Map-mode tightened hysteresis (0.30 / 0.20).
	_router.clear_joypad_state()
	_router.joy_map_move_hint = true
	_router.handle_event(_joy_axis(JOY_AXIS_LEFT_X, 0.32))
	if _router.logical_joy_dir != Vector2i(1, 0):
		failures.append("map-mode left stick 0.32 (>=0.30) must enter (1,0)")
	_router.handle_event(_joy_axis(JOY_AXIS_LEFT_X, 0.22))
	if _router.logical_joy_dir != Vector2i(1, 0):
		failures.append("map-mode left stick 0.22 (>=0.20) must hold (1,0)")
	_router.handle_event(_joy_axis(JOY_AXIS_LEFT_X, 0.18))
	if _router.logical_joy_dir != Vector2i.ZERO:
		failures.append("map-mode left stick 0.18 (<0.20) must release to neutral")
	_router.joy_map_move_hint = false
	# D-Pad priority over Left Stick + SOCD opposing neutral cleaning.
	_router.clear_joypad_state()
	_router.handle_event(_joy_axis(JOY_AXIS_LEFT_X, 0.85))
	_router.handle_event(_joy_btn(JOY_BUTTON_DPAD_UP, true))
	if _router.logical_joy_dir != Vector2i(0, -1) or (_router.held_mask() & InputRouter.MASK_RIGHT) != 0 or (_router.held_mask() & InputRouter.MASK_UP) == 0:
		failures.append("D-Pad must take priority over Left Stick (dir=%s mask=%d)" % [str(_router.logical_joy_dir), _router.held_mask()])
	_router.handle_event(_joy_btn(JOY_BUTTON_DPAD_DOWN, true))
	if _router.logical_joy_dir != Vector2i.ZERO or (_router.held_mask() & (InputRouter.MASK_UP | InputRouter.MASK_DOWN | InputRouter.MASK_RIGHT)) != 0:
		failures.append("D-Pad UP+DOWN SOCD must clean to neutral while still suppressing Left Stick (dir=%s mask=%d)" % [str(_router.logical_joy_dir), _router.held_mask()])
	_router.handle_event(_joy_btn(JOY_BUTTON_DPAD_UP, false))
	if _router.logical_joy_dir != Vector2i(0, 1):
		failures.append("releasing D-Pad UP while DOWN held must resume (0,1)")
	_router.handle_event(_joy_btn(JOY_BUTTON_DPAD_DOWN, false))
	if _router.logical_joy_dir != Vector2i(1, 0):
		failures.append("releasing all D-Pad buttons must fall back to held Left Stick (1,0)")
	_router.clear_joypad_state()

	# 43. G3: Time-driven repeat (400ms initial, 100ms normal, 55ms fast after 1.5s) + non-repeat safety.
	var joy_mute := [0]
	_router.joy_mute_toggled.connect(func() -> void: joy_mute[0] += 1)
	_moves.clear()
	_router.handle_event(_joy_btn(JOY_BUTTON_DPAD_DOWN, true))
	if _moves.size() != 1:
		failures.append("initial D-Pad DOWN must emit 1 move")
	_router.step_joypad_repeat(0.39)
	if _moves.size() != 1:
		failures.append("step_joypad_repeat(0.39) must not fire before 400ms initial delay (got %d)" % _moves.size())
	_router.step_joypad_repeat(0.02)
	if _moves.size() != 2:
		failures.append("step_joypad_repeat at 410ms must fire 1st repeat (got %d)" % _moves.size())
	_router.step_joypad_repeat(0.08)
	if _moves.size() != 2:
		failures.append("step_joypad_repeat at 490ms (<100ms interval) must not fire yet (got %d)" % _moves.size())
	_router.step_joypad_repeat(0.02)
	if _moves.size() != 3:
		failures.append("step_joypad_repeat at 510ms must fire 2nd repeat at 100ms interval (got %d)" % _moves.size())
	# Advance past 1.50s total hold time and verify 55ms accelerated interval.
	for _rstep in range(11):
		_router.step_joypad_repeat(0.10)
	var before_fast := _moves.size()
	_router.step_joypad_repeat(0.06)
	if _moves.size() != before_fast + 1:
		failures.append("after 1.50s hold, 60ms delta must fire 55ms accelerated repeat (before=%d after=%d)" % [before_fast, _moves.size()])
	_router.handle_event(_joy_btn(JOY_BUTTON_DPAD_DOWN, false))
	# LB repeat emits wheel_pressed(-1); confirm/cancel/shortcuts NEVER repeat.
	_wheel.clear()
	_router.handle_event(_joy_btn(JOY_BUTTON_LEFT_SHOULDER, true))
	_router.step_joypad_repeat(0.41)
	if _wheel != [-1, -1]:
		failures.append("holding LB for 410ms must repeat wheel_pressed(-1) (got %s)" % str(_wheel))
	_router.handle_event(_joy_btn(JOY_BUTTON_LEFT_SHOULDER, false))
	_router.consume_wheel_pulse()
	_router.clear_frame_latches()
	var nr_act := _action
	var nr_can := _cancel
	var nr_bl: int = joy_backlog[0]
	var nr_cg: int = joy_cg[0]
	var nr_dr: int = joy_drawer[0]
	var nr_au: int = joy_audio[0]
	var nr_mu: int = joy_mute[0]
	_router.handle_event(_joy_btn(JOY_BUTTON_A, true))
	_router.handle_event(_joy_btn(JOY_BUTTON_B, true))
	_router.handle_event(_joy_btn(JOY_BUTTON_Y, true))
	_router.handle_event(_joy_btn(JOY_BUTTON_X, true))
	_router.handle_event(_joy_btn(JOY_BUTTON_START, true))
	_router.handle_event(_joy_btn(JOY_BUTTON_BACK, true))
	_router.handle_event(_joy_btn(JOY_BUTTON_LEFT_STICK, true))
	for _nr in range(20):
		_router.step_joypad_repeat(0.10)
	if _action != nr_act + 1 or _cancel != nr_can + 1 \
			or joy_backlog[0] != nr_bl + 1 or joy_cg[0] != nr_cg + 1 \
			or joy_drawer[0] != nr_dr + 1 or joy_audio[0] != nr_au + 1 or joy_mute[0] != nr_mu + 1:
		failures.append("confirm/cancel/Y/X/Start/Back/L3 must NEVER auto-repeat during step_joypad_repeat")
	_router.clear_joypad_state()

	# 44. G4: LT/RT Schmitt hysteresis (0.50/0.25) + Android #108982 0.5-stuck dynamic baseline (0.78/0.62) & recovery.
	_router.android_platform_override = 0
	_router.handle_event(_joy_axis(JOY_AXIS_TRIGGER_RIGHT, 0.49))
	if _router.is_joy_trigger_pressed(true) or _router.is_confirm_hold_candidate():
		failures.append("RT 0.49 (<0.50) must not trigger press or confirm-hold")
	_router.handle_event(_joy_axis(JOY_AXIS_TRIGGER_RIGHT, 0.52))
	if not _router.is_joy_trigger_pressed(true) or not _router.is_confirm_hold_candidate():
		failures.append("RT 0.52 (>=0.50) with cursor hidden must press and arm confirm-hold fast-forward")
	_router.handle_event(_joy_axis(JOY_AXIS_TRIGGER_RIGHT, 0.26))
	if not _router.is_joy_trigger_pressed(true):
		failures.append("RT 0.26 (>0.25 hysteresis off) must remain pressed")
	_router.handle_event(_joy_axis(JOY_AXIS_TRIGGER_RIGHT, 0.24))
	if _router.is_joy_trigger_pressed(true) or _router.is_confirm_hold_candidate():
		failures.append("RT 0.24 (<=0.25) must release trigger and confirm-hold")
	# Simulate Android #108982 right trigger stuck at 0.50 after full press >0.90.
	_router.android_platform_override = 1
	_router.clock_msec_override = 1000
	_router.handle_event(_joy_axis(JOY_AXIS_TRIGGER_RIGHT, 0.96))
	if not _router.is_joy_trigger_pressed(true) or _router.is_joy_trigger_elevated(true):
		failures.append("Android RT 0.96 must press without elevating yet")
	_router.clock_msec_override = 1020
	_router.handle_event(_joy_axis(JOY_AXIS_TRIGGER_RIGHT, 0.50))
	if _router.is_joy_trigger_elevated(true):
		failures.append("Android RT dropping to 0.50 must wait 150ms before elevating")
	_router.clock_msec_override = 1180
	_router.step_joypad_repeat(0.16)
	if not _router.is_joy_trigger_elevated(true) or _router.is_joy_trigger_pressed(true):
		failures.append("Android RT stuck in 0.45..0.55 for >=150ms must auto-elevate to 0.78/0.62 and release")
	_router.handle_event(_joy_axis(JOY_AXIS_TRIGGER_RIGHT, 0.75))
	if _router.is_joy_trigger_pressed(true):
		failures.append("Elevated Android RT 0.75 (<0.78) must not trigger")
	_router.handle_event(_joy_axis(JOY_AXIS_TRIGGER_RIGHT, 0.80))
	if not _router.is_joy_trigger_pressed(true):
		failures.append("Elevated Android RT 0.80 (>=0.78) must trigger")
	_router.handle_event(_joy_axis(JOY_AXIS_TRIGGER_RIGHT, 0.65))
	if not _router.is_joy_trigger_pressed(true):
		failures.append("Elevated Android RT 0.65 (>0.62) must stay pressed")
	_router.handle_event(_joy_axis(JOY_AXIS_TRIGGER_RIGHT, 0.50))
	if _router.is_joy_trigger_pressed(true):
		failures.append("Elevated Android RT 0.50 (<=0.62) must release")
	_router.handle_event(_joy_axis(JOY_AXIS_TRIGGER_RIGHT, 0.10))
	if _router.is_joy_trigger_elevated(true):
		failures.append("Android RT dropping <0.15 must recover default 0.50/0.25 thresholds")
	_router.android_platform_override = -1
	_router.clock_msec_override = -1
	_router.clear_joypad_state()

	# 45. G5: Right-stick scaled radial deadzone (0.18/0.95), 1024x576 clamp, RT/R3/LT cursor clicks,
	#     2.5s idle + 0.25s fade-out hide, and real mouse >6px takeover.
	_router.hover_position = Vector2(500.0, 300.0)
	_router.mouse_seen = true
	_router.virtual_cursor_sensitivity = 1.0
	_router.handle_event(_joy_axis(JOY_AXIS_RIGHT_X, 0.17))
	if _router.virtual_cursor_visible or _router.virtual_cursor_velocity() != Vector2.ZERO:
		failures.append("right stick 0.17 (<=0.18 inner deadzone) must keep virtual cursor hidden and velocity zero")
	_router.handle_event(_joy_axis(JOY_AXIS_RIGHT_X, 1.0))
	if not _router.virtual_cursor_visible or not is_equal_approx(_router.virtual_cursor_velocity().x, InputRouter.JOY_CURSOR_MAX_SPEED):
		failures.append("right stick 1.0 (>=0.95 outer deadzone) must wake cursor at 620 px/s (vis=%s vel=%s)" % [str(_router.virtual_cursor_visible), str(_router.virtual_cursor_velocity())])
	_router.step_virtual_cursor(3.0)
	if not is_equal_approx(_router.hover_position.x, 1023.0) or not is_equal_approx(_router.virtual_cursor_position.x, 1023.0):
		failures.append("virtual cursor must clamp to 1024x576 logical bounds (size - 1) (pos=%s)" % str(_router.hover_position))
	# Virtual cursor RT/R3 left click and LT right click in game mode.
	var vc_act := _action
	_router.handle_event(_joy_axis(JOY_AXIS_TRIGGER_RIGHT, 0.85))
	if _action != vc_act + 1 or not _router.pointer_pressed or not _router.click_latched() or not _router.is_pointer_input():
		failures.append("RT while virtual cursor visible must emit pointer action_pressed and latch pointer_pressed")
	_router.handle_event(_joy_axis(JOY_AXIS_TRIGGER_RIGHT, 0.0))
	if _router.pointer_pressed:
		failures.append("releasing RT must release virtual cursor pointer_pressed")
	_router.handle_event(_joy_btn(JOY_BUTTON_RIGHT_STICK, true))
	if _action != vc_act + 2 or not _router.pointer_pressed:
		failures.append("R3 while virtual cursor visible must trigger virtual left click")
	_router.handle_event(_joy_btn(JOY_BUTTON_RIGHT_STICK, false))
	var vc_can := _cancel
	_router.handle_event(_joy_axis(JOY_AXIS_TRIGGER_LEFT, 0.85))
	if _cancel != vc_can + 1 or not _router.right_pressed:
		failures.append("LT while virtual cursor visible must trigger virtual right click cancel")
	_router.handle_event(_joy_axis(JOY_AXIS_TRIGGER_LEFT, 0.0))
	if _router.right_pressed:
		failures.append("releasing LT must release virtual cursor right_pressed")
	# Center right stick -> 2.5s idle hold -> 0.25s fade-out -> hidden.
	_router.handle_event(_joy_axis(JOY_AXIS_RIGHT_X, 0.0))
	_router.step_virtual_cursor(2.4)
	if not _router.virtual_cursor_visible or not is_equal_approx(_router.virtual_cursor_alpha, 1.0):
		failures.append("virtual cursor must remain fully visible before 2.5s idle timeout")
	_router.step_virtual_cursor(0.22)
	if not _router.virtual_cursor_visible or _router.virtual_cursor_alpha <= 0.0 or _router.virtual_cursor_alpha >= 1.0:
		failures.append("virtual cursor must fade smoothly during 0.25s fade-out window (alpha=%s)" % str(_router.virtual_cursor_alpha))
	_router.step_virtual_cursor(0.20)
	if _router.virtual_cursor_visible or _router.virtual_cursor_alpha != 0.0:
		failures.append("virtual cursor must hide cleanly after 2.5s + 0.25s fade-out")
	# Real mouse cumulative >6px takeover & in-place re-wake.
	_router.hover_position = Vector2(400.0, 260.0)
	_router.mouse_seen = true
	_router.handle_event(_joy_axis(JOY_AXIS_RIGHT_X, 0.6))
	_router.handle_event(_joy_axis(JOY_AXIS_RIGHT_X, 0.0))
	var mm_small := InputEventMouseMotion.new()
	mm_small.position = Vector2(403.0, 260.0)
	mm_small.relative = Vector2(3.0, 0.0)
	_router.handle_event(mm_small)
	if not _router.virtual_cursor_visible:
		failures.append("small real mouse jitter <=6px must NOT hide virtual cursor")
	var mm_big := InputEventMouseMotion.new()
	mm_big.position = Vector2(407.0, 260.0)
	mm_big.relative = Vector2(4.0, 0.0)
	_router.handle_event(mm_big)
	if _router.virtual_cursor_visible or _router.last_input_source != "mouse" or not _router.hover_position.is_equal_approx(Vector2(407.0, 260.0)):
		failures.append("real mouse cumulative >6px must hide virtual cursor and hand over to mouse")
	_router.handle_event(_joy_axis(JOY_AXIS_RIGHT_X, 0.6))
	if not _router.virtual_cursor_visible or not _router.virtual_cursor_position.is_equal_approx(Vector2(407.0, 260.0)):
		failures.append("re-deflecting right stick must wake virtual cursor in place at current hover_position")
	_router.clear_joypad_state()
	_router.clear_frame_latches()

	# 46. G6: gamepad_swap_confirm_cancel=true swaps A/B cleanly + G2 disconnect full state zeroing.
	_router.gamepad_swap_confirm_cancel = true
	var sw_act := _action
	var sw_can := _cancel
	_router.handle_event(_joy_btn(JOY_BUTTON_B, true))
	if _action != sw_act + 1 or (_router.held_mask() & InputRouter.MASK_OK) == 0 or not _router.is_confirm_hold_candidate():
		failures.append("with swap=true, JOY_BUTTON_B must act as confirm (MASK_OK + action_pressed + confirm-hold)")
	_router.handle_event(_joy_btn(JOY_BUTTON_B, false))
	_router.handle_event(_joy_btn(JOY_BUTTON_A, true))
	if _cancel != sw_can + 1 or (_router.held_mask() & InputRouter.MASK_CANCEL) == 0:
		failures.append("with swap=true, JOY_BUTTON_A must act as cancel (MASK_CANCEL + cancel_pressed)")
	_router.handle_event(_joy_btn(JOY_BUTTON_A, false))
	_router.gamepad_swap_confirm_cancel = false

	# Disconnect event emits joy_connection_notice and zeroes all held keys, directions, and cursor velocity.
	var notices: Array = []
	_router.joy_connection_notice.connect(func(conn: bool, dname: String) -> void: notices.append([conn, dname]))
	_router.handle_joy_connection_changed(3, true, "DualSense Test")
	_router.handle_event(_joy_btn(JOY_BUTTON_A, true, 3))
	_router.handle_event(_joy_btn(JOY_BUTTON_DPAD_UP, true, 3))
	_router.handle_event(_joy_axis(JOY_AXIS_RIGHT_X, 0.9, 3))
	_router.handle_joy_connection_changed(3, false)
	if _router.active_joypad_id != -1 or _router.held_mask() != 0 or _router.logical_joy_dir != Vector2i.ZERO \
			or _router.virtual_cursor_velocity() != Vector2.ZERO or _router.has_joypad_button_held() \
			or notices.size() != 2 or notices[0] != [true, "DualSense Test"] or notices[1] != [false, "DualSense Test"]:
		failures.append("disconnecting active joypad must emit notice with cached name and zero all state (id=%d mask=%d notices=%s)" % [_router.active_joypad_id, _router.held_mask(), str(notices)])

	# 47. P2 timing: last_input_source must be updated BEFORE _set_touch_mode(false) emits touch_mode_changed.
	var seen_sources_on_touch_exit: Array = []
	var touch_exit_cb := func(active: bool) -> void:
		if not active:
			seen_sources_on_touch_exit.append(_router.last_input_source)
	_router.touch_mode_changed.connect(touch_exit_cb)
	# 47a. Joypad button
	_router.clear_joypad_state()
	_router.set_touch_mode_from_host(true)
	_router.last_input_source = "touch"
	_router.handle_event(_joy_btn(JOY_BUTTON_DPAD_RIGHT, true, 0))
	_router.handle_event(_joy_btn(JOY_BUTTON_DPAD_RIGHT, false, 0))
	# 47b. Joypad left stick
	_router.clear_joypad_state()
	_router.set_touch_mode_from_host(true)
	_router.last_input_source = "touch"
	_router.handle_event(_joy_axis(JOY_AXIS_LEFT_X, 0.85, 0))
	_router.handle_event(_joy_axis(JOY_AXIS_LEFT_X, 0.0, 0))
	# 47c. Joypad right stick
	_router.clear_joypad_state()
	_router.set_touch_mode_from_host(true)
	_router.last_input_source = "touch"
	_router.handle_event(_joy_axis(JOY_AXIS_RIGHT_X, 0.85, 0))
	_router.handle_event(_joy_axis(JOY_AXIS_RIGHT_X, 0.0, 0))
	# 47d. Joypad trigger (RT)
	_router.clear_joypad_state()
	_router.set_touch_mode_from_host(true)
	_router.last_input_source = "touch"
	_router.handle_event(_joy_axis(JOY_AXIS_TRIGGER_RIGHT, 0.90, 0))
	_router.handle_event(_joy_axis(JOY_AXIS_TRIGGER_RIGHT, 0.0, 0))
	# 47e. Keyboard & mouse exiting touch mode after stale joypad source must report keyboard/mouse (not joypad)
	_router.clear_joypad_state()
	_router.set_touch_mode_from_host(true)
	_router.last_input_source = "joypad"
	_router.handle_event(_key(KEY_RIGHT))
	_router.set_touch_mode_from_host(true)
	_router.last_input_source = "joypad"
	var mm_exit := InputEventMouseMotion.new()
	mm_exit.position = Vector2(220.0, 180.0)
	_router.handle_event(mm_exit)
	_router.set_touch_mode_from_host(true)
	_router.last_input_source = "joypad"
	_router.handle_event(_mouse(MOUSE_BUTTON_LEFT))
	var mb_exit_up := _mouse(MOUSE_BUTTON_LEFT)
	mb_exit_up.pressed = false
	_router.handle_event(mb_exit_up)
	_router.touch_mode_changed.disconnect(touch_exit_cb)
	var expected_exit_sources := ["joypad", "joypad", "joypad", "joypad", "keyboard", "mouse", "mouse"]
	if seen_sources_on_touch_exit != expected_exit_sources:
		failures.append("touch_mode_changed(false) must observe updated last_input_source synchronously (expected=%s got=%s)" % [str(expected_exit_sources), str(seen_sources_on_touch_exit)])

	# 48. Modal RT hold + _reset_joypad_controls dispatches synthetic mouse release & drag motion carries button_mask.
	_router.clear_joypad_state()
	_router.modal_open_hint = true
	var emu_evs: Array = []
	var emu_cb := func(ev: InputEvent) -> void: emu_evs.append(ev)
	_router.virtual_cursor_emulated_event.connect(emu_cb)
	_router.handle_event(_joy_axis(JOY_AXIS_RIGHT_X, 0.80))
	_router.step_virtual_cursor(0.05)
	_router.handle_event(_joy_axis(JOY_AXIS_TRIGGER_RIGHT, 0.90))
	_router.step_virtual_cursor(0.05)
	var saw_drag_mask := false
	for ev in emu_evs:
		if ev is InputEventMouseMotion and ((ev as InputEventMouseMotion).button_mask & MOUSE_BUTTON_MASK_LEFT) != 0:
			saw_drag_mask = true
	if not saw_drag_mask:
		failures.append("modal virtual cursor motion while RT held must set MOUSE_BUTTON_MASK_LEFT for dragging")
	emu_evs.clear()
	_router.clear_joypad_state()
	var saw_release_mb := false
	for ev in emu_evs:
		if ev is InputEventMouseButton and (ev as InputEventMouseButton).button_index == MOUSE_BUTTON_LEFT and not (ev as InputEventMouseButton).pressed:
			saw_release_mb = true
	if not saw_release_mb:
		failures.append("_reset_joypad_controls while RT modal click is held must emit synthetic LEFT mouse release")
	_router.virtual_cursor_emulated_event.disconnect(emu_cb)
	_router.modal_open_hint = false

	# 49. Release events penetrate input_blocked to clear held sets without firing new actions.
	_router.clear_joypad_state()
	_router.clear_touch_state()
	_router.handle_event(_joy_btn(JOY_BUTTON_DPAD_UP, true))
	_router.handle_event(_touch(0, Vector2(300.0, 260.0), true))
	var act_before_block := _action
	_router.input_blocked = true
	_router.handle_event(_joy_btn(JOY_BUTTON_DPAD_UP, false))
	_router.handle_event(_touch(0, Vector2(300.0, 260.0), false))
	_router.input_blocked = false
	if _router.has_joypad_button_held() or _router._touch_session.has_active_points():
		failures.append("releasing joypad/touch during input_blocked must clear held sets cleanly")
	if _action != act_before_block:
		failures.append("releasing touch during input_blocked must not dispatch tap action_pressed")

	# 50. Toggling gamepad_swap_confirm_cancel releases held confirm state cleanly.
	_router.clear_joypad_state()
	_router.gamepad_swap_confirm_cancel = false
	_router.handle_event(_joy_btn(JOY_BUTTON_A, true))
	if not _router._joy_ok_btn_held:
		failures.append("setup: JOY_BUTTON_A must set _joy_ok_btn_held")
	_router.gamepad_swap_confirm_cancel = true
	if _router._joy_ok_btn_held or _router._hold_joy_ok:
		failures.append("toggling gamepad_swap_confirm_cancel must release _joy_ok_btn_held cleanly")
	_router.gamepad_swap_confirm_cancel = false
	_router.clear_joypad_state()

	# 51. B4.3: Releasing left/right sticks during input_blocked zeroes _joy_stick_dir, logical_joy_dir,
	# and virtual cursor velocity without drift; disconnect reconciliation clears active_joypad_id & cursor visibility.
	_router.clear_joypad_state()
	_router.handle_event(_joy_axis(JOY_AXIS_LEFT_X, 0.9, 0))
	_router.handle_event(_joy_axis(JOY_AXIS_RIGHT_X, 0.9, 0))
	_router.step_virtual_cursor(0.016)
	if _router.logical_joy_dir != Vector2i(1, 0) or _router.virtual_cursor_velocity() == Vector2.ZERO or not _router.virtual_cursor_visible:
		failures.append("setup: left/right stick deflection must set logical_joy_dir and virtual cursor velocity")
	_router.input_blocked = true
	_router.handle_event(_joy_axis(JOY_AXIS_LEFT_X, 0.0, 0))
	_router.handle_event(_joy_axis(JOY_AXIS_RIGHT_X, 0.0, 0))
	_router.input_blocked = false
	if _router._joy_stick_dir != Vector2i.ZERO or _router.logical_joy_dir != Vector2i.ZERO \
			or _router.virtual_cursor_velocity() != Vector2.ZERO:
		failures.append("releasing left/right sticks during input_blocked must zero stick dir & cursor velocity (stick=%s logical=%s vel=%s)" % [
			str(_router._joy_stick_dir), str(_router.logical_joy_dir), str(_router.virtual_cursor_velocity())
		])
	_router.handle_event(_joy_axis(JOY_AXIS_RIGHT_X, 0.85, 0))
	_router.step_virtual_cursor(0.016)
	if _router.active_joypad_id != 0 or not _router.virtual_cursor_visible:
		failures.append("setup: right stick motion must activate joypad 0 and show virtual cursor")
	_router.reconcile_pointer_buttons(true)
	if _router.active_joypad_id != -1 or _router.virtual_cursor_visible or _router.virtual_cursor_velocity() != Vector2.ZERO:
		failures.append("_reconcile_joypad_held_state on disconnected joypad must clear active_joypad_id and hide virtual cursor (id=%d vis=%s)" % [
			_router.active_joypad_id, str(_router.virtual_cursor_visible)
		])

	# 52. Canceled ScreenTouch (Android ACTION_CANCEL / iOS touchesCancelled) triggers neither tap nor two-finger cancel.
	_router.clear_touch_state()
	_router.reset_double_tap_state()
	var act_before_cancel := _action
	var can_before_cancel := _cancel
	_router.handle_event(_touch(0, Vector2(480.0, 300.0), true))
	var canceled_single := _touch(0, Vector2(480.0, 300.0), false)
	canceled_single.canceled = true
	_router.handle_event(canceled_single)
	if _action != act_before_cancel or _cancel != can_before_cancel or _router.has_active_touches():
		failures.append("single-finger canceled touch must trigger neither action nor cancel and clear touches (act=%d can=%d active=%s)" % [
			_action - act_before_cancel, _cancel - can_before_cancel, str(_router.has_active_touches())
		])
	_router.handle_event(_touch(0, Vector2(400.0, 300.0), true))
	_router.handle_event(_touch(1, Vector2(560.0, 300.0), true))
	var canceled_two := _touch(0, Vector2(400.0, 300.0), false)
	canceled_two.canceled = true
	_router.handle_event(canceled_two)
	if _action != act_before_cancel or _cancel != can_before_cancel or _router.has_active_touches():
		failures.append("two-finger canceled touch must trigger neither action nor cancel and clear touches (act=%d can=%d active=%s)" % [
			_action - act_before_cancel, _cancel - can_before_cancel, str(_router.has_active_touches())
		])

	# 53. Switching from gamepad to keyboard key press immediately hides the virtual cursor.
	_router.clear_joypad_state()
	_router.handle_event(_joy_axis(JOY_AXIS_RIGHT_X, 0.9, 0))
	_router.step_virtual_cursor(0.016)
	if not _router.virtual_cursor_visible:
		failures.append("setup: right stick motion must make virtual cursor visible before keyboard switch")
	_router.handle_event(_key(KEY_DOWN))
	if _router.virtual_cursor_visible or _router.virtual_cursor_alpha != 0.0:
		failures.append("keyboard press must immediately hide virtual cursor (vis=%s alpha=%s)" % [
			str(_router.virtual_cursor_visible), str(_router.virtual_cursor_alpha)
		])
	_router.clear_joypad_state()

	# 54. hiding the virtual cursor or clearing pointer latches releases held virtual clicks.
	_router.modal_open_hint = false
	_router.clear_joypad_state()
	_router.handle_event(_joy_axis(JOY_AXIS_RIGHT_X, 0.9))
	_router.step_virtual_cursor(0.05)
	_router.handle_event(_joy_axis(JOY_AXIS_TRIGGER_RIGHT, 0.9))
	if not _router._joy_virtual_left_held or not _router.pointer_pressed:
		failures.append("setup: virtual cursor RT hold must latch _joy_virtual_left_held and pointer_pressed")
	var cursor_updates: Array = []
	var cursor_cb := func(_pos, visible_flag, _alpha, pressed_flag) -> void:
		cursor_updates.append([visible_flag, pressed_flag])
	_router.virtual_cursor_updated.connect(cursor_cb)
	_router.hide_virtual_cursor()
	_router.virtual_cursor_updated.disconnect(cursor_cb)
	if _router._joy_virtual_left_held or _router.pointer_pressed:
		failures.append("hide_virtual_cursor must clear held virtual left click and pointer_pressed")
	if cursor_updates.is_empty() or bool(cursor_updates[-1][0]) or bool(cursor_updates[-1][1]):
		failures.append("hide_virtual_cursor must emit a released cursor update (got %s)" % str(cursor_updates))

	_router.clear_joypad_state()
	_router.handle_event(_joy_axis(JOY_AXIS_RIGHT_X, 0.9))
	_router.step_virtual_cursor(0.05)
	_router.handle_event(_joy_axis(JOY_AXIS_TRIGGER_LEFT, 0.9))
	if not _router._joy_virtual_right_held or not _router.right_pressed:
		failures.append("setup: virtual cursor LT hold must latch _joy_virtual_right_held and right_pressed")
	_router.clear_pointer_latches(true)
	if _router._joy_virtual_right_held or _router.right_pressed:
		failures.append("clear_pointer_latches(true) must release held virtual right click")
	_router.clear_joypad_state()

	# Android trigger resting bias (0.45..0.55) must not take over the joypad device.
	_router.android_platform_override = 1
	_router.active_joypad_id = -1
	_router.handle_event(_joy_axis(JOY_AXIS_TRIGGER_RIGHT, 0.50, 3))
	if _router.active_joypad_id != -1:
		failures.append("Android resting trigger bias 0.50 must not activate joypad device %d" % _router.active_joypad_id)
	_router.handle_event(_joy_axis(JOY_AXIS_TRIGGER_RIGHT, 0.90, 3))
	if _router.active_joypad_id != 3:
		failures.append("real Android trigger press 0.90 must activate the joypad device")
	_router.android_platform_override = -1
	_router.clear_joypad_state()

	# Opcode 123 mouse device mode (0x300): left/right/middle click (20/21/22), X/Y coords (769/770), wheel (771).
	bridge.ResetPointer()
	bridge.SetPointer(512.0, 250.0)
	bridge.SetPointerPressed(true)
	if bridge.KeyCodeForPoll(784, InputRouter.MASK_OK, 0, 0) != 20:
		failures.append("mask 784 (0x310) with left button pressed must return 20")
	if bridge.KeyCodeForPoll(769, InputRouter.MASK_OK, 0, 0) != 512:
		failures.append("mask 769 (0x301) must return logical PointerX 512")
	if bridge.KeyCodeForPoll(770, InputRouter.MASK_OK, 0, 0) != 250:
		failures.append("mask 770 (0x302) must return logical PointerY 250")
	if bridge.KeyCodeForPoll(771, InputRouter.MASK_OK, 0, 0) != 0:
		failures.append("mask 771 (0x303) with zero wheel notch must return 0, not basic held keys")
	bridge.SetPointerPressed(false)
	if bridge.KeyCodeForPoll(784, InputRouter.MASK_OK, 0, 0) != 0:
		failures.append("mask 784 (0x310) with left button released must return 0 even when MASK_OK is held")
	bridge.SetPointerRightPressed(true)
	if bridge.KeyCodeForPoll(800, 0, 0, 0) != 21:
		failures.append("mask 800 (0x320) with right button pressed must return 21")
	bridge.SetPointerRightPressed(false)
	bridge.SetPointerMiddlePressed(true)
	if bridge.KeyCodeForPoll(832, 0, 0, 0) != 22:
		failures.append("mask 832 (0x340) with middle button pressed must return 22")
	bridge.ResetPointer()

	# Modified WASD keys must pass through without emitting movement.
	var mod_moves_before := _moves.size()
	for mod_key in [KEY_W, KEY_S, KEY_A, KEY_D]:
		for mod_name in ["shift", "ctrl", "alt"]:
			var mev := _key(mod_key)
			if mod_name == "shift":
				mev.shift_pressed = true
			elif mod_name == "ctrl":
				mev.ctrl_pressed = true
			else:
				mev.alt_pressed = true
			if _router.handle_event(mev):
				failures.append("modified %s+%s must return false" % [mod_name, OS.get_keycode_string(mod_key)])
	if _moves.size() != mod_moves_before:
		failures.append("modified WASD keys must not emit move_pressed")
	# Unmodified WASD keys continue emitting movement.
	for plain_key in [KEY_W, KEY_S, KEY_A, KEY_D]:
		if not _router.handle_event(_key(plain_key)):
			failures.append("unmodified %s should be handled" % OS.get_keycode_string(plain_key))
	if _moves.size() != mod_moves_before + 4:
		failures.append("unmodified WASD keys should emit 4 movement events (got %d)" % (_moves.size() - mod_moves_before))

	# Focus loss clears all latched pointer, wheel, touch pulse, and suppression states.
	_router.pointer_pressed = true
	_router.right_pressed = true
	_router.middle_pressed = true
	_router._click_latch = true
	_router._right_click_latch = true
	_router._middle_click_latch = true
	_router._wheel_bits = InputRouter.MASK_UP
	_router._wheel_dir = 3
	_router._wheel_pulse_dir = -1
	_router._wheel_pulse_ttl = 4
	_router._touch_ok_ttl = 3
	_router._touch_cancel_ttl = 3
	_router._action_entry_suppressed = true
	_router._joy_cursor_pointer_click = true
	_router.notification(Node.NOTIFICATION_WM_WINDOW_FOCUS_OUT)
	if _router.pointer_pressed or _router.right_pressed or _router.middle_pressed \
			or _router._click_latch or _router._right_click_latch or _router._middle_click_latch \
			or _router._wheel_bits != 0 or _router._wheel_dir != 0 \
			or _router._wheel_pulse_dir != 0 or _router._wheel_pulse_ttl != 0 \
			or _router._touch_ok_ttl != 0 or _router._touch_cancel_ttl != 0 \
			or _router._action_entry_suppressed or _router._joy_cursor_pointer_click:
		failures.append("focus loss notification must clear all latched input states")

	bridge.free()
	return _report(failures, "INPUT_ROUTER_TEST_OK")


static func _joy_btn(button: JoyButton, pressed: bool, device_id: int = 0) -> InputEventJoypadButton:
	var ev := InputEventJoypadButton.new()
	ev.device = device_id
	ev.button_index = button
	ev.pressed = pressed
	return ev


static func _joy_axis(axis: JoyAxis, value: float, device_id: int = 0) -> InputEventJoypadMotion:
	var ev := InputEventJoypadMotion.new()
	ev.device = device_id
	ev.axis = axis
	ev.axis_value = value
	return ev


func _tap_once(pos: Vector2) -> void:
	_router.handle_event(_touch(0, pos, true))
	_router.handle_event(_touch(0, pos, false))


static func _touch(index: int, pos: Vector2, pressed: bool) -> InputEventScreenTouch:
	var event := InputEventScreenTouch.new()
	event.index = index
	event.position = pos
	event.pressed = pressed
	return event


static func _drag(index: int, pos: Vector2) -> InputEventScreenDrag:
	var event := InputEventScreenDrag.new()
	event.index = index
	event.position = pos
	return event


static func _key(code: Key) -> InputEventKey:
	var event := InputEventKey.new()
	event.keycode = code
	event.pressed = true
	return event


static func _mouse(button: MouseButton) -> InputEventMouseButton:
	var event := InputEventMouseButton.new()
	event.button_index = button
	event.pressed = true
	return event


func _report(failures: Array[String], ok_tag: String) -> bool:
	if failures.is_empty():
		print(ok_tag)
		return true
	for failure in failures:
		print("INPUT_ROUTER_TEST_FAILED: ", failure)
	return false

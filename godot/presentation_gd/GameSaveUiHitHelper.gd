class_name GameSaveUiHitHelper
extends RefCounted
## Empirical blank-space double-tap tracker, save/load grid hit-testing,
## page arrow hover/paging, and save UI action dispatch for GameRoot.


class EmpiricalBlankTracker extends RefCounted:
	var active := false
	var dirty := false
	var frames := 0
	var phase := ""
	var map_id := -1
	var instances := ""
	var slots := PackedInt32Array()

	func clear() -> void:
		active = false
		dirty = false
		frames = 0
		phase = ""
		map_id = -1
		instances = ""
		slots = PackedInt32Array()

	func mark_dirty() -> void:
		if active:
			dirty = true

	static func is_strict_nonempty_slot_subset(candidate: PackedInt32Array, baseline: PackedInt32Array) -> bool:
		if candidate.is_empty() or candidate.size() >= baseline.size():
			return false
		for slot in candidate:
			if not baseline.has(slot):
				return false
		return true

	func update_after_frame(
			stage: PictureStage,
			cur_phase: String,
			session: GameSessionController,
			modal_open: bool,
			drawer_open: bool,
			save_ui_active: bool,
			message: MessageWindow,
			choice: ChoiceWindow
		) -> void:
		if not active:
			return
		frames += 1
		if dirty:
			return
		if stage != null and stage.had_hit_match_this_frame():
			dirty = true
		elif cur_phase != phase:
			dirty = true
		elif session != null and (session.MapId != map_id or session.GetForegroundStackSignature() != instances):
			dirty = true
		elif frames <= 2 and stage != null:
			var cur_slots := stage.foreground_slot_signature()
			if cur_slots != slots:
				# Moving off a hovered picture-menu button erases hover-preview slots while
				# active hit polls remain; accept a shrunk subset instead of rejecting a tap.
				if frames == 1 and stage.has_active_hit_polls() \
						and is_strict_nonempty_slot_subset(cur_slots, slots):
					slots = cur_slots
				else:
					dirty = true
		if dirty:
			return
		if modal_open or drawer_open or save_ui_active:
			dirty = true
		elif message != null and message.is_open():
			dirty = true
		elif choice != null and choice.is_open and (not choice.is_offscreen_parked() or not choice.override_rects.is_empty()):
			dirty = true

	func record(cur_phase: String, session: GameSessionController, stage: PictureStage) -> void:
		active = true
		dirty = false
		frames = 0
		phase = cur_phase
		map_id = session.MapId if session != null else -1
		instances = session.GetForegroundStackSignature() if session != null else ""
		slots = stage.foreground_slot_signature() if stage != null else PackedInt32Array()

	func verify(point: Vector2, cur_phase: String, session: GameSessionController, stage: PictureStage) -> bool:
		if not active or dirty or frames < 1:
			return false
		if stage != null and (stage.has_interactive_hit(point) or stage.had_hit_match_this_frame()):
			return false
		if cur_phase != phase:
			return false
		if session != null:
			if session.MapId != map_id:
				return false
			if session.GetForegroundStackSignature() != instances:
				return false
		if frames <= 2 and stage != null and stage.foreground_slot_signature() != slots:
			return false
		return true


var empirical_blank := EmpiricalBlankTracker.new()
var save_arrow_hover_slot := 0


static func save_load_ui_active(session: GameSessionController, stage: PictureStage, system_ui_visible: bool) -> bool:
	if session == null or stage == null:
		return false
	return session.HasCommonEvent(131) and system_ui_visible


static func save_load_hit_slot(stage: PictureStage, pointer: Vector2) -> int:
	if stage == null:
		return -1
	var slots := [12050, 12070, 12090, 12110]
	for idx in slots.size():
		var rect := stage.picture_rect(slots[idx])
		if rect.size.x > 0.0 and rect.size.y > 0.0 and rect.has_point(pointer):
			return idx
	return -1


static func save_load_hit_arrow(stage: PictureStage, pointer: Vector2) -> int:
	if stage == null:
		return 0
	if stage.is_picture_visible(12004) and stage.picture_rect(12004).has_point(pointer):
		return -1
	if stage.is_picture_visible(12005) and stage.picture_rect(12005).has_point(pointer):
		return 1
	return 0


func sync_save_arrow_hover(
		save_ui: bool,
		modal_open: bool,
		router: InputRouter,
		stage: PictureStage,
		is_headless: bool,
		is_desktop: bool
	) -> void:
	var want := 0
	if save_ui and not modal_open and router != null and router.mouse_seen and not router.touch_mode:
		var dir := save_load_hit_arrow(stage, router.hover_position)
		want = 12004 if dir < 0 else (12005 if dir > 0 else 0)
	if save_arrow_hover_slot == want:
		return
	save_arrow_hover_slot = want
	if stage != null:
		stage.set_save_arrow_hover(want)
	if not is_headless and is_desktop:
		DisplayServer.cursor_set_shape(DisplayServer.CURSOR_POINTING_HAND if want != 0 else DisplayServer.CURSOR_ARROW)


static func trigger_save_page_turn(
		direction: int,
		router: InputRouter,
		vm: VmController,
		session: GameSessionController,
		sync_keys_cb: Callable
	) -> void:
	# Clear pointer latches before queuing wheel pulse because clear_pointer_latches() resets it.
	if router != null:
		router.clear_pointer_latches()
		router.clear_click_latch()
		router.suppress_action_until_release()
	if vm != null:
		vm.SetPointerHeld(false)
	sync_keys_cb.call()
	if router == null or session == null or direction == 0:
		return
	var cur_page: int = maxi(0, int(session.GetCommonEventSelf(131, 11)))
	var total_pages: int = int(session.GetCommonEventSelf(131, 26))
	if total_pages <= 0:
		total_pages = 8
	if (direction < 0 and cur_page > 0) or (direction > 0 and cur_page < total_pages - 1):
		router.trigger_wheel_pulse(direction)


static func save_load_hit_interactive(stage: PictureStage, overlays: PlayOverlays, pointer: Vector2) -> bool:
	if save_load_hit_slot(stage, pointer) >= 0:
		return true
	if save_load_hit_arrow(stage, pointer) != 0:
		return true
	if overlays != null and overlays.save_page_bar_rect().has_point(pointer):
		return true
	return false


static func choice_contains_point(choice: ChoiceWindow, point: Vector2) -> bool:
	if choice == null or not choice.is_open:
		return false
	return choice.hits_any_row(point)


func clear_empirical_tap() -> void:
	empirical_blank.clear()


func mark_empirical_tap_dirty() -> void:
	empirical_blank.mark_dirty()


func update_empirical_tap_after_frame(
		stage: PictureStage,
		phase: String,
		session: GameSessionController,
		modal_open: bool,
		drawer_open: bool,
		save_ui_active: bool,
		message: MessageWindow,
		choice: ChoiceWindow
	) -> void:
	empirical_blank.update_after_frame(stage, phase, session, modal_open, drawer_open, save_ui_active, message, choice)


static func empirical_screen_supports_blank_cancel(
		faulted: bool,
		modal_release_guard: bool,
		modal_open: bool,
		drawer_open: bool,
		choice: ChoiceWindow,
		message: MessageWindow,
		save_ui_active: bool,
		vm: VmController,
		battle_btns_visible: bool,
		session: GameSessionController
	) -> bool:
	if faulted or modal_release_guard or modal_open or drawer_open:
		return false
	if choice != null and choice.is_open:
		if not choice.is_offscreen_parked() or not choice.override_rects.is_empty():
			return false
		if not choice.allow_cancel:
			return false
	if message != null and message.is_open():
		return false
	if save_ui_active:
		return false
	if vm != null and vm.GetVar(340) == 1 and (vm.GetVar(350) != 0 or not battle_btns_visible):
		return false
	if session != null and (int(session.BasicAllDeny) & 2) != 0:
		return false
	return true


## Deterministic blank-space check: only open non-parked ChoiceWindow exteriors and blank Save UI areas.
static func is_touch_blank_space(
		point: Vector2,
		faulted: bool,
		modal_open: bool,
		drawer_open: bool,
		choice: ChoiceWindow,
		save_ui_active: bool,
		session: GameSessionController,
		stage: PictureStage,
		overlays: PlayOverlays
	) -> bool:
	if faulted or modal_open or drawer_open:
		return false
	if choice != null and choice.is_open:
		if choice.is_offscreen_parked() and choice.override_rects.is_empty():
			return false
		if session != null and (int(session.BasicAllDeny) & 2) != 0:
			return false
		return choice.allow_cancel and not choice_contains_point(choice, point)
	if save_ui_active:
		if session != null and (int(session.BasicAllDeny) & 2) != 0:
			return false
		return not save_load_hit_interactive(stage, overlays, point)
	return false


func record_touch_action_tap(
		point: Vector2,
		supported: bool,
		phase: String,
		session: GameSessionController,
		stage: PictureStage
	) -> bool:
	clear_empirical_tap()
	if not supported:
		return false
	if stage != null and stage.has_interactive_hit(point):
		return false
	empirical_blank.record(phase, session, stage)
	return true


func is_empirical_blank_double_tap(
		point: Vector2,
		supported: bool,
		phase: String,
		session: GameSessionController,
		stage: PictureStage
	) -> bool:
	if not supported:
		return false
	return empirical_blank.verify(point, phase, session, stage)


static func handle_save_ui_action(
		is_pointer: bool,
		save_ui_active: bool,
		overlays: PlayOverlays,
		router: InputRouter,
		session: GameSessionController,
		vm: VmController,
		stage: PictureStage,
		phase: String,
		sync_keys_cb: Callable,
		prefetch_cb: Callable
	) -> bool:
	if not save_ui_active:
		return false
	if is_pointer:
		if overlays != null and overlays.save_page_bar_rect().has_point(router.hover_position):
			return true
		var arrow_dir := save_load_hit_arrow(stage, router.hover_position)
		if arrow_dir != 0:
			trigger_save_page_turn(arrow_dir, router, vm, session, sync_keys_cb)
			return true
		if not save_load_hit_interactive(stage, overlays, router.hover_position):
			if (int(session.BasicAllDeny) & 2) == 0:
				router.trigger_cancel_pulse(router.last_input_source)
			return true
	var is_load_mode: bool = (phase == "title") or (int(session.GetSaveSlotMode()) != 0)
	var per_page: int = int(session.GetCommonEventSelf(131, 27))
	if per_page <= 0:
		per_page = 4
	var row: int = save_load_hit_slot(stage, router.hover_position) if is_pointer else int(session.GetCommonEventSelf(131, 10))
	if row < 0 or row >= per_page:
		return false
	var page: int = maxi(0, int(session.GetCommonEventSelf(131, 11)))
	var slot: int = page * per_page + row + 1
	var slot_exists: bool = bool(session.SlotExists(slot))
	if router != null:
		router.clear_pointer_latches()
		router.clear_click_latch()
		router.suppress_action_until_release()
	if vm != null:
		vm.SetPointerHeld(false)
	sync_keys_cb.call()
	if is_load_mode and not slot_exists:
		return true
	if overlays != null:
		overlays.open_save_confirm(slot, router.hover_position, is_pointer, slot_exists, is_load_mode, phase == "title")
	if slot_exists:
		prefetch_cb.call(slot)
	return true

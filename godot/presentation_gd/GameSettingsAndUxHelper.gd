class_name GameSettingsAndUxHelper
extends RefCounted
## Auto-read timer, joypad/gamepad preferences and connection tracking, speaker icon
## hit-testing, retail audio master volume step, settings modal snapshot/reset, and
## drawer/CG-hide UX policies for GameRoot.

const _Scripts := preload("res://presentation_gd/DeferredScripts.gd")
const _DisplayAndHotkeyPrefs := preload("res://presentation_gd/DisplayAndHotkeyPrefs.gd")

# Retail speaker icon (Map1005 Ev34/35: Picture/speaker.png at (4,53)) and adjacent 3-block volume meter.
const SPEAKER_ICON_SLOT := 118
const SPEAKER_METER_SLOT := 119
const JOY_TOUCH_RESTORE_GRACE_SEC := 1.5
# TitleMap and CE549 finish the initial wait and logo fade after 52 logic frames.
const TITLE_FADE_END_FRAME := 52
const TITLE_CANVAS_DELAY_SEC := 1.5
const TITLE_COMPACTION_GAP_SEC := 0.5
const AUTO_READ_SPEED_LABELS := _DisplayAndHotkeyPrefs.AUTO_READ_SPEED_LABELS

var auto_read_timer := 0.0
var auto_read_tracked_text := ""
var auto_read_char_count_text := ""
var auto_read_char_count := 0
var joy_connected_snapshot: Array[int] = []
var joy_touch_restore_grace_sec := -1.0
var touch_mode_before_joypad := false
var gamepad_screen_keep_on := false
var mobile_platform_override := -1
var retail_master_pct := 100
var _boot_heap_compacted := false
var _title_canvas_warmup_scheduled := false
var _overlay_owner: Control
var _overlay_phase := ""
var _save_ui := false
var _modal_open := false
var _drawer_open := false
var _drawer_tab := ""
var _can_quick := false
var _faulted := false
var _banner_visible := false
var _cg_hidden := false
var _touch_ui := false
var _auto_read := false
var _auto_speed := 0
var _target_fps := 0
var _scale_mode := 0
var _swap_buttons := false
var _cursor_sensitivity := 0.0
var _low_power := false


static func _title_intro_active(host: Variant) -> bool:
	return is_instance_valid(host) and host.is_inside_tree() and not host.is_queued_for_deletion() \
		and not host.faulted and host.phase == "title" and host._title_menu_cursor < 0


func schedule_title_canvas_warmup(host: Node) -> void:
	var splash: Variant = host._boot_splash if is_instance_valid(host._boot_splash) else host._boot_splash_fading
	if is_instance_valid(splash) and splash.is_inside_tree():
		await splash.tree_exited
	if _title_canvas_warmup_scheduled or not _title_intro_active(host):
		return
	_title_canvas_warmup_scheduled = true
	var tree := host.get_tree()
	await tree.create_timer(TITLE_CANVAS_DELAY_SEC, false).timeout
	# Dropped ticks and modal pauses can leave the logic clock behind the timer.
	while _title_intro_active(host) and host.frames < TITLE_FADE_END_FRAME:
		await tree.create_timer(0.1, false).timeout
	if not _title_intro_active(host):
		return
	_warm_up_title_canvas(host)
	if host._prefs.effective_platform_kind() == "android":
		await tree.create_timer(TITLE_COMPACTION_GAP_SEC, false).timeout
		if _title_intro_active(host) and host.frames >= TITLE_FADE_END_FRAME:
			compact_title_heap(host.session, host.phase)


func _warm_up_title_canvas(host: Node) -> void:
	BootSplashOverlay.warm_up_canvas(host)


func compact_title_heap(session: Object, phase: String) -> void:
	if _boot_heap_compacted or phase != "title" or session == null:
		return
	_boot_heap_compacted = true
	session.CompactManagedHeap()


func sync_overlays(
		overlays: Control, prefs: _DisplayAndHotkeyPrefs, phase: String,
		save_ui: bool, modal: bool, can_quick: bool, tab: String, auto_read: bool, faulted: bool
	) -> void:
	var fps := prefs.effective_target_fps()
	var drawer_open: bool = overlays.drawer_open()
	var cg_hidden: bool = overlays.cg_ui_hidden()
	# A lazily built drawer or save bar can invalidate its own state between frames.
	if _overlay_owner == overlays and _overlay_phase == phase and _save_ui == save_ui \
			and _modal_open == modal and _drawer_open == drawer_open and _drawer_tab == tab \
			and _can_quick == can_quick and _faulted == faulted and _cg_hidden == cg_hidden \
			and _touch_ui == overlays._touch_ui_enabled and _auto_read == auto_read \
			and _auto_speed == prefs.auto_read_speed and _target_fps == fps \
			and _scale_mode == prefs.scale_mode_idx and _swap_buttons == prefs.gamepad_swap_confirm_cancel \
			and _cursor_sensitivity == prefs.gamepad_cursor_sensitivity and _low_power == prefs.low_power_idle_throttle \
			and (overlays._drawer_root == null or overlays._drawer_state_valid) \
			and (overlays._save_bar_root == null or overlays._save_bar_state_valid) \
			and _banner_visible == overlays.bg_resume_banner_visible():
		return
	_overlay_owner = overlays
	_overlay_phase = phase
	_save_ui = save_ui
	_modal_open = modal
	_drawer_open = drawer_open
	_drawer_tab = tab
	_can_quick = can_quick
	_faulted = faulted
	_cg_hidden = cg_hidden
	_touch_ui = overlays._touch_ui_enabled
	_auto_read = auto_read
	_auto_speed = prefs.auto_read_speed
	_target_fps = fps
	_scale_mode = prefs.scale_mode_idx
	_swap_buttons = prefs.gamepad_swap_confirm_cancel
	_cursor_sensitivity = prefs.gamepad_cursor_sensitivity
	_low_power = prefs.low_power_idle_throttle
	var in_title := phase == "title"
	overlays.update_save_page_bar(save_ui and not modal, in_title, can_quick)
	overlays.update_drawer_state(in_title, can_quick, prefs.perf_label(), prefs.scaling_mode_name(),
		tab, auto_read, prefs.auto_read_speed_label(), _swap_buttons, prefs.gamepad_sensitivity_label(),
		prefs.low_power_idle_label())
	overlays.sync_bg_resume_banner_visibility(in_title and not save_ui and not faulted)
	_banner_visible = overlays.bg_resume_banner_visible()


func is_mobile_platform() -> bool:
	if mobile_platform_override >= 0:
		return mobile_platform_override == 1
	return OS.has_feature("mobile") or OS.has_feature("android") or OS.has_feature("ios")


func set_gamepad_screen_keep_on(active: bool, is_headless: bool) -> void:
	if not is_mobile_platform():
		return
	if gamepad_screen_keep_on == active:
		return
	gamepad_screen_keep_on = active
	if not is_headless:
		DisplayServer.screen_set_keep_on(active)


func on_joy_connection_notice(
		connected: bool,
		device_name: String,
		overlays: Control,
		router: InputRouter,
		is_headless: bool
	) -> void:
	if overlays != null:
		overlays.show_joypad_toast(connected, device_name)
	if connected:
		joy_touch_restore_grace_sec = -1.0
	else:
		var remaining := router.joy_connected_count() if router != null else Input.get_connected_joypads().size()
		if remaining <= 0:
			set_gamepad_screen_keep_on(false, is_headless)
			if touch_mode_before_joypad or is_mobile_platform():
				joy_touch_restore_grace_sec = JOY_TOUCH_RESTORE_GRACE_SEC


func poll_joypad_connections(current_ids: Array, router: InputRouter) -> void:
	if router == null:
		return
	if current_ids.is_empty() and joy_connected_snapshot.is_empty():
		return
	if current_ids.size() == joy_connected_snapshot.size():
		var unchanged := true
		for i in range(current_ids.size()):
			if int(current_ids[i]) != joy_connected_snapshot[i]:
				unchanged = false
				break
		if unchanged:
			return
	var current_set: Dictionary = {}
	for raw_id in current_ids:
		current_set[int(raw_id)] = true
	for prev_id in joy_connected_snapshot:
		if not current_set.has(prev_id):
			router.handle_joy_connection_changed(prev_id, false)
	for cur_id in current_set.keys():
		if not joy_connected_snapshot.has(cur_id):
			router.handle_joy_connection_changed(int(cur_id), true)
	joy_connected_snapshot.clear()
	for cur_id in current_set.keys():
		joy_connected_snapshot.append(int(cur_id))


func step_joypad_touch_grace(delta: float, router: InputRouter, is_headless: bool) -> void:
	if joy_touch_restore_grace_sec < 0.0 or delta <= 0.0:
		return
	joy_touch_restore_grace_sec -= delta
	if joy_touch_restore_grace_sec > 0.0:
		return
	joy_touch_restore_grace_sec = -1.0
	if router == null or router.touch_mode:
		return
	var connected_now := router.joy_connected_count()
	if connected_now <= 0 and (is_headless or Input.get_connected_joypads().is_empty()):
		router.set_touch_mode_from_host(true)


static func sync_ui_input_map_gamepad_swap(swapped: bool) -> void:
	var accept_btn := JOY_BUTTON_B if swapped else JOY_BUTTON_A
	var cancel_btn := JOY_BUTTON_A if swapped else JOY_BUTTON_B
	if InputMap.has_action("ui_accept"):
		for ev in InputMap.action_get_events("ui_accept"):
			if ev is InputEventJoypadButton and (ev as InputEventJoypadButton).button_index in [JOY_BUTTON_A, JOY_BUTTON_B]:
				InputMap.action_erase_event("ui_accept", ev)
		var acc := InputEventJoypadButton.new()
		acc.button_index = accept_btn
		acc.device = -1
		InputMap.action_add_event("ui_accept", acc)
	if InputMap.has_action("ui_cancel"):
		for ev in InputMap.action_get_events("ui_cancel"):
			if ev is InputEventJoypadButton and (ev as InputEventJoypadButton).button_index in [JOY_BUTTON_A, JOY_BUTTON_B]:
				InputMap.action_erase_event("ui_cancel", ev)
		var can := InputEventJoypadButton.new()
		can.button_index = cancel_btn
		can.device = -1
		InputMap.action_add_event("ui_cancel", can)


static func apply_gamepad_prefs(prefs: _DisplayAndHotkeyPrefs, router: InputRouter, overlays: Control) -> void:
	if router != null:
		router.gamepad_swap_confirm_cancel = prefs.gamepad_swap_confirm_cancel
		router.virtual_cursor_sensitivity = prefs.gamepad_cursor_sensitivity
	if overlays != null:
		overlays.set_gamepad_swap_confirm_cancel(prefs.gamepad_swap_confirm_cancel)
	sync_ui_input_map_gamepad_swap(prefs.gamepad_swap_confirm_cancel)


static func next_gamepad_cursor_sensitivity(current: float) -> float:
	var levels := _DisplayAndHotkeyPrefs.GAMEPAD_SENS_LEVELS
	var next_idx := 0
	for i in range(levels.size()):
		if levels[i] > current + 0.01:
			next_idx = i
			break
	return float(levels[next_idx])


static func auto_read_pause_seconds(char_count: int, speed_idx: int) -> float:
	var n := float(maxi(0, char_count))
	match clampi(speed_idx, 0, 2):
		0:
			return minf(2.6, 0.55 + 0.030 * n)
		2:
			return minf(1.1, 0.18 + 0.012 * n)
		_:
			return minf(1.8, 0.35 + 0.020 * n)


static func auto_read_visible_char_count(raw_text: String) -> int:
	return TextTokenizer.plain_text(TextTokenizer.tokenize(raw_text)).strip_edges().length()


func reset_auto_read_timer() -> void:
	auto_read_timer = 0.0
	auto_read_tracked_text = ""


func is_auto_read_eligible(
		user_auto_read_enabled: bool,
		auto_advance: bool,
		faulted: bool,
		app_paused: bool,
		phase: String,
		modal_open: bool,
		ui_hidden_for_cg: bool,
		save_ui_active: bool,
		transition_active: bool,
		choice: ChoiceWindow,
		message: MessageWindow
	) -> bool:
	if not user_auto_read_enabled or auto_advance or faulted or app_paused:
		return false
	if phase in ["boot", "setup", "bootstrap", "failed", "title"]:
		return false
	if modal_open or ui_hidden_for_cg or save_ui_active or transition_active:
		return false
	if choice != null and choice.is_open:
		return false
	if message == null or not message.is_open() or message.choice_attached():
		return false
	if not message.finished:
		return false
	return true


func step_user_auto_read(
		delta: float,
		eligible: bool,
		user_auto_read_enabled: bool,
		auto_read_speed: int,
		message: MessageWindow
	) -> bool:
	if not eligible:
		if message == null or not message.is_open() or not user_auto_read_enabled:
			reset_auto_read_timer()
		return false
	var current_text := message.full_text
	if auto_read_tracked_text != current_text:
		auto_read_tracked_text = current_text
		auto_read_timer = 0.0
	if auto_read_char_count_text != current_text:
		auto_read_char_count_text = current_text
		auto_read_char_count = auto_read_visible_char_count(current_text)
	auto_read_timer += maxf(0.0, delta)
	var target := auto_read_pause_seconds(auto_read_char_count, auto_read_speed)
	if auto_read_timer < target:
		return false
	reset_auto_read_timer()
	message.confirm()
	return true


static func compute_drawer_tab_context(save_ui: bool, phase: String, choice: ChoiceWindow, mounted_mod_count: int) -> String:
	if save_ui:
		return "save"
	if phase != "title":
		return "hidden"
	if (choice != null and choice.is_open) or mounted_mod_count > 0:
		return "title"
	return "hidden"


static func can_hide_ui_for_cg(
		splash_blocking: bool,
		faulted: bool,
		phase: String,
		modal_open: bool,
		save_ui_active: bool,
		transition_active: bool,
		vm: VmController,
		battle_btns_visible: bool
	) -> bool:
	if splash_blocking or faulted:
		return false
	if phase in ["boot", "failed", "setup", "bootstrap", "title"]:
		return false
	if modal_open or save_ui_active or transition_active:
		return false
	if vm != null and vm.GetVar(340) == 1 and (vm.GetVar(350) == 0 or battle_btns_visible):
		return false
	return true


static func can_open_quick_ui(faulted: bool, phase: String, transition_active: bool) -> bool:
	if faulted or phase in ["boot", "setup", "bootstrap", "failed"]:
		return false
	if transition_active:
		return false
	return true


## Live hit rectangle of the retail in-game speaker icon (Map1005 Ev34/35 slot 118: Picture/speaker.png
## at (4,53) 25x25, plus adjacent volume meter slot 119 at (30,53), strictly left of policy.png x=40).
static func speaker_icon_hit_rect(
		stage: PictureStage,
		faulted: bool,
		ui_hidden_for_cg: bool,
		system_ui_visible: bool,
		modal_open: bool
	) -> Rect2:
	if stage == null or faulted or ui_hidden_for_cg or system_ui_visible or modal_open:
		return Rect2()
	if not stage.is_picture_visible(SPEAKER_ICON_SLOT):
		return Rect2()
	var file_norm := stage.picture_file(SPEAKER_ICON_SLOT).replace("\\", "/").strip_edges().to_lower()
	if not file_norm.ends_with("speaker.png"):
		return Rect2()
	var rect := stage.picture_rect(SPEAKER_ICON_SLOT)
	if rect.size.x <= 0.0 or rect.size.y <= 0.0:
		return Rect2()
	if stage.is_picture_visible(SPEAKER_METER_SLOT):
		var meter_rect := stage.picture_rect(SPEAKER_METER_SLOT)
		if meter_rect.size.x > 0.0 and meter_rect.size.y > 0.0 and meter_rect.position.x < 40.0:
			rect = rect.merge(meter_rect)
	var min_x := maxf(0.0, rect.position.x - 4.0)
	var min_y := maxf(38.0, rect.position.y - 4.0)
	var max_x := minf(39.0, rect.end.x + 2.0)
	var max_y := rect.end.y + 4.0
	return Rect2(Vector2(min_x, min_y), Vector2(maxf(0.0, max_x - min_x), maxf(0.0, max_y - min_y)))


static func speaker_meter_text_for_pct(master_pct: int) -> String:
	if master_pct >= 100:
		return "\\f[8]\\space[0]\\c[9]■\n■\n■"
	if master_pct >= 80:
		return "\\f[8]\\space[0]\\c[9]□\n■\n■"
	if master_pct >= 60:
		return "\\f[8]\\space[0]\\c[9]\n■\n■"
	if master_pct >= 40:
		return "\\f[8]\\space[0]\\c[9]\n□\n■"
	if master_pct >= 20:
		return "\\f[8]\\space[0]\\c[9]\n\n■"
	return "\\f[8]\\space[0]\\c[9]\n\n"


func apply_master_audio_volumes(
		bgm: int,
		bgs: int,
		se: int,
		v357: int,
		audio: AudioManager,
		overlays: Control
	) -> void:
	if audio == null:
		return
	if bgm == 0 and bgs == 0 and se == 0 and v357 == 0:
		retail_master_pct = 100
		audio.set_master_volumes(100, 100, 100)
	else:
		var fallback := v357 if v357 > 0 else 100
		var eff_bgm := bgm if bgm > 0 else fallback
		var eff_bgs := bgs if bgs > 0 else fallback
		var eff_se := se if se > 0 else fallback
		retail_master_pct = eff_bgm
		audio.set_master_volumes(eff_bgm, eff_bgs, eff_se)
	if overlays != null and overlays.audio_settings_open():
		overlays.update_audio_settings_display(retail_master_pct, audio.user_mix())


func set_retail_master_step(
		step: int,
		persist_system: bool,
		vm: VmController,
		stage: PictureStage,
		audio: AudioManager,
		overlays: Control,
		session: GameSessionController
	) -> int:
	var clamped := clampi(step, 0, 6)
	var pct: int = _Scripts.play_overlays.retail_master_pct_for_step(clamped)
	if vm != null:
		vm.SetVar(357, pct)
		vm.SetSys(100, pct)
		vm.SetSys(101, pct)
		vm.SetSys(102, pct)
	apply_master_audio_volumes(pct, pct, pct, pct, audio, overlays)
	if stage != null:
		var speaker_visible := stage.is_picture_visible(SPEAKER_ICON_SLOT) \
			and stage.picture_file(SPEAKER_ICON_SLOT).replace("\\", "/").strip_edges().to_lower().ends_with("speaker.png")
		if speaker_visible or stage.is_picture_visible(SPEAKER_METER_SLOT):
			stage.draw_picture(
				SPEAKER_METER_SLOT,
				0,
				"",
				speaker_meter_text_for_pct(pct),
				[0, 1, 1, 1, 255, 30, 53, 100, 0],
				0,
				2
			)
	if persist_system and session != null and not bool(session.ScriptedInput):
		session.PersistRetailMasterVolume(pct)
	return pct


func build_settings_snapshot(
		prefs: _DisplayAndHotkeyPrefs,
		audio: AudioManager,
		router: InputRouter,
		is_headless: bool,
		runtime_status_text: String
	) -> Dictionary:
	var mix := audio.user_mix() if audio != null else {
		"bgm": prefs.audio_bgm_level,
		"bgs": prefs.audio_bgs_level,
		"se": prefs.audio_se_level,
		"muted": prefs.audio_muted,
	}
	var gp_connected := (router != null and router.joy_connected_count() > 0) or (not is_headless and not Input.get_connected_joypads().is_empty())
	return {
		"fps_tiers": prefs.available_tiers_for_current_screen(),
		"target_fps": prefs.target_fps(),
		"max_refresh_hz": prefs.current_refresh_rate_hz(),
		"scale_mode_idx": prefs.scale_mode_idx,
		"low_power_idle": prefs.low_power_idle_throttle,
		"retail_master_pct": retail_master_pct,
		"audio_mix": mix,
		"touch_choice_double_tap": prefs.touch_choice_double_tap,
		"auto_read_speed": prefs.auto_read_speed,
		"gamepad_connected": gp_connected,
		"gamepad_swap": prefs.gamepad_swap_confirm_cancel,
		"gamepad_sensitivity": prefs.gamepad_cursor_sensitivity,
		"runtime_status_text": runtime_status_text,
	}

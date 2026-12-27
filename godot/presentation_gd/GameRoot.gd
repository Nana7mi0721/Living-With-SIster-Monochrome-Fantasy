extends Control
## Presentation root: owns the fixed 1/60 s clock, nine-band stage, dialog stack, and
## VmController signal translation. The C# core owns determinism; this node owns pixels,
## audio, and input routing.

const STEP := 1.0 / 60.0
const ACCUMULATOR_SNAP_EPSILON := 1e-12
const ACCUMULATOR_60HZ_LOCK_TOLERANCE := 0.0021
const IDLE_PREFETCH_UPLOAD_BUDGET_USEC := 2000
const DEFAULT_MAX_STEPS := 4
const MAX_STEPS_PER_FRAME := 8
const MAX_TRANSITION_FREEZE_FRAMES := 180
const MAX_LOAD_CURTAIN_FRAMES := 30
const LOAD_CURTAIN_FADE_FRAMES := 1
const MOBILE_HEARTBEAT_INTERVAL_SEC := 45.0
const SetupWizardScript := preload("res://presentation_gd/SetupWizard.gd")
const MobileDataBootstrapScript := preload("res://presentation_gd/MobileDataBootstrap.gd")
const BootSplashOverlayScript := preload("res://presentation_gd/BootSplashOverlay.gd")
const AppPaths := preload("res://presentation_gd/AppPaths.gd")
const _WolfConst := preload("res://presentation_gd/WolfConst.gd")
const _PlayOverlays := preload("res://presentation_gd/PlayOverlays.gd")
const _SaveTransferArchive := preload("res://presentation_gd/SaveTransferArchive.gd")
const _DisplayAndHotkeyPrefs := preload("res://presentation_gd/DisplayAndHotkeyPrefs.gd")
const _CrashFlightRecorder := preload("res://presentation_gd/CrashFlightRecorder.gd")
const _GamepadCursorOverlay := preload("res://presentation_gd/GamepadCursorOverlay.gd")
const _WindowIconsScript := preload("res://presentation/WindowIcons.cs")
const _WindowsFramePacingScript := preload("res://presentation/WindowsFramePacing.cs")
const _ImportStagingQueue := preload("res://presentation/ImportStagingQueue.cs")
const _IosFilePickerBridge := preload("res://presentation/IosFilePickerBridge.cs")
const _ModVfsBridge := preload("res://presentation/ModVfsBridge.cs")

const SCALE_MODES := _DisplayAndHotkeyPrefs.SCALE_MODES
# Action/skill picture slots polled for execution in Map1005 Ev8 battle click logic.
const BATTLE_TOUCH_ACTION_SLOTS: Array[int] = [3090, 3200, 3201, 3202, 3203, 3204, 3205, 3206]
# Retail speaker icon (Map1005 Ev34/35: Picture/speaker.png at (4,53)) and adjacent 3-block volume meter.
const SPEAKER_ICON_SLOT := 118
const SPEAKER_METER_SLOT := 119
const AUDIO_RECONCILE_POLL_SEC := 1.0
const MAP_SCENE_PREFETCH_CANDIDATES: Array[String] = [
	"hscene/header_bar.jpg",
	"Picture/speaker.png",
	"Picture/policy.png",
	"Picture/sub_button01.png",
]
const MAP_AUDIO_PREFETCH_CANDIDATES: Array[String] = [
	"SystemFile/[SE]Cursor.ogg",
]
const NIGHT_UI_PREFETCH_CANDIDATES: Array[String] = [
	"hscene/h_frame.png",
	"hscene/h_bg_001.jpg",
	"hscene/h_bg_002.png",
	"hscene/h_bg_005.png",
	"hscene/h_s04_pose01.png",
	"hscene/h_s04_pose01_paja.png",
	"hscene/h_s04_shortpants.png",
	"hscene/h_s04_pose01_pantu01.png",
	"hscene/pose_01.png",
	"hscene/pose_02.png",
	"hscene/pose_03.png",
	"hscene/pose_04.png",
	"hscene/pose_07.png",
	"dlc_data/pose_10.png",
	"cutin/cutin_193.png",
	"Picture/endbutton.png",
	"Picture/h_button_s01.png",
	"Picture/h_button_s02.png",
	"Picture/h_button_s03.png",
	"Picture/h_button_s06.png",
	"Picture/h_button_s07.png",
	"Picture/hbutton_m37.png",
	"Picture/sleeping_staus.png",
]
const PERF_FPS_LEVELS := _DisplayAndHotkeyPrefs.PERF_FPS_LEVELS
const PERF_FPS_LABELS := _DisplayAndHotkeyPrefs.PERF_FPS_LABELS
const AUTO_READ_SPEED_LABELS := _DisplayAndHotkeyPrefs.AUTO_READ_SPEED_LABELS
const BASE_WINDOW_SIZE := _DisplayAndHotkeyPrefs.BASE_WINDOW_SIZE
const DESKTOP_WINDOW_TITLE := _DisplayAndHotkeyPrefs.DESKTOP_WINDOW_TITLE
const WINDOW_DOCKBAR_ICON := "res://assets/boot/generated/icon_pc_dockbar.bin"
const WINDOW_CORNER_ICON := "res://assets/boot/generated/icon_pc_corner.bin"
const DISPLAY_SETTINGS_PATH := _DisplayAndHotkeyPrefs.DISPLAY_SETTINGS_PATH
const HOTKEYS_SETTINGS_PATH := _DisplayAndHotkeyPrefs.HOTKEYS_SETTINGS_PATH
const HOTKEYS_CONFIG_VERSION := _DisplayAndHotkeyPrefs.HOTKEYS_CONFIG_VERSION
const DEFAULT_HOTKEYS := _DisplayAndHotkeyPrefs.DEFAULT_HOTKEYS
const DEFAULT_APP_VERSION := "0.1.2"
const SESSION_PHASE_NAMES: Array[String] = ["boot", "title", "newgame", "bedroom", "failed"]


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

static func _env_value(upper_name: String, legacy_name: String) -> String:
	var val := OS.get_environment(upper_name)
	if not val.is_empty():
		return val
	return OS.get_environment(legacy_name)


func _invalidate_slot_thumbnails(slot: int) -> void:
	if assets == null or slot <= 0:
		return
	for ext in [".jpg", ".png", ".bmp"]:
		assets.invalidate_path("Save/save%d%s" % [slot, ext])
		assets.invalidate_path("save/save%d%s" % [slot, ext])


func _invalidate_thumbnail_file(logical: String, file_name: String) -> void:
	if assets == null:
		return
	if not logical.is_empty():
		assets.invalidate_path(logical)
	if not file_name.is_empty():
		assets.invalidate_path("Save/" + file_name)
		assets.invalidate_path("save/" + file_name)
		var slot := _SaveTransferArchive.thumbnail_slot_from_name(file_name)
		if slot > 0:
			_invalidate_slot_thumbnails(slot)


var PROF := {}
var _profile_enabled := _env_value("LWSMF_PROFILE", "LWsmf_PROFILE") == "1"
var dropped_steps: int = 0
var _mobile_heartbeat_timer: float = 0.0
var _low_memory_events: int = 0
var vm: VmController
var session: GameSessionController
var map_view: MapLayer
var assets: AssetDB
var _mounted_mod_count := 0
var mod_vfs: Object = null:
	set(value):
		mod_vfs = value
		_refresh_mounted_mod_count()
var _safe_boot_triggered := false
var _safe_boot_manual := false
var _safe_boot_notice_shown := false
var _startup_shift_held := false
var _force_safe_boot_override: int = -1
var _script_mod_hint_toast_shown := false
var stage: PictureStage
var message: MessageWindow
var choice: ChoiceWindow
var nameplate: Nameplate
var router: InputRouter
var audio: AudioManager
var overlays: PlayOverlays
var gamepad_cursor: _GamepadCursorOverlay = null
var flight_recorder: _CrashFlightRecorder = null

# 161/162 full-screen fade: black ColorRect plus frozen TextureRect on the VM clock.
var _transition_rect: ColorRect
var _transition_freeze_rect: TextureRect
var _transition_freeze_active := false
var _transition_freeze_frames := 0
var _vm_transition_probe_override: Object = null
var _vm_trim_probe_override: Object = null
var _transition_mode := 0
var _transition_frames := 0
var _transition_elapsed := 0
var _prev_transition_alpha := 0.0
var _curr_transition_alpha := 0.0
var _transition_finalize_pending := false
var _load_curtain_rect: ColorRect = null
var _load_curtain_active := false
var _load_curtain_frames := 0
var _load_curtain_fade_frames := 0
var _boot_splash: Control = null
var _boot_splash_fading: Control = null

var _prefs := _DisplayAndHotkeyPrefs.new()
var _display_settings_loaded := false
var _modal_release_guard := false
var _ui_hidden_for_cg := false
var _cg_restore_wait_key: int = KEY_NONE
var _cg_restore_wait_joy_button: int = -1
var _window_focused := true
var _app_paused := false
var _pending_bootstrap_reload := false
var _window_icons: RefCounted = null
var _frame_pacing: RefCounted = null
var _frame_pacing_wait_callable := Callable()
var _frame_pacing_wait_ready := false
var _frame_pacing_target_fps := 60
var _frame_pre_draw_connected := false
var _last_window_screen_id := -1
var _last_window_mode := -1
var _in_offscreen_capture := false
var _viewport_grab_count := 0
var _thumb_mutex := Mutex.new()
var _thumb_generations: Dictionary = {}
var _thumb_tasks: Dictionary = {}
var _force_async_thumbnails := false
var _bottom_safe_inset := 0.0
var _save_arrow_hover_slot := 0
var _save_slot_prefetch_queue: Array[String] = []
var _idle_prefetch_queue: Array[String] = []
var _boot_preload_started := false
var _ios_override: int = -1
var _last_restart_ok := false
var _pending_post_import_refresh := false
var _import_staging_queue: Object = null
var _ios_import_bridge: Object = null
var _android_importer_override: Object = null
var _android_importer_signal_connected := false
var _pending_import_batches: Array[Dictionary] = []
var _active_import_batch_id := ""
var _orphan_cleanup_task_id: int = -1
var _use_packed_vm_bridge := false
var _use_packed_key_eval := false
var _use_packed_pictures := false
var _vm_has_queued_pic_queries := false
var _vm_has_wait_key_input := false
var _live_wall_second_cache := -1
var _live_wall_second_checked_ms := -1000
var _use_o1_sys_ui := false
var _stage_has_defer_render := false
const IDLE_THROTTLE_DELAY_SEC := 0.5
const IDLE_THROTTLE_FPS := 15
var _idle_throttle_sec := 0.0
var _idle_throttle_active := false
var _audio_reconcile_timer := 0.0
const JOY_HEARTBEAT_POLL_SEC := 1.0
const JOY_TOUCH_RESTORE_GRACE_SEC := 1.5
var _joy_heartbeat_timer := 0.0
var _joy_connected_snapshot: Array[int] = []
var _joy_touch_restore_grace_sec := -1.0
var _touch_mode_before_joypad := false
var _gamepad_screen_keep_on := false
var _mobile_platform_override := -1
var _retail_master_pct := 100
var _mod_fallback_toast_shown := false
var _hotkeys: Dictionary:
	get:
		return _prefs.hotkeys
	set(value):
		_prefs.hotkeys = value

# Row CE43 last painted; Sys20 mirrors it so a cursor move repaints the title menu.
var _title_menu_cursor := -1
var _title_menu_options := PackedStringArray()
const CHOICE_HOVER_DEADZONE_SQ := 16.0
var _choice_hover_lock_pos := Vector2(-1, -1)
# Active CE264 speaker & position mode persist across consecutive 101 messages until cleared/changed.
var _active_speaker := ""
var _active_msg_pos_mode: int = _WolfConst.MSG_POS_BOTTOM
var _clean_scene_image: Image
var _action_input_pending := false
var _empirical_blank := EmpiricalBlankTracker.new()
var _battle_skill1_prev_visible := {3200: false, 3202: false}
var _mobile_hover_toast_shown := {"shop": false, "status": false}

var phase := "boot"
var frames := 0
var auto_advance := false
var user_auto_read_enabled := false
var auto_read_speed: int:
	get:
		return _prefs.auto_read_speed
	set(value):
		_prefs.auto_read_speed = clampi(value, 0, AUTO_READ_SPEED_LABELS.size() - 1)
		if overlays != null and user_auto_read_enabled:
			overlays.set_auto_read_badge(true, auto_read_speed_label())
var _auto_read_timer := 0.0
var _auto_read_tracked_text := ""
var _auto_read_char_count_text := ""
var _auto_read_char_count := 0
var faulted := false
var _accumulator := 0.0
var _status_lines: Array[String] = []
var _status_seq := 0
var _recent_logs: Array[String] = []


func _ready() -> void:
	# Keep GameRoot active while SceneTree is paused in mobile background so resume notifications arrive.
	process_mode = Node.PROCESS_MODE_ALWAYS
	PhysicsServer2D.set_active(false)
	set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
	# GameRoot spans the full 1024x576 viewport; IGNORE lets mouse events reach InputRouter.
	mouse_filter = Control.MOUSE_FILTER_IGNORE
	_startup_shift_held = _probe_shift_key_held()
	if MobileDataBootstrapScript.needs_bootstrap():
		phase = "bootstrap"
		var bootstrap = MobileDataBootstrapScript.new()
		bootstrap.name = "MobileDataBootstrap"
		bootstrap.process_mode = Node.PROCESS_MODE_PAUSABLE
		bootstrap.completed.connect(_on_mobile_data_bootstrap_completed)
		add_child(bootstrap)
		return
	if _should_use_boot_splash():
		if SetupWizardScript.data_ready():
			# Kick off background programs.json/database.json decompression before the
			# splash frame renders so cold boot overlaps managed parsing with splash init.
			_init_mod_vfs()
			vm = VmController.new()
			vm.StrictMode = true
			_vm_has_wait_key_input = vm.has_method("IsWaitingForKeyInput")
			vm.QueuePictureSignals = true
			vm.name = "Vm"
			vm.SetModVfs(mod_vfs)
			vm.SetModCacheDir(AppPaths.mods_dir().path_join(".cache"))
			if mod_vfs == null or not bool(mod_vfs.get("HasActiveScriptOverrides")):
				vm.BeginBackgroundBootPreload("")
			_boot_preload_started = true
		_boot_splash = BootSplashOverlayScript.new()
		_boot_splash.name = "BootSplashOverlay"
		_boot_splash.process_mode = Node.PROCESS_MODE_PAUSABLE
		add_child(_boot_splash)
		_boot_splash.call("set_progress", 0.10, true)
		call_deferred("_start_game", true)
		return
	_start_game(false)


func _should_use_boot_splash() -> bool:
	if _is_headless():
		return false
	# Defer boot only when GameRoot is launched as the top-level main scene; test harnesses
	# mount GameRoot as a child node and expect synchronous session setup in _ready().
	var tree := get_tree()
	return tree != null and get_parent() == tree.root


func _is_boot_splash_blocking() -> bool:
	return _boot_splash != null and is_instance_valid(_boot_splash) and (frames < 1 or not bool(_boot_splash.call("is_reveal_complete")))


static func _is_blocked_splash_input(event: InputEvent) -> bool:
	return event is InputEventKey \
		or event is InputEventMouseButton \
		or event is InputEventMouseMotion \
		or event is InputEventScreenTouch \
		or event is InputEventScreenDrag \
		or event is InputEventJoypadButton \
		or event is InputEventJoypadMotion


func _dismiss_boot_splash(duration: float = 0.25) -> void:
	if _boot_splash == null:
		return
	var splash: Control = _boot_splash
	_boot_splash = null
	if router != null:
		router.input_blocked = false
		router.clear_pointer_latches()
		router.clear_frame_latches()
		_arm_modal_release_guard()
	if is_instance_valid(splash):
		if duration > 0.0 and splash.is_inside_tree():
			_boot_splash_fading = splash
		splash.call("fade_out_and_free", duration)


func _start_game(staged: bool = false) -> void:
	if not SetupWizardScript.data_ready():
		_dismiss_boot_splash(0.0)
		phase = "setup"
		var wizard = SetupWizardScript.new()
		wizard.name = "SetupWizard"
		wizard.process_mode = Node.PROCESS_MODE_PAUSABLE
		wizard.setup_completed.connect(_on_setup_completed)
		add_child(wizard)
		return
	if flight_recorder == null:
		flight_recorder = _CrashFlightRecorder.new()
		flight_recorder.begin_session(true)
	if not _boot_preload_started:
		_init_mod_vfs()
		# Start pure-managed programs.json + database.json preload on background threads before
		# AssetDB scans disk/packs and Godot builds the UI tree.
		vm = VmController.new()
		vm.StrictMode = true
		_vm_has_wait_key_input = vm.has_method("IsWaitingForKeyInput")
		vm.QueuePictureSignals = true
		vm.name = "Vm"
		vm.SetModVfs(mod_vfs)
		vm.SetModCacheDir(AppPaths.mods_dir().path_join(".cache"))
		if mod_vfs == null or not bool(mod_vfs.get("HasActiveScriptOverrides")):
			vm.BeginBackgroundBootPreload("")
	_boot_preload_started = false
	# The Mod VFS is bound at construction so the asset indexes are built once.
	assets = AssetDB.new("", null, null, "", mod_vfs)
	assets.mod_asset_fallback.connect(_on_mod_asset_fallback)
	assets.large_texture_loaded.connect(_on_large_texture_loaded)
	_record_flight("MODS_MOUNTED", "mounted=%d safe_boot=%s" % [
		_mounted_mod_count,
		str(_safe_boot_triggered),
	])
	if _boot_splash != null:
		if not bool(_boot_splash.call("has_retail_textures")):
			_boot_splash.call("load_retail_textures", assets)
		_boot_splash.call("set_progress", 0.35)
	# One frame yield keeps the splash visible before the heavy scene build; the later
	# yields only re-rendered an unchanged splash and cost a full frame each.
	if staged and is_inside_tree():
		await get_tree().process_frame
		if not is_inside_tree():
			return

	stage = PictureStage.new(assets)
	add_child(stage)

	_transition_rect = ColorRect.new()
	# Above PictureStage (0..50), below front-end overlays (90+).
	_transition_rect.z_index = 60
	_transition_rect.color = Color(0, 0, 0, 0)
	_transition_rect.mouse_filter = Control.MOUSE_FILTER_IGNORE
	_transition_rect.set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
	_transition_rect.visible = false
	add_child(_transition_rect)

	_transition_freeze_rect = TextureRect.new()
	_transition_freeze_rect.z_index = 60
	_transition_freeze_rect.expand_mode = TextureRect.EXPAND_IGNORE_SIZE
	_transition_freeze_rect.stretch_mode = TextureRect.STRETCH_SCALE
	_transition_freeze_rect.mouse_filter = Control.MOUSE_FILTER_IGNORE
	_transition_freeze_rect.set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
	_transition_freeze_rect.visible = false
	add_child(_transition_freeze_rect)

	_load_curtain_rect = ColorRect.new()
	_load_curtain_rect.name = "LoadCurtain"
	_load_curtain_rect.z_index = 61
	_load_curtain_rect.color = Color(0, 0, 0, 1)
	_load_curtain_rect.mouse_filter = Control.MOUSE_FILTER_IGNORE
	_load_curtain_rect.set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
	_load_curtain_rect.visible = false
	add_child(_load_curtain_rect)

	message = MessageWindow.new(assets)
	stage.layer(PictureStage.LAYER_MESSAGE_FRAME).add_child(message)
	nameplate = Nameplate.new(assets)
	stage.layer(PictureStage.LAYER_NAMEPLATE).add_child(nameplate)
	choice = ChoiceWindow.new(assets)
	choice.bottom_limit_provider = Callable(self, "_choice_bottom_limit_y")
	stage.layer(PictureStage.LAYER_CHOICE_PANEL).add_child(choice)

	audio = AudioManager.new(assets)
	audio.name = "Audio"
	add_child(audio)

	router = InputRouter.new()
	router.input_blocked = _is_boot_splash_blocking()
	add_child(router)
	router.blank_space_predicate = Callable(self, "is_touch_blank_space")
	router.touch_action_tap_recorder = Callable(self, "record_touch_action_tap")
	router.touch_tap_hover_only_predicate = Callable(self, "is_battle_touch_hover_only")
	router.empirical_blank_verifier = Callable(self, "is_empirical_blank_double_tap")
	router.ui_touch_consumer = Callable(self, "_overlays_consume_touch_point")
	router.action_pressed.connect(_on_action)
	router.cancel_pressed.connect(_on_cancel)
	router.wheel_pressed.connect(_on_wheel)
	router.move_pressed.connect(_on_move)
	router.hover_changed.connect(_on_hover)
	router.touch_sidebar_swipe.connect(_on_touch_sidebar_swipe)
	router.touch_mode_changed.connect(_on_touch_mode_changed)
	router.touch_ui_hide_toggled.connect(_on_touch_ui_hide_toggled)
	router.joy_backlog_toggled.connect(_on_joy_backlog_toggled)
	router.joy_cg_hide_toggled.connect(_on_joy_cg_hide_toggled)
	router.joy_drawer_toggled.connect(_on_joy_drawer_toggled)
	router.joy_audio_settings_toggled.connect(_on_joy_audio_settings_toggled)
	router.joy_mute_toggled.connect(_on_joy_mute_toggled)
	router.joy_connection_notice.connect(_on_joy_connection_notice)
	router.joy_activity.connect(_on_joy_activity)
	router.virtual_cursor_updated.connect(_on_virtual_cursor_updated)

	gamepad_cursor = _GamepadCursorOverlay.new()
	add_child(gamepad_cursor)
	if not _is_headless():
		_joy_connected_snapshot.clear()
		for dev_id in Input.get_connected_joypads():
			_joy_connected_snapshot.append(int(dev_id))

	choice.chosen.connect(_on_choice_chosen)
	message.confirm_requested.connect(_on_message_confirm)

	if vm == null:
		vm = VmController.new()
		vm.StrictMode = true
		_vm_has_wait_key_input = vm.has_method("IsWaitingForKeyInput")
		# Drain Picture() through TakePicturesJson to avoid cross-language Variant payload churn.
		vm.QueuePictureSignals = true
		vm.name = "Vm"
		vm.SetModVfs(mod_vfs)
		vm.SetModCacheDir(AppPaths.mods_dir().path_join(".cache"))
	vm.SetKeyStateProvider(self, "_key_state")
	vm.SetPictureStateProvider(self, "_picture_state")
	vm.SetMediaPak(assets.media_pak)
	vm.SetAssetRoot(assets.root_dir)
	add_child(vm)

	map_view = MapLayer.new()
	map_view.name = "MapView"
	map_view.visible = false
	stage.layer(PictureStage.LAYER_MAP).add_child(map_view)

	session = GameSessionController.new()
	session.name = "Session"
	add_child(session)
	session.Setup(vm, self)
	assets.set_save_dir(session.SaveDirectory)
	_build_overlays()
	_load_hotkeys()
	if not _is_headless():
		DisplayServer.window_set_title(DESKTOP_WINDOW_TITLE if is_desktop_platform() else "妹相随")
		var win := get_window()
		if win != null and not win.size_changed.is_connected(_on_window_size_changed):
			win.size_changed.connect(_on_window_size_changed)
	_init_windows_frame_pacing()
	_load_display_settings()
	_apply_safe_area()
	_apply_windows_window_icons()
	_refresh_windows_window_icons.call_deferred(0.25)
	_refresh_windows_window_icons.call_deferred(1.0)

	vm.connect("SoundRequested", _on_sound)
	vm.connect("MessageOptionsChanged", _on_message_options_changed)
	vm.connect("SpeakerChanged", _on_speaker_changed)
	vm.connect("MessageRequested", func(text: String, face: int) -> void: session.ShowMessage(text, face))
	vm.connect("MessageClosed", func() -> void: session.NotifyMessageClosed())
	vm.connect("ChoicesRequested", func(options: Array) -> void: session.ShowChoices(PackedStringArray(options)))
	vm.connect("TeleportRequested", _on_teleport)
	vm.connect("TransitionRequested", _on_transition)
	vm.connect("EffectRequested", _on_effect)
	vm.connect("ReturnToTitleRequested", _on_return_to_title)
	vm.connect("EndGameRequested", _on_end_game)
	vm.connect("ColorChangeRequested", _on_color_change)
	vm.connect("ProFeatureRequested", _on_pro_feature)
	vm.connect("ForegroundEventEntered", _on_event_entered)
	_use_o1_sys_ui = stage != null and stage.has_method("has_visible_system_ui")
	_stage_has_defer_render = stage != null and stage.has_method("set_defer_render")
	_use_packed_vm_bridge = vm != null and session != null \
		and vm.has_method("BeginFrameInputPacked") \
		and vm.has_method("EndFrameQueryPacked") \
		and session.has_method("EndFrameSessionPacked")
	_use_packed_key_eval = _use_packed_vm_bridge \
		and vm.has_method("SetPackedInputEvalEnabled") \
		and vm.has_method("BeginFrameInputWithKeyStatePacked") \
		and vm.has_method("SyncPackedKeyState")
	_use_packed_pictures = vm != null and vm.has_method("TakePicturesPacked")
	_vm_has_queued_pic_queries = vm != null \
		and vm.has_method("HasQueuedPictures") \
		and vm.has_method("HasQueuedPictureForSlot") \
		and vm.has_method("HasQueuedPictureInRange")
	if _use_packed_key_eval:
		vm.SetPackedInputEvalEnabled(true)
		_sync_packed_key_state()
	if _boot_splash != null:
		_boot_splash.call("set_progress", 0.55)

	if not vm.LoadPrograms(""):
		_dismiss_boot_splash(0.0)
		phase = "failed"
		var load_err: String = str(vm.LastError) if vm != null else ""
		var fail_msg := "加载游戏脚本失败：%s" % load_err if not load_err.is_empty() else "GameRoot: programs.json missing"
		status(fail_msg)
		push_error(fail_msg)
		report_fault(fail_msg)
		return
	if _boot_splash != null:
		_boot_splash.call("set_progress", 0.85)
	_seed_live_rng_if_windowed()
	if not session.StartTitle():
		_dismiss_boot_splash(0.0)
		phase = "failed"
		push_error("GameRoot: title event missing")
		return
	phase = session.Phase
	_record_flight("BOOT_COMPLETE", "phase=%s" % phase)
	_clear_mod_safe_boot_marker()
	_check_faulted_mod_fonts()
	if overlays != null and session != null:
		overlays.set_transfer_context(str(session.SaveDirectory), session)
	if _safe_boot_triggered and not _safe_boot_notice_shown:
		_safe_boot_notice_shown = true
		if not _is_headless() and overlays != null:
			var safe_save_dir: String = str(session.SaveDirectory) if session != null else ""
			overlays.show_safe_boot_notice(AppPaths.mods_dir(), mod_vfs, _safe_boot_manual, safe_save_dir, session)
		elif overlays != null:
			var safe_toast := "已通过安全模式启动（跳过全部 Mod 并回退原版）" if _safe_boot_manual else "上次 Mod 加载异常，已临时禁用全部 Mod 回退原版"
			_show_toast(safe_toast, 5000)
	else:
		_maybe_show_script_mod_hint_toast()
	if _boot_splash != null:
		# Snap reveal bar to 100% immediately so boot completion never stalls behind catch-up animation.
		_boot_splash.call("set_progress", 1.0, true)
	call_deferred("_on_title_first_frame_idle")
	call_deferred("_on_startup_import_init")


func _on_title_first_frame_idle() -> void:
	_refresh_bg_resume_banner_on_title()
	if session != null and session.has_method("WarmMapTilesAsync"):
		var tiles_path := AppPaths.package_root().path_join("game_data/map_tiles.json").simplify_path()
		session.call("WarmMapTilesAsync", tiles_path)
	if vm != null and vm.has_method("WarmDeferredMapsAsync"):
		vm.call("WarmDeferredMapsAsync", "")


func _probe_shift_key_held() -> bool:
	if _is_headless() or OS.has_feature("mobile"):
		return false
	return Input.is_key_pressed(KEY_SHIFT) or Input.is_physical_key_pressed(KEY_SHIFT)


func _is_force_safe_boot_requested() -> bool:
	if _force_safe_boot_override >= 0:
		return _force_safe_boot_override == 1
	if _env_value("LWSMF_SAFE_BOOT", "LWsmf_SAFE_BOOT") == "1":
		return true
	return _startup_shift_held or _probe_shift_key_held()


func _maybe_show_script_mod_hint_toast() -> void:
	if _script_mod_hint_toast_shown or _safe_boot_triggered or overlays == null:
		return
	if phase != "title":
		return
	if OS.has_feature("mobile"):
		return
	if mod_vfs == null or not bool(mod_vfs.get("HasActiveScriptOverrides")):
		return
	_script_mod_hint_toast_shown = true
	var key_name := OS.get_keycode_string(int(_hotkeys.get("save_transfer", KEY_F8)))
	if key_name.is_empty():
		key_name = "F8"
	_show_toast("已加载脚本 Mod · 按 Shift+%s 可随时管理或卸载" % key_name, 5500)


func _refresh_mounted_mod_count() -> void:
	if mod_vfs == null:
		_mounted_mod_count = 0
		return
	var raw: Variant = mod_vfs.get("MountedModCount")
	_mounted_mod_count = int(raw) if raw != null else 0


func _init_mod_vfs() -> void:
	if mod_vfs != null and mod_vfs.has_method("Close"):
		mod_vfs.call("Close")
	mod_vfs = null
	_safe_boot_triggered = false
	_safe_boot_manual = false
	_safe_boot_notice_shown = false
	_script_mod_hint_toast_shown = false
	if _ModVfsBridge == null:
		UiSkin.set_mod_vfs(null)
		return
	var mods_dir := AppPaths.mods_dir()
	var bridge: Object = _ModVfsBridge.new()
	if bridge == null:
		UiSkin.set_mod_vfs(null)
		return
	if _is_force_safe_boot_requested():
		_safe_boot_triggered = true
		_safe_boot_manual = true
		bridge.call("ClearSafeBootMarker", mods_dir)
		UiSkin.set_mod_vfs(null)
		push_warning("[ModVfs] Safe Boot triggered manually (Shift held): skipped mounting mods")
		return
	if bool(bridge.call("HasSafeBootMarker", mods_dir)):
		_safe_boot_triggered = true
		bridge.call("ClearSafeBootMarker", mods_dir)
		UiSkin.set_mod_vfs(null)
		push_warning("[ModVfs] Safe Boot triggered: skipped mounting mods after previous abnormal startup")
		return
	if DirAccess.dir_exists_absolute(mods_dir) and bool(bridge.call("HasAnyEnabledMod", mods_dir)):
		bridge.call("WriteSafeBootMarker", mods_dir)
		bridge.call("MountFromModsDir", mods_dir, false)
		var errs_var: Variant = bridge.call("GetMountErrors")
		if errs_var is Array:
			for err_item in errs_var:
				push_warning("[ModVfs] %s" % str(err_item))
		if int(bridge.get("MountedModCount")) > 0:
			mod_vfs = bridge
			UiSkin.set_mod_vfs(mod_vfs)
			return
		bridge.call("ClearSafeBootMarker", mods_dir)
	UiSkin.set_mod_vfs(null)


func _clear_mod_safe_boot_marker() -> void:
	var mods_dir := AppPaths.mods_dir()
	if mod_vfs != null and mod_vfs.has_method("ClearSafeBootMarker"):
		mod_vfs.call("ClearSafeBootMarker", mods_dir)
		return
	if _ModVfsBridge != null:
		var bridge: Object = _ModVfsBridge.new()
		if bridge != null and bridge.has_method("ClearSafeBootMarker"):
			bridge.call("ClearSafeBootMarker", mods_dir)


func _build_overlays() -> void:
	overlays = _PlayOverlays.new()
	add_child(overlays)
	overlays.backlog_closed.connect(func() -> void: _arm_modal_release_guard())
	overlays.drawer_closed.connect(func() -> void: _arm_modal_release_guard())
	overlays.title_cancelled.connect(func() -> void: _arm_modal_release_guard())
	overlays.title_confirmed.connect(_on_title_confirmed)
	overlays.save_overwrite_confirmed.connect(_on_save_slot_save_requested)
	overlays.save_load_confirmed.connect(_on_save_slot_load_requested)
	overlays.save_delete_confirmed.connect(_on_save_slot_delete_requested)
	overlays.save_overwrite_cancelled.connect(func() -> void: _arm_modal_release_guard())
	overlays.quit_confirmed.connect(_on_quit_confirmed)
	overlays.quit_cancelled.connect(func() -> void: _arm_modal_release_guard())
	overlays.save_transfer_closed.connect(_on_save_transfer_closed)
	overlays.save_transfer_imported.connect(_on_save_transfer_imported)
	overlays.mod_manager_closed.connect(func() -> void:
		_refresh_mounted_mod_count()
		_arm_modal_release_guard()
		if not _pending_import_batches.is_empty() or _has_external_import_sources():
			call_deferred("poll_pending_import_batches"))
	overlays.mods_reload_requested.connect(_on_mods_reload_requested)
	overlays.mods_save_and_reload_requested.connect(_on_mods_save_and_reload_requested)
	overlays.mod_imported.connect(_on_mod_imported)
	overlays.import_batch_acknowledged.connect(ack_import_batch)
	overlays.save_page_return_title_requested.connect(request_return_to_title)
	overlays.save_page_transfer_requested.connect(open_save_transfer)
	overlays.save_page_quick_save_requested.connect(func() -> void:
		if can_open_quick_ui():
			_trigger_quick_save())
	overlays.save_page_quick_load_requested.connect(func() -> void:
		if can_open_quick_ui():
			_trigger_quick_load())
	overlays.drawer_action_requested.connect(_on_drawer_action)
	overlays.fault_export_requested.connect(export_diagnostics)
	overlays.fault_recover_requested.connect(recover_to_last_save)
	overlays.fault_restart_requested.connect(restart_after_fault)
	overlays.bg_resume_continue_requested.connect(_on_bg_resume_continue_requested)
	overlays.bg_resume_dismiss_requested.connect(_on_bg_resume_dismiss_requested)
	overlays.audio_settings_closed.connect(_on_audio_settings_closed)
	overlays.audio_mix_changed.connect(_on_audio_mix_changed)
	overlays.audio_master_level_changed.connect(_on_audio_master_level_changed)
	overlays.settings_fps_selected.connect(func(fps: int) -> void: set_target_fps(fps, true))
	overlays.settings_scale_mode_selected.connect(func(mode_idx: int) -> void: set_scaling_mode(mode_idx, true))
	overlays.settings_low_power_toggled.connect(func(enabled: bool) -> void: set_low_power_idle_throttle(enabled, true))
	overlays.settings_touch_double_tap_toggled.connect(func(enabled: bool) -> void: set_touch_choice_double_tap(enabled, true))
	overlays.settings_auto_read_speed_selected.connect(func(speed_idx: int) -> void: set_auto_read_speed(speed_idx, true))
	overlays.settings_gamepad_swap_selected.connect(func(swapped: bool) -> void: set_gamepad_swap_confirm_cancel(swapped, true))
	overlays.settings_gamepad_sensitivity_selected.connect(func(sens: float) -> void: set_gamepad_cursor_sensitivity(sens, true))
	overlays.settings_tab_reset_requested.connect(_on_settings_tab_reset_requested)
	overlays.auto_badge_speed_requested.connect(_on_auto_badge_speed_requested)
	overlays.auto_badge_disable_requested.connect(_on_auto_badge_disable_requested)
	overlays.fault_modal_closed.connect(func() -> void:
		if is_ios_platform() and faulted:
			overlays.show_fault_modal(_failure_reason(), _has_any_recovery_save())
			return
		_arm_modal_release_guard()
		_show_toast("错误弹窗已隐藏，按 Esc 或 F12 重新打开"))


func _on_setup_completed() -> void:
	get_tree().call_deferred("reload_current_scene")


func _on_mobile_data_bootstrap_completed(ok: bool) -> void:
	if not ok:
		return
	if _app_paused or not _window_focused:
		_pending_bootstrap_reload = true
		return
	_pending_bootstrap_reload = false
	get_tree().call_deferred("reload_current_scene")


func _exit_tree() -> void:
	flush_pending_thumbnail_tasks()
	if _frame_pre_draw_connected and RenderingServer.frame_pre_draw.is_connected(_on_frame_pre_draw):
		RenderingServer.frame_pre_draw.disconnect(_on_frame_pre_draw)
	_frame_pre_draw_connected = false
	_release_frame_pacing()
	if assets != null and assets.has_method("drain_prefetch_tasks"):
		assets.drain_prefetch_tasks()
	# Close the shared media pak pool and drop the dead instance weak references so the
	# process does not keep the pack file and its readers alive after the scene is gone.
	AssetDB.release_shared_media_pak()
	if _orphan_cleanup_task_id >= 0:
		WorkerThreadPool.wait_for_task_completion(_orphan_cleanup_task_id)
		_orphan_cleanup_task_id = -1
	if _window_icons != null and _window_icons.has_method("Release"):
		_window_icons.call("Release")
	if not _is_headless():
		_set_gamepad_screen_keep_on(false)
		OS.low_processor_usage_mode = false
		if is_desktop_platform():
			DisplayServer.cursor_set_shape(DisplayServer.CURSOR_ARROW)


func _can_use_low_processor_mode(allow_headless: bool = false) -> bool:
	if _prefs != null and not _prefs.low_power_idle_throttle:
		return false
	if (not allow_headless and _is_headless()) or not _window_focused or faulted:
		return false
	if phase in ["boot", "setup", "bootstrap", "failed"]:
		return false
	if auto_advance or _modal_window_open():
		return false
	if _transition_frames > 0 or _transition_freeze_active or _load_curtain_active or _load_curtain_fade_frames > 0:
		return false
	if _boot_splash_fading != null:
		if is_instance_valid(_boot_splash_fading) and not _boot_splash_fading.is_queued_for_deletion():
			return false
		_boot_splash_fading = null
	if _boot_splash != null:
		return false
	if audio != null and audio.has_active_fades_or_pending_se():
		return false
	if overlays != null and (overlays.is_ios_picker_active() or overlays.is_lan_upload_active() or overlays.is_toast_active()):
		return false
	if message != null and message.is_open() and (not message.finished or user_auto_read_enabled):
		return false
	if stage != null and stage.has_active_animations():
		return false
	if router != null and (router.is_confirm_hold_candidate() or router.is_touch_pointer_held() or router.has_active_touches() or router.has_active_joypad_motion_or_repeat()):
		return false
	if _joy_touch_restore_grace_sec >= 0.0:
		return false
	return true


func _can_idle_throttle(allow_headless: bool = false) -> bool:
	if (not allow_headless and _is_headless()) or _app_paused or not _window_focused or faulted:
		return false
	if auto_advance or (session != null and session.ScriptedInput):
		return false
	if _env_value("LWSMF_PERF_STRICT", "LWsmf_PERF_STRICT") == "1":
		return false
	if not _idle_throttle_active and not allow_headless and Engine.max_fps == 0 \
			and (_prefs == null or not _prefs.uses_managed_frame_pacing()):
		return false
	if not _can_use_low_processor_mode(allow_headless):
		return false
	if vm == null:
		return true
	if not vm.IsForegroundBusy():
		return true
	if vm.IsWaitingForMessage() and message != null and message.is_open() and message.finished:
		return true
	if vm.IsWaitingForChoice() and choice != null and choice.is_open:
		return true
	if _vm_has_wait_key_input and bool(vm.call("IsWaitingForKeyInput")):
		return true
	return false


func _step_idle_throttle(delta: float, allow_headless: bool = false) -> bool:
	if _can_idle_throttle(allow_headless):
		_idle_throttle_sec += maxf(0.0, delta)
		if _idle_throttle_sec >= IDLE_THROTTLE_DELAY_SEC and not _idle_throttle_active:
			_idle_throttle_active = true
			if not _is_headless():
				_release_frame_pacing()
				_prefs.set_background_vsync_safe()
				var idle_fps := mini(IDLE_THROTTLE_FPS, _prefs.target_fps())
				Engine.max_fps = idle_fps
				_prefs.sync_android_target_frame_rate(idle_fps)
	else:
		_wake_from_idle_throttle()
	return _idle_throttle_active


func _wake_from_idle_throttle() -> void:
	_idle_throttle_sec = 0.0
	if _idle_throttle_active:
		_idle_throttle_active = false
		if not _is_headless() and _window_focused and not _app_paused:
			_apply_performance_tier()


func is_idle_throttled() -> bool:
	return _idle_throttle_active


static func step_fixed_accumulator(
		acc: float,
		delta: float,
		step_budget: int = DEFAULT_MAX_STEPS,
		lock_single_step_at_60hz: bool = false
	) -> Dictionary:
	var max_steps := maxi(1, step_budget)
	var clamped_delta := maxf(delta, 0.0)
	if lock_single_step_at_60hz \
			and acc < ACCUMULATOR_60HZ_LOCK_TOLERANCE \
			and clamped_delta >= STEP - ACCUMULATOR_60HZ_LOCK_TOLERANCE \
			and clamped_delta <= STEP + ACCUMULATOR_60HZ_LOCK_TOLERANCE:
		return {
			"steps": 1,
			"accumulator": 0.0,
			"dropped": 0,
		}
	var next_acc := acc + clamped_delta
	var steps := 0
	# Snap exact 1/60, 1/90, and 1/120 refresh fractions within 1e-12 s so long high-FPS
	# runs accumulate zero ULP drift.
	while next_acc + ACCUMULATOR_SNAP_EPSILON >= STEP and steps < max_steps:
		next_acc -= STEP
		if next_acc < ACCUMULATOR_SNAP_EPSILON:
			next_acc = 0.0
		steps += 1
	var dropped := 0
	if next_acc + ACCUMULATOR_SNAP_EPSILON >= STEP:
		dropped = int(floor((next_acc + ACCUMULATOR_SNAP_EPSILON) / STEP))
		next_acc = fmod(next_acc, STEP)
		if next_acc < ACCUMULATOR_SNAP_EPSILON or absf(next_acc - STEP) < ACCUMULATOR_SNAP_EPSILON:
			next_acc = 0.0
	return {
		"steps": steps,
		"accumulator": next_acc,
		"dropped": dropped,
	}


func dropped_step_count() -> int:
	return dropped_steps


func _format_android_memory_fragment(mem: Dictionary) -> String:
	if mem.is_empty():
		return ""
	var avail_mb := float(int(mem.get("availMem", 0))) / (1024.0 * 1024.0)
	var total_mb := float(int(mem.get("totalMem", 0))) / (1024.0 * 1024.0)
	var thresh_mb := float(int(mem.get("threshold", 0))) / (1024.0 * 1024.0)
	var low_flag := bool(mem.get("lowMemory", false))
	return " android_mem=%.0f/%.0fMiB(thr=%.0fMiB,low=%s)" % [avail_mb, total_mb, thresh_mb, str(low_flag)]


func _record_mobile_heartbeat() -> String:
	var map_id: int = int(session.MapId) if session != null else -1
	var low_mem_cnt: int = assets.low_memory_count if assets != null else _low_memory_events
	var android_mem := _prefs.query_android_memory_info()
	var detail := "phase=%s map=%d low_mem=%d dropped_steps=%d%s" % [
		phase,
		map_id,
		low_mem_cnt,
		dropped_steps,
		_format_android_memory_fragment(android_mem),
	]
	if flight_recorder != null:
		return flight_recorder.record("HEARTBEAT", detail, assets, true)
	return detail


func _process(delta: float) -> void:
	if overlays != null:
		overlays.tick_toast()
		overlays.poll_ios_file_picker()
		overlays.poll_lan_upload_server()
	_pump_save_slot_prefetch()
	_pump_idle_asset_prefetches()
	if message != null:
		message.paused = _app_paused or _modal_window_open()
	if _app_paused:
		return
	if phase == "boot" or phase == "failed" or phase == "setup" or phase == "bootstrap" or faulted:
		if not _is_headless() and OS.low_processor_usage_mode:
			OS.low_processor_usage_mode = false
		if phase == "failed" and overlays != null:
			report_fault(_failure_reason())
		return
	if _boot_splash != null and frames >= 1 and bool(_boot_splash.call("is_reveal_complete")):
		_dismiss_boot_splash(0.25)
	var splash_blocking := _is_boot_splash_blocking()
	if router != null:
		router.input_blocked = splash_blocking
	if splash_blocking:
		# Allow one frame to render the title scene beneath the splash, then hold game ticks until reveal completes.
		_accumulator = 0.0
		if frames < 1:
			advance_frame()
	else:
		# Keep maxSteps=4 for >=30 fps anti-spiral protection while allowing 15/10 fps throttle to stay aligned with audio.
		var fps := maxi(1, mini(target_fps(), IDLE_THROTTLE_FPS) if _idle_throttle_active else target_fps())
		if not _window_focused and not _is_headless() and Engine.max_fps > 0:
			fps = maxi(1, mini(fps, Engine.max_fps))
		var step_budget := DEFAULT_MAX_STEPS if fps >= 30 else clampi(ceili(60.0 / float(fps)) * 2, DEFAULT_MAX_STEPS, MAX_STEPS_PER_FRAME)
		var lock_60hz := (fps == 60) and (stage == null or not stage.is_visual_interpolation_enabled())
		var step_res := step_fixed_accumulator(_accumulator, delta, step_budget, lock_60hz)
		_accumulator = float(step_res["accumulator"])
		var steps_to_run := int(step_res["steps"])
		dropped_steps += int(step_res["dropped"])
		var deferring_render := _stage_has_defer_render and stage != null and steps_to_run >= 2
		if deferring_render:
			stage.set_defer_render(true)
		for _step_idx in range(steps_to_run):
			advance_frame()
		if deferring_render and stage != null:
			stage.set_defer_render(false)
	if stage != null and stage.is_visual_interpolation_enabled():
		var render_alpha := 1.0 if (splash_blocking or _modal_window_open() or _app_paused or faulted) else clampf(_accumulator / STEP, 0.0, 1.0)
		stage.apply_visual_interpolation(render_alpha)
		_apply_transition_interpolation(render_alpha)
	if not splash_blocking:
		if router != null and not _ui_hidden_for_cg:
			router.step_joypad_repeat(delta)
			router.step_virtual_cursor(delta)
		step_joypad_touch_grace(delta)
		step_user_auto_read(delta)
	_sync_title_menu()
	if _boot_splash != null and frames >= 1 and bool(_boot_splash.call("is_reveal_complete")):
		_dismiss_boot_splash(0.25)
	_sync_mobile_and_overlay_state(delta)
	if not _pending_import_batches.is_empty():
		_try_present_pending_import_batch()
	if overlays != null:
		if overlays.stats_open():
			overlays.refresh_stats(vm)
		if overlays.debug_open():
			var ptr := router.hover_position if router != null else Vector2.ZERO
			var seen := router.mouse_seen if router != null else false
			var inst_str := session.DescribeInstances() if session != null else ""
			var pic_cnt := stage.picture_count() if stage != null else 0
			var diag_line := ""
			if session != null and vm != null and router != null:
				diag_line = "Deny=basic:%d/dev:%s  Guard=modal:%s/act:%s  v295=%d" % [
					int(session.BasicAllDeny), str(vm.DeviceDeny),
					str(_modal_release_guard), str(router.action_entry_suppressed()),
					int(vm.GetVar(295)),
				]
			overlays.refresh_debug(Engine.get_frames_per_second(), frames, phase, inst_str, pic_cnt, ptr, seen, assets, diag_line)
	if not _is_headless():
		var want_low_proc := _can_use_low_processor_mode()
		if OS.low_processor_usage_mode != want_low_proc:
			OS.low_processor_usage_mode = want_low_proc
		_step_idle_throttle(delta)
		if _prefs.is_mobile_effective() and not _idle_throttle_active:
			_mobile_heartbeat_timer += maxf(0.0, delta)
			if _mobile_heartbeat_timer >= MOBILE_HEARTBEAT_INTERVAL_SEC:
				_mobile_heartbeat_timer = 0.0
				_record_mobile_heartbeat()
	if not _idle_throttle_active and audio != null:
		_audio_reconcile_timer += maxf(0.0, delta)
		if _audio_reconcile_timer >= AUDIO_RECONCILE_POLL_SEC:
			_audio_reconcile_timer = 0.0
			audio.reconcile_audio_output()
	if not _is_headless() and not _idle_throttle_active and router != null:
		_joy_heartbeat_timer += maxf(0.0, delta)
		if _joy_heartbeat_timer >= JOY_HEARTBEAT_POLL_SEC:
			_joy_heartbeat_timer = 0.0
			poll_joypad_connections(Input.get_connected_joypads())


func _consume_picture_queue_packed(packed: Dictionary) -> bool:
	if packed.is_empty():
		return true
	var count := int(packed.get("count", 0))
	if count <= 0:
		return true
	var meta: PackedInt32Array = packed.get("meta", PackedInt32Array())
	var files: PackedStringArray = packed.get("files", PackedStringArray())
	var texts: PackedStringArray = packed.get("texts", PackedStringArray())
	var args_offsets: PackedInt32Array = packed.get("args_offsets", PackedInt32Array())
	var args_flat: PackedInt32Array = packed.get("args_flat", PackedInt32Array())
	var anim_offsets: PackedInt32Array = packed.get("anim_offsets", PackedInt32Array())
	var anim_flat: PackedInt32Array = packed.get("anim_flat", PackedInt32Array())
	var is_ios_title := is_ios_platform() and phase == "title"
	var track_only := bool(vm.TrackPicturesOnly)
	for i in range(count):
		var m := i * 7
		var number := meta[m]
		var action := meta[m + 1]
		var anchor := meta[m + 2]
		var kind := meta[m + 3]
		var scale_mode := meta[m + 4]
		var blend := meta[m + 5]
		var bitflags := meta[m + 6]
		var file := files[i]
		var text := texts[i]
		var a0 := args_offsets[i]
		var a1 := args_offsets[i + 1]
		var args: Array = []
		if a1 > a0:
			args.resize(a1 - a0)
			for k in range(a1 - a0):
				args[k] = args_flat[a0 + k]
		var n0 := anim_offsets[i]
		var n1 := anim_offsets[i + 1]
		var animate: Array = []
		if n1 > n0:
			animate.resize(n1 - n0)
			for k in range(n1 - n0):
				animate[k] = anim_flat[n0 + k]
		if is_ios_title and number == 5 and (action == 0 or action == 1):
			action = 2
			args = [0]
		var flags := {
			"scale_mode": scale_mode,
			"keep_shift": (bitflags & 1) != 0,
			"relative": (bitflags & 2) != 0,
			"has_span": (bitflags & 4) != 0,
			"blend": blend,
		}
		if track_only:
			stage.track_picture(number, action, file, text, args, anchor, kind, animate, flags)
		else:
			stage.draw_picture(number, action, file, text, args, anchor, kind, animate, flags)
	if _clean_scene_image != null and not _system_ui_visible():
		_clean_scene_image = null
	return true


func _consume_picture_queue(queued: String) -> bool:
	if queued.is_empty():
		return true
	var batch: Variant = JSON.parse_string(queued)
	if not batch is Array:
		push_error("picture queue JSON is not an array: %s" % queued.left(120))
		return false
	for p in batch:
		if not p is Dictionary:
			continue
		var entry: Dictionary = p
		var raw_animate: Variant = entry.get("animate", [])
		var animate: Array = raw_animate if raw_animate is Array else []
		var raw_args: Variant = entry.get("args", [])
		var args: Array = raw_args if raw_args is Array else []
		var number := int(entry.get("number", 0))
		var action := int(entry.get("action", 0))
		if is_ios_platform() and phase == "title" and number == 5 and (action == 0 or action == 1):
			action = 2
			args = [0]
		var file := str(entry.get("file", ""))
		var text := str(entry.get("text", ""))
		var anchor := int(entry.get("anchor", 0))
		var kind := int(entry.get("kind", -1))
		var flags := {
			"scale_mode": int(entry.get("scale_mode", 0)),
			"keep_shift": bool(entry.get("keep_shift", false)),
			"relative": bool(entry.get("relative", false)),
			"has_span": bool(entry.get("has_span", false)),
			"blend": int(entry.get("blend", -1)),
		}
		if vm.TrackPicturesOnly:
			stage.track_picture(number, action, file, text, args, anchor, kind, animate, flags)
		else:
			stage.draw_picture(number, action, file, text, args, anchor, kind, animate, flags)
	if _clean_scene_image != null and not _system_ui_visible():
		_clean_scene_image = null
	return true


func _batch_opens_system_ui(batch: Array) -> bool:
	for p in batch:
		if not p is Dictionary:
			continue
		var number := int(p.get("number", 0))
		var action := int(p.get("action", 0))
		if action == 0 and number >= 12000 and number <= 12599:
			return true
	return false


func _system_ui_visible() -> bool:
	if stage == null:
		return false
	if _use_o1_sys_ui:
		return stage.has_visible_system_ui()
	for number in range(12000, 12600):
		if stage.picture_rect(number).size.x > 0.0:
			return true
	return false


static func crop_image_to_content_rect(image: Image, vp_transform: Transform2D = Transform2D(), design_size: Vector2i = BASE_WINDOW_SIZE) -> Image:
	if image == null or image.is_empty():
		return image
	var img_w := image.get_width()
	var img_h := image.get_height()
	if img_w <= 0 or img_h <= 0:
		return image
	var content_rect := Rect2i()
	if vp_transform != Transform2D() and design_size.x > 0 and design_size.y > 0:
		var p0 := vp_transform * Vector2.ZERO
		var p1 := vp_transform * Vector2(design_size)
		var rx := clampi(int(round(minf(p0.x, p1.x))), 0, img_w)
		var ry := clampi(int(round(minf(p0.y, p1.y))), 0, img_h)
		var rx2 := clampi(int(round(maxf(p0.x, p1.x))), 0, img_w)
		var ry2 := clampi(int(round(maxf(p0.y, p1.y))), 0, img_h)
		if rx2 > rx and ry2 > ry:
			content_rect = Rect2i(rx, ry, rx2 - rx, ry2 - ry)
	if content_rect.size.x <= 0 or content_rect.size.y <= 0:
		var scale := minf(float(img_w) / float(design_size.x), float(img_h) / float(design_size.y))
		var cw := clampi(int(round(float(design_size.x) * scale)), 1, img_w)
		var ch := clampi(int(round(float(design_size.y) * scale)), 1, img_h)
		content_rect = Rect2i((img_w - cw) / 2, (img_h - ch) / 2, cw, ch)
	if content_rect.position == Vector2i.ZERO and content_rect.size == Vector2i(img_w, img_h):
		return image
	return image.get_region(content_rect)


func _grab_viewport_image() -> Image:
	_viewport_grab_count += 1
	if _is_headless() or not is_inside_tree():
		return null
	var viewport := get_viewport()
	if viewport == null or viewport.get_texture() == null:
		return null
	var image := viewport.get_texture().get_image()
	if image == null or image.is_empty():
		return null
	return crop_image_to_content_rect(image, viewport.get_final_transform(), BASE_WINDOW_SIZE)


func advance_frame() -> void:
	if phase == "boot" or phase == "failed" or phase == "setup" or phase == "bootstrap" or faulted:
		if phase == "failed" and overlays != null:
			report_fault(_failure_reason())
		return
	_release_modal_guard_if_free()
	if router != null:
		router.release_action_suppression_if_free()
	# Pause the deterministic clock while a modal overlay (backlog/title confirm) is open,
	# but keep advancing the load curtain so opening F8/F9 never freezes a full-screen blackout.
	if _modal_window_open():
		_reset_battle_skill1_prev_visible()
		_tick_load_curtain()
		return
	if choice != null and choice.is_open and choice.is_touch_armed():
		choice.tick_touch_confirm()
	if _ui_hidden_for_cg and not _can_hide_ui_for_cg():
		set_ui_hidden_for_cg(false)
	if not _ui_hidden_for_cg:
		if auto_advance and message.is_open() and not message.choice_attached():
			message.confirm()
		elif not auto_advance and not session.ScriptedInput and router != null:
			var dialogue_eligible := not faulted and not _modal_window_open() \
				and message.is_open() and not message.choice_attached() and not choice.is_open
			var event_battle_hold_eligible := _is_event_battle_confirm_hold_eligible()
			var hold_eligible := dialogue_eligible or event_battle_hold_eligible
			var stop_barrier := faulted or _modal_window_open() or choice.is_open \
				or _save_load_ui_active() \
				or (not dialogue_eligible and (phase == "title" or _battle_action_buttons_visible()))
			if router.step_confirm_hold(hold_eligible, stop_barrier):
				if dialogue_eligible:
					_advance_held_message()
				elif event_battle_hold_eligible:
					_modal_release_guard = false
					router.emit_confirm_hold_pulse()
			var pointer_hold_eligible := _is_pointer_hold_eligible(event_battle_hold_eligible)
			router.step_touch_pointer_hold(pointer_hold_eligible)
	# Pointer starts at (-1,-1) before any mouse event so slots cannot hover at (0,0).
	var pointer := router.hover_position if router.mouse_seen else Vector2(-1, -1)
	var guarded := _modal_release_guard or _ui_hidden_for_cg
	var left_p := router.left_frame_pressed() and not guarded
	var right_p := router.right_frame_pressed() and not guarded
	var middle_p := router.middle_frame_pressed() and not guarded
	var wheel_n := 0 if _ui_hidden_for_cg else router.wheel_notch()
	if _use_packed_vm_bridge:
		var wall_sec := _live_wall_second_or_neg1()
		if _use_packed_key_eval:
			var cg_blocked := _is_cg_input_blocked()
			var scripted := session != null and bool(session.ScriptedInput)
			var held := 0 if (scripted or cg_blocked or router == null) else router.held_mask(not _modal_release_guard)
			vm.BeginFrameInputWithKeyStatePacked(
				pointer.x, pointer.y, left_p, right_p, middle_p, wheel_n, wall_sec,
				held, cg_blocked, _modal_release_guard, scripted
			)
		else:
			vm.BeginFrameInputPacked(pointer.x, pointer.y, left_p, right_p, middle_p, wheel_n, wall_sec)
	else:
		vm.SetPointer(pointer.x, pointer.y)
		vm.SetPointerPressed(left_p)
		vm.SetPointerRightPressed(right_p)
		vm.SetPointerMiddlePressed(middle_p)
		vm.SetFrameWheel(wheel_n)
		_sync_live_clock_if_windowed()
		vm.BeginFrameInput()
	if stage != null:
		stage.rotate_hit_polls()
		if stage.is_visual_interpolation_enabled():
			stage.begin_visual_step()
	var defer_step := _stage_has_defer_render and stage != null
	if defer_step:
		stage.set_defer_render(true)
	if _profile_enabled:
		var _p0 := Time.get_ticks_usec()
		session.AdvanceFrame()
		var _p1 := Time.get_ticks_usec()
		if faulted:
			if defer_step:
				stage.set_defer_render(false)
			return
		_flush_pending_pictures()
		var _p2 := Time.get_ticks_usec()
		stage.tick()
		var _p3 := Time.get_ticks_usec()
		PROF["session"] = PROF.get("session", 0) + (_p1 - _p0)
		PROF["pictures"] = PROF.get("pictures", 0) + (_p2 - _p1)
		PROF["stage_tick"] = PROF.get("stage_tick", 0) + (_p3 - _p2)
	else:
		session.AdvanceFrame()
		if faulted:
			if defer_step:
				stage.set_defer_render(false)
			return
		_flush_pending_pictures()
		stage.tick()
	stage.tick_screen_tint()
	if defer_step:
		stage.set_defer_render(false)
	_sync_screen_tint()
	_tick_transition()
	_tick_load_curtain()
	if _clean_scene_image != null and not _system_ui_visible():
		_clean_scene_image = null
	if _use_packed_vm_bridge:
		var q: PackedInt32Array = vm.EndFrameQueryPacked()
		var s: PackedInt32Array = session.EndFrameSessionPacked()
		_apply_master_audio_volumes(q[4], q[5], q[6], q[7])
		frames = s[0]
		var pcode := s[1]
		phase = SESSION_PHASE_NAMES[pcode] if pcode >= 0 and pcode < SESSION_PHASE_NAMES.size() else session.Phase
		_update_empirical_tap_after_frame()
		if q[0] != 0:
			report_fault(vm.FaultReason)
			return
		if q[1] != 0:
			router.consume_touch_ok()
		if q[2] != 0:
			router.consume_touch_cancel()
		var save_ui_active := (q[8] != 0) and _system_ui_visible()
		if q[3] != 0 or not save_ui_active:
			router.consume_wheel_pulse()
	else:
		_sync_master_audio_volumes()
		frames = session.Frames
		phase = session.Phase
		_update_empirical_tap_after_frame()
		if vm.Faulted:
			report_fault(vm.FaultReason)
			return
		if vm.ConsumeOkObserved():
			router.consume_touch_ok()
		if vm.ConsumeCancelObserved():
			router.consume_touch_cancel()
		if vm.ConsumeWheelObserved() or not _save_load_ui_active():
			router.consume_wheel_pulse()
	_step_battle_skill1_meter_hover_nudge()
	_step_mobile_hover_toast()
	router.clear_frame_latches()
	_action_input_pending = false


func _is_cg_input_blocked() -> bool:
	return _ui_hidden_for_cg or _cg_restore_wait_key != KEY_NONE or _cg_restore_wait_joy_button >= 0


func _sync_packed_key_state() -> void:
	if not _use_packed_key_eval or vm == null:
		return
	var cg_blocked := _is_cg_input_blocked()
	var scripted := session != null and bool(session.ScriptedInput)
	var held := 0 if (scripted or cg_blocked or router == null) else router.held_mask(not _modal_release_guard)
	vm.SyncPackedKeyState(held, cg_blocked, _modal_release_guard, scripted)


## Opcode 123 polls through this bound method so the Callable stays alive across the session.
func _key_state(mask: int, auto_keys: int) -> int:
	if session.ScriptedInput:
		return vm.ScriptedKeyCode
	var device := (mask >> 8) & 0x0F
	if _is_cg_input_blocked():
		if device != 0:
			return 0
		return vm.KeyCodeForPoll(mask, 0, auto_keys, 0)
	if _modal_release_guard and device == 3 and (mask & 0x0F) == 0:
		return 0
	var held := router.held_mask(not _modal_release_guard)
	return vm.KeyCodeForPoll(mask, held, auto_keys, router.wheel_notch())


## Do not let the click/key that opened an event satisfy that event's own first poll.
func _on_event_entered(event_id: int, _is_root: bool) -> void:
	_mark_empirical_tap_dirty()
	if router == null or (session != null and session.ScriptedInput):
		return
	if router.action_input_held():
		router.suppress_action_until_release()
		# Preserve single-frame EngineState(7) click edge during title boot except for Save/Item UIs.
		if phase != "title" or event_id == 128 or event_id == 131:
			if vm != null:
				vm.SetPointerHeld(false)
		_sync_packed_key_state()


func start_event(event_id: int) -> bool:
	if not vm.StartEvent(event_id):
		return false
	phase = "event"
	return true



func _on_action() -> void:
	if _is_boot_splash_blocking() or faulted or _ui_hidden_for_cg or _modal_release_guard or _modal_window_open():
		return
	var pointer := router.is_pointer_input()
	if pointer and _try_open_audio_from_speaker_point(router.hover_position):
		return
	var action_denied := (int(session.BasicAllDeny) & 1) != 0
	if choice.is_open:
		if action_denied:
			router.clear_click_latch()
			return
		if pointer and choice.hover_at(router.hover_position) < 0:
			router.clear_click_latch()
			return
		var is_touch_tap := router != null and router.last_input_source == "touch"
		if is_touch_tap and _prefs.touch_choice_double_tap:
			if not choice.handle_touch_tap(router.hover_position):
				router.consume_touch_ok()
				router.clear_click_latch()
				return
		if pointer:
			_arm_modal_release_guard()
		_action_input_pending = true
		choice.confirm()
		return
	if message.is_open():
		var was_finished := message.finished
		message.confirm()
		if user_auto_read_enabled:
			_auto_read_timer = 0.0
			_auto_read_tracked_text = "" if was_finished else message.full_text
		if pointer:
			if was_finished:
				_arm_modal_release_guard(false)
			else:
				# Clear same-frame click latches without breaking hold-to-advance.
				router.clear_pointer_latches(true)
				_sync_packed_key_state()
		elif was_finished:
			_action_input_pending = true
			_suppress_confirmed_action_until_release()
		return
	if action_denied:
		router.clear_click_latch()
		return
	if _maybe_handle_save_ui_action(pointer):
		return
	_action_input_pending = true
	session.PressActionKey()


func _advance_held_message() -> void:
	if message == null or not message.is_open() or message.choice_attached():
		return
	var was_finished := message.finished
	var pointer := router != null and router.is_pointer_input()
	message.confirm()
	if user_auto_read_enabled:
		_auto_read_timer = 0.0
		_auto_read_tracked_text = "" if was_finished else message.full_text
	if pointer:
		if was_finished:
			_arm_modal_release_guard(false)
		elif router != null:
			router.clear_pointer_latches(true)
			_sync_packed_key_state()
	elif was_finished:
		_action_input_pending = true
		_suppress_confirmed_action_until_release()


func _on_cancel() -> void:
	if _is_boot_splash_blocking() or faulted or _ui_hidden_for_cg:
		return
	if overlays != null and overlays.is_modal_open():
		if overlays.close_topmost_modal():
			_arm_modal_release_guard()
		return
	if _modal_release_guard:
		return
	if (int(session.BasicAllDeny) & 2) != 0:
		return
	var pointer := router != null and router.is_pointer_input()
	if choice.is_open:
		if not choice.allow_cancel:
			if router != null:
				router.consume_touch_cancel()
			return
		if pointer:
			_arm_modal_release_guard()
		choice.cancel()
		return
	# Retail cancel does not discard an unread line; only message-bottom actions advance it.


func _on_wheel(direction: int) -> void:
	if _is_boot_splash_blocking() or faulted:
		return
	if _modal_window_open():
		if overlays != null and (backlog_open() or (router != null and router.last_input_source == "joypad")):
			overlays.scroll_active_modal_page(direction)
		return
	if choice.is_open:
		var is_touch := router != null and router.last_input_source == "touch"
		var effective_dir := -direction if is_touch else direction
		var bit := 0
		if effective_dir < 0:
			bit = 16
		elif effective_dir > 0:
			bit = 32
		if bit != 0 and (int(session.BasicAllDeny) & bit) != 0:
			if is_touch:
				router.clear_wheel_latches()
			return
		choice.move(effective_dir)
		_choice_hover_lock_pos = router.hover_position if router.mouse_seen else Vector2(-1, -1)
		if is_touch:
			router.clear_wheel_latches()
	elif message.is_open() and direction < 0 and (router == null or router.last_input_source != "joypad"):
		open_backlog()


func _on_move(dx: int, dy: int) -> void:
	if _is_boot_splash_blocking() or faulted or _ui_hidden_for_cg:
		return
	if _modal_window_open():
		if backlog_open() and dy != 0 and overlays != null:
			overlays.scroll_backlog_lines(dy)
		return
	if choice.is_open:
		var bit := 16 if dy < 0 else 32 if dy > 0 else 0
		if (int(session.BasicAllDeny) & bit) != 0:
			return
		choice.move(dy)
		_choice_hover_lock_pos = router.hover_position if router.mouse_seen else Vector2(-1, -1)
		return


## Only real mouse motion reaches here, so a resting mouse never steals the keyboard cursor.
func _on_hover(position: Vector2) -> void:
	if _is_boot_splash_blocking() or faulted or _ui_hidden_for_cg or _modal_window_open():
		return
	if choice.is_open:
		if _choice_hover_lock_pos.x >= 0.0:
			if position.distance_squared_to(_choice_hover_lock_pos) < CHOICE_HOVER_DEADZONE_SQ:
				return
			_choice_hover_lock_pos = Vector2(-1, -1)
		choice.hover_at(position)


func _on_choice_chosen(index: int) -> void:
	var was_open := choice.is_open
	choice.close()
	if phase == "title":
		session.SetTitleMenuVisible(false)
	if not was_open:
		return
	if router != null:
		router.clear_confirm_hold()
	_suppress_confirmed_action_until_release()
	if index < 0:
		session.CancelChoice()
		return
	if phase == "title":
		session.SelectTitleChoice(index)
	else:
		session.PickChoice(index)


## A decide input that closed a message or choice must not satisfy the next 123 poll.
func _suppress_confirmed_action_until_release() -> void:
	if router != null and router.action_input_held():
		router.suppress_action_until_release()
		_sync_packed_key_state()



func _flush_pending_pictures() -> void:
	if vm == null:
		return
	if _vm_has_queued_pic_queries and not bool(vm.HasQueuedPictures()):
		return
	if _use_packed_pictures:
		var packed: Dictionary = vm.TakePicturesPacked()
		if not packed.is_empty():
			_consume_picture_queue_packed(packed)
		return
	var queued := str(vm.TakePicturesJson())
	if not queued.is_empty():
		_consume_picture_queue(queued)


## Opcode 124 host answer: the stage owns the measured geometry and hit boxes.
func _picture_state(number: int, field: int, pointer: Vector2) -> Variant:
	if not _vm_has_queued_pic_queries or bool(vm.HasQueuedPictureForSlot(number)):
		_flush_pending_pictures()
	return stage.picture_state(number, field, pointer)


## Channel 0 = BGM, 1 = BGS, 2 = SE.
func _on_sound(channel: int, action: int, file: String, volume: int, frames: int) -> void:
	_sync_master_audio_volumes()
	if action == 1:
		audio.stop(channel, frames)
		return
	audio.play(channel, file, volume, vm.SoundLoopPoint, vm.SoundTempo, frames)


func _on_message_options_changed(_window_id: int, pos_mode: int, _face_id: int, speaker: String, _window_name: String) -> void:
	_active_msg_pos_mode = pos_mode
	_active_speaker = speaker.strip_edges()
	if message != null:
		message.set_position_mode(pos_mode)
	if choice != null and choice.is_open:
		choice.queue_redraw()


func _choice_bottom_limit_y() -> float:
	if message != null and message.is_open() and message.position_mode == _WolfConst.MSG_POS_BOTTOM:
		return message.bubble_rect().position.y - 8.0
	var bottom_inset := _bottom_safe_inset
	if bottom_inset <= 0.0 and overlays != null and overlays.has_method("bottom_safe_inset"):
		bottom_inset = overlays.bottom_safe_inset()
	if bottom_inset > 0.0:
		return 576.0 - bottom_inset - 8.0
	return -1.0


func _on_speaker_changed(speaker: String) -> void:
	_active_speaker = speaker.strip_edges()


func _sync_active_nameplate() -> void:
	if nameplate == null:
		return
	if _active_speaker.is_empty():
		nameplate.hide_speaker()
		return
	var bubble := message.bubble_rect()
	nameplate.show_speaker(_active_speaker, Vector2(bubble.position.x + 14.0, bubble.position.y - 28.0))


func _on_message(text: String, face: int) -> void:
	_wake_from_idle_throttle()
	_mark_empirical_tap_dirty()
	_auto_read_timer = 0.0
	_auto_read_tracked_text = ""
	message.open(text, face if face > 0 else 0)
	if vm != null and vm.MessageKeptForChoice:
		message.attach_choice_window()
	_sync_active_nameplate()
	if choice != null and choice.is_open:
		choice.queue_redraw()
	# Backlog is memory-only history with WOLF escape codes stripped.
	var entry := TextTokenizer.plain_text(TextTokenizer.tokenize(message.full_text))
	if not _active_speaker.is_empty() and _active_msg_pos_mode != _WolfConst.MSG_POS_CENTER:
		entry = "%s: %s" % [_active_speaker, entry]
	if overlays != null:
		overlays.push_backlog(entry)


func _on_message_closed() -> void:
	_wake_from_idle_throttle()
	_mark_empirical_tap_dirty()
	_auto_read_timer = 0.0
	_auto_read_tracked_text = ""
	message.close()
	# Hide visually between consecutive sentences without clearing _active_speaker.
	if nameplate != null:
		nameplate.hide_speaker()
	if choice != null and choice.is_open:
		choice.queue_redraw()


func _on_message_confirm() -> void:
	if vm.IsWaitingForMessage():
		session.DismissMessage()


func _on_choices(options: Array, selected: int = 0) -> void:
	_wake_from_idle_throttle()
	_mark_empirical_tap_dirty()
	var packed := PackedStringArray()
	for option in options:
		packed.append(str(option))
	if packed.is_empty():
		return
	if session.Phase == "title" and is_ios_platform() and packed.size() >= 3:
		packed = packed.slice(0, 2)
		selected = clampi(selected, 0, packed.size() - 1)
	_choice_hover_lock_pos = Vector2(-1, -1)
	choice.open(packed, _choice_position(), session.ChoiceAllowsCancel, selected)
	if session.Phase == "title":
		_title_menu_options = packed
		_attach_title_menu()


func _on_choices_closed() -> void:
	_wake_from_idle_throttle()
	_mark_empirical_tap_dirty()
	_choice_hover_lock_pos = Vector2(-1, -1)
	choice.close()
	if phase == "title":
		session.SetTitleMenuVisible(false)


func _on_teleport(target: int, map_id: int, x: int, y: int, options: int) -> void:
	_mark_empirical_tap_dirty()
	session.QueueTeleport(target, map_id, x, y, options)
	status("teleport map=%d (%d,%d) target=%d" % [map_id, x, y, target])


func _clear_transition_overlays() -> void:
	_transition_frames = 0
	_transition_elapsed = 0
	_transition_mode = 0
	_transition_finalize_pending = false
	_transition_freeze_active = false
	_transition_freeze_frames = 0
	_prev_transition_alpha = 0.0
	_curr_transition_alpha = 0.0
	if _transition_rect != null:
		_transition_rect.color.a = 0.0
		_transition_rect.visible = false
	if _transition_freeze_rect != null:
		_transition_freeze_rect.modulate.a = 0.0
		_transition_freeze_rect.visible = false
		_transition_freeze_rect.texture = null


func is_load_curtain_visible() -> bool:
	return _load_curtain_rect != null and _load_curtain_rect.visible


func _clear_load_curtain() -> void:
	_load_curtain_active = false
	_load_curtain_frames = 0
	_load_curtain_fade_frames = 0
	if _load_curtain_rect != null:
		_load_curtain_rect.color.a = 0.0
		_load_curtain_rect.visible = false


func _maybe_arm_load_curtain() -> void:
	if _load_curtain_rect == null or stage == null or vm == null:
		return
	if stage.has_visible_scene_picture():
		return
	if vm.GetVar(302) != 2:
		return
	_load_curtain_active = true
	_load_curtain_frames = 0
	_load_curtain_fade_frames = 0
	_load_curtain_rect.color = Color(0, 0, 0, 1.0)
	_load_curtain_rect.visible = true


func _tick_load_curtain() -> void:
	if _load_curtain_active:
		_load_curtain_frames += 1
		var scene_ready := stage != null and stage.has_visible_scene_picture()
		if scene_ready or _load_curtain_frames >= MAX_LOAD_CURTAIN_FRAMES:
			_load_curtain_active = false
			if _load_curtain_rect == null or _is_headless() or LOAD_CURTAIN_FADE_FRAMES <= 0:
				_clear_load_curtain()
			else:
				_load_curtain_fade_frames = LOAD_CURTAIN_FADE_FRAMES
		return
	if _load_curtain_fade_frames > 0:
		_load_curtain_fade_frames -= 1
		if _load_curtain_fade_frames <= 0:
			_clear_load_curtain()
		elif _load_curtain_rect != null:
			_load_curtain_rect.color.a = float(_load_curtain_fade_frames) / float(LOAD_CURTAIN_FADE_FRAMES)


## Battle two-step touch gate: keep single taps hover-only unless hitting an active action slot.
func is_battle_touch_hover_only(point: Vector2) -> bool:
	if router == null or not router.touch_mode:
		return false
	if faulted or vm == null or stage == null:
		return false
	if _modal_window_open() or _save_load_ui_active():
		return false
	if message != null and message.is_open():
		return false
	if choice != null and choice.is_open:
		return false
	if vm.GetVar(340) != 1:
		return false
	if vm.GetVar(350) != 0:
		return false
	if not _battle_action_buttons_visible() and not stage.has_active_hit_polls():
		return false
	return not stage.has_visible_hit_in_slots(BATTLE_TOUCH_ACTION_SLOTS, point)


func _battle_action_buttons_visible() -> bool:
	if vm == null or stage == null or vm.GetVar(340) != 1:
		return false
	for slot in BATTLE_TOUCH_ACTION_SLOTS:
		if stage.is_picture_visible(slot):
			return true
	return false


func _is_pointer_hold_eligible(event_battle_hold_eligible: bool = false) -> bool:
	if faulted or _modal_window_open() or _save_load_ui_active() or phase == "title" or event_battle_hold_eligible:
		return false
	if (choice != null and choice.is_open) or (message != null and message.is_open()):
		return false
	if router != null and is_battle_touch_hover_only(router.hover_position):
		return false
	return true


func _is_event_battle_confirm_hold_eligible() -> bool:
	if router == null or not router.touch_mode:
		return false
	if faulted or vm == null or session == null or stage == null:
		return false
	if _modal_window_open() or _save_load_ui_active() or phase == "title":
		return false
	if (message != null and message.is_open()) or (choice != null and choice.is_open):
		return false
	if vm.GetVar(340) == 1:
		return vm.GetVar(350) != 0 \
			or (not _battle_action_buttons_visible() and not stage.has_active_hit_polls())
	return not session.GetForegroundStackSignature().is_empty() and not stage.has_active_hit_polls()


func _reset_battle_skill1_prev_visible() -> void:
	_battle_skill1_prev_visible[3200] = false
	_battle_skill1_prev_visible[3202] = false


## On touch, nudge hover onto newly revealed Brother (3200) or Kana (3202) Skill 1 so Map1005 Ev30 runs its meter.
func _step_battle_skill1_meter_hover_nudge() -> void:
	if faulted or vm == null or stage == null or router == null \
			or _modal_window_open() or _save_load_ui_active() or phase == "title" \
			or vm.GetVar(340) != 1:
		_reset_battle_skill1_prev_visible()
		return
	var vis_3200 := stage.is_picture_visible(3200)
	var vis_3202 := stage.is_picture_visible(3202)
	if not router.touch_mode or vm.GetVar(350) != 0 \
			or (message != null and message.is_open()) \
			or (choice != null and choice.is_open):
		_battle_skill1_prev_visible[3200] = vis_3200
		_battle_skill1_prev_visible[3202] = vis_3202
		return
	if not vis_3200:
		_battle_skill1_prev_visible[3200] = false
	if not vis_3202:
		_battle_skill1_prev_visible[3202] = false
	# Wait until the touch lifts so release-time hover update cannot overwrite the nudged target.
	if router.has_active_touches():
		return
	var nudged := false
	if vis_3200 and not bool(_battle_skill1_prev_visible[3200]):
		if vm.GetVar(495) != 2 and vm.GetVar(345) >= 1 and (vm.GetVar(598) != 1 or vm.GetVar(344) >= 4):
			var rect_3200 := stage.picture_rect(3200)
			if rect_3200.size.x > 0.0 and rect_3200.size.y > 0.0:
				router.hover_position = rect_3200.get_center()
				router.mouse_seen = true
				nudged = true
	if not nudged and vis_3202 and not bool(_battle_skill1_prev_visible[3202]):
		if vm.GetVar(346) >= 1:
			var rect_3202 := stage.picture_rect(3202)
			if rect_3202.size.x > 0.0 and rect_3202.size.y > 0.0:
				router.hover_position = rect_3202.get_center()
				router.mouse_seen = true
	_battle_skill1_prev_visible[3200] = vis_3200
	_battle_skill1_prev_visible[3202] = vis_3202


func _step_mobile_hover_toast(event_source: Object = null) -> void:
	if router == null or not router.touch_mode or faulted \
			or _modal_window_open() or phase == "title" \
			or (message != null and message.is_open()) \
			or (choice != null and choice.is_open):
		return
	if bool(_mobile_hover_toast_shown["shop"]) and bool(_mobile_hover_toast_shown["status"]):
		return
	var src: Object = event_source if event_source != null else session
	if src == null:
		return
	if not bool(_mobile_hover_toast_shown["shop"]) and (bool(src.call("HasCommonEvent", 35)) or bool(src.call("HasCommonEvent", 84))):
		_mobile_hover_toast_shown["shop"] = true
		_show_toast("长按拖动可查看说明，短按确认")
	elif not bool(_mobile_hover_toast_shown["status"]) and bool(src.call("HasCommonEvent", 234)):
		_mobile_hover_toast_shown["status"] = true
		_show_toast("长按拖动可查看说明，短按确认")


func _on_transition(kind: int, flags: int) -> void:
	_wake_from_idle_throttle()
	_mark_empirical_tap_dirty()
	_flush_pending_pictures()
	var phase_mode: int = vm.TransitionPhase if vm != null else 0
	if phase_mode == 0:
		status("transition kind=%d flags=%d (phase 0 no-op)" % [kind, flags])
		return
	if phase_mode == 1:
		# 161 PrepareTransition: freeze current scene so 162 can crossfade without dipping to black.
		_clear_transition_overlays()
		var img := _grab_viewport_image()
		if img != null and img.get_width() > 0 and img.get_height() > 0 and _transition_freeze_rect != null:
			_transition_freeze_rect.texture = ImageTexture.create_from_image(img)
			_transition_freeze_rect.modulate = Color.WHITE
			_transition_freeze_rect.visible = true
			_transition_freeze_active = true
		status("transition prepare kind=%d flags=%d" % [kind, flags])
		return
	if kind < 0:
		_clear_transition_overlays()
		status("transition kind=%d flags=%d (hard cut)" % [kind, flags])
		return
	_transition_frames = maxi(1, flags & 0xFF)
	_transition_elapsed = 0
	_transition_finalize_pending = false
	if phase_mode == 2:
		_transition_mode = 1
		_prev_transition_alpha = 1.0
		_curr_transition_alpha = 1.0
		if _transition_freeze_active and _transition_freeze_rect != null and _transition_freeze_rect.texture != null:
			_transition_freeze_rect.visible = true
			_transition_freeze_rect.modulate.a = 1.0
			if _transition_rect != null:
				_transition_rect.visible = false
		elif _transition_rect != null:
			_transition_rect.visible = true
			_transition_rect.color.a = 1.0
	else:
		_transition_freeze_active = false
		if _transition_freeze_rect != null:
			_transition_freeze_rect.visible = false
			_transition_freeze_rect.texture = null
		_transition_mode = 0
		_prev_transition_alpha = 0.0
		_curr_transition_alpha = 0.0
		if _transition_rect != null:
			_transition_rect.visible = true
			_transition_rect.color.a = 0.0
	status("transition kind=%d flags=%d (fade %d frames)" % [kind, flags, _transition_frames])


func _apply_transition_interpolation(alpha: float) -> void:
	if _transition_frames <= 0 and not _transition_finalize_pending:
		return
	var interp_alpha := lerpf(_prev_transition_alpha, _curr_transition_alpha, clampf(alpha, 0.0, 1.0))
	_apply_transition_overlay_alpha(interp_alpha)


func _apply_transition_overlay_alpha(alpha: float) -> void:
	if _transition_mode == 1:
		if _transition_freeze_active and _transition_freeze_rect != null:
			_transition_freeze_rect.modulate.a = alpha
		elif _transition_rect != null:
			_transition_rect.color.a = alpha
	elif _transition_rect != null:
		_transition_rect.color.a = alpha


## Mode 0: black triangle wave 0 -> 1 -> 0; Mode 1: crossfade/fadeout 1 -> 0.
func _tick_transition() -> void:
	if _transition_frames <= 0:
		if _transition_finalize_pending:
			# The final sub-frame segment already reached the target alpha, so the
			# overlays can go without leaving a half-faded frame behind.
			_clear_transition_overlays()
		if _transition_freeze_active:
			_transition_freeze_frames += 1
			var vm_probe: Object = _vm_transition_probe_override if _vm_transition_probe_override != null else vm
			var idle := vm_probe == null or not bool(vm_probe.call("IsRunning"))
			if not idle and vm_probe.has_method("IsForegroundBusy") and not bool(vm_probe.call("IsForegroundBusy")):
				idle = true
			if idle or _transition_freeze_frames >= MAX_TRANSITION_FREEZE_FRAMES:
				_clear_transition_overlays()
		return
	_prev_transition_alpha = _curr_transition_alpha
	_transition_elapsed += 1
	if _transition_elapsed >= _transition_frames:
		# Land on the target alpha and keep the overlay alive for the last
		# sub-frame segment; clearing it right here would drop the overlay in a
		# single frame on high-refresh displays.
		_curr_transition_alpha = _transition_target_alpha()
		_apply_transition_overlay_alpha(_curr_transition_alpha)
		_transition_frames = 0
		_transition_elapsed = 0
		_transition_finalize_pending = true
		return
	var t := clampf(float(_transition_elapsed) / float(_transition_frames), 0.0, 1.0)
	if _transition_mode == 1:
		var alpha := 1.0 - t
		_curr_transition_alpha = alpha
		_apply_transition_overlay_alpha(alpha)
	else:
		var tri := 1.0 - absf(2.0 * t - 1.0)
		_curr_transition_alpha = tri
		_apply_transition_overlay_alpha(tri)


## Opacity the transition converges to once every frame of the fade has elapsed.
func _transition_target_alpha() -> float:
	var t := 1.0
	if _transition_mode == 1:
		return 1.0 - t
	return 1.0 - absf(2.0 * t - 1.0)


func _on_effect(kind: int, duration: int, args: Array) -> void:
	if not _vm_has_queued_pic_queries or args.size() < 4 or bool(vm.HasQueuedPictureInRange(int(args[2]), int(args[3]))):
		_flush_pending_pictures()
	if not stage.effect(kind, duration, args):
		if _env_value("LWSMF_TRACE_EFFECTS", "LWsmf_TRACE_EFFECTS") == "1":
			status("effect kind=%d duration=%d (no target)" % [kind, duration])


## Opcode 1000 kinds 0/3 touch save thumbnails; kind 5 stays a VM timed wait.
func _on_pro_feature(kind: int, _milliseconds: int, path: String) -> void:
	_handle_save_thumbnail_request(kind, path, 0)


func _bump_thumbnail_generation(task_key: String) -> int:
	_thumb_mutex.lock()
	var next_gen := int(_thumb_generations.get(task_key, 0)) + 1
	_thumb_generations[task_key] = next_gen
	_thumb_mutex.unlock()
	return next_gen


func _is_thumbnail_generation_current(task_key: String, gen: int) -> bool:
	_thumb_mutex.lock()
	var current := int(_thumb_generations.get(task_key, 0)) == gen
	_thumb_mutex.unlock()
	return current


func _wait_thumbnail_task(task_key: String) -> void:
	if not _thumb_tasks.has(task_key):
		return
	var entry: Variant = _thumb_tasks[task_key]
	_thumb_tasks.erase(task_key)
	var task_id := int(entry.get("id", -1)) if entry is Dictionary else int(entry)
	if task_id >= 0:
		WorkerThreadPool.wait_for_task_completion(task_id)


func flush_pending_thumbnail_tasks() -> void:
	if _thumb_tasks.is_empty():
		return
	var keys := _thumb_tasks.keys()
	for raw_key in keys:
		_wait_thumbnail_task(str(raw_key))


func _handle_save_thumbnail_request(kind: int, path: String, refresh_slot: int) -> void:
	var logical := path.replace("\\", "/").strip_edges()
	if not logical.to_lower().begins_with("save/"):
		return
	var rel_after_save := logical.substr(5)
	if rel_after_save.is_empty() or rel_after_save.contains("/") or rel_after_save == "." or rel_after_save == "..":
		return
	var raw_name := logical.get_file()
	var file_name := raw_name.to_lower()
	if file_name.is_empty():
		return
	var ext := ("." + file_name.get_extension()) if not file_name.get_extension().is_empty() else ""
	if ext not in [".png", ".jpg", ".bmp"]:
		return
	var directory: String = session.SaveDirectory
	if directory.is_empty():
		status("pro-feature %d: save directory unavailable" % kind)
		return
	var target: String = directory.path_join(file_name)
	var task_key := target.replace("\\", "/").to_lower()
	match kind:
		0:
			var image := _thumbnail_source_image()
			if image == null:
				status("save thumbnail failed: no viewport image")
				return
			var dir_error := DirAccess.make_dir_recursive_absolute(directory)
			if dir_error != OK:
				status("save thumbnail failed: %s" % error_string(dir_error))
				return
			# Supersede any prior in-flight write for this slot before waiting so stale work exits early.
			var gen := _bump_thumbnail_generation(task_key)
			_wait_thumbnail_task(task_key)
			var run_async := (not _is_headless()) or _force_async_thumbnails
			if run_async:
				var task_id := WorkerThreadPool.add_task(
					Callable(self, "_run_thumbnail_write_worker").bind(image, target, task_key, gen, logical, file_name, refresh_slot, true)
				)
				_thumb_tasks[task_key] = {"id": task_id, "gen": gen}
			else:
				_run_thumbnail_write_worker(image, target, task_key, gen, logical, file_name, refresh_slot, false)
		3:
			_bump_thumbnail_generation(task_key)
			_wait_thumbnail_task(task_key)
			if FileAccess.file_exists(target):
				var delete_error := DirAccess.remove_absolute(target)
				if delete_error != OK:
					status("save thumbnail delete failed: %s" % error_string(delete_error))
					return
			if raw_name != file_name:
				var raw_target: String = directory.path_join(raw_name)
				if FileAccess.file_exists(raw_target):
					var raw_delete_error := DirAccess.remove_absolute(raw_target)
					if raw_delete_error != OK:
						status("save thumbnail delete failed: %s" % error_string(raw_delete_error))
						return
			_invalidate_thumbnail_file(logical, file_name)
			status("save thumbnail deleted: %s" % file_name)


func _run_thumbnail_write_worker(
		image: Image,
		target: String,
		task_key: String,
		gen: int,
		logical: String,
		file_name: String,
		refresh_slot: int,
		deferred_finish: bool
	) -> void:
	if not _is_thumbnail_generation_current(task_key, gen):
		return
	if image.get_width() != 1024 or image.get_height() != 576:
		image.resize(1024, 576, Image.INTERPOLATE_BILINEAR)
	if not _is_thumbnail_generation_current(task_key, gen):
		return
	var jpg_bytes := image.save_jpg_to_buffer(0.90)
	var ok := false
	if not jpg_bytes.is_empty() and _is_thumbnail_generation_current(task_key, gen):
		ok = _SaveTransferArchive.write_bytes_atomic(target, jpg_bytes)
	if not _is_thumbnail_generation_current(task_key, gen):
		return
	if deferred_finish:
		call_deferred("_on_thumbnail_write_completed", task_key, gen, logical, file_name, ok, refresh_slot)
	else:
		_on_thumbnail_write_completed(task_key, gen, logical, file_name, ok, refresh_slot)


func _on_thumbnail_write_completed(
		task_key: String,
		gen: int,
		logical: String,
		file_name: String,
		ok: bool,
		refresh_slot: int
	) -> void:
	if _thumb_tasks.has(task_key):
		var entry: Variant = _thumb_tasks[task_key]
		if entry is Dictionary and int(entry.get("gen", -1)) == gen:
			_wait_thumbnail_task(task_key)
	if not _is_thumbnail_generation_current(task_key, gen):
		return
	if not ok:
		status("save thumbnail failed: %s" % file_name)
		return
	_invalidate_thumbnail_file(logical, file_name)
	if refresh_slot > 0 and session != null and _save_load_ui_active():
		session.RefreshSaveUiForSlot(refresh_slot)
	status("save thumbnail written: %s" % file_name)


func _thumbnail_source_image() -> Image:
	if _system_ui_visible() and _clean_scene_image != null:
		return _clean_scene_image.duplicate()
	if _is_headless() or not is_inside_tree():
		return null
	var hide_sys_ui := _system_ui_visible() and stage != null
	var hide_overlays := overlays != null and overlays.visible
	var hide_cursor := gamepad_cursor != null and gamepad_cursor.visible
	if not hide_sys_ui and not hide_overlays and not hide_cursor:
		return _grab_viewport_image()
	if hide_sys_ui:
		stage.set_system_ui_capture_hidden(true)
	if hide_overlays:
		overlays.visible = false
	if hide_cursor:
		gamepad_cursor.visible = false
	_in_offscreen_capture = true
	RenderingServer.force_draw(false, 0.0)
	_in_offscreen_capture = false
	var img := _grab_viewport_image()
	if hide_sys_ui:
		stage.set_system_ui_capture_hidden(false)
	if hide_overlays:
		overlays.visible = true
	if hide_cursor:
		gamepad_cursor.visible = true
	return img


## Standard choice window center.y=288 (touch line height 36); Sys3/Sys4 override it.
func _choice_position() -> Vector2:
	var x := -1
	var y := -1
	var sys3: int = vm.GetSys(_WolfConst.SYS_CHOICE_ANCHOR_X)
	var sys4: int = vm.GetSys(_WolfConst.SYS_CHOICE_ANCHOR_Y)
	# -1 is the default sentinel; other negative values deliberately park the window off-screen.
	x = sys3 if sys3 != -1 else x
	y = sys4 if sys4 != -1 else y
	return Vector2(x, y)



## CE43 paints the three rows as pictures 3/4/5 while parking the native choice box off-screen.
func _attach_title_menu() -> void:
	var slots := [3, 4] if is_ios_platform() else [3, 4, 5]
	if is_ios_platform() and stage != null:
		stage.draw_picture(5, 2, "", "", [], 0, -1)
	var rects: Array = []
	for slot in slots:
		var rect := stage.picture_rect(slot)
		if rect.size.x > 0.0 and rect.size.y > 0.0:
			rects.append(rect)
	choice.set_override_rects(rects)
	if is_ios_platform():
		choice.selected = clampi(choice.selected, 0, 1)
	_title_menu_cursor = -1
	session.SetTitleMenuVisible(true)
	_sync_title_menu()


## Sys20 mirrors the highlighted row; CE43 reads it once per run, so cursor moves restart it.
func _sync_title_menu() -> void:
	if phase != "title" or not choice.is_open:
		return
	var slots := [3, 4] if is_ios_platform() else [3, 4, 5]
	if is_ios_platform() and stage != null:
		stage.draw_picture(5, 2, "", "", [], 0, -1)
	var rects: Array = []
	for slot in slots:
		var rect := stage.picture_rect(slot)
		if rect.size.x > 0.0 and rect.size.y > 0.0:
			rects.append(rect)
	if rects.size() == slots.size() and rects != choice.override_rects:
		choice.set_override_rects(rects)
	if is_ios_platform() and choice.selected > 1:
		choice.selected = clampi(choice.selected, 0, 1)
	if choice.selected == _title_menu_cursor:
		return
	_title_menu_cursor = choice.selected
	vm.SetSys(_WolfConst.SYS_TITLE_CURSOR, _title_menu_cursor)
	session.RestartTitleMenu()



func _trim_managed_memory(aggressive: bool) -> void:
	if _vm_trim_probe_override != null and _vm_trim_probe_override.has_method("TrimManagedMemory"):
		_vm_trim_probe_override.call("TrimManagedMemory", aggressive)
		return
	if vm != null and vm.has_method("TrimManagedMemory"):
		vm.call("TrimManagedMemory", aggressive)
		return
	if session != null and session.has_method("TrimManagedMemory"):
		session.call("TrimManagedMemory", aggressive)


## Drop held latches and buffered input on focus loss/pause, and route Android back key.
func _notification(what: int) -> void:
	if what == NOTIFICATION_PREDELETE:
		if assets != null:
			assets.set_mod_vfs(null)
			assets.drain_prefetch_tasks()
		if mod_vfs != null and mod_vfs.has_method("Close"):
			mod_vfs.call("Close")
		mod_vfs = null
		return
	if what == NOTIFICATION_WM_CLOSE_REQUEST:
		_set_gamepad_screen_keep_on(false)
		_save_display_settings()
		if flight_recorder != null:
			flight_recorder.record_clean_exit(assets)
		return
	if what == NOTIFICATION_WM_GO_BACK_REQUEST:
		if router != null and router.should_dedup_system_go_back():
			return
		handle_back_request()
		return
	if what == NOTIFICATION_APPLICATION_PAUSED:
		_set_gamepad_screen_keep_on(false)
		set_ui_hidden_for_cg(false)
		_app_paused = true
		_window_focused = false
		_idle_throttle_sec = 0.0
		_idle_throttle_active = false
		_prefs.reset_android_applied_frame_rate()
		if _can_save_bg_resume():
			session.SaveBgResume()
		_save_display_settings()
		_clear_held_input()
		var aggressive_bg := is_ios_platform()
		if overlays != null:
			overlays.on_app_paused()
		if audio != null:
			audio.pause_for_background(aggressive_bg)
			audio.trim_for_memory_pressure()
		if stage != null:
			stage.clear_sysgraphic_cache()
			stage.trim_hidden_textures_for_background()
		if assets != null:
			assets.on_app_paused()
		_trim_managed_memory(aggressive_bg)
		_record_flight("APP_PAUSED", "phase=%s bg_ios=%s" % [phase, str(aggressive_bg)])
		# Stop GPU submissions and tree ticks on mobile background to avoid iOS GPU/watchdog termination.
		if OS.has_feature("ios") or OS.has_feature("android"):
			if not _is_headless():
				RenderingServer.render_loop_enabled = false
			if is_inside_tree():
				get_tree().paused = true
		elif not _is_headless():
			_release_frame_pacing()
			_prefs.set_background_vsync_safe()
			OS.low_processor_usage_mode = false
			Engine.max_fps = 10
		return
	if what == NOTIFICATION_OS_MEMORY_WARNING:
		_low_memory_events += 1
		if audio != null:
			audio.trim_for_memory_pressure()
		if stage != null:
			stage.clear_sysgraphic_cache()
			stage.trim_hidden_textures_for_background()
		if assets != null:
			assets.on_low_memory()
		_trim_managed_memory(true)
		var low_mem_cnt: int = assets.low_memory_count if assets != null else _low_memory_events
		var android_mem := _prefs.query_android_memory_info()
		_record_flight("OS_MEMORY_WARNING", "phase=%s count=%d%s" % [
			phase,
			low_mem_cnt,
			_format_android_memory_fragment(android_mem),
		])
		return
	if what == NOTIFICATION_APPLICATION_RESUMED:
		_restore_render_and_tree()
		_app_paused = false
		_window_focused = true
		_idle_throttle_sec = 0.0
		_idle_throttle_active = false
		_audio_reconcile_timer = 0.0
		_clear_held_input()
		_arm_modal_release_guard()
		if audio != null:
			audio.resume_from_background()
			audio.reconcile_audio_output()
		_record_flight("APP_RESUMED", "phase=%s" % phase)
		_apply_safe_area()
		if overlays != null:
			overlays.poll_ios_file_picker()
		_apply_performance_tier(true)
		if _pending_bootstrap_reload:
			_pending_bootstrap_reload = false
			get_tree().call_deferred("reload_current_scene")
			return
		poll_pending_import_batches()
		return
	if what == NOTIFICATION_WM_SIZE_CHANGED:
		if not _is_headless() and DisplayServer.window_get_mode() == DisplayServer.WINDOW_MODE_MINIMIZED:
			_window_focused = false
			_idle_throttle_sec = 0.0
			_idle_throttle_active = false
			_release_frame_pacing()
			_prefs.set_background_vsync_safe()
			OS.low_processor_usage_mode = false
			_last_window_mode = DisplayServer.WINDOW_MODE_MINIMIZED
			# Keep minimized desktop throttle at 10 fps so 60Hz catch-up (6 steps <= MAX_STEPS_PER_FRAME=8) stays aligned with audio.
			Engine.max_fps = 10
		elif not _is_headless() and _window_focused and not _app_paused:
			# Resizing the window keeps the pacing policy unless the window moved to
			# another display or changed its fullscreen/borderless mode.
			var screen_id := DisplayServer.window_get_current_screen()
			var window_mode := DisplayServer.window_get_mode()
			if screen_id != _last_window_screen_id or window_mode != _last_window_mode:
				_apply_performance_tier()
		return
	if what == NOTIFICATION_APPLICATION_FOCUS_IN or what == NOTIFICATION_WM_WINDOW_FOCUS_IN:
		_restore_render_and_tree()
		_app_paused = false
		_window_focused = true
		_idle_throttle_sec = 0.0
		_idle_throttle_active = false
		_audio_reconcile_timer = 0.0
		if audio != null:
			audio.resume_from_background()
			audio.reconcile_audio_output()
		if router != null:
			router.reconcile_pointer_buttons(true)
		_arm_modal_release_guard()
		_apply_performance_tier(true)
		if _pending_bootstrap_reload:
			_pending_bootstrap_reload = false
			get_tree().call_deferred("reload_current_scene")
			return
		poll_pending_import_batches()
		return
	if what != NOTIFICATION_APPLICATION_FOCUS_OUT and what != NOTIFICATION_WM_WINDOW_FOCUS_OUT:
		return
	_window_focused = false
	_idle_throttle_sec = 0.0
	_idle_throttle_active = false
	_clear_held_input()
	if not _is_headless() and is_desktop_platform():
		_release_frame_pacing()
		_prefs.set_background_vsync_safe()
		OS.low_processor_usage_mode = false
		Engine.max_fps = 10


func _restore_render_and_tree() -> void:
	if not _is_headless() and not RenderingServer.render_loop_enabled:
		RenderingServer.render_loop_enabled = true
	if is_inside_tree() and get_tree().paused:
		get_tree().paused = false


func _clear_held_input() -> void:
	_modal_release_guard = false
	_action_input_pending = false
	_clear_empirical_tap()
	if vm != null:
		vm.ResetPointer()
	if router != null:
		router.clear_pointer_latches()
		router.clear_suppression()
		router.clear_frame_latches()
		router.reset_double_tap_state()
	_sync_packed_key_state()
	Input.flush_buffered_events()


## Opcode 174 returns directly to the title screen without confirmation.
func _on_return_to_title() -> void:
	_mark_empirical_tap_dirty()
	if phase == "title" or phase == "setup" or phase == "bootstrap" or phase == "failed":
		return
	restart_title()


func _on_end_game() -> void:
	_mark_empirical_tap_dirty()
	if is_ios_platform():
		status("endgame suppressed on iOS")
		return
	status("endgame")
	_save_display_settings()
	if flight_recorder != null:
		flight_recorder.record_clean_exit(assets)
	get_tree().quit()


## Opcode 151 changes the screen tint (0x00BBGGRR COLORREF).
func _on_color_change(color: int, frames: int) -> void:
	_wake_from_idle_throttle()
	_mark_empirical_tap_dirty()
	_flush_pending_pictures()
	stage.set_screen_tint(color, frames)
	_sync_screen_tint()


## Opcode 151 is a stage-wide multiply overlay; the map must not apply it a second time.
func _sync_screen_tint() -> void:
	if map_view != null:
		map_view.modulate = Color.WHITE



func _on_session_status(line: String) -> void:
	status(line)


func _on_map_cell_clicked(_cell: Vector2i) -> void:
	# Bedroom uses picture buttons rather than tile clicks to avoid moving the hidden leader.
	pass


func _on_session_hud(x: int, y: int, text: String) -> void:
	if map_view != null and map_view.visible:
		map_view.set_leader_cell(Vector2i(x, y))
	status(text, _env_value("LWSMF_VERBOSE_HUD", "LWsmf_VERBOSE_HUD") != "1")


func _on_session_map(map_id: int, leader_x: int, leader_y: int) -> void:
	_wake_from_idle_throttle()
	if overlays != null:
		overlays.hide_bg_resume_banner()
	_clear_transition_overlays()
	_clear_load_curtain()
	_active_speaker = ""
	_active_msg_pos_mode = _WolfConst.MSG_POS_BOTTOM
	if message != null:
		message.set_position_mode(_WolfConst.MSG_POS_BOTTOM)
	if nameplate != null:
		nameplate.hide_speaker()
	if (phase == "title" or phase == "faulted") and overlays != null:
		overlays.close_non_fault_modals()
		overlays.clear_backlog()
	map_view.visible = true
	var path := AppPaths.package_root().path_join("game_data/map_tiles.json").simplify_path()
	if not map_view.load_from_file(path, map_id):
		status("map layer missing for map %d" % map_id)
	map_view.set_leader_cell(Vector2i(leader_x, leader_y))
	if assets != null:
		assets.trim_buffer_pools()
	if vm != null:
		var vm_pak: Variant = vm.get("MediaPak")
		if vm_pak != null and vm_pak.has_method("TrimBufferPool"):
			vm_pak.call("TrimBufferPool")
	_record_flight("MAP_CHANGE", "map=%d pos=%d,%d" % [map_id, leader_x, leader_y])
	_prefetch_map_scene_textures(map_id)
	status("map %d (%d,%d)" % [map_id, leader_x, leader_y])


func _reset_presentation_transient_state() -> void:
	set_ui_hidden_for_cg(false)
	set_user_auto_read_enabled(false)
	_cg_restore_wait_key = KEY_NONE
	_cg_restore_wait_joy_button = -1
	_active_speaker = ""
	_active_msg_pos_mode = _WolfConst.MSG_POS_BOTTOM
	if message != null:
		message.paused = false
		message.close()
		message.set_position_mode(_WolfConst.MSG_POS_BOTTOM)
	if choice != null:
		choice.close()
	if nameplate != null:
		nameplate.hide_speaker()
	if overlays != null:
		overlays.close_non_fault_modals()
		overlays.clear_backlog()
	_clear_transition_overlays()
	_clear_load_curtain()
	_save_slot_prefetch_queue.clear()
	_idle_prefetch_queue.clear()
	_clean_scene_image = null
	_reset_battle_skill1_prev_visible()
	if stage != null:
		stage.reset_screen_tint()
	if router != null:
		router.clear_suppression()
		router.clear_confirm_hold()
	_sync_screen_tint()
	_sync_save_arrow_hover(false)
	_sync_packed_key_state()


## A successful load invalidates every transient overlay and screen state from the pre-load frame.
func _on_load_completed() -> void:
	_wake_from_idle_throttle()
	if overlays != null:
		overlays.hide_bg_resume_banner()
	_reset_presentation_transient_state()
	_maybe_arm_load_curtain()
	_arm_modal_release_guard()
	if session != null and int(session.MapId) >= 0:
		_prefetch_map_scene_textures(int(session.MapId))
	if session != null and bool(session.LoadedFromBackup):
		status("[SaveBackup] recovered from .bak fallback")
		_show_toast("主存档已损坏，已自动从上一代备份恢复")
	if session != null:
		var load_warn: Variant = session.get("LastLoadWarning")
		if load_warn != null and not str(load_warn).is_empty():
			status("[SaveDegraded] " + str(load_warn))
			_show_toast(str(load_warn), 4500)


func _on_clear_pictures() -> void:
	if vm != null:
		if _use_packed_pictures:
			vm.TakePicturesPacked()
		else:
			vm.TakePicturesJson()
		if vm.has_method("InvalidatePictureStateCache"):
			vm.InvalidatePictureStateCache()
	_clean_scene_image = null
	if stage != null:
		stage.clear_pictures()


func _on_restore_pictures(entries: Array) -> void:
	_pending_post_import_refresh = false
	if vm != null and vm.has_method("InvalidatePictureStateCache"):
		vm.InvalidatePictureStateCache()
	if overlays != null:
		overlays.close_non_fault_modals()
		overlays.clear_backlog()
	if stage != null:
		stage.restore_pictures(entries)


func _on_snapshot_pictures() -> Array:
	_flush_pending_pictures()
	return stage.picture_snapshots()


func _on_snapshot_audio() -> Array:
	return audio.snapshot()


func _on_restore_audio(entries: Array) -> void:
	if audio != null:
		audio.restore(entries)


func _on_has_message() -> bool:
	return message.is_open()


func _on_message_text() -> String:
	return message.full_text


func _mark_input_handled() -> void:
	if not is_inside_tree():
		return
	var vp := get_viewport()
	if vp != null:
		vp.set_input_as_handled()


func _input(event: InputEvent) -> void:
	if not _is_headless() and OS.low_processor_usage_mode:
		OS.low_processor_usage_mode = false
	if event is InputEventKey or event is InputEventMouseButton or event is InputEventMouseMotion \
			or event is InputEventScreenTouch or event is InputEventScreenDrag \
			or event is InputEventJoypadButton or event is InputEventJoypadMotion:
		_wake_from_idle_throttle()
	if _is_boot_splash_blocking() and _is_blocked_splash_input(event):
		_mark_input_handled()
		return
	if event is InputEventKey and not (event as InputEventKey).pressed \
			and (event as InputEventKey).keycode == _cg_restore_wait_key:
		_cg_restore_wait_key = KEY_NONE
		_sync_packed_key_state()
	if event is InputEventJoypadButton:
		var raw_jb := event as InputEventJoypadButton
		if raw_jb.pressed:
			if router != null and raw_jb.button_index == router.joy_cancel_button():
				router.record_joy_cancel_timestamp()
			_joy_touch_restore_grace_sec = -1.0
			_set_gamepad_screen_keep_on(true)
		elif raw_jb.button_index == _cg_restore_wait_joy_button:
			_cg_restore_wait_joy_button = -1
			_sync_packed_key_state()
	if event is InputEventScreenTouch and (event as InputEventScreenTouch).pressed:
		_joy_touch_restore_grace_sec = -1.0
		_touch_mode_before_joypad = false
	if _ui_hidden_for_cg:
		if event is InputEventScreenDrag or event is InputEventJoypadMotion or event is InputEventMouseMotion:
			_mark_input_handled()
			return
		if event is InputEventScreenTouch:
			var st := event as InputEventScreenTouch
			if st.pressed:
				set_ui_hidden_for_cg(false)
				_arm_modal_release_guard()
			_mark_input_handled()
			return
		if event is InputEventMouseButton:
			var mb := event as InputEventMouseButton
			if mb.device != InputEvent.DEVICE_ID_EMULATION and mb.pressed \
					and mb.button_index not in [MOUSE_BUTTON_WHEEL_UP, MOUSE_BUTTON_WHEEL_DOWN, MOUSE_BUTTON_WHEEL_LEFT, MOUSE_BUTTON_WHEEL_RIGHT]:
				set_ui_hidden_for_cg(false)
				_arm_modal_release_guard()
			_mark_input_handled()
			return
		if event is InputEventKey:
			var key := event as InputEventKey
			if key.pressed and not key.echo \
					and key.keycode not in [KEY_NONE, KEY_SHIFT, KEY_CTRL, KEY_ALT, KEY_META, KEY_CAPSLOCK]:
				_cg_restore_wait_key = key.keycode
				set_ui_hidden_for_cg(false)
				_arm_modal_release_guard()
			_mark_input_handled()
			return
		if event is InputEventJoypadButton:
			var jb := event as InputEventJoypadButton
			if jb.pressed:
				_cg_restore_wait_joy_button = jb.button_index
				set_ui_hidden_for_cg(false)
				_arm_modal_release_guard()
			_mark_input_handled()
			return
	if not faulted and not _modal_window_open() and not _modal_release_guard:
		if event is InputEventMouseButton:
			var sp_mb := event as InputEventMouseButton
			if sp_mb.device != InputEvent.DEVICE_ID_EMULATION and sp_mb.pressed:
				if sp_mb.button_index == MOUSE_BUTTON_LEFT and _try_open_audio_from_speaker_point(sp_mb.position):
					_mark_input_handled()
					return
				if sp_mb.button_index == MOUSE_BUTTON_MIDDLE and toggle_ui_hidden_for_cg():
					_mark_input_handled()
					return
		elif event is InputEventScreenTouch:
			var sp_st := event as InputEventScreenTouch
			if sp_st.pressed and (router == null or not router.has_active_touches()):
				if _try_open_audio_from_speaker_point(sp_st.position):
					_mark_input_handled()
					return


func _unhandled_input(event: InputEvent) -> void:
	if _is_boot_splash_blocking():
		if _is_blocked_splash_input(event):
			_mark_input_handled()
		return
	if not (event is InputEventKey):
		return
	var key := event as InputEventKey
	if not key.pressed or key.echo or key.keycode == KEY_NONE:
		return
	if key.keycode == KEY_F12 and key.shift_pressed:
		export_diagnostics(true)
		_mark_input_handled()
		return
	if faulted:
		if (key.keycode == KEY_ESCAPE or key.keycode == int(_hotkeys.get("return_to_title", KEY_F12))) and overlays != null and not overlays.fault_modal_visible():
			overlays.show_fault_modal(_failure_reason(), _has_any_recovery_save())
			_mark_input_handled()
		return
	if phase == "boot" or phase == "setup" or phase == "bootstrap":
		return
	if key.keycode == int(_hotkeys.get("fullscreen", KEY_F11)):
		toggle_fullscreen()
		_mark_input_handled()
		return
	if key.keycode == int(_hotkeys.get("window_size", KEY_F4)):
		if key.shift_pressed:
			cycle_scaling_mode()
		else:
			cycle_window_size()
		_mark_input_handled()
		return
	if key.keycode == int(_hotkeys.get("frame_rate", KEY_F5)):
		if key.shift_pressed:
			toggle_titlebar_fps()
		else:
			cycle_performance_tier()
		_mark_input_handled()
		return
	if key.keycode == int(_hotkeys.get("stats", KEY_F2)):
		if overlays != null:
			overlays.toggle_stats(vm)
		_mark_input_handled()
		return
	if key.keycode == int(_hotkeys.get("debug", KEY_F3)):
		if overlays != null:
			overlays.toggle_debug()
		_mark_input_handled()
		return
	if key.keycode == int(_hotkeys.get("diag_snapshot", KEY_F10)):
		dump_diagnostic_snapshot(true)
		_show_toast("已导出诊断快照 user://diagnostic_snapshot.txt")
		_mark_input_handled()
		return
	if key.keycode == KEY_ESCAPE and _modal_window_open():
		if overlays != null and overlays.close_topmost_modal():
			_arm_modal_release_guard()
		_mark_input_handled()
		return
	if key.keycode == KEY_V and key.shift_pressed:
		if audio_settings_open():
			close_audio_settings()
		elif not _modal_window_open():
			open_audio_settings()
		_mark_input_handled()
		return
	if key.keycode == KEY_M and key.ctrl_pressed and not key.shift_pressed:
		toggle_user_mute()
		_mark_input_handled()
		return
	if key.keycode == KEY_M and key.shift_pressed:
		if overlays != null and overlays.drawer_open():
			overlays.close_drawer()
			_arm_modal_release_guard()
		elif not _modal_window_open() and can_open_quick_ui() and overlays != null:
			set_ui_hidden_for_cg(false)
			overlays.open_drawer()
		_mark_input_handled()
		return
	if key.keycode == KEY_H and key.shift_pressed:
		if not _modal_window_open():
			toggle_ui_hidden_for_cg()
		_mark_input_handled()
		return
	if key.keycode == KEY_A and key.shift_pressed:
		if not _modal_window_open():
			toggle_user_auto_read(true)
		_mark_input_handled()
		return
	if key.keycode == KEY_S and key.shift_pressed:
		cycle_auto_read_speed(true)
		_mark_input_handled()
		return
	if key.keycode == int(_hotkeys.get("backlog", KEY_F9)):
		if _modal_window_open() and not backlog_open():
			_mark_input_handled()
			return
		if backlog_open():
			if overlays != null and (overlays.title_confirm_open() or overlays.quit_confirm_open() or overlays.save_transfer_open() or overlays.save_confirm_open() or overlays.drawer_open()):
				_mark_input_handled()
				return
			close_backlog()
		else:
			open_backlog()
		_mark_input_handled()
		return
	if _modal_window_open():
		_mark_input_handled()
		return
	if key.keycode == int(_hotkeys.get("return_to_title", KEY_F12)):
		request_return_to_title()
		_mark_input_handled()
		return
	if key.keycode == int(_hotkeys.get("save_transfer", KEY_F8)):
		if key.shift_pressed:
			open_mod_manager()
		else:
			open_save_transfer()
		_mark_input_handled()
		return
	if key.keycode == int(_hotkeys.get("quick_save", KEY_F6)):
		if can_open_quick_ui():
			_trigger_quick_save()
		_mark_input_handled()
	elif key.keycode == int(_hotkeys.get("quick_load", KEY_F7)):
		if can_open_quick_ui():
			_trigger_quick_load()
		_mark_input_handled()



func _show_toast(text: String, duration_ms: int = 1500) -> void:
	_wake_from_idle_throttle()
	if overlays != null:
		overlays.show_toast(text, duration_ms)


func backlog_size() -> int:
	return overlays.backlog_size() if overlays != null else 0


func backlog_open() -> bool:
	return overlays != null and overlays.backlog_open()


func stats_open() -> bool:
	return overlays != null and overlays.stats_open()


func debug_open() -> bool:
	return overlays != null and overlays.debug_open()


func _modal_window_open() -> bool:
	return overlays != null and overlays.is_modal_open()


func open_backlog() -> void:
	if overlays == null or title_confirm_open():
		return
	set_ui_hidden_for_cg(false)
	overlays.open_backlog()
	status("backlog open (%d messages)" % overlays.backlog_size())


func close_backlog() -> void:
	if not backlog_open():
		return
	overlays.close_backlog()
	status("backlog closed")


func is_fullscreen() -> bool:
	return _prefs.fullscreen


func scaling_mode_name() -> String:
	return _prefs.scaling_mode_name()


func set_scaling_mode(mode_idx: int, show_feedback: bool = true) -> String:
	_prefs.scale_mode_idx = clampi(mode_idx, 0, SCALE_MODES.size() - 1)
	_prefs.apply_scaling_mode(self)
	_save_display_settings()
	var mode_name := _prefs.scaling_mode_name()
	if show_feedback:
		_show_toast("缩放模式: %s" % mode_name)
	status("scale_mode=%s" % mode_name)
	_refresh_open_settings_modal()
	return mode_name


func cycle_scaling_mode() -> String:
	return set_scaling_mode((_prefs.scale_mode_idx + 1) % SCALE_MODES.size(), true)


static func _is_headless() -> bool:
	return _DisplayAndHotkeyPrefs.is_headless()


static func is_desktop_platform() -> bool:
	return _DisplayAndHotkeyPrefs.is_desktop_platform()


static func clamp_window_size(desired: Vector2i, usable: Rect2i) -> Vector2i:
	return _DisplayAndHotkeyPrefs.clamp_window_size(desired, usable)


static func window_growth_target(current: Vector2i, usable: Rect2i) -> Vector2i:
	return _DisplayAndHotkeyPrefs.window_growth_target(current, usable)


static func fit_window_size(desired: Vector2i, usable: Rect2i) -> Vector2i:
	return _DisplayAndHotkeyPrefs.fit_window_size(desired, usable)


func _apply_scaling_mode() -> void:
	_prefs.apply_scaling_mode(self)


static func integer_scale_fits(window_size: Vector2i, base_size: Vector2i) -> bool:
	return _DisplayAndHotkeyPrefs.integer_scale_fits(window_size, base_size)


func _on_window_size_changed() -> void:
	_prefs.apply_scaling_mode(self)
	_apply_safe_area()


func _save_display_settings() -> void:
	if not _display_settings_loaded:
		return
	_prefs.save_display_settings(assets)


func _apply_windows_window_icons() -> void:
	if _is_headless() or not OS.has_feature("windows") or OS.get_name() != "Windows":
		return
	if not FileAccess.file_exists(WINDOW_DOCKBAR_ICON) or not FileAccess.file_exists(WINDOW_CORNER_ICON):
		return
	var hwnd := DisplayServer.window_get_native_handle(DisplayServer.WINDOW_HANDLE)
	if hwnd == 0:
		return
	if _window_icons == null:
		_window_icons = _WindowIconsScript.new()
	var ok: bool = bool(_window_icons.call(
		"Apply",
		hwnd,
		FileAccess.get_file_as_bytes(WINDOW_DOCKBAR_ICON),
		FileAccess.get_file_as_bytes(WINDOW_CORNER_ICON)
	))
	if not ok:
		push_warning("Windows taskbar/window icon application failed")


func _refresh_windows_window_icons(delay: float) -> void:
	if _is_headless() or not OS.has_feature("windows") or OS.get_name() != "Windows" or _window_icons == null or not is_inside_tree():
		return
	await get_tree().create_timer(delay).timeout
	if not is_inside_tree():
		return
	var hwnd := DisplayServer.window_get_native_handle(DisplayServer.WINDOW_HANDLE)
	if hwnd == 0 or not bool(_window_icons.call("Refresh", hwnd)):
		return


func _init_windows_frame_pacing() -> void:
	if _is_headless() or not _DisplayAndHotkeyPrefs.is_windows_platform():
		return
	if _frame_pacing == null:
		_frame_pacing = _WindowsFramePacingScript.new()
		_frame_pacing_wait_callable = Callable(_frame_pacing, "WaitForNextFrame")
		_frame_pacing_wait_ready = _frame_pacing_wait_callable.is_valid()
	if not _frame_pre_draw_connected and not RenderingServer.frame_pre_draw.is_connected(_on_frame_pre_draw):
		RenderingServer.frame_pre_draw.connect(_on_frame_pre_draw)
		_frame_pre_draw_connected = true


func _release_frame_pacing() -> void:
	if _frame_pacing != null and _frame_pacing.has_method("Release"):
		_frame_pacing.call("Release")


func _sync_frame_pacing_and_interp() -> void:
	if stage != null and stage.has_method("set_visual_interpolation_enabled"):
		stage.set_visual_interpolation_enabled(target_fps() > 60)
	if _is_headless() or _frame_pacing == null:
		return
	if not _window_focused or _app_paused or _idle_throttle_active:
		_release_frame_pacing()
		return
	if _prefs.should_use_windows_timer_period():
		_frame_pacing.call("Acquire")
		_frame_pacing.call("ResetSchedule")
	else:
		_release_frame_pacing()


func _on_frame_pre_draw() -> void:
	if _in_offscreen_capture or _is_headless() or _app_paused or not _window_focused:
		return
	if _idle_throttle_active:
		return
	if _frame_pacing == null or not _prefs.should_use_windows_frame_pacer():
		return
	if _frame_pacing_wait_ready:
		_frame_pacing_wait_callable.call(_frame_pacing_target_fps)
	else:
		_frame_pacing.call("WaitForNextFrame", _frame_pacing_target_fps)


func _load_display_settings() -> void:
	_prefs.load_display_settings(self, assets, audio)
	_display_settings_loaded = true
	_apply_performance_tier()
	_apply_gamepad_prefs()
	if choice != null:
		choice.set_touch_double_tap_enabled(_prefs.touch_choice_double_tap)


## F4: minimum -> 2x -> 4x ... -> fullscreen -> minimum.
func cycle_window_size() -> String:
	if not is_desktop_platform():
		return ""
	if _is_headless():
		_prefs.fullscreen = not _prefs.fullscreen
		var headless_label := "fullscreen" if _prefs.fullscreen else "minimum"
		status("window=%s (headless)" % headless_label)
		return headless_label
	if _prefs.display_is_fullscreen():
		_prefs.apply_windowed_size(self, BASE_WINDOW_SIZE, overlays, assets)
		_apply_performance_tier()
		_show_toast("窗口: 最小 1024×576")
		status("window=1024x576")
		return "1024x576"
	var target := window_growth_target(DisplayServer.window_get_size(), DisplayServer.screen_get_usable_rect())
	if target == Vector2i.ZERO:
		_prefs.enter_fullscreen(assets)
		_apply_performance_tier()
		_show_toast("窗口: 全屏")
		status("window=fullscreen")
		return "fullscreen"
	_prefs.apply_windowed_size(self, target, overlays, assets)
	_apply_performance_tier()
	_show_toast("窗口: %d×%d" % [target.x, target.y])
	status("window=%dx%d" % [target.x, target.y])
	return "%dx%d" % [target.x, target.y]


func toggle_fullscreen() -> void:
	if not is_desktop_platform():
		return
	if _is_headless():
		_prefs.fullscreen = not _prefs.fullscreen
		status("fullscreen=%s (headless)" % str(_prefs.fullscreen))
		return
	if _prefs.display_is_fullscreen():
		_prefs.apply_windowed_size(self, BASE_WINDOW_SIZE, overlays, assets)
		_apply_performance_tier()
		_show_toast("窗口: 最小 1024×576")
	else:
		_prefs.enter_fullscreen(assets)
		_apply_performance_tier()
		_show_toast("窗口: 全屏")
	status("fullscreen=%s" % str(_prefs.fullscreen))


func title_confirm_open() -> bool:
	return overlays != null and overlays.title_confirm_open()


func request_return_to_title() -> void:
	if overlays == null or faulted or phase == "title" or phase == "setup" or phase == "bootstrap" or phase == "failed" or title_confirm_open() or backlog_open():
		return
	set_ui_hidden_for_cg(false)
	overlays.open_title_confirm()
	status("return-to-title confirm opened")


func cancel_return_to_title() -> void:
	if not title_confirm_open():
		return
	overlays.cancel_title_confirm()
	status("return-to-title cancelled")


func _on_title_confirmed() -> void:
	_arm_modal_release_guard()
	_last_restart_ok = restart_title()


func confirm_return_to_title() -> bool:
	if not title_confirm_open():
		return false
	_last_restart_ok = false
	overlays.confirm_title_confirm()
	return _last_restart_ok


func _reset_session_for_rebuild(clear_title_menu: bool = true) -> void:
	vm.StopAll()
	vm.ResetDiagnostics()
	vm.ResetPointer()
	router.clear_pointer_latches()
	router.clear_frame_latches()
	_clear_empirical_tap()
	_reset_presentation_transient_state()
	if clear_title_menu:
		session.SetTitleMenuVisible(false)
	if session != null and session.has_method("SetReseedRngOnLoad"):
		session.SetReseedRngOnLoad(_is_live_rng_enabled())
	stage.clear_pictures()
	audio.reset()
	map_view.visible = false


## Rebuild and restart the title event without touching save slots.
func restart_title(clear_bg_resume: bool = true) -> bool:
	_wake_from_idle_throttle()
	if clear_bg_resume and session != null:
		session.ClearBgResume()
	if overlays != null:
		overlays.hide_bg_resume_banner()
	_reset_session_for_rebuild(true)
	if not session.Rebuild():
		phase = "failed"
		status("return-to-title failed: session rebuild")
		return false
	if not session.StartTitle():
		phase = "failed"
		status("return-to-title failed: title event missing")
		return false
	_seed_live_rng_if_windowed()
	frames = 0
	_accumulator = 0.0
	phase = "title"
	if not clear_bg_resume:
		_refresh_bg_resume_banner_on_title()
	status("returned to title (progress abandoned, save untouched)")
	return true


## WOLF_LIVE_RNG=0 forces deterministic RNG; non-zero forces live RNG; unset uses live RNG
## only in windowed play, keeping headless/CI deterministic.
func _is_live_rng_enabled() -> bool:
	var env_val := OS.get_environment("WOLF_LIVE_RNG").strip_edges()
	if env_val == "0":
		return false
	if not env_val.is_empty():
		return true
	return DisplayServer.get_name() != "headless"


func _seed_live_rng_if_windowed() -> void:
	var live := _is_live_rng_enabled()
	if session != null and session.has_method("SetReseedRngOnLoad"):
		session.SetReseedRngOnLoad(live)
	if not live:
		return
	var seed := int(Time.get_unix_time_from_system() * 1000.0) ^ Time.get_ticks_usec()
	vm.SetEventSeed(seed & 0xFFFFFFFF)


func _live_wall_second_or_neg1() -> int:
	if not _is_live_rng_enabled():
		return -1
	# The wall clock second only advances once per second, so the local clock is
	# resampled at 1 Hz instead of allocating a datetime dictionary every frame.
	var now_ms := Time.get_ticks_msec()
	if _live_wall_second_cache >= 0 and now_ms - _live_wall_second_checked_ms < 1000:
		return _live_wall_second_cache
	_live_wall_second_checked_ms = now_ms
	_live_wall_second_cache = int(Time.get_datetime_dict_from_system().get("second", 0))
	return _live_wall_second_cache


func _sync_live_clock_if_windowed() -> void:
	var sec := _live_wall_second_or_neg1()
	if sec >= 0:
		vm.SetSys(_WolfConst.SYS_WALL_SECOND, sec)


func _apply_master_audio_volumes(bgm: int, bgs: int, se: int, v357: int) -> void:
	if audio == null:
		return
	if bgm == 0 and bgs == 0 and se == 0 and v357 == 0:
		_retail_master_pct = 100
		audio.set_master_volumes(100, 100, 100)
	else:
		var fallback := v357 if v357 > 0 else 100
		var eff_bgm := bgm if bgm > 0 else fallback
		var eff_bgs := bgs if bgs > 0 else fallback
		var eff_se := se if se > 0 else fallback
		_retail_master_pct = eff_bgm
		audio.set_master_volumes(eff_bgm, eff_bgs, eff_se)
	if overlays != null and overlays.audio_settings_open():
		overlays.update_audio_settings_display(_retail_master_pct, audio.user_mix())


func _sync_master_audio_volumes() -> void:
	if audio == null or vm == null:
		return
	_apply_master_audio_volumes(vm.GetSys(100), vm.GetSys(101), vm.GetSys(102), vm.GetVar(357))


func modal_release_guard() -> bool:
	return _modal_release_guard


func _arm_modal_release_guard(reset_confirm_hold: bool = true) -> void:
	_modal_release_guard = true
	if router != null:
		router.clear_pointer_latches(not reset_confirm_hold)
		router.clear_frame_latches()
	_sync_packed_key_state()


## Keep the guard armed until buttons clear so modal-closing clicks cannot fall through.
func _release_modal_guard_if_free() -> void:
	if not _modal_release_guard:
		return
	var in_touch_mode := router != null and router.touch_mode
	if not in_touch_mode:
		if Input.is_mouse_button_pressed(MOUSE_BUTTON_LEFT):
			return
		if Input.is_mouse_button_pressed(MOUSE_BUTTON_RIGHT):
			return
		if Input.is_mouse_button_pressed(MOUSE_BUTTON_MIDDLE):
			return
	if router != null and (router.pointer_pressed or router.right_pressed or router.middle_pressed or router.is_confirm_hold_pointer_held()):
		return
	var state_changed := false
	if _cg_restore_wait_key != KEY_NONE:
		if Input.is_key_pressed(_cg_restore_wait_key):
			return
		_cg_restore_wait_key = KEY_NONE
		state_changed = true
	var connected_joypads := Input.get_connected_joypads()
	if _cg_restore_wait_joy_button >= 0:
		for dev_id in connected_joypads:
			if Input.is_joy_button_pressed(dev_id, _cg_restore_wait_joy_button):
				if state_changed:
					_sync_packed_key_state()
				return
		_cg_restore_wait_joy_button = -1
		state_changed = true
	if router != null and router.has_joypad_button_held():
		if state_changed:
			_sync_packed_key_state()
		return
	var ok_btn: int = router.joy_confirm_button() if router != null else JOY_BUTTON_A
	var cancel_btn: int = router.joy_cancel_button() if router != null else JOY_BUTTON_B
	var active_dev: int = router.active_joypad_id if router != null else -1
	for dev_id in connected_joypads:
		if active_dev >= 0 and dev_id != active_dev:
			continue
		if Input.is_joy_button_pressed(dev_id, ok_btn) or Input.is_joy_button_pressed(dev_id, cancel_btn):
			if state_changed:
				_sync_packed_key_state()
			return
	for key in [KEY_ESCAPE, KEY_X, KEY_BACKSPACE, KEY_Z, KEY_ENTER, KEY_KP_ENTER, KEY_SPACE]:
		if Input.is_key_pressed(key):
			if state_changed:
				_sync_packed_key_state()
			return
	_modal_release_guard = false
	if router != null:
		router.clear_frame_latches()
	_sync_packed_key_state()


func status(line: String, quiet: bool = false) -> void:
	var clean_line := _CrashFlightRecorder.redact_text(line)
	_status_seq += 1
	_status_lines.append(clean_line)
	while _status_lines.size() > 3:
		_status_lines.pop_front()
	_recent_logs.append(clean_line)
	while _recent_logs.size() > 30:
		_recent_logs.pop_front()
	if not quiet:
		print("[GameRoot] ", clean_line)


func dump_diagnostic_snapshot(write_file: bool = true) -> String:
	var inst_summary := session.DescribeInstances() if session != null else "none"
	var miss_count := assets.misses if assets != null else 0
	var miss_list := ", ".join(assets.miss_paths) if assets != null and not assets.miss_paths.is_empty() else "none"
	var asset_stats: Dictionary = assets.memory_stats() if assets != null else {}
	var asset_used := int(asset_stats.get("used_bytes", 0))
	var asset_budget := int(asset_stats.get("budget_bytes", 0))
	var asset_evictions := int(asset_stats.get("evictions", 0))
	var asset_bg_trims := int(asset_stats.get("background_trims", 0))
	var save_audit := "none"
	if session != null and session.has_method("GetLastSaveAuditSummary"):
		var raw_audit := str(session.call("GetLastSaveAuditSummary"))
		if not raw_audit.is_empty():
			save_audit = raw_audit
	var ptr_pos := str(router.hover_position) if router != null else "(0, 0)"
	var ptr_pressed := str(router.pointer_pressed) if router != null else "false"
	var right_pressed := str(router.right_pressed) if router != null else "false"
	var suppressed := str(router.action_entry_suppressed()) if router != null else "false"
	var click_latched := str(router.click_latched()) if router != null else "false"
	var leader_text := "%d,%d facing=%d" % [vm.LeaderX, vm.LeaderY, vm.LeaderFacing] if vm != null else "0,0 facing=0"
	var pic_dump := stage.dump_pictures(write_file) if stage != null else "stage=null"
	var recent := "\n".join(_recent_logs) if not _recent_logs.is_empty() else "none"
	var mod_mounted := int(mod_vfs.get("MountedModCount")) if mod_vfs != null else 0
	var mod_files := int(mod_vfs.get("FileCount")) if mod_vfs != null else 0
	var mod_profile := str(mod_vfs.get("ScriptProfileHash")) if mod_vfs != null else ""
	if mod_profile.is_empty():
		mod_profile = "default"
	var report := redact_diagnostic_text("\n".join([
		"[Font] %s" % UiSkin.font_status(),
		"[Mods] mounted=%d files=%d profile=%s safe_boot=%s" % [mod_mounted, mod_files, mod_profile, str(_safe_boot_triggered)],
		"[Assets] misses=%d paths=[%s]" % [miss_count, miss_list],
		"[AssetDB] used_bytes=%d budget_bytes=%d evictions=%d background_trims=%d low_memory_count=%d" % [
			asset_used, asset_budget, asset_evictions, asset_bg_trims, int(asset_stats.get("low_memory_count", _low_memory_events))
		],
		"[SaveAudit] %s" % save_audit,
		"[VM] phase=%s frames=%d dropped_steps=%d modal=%s leader=%s instances=%s" % [
			phase, frames, dropped_steps, str(_modal_window_open()), leader_text, inst_summary
		],
		"[Input] hover=%s left=%s right=%s suppressed=%s click_latch=%s" % [
			ptr_pos, ptr_pressed, right_pressed, suppressed, click_latched
		],
		"[PictureDump]\n%s" % pic_dump,
		"[RecentLogs]\n%s" % recent,
	]))
	if write_file:
		var f := FileAccess.open("user://diagnostic_snapshot.txt", FileAccess.WRITE)
		if f != null:
			f.store_string(report + "\n")
			f.close()
	return report


static func redact_diagnostic_text(raw: String) -> String:
	return _CrashFlightRecorder.redact_text(raw)


func _record_flight(tag: String, detail: String = "", flush: bool = true) -> void:
	if flight_recorder != null:
		flight_recorder.record(tag, detail, assets, flush)


func _on_large_texture_loaded(logical_path: String, decoded_bytes: int, dims: Vector2i) -> void:
	_record_flight("LARGE_TEXTURE", "%s %dx%d %.2fMiB" % [
		logical_path,
		dims.x,
		dims.y,
		float(decoded_bytes) / (1024.0 * 1024.0),
	], false)


func _prefetch_map_scene_textures(map_id: int) -> void:
	if assets == null:
		return
	for candidate in MAP_SCENE_PREFETCH_CANDIDATES:
		if assets.has_cached(candidate, "texture"):
			continue
		if assets.has_texture_candidate(candidate):
			assets.prefetch_texture_async(candidate)
	if assets.has_method("prefetch_audio_async"):
		for aud_candidate in MAP_AUDIO_PREFETCH_CANDIDATES:
			assets.prefetch_audio_async(aud_candidate)
	# Late-night bedroom (Map 1005, 22:00..05:59) opens the Night UI with 23 uncached
	# textures in two back-to-back frames; queue the common UI sheet for idle warmup
	# without increasing daytime/evening bedroom memory footprint.
	var hour := int(vm.GetVar(4)) if vm != null else -1
	var is_late_night := hour >= 22 or (hour >= 0 and hour < 6)
	if map_id == 1005 and is_late_night:
		for night_tex in NIGHT_UI_PREFETCH_CANDIDATES:
			if assets.has_cached(night_tex, "texture") or _idle_prefetch_queue.has(night_tex):
				continue
			if assets.has_texture_candidate(night_tex):
				_idle_prefetch_queue.append(night_tex)
		_pump_idle_asset_prefetches()


func _pump_idle_asset_prefetches() -> void:
	if assets == null or _app_paused or faulted:
		return
	if _transition_frames > 0 or _transition_freeze_active or _load_curtain_active or _load_curtain_fade_frames > 0:
		return
	if assets.has_method("has_ready_prefetches") and bool(assets.call("has_ready_prefetches")):
		if assets.has_method("commit_ready_prefetches_budgeted"):
			assets.call("commit_ready_prefetches_budgeted", 2, IDLE_PREFETCH_UPLOAD_BUDGET_USEC)
		elif assets.has_method("commit_ready_prefetches"):
			assets.call("commit_ready_prefetches", 2)
	if _idle_prefetch_queue.is_empty():
		return
	var dispatched := 0
	var has_cap_check := assets.has_method("can_accept_prefetch")
	while not _idle_prefetch_queue.is_empty() and dispatched < 4:
		var path := _idle_prefetch_queue[0]
		if assets.has_cached(path, "texture"):
			_idle_prefetch_queue.remove_at(0)
			continue
		if has_cap_check and not bool(assets.call("can_accept_prefetch")):
			break
		_idle_prefetch_queue.remove_at(0)
		assets.prefetch_texture_async(path)
		dispatched += 1


func _on_mod_asset_fallback(mod_name: String, logical_path: String, kind: String) -> void:
	status("[ModFallback] kind=%s mod=%s path=%s" % [kind, mod_name, logical_path])
	if not _mod_fallback_toast_shown:
		_mod_fallback_toast_shown = true
		_show_toast("部分 Mod 资源损坏，已自动回退原版")


func _check_faulted_mod_fonts() -> void:
	var faulted_fonts := UiSkin.faulted_mod_fonts()
	if faulted_fonts.is_empty():
		return
	for item in faulted_fonts:
		status("[ModFallback] kind=font mod=%s path=%s" % [str(item.get("mod", "Mod")), str(item.get("path", ""))])
	if not _mod_fallback_toast_shown:
		_mod_fallback_toast_shown = true
		_show_toast("部分 Mod 资源损坏，已自动回退原版")


func status_lines() -> Array[String]:
	return _status_lines.duplicate()



## Latch a core fault: close dialog, stop clock, lock save slots, and show diagnostics modal.
func report_fault(reason: String) -> void:
	if faulted:
		return
	var safe_reason := redact_diagnostic_text(reason)
	set_ui_hidden_for_cg(false)
	set_user_auto_read_enabled(false)
	faulted = true
	phase = "faulted"
	_dismiss_boot_splash(0.0)
	_clear_transition_overlays()
	_clear_load_curtain()
	if choice != null:
		choice.close()
	if message != null:
		message.close()
	if overlays != null:
		overlays.show_fault_modal(safe_reason, _has_any_recovery_save())
	_record_flight("FAULTED", safe_reason)
	status("FAULT: %s" % safe_reason)
	push_error("GameRoot faulted: %s" % safe_reason)


func _failure_reason() -> String:
	var reason: String = vm.FaultReason if vm != null else ""
	if not reason.is_empty():
		return reason
	var vm_err: String = str(vm.LastError) if vm != null else ""
	if not vm_err.is_empty():
		return vm_err
	if not _status_lines.is_empty():
		return _status_lines[-1]
	return "session failed"


func can_save() -> bool:
	return not faulted and phase != "failed" and phase != "setup" and phase != "bootstrap"


func fault_modal_visible() -> bool:
	return overlays != null and overlays.fault_modal_visible()


func fault_recover_available() -> bool:
	return overlays != null and overlays.fault_recover_available()


func diagnostics_path() -> String:
	return overlays.diagnostics_path() if overlays != null else ""


func build_diagnostics_report() -> String:
	var ver := str(ProjectSettings.get_setting("application/config/version", DEFAULT_APP_VERSION))
	var eng_ver := Engine.get_version_info()
	var godot_ver := "%d.%d.%d" % [int(eng_ver.get("major", 4)), int(eng_ver.get("minor", 0)), int(eng_ver.get("patch", 0))]
	var win_size := DisplayServer.window_get_size() if not _is_headless() else Vector2i(1024, 576)
	var safe_rect := DisplayServer.get_display_safe_area() if not _is_headless() else Rect2i()
	var render_driver := str(ProjectSettings.get_setting("rendering/renderer/rendering_method", "gl_compatibility"))
	var asset_stats: Dictionary = assets.memory_stats() if assets != null else {}
	var faulted_assets := assets.faulted_mod_assets() if assets != null else []
	var faulted_fonts := UiSkin.faulted_mod_fonts()
	var total_mod_faults := faulted_assets.size() + faulted_fonts.size()
	var save_audit := str(session.call("GetLastSaveAuditSummary")) if session != null and session.has_method("GetLastSaveAuditSummary") else "none"
	var from_backup := bool(session.LoadedFromBackup) if session != null else false
	var lines := PackedStringArray()
	lines.append("=== LWSMF Diagnostic Report ===")
	lines.append("version=%s godot=%s" % [ver, godot_ver])
	lines.append("time=%s" % Time.get_datetime_string_from_system())
	lines.append("os=%s model=%s res=%dx%d safe=%s" % [
		OS.get_name(),
		OS.get_model_name(),
		win_size.x,
		win_size.y,
		str(safe_rect),
	])
	var supported_hz := _prefs.supported_refresh_rates_hz()
	var supported_hz_parts := PackedStringArray()
	for hz in supported_hz:
		supported_hz_parts.append("%.2f" % hz)
	lines.append("renderer=%s perf_tier=%s target_fps=%d max_fps=%d max_supported_hz=%.2f screen_hz=%.2f supported_hz=[%s]" % [
		render_driver,
		_prefs.perf_label(),
		target_fps(),
		Engine.max_fps,
		_prefs.current_refresh_rate_hz(),
		_prefs.raw_screen_refresh_rate_hz(),
		",".join(supported_hz_parts),
	])
	lines.append("phase=%s frames=%d dropped_steps=%d faulted=%s reason=%s" % [
		phase,
		frames,
		dropped_steps,
		str(faulted),
		vm.FaultReason if vm != null else "",
	])
	lines.append("vm_running=%s wait_msg=%s wait_choice=%s map=%d leader=%d,%d facing=%d" % [
		str(vm.IsRunning() if vm != null else false),
		str(vm.IsWaitingForMessage() if vm != null else false),
		str(vm.IsWaitingForChoice() if vm != null else false),
		int(session.MapId) if session != null else -1,
		vm.LeaderX if vm != null else 0,
		vm.LeaderY if vm != null else 0,
		vm.LeaderFacing if vm != null else 0,
	])
	lines.append("instances=%s" % (session.DescribeInstances() if session != null else "none"))
	lines.append("save_audit=%s loaded_from_backup=%s" % [save_audit, str(from_backup)])
	lines.append("assetdb=platform:%s used:%d budget:%d cached:%d long_audio:%d evictions:%d bg_trims:%d prefetch_hits:%d low_memory_count:%d preload_suspended:%s" % [
		str(asset_stats.get("platform", "desktop")),
		int(asset_stats.get("used_bytes", 0)),
		int(asset_stats.get("budget_bytes", 0)),
		int(asset_stats.get("cached_entries", 0)),
		int(asset_stats.get("long_audio_entries", 0)),
		int(asset_stats.get("evictions", 0)),
		int(asset_stats.get("background_trims", 0)),
		int(asset_stats.get("prefetch_hits", 0)),
		int(asset_stats.get("low_memory_count", _low_memory_events)),
		str(bool(asset_stats.get("preload_suspended", false))),
	])
	var diag_android_mem := _prefs.query_android_memory_info()
	if not diag_android_mem.is_empty():
		lines.append("android_memory=avail:%d total:%d threshold:%d low_memory:%s" % [
			int(diag_android_mem.get("availMem", 0)),
			int(diag_android_mem.get("totalMem", 0)),
			int(diag_android_mem.get("threshold", 0)),
			str(bool(diag_android_mem.get("lowMemory", false))),
		])
	lines.append("font=%s" % UiSkin.font_status())
	var mod_count := int(mod_vfs.get("MountedModCount")) if mod_vfs != null else 0
	var mod_profile := str(mod_vfs.get("ScriptProfileHash")) if mod_vfs != null else ""
	lines.append("mods=mounted:%d profile:%s safe_boot:%s faulted_assets:%d" % [
		mod_count,
		mod_profile if not mod_profile.is_empty() else "default",
		str(_safe_boot_triggered),
		total_mod_faults,
	])
	if mod_vfs != null and mod_vfs.has_method("GetModList"):
		var raw_mods: Variant = mod_vfs.call("GetModList", AppPaths.mods_dir())
		if raw_mods is Array:
			for m in raw_mods:
				if m is Dictionary and bool(m.get("enabled", false)):
					lines.append("  mod name=%s order=%d ignore_scripts=%s mounted=%s files=%d" % [
						str(m.get("name", "")),
						int(m.get("order", 0)),
						str(bool(m.get("ignore_scripts", false))),
						str(bool(m.get("mounted", false))),
						int(m.get("file_count", 0)),
					])
	if not faulted_assets.is_empty() or not faulted_fonts.is_empty():
		lines.append("mod_fallbacks:")
		for fa in faulted_assets:
			lines.append("  [%s] mod=%s path=%s" % [str(fa.get("kind", "")), str(fa.get("mod", "")), str(fa.get("path", ""))])
		for ff in faulted_fonts:
			lines.append("  [font] mod=%s path=%s" % [str(ff.get("mod", "")), str(ff.get("path", ""))])
	lines.append("recent_logs:")
	var start_idx := maxi(0, _recent_logs.size() - 20)
	if _recent_logs.is_empty():
		lines.append("  (none)")
	else:
		for i in range(start_idx, _recent_logs.size()):
			lines.append("  %s" % _recent_logs[i])
	if flight_recorder != null:
		for fl in flight_recorder.format_diagnostics_lines():
			lines.append(fl)
	return redact_diagnostic_text("\n".join(lines))


func export_diagnostics(trigger_ui: bool = true) -> String:
	if overlays == null:
		return ""
	var report := build_diagnostics_report()
	var lines := PackedStringArray(report.split("\n"))
	var path := overlays.export_diagnostics(lines, 5)
	if path.is_empty():
		return ""
	if trigger_ui and not _is_headless():
		DisplayServer.clipboard_set(report)
		var abs_path := ProjectSettings.globalize_path(path)
		var leaf := path.get_file()
		if OS.has_feature("android") or is_ios_platform():
			_show_toast("诊断日志已复制到剪贴板，可直接粘贴反馈")
			overlays.share_exported_file(abs_path, leaf, "导出诊断日志", "diagnostics")
		else:
			var diag_dir_abs := ProjectSettings.globalize_path("user://diagnostics")
			overlays.show_toast_with_action(
				"诊断日志已复制到剪贴板，可直接粘贴反馈",
				"打开诊断目录",
				func() -> void: OS.shell_open(diag_dir_abs),
				5000
			)
	return path


## Rebuild the session and return to the title screen after a fault without writing saves.
func restart_after_fault() -> bool:
	if not faulted:
		return false
	_reset_session_for_rebuild(true)
	if not session.Rebuild():
		phase = "failed"
		if overlays != null:
			overlays.show_fault_modal(vm.FaultReason, _has_any_recovery_save())
		return false
	if not session.StartTitle():
		phase = "failed"
		if overlays != null:
			overlays.show_fault_modal(vm.FaultReason, _has_any_recovery_save())
		return false
	_seed_live_rng_if_windowed()
	faulted = false
	if overlays != null:
		overlays.hide_fault_modal()
		overlays.clear_diagnostics_path()
	frames = 0
	_accumulator = 0.0
	phase = "title"
	_arm_modal_release_guard()
	status("fault recovery: returned to title")
	if not _pending_import_batches.is_empty():
		_try_present_pending_import_batch()
	return true


func _has_any_recovery_save() -> bool:
	if session == null:
		return false
	if session.has_method("HasAnyRecoverySave"):
		return bool(session.call("HasAnyRecoverySave"))
	return bool(session.HasSave)


## Leave the fault latch by rebuilding the session and loading the newest valid recovery snapshot.
func recover_to_last_save() -> bool:
	if not faulted:
		return false
	if not _has_any_recovery_save():
		if overlays != null:
			overlays.set_fault_hint("没有可用的最近存档。")
		status("fault recovery failed: no save")
		return false
	_reset_session_for_rebuild(false)
	if not session.Rebuild():
		phase = "faulted"
		if overlays != null:
			overlays.set_fault_hint("回到最近存档失败：无法重建会话。")
		status("fault recovery failed: rebuild")
		return false
	var loaded_ok := bool(session.call("LoadLatestRecoverySave")) if session.has_method("LoadLatestRecoverySave") else bool(session.LoadGame())
	if not loaded_ok:
		phase = "faulted"
		if overlays != null:
			overlays.set_fault_hint("回到最近存档失败：存档不可用。")
		status("fault recovery failed: load")
		return false
	faulted = false
	if overlays != null:
		overlays.hide_fault_modal()
		overlays.clear_diagnostics_path()
	frames = session.Frames
	_accumulator = 0.0
	phase = session.Phase
	_arm_modal_release_guard()
	status("fault recovery: loaded last save")
	if not _pending_import_batches.is_empty():
		_try_present_pending_import_batch()
	return true



func is_ios_platform() -> bool:
	if _ios_override >= 0:
		return _ios_override == 1
	return OS.has_feature("ios")


func set_ios_override(value: int) -> void:
	_ios_override = value
	if overlays != null:
		overlays._ios_feature_override = value


func performance_tier() -> int:
	return _prefs.perf_tier


func target_fps() -> int:
	return _prefs.target_fps()


func _sync_prefs_platform_bridges() -> void:
	if _android_importer_override != null and _prefs.android_plugin_override != _android_importer_override:
		_prefs.android_plugin_override = _android_importer_override
	if is_ios_platform() and _prefs.ios_refresh_bridge_override == null:
		var ios_bridge := _ensure_ios_import_bridge()
		if ios_bridge != null:
			_prefs.ios_refresh_bridge_override = ios_bridge


func _apply_performance_tier(force_native_refresh_sync: bool = false) -> void:
	_idle_throttle_sec = 0.0
	_idle_throttle_active = false
	_sync_prefs_platform_bridges()
	_prefs.apply_performance_tier(_frame_pacing != null, force_native_refresh_sync)
	_frame_pacing_target_fps = _prefs.target_fps()
	_refresh_window_display_state()
	_sync_frame_pacing_and_interp()


## Tracks the display the window lives on and its fullscreen/borderless mode so a
## plain window resize does not re-apply the pacing policy.
func _refresh_window_display_state() -> void:
	if _is_headless():
		return
	_last_window_screen_id = DisplayServer.window_get_current_screen()
	_last_window_mode = DisplayServer.window_get_mode()


func set_target_fps(fps: int, show_feedback: bool = true) -> int:
	_idle_throttle_sec = 0.0
	_idle_throttle_active = false
	_prefs.set_preferred_target_fps(fps)
	_apply_performance_tier()
	_save_display_settings()
	var label := _prefs.perf_label()
	if show_feedback:
		_show_toast("帧率: %s" % label)
	status("frame_rate=%s" % label)
	_refresh_open_settings_modal()
	return _prefs.target_fps()


func cycle_performance_tier() -> int:
	_idle_throttle_sec = 0.0
	_idle_throttle_active = false
	_prefs.cycle_target_fps()
	_apply_performance_tier()
	_save_display_settings()
	var label := _prefs.perf_label()
	_show_toast("帧率: %s" % label)
	status("frame_rate=%s" % label)
	_refresh_open_settings_modal()
	return _prefs.target_fps()


func low_power_idle_throttle_enabled() -> bool:
	return _prefs.low_power_idle_throttle


func set_low_power_idle_throttle(enabled: bool, show_feedback: bool = true) -> bool:
	_prefs.low_power_idle_throttle = enabled
	if not enabled:
		if not _is_headless():
			OS.low_processor_usage_mode = false
		_wake_from_idle_throttle()
	_save_display_settings()
	if show_feedback:
		_show_toast("低功耗停帧: %s" % _prefs.low_power_idle_label())
	status("low_power_idle=%s" % str(enabled))
	_refresh_open_settings_modal()
	return enabled


func toggle_low_power_idle_throttle(show_feedback: bool = true) -> bool:
	return set_low_power_idle_throttle(not _prefs.low_power_idle_throttle, show_feedback)


func toggle_titlebar_fps() -> bool:
	if not is_desktop_platform():
		return false
	_prefs.show_title_fps = not _prefs.show_title_fps
	_prefs.title_fps_timer = 0.0
	_save_display_settings()
	if not _is_headless():
		DisplayServer.window_set_title(
			_prefs.format_titlebar_fps() if _prefs.show_title_fps else DESKTOP_WINDOW_TITLE
		)
	_show_toast("标题栏帧率显示: %s" % ("开" if _prefs.show_title_fps else "关"))
	return _prefs.show_title_fps


static func parse_hotkeys_text(raw: String, base: Dictionary = DEFAULT_HOTKEYS, out_meta: Dictionary = {}) -> Dictionary:
	return _DisplayAndHotkeyPrefs.parse_hotkeys_text(raw, base, out_meta)


static func format_hotkeys_text(bindings: Dictionary) -> String:
	return _DisplayAndHotkeyPrefs.format_hotkeys_text(bindings)


func _load_hotkeys() -> void:
	_prefs.load_hotkeys()


func _apply_safe_area() -> void:
	var insets: Dictionary = _prefs.apply_safe_area(self, overlays)
	var bottom_inset := float(insets.get("bottom", 0.0))
	_bottom_safe_inset = bottom_inset
	if message != null:
		message.set_bottom_safe_inset(bottom_inset)


static func safe_area_insets(win_size: Vector2i, safe: Rect2i, base: Vector2i, integer_stretch: bool = false, win_pos: Vector2i = Vector2i.ZERO) -> Dictionary:
	return _DisplayAndHotkeyPrefs.safe_area_insets(win_size, safe, base, integer_stretch, win_pos)


func _compute_drawer_tab_context(save_ui: bool) -> String:
	if save_ui:
		return "save"
	if phase != "title":
		return "hidden"
	if (choice != null and choice.is_open) or _mounted_mod_count > 0:
		return "title"
	return "hidden"


func _sync_mobile_and_overlay_state(delta: float) -> void:
	var save_ui := _save_load_ui_active()
	_sync_save_arrow_hover(save_ui)
	if router != null:
		router.touch_scroll_enabled = (choice != null and choice.is_open) or save_ui
		router.sidebar_open_hint = overlays != null and overlays.drawer_open()
		router.modal_open_hint = _modal_window_open()
		router.joy_map_move_hint = map_view != null and map_view.visible \
			and not _modal_window_open() and not save_ui and not _system_ui_visible() \
			and (choice == null or not choice.is_open) and (message == null or not message.is_open())
	if overlays != null:
		var can_quick := can_open_quick_ui()
		overlays.update_save_page_bar(save_ui and not _modal_window_open(), phase == "title", can_quick)
		var drawer_tab_ctx := _compute_drawer_tab_context(save_ui)
		overlays.update_drawer_state(
			phase == "title",
			can_quick,
			_prefs.perf_label(),
			scaling_mode_name(),
			drawer_tab_ctx,
			user_auto_read_enabled,
			auto_read_speed_label(),
			_prefs.gamepad_swap_confirm_cancel,
			_prefs.gamepad_sensitivity_label(),
			_prefs.low_power_idle_label()
		)
		overlays.sync_bg_resume_banner_visibility(phase == "title" and not save_ui and not faulted)
	_prefs.poll_safe_area_and_title_fps(delta, self, overlays)


func _can_save_bg_resume() -> bool:
	if session == null or not session.Valid or faulted:
		return false
	if phase in ["boot", "setup", "bootstrap", "title", "newgame", "failed", "faulted"]:
		return false
	if not _active_import_batch_id.is_empty():
		return false
	if overlays != null and (overlays.save_transfer_open() or overlays.is_ios_picker_active()):
		return false
	return true


func _refresh_bg_resume_banner_on_title() -> void:
	if overlays == null or session == null or faulted:
		return
	if phase == "title" and not session.ScriptedInput and bool(session.HasNewerBgResume()):
		overlays.show_bg_resume_banner()
	else:
		overlays.hide_bg_resume_banner()


func _on_bg_resume_continue_requested() -> void:
	_wake_from_idle_throttle()
	if session == null or faulted:
		return
	var loaded: bool = bool(session.LoadBgResume())
	frames = session.Frames
	phase = session.Phase
	_clear_empirical_tap()
	_arm_modal_release_guard()
	if vm != null and vm.Faulted:
		status("bg_resume load faulted")
		_show_toast("恢复后台进度失败")
		report_fault(vm.FaultReason)
	elif loaded:
		if overlays != null:
			overlays.hide_bg_resume_banner()
			overlays.close_non_fault_modals()
		status("loaded bg_resume")
		_show_load_result_toast("已恢复上次后台进度")
	else:
		status("bg_resume load failed")
		_show_toast("无法恢复后台进度")


func _on_bg_resume_dismiss_requested() -> void:
	_wake_from_idle_throttle()
	if session != null:
		session.ClearBgResume()
	if overlays != null:
		overlays.hide_bg_resume_banner()
	status("bg_resume dismissed")


func is_ui_hidden_for_cg() -> bool:
	return _ui_hidden_for_cg


func _can_hide_ui_for_cg() -> bool:
	if _is_boot_splash_blocking() or faulted:
		return false
	if phase in ["boot", "failed", "setup", "bootstrap", "title"]:
		return false
	if _modal_window_open() or _save_load_ui_active():
		return false
	if _transition_frames > 0 or _transition_freeze_active or _load_curtain_active or _load_curtain_fade_frames > 0:
		return false
	if vm != null and vm.GetVar(340) == 1 and (vm.GetVar(350) == 0 or _battle_action_buttons_visible()):
		return false
	return true


func set_ui_hidden_for_cg(hidden: bool) -> bool:
	if hidden:
		if _ui_hidden_for_cg:
			return true
		if not _can_hide_ui_for_cg():
			return false
		_ui_hidden_for_cg = true
		if stage != null:
			stage.set_cg_ui_hidden(true)
		if overlays != null:
			overlays.set_cg_ui_hidden(true)
		if router != null:
			router.hide_virtual_cursor()
			router.clear_pointer_latches()
			router.clear_frame_latches()
		_sync_packed_key_state()
		return true
	if not _ui_hidden_for_cg:
		return false
	_ui_hidden_for_cg = false
	if stage != null:
		stage.set_cg_ui_hidden(false)
	if overlays != null:
		overlays.set_cg_ui_hidden(false)
	_sync_packed_key_state()
	return true


func toggle_ui_hidden_for_cg() -> bool:
	if _is_boot_splash_blocking() or faulted:
		return false
	if _ui_hidden_for_cg:
		set_ui_hidden_for_cg(false)
		_arm_modal_release_guard()
		return true
	return set_ui_hidden_for_cg(true)


func _on_touch_ui_hide_toggled() -> void:
	toggle_ui_hidden_for_cg()


func _on_joy_backlog_toggled() -> void:
	if _is_boot_splash_blocking() or faulted or phase in ["boot", "setup", "bootstrap", "failed"]:
		return
	if backlog_open():
		close_backlog()
		_arm_modal_release_guard()
	elif not _modal_window_open():
		open_backlog()


func _on_joy_cg_hide_toggled() -> void:
	if _is_boot_splash_blocking() or faulted or _modal_window_open():
		return
	_on_touch_ui_hide_toggled()


func _on_joy_drawer_toggled() -> void:
	if _is_boot_splash_blocking() or faulted or overlays == null:
		return
	if overlays.drawer_open():
		overlays.close_drawer()
		_arm_modal_release_guard()
	elif not _modal_window_open() and can_open_quick_ui():
		set_ui_hidden_for_cg(false)
		overlays.open_drawer()


func _on_joy_audio_settings_toggled() -> void:
	if _is_boot_splash_blocking() or faulted:
		return
	if audio_settings_open():
		close_audio_settings()
	elif not _modal_window_open():
		open_audio_settings()


func toggle_user_mute() -> bool:
	if _is_boot_splash_blocking() or faulted:
		return false
	_prefs.audio_muted = not _prefs.audio_muted
	_prefs.apply_audio_settings(audio)
	_save_display_settings()
	if overlays != null and overlays.audio_settings_open():
		var mix := audio.user_mix() if audio != null else {
			"bgm": _prefs.audio_bgm_level,
			"bgs": _prefs.audio_bgs_level,
			"se": _prefs.audio_se_level,
			"muted": _prefs.audio_muted,
		}
		overlays.update_audio_settings_display(_retail_master_pct, mix)
	_show_toast("音频：已静音" if _prefs.audio_muted else "音频：取消静音")
	status("audio_muted=%s" % str(_prefs.audio_muted))
	return _prefs.audio_muted


func _on_joy_mute_toggled() -> void:
	toggle_user_mute()


func _is_mobile_platform() -> bool:
	if _mobile_platform_override >= 0:
		return _mobile_platform_override == 1
	return OS.has_feature("mobile") or OS.has_feature("android") or OS.has_feature("ios")


func _set_gamepad_screen_keep_on(active: bool) -> void:
	if not _is_mobile_platform():
		return
	if _gamepad_screen_keep_on == active:
		return
	_gamepad_screen_keep_on = active
	if not _is_headless():
		DisplayServer.screen_set_keep_on(active)


func _on_joy_activity(_device: int) -> void:
	_joy_touch_restore_grace_sec = -1.0
	_set_gamepad_screen_keep_on(true)


func _on_virtual_cursor_updated(pos: Vector2, visible_flag: bool, alpha: float, pressed: bool) -> void:
	if gamepad_cursor != null:
		gamepad_cursor.update_cursor(pos, visible_flag and not _ui_hidden_for_cg, alpha, pressed)


func _on_joy_connection_notice(connected: bool, device_name: String) -> void:
	if overlays != null:
		overlays.show_joypad_toast(connected, device_name)
	if connected:
		_joy_touch_restore_grace_sec = -1.0
	else:
		var remaining := router.joy_connected_count() if router != null else Input.get_connected_joypads().size()
		if remaining <= 0:
			_set_gamepad_screen_keep_on(false)
			if _touch_mode_before_joypad or _is_mobile_platform():
				_joy_touch_restore_grace_sec = JOY_TOUCH_RESTORE_GRACE_SEC


func poll_joypad_connections(current_ids: Array) -> void:
	if router == null:
		return
	if current_ids.is_empty() and _joy_connected_snapshot.is_empty():
		return
	if current_ids.size() == _joy_connected_snapshot.size():
		var unchanged := true
		for i in range(current_ids.size()):
			if int(current_ids[i]) != _joy_connected_snapshot[i]:
				unchanged = false
				break
		if unchanged:
			return
	var current_set: Dictionary = {}
	for raw_id in current_ids:
		current_set[int(raw_id)] = true
	for prev_id in _joy_connected_snapshot:
		if not current_set.has(prev_id):
			router.handle_joy_connection_changed(prev_id, false)
	for cur_id in current_set.keys():
		if not _joy_connected_snapshot.has(cur_id):
			router.handle_joy_connection_changed(int(cur_id), true)
	_joy_connected_snapshot.clear()
	for cur_id in current_set.keys():
		_joy_connected_snapshot.append(int(cur_id))


func step_joypad_touch_grace(delta: float) -> void:
	if _joy_touch_restore_grace_sec < 0.0 or delta <= 0.0:
		return
	_joy_touch_restore_grace_sec -= delta
	if _joy_touch_restore_grace_sec > 0.0:
		return
	_joy_touch_restore_grace_sec = -1.0
	if router == null or router.touch_mode:
		return
	var connected_now := router.joy_connected_count()
	if connected_now <= 0 and (_is_headless() or Input.get_connected_joypads().is_empty()):
		router.set_touch_mode_from_host(true)


func _sync_ui_input_map_gamepad_swap(swapped: bool) -> void:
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


func _apply_gamepad_prefs() -> void:
	if router != null:
		router.gamepad_swap_confirm_cancel = _prefs.gamepad_swap_confirm_cancel
		router.virtual_cursor_sensitivity = _prefs.gamepad_cursor_sensitivity
	if overlays != null:
		overlays.set_gamepad_swap_confirm_cancel(_prefs.gamepad_swap_confirm_cancel)
	_sync_ui_input_map_gamepad_swap(_prefs.gamepad_swap_confirm_cancel)


func set_gamepad_swap_confirm_cancel(swapped: bool, show_feedback: bool = false) -> bool:
	_prefs.gamepad_swap_confirm_cancel = swapped
	if router != null:
		router.clear_joypad_state()
	_apply_gamepad_prefs()
	_save_display_settings()
	if show_feedback:
		_show_toast("手柄确认键：%s" % _prefs.gamepad_swap_label())
	status("gamepad_swap=%s" % str(swapped))
	_refresh_open_settings_modal()
	return swapped


func toggle_gamepad_swap_confirm_cancel(show_feedback: bool = true) -> bool:
	return set_gamepad_swap_confirm_cancel(not _prefs.gamepad_swap_confirm_cancel, show_feedback)


func set_gamepad_cursor_sensitivity(sens: float, show_feedback: bool = false) -> float:
	_prefs.gamepad_cursor_sensitivity = clampf(sens, 0.5, 2.0)
	_apply_gamepad_prefs()
	_save_display_settings()
	if show_feedback:
		_show_toast("手柄光标速度：%s" % _prefs.gamepad_sensitivity_label())
	status("gamepad_cursor_sensitivity=%s" % _prefs.gamepad_sensitivity_label())
	_refresh_open_settings_modal()
	return _prefs.gamepad_cursor_sensitivity


func touch_choice_double_tap_enabled() -> bool:
	return _prefs.touch_choice_double_tap


func set_touch_choice_double_tap(enabled: bool, show_feedback: bool = true) -> bool:
	_prefs.touch_choice_double_tap = enabled
	if choice != null:
		choice.set_touch_double_tap_enabled(enabled)
	_save_display_settings()
	if show_feedback:
		_show_toast("触控选项二次确认：%s" % ("开" if enabled else "关"))
	status("touch_choice_double_tap=%s" % str(enabled))
	_refresh_open_settings_modal()
	return enabled


func cycle_gamepad_cursor_sensitivity(show_feedback: bool = true) -> float:
	var levels := _DisplayAndHotkeyPrefs.GAMEPAD_SENS_LEVELS
	var next_idx := 0
	for i in range(levels.size()):
		if levels[i] > _prefs.gamepad_cursor_sensitivity + 0.01:
			next_idx = i
			break
	return set_gamepad_cursor_sensitivity(levels[next_idx], show_feedback)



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


func auto_read_speed_label() -> String:
	return _prefs.auto_read_speed_label()


func set_user_auto_read_enabled(enabled: bool, show_feedback: bool = false) -> bool:
	if enabled:
		if faulted or phase in ["boot", "setup", "bootstrap", "failed", "title"]:
			return false
		user_auto_read_enabled = true
		_auto_read_timer = 0.0
		_auto_read_tracked_text = ""
		_wake_from_idle_throttle()
		if overlays != null:
			overlays.set_auto_read_badge(true, auto_read_speed_label())
		if show_feedback:
			_show_toast("自动播放：开（%s）" % auto_read_speed_label())
		status("auto_read=on speed=%s" % auto_read_speed_label())
		return true
	var was_enabled := user_auto_read_enabled
	user_auto_read_enabled = false
	_auto_read_timer = 0.0
	_auto_read_tracked_text = ""
	if overlays != null:
		overlays.set_auto_read_badge(false, auto_read_speed_label())
	if was_enabled and show_feedback:
		_show_toast("自动播放：关")
	if was_enabled:
		status("auto_read=off")
	return false


func toggle_user_auto_read(show_feedback: bool = true) -> bool:
	return set_user_auto_read_enabled(not user_auto_read_enabled, show_feedback)


func set_auto_read_speed(speed_idx: int, show_feedback: bool = true) -> int:
	_prefs.auto_read_speed = clampi(speed_idx, 0, AUTO_READ_SPEED_LABELS.size() - 1)
	_save_display_settings()
	var label := auto_read_speed_label()
	if overlays != null:
		overlays.set_drawer_auto_speed_label(label)
		if user_auto_read_enabled:
			overlays.set_auto_read_badge(true, label)
	if show_feedback:
		_show_toast("自动速度：%s" % label)
	status("auto_read_speed=%s" % label)
	_refresh_open_settings_modal()
	return _prefs.auto_read_speed


func cycle_auto_read_speed(show_feedback: bool = true) -> int:
	return set_auto_read_speed((_prefs.auto_read_speed + 1) % AUTO_READ_SPEED_LABELS.size(), show_feedback)


func _on_auto_badge_speed_requested() -> void:
	if _is_boot_splash_blocking() or faulted or _modal_window_open() or not user_auto_read_enabled:
		return
	if router != null:
		router.clear_pointer_latches()
		router.clear_click_latch()
		_sync_packed_key_state()
	cycle_auto_read_speed(true)


func _on_auto_badge_disable_requested() -> void:
	if _is_boot_splash_blocking() or faulted or _modal_window_open() or not user_auto_read_enabled:
		return
	if router != null:
		router.clear_pointer_latches()
		router.clear_click_latch()
		_sync_packed_key_state()
	set_user_auto_read_enabled(false, true)


func _is_auto_read_eligible() -> bool:
	if not user_auto_read_enabled or auto_advance or faulted or _app_paused:
		return false
	if phase in ["boot", "setup", "bootstrap", "failed", "title"]:
		return false
	if _modal_window_open() or _ui_hidden_for_cg or _save_load_ui_active():
		return false
	if _transition_frames > 0 or _transition_freeze_active or _load_curtain_active or _load_curtain_fade_frames > 0:
		return false
	if choice != null and choice.is_open:
		return false
	if message == null or not message.is_open() or message.choice_attached():
		return false
	if not message.finished:
		return false
	return true


func step_user_auto_read(delta: float) -> bool:
	if not _is_auto_read_eligible():
		if message == null or not message.is_open() or not user_auto_read_enabled:
			_auto_read_timer = 0.0
			_auto_read_tracked_text = ""
		return false
	var current_text := message.full_text
	if _auto_read_tracked_text != current_text:
		_auto_read_tracked_text = current_text
		_auto_read_timer = 0.0
	if _auto_read_char_count_text != current_text:
		_auto_read_char_count_text = current_text
		_auto_read_char_count = auto_read_visible_char_count(current_text)
	_auto_read_timer += maxf(0.0, delta)
	var target := auto_read_pause_seconds(_auto_read_char_count, auto_read_speed)
	if _auto_read_timer < target:
		return false
	_auto_read_timer = 0.0
	_auto_read_tracked_text = ""
	message.confirm()
	return true


func _on_touch_sidebar_swipe(open: bool) -> void:
	if _is_boot_splash_blocking() or overlays == null or faulted:
		return
	if open:
		if can_open_quick_ui() and not _modal_window_open():
			set_ui_hidden_for_cg(false)
			overlays.open_drawer()
	else:
		if overlays.drawer_open():
			overlays.close_drawer()
			_arm_modal_release_guard()


func _on_touch_mode_changed(active: bool) -> void:
	if not active and router != null and router.last_input_source == "joypad":
		_touch_mode_before_joypad = true
	elif active:
		_touch_mode_before_joypad = false
		_joy_touch_restore_grace_sec = -1.0
	if overlays != null:
		overlays.set_touch_ui_enabled(active)
	if choice != null:
		choice.set_touch_mode(active)


func _overlays_consume_touch_point(point: Vector2) -> bool:
	return overlays != null and overlays.consumes_touch_point(point)


func _on_drawer_action(action: String) -> void:
	match action:
		"backlog":
			open_backlog()
		"audio_settings":
			open_audio_settings()
		"system_settings":
			open_settings("display")
		"toggle_auto_read":
			toggle_user_auto_read(true)
		"auto_read_speed":
			cycle_auto_read_speed(true)
		"hide_ui_cg":
			set_ui_hidden_for_cg(true)
		"quick_save":
			if can_open_quick_ui():
				_trigger_quick_save()
		"quick_load":
			if can_open_quick_ui():
				_trigger_quick_load()
		"save_transfer":
			open_save_transfer()
		"mod_manager":
			open_mod_manager()
		"perf_tier":
			cycle_performance_tier()
		"low_power_idle":
			toggle_low_power_idle_throttle(true)
		"scale_mode":
			cycle_scaling_mode()
		"gamepad_swap":
			toggle_gamepad_swap_confirm_cancel(true)
		"gamepad_cursor_sens":
			cycle_gamepad_cursor_sensitivity(true)
		"return_title":
			request_return_to_title()
		"export_diagnostics":
			export_diagnostics(true)


func can_open_quick_ui() -> bool:
	if faulted or phase in ["boot", "setup", "bootstrap", "failed"]:
		return false
	if _transition_frames > 0 or _transition_freeze_active or _load_curtain_active or _load_curtain_fade_frames > 0:
		return false
	return true


func open_save_transfer() -> void:
	if overlays == null or session == null or faulted or phase in ["setup", "bootstrap", "failed"]:
		return
	flush_pending_thumbnail_tasks()
	set_ui_hidden_for_cg(false)
	_pending_post_import_refresh = false
	overlays.open_save_transfer(session.SaveDirectory, session)


func open_mod_manager() -> void:
	if overlays == null or faulted or phase in ["setup", "bootstrap", "failed"]:
		return
	set_ui_hidden_for_cg(false)
	var save_dir: String = str(session.SaveDirectory) if session != null else ProjectSettings.globalize_path("user://")
	var in_gameplay := phase not in ["", "title", "boot", "bootstrap", "setup", "failed", "newgame"]
	overlays.open_mod_manager(AppPaths.mods_dir(), mod_vfs, _safe_boot_triggered, _safe_boot_manual, save_dir, session, in_gameplay)


## Live hit rectangle of the retail in-game speaker icon (Map1005 Ev34/35 slot 118: Picture/speaker.png
## at (4,53) 25x25, plus adjacent volume meter slot 119 at (30,53), strictly left of policy.png x=40).
func speaker_icon_hit_rect() -> Rect2:
	if stage == null or faulted or _ui_hidden_for_cg or _system_ui_visible() or _modal_window_open():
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


func _try_open_audio_from_speaker_point(point: Vector2) -> bool:
	if overlays == null or faulted or _is_boot_splash_blocking() or _modal_window_open():
		return false
	if overlays.consumes_touch_point(point):
		return false
	var hit_rect := speaker_icon_hit_rect()
	if hit_rect.size.x <= 0.0 or hit_rect.size.y <= 0.0 or not hit_rect.has_point(point):
		return false
	if router != null:
		router.clear_pointer_latches()
		router.clear_click_latch()
		router.suppress_action_until_release()
	if vm != null:
		vm.SetPointerHeld(false)
	_arm_modal_release_guard()
	open_audio_settings()
	return true


func settings_open() -> bool:
	return overlays != null and overlays.settings_open()


func audio_settings_open() -> bool:
	return overlays != null and overlays.audio_settings_open()


func _format_settings_runtime_status() -> String:
	var ver := str(ProjectSettings.get_setting("application/config/version", DEFAULT_APP_VERSION))
	var plat := OS.get_name()
	var res_vec := Vector2i(1024, 576) if _is_headless() else DisplayServer.window_get_size()
	var refresh_hz := int(round(_prefs.current_refresh_rate_hz()))
	var used_mb := float(assets.used_bytes) / (1024.0 * 1024.0) if assets != null else 0.0
	var budget_mb := float(assets.budget_bytes) / (1024.0 * 1024.0) if assets != null else 0.0
	var low_mem_cnt := int(assets.low_memory_count) if assets != null else 0
	var lines := PackedStringArray([
		"版本：v%s" % ver,
		"平台 / 分辨率：%s · %d×%d" % [plat, res_vec.x, res_vec.y],
		"帧率档位：%s（屏幕上限 %d Hz）" % [_prefs.perf_label(), maxi(1, refresh_hz)],
		"资源缓存：%.1f / %.1f MB | 低内存触发：%d 次 | 丢步计数：%d" % [used_mb, budget_mb, low_mem_cnt, dropped_steps],
	])
	var android_mem := _prefs.query_android_memory_info()
	if not android_mem.is_empty():
		var avail_mb := float(int(android_mem.get("availMem", 0))) / (1024.0 * 1024.0)
		var total_mb := float(int(android_mem.get("totalMem", 0))) / (1024.0 * 1024.0)
		lines.append("系统可用内存：%.0f / %.0f MB（lowMemory=%s）" % [avail_mb, total_mb, str(bool(android_mem.get("lowMemory", false)))])
	return "\n".join(lines)


func _build_settings_snapshot() -> Dictionary:
	var mix := audio.user_mix() if audio != null else {
		"bgm": _prefs.audio_bgm_level,
		"bgs": _prefs.audio_bgs_level,
		"se": _prefs.audio_se_level,
		"muted": _prefs.audio_muted,
	}
	var gp_connected := (router != null and router.joy_connected_count() > 0) or (not _is_headless() and not Input.get_connected_joypads().is_empty())
	return {
		"fps_tiers": _prefs.available_tiers_for_current_screen(),
		"target_fps": _prefs.target_fps(),
		"max_refresh_hz": _prefs.current_refresh_rate_hz(),
		"scale_mode_idx": _prefs.scale_mode_idx,
		"low_power_idle": _prefs.low_power_idle_throttle,
		"retail_master_pct": _retail_master_pct,
		"audio_mix": mix,
		"touch_choice_double_tap": _prefs.touch_choice_double_tap,
		"auto_read_speed": _prefs.auto_read_speed,
		"gamepad_connected": gp_connected,
		"gamepad_swap": _prefs.gamepad_swap_confirm_cancel,
		"gamepad_sensitivity": _prefs.gamepad_cursor_sensitivity,
		"runtime_status_text": _format_settings_runtime_status(),
	}


func _refresh_open_settings_modal() -> void:
	if overlays != null and overlays.settings_open():
		overlays.update_settings_state(_build_settings_snapshot())


func open_settings(tab: String = "display") -> void:
	if overlays == null or faulted or phase in ["boot", "setup", "bootstrap", "failed"]:
		return
	set_ui_hidden_for_cg(false)
	overlays.open_settings(tab, _build_settings_snapshot())
	status("settings opened (%s)" % tab)


func close_settings() -> void:
	if overlays != null and overlays.settings_open():
		overlays.close_settings()


func open_audio_settings() -> void:
	open_settings("audio")


func close_audio_settings() -> void:
	close_settings()


func _on_settings_tab_reset_requested(tab: String) -> void:
	match tab:
		"display":
			_prefs.set_preferred_target_fps(60)
			_prefs.scale_mode_idx = 2
			_prefs.low_power_idle_throttle = _prefs.default_low_power_idle_throttle()
			_prefs.apply_scaling_mode(self)
			_apply_performance_tier()
			if not _prefs.low_power_idle_throttle:
				if not _is_headless():
					OS.low_processor_usage_mode = false
				_wake_from_idle_throttle()
			_save_display_settings()
			_show_toast("已恢复画面页默认设置")
			status("settings reset (display)")
			_refresh_open_settings_modal()
		"controls":
			_prefs.touch_choice_double_tap = false
			if choice != null:
				choice.set_touch_double_tap_enabled(false)
			_prefs.auto_read_speed = 1
			_prefs.set_gamepad_prefs(false, 1.0)
			if router != null:
				router.clear_joypad_state()
			_apply_gamepad_prefs()
			if overlays != null and user_auto_read_enabled:
				overlays.set_auto_read_badge(true, auto_read_speed_label())
			_save_display_settings()
			_show_toast("已恢复操控页默认设置")
			status("settings reset (controls)")
			_refresh_open_settings_modal()


func _on_audio_mix_changed(bgm_level: int, bgs_level: int, se_level: int, muted: bool) -> void:
	_prefs.set_audio_mix(bgm_level, bgs_level, se_level, muted)
	if audio != null:
		audio.set_user_mix(bgm_level, bgs_level, se_level, muted)
	_save_display_settings()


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


func set_retail_master_step(step: int, persist_system: bool = true) -> int:
	var clamped := clampi(step, 0, 6)
	var pct := PlayOverlaysBase.retail_master_pct_for_step(clamped)
	if vm != null:
		vm.SetVar(357, pct)
		vm.SetSys(100, pct)
		vm.SetSys(101, pct)
		vm.SetSys(102, pct)
	_apply_master_audio_volumes(pct, pct, pct, pct)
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


func _on_audio_master_level_changed(step: int) -> void:
	var pct := set_retail_master_step(step, true)
	status("master_volume=%d%%" % pct)


func _on_audio_settings_closed() -> void:
	_arm_modal_release_guard()
	_save_display_settings()
	status("audio settings closed")


func _on_mod_imported(mod_name: String, _has_scripts: bool) -> void:
	status("mod imported: %s" % mod_name)


func _on_mods_save_and_reload_requested() -> void:
	if session != null and can_save():
		if session.SaveQuick():
			status("saved quicksave before mod reload")
	_on_mods_reload_requested()


func _on_mods_reload_requested() -> void:
	_startup_shift_held = false
	if assets != null:
		assets.set_mod_vfs(null)
		assets.drain_prefetch_tasks()
	if vm != null and vm.has_method("SetModVfs"):
		vm.call("SetModVfs", null)
	if mod_vfs != null and mod_vfs.has_method("Close"):
		mod_vfs.call("Close")
	mod_vfs = null
	_clear_mod_safe_boot_marker()
	UiSkin.set_mod_vfs(null)
	if flight_recorder != null:
		flight_recorder.record_clean_exit(assets)
	if is_inside_tree():
		get_tree().call_deferred("reload_current_scene")


func _on_save_transfer_imported(_count: int) -> void:
	_pending_post_import_refresh = true
	if session != null:
		session.InvalidateSaveCache()
	if assets != null:
		for slot in range(1, 100):
			_invalidate_slot_thumbnails(slot)


func _on_save_transfer_closed() -> void:
	_arm_modal_release_guard()
	_active_import_batch_id = ""
	if _pending_post_import_refresh:
		_pending_post_import_refresh = false
		if session != null:
			session.InvalidateSaveCache()
			if _save_load_ui_active():
				var cur_slot := maxi(1, int(session.GetCommonEventSelf(131, 12)))
				session.RefreshSaveUiForSlot(cur_slot)
			elif phase == "title":
				restart_title(false)
	if not _pending_import_batches.is_empty() or _has_external_import_sources():
		call_deferred("poll_pending_import_batches")


func _on_startup_import_init() -> void:
	_connect_android_importer_signal()
	_run_startup_orphan_cleanup()
	poll_pending_import_batches()


func _ensure_import_staging_queue() -> Object:
	if _import_staging_queue == null and _ImportStagingQueue != null:
		_import_staging_queue = _ImportStagingQueue.new()
	return _import_staging_queue


func _ensure_ios_import_bridge() -> Object:
	if _ios_import_bridge != null:
		return _ios_import_bridge
	if overlays != null and overlays._ios_picker != null:
		return overlays._ios_picker
	if not is_ios_platform() or _IosFilePickerBridge == null:
		return null
	_ios_import_bridge = _IosFilePickerBridge.new()
	return _ios_import_bridge


func _get_android_importer() -> Object:
	if _android_importer_override != null:
		return _android_importer_override
	if Engine.has_singleton("LwsmfAndroidImporter"):
		return Engine.get_singleton("LwsmfAndroidImporter")
	return null


# Godot 4 JNISingleton reports false for Java @UsedByGodot methods and plugin signals in has_method/has_signal.
static func _is_jni_singleton(obj: Object) -> bool:
	return obj != null and (obj.get_class() == "JNISingleton" or obj.is_class("JNISingleton"))


static func _android_plugin_can_call(obj: Object, method_name: String) -> bool:
	return obj != null and (_is_jni_singleton(obj) or obj.has_method(method_name))


static func _android_plugin_can_connect(obj: Object, signal_name: String) -> bool:
	return obj != null and (_is_jni_singleton(obj) or obj.has_signal(signal_name))


func _has_external_import_sources() -> bool:
	return _ensure_ios_import_bridge() != null or _get_android_importer() != null


func _connect_android_importer_signal() -> void:
	if _android_importer_signal_connected:
		return
	var imp := _get_android_importer()
	if _android_plugin_can_connect(imp, "import_batch_ready"):
		var cb := Callable(self, "_on_android_import_batch_ready")
		if not imp.is_connected("import_batch_ready", cb):
			if imp.connect("import_batch_ready", cb) != OK:
				return
		_android_importer_signal_connected = true


func _on_android_import_batch_ready(_batch_id: String) -> void:
	poll_pending_import_batches()


func _run_startup_orphan_cleanup() -> void:
	var save_dir: String = str(session.SaveDirectory) if session != null else ""
	_SaveTransferArchive.cleanup_stale_transfer_caches(save_dir)
	var q := _ensure_import_staging_queue()
	if q == null or not q.has_method("CleanupOrphanStagingDirs"):
		return
	var staging_root := str(q.call("GetStagingRoot")) if q.has_method("GetStagingRoot") else ""
	if _is_headless():
		q.call("CleanupOrphanStagingDirs", 24)
		return
	_orphan_cleanup_task_id = WorkerThreadPool.add_task(func() -> void:
		var bg_q: Object = _ImportStagingQueue.new()
		if not staging_root.is_empty() and bg_q.has_method("SetStagingRoot"):
			bg_q.call("SetStagingRoot", staging_root)
		bg_q.call("CleanupOrphanStagingDirs", 24)
	)


func poll_pending_import_batches() -> Array[Dictionary]:
	var queue := _ensure_import_staging_queue()
	if queue == null:
		return []

	var ios_bridge := _ensure_ios_import_bridge()
	if ios_bridge != null and ios_bridge.has_method("PollPendingBatchJson"):
		var ios_json := str(ios_bridge.call("PollPendingBatchJson"))
		if not ios_json.is_empty() and queue.has_method("IngestExternalBatchJson"):
			queue.call("IngestExternalBatchJson", ios_json)

	_connect_android_importer_signal()
	var android_imp := _get_android_importer()
	if _android_plugin_can_call(android_imp, "poll_pending_batches"):
		var android_json := str(android_imp.call("poll_pending_batches"))
		if not android_json.is_empty() and android_json != "[]" and queue.has_method("IngestExternalBatchJson"):
			queue.call("IngestExternalBatchJson", android_json)

	var next_batches: Array[Dictionary] = []
	if queue.has_method("PollPendingBatches"):
		var raw_var: Variant = queue.call("PollPendingBatches")
		if raw_var is Array:
			for item in raw_var:
				if item is Dictionary:
					next_batches.append(item)
	_pending_import_batches = next_batches
	_try_present_pending_import_batch()
	return _pending_import_batches


func _can_present_pending_import_batch() -> bool:
	if faulted or session == null or overlays == null:
		return false
	if phase in ["boot", "bootstrap", "setup", "failed", "faulted"]:
		return false
	if _app_paused or _is_boot_splash_blocking():
		return false
	if _transition_frames > 0 or _transition_freeze_active or _load_curtain_active or _load_curtain_fade_frames > 0:
		return false
	var picker_owner: String = overlays.pending_picker_owner() if overlays.has_method("pending_picker_owner") else ""
	if not picker_owner.is_empty() and overlays.has_method("is_blocking_modal_for_picker"):
		if bool(overlays.call("is_blocking_modal_for_picker", picker_owner)):
			return false
	elif overlays.is_modal_open() or overlays.fault_modal_visible():
		return false
	if not _active_import_batch_id.is_empty():
		return false
	return true


func _try_present_pending_import_batch() -> void:
	if _pending_import_batches.is_empty() or not _can_present_pending_import_batch():
		return
	var next_batch: Dictionary = _pending_import_batches[0]
	var batch_id := str(next_batch.get("batch_id", "")).strip_edges()
	var picker_owner: String = overlays.pending_picker_owner() if overlays.has_method("pending_picker_owner") else ""
	if overlays.has_method("clear_pending_picker_owner"):
		overlays.call("clear_pending_picker_owner")
	_active_import_batch_id = batch_id
	_pending_post_import_refresh = false
	if picker_owner == "mods" and overlays.mod_manager_open() and overlays.has_method("present_mod_import_batch"):
		overlays.call("present_mod_import_batch", next_batch)
		return
	overlays.open_save_transfer_for_batch(next_batch, session.SaveDirectory, session)


func ack_import_batch(batch_id: String) -> bool:
	var clean_id := batch_id.strip_edges()
	if clean_id.is_empty():
		return false
	if _active_import_batch_id == clean_id:
		_active_import_batch_id = ""
	var remaining: Array[Dictionary] = []
	for item in _pending_import_batches:
		if str(item.get("batch_id", "")) != clean_id:
			remaining.append(item)
	_pending_import_batches = remaining

	var ok := true
	var queue := _ensure_import_staging_queue()
	if queue != null and queue.has_method("AckImportBatch"):
		ok = bool(queue.call("AckImportBatch", clean_id)) and ok
	var ios_bridge := _ensure_ios_import_bridge()
	if ios_bridge != null and ios_bridge.has_method("AckPendingBatch"):
		ios_bridge.call("AckPendingBatch", clean_id)
	var android_imp := _get_android_importer()
	if _android_plugin_can_call(android_imp, "ack_batch"):
		android_imp.call("ack_batch", clean_id)
	return ok


func _trigger_quick_save() -> void:
	if phase == "title":
		_show_toast("标题界面不可快速存档")
		return
	if session.SaveQuick():
		status("saved %s (quick)" % session.QuickSavePath().replace("\\", "/").get_file())
		_show_toast("已保存")
	else:
		status("save refused (not in a saveable state)")
		_show_toast("当前不可保存")


func _trigger_quick_load() -> void:
	var qs_path: String = str(session.QuickSavePath())
	if not FileAccess.file_exists(qs_path) and not FileAccess.file_exists(qs_path + ".bak"):
		status("no quicksave")
		_show_toast("暂无快速存档")
		return
	var prev_status_seq := _status_seq
	var loaded := session.LoadQuick()
	frames = session.Frames
	phase = session.Phase
	_clear_empirical_tap()
	if vm.Faulted:
		status("load faulted")
		_show_toast("读档失败")
		report_fault(vm.FaultReason)
	elif loaded:
		if overlays != null:
			overlays.close_non_fault_modals()
		status("loaded %s (quick)" % qs_path.replace("\\", "/").get_file())
		_show_load_result_toast("已读档")
	elif str(session.LastLoadStatus) == "not_found":
		status("no quicksave")
		_show_toast("暂无快速存档")
	else:
		# Keep the detailed C# failure status line when LoadGameFrom already emitted it.
		var core_logged := _status_seq > prev_status_seq and not _status_lines.is_empty() \
			and (_status_lines[-1].begins_with("load:") or _status_lines[-1].begins_with("load failed"))
		if not core_logged:
			var err_detail: String = str(session.LastLoadError)
			var status_kind: String = str(session.LastLoadStatus)
			if not err_detail.is_empty():
				status("load failed (%s): %s" % [status_kind, err_detail])
			elif not status_kind.is_empty() and status_kind != "ok":
				status("load failed (%s)" % status_kind)
			else:
				status("load failed")
		_show_toast("读档失败")


func _save_load_ui_active() -> bool:
	if session == null or stage == null:
		return false
	return session.HasCommonEvent(131) and _system_ui_visible()


func _save_load_hit_slot(pointer: Vector2) -> int:
	if stage == null:
		return -1
	var slots := [12050, 12070, 12090, 12110]
	for idx in slots.size():
		var rect := stage.picture_rect(slots[idx])
		if rect.size.x > 0.0 and rect.size.y > 0.0 and rect.has_point(pointer):
			return idx
	return -1


func _save_load_hit_arrow(pointer: Vector2) -> int:
	if stage == null:
		return 0
	if stage.is_picture_visible(12004) and stage.picture_rect(12004).has_point(pointer):
		return -1
	if stage.is_picture_visible(12005) and stage.picture_rect(12005).has_point(pointer):
		return 1
	return 0


func _sync_save_arrow_hover(save_ui: bool) -> void:
	var want := 0
	if save_ui and not _modal_window_open() and router != null and router.mouse_seen and not router.touch_mode:
		var dir := _save_load_hit_arrow(router.hover_position)
		want = 12004 if dir < 0 else (12005 if dir > 0 else 0)
	if _save_arrow_hover_slot == want:
		return
	_save_arrow_hover_slot = want
	if stage != null:
		stage.set_save_arrow_hover(want)
	if not _is_headless() and is_desktop_platform():
		DisplayServer.cursor_set_shape(DisplayServer.CURSOR_POINTING_HAND if want != 0 else DisplayServer.CURSOR_ARROW)


func _trigger_save_page_turn(direction: int) -> void:
	# Clear pointer latches before queuing wheel pulse because clear_pointer_latches() resets it.
	if router != null:
		router.clear_pointer_latches()
		router.clear_click_latch()
		router.suppress_action_until_release()
	if vm != null:
		vm.SetPointerHeld(false)
	_sync_packed_key_state()
	if router == null or session == null or direction == 0:
		return
	var cur_page: int = maxi(0, int(session.GetCommonEventSelf(131, 11)))
	var total_pages: int = int(session.GetCommonEventSelf(131, 26))
	if total_pages <= 0:
		total_pages = 8
	if (direction < 0 and cur_page > 0) or (direction > 0 and cur_page < total_pages - 1):
		router.trigger_wheel_pulse(direction)


func _save_load_hit_interactive(pointer: Vector2) -> bool:
	if _save_load_hit_slot(pointer) >= 0:
		return true
	if _save_load_hit_arrow(pointer) != 0:
		return true
	if overlays != null and overlays.save_page_bar_rect().has_point(pointer):
		return true
	return false


func _choice_contains_point(point: Vector2) -> bool:
	if choice == null or not choice.is_open:
		return false
	return choice.hits_any_row(point)


func _clear_empirical_tap() -> void:
	_empirical_blank.clear()


func _mark_empirical_tap_dirty() -> void:
	_empirical_blank.mark_dirty()


func _update_empirical_tap_after_frame() -> void:
	_empirical_blank.update_after_frame(
		stage,
		phase,
		session,
		_modal_window_open(),
		overlays != null and overlays.drawer_open(),
		_save_load_ui_active(),
		message,
		choice
	)


func _empirical_screen_supports_blank_cancel() -> bool:
	if faulted or _modal_release_guard or _modal_window_open() or (overlays != null and overlays.drawer_open()):
		return false
	if choice != null and choice.is_open:
		if not choice.is_offscreen_parked() or not choice.override_rects.is_empty():
			return false
		if not choice.allow_cancel:
			return false
	if message != null and message.is_open():
		return false
	if _save_load_ui_active():
		return false
	if vm != null and vm.GetVar(340) == 1 and (vm.GetVar(350) != 0 or not _battle_action_buttons_visible()):
		return false
	if session != null and (int(session.BasicAllDeny) & 2) != 0:
		return false
	return true


## Deterministic blank-space check: only open non-parked ChoiceWindow exteriors and blank Save UI areas.
func is_touch_blank_space(point: Vector2) -> bool:
	if faulted or _modal_window_open() or (overlays != null and overlays.drawer_open()):
		return false
	if choice != null and choice.is_open:
		if choice.is_offscreen_parked() and choice.override_rects.is_empty():
			return false
		if session != null and (int(session.BasicAllDeny) & 2) != 0:
			return false
		return choice.allow_cancel and not _choice_contains_point(point)
	if _save_load_ui_active():
		if session != null and (int(session.BasicAllDeny) & 2) != 0:
			return false
		return not _save_load_hit_interactive(point)
	return false


func record_touch_action_tap(point: Vector2) -> bool:
	_clear_empirical_tap()
	if not _empirical_screen_supports_blank_cancel():
		return false
	if stage != null and stage.has_interactive_hit(point):
		return false
	_empirical_blank.record(phase, session, stage)
	return true


func is_empirical_blank_double_tap(point: Vector2) -> bool:
	if not _empirical_screen_supports_blank_cancel():
		return false
	return _empirical_blank.verify(point, phase, session, stage)


func _maybe_handle_save_ui_action(is_pointer: bool) -> bool:
	if not _save_load_ui_active():
		return false
	if is_pointer:
		if overlays != null and overlays.save_page_bar_rect().has_point(router.hover_position):
			return true
		var arrow_dir := _save_load_hit_arrow(router.hover_position)
		if arrow_dir != 0:
			_trigger_save_page_turn(arrow_dir)
			return true
		if not _save_load_hit_interactive(router.hover_position):
			if (int(session.BasicAllDeny) & 2) == 0:
				router.trigger_cancel_pulse(router.last_input_source)
			return true
	var is_load_mode: bool = (phase == "title") or (int(session.GetSaveSlotMode()) != 0)
	var per_page: int = int(session.GetCommonEventSelf(131, 27))
	if per_page <= 0:
		per_page = 4
	var row: int = _save_load_hit_slot(router.hover_position) if is_pointer else int(session.GetCommonEventSelf(131, 10))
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
	_sync_packed_key_state()
	if is_load_mode and not slot_exists:
		return true
	if overlays != null:
		overlays.open_save_confirm(slot, router.hover_position, is_pointer, slot_exists, is_load_mode, phase == "title")
	if slot_exists:
		_prefetch_save_slot_assets(slot)
	return true


func _prefetch_save_slot_assets(slot: int) -> void:
	_save_slot_prefetch_queue.clear()
	if session != null and session.has_method("WarmMapTilesAsync"):
		var tiles_path := AppPaths.package_root().path_join("game_data/map_tiles.json").simplify_path()
		session.call("WarmMapTilesAsync", tiles_path)
	if assets == null or session == null or not session.has_method("GetCachedSlotPrefetchAssets"):
		return
	var info: Variant = session.call("GetCachedSlotPrefetchAssets", slot)
	if not (info is Dictionary):
		return
	var pics: Variant = (info as Dictionary).get("pictures", [])
	if pics is PackedStringArray or pics is Array:
		for raw_path in pics:
			var p := str(raw_path)
			if p.is_empty() or assets.has_cached(p, "texture"):
				continue
			_save_slot_prefetch_queue.append(p)
	if assets.has_method("prefetch_audio_async"):
		var auds: Variant = (info as Dictionary).get("audio", [])
		if auds is PackedStringArray or auds is Array:
			for raw_aud in auds:
				var ap := str(raw_aud)
				if not ap.is_empty():
					assets.prefetch_audio_async(ap)
	_pump_save_slot_prefetch()


func _pump_save_slot_prefetch() -> void:
	if assets == null:
		_save_slot_prefetch_queue.clear()
		return
	if overlays != null and not overlays.save_confirm_open():
		if not _save_slot_prefetch_queue.is_empty():
			_save_slot_prefetch_queue.clear()
		return
	if assets.has_method("commit_ready_prefetches"):
		assets.call("commit_ready_prefetches", 4)
	if _save_slot_prefetch_queue.is_empty():
		return
	var dispatched := 0
	var has_cap_check := assets.has_method("can_accept_prefetch")
	while not _save_slot_prefetch_queue.is_empty() and dispatched < 4:
		var path := _save_slot_prefetch_queue[0]
		if assets.has_cached(path, "texture"):
			_save_slot_prefetch_queue.remove_at(0)
			continue
		if has_cap_check and not bool(assets.call("can_accept_prefetch")):
			break
		_save_slot_prefetch_queue.remove_at(0)
		assets.prefetch_texture_async(path)
		dispatched += 1


func _on_save_slot_save_requested(slot: int, _pointer_pos: Vector2, _is_pointer: bool) -> void:
	var ok: bool = bool(session.SaveGameToSlot(slot, false))
	frames = session.Frames
	phase = session.Phase
	_arm_modal_release_guard()
	if ok:
		var thumb_logical := "Save/save%d.jpg" % slot
		_handle_save_thumbnail_request(0, thumb_logical, slot)
		_invalidate_slot_thumbnails(slot)
		session.RefreshSaveUiForSlot(slot)
		_show_toast("已保存至存档槽 %02d" % slot)
	else:
		_show_toast("保存失败")


func _on_save_slot_load_requested(slot: int) -> void:
	_arm_modal_release_guard()
	var loaded: bool = bool(session.LoadGameFrom(session.SlotSavePath(slot)))
	frames = session.Frames
	phase = session.Phase
	_clear_empirical_tap()
	if vm.Faulted:
		_show_toast("读档失败")
		report_fault(vm.FaultReason)
	elif loaded:
		_show_load_result_toast("已读取存档槽 %02d" % slot)
	else:
		_show_toast("读档失败")


func _on_save_slot_delete_requested(slot: int) -> void:
	_arm_modal_release_guard()
	if phase != "title" or slot <= 0 or session == null or faulted:
		return
	flush_pending_thumbnail_tasks()
	var deleted: bool = bool(session.DeleteSlot(slot, true))
	_invalidate_slot_thumbnails(slot)
	if deleted:
		_show_toast("已删除存档槽 %02d" % slot)
		status("deleted save slot %02d" % slot)
	else:
		_show_toast("删除存档失败")


func _show_load_result_toast(default_msg: String) -> void:
	var raw_warn: Variant = session.get("LastLoadWarning") if session != null else null
	var warn := "" if raw_warn == null else str(raw_warn)
	var from_backup := session != null and bool(session.LoadedFromBackup)
	if not warn.is_empty():
		# Preserve the 4500ms downgrade warning emitted by _on_load_completed() instead of overwriting it.
		if from_backup:
			_show_toast("主存档已损坏，已自动从上一代备份恢复；%s" % warn, 4500)
		return
	if from_backup:
		_show_toast("主存档已损坏，已自动从上一代备份恢复")
	else:
		_show_toast(default_msg)


func _on_quit_confirmed() -> void:
	if is_ios_platform():
		return
	_save_display_settings()
	if flight_recorder != null:
		flight_recorder.record_clean_exit(assets)
	get_tree().quit()


## 7-level priority router for Android/system back requests.
func handle_back_request() -> String:
	if _is_boot_splash_blocking():
		return "boot_splash_ignored"
	if router != null and router.should_dedup_system_go_back():
		return "joy_cancel_dedup"
	if phase == "failed" or (faulted and overlays != null and overlays.fault_modal_visible()):
		if flight_recorder != null:
			flight_recorder.record_clean_exit(assets)
		if not is_ios_platform() and not _is_headless():
			get_tree().quit()
		return "fault_quit"
	if faulted and overlays != null and not overlays.fault_modal_visible():
		overlays.show_fault_modal(_failure_reason(), _has_any_recovery_save())
		return "fault_modal_reopened"
	if phase == "bootstrap":
		return "bootstrap_ignored"
	if phase == "setup":
		return "setup_ignored"
	if _ui_hidden_for_cg:
		set_ui_hidden_for_cg(false)
		_arm_modal_release_guard()
		return "cg_ui_restored"
	if overlays != null and overlays.is_modal_open():
		var was_drawer := overlays.drawer_open()
		if overlays.close_topmost_modal():
			_arm_modal_release_guard()
		return "drawer_closed" if was_drawer else "modal_closed"
	if _save_load_ui_active():
		if session != null and (int(session.BasicAllDeny) & 2) != 0:
			return "save_ui_cancel_blocked"
		if router != null:
			router.trigger_cancel_pulse("touch")
		return "submenu_cancel"
	if choice != null and choice.is_open and phase != "title":
		if not choice.allow_cancel or (session != null and (int(session.BasicAllDeny) & 2) != 0):
			return "choice_cancel_blocked"
		if router != null:
			router.trigger_cancel_pulse("touch")
		return "submenu_cancel"
	if session != null and phase != "title" and (int(session.BasicAllDeny) & 2) == 0 \
			and (session.HasCommonEvent(245) or session.HasCommonEvent(251) or session.HasCommonEvent(310)):
		if router != null:
			router.trigger_cancel_pulse("touch")
		return "submenu_cancel"
	if phase == "title":
		if not is_ios_platform() and overlays != null:
			overlays.open_quit_confirm()
		return "title_quit_confirm"
	request_return_to_title()
	return "in_game_title_confirm"

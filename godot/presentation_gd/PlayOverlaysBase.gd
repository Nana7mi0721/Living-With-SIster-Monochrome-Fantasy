class_name PlayOverlaysBase
extends Control
## Front-end overlays attached to GameRoot: Toast, Fault Modal, F9 Backlog,
## F12 Return-to-Title Confirm, Save Overwrite Confirm, Quit Confirm, Save Transfer,
## Mobile Quick Drawer, and F2/F3 HUDs.

signal backlog_closed
signal drawer_closed
signal title_confirmed
signal title_cancelled
signal fault_export_requested
signal fault_recover_requested
signal fault_restart_requested
signal fault_modal_closed
signal save_overwrite_confirmed(slot: int, pointer_pos: Vector2, is_pointer: bool)
signal save_load_confirmed(slot: int)
signal save_delete_confirmed(slot: int)
signal save_overwrite_cancelled
signal quit_confirmed
signal quit_cancelled
signal save_transfer_closed
signal save_transfer_imported(count: int)
signal import_batch_acknowledged(batch_id: String)
signal save_page_return_title_requested
signal save_page_transfer_requested
signal save_page_quick_save_requested
signal save_page_quick_load_requested
signal drawer_action_requested(action: String)
signal mod_manager_closed
signal mods_reload_requested
signal mods_save_and_reload_requested
signal mod_imported(mod_name: String, has_scripts: bool)
signal bg_resume_continue_requested
signal bg_resume_dismiss_requested
signal audio_settings_closed
signal audio_mix_changed(bgm_level: int, bgs_level: int, se_level: int, muted: bool)
signal audio_master_level_changed(step: int)
signal settings_closed
signal settings_fps_selected(fps: int)
signal settings_scale_mode_selected(mode_idx: int)
signal settings_low_power_toggled(enabled: bool)
signal settings_touch_double_tap_toggled(enabled: bool)
signal settings_auto_read_speed_selected(speed_idx: int)
signal settings_gamepad_swap_selected(swapped: bool)
signal settings_gamepad_sensitivity_selected(sens: float)
signal settings_tab_reset_requested(tab: String)
signal auto_badge_speed_requested
signal auto_badge_disable_requested

const _SaveTransferArchive := preload("res://presentation_gd/SaveTransferArchive.gd")
const _BaseCrashFlightRecorder := preload("res://presentation_gd/CrashFlightRecorder.gd")
const _QrCodeGenerator := preload("res://presentation_gd/QrCodeGenerator.gd")
const _IosFilePickerBridge := preload("res://presentation/IosFilePickerBridge.cs")
const _LanSaveUploadServer := preload("res://presentation/LanSaveUploadServer.cs")
const _LanPeerDiscovery := preload("res://presentation/LanPeerDiscovery.cs")
const _LanPeerClient := preload("res://presentation/LanPeerClient.cs")

const BACKLOG_LIMIT := 200
const BACKLOG_LINE_STEP := 24
const MILESTONE_VARS := [40, 42, 44, 53, 503, 531, 550]
const SAVE_ARCHIVE_MAX_BYTES := 256 * 1024 * 1024
const SAVE_ARCHIVE_MAX_ENTRIES := 256
const SAVE_ARCHIVE_MAX_ENTRY_BYTES := 32 * 1024 * 1024
const MAX_VISIBLE_SAVE_SLOTS := 32
const IMPORT_SLOT_PAGE_SIZE := 8
const IMPORT_SLOT_PAGE_COUNT := 4
const TOUCH_SCROLL_DRAG_THRESHOLD_PX := 12.0
const URI_COPY_CHUNK_BYTES := 1024 * 1024
const MOBILE_HINTS_PATH := "user://mobile_hints.cfg"
const JOY_TOAST_DURATION_MS := 2200
const JOY_TOAST_DEBOUNCE_MS := 1500
const FAULT_MODAL_Z_INDEX := 200

var _toast_label: Label
var _toast_action_btn: Button
var _toast_action_cb: Callable = Callable()
var _toast_until := 0
var _joy_toast_root: PanelContainer
var _joy_toast_label: Label
var _joy_toast_until_ms := 0
var _joy_toast_last_device := ""
var _joy_toast_last_ms := -1
var _joy_toast_show_count := 0
var _gamepad_swap_confirm_cancel := false
var _safe_insets := {"left": 0.0, "top": 0.0, "right": 0.0, "bottom": 0.0}

var _backlog: Array[String] = []
var _backlog_root: Control
var _backlog_panel: PanelContainer
var _backlog_header: Label
var _backlog_label: Label
var _backlog_scroll: ScrollContainer
var _backlog_close_btn: Button
var _backlog_open := false

var _title_confirm_root: Control
var _title_confirm_open := false
var _title_cancel_button: Button

var _save_confirm_root: Control
var _save_confirm_title: Label
var _save_confirm_label: Label
var _save_confirm_save_btn: Button
var _save_confirm_load_btn: Button
var _save_confirm_cancel: Button
var _save_confirm_delete_btn: Button
var _save_confirm_open := false
var _save_confirm_slot := 0
var _save_confirm_pos := Vector2.ZERO
var _save_confirm_is_pointer := false
var _save_confirm_slot_exists := true
var _save_confirm_is_load_mode := false
var _save_confirm_in_title := false
var _save_delete_confirm_root: Control
var _save_delete_confirm_label: Label
var _save_delete_confirm_cancel_btn: Button
var _save_delete_confirm_ok_btn: Button
var _save_delete_confirm_open := false

var _quit_confirm_root: Control
var _quit_confirm_cancel: Button
var _quit_confirm_open := false

var _save_bar_root: PanelContainer
var _save_bar_button: Button
var _save_bar_quicksave_btn: Button
var _save_bar_quickload_btn: Button
var _save_bar_in_title := false
var _save_bar_state_valid := false
var _save_bar_last_visible := false
var _save_bar_last_in_title := false
var _save_bar_last_can_quick := false

var _transfer_root: Control
var _transfer_title: Label
var _transfer_status: Label
var _transfer_list: Label
var _transfer_import_btn: Button
var _transfer_export_btn: Button
var _transfer_lan_qr_btn: Button
var _transfer_close_btn: Button
var _transfer_main_view: VBoxContainer
var _transfer_lan_qr_view: VBoxContainer
var _lan_qr_texture_rect: TextureRect
var _lan_guide_label: Label
var _lan_url_label: Label
var _lan_token_label: Label
var _lan_nic_label: Label
var _lan_copy_btn: Button
var _lan_switch_nic_btn: Button
var _lan_retry_btn: Button
var _lan_back_btn: Button
var _lan_peer_code_input: LineEdit
var _lan_peers_scroll: ScrollContainer
var _lan_peers_box: VBoxContainer
var _lan_rescan_btn: Button
var _transfer_batch_view: VBoxContainer
var _transfer_batch_info: Label
var _transfer_batch_warn: Label
var _transfer_batch_confirm_btn: Button
var _transfer_batch_cancel_btn: Button
var _transfer_slot_pick_view: VBoxContainer
var _transfer_slot_pick_info: Label
var _transfer_slot_page_lbl: Label
var _transfer_slot_prev_btn: Button
var _transfer_slot_next_btn: Button
var _transfer_slot_list_box: VBoxContainer
var _transfer_slot_scroll: ScrollContainer
var _transfer_slot_confirm_btn: Button
var _transfer_slot_cancel_btn: Button
var _transfer_export_step1_view: VBoxContainer
var _transfer_export_all_btn: Button
var _transfer_export_slot_list: VBoxContainer
var _transfer_export_slot_scroll: ScrollContainer
var _transfer_list_scroll: ScrollContainer
var _transfer_batch_scroll: ScrollContainer
var _transfer_export_step2_view: VBoxContainer
var _transfer_export_scope_lbl: Label
var _transfer_export_fmt_col: VBoxContainer
var _transfer_fmt_steam_btn: Button
var _transfer_fmt_dlsite_btn: Button
var _transfer_fmt_hbox_btn: Button
var _transfer_fmt_r24_wsv_btn: Button
var _transfer_fmt_r24_z1_btn: Button
var _transfer_fmt_r24_b1_btn: Button
var _transfer_fmt_native_btn: Button
var _transfer_android_export_box: VBoxContainer
var _transfer_android_export_label: Label
var _transfer_android_share_btn: Button
var _transfer_android_local_btn: Button
var _transfer_android_fallback_hint: Label
var _transfer_open := false
var _transfer_view := "main"
var _transfer_save_dir := ""
var _transfer_session: Object = null
var _transfer_selected_slot := 1
var _transfer_slot_page := 0
var _transfer_existing_slots_cache: Dictionary = {}
var _export_scope := "all"
var _export_slot := 1
var _export_format_id := "steam.wolf"
var _pending_android_export_name := ""
var _pending_android_export_filters: PackedStringArray = PackedStringArray()
var _android_export_temp_dir := ""
var _android_retired_export_dirs: Array[String] = []
var _android_retired_export_tokens: Array[Dictionary] = []
var _android_export_seq: int = 0
var _android_export_token: int = 0
var _android_export_in_flight := false
var _android_export_kind := "save"
var _pending_import_path := ""
var _pending_import_is_temp := false
var _pending_orig_leaf := ""
var _pending_import_info: Dictionary = {}
var _pending_import_batch_id := ""
var _pending_import_source := ""
var _pending_multi_items: Array[Dictionary] = []
var _file_dialog: FileDialog
var _file_dialog_mode := ""
var _ios_picker: Object = null
var _ios_lan_bridge: Object = null
var _ios_lan_bridge_override: Object = null
var _ios_picker_mode := ""
var _ios_picker_last_error := ""
var _ios_export_temp_dir := ""
var _ios_feature_override: int = -1
var _android_feature_override: int = -1
var _native_file_dialog_override: int = -1
var _android_importer_override: Object = null
var _lan_server: Object = null
var _lan_server_active := false
var _lan_peer_discovery: Object = null
var _lan_discovery_active := false
var _lan_peer_client: Object = null
var _lan_pull_in_flight := false
var _lan_mode := "save"
var _lan_return_to_mods := false
var _lan_peers_title_label: Label
var _lan_last_peers: Array = []
var _lan_selected_peer: Dictionary = {}
var _lan_selected_peer_mods: Array = []
var _lan_selected_peer_code := ""
var _lan_peers_last_poll_ms := 0
var _lan_last_peers_sig := ""
var _lan_current_token := ""
var _lan_android_monitoring := false
var _lan_urls: PackedStringArray = PackedStringArray()
var _lan_url_index := 0
var _lan_ip_labels: Dictionary = {}
var _lan_staging_root_override := ""
var _touch_scroll_target: ScrollContainer = null
var _touch_scroll_finger: int = -1
var _touch_scroll_start_y: float = 0.0
var _touch_scroll_last_y: float = 0.0
var _touch_scroll_dragging := false
const MODAL_SLIDER_TOUCH_PAD_Y := 10.0
const MODAL_TWO_FINGER_CANCEL_MAX_MOVE_PX := 36.0
const MODAL_DOUBLE_TAP_WINDOW_MS := 320
const MODAL_DOUBLE_TAP_MAX_DIST_PX := 48.0
const MODAL_INTERACTIVE_PAD_PX := 4.0
var _touch_slider_target: HSlider = null
var _touch_slider_finger: int = -1
var _modal_touch_points: Dictionary = {}
var _modal_two_finger_active := false
var _modal_two_finger_invalid := false
var _modal_last_blank_tap_ms: int = -10000
var _modal_last_blank_tap_pos := Vector2.ZERO

var _drawer_root: Control
var _drawer_panel: PanelContainer
var _drawer_scroll: ScrollContainer
var _drawer_tab: Button
var _drawer_gameplay_box: VBoxContainer
var _drawer_thumb_grid: GridContainer
var _drawer_auto_row: HBoxContainer
var _drawer_backlog_btn: Button
var _drawer_auto_read_btn: Button
var _drawer_auto_speed_btn: Button
var _drawer_hide_ui_btn: Button
var _drawer_transfer_btn: Button
var _drawer_mods_btn: Button
var _drawer_settings_btn: Button
var _drawer_title_btn: Button
var _drawer_quicksave_btn: Button
var _drawer_quickload_btn: Button
var _drawer_close_btn: Button
var _auto_badge_root: PanelContainer
var _auto_badge_label: Label
var _auto_badge_active := false
var _auto_badge_speed_label := "中"
var _drawer_open := false
var _touch_ui_enabled := false
var _drawer_tab_context := "hidden"
var _drawer_state_valid := false
var _drawer_last_in_title := false
var _drawer_last_can_quick := false
var _drawer_last_perf_label := ""
var _drawer_last_low_power_label := ""
var _drawer_last_scale_label := ""
var _drawer_last_tab_context := ""
var _drawer_last_touch_ui_enabled := false
var _drawer_last_open := false
var _drawer_last_modal_open := false
var _drawer_last_auto_read_enabled := false
var _drawer_last_auto_speed_label := ""
var _drawer_last_gamepad_swap := false
var _drawer_last_gamepad_sens_label := ""
var _drawer_gesture_card: PanelContainer
var _drawer_gesture_dismissed := false
var _mobile_hints_path := MOBILE_HINTS_PATH
var _mobile_hints_loaded := false

var _fault_root: Control
var _fault_reason: Label
var _fault_hint: Label
var _fault_recover_button: Button
var _fault_close_button: Button
var _diagnostics_path := ""

var _stats_root: PanelContainer
var _stats_label: Label
var _stats_open := false

var _debug_root: PanelContainer
var _debug_label: Label
var _debug_open := false

var _mods_root: Control
var _mods_list_box: VBoxContainer
var _mods_scroll: ScrollContainer
var _mods_summary_label: Label
var _mods_status_label: Label
var _mods_close_btn: Button
var _mods_open := false
var _mods_dir := ""
var _mods_bridge: Object = null
var _mods_dirty := false
var _mods_safe_boot_triggered := false
var _mods_safe_boot_manual := false
var _mods_picker_active := false
var _mods_in_gameplay := false
var _mods_confirm_root: Control
var _mods_confirm_body_label: Label
var _mods_confirm_save_reload_btn: Button
var _mods_confirm_ok_btn: Button
var _mods_confirm_cancel_btn: Button
var _mods_confirm_open := false
var _mods_confirm_kind := ""
var _mods_confirm_mod_id := ""
var _mods_confirm_mod_name := ""
var _pending_picker_owner := ""
var _safe_boot_root: Control
var _safe_boot_body_label: Label
var _safe_boot_ok_btn: Button
var _safe_boot_open := false
var _centered_modal_shells: Array[Dictionary] = []
var _bg_resume_banner: PanelContainer
var _bg_resume_continue_btn: Button
var _bg_resume_dismiss_btn: Button
var _bg_resume_banner_visible := false
var _cg_ui_hidden := false

var _audio_root: Control
var _audio_open := false
var _audio_syncing := false
var _audio_master_label: Label
var _audio_master_slider: HSlider
var _audio_master_value_label: Label
var _audio_master_step := 5
var _audio_sliders: Array[HSlider] = []
var _audio_level_labels: Array[Label] = []
var _audio_mute_btn: Button
var _audio_close_btn: Button
var _audio_levels: Array[int] = [10, 10, 10]
var _audio_muted := false

var _settings_root: Control
var _settings_panel: PanelContainer
var _settings_scroll: ScrollContainer
var _settings_open := false
var _settings_active_tab := "display"
var _settings_tab_buttons: Dictionary = {}
var _settings_tab_containers: Dictionary = {}
var _settings_reset_btn: Button
var _settings_close_btn: Button
var _settings_refresh_subtitle: Label
var _settings_fps_row: HBoxContainer
var _settings_fps_buttons: Dictionary = {}
var _settings_fps_tiers_cache: Array[int] = []
var _settings_scale_buttons: Array[Button] = []
var _settings_low_power_btn: Button
var _settings_touch_double_tap_btn: Button
var _settings_auto_speed_buttons: Array[Button] = []
var _settings_gesture_toggle_btn: Button
var _settings_gamepad_toggle_btn: Button
var _settings_gamepad_body: VBoxContainer
var _settings_gamepad_expanded := false
var _settings_gamepad_user_toggled := false
var _settings_gamepad_swap_buttons: Array[Button] = []
var _settings_gamepad_sens_buttons: Array[Button] = []
var _settings_status_label: Label
var _settings_snapshot: Dictionary = {}


func _init() -> void:
	name = "PlayOverlays"
	mouse_filter = Control.MOUSE_FILTER_IGNORE
	set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
	z_index = 95
	var ui_theme := Theme.new()
	ui_theme.default_font = UiSkin.system_ui_font()
	theme = ui_theme
	_build_toast()
	_build_title_confirm()


func _build_toast() -> void:
	_toast_label = Label.new()
	_toast_label.name = "Toast"
	_toast_label.position = Vector2(112, 64)
	_toast_label.size = Vector2(800, 44)
	_toast_label.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	_toast_label.vertical_alignment = VERTICAL_ALIGNMENT_CENTER
	_toast_label.add_theme_font_override("font", UiSkin.system_ui_font())
	_toast_label.add_theme_font_size_override("font_size", 18)
	_toast_label.add_theme_color_override("font_color", Color(1, 0.94, 0.75))
	_toast_label.add_theme_color_override("font_outline_color", Color(0, 0, 0, 0.9))
	_toast_label.add_theme_constant_override("outline_size", 4)
	_toast_label.mouse_filter = Control.MOUSE_FILTER_IGNORE
	_toast_label.focus_mode = Control.FOCUS_NONE
	_toast_label.z_index = 95
	_toast_label.visible = false
	add_child(_toast_label)

	_toast_action_btn = Button.new()
	_toast_action_btn.name = "ToastActionButton"
	_toast_action_btn.position = Vector2(432, 106)
	_toast_action_btn.size = Vector2(160, 32)
	_toast_action_btn.z_index = 96
	_toast_action_btn.visible = false
	_toast_action_btn.add_theme_font_override("font", UiSkin.system_ui_bold_font())
	_toast_action_btn.add_theme_font_size_override("font_size", 14)
	_toast_action_btn.pressed.connect(func() -> void:
		var cb := _toast_action_cb
		_toast_action_cb = Callable()
		if _toast_action_btn != null:
			_toast_action_btn.visible = false
		if cb.is_valid():
			cb.call()
	)
	add_child(_toast_action_btn)


func show_toast(text: String, duration_ms: int = 1500) -> void:
	if _toast_label == null:
		return
	_toast_label.text = text
	_toast_label.visible = not _cg_ui_hidden
	_toast_action_cb = Callable()
	if _toast_action_btn != null:
		_toast_action_btn.visible = false
	_toast_until = Time.get_ticks_msec() + maxi(1500, duration_ms)


func show_toast_with_action(text: String, action_label: String, callback: Callable, duration_ms: int = 5000) -> void:
	if _toast_label == null:
		return
	_toast_label.text = text
	_toast_label.visible = not _cg_ui_hidden
	_toast_until = Time.get_ticks_msec() + maxi(1500, duration_ms)
	if _toast_action_btn != null and not action_label.is_empty() and callback.is_valid():
		_toast_action_btn.text = action_label
		_toast_action_cb = callback
		_toast_action_btn.position = Vector2(432.0, _toast_label.position.y + 42.0)
		_toast_action_btn.visible = not _cg_ui_hidden
	else:
		_toast_action_cb = Callable()
		if _toast_action_btn != null:
			_toast_action_btn.visible = false


func _build_joy_toast() -> void:
	if _joy_toast_root != null:
		return
	_joy_toast_root = PanelContainer.new()
	_joy_toast_root.name = "JoypadToast"
	_joy_toast_root.z_index = 97
	_joy_toast_root.mouse_filter = Control.MOUSE_FILTER_IGNORE
	_joy_toast_root.focus_mode = Control.FOCUS_NONE
	_joy_toast_root.visible = false
	var pill := StyleBoxFlat.new()
	pill.bg_color = Color(0.08, 0.10, 0.14, 0.88)
	pill.border_color = Color(0.62, 0.78, 0.96, 0.85)
	pill.set_border_width_all(1)
	pill.set_corner_radius_all(10)
	pill.content_margin_left = 14.0
	pill.content_margin_right = 14.0
	pill.content_margin_top = 5.0
	pill.content_margin_bottom = 5.0
	_joy_toast_root.add_theme_stylebox_override("panel", pill)
	add_child(_joy_toast_root)

	_joy_toast_label = Label.new()
	_joy_toast_label.mouse_filter = Control.MOUSE_FILTER_IGNORE
	_joy_toast_label.focus_mode = Control.FOCUS_NONE
	_joy_toast_label.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	_joy_toast_label.vertical_alignment = VERTICAL_ALIGNMENT_CENTER
	_joy_toast_label.add_theme_font_override("font", UiSkin.system_ui_font())
	_joy_toast_label.add_theme_font_size_override("font_size", 14)
	_joy_toast_label.add_theme_color_override("font_color", Color(0.94, 0.96, 1.0, 0.98))
	_joy_toast_root.add_child(_joy_toast_label)
	_layout_joy_toast()


func _layout_joy_toast() -> void:
	if _joy_toast_root == null:
		return
	var left_inset := float(_safe_insets.get("left", 0.0))
	var right_inset := float(_safe_insets.get("right", 0.0))
	var top_inset := float(_safe_insets.get("top", 0.0))
	var avail_w := 1024.0 - left_inset - right_inset
	var pill_w := clampf(_joy_toast_root.get_combined_minimum_size().x, 180.0, minf(480.0, avail_w - 32.0))
	var pill_h := maxf(30.0, _joy_toast_root.get_combined_minimum_size().y)
	var x := left_inset + (avail_w - pill_w) * 0.5
	_joy_toast_root.position = Vector2(x, 14.0 + top_inset)
	_joy_toast_root.size = Vector2(pill_w, pill_h)


func show_joypad_toast(connected: bool, device_name: String, now_ms: int = -1) -> void:
	_build_joy_toast()
	var clean_name := device_name.strip_edges()
	if clean_name.is_empty():
		clean_name = "手柄"
	elif clean_name.length() > 28:
		clean_name = clean_name.left(27) + "…"
	var now := now_ms if now_ms >= 0 else Time.get_ticks_msec()
	var is_same_device_jitter := clean_name == _joy_toast_last_device \
		and _joy_toast_last_ms >= 0 \
		and (now - _joy_toast_last_ms) >= 0 \
		and (now - _joy_toast_last_ms) < JOY_TOAST_DEBOUNCE_MS
	if not is_same_device_jitter:
		_joy_toast_show_count += 1
	_joy_toast_last_device = clean_name
	_joy_toast_last_ms = now
	_joy_toast_until_ms = now + JOY_TOAST_DURATION_MS
	if _joy_toast_label != null:
		_joy_toast_label.text = ("手柄已连接：%s" if connected else "手柄已断开：%s") % clean_name
	if _joy_toast_root != null:
		_joy_toast_root.visible = not _cg_ui_hidden
		_joy_toast_root.reset_size()
		_layout_joy_toast()


func joypad_toast_visible() -> bool:
	return _joy_toast_root != null and _joy_toast_root.visible


func joypad_toast_text() -> String:
	return _joy_toast_label.text if _joy_toast_label != null else ""


func joypad_toast_node() -> Control:
	return _joy_toast_root


func joypad_toast_show_count() -> int:
	return _joy_toast_show_count


func tick_toast(now_ms: int = -1) -> void:
	var now := now_ms if now_ms >= 0 else Time.get_ticks_msec()
	if _toast_label != null and _toast_label.visible and now >= _toast_until:
		_toast_label.visible = false
		_toast_action_cb = Callable()
		if _toast_action_btn != null:
			_toast_action_btn.visible = false
	if _joy_toast_root != null and _joy_toast_root.visible and now >= _joy_toast_until_ms:
		_joy_toast_root.visible = false


func is_toast_active() -> bool:
	return (_toast_label != null and _toast_label.visible) or (_joy_toast_root != null and _joy_toast_root.visible)


func toast_action_button_visible() -> bool:
	return _toast_action_btn != null and _toast_action_btn.visible


# Background Survival Resume Banner (Title Screen).

func _build_bg_resume_banner() -> void:
	if _bg_resume_banner != null:
		return
	_bg_resume_banner = PanelContainer.new()
	_bg_resume_banner.name = "BgResumeBanner"
	_bg_resume_banner.z_index = 96
	_bg_resume_banner.mouse_filter = Control.MOUSE_FILTER_STOP
	var style := StyleBoxFlat.new()
	style.bg_color = Color(0.08, 0.11, 0.16, 0.92)
	style.border_color = Color(0.45, 0.65, 0.90, 0.88)
	style.set_border_width_all(1)
	style.set_corner_radius_all(8)
	style.set_content_margin_all(6)
	_bg_resume_banner.add_theme_stylebox_override("panel", style)
	var row := HBoxContainer.new()
	row.add_theme_constant_override("separation", 10)
	row.alignment = BoxContainer.ALIGNMENT_CENTER
	_bg_resume_banner.add_child(row)

	var lbl := Label.new()
	lbl.text = "检测到上次后台进度"
	lbl.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	lbl.vertical_alignment = VERTICAL_ALIGNMENT_CENTER
	lbl.add_theme_font_override("font", UiSkin.system_ui_bold_font())
	lbl.add_theme_font_size_override("font_size", 15)
	lbl.add_theme_color_override("font_color", Color(0.95, 0.97, 1.0, 1.0))
	row.add_child(lbl)

	var boxes := _modal_button_boxes()
	_bg_resume_continue_btn = Button.new()
	_bg_resume_continue_btn.text = "继续游玩"
	_style_modal_button(_bg_resume_continue_btn, boxes, Vector2(96, 28), 14)
	_bg_resume_continue_btn.pressed.connect(func() -> void:
		hide_bg_resume_banner()
		bg_resume_continue_requested.emit()
	)
	row.add_child(_bg_resume_continue_btn)

	_bg_resume_dismiss_btn = Button.new()
	_bg_resume_dismiss_btn.text = "忽略"
	_style_modal_button(_bg_resume_dismiss_btn, boxes, Vector2(68, 28), 14)
	_bg_resume_dismiss_btn.pressed.connect(func() -> void:
		hide_bg_resume_banner()
		bg_resume_dismiss_requested.emit()
	)
	row.add_child(_bg_resume_dismiss_btn)

	_bg_resume_banner.visible = false
	add_child(_bg_resume_banner)
	_layout_bg_resume_banner()


func _layout_bg_resume_banner() -> void:
	if _bg_resume_banner == null:
		return
	var left_inset := float(_safe_insets.get("left", 0.0))
	var right_inset := float(_safe_insets.get("right", 0.0))
	var top_inset := float(_safe_insets.get("top", 0.0))
	var avail_w := 1024.0 - left_inset - right_inset
	var banner_w := clampf(avail_w - 180.0, 380.0, 560.0)
	var banner_x := maxf(88.0 + left_inset, left_inset + (avail_w - banner_w) * 0.5)
	_bg_resume_banner.position = Vector2(banner_x, 10.0 + top_inset)
	_bg_resume_banner.size = Vector2(banner_w, 42.0)


func show_bg_resume_banner() -> void:
	_build_bg_resume_banner()
	_bg_resume_banner_visible = true
	_layout_bg_resume_banner()
	if _bg_resume_banner != null:
		_bg_resume_banner.visible = not is_modal_open() and not _cg_ui_hidden


func hide_bg_resume_banner() -> void:
	_bg_resume_banner_visible = false
	if _bg_resume_banner != null:
		_bg_resume_banner.visible = false


func sync_bg_resume_banner_visibility(allow_visible: bool) -> void:
	if _bg_resume_banner == null:
		return
	_bg_resume_banner.visible = _bg_resume_banner_visible and allow_visible and not is_modal_open() and not _cg_ui_hidden


func cg_ui_hidden() -> bool:
	return _cg_ui_hidden


## Hide/restore non-modal overlay HUDs, drawer tab, save bar, and transient toast for CG viewing.
func set_cg_ui_hidden(hidden: bool) -> void:
	if _cg_ui_hidden == hidden:
		return
	_cg_ui_hidden = hidden
	_drawer_state_valid = false
	_save_bar_state_valid = false
	_layout_drawer()
	if _save_bar_root != null and hidden:
		_save_bar_root.visible = false
	if _stats_root != null:
		_stats_root.visible = _stats_open and not hidden
	if _debug_root != null:
		_debug_root.visible = _debug_open and not hidden
	if _auto_badge_root != null:
		_auto_badge_root.visible = _auto_badge_active and not hidden
	if _bg_resume_banner != null and hidden:
		_bg_resume_banner.visible = false
	if hidden:
		if _toast_label != null:
			_toast_label.visible = false
		if _toast_action_btn != null:
			_toast_action_btn.visible = false
		if _joy_toast_root != null:
			_joy_toast_root.visible = false
	else:
		var now := Time.get_ticks_msec()
		if _toast_label != null and now < _toast_until and not _toast_label.text.is_empty():
			_toast_label.visible = true
			if _toast_action_btn != null and _toast_action_cb.is_valid():
				_toast_action_btn.visible = true
		if _joy_toast_root != null and now < _joy_toast_until_ms and _joy_toast_label != null and not _joy_toast_label.text.is_empty():
			_joy_toast_root.visible = true


func bg_resume_banner_visible() -> bool:
	return _bg_resume_banner != null and _bg_resume_banner.visible


func bg_resume_banner_rect() -> Rect2:
	if _bg_resume_banner == null or not _bg_resume_banner.visible:
		return Rect2()
	return Rect2(_bg_resume_banner.position, _bg_resume_banner.size)


# F9 Backlog.

func _build_backlog_overlay() -> void:
	var shell := _create_modal_shell("MessageBacklog", 120, 0.78, Vector2.ZERO, false, [14, 14, 14, 14], 8, [60, 40, 60, 40])
	_backlog_root = shell["root"]
	_backlog_panel = shell["panel"]
	var column: VBoxContainer = shell["column"]
	_layout_backlog_overlay()

	var header := Label.new()
	_backlog_header = header
	header.text = "消息回顾（最近 %d 条，只读；↑/↓ 或 W/S 行滚动，PageUp/PageDown 翻页）" % BACKLOG_LIMIT
	header.add_theme_font_override("font", UiSkin.system_ui_font())
	header.add_theme_font_size_override("font_size", 18)
	column.add_child(header)

	_backlog_scroll = ScrollContainer.new()
	_backlog_scroll.size_flags_vertical = Control.SIZE_EXPAND_FILL
	_backlog_scroll.horizontal_scroll_mode = ScrollContainer.SCROLL_MODE_DISABLED
	column.add_child(_backlog_scroll)

	_backlog_label = Label.new()
	_backlog_label.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	_backlog_label.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_backlog_label.add_theme_font_override("font", UiSkin.system_ui_font())
	_backlog_label.add_theme_font_size_override("font_size", 16)
	_backlog_scroll.add_child(_backlog_label)

	var footer := HBoxContainer.new()
	footer.alignment = BoxContainer.ALIGNMENT_END
	column.add_child(footer)
	var close_button := Button.new()
	_backlog_close_btn = close_button
	close_button.text = "关闭" if _touch_ui_enabled else "关闭（F9/Esc）"
	close_button.add_theme_font_override("font", UiSkin.system_ui_font())
	close_button.pressed.connect(close_backlog)
	footer.add_child(close_button)
	_sync_touch_hint_labels()


func push_backlog(text: String) -> void:
	var entry := text.strip_edges()
	if entry.is_empty():
		return
	_backlog.append(entry)
	while _backlog.size() > BACKLOG_LIMIT:
		_backlog.pop_front()


func clear_backlog() -> void:
	_backlog.clear()
	if _backlog_label != null:
		_backlog_label.text = ""


func backlog_size() -> int:
	return _backlog.size()


func backlog_open() -> bool:
	return _backlog_open


func open_backlog() -> void:
	if _title_confirm_open:
		return
	close_other_modals("backlog")
	if _backlog_root == null:
		_build_backlog_overlay()
	if _backlog_label == null:
		return
	var lines := PackedStringArray()
	if _backlog.is_empty():
		lines.append("（尚无对话记录）")
	else:
		for entry in _backlog:
			lines.append(entry)
	_backlog_label.text = "\n\n".join(lines)
	_backlog_root.visible = true
	_backlog_open = true
	_backlog_scroll.set_deferred("scroll_vertical", 2147483647)
	if not _touch_ui_enabled and _backlog_close_btn != null and is_inside_tree():
		_backlog_close_btn.grab_focus()


func close_backlog() -> void:
	if not _backlog_open:
		return
	_backlog_open = false
	_reset_touch_scroll()
	if _backlog_root != null:
		_backlog_root.visible = false
	backlog_closed.emit()


func scroll_backlog_page(direction: int) -> void:
	if not _backlog_open or _backlog_scroll == null:
		return
	var page := maxi(120, int(_backlog_scroll.size.y * 0.85))
	var vbar := _backlog_scroll.get_v_scroll_bar()
	var max_val := int(vbar.max_value) if vbar != null else 2147483647
	_backlog_scroll.scroll_vertical = clampi(_backlog_scroll.scroll_vertical + direction * page, 0, max_val)


func scroll_backlog_lines(direction: int) -> void:
	if not _backlog_open or _backlog_scroll == null:
		return
	var vbar := _backlog_scroll.get_v_scroll_bar()
	var max_val := int(vbar.max_value) if vbar != null else 2147483647
	_backlog_scroll.scroll_vertical = clampi(
		_backlog_scroll.scroll_vertical + direction * BACKLOG_LINE_STEP, 0, max_val)


func scroll_active_modal_page(direction: int) -> bool:
	if direction == 0:
		return false
	if _backlog_open:
		scroll_backlog_page(direction)
		return true
	var containers := _modal_scroll_containers()
	if containers.is_empty():
		return false
	var target: ScrollContainer = containers[0]
	var page := maxi(100, int(target.size.y * 0.75))
	var vbar := target.get_v_scroll_bar()
	var max_val := maxi(0, int(ceil(vbar.max_value - vbar.page))) if vbar != null else 2147483647
	target.scroll_vertical = clampi(target.scroll_vertical + direction * page, 0, max_val)
	return true


func set_gamepad_swap_confirm_cancel(swapped: bool) -> void:
	_gamepad_swap_confirm_cancel = swapped


func _reset_touch_scroll() -> void:
	_touch_scroll_target = null
	_touch_scroll_finger = -1
	_touch_scroll_start_y = 0.0
	_touch_scroll_last_y = 0.0
	_touch_scroll_dragging = false


func _reset_modal_touch_slider() -> void:
	_touch_slider_target = null
	_touch_slider_finger = -1


func _reset_modal_touch_cancel() -> void:
	_modal_touch_points.clear()
	_modal_two_finger_active = false
	_modal_two_finger_invalid = false
	_modal_last_blank_tap_ms = -10000
	_modal_last_blank_tap_pos = Vector2.ZERO


func _active_modal_root() -> Control:
	if _safe_boot_open and _safe_boot_root != null:
		return _safe_boot_root
	if _save_delete_confirm_open and _save_delete_confirm_root != null:
		return _save_delete_confirm_root
	if _save_confirm_open and _save_confirm_root != null:
		return _save_confirm_root
	if _quit_confirm_open and _quit_confirm_root != null:
		return _quit_confirm_root
	if _mods_confirm_open and _mods_confirm_root != null:
		return _mods_confirm_root
	if _mods_open and _mods_root != null:
		return _mods_root
	if _transfer_open and _transfer_root != null:
		return _transfer_root
	if _title_confirm_open and _title_confirm_root != null:
		return _title_confirm_root
	if _settings_open and _settings_root != null:
		return _settings_root
	if _drawer_open and _drawer_root != null:
		return _drawer_root
	if _backlog_open and _backlog_root != null:
		return _backlog_root
	return null


func _modal_sliders() -> Array[HSlider]:
	var out: Array[HSlider] = []
	var root := _active_modal_root()
	if root == null or not is_instance_valid(root):
		return out
	var stack: Array[Node] = [root]
	while not stack.is_empty():
		var node: Node = stack.pop_back()
		for child in node.get_children():
			stack.append(child)
		if node is HSlider:
			var slider := node as HSlider
			if slider.is_visible_in_tree() and slider.editable:
				out.append(slider)
	return out


func _apply_slider_touch_value(slider: HSlider, pos_x: float) -> void:
	var rect := slider.get_global_rect()
	var t := clampf((pos_x - rect.position.x) / maxf(1.0, rect.size.x), 0.0, 1.0)
	var raw_val := lerpf(slider.min_value, slider.max_value, t)
	var next_val := raw_val
	if slider.step > 0.0:
		next_val = slider.min_value + round((raw_val - slider.min_value) / slider.step) * slider.step
	next_val = clampf(next_val, slider.min_value, slider.max_value)
	if not is_equal_approx(slider.value, next_val):
		slider.value = next_val


func _handle_modal_slider_touch(event: InputEvent) -> bool:
	if event is InputEventScreenTouch:
		var touch := event as InputEventScreenTouch
		if touch.pressed:
			if _touch_slider_finger != -1 and touch.index == _touch_slider_finger:
				_reset_modal_touch_slider()
			if _touch_slider_finger == -1:
				for slider in _modal_sliders():
					var rect := slider.get_global_rect().grow_individual(0.0, MODAL_SLIDER_TOUCH_PAD_Y, 0.0, MODAL_SLIDER_TOUCH_PAD_Y)
					if rect.has_point(touch.position):
						_touch_slider_target = slider
						_touch_slider_finger = touch.index
						_reset_touch_scroll()
						_reset_modal_touch_cancel()
						_apply_slider_touch_value(slider, touch.position.x)
						if is_inside_tree() and get_viewport() != null:
							get_viewport().set_input_as_handled()
						return true
			return false
		if touch.index == _touch_slider_finger:
			_reset_modal_touch_slider()
			if is_inside_tree() and get_viewport() != null:
				get_viewport().set_input_as_handled()
			return true
		return false
	if event is InputEventScreenDrag:
		var drag := event as InputEventScreenDrag
		if drag.index != _touch_slider_finger:
			return false
		if _touch_slider_target == null or not is_instance_valid(_touch_slider_target) or not _touch_slider_target.is_visible_in_tree():
			_reset_modal_touch_slider()
			return false
		_apply_slider_touch_value(_touch_slider_target, drag.position.x)
		if is_inside_tree() and get_viewport() != null:
			get_viewport().set_input_as_handled()
		return true
	return false


func _modal_point_hits_interactive_control(pos: Vector2) -> bool:
	var root := _active_modal_root()
	if root == null or not is_instance_valid(root):
		return false
	var stack: Array[Node] = [root]
	while not stack.is_empty():
		var node: Node = stack.pop_back()
		for child in node.get_children():
			stack.append(child)
		if not (node is Control):
			continue
		var ctrl := node as Control
		if not ctrl.is_visible_in_tree():
			continue
		if ctrl is BaseButton or ctrl is Range or ctrl is LineEdit or ctrl is TextEdit \
				or ctrl is ItemList or ctrl is TabBar or ctrl is SpinBox:
			if ctrl.get_global_rect().grow(MODAL_INTERACTIVE_PAD_PX).has_point(pos):
				return true
	return false


func _handle_modal_touch_cancel(event: InputEvent) -> bool:
	if event is InputEventScreenDrag:
		var drag := event as InputEventScreenDrag
		if _modal_touch_points.has(drag.index):
			var state: Dictionary = _modal_touch_points[drag.index]
			var start_pos: Vector2 = state["start"]
			var move_dist := drag.position.distance_to(start_pos)
			state["last"] = drag.position
			state["max_move"] = maxf(float(state["max_move"]), move_dist)
			_modal_touch_points[drag.index] = state
			if float(state["max_move"]) >= MODAL_TWO_FINGER_CANCEL_MAX_MOVE_PX:
				_modal_two_finger_invalid = true
				_modal_last_blank_tap_ms = -10000
		return false
	if not (event is InputEventScreenTouch):
		return false
	var touch := event as InputEventScreenTouch
	if touch.pressed:
		_modal_touch_points[touch.index] = {
			"start": touch.position,
			"last": touch.position,
			"max_move": 0.0,
		}
		var count := _modal_touch_points.size()
		if count == 2:
			_modal_two_finger_active = true
			_modal_last_blank_tap_ms = -10000
		elif count > 2:
			_modal_two_finger_invalid = true
			_modal_last_blank_tap_ms = -10000
		return false

	if not _modal_touch_points.has(touch.index):
		return false
	var entry: Dictionary = _modal_touch_points[touch.index]
	var max_move := maxf(float(entry["max_move"]), touch.position.distance_to(entry["start"]))
	_modal_touch_points.erase(touch.index)
	if max_move >= MODAL_TWO_FINGER_CANCEL_MAX_MOVE_PX:
		_modal_two_finger_invalid = true

	if _modal_two_finger_active:
		if _modal_touch_points.is_empty():
			var should_close := not _modal_two_finger_invalid
			_reset_modal_touch_cancel()
			if should_close and Callable(self, "close_topmost_modal").call():
				if is_inside_tree() and get_viewport() != null:
					get_viewport().set_input_as_handled()
				return true
		return false

	if _touch_scroll_dragging or max_move >= MODAL_TWO_FINGER_CANCEL_MAX_MOVE_PX:
		_modal_last_blank_tap_ms = -10000
		return false

	if _modal_point_hits_interactive_control(touch.position):
		_modal_last_blank_tap_ms = -10000
		return false

	var now_ms := Time.get_ticks_msec()
	if now_ms - _modal_last_blank_tap_ms <= MODAL_DOUBLE_TAP_WINDOW_MS \
			and touch.position.distance_to(_modal_last_blank_tap_pos) <= MODAL_DOUBLE_TAP_MAX_DIST_PX:
		_reset_modal_touch_cancel()
		if Callable(self, "close_topmost_modal").call():
			if is_inside_tree() and get_viewport() != null:
				get_viewport().set_input_as_handled()
			return true
		return false

	_modal_last_blank_tap_ms = now_ms
	_modal_last_blank_tap_pos = touch.position
	return false


func _modal_scroll_containers() -> Array[ScrollContainer]:
	var out: Array[ScrollContainer] = []
	for candidate in [
		_settings_scroll,
		_transfer_slot_scroll,
		_transfer_export_slot_scroll,
		_transfer_batch_scroll,
		_transfer_list_scroll,
		_lan_peers_scroll,
		_mods_scroll,
		_drawer_scroll,
		_backlog_scroll,
	]:
		if candidate != null and is_instance_valid(candidate) and candidate.is_visible_in_tree():
			out.append(candidate)
	return out


func _clear_touch_scroll_child_press_state(target: Control) -> void:
	if target == null or not is_instance_valid(target):
		return
	if is_inside_tree() and get_viewport() != null:
		var focus_owner := get_viewport().gui_get_focus_owner()
		if focus_owner != null and (focus_owner == target or target.is_ancestor_of(focus_owner)):
			focus_owner.release_focus()
	var stack: Array[Node] = [target]
	while not stack.is_empty():
		var node: Node = stack.pop_back()
		for child in node.get_children():
			stack.append(child)
		if node is BaseButton:
			var btn := node as BaseButton
			if btn.has_focus():
				btn.release_focus()
			btn.notification(Control.NOTIFICATION_MOUSE_EXIT)
			if not btn.toggle_mode and not btn.disabled:
				btn.disabled = true
				btn.disabled = false


func _handle_modal_touch_scroll(event: InputEvent) -> bool:
	if event is InputEventScreenTouch:
		var touch := event as InputEventScreenTouch
		if touch.pressed:
			if touch.index == _touch_scroll_finger:
				_reset_touch_scroll()
			if _touch_scroll_finger == -1:
				for scroll in _modal_scroll_containers():
					if scroll.get_global_rect().has_point(touch.position):
						_touch_scroll_target = scroll
						_touch_scroll_finger = touch.index
						_touch_scroll_start_y = touch.position.y
						_touch_scroll_last_y = touch.position.y
						_touch_scroll_dragging = false
						break
			return false
		if touch.index == _touch_scroll_finger:
			var was_dragging := _touch_scroll_dragging
			_reset_touch_scroll()
			if was_dragging:
				if is_inside_tree() and get_viewport() != null:
					get_viewport().set_input_as_handled()
				return true
		return false
	if event is InputEventScreenDrag:
		var drag := event as InputEventScreenDrag
		if drag.index != _touch_scroll_finger:
			return false
		if _touch_scroll_target == null or not is_instance_valid(_touch_scroll_target) or not _touch_scroll_target.is_visible_in_tree():
			_reset_touch_scroll()
			return false
		if not _touch_scroll_dragging and absf(drag.position.y - _touch_scroll_start_y) >= TOUCH_SCROLL_DRAG_THRESHOLD_PX:
			_touch_scroll_dragging = true
			_clear_touch_scroll_child_press_state(_touch_scroll_target)
		if _touch_scroll_dragging:
			var delta_y := drag.position.y - _touch_scroll_last_y
			_touch_scroll_last_y = drag.position.y
			var vbar := _touch_scroll_target.get_v_scroll_bar()
			var max_v := maxi(0, int(ceil(vbar.max_value - vbar.page))) if vbar != null else 0
			_touch_scroll_target.scroll_vertical = clampi(
				_touch_scroll_target.scroll_vertical - int(round(delta_y)),
				0,
				max_v
			)
			if is_inside_tree() and get_viewport() != null:
				get_viewport().set_input_as_handled()
			return true
	return false


# F12 Return-to-Title Confirm.

func _build_title_confirm() -> void:
	var shell := _create_modal_shell("ReturnToTitleConfirm", 130, 0.72, Vector2(280.0, 120.0), true, [28, 24, 28, 24], 14)
	_title_confirm_root = shell["root"]
	var column: VBoxContainer = shell["column"]

	var title := Label.new()
	title.text = "返回标题？"
	title.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	title.add_theme_font_override("font", UiSkin.system_ui_bold_font())
	title.add_theme_font_size_override("font_size", 26)
	title.add_theme_color_override("font_color", Color(0.96, 0.97, 0.99, 1.0))
	column.add_child(title)

	var question := Label.new()
	question.text = "当前进度不会自动写入存档。确定放弃本次游戏并返回标题吗？"
	question.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	question.vertical_alignment = VERTICAL_ALIGNMENT_CENTER
	question.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	question.size_flags_vertical = Control.SIZE_EXPAND_FILL
	question.add_theme_font_override("font", UiSkin.system_ui_font())
	question.add_theme_font_size_override("font_size", 18)
	question.add_theme_color_override("font_color", Color(0.84, 0.86, 0.90, 1.0))
	column.add_child(question)

	var buttons := HBoxContainer.new()
	buttons.add_theme_constant_override("separation", 18)
	buttons.alignment = BoxContainer.ALIGNMENT_CENTER
	column.add_child(buttons)

	var boxes := _modal_button_boxes()
	var confirm_button := Button.new()
	confirm_button.text = "返回标题"
	_style_modal_button(confirm_button, boxes)
	confirm_button.pressed.connect(confirm_title_confirm)
	buttons.add_child(confirm_button)

	_title_cancel_button = Button.new()
	_title_cancel_button.text = "取消"
	_style_modal_button(_title_cancel_button, boxes)
	_title_cancel_button.pressed.connect(cancel_title_confirm)
	buttons.add_child(_title_cancel_button)


func title_confirm_open() -> bool:
	return _title_confirm_open


func open_title_confirm() -> void:
	close_other_modals("title_confirm")
	if _backlog_open:
		close_backlog()
	if _title_confirm_root == null:
		_build_title_confirm()
	if _title_confirm_root == null:
		return
	_title_confirm_root.visible = true
	_title_confirm_open = true
	if not _touch_ui_enabled and _title_cancel_button != null and is_inside_tree():
		_title_cancel_button.grab_focus()


func cancel_title_confirm() -> void:
	if not _title_confirm_open:
		return
	_title_confirm_open = false
	if _title_confirm_root != null:
		_title_confirm_root.visible = false
	title_cancelled.emit()


func confirm_title_confirm() -> bool:
	if not _title_confirm_open:
		return false
	_title_confirm_open = false
	if _title_confirm_root != null:
		_title_confirm_root.visible = false
	title_confirmed.emit()
	return true


func pending_picker_owner() -> String:
	return _pending_picker_owner


func clear_pending_picker_owner() -> void:
	_pending_picker_owner = ""


func set_transfer_context(save_dir: String, session_ctrl: Object = null) -> void:
	if not save_dir.strip_edges().is_empty():
		_transfer_save_dir = save_dir
	if session_ctrl != null:
		_transfer_session = session_ctrl


func is_modal_open() -> bool:
	return _backlog_open or _title_confirm_open or _save_confirm_open or _save_delete_confirm_open or _quit_confirm_open or _transfer_open or _mods_open or _mods_confirm_open or _safe_boot_open or _settings_open or _audio_open or _drawer_open


func is_blocking_modal_open() -> bool:
	return _backlog_open or _title_confirm_open or _save_confirm_open or _save_delete_confirm_open or _quit_confirm_open or _transfer_open or _mods_open or _mods_confirm_open or _safe_boot_open or _settings_open or _audio_open or fault_modal_visible()


## True when a modal OTHER than the initiating Android file-picker owner is open.
func is_blocking_modal_for_picker(picker_owner: String) -> bool:
	if fault_modal_visible() or _backlog_open or _title_confirm_open or _save_confirm_open \
			or _save_delete_confirm_open or _quit_confirm_open or _safe_boot_open \
			or _settings_open or _audio_open or _drawer_open or _mods_confirm_open:
		return true
	if picker_owner == "mods":
		return _transfer_open
	if picker_owner == "transfer":
		return _mods_open
	return _transfer_open or _mods_open


## True when a native screen touch at logical [param pos] belongs to PlayOverlays UI
## (blocking modals, fault dialog, mobile drawer tab, or save page shortcut bar).
## When only the mobile quick drawer is open, drags pass through to InputRouter so
## swipe-left / two-finger swipe-up close gestures remain reachable while tap dispatch stays suppressed.
func consumes_touch_point(pos: Vector2) -> bool:
	if is_blocking_modal_open():
		return true
	if _cg_ui_hidden:
		return false
	if _drawer_open:
		return false
	if _drawer_tab != null and _drawer_tab.visible:
		var tab_size := _drawer_tab.size
		if tab_size.x <= 0.0 or tab_size.y <= 0.0:
			tab_size = _drawer_tab.custom_minimum_size
		if Rect2(_drawer_tab.position, tab_size).has_point(pos):
			return true
	var bar_rect := save_page_bar_rect()
	if bar_rect.size.x > 0.0 and bar_rect.size.y > 0.0 and bar_rect.has_point(pos):
		return true
	var bg_rect := bg_resume_banner_rect()
	if bg_rect.size.x > 0.0 and bg_rect.size.y > 0.0 and bg_rect.has_point(pos):
		return true
	if _toast_action_btn != null and _toast_action_btn.visible:
		if Rect2(_toast_action_btn.position, _toast_action_btn.size).has_point(pos):
			return true
	var badge_rect := auto_read_badge_rect()
	if badge_rect.size.x > 0.0 and badge_rect.size.y > 0.0 and badge_rect.has_point(pos):
		return true
	return false


func _sync_touch_hint_labels() -> void:
	if _backlog_header != null:
		_backlog_header.text = "消息回顾（最近 %d 条，上下滑动浏览）" % BACKLOG_LIMIT if _touch_ui_enabled \
			else "消息回顾（最近 %d 条，只读；↑/↓ 或 W/S 行滚动，PageUp/PageDown 翻页）" % BACKLOG_LIMIT
	if _backlog_close_btn != null:
		_backlog_close_btn.text = "关闭" if _touch_ui_enabled else "关闭（F9/Esc）"
	if _fault_close_button != null:
		_fault_close_button.text = "隐藏（返回键重开）" if _touch_ui_enabled else "隐藏（Esc/F12/返回键 重开）"
		_fault_close_button.visible = not _is_ios_platform()
		_fault_close_button.disabled = _is_ios_platform()
	if _transfer_close_btn != null:
		_transfer_close_btn.text = "关闭" if _touch_ui_enabled else "关闭（Esc）"
	if _mods_close_btn != null:
		_mods_close_btn.text = "关闭" if _touch_ui_enabled else "关闭（Esc）"
	if _audio_close_btn != null:
		_audio_close_btn.text = "关闭" if _touch_ui_enabled else "关闭（Esc）"
	if _settings_close_btn != null:
		_settings_close_btn.text = "关闭" if _touch_ui_enabled else "关闭（Esc）"


func apply_safe_area(insets: Dictionary) -> void:
	_safe_insets = {
		"left": clampf(float(insets.get("left", 0.0)), 0.0, 96.0),
		"top": clampf(float(insets.get("top", 0.0)), 0.0, 64.0),
		"right": clampf(float(insets.get("right", 0.0)), 0.0, 96.0),
		"bottom": clampf(float(insets.get("bottom", 0.0)), 0.0, 64.0),
	}
	if _toast_label != null:
		_toast_label.position.y = 64.0 + _safe_insets["top"] * 0.5
		if _toast_action_btn != null:
			_toast_action_btn.position.y = _toast_label.position.y + 42.0
	_layout_backlog_overlay()
	_layout_hud_overlays()
	_layout_joy_toast()
	_layout_save_page_bar()
	_layout_bg_resume_banner()
	_layout_drawer()
	_layout_centered_modals()
	_layout_settings_modal()


func _canvas_size() -> Vector2:
	if is_inside_tree() and get_viewport() != null:
		var vr := get_viewport_rect().size
		if vr.x > 0.0 and vr.y > 0.0:
			return vr
	return Vector2(1024.0, 576.0)


func _layout_centered_modal(panel: PanelContainer, desired_half_size: Vector2) -> void:
	if panel == null or not is_instance_valid(panel):
		return
	var canvas := _canvas_size()
	var left_inset := float(_safe_insets.get("left", 0.0))
	var top_inset := float(_safe_insets.get("top", 0.0))
	var right_inset := float(_safe_insets.get("right", 0.0))
	var bottom_inset := float(_safe_insets.get("bottom", 0.0))
	var safe_w := maxf(240.0, canvas.x - left_inset - right_inset)
	var safe_h := maxf(180.0, canvas.y - top_inset - bottom_inset)
	var margin_x := 16.0 if safe_w > 280.0 else 4.0
	var margin_y := 16.0 if safe_h > 220.0 else 4.0
	var panel_w := minf(desired_half_size.x * 2.0, maxf(220.0, safe_w - margin_x))
	var panel_h := minf(desired_half_size.y * 2.0, maxf(160.0, safe_h - margin_y))
	panel.set_anchors_preset(Control.PRESET_TOP_LEFT)
	panel.position = Vector2(
		clampf(left_inset + (safe_w - panel_w) * 0.5, left_inset, maxf(left_inset, canvas.x - right_inset - panel_w)),
		clampf(top_inset + (safe_h - panel_h) * 0.5, top_inset, maxf(top_inset, canvas.y - bottom_inset - panel_h))
	)
	panel.size = Vector2(panel_w, panel_h)


func _layout_centered_modals() -> void:
	var kept: Array[Dictionary] = []
	for entry in _centered_modal_shells:
		var panel: Variant = entry.get("panel", null)
		if panel is PanelContainer and is_instance_valid(panel):
			_layout_centered_modal(panel as PanelContainer, entry.get("half_size", Vector2(280.0, 140.0)))
			kept.append(entry)
	_centered_modal_shells = kept


func bottom_safe_inset() -> float:
	return float(_safe_insets.get("bottom", 0.0))


func _layout_backlog_overlay() -> void:
	if _backlog_panel == null:
		return
	_backlog_panel.offset_left = 60.0 + float(_safe_insets.get("left", 0.0))
	_backlog_panel.offset_top = 40.0 + float(_safe_insets.get("top", 0.0))
	_backlog_panel.offset_right = -60.0 - float(_safe_insets.get("right", 0.0))
	_backlog_panel.offset_bottom = -40.0 - float(_safe_insets.get("bottom", 0.0))


func _layout_hud_overlays() -> void:
	var canvas := _canvas_size()
	var left_inset := float(_safe_insets.get("left", 0.0))
	var top_inset := float(_safe_insets.get("top", 0.0))
	var right_inset := float(_safe_insets.get("right", 0.0))
	if _stats_root != null:
		_stats_root.position = Vector2(16.0 + left_inset, 16.0 + top_inset)
	if _debug_root != null:
		var debug_w := maxf(328.0, _debug_root.size.x)
		_debug_root.position = Vector2(canvas.x - 16.0 - right_inset - debug_w, 16.0 + top_inset)
	if _auto_badge_root != null:
		var badge_w := maxf(84.0, _auto_badge_root.size.x)
		_auto_badge_root.position = Vector2(canvas.x - 14.0 - right_inset - badge_w, maxf(34.0, 10.0 + top_inset))


# Fatal Fault Modal.

func _build_fault_modal(has_save: bool) -> void:
	var is_ios := _is_ios_platform()
	if _fault_root != null:
		_fault_root.visible = true
		if _fault_recover_button != null:
			_fault_recover_button.disabled = not has_save
		if _fault_close_button != null:
			_fault_close_button.visible = not is_ios
			_fault_close_button.disabled = is_ios
		return
	var shell := _create_modal_shell("FaultModal", FAULT_MODAL_Z_INDEX, 0.72, Vector2(280.0, 130.0), false, [16, 16, 16, 16], 10)
	_fault_root = shell["root"]
	_fault_root.z_index = FAULT_MODAL_Z_INDEX
	_fault_root.visible = true
	var column: VBoxContainer = shell["column"]

	var title := Label.new()
	title.text = "运行错误：未实现的指令（Faulted）"
	title.add_theme_font_size_override("font_size", 20)
	column.add_child(title)

	_fault_reason = Label.new()
	_fault_reason.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	_fault_reason.custom_minimum_size = Vector2(0, 56)
	column.add_child(_fault_reason)

	_fault_hint = Label.new()
	_fault_hint.text = "存档槽已锁定：修复前不会写入任何存档；可先导出诊断包。"
	_fault_hint.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	_fault_hint.add_theme_font_size_override("font_size", 14)
	column.add_child(_fault_hint)

	var buttons := GridContainer.new()
	buttons.columns = 2
	buttons.add_theme_constant_override("h_separation", 8)
	buttons.add_theme_constant_override("v_separation", 8)
	column.add_child(buttons)
	var export_button := Button.new()
	export_button.text = "导出诊断包"
	export_button.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	export_button.pressed.connect(func() -> void: fault_export_requested.emit())
	buttons.add_child(export_button)
	var recover_button := Button.new()
	recover_button.text = "回到最近存档（若存在）"
	recover_button.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	recover_button.disabled = not has_save
	recover_button.pressed.connect(func() -> void: fault_recover_requested.emit())
	buttons.add_child(recover_button)
	_fault_recover_button = recover_button
	var restart_button := Button.new()
	restart_button.text = "返回标题（放弃当前进度）"
	restart_button.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	restart_button.pressed.connect(func() -> void: fault_restart_requested.emit())
	buttons.add_child(restart_button)
	var close_button := Button.new()
	_fault_close_button = close_button
	close_button.text = "隐藏（返回键重开）" if _touch_ui_enabled else "隐藏（Esc/F12/返回键 重开）"
	close_button.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	close_button.visible = not is_ios
	close_button.disabled = is_ios
	close_button.pressed.connect(func() -> void:
		if _is_ios_platform():
			return
		_fault_root.visible = false
		fault_modal_closed.emit()
	)
	buttons.add_child(close_button)


func show_fault_modal(reason: String, has_save: bool) -> void:
	close_other_modals("fault")
	_build_fault_modal(has_save)
	if _fault_root != null:
		_fault_root.z_index = FAULT_MODAL_Z_INDEX
		_fault_root.visible = true
	if _fault_reason != null:
		_fault_reason.text = reason if not reason.is_empty() else "unhandled opcode"
	if not _touch_ui_enabled and is_inside_tree():
		if _fault_close_button != null and _fault_close_button.visible and not _fault_close_button.disabled:
			_fault_close_button.grab_focus()
		elif _fault_recover_button != null and not _fault_recover_button.disabled:
			_fault_recover_button.grab_focus()


## Unified mutual-exclusion closer for regular overlays (never closes FaultModal).
func close_other_modals(except_modal: String = "") -> void:
	if except_modal != "mods_confirm" and _mods_confirm_open and has_method("close_mods_confirm"):
		Callable(self, "close_mods_confirm").call()
	if except_modal != "mods" and _mods_open and has_method("close_mod_manager"):
		Callable(self, "close_mod_manager").call()
	if except_modal != "safe_boot" and _safe_boot_open and has_method("close_safe_boot_notice"):
		Callable(self, "close_safe_boot_notice").call()
	if except_modal != "transfer" and _transfer_open and has_method("close_save_transfer"):
		Callable(self, "close_save_transfer").call()
	if except_modal != "backlog" and _backlog_open:
		close_backlog()
	if except_modal != "title_confirm" and _title_confirm_open:
		cancel_title_confirm()
	if except_modal != "save_confirm" and _save_delete_confirm_open:
		cancel_save_delete_confirm()
	if except_modal != "save_confirm" and _save_confirm_open:
		cancel_save_overwrite()
	if except_modal != "quit_confirm" and _quit_confirm_open:
		cancel_quit()
	if except_modal != "drawer" and _drawer_open:
		close_drawer()
	if except_modal != "audio" and except_modal != "settings" and (_settings_open or _audio_open):
		close_settings()


func _record_joy_cancel_timestamp_for_host() -> void:
	var host := get_parent()
	if host == null:
		return
	if host.has_method("record_joy_cancel_timestamp"):
		host.call("record_joy_cancel_timestamp")
		return
	for sibling in host.get_children():
		if sibling == self or not is_instance_valid(sibling):
			continue
		if sibling.has_method("record_joy_cancel_timestamp"):
			sibling.call("record_joy_cancel_timestamp")
			return


func hide_fault_modal() -> void:
	if _fault_root != null:
		_fault_root.visible = false


func fault_modal_visible() -> bool:
	return _fault_root != null and _fault_root.visible


func fault_recover_available() -> bool:
	return _fault_recover_button != null and not _fault_recover_button.disabled


func set_fault_hint(text: String) -> void:
	if _fault_hint != null:
		_fault_hint.text = text


func clear_diagnostics_path() -> void:
	_diagnostics_path = ""


func diagnostics_path() -> String:
	return _diagnostics_path


func export_diagnostics(lines: PackedStringArray, max_keep: int = 5) -> String:
	var diag_dir_abs := ProjectSettings.globalize_path("user://diagnostics")
	DirAccess.make_dir_recursive_absolute(diag_dir_abs)
	var dt := Time.get_datetime_dict_from_system()
	var stamp := "%04d%02d%02d_%02d%02d%02d" % [
		int(dt.get("year", 2026)),
		int(dt.get("month", 1)),
		int(dt.get("day", 1)),
		int(dt.get("hour", 0)),
		int(dt.get("minute", 0)),
		int(dt.get("second", 0)),
	]
	var leaf := "diag_%s.txt" % stamp
	var path := "user://diagnostics/%s" % leaf
	var seq := 1
	while FileAccess.file_exists(path) and seq < 100:
		leaf = "diag_%s_%02d.txt" % [stamp, seq]
		path = "user://diagnostics/%s" % leaf
		seq += 1
	var redacted_lines := PackedStringArray()
	redacted_lines.resize(lines.size())
	for i in range(lines.size()):
		redacted_lines[i] = _BaseCrashFlightRecorder.redact_text(lines[i])
	var payload := "\n".join(redacted_lines) + "\n"
	if not _SaveTransferArchive.write_text_atomic(path, payload):
		set_fault_hint("诊断日志写入失败")
		return ""
	_prune_diagnostic_logs(diag_dir_abs, maxi(1, max_keep))
	_diagnostics_path = path
	set_fault_hint("已导出诊断日志：%s；存档槽在修复前保持锁定。" % leaf)
	return path


static func _prune_diagnostic_logs(diag_dir_abs: String, max_keep: int) -> void:
	var dir := DirAccess.open(diag_dir_abs)
	if dir == null:
		return
	var names: Array[String] = []
	dir.list_dir_begin()
	var entry := dir.get_next()
	while entry != "":
		if not dir.current_is_dir() and entry.begins_with("diag_") and entry.ends_with(".txt"):
			names.append(entry)
		entry = dir.get_next()
	dir.list_dir_end()
	if names.size() <= max_keep:
		return
	names.sort()
	var remove_count := names.size() - max_keep
	for i in range(remove_count):
		DirAccess.remove_absolute(diag_dir_abs.path_join(names[i]))


# F2 Read-Only LWSMF Stats/Milestone Overlay.

func _build_stats_overlay() -> void:
	_stats_root = PanelContainer.new()
	_stats_root.name = "StatsOverlay"
	_stats_root.z_index = 112
	_stats_root.mouse_filter = Control.MOUSE_FILTER_IGNORE
	_stats_root.position = Vector2(16, 16)
	_stats_root.visible = false
	add_child(_stats_root)
	_layout_hud_overlays()

	var margin := MarginContainer.new()
	margin.mouse_filter = Control.MOUSE_FILTER_IGNORE
	for side in ["left", "top", "right", "bottom"]:
		margin.add_theme_constant_override("margin_" + side, 10)
	_stats_root.add_child(margin)

	_stats_label = Label.new()
	_stats_label.mouse_filter = Control.MOUSE_FILTER_IGNORE
	_stats_label.add_theme_font_size_override("font_size", 14)
	margin.add_child(_stats_label)


func stats_open() -> bool:
	return _stats_open


func toggle_stats(vm: VmController) -> bool:
	if _stats_open:
		close_stats()
		return false
	if _stats_root == null:
		_build_stats_overlay()
	_stats_open = true
	_stats_root.visible = not _cg_ui_hidden
	refresh_stats(vm)
	return true


func close_stats() -> void:
	_stats_open = false
	if _stats_root != null:
		_stats_root.visible = false


## Read-only snapshot of day/time and milestone variables; never mutates VM state.
func refresh_stats(vm: VmController) -> void:
	if not _stats_open or _stats_label == null or vm == null:
		return
	var day := vm.GetVar(160)
	var v4 := vm.GetVar(4)
	var v5 := vm.GetVar(5)
	var v6 := vm.GetVar(6)
	var parts := PackedStringArray([
		"F2 状态/里程碑（只读）",
		"Day V160=%d | Time V4=%d V5=%d V6=%d" % [day, v4, v5, v6],
	])
	var ms := PackedStringArray()
	for var_id in MILESTONE_VARS:
		ms.append("V%d=%d" % [var_id, vm.GetVar(var_id)])
	parts.append(" ".join(ms))
	_stats_label.text = "\n".join(parts)


# F3 Runtime Debug Overlay.

func _build_debug_overlay() -> void:
	_debug_root = PanelContainer.new()
	_debug_root.name = "DebugOverlay"
	_debug_root.z_index = 112
	_debug_root.mouse_filter = Control.MOUSE_FILTER_IGNORE
	_debug_root.position = Vector2(680, 16)
	_debug_root.custom_minimum_size = Vector2(328, 0)
	_debug_root.visible = false
	add_child(_debug_root)
	_layout_hud_overlays()

	var margin := MarginContainer.new()
	margin.mouse_filter = Control.MOUSE_FILTER_IGNORE
	for side in ["left", "top", "right", "bottom"]:
		margin.add_theme_constant_override("margin_" + side, 10)
	_debug_root.add_child(margin)

	_debug_label = Label.new()
	_debug_label.mouse_filter = Control.MOUSE_FILTER_IGNORE
	_debug_label.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	_debug_label.add_theme_font_size_override("font_size", 13)
	margin.add_child(_debug_label)


func debug_open() -> bool:
	return _debug_open


func toggle_debug() -> bool:
	if _debug_open:
		close_debug()
		return false
	if _debug_root == null:
		_build_debug_overlay()
	_debug_open = true
	_debug_root.visible = not _cg_ui_hidden
	return true


func close_debug() -> void:
	_debug_open = false
	if _debug_root != null:
		_debug_root.visible = false


func refresh_debug(fps: float, frame_count: int, phase_name: String, active_instances: String, pic_count: int, hover_pos: Vector2, mouse_seen: bool, assets: AssetDB, diag_line: String = "") -> void:
	if not _debug_open or _debug_label == null:
		return
	var used_mb := float(assets.used_bytes) / (1024.0 * 1024.0) if assets != null else 0.0
	var asset_misses := assets.misses if assets != null else 0
	var ptr_text := "(%.0f, %.0f)" % [hover_pos.x, hover_pos.y] if mouse_seen else "(-1, -1)"
	var inst_summary := active_instances if not active_instances.is_empty() else "none"
	var lines := PackedStringArray([
		"F3 Debug",
		"FPS=%.0f  Frame=%d  Phase=%s" % [fps, frame_count, phase_name],
		"Pics=%d  Hover=%s" % [pic_count, ptr_text],
		"AssetDB=%.2f MB  Misses=%d" % [used_mb, asset_misses],
		"Font=%s" % UiSkin.font_status(),
		"Instances: %s" % inst_summary,
	])
	if not diag_line.is_empty():
		lines.append(diag_line)
	_debug_label.text = "\n".join(lines)


# Save Overwrite & Quit Modals.

static var _shared_modal_card_style: StyleBoxFlat = null
static var _shared_modal_button_boxes: Dictionary = {}
static var _shared_modal_danger_button_boxes: Dictionary = {}
static var _shared_modal_active_segment_boxes: Dictionary = {}


static func _make_modal_style(bg: Color, border: Color, draw_bg: bool = true) -> StyleBoxFlat:
	var sb := StyleBoxFlat.new()
	sb.draw_center = draw_bg
	sb.bg_color = bg
	sb.border_color = border
	sb.set_border_width_all(1)
	sb.set_corner_radius_all(2)
	return sb


static func _make_modal_card_style() -> StyleBoxFlat:
	if _shared_modal_card_style == null:
		var card_style := _make_modal_style(Color(0.106, 0.114, 0.145, 0.96), Color(0.92, 0.94, 0.98, 0.90))
		card_style.set_content_margin_all(0)
		_shared_modal_card_style = card_style
	return _shared_modal_card_style


static func _modal_button_boxes() -> Dictionary:
	if _shared_modal_button_boxes.is_empty():
		_shared_modal_button_boxes = {
			"normal": _make_modal_style(Color(0.145, 0.157, 0.200, 0.95), Color(0.45, 0.48, 0.56, 0.85)),
			"hover": _make_modal_style(Color(0.22, 0.245, 0.31, 1.0), Color(0.96, 0.97, 1.0, 0.98)),
			"pressed": _make_modal_style(Color(0.28, 0.31, 0.39, 1.0), Color(0.96, 0.97, 1.0, 0.98)),
			"disabled": _make_modal_style(Color(0.11, 0.12, 0.15, 0.80), Color(0.32, 0.35, 0.42, 0.55)),
			# Keep focus center transparent so Button draws only the crisp highlight frame around its label.
			"focus": _make_modal_style(Color(0.22, 0.245, 0.31, 0.0), Color(0.96, 0.97, 1.0, 0.98), false),
		}
	return _shared_modal_button_boxes


static func _modal_danger_button_boxes() -> Dictionary:
	if _shared_modal_danger_button_boxes.is_empty():
		_shared_modal_danger_button_boxes = {
			"normal": _make_modal_style(Color(0.24, 0.085, 0.095, 0.95), Color(0.80, 0.28, 0.30, 0.90)),
			"hover": _make_modal_style(Color(0.36, 0.115, 0.130, 1.0), Color(0.98, 0.48, 0.48, 0.98)),
			"pressed": _make_modal_style(Color(0.44, 0.140, 0.155, 1.0), Color(1.0, 0.62, 0.62, 1.0)),
			"disabled": _make_modal_style(Color(0.16, 0.10, 0.11, 0.78), Color(0.42, 0.24, 0.25, 0.55)),
			"focus": _make_modal_style(Color(0.36, 0.115, 0.130, 0.0), Color(1.0, 0.62, 0.62, 0.98), false),
		}
	return _shared_modal_danger_button_boxes


static func _modal_active_segment_boxes() -> Dictionary:
	if _shared_modal_active_segment_boxes.is_empty():
		_shared_modal_active_segment_boxes = {
			"normal": _make_modal_style(Color(0.24, 0.36, 0.54, 0.98), Color(0.68, 0.86, 1.0, 0.98)),
			"hover": _make_modal_style(Color(0.28, 0.42, 0.62, 1.0), Color(0.84, 0.94, 1.0, 1.0)),
			"pressed": _make_modal_style(Color(0.30, 0.45, 0.66, 1.0), Color(0.88, 0.96, 1.0, 1.0)),
			"disabled": _make_modal_style(Color(0.18, 0.24, 0.34, 0.85), Color(0.46, 0.58, 0.74, 0.65)),
			"focus": _make_modal_style(Color(0.28, 0.42, 0.62, 0.0), Color(0.96, 0.98, 1.0, 0.98), false),
		}
	return _shared_modal_active_segment_boxes


static func _style_modal_button(btn: Button, boxes: Dictionary, min_size: Vector2 = Vector2(148, 44), font_size: int = 18) -> void:
	btn.custom_minimum_size = min_size
	btn.add_theme_font_override("font", UiSkin.system_ui_font())
	btn.add_theme_font_size_override("font_size", font_size)
	btn.add_theme_color_override("font_color", Color(0.92, 0.94, 0.98, 1.0))
	btn.add_theme_color_override("font_hover_color", Color(1.0, 1.0, 1.0, 1.0))
	btn.add_theme_color_override("font_focus_color", Color(1.0, 1.0, 1.0, 1.0))
	btn.add_theme_color_override("font_pressed_color", Color(1.0, 1.0, 1.0, 1.0))
	btn.add_theme_color_override("font_disabled_color", Color(0.56, 0.59, 0.66, 0.85))
	btn.add_theme_stylebox_override("normal", boxes["normal"])
	btn.add_theme_stylebox_override("hover", boxes["hover"])
	btn.add_theme_stylebox_override("pressed", boxes["pressed"])
	if boxes.has("disabled"):
		btn.add_theme_stylebox_override("disabled", boxes["disabled"])
	btn.add_theme_stylebox_override("focus", boxes["focus"])


func _create_modal_shell(
		modal_name: String,
		z_idx: int,
		dim_alpha: float,
		panel_half_size: Vector2,
		use_card_style: bool,
		margins: Array,
		separation: int,
		full_rect_margins: Array = []
	) -> Dictionary:
	var root := Control.new()
	root.name = modal_name
	root.z_index = z_idx
	root.mouse_filter = Control.MOUSE_FILTER_STOP
	root.set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
	root.visible = false
	add_child(root)

	var dim := ColorRect.new()
	dim.color = Color(0.0, 0.0, 0.0, dim_alpha)
	dim.mouse_filter = Control.MOUSE_FILTER_IGNORE
	dim.set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
	root.add_child(dim)

	var panel := PanelContainer.new()
	if full_rect_margins.size() == 4:
		panel.set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
		panel.offset_left = float(full_rect_margins[0])
		panel.offset_top = float(full_rect_margins[1])
		panel.offset_right = -float(full_rect_margins[2])
		panel.offset_bottom = -float(full_rect_margins[3])
	else:
		_layout_centered_modal(panel, panel_half_size)
		if modal_name != "SystemSettingsModal":
			_centered_modal_shells.append({"panel": panel, "half_size": panel_half_size})
	if use_card_style:
		panel.add_theme_stylebox_override("panel", _make_modal_card_style())
	root.add_child(panel)

	var margin := MarginContainer.new()
	margin.add_theme_constant_override("margin_left", margins[0])
	margin.add_theme_constant_override("margin_top", margins[1])
	margin.add_theme_constant_override("margin_right", margins[2])
	margin.add_theme_constant_override("margin_bottom", margins[3])
	panel.add_child(margin)

	var column := VBoxContainer.new()
	column.add_theme_constant_override("separation", separation)
	if full_rect_margins.size() != 4 and modal_name != "SystemSettingsModal":
		var scroll := ScrollContainer.new()
		scroll.horizontal_scroll_mode = ScrollContainer.SCROLL_MODE_DISABLED
		scroll.vertical_scroll_mode = ScrollContainer.SCROLL_MODE_AUTO
		scroll.size_flags_horizontal = Control.SIZE_EXPAND_FILL
		scroll.size_flags_vertical = Control.SIZE_EXPAND_FILL
		margin.add_child(scroll)
		column.size_flags_horizontal = Control.SIZE_EXPAND_FILL
		column.size_flags_vertical = Control.SIZE_EXPAND_FILL
		scroll.add_child(column)
	else:
		margin.add_child(column)
	return {"root": root, "panel": panel, "column": column}


func _build_save_confirm() -> void:
	if _save_confirm_root != null:
		return
	var shell := _create_modal_shell("SaveOverwriteConfirm", 135, 0.72, Vector2(280.0, 146.0), true, [28, 22, 28, 20], 12)
	_save_confirm_root = shell["root"]
	var column: VBoxContainer = shell["column"]

	_save_confirm_title = Label.new()
	_save_confirm_title.text = "存档槽 1"
	_save_confirm_title.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	_save_confirm_title.add_theme_font_override("font", UiSkin.system_ui_bold_font())
	_save_confirm_title.add_theme_font_size_override("font_size", 26)
	_save_confirm_title.add_theme_color_override("font_color", Color(0.96, 0.97, 0.99, 1.0))
	column.add_child(_save_confirm_title)

	_save_confirm_label = Label.new()
	_save_confirm_label.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	_save_confirm_label.vertical_alignment = VERTICAL_ALIGNMENT_CENTER
	_save_confirm_label.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	_save_confirm_label.size_flags_vertical = Control.SIZE_EXPAND_FILL
	_save_confirm_label.add_theme_font_override("font", UiSkin.system_ui_font())
	_save_confirm_label.add_theme_font_size_override("font_size", 18)
	_save_confirm_label.add_theme_color_override("font_color", Color(0.84, 0.86, 0.90, 1.0))
	column.add_child(_save_confirm_label)

	var buttons := HBoxContainer.new()
	buttons.add_theme_constant_override("separation", 18)
	buttons.alignment = BoxContainer.ALIGNMENT_CENTER
	column.add_child(buttons)

	var boxes := _modal_button_boxes()

	_save_confirm_save_btn = Button.new()
	_save_confirm_save_btn.text = "保存到此槽"
	_style_modal_button(_save_confirm_save_btn, boxes)
	_save_confirm_save_btn.pressed.connect(confirm_save_overwrite)
	buttons.add_child(_save_confirm_save_btn)

	_save_confirm_load_btn = Button.new()
	_save_confirm_load_btn.text = "读取此存档"
	_style_modal_button(_save_confirm_load_btn, boxes)
	_save_confirm_load_btn.pressed.connect(confirm_save_load)
	buttons.add_child(_save_confirm_load_btn)

	_save_confirm_cancel = Button.new()
	_save_confirm_cancel.text = "取消"
	_style_modal_button(_save_confirm_cancel, boxes)
	_save_confirm_cancel.pressed.connect(cancel_save_overwrite)
	buttons.add_child(_save_confirm_cancel)

	var danger_row := HBoxContainer.new()
	danger_row.alignment = BoxContainer.ALIGNMENT_CENTER
	column.add_child(danger_row)

	_save_confirm_delete_btn = Button.new()
	_save_confirm_delete_btn.name = "DeleteSaveSlotButton"
	_save_confirm_delete_btn.text = "删除此存档"
	_style_modal_button(_save_confirm_delete_btn, _modal_danger_button_boxes(), Vector2(148, 36), 15)
	_save_confirm_delete_btn.add_theme_color_override("font_color", Color(1.0, 0.78, 0.78, 1.0))
	_save_confirm_delete_btn.visible = false
	_save_confirm_delete_btn.pressed.connect(open_save_delete_confirm)
	danger_row.add_child(_save_confirm_delete_btn)


func _build_save_delete_confirm() -> void:
	if _save_delete_confirm_root != null:
		return
	var shell := _create_modal_shell("SaveDeleteConfirm", 138, 0.76, Vector2(260.0, 118.0), true, [26, 22, 26, 22], 14)
	_save_delete_confirm_root = shell["root"]
	var column: VBoxContainer = shell["column"]

	var title := Label.new()
	title.text = "确认删除存档？"
	title.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	title.add_theme_font_override("font", UiSkin.system_ui_bold_font())
	title.add_theme_font_size_override("font_size", 24)
	title.add_theme_color_override("font_color", Color(1.0, 0.80, 0.80, 1.0))
	column.add_child(title)

	_save_delete_confirm_label = Label.new()
	_save_delete_confirm_label.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	_save_delete_confirm_label.vertical_alignment = VERTICAL_ALIGNMENT_CENTER
	_save_delete_confirm_label.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	_save_delete_confirm_label.size_flags_vertical = Control.SIZE_EXPAND_FILL
	_save_delete_confirm_label.add_theme_font_override("font", UiSkin.system_ui_font())
	_save_delete_confirm_label.add_theme_font_size_override("font_size", 17)
	_save_delete_confirm_label.add_theme_color_override("font_color", Color(0.90, 0.92, 0.96, 1.0))
	column.add_child(_save_delete_confirm_label)

	var buttons := HBoxContainer.new()
	buttons.add_theme_constant_override("separation", 18)
	buttons.alignment = BoxContainer.ALIGNMENT_CENTER
	column.add_child(buttons)

	_save_delete_confirm_cancel_btn = Button.new()
	_save_delete_confirm_cancel_btn.name = "SaveDeleteCancelButton"
	_save_delete_confirm_cancel_btn.text = "取消"
	_style_modal_button(_save_delete_confirm_cancel_btn, _modal_button_boxes(), Vector2(140, 42), 17)
	_save_delete_confirm_cancel_btn.pressed.connect(cancel_save_delete_confirm)
	buttons.add_child(_save_delete_confirm_cancel_btn)

	_save_delete_confirm_ok_btn = Button.new()
	_save_delete_confirm_ok_btn.name = "SaveDeleteConfirmButton"
	_save_delete_confirm_ok_btn.text = "确认删除"
	_style_modal_button(_save_delete_confirm_ok_btn, _modal_danger_button_boxes(), Vector2(140, 42), 17)
	_save_delete_confirm_ok_btn.add_theme_color_override("font_color", Color(1.0, 0.82, 0.82, 1.0))
	_save_delete_confirm_ok_btn.pressed.connect(confirm_save_delete)
	buttons.add_child(_save_delete_confirm_ok_btn)


func save_confirm_open() -> bool:
	return _save_confirm_open


func save_delete_confirm_open() -> bool:
	return _save_delete_confirm_open


func open_save_confirm(slot: int, pointer_pos: Vector2 = Vector2.ZERO, is_pointer: bool = false, slot_exists: bool = true, is_load_mode: bool = false, in_title: bool = false) -> void:
	if is_load_mode and not slot_exists:
		return
	close_other_modals("save_confirm")
	_build_save_confirm()
	cancel_save_delete_confirm()
	var can_delete := in_title and slot_exists and is_load_mode and slot > 0
	_save_confirm_slot = maxi(1, slot)
	_save_confirm_pos = pointer_pos
	_save_confirm_is_pointer = is_pointer
	_save_confirm_slot_exists = slot_exists
	_save_confirm_is_load_mode = is_load_mode
	_save_confirm_in_title = in_title
	if _save_confirm_title != null:
		_save_confirm_title.text = "存档槽 %d" % _save_confirm_slot
	if _save_confirm_label != null:
		_save_confirm_label.text = "该槽位已有存档。" if slot_exists else "该槽位为空。"
	if _save_confirm_save_btn != null:
		_save_confirm_save_btn.visible = not is_load_mode
	if _save_confirm_load_btn != null:
		_save_confirm_load_btn.visible = slot_exists
	if _save_confirm_cancel != null:
		_save_confirm_cancel.visible = true
	if _save_confirm_delete_btn != null:
		_save_confirm_delete_btn.visible = can_delete
	if _save_confirm_root != null:
		_save_confirm_root.visible = true
	_save_confirm_open = true
	if not _touch_ui_enabled and is_inside_tree():
		if is_load_mode and _save_confirm_load_btn != null:
			_save_confirm_load_btn.grab_focus()
		elif slot_exists and _save_confirm_cancel != null:
			_save_confirm_cancel.grab_focus()
		elif _save_confirm_save_btn != null:
			_save_confirm_save_btn.grab_focus()


func open_save_delete_confirm() -> bool:
	if not _save_confirm_open or not _save_confirm_in_title or not _save_confirm_is_load_mode \
			or not _save_confirm_slot_exists or _save_confirm_slot <= 0:
		return false
	if _save_confirm_delete_btn == null or not _save_confirm_delete_btn.visible:
		return false
	_build_save_delete_confirm()
	if _save_delete_confirm_label != null:
		_save_delete_confirm_label.text = "确认删除槽位 %02d？此操作不可撤销" % _save_confirm_slot
	if _save_delete_confirm_root != null:
		_save_delete_confirm_root.visible = true
	_save_delete_confirm_open = true
	if _save_delete_confirm_cancel_btn != null and is_inside_tree():
		_save_delete_confirm_cancel_btn.grab_focus()
	return true


func cancel_save_delete_confirm() -> void:
	if not _save_delete_confirm_open:
		return
	_save_delete_confirm_open = false
	if _save_delete_confirm_root != null:
		_save_delete_confirm_root.visible = false
	if not _touch_ui_enabled and _save_confirm_open and _save_confirm_cancel != null and is_inside_tree():
		_save_confirm_cancel.grab_focus()


func confirm_save_delete() -> bool:
	if not _save_delete_confirm_open or not _save_confirm_open or not _save_confirm_in_title or _save_confirm_slot <= 0:
		return false
	var target_slot := _save_confirm_slot
	_save_delete_confirm_open = false
	if _save_delete_confirm_root != null:
		_save_delete_confirm_root.visible = false
	_save_confirm_open = false
	if _save_confirm_root != null:
		_save_confirm_root.visible = false
	save_delete_confirmed.emit(target_slot)
	return true


func cancel_save_overwrite() -> void:
	cancel_save_delete_confirm()
	if not _save_confirm_open:
		return
	_save_confirm_open = false
	if _save_confirm_root != null:
		_save_confirm_root.visible = false
	save_overwrite_cancelled.emit()


func confirm_save_overwrite() -> bool:
	cancel_save_delete_confirm()
	if not _save_confirm_open:
		return false
	_save_confirm_open = false
	if _save_confirm_root != null:
		_save_confirm_root.visible = false
	save_overwrite_confirmed.emit(_save_confirm_slot, _save_confirm_pos, _save_confirm_is_pointer)
	return true


func confirm_save_load() -> bool:
	cancel_save_delete_confirm()
	if not _save_confirm_open:
		return false
	_save_confirm_open = false
	if _save_confirm_root != null:
		_save_confirm_root.visible = false
	save_load_confirmed.emit(_save_confirm_slot)
	return true


func save_confirm_mode_state() -> Dictionary:
	return {
		"open": _save_confirm_open,
		"slot": _save_confirm_slot,
		"in_title": _save_confirm_in_title,
		"title": _save_confirm_title.text if _save_confirm_title != null else "",
		"body": _save_confirm_label.text if _save_confirm_label != null else "",
		"can_save": _save_confirm_open and _save_confirm_save_btn != null and _save_confirm_save_btn.visible,
		"can_load": _save_confirm_open and _save_confirm_load_btn != null and _save_confirm_load_btn.visible,
		"can_cancel": _save_confirm_open and _save_confirm_cancel != null and _save_confirm_cancel.visible,
		"can_delete": _save_confirm_open and _save_confirm_delete_btn != null and _save_confirm_delete_btn.visible,
		"delete_confirm_open": _save_delete_confirm_open,
	}


func _build_quit_confirm() -> void:
	if _quit_confirm_root != null:
		return
	var shell := _create_modal_shell("QuitConfirm", 135, 0.72, Vector2(220.0, 84.0), false, [16, 16, 16, 16], 12)
	_quit_confirm_root = shell["root"]
	var column: VBoxContainer = shell["column"]

	var title := Label.new()
	title.text = "退出游戏？"
	title.add_theme_font_size_override("font_size", 20)
	column.add_child(title)

	var question := Label.new()
	question.text = "确定要退出游戏吗？"
	question.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	column.add_child(question)

	var buttons := HBoxContainer.new()
	buttons.add_theme_constant_override("separation", 8)
	buttons.alignment = BoxContainer.ALIGNMENT_END
	column.add_child(buttons)

	_quit_confirm_cancel = Button.new()
	_quit_confirm_cancel.text = "取消"
	_quit_confirm_cancel.pressed.connect(cancel_quit)
	buttons.add_child(_quit_confirm_cancel)

	var ok_btn := Button.new()
	ok_btn.text = "退出"
	ok_btn.pressed.connect(confirm_quit)
	buttons.add_child(ok_btn)


func quit_confirm_open() -> bool:
	return _quit_confirm_open


func open_quit_confirm() -> void:
	close_other_modals("quit_confirm")
	_build_quit_confirm()
	if _quit_confirm_root != null:
		_quit_confirm_root.visible = true
	_quit_confirm_open = true
	if not _touch_ui_enabled and _quit_confirm_cancel != null and is_inside_tree():
		_quit_confirm_cancel.grab_focus()


func cancel_quit() -> void:
	if not _quit_confirm_open:
		return
	_quit_confirm_open = false
	if _quit_confirm_root != null:
		_quit_confirm_root.visible = false
	quit_cancelled.emit()


func confirm_quit() -> bool:
	if not _quit_confirm_open:
		return false
	_quit_confirm_open = false
	if _quit_confirm_root != null:
		_quit_confirm_root.visible = false
	quit_confirmed.emit()
	return true


# Save-Page Extension Bar.

func _build_save_page_bar() -> void:
	if _save_bar_root != null:
		return
	_save_bar_root = PanelContainer.new()
	_save_bar_root.name = "SavePageBar"
	_save_bar_root.z_index = 96
	_save_bar_root.visible = false
	_save_bar_root.mouse_filter = Control.MOUSE_FILTER_STOP
	var empty_panel := StyleBoxEmpty.new()
	_save_bar_root.add_theme_stylebox_override("panel", empty_panel)
	add_child(_save_bar_root)

	var vbox := VBoxContainer.new()
	vbox.add_theme_constant_override("separation", 6)
	vbox.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	vbox.mouse_filter = Control.MOUSE_FILTER_IGNORE
	_save_bar_root.add_child(vbox)

	var boxes := _modal_button_boxes()
	_save_bar_button = Button.new()
	_style_modal_button(_save_bar_button, boxes, Vector2(216, 44), 17)
	_save_bar_button.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_save_bar_button.mouse_filter = Control.MOUSE_FILTER_STOP
	_save_bar_button.focus_mode = Control.FOCUS_ALL
	_save_bar_button.pressed.connect(func() -> void:
		if _save_bar_in_title:
			save_page_transfer_requested.emit()
		else:
			save_page_return_title_requested.emit()
	)
	vbox.add_child(_save_bar_button)

	var quick_row := HBoxContainer.new()
	quick_row.add_theme_constant_override("separation", 8)
	quick_row.alignment = BoxContainer.ALIGNMENT_CENTER
	quick_row.mouse_filter = Control.MOUSE_FILTER_IGNORE
	vbox.add_child(quick_row)

	_save_bar_quicksave_btn = Button.new()
	_save_bar_quicksave_btn.text = "快速存档"
	_style_modal_button(_save_bar_quicksave_btn, boxes, Vector2(104, 36), 15)
	_save_bar_quicksave_btn.mouse_filter = Control.MOUSE_FILTER_STOP
	_save_bar_quicksave_btn.focus_mode = Control.FOCUS_ALL
	_save_bar_quicksave_btn.pressed.connect(func() -> void:
		save_page_quick_save_requested.emit()
	)
	quick_row.add_child(_save_bar_quicksave_btn)

	_save_bar_quickload_btn = Button.new()
	_save_bar_quickload_btn.text = "快速读档"
	_style_modal_button(_save_bar_quickload_btn, boxes, Vector2(104, 36), 15)
	_save_bar_quickload_btn.mouse_filter = Control.MOUSE_FILTER_STOP
	_save_bar_quickload_btn.focus_mode = Control.FOCUS_ALL
	_save_bar_quickload_btn.pressed.connect(func() -> void:
		save_page_quick_load_requested.emit()
	)
	quick_row.add_child(_save_bar_quickload_btn)
	_layout_save_page_bar()


# Position the two-row shortcut bar between CE94's autosave notice (y=100..300)
# and the shifted hover preview card (y=402..546), keeping clear of the right page arrow (x>=976).
func _layout_save_page_bar() -> void:
	if _save_bar_root == null:
		return
	var right_inset := float(_safe_insets.get("right", 0.0))
	var bar_w := 216.0
	var bar_h := 86.0
	var bar_x := minf(732.0, 1008.0 - right_inset - bar_w)
	_save_bar_root.position = Vector2(bar_x, 307.0)
	_save_bar_root.size = Vector2(bar_w, bar_h)


func update_save_page_bar(visible_flag: bool, in_title: bool, can_quick: bool = false) -> void:
	if not visible_flag and _save_bar_root == null:
		return
	_build_save_page_bar()
	if _save_bar_state_valid \
			and _save_bar_last_visible == visible_flag \
			and _save_bar_last_in_title == in_title \
			and _save_bar_last_can_quick == can_quick:
		return
	_save_bar_state_valid = true
	_save_bar_last_visible = visible_flag
	_save_bar_last_in_title = in_title
	_save_bar_last_can_quick = can_quick
	_save_bar_in_title = in_title
	if _save_bar_button != null:
		_save_bar_button.text = "导入 / 导出存档" if in_title else "回到标题"
	if _save_bar_quicksave_btn != null:
		_save_bar_quicksave_btn.disabled = in_title or not can_quick
	if _save_bar_quickload_btn != null:
		_save_bar_quickload_btn.disabled = not can_quick
	if _save_bar_root != null:
		_save_bar_root.visible = visible_flag and not _cg_ui_hidden


func save_page_bar_rect() -> Rect2:
	if _save_bar_root == null or not _save_bar_root.visible:
		return Rect2()
	return Rect2(_save_bar_root.position, _save_bar_root.size)


# Mobile Quick Drawer (2-tier layout; DrawerTab stays fixed at 64x34 z=96).

func _build_drawer() -> void:
	if _drawer_root != null:
		return
	var boxes := _modal_button_boxes()
	_drawer_tab = Button.new()
	_drawer_tab.name = "DrawerTab"
	_drawer_tab.text = "菜单"
	_drawer_tab.z_index = 96
	_style_modal_button(_drawer_tab, boxes, Vector2(64, 34), 16)
	_drawer_tab.size = Vector2(64, 34)
	_drawer_tab.visible = false
	_drawer_tab.pressed.connect(toggle_drawer)
	add_child(_drawer_tab)

	_drawer_root = Control.new()
	_drawer_root.name = "MobileQuickDrawer"
	_drawer_root.z_index = 125
	_drawer_root.mouse_filter = Control.MOUSE_FILTER_STOP
	_drawer_root.set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
	_drawer_root.visible = false
	add_child(_drawer_root)

	var scrim := Button.new()
	scrim.flat = true
	scrim.text = ""
	scrim.set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
	scrim.pressed.connect(close_drawer)
	_drawer_root.add_child(scrim)

	_drawer_panel = PanelContainer.new()
	_drawer_panel.add_theme_stylebox_override("panel", _make_modal_card_style())
	_drawer_root.add_child(_drawer_panel)

	var margin := MarginContainer.new()
	margin.add_theme_constant_override("margin_left", 8)
	margin.add_theme_constant_override("margin_right", 8)
	margin.add_theme_constant_override("margin_top", 10)
	margin.add_theme_constant_override("margin_bottom", 10)
	_drawer_panel.add_child(margin)

	var outer_col := VBoxContainer.new()
	outer_col.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	outer_col.size_flags_vertical = Control.SIZE_EXPAND_FILL
	outer_col.add_theme_constant_override("separation", 8)
	margin.add_child(outer_col)

	var header := Label.new()
	header.text = "快捷菜单"
	header.add_theme_font_override("font", UiSkin.system_ui_bold_font())
	header.add_theme_font_size_override("font_size", 18)
	header.add_theme_color_override("font_color", Color(0.96, 0.97, 0.99, 1.0))
	outer_col.add_child(header)

	var scroll := ScrollContainer.new()
	scroll.horizontal_scroll_mode = ScrollContainer.SCROLL_MODE_DISABLED
	scroll.vertical_scroll_mode = ScrollContainer.SCROLL_MODE_AUTO
	scroll.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	scroll.size_flags_vertical = Control.SIZE_EXPAND_FILL
	outer_col.add_child(scroll)
	_drawer_scroll = scroll

	var col := VBoxContainer.new()
	col.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	col.add_theme_constant_override("separation", 8)
	scroll.add_child(col)

	_drawer_gameplay_box = VBoxContainer.new()
	_drawer_gameplay_box.name = "DrawerGameplaySection"
	_drawer_gameplay_box.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_drawer_gameplay_box.add_theme_constant_override("separation", 8)
	col.add_child(_drawer_gameplay_box)

	_drawer_thumb_grid = GridContainer.new()
	_drawer_thumb_grid.name = "DrawerThumbGrid"
	_drawer_thumb_grid.columns = 2
	_drawer_thumb_grid.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_drawer_thumb_grid.add_theme_constant_override("h_separation", 8)
	_drawer_thumb_grid.add_theme_constant_override("v_separation", 8)
	_drawer_gameplay_box.add_child(_drawer_thumb_grid)

	_drawer_quicksave_btn = Button.new()
	_drawer_quicksave_btn.text = "快存"
	_drawer_quicksave_btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_style_modal_button(_drawer_quicksave_btn, boxes, Vector2(110, 44), 15)
	_drawer_quicksave_btn.pressed.connect(func() -> void: _emit_drawer_action("quick_save"))
	_drawer_thumb_grid.add_child(_drawer_quicksave_btn)

	_drawer_quickload_btn = Button.new()
	_drawer_quickload_btn.text = "快读"
	_drawer_quickload_btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_style_modal_button(_drawer_quickload_btn, boxes, Vector2(110, 44), 15)
	_drawer_quickload_btn.pressed.connect(func() -> void: _emit_drawer_action("quick_load"))
	_drawer_thumb_grid.add_child(_drawer_quickload_btn)

	_drawer_backlog_btn = Button.new()
	_drawer_backlog_btn.text = "消息回顾"
	_drawer_backlog_btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_style_modal_button(_drawer_backlog_btn, boxes, Vector2(110, 44), 15)
	_drawer_backlog_btn.pressed.connect(func() -> void: _emit_drawer_action("backlog"))
	_drawer_thumb_grid.add_child(_drawer_backlog_btn)

	_drawer_hide_ui_btn = Button.new()
	_drawer_hide_ui_btn.text = "隐藏UI赏CG"
	_drawer_hide_ui_btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_style_modal_button(_drawer_hide_ui_btn, boxes, Vector2(110, 44), 14)
	_drawer_hide_ui_btn.pressed.connect(func() -> void: _emit_drawer_action("hide_ui_cg"))
	_drawer_thumb_grid.add_child(_drawer_hide_ui_btn)

	_drawer_auto_row = HBoxContainer.new()
	_drawer_auto_row.name = "DrawerAutoReadRow"
	_drawer_auto_row.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_drawer_auto_row.add_theme_constant_override("separation", 6)
	_drawer_gameplay_box.add_child(_drawer_auto_row)

	_drawer_auto_read_btn = Button.new()
	_drawer_auto_read_btn.text = "自动播放: 关"
	_drawer_auto_read_btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_style_modal_button(_drawer_auto_read_btn, boxes, Vector2(140, 44), 14)
	_drawer_auto_read_btn.pressed.connect(func() -> void: _emit_drawer_action("toggle_auto_read"))
	_drawer_auto_row.add_child(_drawer_auto_read_btn)

	_drawer_auto_speed_btn = Button.new()
	_drawer_auto_speed_btn.text = "速度: 中"
	_style_modal_button(_drawer_auto_speed_btn, boxes, Vector2(82, 44), 14)
	_drawer_auto_speed_btn.pressed.connect(func() -> void: _emit_drawer_action("auto_read_speed"))
	_drawer_auto_row.add_child(_drawer_auto_speed_btn)

	var mid_col := VBoxContainer.new()
	mid_col.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	mid_col.add_theme_constant_override("separation", 6)
	col.add_child(mid_col)

	_drawer_transfer_btn = Button.new()
	_drawer_transfer_btn.text = "存档导入/导出"
	_drawer_transfer_btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_style_modal_button(_drawer_transfer_btn, boxes, Vector2(0, 40), 15)
	_drawer_transfer_btn.pressed.connect(func() -> void: _emit_drawer_action("save_transfer"))
	mid_col.add_child(_drawer_transfer_btn)

	_drawer_mods_btn = Button.new()
	_drawer_mods_btn.text = "Mod 管理"
	_drawer_mods_btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_style_modal_button(_drawer_mods_btn, boxes, Vector2(0, 40), 15)
	_drawer_mods_btn.pressed.connect(func() -> void: _emit_drawer_action("mod_manager"))
	mid_col.add_child(_drawer_mods_btn)

	_drawer_settings_btn = Button.new()
	_drawer_settings_btn.text = "系统设置"
	_drawer_settings_btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_style_modal_button(_drawer_settings_btn, boxes, Vector2(0, 40), 15)
	_drawer_settings_btn.pressed.connect(func() -> void: _emit_drawer_action("system_settings"))
	mid_col.add_child(_drawer_settings_btn)

	_drawer_title_btn = Button.new()
	_drawer_title_btn.text = "返回标题"
	_drawer_title_btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_style_modal_button(_drawer_title_btn, boxes, Vector2(0, 40), 15)
	_drawer_title_btn.pressed.connect(func() -> void: _emit_drawer_action("return_title"))
	mid_col.add_child(_drawer_title_btn)

	_drawer_close_btn = Button.new()
	_drawer_close_btn.name = "DrawerCloseButton"
	_drawer_close_btn.text = "收起菜单"
	_drawer_close_btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_style_modal_button(_drawer_close_btn, boxes, Vector2(0, 40), 15)
	_drawer_close_btn.pressed.connect(close_drawer)
	outer_col.add_child(_drawer_close_btn)

	_apply_drawer_mode_visibility(_drawer_last_in_title)
	_layout_drawer()


func _apply_drawer_mode_visibility(in_title: bool) -> void:
	if _drawer_gameplay_box != null:
		_drawer_gameplay_box.visible = not in_title
	if _drawer_mods_btn != null:
		_drawer_mods_btn.visible = in_title
	if _drawer_title_btn != null:
		_drawer_title_btn.visible = not in_title


func _layout_drawer() -> void:
	var left_inset := float(_safe_insets.get("left", 0.0))
	var top_inset := float(_safe_insets.get("top", 0.0))
	var bottom_inset := float(_safe_insets.get("bottom", 0.0))
	if _drawer_tab != null:
		# Title header bar occupies y=0..28 -> place below at y=36..70; save header occupies y=0..68 -> center at y=17..51.
		var base_y := 36.0 if _drawer_tab_context == "title" else 17.0
		_drawer_tab.position = Vector2(12.0 + left_inset, maxf(base_y, 8.0 + top_inset))
		_drawer_tab.size = Vector2(64.0, 34.0)
		_drawer_tab.visible = _touch_ui_enabled and _drawer_tab_context != "hidden" and not _drawer_open and not is_modal_open() and not _cg_ui_hidden
	if _drawer_panel != null:
		_drawer_panel.position = Vector2(12.0 + left_inset, 12.0 + top_inset)
		_drawer_panel.size = Vector2(252.0, maxf(180.0, 552.0 - top_inset - bottom_inset))


func _emit_drawer_action(action: String) -> void:
	if action != "perf_tier" and action != "low_power_idle" and action != "scale_mode" and action != "auto_read_speed" \
			and action != "gamepad_swap" and action != "gamepad_cursor_sens":
		close_drawer()
	drawer_action_requested.emit(action)


func set_touch_ui_enabled(enabled: bool) -> void:
	_touch_ui_enabled = enabled
	_drawer_state_valid = false
	if enabled and _drawer_root == null:
		_build_drawer()
	_sync_gesture_guide_visibility()
	_sync_touch_hint_labels()
	_layout_drawer()


func _build_drawer_gesture_card(parent_col: VBoxContainer) -> void:
	_load_mobile_hints()
	_drawer_gesture_card = PanelContainer.new()
	_drawer_gesture_card.name = "DrawerGestureGuideCard"
	var card_style := StyleBoxFlat.new()
	card_style.bg_color = Color(0.10, 0.12, 0.16, 0.94)
	card_style.border_color = Color(0.36, 0.42, 0.52, 0.85)
	card_style.set_border_width_all(1)
	card_style.set_corner_radius_all(4)
	_drawer_gesture_card.add_theme_stylebox_override("panel", card_style)
	parent_col.add_child(_drawer_gesture_card)

	var card_margin := MarginContainer.new()
	for side in ["left", "right"]:
		card_margin.add_theme_constant_override("margin_" + side, 10)
	for side in ["top", "bottom"]:
		card_margin.add_theme_constant_override("margin_" + side, 8)
	_drawer_gesture_card.add_child(card_margin)

	var card_col := VBoxContainer.new()
	card_col.add_theme_constant_override("separation", 4)
	card_margin.add_child(card_col)

	for tip in [
		"单点：确认 / 对话推进",
		"双指轻点 / 空白双击：取消 / 返回",
		"长按：快进 / 长按学技能",
		"双指下滑：开关快捷菜单",
		"双指捏合 / 上滑：隐藏对话框看 CG",
	]:
		var lbl := Label.new()
		lbl.text = tip
		lbl.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
		lbl.add_theme_font_override("font", UiSkin.system_ui_font())
		lbl.add_theme_font_size_override("font_size", 13)
		lbl.add_theme_color_override("font_color", Color(0.86, 0.90, 0.96, 1.0))
		card_col.add_child(lbl)

	var dismiss_btn := Button.new()
	dismiss_btn.text = "收起提示"
	dismiss_btn.custom_minimum_size = Vector2(0, 28)
	dismiss_btn.add_theme_font_override("font", UiSkin.system_ui_font())
	dismiss_btn.add_theme_font_size_override("font_size", 13)
	dismiss_btn.pressed.connect(hide_gesture_guide_card)
	card_col.add_child(dismiss_btn)
	_sync_gesture_guide_visibility()


func _load_mobile_hints() -> void:
	if _mobile_hints_loaded:
		return
	_mobile_hints_loaded = true
	var cfg := ConfigFile.new()
	if cfg.load(_mobile_hints_path) == OK:
		_drawer_gesture_dismissed = bool(cfg.get_value("hints", "drawer_gesture_dismissed", false))
	else:
		_drawer_gesture_dismissed = false


func _save_mobile_hints() -> void:
	var cfg := ConfigFile.new()
	cfg.load(_mobile_hints_path)
	cfg.set_value("hints", "drawer_gesture_dismissed", _drawer_gesture_dismissed)
	_SaveTransferArchive.write_text_atomic(_mobile_hints_path, cfg.encode_to_text())


func _sync_gesture_guide_visibility() -> void:
	var expanded := not _drawer_gesture_dismissed
	if _drawer_gesture_card != null:
		_drawer_gesture_card.visible = expanded
	if _settings_gesture_toggle_btn != null:
		_settings_gesture_toggle_btn.text = ("▼ 触控手势指南" if expanded else "▶ 触控手势指南")


func set_mobile_hints_path(path: String) -> void:
	_mobile_hints_path = path if not path.is_empty() else MOBILE_HINTS_PATH
	_mobile_hints_loaded = false
	_load_mobile_hints()
	_sync_gesture_guide_visibility()


func gesture_guide_visible() -> bool:
	return _drawer_gesture_card != null and _drawer_gesture_card.visible


func set_gesture_guide_dismissed(dismissed: bool, persist: bool = true) -> void:
	_mobile_hints_loaded = true
	_drawer_gesture_dismissed = dismissed
	_sync_gesture_guide_visibility()
	if persist:
		_save_mobile_hints()


func hide_gesture_guide_card() -> void:
	set_gesture_guide_dismissed(true, true)


func update_drawer_state(in_title: bool, can_quick: bool, perf_label: String, scale_label: String, tab_context: Variant = "hidden", auto_read_enabled: bool = false, auto_speed_label: String = "中", gamepad_swap: bool = false, gamepad_sens_label: String = "1.0x", low_power_label: String = "关") -> void:
	if typeof(tab_context) == TYPE_BOOL:
		_drawer_tab_context = ("title" if in_title else "save") if bool(tab_context) else "hidden"
	else:
		var ctx: String = tab_context if tab_context is String else str(tab_context)
		_drawer_tab_context = ctx if (ctx == "title" or ctx == "save") else "hidden"
	if _drawer_root == null:
		_drawer_last_in_title = in_title
		_drawer_last_can_quick = can_quick
		_drawer_last_auto_read_enabled = auto_read_enabled
		_drawer_last_auto_speed_label = auto_speed_label
		return
	var modal_open := is_modal_open()
	if _drawer_state_valid \
			and _drawer_last_in_title == in_title \
			and _drawer_last_can_quick == can_quick \
			and _drawer_last_perf_label == perf_label \
			and _drawer_last_low_power_label == low_power_label \
			and _drawer_last_scale_label == scale_label \
			and _drawer_last_tab_context == _drawer_tab_context \
			and _drawer_last_touch_ui_enabled == _touch_ui_enabled \
			and _drawer_last_open == _drawer_open \
			and _drawer_last_modal_open == modal_open \
			and _drawer_last_auto_read_enabled == auto_read_enabled \
			and _drawer_last_auto_speed_label == auto_speed_label \
			and _drawer_last_gamepad_swap == gamepad_swap \
			and _drawer_last_gamepad_sens_label == gamepad_sens_label:
		return
	_drawer_state_valid = true
	_drawer_last_in_title = in_title
	_drawer_last_can_quick = can_quick
	_drawer_last_perf_label = perf_label
	_drawer_last_low_power_label = low_power_label
	_drawer_last_scale_label = scale_label
	_drawer_last_tab_context = _drawer_tab_context
	_drawer_last_touch_ui_enabled = _touch_ui_enabled
	_drawer_last_open = _drawer_open
	_drawer_last_modal_open = modal_open
	_drawer_last_auto_read_enabled = auto_read_enabled
	_drawer_last_auto_speed_label = auto_speed_label
	_drawer_last_gamepad_swap = gamepad_swap
	_drawer_last_gamepad_sens_label = gamepad_sens_label
	_apply_drawer_mode_visibility(in_title)
	if _drawer_auto_read_btn != null:
		_drawer_auto_read_btn.disabled = in_title
		_drawer_auto_read_btn.text = "自动播放: %s" % ("开" if auto_read_enabled else "关")
	if _drawer_auto_speed_btn != null:
		_drawer_auto_speed_btn.text = "速度: %s" % auto_speed_label
	if _drawer_hide_ui_btn != null:
		_drawer_hide_ui_btn.disabled = in_title
	if _drawer_quicksave_btn != null:
		_drawer_quicksave_btn.disabled = in_title or not can_quick
	if _drawer_quickload_btn != null:
		_drawer_quickload_btn.disabled = not can_quick
	if _drawer_title_btn != null:
		_drawer_title_btn.disabled = in_title
	_layout_drawer()


func set_drawer_auto_speed_label(label: String) -> void:
	_drawer_last_auto_speed_label = label
	if _drawer_auto_speed_btn != null:
		_drawer_auto_speed_btn.text = "速度: %s" % label


func _build_auto_badge() -> void:
	if _auto_badge_root != null:
		return
	_auto_badge_root = PanelContainer.new()
	_auto_badge_root.name = "AutoReadBadge"
	_auto_badge_root.z_index = 95
	_auto_badge_root.mouse_filter = Control.MOUSE_FILTER_STOP
	_auto_badge_root.mouse_default_cursor_shape = Control.CURSOR_POINTING_HAND
	_auto_badge_root.tooltip_text = "左键/轻点切换自动速度，右键关闭自动播放"
	_auto_badge_root.visible = false
	var pill := StyleBoxFlat.new()
	pill.bg_color = Color(0.08, 0.11, 0.16, 0.78)
	pill.border_color = Color(0.54, 0.84, 1.0, 0.85)
	pill.set_border_width_all(1)
	pill.set_corner_radius_all(11)
	pill.content_margin_left = 10.0
	pill.content_margin_right = 10.0
	pill.content_margin_top = 4.0
	pill.content_margin_bottom = 4.0
	_auto_badge_root.add_theme_stylebox_override("panel", pill)
	_auto_badge_root.gui_input.connect(_on_auto_badge_gui_input)
	add_child(_auto_badge_root)

	_auto_badge_label = Label.new()
	_auto_badge_label.mouse_filter = Control.MOUSE_FILTER_IGNORE
	_auto_badge_label.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	_auto_badge_label.vertical_alignment = VERTICAL_ALIGNMENT_CENTER
	_auto_badge_label.add_theme_font_override("font", UiSkin.system_ui_bold_font())
	_auto_badge_label.add_theme_font_size_override("font_size", 13)
	_auto_badge_label.add_theme_color_override("font_color", Color(0.84, 0.96, 1.0, 0.96))
	_auto_badge_label.text = "AUTO"
	_auto_badge_root.add_child(_auto_badge_label)
	_auto_badge_root.custom_minimum_size = Vector2(92.0, 28.0)
	_auto_badge_root.size = Vector2(92.0, 28.0)
	_layout_hud_overlays()


func _on_auto_badge_gui_input(event: InputEvent) -> void:
	if not auto_read_badge_visible() or is_modal_open() or _cg_ui_hidden:
		return
	if event is InputEventMouseButton:
		var mb := event as InputEventMouseButton
		if mb.device == InputEvent.DEVICE_ID_EMULATION or not mb.pressed:
			return
		if mb.button_index == MOUSE_BUTTON_LEFT:
			auto_badge_speed_requested.emit()
			if is_inside_tree() and get_viewport() != null:
				get_viewport().set_input_as_handled()
		elif mb.button_index == MOUSE_BUTTON_RIGHT:
			auto_badge_disable_requested.emit()
			if is_inside_tree() and get_viewport() != null:
				get_viewport().set_input_as_handled()


func auto_read_badge_rect() -> Rect2:
	if _auto_badge_root == null or not _auto_badge_root.visible or _cg_ui_hidden:
		return Rect2()
	var sz := _auto_badge_root.size
	if sz.x <= 0.0 or sz.y <= 0.0:
		sz = _auto_badge_root.custom_minimum_size
	return Rect2(_auto_badge_root.position, sz)


func set_auto_read_badge(active: bool, speed_label: String = "") -> void:
	_auto_badge_active = active
	if not speed_label.is_empty():
		_auto_badge_speed_label = speed_label
	if not active and _auto_badge_root == null:
		return
	_build_auto_badge()
	if _auto_badge_label != null:
		_auto_badge_label.text = "AUTO · %s" % _auto_badge_speed_label if not _auto_badge_speed_label.is_empty() else "AUTO"
	if _auto_badge_root != null:
		_auto_badge_root.visible = _auto_badge_active and not _cg_ui_hidden
		_auto_badge_root.reset_size()
		_layout_hud_overlays()


func auto_read_badge_visible() -> bool:
	return _auto_badge_root != null and _auto_badge_root.visible


func auto_read_badge_text() -> String:
	return _auto_badge_label.text if _auto_badge_label != null else ""


func drawer_open() -> bool:
	return _drawer_open


func open_drawer() -> void:
	close_other_modals("drawer")
	_build_drawer()
	_apply_drawer_mode_visibility(_drawer_last_in_title)
	if _drawer_root != null:
		_drawer_root.visible = true
	_drawer_open = true
	_layout_drawer()
	if not _touch_ui_enabled and is_inside_tree():
		if _drawer_last_in_title and _drawer_transfer_btn != null and _drawer_transfer_btn.visible:
			_drawer_transfer_btn.grab_focus()
		elif _drawer_backlog_btn != null and _drawer_backlog_btn.visible:
			_drawer_backlog_btn.grab_focus()


func close_drawer() -> void:
	if not _drawer_open:
		return
	_drawer_open = false
	_reset_touch_scroll()
	if _drawer_root != null:
		_drawer_root.visible = false
	_layout_drawer()
	drawer_closed.emit()


func toggle_drawer() -> void:
	if _drawer_open:
		close_drawer()
	else:
		open_drawer()


func _is_ios_platform() -> bool:
	if _ios_feature_override >= 0:
		return _ios_feature_override == 1
	return OS.has_feature("ios")


func _is_android_platform() -> bool:
	if _android_feature_override >= 0:
		return _android_feature_override == 1
	return OS.has_feature("android")


# System Settings Modal (4-tab unified settings: Display / Audio / Controls / Tools).

static func retail_master_step(master_pct: int) -> int:
	if master_pct <= 1:
		return 0
	return clampi(roundi(float(master_pct) / 20.0), 1, 6)


static func retail_master_pct_for_step(step: int) -> int:
	var clamped := clampi(step, 0, 6)
	if clamped <= 0:
		return 1
	return clamped * 20


static func format_retail_master_value(master_pct: int) -> String:
	var step := retail_master_step(master_pct)
	if step <= 0:
		return "0 / 6（静音）"
	return "%d / 6（%d%%）" % [step, clampi(master_pct, 0, 120)]


static func format_retail_master_label(master_pct: int) -> String:
	return "总音量（主音量 0–6 级）：%s" % format_retail_master_value(master_pct)


func _style_segment_button(btn: Button, selected: bool, min_size: Vector2 = Vector2(0, 38), font_size: int = 14) -> void:
	var boxes := _modal_active_segment_boxes() if selected else _modal_button_boxes()
	_style_modal_button(btn, boxes, min_size, font_size)
	btn.add_theme_font_override("font", UiSkin.system_ui_bold_font() if selected else UiSkin.system_ui_font())
	btn.add_theme_color_override("font_color", Color(1.0, 1.0, 1.0, 1.0) if selected else Color(0.86, 0.89, 0.94, 1.0))


func _make_settings_section_title(text: String) -> Label:
	var lbl := Label.new()
	lbl.text = text
	lbl.add_theme_font_override("font", UiSkin.system_ui_bold_font())
	lbl.add_theme_font_size_override("font_size", 15)
	lbl.add_theme_color_override("font_color", Color(0.95, 0.96, 0.99, 1.0))
	return lbl


func _make_settings_hint_label(text: String) -> Label:
	var lbl := Label.new()
	lbl.text = text
	lbl.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	lbl.add_theme_font_override("font", UiSkin.system_ui_font())
	lbl.add_theme_font_size_override("font_size", 12)
	lbl.add_theme_color_override("font_color", Color(0.74, 0.78, 0.86, 1.0))
	return lbl


func _build_audio_tab_content(col: VBoxContainer, boxes: Dictionary) -> void:
	var slider_bg := _make_modal_style(Color(0.18, 0.20, 0.26, 1.0), Color(0.38, 0.42, 0.50, 0.9))
	slider_bg.content_margin_top = 4
	slider_bg.content_margin_bottom = 4
	var slider_fill := _make_modal_style(Color(0.42, 0.68, 0.95, 1.0), Color(0.62, 0.82, 1.0, 1.0))
	slider_fill.content_margin_top = 4
	slider_fill.content_margin_bottom = 4
	var master_fill := _make_modal_style(Color(0.86, 0.74, 0.42, 1.0), Color(0.98, 0.88, 0.60, 1.0))
	master_fill.content_margin_top = 4
	master_fill.content_margin_bottom = 4

	var master_card := PanelContainer.new()
	var card_style := _make_modal_style(Color(0.075, 0.082, 0.106, 0.92), Color(0.32, 0.35, 0.42, 0.75))
	card_style.set_content_margin_all(10)
	master_card.add_theme_stylebox_override("panel", card_style)
	col.add_child(master_card)

	var master_col := VBoxContainer.new()
	master_col.add_theme_constant_override("separation", 6)
	master_card.add_child(master_col)

	_audio_master_label = Label.new()
	_audio_master_label.text = format_retail_master_label(100)
	_audio_master_label.add_theme_font_override("font", UiSkin.system_ui_bold_font())
	_audio_master_label.add_theme_font_size_override("font_size", 15)
	_audio_master_label.add_theme_color_override("font_color", Color(0.95, 0.92, 0.78, 1.0))
	master_col.add_child(_audio_master_label)

	var master_row := HBoxContainer.new()
	master_row.add_theme_constant_override("separation", 8)
	master_row.alignment = BoxContainer.ALIGNMENT_CENTER
	master_col.add_child(master_row)

	var master_minus_btn := Button.new()
	master_minus_btn.text = "-"
	_style_modal_button(master_minus_btn, boxes, Vector2(38, 36), 18)
	master_minus_btn.pressed.connect(func() -> void: adjust_audio_master_step(-1))
	master_row.add_child(master_minus_btn)

	_audio_master_slider = HSlider.new()
	_audio_master_slider.min_value = 0.0
	_audio_master_slider.max_value = 6.0
	_audio_master_slider.step = 1.0
	_audio_master_slider.value = float(_audio_master_step)
	_audio_master_slider.scrollable = true
	_audio_master_slider.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_audio_master_slider.size_flags_vertical = Control.SIZE_SHRINK_CENTER
	_audio_master_slider.custom_minimum_size = Vector2(200, 32)
	_audio_master_slider.add_theme_stylebox_override("slider", slider_bg)
	_audio_master_slider.add_theme_stylebox_override("grabber_area", master_fill)
	_audio_master_slider.add_theme_stylebox_override("grabber_area_highlight", master_fill)
	_audio_master_slider.value_changed.connect(func(v: float) -> void:
		if _audio_syncing:
			return
		set_audio_master_step(int(round(v)))
	)
	master_row.add_child(_audio_master_slider)

	var master_plus_btn := Button.new()
	master_plus_btn.text = "+"
	_style_modal_button(master_plus_btn, boxes, Vector2(38, 36), 18)
	master_plus_btn.pressed.connect(func() -> void: adjust_audio_master_step(1))
	master_row.add_child(master_plus_btn)

	_audio_master_value_label = Label.new()
	_audio_master_value_label.text = format_retail_master_value(100)
	_audio_master_value_label.custom_minimum_size = Vector2(118, 0)
	_audio_master_value_label.horizontal_alignment = HORIZONTAL_ALIGNMENT_RIGHT
	_audio_master_value_label.vertical_alignment = VERTICAL_ALIGNMENT_CENTER
	_audio_master_value_label.add_theme_font_override("font", UiSkin.system_ui_bold_font())
	_audio_master_value_label.add_theme_font_size_override("font_size", 14)
	_audio_master_value_label.add_theme_color_override("font_color", Color(0.95, 0.92, 0.78, 1.0))
	master_row.add_child(_audio_master_value_label)

	var master_hint := _make_settings_hint_label("总音量同步游戏内 7 级主音量与左上角喇叭方块；下方三轨 0–10 独立混音叠加生效，重启后保持。")
	master_col.add_child(master_hint)

	_audio_sliders.clear()
	_audio_level_labels.clear()
	var track_names: Array[String] = ["BGM 背景音乐", "BGS 环境音", "SE  音效"]

	for ch in range(3):
		var captured_ch := ch
		var row := HBoxContainer.new()
		row.add_theme_constant_override("separation", 8)
		row.alignment = BoxContainer.ALIGNMENT_CENTER
		col.add_child(row)

		var name_lbl := Label.new()
		name_lbl.text = track_names[ch]
		name_lbl.custom_minimum_size = Vector2(114, 0)
		name_lbl.vertical_alignment = VERTICAL_ALIGNMENT_CENTER
		name_lbl.add_theme_font_override("font", UiSkin.system_ui_font())
		name_lbl.add_theme_font_size_override("font_size", 15)
		name_lbl.add_theme_color_override("font_color", Color(0.92, 0.94, 0.98, 1.0))
		row.add_child(name_lbl)

		var minus_btn := Button.new()
		minus_btn.text = "-"
		_style_modal_button(minus_btn, boxes, Vector2(38, 36), 18)
		minus_btn.pressed.connect(func() -> void: adjust_audio_track(captured_ch, -1))
		row.add_child(minus_btn)

		var slider := HSlider.new()
		slider.min_value = 0.0
		slider.max_value = 10.0
		slider.step = 1.0
		slider.value = float(_audio_levels[ch])
		slider.scrollable = true
		slider.size_flags_horizontal = Control.SIZE_EXPAND_FILL
		slider.size_flags_vertical = Control.SIZE_SHRINK_CENTER
		slider.custom_minimum_size = Vector2(180, 32)
		slider.add_theme_stylebox_override("slider", slider_bg)
		slider.add_theme_stylebox_override("grabber_area", slider_fill)
		slider.add_theme_stylebox_override("grabber_area_highlight", slider_fill)
		slider.value_changed.connect(func(v: float) -> void:
			if _audio_syncing:
				return
			set_audio_track_level(captured_ch, int(round(v)))
		)
		row.add_child(slider)
		_audio_sliders.append(slider)

		var plus_btn := Button.new()
		plus_btn.text = "+"
		_style_modal_button(plus_btn, boxes, Vector2(38, 36), 18)
		plus_btn.pressed.connect(func() -> void: adjust_audio_track(captured_ch, 1))
		row.add_child(plus_btn)

		var val_lbl := Label.new()
		val_lbl.text = "%d / 10" % _audio_levels[ch]
		val_lbl.custom_minimum_size = Vector2(62, 0)
		val_lbl.horizontal_alignment = HORIZONTAL_ALIGNMENT_RIGHT
		val_lbl.vertical_alignment = VERTICAL_ALIGNMENT_CENTER
		val_lbl.add_theme_font_override("font", UiSkin.system_ui_bold_font())
		val_lbl.add_theme_font_size_override("font_size", 15)
		val_lbl.add_theme_color_override("font_color", Color(0.92, 0.96, 1.0, 1.0))
		row.add_child(val_lbl)
		_audio_level_labels.append(val_lbl)

	var mute_row := HBoxContainer.new()
	mute_row.alignment = BoxContainer.ALIGNMENT_BEGIN
	mute_row.add_theme_constant_override("separation", 10)
	col.add_child(mute_row)

	_audio_mute_btn = Button.new()
	_audio_mute_btn.text = "一键静音"
	_style_modal_button(_audio_mute_btn, boxes, Vector2(144, 38), 15)
	_audio_mute_btn.pressed.connect(toggle_audio_mute)
	mute_row.add_child(_audio_mute_btn)


func _build_settings_modal() -> void:
	if _settings_root != null:
		return
	var shell := _create_modal_shell("SystemSettingsModal", 132, 0.72, Vector2(360.0, 238.0), true, [18, 14, 18, 14], 10)
	_settings_root = shell["root"]
	_audio_root = _settings_root
	_settings_panel = shell["panel"]
	_settings_panel.set_anchors_preset(Control.PRESET_TOP_LEFT)
	var col: VBoxContainer = shell["column"]
	var boxes := _modal_button_boxes()

	# Top 4 equal-width tabs (44px high).
	var tab_bar := HBoxContainer.new()
	tab_bar.name = "SettingsTabBar"
	tab_bar.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	tab_bar.add_theme_constant_override("separation", 6)
	col.add_child(tab_bar)

	_settings_tab_buttons.clear()
	_settings_tab_containers.clear()
	for spec in [
		{"id": "display", "label": "画面"},
		{"id": "audio", "label": "音频"},
		{"id": "controls", "label": "操控"},
		{"id": "tools", "label": "工具"},
	]:
		var tab_id: String = spec["id"]
		var btn := Button.new()
		btn.name = "SettingsTab_" + tab_id
		btn.text = spec["label"]
		btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
		_style_segment_button(btn, tab_id == _settings_active_tab, Vector2(0, 44), 16)
		btn.pressed.connect(func() -> void: select_settings_tab(tab_id))
		tab_bar.add_child(btn)
		_settings_tab_buttons[tab_id] = btn

	_settings_scroll = ScrollContainer.new()
	_settings_scroll.name = "SettingsContentScroll"
	_settings_scroll.horizontal_scroll_mode = ScrollContainer.SCROLL_MODE_DISABLED
	_settings_scroll.vertical_scroll_mode = ScrollContainer.SCROLL_MODE_AUTO
	_settings_scroll.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_settings_scroll.size_flags_vertical = Control.SIZE_EXPAND_FILL
	col.add_child(_settings_scroll)

	var content_root := VBoxContainer.new()
	content_root.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	content_root.add_theme_constant_override("separation", 10)
	_settings_scroll.add_child(content_root)

	# Tab 1: Display.
	var display_tab := VBoxContainer.new()
	display_tab.name = "SettingsTabContent_display"
	display_tab.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	display_tab.add_theme_constant_override("separation", 10)
	content_root.add_child(display_tab)
	_settings_tab_containers["display"] = display_tab

	display_tab.add_child(_make_settings_section_title("帧率档位"))
	_settings_refresh_subtitle = _make_settings_hint_label("当前设备最大刷新率：60 Hz")
	display_tab.add_child(_settings_refresh_subtitle)
	_settings_fps_row = HBoxContainer.new()
	_settings_fps_row.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_settings_fps_row.add_theme_constant_override("separation", 6)
	display_tab.add_child(_settings_fps_row)

	display_tab.add_child(_make_settings_section_title("画面缩放"))
	var scale_row := HBoxContainer.new()
	scale_row.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	scale_row.add_theme_constant_override("separation", 8)
	display_tab.add_child(scale_row)
	_settings_scale_buttons.clear()
	var scale_labels := ["整数倍", "邻近", "平滑"]
	for idx in range(scale_labels.size()):
		var captured_idx := idx
		var sbtn := Button.new()
		sbtn.text = scale_labels[idx]
		sbtn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
		_style_segment_button(sbtn, idx == 2, Vector2(0, 40), 15)
		sbtn.pressed.connect(func() -> void: settings_scale_mode_selected.emit(captured_idx))
		scale_row.add_child(sbtn)
		_settings_scale_buttons.append(sbtn)

	var lp_row := HBoxContainer.new()
	lp_row.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	lp_row.add_theme_constant_override("separation", 12)
	display_tab.add_child(lp_row)
	var lp_text_col := VBoxContainer.new()
	lp_text_col.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	lp_text_col.add_theme_constant_override("separation", 2)
	lp_text_col.add_child(_make_settings_section_title("低功耗停帧"))
	lp_text_col.add_child(_make_settings_hint_label("静止画面时自动降低刷新率以省电降热"))
	lp_row.add_child(lp_text_col)
	_settings_low_power_btn = Button.new()
	_settings_low_power_btn.name = "SettingsLowPowerToggle"
	_settings_low_power_btn.text = "关"
	_style_segment_button(_settings_low_power_btn, false, Vector2(116, 40), 15)
	_settings_low_power_btn.pressed.connect(func() -> void:
		var next_val := not bool(_settings_snapshot.get("low_power_idle", false))
		settings_low_power_toggled.emit(next_val)
	)
	lp_row.add_child(_settings_low_power_btn)

	# Tab 2: Audio (reuses existing master + 3-track mixer).
	var audio_tab := VBoxContainer.new()
	audio_tab.name = "SettingsTabContent_audio"
	audio_tab.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	audio_tab.add_theme_constant_override("separation", 10)
	content_root.add_child(audio_tab)
	_settings_tab_containers["audio"] = audio_tab
	_build_audio_tab_content(audio_tab, boxes)

	# Tab 3: Controls.
	var controls_tab := VBoxContainer.new()
	controls_tab.name = "SettingsTabContent_controls"
	controls_tab.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	controls_tab.add_theme_constant_override("separation", 10)
	content_root.add_child(controls_tab)
	_settings_tab_containers["controls"] = controls_tab

	var dt_row := HBoxContainer.new()
	dt_row.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	dt_row.add_theme_constant_override("separation", 12)
	controls_tab.add_child(dt_row)
	var dt_text_col := VBoxContainer.new()
	dt_text_col.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	dt_text_col.add_theme_constant_override("separation", 2)
	dt_text_col.add_child(_make_settings_section_title("触控选项二次确认（防误触）"))
	dt_text_col.add_child(_make_settings_hint_label("仅触控点击选项窗口生效：首次轻点高亮，2 秒内再点确认（默认关闭）"))
	dt_row.add_child(dt_text_col)
	_settings_touch_double_tap_btn = Button.new()
	_settings_touch_double_tap_btn.name = "SettingsTouchDoubleTapToggle"
	_settings_touch_double_tap_btn.text = "关"
	_style_segment_button(_settings_touch_double_tap_btn, false, Vector2(116, 40), 15)
	_settings_touch_double_tap_btn.pressed.connect(func() -> void:
		var next_val := not bool(_settings_snapshot.get("touch_choice_double_tap", false))
		settings_touch_double_tap_toggled.emit(next_val)
	)
	dt_row.add_child(_settings_touch_double_tap_btn)

	controls_tab.add_child(_make_settings_section_title("自动播放速度"))
	var auto_speed_row := HBoxContainer.new()
	auto_speed_row.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	auto_speed_row.add_theme_constant_override("separation", 8)
	controls_tab.add_child(auto_speed_row)
	_settings_auto_speed_buttons.clear()
	var speed_labels := ["慢", "中", "快"]
	for sp_idx in range(speed_labels.size()):
		var captured_sp := sp_idx
		var sp_btn := Button.new()
		sp_btn.text = speed_labels[sp_idx]
		sp_btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
		_style_segment_button(sp_btn, sp_idx == 1, Vector2(0, 38), 15)
		sp_btn.pressed.connect(func() -> void: settings_auto_read_speed_selected.emit(captured_sp))
		auto_speed_row.add_child(sp_btn)
		_settings_auto_speed_buttons.append(sp_btn)

	_settings_gesture_toggle_btn = Button.new()
	_settings_gesture_toggle_btn.name = "SettingsGestureGuideToggle"
	_settings_gesture_toggle_btn.alignment = HORIZONTAL_ALIGNMENT_LEFT
	_settings_gesture_toggle_btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_style_modal_button(_settings_gesture_toggle_btn, boxes, Vector2(0, 36), 14)
	_settings_gesture_toggle_btn.pressed.connect(func() -> void:
		set_gesture_guide_dismissed(not _drawer_gesture_dismissed, true)
	)
	controls_tab.add_child(_settings_gesture_toggle_btn)
	_build_drawer_gesture_card(controls_tab)

	_settings_gamepad_toggle_btn = Button.new()
	_settings_gamepad_toggle_btn.name = "SettingsGamepadToggle"
	_settings_gamepad_toggle_btn.text = "▶ 手柄设置（试验性）"
	_settings_gamepad_toggle_btn.alignment = HORIZONTAL_ALIGNMENT_LEFT
	_settings_gamepad_toggle_btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_style_modal_button(_settings_gamepad_toggle_btn, boxes, Vector2(0, 36), 14)
	_settings_gamepad_toggle_btn.pressed.connect(func() -> void:
		_settings_gamepad_user_toggled = true
		_settings_gamepad_expanded = not _settings_gamepad_expanded
		_sync_settings_gamepad_fold()
	)
	controls_tab.add_child(_settings_gamepad_toggle_btn)

	_settings_gamepad_body = VBoxContainer.new()
	_settings_gamepad_body.name = "SettingsGamepadBody"
	_settings_gamepad_body.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_settings_gamepad_body.add_theme_constant_override("separation", 8)
	_settings_gamepad_body.visible = false
	controls_tab.add_child(_settings_gamepad_body)

	var gp_swap_row := HBoxContainer.new()
	gp_swap_row.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	gp_swap_row.add_theme_constant_override("separation", 8)
	_settings_gamepad_body.add_child(gp_swap_row)
	_settings_gamepad_swap_buttons.clear()
	for pair in [["A 确认 (美式)", false], ["B 确认 (日系)", true]]:
		var swap_val: bool = pair[1]
		var gbtn := Button.new()
		gbtn.text = pair[0]
		gbtn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
		_style_segment_button(gbtn, not swap_val, Vector2(0, 36), 14)
		gbtn.pressed.connect(func() -> void: settings_gamepad_swap_selected.emit(swap_val))
		gp_swap_row.add_child(gbtn)
		_settings_gamepad_swap_buttons.append(gbtn)

	_settings_gamepad_body.add_child(_make_settings_hint_label("手柄虚拟光标速度（试验性）"))
	var gp_sens_row := HBoxContainer.new()
	gp_sens_row.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	gp_sens_row.add_theme_constant_override("separation", 6)
	_settings_gamepad_body.add_child(gp_sens_row)
	_settings_gamepad_sens_buttons.clear()
	for sens in [0.5, 0.75, 1.0, 1.25, 1.5, 2.0]:
		var captured_sens: float = float(sens)
		var sens_btn := Button.new()
		sens_btn.text = ("%.1fx" if is_equal_approx(captured_sens * 10.0, roundf(captured_sens * 10.0)) else "%.2fx") % captured_sens
		sens_btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
		_style_segment_button(sens_btn, is_equal_approx(captured_sens, 1.0), Vector2(0, 34), 13)
		sens_btn.pressed.connect(func() -> void: settings_gamepad_sensitivity_selected.emit(captured_sens))
		gp_sens_row.add_child(sens_btn)
		_settings_gamepad_sens_buttons.append(sens_btn)

	# Tab 4: Tools.
	var tools_tab := VBoxContainer.new()
	tools_tab.name = "SettingsTabContent_tools"
	tools_tab.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	tools_tab.add_theme_constant_override("separation", 10)
	content_root.add_child(tools_tab)
	_settings_tab_containers["tools"] = tools_tab

	var tool_actions := HBoxContainer.new()
	tool_actions.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	tool_actions.add_theme_constant_override("separation", 10)
	tools_tab.add_child(tool_actions)

	var tools_mod_btn := Button.new()
	tools_mod_btn.name = "SettingsToolsModManagerButton"
	tools_mod_btn.text = "Mod 管理"
	tools_mod_btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_style_modal_button(tools_mod_btn, boxes, Vector2(0, 42), 15)
	tools_mod_btn.pressed.connect(func() -> void:
		close_settings()
		drawer_action_requested.emit("mod_manager")
	)
	tool_actions.add_child(tools_mod_btn)

	var tools_diag_btn := Button.new()
	tools_diag_btn.name = "SettingsToolsExportDiagButton"
	tools_diag_btn.text = "导出诊断日志"
	tools_diag_btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_style_modal_button(tools_diag_btn, boxes, Vector2(0, 42), 15)
	tools_diag_btn.pressed.connect(func() -> void:
		drawer_action_requested.emit("export_diagnostics")
	)
	tool_actions.add_child(tools_diag_btn)

	tools_tab.add_child(_make_settings_section_title("运行状态摘要（只读）"))
	var status_card := PanelContainer.new()
	var status_style := _make_modal_style(Color(0.075, 0.082, 0.106, 0.92), Color(0.32, 0.35, 0.42, 0.75))
	status_style.set_content_margin_all(12)
	status_card.add_theme_stylebox_override("panel", status_style)
	tools_tab.add_child(status_card)

	_settings_status_label = Label.new()
	_settings_status_label.name = "SettingsRuntimeStatusLabel"
	_settings_status_label.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	_settings_status_label.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_settings_status_label.add_theme_font_override("font", UiSkin.system_ui_font())
	_settings_status_label.add_theme_font_size_override("font_size", 14)
	_settings_status_label.add_theme_color_override("font_color", Color(0.86, 0.90, 0.96, 1.0))
	_settings_status_label.text = "正在读取运行状态…"
	status_card.add_child(_settings_status_label)

	# Fixed footer bar.
	var footer := HBoxContainer.new()
	footer.alignment = BoxContainer.ALIGNMENT_END
	footer.add_theme_constant_override("separation", 12)
	col.add_child(footer)

	_settings_reset_btn = Button.new()
	_settings_reset_btn.name = "SettingsResetTabButton"
	_settings_reset_btn.text = "恢复本页默认"
	_style_modal_button(_settings_reset_btn, boxes, Vector2(150, 42), 15)
	_settings_reset_btn.pressed.connect(reset_current_settings_tab)
	footer.add_child(_settings_reset_btn)

	_settings_close_btn = Button.new()
	_settings_close_btn.name = "SettingsCloseButton"
	_settings_close_btn.text = "关闭" if _touch_ui_enabled else "关闭（Esc）"
	_style_modal_button(_settings_close_btn, boxes, Vector2(130, 42), 15)
	_settings_close_btn.pressed.connect(close_settings)
	footer.add_child(_settings_close_btn)
	_audio_close_btn = _settings_close_btn

	_layout_settings_modal()
	select_settings_tab(_settings_active_tab)


func _build_audio_settings() -> void:
	_build_settings_modal()


func _layout_settings_modal() -> void:
	if _settings_panel == null:
		return
	var canvas := _canvas_size()
	var left_inset := float(_safe_insets.get("left", 0.0))
	var top_inset := float(_safe_insets.get("top", 0.0))
	var right_inset := float(_safe_insets.get("right", 0.0))
	var bottom_inset := float(_safe_insets.get("bottom", 0.0))
	var safe_w := maxf(320.0, canvas.x - left_inset - right_inset)
	var safe_h := maxf(240.0, canvas.y - top_inset - bottom_inset)
	var panel_w := minf(720.0, maxf(300.0, safe_w - 24.0))
	var panel_h := minf(476.0, maxf(220.0, safe_h - 24.0))
	_settings_panel.position = Vector2(
		clampf(left_inset + (safe_w - panel_w) * 0.5, left_inset, maxf(left_inset, canvas.x - right_inset - panel_w)),
		clampf(top_inset + (safe_h - panel_h) * 0.5, top_inset, maxf(top_inset, canvas.y - bottom_inset - panel_h))
	)
	_settings_panel.size = Vector2(panel_w, panel_h)


func _sync_settings_gamepad_fold() -> void:
	if _settings_gamepad_body != null:
		_settings_gamepad_body.visible = _settings_gamepad_expanded
	if _settings_gamepad_toggle_btn != null:
		_settings_gamepad_toggle_btn.text = ("▼ 手柄设置（试验性）" if _settings_gamepad_expanded else "▶ 手柄设置（试验性）")


func _rebuild_settings_fps_buttons(tiers: Array[int], active_fps: int) -> void:
	if _settings_fps_row == null:
		return
	var normalized: Array[int] = tiers.duplicate()
	if normalized.is_empty():
		normalized = [60, 30, 15]
	if _settings_fps_tiers_cache != normalized or _settings_fps_buttons.is_empty():
		_settings_fps_tiers_cache = normalized.duplicate()
		_settings_fps_buttons.clear()
		for child in _settings_fps_row.get_children():
			child.queue_free()
		for tier in normalized:
			var captured_fps: int = int(tier)
			var fbtn := Button.new()
			fbtn.name = "SettingsFps_%d" % captured_fps
			fbtn.text = "%d fps" % captured_fps
			fbtn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
			fbtn.pressed.connect(func() -> void: settings_fps_selected.emit(captured_fps))
			_settings_fps_row.add_child(fbtn)
			_settings_fps_buttons[captured_fps] = fbtn
	for tier_key in _settings_fps_buttons.keys():
		var btn: Button = _settings_fps_buttons[tier_key]
		if btn != null and is_instance_valid(btn):
			_style_segment_button(btn, int(tier_key) == active_fps, Vector2(0, 40), 14)


func _refresh_settings_ui() -> void:
	if _settings_root == null:
		return
	var tiers_raw: Variant = _settings_snapshot.get("fps_tiers", [60, 30, 15])
	var tiers: Array[int] = []
	if tiers_raw is Array:
		for item in tiers_raw:
			tiers.append(int(item))
	var active_fps := int(_settings_snapshot.get("target_fps", 60))
	var max_hz := float(_settings_snapshot.get("max_refresh_hz", 60.0))
	if _settings_refresh_subtitle != null:
		_settings_refresh_subtitle.text = "当前设备最大刷新率：%d Hz" % maxi(1, int(round(max_hz)))
	_rebuild_settings_fps_buttons(tiers, active_fps)

	var scale_idx := clampi(int(_settings_snapshot.get("scale_mode_idx", 2)), 0, 2)
	for idx in range(_settings_scale_buttons.size()):
		_style_segment_button(_settings_scale_buttons[idx], idx == scale_idx, Vector2(0, 40), 15)

	var lp_on := bool(_settings_snapshot.get("low_power_idle", false))
	if _settings_low_power_btn != null:
		_settings_low_power_btn.text = "已开启" if lp_on else "已关闭"
		_style_segment_button(_settings_low_power_btn, lp_on, Vector2(116, 40), 15)

	var dt_on := bool(_settings_snapshot.get("touch_choice_double_tap", false))
	if _settings_touch_double_tap_btn != null:
		_settings_touch_double_tap_btn.text = "已开启" if dt_on else "已关闭"
		_style_segment_button(_settings_touch_double_tap_btn, dt_on, Vector2(116, 40), 15)

	var auto_idx := clampi(int(_settings_snapshot.get("auto_read_speed", 1)), 0, 2)
	for idx in range(_settings_auto_speed_buttons.size()):
		_style_segment_button(_settings_auto_speed_buttons[idx], idx == auto_idx, Vector2(0, 38), 15)

	var gp_swap := bool(_settings_snapshot.get("gamepad_swap", false))
	if _settings_gamepad_swap_buttons.size() == 2:
		_style_segment_button(_settings_gamepad_swap_buttons[0], not gp_swap, Vector2(0, 36), 14)
		_style_segment_button(_settings_gamepad_swap_buttons[1], gp_swap, Vector2(0, 36), 14)

	var gp_sens := float(_settings_snapshot.get("gamepad_sensitivity", 1.0))
	var sens_levels := [0.5, 0.75, 1.0, 1.25, 1.5, 2.0]
	for idx in range(mini(_settings_gamepad_sens_buttons.size(), sens_levels.size())):
		_style_segment_button(_settings_gamepad_sens_buttons[idx], absf(gp_sens - float(sens_levels[idx])) < 0.03, Vector2(0, 34), 13)

	if not _settings_gamepad_user_toggled:
		_settings_gamepad_expanded = bool(_settings_snapshot.get("gamepad_connected", false))
	_sync_settings_gamepad_fold()
	_sync_gesture_guide_visibility()

	if _settings_status_label != null:
		var status_text := str(_settings_snapshot.get("runtime_status_text", ""))
		if not status_text.is_empty():
			_settings_status_label.text = status_text


func select_settings_tab(tab: String) -> void:
	var target := tab if tab in ["display", "audio", "controls", "tools"] else "display"
	_settings_active_tab = target
	for tab_id in _settings_tab_buttons.keys():
		var btn: Button = _settings_tab_buttons[tab_id]
		if btn != null:
			_style_segment_button(btn, str(tab_id) == target, Vector2(0, 44), 16)
	for tab_id in _settings_tab_containers.keys():
		var box: Control = _settings_tab_containers[tab_id]
		if box != null:
			box.visible = (str(tab_id) == target)
	if _settings_reset_btn != null:
		_settings_reset_btn.visible = target != "tools"
		_settings_reset_btn.disabled = target == "tools"
	if _settings_scroll != null:
		_settings_scroll.scroll_vertical = 0


func settings_open() -> bool:
	return _settings_open


func settings_active_tab() -> String:
	return _settings_active_tab


func open_settings(tab: String = "display", snapshot: Dictionary = {}) -> void:
	close_other_modals("settings")
	_build_settings_modal()
	_settings_gamepad_user_toggled = false
	if not snapshot.is_empty():
		update_settings_state(snapshot)
	select_settings_tab(tab)
	_layout_settings_modal()
	if _settings_root != null:
		_settings_root.visible = true
	_settings_open = true
	_audio_open = true
	if not _touch_ui_enabled and _settings_close_btn != null and is_inside_tree():
		_settings_close_btn.grab_focus()


func update_settings_state(snapshot: Dictionary) -> void:
	for k in snapshot.keys():
		_settings_snapshot[k] = snapshot[k]
	if snapshot.has("audio_mix") and snapshot["audio_mix"] is Dictionary:
		var mix: Dictionary = snapshot["audio_mix"]
		_audio_levels = [
			clampi(int(mix.get("bgm", _audio_levels[0])), 0, 10),
			clampi(int(mix.get("bgs", _audio_levels[1])), 0, 10),
			clampi(int(mix.get("se", _audio_levels[2])), 0, 10),
		]
		_audio_muted = bool(mix.get("muted", _audio_muted))
	var master_pct := int(snapshot.get("retail_master_pct", -1))
	if _settings_root != null:
		_refresh_settings_ui()
		_refresh_audio_settings_ui(master_pct)


func reset_current_settings_tab() -> void:
	if _settings_active_tab == "tools":
		return
	if _settings_active_tab == "audio":
		reset_audio_mix_defaults()
		return
	settings_tab_reset_requested.emit(_settings_active_tab)


func close_settings() -> void:
	if not _settings_open and not _audio_open:
		return
	_settings_open = false
	_audio_open = false
	_reset_touch_scroll()
	if _settings_root != null:
		_settings_root.visible = false
	settings_closed.emit()
	audio_settings_closed.emit()


func _refresh_audio_settings_ui(retail_master_pct: int = -1) -> void:
	_audio_syncing = true
	if retail_master_pct >= 0:
		_audio_master_step = retail_master_step(retail_master_pct)
		if _audio_master_label != null:
			_audio_master_label.text = format_retail_master_label(retail_master_pct)
		if _audio_master_slider != null:
			_audio_master_slider.value = float(_audio_master_step)
		if _audio_master_value_label != null:
			_audio_master_value_label.text = format_retail_master_value(retail_master_pct)
			_audio_master_value_label.add_theme_color_override(
				"font_color",
				Color(0.62, 0.64, 0.70, 1.0) if _audio_master_step <= 0 else Color(0.95, 0.92, 0.78, 1.0)
			)
	for ch in range(3):
		var lvl := clampi(_audio_levels[ch], 0, 10)
		if ch < _audio_sliders.size() and _audio_sliders[ch] != null:
			_audio_sliders[ch].value = float(lvl)
		if ch < _audio_level_labels.size() and _audio_level_labels[ch] != null:
			_audio_level_labels[ch].text = "%d / 10" % lvl
			_audio_level_labels[ch].add_theme_color_override(
				"font_color",
				Color(0.55, 0.58, 0.65, 1.0) if (_audio_muted or lvl == 0) else Color(0.92, 0.96, 1.0, 1.0)
			)
	if _audio_mute_btn != null:
		_audio_mute_btn.text = "取消静音" if _audio_muted else "一键静音"
		_audio_mute_btn.add_theme_color_override(
			"font_color",
			Color(1.0, 0.78, 0.45, 1.0) if _audio_muted else Color(0.92, 0.94, 0.98, 1.0)
		)
	_audio_syncing = false


func _emit_audio_mix_changed() -> void:
	audio_mix_changed.emit(_audio_levels[0], _audio_levels[1], _audio_levels[2], _audio_muted)


func audio_settings_open() -> bool:
	return _settings_open or _audio_open


func open_audio_settings(retail_master_pct: int, mix: Dictionary) -> void:
	open_settings("audio", {
		"retail_master_pct": retail_master_pct,
		"audio_mix": mix,
	})


func update_audio_settings_display(retail_master_pct: int, mix: Dictionary) -> void:
	if _settings_root == null:
		return
	_audio_levels = [
		clampi(int(mix.get("bgm", _audio_levels[0])), 0, 10),
		clampi(int(mix.get("bgs", _audio_levels[1])), 0, 10),
		clampi(int(mix.get("se", _audio_levels[2])), 0, 10),
	]
	_audio_muted = bool(mix.get("muted", _audio_muted))
	_refresh_audio_settings_ui(retail_master_pct)


func close_audio_settings() -> void:
	close_settings()


func set_audio_master_step(step: int) -> void:
	var clamped := clampi(step, 0, 6)
	var pct := retail_master_pct_for_step(clamped)
	if _audio_master_step == clamped and _audio_master_slider != null and int(round(_audio_master_slider.value)) == clamped:
		return
	_audio_master_step = clamped
	_refresh_audio_settings_ui(pct)
	audio_master_level_changed.emit(clamped)


func adjust_audio_master_step(delta: int) -> void:
	set_audio_master_step(_audio_master_step + delta)


func audio_master_step() -> int:
	return _audio_master_step


func set_audio_track_level(channel: int, level: int) -> void:
	if channel < 0 or channel >= 3:
		return
	var clamped := clampi(level, 0, 10)
	if _audio_levels[channel] == clamped:
		return
	_audio_levels[channel] = clamped
	_refresh_audio_settings_ui()
	_emit_audio_mix_changed()


func adjust_audio_track(channel: int, delta: int) -> void:
	if channel < 0 or channel >= 3:
		return
	set_audio_track_level(channel, _audio_levels[channel] + delta)


func toggle_audio_mute() -> void:
	_audio_muted = not _audio_muted
	_refresh_audio_settings_ui()
	_emit_audio_mix_changed()


func reset_audio_mix_defaults() -> void:
	_audio_levels = [10, 10, 10]
	_audio_muted = false
	_refresh_audio_settings_ui()
	_emit_audio_mix_changed()



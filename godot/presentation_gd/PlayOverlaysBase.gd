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
const _SaveDeleteConfirmModal := preload("res://presentation_gd/SaveDeleteConfirmModal.gd")
const _MobileQuickDrawerView := preload("res://presentation_gd/MobileQuickDrawerView.gd")
const _SystemSettingsModalView := preload("res://presentation_gd/SystemSettingsModalView.gd")
const _OverlayHudAndFaultView := preload("res://presentation_gd/OverlayHudAndFaultView.gd")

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
var _toast_until := 0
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
var _save_delete_confirm_open := false

var _quit_confirm_root: Control
var _quit_confirm_cancel: Button
var _quit_confirm_open := false

var _save_bar_root: PanelContainer
var _save_bar_button: Button
var _save_bar_quicksave_btn: Button
var _save_bar_quickload_btn: Button
var _save_bar_state_valid := false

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
var _drawer_auto_speed_btn: Button
var _drawer_transfer_btn: Button
var _drawer_mods_btn: Button
var _drawer_settings_btn: Button
var _drawer_title_btn: Button
var _drawer_quicksave_btn: Button
var _drawer_quickload_btn: Button
var _drawer_close_btn: Button
var _auto_badge_root: PanelContainer
var _drawer_open := false
var _touch_ui_enabled := false
var _drawer_state_valid := false
var _drawer_gesture_card: PanelContainer
var _drawer_gesture_dismissed := false
var _mobile_hints_path := MOBILE_HINTS_PATH

var _fault_root: Control
var _fault_reason: Label
var _fault_close_button: Button

var _stats_root: PanelContainer

var _debug_root: PanelContainer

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
var _cg_ui_hidden := false

var _audio_root: Control
var _audio_open := false
var _audio_master_slider: HSlider
var _audio_close_btn: Button

var _settings_root: Control
var _settings_panel: PanelContainer
var _settings_scroll: ScrollContainer
var _settings_open := false
var _settings_reset_btn: Button
var _settings_close_btn: Button
var _settings_low_power_btn: Button
var _settings_gesture_toggle_btn: Button
var _settings_gamepad_toggle_btn: Button
var _settings_gamepad_expanded := false
var _settings_status_label: Label


var _save_delete_modal: _SaveDeleteConfirmModal
var _drawer_view: _MobileQuickDrawerView
var _settings_view: _SystemSettingsModalView
var _hud_fault_view: _OverlayHudAndFaultView


func _init() -> void:
	name = "PlayOverlays"
	mouse_filter = Control.MOUSE_FILTER_IGNORE
	set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
	z_index = 95
	var ui_theme := Theme.new()
	ui_theme.default_font = UiSkin.system_ui_font()
	theme = ui_theme
	_save_delete_modal = _SaveDeleteConfirmModal.new(self)
	_drawer_view = _MobileQuickDrawerView.new(self)
	_settings_view = _SystemSettingsModalView.new(self)
	_hud_fault_view = _OverlayHudAndFaultView.new(self)
	_build_toast()
	_build_title_confirm()


func _build_toast() -> void:
	_hud_fault_view.build_toast()

func show_toast(text: String, duration_ms: int = 1500) -> void:
	_hud_fault_view.show_toast(text, duration_ms)

func show_toast_with_action(text: String, action_label: String, callback: Callable, duration_ms: int = 5000) -> void:
	_hud_fault_view.show_toast_with_action(text, action_label, callback, duration_ms)

func _build_joy_toast() -> void:
	_hud_fault_view.build_joy_toast()

func _layout_joy_toast() -> void:
	_hud_fault_view.layout_joy_toast()

func show_joypad_toast(connected: bool, device_name: String, now_ms: int = -1) -> void:
	_hud_fault_view.show_joypad_toast(connected, device_name, now_ms)

func joypad_toast_visible() -> bool:
	return _hud_fault_view.joypad_toast_visible()

func joypad_toast_text() -> String:
	return _hud_fault_view.joypad_toast_text()

func joypad_toast_node() -> Control:
	return _hud_fault_view.joypad_toast_node()

func joypad_toast_show_count() -> int:
	return _hud_fault_view.joypad_toast_show_count()

func tick_toast(now_ms: int = -1) -> void:
	_hud_fault_view.tick_toast(now_ms)

func is_toast_active() -> bool:
	return _hud_fault_view.is_toast_active()

func toast_action_button_visible() -> bool:
	return _hud_fault_view.toast_action_button_visible()

func _build_bg_resume_banner() -> void:
	_hud_fault_view.build_bg_resume_banner()

func _layout_bg_resume_banner() -> void:
	_hud_fault_view.layout_bg_resume_banner()

func show_bg_resume_banner() -> void:
	_hud_fault_view.show_bg_resume_banner()

func hide_bg_resume_banner() -> void:
	_hud_fault_view.hide_bg_resume_banner()

func sync_bg_resume_banner_visibility(allow_visible: bool) -> void:
	_hud_fault_view.sync_bg_resume_banner_visibility(allow_visible)

func cg_ui_hidden() -> bool:
	return _cg_ui_hidden

func set_cg_ui_hidden(hidden: bool) -> void:
	_hud_fault_view.set_cg_ui_hidden(hidden)

func bg_resume_banner_visible() -> bool:
	return _hud_fault_view.bg_resume_banner_visible()

func bg_resume_banner_rect() -> Rect2:
	return _hud_fault_view.bg_resume_banner_rect()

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
	_hud_fault_view.build_fault_modal(has_save)

func show_fault_modal(reason: String, has_save: bool) -> void:
	_hud_fault_view.show_fault_modal(reason, has_save)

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
	_hud_fault_view.hide_fault_modal()

func fault_modal_visible() -> bool:
	return _hud_fault_view.fault_modal_visible()

func fault_recover_available() -> bool:
	return _hud_fault_view.fault_recover_available()

func set_fault_hint(text: String) -> void:
	_hud_fault_view.set_fault_hint(text)

func clear_diagnostics_path() -> void:
	_hud_fault_view.clear_diagnostics_path()

func diagnostics_path() -> String:
	return _hud_fault_view.diagnostics_path()

func export_diagnostics(lines: PackedStringArray, max_keep: int = 5) -> String:
	return _hud_fault_view.export_diagnostics(lines, max_keep)

static func _prune_diagnostic_logs(diag_dir_abs: String, max_keep: int) -> void:
	_OverlayHudAndFaultView.prune_diagnostic_logs(diag_dir_abs, max_keep)

func _build_stats_overlay() -> void:
	_hud_fault_view.build_stats_overlay()

func stats_open() -> bool:
	return _hud_fault_view.stats_open()

func toggle_stats(vm: VmController) -> bool:
	return _hud_fault_view.toggle_stats(vm)

func close_stats() -> void:
	_hud_fault_view.close_stats()

func refresh_stats(vm: VmController) -> void:
	_hud_fault_view.refresh_stats(vm)

func _build_debug_overlay() -> void:
	_hud_fault_view.build_debug_overlay()

func debug_open() -> bool:
	return _hud_fault_view.debug_open()

func toggle_debug() -> bool:
	return _hud_fault_view.toggle_debug()

func close_debug() -> void:
	_hud_fault_view.close_debug()

func refresh_debug(fps: float, frame_count: int, phase_name: String, active_instances: String, pic_count: int, hover_pos: Vector2, mouse_seen: bool, assets: AssetDB, diag_line: String = "") -> void:
	_hud_fault_view.refresh_debug(fps, frame_count, phase_name, active_instances, pic_count, hover_pos, mouse_seen, assets, diag_line)


static func _make_modal_style(bg: Color, border: Color, draw_bg: bool = true) -> StyleBoxFlat:
	var sb := StyleBoxFlat.new()
	sb.draw_center = draw_bg
	sb.bg_color = bg
	sb.border_color = border
	sb.set_border_width_all(1)
	sb.set_corner_radius_all(2)
	return sb

static var _shared_modal_card_style: StyleBoxFlat = null
static var _shared_modal_button_boxes: Dictionary = {}
static var _shared_modal_danger_button_boxes: Dictionary = {}
static var _shared_modal_active_segment_boxes: Dictionary = {}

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
	_save_delete_modal.build()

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
	return _save_delete_modal.open()

func cancel_save_delete_confirm() -> void:
	_save_delete_modal.cancel()

func confirm_save_delete() -> bool:
	return _save_delete_modal.confirm()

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
	_hud_fault_view.build_save_page_bar()

func _layout_save_page_bar() -> void:
	_hud_fault_view.layout_save_page_bar()

func update_save_page_bar(visible_flag: bool, in_title: bool, can_quick: bool = false) -> void:
	_hud_fault_view.update_save_page_bar(visible_flag, in_title, can_quick)

func save_page_bar_rect() -> Rect2:
	return _hud_fault_view.save_page_bar_rect()


# Mobile Quick Drawer (2-tier layout; DrawerTab stays fixed at 64x34 z=96).

func _build_drawer() -> void:
	_drawer_view.build()

func _apply_drawer_mode_visibility(in_title: bool) -> void:
	_drawer_view.apply_mode_visibility(in_title)

func _layout_drawer() -> void:
	_drawer_view.layout()

func _emit_drawer_action(action: String) -> void:
	_drawer_view.emit_action(action)

func set_touch_ui_enabled(enabled: bool) -> void:
	_drawer_view.set_touch_ui_enabled(enabled)

func _build_drawer_gesture_card(parent_col: VBoxContainer) -> void:
	_drawer_view.build_gesture_card(parent_col)

func _load_mobile_hints() -> void:
	_drawer_view.load_mobile_hints()

func _save_mobile_hints() -> void:
	_drawer_view.save_mobile_hints()

func _sync_gesture_guide_visibility() -> void:
	_drawer_view.sync_gesture_guide_visibility()

func set_mobile_hints_path(path: String) -> void:
	_drawer_view.set_mobile_hints_path(path)

func gesture_guide_visible() -> bool:
	return _drawer_view.gesture_guide_visible()

func set_gesture_guide_dismissed(dismissed: bool, persist: bool = true) -> void:
	_drawer_view.set_gesture_guide_dismissed(dismissed, persist)

func hide_gesture_guide_card() -> void:
	_drawer_view.hide_gesture_guide_card()

func update_drawer_state(in_title: bool, can_quick: bool, perf_label: String, scale_label: String, tab_context: Variant = "hidden", auto_read_enabled: bool = false, auto_speed_label: String = "中", gamepad_swap: bool = false, gamepad_sens_label: String = "1.0x", low_power_label: String = "关") -> void:
	_drawer_view.update_state(in_title, can_quick, perf_label, scale_label, tab_context, auto_read_enabled, auto_speed_label, gamepad_swap, gamepad_sens_label, low_power_label)

func set_drawer_auto_speed_label(label: String) -> void:
	_drawer_view.set_auto_speed_label(label)

func _build_auto_badge() -> void:
	_hud_fault_view.build_auto_badge()

func _on_auto_badge_gui_input(event: InputEvent) -> void:
	_hud_fault_view.on_auto_badge_gui_input(event)

func auto_read_badge_rect() -> Rect2:
	return _hud_fault_view.auto_read_badge_rect()

func set_auto_read_badge(active: bool, speed_label: String = "") -> void:
	_hud_fault_view.set_auto_read_badge(active, speed_label)

func auto_read_badge_visible() -> bool:
	return _hud_fault_view.auto_read_badge_visible()

func auto_read_badge_text() -> String:
	return _hud_fault_view.auto_read_badge_text()

func drawer_open() -> bool:
	return _drawer_view.is_open()

func open_drawer() -> void:
	_drawer_view.open()

func close_drawer() -> void:
	_drawer_view.close()

func toggle_drawer() -> void:
	_drawer_view.toggle()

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
	return _SystemSettingsModalView.retail_master_step(master_pct)

static func retail_master_pct_for_step(step: int) -> int:
	return _SystemSettingsModalView.retail_master_pct_for_step(step)

static func format_retail_master_value(master_pct: int) -> String:
	return _SystemSettingsModalView.format_retail_master_value(master_pct)

static func format_retail_master_label(master_pct: int) -> String:
	return _SystemSettingsModalView.format_retail_master_label(master_pct)

func _style_segment_button(btn: Button, selected: bool, min_size: Vector2 = Vector2(0, 38), font_size: int = 14) -> void:
	_settings_view._style_segment_button(btn, selected, min_size, font_size)

func _make_settings_section_title(text: String) -> Label:
	return _settings_view._make_section_title(text)

func _make_settings_hint_label(text: String) -> Label:
	return _settings_view._make_hint_label(text)

func _build_audio_tab_content(col: VBoxContainer, boxes: Dictionary) -> void:
	_settings_view._build_audio_tab_content(col, boxes)

func _build_settings_modal() -> void:
	_settings_view.build_settings_modal()

func _build_audio_settings() -> void:
	_settings_view.build_settings_modal()

func _layout_settings_modal() -> void:
	_settings_view.layout_settings_modal()

func _sync_settings_gamepad_fold() -> void:
	_settings_view.sync_settings_gamepad_fold()

func _rebuild_settings_fps_buttons(tiers: Array[int], active_fps: int) -> void:
	_settings_view.rebuild_settings_fps_buttons(tiers, active_fps)

func _refresh_settings_ui() -> void:
	_settings_view.refresh_settings_ui()

func select_settings_tab(tab: String) -> void:
	_settings_view.select_settings_tab(tab)

func settings_open() -> bool:
	return _settings_view.settings_open()

func settings_active_tab() -> String:
	return _settings_view.settings_active_tab()

func open_settings(tab: String = "display", snapshot: Dictionary = {}) -> void:
	_settings_view.open_settings(tab, snapshot)

func update_settings_state(snapshot: Dictionary) -> void:
	_settings_view.update_settings_state(snapshot)

func reset_current_settings_tab() -> void:
	_settings_view.reset_current_settings_tab()

func close_settings() -> void:
	_settings_view.close_settings()

func _refresh_audio_settings_ui(retail_master_pct: int = -1) -> void:
	_settings_view.refresh_audio_settings_ui(retail_master_pct)

func _emit_audio_mix_changed() -> void:
	_settings_view.emit_audio_mix_changed()

func audio_settings_open() -> bool:
	return _settings_view.audio_settings_open()

func open_audio_settings(retail_master_pct: int, mix: Dictionary) -> void:
	_settings_view.open_audio_settings(retail_master_pct, mix)

func update_audio_settings_display(retail_master_pct: int, mix: Dictionary) -> void:
	_settings_view.update_audio_settings_display(retail_master_pct, mix)

func close_audio_settings() -> void:
	_settings_view.close_settings()

func set_audio_master_step(step: int) -> void:
	_settings_view.set_audio_master_step(step)

func adjust_audio_master_step(delta: int) -> void:
	_settings_view.adjust_audio_master_step(delta)

func audio_master_step() -> int:
	return _settings_view.audio_master_step()

func set_audio_track_level(channel: int, level: int) -> void:
	_settings_view.set_audio_track_level(channel, level)

func adjust_audio_track(channel: int, delta: int) -> void:
	_settings_view.adjust_audio_track(channel, delta)

func toggle_audio_mute() -> void:
	_settings_view.toggle_audio_mute()

func reset_audio_mix_defaults() -> void:
	_settings_view.reset_audio_mix_defaults()

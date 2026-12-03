class_name PlayOverlays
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
signal save_overwrite_cancelled
signal quit_confirmed
signal quit_cancelled
signal save_transfer_closed
signal save_transfer_imported(count: int)
signal import_batch_acknowledged(batch_id: String)
signal save_page_return_title_requested
signal save_page_transfer_requested
signal drawer_action_requested(action: String)

const _SaveTransferArchive := preload("res://presentation_gd/SaveTransferArchive.gd")
const _QrCodeGenerator := preload("res://presentation_gd/QrCodeGenerator.gd")
const _IosFilePickerBridge := preload("res://presentation/IosFilePickerBridge.cs")
const _LanSaveUploadServer := preload("res://presentation/LanSaveUploadServer.cs")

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

var _toast_label: Label
var _toast_until := 0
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
var _save_confirm_open := false
var _save_confirm_slot := 0
var _save_confirm_pos := Vector2.ZERO
var _save_confirm_is_pointer := false
var _save_confirm_slot_exists := true
var _save_confirm_is_load_mode := false

var _quit_confirm_root: Control
var _quit_confirm_cancel: Button
var _quit_confirm_open := false

var _save_bar_root: PanelContainer
var _save_bar_button: Button
var _save_bar_in_title := false
var _save_bar_last_sig := ""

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
var _lan_nic_label: Label
var _lan_copy_btn: Button
var _lan_switch_nic_btn: Button
var _lan_retry_btn: Button
var _lan_back_btn: Button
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
var _android_export_seq: int = 0
var _android_export_in_flight := false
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

var _drawer_root: Control
var _drawer_panel: PanelContainer
var _drawer_scroll: ScrollContainer
var _drawer_tab: Button
var _drawer_perf_btn: Button
var _drawer_scale_btn: Button
var _drawer_title_btn: Button
var _drawer_quicksave_btn: Button
var _drawer_quickload_btn: Button
var _drawer_open := false
var _touch_ui_enabled := false
var _drawer_tab_context := "hidden"
var _drawer_last_sig := ""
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


func _init() -> void:
	name = "PlayOverlays"
	mouse_filter = Control.MOUSE_FILTER_IGNORE
	set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
	z_index = 95
	var ui_theme := Theme.new()
	ui_theme.default_font = UiSkin.font()
	theme = ui_theme
	_build_toast()
	_build_title_confirm()


func _build_toast() -> void:
	_toast_label = Label.new()
	_toast_label.name = "Toast"
	_toast_label.position = Vector2(312, 64)
	_toast_label.size = Vector2(400, 40)
	_toast_label.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	_toast_label.vertical_alignment = VERTICAL_ALIGNMENT_CENTER
	_toast_label.add_theme_font_size_override("font_size", 18)
	_toast_label.add_theme_color_override("font_color", Color(1, 0.94, 0.75))
	_toast_label.add_theme_color_override("font_outline_color", Color(0, 0, 0, 0.9))
	_toast_label.add_theme_constant_override("outline_size", 4)
	_toast_label.mouse_filter = Control.MOUSE_FILTER_IGNORE
	_toast_label.z_index = 95
	_toast_label.visible = false
	add_child(_toast_label)


func show_toast(text: String) -> void:
	if _toast_label == null:
		return
	_toast_label.text = text
	_toast_label.visible = true
	_toast_until = Time.get_ticks_msec() + 1500


func tick_toast() -> void:
	if _toast_label == null or not _toast_label.visible:
		return
	if Time.get_ticks_msec() >= _toast_until:
		_toast_label.visible = false


func is_toast_active() -> bool:
	return _toast_label != null and _toast_label.visible


# ---- F9 Backlog ----------------------------------------------------------

func _build_backlog_overlay() -> void:
	var shell := _create_modal_shell("MessageBacklog", 120, 0.78, Vector2.ZERO, false, [14, 14, 14, 14], 8, [60, 40, 60, 40])
	_backlog_root = shell["root"]
	_backlog_panel = shell["panel"]
	var column: VBoxContainer = shell["column"]
	_layout_backlog_overlay()

	var header := Label.new()
	_backlog_header = header
	header.text = "消息回顾（最近 %d 条，只读；↑/↓ 或 W/S 行滚动，PageUp/PageDown 翻页）" % BACKLOG_LIMIT
	header.add_theme_font_override("font", UiSkin.font())
	header.add_theme_font_size_override("font_size", 18)
	column.add_child(header)

	_backlog_scroll = ScrollContainer.new()
	_backlog_scroll.size_flags_vertical = Control.SIZE_EXPAND_FILL
	_backlog_scroll.horizontal_scroll_mode = ScrollContainer.SCROLL_MODE_DISABLED
	column.add_child(_backlog_scroll)

	_backlog_label = Label.new()
	_backlog_label.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	_backlog_label.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_backlog_label.add_theme_font_override("font", UiSkin.font())
	_backlog_label.add_theme_font_size_override("font_size", 16)
	_backlog_scroll.add_child(_backlog_label)

	var footer := HBoxContainer.new()
	footer.alignment = BoxContainer.ALIGNMENT_END
	column.add_child(footer)
	var close_button := Button.new()
	_backlog_close_btn = close_button
	close_button.text = "关闭" if _touch_ui_enabled else "关闭（F9/Esc）"
	close_button.add_theme_font_override("font", UiSkin.font())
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


func _reset_touch_scroll() -> void:
	_touch_scroll_target = null
	_touch_scroll_finger = -1
	_touch_scroll_start_y = 0.0
	_touch_scroll_last_y = 0.0
	_touch_scroll_dragging = false


func _modal_scroll_containers() -> Array[ScrollContainer]:
	var out: Array[ScrollContainer] = []
	for candidate in [
		_transfer_slot_scroll,
		_transfer_export_slot_scroll,
		_transfer_batch_scroll,
		_transfer_list_scroll,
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


func _input(event: InputEvent) -> void:
	if is_modal_open():
		if _handle_modal_touch_scroll(event):
			return
		if event is InputEventMouseButton:
			var mb := event as InputEventMouseButton
			if mb.button_index == MOUSE_BUTTON_RIGHT and mb.pressed:
				if close_topmost_modal() and is_inside_tree() and get_viewport() != null:
					get_viewport().set_input_as_handled()
				return
		elif event is InputEventKey:
			var modal_key := event as InputEventKey
			if modal_key.pressed and not modal_key.echo and modal_key.keycode == KEY_ESCAPE:
				if close_topmost_modal() and is_inside_tree() and get_viewport() != null:
					get_viewport().set_input_as_handled()
				return
	if not _backlog_open or not (event is InputEventKey):
		return
	var key := event as InputEventKey
	if not key.pressed:
		return
	match key.keycode:
		KEY_UP, KEY_W:
			scroll_backlog_lines(-1)
			if is_inside_tree() and get_viewport() != null:
				get_viewport().set_input_as_handled()
		KEY_DOWN, KEY_S:
			scroll_backlog_lines(1)
			if is_inside_tree() and get_viewport() != null:
				get_viewport().set_input_as_handled()
		KEY_PAGEUP:
			scroll_backlog_page(-1)
			if is_inside_tree() and get_viewport() != null:
				get_viewport().set_input_as_handled()
		KEY_PAGEDOWN:
			scroll_backlog_page(1)
			if is_inside_tree() and get_viewport() != null:
				get_viewport().set_input_as_handled()


# ---- F12 Return-to-Title Confirm -----------------------------------------

func _build_title_confirm() -> void:
	var shell := _create_modal_shell("ReturnToTitleConfirm", 130, 0.72, Vector2(280.0, 120.0), true, [28, 24, 28, 24], 14)
	_title_confirm_root = shell["root"]
	var column: VBoxContainer = shell["column"]

	var title := Label.new()
	title.text = "返回标题？"
	title.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	title.add_theme_font_override("font", UiSkin.bold_font())
	title.add_theme_font_size_override("font_size", 26)
	title.add_theme_color_override("font_color", Color(0.96, 0.97, 0.99, 1.0))
	column.add_child(title)

	var question := Label.new()
	question.text = "当前进度不会自动写入存档。确定放弃本次游戏并返回标题吗？"
	question.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	question.vertical_alignment = VERTICAL_ALIGNMENT_CENTER
	question.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	question.size_flags_vertical = Control.SIZE_EXPAND_FILL
	question.add_theme_font_override("font", UiSkin.font())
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
	if _backlog_open:
		close_backlog()
	if _title_confirm_root == null:
		_build_title_confirm()
	if _title_confirm_root == null:
		return
	_title_confirm_root.visible = true
	_title_confirm_open = true
	if _title_cancel_button != null and is_inside_tree():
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


func is_modal_open() -> bool:
	return _backlog_open or _title_confirm_open or _save_confirm_open or _quit_confirm_open or _transfer_open or _drawer_open


func is_blocking_modal_open() -> bool:
	return _backlog_open or _title_confirm_open or _save_confirm_open or _quit_confirm_open or _transfer_open or fault_modal_visible()


## True when a native screen touch at logical [param pos] belongs to PlayOverlays UI
## (blocking modals, fault dialog, mobile drawer tab, or save page shortcut bar).
## When only the mobile quick drawer is open, drags pass through to InputRouter so
## swipe-left / two-finger swipe-up close gestures remain reachable while tap dispatch stays suppressed.
func consumes_touch_point(pos: Vector2) -> bool:
	if is_blocking_modal_open():
		return true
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


func close_non_fault_modals() -> void:
	_reset_touch_scroll()
	var was_transfer_open := _transfer_open
	_backlog_open = false
	if _backlog_root != null:
		_backlog_root.visible = false
	_title_confirm_open = false
	if _title_confirm_root != null:
		_title_confirm_root.visible = false
	_save_confirm_open = false
	if _save_confirm_root != null:
		_save_confirm_root.visible = false
	_quit_confirm_open = false
	if _quit_confirm_root != null:
		_quit_confirm_root.visible = false
	_transfer_open = false
	_transfer_view = "main"
	stop_lan_upload_server()
	if not _ios_picker_mode.is_empty():
		_ios_picker_mode = "abandoned"
	else:
		_cleanup_ios_export_temp()
	if _android_export_in_flight:
		if not _android_export_temp_dir.is_empty():
			_android_retired_export_dirs.append(_android_export_temp_dir)
			_android_export_temp_dir = ""
		_android_export_in_flight = false
	else:
		_cleanup_android_export_temp()
		_cleanup_retired_android_export_dirs()
	_clear_pending_import()
	if _transfer_root != null:
		_transfer_root.visible = false
	_drawer_open = false
	if _drawer_root != null:
		_drawer_root.visible = false
	if was_transfer_open:
		save_transfer_closed.emit()


func close_topmost_modal() -> bool:
	if _save_confirm_open:
		cancel_save_overwrite()
		return true
	if _quit_confirm_open:
		cancel_quit()
		return true
	if _transfer_open:
		close_save_transfer()
		return true
	if _title_confirm_open:
		cancel_title_confirm()
		return true
	if _drawer_open:
		close_drawer()
		return true
	if _backlog_open:
		close_backlog()
		return true
	return false


func apply_safe_area(insets: Dictionary) -> void:
	_safe_insets = {
		"left": clampf(float(insets.get("left", 0.0)), 0.0, 96.0),
		"top": clampf(float(insets.get("top", 0.0)), 0.0, 64.0),
		"right": clampf(float(insets.get("right", 0.0)), 0.0, 96.0),
		"bottom": clampf(float(insets.get("bottom", 0.0)), 0.0, 64.0),
	}
	if _toast_label != null:
		_toast_label.position.y = 64.0 + _safe_insets["top"] * 0.5
	_layout_backlog_overlay()
	_layout_hud_overlays()
	_layout_save_page_bar()
	_layout_drawer()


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
	var left_inset := float(_safe_insets.get("left", 0.0))
	var top_inset := float(_safe_insets.get("top", 0.0))
	var right_inset := float(_safe_insets.get("right", 0.0))
	if _stats_root != null:
		_stats_root.position = Vector2(16.0 + left_inset, 16.0 + top_inset)
	if _debug_root != null:
		var debug_w := maxf(328.0, _debug_root.size.x)
		_debug_root.position = Vector2(1024.0 - 16.0 - right_inset - debug_w, 16.0 + top_inset)


# ---- Fatal Fault Modal -------------------------------------------------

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
	var shell := _create_modal_shell("FaultModal", 100, 0.72, Vector2(280.0, 130.0), false, [16, 16, 16, 16], 10)
	_fault_root = shell["root"]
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
	_build_fault_modal(has_save)
	if _fault_reason != null:
		_fault_reason.text = reason if not reason.is_empty() else "unhandled opcode"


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


func export_diagnostics(lines: PackedStringArray) -> String:
	var path := "user://fault_diagnostics_%d.txt" % int(Time.get_unix_time_from_system())
	var file := FileAccess.open(path, FileAccess.WRITE)
	if file == null:
		set_fault_hint("诊断包写入失败")
		return ""
	file.store_string("\n".join(lines) + "\n")
	file.close()
	_diagnostics_path = path
	set_fault_hint("诊断包已写入 %s；存档槽在修复前保持锁定。" % path)
	return path


# ---- F2 Read-Only LWSMF Stats/Milestone Overlay --------------------------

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
	_stats_root.visible = true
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


# ---- F3 Runtime Debug Overlay --------------------------------------------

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
	_debug_root.visible = true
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


# ---- Save Overwrite & Quit Modals ----------------------------------------

static func _make_modal_style(bg: Color, border: Color, draw_bg: bool = true) -> StyleBoxFlat:
	var sb := StyleBoxFlat.new()
	sb.draw_center = draw_bg
	sb.bg_color = bg
	sb.border_color = border
	sb.set_border_width_all(1)
	sb.set_corner_radius_all(2)
	return sb


static func _make_modal_card_style() -> StyleBoxFlat:
	var card_style := _make_modal_style(Color(0.106, 0.114, 0.145, 0.96), Color(0.92, 0.94, 0.98, 0.90))
	card_style.set_content_margin_all(0)
	return card_style


static func _modal_button_boxes() -> Dictionary:
	return {
		"normal": _make_modal_style(Color(0.145, 0.157, 0.200, 0.95), Color(0.45, 0.48, 0.56, 0.85)),
		"hover": _make_modal_style(Color(0.22, 0.245, 0.31, 1.0), Color(0.96, 0.97, 1.0, 0.98)),
		"pressed": _make_modal_style(Color(0.28, 0.31, 0.39, 1.0), Color(0.96, 0.97, 1.0, 0.98)),
		# Keep focus center transparent so Button draws only the crisp highlight frame around its label.
		"focus": _make_modal_style(Color(0.22, 0.245, 0.31, 0.0), Color(0.96, 0.97, 1.0, 0.98), false),
	}


static func _style_modal_button(btn: Button, boxes: Dictionary, min_size: Vector2 = Vector2(148, 44), font_size: int = 18) -> void:
	btn.custom_minimum_size = min_size
	btn.add_theme_font_override("font", UiSkin.font())
	btn.add_theme_font_size_override("font_size", font_size)
	btn.add_theme_color_override("font_color", Color(0.92, 0.94, 0.98, 1.0))
	btn.add_theme_color_override("font_hover_color", Color(1.0, 1.0, 1.0, 1.0))
	btn.add_theme_color_override("font_focus_color", Color(1.0, 1.0, 1.0, 1.0))
	btn.add_theme_color_override("font_pressed_color", Color(1.0, 1.0, 1.0, 1.0))
	btn.add_theme_stylebox_override("normal", boxes["normal"])
	btn.add_theme_stylebox_override("hover", boxes["hover"])
	btn.add_theme_stylebox_override("pressed", boxes["pressed"])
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
		panel.set_anchors_preset(Control.PRESET_CENTER)
		panel.offset_left = -panel_half_size.x
		panel.offset_right = panel_half_size.x
		panel.offset_top = -panel_half_size.y
		panel.offset_bottom = panel_half_size.y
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
	margin.add_child(column)
	return {"root": root, "panel": panel, "column": column}


func _build_save_confirm() -> void:
	if _save_confirm_root != null:
		return
	var shell := _create_modal_shell("SaveOverwriteConfirm", 135, 0.72, Vector2(280.0, 120.0), true, [28, 24, 28, 24], 14)
	_save_confirm_root = shell["root"]
	var column: VBoxContainer = shell["column"]

	_save_confirm_title = Label.new()
	_save_confirm_title.text = "存档槽 1"
	_save_confirm_title.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	_save_confirm_title.add_theme_font_override("font", UiSkin.bold_font())
	_save_confirm_title.add_theme_font_size_override("font_size", 26)
	_save_confirm_title.add_theme_color_override("font_color", Color(0.96, 0.97, 0.99, 1.0))
	column.add_child(_save_confirm_title)

	_save_confirm_label = Label.new()
	_save_confirm_label.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	_save_confirm_label.vertical_alignment = VERTICAL_ALIGNMENT_CENTER
	_save_confirm_label.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	_save_confirm_label.size_flags_vertical = Control.SIZE_EXPAND_FILL
	_save_confirm_label.add_theme_font_override("font", UiSkin.font())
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


func save_confirm_open() -> bool:
	return _save_confirm_open


func open_save_confirm(slot: int, pointer_pos: Vector2 = Vector2.ZERO, is_pointer: bool = false, slot_exists: bool = true, is_load_mode: bool = false) -> void:
	if is_load_mode and not slot_exists:
		return
	_build_save_confirm()
	_save_confirm_slot = maxi(1, slot)
	_save_confirm_pos = pointer_pos
	_save_confirm_is_pointer = is_pointer
	_save_confirm_slot_exists = slot_exists
	_save_confirm_is_load_mode = is_load_mode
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
	if _save_confirm_root != null:
		_save_confirm_root.visible = true
	_save_confirm_open = true
	if is_inside_tree():
		if is_load_mode and _save_confirm_load_btn != null:
			_save_confirm_load_btn.grab_focus()
		elif slot_exists and _save_confirm_cancel != null:
			_save_confirm_cancel.grab_focus()
		elif _save_confirm_save_btn != null:
			_save_confirm_save_btn.grab_focus()


func cancel_save_overwrite() -> void:
	if not _save_confirm_open:
		return
	_save_confirm_open = false
	if _save_confirm_root != null:
		_save_confirm_root.visible = false
	save_overwrite_cancelled.emit()


func confirm_save_overwrite() -> bool:
	if not _save_confirm_open:
		return false
	_save_confirm_open = false
	if _save_confirm_root != null:
		_save_confirm_root.visible = false
	save_overwrite_confirmed.emit(_save_confirm_slot, _save_confirm_pos, _save_confirm_is_pointer)
	return true


func confirm_save_load() -> bool:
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
		"title": _save_confirm_title.text if _save_confirm_title != null else "",
		"body": _save_confirm_label.text if _save_confirm_label != null else "",
		"can_save": _save_confirm_open and _save_confirm_save_btn != null and _save_confirm_save_btn.visible,
		"can_load": _save_confirm_open and _save_confirm_load_btn != null and _save_confirm_load_btn.visible,
		"can_cancel": _save_confirm_open and _save_confirm_cancel != null and _save_confirm_cancel.visible,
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
	_build_quit_confirm()
	if _quit_confirm_root != null:
		_quit_confirm_root.visible = true
	_quit_confirm_open = true
	if _quit_confirm_cancel != null and is_inside_tree():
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


# ---- Save-Page Extension Bar ---------------------------------------------

func _build_save_page_bar() -> void:
	if _save_bar_root != null:
		return
	_save_bar_root = PanelContainer.new()
	_save_bar_root.name = "SavePageBar"
	_save_bar_root.z_index = 96
	_save_bar_root.visible = false
	var empty_panel := StyleBoxEmpty.new()
	_save_bar_root.add_theme_stylebox_override("panel", empty_panel)
	add_child(_save_bar_root)

	_save_bar_button = Button.new()
	_style_modal_button(_save_bar_button, _modal_button_boxes(), Vector2(216, 44), 17)
	_save_bar_button.pressed.connect(func() -> void:
		if _save_bar_in_title:
			save_page_transfer_requested.emit()
		else:
			save_page_return_title_requested.emit()
	)
	_save_bar_root.add_child(_save_bar_button)
	_layout_save_page_bar()


# Center the shortcut bar horizontally between CE94's autosave notice (y=100..300)
# and the hover preview card (y=358..502), keeping clear of the right page arrow (x>=976).
func _layout_save_page_bar() -> void:
	if _save_bar_root == null:
		return
	var right_inset := float(_safe_insets.get("right", 0.0))
	var bar_w := 216.0
	var bar_h := 44.0
	var bar_x := minf(732.0, 1008.0 - right_inset - bar_w)
	_save_bar_root.position = Vector2(bar_x, 307.0)
	_save_bar_root.size = Vector2(bar_w, bar_h)


func update_save_page_bar(visible_flag: bool, in_title: bool) -> void:
	if not visible_flag and _save_bar_root == null:
		return
	_build_save_page_bar()
	var sig := "%s:%s" % [str(visible_flag), str(in_title)]
	if sig == _save_bar_last_sig:
		return
	_save_bar_last_sig = sig
	_save_bar_in_title = in_title
	if _save_bar_button != null:
		_save_bar_button.text = "导入 / 导出存档" if in_title else "回到标题"
	if _save_bar_root != null:
		_save_bar_root.visible = visible_flag


func save_page_bar_rect() -> Rect2:
	if _save_bar_root == null or not _save_bar_root.visible:
		return Rect2()
	return Rect2(_save_bar_root.position, _save_bar_root.size)


# ---- Mobile Quick Drawer -------------------------------------------------

func _build_drawer() -> void:
	if _drawer_root != null:
		return
	_drawer_tab = Button.new()
	_drawer_tab.name = "DrawerTab"
	_drawer_tab.text = "菜单"
	_drawer_tab.z_index = 96
	_style_modal_button(_drawer_tab, _modal_button_boxes(), Vector2(64, 34), 16)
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
	_drawer_root.add_child(_drawer_panel)

	var margin := MarginContainer.new()
	for side in ["left", "top", "right", "bottom"]:
		margin.add_theme_constant_override("margin_" + side, 10)
	_drawer_panel.add_child(margin)

	var scroll := ScrollContainer.new()
	scroll.horizontal_scroll_mode = ScrollContainer.SCROLL_MODE_DISABLED
	scroll.vertical_scroll_mode = ScrollContainer.SCROLL_MODE_AUTO
	scroll.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	scroll.size_flags_vertical = Control.SIZE_EXPAND_FILL
	margin.add_child(scroll)
	_drawer_scroll = scroll

	var col := VBoxContainer.new()
	col.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	col.add_theme_constant_override("separation", 5)
	scroll.add_child(col)

	var header := Label.new()
	header.text = "快捷菜单"
	header.add_theme_font_size_override("font_size", 18)
	col.add_child(header)

	_build_drawer_gesture_card(col)

	var backlog_btn := Button.new()
	backlog_btn.text = "消息回顾"
	backlog_btn.pressed.connect(func() -> void: _emit_drawer_action("backlog"))
	col.add_child(backlog_btn)

	_drawer_quicksave_btn = Button.new()
	_drawer_quicksave_btn.text = "快速存档"
	_drawer_quicksave_btn.pressed.connect(func() -> void: _emit_drawer_action("quick_save"))
	col.add_child(_drawer_quicksave_btn)

	_drawer_quickload_btn = Button.new()
	_drawer_quickload_btn.text = "快速读档"
	_drawer_quickload_btn.pressed.connect(func() -> void: _emit_drawer_action("quick_load"))
	col.add_child(_drawer_quickload_btn)

	var transfer_btn := Button.new()
	transfer_btn.text = "存档导入 / 导出"
	transfer_btn.pressed.connect(func() -> void: _emit_drawer_action("save_transfer"))
	col.add_child(transfer_btn)

	_drawer_perf_btn = Button.new()
	_drawer_perf_btn.text = "帧率档位: 60 fps"
	_drawer_perf_btn.pressed.connect(func() -> void: _emit_drawer_action("perf_tier"))
	col.add_child(_drawer_perf_btn)

	_drawer_scale_btn = Button.new()
	_drawer_scale_btn.text = "缩放模式"
	_drawer_scale_btn.pressed.connect(func() -> void: _emit_drawer_action("scale_mode"))
	col.add_child(_drawer_scale_btn)

	_drawer_title_btn = Button.new()
	_drawer_title_btn.text = "返回标题"
	_drawer_title_btn.pressed.connect(func() -> void: _emit_drawer_action("return_title"))
	col.add_child(_drawer_title_btn)

	var close_btn := Button.new()
	close_btn.text = "收起菜单"
	close_btn.pressed.connect(close_drawer)
	col.add_child(close_btn)

	_layout_drawer()


func _layout_drawer() -> void:
	var left_inset := float(_safe_insets.get("left", 0.0))
	var top_inset := float(_safe_insets.get("top", 0.0))
	var bottom_inset := float(_safe_insets.get("bottom", 0.0))
	if _drawer_tab != null:
		# Title header bar occupies y=0..28 -> place below at y=36..70; save header occupies y=0..68 -> center at y=17..51.
		var base_y := 36.0 if _drawer_tab_context == "title" else 17.0
		_drawer_tab.position = Vector2(12.0 + left_inset, maxf(base_y, 8.0 + top_inset))
		_drawer_tab.size = Vector2(64.0, 34.0)
		_drawer_tab.visible = _touch_ui_enabled and _drawer_tab_context != "hidden" and not _drawer_open and not is_modal_open()
	if _drawer_panel != null:
		_drawer_panel.position = Vector2(12.0 + left_inset, 12.0 + top_inset)
		_drawer_panel.size = Vector2(236.0, 552.0 - top_inset - bottom_inset)


func _emit_drawer_action(action: String) -> void:
	if action != "perf_tier" and action != "scale_mode":
		close_drawer()
	drawer_action_requested.emit(action)


func set_touch_ui_enabled(enabled: bool) -> void:
	_touch_ui_enabled = enabled
	_drawer_last_sig = ""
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
	card_style.bg_color = Color(0.14, 0.16, 0.21, 0.92)
	card_style.border_color = Color(0.36, 0.42, 0.52, 0.85)
	card_style.set_border_width_all(1)
	card_style.set_corner_radius_all(6)
	_drawer_gesture_card.add_theme_stylebox_override("panel", card_style)
	parent_col.add_child(_drawer_gesture_card)

	var card_margin := MarginContainer.new()
	for side in ["left", "right"]:
		card_margin.add_theme_constant_override("margin_" + side, 8)
	for side in ["top", "bottom"]:
		card_margin.add_theme_constant_override("margin_" + side, 6)
	_drawer_gesture_card.add_child(card_margin)

	var card_col := VBoxContainer.new()
	card_col.add_theme_constant_override("separation", 3)
	card_margin.add_child(card_col)

	for tip in [
		"单点：确认 / 对话推进",
		"双指轻点 / 空白双击：取消 / 返回",
		"长按：快进 / 长按学技能",
		"双指下滑：开关快捷菜单",
	]:
		var lbl := Label.new()
		lbl.text = tip
		lbl.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
		lbl.add_theme_font_size_override("font_size", 12)
		lbl.add_theme_color_override("font_color", Color(0.86, 0.90, 0.96, 1.0))
		card_col.add_child(lbl)

	var dismiss_btn := Button.new()
	dismiss_btn.text = "收起提示"
	dismiss_btn.custom_minimum_size = Vector2(0, 24)
	dismiss_btn.add_theme_font_size_override("font_size", 12)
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
	if _drawer_gesture_card != null:
		_drawer_gesture_card.visible = _touch_ui_enabled and not _drawer_gesture_dismissed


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


func update_drawer_state(in_title: bool, can_quick: bool, perf_label: String, scale_label: String, tab_context: Variant = "hidden") -> void:
	if typeof(tab_context) == TYPE_BOOL:
		_drawer_tab_context = ("title" if in_title else "save") if bool(tab_context) else "hidden"
	else:
		var ctx := str(tab_context)
		_drawer_tab_context = ctx if ctx in ["title", "save"] else "hidden"
	if _drawer_root == null:
		return
	var sig := "%s|%s|%s|%s|%s|%s|%s|%s" % [
		str(in_title), str(can_quick), perf_label, scale_label,
		_drawer_tab_context, str(_touch_ui_enabled), str(_drawer_open), str(is_modal_open()),
	]
	if sig == _drawer_last_sig:
		return
	_drawer_last_sig = sig
	if _drawer_quicksave_btn != null:
		_drawer_quicksave_btn.disabled = in_title or not can_quick
	if _drawer_quickload_btn != null:
		_drawer_quickload_btn.disabled = not can_quick
	if _drawer_title_btn != null:
		_drawer_title_btn.disabled = in_title
	if _drawer_perf_btn != null:
		_drawer_perf_btn.text = "帧率档位: %s" % perf_label
	if _drawer_scale_btn != null:
		_drawer_scale_btn.text = "缩放模式: %s" % scale_label
	_layout_drawer()


func drawer_open() -> bool:
	return _drawer_open


func open_drawer() -> void:
	_build_drawer()
	_sync_gesture_guide_visibility()
	if _drawer_root != null:
		_drawer_root.visible = true
	_drawer_open = true
	_layout_drawer()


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


# ---- Cross-Platform Save Transfer Wizard ---------------------------------

static func _retail_system_target_name(file_name: String) -> String:
	return _SaveTransferArchive.retail_system_target_name(file_name)


static func is_valid_save_archive_entry(entry_name: String) -> bool:
	return _SaveTransferArchive.is_valid_save_archive_entry(entry_name)


static func _retail_sav_slot_from_name(file_name: String) -> int:
	return _SaveTransferArchive.retail_sav_slot_from_name(file_name)


static func _detect_import_kind(file_path: String) -> String:
	return _SaveTransferArchive.detect_import_kind(file_path)


static func is_valid_jpeg_bytes(data: PackedByteArray) -> bool:
	return _SaveTransferArchive.is_valid_jpeg_bytes(data)


static func thumbnail_slot_from_name(file_name: String) -> int:
	return _SaveTransferArchive.thumbnail_slot_from_name(file_name)


static func export_retail_sav_zip(dest_zip: String, session_ctrl: Object) -> Dictionary:
	return _SaveTransferArchive.export_retail_sav_zip(dest_zip, session_ctrl)


static func export_format_zip(format_id: String, dest_zip_path: String, session_ctrl: Object, include_thumbnails: bool = true) -> Dictionary:
	return _SaveTransferArchive.export_format_zip(format_id, dest_zip_path, session_ctrl, include_thumbnails)


static func _save_transfer_files(save_dir: String) -> PackedStringArray:
	return _SaveTransferArchive.save_transfer_files(save_dir)


static func _write_file_atomic(target_path: String, bytes: PackedByteArray) -> bool:
	return _SaveTransferArchive.write_bytes_atomic(target_path, bytes)


static func stage_uri_to_temp_file(src_path: String, temp_dir: String) -> String:
	return _SaveTransferArchive.stage_uri_to_temp_file(src_path, temp_dir)


static func commit_staged_file_to_uri(staged_abs: String, dest_uri: String) -> bool:
	return _SaveTransferArchive.commit_staged_file_to_uri(staged_abs, dest_uri)


static func export_saves_zip(save_dir: String, dest_zip: String) -> Dictionary:
	return _SaveTransferArchive.export_saves_zip(save_dir, dest_zip)


static func inspect_save_zip(zip_path: String, save_dir: String = "", session_ctrl: Object = null) -> Dictionary:
	return _SaveTransferArchive.inspect_save_zip(zip_path, save_dir, session_ctrl)


static func inspect_import_file(path: String, session_ctrl: Object = null, save_dir: String = "", orig_name: String = "") -> Dictionary:
	return _SaveTransferArchive.inspect_import_file(path, session_ctrl, save_dir, orig_name)


static func apply_save_zip(zip_path: String, save_dir: String, backup_dir: String, session_ctrl: Object = null) -> Dictionary:
	return _SaveTransferArchive.apply_save_zip(zip_path, save_dir, backup_dir, session_ctrl)


static func apply_single_import_to_slot(inspect_info: Dictionary, path: String, target_slot: int, save_dir: String, session_ctrl: Object = null) -> Dictionary:
	return _SaveTransferArchive.apply_single_import_to_slot(inspect_info, path, target_slot, save_dir, session_ctrl)


static func _format_display_name(format_id: String) -> String:
	match format_id:
		"steam.wolf":
			return "Steam 版（WOLF .sav · 140）"
		"dlsite.wolf":
			return "DLsite 日文版（WOLF .sav · 142）"
		"hbox.rmmv":
			return "HBOX 安卓版（RPG Maker MV .rpgsave）"
		"native.json":
			return "重制版原生备份（JSON）"
		_:
			return format_id


func _make_info_card() -> Dictionary:
	var card := PanelContainer.new()
	var card_style := _make_modal_style(Color(0.075, 0.082, 0.106, 0.92), Color(0.32, 0.35, 0.42, 0.75))
	card_style.set_content_margin_all(10)
	card.add_theme_stylebox_override("panel", card_style)
	var scroll := ScrollContainer.new()
	scroll.horizontal_scroll_mode = ScrollContainer.SCROLL_MODE_DISABLED
	scroll.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	scroll.size_flags_vertical = Control.SIZE_EXPAND_FILL
	card.add_child(scroll)
	var lbl := Label.new()
	lbl.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	lbl.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	lbl.add_theme_font_override("font", UiSkin.font())
	lbl.add_theme_font_size_override("font_size", 15)
	lbl.add_theme_color_override("font_color", Color(0.84, 0.86, 0.90, 1.0))
	scroll.add_child(lbl)
	return {"card": card, "label": lbl, "scroll": scroll}


func _build_save_transfer() -> void:
	if _transfer_root != null:
		return
	var shell := _create_modal_shell("SaveTransferModal", 132, 0.72, Vector2(380.0, 256.0), true, [26, 20, 26, 20], 10)
	_transfer_root = shell["root"]
	var col: VBoxContainer = shell["column"]
	var boxes := _modal_button_boxes()

	_transfer_title = Label.new()
	_transfer_title.text = "跨端存档导入 / 导出"
	_transfer_title.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	_transfer_title.add_theme_font_override("font", UiSkin.bold_font())
	_transfer_title.add_theme_font_size_override("font_size", 23)
	_transfer_title.add_theme_color_override("font_color", Color(0.96, 0.97, 0.99, 1.0))
	col.add_child(_transfer_title)

	# --- View 1: Main two-button hub ---
	_transfer_main_view = VBoxContainer.new()
	_transfer_main_view.size_flags_vertical = Control.SIZE_EXPAND_FILL
	_transfer_main_view.add_theme_constant_override("separation", 14)
	col.add_child(_transfer_main_view)

	var list_pack := _make_info_card()
	var list_card: PanelContainer = list_pack["card"]
	list_card.size_flags_vertical = Control.SIZE_EXPAND_FILL
	list_card.custom_minimum_size = Vector2(0, 160)
	_transfer_list = list_pack["label"]
	_transfer_list_scroll = list_pack["scroll"]
	_transfer_main_view.add_child(list_card)

	var main_actions := HBoxContainer.new()
	main_actions.add_theme_constant_override("separation", 16)
	main_actions.alignment = BoxContainer.ALIGNMENT_CENTER
	_transfer_main_view.add_child(main_actions)

	_transfer_import_btn = Button.new()
	_transfer_import_btn.text = "导入存档"
	_style_modal_button(_transfer_import_btn, boxes, Vector2(180, 46), 17)
	_transfer_import_btn.pressed.connect(_on_transfer_import_pressed)
	main_actions.add_child(_transfer_import_btn)

	_transfer_export_btn = Button.new()
	_transfer_export_btn.text = "导出存档"
	_style_modal_button(_transfer_export_btn, boxes, Vector2(180, 46), 17)
	_transfer_export_btn.pressed.connect(_open_export_step1)
	main_actions.add_child(_transfer_export_btn)

	_transfer_lan_qr_btn = Button.new()
	_transfer_lan_qr_btn.text = "局域网扫码传档"
	_style_modal_button(_transfer_lan_qr_btn, boxes, Vector2(204, 46), 17)
	_transfer_lan_qr_btn.pressed.connect(open_lan_qr_transfer)
	main_actions.add_child(_transfer_lan_qr_btn)

	var main_footer := HBoxContainer.new()
	main_footer.alignment = BoxContainer.ALIGNMENT_CENTER
	_transfer_main_view.add_child(main_footer)

	var close_btn := Button.new()
	_transfer_close_btn = close_btn
	close_btn.text = "关闭" if _touch_ui_enabled else "关闭（Esc）"
	_style_modal_button(close_btn, boxes, Vector2(168, 40), 16)
	close_btn.pressed.connect(close_save_transfer)
	main_footer.add_child(close_btn)

	# --- View 1b: LAN QR upload ---
	_transfer_lan_qr_view = VBoxContainer.new()
	_transfer_lan_qr_view.size_flags_vertical = Control.SIZE_EXPAND_FILL
	_transfer_lan_qr_view.add_theme_constant_override("separation", 10)
	_transfer_lan_qr_view.visible = false
	col.add_child(_transfer_lan_qr_view)

	var lan_row := HBoxContainer.new()
	lan_row.size_flags_vertical = Control.SIZE_EXPAND_FILL
	lan_row.add_theme_constant_override("separation", 18)
	lan_row.alignment = BoxContainer.ALIGNMENT_CENTER
	_transfer_lan_qr_view.add_child(lan_row)

	var qr_frame := PanelContainer.new()
	qr_frame.size_flags_horizontal = Control.SIZE_SHRINK_CENTER
	qr_frame.size_flags_vertical = Control.SIZE_SHRINK_CENTER
	var qr_style := _make_modal_style(Color(1.0, 1.0, 1.0, 1.0), Color(0.85, 0.88, 0.94, 0.95))
	qr_style.set_content_margin_all(6)
	qr_frame.add_theme_stylebox_override("panel", qr_style)
	lan_row.add_child(qr_frame)

	_lan_qr_texture_rect = TextureRect.new()
	_lan_qr_texture_rect.custom_minimum_size = Vector2(216, 216)
	_lan_qr_texture_rect.expand_mode = TextureRect.EXPAND_IGNORE_SIZE
	_lan_qr_texture_rect.stretch_mode = TextureRect.STRETCH_KEEP_ASPECT_CENTERED
	_lan_qr_texture_rect.texture_filter = CanvasItem.TEXTURE_FILTER_NEAREST
	qr_frame.add_child(_lan_qr_texture_rect)

	var lan_info_col := VBoxContainer.new()
	lan_info_col.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	lan_info_col.size_flags_vertical = Control.SIZE_EXPAND_FILL
	lan_info_col.alignment = BoxContainer.ALIGNMENT_CENTER
	lan_info_col.add_theme_constant_override("separation", 10)
	lan_row.add_child(lan_info_col)

	_lan_guide_label = Label.new()
	_lan_guide_label.text = "请使用系统相机 / Safari / 系统浏览器扫码上传（避免微信内置浏览器拦截，保持当前页面前台常驻）；若开启全局代理/VPN 请绕过局域网段"
	_lan_guide_label.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	_lan_guide_label.add_theme_font_override("font", UiSkin.bold_font())
	_lan_guide_label.add_theme_font_size_override("font_size", 16)
	_lan_guide_label.add_theme_color_override("font_color", Color(0.95, 0.97, 1.0, 1.0))
	lan_info_col.add_child(_lan_guide_label)

	_lan_url_label = Label.new()
	_lan_url_label.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	_lan_url_label.add_theme_font_override("font", UiSkin.bold_font())
	_lan_url_label.add_theme_font_size_override("font_size", 18)
	_lan_url_label.add_theme_color_override("font_color", Color(0.55, 0.90, 1.0, 1.0))
	lan_info_col.add_child(_lan_url_label)

	_lan_nic_label = Label.new()
	_lan_nic_label.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	_lan_nic_label.add_theme_font_override("font", UiSkin.font())
	_lan_nic_label.add_theme_font_size_override("font_size", 13)
	_lan_nic_label.add_theme_color_override("font_color", Color(0.76, 0.80, 0.88, 1.0))
	lan_info_col.add_child(_lan_nic_label)

	var lan_btns := HBoxContainer.new()
	lan_btns.add_theme_constant_override("separation", 12)
	lan_info_col.add_child(lan_btns)

	_lan_copy_btn = Button.new()
	_lan_copy_btn.text = "一键复制地址"
	_style_modal_button(_lan_copy_btn, boxes, Vector2(148, 40), 15)
	_lan_copy_btn.pressed.connect(_copy_lan_url)
	lan_btns.add_child(_lan_copy_btn)

	_lan_switch_nic_btn = Button.new()
	_lan_switch_nic_btn.text = "切换网卡"
	_style_modal_button(_lan_switch_nic_btn, boxes, Vector2(124, 40), 15)
	_lan_switch_nic_btn.visible = false
	_lan_switch_nic_btn.pressed.connect(_cycle_lan_url)
	lan_btns.add_child(_lan_switch_nic_btn)

	_lan_retry_btn = Button.new()
	_lan_retry_btn.text = "重新开启"
	_style_modal_button(_lan_retry_btn, boxes, Vector2(124, 40), 15)
	_lan_retry_btn.visible = false
	_lan_retry_btn.pressed.connect(_start_lan_qr_session)
	lan_btns.add_child(_lan_retry_btn)

	var lan_footer := HBoxContainer.new()
	lan_footer.alignment = BoxContainer.ALIGNMENT_CENTER
	_transfer_lan_qr_view.add_child(lan_footer)

	_lan_back_btn = Button.new()
	_lan_back_btn.text = "关闭扫码并返回"
	_style_modal_button(_lan_back_btn, boxes, Vector2(180, 40), 16)
	_lan_back_btn.pressed.connect(close_lan_qr_view)
	lan_footer.add_child(_lan_back_btn)

	# --- View 2: Batch / System overwrite confirm ---
	_transfer_batch_view = VBoxContainer.new()
	_transfer_batch_view.size_flags_vertical = Control.SIZE_EXPAND_FILL
	_transfer_batch_view.add_theme_constant_override("separation", 12)
	_transfer_batch_view.visible = false
	col.add_child(_transfer_batch_view)

	var batch_pack := _make_info_card()
	var batch_card: PanelContainer = batch_pack["card"]
	batch_card.size_flags_vertical = Control.SIZE_EXPAND_FILL
	batch_card.custom_minimum_size = Vector2(0, 210)
	_transfer_batch_info = batch_pack["label"]
	_transfer_batch_scroll = batch_pack["scroll"]
	_transfer_batch_view.add_child(batch_card)

	_transfer_batch_warn = Label.new()
	_transfer_batch_warn.text = "确认后将覆盖当前已有存档（写入前会自动保留旧档备份）"
	_transfer_batch_warn.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	_transfer_batch_warn.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	_transfer_batch_warn.add_theme_font_override("font", UiSkin.bold_font())
	_transfer_batch_warn.add_theme_font_size_override("font_size", 16)
	_transfer_batch_warn.add_theme_color_override("font_color", Color(1.0, 0.72, 0.42, 1.0))
	_transfer_batch_view.add_child(_transfer_batch_warn)

	var batch_footer := HBoxContainer.new()
	batch_footer.add_theme_constant_override("separation", 20)
	batch_footer.alignment = BoxContainer.ALIGNMENT_CENTER
	_transfer_batch_view.add_child(batch_footer)

	_transfer_batch_confirm_btn = Button.new()
	_transfer_batch_confirm_btn.text = "确认覆盖"
	_style_modal_button(_transfer_batch_confirm_btn, boxes, Vector2(176, 44), 17)
	_transfer_batch_confirm_btn.pressed.connect(_confirm_batch_import)
	batch_footer.add_child(_transfer_batch_confirm_btn)

	_transfer_batch_cancel_btn = Button.new()
	_transfer_batch_cancel_btn.text = "取消"
	_style_modal_button(_transfer_batch_cancel_btn, boxes, Vector2(156, 44), 17)
	_transfer_batch_cancel_btn.pressed.connect(_cancel_pending_import)
	batch_footer.add_child(_transfer_batch_cancel_btn)

	# --- View 3: Single save target slot picker (1..32 paginated) ---
	_transfer_slot_pick_view = VBoxContainer.new()
	_transfer_slot_pick_view.size_flags_vertical = Control.SIZE_EXPAND_FILL
	_transfer_slot_pick_view.add_theme_constant_override("separation", 8)
	_transfer_slot_pick_view.visible = false
	col.add_child(_transfer_slot_pick_view)

	_transfer_slot_pick_info = Label.new()
	_transfer_slot_pick_info.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	_transfer_slot_pick_info.add_theme_font_override("font", UiSkin.font())
	_transfer_slot_pick_info.add_theme_font_size_override("font_size", 14)
	_transfer_slot_pick_info.add_theme_color_override("font_color", Color(0.86, 0.90, 0.96, 1.0))
	_transfer_slot_pick_view.add_child(_transfer_slot_pick_info)

	var page_bar := HBoxContainer.new()
	page_bar.add_theme_constant_override("separation", 12)
	page_bar.alignment = BoxContainer.ALIGNMENT_CENTER
	_transfer_slot_pick_view.add_child(page_bar)

	_transfer_slot_prev_btn = Button.new()
	_transfer_slot_prev_btn.text = "上一页"
	_style_modal_button(_transfer_slot_prev_btn, boxes, Vector2(104, 34), 14)
	_transfer_slot_prev_btn.pressed.connect(func() -> void: _set_import_slot_page(_transfer_slot_page - 1))
	page_bar.add_child(_transfer_slot_prev_btn)

	_transfer_slot_page_lbl = Label.new()
	_transfer_slot_page_lbl.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	_transfer_slot_page_lbl.custom_minimum_size = Vector2(220, 0)
	_transfer_slot_page_lbl.add_theme_font_override("font", UiSkin.font())
	_transfer_slot_page_lbl.add_theme_font_size_override("font_size", 15)
	_transfer_slot_page_lbl.add_theme_color_override("font_color", Color(0.92, 0.94, 0.98, 1.0))
	page_bar.add_child(_transfer_slot_page_lbl)

	_transfer_slot_next_btn = Button.new()
	_transfer_slot_next_btn.text = "下一页"
	_style_modal_button(_transfer_slot_next_btn, boxes, Vector2(104, 34), 14)
	_transfer_slot_next_btn.pressed.connect(func() -> void: _set_import_slot_page(_transfer_slot_page + 1))
	page_bar.add_child(_transfer_slot_next_btn)

	var slot_scroll := ScrollContainer.new()
	slot_scroll.size_flags_vertical = Control.SIZE_EXPAND_FILL
	slot_scroll.horizontal_scroll_mode = ScrollContainer.SCROLL_MODE_DISABLED
	slot_scroll.custom_minimum_size = Vector2(0, 200)
	_transfer_slot_scroll = slot_scroll
	_transfer_slot_pick_view.add_child(slot_scroll)

	_transfer_slot_list_box = VBoxContainer.new()
	_transfer_slot_list_box.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_transfer_slot_list_box.add_theme_constant_override("separation", 6)
	slot_scroll.add_child(_transfer_slot_list_box)

	var slot_footer := HBoxContainer.new()
	slot_footer.add_theme_constant_override("separation", 20)
	slot_footer.alignment = BoxContainer.ALIGNMENT_CENTER
	_transfer_slot_pick_view.add_child(slot_footer)

	_transfer_slot_confirm_btn = Button.new()
	_transfer_slot_confirm_btn.text = "确认导入到栏位 01"
	_style_modal_button(_transfer_slot_confirm_btn, boxes, Vector2(224, 42), 16)
	_transfer_slot_confirm_btn.pressed.connect(_confirm_single_slot_import)
	slot_footer.add_child(_transfer_slot_confirm_btn)

	_transfer_slot_cancel_btn = Button.new()
	_transfer_slot_cancel_btn.text = "取消"
	_style_modal_button(_transfer_slot_cancel_btn, boxes, Vector2(140, 42), 16)
	_transfer_slot_cancel_btn.pressed.connect(_cancel_pending_import)
	slot_footer.add_child(_transfer_slot_cancel_btn)

	# --- View 4: Export Step 1 (scope selection) ---
	_transfer_export_step1_view = VBoxContainer.new()
	_transfer_export_step1_view.size_flags_vertical = Control.SIZE_EXPAND_FILL
	_transfer_export_step1_view.add_theme_constant_override("separation", 10)
	_transfer_export_step1_view.visible = false
	col.add_child(_transfer_export_step1_view)

	var exp_all_row := HBoxContainer.new()
	exp_all_row.alignment = BoxContainer.ALIGNMENT_CENTER
	_transfer_export_step1_view.add_child(exp_all_row)

	_transfer_export_all_btn = Button.new()
	_transfer_export_all_btn.text = "导出全部存档（含缩略图与系统档，.zip）"
	_style_modal_button(_transfer_export_all_btn, boxes, Vector2(420, 44), 16)
	_transfer_export_all_btn.pressed.connect(func() -> void: _open_export_step2("all", 1))
	exp_all_row.add_child(_transfer_export_all_btn)

	var single_hdr := Label.new()
	single_hdr.text = "导出单个存档（点击下方已有栏位进入格式选择）："
	single_hdr.add_theme_font_override("font", UiSkin.font())
	single_hdr.add_theme_font_size_override("font_size", 15)
	single_hdr.add_theme_color_override("font_color", Color(0.88, 0.90, 0.95, 1.0))
	_transfer_export_step1_view.add_child(single_hdr)

	var exp_slot_scroll := ScrollContainer.new()
	exp_slot_scroll.size_flags_vertical = Control.SIZE_EXPAND_FILL
	exp_slot_scroll.horizontal_scroll_mode = ScrollContainer.SCROLL_MODE_DISABLED
	exp_slot_scroll.custom_minimum_size = Vector2(0, 180)
	_transfer_export_slot_scroll = exp_slot_scroll
	_transfer_export_step1_view.add_child(exp_slot_scroll)

	_transfer_export_slot_list = VBoxContainer.new()
	_transfer_export_slot_list.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_transfer_export_slot_list.add_theme_constant_override("separation", 6)
	exp_slot_scroll.add_child(_transfer_export_slot_list)

	var step1_footer := HBoxContainer.new()
	step1_footer.alignment = BoxContainer.ALIGNMENT_CENTER
	_transfer_export_step1_view.add_child(step1_footer)

	var step1_back_btn := Button.new()
	step1_back_btn.text = "返回"
	_style_modal_button(step1_back_btn, boxes, Vector2(156, 40), 16)
	step1_back_btn.pressed.connect(func() -> void: _set_transfer_view("main"))
	step1_footer.add_child(step1_back_btn)

	# --- View 5: Export Step 2 (target format selection) ---
	_transfer_export_step2_view = VBoxContainer.new()
	_transfer_export_step2_view.size_flags_vertical = Control.SIZE_EXPAND_FILL
	_transfer_export_step2_view.add_theme_constant_override("separation", 10)
	_transfer_export_step2_view.visible = false
	col.add_child(_transfer_export_step2_view)

	_transfer_export_scope_lbl = Label.new()
	_transfer_export_scope_lbl.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	_transfer_export_scope_lbl.add_theme_font_override("font", UiSkin.bold_font())
	_transfer_export_scope_lbl.add_theme_font_size_override("font_size", 16)
	_transfer_export_scope_lbl.add_theme_color_override("font_color", Color(0.90, 0.94, 1.0, 1.0))
	_transfer_export_step2_view.add_child(_transfer_export_scope_lbl)

	var fmt_col := VBoxContainer.new()
	fmt_col.size_flags_vertical = Control.SIZE_EXPAND_FILL
	fmt_col.alignment = BoxContainer.ALIGNMENT_CENTER
	fmt_col.add_theme_constant_override("separation", 10)
	_transfer_export_fmt_col = fmt_col
	_transfer_export_step2_view.add_child(fmt_col)

	_transfer_fmt_steam_btn = Button.new()
	_transfer_fmt_steam_btn.text = "Steam 版（WOLF .sav · 140）"
	_style_modal_button(_transfer_fmt_steam_btn, boxes, Vector2(440, 44), 16)
	_transfer_fmt_steam_btn.pressed.connect(func() -> void: _on_export_format_chosen("steam.wolf"))
	fmt_col.add_child(_transfer_fmt_steam_btn)

	_transfer_fmt_dlsite_btn = Button.new()
	_transfer_fmt_dlsite_btn.text = "DLsite 日文版（WOLF .sav · 142）"
	_style_modal_button(_transfer_fmt_dlsite_btn, boxes, Vector2(440, 44), 16)
	_transfer_fmt_dlsite_btn.pressed.connect(func() -> void: _on_export_format_chosen("dlsite.wolf"))
	fmt_col.add_child(_transfer_fmt_dlsite_btn)

	_transfer_fmt_hbox_btn = Button.new()
	_transfer_fmt_hbox_btn.text = "HBOX 安卓版（RPG Maker MV .rpgsave）"
	_style_modal_button(_transfer_fmt_hbox_btn, boxes, Vector2(440, 44), 16)
	_transfer_fmt_hbox_btn.pressed.connect(func() -> void: _on_export_format_chosen("hbox.rmmv"))
	fmt_col.add_child(_transfer_fmt_hbox_btn)

	_transfer_fmt_native_btn = Button.new()
	_transfer_fmt_native_btn.text = "重制版原生备份（JSON）"
	_style_modal_button(_transfer_fmt_native_btn, boxes, Vector2(440, 40), 15)
	_transfer_fmt_native_btn.pressed.connect(func() -> void: _on_export_format_chosen("native.json"))
	fmt_col.add_child(_transfer_fmt_native_btn)

	_transfer_android_export_box = VBoxContainer.new()
	_transfer_android_export_box.size_flags_vertical = Control.SIZE_EXPAND_FILL
	_transfer_android_export_box.alignment = BoxContainer.ALIGNMENT_CENTER
	_transfer_android_export_box.add_theme_constant_override("separation", 12)
	_transfer_android_export_box.visible = false
	_transfer_export_step2_view.add_child(_transfer_android_export_box)

	_transfer_android_export_label = Label.new()
	_transfer_android_export_label.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	_transfer_android_export_label.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	_transfer_android_export_label.add_theme_font_override("font", UiSkin.font())
	_transfer_android_export_label.add_theme_font_size_override("font_size", 15)
	_transfer_android_export_label.add_theme_color_override("font_color", Color(0.88, 0.92, 0.98, 1.0))
	_transfer_android_export_box.add_child(_transfer_android_export_label)

	_transfer_android_share_btn = Button.new()
	_transfer_android_share_btn.text = "系统分享（微信 / QQ / 其他应用）"
	_style_modal_button(_transfer_android_share_btn, boxes, Vector2(440, 48), 16)
	_transfer_android_share_btn.pressed.connect(_execute_android_sharesheet_export)
	_transfer_android_export_box.add_child(_transfer_android_share_btn)

	_transfer_android_local_btn = Button.new()
	_transfer_android_local_btn.text = "保存到手机目录"
	_style_modal_button(_transfer_android_local_btn, boxes, Vector2(440, 48), 16)
	_transfer_android_local_btn.pressed.connect(_execute_android_local_export)
	_transfer_android_export_box.add_child(_transfer_android_local_btn)

	_transfer_android_fallback_hint = Label.new()
	_transfer_android_fallback_hint.text = "当前未启用完整导出插件，「系统分享」已隐藏；请直接点击「保存到手机目录」或使用「局域网扫码传档」。"
	_transfer_android_fallback_hint.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	_transfer_android_fallback_hint.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	_transfer_android_fallback_hint.add_theme_font_override("font", UiSkin.font())
	_transfer_android_fallback_hint.add_theme_font_size_override("font_size", 13)
	_transfer_android_fallback_hint.add_theme_color_override("font_color", Color(0.86, 0.78, 0.56, 1.0))
	_transfer_android_fallback_hint.visible = false
	_transfer_android_export_box.add_child(_transfer_android_fallback_hint)

	var step2_footer := HBoxContainer.new()
	step2_footer.add_theme_constant_override("separation", 20)
	step2_footer.alignment = BoxContainer.ALIGNMENT_CENTER
	_transfer_export_step2_view.add_child(step2_footer)

	var step2_prev_btn := Button.new()
	step2_prev_btn.text = "上一步"
	_style_modal_button(step2_prev_btn, boxes, Vector2(148, 40), 16)
	step2_prev_btn.pressed.connect(_on_export_step2_back)
	step2_footer.add_child(step2_prev_btn)

	var step2_cancel_btn := Button.new()
	step2_cancel_btn.text = "取消"
	_style_modal_button(step2_cancel_btn, boxes, Vector2(148, 40), 16)
	step2_cancel_btn.pressed.connect(func() -> void: _set_transfer_view("main"))
	step2_footer.add_child(step2_cancel_btn)

	# --- Shared status bar ---
	_transfer_status = Label.new()
	_transfer_status.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	_transfer_status.vertical_alignment = VERTICAL_ALIGNMENT_CENTER
	_transfer_status.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	_transfer_status.custom_minimum_size = Vector2(0, 38)
	_transfer_status.add_theme_font_override("font", UiSkin.font())
	_transfer_status.add_theme_font_size_override("font_size", 14)
	_transfer_status.add_theme_color_override("font_color", Color(0.84, 0.86, 0.90, 1.0))
	col.add_child(_transfer_status)


func save_transfer_open() -> bool:
	return _transfer_open


func save_transfer_view() -> String:
	return _transfer_view


func _set_transfer_view(view_name: String) -> void:
	_reset_touch_scroll()
	if _transfer_view == "lan_qr" and view_name != "lan_qr" and _lan_server_active:
		stop_lan_upload_server()
	_transfer_view = view_name
	if _transfer_main_view != null:
		_transfer_main_view.visible = view_name == "main"
	if _transfer_lan_qr_view != null:
		_transfer_lan_qr_view.visible = view_name == "lan_qr"
	if _transfer_batch_view != null:
		_transfer_batch_view.visible = view_name == "import_batch_confirm"
	if _transfer_slot_pick_view != null:
		_transfer_slot_pick_view.visible = view_name == "import_slot_pick"
	if _transfer_export_step1_view != null:
		_transfer_export_step1_view.visible = view_name == "export_step1"
	if _transfer_export_step2_view != null:
		_transfer_export_step2_view.visible = view_name == "export_step2"
	if _transfer_title != null:
		match view_name:
			"lan_qr":
				_transfer_title.text = "局域网扫码传档"
			"import_batch_confirm":
				var is_sys := str(_pending_import_info.get("mode", "")) == "system_only"
				_transfer_title.text = "系统档覆盖确认" if is_sys else "批量覆盖确认"
			"import_slot_pick":
				_transfer_title.text = "选择目标存档栏位"
			"export_step1":
				_transfer_title.text = "导出存档 · 步骤 1：选择导出范围"
			"export_step2":
				_transfer_title.text = "导出存档 · 步骤 2：选择导出存档格式"
			_:
				_transfer_title.text = "跨端存档导入 / 导出"


func open_save_transfer(save_dir: String, session_ctrl: Object = null) -> void:
	_build_save_transfer()
	_transfer_save_dir = save_dir
	_transfer_session = session_ctrl
	stop_lan_upload_server()
	_start_android_lan_monitor()
	_clear_pending_import()
	_refresh_transfer_listing()
	_set_transfer_view("main")
	if _transfer_status != null:
		_transfer_status.text = "支持 Steam / DLsite（.sav）、HBOX（.rpgsave）、重制版 JSON 与存档压缩包（.zip）。"
	if _transfer_root != null:
		_transfer_root.visible = true
	_transfer_open = true


func open_save_transfer_for_batch(batch: Dictionary, save_dir: String, session_ctrl: Object = null) -> void:
	_build_save_transfer()
	_transfer_save_dir = save_dir
	_transfer_session = session_ctrl
	stop_lan_upload_server()
	_clear_pending_import()
	_refresh_transfer_listing()
	if _transfer_root != null:
		_transfer_root.visible = true
	_transfer_open = true
	present_import_batch(batch)


func close_save_transfer() -> void:
	if not _transfer_open:
		return
	_transfer_open = false
	_reset_touch_scroll()
	stop_lan_upload_server()
	if not _ios_picker_mode.is_empty():
		_ios_picker_mode = "abandoned"
	else:
		_cleanup_ios_export_temp()
	if _android_export_in_flight:
		# Defer deleting the active temp directory so a running native background copy is never truncated.
		if not _android_export_temp_dir.is_empty():
			_android_retired_export_dirs.append(_android_export_temp_dir)
			_android_export_temp_dir = ""
		_android_export_in_flight = false
	else:
		_cleanup_android_export_temp()
	_clear_pending_import()
	_set_transfer_view("main")
	if _transfer_root != null:
		_transfer_root.visible = false
	save_transfer_closed.emit()


func _exit_tree() -> void:
	_reset_touch_scroll()
	stop_lan_upload_server()
	_ios_picker_mode = ""
	_cleanup_ios_export_temp()
	_android_export_in_flight = false
	_cleanup_android_export_temp()
	_cleanup_retired_android_export_dirs()
	_clear_pending_import()


func on_app_paused() -> void:
	_reset_touch_scroll()
	if _lan_server_active:
		stop_lan_upload_server("应用已切入后台，局域网扫码传档服务已停止，请重新开启。")
	else:
		_stop_android_lan_monitor()


func is_lan_upload_active() -> bool:
	return _lan_server_active


func open_lan_qr_transfer() -> void:
	_build_save_transfer()
	if _reject_if_ios_picker_busy():
		return
	_clear_pending_import()
	_set_transfer_view("lan_qr")
	if _transfer_root != null:
		_transfer_root.visible = true
	_transfer_open = true
	_start_lan_qr_session()


func close_lan_qr_view() -> void:
	stop_lan_upload_server()
	_set_transfer_view("main")
	if _transfer_status != null:
		_transfer_status.text = "已关闭局域网扫码传档。"


func _ensure_lan_server() -> Object:
	if _lan_server == null and _LanSaveUploadServer != null:
		_lan_server = _LanSaveUploadServer.new()
	if _lan_server != null and not _lan_staging_root_override.is_empty() and _lan_server.has_method("SetStagingRoot"):
		_lan_server.call("SetStagingRoot", _lan_staging_root_override)
	return _lan_server


func _get_ios_lan_bridge() -> Object:
	if _ios_lan_bridge_override != null:
		return _ios_lan_bridge_override
	if _ios_picker != null:
		return _ios_picker
	if not _is_ios_platform() or _IosFilePickerBridge == null:
		return null
	if _ios_lan_bridge == null:
		_ios_lan_bridge = _IosFilePickerBridge.new()
	return _ios_lan_bridge


func _start_android_lan_monitor() -> void:
	if _lan_android_monitoring or not _is_android_platform():
		return
	var android_importer := _get_android_importer()
	if _android_plugin_can_call(android_importer, "start_lan_ip_monitor"):
		android_importer.call("start_lan_ip_monitor")
		_lan_android_monitoring = true


func _stop_android_lan_monitor() -> void:
	if not _lan_android_monitoring:
		return
	_lan_android_monitoring = false
	var android_importer := _get_android_importer()
	if _android_plugin_can_call(android_importer, "stop_lan_ip_monitor"):
		android_importer.call("stop_lan_ip_monitor")


static func _extract_url_host(url: String) -> String:
	var s := url.strip_edges()
	var scheme_idx := s.find("://")
	if scheme_idx >= 0:
		s = s.substr(scheme_idx + 3)
	var slash_idx := s.find("/")
	if slash_idx >= 0:
		s = s.substr(0, slash_idx)
	var colon_idx := s.rfind(":")
	if colon_idx > 0 and not s.begins_with("["):
		s = s.substr(0, colon_idx)
	return s.strip_edges()


func _start_lan_qr_session() -> void:
	_lan_ip_labels.clear()
	var srv := _ensure_lan_server()
	if srv == null or not srv.has_method("StartServer"):
		_lan_server_active = false
		_sync_lan_qr_no_ip("无法初始化局域网上传服务。")
		return
	if srv.has_method("SetExternalLanCandidatesJson"):
		srv.call("SetExternalLanCandidatesJson", "")
	if _is_android_platform():
		_start_android_lan_monitor()
		var android_importer := _get_android_importer()
		if _android_plugin_can_call(android_importer, "get_lan_ipv4_list"):
			var cand_json := str(android_importer.call("get_lan_ipv4_list")).strip_edges()
			if not cand_json.is_empty() and srv.has_method("SetExternalLanCandidatesJson"):
				srv.call("SetExternalLanCandidatesJson", cand_json)
	elif _is_ios_platform():
		var ios_bridge := _get_ios_lan_bridge()
		if ios_bridge != null:
			if ios_bridge.has_method("TriggerLocalNetworkPrivacyAlert"):
				ios_bridge.call("TriggerLocalNetworkPrivacyAlert")
			if ios_bridge.has_method("GetClassifiedLanIpsJson"):
				var ios_ips_json := str(ios_bridge.call("GetClassifiedLanIpsJson")).strip_edges()
				var parsed_ips: Variant = JSON.parse_string(ios_ips_json) if not ios_ips_json.is_empty() else null
				if parsed_ips is Dictionary:
					var d_ips: Dictionary = parsed_ips
					var wifi_ip := str(d_ips.get("wifi", "")).strip_edges()
					var hotspot_ip := str(d_ips.get("hotspot", "")).strip_edges()
					if not wifi_ip.is_empty():
						_lan_ip_labels[wifi_ip] = "（Wi-Fi）"
					if not hotspot_ip.is_empty():
						_lan_ip_labels[hotspot_ip] = "（个人热点）"
					if (not wifi_ip.is_empty() or not hotspot_ip.is_empty()) and srv.has_method("SetExternalLanCandidatesJson"):
						srv.call("SetExternalLanCandidatesJson", ios_ips_json)

	var res_var: Variant = srv.call("StartServer")
	var res: Dictionary = res_var if res_var is Dictionary else {}
	var ok := bool(res.get("ok", false))
	var has_lan := bool(res.get("has_lan_ip", false))
	var err := str(res.get("error", ""))
	var err_code := str(res.get("error_code", "")).strip_edges()
	var lan_source := str(res.get("lan_source", "")).strip_edges()
	var urls := PackedStringArray()
	var raw_urls: Variant = res.get("all_urls", [])
	if raw_urls is Array:
		for item in raw_urls:
			var s := str(item).strip_edges()
			if not s.is_empty() and not urls.has(s):
				urls.append(s)
	var primary := str(res.get("url", "")).strip_edges()
	if not primary.is_empty() and not urls.has(primary):
		urls.insert(0, primary)

	_lan_urls = urls
	_lan_url_index = 0
	if not ok:
		_lan_server_active = false
		_stop_android_lan_monitor()
		if err_code == "EACCES":
			_sync_lan_qr_no_ip("网络权限被拒（EACCES）：当前应用缺少局域网监听权限（INTERNET），请确认使用完整权限版本或检查系统网络权限设置。")
		else:
			_sync_lan_qr_no_ip("无法启动局域网传档服务：%s" % (err if not err.is_empty() else "端口绑定失败"))
		return
	if not primary.is_empty():
		var primary_host := _extract_url_host(primary)
		if not primary_host.is_empty() and not _lan_ip_labels.has(primary_host):
			if lan_source == "wifi":
				_lan_ip_labels[primary_host] = "（Wi-Fi）"
			elif lan_source == "hotspot":
				_lan_ip_labels[primary_host] = "（个人热点）"
	_lan_server_active = true
	if not has_lan or _lan_urls.is_empty():
		_sync_lan_qr_no_ip("未检测到可用的局域网 IP（请确认设备已连接同一 Wi-Fi 后点击「重新开启」）。")
		return
	if _lan_retry_btn != null:
		_lan_retry_btn.visible = false
	_apply_selected_lan_url()
	if _transfer_status != null:
		_transfer_status.text = "服务已启动：请使用系统相机 / Safari / 系统浏览器扫码上传（若开 VPN 请绕过局域网段）。"


func _sync_lan_qr_no_ip(message: String) -> void:
	if _lan_qr_texture_rect != null:
		_lan_qr_texture_rect.texture = null
	if _lan_url_label != null:
		_lan_url_label.text = message
	if _lan_nic_label != null:
		_lan_nic_label.text = "支持 .sav / .rpgsave / .json / .zip（单次最多 20 个文件）"
	if _lan_copy_btn != null:
		_lan_copy_btn.disabled = true
	if _lan_switch_nic_btn != null:
		_lan_switch_nic_btn.visible = false
	if _lan_retry_btn != null:
		_lan_retry_btn.visible = true
	if _transfer_status != null:
		_transfer_status.text = message


func _apply_selected_lan_url() -> void:
	if _lan_urls.is_empty():
		_sync_lan_qr_no_ip("未检测到可用的局域网 IP。")
		return
	_lan_url_index = clampi(_lan_url_index, 0, _lan_urls.size() - 1)
	var cur_url := _lan_urls[_lan_url_index]
	var cur_host := _extract_url_host(cur_url)
	var source_tag := str(_lan_ip_labels.get(cur_host, ""))
	if _lan_qr_texture_rect != null:
		_lan_qr_texture_rect.texture = _QrCodeGenerator.create_texture(cur_url, 6, 4)
	if _lan_url_label != null:
		_lan_url_label.text = cur_url + (("  " + source_tag) if not source_tag.is_empty() else "")
	if _lan_nic_label != null:
		if _lan_urls.size() > 1:
			_lan_nic_label.text = "检测到 %d 个局域网地址（当前 %d/%d%s），若扫码无法访问请点击「切换网卡」" % [_lan_urls.size(), _lan_url_index + 1, _lan_urls.size(), source_tag]
		elif not source_tag.is_empty():
			_lan_nic_label.text = "当前通道：%s · 支持 .sav / .rpgsave / .json / .zip（5 分钟无操作自动关闭）" % source_tag.trim_prefix("（").trim_suffix("）")
		else:
			_lan_nic_label.text = "支持 .sav / .rpgsave / .json / .zip（5 分钟无操作自动关闭）"
	if _lan_copy_btn != null:
		_lan_copy_btn.disabled = false
	if _lan_switch_nic_btn != null:
		_lan_switch_nic_btn.visible = _lan_urls.size() > 1


func _cycle_lan_url() -> void:
	if _lan_urls.size() <= 1:
		return
	_lan_url_index = (_lan_url_index + 1) % _lan_urls.size()
	_apply_selected_lan_url()


func _copy_lan_url() -> void:
	if _lan_urls.is_empty():
		return
	var cur_url := _lan_urls[clampi(_lan_url_index, 0, _lan_urls.size() - 1)]
	if DisplayServer.get_name() != "headless":
		DisplayServer.clipboard_set(cur_url)
	if _transfer_status != null:
		_transfer_status.text = "已复制上传地址：%s" % cur_url
	show_toast("已复制局域网地址")


func stop_lan_upload_server(reason_status: String = "") -> void:
	_stop_android_lan_monitor()
	if _lan_server != null and _lan_server_active and _lan_server.has_method("StopServer"):
		_lan_server.call("StopServer")
	_lan_server_active = false
	_lan_urls = PackedStringArray()
	_lan_url_index = 0
	_lan_ip_labels.clear()
	if _lan_qr_texture_rect != null:
		_lan_qr_texture_rect.texture = null
	if _lan_copy_btn != null:
		_lan_copy_btn.disabled = true
	if _lan_switch_nic_btn != null:
		_lan_switch_nic_btn.visible = false
	if _lan_retry_btn != null:
		_lan_retry_btn.visible = (_transfer_view == "lan_qr")
	if not reason_status.is_empty():
		if _lan_url_label != null and _transfer_view == "lan_qr":
			_lan_url_label.text = "服务已停止"
		if _transfer_status != null:
			_transfer_status.text = reason_status


func poll_lan_upload_server() -> void:
	if not _lan_server_active or _lan_server == null:
		return
	var batch_json := str(_lan_server.call("PollLatestBatchJson")) if _lan_server.has_method("PollLatestBatchJson") else ""
	if not batch_json.is_empty():
		stop_lan_upload_server()
		var parsed: Variant = JSON.parse_string(batch_json)
		if parsed is Dictionary:
			present_import_batch(parsed)
		else:
			_set_transfer_view("main")
			if _transfer_status != null:
				_transfer_status.text = "收到局域网上传数据，但批次格式无效。"
		return
	if _lan_server.has_method("PollServerStatus"):
		var st_var: Variant = _lan_server.call("PollServerStatus")
		if st_var is Dictionary:
			var st: Dictionary = st_var
			if bool(st.get("timed_out", false)):
				stop_lan_upload_server("局域网扫码传档已超时关闭（5 分钟无操作），请点击「重新开启」继续。")
			elif not bool(st.get("running", false)):
				var err := str(st.get("last_error", ""))
				stop_lan_upload_server("局域网扫码传档服务已停止" + (("：" + err) if not err.is_empty() else "。"))


func _refresh_transfer_listing() -> void:
	if _transfer_list == null:
		return
	var files := _save_transfer_files(_transfer_save_dir)
	var file_line := "、".join(files) if not files.is_empty() else "（空）"
	_transfer_list.text = "存档目录：%s\n现有文件 (%d)：%s" % [_transfer_save_dir, files.size(), file_line]


func _get_existing_slots() -> Array[Dictionary]:
	var by_slot: Dictionary = {}
	var use_session := _transfer_session != null and _transfer_session.has_method("GetExistingSlotsJson")
	if use_session and not _transfer_save_dir.is_empty():
		var sess_dir := str(_transfer_session.get("SaveDirectory"))
		if not sess_dir.is_empty() and sess_dir.replace("\\", "/").rstrip("/") != _transfer_save_dir.replace("\\", "/").rstrip("/"):
			use_session = false
	if use_session:
		var raw := str(_transfer_session.call("GetExistingSlotsJson"))
		var parsed: Variant = JSON.parse_string(raw) if not raw.is_empty() else null
		if parsed is Array:
			for item in parsed:
				if item is Dictionary:
					var slot := int(item.get("slot", -1))
					if slot >= 1 and slot <= MAX_VISIBLE_SAVE_SLOTS:
						by_slot[slot] = {
							"slot": slot,
							"summary": str(item.get("summary", "")),
							"source_format": str(item.get("source_format", "")),
							"saved_at": str(item.get("saved_at", "")),
						}
	if by_slot.is_empty() and not _transfer_save_dir.is_empty():
		for name in _save_transfer_files(_transfer_save_dir):
			var lower := name.to_lower()
			if lower.begins_with("save_") and lower.ends_with(".json"):
				var slot := _SaveTransferArchive.slot_from_entry_name(lower)
				if slot >= 1 and slot <= MAX_VISIBLE_SAVE_SLOTS:
					by_slot[slot] = {
						"slot": slot,
						"summary": "",
						"source_format": "native.json",
						"saved_at": "",
					}
	var keys := by_slot.keys()
	keys.sort()
	var out: Array[Dictionary] = []
	for k in keys:
		out.append(by_slot[k])
	return out


static func _is_ios_import_temp_path(file_path: String) -> bool:
	if file_path.is_empty():
		return false
	var norm := file_path.replace("\\", "/")
	if norm.get_base_dir().get_file().begins_with("Lwsmf-import-"):
		return true
	var temp_dir := OS.get_temp_dir().replace("\\", "/").rstrip("/")
	return not temp_dir.is_empty() and norm.begins_with(temp_dir + "/")


static func _cleanup_temp_import_file(file_path: String) -> void:
	if file_path.is_empty():
		return
	var parent_dir := file_path.get_base_dir()
	if parent_dir.replace("\\", "/").get_file().begins_with("Lwsmf-import-"):
		_SaveTransferArchive.remove_dir_recursive(parent_dir)
	elif FileAccess.file_exists(file_path):
		DirAccess.remove_absolute(file_path)


func _cleanup_ios_export_temp() -> void:
	if not _ios_export_temp_dir.is_empty():
		_SaveTransferArchive.remove_dir_recursive(_ios_export_temp_dir)
		_ios_export_temp_dir = ""


func is_ios_picker_active() -> bool:
	return not _ios_picker_mode.is_empty()


func _reject_if_ios_picker_busy() -> bool:
	if _ios_picker_mode == "abandoned":
		poll_ios_file_picker()
	if _ios_picker_mode.is_empty():
		return false
	if _transfer_status != null:
		_transfer_status.text = "请先完成或取消当前系统文件选择。"
	return true


func _is_ios_platform() -> bool:
	if _ios_feature_override >= 0:
		return _ios_feature_override == 1
	return OS.has_feature("ios")


func _is_android_platform() -> bool:
	if _android_feature_override >= 0:
		return _android_feature_override == 1
	return OS.has_feature("android")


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


static func _read_ios_picker_error(picker: Object, fallback: String = "") -> String:
	if picker != null:
		var raw_err: Variant = picker.get("LastError")
		if raw_err != null:
			var msg := str(raw_err).strip_edges()
			if not msg.is_empty():
				return msg
	return fallback if not fallback.is_empty() else "原生桥接不可用"


func _ensure_ios_picker() -> Object:
	if _ios_picker != null:
		return _ios_picker
	if not _is_ios_platform() or _IosFilePickerBridge == null:
		_ios_picker_last_error = ""
		return null
	var bridge: Object = _IosFilePickerBridge.new()
	if bridge == null:
		_ios_picker_last_error = "无法初始化系统文件选择器桥接"
		return null
	if not bridge.has_method("IsAvailable") or not bool(bridge.call("IsAvailable")):
		_ios_picker_last_error = _read_ios_picker_error(bridge, "系统文件选择器符号不可用")
		return null
	_ios_picker_last_error = ""
	_ios_picker = bridge
	return _ios_picker


func poll_ios_file_picker() -> void:
	if _ios_picker_mode.is_empty():
		return
	if _ios_picker == null or not _ios_picker.has_method("PollResult"):
		return
	var res_var: Variant = _ios_picker.call("PollResult")
	if not (res_var is Dictionary):
		return
	var res: Dictionary = res_var
	if res.is_empty():
		return
	var mode := _ios_picker_mode
	_ios_picker_mode = ""
	var status := int(res.get("status", 2))
	var path := str(res.get("path", ""))
	if mode == "import":
		if status == 0 and not path.is_empty():
			if _transfer_open:
				_on_transfer_file_selected(path)
			elif _is_ios_import_temp_path(path):
				_cleanup_temp_import_file(path)
		elif status == 1:
			if _transfer_status != null:
				_transfer_status.text = "已取消选择导入文件。"
		else:
			if _transfer_status != null:
				_transfer_status.text = "无法从“文件”应用读取所选存档。"
	elif mode == "export":
		_cleanup_ios_export_temp()
		_set_transfer_view("main")
		if status == 0:
			if _transfer_status != null:
				_transfer_status.text = "已通过系统“文件”应用导出存档。"
			show_toast("存档导出成功")
		elif status == 1:
			if _transfer_status != null:
				_transfer_status.text = "已取消导出存档。"
		else:
			if _transfer_status != null:
				_transfer_status.text = "系统“文件”应用导出失败。"
	else:
		_cleanup_ios_export_temp()
		if _is_ios_import_temp_path(path):
			_cleanup_temp_import_file(path)


func _clear_pending_import() -> void:
	if _pending_import_is_temp and not _pending_import_path.is_empty():
		_cleanup_temp_import_file(_pending_import_path)
	_pending_import_path = ""
	_pending_import_is_temp = false
	_pending_orig_leaf = ""
	_pending_import_info = {}
	_pending_multi_items.clear()
	_pending_import_source = ""
	if not _pending_import_batch_id.is_empty():
		var ack_id := _pending_import_batch_id
		_pending_import_batch_id = ""
		import_batch_acknowledged.emit(ack_id)


func _cancel_pending_import() -> void:
	_clear_pending_import()
	_set_transfer_view("main")
	if _transfer_status != null:
		_transfer_status.text = "已取消待写入的导入操作。"


func _on_native_file_dialog_result(status: bool, selected_paths: PackedStringArray, _filter_idx: int) -> void:
	if not _transfer_open:
		return
	if status and not selected_paths.is_empty():
		_on_transfer_file_selected(selected_paths[0])


func _open_file_dialog(mode: String, filters: PackedStringArray, default_name: String = "") -> void:
	_file_dialog_mode = mode
	var is_save := mode.begins_with("export_")
	if _is_ios_platform():
		if is_save:
			var exp_picker := _ensure_ios_picker()
			var exp_err := _read_ios_picker_error(exp_picker, _ios_picker_last_error)
			if _transfer_status != null:
				_transfer_status.text = "无法打开系统“文件”应用进行导出（%s）" % exp_err
			return
		if _reject_if_ios_picker_busy():
			return
		var ios_picker := _ensure_ios_picker()
		if ios_picker != null and bool(ios_picker.call("PickImportFile")):
			_ios_picker_mode = "import"
			if _transfer_status != null:
				_transfer_status.text = "请在“文件”应用中选择要导入的存档..."
			return
		var imp_err := _read_ios_picker_error(ios_picker, _ios_picker_last_error)
		if _transfer_status != null:
			_transfer_status.text = "无法打开系统“文件”应用进行导入（%s）" % imp_err
		return
	if not is_save and _is_android_platform():
		var android_importer := _get_android_importer()
		if android_importer != null:
			if _android_plugin_can_call(android_importer, "launch_smart_file_picker") and bool(android_importer.call("launch_smart_file_picker")):
				if _transfer_status != null:
					_transfer_status.text = "请在文件管理器中选择要导入的存档..."
				return
			if _transfer_status != null:
				_transfer_status.text = "当前设备未检测到可用的文件选择器，请使用上方「局域网扫码传档」，或在微信/QQ 中选择存档“用其他应用打开”直接导入。"
			return
	if DisplayServer.get_name() == "headless":
		return
	if DisplayServer.has_feature(DisplayServer.FEATURE_NATIVE_DIALOG_FILE):
		var native_mode := DisplayServer.FILE_DIALOG_MODE_SAVE_FILE if is_save else DisplayServer.FILE_DIALOG_MODE_OPEN_FILE
		var title := "导出存档" if is_save else "选择存档文件"
		var start_dir := OS.get_system_dir(OS.SYSTEM_DIR_DOWNLOADS) if not OS.has_feature("mobile") else ""
		var err := DisplayServer.file_dialog_show(
			title, start_dir, default_name if is_save else "", false, native_mode, filters,
			_on_native_file_dialog_result
		)
		if err == OK:
			return
	var is_android := OS.has_feature("android")
	if _file_dialog == null:
		_file_dialog = FileDialog.new()
		_file_dialog.access = FileDialog.ACCESS_USERDATA if is_android else FileDialog.ACCESS_FILESYSTEM
		_file_dialog.use_native_dialog = true
		_file_dialog.theme = theme
		if is_android:
			_file_dialog.current_dir = "user://"
		else:
			var user_dir := OS.get_user_data_dir()
			if not user_dir.is_empty() and DirAccess.dir_exists_absolute(user_dir):
				_file_dialog.current_dir = user_dir
		_file_dialog.file_selected.connect(_on_transfer_file_selected)
		add_child(_file_dialog)
	if is_android and _transfer_status != null:
		_transfer_status.text = "Android 回退目录为应用私有目录，或请优先通过「局域网扫码传档」或系统分享导入。"
	_file_dialog.filters = filters
	if is_save:
		_file_dialog.file_mode = FileDialog.FILE_MODE_SAVE_FILE
		_file_dialog.current_file = default_name
	else:
		_file_dialog.file_mode = FileDialog.FILE_MODE_OPEN_FILE
		_file_dialog.current_file = ""
	_file_dialog.popup_centered_ratio(0.75)


func _on_transfer_import_pressed() -> void:
	_open_file_dialog(
		"import_any",
		PackedStringArray(["*.sav, *.rpgsave, *.json, *.zip ; 存档文件 (*.sav, *.rpgsave, *.json, *.zip)"])
	)


func _open_export_step1() -> void:
	if _transfer_root == null:
		return
	var existing := _get_existing_slots()
	var all_files := _save_transfer_files(_transfer_save_dir)
	if _transfer_export_all_btn != null:
		_transfer_export_all_btn.disabled = all_files.is_empty() and existing.is_empty()
	if _transfer_export_slot_list != null:
		for child in _transfer_export_slot_list.get_children():
			child.queue_free()
		var boxes := _modal_button_boxes()
		if existing.is_empty():
			var empty_lbl := Label.new()
			empty_lbl.text = "当前存档目录没有可导出的单个槽位。"
			empty_lbl.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
			empty_lbl.add_theme_font_override("font", UiSkin.font())
			empty_lbl.add_theme_font_size_override("font_size", 15)
			empty_lbl.add_theme_color_override("font_color", Color(0.68, 0.72, 0.78, 1.0))
			_transfer_export_slot_list.add_child(empty_lbl)
		else:
			for entry in existing:
				var slot := int(entry.get("slot", 0))
				var summary := str(entry.get("summary", ""))
				var btn := Button.new()
				btn.alignment = HORIZONTAL_ALIGNMENT_LEFT
				btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
				btn.text = "栏位 %02d · %s" % [slot, summary] if not summary.is_empty() else ("栏位 %02d（已有存档）" % slot)
				_style_modal_button(btn, boxes, Vector2(0, 38), 15)
				btn.pressed.connect(func() -> void: _open_export_step2("single", slot))
				_transfer_export_slot_list.add_child(btn)
	_set_transfer_view("export_step1")
	if _transfer_status != null:
		_transfer_status.text = "请选择要导出全部存档，或选择一个已有栏位导出单档。"


func _open_export_step2(scope: String, slot: int = 1) -> void:
	_export_scope = "single" if scope == "single" else "all"
	_export_slot = clampi(slot, 1, MAX_VISIBLE_SAVE_SLOTS)
	if _transfer_export_fmt_col != null:
		_transfer_export_fmt_col.visible = true
	if _transfer_android_export_box != null:
		_transfer_android_export_box.visible = false
	if _transfer_export_scope_lbl != null:
		_transfer_export_scope_lbl.text = ("导出范围：单存档：栏位 %02d" % _export_slot) \
			if _export_scope == "single" \
			else "导出范围：全部存档（含缩略图与系统档，.zip）"
	_set_transfer_view("export_step2")
	if _transfer_status != null:
		_transfer_status.text = "请选择目标版本存档格式。"


func _on_export_step2_back() -> void:
	if _transfer_android_export_box != null and _transfer_android_export_box.visible:
		_transfer_android_export_box.visible = false
		if _transfer_export_fmt_col != null:
			_transfer_export_fmt_col.visible = true
		if _transfer_status != null:
			_transfer_status.text = "请选择目标版本存档格式。"
		return
	_open_export_step1()


func _has_android_export_plugin() -> bool:
	var android_importer := _get_android_importer()
	return _android_plugin_can_call(android_importer, "export_via_sharesheet") \
		and _android_plugin_can_call(android_importer, "export_to_local_storage")


func _refresh_android_export_options() -> void:
	var has_plugin := _has_android_export_plugin()
	if _transfer_android_export_label != null:
		_transfer_android_export_label.text = "已选择格式：%s\n文件：%s" % [
			_format_display_name(_export_format_id),
			_pending_android_export_name,
		]
	if _transfer_android_share_btn != null:
		_transfer_android_share_btn.visible = has_plugin
	if _transfer_android_fallback_hint != null:
		_transfer_android_fallback_hint.visible = not has_plugin
	if _transfer_status != null:
		_transfer_status.text = "请选择「系统分享」或「保存到手机目录」完成导出。" \
			if has_plugin \
			else "当前未启用完整导出插件，「系统分享」已隐藏，请点击「保存到手机目录」。"


func _cleanup_android_export_temp() -> void:
	if not _android_export_temp_dir.is_empty():
		_SaveTransferArchive.remove_dir_recursive(_android_export_temp_dir)
		_android_export_temp_dir = ""


func _cleanup_retired_android_export_dirs() -> void:
	while not _android_retired_export_dirs.is_empty():
		var dir_path: String = _android_retired_export_dirs.pop_front()
		if not dir_path.is_empty():
			_SaveTransferArchive.remove_dir_recursive(dir_path)


func _reject_if_android_export_busy() -> bool:
	if not _android_export_in_flight:
		return false
	if _transfer_status != null:
		_transfer_status.text = "正在导出存档，请等待当前导出完成..."
	return true


func _connect_android_export_signals(importer: Object) -> void:
	if importer == null or not is_instance_valid(importer):
		return
	if _android_plugin_can_connect(importer, "save_exported"):
		var cb_ok := Callable(self, "_on_android_save_exported")
		if not importer.is_connected("save_exported", cb_ok):
			importer.connect("save_exported", cb_ok)
	if _android_plugin_can_connect(importer, "save_export_failed"):
		var cb_fail := Callable(self, "_on_android_save_export_failed")
		if not importer.is_connected("save_export_failed", cb_fail):
			importer.connect("save_export_failed", cb_fail)


func _prepare_android_export_temp_file(format_id: String, default_name: String) -> String:
	_cleanup_android_export_temp()
	_android_export_seq += 1
	var temp_dir := ProjectSettings.globalize_path("user://cache/transfer/android_export_%d_%d" % [Time.get_ticks_usec(), _android_export_seq])
	DirAccess.make_dir_recursive_absolute(temp_dir)
	var temp_path := temp_dir.path_join(default_name)
	var export_ok := _execute_single_export(_export_slot, format_id, temp_path, false) \
		if _export_scope == "single" \
		else _execute_all_export(format_id, temp_path, false)
	if not export_ok or not FileAccess.file_exists(temp_path):
		_SaveTransferArchive.remove_dir_recursive(temp_dir)
		if export_ok and _transfer_status != null:
			_transfer_status.text = "导出失败：未能生成待导出文件。"
		return ""
	_android_export_temp_dir = temp_dir
	return temp_path


func _execute_android_sharesheet_export() -> void:
	if _reject_if_android_export_busy():
		return
	var android_importer := _get_android_importer()
	if not _android_plugin_can_call(android_importer, "export_via_sharesheet"):
		if _transfer_status != null:
			_transfer_status.text = "当前未启用完整导出插件，请改用「保存到手机目录」或「局域网扫码传档」。"
		return
	_connect_android_export_signals(android_importer)
	var default_name := _pending_android_export_name
	var temp_path := _prepare_android_export_temp_file(_export_format_id, default_name)
	if temp_path.is_empty():
		return
	_android_export_in_flight = true
	if bool(android_importer.call("export_via_sharesheet", temp_path, default_name, "分享存档：%s" % default_name)):
		if _transfer_status != null:
			_transfer_status.text = "正在调起系统分享面板..."
	else:
		_android_export_in_flight = false
		_cleanup_android_export_temp()
		if _transfer_status != null:
			_transfer_status.text = "无法打开系统分享面板，请尝试「保存到手机目录」或「局域网扫码传档」。"


func _has_native_file_dialog() -> bool:
	if _native_file_dialog_override >= 0:
		return _native_file_dialog_override == 1
	if _android_feature_override >= 0 and not OS.has_feature("android"):
		return false
	return DisplayServer.get_name() != "headless" and DisplayServer.has_feature(DisplayServer.FEATURE_NATIVE_DIALOG_FILE)


func _execute_android_local_export() -> void:
	if _reject_if_android_export_busy():
		return
	var default_name := _pending_android_export_name
	var android_importer := _get_android_importer()
	if _android_plugin_can_call(android_importer, "export_to_local_storage"):
		_connect_android_export_signals(android_importer)
		var temp_path := _prepare_android_export_temp_file(_export_format_id, default_name)
		if temp_path.is_empty():
			return
		_android_export_in_flight = true
		if bool(android_importer.call("export_to_local_storage", temp_path, default_name)):
			if _transfer_status != null:
				_transfer_status.text = "请在系统文件管理器中选择保存目录..."
		else:
			_android_export_in_flight = false
			_cleanup_android_export_temp()
			if _transfer_status != null:
				_transfer_status.text = "无法调起系统目录保存，请尝试「局域网扫码传档」。"
		return
	if _has_native_file_dialog():
		_file_dialog_mode = "export_wizard_single" if _export_scope == "single" else "export_wizard_all"
		var err := DisplayServer.file_dialog_show(
			"保存到手机目录", "", default_name, false, DisplayServer.FILE_DIALOG_MODE_SAVE_FILE, _pending_android_export_filters,
			_on_native_file_dialog_result
		)
		if err == OK:
			if _transfer_status != null:
				_transfer_status.text = "请在系统文件选择器中选择保存位置..."
			return
	var exports_dir := ProjectSettings.globalize_path("user://exports")
	DirAccess.make_dir_recursive_absolute(exports_dir)
	var dest := exports_dir.path_join(default_name)
	if _export_scope == "single":
		_execute_single_export(_export_slot, _export_format_id, dest)
	else:
		_execute_all_export(_export_format_id, dest)


func _on_android_save_exported(detail: String) -> void:
	if not _android_retired_export_dirs.is_empty() and _android_export_in_flight and not _android_export_temp_dir.is_empty():
		var retired_dir: String = _android_retired_export_dirs.pop_front()
		if not retired_dir.is_empty():
			_SaveTransferArchive.remove_dir_recursive(retired_dir)
		return
	_android_export_in_flight = false
	_cleanup_android_export_temp()
	_cleanup_retired_android_export_dirs()
	if not _transfer_open:
		return
	_set_transfer_view("main")
	if _transfer_status != null:
		var clean_detail := detail.strip_edges()
		_transfer_status.text = "导出成功：%s" % clean_detail if not clean_detail.is_empty() else "存档导出成功。"
	show_toast("存档导出成功")


func _on_android_save_export_failed(reason: String) -> void:
	if not _android_retired_export_dirs.is_empty() and _android_export_in_flight and not _android_export_temp_dir.is_empty():
		var retired_dir: String = _android_retired_export_dirs.pop_front()
		if not retired_dir.is_empty():
			_SaveTransferArchive.remove_dir_recursive(retired_dir)
		return
	_android_export_in_flight = false
	_cleanup_android_export_temp()
	_cleanup_retired_android_export_dirs()
	if not _transfer_open:
		return
	if _transfer_status != null:
		var clean_reason := reason.strip_edges()
		_transfer_status.text = "导出未完成：%s" % clean_reason if not clean_reason.is_empty() else "导出失败，请重试或使用「局域网扫码传档」。"


func _on_export_format_chosen(format_id: String) -> void:
	_export_format_id = format_id
	var stamp := Time.get_datetime_string_from_system().replace(":", "").replace("-", "").replace("T", "_")
	var default_name := ""
	var filters := PackedStringArray()
	var dialog_mode := "export_wizard_all"
	if _export_scope == "single":
		dialog_mode = "export_wizard_single"
		match format_id:
			"steam.wolf", "dlsite.wolf":
				default_name = "SaveData%02d.sav" % _export_slot
				filters = PackedStringArray(["*.sav ; WOLF 存档 (*.sav)"])
			"hbox.rmmv":
				default_name = "file%d.rpgsave" % _export_slot
				filters = PackedStringArray(["*.rpgsave ; RPG Maker MV 存档 (*.rpgsave)"])
			_:
				default_name = "save_%02d.json" % _export_slot
				filters = PackedStringArray(["*.json ; 重制版原生 JSON (*.json)"])
	else:
		var tag := format_id.replace(".", "_")
		default_name = "lwsmf_%s_%s.zip" % [tag, stamp]
		filters = PackedStringArray(["*.zip ; ZIP 存档包 (*.zip)"])

	if _is_ios_platform():
		if _reject_if_ios_picker_busy():
			return
		var ios_picker := _ensure_ios_picker()
		if ios_picker == null:
			_set_transfer_view("main")
			if _transfer_status != null:
				_transfer_status.text = "无法打开系统“文件”应用进行导出（%s）" % _read_ios_picker_error(null, _ios_picker_last_error)
			return
		_cleanup_ios_export_temp()
		var temp_dir := ProjectSettings.globalize_path("user://cache/transfer/ios_export_%d" % Time.get_ticks_usec())
		DirAccess.make_dir_recursive_absolute(temp_dir)
		var temp_path := temp_dir.path_join(default_name)
		var export_ok := _execute_single_export(_export_slot, format_id, temp_path, false) \
			if _export_scope == "single" \
			else _execute_all_export(format_id, temp_path, false)
		if not export_ok or not FileAccess.file_exists(temp_path):
			_SaveTransferArchive.remove_dir_recursive(temp_dir)
			if export_ok:
				_set_transfer_view("main")
				if _transfer_status != null:
					_transfer_status.text = "导出失败：未能生成待导出文件。"
			return
		if bool(ios_picker.call("ExportFile", temp_path, default_name)):
			_ios_picker_mode = "export"
			_ios_export_temp_dir = temp_dir
			if _transfer_status != null:
				_transfer_status.text = "请在“文件”应用中选择导出保存位置..."
		else:
			_SaveTransferArchive.remove_dir_recursive(temp_dir)
			_set_transfer_view("main")
			if _transfer_status != null:
				_transfer_status.text = "无法打开系统“文件”应用进行导出（%s）" % _read_ios_picker_error(ios_picker, "调用系统导出选择器失败")
		return

	if _is_android_platform():
		_pending_android_export_name = default_name
		_pending_android_export_filters = filters
		if _transfer_export_fmt_col != null:
			_transfer_export_fmt_col.visible = false
		if _transfer_android_export_box != null:
			_transfer_android_export_box.visible = true
		_refresh_android_export_options()
		return

	if OS.has_feature("mobile") and not DisplayServer.has_feature(DisplayServer.FEATURE_NATIVE_DIALOG_FILE):
		var exports_dir := ProjectSettings.globalize_path("user://exports")
		DirAccess.make_dir_recursive_absolute(exports_dir)
		var dest := exports_dir.path_join(default_name)
		if _export_scope == "single":
			_execute_single_export(_export_slot, format_id, dest)
		else:
			_execute_all_export(format_id, dest)
		return
	_open_file_dialog(dialog_mode, filters, default_name)


func _execute_single_export(slot: int, format_id: String, dest_path: String, present_success: bool = true) -> bool:
	var ok := false
	var err := ""
	var is_content_uri := dest_path.begins_with("content://")
	var write_target := dest_path
	if is_content_uri:
		var transfer_dir := ProjectSettings.globalize_path("user://cache/transfer")
		if DirAccess.make_dir_recursive_absolute(transfer_dir) != OK:
			err = "无法创建导出缓存目录"
			write_target = ""
		else:
			var ext := "sav" if (format_id == "steam.wolf" or format_id == "dlsite.wolf") else ("rpgsave" if format_id == "hbox.rmmv" else "json")
			write_target = transfer_dir.path_join("single_export_%d.%s" % [Time.get_ticks_usec(), ext])

	if not write_target.is_empty():
		if _transfer_session != null and _transfer_session.has_method("ExportSlotToFormat"):
			ok = bool(_transfer_session.call("ExportSlotToFormat", slot, format_id, write_target))
			err = str(_transfer_session.get("LastError"))
		elif format_id == "native.json":
			var src := _transfer_save_dir.path_join("save_%02d.json" % slot)
			var f_src := FileAccess.open(src, FileAccess.READ)
			var raw := f_src.get_buffer(f_src.get_length()) if f_src != null else PackedByteArray()
			if f_src != null:
				f_src.close()
			ok = not raw.is_empty() and _write_file_atomic(write_target, raw)
			if not ok:
				err = "未找到栏位 %02d 或写入失败" % slot
		elif format_id == "steam.wolf" and _transfer_session != null and _transfer_session.has_method("ExportSlotToRetailSav"):
			ok = bool(_transfer_session.call("ExportSlotToRetailSav", slot, write_target))
			err = str(_transfer_session.get("LastError"))
		else:
			err = "当前会话不支持 %s 格式导出" % _format_display_name(format_id)

	if is_content_uri and not write_target.is_empty():
		if ok:
			ok = _SaveTransferArchive.commit_staged_file_to_uri(write_target, dest_path)
			if not ok:
				err = "无法写入目标导出路径"
		if FileAccess.file_exists(write_target):
			DirAccess.remove_absolute(write_target)

	if ok and not present_success:
		return true

	_set_transfer_view("main")
	if _transfer_status != null:
		_transfer_status.text = "已导出栏位 %02d（%s）：%s" % [slot, _format_display_name(format_id), dest_path] \
			if ok else ("导出失败：" + err)
	if ok:
		show_toast("存档导出成功")
	return ok


func _execute_all_export(format_id: String, dest_path: String, present_success: bool = true) -> bool:
	var res: Dictionary
	if format_id == "native.json" and (_transfer_session == null or not _transfer_session.has_method("ExportAllToFormatDir")):
		res = export_saves_zip(_transfer_save_dir, dest_path)
	else:
		res = export_format_zip(format_id, dest_path, _transfer_session, true)
	var ok := bool(res.get("ok", false))
	if ok and not present_success:
		return true

	_set_transfer_view("main")
	if _transfer_status != null:
		_transfer_status.text = "已导出全部存档（%s，共 %d 个文件）：%s" % [
			_format_display_name(format_id),
			int(res.get("count", 0)),
			str(res.get("path", dest_path)),
		] if ok else ("导出失败：" + str(res.get("error", "未知错误")))
	if ok:
		show_toast("全部存档导出成功")
	return ok


func _open_import_batch_confirm(info: Dictionary) -> void:
	var fmt_label := str(info.get("format_label", "未知格式"))
	var src_ver := int(info.get("source_version", 0))
	var ver_str := "（版本 %d）" % src_ver if src_ver > 0 else ""
	var slots: Array = info.get("slots", [])
	var slot_strs := PackedStringArray()
	for s in slots:
		slot_strs.append("%02d" % int(s))
	var lines := PackedStringArray()
	lines.append("来源格式：%s%s" % [fmt_label, ver_str])
	if str(info.get("mode", "")) == "system_only":
		lines.append("导入类型：系统存档（全局进度 / 通关解锁）")
	else:
		var slot_list_txt := "、".join(slot_strs) if not slot_strs.is_empty() else "无"
		lines.append("包含槽位：%d 个（%s）" % [int(info.get("slot_count", slots.size())), slot_list_txt])
		lines.append("系统档：%s    缩略图：%d 张" % [
			"包含" if bool(info.get("has_system", false)) else "无",
			int(info.get("thumbnail_count", 0)),
		])
	var summary := str(info.get("summary", ""))
	if not summary.is_empty():
		lines.append("摘要：%s" % summary)
	var losses: Array = info.get("losses", [])
	if not losses.is_empty():
		var loss_strs := PackedStringArray()
		for l in losses:
			loss_strs.append(str(l))
		lines.append("跨格式无法保留项：%s" % "、".join(loss_strs))
	var issues: Array = info.get("issues", [])
	if not issues.is_empty():
		var issue_strs := PackedStringArray()
		for it in issues:
			issue_strs.append(str(it))
		lines.append("提示：%s" % "；".join(issue_strs))
	if _transfer_batch_info != null:
		_transfer_batch_info.text = "\n".join(lines)
	_set_transfer_view("import_batch_confirm")
	if _transfer_status != null:
		_transfer_status.text = "请核对以上导入详情后决定是否覆盖当前存档。"


static func _resolve_suggested_import_slot(raw_suggested: int, existing_cache: Dictionary) -> Dictionary:
	if raw_suggested >= 1 and raw_suggested <= MAX_VISIBLE_SAVE_SLOTS:
		return {"slot": raw_suggested, "remapped_from": -1}
	if raw_suggested > MAX_VISIBLE_SAVE_SLOTS:
		for candidate in range(1, MAX_VISIBLE_SAVE_SLOTS + 1):
			if not existing_cache.has(candidate):
				return {"slot": candidate, "remapped_from": raw_suggested}
		return {"slot": 1, "remapped_from": raw_suggested}
	return {"slot": 1, "remapped_from": -1}


func _open_import_slot_picker(info: Dictionary) -> void:
	_transfer_existing_slots_cache.clear()
	for item in _get_existing_slots():
		_transfer_existing_slots_cache[int(item.get("slot", 0))] = item

	var suggested := int(info.get("suggested_slot", -1))
	var resolved := _resolve_suggested_import_slot(suggested, _transfer_existing_slots_cache)
	_transfer_selected_slot = int(resolved["slot"])
	@warning_ignore("integer_division")
	_transfer_slot_page = int((_transfer_selected_slot - 1) / IMPORT_SLOT_PAGE_SIZE)

	var fmt_label := str(info.get("format_label", "未知格式"))
	var src_ver := int(info.get("source_version", 0))
	var ver_str := "（版本 %d）" % src_ver if src_ver > 0 else ""
	var parts := PackedStringArray(["来源：%s%s" % [fmt_label, ver_str]])
	var remapped_from := int(resolved["remapped_from"])
	if remapped_from > MAX_VISIBLE_SAVE_SLOTS:
		parts.append("原档栏位 %02d 超出 %d 槽上限，已自动建议栏位 %02d" % [remapped_from, MAX_VISIBLE_SAVE_SLOTS, _transfer_selected_slot])
	if int(info.get("thumbnail_count", 0)) > 0:
		parts.append("含缩略图（将自动随目标栏位重命名）")
	var summary := str(info.get("summary", ""))
	if not summary.is_empty():
		parts.append("摘要：%s" % summary)
	var losses: Array = info.get("losses", [])
	if not losses.is_empty():
		var loss_strs := PackedStringArray()
		for l in losses:
			loss_strs.append(str(l))
		parts.append("无法保留项：%s" % "、".join(loss_strs))
	if _transfer_slot_pick_info != null:
		_transfer_slot_pick_info.text = " | ".join(parts)

	_rebuild_import_slot_page()
	_set_transfer_view("import_slot_pick")
	if _transfer_status != null:
		_transfer_status.text = "请选择目标栏位（1..%d），已有存档的栏位将被覆盖。" % MAX_VISIBLE_SAVE_SLOTS


func _set_import_slot_page(page_idx: int) -> void:
	_transfer_slot_page = clampi(page_idx, 0, IMPORT_SLOT_PAGE_COUNT - 1)
	_rebuild_import_slot_page()


func _select_import_slot(slot: int) -> void:
	_transfer_selected_slot = clampi(slot, 1, MAX_VISIBLE_SAVE_SLOTS)
	@warning_ignore("integer_division")
	var target_page := int((_transfer_selected_slot - 1) / IMPORT_SLOT_PAGE_SIZE)
	if target_page != _transfer_slot_page:
		_transfer_slot_page = target_page
	_rebuild_import_slot_page()


func _rebuild_import_slot_page() -> void:
	if _transfer_slot_list_box == null:
		return
	for child in _transfer_slot_list_box.get_children():
		child.queue_free()
	var start_slot := _transfer_slot_page * IMPORT_SLOT_PAGE_SIZE + 1
	var end_slot := mini(MAX_VISIBLE_SAVE_SLOTS, start_slot + IMPORT_SLOT_PAGE_SIZE - 1)
	if _transfer_slot_page_lbl != null:
		_transfer_slot_page_lbl.text = "第 %d / %d 页（栏位 %02d - %02d）" % [_transfer_slot_page + 1, IMPORT_SLOT_PAGE_COUNT, start_slot, end_slot]
	if _transfer_slot_prev_btn != null:
		_transfer_slot_prev_btn.disabled = _transfer_slot_page <= 0
	if _transfer_slot_next_btn != null:
		_transfer_slot_next_btn.disabled = _transfer_slot_page >= IMPORT_SLOT_PAGE_COUNT - 1

	var boxes := _modal_button_boxes()
	var occupied_normal := _make_modal_style(Color(0.18, 0.16, 0.14, 0.95), Color(0.82, 0.62, 0.34, 0.85))
	var selected_style := _make_modal_style(Color(0.24, 0.34, 0.50, 1.0), Color(0.96, 0.98, 1.0, 1.0))

	for slot in range(start_slot, end_slot + 1):
		var btn := Button.new()
		btn.alignment = HORIZONTAL_ALIGNMENT_LEFT
		btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
		var occ: Variant = _transfer_existing_slots_cache.get(slot, null)
		if occ is Dictionary:
			var sum_txt := str(occ.get("summary", ""))
			btn.text = "栏位 %02d（已有存档，将被覆盖）· %s" % [slot, sum_txt] \
				if not sum_txt.is_empty() else ("栏位 %02d（已有存档，将被覆盖）" % slot)
		else:
			btn.text = "栏位 %02d（空）" % slot
		_style_modal_button(btn, boxes, Vector2(0, 34), 14)
		if slot == _transfer_selected_slot:
			btn.add_theme_stylebox_override("normal", selected_style)
			btn.add_theme_stylebox_override("hover", selected_style)
		elif occ is Dictionary:
			btn.add_theme_stylebox_override("normal", occupied_normal)
		btn.pressed.connect(func() -> void: _select_import_slot(slot))
		_transfer_slot_list_box.add_child(btn)

	if _transfer_slot_confirm_btn != null:
		_transfer_slot_confirm_btn.text = "确认导入到栏位 %02d" % _transfer_selected_slot


static func _format_batch_source_hint(source: String) -> String:
	match source:
		"ios_open_in_cold", "ios_open_in_warm":
			return "收到系统分享的存档，请核对后确认导入。"
		"lan_http_upload":
			return "已通过局域网扫码收到存档，请核对后确认导入。"
		"android_share_trampoline":
			return "收到其他应用分享的存档，请核对后确认导入。"
		"android_oem_picker":
			return "已从文件管理器选取存档，请核对后确认导入。"
		_:
			return "收到待导入存档，请核对后确认导入。"


func present_import_batch(batch: Dictionary) -> void:
	_build_save_transfer()
	_clear_pending_import()
	var batch_id := str(batch.get("batch_id", "")).strip_edges()
	var source := str(batch.get("source", ""))
	var files_var: Variant = batch.get("files", [])
	var files: Array = files_var if files_var is Array else []
	var warnings: Array[String] = _SaveTransferArchive._to_string_array(batch.get("warnings", []))

	if files.is_empty():
		_set_transfer_view("main")
		if _transfer_status != null:
			_transfer_status.text = "待导入批次中未包含有效存档文件。"
		if not batch_id.is_empty():
			import_batch_acknowledged.emit(batch_id)
		return

	if files.size() == 1:
		var entry: Dictionary = files[0] if files[0] is Dictionary else {}
		var staged_path := str(entry.get("staging_path", ""))
		var orig_leaf := str(entry.get("display_name", "")).get_file()
		var info := inspect_import_file(staged_path, _transfer_session, _transfer_save_dir, orig_leaf)
		if not bool(info.get("ok", false)):
			_set_transfer_view("main")
			if _transfer_status != null:
				_transfer_status.text = str(info.get("error", "存档校验失败"))
			if not batch_id.is_empty():
				import_batch_acknowledged.emit(batch_id)
			return
		if not warnings.is_empty():
			var merged_issues: Array[String] = _SaveTransferArchive._to_string_array(info.get("issues", []))
			_SaveTransferArchive._append_unique_strings(merged_issues, warnings)
			info["issues"] = merged_issues
		_pending_import_batch_id = batch_id
		_pending_import_source = source
		_pending_import_path = staged_path
		_pending_import_is_temp = false
		_pending_orig_leaf = orig_leaf
		_pending_import_info = info
		if str(info.get("mode", "batch")) == "single":
			_open_import_slot_picker(info)
		else:
			_open_import_batch_confirm(info)
		if _transfer_status != null and not source.is_empty():
			_transfer_status.text = _format_batch_source_hint(source)
		return

	var multi := _inspect_multi_batch_files(files, warnings)
	if not bool(multi.get("ok", false)):
		_set_transfer_view("main")
		if _transfer_status != null:
			_transfer_status.text = str(multi.get("error", "批量存档校验失败"))
		if not batch_id.is_empty():
			import_batch_acknowledged.emit(batch_id)
		return

	_pending_import_batch_id = batch_id
	_pending_import_source = source
	_pending_import_path = "__multi_batch__"
	_pending_import_is_temp = false
	_pending_orig_leaf = ""
	_pending_import_info = multi["info"]
	_pending_multi_items = multi["items"]
	_open_import_batch_confirm(_pending_import_info)
	if _transfer_status != null and not source.is_empty():
		_transfer_status.text = _format_batch_source_hint(source)


func _inspect_multi_batch_files(files: Array, batch_warnings: Array[String]) -> Dictionary:
	var items: Array[Dictionary] = []
	var slots: Array[int] = []
	var formats: Array[String] = []
	var format_label := ""
	var losses: Array[String] = []
	var issues: Array[String] = batch_warnings.duplicate()
	var summaries := PackedStringArray()
	var has_system := false
	var thumb_count := 0
	var save_item_count := 0
	var skipped_over_limit: Array[String] = []

	for raw_entry in files:
		if not (raw_entry is Dictionary):
			continue
		var entry: Dictionary = raw_entry
		var staged_path := str(entry.get("staging_path", ""))
		var orig_leaf := str(entry.get("display_name", "")).get_file()
		if staged_path.is_empty() or not FileAccess.file_exists(staged_path):
			return {"ok": false, "error": "待导入文件不存在：%s" % orig_leaf}
		var leaf_lower := orig_leaf.to_lower()
		if leaf_lower in ["global.rpgsave", "config.rpgsave"]:
			continue
		var thumb_slot := thumbnail_slot_from_name(leaf_lower)
		if thumb_slot > 0:
			if thumb_slot > MAX_VISIBLE_SAVE_SLOTS:
				_SaveTransferArchive._append_unique_strings(issues, ["已跳过超出 %d 槽显示上限的缩略图 save%d.jpg" % [MAX_VISIBLE_SAVE_SLOTS, thumb_slot]])
				continue
			var tf := FileAccess.open(staged_path, FileAccess.READ)
			var tbytes := tf.get_buffer(tf.get_length()) if tf != null else PackedByteArray()
			if tf != null:
				tf.close()
			if not is_valid_jpeg_bytes(tbytes):
				issues.append("忽略无效缩略图：%s" % orig_leaf)
				continue
			thumb_count += 1
			items.append({"kind": "thumbnail", "path": staged_path, "slot": thumb_slot, "leaf": orig_leaf})
			continue

		var info := inspect_import_file(staged_path, _transfer_session, _transfer_save_dir, orig_leaf)
		if not bool(info.get("ok", false)):
			return {"ok": false, "error": "%s：%s" % [orig_leaf, str(info.get("error", "校验失败"))]}
		var fmt_id := str(info.get("format_id", "unknown"))
		if fmt_id != "unknown" and not formats.has(fmt_id):
			formats.append(fmt_id)
		if format_label.is_empty():
			format_label = str(info.get("format_label", ""))
		_SaveTransferArchive._append_unique_strings(losses, _SaveTransferArchive._to_string_array(info.get("losses", [])))
		_SaveTransferArchive._append_unique_strings(issues, _SaveTransferArchive._to_string_array(info.get("issues", [])))
		var item_sum := str(info.get("summary", ""))
		if not item_sum.is_empty() and summaries.size() < 4:
			summaries.append(item_sum)

		var source_kind := str(info.get("source_kind", "file"))
		var item_mode := str(info.get("mode", "batch"))
		if source_kind == "zip":
			save_item_count += 1
			thumb_count += int(info.get("thumbnail_count", 0))
			if bool(info.get("has_system", false)):
				has_system = true
			for zs in _SaveTransferArchive._to_int_array(info.get("slots", [])):
				if zs <= MAX_VISIBLE_SAVE_SLOTS and not slots.has(zs):
					slots.append(zs)
			items.append({"kind": "zip", "path": staged_path, "leaf": orig_leaf, "info": info})
		elif source_kind == "hbox_bundle":
			save_item_count += 1
			if bool(info.get("has_system", false)):
				has_system = true
			for hs in _SaveTransferArchive._to_int_array(info.get("slots", [])):
				if hs <= MAX_VISIBLE_SAVE_SLOTS and not slots.has(hs):
					slots.append(hs)
			items.append({"kind": "hbox_bundle", "path": staged_path, "leaf": orig_leaf, "info": info})
		elif item_mode == "system_only":
			save_item_count += 1
			has_system = true
			items.append({"kind": "system", "path": staged_path, "leaf": orig_leaf, "info": info})
		else:
			var sug := int(info.get("suggested_slot", -1))
			if sug < 1:
				return {"ok": false, "error": "多文件导入中的「%s」无法识别目标栏位号，请单独导入后手动选择栏位。" % orig_leaf}
			if sug > MAX_VISIBLE_SAVE_SLOTS:
				var skip_label := "save_%02d" % sug
				_SaveTransferArchive._append_unique_strings(issues, ["已跳过超出 %d 槽显示上限的存档 %s" % [MAX_VISIBLE_SAVE_SLOTS, skip_label]])
				if not skipped_over_limit.has(skip_label):
					skipped_over_limit.append(skip_label)
				continue
			save_item_count += 1
			if not slots.has(sug):
				slots.append(sug)
			items.append({"kind": "slot", "path": staged_path, "leaf": orig_leaf, "slot": sug, "info": info})

	if save_item_count == 0 and thumb_count == 0:
		if not skipped_over_limit.is_empty():
			return {"ok": false, "error": "已跳过超出 %d 槽显示上限的存档 %s，未找到可导入的 1..%d 槽存档" % [
				MAX_VISIBLE_SAVE_SLOTS, "、".join(skipped_over_limit), MAX_VISIBLE_SAVE_SLOTS
			]}
		return {"ok": false, "error": "批量文件中未找到有效存档"}
	slots.sort()
	var final_fmt_label := format_label if formats.size() <= 1 and not format_label.is_empty() else "混合格式多文件批次"
	return {
		"ok": true,
		"items": items,
		"info": {
			"ok": true,
			"mode": "batch",
			"source_kind": "multi_batch",
			"format_id": formats[0] if formats.size() == 1 else "mixed",
			"format_label": final_fmt_label,
			"source_version": 0,
			"slot_count": slots.size(),
			"slots": slots,
			"has_system": has_system,
			"thumbnail_count": thumb_count,
			"summary": "；".join(summaries),
			"losses": losses,
			"issues": issues,
		},
	}


func _apply_multi_batch_items(items: Array[Dictionary], backup_dir: String) -> Dictionary:
	var backup_path := ""
	if not _save_transfer_files(_transfer_save_dir).is_empty() and not backup_dir.is_empty():
		var bak := export_saves_zip(_transfer_save_dir, backup_dir.path_join("pre_import_backup_%d.zip" % int(Time.get_unix_time_from_system())))
		if bool(bak.get("ok", false)):
			backup_path = str(bak.get("path", ""))

	var snap := _SaveTransferArchive._snapshot_save_dir(_transfer_save_dir)
	if not bool(snap.get("ok", false)):
		_SaveTransferArchive.remove_dir_recursive(str(snap.get("dir", "")))
		return {"ok": false, "count": 0, "error": "无法创建存档回滚快照", "backup_path": backup_path}

	# Apply slots, bundles, and thumbnails before system saves so authoritative system flags are preserved.
	var regular_items: Array[Dictionary] = []
	var system_items: Array[Dictionary] = []
	for item in items:
		if str(item.get("kind", "")) == "system":
			system_items.append(item)
		else:
			regular_items.append(item)

	var ordered: Array[Dictionary] = []
	ordered.append_array(regular_items)
	ordered.append_array(system_items)

	var imported := 0
	var fail_err := ""
	var matched_session: Object = _transfer_session if _SaveTransferArchive._session_matches_save_dir(_transfer_session, _transfer_save_dir) else null
	for item in ordered:
		var kind := str(item.get("kind", ""))
		var path := str(item.get("path", ""))
		var leaf := str(item.get("leaf", ""))
		match kind:
			"thumbnail":
				var tf := FileAccess.open(path, FileAccess.READ)
				var tbytes := tf.get_buffer(tf.get_length()) if tf != null else PackedByteArray()
				if tf != null:
					tf.close()
				var thumb_target := _transfer_save_dir.path_join("save%d.jpg" % int(item.get("slot", 0)))
				if not is_valid_jpeg_bytes(tbytes) or not _write_file_atomic(thumb_target, tbytes):
					fail_err = "写入缩略图失败：%s" % leaf
					break
				imported += 1
			"slot":
				var sres := apply_single_import_to_slot(item.get("info", {}), path, int(item.get("slot", 0)), _transfer_save_dir, _transfer_session)
				if not bool(sres.get("ok", false)):
					fail_err = "%s：%s" % [leaf, str(sres.get("error", "导入失败"))]
					break
				imported += int(sres.get("imported", 1))
			"zip":
				var zres := apply_save_zip(path, _transfer_save_dir, "", _transfer_session)
				if not bool(zres.get("ok", false)):
					fail_err = "%s：%s" % [leaf, str(zres.get("error", "ZIP 导入失败"))]
					break
				imported += int(zres.get("imported", 0))
			"hbox_bundle":
				if matched_session == null or not matched_session.has_method("ImportHboxBundleToSaveDir"):
					fail_err = "当前会话不支持 HBOX 存档包导入"
					break
				var h_cnt := int(matched_session.call("ImportHboxBundleToSaveDir", path))
				if h_cnt <= 0:
					var raw_herr: Variant = matched_session.get("LastError")
					fail_err = str(raw_herr) if raw_herr != null and not str(raw_herr).is_empty() else "存档包中未包含有效槽位"
					break
				imported += h_cnt
			"system":
				var sys_res := _SaveTransferArchive.apply_system_import(path, leaf, _transfer_save_dir, _transfer_session, item.get("info", {}))
				if not bool(sys_res.get("ok", false)):
					fail_err = "%s：%s" % [leaf, str(sys_res.get("error", "系统档导入失败"))]
					break
				imported += int(sys_res.get("imported", 1))

	if not fail_err.is_empty():
		_SaveTransferArchive._rollback_save_dir(_transfer_save_dir, snap)
		return {"ok": false, "count": 0, "error": fail_err, "backup_path": backup_path}

	_SaveTransferArchive.remove_dir_recursive(str(snap.get("dir", "")))
	return {"ok": true, "count": imported, "error": "", "backup_path": backup_path}


func _on_transfer_file_selected(path: String) -> void:
	if not _transfer_open or path.is_empty():
		return
	if _file_dialog_mode == "export_wizard_single":
		_execute_single_export(_export_slot, _export_format_id, path)
		return
	if _file_dialog_mode == "export_wizard_all":
		_execute_all_export(_export_format_id, path)
		return

	_clear_pending_import()
	var resolved_path := path
	var is_temp := _is_ios_import_temp_path(path)
	if path.begins_with("content://") or path.begins_with("res://") or path.begins_with("user://"):
		var cache_dir := ProjectSettings.globalize_path("user://cache/transfer")
		resolved_path = stage_uri_to_temp_file(path, cache_dir)
		if resolved_path.is_empty():
			if _transfer_status != null:
				_transfer_status.text = "读取所选文件失败或文件超过大小限制。"
			return
		is_temp = true

	var orig_leaf := path.get_file().uri_decode().get_file()
	var info := inspect_import_file(resolved_path, _transfer_session, _transfer_save_dir, orig_leaf)
	if not bool(info.get("ok", false)):
		if is_temp:
			_cleanup_temp_import_file(resolved_path)
		if _transfer_status != null:
			_transfer_status.text = str(info.get("error", "存档校验失败"))
		return

	_pending_import_path = resolved_path
	_pending_import_is_temp = is_temp
	_pending_orig_leaf = orig_leaf
	_pending_import_info = info

	var mode := str(info.get("mode", "batch"))
	if mode == "single":
		_open_import_slot_picker(info)
	else:
		_open_import_batch_confirm(info)


func _confirm_batch_import() -> void:
	if _pending_import_path.is_empty():
		_set_transfer_view("main")
		return
	var source_kind := str(_pending_import_info.get("source_kind", "zip"))
	var mode := str(_pending_import_info.get("mode", "batch"))
	var backup_dir := ProjectSettings.globalize_path("user://cache/backup")
	var ok := false
	var count := 0
	var err := ""
	var backup_path := ""
	var batch_issues: Array[String] = _SaveTransferArchive._to_string_array(_pending_import_info.get("issues", []))

	if source_kind == "zip":
		var res := apply_save_zip(_pending_import_path, _transfer_save_dir, backup_dir, _transfer_session)
		ok = bool(res.get("ok", false))
		count = int(res.get("imported", 0))
		err = str(res.get("error", "导入失败"))
		backup_path = str(res.get("backup_path", ""))
		_SaveTransferArchive._append_unique_strings(batch_issues, _SaveTransferArchive._to_string_array(res.get("issues", [])))
	elif source_kind == "hbox_bundle":
		if not _save_transfer_files(_transfer_save_dir).is_empty():
			var bak := export_saves_zip(_transfer_save_dir, backup_dir.path_join("pre_import_backup_%d.zip" % int(Time.get_unix_time_from_system())))
			if bool(bak.get("ok", false)):
				backup_path = str(bak.get("path", ""))
		var hbox_snap := _SaveTransferArchive._snapshot_save_dir(_transfer_save_dir)
		if not bool(hbox_snap.get("ok", false)):
			_SaveTransferArchive.remove_dir_recursive(str(hbox_snap.get("dir", "")))
			err = "无法创建存档回滚快照"
		else:
			var matched_session: Object = _transfer_session if _SaveTransferArchive._session_matches_save_dir(_transfer_session, _transfer_save_dir) else null
			if matched_session != null and matched_session.has_method("ImportHboxBundleToSaveDir"):
				count = int(matched_session.call("ImportHboxBundleToSaveDir", _pending_import_path))
				ok = count > 0
				if not ok:
					var raw_err: Variant = matched_session.get("LastError")
					err = str(raw_err) if raw_err != null else ""
					if err.is_empty():
						err = "存档包中未包含有效槽位"
			else:
				err = "当前会话不支持 HBOX 存档包导入"
			if ok:
				_SaveTransferArchive.remove_dir_recursive(str(hbox_snap.get("dir", "")))
			else:
				_SaveTransferArchive._rollback_save_dir(_transfer_save_dir, hbox_snap)
	elif mode == "system_only":
		var sres := _SaveTransferArchive.apply_system_import(_pending_import_path, _pending_orig_leaf, _transfer_save_dir, _transfer_session, _pending_import_info)
		ok = bool(sres.get("ok", false))
		count = int(sres.get("imported", 0))
		err = str(sres.get("error", "系统档导入失败"))
	elif source_kind == "multi_batch":
		var mres := _apply_multi_batch_items(_pending_multi_items, backup_dir)
		ok = bool(mres.get("ok", false))
		count = int(mres.get("count", 0))
		err = str(mres.get("error", "批量导入失败"))
		backup_path = str(mres.get("backup_path", ""))
	else:
		err = "不支持的批量导入来源"

	_clear_pending_import()
	_refresh_transfer_listing()
	_set_transfer_view("main")
	if ok:
		if _transfer_session != null and _transfer_session.has_method("InvalidateSaveCache"):
			_transfer_session.call("InvalidateSaveCache")
		save_transfer_imported.emit(maxi(1, count))
		var bak_note := "（已备份旧档）" if not backup_path.is_empty() else ""
		var skip_notes := PackedStringArray()
		for bi in batch_issues:
			if bi.begins_with("已跳过超出") and not skip_notes.has(bi):
				skip_notes.append(bi)
		var skip_note := ("；" + "；".join(skip_notes)) if not skip_notes.is_empty() else ""
		if _transfer_status != null:
			_transfer_status.text = "导入完成，共写入 %d 个存档项%s%s。" % [count, bak_note, skip_note]
		show_toast("存档导入成功")
	else:
		var bak_hint := "（旧档备份保留于：%s）" % backup_path if not backup_path.is_empty() else ""
		if _transfer_status != null:
			_transfer_status.text = "导入失败：%s%s" % [err, bak_hint]


func _confirm_single_slot_import() -> void:
	if _pending_import_path.is_empty():
		_set_transfer_view("main")
		return
	var target_slot := clampi(_transfer_selected_slot, 1, MAX_VISIBLE_SAVE_SLOTS)
	var res := apply_single_import_to_slot(_pending_import_info, _pending_import_path, target_slot, _transfer_save_dir, _transfer_session)
	var ok := bool(res.get("ok", false))
	var err := str(res.get("error", "导入失败"))
	var thumb_ok := bool(res.get("thumbnail_imported", false))
	var notice := str(res.get("notice", ""))
	if notice.is_empty() and _transfer_session != null:
		var sess_notice: Variant = _transfer_session.get("LastImportNotice")
		if sess_notice != null:
			notice = str(sess_notice)

	_clear_pending_import()
	_refresh_transfer_listing()
	_set_transfer_view("main")
	if ok:
		if _transfer_session != null and _transfer_session.has_method("InvalidateSaveCache"):
			_transfer_session.call("InvalidateSaveCache")
		save_transfer_imported.emit(1)
		var thumb_note := "（含缩略图 save%d.jpg）" % target_slot if thumb_ok else ""
		var notice_note := " " + notice if not notice.is_empty() else ""
		if _transfer_status != null:
			_transfer_status.text = "已导入至栏位 %02d%s。%s" % [target_slot, thumb_note, notice_note]
		show_toast("已导入至栏位 %02d" % target_slot)
	else:
		if _transfer_status != null:
			_transfer_status.text = "存档导入失败：" + err

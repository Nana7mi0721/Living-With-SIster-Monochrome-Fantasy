class_name OverlayHudAndFaultView
extends RefCounted
## Non-modal status HUDs (toast, joypad toast, resume banner, auto badge, F2/F3 overlays) and FaultModal with diagnostics export.

const _SaveTransferArchive := preload("res://presentation_gd/SaveTransferArchive.gd")
const _BaseCrashFlightRecorder := preload("res://presentation_gd/CrashFlightRecorder.gd")
const MILESTONE_VARS := [40, 42, 44, 53, 503, 531, 550]
const JOY_TOAST_DURATION_MS := 2200
const JOY_TOAST_DEBOUNCE_MS := 1500
const FAULT_MODAL_Z_INDEX := 200

var _host_ref: WeakRef
var _toast_action_cb: Callable = Callable()
var _joy_toast_root: PanelContainer
var _joy_toast_label: Label
var _joy_toast_until_ms := 0
var _bg_resume_banner: PanelContainer
var _bg_resume_continue_btn: Button
var _bg_resume_dismiss_btn: Button
var _bg_resume_banner_visible := false
var _auto_badge_label: Label
var _auto_badge_active := false
var _auto_badge_speed_label := "中"
var _fault_hint: Label
var _fault_recover_button: Button
var _diagnostics_path := ""
var _stats_label: Label
var _stats_open := false
var _debug_label: Label
var _debug_open := false
var _save_bar_in_title := false
var _save_bar_last_visible := false
var _save_bar_last_in_title := false
var _save_bar_last_can_quick := false


func _init(host: Control) -> void:
	_host_ref = weakref(host)


func _host() -> Control:
	if _host_ref == null:
		return null
	return _host_ref.get_ref() as Control


func build_toast() -> void:
	var h := _host()
	if h == null:
		return
	h._toast_label = Label.new()
	h._toast_label.name = "Toast"
	h._toast_label.position = Vector2(112, 64)
	h._toast_label.size = Vector2(800, 44)
	h._toast_label.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	h._toast_label.vertical_alignment = VERTICAL_ALIGNMENT_CENTER
	h._toast_label.add_theme_font_override("font", UiSkin.system_ui_font())
	h._toast_label.add_theme_font_size_override("font_size", 18)
	h._toast_label.add_theme_color_override("font_color", Color(1, 0.94, 0.75))
	h._toast_label.add_theme_color_override("font_outline_color", Color(0, 0, 0, 0.9))
	h._toast_label.add_theme_constant_override("outline_size", 4)
	h._toast_label.mouse_filter = Control.MOUSE_FILTER_IGNORE
	h._toast_label.focus_mode = Control.FOCUS_NONE
	h._toast_label.z_index = 95
	h._toast_label.visible = false
	h.add_child(h._toast_label)

	h._toast_action_btn = Button.new()
	h._toast_action_btn.name = "ToastActionButton"
	h._toast_action_btn.position = Vector2(432, 106)
	h._toast_action_btn.size = Vector2(160, 32)
	h._toast_action_btn.z_index = 96
	h._toast_action_btn.visible = false
	h._toast_action_btn.add_theme_font_override("font", UiSkin.system_ui_bold_font())
	h._toast_action_btn.add_theme_font_size_override("font_size", 14)
	h._toast_action_btn.pressed.connect(func() -> void:
		var host := _host()
		var cb := _toast_action_cb
		_toast_action_cb = Callable()
		if host != null and host._toast_action_btn != null:
			host._toast_action_btn.visible = false
		if cb.is_valid():
			cb.call()
	)
	h.add_child(h._toast_action_btn)


func show_toast(text: String, duration_ms: int = 1500) -> void:
	var h := _host()
	if h == null or h._toast_label == null:
		return
	h._toast_label.text = text
	h._toast_label.visible = not h._cg_ui_hidden
	_toast_action_cb = Callable()
	if h._toast_action_btn != null:
		h._toast_action_btn.visible = false
	h._toast_until = Time.get_ticks_msec() + maxi(1500, duration_ms)


func show_toast_with_action(text: String, action_label: String, callback: Callable, duration_ms: int = 5000) -> void:
	var h := _host()
	if h == null or h._toast_label == null:
		return
	h._toast_label.text = text
	h._toast_label.visible = not h._cg_ui_hidden
	h._toast_until = Time.get_ticks_msec() + maxi(1500, duration_ms)
	if h._toast_action_btn != null and not action_label.is_empty() and callback.is_valid():
		h._toast_action_btn.text = action_label
		_toast_action_cb = callback
		h._toast_action_btn.position = Vector2(432.0, h._toast_label.position.y + 42.0)
		h._toast_action_btn.visible = not h._cg_ui_hidden
	else:
		_toast_action_cb = Callable()
		if h._toast_action_btn != null:
			h._toast_action_btn.visible = false


func build_joy_toast() -> void:
	var h := _host()
	if h == null or _joy_toast_root != null:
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
	h.add_child(_joy_toast_root)

	_joy_toast_label = Label.new()
	_joy_toast_label.mouse_filter = Control.MOUSE_FILTER_IGNORE
	_joy_toast_label.focus_mode = Control.FOCUS_NONE
	_joy_toast_label.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	_joy_toast_label.vertical_alignment = VERTICAL_ALIGNMENT_CENTER
	_joy_toast_label.add_theme_font_override("font", UiSkin.system_ui_font())
	_joy_toast_label.add_theme_font_size_override("font_size", 14)
	_joy_toast_label.add_theme_color_override("font_color", Color(0.94, 0.96, 1.0, 0.98))
	_joy_toast_root.add_child(_joy_toast_label)
	layout_joy_toast()


func layout_joy_toast() -> void:
	var h := _host()
	if h == null or _joy_toast_root == null:
		return
	var left_inset := float(h._safe_insets.get("left", 0.0))
	var right_inset := float(h._safe_insets.get("right", 0.0))
	var top_inset := float(h._safe_insets.get("top", 0.0))
	var avail_w := 1024.0 - left_inset - right_inset
	var pill_w := clampf(_joy_toast_root.get_combined_minimum_size().x, 180.0, minf(480.0, avail_w - 32.0))
	var pill_h := maxf(30.0, _joy_toast_root.get_combined_minimum_size().y)
	var x := left_inset + (avail_w - pill_w) * 0.5
	_joy_toast_root.position = Vector2(x, 14.0 + top_inset)
	_joy_toast_root.size = Vector2(pill_w, pill_h)


func show_joypad_toast(connected: bool, device_name: String, now_ms: int = -1) -> void:
	var h := _host()
	if h == null:
		return
	build_joy_toast()
	var clean_name := device_name.strip_edges()
	if clean_name.is_empty():
		clean_name = "手柄"
	elif clean_name.length() > 28:
		clean_name = clean_name.left(27) + "…"
	var now := now_ms if now_ms >= 0 else Time.get_ticks_msec()
	var is_same_device_jitter: bool = clean_name == h._joy_toast_last_device \
		and h._joy_toast_last_ms >= 0 \
		and (now - h._joy_toast_last_ms) >= 0 \
		and (now - h._joy_toast_last_ms) < JOY_TOAST_DEBOUNCE_MS
	if not is_same_device_jitter:
		h._joy_toast_show_count += 1
	h._joy_toast_last_device = clean_name
	h._joy_toast_last_ms = now
	_joy_toast_until_ms = now + JOY_TOAST_DURATION_MS
	if _joy_toast_label != null:
		_joy_toast_label.text = ("手柄已连接：%s" if connected else "手柄已断开：%s") % clean_name
	if _joy_toast_root != null:
		_joy_toast_root.visible = not h._cg_ui_hidden
		_joy_toast_root.reset_size()
		layout_joy_toast()


func joypad_toast_visible() -> bool:
	return _joy_toast_root != null and _joy_toast_root.visible


func joypad_toast_text() -> String:
	return _joy_toast_label.text if _joy_toast_label != null else ""


func joypad_toast_node() -> Control:
	return _joy_toast_root


func joypad_toast_show_count() -> int:
	var h := _host()
	return int(h._joy_toast_show_count) if h != null else 0


func tick_toast(now_ms: int = -1) -> void:
	var h := _host()
	if h == null:
		return
	var now := now_ms if now_ms >= 0 else Time.get_ticks_msec()
	if h._toast_label != null and h._toast_label.visible and now >= h._toast_until:
		h._toast_label.visible = false
		_toast_action_cb = Callable()
		if h._toast_action_btn != null:
			h._toast_action_btn.visible = false
	if _joy_toast_root != null and _joy_toast_root.visible and now >= _joy_toast_until_ms:
		_joy_toast_root.visible = false


func is_toast_active() -> bool:
	var h := _host()
	return (h != null and h._toast_label != null and h._toast_label.visible) or (_joy_toast_root != null and _joy_toast_root.visible)


func toast_action_button_visible() -> bool:
	var h := _host()
	return h != null and h._toast_action_btn != null and h._toast_action_btn.visible


# Background Survival Resume Banner (Title Screen).
func build_bg_resume_banner() -> void:
	var h := _host()
	if h == null or _bg_resume_banner != null:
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

	var boxes: Dictionary = h._modal_button_boxes()
	_bg_resume_continue_btn = Button.new()
	_bg_resume_continue_btn.text = "继续游玩"
	h._style_modal_button(_bg_resume_continue_btn, boxes, Vector2(96, 28), 14)
	_bg_resume_continue_btn.pressed.connect(func() -> void:
		hide_bg_resume_banner()
		var host := _host()
		if host != null:
			host.bg_resume_continue_requested.emit()
	)
	row.add_child(_bg_resume_continue_btn)

	_bg_resume_dismiss_btn = Button.new()
	_bg_resume_dismiss_btn.text = "忽略"
	h._style_modal_button(_bg_resume_dismiss_btn, boxes, Vector2(68, 28), 14)
	_bg_resume_dismiss_btn.pressed.connect(func() -> void:
		hide_bg_resume_banner()
		var host := _host()
		if host != null:
			host.bg_resume_dismiss_requested.emit()
	)
	row.add_child(_bg_resume_dismiss_btn)

	_bg_resume_banner.visible = false
	h.add_child(_bg_resume_banner)
	layout_bg_resume_banner()


func layout_bg_resume_banner() -> void:
	var h := _host()
	if h == null or _bg_resume_banner == null:
		return
	var left_inset := float(h._safe_insets.get("left", 0.0))
	var right_inset := float(h._safe_insets.get("right", 0.0))
	var top_inset := float(h._safe_insets.get("top", 0.0))
	var avail_w := 1024.0 - left_inset - right_inset
	var banner_w := clampf(avail_w - 180.0, 380.0, 560.0)
	var banner_x := maxf(88.0 + left_inset, left_inset + (avail_w - banner_w) * 0.5)
	_bg_resume_banner.position = Vector2(banner_x, 10.0 + top_inset)
	_bg_resume_banner.size = Vector2(banner_w, 42.0)


func show_bg_resume_banner() -> void:
	var h := _host()
	if h == null:
		return
	build_bg_resume_banner()
	_bg_resume_banner_visible = true
	layout_bg_resume_banner()
	if _bg_resume_banner != null:
		_bg_resume_banner.visible = not h.is_modal_open() and not h._cg_ui_hidden


func hide_bg_resume_banner() -> void:
	_bg_resume_banner_visible = false
	if _bg_resume_banner != null:
		_bg_resume_banner.visible = false


func sync_bg_resume_banner_visibility(allow_visible: bool) -> void:
	var h := _host()
	if h == null or _bg_resume_banner == null:
		return
	_bg_resume_banner.visible = _bg_resume_banner_visible and allow_visible and not h.is_modal_open() and not h._cg_ui_hidden


func bg_resume_banner_visible() -> bool:
	return _bg_resume_banner != null and _bg_resume_banner.visible


func bg_resume_banner_rect() -> Rect2:
	if _bg_resume_banner == null or not _bg_resume_banner.visible:
		return Rect2()
	return Rect2(_bg_resume_banner.position, _bg_resume_banner.size)


func set_cg_ui_hidden(hidden: bool) -> void:
	var h := _host()
	if h == null or h._cg_ui_hidden == hidden:
		return
	h._cg_ui_hidden = hidden
	h._drawer_state_valid = false
	h._save_bar_state_valid = false
	h._layout_drawer()
	if h._save_bar_root != null and hidden:
		h._save_bar_root.visible = false
	sync_cg_ui_hidden(hidden)


func sync_cg_ui_hidden(hidden: bool) -> void:
	var h := _host()
	if h == null:
		return
	if h._stats_root != null:
		h._stats_root.visible = _stats_open and not hidden
	if h._debug_root != null:
		h._debug_root.visible = _debug_open and not hidden
	if h._auto_badge_root != null:
		h._auto_badge_root.visible = _auto_badge_active and not hidden
	if _bg_resume_banner != null and hidden:
		_bg_resume_banner.visible = false
	if hidden:
		if h._toast_label != null:
			h._toast_label.visible = false
		if h._toast_action_btn != null:
			h._toast_action_btn.visible = false
		if _joy_toast_root != null:
			_joy_toast_root.visible = false
	else:
		var now := Time.get_ticks_msec()
		if h._toast_label != null and now < h._toast_until and not h._toast_label.text.is_empty():
			h._toast_label.visible = true
			if h._toast_action_btn != null and _toast_action_cb.is_valid():
				h._toast_action_btn.visible = true
		if _joy_toast_root != null and now < _joy_toast_until_ms and _joy_toast_label != null and not _joy_toast_label.text.is_empty():
			_joy_toast_root.visible = true


# Auto-read floating pill badge.
func build_auto_badge() -> void:
	var h := _host()
	if h == null or h._auto_badge_root != null:
		return
	h._auto_badge_root = PanelContainer.new()
	h._auto_badge_root.name = "AutoReadBadge"
	h._auto_badge_root.z_index = 95
	h._auto_badge_root.mouse_filter = Control.MOUSE_FILTER_STOP
	h._auto_badge_root.mouse_default_cursor_shape = Control.CURSOR_POINTING_HAND
	h._auto_badge_root.tooltip_text = "左键/轻点切换自动速度，右键关闭自动播放"
	h._auto_badge_root.visible = false
	var pill := StyleBoxFlat.new()
	pill.bg_color = Color(0.08, 0.11, 0.16, 0.78)
	pill.border_color = Color(0.54, 0.84, 1.0, 0.85)
	pill.set_border_width_all(1)
	pill.set_corner_radius_all(11)
	pill.content_margin_left = 10.0
	pill.content_margin_right = 10.0
	pill.content_margin_top = 4.0
	pill.content_margin_bottom = 4.0
	h._auto_badge_root.add_theme_stylebox_override("panel", pill)
	h._auto_badge_root.gui_input.connect(on_auto_badge_gui_input)
	h.add_child(h._auto_badge_root)

	_auto_badge_label = Label.new()
	_auto_badge_label.mouse_filter = Control.MOUSE_FILTER_IGNORE
	_auto_badge_label.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	_auto_badge_label.vertical_alignment = VERTICAL_ALIGNMENT_CENTER
	_auto_badge_label.add_theme_font_override("font", UiSkin.system_ui_bold_font())
	_auto_badge_label.add_theme_font_size_override("font_size", 13)
	_auto_badge_label.add_theme_color_override("font_color", Color(0.84, 0.96, 1.0, 0.96))
	_auto_badge_label.text = "AUTO"
	h._auto_badge_root.add_child(_auto_badge_label)
	h._auto_badge_root.custom_minimum_size = Vector2(92.0, 28.0)
	h._auto_badge_root.size = Vector2(92.0, 28.0)
	h._layout_hud_overlays()


func on_auto_badge_gui_input(event: InputEvent) -> void:
	var h := _host()
	if h == null or not auto_read_badge_visible() or h.is_modal_open() or h._cg_ui_hidden:
		return
	if event is InputEventMouseButton:
		var mb := event as InputEventMouseButton
		if mb.device == InputEvent.DEVICE_ID_EMULATION or not mb.pressed:
			return
		if mb.button_index == MOUSE_BUTTON_LEFT:
			h.auto_badge_speed_requested.emit()
			if h.is_inside_tree() and h.get_viewport() != null:
				h.get_viewport().set_input_as_handled()
		elif mb.button_index == MOUSE_BUTTON_RIGHT:
			h.auto_badge_disable_requested.emit()
			if h.is_inside_tree() and h.get_viewport() != null:
				h.get_viewport().set_input_as_handled()


func auto_read_badge_rect() -> Rect2:
	var h := _host()
	if h == null or h._auto_badge_root == null or not h._auto_badge_root.visible or h._cg_ui_hidden:
		return Rect2()
	var sz: Vector2 = h._auto_badge_root.size
	if sz.x <= 0.0 or sz.y <= 0.0:
		sz = h._auto_badge_root.custom_minimum_size
	return Rect2(h._auto_badge_root.position, sz)


func set_auto_read_badge(active: bool, speed_label: String = "") -> void:
	var h := _host()
	if h == null:
		return
	_auto_badge_active = active
	if not speed_label.is_empty():
		_auto_badge_speed_label = speed_label
	if not active and h._auto_badge_root == null:
		return
	build_auto_badge()
	if _auto_badge_label != null:
		_auto_badge_label.text = "AUTO · %s" % _auto_badge_speed_label if not _auto_badge_speed_label.is_empty() else "AUTO"
	if h._auto_badge_root != null:
		h._auto_badge_root.visible = _auto_badge_active and not h._cg_ui_hidden
		h._auto_badge_root.reset_size()
		h._layout_hud_overlays()


func auto_read_badge_visible() -> bool:
	var h := _host()
	return h != null and h._auto_badge_root != null and h._auto_badge_root.visible


func auto_read_badge_text() -> String:
	return _auto_badge_label.text if _auto_badge_label != null else ""


# Fatal Fault Modal.
func build_fault_modal(has_save: bool) -> void:
	var h := _host()
	if h == null:
		return
	var is_ios: bool = h._is_ios_platform()
	if h._fault_root != null:
		h._fault_root.visible = true
		if _fault_recover_button != null:
			_fault_recover_button.disabled = not has_save
		if h._fault_close_button != null:
			h._fault_close_button.visible = not is_ios
			h._fault_close_button.disabled = is_ios
		return
	var shell: Dictionary = h._create_modal_shell("FaultModal", FAULT_MODAL_Z_INDEX, 0.72, Vector2(280.0, 130.0), false, [16, 16, 16, 16], 10)
	h._fault_root = shell["root"]
	h._fault_root.z_index = FAULT_MODAL_Z_INDEX
	h._fault_root.visible = true
	var column: VBoxContainer = shell["column"]

	var title := Label.new()
	title.text = "运行错误：未实现的指令（Faulted）"
	title.add_theme_font_size_override("font_size", 20)
	column.add_child(title)

	h._fault_reason = Label.new()
	h._fault_reason.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	h._fault_reason.custom_minimum_size = Vector2(0, 56)
	column.add_child(h._fault_reason)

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
	export_button.pressed.connect(func() -> void:
		var host := _host()
		if host != null:
			host.fault_export_requested.emit()
	)
	buttons.add_child(export_button)
	var recover_button := Button.new()
	recover_button.text = "回到最近存档（若存在）"
	recover_button.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	recover_button.disabled = not has_save
	recover_button.pressed.connect(func() -> void:
		var host := _host()
		if host != null:
			host.fault_recover_requested.emit()
	)
	buttons.add_child(recover_button)
	_fault_recover_button = recover_button
	var restart_button := Button.new()
	restart_button.text = "返回标题（放弃当前进度）"
	restart_button.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	restart_button.pressed.connect(func() -> void:
		var host := _host()
		if host != null:
			host.fault_restart_requested.emit()
	)
	buttons.add_child(restart_button)
	var close_button := Button.new()
	h._fault_close_button = close_button
	close_button.text = "隐藏（返回键重开）" if h._touch_ui_enabled else "隐藏（Esc/F12/返回键 重开）"
	close_button.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	close_button.visible = not is_ios
	close_button.disabled = is_ios
	close_button.pressed.connect(func() -> void:
		var host := _host()
		if host == null or host._is_ios_platform():
			return
		host._fault_root.visible = false
		host.fault_modal_closed.emit()
	)
	buttons.add_child(close_button)


func show_fault_modal(reason: String, has_save: bool) -> void:
	var h := _host()
	if h == null:
		return
	h.close_other_modals("fault")
	build_fault_modal(has_save)
	if h._fault_root != null:
		h._fault_root.z_index = FAULT_MODAL_Z_INDEX
		h._fault_root.visible = true
	if h._fault_reason != null:
		h._fault_reason.text = reason if not reason.is_empty() else "unhandled opcode"
	if not h._touch_ui_enabled and h.is_inside_tree():
		if h._fault_close_button != null and h._fault_close_button.visible and not h._fault_close_button.disabled:
			h._fault_close_button.grab_focus()
		elif _fault_recover_button != null and not _fault_recover_button.disabled:
			_fault_recover_button.grab_focus()


func hide_fault_modal() -> void:
	var h := _host()
	if h != null and h._fault_root != null:
		h._fault_root.visible = false


func fault_modal_visible() -> bool:
	var h := _host()
	return h != null and h._fault_root != null and h._fault_root.visible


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
	prune_diagnostic_logs(diag_dir_abs, maxi(1, max_keep))
	_diagnostics_path = path
	set_fault_hint("已导出诊断日志：%s；存档槽在修复前保持锁定。" % leaf)
	return path


static func prune_diagnostic_logs(diag_dir_abs: String, max_keep: int) -> void:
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
func build_stats_overlay() -> void:
	var h := _host()
	if h == null:
		return
	h._stats_root = PanelContainer.new()
	h._stats_root.name = "StatsOverlay"
	h._stats_root.z_index = 112
	h._stats_root.mouse_filter = Control.MOUSE_FILTER_IGNORE
	h._stats_root.position = Vector2(16, 16)
	h._stats_root.visible = false
	h.add_child(h._stats_root)
	h._layout_hud_overlays()

	var margin := MarginContainer.new()
	margin.mouse_filter = Control.MOUSE_FILTER_IGNORE
	for side in ["left", "top", "right", "bottom"]:
		margin.add_theme_constant_override("margin_" + side, 10)
	h._stats_root.add_child(margin)

	_stats_label = Label.new()
	_stats_label.mouse_filter = Control.MOUSE_FILTER_IGNORE
	_stats_label.add_theme_font_size_override("font_size", 14)
	margin.add_child(_stats_label)


func stats_open() -> bool:
	return _stats_open


func toggle_stats(vm: VmController) -> bool:
	var h := _host()
	if h == null:
		return false
	if _stats_open:
		close_stats()
		return false
	if h._stats_root == null:
		build_stats_overlay()
	_stats_open = true
	h._stats_root.visible = not h._cg_ui_hidden
	refresh_stats(vm)
	return true


func close_stats() -> void:
	var h := _host()
	_stats_open = false
	if h != null and h._stats_root != null:
		h._stats_root.visible = false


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
func build_debug_overlay() -> void:
	var h := _host()
	if h == null:
		return
	h._debug_root = PanelContainer.new()
	h._debug_root.name = "DebugOverlay"
	h._debug_root.z_index = 112
	h._debug_root.mouse_filter = Control.MOUSE_FILTER_IGNORE
	h._debug_root.position = Vector2(680, 16)
	h._debug_root.custom_minimum_size = Vector2(328, 0)
	h._debug_root.visible = false
	h.add_child(h._debug_root)
	h._layout_hud_overlays()

	var margin := MarginContainer.new()
	margin.mouse_filter = Control.MOUSE_FILTER_IGNORE
	for side in ["left", "top", "right", "bottom"]:
		margin.add_theme_constant_override("margin_" + side, 10)
	h._debug_root.add_child(margin)

	_debug_label = Label.new()
	_debug_label.mouse_filter = Control.MOUSE_FILTER_IGNORE
	_debug_label.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	_debug_label.add_theme_font_size_override("font_size", 13)
	margin.add_child(_debug_label)


func debug_open() -> bool:
	return _debug_open


func toggle_debug() -> bool:
	var h := _host()
	if h == null:
		return false
	if _debug_open:
		close_debug()
		return false
	if h._debug_root == null:
		build_debug_overlay()
	_debug_open = true
	h._debug_root.visible = not h._cg_ui_hidden
	return true


func close_debug() -> void:
	var h := _host()
	_debug_open = false
	if h != null and h._debug_root != null:
		h._debug_root.visible = false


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


# Save-Page Extension Bar.
func build_save_page_bar() -> void:
	var h := _host()
	if h == null or h._save_bar_root != null:
		return
	h._save_bar_root = PanelContainer.new()
	h._save_bar_root.name = "SavePageBar"
	h._save_bar_root.z_index = 96
	h._save_bar_root.visible = false
	h._save_bar_root.mouse_filter = Control.MOUSE_FILTER_STOP
	var empty_panel := StyleBoxEmpty.new()
	h._save_bar_root.add_theme_stylebox_override("panel", empty_panel)
	h.add_child(h._save_bar_root)

	var vbox := VBoxContainer.new()
	vbox.add_theme_constant_override("separation", 6)
	vbox.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	vbox.mouse_filter = Control.MOUSE_FILTER_IGNORE
	h._save_bar_root.add_child(vbox)

	var boxes: Dictionary = h._modal_button_boxes()
	h._save_bar_button = Button.new()
	h._style_modal_button(h._save_bar_button, boxes, Vector2(216, 44), 17)
	h._save_bar_button.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	h._save_bar_button.mouse_filter = Control.MOUSE_FILTER_STOP
	h._save_bar_button.focus_mode = Control.FOCUS_ALL
	h._save_bar_button.pressed.connect(func() -> void:
		var host := _host()
		if host == null:
			return
		if _save_bar_in_title:
			host.save_page_transfer_requested.emit()
		else:
			host.save_page_return_title_requested.emit()
	)
	vbox.add_child(h._save_bar_button)

	var quick_row := HBoxContainer.new()
	quick_row.add_theme_constant_override("separation", 8)
	quick_row.alignment = BoxContainer.ALIGNMENT_CENTER
	quick_row.mouse_filter = Control.MOUSE_FILTER_IGNORE
	vbox.add_child(quick_row)

	h._save_bar_quicksave_btn = Button.new()
	h._save_bar_quicksave_btn.text = "快速存档"
	h._style_modal_button(h._save_bar_quicksave_btn, boxes, Vector2(104, 36), 15)
	h._save_bar_quicksave_btn.mouse_filter = Control.MOUSE_FILTER_STOP
	h._save_bar_quicksave_btn.focus_mode = Control.FOCUS_ALL
	h._save_bar_quicksave_btn.pressed.connect(func() -> void:
		var host := _host()
		if host != null:
			host.save_page_quick_save_requested.emit()
	)
	quick_row.add_child(h._save_bar_quicksave_btn)

	h._save_bar_quickload_btn = Button.new()
	h._save_bar_quickload_btn.text = "快速读档"
	h._style_modal_button(h._save_bar_quickload_btn, boxes, Vector2(104, 36), 15)
	h._save_bar_quickload_btn.mouse_filter = Control.MOUSE_FILTER_STOP
	h._save_bar_quickload_btn.focus_mode = Control.FOCUS_ALL
	h._save_bar_quickload_btn.pressed.connect(func() -> void:
		var host := _host()
		if host != null:
			host.save_page_quick_load_requested.emit()
	)
	quick_row.add_child(h._save_bar_quickload_btn)
	layout_save_page_bar()


# Position the two-row shortcut bar between CE94's autosave notice (y=100..300)
# and the shifted hover preview card (y=402..546), keeping clear of the right page arrow (x>=976).
func layout_save_page_bar() -> void:
	var h := _host()
	if h == null or h._save_bar_root == null:
		return
	var right_inset := float(h._safe_insets.get("right", 0.0))
	var bar_w := 216.0
	var bar_h := 86.0
	var bar_x := minf(732.0, 1008.0 - right_inset - bar_w)
	h._save_bar_root.position = Vector2(bar_x, 307.0)
	h._save_bar_root.size = Vector2(bar_w, bar_h)


func update_save_page_bar(visible_flag: bool, in_title: bool, can_quick: bool = false) -> void:
	var h := _host()
	if h == null:
		return
	if not visible_flag and h._save_bar_root == null:
		return
	build_save_page_bar()
	if h._save_bar_state_valid \
			and _save_bar_last_visible == visible_flag \
			and _save_bar_last_in_title == in_title \
			and _save_bar_last_can_quick == can_quick:
		return
	h._save_bar_state_valid = true
	_save_bar_last_visible = visible_flag
	_save_bar_last_in_title = in_title
	_save_bar_last_can_quick = can_quick
	_save_bar_in_title = in_title
	if h._save_bar_button != null:
		h._save_bar_button.text = "导入 / 导出存档" if in_title else "回到标题"
	if h._save_bar_quicksave_btn != null:
		h._save_bar_quicksave_btn.disabled = in_title or not can_quick
	if h._save_bar_quickload_btn != null:
		h._save_bar_quickload_btn.disabled = not can_quick
	if h._save_bar_root != null:
		h._save_bar_root.visible = visible_flag and not h._cg_ui_hidden


func save_page_bar_rect() -> Rect2:
	var h := _host()
	if h == null or h._save_bar_root == null or not h._save_bar_root.visible:
		return Rect2()
	return Rect2(h._save_bar_root.position, h._save_bar_root.size)

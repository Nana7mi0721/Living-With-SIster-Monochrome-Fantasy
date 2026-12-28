class_name MobileQuickDrawerView
extends RefCounted
## Two-tier MobileQuickDrawer construction, safe-area layout, thumb grid, auto-play row, and gesture guide persistence.

const _SaveTransferArchive := preload("res://presentation_gd/SaveTransferArchive.gd")
const MOBILE_HINTS_PATH := "user://mobile_hints.cfg"

var _host_ref: WeakRef
var _thumb_grid: GridContainer
var _auto_row: HBoxContainer
var _backlog_btn: Button
var _auto_read_btn: Button
var _hide_ui_btn: Button
var _edge_handle: Button
var _tab_context := "hidden"
var _last_in_title := false
var _last_can_quick := false
var _last_perf_label := ""
var _last_low_power_label := ""
var _last_scale_label := ""
var _last_tab_context := ""
var _last_touch_ui_enabled := false
var _last_open := false
var _last_modal_open := false
var _last_auto_read_enabled := false
var _last_auto_speed_label := ""
var _last_gamepad_swap := false
var _last_gamepad_sens_label := ""
var _mobile_hints_loaded := false


func _init(host: Control) -> void:
	_host_ref = weakref(host)


func _host() -> Control:
	if _host_ref == null:
		return null
	return _host_ref.get_ref() as Control


# Mobile Quick Drawer (2-tier layout; DrawerTab stays fixed at 64x34 z=96).
func build() -> void:
	var h := _host()
	if h == null or h._drawer_root != null:
		return
	var boxes: Dictionary = h._modal_button_boxes()
	h._drawer_tab = Button.new()
	h._drawer_tab.name = "DrawerTab"
	h._drawer_tab.text = "菜单"
	h._drawer_tab.z_index = 96
	h._style_modal_button(h._drawer_tab, boxes, Vector2(64, 34), 16)
	h._drawer_tab.size = Vector2(64, 34)
	h._drawer_tab.visible = false
	h._drawer_tab.pressed.connect(toggle)
	h.add_child(h._drawer_tab)

	_edge_handle = Button.new()
	_edge_handle.name = "DrawerEdgeHandle"
	_edge_handle.text = ""
	_edge_handle.tooltip_text = "右滑或点击打开菜单"
	_edge_handle.z_index = 95
	_edge_handle.modulate = Color(1.0, 1.0, 1.0, 0.25)
	_edge_handle.flat = false
	_edge_handle.focus_mode = Control.FOCUS_NONE
	_edge_handle.visible = false
	_edge_handle.pressed.connect(toggle)
	h.add_child(_edge_handle)

	h._drawer_root = Control.new()
	h._drawer_root.name = "MobileQuickDrawer"
	h._drawer_root.z_index = 125
	h._drawer_root.mouse_filter = Control.MOUSE_FILTER_STOP
	h._drawer_root.set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
	h._drawer_root.visible = false
	h.add_child(h._drawer_root)

	var scrim := Button.new()
	scrim.flat = true
	scrim.text = ""
	scrim.set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
	scrim.pressed.connect(close)
	h._drawer_root.add_child(scrim)

	h._drawer_panel = PanelContainer.new()
	h._drawer_panel.add_theme_stylebox_override("panel", h._make_modal_card_style())
	h._drawer_root.add_child(h._drawer_panel)

	var margin := MarginContainer.new()
	margin.add_theme_constant_override("margin_left", 8)
	margin.add_theme_constant_override("margin_right", 8)
	margin.add_theme_constant_override("margin_top", 10)
	margin.add_theme_constant_override("margin_bottom", 10)
	h._drawer_panel.add_child(margin)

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
	h._drawer_scroll = scroll

	var col := VBoxContainer.new()
	col.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	col.add_theme_constant_override("separation", 8)
	scroll.add_child(col)

	h._drawer_gameplay_box = VBoxContainer.new()
	h._drawer_gameplay_box.name = "DrawerGameplaySection"
	h._drawer_gameplay_box.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	h._drawer_gameplay_box.add_theme_constant_override("separation", 8)
	col.add_child(h._drawer_gameplay_box)

	_thumb_grid = GridContainer.new()
	_thumb_grid.name = "DrawerThumbGrid"
	_thumb_grid.columns = 2
	_thumb_grid.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_thumb_grid.add_theme_constant_override("h_separation", 8)
	_thumb_grid.add_theme_constant_override("v_separation", 8)
	h._drawer_gameplay_box.add_child(_thumb_grid)

	h._drawer_quicksave_btn = Button.new()
	h._drawer_quicksave_btn.text = "快存"
	h._drawer_quicksave_btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	h._style_modal_button(h._drawer_quicksave_btn, boxes, Vector2(110, 44), 15)
	h._drawer_quicksave_btn.pressed.connect(func() -> void: emit_action("quick_save"))
	_thumb_grid.add_child(h._drawer_quicksave_btn)

	h._drawer_quickload_btn = Button.new()
	h._drawer_quickload_btn.text = "快读"
	h._drawer_quickload_btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	h._style_modal_button(h._drawer_quickload_btn, boxes, Vector2(110, 44), 15)
	h._drawer_quickload_btn.pressed.connect(func() -> void: emit_action("quick_load"))
	_thumb_grid.add_child(h._drawer_quickload_btn)

	_backlog_btn = Button.new()
	_backlog_btn.text = "消息回顾"
	_backlog_btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	h._style_modal_button(_backlog_btn, boxes, Vector2(110, 44), 15)
	_backlog_btn.pressed.connect(func() -> void: emit_action("backlog"))
	_thumb_grid.add_child(_backlog_btn)

	_hide_ui_btn = Button.new()
	_hide_ui_btn.text = "隐藏UI赏CG"
	_hide_ui_btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	h._style_modal_button(_hide_ui_btn, boxes, Vector2(110, 44), 14)
	_hide_ui_btn.pressed.connect(func() -> void: emit_action("hide_ui_cg"))
	_thumb_grid.add_child(_hide_ui_btn)

	_auto_row = HBoxContainer.new()
	_auto_row.name = "DrawerAutoReadRow"
	_auto_row.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_auto_row.add_theme_constant_override("separation", 6)
	h._drawer_gameplay_box.add_child(_auto_row)

	_auto_read_btn = Button.new()
	_auto_read_btn.text = "自动播放: 关"
	_auto_read_btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	h._style_modal_button(_auto_read_btn, boxes, Vector2(140, 44), 14)
	_auto_read_btn.pressed.connect(func() -> void: emit_action("toggle_auto_read"))
	_auto_row.add_child(_auto_read_btn)

	h._drawer_auto_speed_btn = Button.new()
	h._drawer_auto_speed_btn.text = "速度: 中"
	h._style_modal_button(h._drawer_auto_speed_btn, boxes, Vector2(82, 44), 14)
	h._drawer_auto_speed_btn.pressed.connect(func() -> void: emit_action("auto_read_speed"))
	_auto_row.add_child(h._drawer_auto_speed_btn)

	var mid_col := VBoxContainer.new()
	mid_col.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	mid_col.add_theme_constant_override("separation", 6)
	col.add_child(mid_col)

	h._drawer_transfer_btn = Button.new()
	h._drawer_transfer_btn.text = "存档导入/导出"
	h._drawer_transfer_btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	h._style_modal_button(h._drawer_transfer_btn, boxes, Vector2(0, 40), 15)
	h._drawer_transfer_btn.pressed.connect(func() -> void: emit_action("save_transfer"))
	mid_col.add_child(h._drawer_transfer_btn)

	h._drawer_mods_btn = Button.new()
	h._drawer_mods_btn.text = "Mod 管理"
	h._drawer_mods_btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	h._style_modal_button(h._drawer_mods_btn, boxes, Vector2(0, 40), 15)
	h._drawer_mods_btn.pressed.connect(func() -> void: emit_action("mod_manager"))
	mid_col.add_child(h._drawer_mods_btn)

	h._drawer_settings_btn = Button.new()
	h._drawer_settings_btn.text = "系统设置"
	h._drawer_settings_btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	h._style_modal_button(h._drawer_settings_btn, boxes, Vector2(0, 40), 15)
	h._drawer_settings_btn.pressed.connect(func() -> void: emit_action("system_settings"))
	mid_col.add_child(h._drawer_settings_btn)

	h._drawer_title_btn = Button.new()
	h._drawer_title_btn.text = "返回标题"
	h._drawer_title_btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	h._style_modal_button(h._drawer_title_btn, boxes, Vector2(0, 40), 15)
	h._drawer_title_btn.pressed.connect(func() -> void: emit_action("return_title"))
	mid_col.add_child(h._drawer_title_btn)

	h._drawer_close_btn = Button.new()
	h._drawer_close_btn.name = "DrawerCloseButton"
	h._drawer_close_btn.text = "收起菜单"
	h._drawer_close_btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	h._style_modal_button(h._drawer_close_btn, boxes, Vector2(0, 40), 15)
	h._drawer_close_btn.pressed.connect(close)
	outer_col.add_child(h._drawer_close_btn)

	apply_mode_visibility(_last_in_title)
	layout()


func apply_mode_visibility(in_title: bool) -> void:
	var h := _host()
	if h == null:
		return
	if h._drawer_gameplay_box != null:
		h._drawer_gameplay_box.visible = not in_title
	if h._drawer_mods_btn != null:
		h._drawer_mods_btn.visible = in_title
	if h._drawer_title_btn != null:
		h._drawer_title_btn.visible = not in_title


func layout() -> void:
	var h := _host()
	if h == null:
		return
	var left_inset := float(h._safe_insets.get("left", 0.0))
	var top_inset := float(h._safe_insets.get("top", 0.0))
	var bottom_inset := float(h._safe_insets.get("bottom", 0.0))
	if h._drawer_tab != null:
		# Title header bar occupies y=0..28 -> place below at y=36..70; save header occupies y=0..68 -> center at y=17..51.
		var base_y := 36.0 if _tab_context == "title" else 17.0
		h._drawer_tab.position = Vector2(12.0 + left_inset, maxf(base_y, 8.0 + top_inset))
		h._drawer_tab.size = Vector2(64.0, 34.0)
		h._drawer_tab.visible = h._touch_ui_enabled and _tab_context != "hidden" and not h._drawer_open and not h.is_modal_open() and not h._cg_ui_hidden
	if _edge_handle != null:
		var vp_h := 576.0
		if h.get_viewport() != null:
			vp_h = maxf(240.0, h.get_viewport().get_visible_rect().size.y)
		_edge_handle.position = Vector2(left_inset, clampf((vp_h - 64.0) * 0.5, top_inset + 48.0, vp_h - bottom_inset - 80.0))
		_edge_handle.size = Vector2(8.0, 64.0)
		_edge_handle.visible = h._touch_ui_enabled and _tab_context == "hidden" and not h._drawer_open and not h.is_modal_open() and not h._cg_ui_hidden
	if h._drawer_panel != null:
		h._drawer_panel.position = Vector2(12.0 + left_inset, 12.0 + top_inset)
		h._drawer_panel.size = Vector2(252.0, maxf(180.0, 552.0 - top_inset - bottom_inset))


func emit_action(action: String) -> void:
	var h := _host()
	if h == null:
		return
	if action != "perf_tier" and action != "low_power_idle" and action != "scale_mode" and action != "auto_read_speed" \
			and action != "gamepad_swap" and action != "gamepad_cursor_sens":
		close()
	h.drawer_action_requested.emit(action)


func set_touch_ui_enabled(enabled: bool) -> void:
	var h := _host()
	if h == null:
		return
	h._touch_ui_enabled = enabled
	h._drawer_state_valid = false
	if enabled and h._drawer_root == null:
		build()
	sync_gesture_guide_visibility()
	h._sync_touch_hint_labels()
	layout()


func build_gesture_card(parent_col: VBoxContainer) -> void:
	var h := _host()
	if h == null:
		return
	load_mobile_hints()
	h._drawer_gesture_card = PanelContainer.new()
	h._drawer_gesture_card.name = "DrawerGestureGuideCard"
	var card_style := StyleBoxFlat.new()
	card_style.bg_color = Color(0.10, 0.12, 0.16, 0.94)
	card_style.border_color = Color(0.36, 0.42, 0.52, 0.85)
	card_style.set_border_width_all(1)
	card_style.set_corner_radius_all(4)
	h._drawer_gesture_card.add_theme_stylebox_override("panel", card_style)
	parent_col.add_child(h._drawer_gesture_card)

	var card_margin := MarginContainer.new()
	for side in ["left", "right"]:
		card_margin.add_theme_constant_override("margin_" + side, 10)
	for side in ["top", "bottom"]:
		card_margin.add_theme_constant_override("margin_" + side, 8)
	h._drawer_gesture_card.add_child(card_margin)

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
	sync_gesture_guide_visibility()


func load_mobile_hints() -> void:
	var h := _host()
	if h == null or _mobile_hints_loaded:
		return
	_mobile_hints_loaded = true
	var cfg := ConfigFile.new()
	if cfg.load(h._mobile_hints_path) == OK:
		h._drawer_gesture_dismissed = bool(cfg.get_value("hints", "drawer_gesture_dismissed", false))
	else:
		h._drawer_gesture_dismissed = false


func save_mobile_hints() -> void:
	var h := _host()
	if h == null:
		return
	var cfg := ConfigFile.new()
	cfg.load(h._mobile_hints_path)
	cfg.set_value("hints", "drawer_gesture_dismissed", h._drawer_gesture_dismissed)
	_SaveTransferArchive.write_text_atomic(h._mobile_hints_path, cfg.encode_to_text())


func sync_gesture_guide_visibility() -> void:
	var h := _host()
	if h == null:
		return
	var expanded := not bool(h._drawer_gesture_dismissed)
	if h._drawer_gesture_card != null:
		h._drawer_gesture_card.visible = expanded
	if h._settings_gesture_toggle_btn != null:
		h._settings_gesture_toggle_btn.text = ("▼ 触控手势指南" if expanded else "▶ 触控手势指南")


func set_mobile_hints_path(path: String) -> void:
	var h := _host()
	if h == null:
		return
	h._mobile_hints_path = path if not path.is_empty() else MOBILE_HINTS_PATH
	_mobile_hints_loaded = false
	load_mobile_hints()
	sync_gesture_guide_visibility()


func gesture_guide_visible() -> bool:
	var h := _host()
	return h != null and h._drawer_gesture_card != null and h._drawer_gesture_card.visible


func set_gesture_guide_dismissed(dismissed: bool, persist: bool = true) -> void:
	var h := _host()
	if h == null:
		return
	_mobile_hints_loaded = true
	h._drawer_gesture_dismissed = dismissed
	sync_gesture_guide_visibility()
	if persist:
		save_mobile_hints()


func hide_gesture_guide_card() -> void:
	set_gesture_guide_dismissed(true, true)


func update_state(in_title: bool, can_quick: bool, perf_label: String, scale_label: String, tab_context: Variant = "hidden", auto_read_enabled: bool = false, auto_speed_label: String = "中", gamepad_swap: bool = false, gamepad_sens_label: String = "1.0x", low_power_label: String = "关") -> void:
	var h := _host()
	if h == null:
		return
	if typeof(tab_context) == TYPE_BOOL:
		_tab_context = ("title" if in_title else "save") if bool(tab_context) else "hidden"
	else:
		var ctx: String = tab_context if tab_context is String else str(tab_context)
		_tab_context = ctx if (ctx == "title" or ctx == "save") else "hidden"
	if h._drawer_root == null:
		_last_in_title = in_title
		_last_can_quick = can_quick
		_last_auto_read_enabled = auto_read_enabled
		_last_auto_speed_label = auto_speed_label
		return
	var modal_open: bool = h.is_modal_open()
	if h._drawer_state_valid \
			and _last_in_title == in_title \
			and _last_can_quick == can_quick \
			and _last_perf_label == perf_label \
			and _last_low_power_label == low_power_label \
			and _last_scale_label == scale_label \
			and _last_tab_context == _tab_context \
			and _last_touch_ui_enabled == h._touch_ui_enabled \
			and _last_open == h._drawer_open \
			and _last_modal_open == modal_open \
			and _last_auto_read_enabled == auto_read_enabled \
			and _last_auto_speed_label == auto_speed_label \
			and _last_gamepad_swap == gamepad_swap \
			and _last_gamepad_sens_label == gamepad_sens_label:
		return
	h._drawer_state_valid = true
	_last_in_title = in_title
	_last_can_quick = can_quick
	_last_perf_label = perf_label
	_last_low_power_label = low_power_label
	_last_scale_label = scale_label
	_last_tab_context = _tab_context
	_last_touch_ui_enabled = h._touch_ui_enabled
	_last_open = h._drawer_open
	_last_modal_open = modal_open
	_last_auto_read_enabled = auto_read_enabled
	_last_auto_speed_label = auto_speed_label
	_last_gamepad_swap = gamepad_swap
	_last_gamepad_sens_label = gamepad_sens_label
	apply_mode_visibility(in_title)
	if _auto_read_btn != null:
		_auto_read_btn.disabled = in_title
		_auto_read_btn.text = "自动播放: %s" % ("开" if auto_read_enabled else "关")
	if h._drawer_auto_speed_btn != null:
		h._drawer_auto_speed_btn.text = "速度: %s" % auto_speed_label
	if _hide_ui_btn != null:
		_hide_ui_btn.disabled = in_title
	if h._drawer_quicksave_btn != null:
		h._drawer_quicksave_btn.disabled = in_title or not can_quick
	if h._drawer_quickload_btn != null:
		h._drawer_quickload_btn.disabled = not can_quick
	if h._drawer_title_btn != null:
		h._drawer_title_btn.disabled = in_title
	layout()


func set_auto_speed_label(label: String) -> void:
	var h := _host()
	_last_auto_speed_label = label
	if h != null and h._drawer_auto_speed_btn != null:
		h._drawer_auto_speed_btn.text = "速度: %s" % label


func is_open() -> bool:
	var h := _host()
	return h != null and bool(h._drawer_open)


func open() -> void:
	var h := _host()
	if h == null:
		return
	h.close_other_modals("drawer")
	build()
	apply_mode_visibility(_last_in_title)
	if h._drawer_root != null:
		h._drawer_root.visible = true
	h._drawer_open = true
	layout()
	if not h._touch_ui_enabled and h.is_inside_tree():
		if _last_in_title and h._drawer_transfer_btn != null and h._drawer_transfer_btn.visible:
			h._drawer_transfer_btn.grab_focus()
		elif _backlog_btn != null and _backlog_btn.visible:
			_backlog_btn.grab_focus()


func close() -> void:
	var h := _host()
	if h == null or not h._drawer_open:
		return
	h._drawer_open = false
	h._reset_touch_scroll()
	if h._drawer_root != null:
		h._drawer_root.visible = false
	layout()
	h.drawer_closed.emit()


func toggle() -> void:
	var h := _host()
	if h == null:
		return
	if h._drawer_open:
		close()
	else:
		open()

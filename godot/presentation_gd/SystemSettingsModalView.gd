class_name SystemSettingsModalView
extends RefCounted
## Four-tab SystemSettingsModal (display/audio/controls/tools, z_index=132), 3-track mixer binding, and tab defaults reset.

var _host_ref: WeakRef

var _audio_syncing := false
var _audio_master_label: Label
var _audio_master_value_label: Label
var _audio_master_step := 5
var _audio_sliders: Array[HSlider] = []
var _audio_level_labels: Array[Label] = []
var _audio_mute_btn: Button
var _audio_levels: Array[int] = [10, 10, 10]
var _audio_muted := false

var _active_tab := "display"
var _tab_buttons: Dictionary = {}
var _tab_containers: Dictionary = {}
var _refresh_subtitle: Label
var _fps_row: HBoxContainer
var _fps_buttons: Dictionary = {}
var _fps_tiers_cache: Array[int] = []
var _scale_buttons: Array[Button] = []
var _touch_double_tap_btn: Button
var _auto_speed_buttons: Array[Button] = []
var _gamepad_body: VBoxContainer
var _gamepad_user_toggled := false
var _gamepad_swap_buttons: Array[Button] = []
var _gamepad_sens_buttons: Array[Button] = []
var _snapshot: Dictionary = {}


func _init(host: Control) -> void:
	_host_ref = weakref(host)


func _host() -> Control:
	if _host_ref == null:
		return null
	return _host_ref.get_ref() as Control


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
	var h := _host()
	if h == null:
		return
	var boxes: Dictionary = h._modal_active_segment_boxes() if selected else h._modal_button_boxes()
	h._style_modal_button(btn, boxes, min_size, font_size)
	btn.add_theme_font_override("font", UiSkin.system_ui_bold_font() if selected else UiSkin.system_ui_font())
	btn.add_theme_color_override("font_color", Color(1.0, 1.0, 1.0, 1.0) if selected else Color(0.86, 0.89, 0.94, 1.0))


func _make_section_title(text: String) -> Label:
	var lbl := Label.new()
	lbl.text = text
	lbl.add_theme_font_override("font", UiSkin.system_ui_bold_font())
	lbl.add_theme_font_size_override("font_size", 15)
	lbl.add_theme_color_override("font_color", Color(0.95, 0.96, 0.99, 1.0))
	return lbl


func _make_hint_label(text: String) -> Label:
	var lbl := Label.new()
	lbl.text = text
	lbl.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	lbl.add_theme_font_override("font", UiSkin.system_ui_font())
	lbl.add_theme_font_size_override("font_size", 12)
	lbl.add_theme_color_override("font_color", Color(0.74, 0.78, 0.86, 1.0))
	return lbl


func _build_audio_tab_content(col: VBoxContainer, boxes: Dictionary) -> void:
	var h := _host()
	if h == null:
		return
	var slider_bg: StyleBoxFlat = h._make_modal_style(Color(0.18, 0.20, 0.26, 1.0), Color(0.38, 0.42, 0.50, 0.9))
	slider_bg.content_margin_top = 4
	slider_bg.content_margin_bottom = 4
	var slider_fill: StyleBoxFlat = h._make_modal_style(Color(0.42, 0.68, 0.95, 1.0), Color(0.62, 0.82, 1.0, 1.0))
	slider_fill.content_margin_top = 4
	slider_fill.content_margin_bottom = 4
	var master_fill: StyleBoxFlat = h._make_modal_style(Color(0.86, 0.74, 0.42, 1.0), Color(0.98, 0.88, 0.60, 1.0))
	master_fill.content_margin_top = 4
	master_fill.content_margin_bottom = 4

	var master_card := PanelContainer.new()
	var card_style: StyleBoxFlat = h._make_modal_style(Color(0.075, 0.082, 0.106, 0.92), Color(0.32, 0.35, 0.42, 0.75))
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
	h._style_modal_button(master_minus_btn, boxes, Vector2(38, 36), 18)
	master_minus_btn.pressed.connect(func() -> void: adjust_audio_master_step(-1))
	master_row.add_child(master_minus_btn)

	h._audio_master_slider = HSlider.new()
	h._audio_master_slider.min_value = 0.0
	h._audio_master_slider.max_value = 6.0
	h._audio_master_slider.step = 1.0
	h._audio_master_slider.value = float(_audio_master_step)
	h._audio_master_slider.scrollable = true
	h._audio_master_slider.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	h._audio_master_slider.size_flags_vertical = Control.SIZE_SHRINK_CENTER
	h._audio_master_slider.custom_minimum_size = Vector2(200, 32)
	h._audio_master_slider.add_theme_stylebox_override("slider", slider_bg)
	h._audio_master_slider.add_theme_stylebox_override("grabber_area", master_fill)
	h._audio_master_slider.add_theme_stylebox_override("grabber_area_highlight", master_fill)
	h._audio_master_slider.value_changed.connect(func(v: float) -> void:
		if _audio_syncing:
			return
		set_audio_master_step(int(round(v)))
	)
	master_row.add_child(h._audio_master_slider)

	var master_plus_btn := Button.new()
	master_plus_btn.text = "+"
	h._style_modal_button(master_plus_btn, boxes, Vector2(38, 36), 18)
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

	var master_hint := _make_hint_label("总音量同步游戏内 7 级主音量与左上角喇叭方块；下方三轨 0–10 独立混音叠加生效，重启后保持。")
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
		h._style_modal_button(minus_btn, boxes, Vector2(38, 36), 18)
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
		h._style_modal_button(plus_btn, boxes, Vector2(38, 36), 18)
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
	h._style_modal_button(_audio_mute_btn, boxes, Vector2(144, 38), 15)
	_audio_mute_btn.pressed.connect(toggle_audio_mute)
	mute_row.add_child(_audio_mute_btn)


func build_settings_modal() -> void:
	var h := _host()
	if h == null or h._settings_root != null:
		return
	var shell: Dictionary = h._create_modal_shell("SystemSettingsModal", 132, 0.72, Vector2(360.0, 238.0), true, [18, 14, 18, 14], 10)
	h._settings_root = shell["root"]
	h._audio_root = h._settings_root
	h._settings_panel = shell["panel"]
	h._settings_panel.set_anchors_preset(Control.PRESET_TOP_LEFT)
	var col: VBoxContainer = shell["column"]
	var boxes: Dictionary = h._modal_button_boxes()

	# Top 4 equal-width tabs (44px high).
	var tab_bar := HBoxContainer.new()
	tab_bar.name = "SettingsTabBar"
	tab_bar.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	tab_bar.add_theme_constant_override("separation", 6)
	col.add_child(tab_bar)

	_tab_buttons.clear()
	_tab_containers.clear()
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
		_style_segment_button(btn, tab_id == _active_tab, Vector2(0, 44), 16)
		btn.pressed.connect(func() -> void: select_settings_tab(tab_id))
		tab_bar.add_child(btn)
		_tab_buttons[tab_id] = btn

	h._settings_scroll = ScrollContainer.new()
	h._settings_scroll.name = "SettingsContentScroll"
	h._settings_scroll.horizontal_scroll_mode = ScrollContainer.SCROLL_MODE_DISABLED
	h._settings_scroll.vertical_scroll_mode = ScrollContainer.SCROLL_MODE_AUTO
	h._settings_scroll.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	h._settings_scroll.size_flags_vertical = Control.SIZE_EXPAND_FILL
	col.add_child(h._settings_scroll)

	var content_root := VBoxContainer.new()
	content_root.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	content_root.add_theme_constant_override("separation", 10)
	h._settings_scroll.add_child(content_root)

	# Tab 1: Display.
	var display_tab := VBoxContainer.new()
	display_tab.name = "SettingsTabContent_display"
	display_tab.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	display_tab.add_theme_constant_override("separation", 10)
	content_root.add_child(display_tab)
	_tab_containers["display"] = display_tab

	display_tab.add_child(_make_section_title("帧率档位"))
	_refresh_subtitle = _make_hint_label("当前设备最大刷新率：60 Hz")
	display_tab.add_child(_refresh_subtitle)
	_fps_row = HBoxContainer.new()
	_fps_row.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_fps_row.add_theme_constant_override("separation", 6)
	display_tab.add_child(_fps_row)

	display_tab.add_child(_make_section_title("画面缩放"))
	var scale_row := HBoxContainer.new()
	scale_row.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	scale_row.add_theme_constant_override("separation", 8)
	display_tab.add_child(scale_row)
	_scale_buttons.clear()
	var scale_labels := ["整数倍", "邻近", "平滑"]
	for idx in range(scale_labels.size()):
		var captured_idx := idx
		var sbtn := Button.new()
		sbtn.text = scale_labels[idx]
		sbtn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
		_style_segment_button(sbtn, idx == 2, Vector2(0, 40), 15)
		sbtn.pressed.connect(func() -> void:
			var host := _host()
			if host != null:
				host.settings_scale_mode_selected.emit(captured_idx)
		)
		scale_row.add_child(sbtn)
		_scale_buttons.append(sbtn)

	var lp_row := HBoxContainer.new()
	lp_row.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	lp_row.add_theme_constant_override("separation", 12)
	display_tab.add_child(lp_row)
	var lp_text_col := VBoxContainer.new()
	lp_text_col.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	lp_text_col.add_theme_constant_override("separation", 2)
	lp_text_col.add_child(_make_section_title("低功耗停帧"))
	lp_text_col.add_child(_make_hint_label("静止画面时自动降低刷新率以省电降热"))
	lp_row.add_child(lp_text_col)
	h._settings_low_power_btn = Button.new()
	h._settings_low_power_btn.name = "SettingsLowPowerToggle"
	h._settings_low_power_btn.text = "关"
	_style_segment_button(h._settings_low_power_btn, false, Vector2(116, 40), 15)
	h._settings_low_power_btn.pressed.connect(func() -> void:
		var host := _host()
		if host != null:
			host.settings_low_power_toggled.emit(not bool(_snapshot.get("low_power_idle", false)))
	)
	lp_row.add_child(h._settings_low_power_btn)

	# Tab 2: Audio (reuses existing master + 3-track mixer).
	var audio_tab := VBoxContainer.new()
	audio_tab.name = "SettingsTabContent_audio"
	audio_tab.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	audio_tab.add_theme_constant_override("separation", 10)
	content_root.add_child(audio_tab)
	_tab_containers["audio"] = audio_tab
	_build_audio_tab_content(audio_tab, boxes)

	# Tab 3: Controls.
	var controls_tab := VBoxContainer.new()
	controls_tab.name = "SettingsTabContent_controls"
	controls_tab.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	controls_tab.add_theme_constant_override("separation", 10)
	content_root.add_child(controls_tab)
	_tab_containers["controls"] = controls_tab

	var dt_row := HBoxContainer.new()
	dt_row.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	dt_row.add_theme_constant_override("separation", 12)
	controls_tab.add_child(dt_row)
	var dt_text_col := VBoxContainer.new()
	dt_text_col.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	dt_text_col.add_theme_constant_override("separation", 2)
	dt_text_col.add_child(_make_section_title("触控选项二次确认（防误触）"))
	dt_text_col.add_child(_make_hint_label("仅触控点击选项窗口生效：首次轻点高亮，2 秒内再点确认（默认关闭）"))
	dt_row.add_child(dt_text_col)
	_touch_double_tap_btn = Button.new()
	_touch_double_tap_btn.name = "SettingsTouchDoubleTapToggle"
	_touch_double_tap_btn.text = "关"
	_style_segment_button(_touch_double_tap_btn, false, Vector2(116, 40), 15)
	_touch_double_tap_btn.pressed.connect(func() -> void:
		var host := _host()
		if host != null:
			host.settings_touch_double_tap_toggled.emit(not bool(_snapshot.get("touch_choice_double_tap", false)))
	)
	dt_row.add_child(_touch_double_tap_btn)

	controls_tab.add_child(_make_section_title("自动播放速度"))
	var auto_speed_row := HBoxContainer.new()
	auto_speed_row.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	auto_speed_row.add_theme_constant_override("separation", 8)
	controls_tab.add_child(auto_speed_row)
	_auto_speed_buttons.clear()
	var speed_labels := ["慢", "中", "快"]
	for sp_idx in range(speed_labels.size()):
		var captured_sp := sp_idx
		var sp_btn := Button.new()
		sp_btn.text = speed_labels[sp_idx]
		sp_btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
		_style_segment_button(sp_btn, sp_idx == 1, Vector2(0, 38), 15)
		sp_btn.pressed.connect(func() -> void:
			var host := _host()
			if host != null:
				host.settings_auto_read_speed_selected.emit(captured_sp)
		)
		auto_speed_row.add_child(sp_btn)
		_auto_speed_buttons.append(sp_btn)

	h._settings_gesture_toggle_btn = Button.new()
	h._settings_gesture_toggle_btn.name = "SettingsGestureGuideToggle"
	h._settings_gesture_toggle_btn.alignment = HORIZONTAL_ALIGNMENT_LEFT
	h._settings_gesture_toggle_btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	h._style_modal_button(h._settings_gesture_toggle_btn, boxes, Vector2(0, 36), 14)
	h._settings_gesture_toggle_btn.pressed.connect(func() -> void:
		var host := _host()
		if host != null:
			host.set_gesture_guide_dismissed(not host._drawer_gesture_dismissed, true)
	)
	controls_tab.add_child(h._settings_gesture_toggle_btn)
	h._build_drawer_gesture_card(controls_tab)

	h._settings_gamepad_toggle_btn = Button.new()
	h._settings_gamepad_toggle_btn.name = "SettingsGamepadToggle"
	h._settings_gamepad_toggle_btn.text = "▶ 手柄设置（试验性）"
	h._settings_gamepad_toggle_btn.alignment = HORIZONTAL_ALIGNMENT_LEFT
	h._settings_gamepad_toggle_btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	h._style_modal_button(h._settings_gamepad_toggle_btn, boxes, Vector2(0, 36), 14)
	h._settings_gamepad_toggle_btn.pressed.connect(func() -> void:
		var host := _host()
		if host == null:
			return
		_gamepad_user_toggled = true
		host._settings_gamepad_expanded = not host._settings_gamepad_expanded
		sync_settings_gamepad_fold()
	)
	controls_tab.add_child(h._settings_gamepad_toggle_btn)

	_gamepad_body = VBoxContainer.new()
	_gamepad_body.name = "SettingsGamepadBody"
	_gamepad_body.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_gamepad_body.add_theme_constant_override("separation", 8)
	_gamepad_body.visible = false
	controls_tab.add_child(_gamepad_body)

	var gp_swap_row := HBoxContainer.new()
	gp_swap_row.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	gp_swap_row.add_theme_constant_override("separation", 8)
	_gamepad_body.add_child(gp_swap_row)
	_gamepad_swap_buttons.clear()
	for pair in [["A 确认 (美式)", false], ["B 确认 (日系)", true]]:
		var swap_val: bool = pair[1]
		var gbtn := Button.new()
		gbtn.text = pair[0]
		gbtn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
		_style_segment_button(gbtn, not swap_val, Vector2(0, 36), 14)
		gbtn.pressed.connect(func() -> void:
			var host := _host()
			if host != null:
				host.settings_gamepad_swap_selected.emit(swap_val)
		)
		gp_swap_row.add_child(gbtn)
		_gamepad_swap_buttons.append(gbtn)

	_gamepad_body.add_child(_make_hint_label("手柄虚拟光标速度（试验性）"))
	var gp_sens_row := HBoxContainer.new()
	gp_sens_row.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	gp_sens_row.add_theme_constant_override("separation", 6)
	_gamepad_body.add_child(gp_sens_row)
	_gamepad_sens_buttons.clear()
	for sens in [0.5, 0.75, 1.0, 1.25, 1.5, 2.0]:
		var captured_sens: float = float(sens)
		var sens_btn := Button.new()
		sens_btn.text = ("%.1fx" if is_equal_approx(captured_sens * 10.0, roundf(captured_sens * 10.0)) else "%.2fx") % captured_sens
		sens_btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
		_style_segment_button(sens_btn, is_equal_approx(captured_sens, 1.0), Vector2(0, 34), 13)
		sens_btn.pressed.connect(func() -> void:
			var host := _host()
			if host != null:
				host.settings_gamepad_sensitivity_selected.emit(captured_sens)
		)
		gp_sens_row.add_child(sens_btn)
		_gamepad_sens_buttons.append(sens_btn)

	# Tab 4: Tools.
	var tools_tab := VBoxContainer.new()
	tools_tab.name = "SettingsTabContent_tools"
	tools_tab.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	tools_tab.add_theme_constant_override("separation", 10)
	content_root.add_child(tools_tab)
	_tab_containers["tools"] = tools_tab

	var tool_actions := HBoxContainer.new()
	tool_actions.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	tool_actions.add_theme_constant_override("separation", 10)
	tools_tab.add_child(tool_actions)

	var tools_mod_btn := Button.new()
	tools_mod_btn.name = "SettingsToolsModManagerButton"
	tools_mod_btn.text = "Mod 管理"
	tools_mod_btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	h._style_modal_button(tools_mod_btn, boxes, Vector2(0, 42), 15)
	tools_mod_btn.pressed.connect(func() -> void:
		var host := _host()
		if host != null:
			close_settings()
			host.drawer_action_requested.emit("mod_manager")
	)
	tool_actions.add_child(tools_mod_btn)

	var tools_diag_btn := Button.new()
	tools_diag_btn.name = "SettingsToolsExportDiagButton"
	tools_diag_btn.text = "导出诊断日志"
	tools_diag_btn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	h._style_modal_button(tools_diag_btn, boxes, Vector2(0, 42), 15)
	tools_diag_btn.pressed.connect(func() -> void:
		var host := _host()
		if host != null:
			host.drawer_action_requested.emit("export_diagnostics")
	)
	tool_actions.add_child(tools_diag_btn)

	tools_tab.add_child(_make_section_title("运行状态摘要（只读）"))
	var status_card := PanelContainer.new()
	var status_style: StyleBoxFlat = h._make_modal_style(Color(0.075, 0.082, 0.106, 0.92), Color(0.32, 0.35, 0.42, 0.75))
	status_style.set_content_margin_all(12)
	status_card.add_theme_stylebox_override("panel", status_style)
	tools_tab.add_child(status_card)

	h._settings_status_label = Label.new()
	h._settings_status_label.name = "SettingsRuntimeStatusLabel"
	h._settings_status_label.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	h._settings_status_label.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	h._settings_status_label.add_theme_font_override("font", UiSkin.system_ui_font())
	h._settings_status_label.add_theme_font_size_override("font_size", 14)
	h._settings_status_label.add_theme_color_override("font_color", Color(0.86, 0.90, 0.96, 1.0))
	h._settings_status_label.text = "正在读取运行状态…"
	status_card.add_child(h._settings_status_label)

	# Fixed footer bar.
	var footer := HBoxContainer.new()
	footer.alignment = BoxContainer.ALIGNMENT_END
	footer.add_theme_constant_override("separation", 12)
	col.add_child(footer)

	h._settings_reset_btn = Button.new()
	h._settings_reset_btn.name = "SettingsResetTabButton"
	h._settings_reset_btn.text = "恢复本页默认"
	h._style_modal_button(h._settings_reset_btn, boxes, Vector2(150, 42), 15)
	h._settings_reset_btn.pressed.connect(reset_current_settings_tab)
	footer.add_child(h._settings_reset_btn)

	h._settings_close_btn = Button.new()
	h._settings_close_btn.name = "SettingsCloseButton"
	h._settings_close_btn.text = "关闭" if h._touch_ui_enabled else "关闭（Esc）"
	h._style_modal_button(h._settings_close_btn, boxes, Vector2(130, 42), 15)
	h._settings_close_btn.pressed.connect(close_settings)
	footer.add_child(h._settings_close_btn)
	h._audio_close_btn = h._settings_close_btn

	layout_settings_modal()
	select_settings_tab(_active_tab)


func layout_settings_modal() -> void:
	var h := _host()
	if h == null or h._settings_panel == null:
		return
	var canvas: Vector2 = h._canvas_size()
	var left_inset := float(h._safe_insets.get("left", 0.0))
	var top_inset := float(h._safe_insets.get("top", 0.0))
	var right_inset := float(h._safe_insets.get("right", 0.0))
	var bottom_inset := float(h._safe_insets.get("bottom", 0.0))
	var safe_w := maxf(320.0, canvas.x - left_inset - right_inset)
	var safe_h := maxf(240.0, canvas.y - top_inset - bottom_inset)
	var panel_w := minf(720.0, maxf(300.0, safe_w - 24.0))
	var panel_h := minf(476.0, maxf(220.0, safe_h - 24.0))
	h._settings_panel.position = Vector2(
		clampf(left_inset + (safe_w - panel_w) * 0.5, left_inset, maxf(left_inset, canvas.x - right_inset - panel_w)),
		clampf(top_inset + (safe_h - panel_h) * 0.5, top_inset, maxf(top_inset, canvas.y - bottom_inset - panel_h))
	)
	h._settings_panel.size = Vector2(panel_w, panel_h)


func sync_settings_gamepad_fold() -> void:
	var h := _host()
	if h == null:
		return
	if _gamepad_body != null:
		_gamepad_body.visible = bool(h._settings_gamepad_expanded)
	if h._settings_gamepad_toggle_btn != null:
		h._settings_gamepad_toggle_btn.text = ("▼ 手柄设置（试验性）" if h._settings_gamepad_expanded else "▶ 手柄设置（试验性）")


func rebuild_settings_fps_buttons(tiers: Array[int], active_fps: int) -> void:
	if _fps_row == null:
		return
	var normalized: Array[int] = tiers.duplicate()
	if normalized.is_empty():
		normalized = [60, 30, 15]
	if _fps_tiers_cache != normalized or _fps_buttons.is_empty():
		_fps_tiers_cache = normalized.duplicate()
		_fps_buttons.clear()
		for child in _fps_row.get_children():
			child.queue_free()
		for tier in normalized:
			var captured_fps: int = int(tier)
			var fbtn := Button.new()
			fbtn.name = "SettingsFps_%d" % captured_fps
			fbtn.text = "%d fps" % captured_fps
			fbtn.size_flags_horizontal = Control.SIZE_EXPAND_FILL
			fbtn.pressed.connect(func() -> void:
				var host := _host()
				if host != null:
					host.settings_fps_selected.emit(captured_fps)
			)
			_fps_row.add_child(fbtn)
			_fps_buttons[captured_fps] = fbtn
	for tier_key in _fps_buttons.keys():
		var btn: Button = _fps_buttons[tier_key]
		if btn != null and is_instance_valid(btn):
			_style_segment_button(btn, int(tier_key) == active_fps, Vector2(0, 40), 14)


func refresh_settings_ui() -> void:
	var h := _host()
	if h == null or h._settings_root == null:
		return
	var tiers_raw: Variant = _snapshot.get("fps_tiers", [60, 30, 15])
	var tiers: Array[int] = []
	if tiers_raw is Array:
		for item in tiers_raw:
			tiers.append(int(item))
	var active_fps := int(_snapshot.get("target_fps", 60))
	var max_hz := float(_snapshot.get("max_refresh_hz", 60.0))
	if _refresh_subtitle != null:
		_refresh_subtitle.text = "当前设备最大刷新率：%d Hz" % maxi(1, int(round(max_hz)))
	rebuild_settings_fps_buttons(tiers, active_fps)

	var scale_idx := clampi(int(_snapshot.get("scale_mode_idx", 2)), 0, 2)
	for idx in range(_scale_buttons.size()):
		_style_segment_button(_scale_buttons[idx], idx == scale_idx, Vector2(0, 40), 15)

	var lp_on := bool(_snapshot.get("low_power_idle", false))
	if h._settings_low_power_btn != null:
		h._settings_low_power_btn.text = "已开启" if lp_on else "已关闭"
		_style_segment_button(h._settings_low_power_btn, lp_on, Vector2(116, 40), 15)

	var dt_on := bool(_snapshot.get("touch_choice_double_tap", false))
	if _touch_double_tap_btn != null:
		_touch_double_tap_btn.text = "已开启" if dt_on else "已关闭"
		_style_segment_button(_touch_double_tap_btn, dt_on, Vector2(116, 40), 15)

	var auto_idx := clampi(int(_snapshot.get("auto_read_speed", 1)), 0, 2)
	for idx in range(_auto_speed_buttons.size()):
		_style_segment_button(_auto_speed_buttons[idx], idx == auto_idx, Vector2(0, 38), 15)

	var gp_swap := bool(_snapshot.get("gamepad_swap", false))
	if _gamepad_swap_buttons.size() == 2:
		_style_segment_button(_gamepad_swap_buttons[0], not gp_swap, Vector2(0, 36), 14)
		_style_segment_button(_gamepad_swap_buttons[1], gp_swap, Vector2(0, 36), 14)

	var gp_sens := float(_snapshot.get("gamepad_sensitivity", 1.0))
	var sens_levels := [0.5, 0.75, 1.0, 1.25, 1.5, 2.0]
	for idx in range(mini(_gamepad_sens_buttons.size(), sens_levels.size())):
		_style_segment_button(_gamepad_sens_buttons[idx], absf(gp_sens - float(sens_levels[idx])) < 0.03, Vector2(0, 34), 13)

	if not _gamepad_user_toggled:
		h._settings_gamepad_expanded = bool(_snapshot.get("gamepad_connected", false))
	sync_settings_gamepad_fold()
	h._sync_gesture_guide_visibility()

	if h._settings_status_label != null:
		var status_text := str(_snapshot.get("runtime_status_text", ""))
		if not status_text.is_empty():
			h._settings_status_label.text = status_text


func select_settings_tab(tab: String) -> void:
	var h := _host()
	var target := tab if tab in ["display", "audio", "controls", "tools"] else "display"
	_active_tab = target
	for tab_id in _tab_buttons.keys():
		var btn: Button = _tab_buttons[tab_id]
		if btn != null:
			_style_segment_button(btn, str(tab_id) == target, Vector2(0, 44), 16)
	for tab_id in _tab_containers.keys():
		var box: Control = _tab_containers[tab_id]
		if box != null:
			box.visible = (str(tab_id) == target)
	if h != null:
		if h._settings_reset_btn != null:
			h._settings_reset_btn.visible = target != "tools"
			h._settings_reset_btn.disabled = target == "tools"
		if h._settings_scroll != null:
			h._settings_scroll.scroll_vertical = 0


func settings_open() -> bool:
	var h := _host()
	return h != null and bool(h._settings_open)


func settings_active_tab() -> String:
	return _active_tab


func open_settings(tab: String = "display", snapshot: Dictionary = {}) -> void:
	var h := _host()
	if h == null:
		return
	h.close_other_modals("settings")
	build_settings_modal()
	_gamepad_user_toggled = false
	if not snapshot.is_empty():
		update_settings_state(snapshot)
	select_settings_tab(tab)
	layout_settings_modal()
	if h._settings_root != null:
		h._settings_root.visible = true
	h._settings_open = true
	h._audio_open = true
	if not h._touch_ui_enabled and h._settings_close_btn != null and h.is_inside_tree():
		h._settings_close_btn.grab_focus()


func update_settings_state(snapshot: Dictionary) -> void:
	var h := _host()
	for k in snapshot.keys():
		_snapshot[k] = snapshot[k]
	if snapshot.has("audio_mix") and snapshot["audio_mix"] is Dictionary:
		var mix: Dictionary = snapshot["audio_mix"]
		_audio_levels = [
			clampi(int(mix.get("bgm", _audio_levels[0])), 0, 10),
			clampi(int(mix.get("bgs", _audio_levels[1])), 0, 10),
			clampi(int(mix.get("se", _audio_levels[2])), 0, 10),
		]
		_audio_muted = bool(mix.get("muted", _audio_muted))
	var master_pct := int(snapshot.get("retail_master_pct", -1))
	if h != null and h._settings_root != null:
		refresh_settings_ui()
		refresh_audio_settings_ui(master_pct)


func reset_current_settings_tab() -> void:
	if _active_tab == "tools":
		return
	if _active_tab == "audio":
		reset_audio_mix_defaults()
		return
	var h := _host()
	if h != null:
		h.settings_tab_reset_requested.emit(_active_tab)


func close_settings() -> void:
	var h := _host()
	if h == null or (not h._settings_open and not h._audio_open):
		return
	h._settings_open = false
	h._audio_open = false
	h._reset_touch_scroll()
	if h._settings_root != null:
		h._settings_root.visible = false
	h.settings_closed.emit()
	h.audio_settings_closed.emit()


func refresh_audio_settings_ui(retail_master_pct: int = -1) -> void:
	var h := _host()
	_audio_syncing = true
	if retail_master_pct >= 0:
		_audio_master_step = retail_master_step(retail_master_pct)
		if _audio_master_label != null:
			_audio_master_label.text = format_retail_master_label(retail_master_pct)
		if h != null and h._audio_master_slider != null:
			h._audio_master_slider.value = float(_audio_master_step)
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


func emit_audio_mix_changed() -> void:
	var h := _host()
	if h != null:
		h.audio_mix_changed.emit(_audio_levels[0], _audio_levels[1], _audio_levels[2], _audio_muted)


func audio_settings_open() -> bool:
	var h := _host()
	return h != null and (bool(h._settings_open) or bool(h._audio_open))


func open_audio_settings(retail_master_pct: int, mix: Dictionary) -> void:
	open_settings("audio", {
		"retail_master_pct": retail_master_pct,
		"audio_mix": mix,
	})


func update_audio_settings_display(retail_master_pct: int, mix: Dictionary) -> void:
	var h := _host()
	if h == null or h._settings_root == null:
		return
	_audio_levels = [
		clampi(int(mix.get("bgm", _audio_levels[0])), 0, 10),
		clampi(int(mix.get("bgs", _audio_levels[1])), 0, 10),
		clampi(int(mix.get("se", _audio_levels[2])), 0, 10),
	]
	_audio_muted = bool(mix.get("muted", _audio_muted))
	refresh_audio_settings_ui(retail_master_pct)


func set_audio_master_step(step: int) -> void:
	var h := _host()
	var clamped := clampi(step, 0, 6)
	var pct := retail_master_pct_for_step(clamped)
	if _audio_master_step == clamped and h != null and h._audio_master_slider != null and int(round(h._audio_master_slider.value)) == clamped:
		return
	_audio_master_step = clamped
	refresh_audio_settings_ui(pct)
	if h != null:
		h.audio_master_level_changed.emit(clamped)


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
	refresh_audio_settings_ui()
	emit_audio_mix_changed()


func adjust_audio_track(channel: int, delta: int) -> void:
	if channel < 0 or channel >= 3:
		return
	set_audio_track_level(channel, _audio_levels[channel] + delta)


func toggle_audio_mute() -> void:
	_audio_muted = not _audio_muted
	refresh_audio_settings_ui()
	emit_audio_mix_changed()


func reset_audio_mix_defaults() -> void:
	_audio_levels = [10, 10, 10]
	_audio_muted = false
	refresh_audio_settings_ui()
	emit_audio_mix_changed()

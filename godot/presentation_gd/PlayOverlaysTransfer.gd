class_name PlayOverlaysTransfer
extends "res://presentation_gd/PlayOverlaysBase.gd"

const _CrashFlightRecorder := preload("res://presentation_gd/CrashFlightRecorder.gd")

var _share_export_mutex := Mutex.new()
var _android_export_state_mutex := Mutex.new()


static func _display_safe_path(path: String) -> String:
	var clean := path.strip_edges()
	if clean.is_empty():
		return ""
	if clean.begins_with("user://"):
		return clean
	var norm := clean.replace("\\", "/")
	var user_root := ProjectSettings.globalize_path("user://").replace("\\", "/").rstrip("/")
	if not user_root.is_empty():
		var norm_cmp := norm.to_lower() if OS.get_name() == "Windows" else norm
		var root_cmp := user_root.to_lower() if OS.get_name() == "Windows" else user_root
		if norm_cmp == root_cmp or norm_cmp == root_cmp + "/":
			return "user://"
		if norm_cmp.begins_with(root_cmp + "/"):
			return "user://" + norm.substr(user_root.length() + 1)
	return _CrashFlightRecorder.redact_text(clean)

func _input(event: InputEvent) -> void:
	if not is_modal_open() and not _cg_ui_hidden and auto_read_badge_visible():
		var badge_rect := auto_read_badge_rect()
		if event is InputEventScreenTouch:
			var st := event as InputEventScreenTouch
			if badge_rect.has_point(st.position):
				if st.pressed:
					auto_badge_speed_requested.emit()
				if is_inside_tree() and get_viewport() != null:
					get_viewport().set_input_as_handled()
				return
		elif event is InputEventMouseButton:
			var badge_mb := event as InputEventMouseButton
			if badge_mb.device != InputEvent.DEVICE_ID_EMULATION and badge_rect.has_point(badge_mb.position):
				if badge_mb.pressed:
					if badge_mb.button_index == MOUSE_BUTTON_LEFT:
						auto_badge_speed_requested.emit()
						if is_inside_tree() and get_viewport() != null:
							get_viewport().set_input_as_handled()
						return
					elif badge_mb.button_index == MOUSE_BUTTON_RIGHT:
						auto_badge_disable_requested.emit()
						if is_inside_tree() and get_viewport() != null:
							get_viewport().set_input_as_handled()
						return
	if is_modal_open():
		if _handle_modal_slider_touch(event):
			return
		if _handle_modal_touch_scroll(event):
			return
		if event is InputEventScreenTouch and not _touch_scroll_dragging:
			if _handle_modal_line_edit_touch(event as InputEventScreenTouch):
				_reset_modal_touch_cancel()
				return
		if _handle_modal_touch_cancel(event):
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
		elif event is InputEventJoypadButton:
			var modal_jb := event as InputEventJoypadButton
			if modal_jb.pressed:
				var cancel_btn := JOY_BUTTON_A if _gamepad_swap_confirm_cancel else JOY_BUTTON_B
				if modal_jb.button_index == cancel_btn:
					_record_joy_cancel_timestamp_for_host()
					if close_topmost_modal() and is_inside_tree() and get_viewport() != null:
						get_viewport().set_input_as_handled()
					return
				if modal_jb.button_index == JOY_BUTTON_X:
					if is_inside_tree() and get_viewport() != null:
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


func _unhandled_input(event: InputEvent) -> void:
	if not is_modal_open() or not is_inside_tree() or get_viewport() == null:
		return
	if event is InputEventKey or event is InputEventMouseButton \
			or event is InputEventScreenTouch or event is InputEventJoypadButton:
		get_viewport().set_input_as_handled()

func _hide_virtual_keyboard() -> void:
	if DisplayServer.get_name() == "headless":
		return
	if _is_android_platform() or _is_ios_platform() or DisplayServer.has_feature(DisplayServer.FEATURE_VIRTUAL_KEYBOARD):
		DisplayServer.virtual_keyboard_hide()


func _show_virtual_keyboard_for_line_edit(le: LineEdit) -> void:
	if le == null or not is_instance_valid(le) or DisplayServer.get_name() == "headless":
		return
	if not (_is_android_platform() or _is_ios_platform() or DisplayServer.has_feature(DisplayServer.FEATURE_VIRTUAL_KEYBOARD)):
		return
	var kb_type := DisplayServer.KEYBOARD_TYPE_NUMBER \
		if le.virtual_keyboard_type == LineEdit.KEYBOARD_TYPE_NUMBER \
		else DisplayServer.KEYBOARD_TYPE_DEFAULT
	DisplayServer.virtual_keyboard_show(le.text, le.get_screen_rect(), kb_type, le.max_length)


func _find_visible_editable_line_edit_at(pos: Vector2) -> LineEdit:
	if _lan_peer_code_input != null and is_instance_valid(_lan_peer_code_input) \
			and _lan_peer_code_input.is_visible_in_tree() and _lan_peer_code_input.editable:
		if _lan_peer_code_input.get_global_rect().has_point(pos):
			return _lan_peer_code_input
	return null


func _handle_modal_line_edit_touch(st: InputEventScreenTouch) -> bool:
	var hit_le := _find_visible_editable_line_edit_at(st.position)
	if hit_le != null:
		if st.pressed:
			hit_le.grab_focus()
			hit_le.caret_column = hit_le.text.length()
			_show_virtual_keyboard_for_line_edit(hit_le)
		if is_inside_tree() and get_viewport() != null:
			get_viewport().set_input_as_handled()
		return true
	if st.pressed and is_inside_tree() and get_viewport() != null:
		var focus_owner := get_viewport().gui_get_focus_owner()
		if focus_owner is LineEdit:
			focus_owner.release_focus()
			_hide_virtual_keyboard()
	return false


func close_non_fault_modals() -> void:
	_reset_touch_scroll()
	_hide_virtual_keyboard()
	var was_transfer_open := _transfer_open
	_backlog_open = false
	if _backlog_root != null:
		_backlog_root.visible = false
	_title_confirm_open = false
	if _title_confirm_root != null:
		_title_confirm_root.visible = false
	_save_delete_confirm_open = false
	if _save_delete_confirm_root != null:
		_save_delete_confirm_root.visible = false
	_save_confirm_open = false
	if _save_confirm_root != null:
		_save_confirm_root.visible = false
	_quit_confirm_open = false
	if _quit_confirm_root != null:
		_quit_confirm_root.visible = false
	_transfer_open = false
	_transfer_view = "main"
	stop_lan_upload_server()
	if _ios_picker_mode in ["import", "export", "import_mod"]:
		_ios_picker_mode = "abandoned"
	elif _ios_picker_mode.is_empty():
		_cleanup_ios_export_temp()
	var active_android_snap := _android_export_state_snapshot()
	if bool(active_android_snap.get("in_flight", false)):
		_retire_active_android_export(int(active_android_snap.get("token", 0)))
	else:
		_cleanup_android_export_temp()
		_cleanup_retired_android_export_dirs()
	_clear_pending_import()
	if _transfer_root != null:
		_transfer_root.visible = false
	_mods_open = false
	_mods_picker_active = false
	_mods_confirm_open = false
	_mods_confirm_kind = ""
	_pending_picker_owner = ""
	if _mods_confirm_root != null:
		_mods_confirm_root.visible = false
	if _mods_root != null:
		_mods_root.visible = false
	_safe_boot_open = false
	if _safe_boot_root != null:
		_safe_boot_root.visible = false
	_settings_open = false
	_audio_open = false
	if _settings_root != null:
		_settings_root.visible = false
	elif _audio_root != null:
		_audio_root.visible = false
	_drawer_open = false
	if _drawer_root != null:
		_drawer_root.visible = false
	if was_transfer_open:
		save_transfer_closed.emit()


func close_topmost_modal() -> bool:
	if is_inside_tree() and get_viewport() != null:
		var focus_owner := get_viewport().gui_get_focus_owner()
		if focus_owner is LineEdit:
			focus_owner.release_focus()
			_hide_virtual_keyboard()
			_reset_modal_touch_cancel()
			return true
	_hide_virtual_keyboard()
	_reset_touch_scroll()
	_reset_modal_touch_slider()
	_reset_modal_touch_cancel()
	if _safe_boot_open:
		Callable(self, "close_safe_boot_notice").call()
		return true
	if _save_delete_confirm_open:
		cancel_save_delete_confirm()
		return true
	if _save_confirm_open:
		cancel_save_overwrite()
		return true
	if _quit_confirm_open:
		cancel_quit()
		return true
	if _mods_confirm_open:
		Callable(self, "close_mods_confirm").call()
		return true
	if _mods_open:
		Callable(self, "close_mod_manager").call()
		return true
	if _transfer_open:
		match _transfer_view:
			"export_step2":
				Callable(self, "_on_export_step2_back").call()
				return true
			"export_step1":
				_set_transfer_view("main")
				return true
			"lan_qr":
				if _lan_return_to_mods:
					_lan_return_to_mods = false
					_lan_mode = "save"
					close_save_transfer()
					if has_method("open_mod_manager"):
						Callable(self, "open_mod_manager").call(
							_mods_dir, _mods_bridge, _mods_safe_boot_triggered, _mods_safe_boot_manual,
							_transfer_save_dir, _transfer_session, _mods_in_gameplay
						)
				else:
					_set_transfer_view("main")
				return true
			"import_batch_confirm", "import_slot_pick":
				_cancel_pending_import()
				return true
			_:
				close_save_transfer()
				return true
	if _title_confirm_open:
		cancel_title_confirm()
		return true
	if _settings_open or _audio_open:
		close_settings()
		return true
	if _drawer_open:
		close_drawer()
		return true
	if _backlog_open:
		close_backlog()
		return true
	return false


# Cross-Platform Save Transfer Wizard.

static func _format_display_name(format_id: String) -> String:
	match format_id:
		"steam.wolf":
			return "Steam 版（WOLF .sav · 140）"
		"dlsite.wolf":
			return "DLsite 日文版（WOLF .sav · 142）"
		"hbox.rmmv":
			return "HBOX 安卓版（RPG Maker MV .rpgsave）"
		"r24.wsv":
			return "Unity R24 单槽（.wsv）"
		"r24.z1":
			return "Unity R24 单槽包（WOLFSAVE-Z1 .txt）"
		"r24.b1":
			return "Unity R24 全槽包（WOLFSAVE-B1 .txt）"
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
	lbl.add_theme_font_override("font", UiSkin.system_ui_font())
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
	_transfer_title.add_theme_font_override("font", UiSkin.system_ui_bold_font())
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
	_transfer_export_btn.pressed.connect(Callable(self, "_open_export_step1"))
	main_actions.add_child(_transfer_export_btn)

	_transfer_lan_qr_btn = Button.new()
	_transfer_lan_qr_btn.text = "局域网扫码传档"
	_style_modal_button(_transfer_lan_qr_btn, boxes, Vector2(204, 46), 17)
	_transfer_lan_qr_btn.pressed.connect(open_lan_qr_transfer)
	main_actions.add_child(_transfer_lan_qr_btn)

	var main_footer := HBoxContainer.new()
	main_footer.add_theme_constant_override("separation", 16)
	main_footer.alignment = BoxContainer.ALIGNMENT_CENTER
	_transfer_main_view.add_child(main_footer)

	var mods_hub_btn := Button.new()
	mods_hub_btn.text = "Mod 管理"
	_style_modal_button(mods_hub_btn, boxes, Vector2(148, 40), 16)
	mods_hub_btn.pressed.connect(func() -> void:
		var in_gp := _is_transfer_session_in_gameplay()
		close_save_transfer()
		Callable(self, "open_mod_manager").call(
			_mods_dir,
			_mods_bridge,
			_mods_safe_boot_triggered,
			_mods_safe_boot_manual,
			_transfer_save_dir,
			_transfer_session,
			in_gp
		)
	)
	main_footer.add_child(mods_hub_btn)

	var close_btn := Button.new()
	_transfer_close_btn = close_btn
	close_btn.text = "关闭" if _touch_ui_enabled else "关闭（Esc）"
	_style_modal_button(close_btn, boxes, Vector2(168, 40), 16)
	close_btn.pressed.connect(close_save_transfer)
	main_footer.add_child(close_btn)

	# --- View 1b: LAN QR & Nearby Peer Discovery ---
	_transfer_lan_qr_view = VBoxContainer.new()
	_transfer_lan_qr_view.size_flags_vertical = Control.SIZE_EXPAND_FILL
	_transfer_lan_qr_view.add_theme_constant_override("separation", 8)
	_transfer_lan_qr_view.visible = false
	col.add_child(_transfer_lan_qr_view)

	var lan_row := HBoxContainer.new()
	lan_row.add_theme_constant_override("separation", 14)
	lan_row.alignment = BoxContainer.ALIGNMENT_CENTER
	_transfer_lan_qr_view.add_child(lan_row)

	var qr_frame := PanelContainer.new()
	qr_frame.size_flags_horizontal = Control.SIZE_SHRINK_CENTER
	qr_frame.size_flags_vertical = Control.SIZE_SHRINK_CENTER
	var qr_style := _make_modal_style(Color(1.0, 1.0, 1.0, 1.0), Color(0.85, 0.88, 0.94, 0.95))
	qr_style.set_content_margin_all(4)
	qr_frame.add_theme_stylebox_override("panel", qr_style)
	lan_row.add_child(qr_frame)

	_lan_qr_texture_rect = TextureRect.new()
	_lan_qr_texture_rect.custom_minimum_size = Vector2(142, 142)
	_lan_qr_texture_rect.expand_mode = TextureRect.EXPAND_IGNORE_SIZE
	_lan_qr_texture_rect.stretch_mode = TextureRect.STRETCH_KEEP_ASPECT_CENTERED
	_lan_qr_texture_rect.texture_filter = CanvasItem.TEXTURE_FILTER_NEAREST
	qr_frame.add_child(_lan_qr_texture_rect)

	var lan_info_col := VBoxContainer.new()
	lan_info_col.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	lan_info_col.size_flags_vertical = Control.SIZE_EXPAND_FILL
	lan_info_col.alignment = BoxContainer.ALIGNMENT_CENTER
	lan_info_col.add_theme_constant_override("separation", 6)
	lan_row.add_child(lan_info_col)

	_lan_guide_label = Label.new()
	_lan_guide_label.text = "扫码上传（系统相机 / Safari / Chrome）或下方直连同局域网设备；开启代理/VPN 请绕过局域网段"
	_lan_guide_label.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	_lan_guide_label.add_theme_font_override("font", UiSkin.system_ui_bold_font())
	_lan_guide_label.add_theme_font_size_override("font_size", 14)
	_lan_guide_label.add_theme_color_override("font_color", Color(0.95, 0.97, 1.0, 1.0))
	lan_info_col.add_child(_lan_guide_label)

	_lan_url_label = Label.new()
	_lan_url_label.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	_lan_url_label.add_theme_font_override("font", UiSkin.system_ui_bold_font())
	_lan_url_label.add_theme_font_size_override("font_size", 16)
	_lan_url_label.add_theme_color_override("font_color", Color(0.55, 0.90, 1.0, 1.0))
	lan_info_col.add_child(_lan_url_label)

	_lan_token_label = Label.new()
	_lan_token_label.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	_lan_token_label.add_theme_font_override("font", UiSkin.system_ui_bold_font())
	_lan_token_label.add_theme_font_size_override("font_size", 14)
	_lan_token_label.add_theme_color_override("font_color", Color(1.0, 0.88, 0.52, 1.0))
	lan_info_col.add_child(_lan_token_label)

	_lan_nic_label = Label.new()
	_lan_nic_label.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	_lan_nic_label.add_theme_font_override("font", UiSkin.system_ui_font())
	_lan_nic_label.add_theme_font_size_override("font_size", 12)
	_lan_nic_label.add_theme_color_override("font_color", Color(0.76, 0.80, 0.88, 1.0))
	lan_info_col.add_child(_lan_nic_label)

	var lan_btns := HBoxContainer.new()
	lan_btns.add_theme_constant_override("separation", 10)
	lan_info_col.add_child(lan_btns)

	_lan_copy_btn = Button.new()
	_lan_copy_btn.text = "一键复制地址"
	_style_modal_button(_lan_copy_btn, boxes, Vector2(136, 36), 14)
	_lan_copy_btn.pressed.connect(_copy_lan_url)
	lan_btns.add_child(_lan_copy_btn)

	_lan_switch_nic_btn = Button.new()
	_lan_switch_nic_btn.text = "切换网卡"
	_style_modal_button(_lan_switch_nic_btn, boxes, Vector2(110, 36), 14)
	_lan_switch_nic_btn.visible = false
	_lan_switch_nic_btn.pressed.connect(_cycle_lan_url)
	lan_btns.add_child(_lan_switch_nic_btn)

	_lan_retry_btn = Button.new()
	_lan_retry_btn.text = "重新开启"
	_style_modal_button(_lan_retry_btn, boxes, Vector2(110, 36), 14)
	_lan_retry_btn.visible = false
	_lan_retry_btn.pressed.connect(_start_lan_qr_session)
	lan_btns.add_child(_lan_retry_btn)

	# Nearby discovered LAN peers card (LocalSend-style zero-QR direct pull).
	var peers_card := PanelContainer.new()
	var peers_style := _make_modal_style(Color(0.075, 0.088, 0.118, 0.92), Color(0.32, 0.38, 0.48, 0.78))
	peers_style.set_content_margin_all(8)
	peers_card.add_theme_stylebox_override("panel", peers_style)
	peers_card.size_flags_vertical = Control.SIZE_EXPAND_FILL
	peers_card.custom_minimum_size = Vector2(0, 122)
	_transfer_lan_qr_view.add_child(peers_card)

	var peers_col := VBoxContainer.new()
	peers_col.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	peers_col.size_flags_vertical = Control.SIZE_EXPAND_FILL
	peers_col.add_theme_constant_override("separation", 6)
	peers_card.add_child(peers_col)

	var peers_hdr := HBoxContainer.new()
	peers_hdr.add_theme_constant_override("separation", 8)
	peers_col.add_child(peers_hdr)

	_lan_peers_title_label = Label.new()
	_lan_peers_title_label.text = "附近在线设备（免扫码互传）"
	_lan_peers_title_label.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_lan_peers_title_label.vertical_alignment = VERTICAL_ALIGNMENT_CENTER
	_lan_peers_title_label.add_theme_font_override("font", UiSkin.system_ui_bold_font())
	_lan_peers_title_label.add_theme_font_size_override("font_size", 14)
	_lan_peers_title_label.add_theme_color_override("font_color", Color(0.90, 0.94, 1.0, 1.0))
	peers_hdr.add_child(_lan_peers_title_label)

	_lan_peer_code_input = LineEdit.new()
	_lan_peer_code_input.placeholder_text = "输入对方 6 位配对码"
	_lan_peer_code_input.max_length = 6
	_lan_peer_code_input.virtual_keyboard_enabled = true
	_lan_peer_code_input.virtual_keyboard_type = LineEdit.KEYBOARD_TYPE_NUMBER
	_lan_peer_code_input.focus_mode = Control.FOCUS_ALL
	_lan_peer_code_input.mouse_filter = Control.MOUSE_FILTER_STOP
	_lan_peer_code_input.custom_minimum_size = Vector2(174, 34)
	_lan_peer_code_input.add_theme_font_override("font", UiSkin.system_ui_font())
	_lan_peer_code_input.add_theme_font_size_override("font_size", 13)
	_lan_peer_code_input.text_changed.connect(_on_lan_peer_code_changed)
	_lan_peer_code_input.text_submitted.connect(_on_lan_peer_code_submitted)
	peers_hdr.add_child(_lan_peer_code_input)

	_lan_rescan_btn = Button.new()
	_lan_rescan_btn.text = "刷新扫描"
	_style_modal_button(_lan_rescan_btn, boxes, Vector2(92, 30), 13)
	_lan_rescan_btn.pressed.connect(_on_lan_rescan_pressed)
	peers_hdr.add_child(_lan_rescan_btn)

	_lan_peers_scroll = ScrollContainer.new()
	_lan_peers_scroll.horizontal_scroll_mode = ScrollContainer.SCROLL_MODE_DISABLED
	_lan_peers_scroll.vertical_scroll_mode = ScrollContainer.SCROLL_MODE_AUTO
	_lan_peers_scroll.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_lan_peers_scroll.size_flags_vertical = Control.SIZE_EXPAND_FILL
	_lan_peers_scroll.custom_minimum_size = Vector2(0, 66)
	peers_col.add_child(_lan_peers_scroll)

	_lan_peers_box = VBoxContainer.new()
	_lan_peers_box.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_lan_peers_box.add_theme_constant_override("separation", 4)
	_lan_peers_scroll.add_child(_lan_peers_box)

	var lan_footer := HBoxContainer.new()
	lan_footer.alignment = BoxContainer.ALIGNMENT_CENTER
	_transfer_lan_qr_view.add_child(lan_footer)

	_lan_back_btn = Button.new()
	_lan_back_btn.text = "关闭并返回"
	_style_modal_button(_lan_back_btn, boxes, Vector2(168, 36), 15)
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
	_transfer_batch_warn.add_theme_font_override("font", UiSkin.system_ui_bold_font())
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
	_transfer_batch_confirm_btn.pressed.connect(Callable(self, "_confirm_batch_import"))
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
	_transfer_slot_pick_info.add_theme_font_override("font", UiSkin.system_ui_font())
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
	_transfer_slot_prev_btn.pressed.connect(func() -> void:
		Callable(self, "_set_import_slot_page").call(_transfer_slot_page - 1)
	)
	page_bar.add_child(_transfer_slot_prev_btn)

	_transfer_slot_page_lbl = Label.new()
	_transfer_slot_page_lbl.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	_transfer_slot_page_lbl.custom_minimum_size = Vector2(220, 0)
	_transfer_slot_page_lbl.add_theme_font_override("font", UiSkin.system_ui_font())
	_transfer_slot_page_lbl.add_theme_font_size_override("font_size", 15)
	_transfer_slot_page_lbl.add_theme_color_override("font_color", Color(0.92, 0.94, 0.98, 1.0))
	page_bar.add_child(_transfer_slot_page_lbl)

	_transfer_slot_next_btn = Button.new()
	_transfer_slot_next_btn.text = "下一页"
	_style_modal_button(_transfer_slot_next_btn, boxes, Vector2(104, 34), 14)
	_transfer_slot_next_btn.pressed.connect(func() -> void:
		Callable(self, "_set_import_slot_page").call(_transfer_slot_page + 1)
	)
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
	_transfer_slot_confirm_btn.pressed.connect(Callable(self, "_confirm_single_slot_import"))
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
	_transfer_export_all_btn.pressed.connect(Callable(self, "_open_export_step2").bind("all", 1))
	exp_all_row.add_child(_transfer_export_all_btn)

	var single_hdr := Label.new()
	single_hdr.text = "导出单个存档（点击下方已有栏位进入格式选择）："
	single_hdr.add_theme_font_override("font", UiSkin.system_ui_font())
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
	_transfer_export_scope_lbl.add_theme_font_override("font", UiSkin.system_ui_bold_font())
	_transfer_export_scope_lbl.add_theme_font_size_override("font_size", 16)
	_transfer_export_scope_lbl.add_theme_color_override("font_color", Color(0.90, 0.94, 1.0, 1.0))
	_transfer_export_step2_view.add_child(_transfer_export_scope_lbl)

	var fmt_col := VBoxContainer.new()
	fmt_col.size_flags_vertical = Control.SIZE_EXPAND_FILL
	fmt_col.alignment = BoxContainer.ALIGNMENT_CENTER
	fmt_col.add_theme_constant_override("separation", 6)
	_transfer_export_fmt_col = fmt_col
	_transfer_export_step2_view.add_child(fmt_col)

	_transfer_fmt_steam_btn = Button.new()
	_transfer_fmt_steam_btn.text = "Steam 版（WOLF .sav · 140）"
	_style_modal_button(_transfer_fmt_steam_btn, boxes, Vector2(440, 36), 15)
	_transfer_fmt_steam_btn.pressed.connect(Callable(self, "_on_export_format_chosen").bind("steam.wolf"))
	fmt_col.add_child(_transfer_fmt_steam_btn)

	_transfer_fmt_dlsite_btn = Button.new()
	_transfer_fmt_dlsite_btn.text = "DLsite 日文版（WOLF .sav · 142）"
	_style_modal_button(_transfer_fmt_dlsite_btn, boxes, Vector2(440, 36), 15)
	_transfer_fmt_dlsite_btn.pressed.connect(Callable(self, "_on_export_format_chosen").bind("dlsite.wolf"))
	fmt_col.add_child(_transfer_fmt_dlsite_btn)

	_transfer_fmt_hbox_btn = Button.new()
	_transfer_fmt_hbox_btn.text = "HBOX 安卓版（RPG Maker MV .rpgsave）"
	_style_modal_button(_transfer_fmt_hbox_btn, boxes, Vector2(440, 36), 15)
	_transfer_fmt_hbox_btn.pressed.connect(Callable(self, "_on_export_format_chosen").bind("hbox.rmmv"))
	fmt_col.add_child(_transfer_fmt_hbox_btn)

	_transfer_fmt_r24_wsv_btn = Button.new()
	_transfer_fmt_r24_wsv_btn.text = "Unity R24 单槽文件（.wsv）"
	_style_modal_button(_transfer_fmt_r24_wsv_btn, boxes, Vector2(440, 36), 15)
	_transfer_fmt_r24_wsv_btn.pressed.connect(Callable(self, "_on_export_format_chosen").bind("r24.wsv"))
	fmt_col.add_child(_transfer_fmt_r24_wsv_btn)

	_transfer_fmt_r24_z1_btn = Button.new()
	_transfer_fmt_r24_z1_btn.text = "Unity R24 单槽包（WOLFSAVE-Z1 .txt）"
	_style_modal_button(_transfer_fmt_r24_z1_btn, boxes, Vector2(440, 36), 15)
	_transfer_fmt_r24_z1_btn.pressed.connect(Callable(self, "_on_export_format_chosen").bind("r24.z1"))
	fmt_col.add_child(_transfer_fmt_r24_z1_btn)

	_transfer_fmt_r24_b1_btn = Button.new()
	_transfer_fmt_r24_b1_btn.text = "Unity R24 全槽包（WOLFSAVE-B1 .txt）"
	_style_modal_button(_transfer_fmt_r24_b1_btn, boxes, Vector2(440, 36), 15)
	_transfer_fmt_r24_b1_btn.pressed.connect(Callable(self, "_on_export_format_chosen").bind("r24.b1"))
	fmt_col.add_child(_transfer_fmt_r24_b1_btn)

	_transfer_fmt_native_btn = Button.new()
	_transfer_fmt_native_btn.text = "重制版原生备份（JSON）"
	_style_modal_button(_transfer_fmt_native_btn, boxes, Vector2(440, 36), 15)
	_transfer_fmt_native_btn.pressed.connect(Callable(self, "_on_export_format_chosen").bind("native.json"))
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
	_transfer_android_export_label.add_theme_font_override("font", UiSkin.system_ui_font())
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
	_transfer_android_fallback_hint.add_theme_font_override("font", UiSkin.system_ui_font())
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
	step2_prev_btn.pressed.connect(Callable(self, "_on_export_step2_back"))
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
	_transfer_status.add_theme_font_override("font", UiSkin.system_ui_font())
	_transfer_status.add_theme_font_size_override("font_size", 14)
	_transfer_status.add_theme_color_override("font_color", Color(0.84, 0.86, 0.90, 1.0))
	col.add_child(_transfer_status)


func save_transfer_open() -> bool:
	return _transfer_open


func save_transfer_view() -> String:
	return _transfer_view


func _set_transfer_view(view_name: String) -> void:
	_reset_touch_scroll()
	if _transfer_view == "lan_qr" and view_name != "lan_qr":
		if _lan_server_active:
			stop_lan_upload_server()
		elif _lan_server != null and _lan_server.has_method("SetAllowLargeModUploads"):
			_lan_server.call("SetAllowLargeModUploads", false)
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
				_transfer_title.text = "局域网导入 Mod" if _lan_mode == "mod" else "局域网扫码传档"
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


func _is_transfer_session_in_gameplay() -> bool:
	if _transfer_session == null:
		return false
	var raw_phase: Variant = _transfer_session.get("Phase")
	if raw_phase == null:
		return false
	var sess_phase := str(raw_phase).strip_edges().to_lower()
	return sess_phase not in ["", "title", "boot", "bootstrap", "setup", "failed", "newgame"]


func open_save_transfer(save_dir: String, session_ctrl: Object = null) -> void:
	close_other_modals("transfer")
	_build_save_transfer()
	_transfer_save_dir = save_dir
	_transfer_session = session_ctrl
	stop_lan_upload_server()
	_start_android_lan_monitor()
	_clear_pending_import()
	_refresh_transfer_listing()
	_set_transfer_view("main")
	if _transfer_status != null:
		_transfer_status.text = "支持文件导入导出（Steam / DLsite .sav、HBOX .rpgsave、Unity R24 .wsv/.txt、重制版 JSON、.zip）与局域网传档。"
	if _transfer_root != null:
		_transfer_root.visible = true
	_transfer_open = true
	if not _touch_ui_enabled and _transfer_close_btn != null and is_inside_tree():
		_transfer_close_btn.grab_focus()


func open_save_transfer_for_batch(batch: Dictionary, save_dir: String, session_ctrl: Object = null) -> void:
	close_other_modals("transfer")
	_build_save_transfer()
	_transfer_save_dir = save_dir
	_transfer_session = session_ctrl
	stop_lan_upload_server()
	_clear_pending_import()
	_refresh_transfer_listing()
	if _transfer_root != null:
		_transfer_root.visible = true
	_transfer_open = true
	Callable(self, "present_import_batch").call(batch)
	if not _touch_ui_enabled and _transfer_close_btn != null and is_inside_tree():
		_transfer_close_btn.grab_focus()


func close_save_transfer() -> void:
	if not _transfer_open:
		return
	_transfer_open = false
	_hide_virtual_keyboard()
	if _pending_picker_owner == "transfer":
		_pending_picker_owner = ""
	_reset_touch_scroll()
	stop_lan_upload_server()
	if _ios_picker_mode == "import" or _ios_picker_mode == "export":
		_ios_picker_mode = "abandoned"
	elif _ios_picker_mode.is_empty():
		_cleanup_ios_export_temp()
	var active_android_snap := _android_export_state_snapshot()
	if bool(active_android_snap.get("in_flight", false)):
		# Defer deleting the active temp directory so a running native background copy is never truncated.
		_retire_active_android_export(int(active_android_snap.get("token", 0)))
	else:
		_cleanup_android_export_temp()
	_clear_pending_import()
	_set_transfer_view("main")
	if _transfer_root != null:
		_transfer_root.visible = false
	save_transfer_closed.emit()


func _exit_tree() -> void:
	_disconnect_android_export_signals()
	_reset_touch_scroll()
	stop_lan_upload_server()
	_ios_picker_mode = ""
	_cleanup_ios_export_temp()
	_set_android_export_state(false, "save")
	_cleanup_android_export_temp()
	_cleanup_retired_android_export_dirs()
	_clear_pending_import()


func on_app_paused() -> void:
	_reset_touch_scroll()
	if _lan_server_active or _lan_discovery_active or _lan_pull_in_flight:
		stop_lan_upload_server("应用已切入后台，局域网传档与发现服务已停止，请重新开启。")
	else:
		_stop_android_lan_monitor()


func is_lan_upload_active() -> bool:
	return _lan_server_active


func is_lan_discovery_active() -> bool:
	return _lan_discovery_active


func _lan_is_mod_mode() -> bool:
	return _lan_mode == "mod"


func lan_transfer_mode() -> String:
	return _lan_mode


func _resolve_lan_mods_dir() -> String:
	if has_method("_effective_mods_dir"):
		return str(Callable(self, "_effective_mods_dir").call())
	return _mods_dir


func _on_lan_peer_code_changed(new_text: String) -> void:
	if _lan_peer_code_input == null:
		return
	var filtered := ""
	for i in range(new_text.length()):
		var ch := new_text.unicode_at(i)
		if ch >= 48 and ch <= 57:
			filtered += char(ch)
			if filtered.length() >= 6:
				break
	if filtered != new_text:
		var old_caret := _lan_peer_code_input.caret_column
		_lan_peer_code_input.text = filtered
		_lan_peer_code_input.caret_column = mini(old_caret, filtered.length())


func _on_lan_peer_code_submitted(submitted_text: String) -> void:
	_hide_virtual_keyboard()
	var code := submitted_text.strip_edges()
	if code.length() != 6 or not _SaveTransferArchive._is_ascii_digits(code):
		if _transfer_status != null:
			_transfer_status.text = "请输入对方屏幕上显示的 6 位数字配对码。"
		return
	if _lan_last_peers.is_empty():
		if _transfer_status != null:
			_transfer_status.text = "尚未发现附近在线设备，请确认对方已打开局域网页面或点击「刷新扫描」。"
		return
	var target: Dictionary = _lan_last_peers[0] if _lan_last_peers[0] is Dictionary else {}
	if target.is_empty():
		return
	var peer_ip := str(target.get("ip", ""))
	var peer_port := int(target.get("http_port", 0))
	var peer_name := str(target.get("device_name", "LWSMF 设备"))
	if _lan_is_mod_mode():
		_on_lan_view_peer_mods_pressed(peer_ip, peer_port, peer_name)
	else:
		_on_lan_pull_peer_pressed(peer_ip, peer_port, peer_name)


func _apply_lan_mode_copy() -> void:
	var is_mod := _lan_is_mod_mode()
	if _transfer_title != null and _transfer_view == "lan_qr":
		_transfer_title.text = "局域网导入 Mod" if is_mod else "局域网扫码传档"
	if _lan_guide_label != null:
		_lan_guide_label.text = "扫码上传 Mod 压缩包（.zip，上限 512 MiB），上传后自动安装到 Mod 目录；或在下方直连同局域网设备拉取 Mod" \
			if is_mod else \
			"扫码上传（系统相机 / Safari / Chrome）或下方直连同局域网设备；开启代理/VPN 请绕过局域网段"
	if _lan_peers_title_label != null:
		_lan_peers_title_label.text = "附近在线设备（免扫码拉取 Mod）" if is_mod else "附近在线设备（免扫码互传）"
	if _lan_back_btn != null:
		_lan_back_btn.text = "返回 Mod 管理" if _lan_return_to_mods else "关闭并返回"


func open_lan_qr_transfer(mode: String = "save") -> void:
	_build_save_transfer()
	if _reject_if_ios_picker_busy():
		return
	close_other_modals("transfer")
	_clear_pending_import()
	_lan_mode = "mod" if mode.strip_edges().to_lower() == "mod" else "save"
	_lan_return_to_mods = (_lan_mode == "mod")
	_lan_selected_peer.clear()
	_lan_selected_peer_mods.clear()
	_lan_selected_peer_code = ""
	_lan_last_peers.clear()
	_set_transfer_view("lan_qr")
	_apply_lan_mode_copy()
	if _transfer_root != null:
		_transfer_root.visible = true
	_transfer_open = true
	_start_lan_qr_session()


func close_lan_qr_view() -> void:
	_hide_virtual_keyboard()
	var return_to_mods := _lan_return_to_mods
	_lan_return_to_mods = false
	_lan_mode = "save"
	_lan_selected_peer.clear()
	_lan_selected_peer_mods.clear()
	_lan_selected_peer_code = ""
	stop_lan_upload_server()
	if return_to_mods and has_method("open_mod_manager"):
		_transfer_open = false
		_set_transfer_view("main")
		if _transfer_root != null:
			_transfer_root.visible = false
		Callable(self, "open_mod_manager").call(
			_mods_dir,
			_mods_bridge,
			_mods_safe_boot_triggered,
			_mods_safe_boot_manual,
			_transfer_save_dir,
			_transfer_session,
			_mods_in_gameplay
		)
		return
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
	if srv.has_method("SetSaveDirectory"):
		srv.call("SetSaveDirectory", _transfer_save_dir)
	var mods_dir := _resolve_lan_mods_dir()
	if srv.has_method("SetModsDirectory"):
		srv.call("SetModsDirectory", mods_dir)
	if srv.has_method("SetTransferMode"):
		srv.call("SetTransferMode", _lan_mode)
	elif srv.has_method("SetAllowLargeModUploads"):
		srv.call("SetAllowLargeModUploads", _lan_is_mod_mode())
	var external_ips_json := ""
	if _is_android_platform():
		_start_android_lan_monitor()
		var android_importer := _get_android_importer()
		if _android_plugin_can_call(android_importer, "get_lan_ipv4_list"):
			var cand_json := str(android_importer.call("get_lan_ipv4_list")).strip_edges()
			if not cand_json.is_empty() and srv.has_method("SetExternalLanCandidatesJson"):
				external_ips_json = cand_json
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
						external_ips_json = ios_ips_json
						srv.call("SetExternalLanCandidatesJson", ios_ips_json)

	var res_var: Variant = srv.call("StartServer")
	var res: Dictionary = res_var if res_var is Dictionary else {}
	var ok := bool(res.get("ok", false))
	var has_lan := bool(res.get("has_lan_ip", false))
	var err := str(res.get("error", ""))
	var err_code := str(res.get("error_code", "")).strip_edges()
	var lan_source := str(res.get("lan_source", "")).strip_edges()
	var bound_port := int(res.get("port", 0))
	_lan_current_token = str(res.get("token", "")).strip_edges()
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
		if srv.has_method("SetAllowLargeModUploads"):
			srv.call("SetAllowLargeModUploads", false)
		_stop_lan_discovery_and_client()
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
	if _lan_token_label != null:
		_lan_token_label.text = ("本机 6 位配对码：%s（其他设备免扫码直连时输入）" % _lan_current_token) if not _lan_current_token.is_empty() else ""
	_start_lan_discovery(srv, bound_port, external_ips_json)
	if not has_lan or _lan_urls.is_empty():
		_sync_lan_qr_no_ip("未检测到可用的局域网 IP（请确认设备已连接同一 Wi-Fi 后点击「重新开启」）。")
		return
	if _lan_retry_btn != null:
		_lan_retry_btn.visible = false
	_apply_selected_lan_url()
	if _transfer_status != null:
		_transfer_status.text = "服务已启动：扫码上传 Mod 压缩包（.zip，上限 512 MiB），或在下方输入对方配对码点击「查看对方 Mod」一键拉取。" \
			if _lan_is_mod_mode() else \
			"服务已启动：可扫码上传，或在下方选择同局域网在线设备输入配对码一键拉取存档。"


func _sync_lan_qr_no_ip(message: String) -> void:
	if _lan_qr_texture_rect != null:
		_lan_qr_texture_rect.texture = null
	if _lan_url_label != null:
		_lan_url_label.text = message
	if _lan_token_label != null:
		_lan_token_label.text = ""
	if _lan_nic_label != null:
		_lan_nic_label.text = "支持 Mod 压缩包 .zip（上限 512 MiB，上传后自动安装到 Mod 目录）" \
			if _lan_is_mod_mode() else \
			"支持 .sav / .rpgsave / .json / .zip（单次最多 20 个文件）"
	if _lan_copy_btn != null:
		_lan_copy_btn.disabled = true
	if _lan_switch_nic_btn != null:
		_lan_switch_nic_btn.visible = false
	if _lan_retry_btn != null:
		_lan_retry_btn.visible = true
	if _transfer_status != null:
		_transfer_status.text = message


func _start_lan_discovery(srv: Object, http_port: int, external_ips_json: String) -> void:
	_stop_lan_discovery_and_client()
	if http_port <= 0 or _LanPeerDiscovery == null:
		_refresh_lan_peers_ui([])
		return
	if _lan_peer_discovery == null:
		_lan_peer_discovery = _LanPeerDiscovery.new()
	var plat := "ios" if _is_ios_platform() else ("android" if _is_android_platform() else OS.get_name().to_lower())
	var app_ver := str(ProjectSettings.get_setting("application/config/version", "0.1.2"))
	var save_files := _SaveTransferArchive.save_transfer_files(_transfer_save_dir)
	var shareable_mods := int(srv.call("GetShareableModCount")) if (srv != null and srv.has_method("GetShareableModCount")) else 0
	if _lan_peer_discovery.has_method("SetModCount"):
		_lan_peer_discovery.call("SetModCount", shareable_mods)
	var started := bool(_lan_peer_discovery.call("Start", http_port, save_files.size(), "", plat, app_ver, external_ips_json, 48721))
	_lan_discovery_active = started
	if started and srv != null and srv.has_method("SetDeviceIdentity"):
		var dev_name := str(_lan_peer_discovery.call("GetSelfDeviceName"))
		srv.call("SetDeviceIdentity", dev_name, plat, app_ver)
	_lan_peers_last_poll_ms = 0
	_lan_last_peers_sig = ""
	_refresh_lan_peers_ui([])


func _stop_lan_discovery_and_client() -> void:
	if _lan_peer_discovery != null and _lan_peer_discovery.has_method("Stop"):
		_lan_peer_discovery.call("Stop")
	_lan_discovery_active = false
	if _lan_peer_client != null and _lan_peer_client.has_method("CancelPull"):
		_lan_peer_client.call("CancelPull")
	_lan_pull_in_flight = false
	_lan_last_peers_sig = ""


func _on_lan_rescan_pressed() -> void:
	if _lan_peer_discovery != null and _lan_discovery_active and _lan_peer_discovery.has_method("TriggerScanNow"):
		_lan_peer_discovery.call("TriggerScanNow")
		_lan_peers_last_poll_ms = 0
		if _transfer_status != null:
			_transfer_status.text = "正在重新扫描同局域网在线设备…"


static func _format_lan_mod_size(size_bytes: int) -> String:
	if size_bytes >= 1048576:
		return "%.2f MiB" % (float(size_bytes) / 1048576.0)
	if size_bytes >= 1024:
		return "%.1f KiB" % (float(size_bytes) / 1024.0)
	return "%d B" % maxi(0, size_bytes)


func _clear_selected_peer_mods_view() -> void:
	_lan_selected_peer.clear()
	_lan_selected_peer_mods.clear()
	_lan_selected_peer_code = ""
	_lan_last_peers_sig = ""
	_refresh_lan_peers_ui(_lan_last_peers)


func _render_selected_peer_mods_ui() -> void:
	if _lan_peers_box == null:
		return
	for child in _lan_peers_box.get_children():
		child.queue_free()

	var boxes := _modal_button_boxes()
	var peer_name := str(_lan_selected_peer.get("device_name", "LWSMF 设备"))
	var peer_ip := str(_lan_selected_peer.get("ip", ""))
	var peer_port := int(_lan_selected_peer.get("http_port", 0))

	var hdr := HBoxContainer.new()
	hdr.add_theme_constant_override("separation", 8)
	_lan_peers_box.add_child(hdr)

	var title_lbl := Label.new()
	title_lbl.text = "「%s」可拉取的 Mod（%d 个）" % [peer_name, _lan_selected_peer_mods.size()]
	title_lbl.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	title_lbl.vertical_alignment = VERTICAL_ALIGNMENT_CENTER
	title_lbl.add_theme_font_override("font", UiSkin.system_ui_bold_font())
	title_lbl.add_theme_font_size_override("font_size", 13)
	title_lbl.add_theme_color_override("font_color", Color(0.84, 0.94, 1.0, 1.0))
	hdr.add_child(title_lbl)

	var back_peers_btn := Button.new()
	back_peers_btn.text = "返回设备列表"
	back_peers_btn.disabled = _lan_pull_in_flight
	_style_modal_button(back_peers_btn, boxes, Vector2(114, 28), 12)
	back_peers_btn.pressed.connect(_clear_selected_peer_mods_view)
	hdr.add_child(back_peers_btn)

	if _lan_selected_peer_mods.is_empty():
		var empty_lbl := Label.new()
		empty_lbl.text = "对方 Mod 目录内暂无可分享的 .zip Mod 压缩包。"
		empty_lbl.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
		empty_lbl.add_theme_font_override("font", UiSkin.system_ui_font())
		empty_lbl.add_theme_font_size_override("font_size", 13)
		empty_lbl.add_theme_color_override("font_color", Color(0.72, 0.78, 0.86, 1.0))
		_lan_peers_box.add_child(empty_lbl)
		return

	for item in _lan_selected_peer_mods:
		if not (item is Dictionary):
			continue
		var mod_item: Dictionary = item
		var mod_name := str(mod_item.get("name", ""))
		var mod_size := int(mod_item.get("size_bytes", 0))
		var has_scripts := bool(mod_item.get("has_scripts", false))
		var tag := " [含脚本]" if has_scripts else ""

		var row := HBoxContainer.new()
		row.add_theme_constant_override("separation", 8)
		_lan_peers_box.add_child(row)

		var lbl := Label.new()
		lbl.text = "%s (%s)%s" % [mod_name, _format_lan_mod_size(mod_size), tag]
		lbl.size_flags_horizontal = Control.SIZE_EXPAND_FILL
		lbl.vertical_alignment = VERTICAL_ALIGNMENT_CENTER
		lbl.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
		lbl.add_theme_font_override("font", UiSkin.system_ui_font())
		lbl.add_theme_font_size_override("font_size", 13)
		lbl.add_theme_color_override("font_color", Color(0.92, 0.95, 1.0, 1.0))
		row.add_child(lbl)

		var install_btn := Button.new()
		install_btn.text = "拉取中…" if _lan_pull_in_flight else "拉取并安装"
		install_btn.disabled = _lan_pull_in_flight
		_style_modal_button(install_btn, boxes, Vector2(108, 30), 13)
		install_btn.pressed.connect(func() -> void: _on_lan_download_peer_mod_pressed(peer_ip, peer_port, peer_name, mod_name))
		row.add_child(install_btn)


func _refresh_lan_peers_ui(peers: Array) -> void:
	_lan_last_peers = peers.duplicate()
	if _lan_peers_box == null:
		return
	if _lan_is_mod_mode() and not _lan_selected_peer.is_empty():
		var mod_items_sig: Array = []
		for mod_item in _lan_selected_peer_mods:
			if mod_item is Dictionary:
				mod_items_sig.append([
					str(mod_item.get("name", "")),
					int(mod_item.get("size_bytes", 0)),
					bool(mod_item.get("has_scripts", false)),
				])
		var mod_sig := JSON.stringify([
			"mods",
			_lan_pull_in_flight,
			str(_lan_selected_peer.get("ip", "")),
			int(_lan_selected_peer.get("http_port", 0)),
			str(_lan_selected_peer.get("device_name", "")),
			mod_items_sig,
		])
		if mod_sig == _lan_last_peers_sig:
			return
		_lan_last_peers_sig = mod_sig
		_render_selected_peer_mods_ui()
		return
	var peer_sig_rows: Array = []
	for p in peers:
		if p is Dictionary:
			peer_sig_rows.append([
				str(p.get("device_id", "")),
				str(p.get("device_name", "")),
				str(p.get("ip", "")),
				int(p.get("http_port", 0)),
				int(p.get("save_count", 0)),
				int(p.get("mod_count", 0)),
			])
	var next_sig := JSON.stringify([_lan_mode, _lan_pull_in_flight, _lan_discovery_active, peer_sig_rows])
	if next_sig == _lan_last_peers_sig:
		return
	_lan_last_peers_sig = next_sig

	for child in _lan_peers_box.get_children():
		child.queue_free()

	if peers.is_empty():
		var empty_lbl := Label.new()
		empty_lbl.text = "正在扫描同局域网内已打开此页面的设备…（也可直接扫码上传）" if _lan_discovery_active else "局域网设备发现未运行。"
		empty_lbl.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
		empty_lbl.add_theme_font_override("font", UiSkin.system_ui_font())
		empty_lbl.add_theme_font_size_override("font_size", 13)
		empty_lbl.add_theme_color_override("font_color", Color(0.68, 0.74, 0.82, 1.0))
		_lan_peers_box.add_child(empty_lbl)
		return

	var boxes := _modal_button_boxes()
	var is_mod := _lan_is_mod_mode()
	for item in peers:
		if not (item is Dictionary):
			continue
		var peer: Dictionary = item
		var peer_name := str(peer.get("device_name", "LWSMF 设备"))
		var peer_ip := str(peer.get("ip", ""))
		var peer_port := int(peer.get("http_port", 0))
		var peer_saves := int(peer.get("save_count", 0))
		var peer_mods := int(peer.get("mod_count", 0))

		var row := HBoxContainer.new()
		row.add_theme_constant_override("separation", 8)
		_lan_peers_box.add_child(row)

		var lbl := Label.new()
		lbl.text = "%s (%s) · %d 个 Mod 包" % [peer_name, peer_ip, peer_mods] \
			if is_mod else \
			"%s (%s) · %d 个存档文件" % [peer_name, peer_ip, peer_saves]
		lbl.size_flags_horizontal = Control.SIZE_EXPAND_FILL
		lbl.vertical_alignment = VERTICAL_ALIGNMENT_CENTER
		lbl.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
		lbl.add_theme_font_override("font", UiSkin.system_ui_font())
		lbl.add_theme_font_size_override("font_size", 13)
		lbl.add_theme_color_override("font_color", Color(0.92, 0.95, 1.0, 1.0))
		row.add_child(lbl)

		var pull_btn := Button.new()
		if is_mod:
			pull_btn.text = "查询中…" if _lan_pull_in_flight else "查看对方 Mod"
			pull_btn.disabled = _lan_pull_in_flight
			_style_modal_button(pull_btn, boxes, Vector2(124, 30), 13)
			pull_btn.pressed.connect(func() -> void: _on_lan_view_peer_mods_pressed(peer_ip, peer_port, peer_name))
		else:
			pull_btn.text = "拉取中…" if _lan_pull_in_flight else "拉取对方存档"
			pull_btn.disabled = _lan_pull_in_flight
			_style_modal_button(pull_btn, boxes, Vector2(120, 30), 13)
			pull_btn.pressed.connect(func() -> void: _on_lan_pull_peer_pressed(peer_ip, peer_port, peer_name))
		row.add_child(pull_btn)


func _on_lan_view_peer_mods_pressed(peer_ip: String, peer_port: int, peer_name: String) -> void:
	if _lan_pull_in_flight:
		return
	var code := _lan_peer_code_input.text.strip_edges() if _lan_peer_code_input != null else ""
	if code.length() != 6 or not _SaveTransferArchive._is_ascii_digits(code):
		if _transfer_status != null:
			_transfer_status.text = "请先在右侧输入框填入「%s」屏幕上的 6 位数字配对码。" % peer_name
		return
	if _lan_peer_client == null and _LanPeerClient != null:
		_lan_peer_client = _LanPeerClient.new()
	if _lan_peer_client == null or not _lan_peer_client.has_method("StartFetchPeerModList"):
		if _transfer_status != null:
			_transfer_status.text = "无法初始化局域网客户端。"
		return
	_lan_selected_peer = {"ip": peer_ip, "http_port": peer_port, "device_name": peer_name}
	_lan_selected_peer_code = code
	if bool(_lan_peer_client.call("StartFetchPeerModList", peer_ip, peer_port, code)):
		_lan_pull_in_flight = true
		_lan_last_peers_sig = ""
		if _transfer_status != null:
			_transfer_status.text = "正在获取「%s」的 Mod 列表…" % peer_name
		_refresh_lan_peers_ui(_lan_last_peers)
	else:
		_lan_selected_peer.clear()
		var err_res: Variant = _lan_peer_client.call("PollPullResult")
		if err_res is Dictionary and not str(err_res.get("error", "")).is_empty() and _transfer_status != null:
			_transfer_status.text = str(err_res.get("error", ""))


func _on_lan_download_peer_mod_pressed(peer_ip: String, peer_port: int, peer_name: String, mod_name: String) -> void:
	if _lan_pull_in_flight:
		return
	var code := _lan_selected_peer_code
	if code.length() != 6:
		code = _lan_peer_code_input.text.strip_edges() if _lan_peer_code_input != null else ""
	if code.length() != 6 or not _SaveTransferArchive._is_ascii_digits(code):
		if _transfer_status != null:
			_transfer_status.text = "请输入对方屏幕上的 6 位数字配对码。"
		return
	if _lan_peer_client == null and _LanPeerClient != null:
		_lan_peer_client = _LanPeerClient.new()
	if _lan_peer_client == null or not _lan_peer_client.has_method("StartDownloadPeerMod"):
		if _transfer_status != null:
			_transfer_status.text = "无法初始化局域网客户端。"
		return
	var dest_dir := _lan_staging_root_override.path_join("mod_pull") if not _lan_staging_root_override.is_empty() else ""
	if bool(_lan_peer_client.call("StartDownloadPeerMod", peer_ip, peer_port, code, mod_name, dest_dir)):
		_lan_pull_in_flight = true
		_lan_last_peers_sig = ""
		if _transfer_status != null:
			_transfer_status.text = "正在从「%s」拉取 Mod「%s」…" % [peer_name, mod_name]
		_render_selected_peer_mods_ui()
	else:
		var err_res: Variant = _lan_peer_client.call("PollPullResult")
		if err_res is Dictionary and not str(err_res.get("error", "")).is_empty() and _transfer_status != null:
			_transfer_status.text = str(err_res.get("error", ""))


func _on_lan_pull_peer_pressed(peer_ip: String, peer_port: int, peer_name: String) -> void:
	if _lan_pull_in_flight:
		return
	var code := _lan_peer_code_input.text.strip_edges() if _lan_peer_code_input != null else ""
	if code.length() != 6 or not _SaveTransferArchive._is_ascii_digits(code):
		if _transfer_status != null:
			_transfer_status.text = "请先在右侧输入框填入「%s」屏幕上的 6 位数字配对码。" % peer_name
		return
	if _lan_peer_client == null and _LanPeerClient != null:
		_lan_peer_client = _LanPeerClient.new()
	if _lan_peer_client == null or not _lan_peer_client.has_method("StartPullFromPeer"):
		if _transfer_status != null:
			_transfer_status.text = "无法初始化局域网客户端。"
		return
	if bool(_lan_peer_client.call("StartPullFromPeer", peer_ip, peer_port, code, _lan_staging_root_override)):
		_lan_pull_in_flight = true
		_lan_last_peers_sig = ""
		if _transfer_status != null:
			_transfer_status.text = "正在连接「%s」并拉取存档…" % peer_name
		if _lan_peer_discovery != null and _lan_discovery_active:
			var cur_peers: Variant = _lan_peer_discovery.call("GetPeers")
			if cur_peers is Array:
				_refresh_lan_peers_ui(cur_peers)
	else:
		var err_res: Variant = _lan_peer_client.call("PollPullResult")
		if err_res is Dictionary and not str(err_res.get("error", "")).is_empty() and _transfer_status != null:
			_transfer_status.text = str(err_res.get("error", ""))


func _apply_selected_lan_url() -> void:
	if _lan_urls.is_empty():
		_sync_lan_qr_no_ip("未检测到可用的局域网 IP。")
		return
	_lan_url_index = clampi(_lan_url_index, 0, _lan_urls.size() - 1)
	var cur_url := _lan_urls[_lan_url_index]
	var cur_host := _extract_url_host(cur_url)
	var source_tag := str(_lan_ip_labels.get(cur_host, ""))
	if _lan_qr_texture_rect != null:
		_lan_qr_texture_rect.texture = _QrCodeGenerator.create_texture(cur_url, 1, 4)
	if _lan_url_label != null:
		_lan_url_label.text = cur_url + (("  " + source_tag) if not source_tag.is_empty() else "")
	if _lan_nic_label != null:
		var fmt_hint := "支持 Mod 压缩包 .zip（上限 512 MiB，5 分钟无操作自动关闭）" \
			if _lan_is_mod_mode() else \
			"支持 .sav / .rpgsave / .json / .zip（5 分钟无操作自动关闭）"
		if _lan_urls.size() > 1:
			_lan_nic_label.text = "检测到 %d 个局域网地址（当前 %d/%d%s），若扫码无法访问请点击「切换网卡」" % [_lan_urls.size(), _lan_url_index + 1, _lan_urls.size(), source_tag]
		elif not source_tag.is_empty():
			_lan_nic_label.text = "当前通道：%s · %s" % [source_tag.trim_prefix("（").trim_suffix("）"), fmt_hint]
		else:
			_lan_nic_label.text = fmt_hint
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
	_stop_lan_discovery_and_client()
	_stop_android_lan_monitor()
	if _lan_server != null and _lan_server_active and _lan_server.has_method("StopServer"):
		_lan_server.call("StopServer")
	if _lan_server != null and _lan_server.has_method("SetAllowLargeModUploads"):
		_lan_server.call("SetAllowLargeModUploads", false)
	_lan_server_active = false
	_lan_current_token = ""
	_lan_urls = PackedStringArray()
	_lan_url_index = 0
	_lan_ip_labels.clear()
	if _lan_qr_texture_rect != null:
		_lan_qr_texture_rect.texture = null
	if _lan_token_label != null:
		_lan_token_label.text = ""
	if _lan_copy_btn != null:
		_lan_copy_btn.disabled = true
	if _lan_switch_nic_btn != null:
		_lan_switch_nic_btn.visible = false
	if _lan_retry_btn != null:
		_lan_retry_btn.visible = (_transfer_view == "lan_qr")
	_refresh_lan_peers_ui([])
	if not reason_status.is_empty():
		if _lan_url_label != null and _transfer_view == "lan_qr":
			_lan_url_label.text = "服务已停止"
		if _transfer_status != null:
			_transfer_status.text = reason_status


func poll_lan_upload_server() -> void:
	if not is_inside_tree():
		return
	if _lan_peer_client != null and _lan_peer_client.has_method("PollPullResult"):
		var pull_var: Variant = _lan_peer_client.call("PollPullResult")
		if pull_var is Dictionary and not (pull_var as Dictionary).is_empty():
			var pull_res: Dictionary = pull_var
			_lan_pull_in_flight = false
			var pull_kind := str(pull_res.get("kind", "save"))
			if pull_kind == "mod_list":
				if bool(pull_res.get("ok", false)):
					var parsed_mods: Variant = JSON.parse_string(str(pull_res.get("mods_json", "")))
					if parsed_mods is Dictionary:
						var mods_arr: Variant = (parsed_mods as Dictionary).get("mods", [])
						_lan_selected_peer_mods = (mods_arr as Array).duplicate() if mods_arr is Array else []
						var resolved_name := str((parsed_mods as Dictionary).get("device_name", "")).strip_edges()
						if not resolved_name.is_empty():
							_lan_selected_peer["device_name"] = resolved_name
						_lan_last_peers_sig = ""
						_render_selected_peer_mods_ui()
						if _transfer_status != null:
							_transfer_status.text = "已获取对方 Mod 列表（%d 个），点击「拉取并安装」即可导入。" % _lan_selected_peer_mods.size()
					else:
						_lan_selected_peer.clear()
						_lan_last_peers_sig = ""
						if _transfer_status != null:
							_transfer_status.text = "对方返回的 Mod 列表解析失败。"
						_refresh_lan_peers_ui(_lan_last_peers)
				else:
					_lan_selected_peer.clear()
					_lan_last_peers_sig = ""
					if _transfer_status != null:
						_transfer_status.text = str(pull_res.get("error", "获取对方 Mod 列表失败"))
					_refresh_lan_peers_ui(_lan_last_peers)
				return
			elif pull_kind == "mod_download":
				if bool(pull_res.get("ok", false)):
					var dl_path := str(pull_res.get("downloaded_path", ""))
					var dl_name := str(pull_res.get("mod_name", ""))
					var was_open := _transfer_open
					stop_lan_upload_server()
					_lan_return_to_mods = false
					_lan_mode = "save"
					_lan_selected_peer.clear()
					_lan_selected_peer_mods.clear()
					if not was_open:
						if FileAccess.file_exists(dl_path):
							DirAccess.remove_absolute(dl_path)
						show_toast("已取消拉取 Mod（窗口已关闭）")
						return
					_transfer_open = false
					_set_transfer_view("main")
					if _transfer_root != null:
						_transfer_root.visible = false
					if has_method("open_mod_manager"):
						Callable(self, "open_mod_manager").call(
							_mods_dir, _mods_bridge, _mods_safe_boot_triggered, _mods_safe_boot_manual,
							_transfer_save_dir, _transfer_session, _mods_in_gameplay
						)
					if has_method("_import_downloaded_mod_zip"):
						Callable(self, "_import_downloaded_mod_zip").call(dl_path, dl_name)
					elif FileAccess.file_exists(dl_path):
						DirAccess.remove_absolute(dl_path)
				else:
					if _transfer_status != null:
						_transfer_status.text = str(pull_res.get("error", "拉取对方 Mod 失败"))
					_lan_last_peers_sig = ""
					_render_selected_peer_mods_ui()
				return
			if bool(pull_res.get("ok", false)):
				var pull_batch_json := str(pull_res.get("batch_json", ""))
				var was_transfer_open := _transfer_open
				stop_lan_upload_server()
				if not was_transfer_open:
					show_toast("已取消导入拉取的存档（窗口已关闭）")
					return
				var parsed_pull: Variant = JSON.parse_string(pull_batch_json)
				if parsed_pull is Dictionary:
					Callable(self, "present_import_batch").call(parsed_pull)
				else:
					_set_transfer_view("main")
					if _transfer_status != null:
						_transfer_status.text = "拉取对方存档成功，但批次解析失败。"
				return
			else:
				if _transfer_status != null:
					_transfer_status.text = str(pull_res.get("error", "拉取对方存档失败"))
				_lan_last_peers_sig = ""
	if _lan_discovery_active and _lan_peer_discovery != null and _transfer_view == "lan_qr":
		var now_ms := Time.get_ticks_msec()
		if _lan_peers_last_poll_ms == 0 or now_ms - _lan_peers_last_poll_ms >= 800:
			_lan_peers_last_poll_ms = now_ms
			var peers_var: Variant = _lan_peer_discovery.call("GetPeers")
			if peers_var is Array:
				_refresh_lan_peers_ui(peers_var)
	if not _lan_server_active or _lan_server == null:
		return
	var batch_json := str(_lan_server.call("PollLatestBatchJson")) if _lan_server.has_method("PollLatestBatchJson") else ""
	if not batch_json.is_empty():
		var was_mod_mode := _lan_is_mod_mode()
		var was_open := _transfer_open
		stop_lan_upload_server()
		if not was_open:
			show_toast("收到局域网上传，但窗口已关闭，请重新打开后再传。")
			return
		var parsed: Variant = JSON.parse_string(batch_json)
		if parsed is Dictionary:
			if was_mod_mode and has_method("present_mod_import_batch"):
				_lan_return_to_mods = false
				_lan_mode = "save"
				_transfer_open = false
				_set_transfer_view("main")
				if _transfer_root != null:
					_transfer_root.visible = false
				if has_method("open_mod_manager"):
					Callable(self, "open_mod_manager").call(
						_mods_dir, _mods_bridge, _mods_safe_boot_triggered, _mods_safe_boot_manual,
						_transfer_save_dir, _transfer_session, _mods_in_gameplay
					)
				Callable(self, "present_mod_import_batch").call(parsed)
			else:
				Callable(self, "present_import_batch").call(parsed)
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
	if _transfer_save_dir.strip_edges().is_empty():
		_transfer_list.text = "存档目录：未设置\n现有文件 (0)：（空）"
		return
	var files := _SaveTransferArchive.save_transfer_files(_transfer_save_dir)
	var file_line := "、".join(files) if not files.is_empty() else "（空）"
	_transfer_list.text = "存档目录：%s\n现有文件 (%d)：%s" % [_display_safe_path(_transfer_save_dir), files.size(), file_line]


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
		for name in _SaveTransferArchive.save_transfer_files(_transfer_save_dir):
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
		_SaveTransferArchive.unregister_active_transfer_path(_ios_export_temp_dir)
		_SaveTransferArchive.remove_dir_recursive(_ios_export_temp_dir)
		_ios_export_temp_dir = ""


func is_ios_picker_active() -> bool:
	return not _ios_picker_mode.is_empty()


func _reject_if_ios_picker_busy(target_panel: String = "") -> bool:
	if _ios_picker_mode == "abandoned":
		poll_ios_file_picker()
	if _ios_picker_mode.is_empty():
		return false
	var msg := "请先完成或取消当前系统文件选择。"
	var use_mods := target_panel == "mods" or (target_panel.is_empty() and _mods_open and not _transfer_open)
	if use_mods and _mods_status_label != null:
		_mods_status_label.text = msg
	elif _transfer_status != null:
		_transfer_status.text = msg
	return true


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
	var raw_err := str(res.get("error", "")).strip_edges()
	if raw_err.is_empty() and status != 0 and status != 1:
		raw_err = _read_ios_picker_error(_ios_picker, "")
		if raw_err == "原生桥接不可用":
			raw_err = ""
	var safe_err := _CrashFlightRecorder.redact_text(raw_err) if not raw_err.is_empty() else ""
	if mode == "import":
		if status == 0 and not path.is_empty():
			if _transfer_open:
				Callable(self, "_on_transfer_file_selected").call(path)
			elif _is_ios_import_temp_path(path):
				_cleanup_temp_import_file(path)
		elif status == 1:
			if _transfer_status != null:
				_transfer_status.text = "已取消选择导入文件。"
		else:
			if _transfer_status != null:
				_transfer_status.text = ("无法从“文件”应用读取所选存档（%s）。" % safe_err) \
					if not safe_err.is_empty() else "无法从“文件”应用读取所选存档。"
	elif mode == "import_mod":
		if status == 0 and not path.is_empty():
			if _mods_open:
				Callable(self, "_on_mod_zip_file_selected").call(path)
			elif _is_ios_import_temp_path(path):
				_cleanup_temp_import_file(path)
		elif status == 1:
			if _mods_status_label != null:
				_mods_status_label.text = "已取消选择 Mod 文件。"
		else:
			if _mods_status_label != null:
				_mods_status_label.text = ("无法从“文件”应用读取所选 Mod（%s）。" % safe_err) \
					if not safe_err.is_empty() else "无法从“文件”应用读取所选 Mod。"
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
	elif mode == "export_diagnostics":
		if status == 0:
			show_toast("诊断日志已通过系统“文件”导出")
		elif status != 1:
			show_toast("诊断日志已复制到剪贴板")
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
	if _file_dialog_mode == "import_mod_zip":
		if _mods_open and status and not selected_paths.is_empty():
			Callable(self, "_on_mod_zip_file_selected").call(selected_paths[0])
		return
	if not _transfer_open:
		return
	if status and not selected_paths.is_empty():
		Callable(self, "_on_transfer_file_selected").call(selected_paths[0])


## Fallback FileDialog has no per-platform result callback, so route by the recorded mode.
func _on_file_dialog_file_selected(path: String) -> void:
	if _file_dialog_mode == "import_mod_zip":
		if _mods_open and not path.is_empty():
			Callable(self, "_on_mod_zip_file_selected").call(path)
		return
	Callable(self, "_on_transfer_file_selected").call(path)


## iOS has no save-file dialog, so materialize the export locally and hand it to the system picker.
func _export_via_ios_picker(mode: String, default_name: String) -> bool:
	if _reject_if_ios_picker_busy():
		return false
	var ios_picker := _ensure_ios_picker()
	if ios_picker == null:
		if _transfer_status != null:
			_transfer_status.text = "无法打开系统“文件”应用进行导出（%s）" % _read_ios_picker_error(null, _ios_picker_last_error)
		return false
	_cleanup_ios_export_temp()
	var temp_dir := ProjectSettings.globalize_path("user://cache/transfer/ios_export_%d" % Time.get_ticks_usec())
	DirAccess.make_dir_recursive_absolute(temp_dir)
	var temp_path := temp_dir.path_join(default_name)
	var export_ok := bool(Callable(self, "_execute_single_export").call(_export_slot, _export_format_id, temp_path, false)) \
		if mode == "export_wizard_single" \
		else bool(Callable(self, "_execute_all_export").call(_export_format_id, temp_path, false))
	if not export_ok or not FileAccess.file_exists(temp_path):
		_SaveTransferArchive.remove_dir_recursive(temp_dir)
		if _transfer_status != null:
			_transfer_status.text = "导出失败：未能生成待导出文件。"
		return false
	if bool(ios_picker.call("ExportFile", temp_path, default_name)):
		_ios_picker_mode = "export"
		_ios_export_temp_dir = temp_dir
		_SaveTransferArchive.register_active_transfer_path(temp_dir)
		if _transfer_status != null:
			_transfer_status.text = "请在“文件”应用中选择导出保存位置..."
		return true
	_SaveTransferArchive.remove_dir_recursive(temp_dir)
	if _transfer_status != null:
		_transfer_status.text = "无法打开系统“文件”应用进行导出（%s）" % _read_ios_picker_error(ios_picker, "调用系统导出选择器失败")
	return false


func _open_file_dialog(mode: String, filters: PackedStringArray, default_name: String = "") -> void:
	_file_dialog_mode = mode
	var is_save := mode.begins_with("export_")
	if _is_ios_platform():
		if is_save:
			_export_via_ios_picker(mode, default_name)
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
				_pending_picker_owner = "transfer"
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
		var title := "导出存档" if is_save else ("选择 Mod 压缩包 (.zip)" if mode == "import_mod_zip" else "选择存档文件")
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
		_file_dialog.file_selected.connect(Callable(self, "_on_file_dialog_file_selected"))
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
		PackedStringArray(["*.sav, *.rpgsave, *.json, *.wsv, *.txt, *.zip ; 存档文件 (*.sav, *.rpgsave, *.json, *.wsv, *.txt, *.zip)"])
	)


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
		_SaveTransferArchive.unregister_active_transfer_path(_android_export_temp_dir)
		_SaveTransferArchive.remove_dir_recursive(_android_export_temp_dir)
		_android_export_temp_dir = ""


func _retire_active_android_export(token: int) -> void:
	if not _android_export_temp_dir.is_empty():
		var dir_path := _android_export_temp_dir
		_android_retired_export_dirs.append(dir_path)
		_android_retired_export_tokens.append({"token": token, "dir": dir_path})
		_android_export_temp_dir = ""
	_set_android_export_state(false, "save", 0)


func _cleanup_retired_android_export_dirs() -> void:
	_android_retired_export_tokens.clear()
	while not _android_retired_export_dirs.is_empty():
		var dir_path: String = _android_retired_export_dirs.pop_front()
		if not dir_path.is_empty():
			_SaveTransferArchive.unregister_active_transfer_path(dir_path)
			_SaveTransferArchive.remove_dir_recursive(dir_path)


func _pop_retired_android_export_dir(expected_token: int = -1) -> String:
	if expected_token >= 0:
		for i in range(_android_retired_export_tokens.size()):
			var entry: Dictionary = _android_retired_export_tokens[i]
			if int(entry.get("token", -1)) == expected_token:
				var match_dir := str(entry.get("dir", ""))
				_android_retired_export_tokens.remove_at(i)
				var dir_idx := _android_retired_export_dirs.find(match_dir)
				if dir_idx >= 0:
					_android_retired_export_dirs.remove_at(dir_idx)
				return match_dir
		return ""
	if not _android_retired_export_tokens.is_empty():
		var oldest: Dictionary = _android_retired_export_tokens.pop_front()
		var old_dir := str(oldest.get("dir", ""))
		var old_idx := _android_retired_export_dirs.find(old_dir)
		if old_idx >= 0:
			_android_retired_export_dirs.remove_at(old_idx)
		return old_dir
	if not _android_retired_export_dirs.is_empty():
		return _android_retired_export_dirs.pop_front()
	return ""


func _reject_if_android_export_busy() -> bool:
	if not bool(_android_export_state_snapshot().get("in_flight", false)):
		return false
	if _transfer_status != null:
		_transfer_status.text = "正在导出存档，请等待当前导出完成..."
	return true


func _android_plugin_supports_tokenized_export(importer: Object, method_name: String) -> bool:
	return _android_plugin_can_call(importer, method_name) \
		and _android_plugin_can_connect(importer, "save_exported_with_token") \
		and _android_plugin_can_connect(importer, "save_export_failed_with_token")


func _connect_android_export_signals(importer: Object) -> void:
	if importer == null or not is_instance_valid(importer):
		return
	if _android_plugin_can_connect(importer, "save_exported_with_token"):
		var cb_tok_ok := Callable(self, "_on_android_save_exported_with_token")
		if not importer.is_connected("save_exported_with_token", cb_tok_ok):
			importer.connect("save_exported_with_token", cb_tok_ok)
	if _android_plugin_can_connect(importer, "save_export_failed_with_token"):
		var cb_tok_fail := Callable(self, "_on_android_save_export_failed_with_token")
		if not importer.is_connected("save_export_failed_with_token", cb_tok_fail):
			importer.connect("save_export_failed_with_token", cb_tok_fail)
	if _android_plugin_can_connect(importer, "save_exported"):
		var cb_ok := Callable(self, "_on_android_save_exported")
		if not importer.is_connected("save_exported", cb_ok):
			importer.connect("save_exported", cb_ok)
	if _android_plugin_can_connect(importer, "save_export_failed"):
		var cb_fail := Callable(self, "_on_android_save_export_failed")
		if not importer.is_connected("save_export_failed", cb_fail):
			importer.connect("save_export_failed", cb_fail)
	if _android_plugin_can_connect(importer, "import_failed"):
		var cb_imp_fail := Callable(self, "_on_android_import_failed")
		if not importer.is_connected("import_failed", cb_imp_fail):
			importer.connect("import_failed", cb_imp_fail)


func _on_android_import_failed(reason: String) -> void:
	var safe_reason := _CrashFlightRecorder.redact_text(reason.strip_edges())
	if safe_reason.is_empty():
		safe_reason = "所选文件未通过安全校验"
	var owner := _pending_picker_owner
	_pending_picker_owner = ""
	if owner == "mods" or _mods_open:
		_mods_picker_active = false
		if _mods_status_label != null:
			_mods_status_label.text = "导入 Mod 失败：%s" % safe_reason
		show_toast("导入 Mod 失败")
	elif _transfer_status != null:
		_transfer_status.text = "导入文件失败：%s" % safe_reason
		show_toast("导入失败")


func _disconnect_android_export_signals() -> void:
	var importers: Array = []
	if _android_importer_override != null and is_instance_valid(_android_importer_override):
		importers.append(_android_importer_override)
	if Engine.has_singleton("LwsmfAndroidImporter"):
		var singleton := Engine.get_singleton("LwsmfAndroidImporter")
		if singleton != null and is_instance_valid(singleton):
			importers.append(singleton)
	for importer in importers:
		if _android_plugin_can_connect(importer, "save_exported_with_token"):
			var cb_tok_ok := Callable(self, "_on_android_save_exported_with_token")
			if importer.is_connected("save_exported_with_token", cb_tok_ok):
				importer.disconnect("save_exported_with_token", cb_tok_ok)
		if _android_plugin_can_connect(importer, "save_export_failed_with_token"):
			var cb_tok_fail := Callable(self, "_on_android_save_export_failed_with_token")
			if importer.is_connected("save_export_failed_with_token", cb_tok_fail):
				importer.disconnect("save_export_failed_with_token", cb_tok_fail)
		if _android_plugin_can_connect(importer, "save_exported"):
			var cb_ok := Callable(self, "_on_android_save_exported")
			if importer.is_connected("save_exported", cb_ok):
				importer.disconnect("save_exported", cb_ok)
		if _android_plugin_can_connect(importer, "save_export_failed"):
			var cb_fail := Callable(self, "_on_android_save_export_failed")
			if importer.is_connected("save_export_failed", cb_fail):
				importer.disconnect("save_export_failed", cb_fail)
		if _android_plugin_can_connect(importer, "import_failed"):
			var cb_imp_fail := Callable(self, "_on_android_import_failed")
			if importer.is_connected("import_failed", cb_imp_fail):
				importer.disconnect("import_failed", cb_imp_fail)


func _next_android_export_token() -> int:
	_android_export_state_mutex.lock()
	_android_export_seq += 1
	var token := _android_export_seq
	_android_export_state_mutex.unlock()
	return token


func _set_android_export_state(in_flight: bool, kind: String = "", token: int = -1) -> void:
	_android_export_state_mutex.lock()
	_android_export_in_flight = in_flight
	if token >= 0:
		_android_export_token = token
	elif not in_flight:
		_android_export_token = 0
	if not kind.is_empty():
		_android_export_kind = kind
	elif not in_flight:
		_android_export_kind = "save"
	_android_export_state_mutex.unlock()


func _android_export_state_snapshot() -> Dictionary:
	_android_export_state_mutex.lock()
	var snapshot := {
		"in_flight": _android_export_in_flight,
		"kind": _android_export_kind,
		"token": _android_export_token,
	}
	_android_export_state_mutex.unlock()
	return snapshot


func _prepare_android_export_temp_file(format_id: String, default_name: String, export_token: int = -1) -> String:
	_cleanup_android_export_temp()
	var seq := export_token if export_token > 0 else _next_android_export_token()
	var temp_dir := ProjectSettings.globalize_path("user://cache/transfer/android_export_%d_%d" % [Time.get_ticks_usec(), seq])
	DirAccess.make_dir_recursive_absolute(temp_dir)
	var temp_path := temp_dir.path_join(default_name)
	var export_ok := bool(Callable(self, "_execute_single_export").call(_export_slot, format_id, temp_path, false)) \
		if _export_scope == "single" \
		else bool(Callable(self, "_execute_all_export").call(format_id, temp_path, false))
	if not export_ok or not FileAccess.file_exists(temp_path):
		_SaveTransferArchive.remove_dir_recursive(temp_dir)
		if export_ok and _transfer_status != null:
			_transfer_status.text = "导出失败：未能生成待导出文件。"
		return ""
	_android_export_temp_dir = temp_dir
	_SaveTransferArchive.register_active_transfer_path(temp_dir)
	return temp_path


func _execute_android_sharesheet_export() -> void:
	if _reject_if_android_export_busy():
		return
	var android_importer := _get_android_importer()
	var use_tokenized := _android_plugin_supports_tokenized_export(android_importer, "export_via_sharesheet_with_token")
	if not use_tokenized and not _android_plugin_can_call(android_importer, "export_via_sharesheet"):
		if _transfer_status != null:
			_transfer_status.text = "当前未启用完整导出插件，请改用「保存到手机目录」或「局域网扫码传档」。"
		return
	_connect_android_export_signals(android_importer)
	var default_name := _pending_android_export_name
	var token := _next_android_export_token()
	var temp_path := _prepare_android_export_temp_file(_export_format_id, default_name, token)
	if temp_path.is_empty():
		return
	_set_android_export_state(true, "save", token)
	var dispatched := bool(android_importer.call("export_via_sharesheet_with_token", temp_path, default_name, "分享存档：%s" % default_name, token)) \
		if use_tokenized \
		else bool(android_importer.call("export_via_sharesheet", temp_path, default_name, "分享存档：%s" % default_name))
	if dispatched:
		if _transfer_status != null:
			_transfer_status.text = "正在调起系统分享面板..."
	else:
		_set_android_export_state(false, "save", 0)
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
	var use_tokenized := _android_plugin_supports_tokenized_export(android_importer, "export_to_local_storage_with_token")
	if use_tokenized or _android_plugin_can_call(android_importer, "export_to_local_storage"):
		_connect_android_export_signals(android_importer)
		var token := _next_android_export_token()
		var temp_path := _prepare_android_export_temp_file(_export_format_id, default_name, token)
		if temp_path.is_empty():
			return
		_set_android_export_state(true, "save", token)
		var dispatched := bool(android_importer.call("export_to_local_storage_with_token", temp_path, default_name, token)) \
			if use_tokenized \
			else bool(android_importer.call("export_to_local_storage", temp_path, default_name))
		if dispatched:
			if _transfer_status != null:
				_transfer_status.text = "请在系统文件管理器中选择保存目录..."
		else:
			_set_android_export_state(false, "save", 0)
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
		Callable(self, "_execute_single_export").call(_export_slot, _export_format_id, dest)
	else:
		Callable(self, "_execute_all_export").call(_export_format_id, dest)


## Share a generated local file (e.g., diagnostics report) via Android Share Sheet or iOS Document Picker.
func share_exported_file(source_path: String, display_name: String, chooser_title: String = "导出诊断日志", export_kind: String = "diagnostics") -> bool:
	_share_export_mutex.lock()
	var ok := _share_exported_file_locked(source_path, display_name, chooser_title, export_kind)
	_share_export_mutex.unlock()
	return ok


func _share_exported_file_locked(source_path: String, display_name: String, chooser_title: String, export_kind: String) -> bool:
	if source_path.is_empty() or not FileAccess.file_exists(source_path):
		return false
	if DisplayServer.get_name() == "headless" and _android_importer_override == null and _ios_picker == null:
		return false
	if _is_android_platform():
		if _reject_if_android_export_busy():
			return false
		var android_importer := _get_android_importer()
		var use_tokenized := _android_plugin_supports_tokenized_export(android_importer, "export_via_sharesheet_with_token")
		if not use_tokenized and not _android_plugin_can_call(android_importer, "export_via_sharesheet"):
			return false
		_connect_android_export_signals(android_importer)
		var token := _next_android_export_token()
		_set_android_export_state(true, export_kind, token)
		var dispatched := bool(android_importer.call("export_via_sharesheet_with_token", source_path, display_name, chooser_title, token)) \
			if use_tokenized \
			else bool(android_importer.call("export_via_sharesheet", source_path, display_name, chooser_title))
		if dispatched:
			return true
		_set_android_export_state(false, "save", 0)
		return false
	if _is_ios_platform():
		if _reject_if_ios_picker_busy():
			return false
		var picker := _ensure_ios_picker()
		if picker == null or not picker.has_method("ExportFile"):
			return false
		if bool(picker.call("ExportFile", source_path, display_name)):
			_ios_picker_mode = "export_" + export_kind
			return true
	return false


func _on_android_save_exported(detail: String) -> void:
	_handle_android_export_callback(true, detail, -1)


func _on_android_save_export_failed(reason: String) -> void:
	_handle_android_export_callback(false, reason, -1)


func _on_android_save_exported_with_token(detail: String, token: int) -> void:
	_handle_android_export_callback(true, detail, token)


func _on_android_save_export_failed_with_token(reason: String, token: int) -> void:
	_handle_android_export_callback(false, reason, token)


func _on_android_save_exported_for_token(token: int, detail: String) -> void:
	_handle_android_export_callback(true, detail, token)


func _on_android_save_export_failed_for_token(token: int, reason: String) -> void:
	_handle_android_export_callback(false, reason, token)


func _handle_android_export_callback(succeeded: bool, message: String, callback_token: int) -> void:
	var snapshot := _android_export_state_snapshot()
	var active_in_flight := bool(snapshot.get("in_flight", false))
	var active_token := int(snapshot.get("token", 0))
	if callback_token > 0 and callback_token != active_token:
		var stale_dir := _pop_retired_android_export_dir(callback_token)
		if not stale_dir.is_empty():
			_SaveTransferArchive.unregister_active_transfer_path(stale_dir)
			_SaveTransferArchive.remove_dir_recursive(stale_dir)
		return
	if callback_token < 0 and (not _android_retired_export_tokens.is_empty() or not _android_retired_export_dirs.is_empty()):
		if active_in_flight and not _android_export_temp_dir.is_empty():
			var retired_dir := _pop_retired_android_export_dir(-1)
			if not retired_dir.is_empty():
				_SaveTransferArchive.unregister_active_transfer_path(retired_dir)
				_SaveTransferArchive.remove_dir_recursive(retired_dir)
			return
	var kind := str(snapshot.get("kind", "save"))
	_set_android_export_state(false, "save", 0)
	_cleanup_android_export_temp()
	_cleanup_retired_android_export_dirs()
	if kind == "diagnostics":
		show_toast("诊断日志已调起系统分享" if succeeded else "诊断日志已复制到剪贴板")
		return
	if not _transfer_open:
		return
	if succeeded:
		_set_transfer_view("main")
		if _transfer_status != null:
			var clean_detail := message.strip_edges()
			_transfer_status.text = "导出成功：%s" % clean_detail if not clean_detail.is_empty() else "存档导出成功。"
		show_toast("存档导出成功")
	elif _transfer_status != null:
		var clean_reason := message.strip_edges()
		_transfer_status.text = "导出未完成：%s" % clean_reason if not clean_reason.is_empty() else "导出失败，请重试或使用「局域网扫码传档」。"



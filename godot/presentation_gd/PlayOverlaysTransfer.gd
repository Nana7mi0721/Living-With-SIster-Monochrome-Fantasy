class_name PlayOverlaysTransfer
extends "res://presentation_gd/PlayOverlaysBase.gd"

const _CrashFlightRecorder := preload("res://presentation_gd/CrashFlightRecorder.gd")
const _Scripts := preload("res://presentation_gd/DeferredScripts.gd")

var _lan_transfer_helper: RefCounted
var _native_file_picker_helper: RefCounted


func _lan_helper() -> RefCounted:
	if _lan_transfer_helper == null:
		_lan_transfer_helper = _Scripts.lan_transfer_panel_helper.new(self)
	return _lan_transfer_helper


func _native_picker_helper() -> RefCounted:
	if _native_file_picker_helper == null:
		_native_file_picker_helper = _Scripts.native_file_picker_helper.new(self)
	return _native_file_picker_helper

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
		var host := get_parent()
		if host != null and host.has_method("open_mod_manager"):
			host.call("open_mod_manager")
			return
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
	_reset_touch_scroll()
	if _lan_transfer_helper != null:
		stop_lan_upload_server()
	if _native_file_picker_helper != null:
		_disconnect_android_export_signals()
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
	_lan_helper().on_lan_peer_code_changed(new_text)

func _on_lan_peer_code_submitted(submitted_text: String) -> void:
	_lan_helper().on_lan_peer_code_submitted(submitted_text)

func _apply_lan_mode_copy() -> void:
	_lan_helper().apply_lan_mode_copy()

func open_lan_qr_transfer(mode: String = "save") -> void:
	_lan_helper().open_lan_qr_transfer(mode)

func close_lan_qr_view() -> void:
	_lan_helper().close_lan_qr_view()

func _ensure_lan_server() -> Object:
	return _lan_helper().ensure_lan_server()

func _get_ios_lan_bridge() -> Object:
	return _lan_helper().get_ios_lan_bridge()

func _start_android_lan_monitor() -> void:
	_lan_helper().start_android_lan_monitor()

func _stop_android_lan_monitor() -> void:
	_lan_helper().stop_android_lan_monitor()

static func _extract_url_host(url: String) -> String:
	return _Scripts.lan_transfer_panel_helper.extract_url_host(url)

func _start_lan_qr_session() -> void:
	_lan_helper().start_lan_qr_session()

func _sync_lan_qr_no_ip(message: String) -> void:
	_lan_helper().sync_lan_qr_no_ip(message)

func _start_lan_discovery(srv: Object, http_port: int, external_ips_json: String) -> void:
	_lan_helper().start_lan_discovery(srv, http_port, external_ips_json)

func _stop_lan_discovery_and_client() -> void:
	_lan_helper().stop_lan_discovery_and_client()

func _on_lan_rescan_pressed() -> void:
	_lan_helper().on_lan_rescan_pressed()

static func _format_lan_mod_size(size_bytes: int) -> String:
	return _Scripts.lan_transfer_panel_helper.format_lan_mod_size(size_bytes)

func _clear_selected_peer_mods_view() -> void:
	_lan_helper().clear_selected_peer_mods_view()

func _render_selected_peer_mods_ui() -> void:
	_lan_helper().render_selected_peer_mods_ui()

func _refresh_lan_peers_ui(peers: Array) -> void:
	_lan_helper().refresh_lan_peers_ui(peers)

func _on_lan_view_peer_mods_pressed(peer_ip: String, peer_port: int, peer_name: String) -> void:
	_lan_helper().on_lan_view_peer_mods_pressed(peer_ip, peer_port, peer_name)

func _on_lan_download_peer_mod_pressed(peer_ip: String, peer_port: int, peer_name: String, mod_name: String) -> void:
	_lan_helper().on_lan_download_peer_mod_pressed(peer_ip, peer_port, peer_name, mod_name)

func _on_lan_pull_peer_pressed(peer_ip: String, peer_port: int, peer_name: String) -> void:
	_lan_helper().on_lan_pull_peer_pressed(peer_ip, peer_port, peer_name)

func _apply_selected_lan_url() -> void:
	_lan_helper().apply_selected_lan_url()

func _cycle_lan_url() -> void:
	_lan_helper().cycle_lan_url()

func _copy_lan_url() -> void:
	_lan_helper().copy_lan_url()

func stop_lan_upload_server(reason_status: String = "") -> void:
	_lan_helper().stop_lan_upload_server(reason_status)

func poll_lan_upload_server() -> void:
	if _lan_server_active or _lan_discovery_active or _lan_peer_client != null:
		_lan_helper().poll_lan_upload_server()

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
	return _Scripts.native_file_picker_helper.is_ios_import_temp_path(file_path)

static func _cleanup_temp_import_file(file_path: String) -> void:
	_Scripts.native_file_picker_helper.cleanup_temp_import_file(file_path)

func _cleanup_ios_export_temp() -> void:
	_native_picker_helper().cleanup_ios_export_temp()

func is_ios_picker_active() -> bool:
	return _native_picker_helper().is_ios_picker_active()

func _reject_if_ios_picker_busy(target_panel: String = "") -> bool:
	return _native_picker_helper().reject_if_ios_picker_busy(target_panel)

func _get_android_importer() -> Object:
	return _native_picker_helper().get_android_importer()

static func _is_jni_singleton(obj: Object) -> bool:
	return _Scripts.native_file_picker_helper.is_jni_singleton(obj)

static func _android_plugin_can_call(obj: Object, method_name: String) -> bool:
	return _Scripts.native_file_picker_helper.android_plugin_can_call(obj, method_name)

static func _android_plugin_can_connect(obj: Object, signal_name: String) -> bool:
	return _Scripts.native_file_picker_helper.android_plugin_can_connect(obj, signal_name)

static func _read_ios_picker_error(picker: Object, fallback: String = "") -> String:
	return _Scripts.native_file_picker_helper.read_ios_picker_error(picker, fallback)

func _ensure_ios_picker() -> Object:
	return _native_picker_helper().ensure_ios_picker()

func poll_ios_file_picker() -> void:
	if not _ios_picker_mode.is_empty():
		_native_picker_helper().poll_ios_file_picker()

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
	return _native_picker_helper().export_via_ios_picker(mode, default_name)

func _open_file_dialog(mode: String, filters: PackedStringArray, default_name: String = "") -> void:
	_native_picker_helper().open_file_dialog(mode, filters, default_name)

func _on_transfer_import_pressed() -> void:
	_open_file_dialog(
		"import_any",
		PackedStringArray(["*.sav, *.rpgsave, *.json, *.wsv, *.txt, *.zip ; 存档文件 (*.sav, *.rpgsave, *.json, *.wsv, *.txt, *.zip)"])
	)


func _has_android_export_plugin() -> bool:
	return _native_picker_helper().has_android_export_plugin()

func _refresh_android_export_options() -> void:
	_native_picker_helper().refresh_android_export_options()

func _cleanup_android_export_temp() -> void:
	_native_picker_helper().cleanup_android_export_temp()

func _retire_active_android_export(token: int) -> void:
	_native_picker_helper().retire_active_android_export(token)

func _cleanup_retired_android_export_dirs() -> void:
	_native_picker_helper().cleanup_retired_android_export_dirs()

func _pop_retired_android_export_dir(expected_token: int = -1) -> String:
	return _native_picker_helper().pop_retired_android_export_dir(expected_token)

func _reject_if_android_export_busy() -> bool:
	return _native_picker_helper().reject_if_android_export_busy()

func _android_plugin_supports_tokenized_export(importer: Object, method_name: String) -> bool:
	return _native_picker_helper().android_plugin_supports_tokenized_export(importer, method_name)

func _connect_android_export_signals(importer: Object) -> void:
	_native_picker_helper().connect_android_export_signals(importer)

func _on_android_import_failed(reason: String) -> void:
	_native_picker_helper().on_android_import_failed(reason)

func _disconnect_android_export_signals() -> void:
	_native_picker_helper().disconnect_android_export_signals()

func _next_android_export_token() -> int:
	return _native_picker_helper().next_android_export_token()

func _set_android_export_state(in_flight: bool, kind: String = "", token: int = -1) -> void:
	_native_picker_helper().set_android_export_state(in_flight, kind, token)

func _android_export_state_snapshot() -> Dictionary:
	return _native_picker_helper().android_export_state_snapshot()

func _prepare_android_export_temp_file(format_id: String, default_name: String, export_token: int = -1) -> String:
	return _native_picker_helper().prepare_android_export_temp_file(format_id, default_name, export_token)

func _execute_android_sharesheet_export() -> void:
	_native_picker_helper().execute_android_sharesheet_export()

func _has_native_file_dialog() -> bool:
	return _native_picker_helper().has_native_file_dialog()

func _execute_android_local_export() -> void:
	_native_picker_helper().execute_android_local_export()

func share_exported_file(source_path: String, display_name: String, chooser_title: String = "导出诊断日志", export_kind: String = "diagnostics") -> bool:
	return _native_picker_helper().share_exported_file(source_path, display_name, chooser_title, export_kind)

func _share_exported_file_locked(source_path: String, display_name: String, chooser_title: String, export_kind: String) -> bool:
	return _native_picker_helper().share_exported_file_locked(source_path, display_name, chooser_title, export_kind)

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
	_native_picker_helper().handle_android_export_callback(succeeded, message, callback_token)

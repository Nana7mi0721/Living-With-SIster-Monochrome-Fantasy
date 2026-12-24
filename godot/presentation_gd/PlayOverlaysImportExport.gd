class_name PlayOverlaysImportExport
extends "res://presentation_gd/PlayOverlaysTransfer.gd"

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
			empty_lbl.add_theme_font_override("font", UiSkin.system_ui_font())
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
	if _transfer_fmt_r24_wsv_btn != null:
		_transfer_fmt_r24_wsv_btn.visible = _export_scope == "single"
	if _transfer_fmt_r24_z1_btn != null:
		_transfer_fmt_r24_z1_btn.visible = _export_scope == "single"
	if _transfer_fmt_r24_b1_btn != null:
		_transfer_fmt_r24_b1_btn.visible = _export_scope == "all"
	if _transfer_android_export_box != null:
		_transfer_android_export_box.visible = false
	if _transfer_export_scope_lbl != null:
		_transfer_export_scope_lbl.text = ("导出范围：单存档：栏位 %02d" % _export_slot) \
			if _export_scope == "single" \
			else "导出范围：全部存档（.zip / Unity R24 .txt）"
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
			"r24.wsv":
				default_name = "slot%d.wsv" % _export_slot
				filters = PackedStringArray(["*.wsv ; Unity R24 单槽存档 (*.wsv)"])
			"r24.z1":
				default_name = "WolfSave_slot%02d_%s.txt" % [_export_slot, stamp]
				filters = PackedStringArray(["*.txt ; Unity R24 单槽存档包 (*.txt)"])
			_:
				default_name = "save_%02d.json" % _export_slot
				filters = PackedStringArray(["*.json ; 重制版原生 JSON (*.json)"])
	else:
		if format_id == "r24.b1":
			default_name = "WolfSave_all_%s.txt" % stamp
			filters = PackedStringArray(["*.txt ; Unity R24 全槽存档包 (*.txt)"])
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
			var ext := "json"
			if format_id == "steam.wolf" or format_id == "dlsite.wolf":
				ext = "sav"
			elif format_id == "hbox.rmmv":
				ext = "rpgsave"
			elif format_id == "r24.wsv":
				ext = "wsv"
			elif format_id == "r24.z1":
				ext = "txt"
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
		_transfer_status.text = "已导出栏位 %02d（%s）：%s" % [slot, _format_display_name(format_id), _display_safe_path(dest_path)] \
			if ok else ("导出失败：" + err)
	if ok:
		show_toast("存档导出成功")
	return ok


func _execute_all_export(format_id: String, dest_path: String, present_success: bool = true) -> bool:
	var res: Dictionary
	if format_id == "r24.b1":
		var ok_b1 := false
		var count_b1 := 0
		var err_b1 := ""
		var is_content_uri := dest_path.begins_with("content://")
		var write_target := dest_path
		if is_content_uri:
			var transfer_dir := ProjectSettings.globalize_path("user://cache/transfer")
			if DirAccess.make_dir_recursive_absolute(transfer_dir) != OK:
				err_b1 = "无法创建导出缓存目录"
				write_target = ""
			else:
				write_target = transfer_dir.path_join("r24_b1_export_%d.txt" % Time.get_ticks_usec())
		if not write_target.is_empty():
			if _transfer_session != null and _transfer_session.has_method("ExportAllToR24BundleFile"):
				count_b1 = int(_transfer_session.call("ExportAllToR24BundleFile", write_target))
				ok_b1 = count_b1 > 0
				if not ok_b1:
					err_b1 = str(_transfer_session.get("LastError"))
			else:
				err_b1 = "当前会话不支持 Unity R24 全槽导出"
		if is_content_uri and not write_target.is_empty():
			if ok_b1:
				ok_b1 = _SaveTransferArchive.commit_staged_file_to_uri(write_target, dest_path)
				if not ok_b1:
					err_b1 = "无法写入目标导出路径"
			if FileAccess.file_exists(write_target):
				DirAccess.remove_absolute(write_target)
		res = {"ok": ok_b1, "count": count_b1, "path": dest_path, "error": err_b1}
	elif format_id == "native.json" and (_transfer_session == null or not _transfer_session.has_method("ExportAllToFormatDir")):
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
			_display_safe_path(str(res.get("path", dest_path))),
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
		var has_qs := bool(info.get("has_quicksave", false))
		var zip_sub: Variant = info.get("zip_info", {})
		if not has_qs and zip_sub is Dictionary:
			has_qs = bool(zip_sub.get("has_quicksave", false))
		if has_qs:
			var qs_exists := not _transfer_save_dir.is_empty() and FileAccess.file_exists(_transfer_save_dir.path_join("quicksave.json"))
			lines.append("快速存档：包含（将覆盖现有快速存档）" if qs_exists else "快速存档：包含（quicksave.json）")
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
			if has_method("_try_import_as_mod_zip"):
				var mod_res: Dictionary = call("_try_import_as_mod_zip", staged_path, orig_leaf)
				if bool(mod_res.get("handled", false)):
					_set_transfer_view("main")
					if bool(mod_res.get("ok", false)):
						var mod_name := str(mod_res.get("name", orig_leaf))
						var has_scripts := bool(mod_res.get("has_scripts", false))
						var status_text := str(mod_res.get("status_text", ""))
						if _transfer_status != null:
							if not status_text.is_empty():
								_transfer_status.text = status_text
							else:
								_transfer_status.text = (
									"已识别并导入脚本 Mod「%s」，请打开「Mod 管理」重载或重启生效。" % mod_name
									if has_scripts
									else "已识别并导入纯资产 Mod「%s」（原版存档直接互通），请打开「Mod 管理」重载或重启生效。" % mod_name
								)
						show_toast("已导入 Mod：%s" % mod_name)
					elif _transfer_status != null:
						_transfer_status.text = "Mod 导入失败：%s" % str(mod_res.get("error", "未知错误"))
					if not batch_id.is_empty():
						import_batch_acknowledged.emit(batch_id)
					return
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
		elif source_kind == "r24_bundle":
			save_item_count += 1
			for rs in _SaveTransferArchive._to_int_array(info.get("slots", [])):
				if rs <= MAX_VISIBLE_SAVE_SLOTS and not slots.has(rs):
					slots.append(rs)
			items.append({"kind": "r24_bundle", "path": staged_path, "leaf": orig_leaf, "info": info})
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
			_SaveTransferArchive.prune_backup_archives(backup_dir)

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
			"r24_bundle":
				if matched_session == null or not matched_session.has_method("ImportR24BundleToSaveDir"):
					fail_err = "当前会话不支持 Unity R24 存档包导入"
					break
				var r_cnt := int(matched_session.call("ImportR24BundleToSaveDir", path))
				if r_cnt <= 0:
					var raw_rerr: Variant = matched_session.get("LastError")
					fail_err = str(raw_rerr) if raw_rerr != null and not str(raw_rerr).is_empty() else "Unity R24 存档包中未包含有效槽位"
					break
				imported += r_cnt
			"system":
				var sys_res := _SaveTransferArchive.apply_system_import(path, leaf, _transfer_save_dir, _transfer_session, item.get("info", {}))
				if not bool(sys_res.get("ok", false)):
					fail_err = "%s：%s" % [leaf, str(sys_res.get("error", "系统档导入失败"))]
					break
				imported += int(sys_res.get("imported", 1))

	if not fail_err.is_empty():
		var rb := _SaveTransferArchive._rollback_save_dir_detailed(_transfer_save_dir, snap)
		return {
			"ok": false,
			"count": 0,
			"error": fail_err,
			"backup_path": backup_path,
			"rolled_back": bool(rb.get("ok", false)),
			"rollback_error": str(rb.get("error", "")),
			"rollback_dir": str(rb.get("snapshot_dir", "")),
		}

	_SaveTransferArchive.remove_dir_recursive(str(snap.get("dir", "")))
	return {"ok": true, "count": imported, "error": "", "backup_path": backup_path}


func _on_transfer_file_selected(path: String) -> void:
	if _file_dialog_mode == "import_mod_zip":
		if _mods_open and not path.is_empty():
			Callable(self, "_on_mod_zip_file_selected").call(path)
		return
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
		if has_method("_try_import_as_mod_zip"):
			var mod_res: Dictionary = call("_try_import_as_mod_zip", resolved_path, orig_leaf)
			if bool(mod_res.get("handled", false)):
				if is_temp:
					_cleanup_temp_import_file(resolved_path)
				if bool(mod_res.get("ok", false)):
					var mod_name := str(mod_res.get("name", orig_leaf))
					var has_scripts := bool(mod_res.get("has_scripts", false))
					var status_text := str(mod_res.get("status_text", ""))
					if _transfer_status != null:
						if not status_text.is_empty():
							_transfer_status.text = status_text
						else:
							_transfer_status.text = (
								"已识别并导入脚本 Mod「%s」，请打开「Mod 管理」重载或重启生效。" % mod_name
								if has_scripts
								else "已识别并导入纯资产 Mod「%s」（原版存档直接互通），请打开「Mod 管理」重载或重启生效。" % mod_name
							)
					show_toast("已导入 Mod：%s" % mod_name)
				elif _transfer_status != null:
					_transfer_status.text = "Mod 导入失败：%s" % str(mod_res.get("error", "未知错误"))
				return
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
	var rolled_back := true
	var rollback_error := ""
	var rollback_dir := ""
	var batch_issues: Array[String] = _SaveTransferArchive._to_string_array(_pending_import_info.get("issues", []))

	if source_kind == "zip":
		var res := apply_save_zip(_pending_import_path, _transfer_save_dir, backup_dir, _transfer_session)
		ok = bool(res.get("ok", false))
		count = int(res.get("imported", 0))
		err = str(res.get("error", "导入失败"))
		backup_path = str(res.get("backup_path", ""))
		rolled_back = bool(res.get("rolled_back", true))
		rollback_error = str(res.get("rollback_error", ""))
		rollback_dir = str(res.get("rollback_dir", ""))
		_SaveTransferArchive._append_unique_strings(batch_issues, _SaveTransferArchive._to_string_array(res.get("issues", [])))
	elif source_kind == "hbox_bundle":
		if not _save_transfer_files(_transfer_save_dir).is_empty():
			var bak := export_saves_zip(_transfer_save_dir, backup_dir.path_join("pre_import_backup_%d.zip" % int(Time.get_unix_time_from_system())))
			if bool(bak.get("ok", false)):
				backup_path = str(bak.get("path", ""))
				_SaveTransferArchive.prune_backup_archives(backup_dir)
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
				var hbox_rb := _SaveTransferArchive._rollback_save_dir_detailed(_transfer_save_dir, hbox_snap)
				rolled_back = bool(hbox_rb.get("ok", false))
				rollback_error = str(hbox_rb.get("error", ""))
				rollback_dir = str(hbox_rb.get("snapshot_dir", ""))
	elif source_kind == "r24_bundle":
		if not _save_transfer_files(_transfer_save_dir).is_empty():
			var bak_r24 := export_saves_zip(_transfer_save_dir, backup_dir.path_join("pre_import_backup_%d.zip" % int(Time.get_unix_time_from_system())))
			if bool(bak_r24.get("ok", false)):
				backup_path = str(bak_r24.get("path", ""))
				_SaveTransferArchive.prune_backup_archives(backup_dir)
		var r24_snap := _SaveTransferArchive._snapshot_save_dir(_transfer_save_dir)
		if not bool(r24_snap.get("ok", false)):
			_SaveTransferArchive.remove_dir_recursive(str(r24_snap.get("dir", "")))
			err = "无法创建存档回滚快照"
		else:
			var matched_r24_session: Object = _transfer_session if _SaveTransferArchive._session_matches_save_dir(_transfer_session, _transfer_save_dir) else null
			if matched_r24_session != null and matched_r24_session.has_method("ImportR24BundleToSaveDir"):
				count = int(matched_r24_session.call("ImportR24BundleToSaveDir", _pending_import_path))
				ok = count > 0
				if not ok:
					var raw_r24_err: Variant = matched_r24_session.get("LastError")
					err = str(raw_r24_err) if raw_r24_err != null else ""
					if err.is_empty():
						err = "Unity R24 存档包中未包含有效槽位"
			else:
				err = "当前会话不支持 Unity R24 存档包导入"
			if ok:
				_SaveTransferArchive.remove_dir_recursive(str(r24_snap.get("dir", "")))
			else:
				var r24_rb := _SaveTransferArchive._rollback_save_dir_detailed(_transfer_save_dir, r24_snap)
				rolled_back = bool(r24_rb.get("ok", false))
				rollback_error = str(r24_rb.get("error", ""))
				rollback_dir = str(r24_rb.get("snapshot_dir", ""))
	elif mode == "system_only":
		var sres := _SaveTransferArchive.apply_system_import(_pending_import_path, _pending_orig_leaf, _transfer_save_dir, _transfer_session, _pending_import_info)
		ok = bool(sres.get("ok", false))
		count = int(sres.get("imported", 0))
		err = str(sres.get("error", "系统档导入失败"))
		rolled_back = bool(sres.get("rolled_back", true))
		rollback_error = str(sres.get("rollback_error", ""))
		rollback_dir = str(sres.get("rollback_dir", ""))
	elif source_kind == "multi_batch":
		var mres := _apply_multi_batch_items(_pending_multi_items, backup_dir)
		ok = bool(mres.get("ok", false))
		count = int(mres.get("count", 0))
		err = str(mres.get("error", "批量导入失败"))
		backup_path = str(mres.get("backup_path", ""))
		rolled_back = bool(mres.get("rolled_back", true))
		rollback_error = str(mres.get("rollback_error", ""))
		rollback_dir = str(mres.get("rollback_dir", ""))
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
		var bak_hint := "（旧档备份保留于：%s）" % _display_safe_path(backup_path) if not backup_path.is_empty() else ""
		var rb_hint := ""
		if not rolled_back or not rollback_error.is_empty():
			if not rollback_dir.is_empty():
				_SaveTransferArchive.mark_recovery_snapshot_keep(rollback_dir)
			rb_hint = "；回滚未完全成功（%s），原始快照保留于：%s" % [
				rollback_error if not rollback_error.is_empty() else "部分文件未能恢复",
				_display_recovery_dir(rollback_dir),
			]
			if _transfer_session != null and _transfer_session.has_method("InvalidateSaveCache"):
				_transfer_session.call("InvalidateSaveCache")
			_refresh_transfer_listing()
			save_transfer_imported.emit(0)
		if _transfer_status != null:
			_transfer_status.text = "导入失败：%s%s%s" % [err, bak_hint, rb_hint]


func _confirm_single_slot_import() -> void:
	if _pending_import_path.is_empty():
		_set_transfer_view("main")
		return
	var target_slot := clampi(_transfer_selected_slot, 1, MAX_VISIBLE_SAVE_SLOTS)
	var res: Dictionary = apply_single_import_to_slot(_pending_import_info, _pending_import_path, target_slot, _transfer_save_dir, _transfer_session)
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
		var rb_hint := ""
		var rb_ok := bool(res.get("rolled_back", true))
		var rb_err := str(res.get("rollback_error", ""))
		var rb_dir := str(res.get("rollback_dir", ""))
		if not rb_ok or not rb_err.is_empty():
			if not rb_dir.is_empty():
				_SaveTransferArchive.mark_recovery_snapshot_keep(rb_dir)
			rb_hint = "；回滚未完全成功（%s），原始快照保留于：%s" % [
				rb_err if not rb_err.is_empty() else "部分文件未能恢复",
				_display_recovery_dir(rb_dir),
			]
			if _transfer_session != null and _transfer_session.has_method("InvalidateSaveCache"):
				_transfer_session.call("InvalidateSaveCache")
			_refresh_transfer_listing()
			save_transfer_imported.emit(0)
		if _transfer_status != null:
			_transfer_status.text = "存档导入失败：%s%s" % [err, rb_hint]


static func _display_recovery_dir(dir_path: String) -> String:
	var clean := dir_path.strip_edges()
	if clean.is_empty():
		return "user://cache/rollback_*"
	return _display_safe_path(clean)

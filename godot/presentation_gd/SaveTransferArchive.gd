class_name SaveTransferArchive
extends RefCounted
## Cross-platform save archive validation, content-first inspection, transactional
## ZIP pack/unpack, URI staging, and atomic file writes.

static var _ZipCodec: GDScript:
	get:
		if _ZipCodec == null:
			_ZipCodec = load("res://presentation_gd/SaveTransferZipCodec.gd")
		return _ZipCodec

static var _RetailBridge: GDScript:
	get:
		if _RetailBridge == null:
			_RetailBridge = load("res://presentation_gd/SaveTransferRetailBridge.gd")
		return _RetailBridge

const SAVE_ARCHIVE_MAX_BYTES := 256 * 1024 * 1024
const MOD_ARCHIVE_MAX_BYTES := 512 * 1024 * 1024
const SAVE_ARCHIVE_MAX_CD_BYTES := 4 * 1024 * 1024
const SAVE_ARCHIVE_MAX_ENTRIES := 256
const SAVE_ARCHIVE_MAX_ENTRY_BYTES := 32 * 1024 * 1024
const SAVE_ARCHIVE_MAX_DEFLATE_COMP_SLACK := 65536
const SAVE_ARCHIVE_MAX_DEFLATE_RATIO := 1032
const MAX_VISIBLE_SAVE_SLOTS := 32
const URI_COPY_CHUNK_BYTES := 1024 * 1024
const MAX_BACKUP_ARCHIVES := 5
const MAX_UI_ENTRY_NAME_LEN := 64
const RECOVERY_KEEP_MARKER := ".keep_recovery"
const EXPORT_RECOVERY_DIR := "user://exports/recovery"


static func _norm_abs_path(path: String) -> String:
	return _ZipCodec.norm_abs_path(path)


static func register_active_transfer_path(path: String) -> void:
	_ZipCodec.register_active_transfer_path(path)


static func unregister_active_transfer_path(path: String) -> void:
	_ZipCodec.unregister_active_transfer_path(path)


static func _is_active_transfer_path(path: String, extra_active: Array[String] = []) -> bool:
	return _ZipCodec.is_active_transfer_path(path, extra_active)


static func unique_backup_path(backup_dir: String) -> String:
	var sec := int(Time.get_unix_time_from_system())
	var usec := Time.get_ticks_usec()
	return backup_dir.path_join("pre_import_backup_%d_%d_%d.zip" % [sec, usec, randi() & 0xFFFF])


static func _unique_temp_path(target_abs: String, tag: String = "part") -> String:
	return _ZipCodec.unique_temp_path(target_abs, tag)


static func _truncate_ui_name(raw: String, max_len: int = MAX_UI_ENTRY_NAME_LEN) -> String:
	return _ZipCodec.truncate_ui_name(raw, max_len)


static func _validate_save_dir(save_dir: String) -> String:
	var clean := save_dir.strip_edges()
	if clean.is_empty():
		return "存档目录路径为空，已拒绝写入"
	var resolved := ProjectSettings.globalize_path(clean) if clean.contains("://") else clean
	if resolved.strip_edges().is_empty() or not resolved.is_absolute_path():
		return "存档目录必须为有效绝对路径，已拒绝写入"
	return ""


static func _swap_commit_part_file(part_abs: String, target_abs: String) -> bool:
	return _ZipCodec.swap_commit_part_file(part_abs, target_abs)


static func _commit_part_file(part_abs: String, target_abs: String) -> bool:
	return _ZipCodec.commit_part_file(part_abs, target_abs)


static func write_bytes_atomic(target_path: String, bytes: PackedByteArray) -> bool:
	return _ZipCodec.write_bytes_atomic(target_path, bytes)


static func write_text_atomic(target_path: String, content: String) -> bool:
	return _ZipCodec.write_text_atomic(target_path, content)


static func _is_ascii_digits(text: String) -> bool:
	return _RetailBridge.is_ascii_digits(text)


static func is_safe_save_archive_path(entry_name: String) -> bool:
	return _ZipCodec.is_safe_save_archive_path(entry_name)


static func is_ignorable_save_archive_entry(entry_name: String) -> bool:
	return _ZipCodec.is_ignorable_save_archive_entry(entry_name)


static func retail_system_target_name(file_name: String) -> String:
	return _RetailBridge.retail_system_target_name(file_name)


static func is_system_entry_name(file_name: String) -> bool:
	return _RetailBridge.is_system_entry_name(file_name)


static func retail_sav_slot_from_name(file_name: String) -> int:
	return _RetailBridge.retail_sav_slot_from_name(file_name)


static func slot_from_entry_name(file_name: String) -> int:
	return _RetailBridge.slot_from_entry_name(file_name)


static func thumbnail_slot_from_name(file_name: String) -> int:
	return _RetailBridge.thumbnail_slot_from_name(file_name)


static func is_valid_jpeg_bytes(data: PackedByteArray) -> bool:
	return _RetailBridge.is_valid_jpeg_bytes(data)


static func is_valid_save_archive_entry(entry_name: String) -> bool:
	return _RetailBridge.is_valid_save_archive_entry(entry_name)


static func _is_pure_base64_or_text(buf: PackedByteArray) -> bool:
	return _RetailBridge.is_pure_base64_or_text(buf)


static func _looks_like_wolf_sav_head(head: PackedByteArray) -> bool:
	return _RetailBridge.looks_like_wolf_sav_head(head)


static func detect_import_kind(file_path: String) -> String:
	return _RetailBridge.detect_import_kind(file_path)


static func remove_dir_recursive(dir_path: String) -> void:
	_ZipCodec.remove_dir_recursive(dir_path)


static func save_transfer_files(save_dir: String) -> PackedStringArray:
	var result := PackedStringArray()
	_list_save_files(save_dir, result)
	return result


static func _list_save_files(save_dir: String, result: PackedStringArray) -> String:
	var dir_err := _validate_save_dir(save_dir)
	if not dir_err.is_empty():
		return dir_err
	var dir := DirAccess.open(save_dir)
	if dir == null or dir.list_dir_begin() != OK:
		return "无法列出存档目录"
	var entry := dir.get_next()
	while entry != "":
		if not dir.current_is_dir() and is_valid_save_archive_entry(entry):
			result.append(entry)
		entry = dir.get_next()
	dir.list_dir_end()
	result.sort()
	return ""


static func _default_format_label(format_id: String) -> String:
	return _RetailBridge.default_format_label(format_id)


static func _to_string_array(raw: Variant) -> Array[String]:
	return _RetailBridge.to_string_array(raw)


static func _to_int_array(raw: Variant) -> Array[int]:
	return _RetailBridge.to_int_array(raw)


static func _append_unique_strings(dst: Array[String], src: Array[String]) -> void:
	_RetailBridge.append_unique_strings(dst, src)


static func _probe_via_session(file_path: String, session_ctrl: Object) -> Dictionary:
	return _RetailBridge.probe_via_session(file_path, session_ctrl)


static func _is_hbox_bundle_dict(d: Dictionary) -> bool:
	return _RetailBridge.is_hbox_bundle_dict(d)


static func _hbox_bundle_slots(d: Dictionary) -> Array[int]:
	return _RetailBridge.hbox_bundle_slots(d)


static func export_retail_sav_zip(dest_zip: String, session_ctrl: Object) -> Dictionary:
	var staged: Dictionary = _RetailBridge.stage_retail_sav_export_dir(session_ctrl)
	if not bool(staged.get("ok", false)):
		return {"ok": false, "error": str(staged.get("error", "当前存档目录没有可导出的槽位")), "count": 0, "path": ""}
	var stage_dir := str(staged.get("stage_dir", ""))
	var zip_res := export_saves_zip(stage_dir, dest_zip)
	remove_dir_recursive(stage_dir)
	return zip_res


static func export_format_zip(format_id: String, dest_zip_path: String, session_ctrl: Object, include_thumbnails: bool = true) -> Dictionary:
	var staged: Dictionary = _RetailBridge.stage_format_export_dir(format_id, session_ctrl, include_thumbnails)
	if bool(staged.get("supported", false)):
		if not bool(staged.get("ok", false)):
			return {"ok": false, "error": str(staged.get("error", "当前存档目录没有可导出的槽位")), "count": 0, "path": ""}
		var stage_dir := str(staged.get("stage_dir", ""))
		var zip_res := export_saves_zip(stage_dir, dest_zip_path)
		remove_dir_recursive(stage_dir)
		return zip_res
	if format_id == "steam.wolf":
		return export_retail_sav_zip(dest_zip_path, session_ctrl)
	if format_id == "native.json" and session_ctrl != null:
		var save_dir := str(session_ctrl.get("SaveDirectory"))
		if not save_dir.is_empty():
			return export_saves_zip(save_dir, dest_zip_path)
	return {"ok": false, "error": "当前会话不支持 %s 格式导出" % _default_format_label(format_id), "count": 0, "path": ""}


static func stage_uri_to_temp_file(src_path: String, temp_dir: String, max_bytes: int = SAVE_ARCHIVE_MAX_BYTES) -> String:
	if src_path.is_empty():
		return ""
	var limit := max_bytes if max_bytes > 0 else SAVE_ARCHIVE_MAX_BYTES
	var src := FileAccess.open(src_path, FileAccess.READ)
	if src == null:
		return ""
	# Cloud content:// providers may report get_length() <= 0 until streamed to EOF.
	var reported_len := src.get_length()
	if reported_len > limit:
		src.close()
		return ""
	if DirAccess.make_dir_recursive_absolute(temp_dir) != OK:
		src.close()
		return ""
	var ext := src_path.get_extension().to_lower()
	if ext not in ["zip", "sav", "rpgsave", "json", "wsv", "txt"]:
		ext = "bin"
	var dst_path := temp_dir.path_join("transfer_%d.%s" % [Time.get_ticks_usec(), ext])
	var dst := FileAccess.open(dst_path, FileAccess.WRITE)
	if dst == null:
		src.close()
		return ""
	var copied := 0
	while true:
		var buf := src.get_buffer(URI_COPY_CHUNK_BYTES)
		if buf.is_empty():
			if src.eof_reached():
				break
			dst.close()
			src.close()
			DirAccess.remove_absolute(dst_path)
			return ""
		copied += buf.size()
		if copied > limit:
			dst.close()
			src.close()
			DirAccess.remove_absolute(dst_path)
			return ""
		if not dst.store_buffer(buf) or dst.get_error() != OK:
			dst.close()
			src.close()
			DirAccess.remove_absolute(dst_path)
			return ""
		if src.eof_reached():
			break
	dst.close()
	src.close()
	if copied <= 0:
		DirAccess.remove_absolute(dst_path)
		return ""
	return dst_path


static func _stream_staged_bytes(src: FileAccess, dst: FileAccess, remaining: int, verify: bool) -> bool:
	while remaining > 0:
		var size := mini(remaining, URI_COPY_CHUNK_BYTES)
		var buf := src.get_buffer(size)
		if buf.size() != size or src.get_error() != OK:
			return false
		if verify:
			if dst.get_buffer(size) != buf or dst.get_error() not in [OK, ERR_FILE_EOF]:
				return false
		elif not dst.store_buffer(buf) or dst.get_error() != OK:
			return false
		remaining -= size
	if verify:
		return dst.get_buffer(1).is_empty() and dst.eof_reached()
	dst.flush()
	return dst.get_error() == OK


static func commit_staged_file_to_uri(staged_abs: String, dest_uri: String) -> bool:
	if staged_abs.is_empty() or dest_uri.is_empty():
		return false
	var src := FileAccess.open(staged_abs, FileAccess.READ)
	if src == null:
		return false
	var length := src.get_length()
	if length <= 0 or src.get_error() != OK:
		return false
	var is_content_uri := dest_uri.begins_with("content://")
	var target := dest_uri if is_content_uri else ProjectSettings.globalize_path(dest_uri)
	var output := target if is_content_uri else _unique_temp_path(target)
	var dst := FileAccess.open(output, FileAccess.WRITE)
	if dst == null:
		return false
	var ok := _stream_staged_bytes(src, dst, length, false)
	dst.close()
	# SAF close has no result. Reopen and compare the committed bytes before discarding the local copy.
	ok = ok and not dst.is_open()
	if ok:
		src.seek(0)
		dst = FileAccess.open(output, FileAccess.READ)
		ok = dst != null and _stream_staged_bytes(src, dst, length, true)
		if dst != null:
			dst.close()
	src.close()
	if is_content_uri:
		return ok
	if not ok:
		DirAccess.remove_absolute(output)
		return false
	return _commit_part_file(output, target)


static func export_saves_zip(save_dir: String, dest_zip: String) -> Dictionary:
	var files := PackedStringArray()
	var dir_err := _list_save_files(save_dir, files)
	if not dir_err.is_empty():
		return {"ok": false, "error": dir_err, "count": 0, "path": ""}
	if files.is_empty():
		return {"ok": false, "error": "当前存档目录没有可导出的存档文件", "count": 0, "path": ""}
	return _export_listed_files(save_dir, files, dest_zip)


static func _backup_failure(reason: String) -> Dictionary:
	return {"ok": false, "backup_path": "", "error": "自动备份失败（%s），已取消导入，原存档未改动" % reason}


static func create_import_backup(save_dir: String, backup_dir: String) -> Dictionary:
	var files := PackedStringArray()
	var dir_err := _list_save_files(save_dir, files)
	if not dir_err.is_empty():
		return _backup_failure(dir_err)
	if files.is_empty():
		return {"ok": true, "backup_path": ""}
	if backup_dir.strip_edges().is_empty():
		return _backup_failure("未指定备份目录")
	var backup := _export_listed_files(save_dir, files, unique_backup_path(backup_dir))
	if not backup.ok:
		return _backup_failure(backup.error)
	prune_backup_archives(backup_dir)
	if not FileAccess.file_exists(backup.path):
		return _backup_failure("未能保留备份文件")
	return {"ok": true, "backup_path": backup.path}


static func _export_listed_files(save_dir: String, files: PackedStringArray, dest_zip: String) -> Dictionary:
	var is_content_uri := dest_zip.begins_with("content://")
	var target_abs := dest_zip
	var tmp_zip: String
	if is_content_uri:
		var recovery_dir := ProjectSettings.globalize_path(EXPORT_RECOVERY_DIR)
		if DirAccess.make_dir_recursive_absolute(recovery_dir) != OK:
			return {"ok": false, "error": "无法创建导出恢复目录", "count": 0, "path": ""}
		tmp_zip = recovery_dir.path_join("export_%d_%d_%d.zip" % [OS.get_process_id(), Time.get_ticks_usec(), randi()])
	else:
		if target_abs.contains("://"):
			target_abs = ProjectSettings.globalize_path(target_abs)
		if DirAccess.make_dir_recursive_absolute(target_abs.get_base_dir()) != OK:
			return {"ok": false, "error": "无法创建导出目录", "count": 0, "path": ""}
		tmp_zip = _unique_temp_path(target_abs, "zip")
	var pack_res: Dictionary = _ZipCodec.pack_files_to_zip(save_dir, files, tmp_zip)
	if not bool(pack_res.get("ok", false)):
		return {"ok": false, "error": str(pack_res.get("error", "写入压缩包失败")), "count": 0, "path": ""}
	var count := int(pack_res.get("count", 0))
	if is_content_uri:
		if not commit_staged_file_to_uri(tmp_zip, dest_zip):
			var kept := FileAccess.file_exists(tmp_zip)
			var recovery_path := EXPORT_RECOVERY_DIR.path_join(tmp_zip.get_file()) if kept else ""
			var note := "恢复副本已保留于 %s" % recovery_path if kept else "未找到本地恢复副本"
			return {
				"ok": false, "count": 0, "path": "",
				"error": "无法写入或验证目标文件，目标可能仅部分写入。%s" % note,
				"recovery_kept": kept, "recovery_path": recovery_path,
			}
		DirAccess.remove_absolute(tmp_zip)
	elif not _commit_part_file(tmp_zip, target_abs):
		return {"ok": false, "error": "无法写入目标导出路径", "count": 0, "path": ""}
	return {"ok": true, "error": "", "count": count, "path": dest_zip}


static func _u16le(buf: PackedByteArray, off: int) -> int:
	return _ZipCodec.u16le(buf, off)


static func _u32le(buf: PackedByteArray, off: int) -> int:
	return _ZipCodec.u32le(buf, off)


static func _u64le(buf: PackedByteArray, off: int) -> int:
	return _ZipCodec.u64le(buf, off)


static func _is_valid_utf8(bytes: PackedByteArray) -> bool:
	return _ZipCodec.is_valid_utf8(bytes)


static func _snapshot_zip_to_temp(zip_path: String) -> Dictionary:
	return _ZipCodec.snapshot_zip_to_temp(zip_path)


static func _release_zip_snapshot(snap_path: String) -> void:
	_ZipCodec.release_zip_snapshot(snap_path)


static func _read_zip_entry_checked(f: FileAccess, entry_name: String, meta: Dictionary, max_entry_bytes: int, inflater: Object = null) -> Dictionary:
	return _ZipCodec.read_zip_entry_checked(f, entry_name, meta, max_entry_bytes, inflater)


static func _preflight_zip_central_directory(zip_path: String) -> Dictionary:
	return _ZipCodec.preflight_zip_central_directory(zip_path)


static func _check_single_file_size(path: String) -> Dictionary:
	var f := FileAccess.open(path, FileAccess.READ)
	if f == null:
		return {"ok": false, "error": "无法读取所选存档文件"}
	var length := f.get_length()
	f.close()
	if length <= 0:
		return {"ok": false, "error": "所选存档文件为空"}
	if length > SAVE_ARCHIVE_MAX_ENTRY_BYTES:
		return {"ok": false, "error": "单个存档文件大小超出允许范围（上限 32 MiB）"}
	return {"ok": true, "length": length}


static func inspect_save_zip(zip_path: String, save_dir: String = "", session_ctrl: Object = null) -> Dictionary:
	var snap := _snapshot_zip_to_temp(zip_path)
	if not bool(snap.get("ok", false)):
		return {"ok": false, "error": str(snap.get("error", "无法打开压缩包"))}
	var snap_path := str(snap.get("path", ""))
	var res := _inspect_zip_snapshot(snap_path, save_dir, session_ctrl, false)
	_release_zip_snapshot(snap_path)
	return res


static func _inspect_zip_snapshot(zip_path: String, save_dir: String = "", session_ctrl: Object = null, keep_stage: bool = false) -> Dictionary:
	var cd_check := _preflight_zip_central_directory(zip_path)
	if not bool(cd_check.get("ok", false)):
		return {"ok": false, "error": str(cd_check.get("error", "无法解析 ZIP 压缩包"))}

	var extract_stage := ProjectSettings.globalize_path("user://cache/zip_extract_%d_%s" % [Time.get_ticks_usec(), _RetailBridge._rand_hex_suffix()])
	register_active_transfer_path(extract_stage)
	var read_all: Dictionary = _RetailBridge.extract_all_zip_entries_to_stage(zip_path, cd_check, extract_stage)
	if not bool(read_all.get("ok", false)):
		unregister_active_transfer_path(extract_stage)
		remove_dir_recursive(extract_stage)
		return {"ok": false, "error": str(read_all.get("error", "无法解析 ZIP 压缩包"))}
	var entries: PackedStringArray = read_all["entries"]
	var entry_files: Dictionary = read_all["entry_files"]

	var slots: Array[int] = []
	var slot_entries: Array[String] = []
	var system_entries: Array[String] = []
	var thumbnail_entries: Array[String] = []
	var metadata_entries: Array[String] = []
	var detected_formats: Array[String] = []
	var losses: Array[String] = []
	var issues: Array[String] = []
	var skipped_over_limit: Array[String] = []
	var seen_targets: Dictionary = {}
	var state: Dictionary = {
		"valid_names": PackedStringArray(),
		"conflicts": PackedStringArray(),
		"slots": slots,
		"slot_entries": slot_entries,
		"system_entries": system_entries,
		"metadata_entries": metadata_entries,
		"detected_formats": detected_formats,
		"detected_format_label": "",
		"detected_version": 0,
		"losses": losses,
		"issues": issues,
		"skipped_over_limit": skipped_over_limit,
		"summary": "",
		"has_hbox_bundle": false,
		"has_quicksave": false,
		"seen_targets": seen_targets,
	}

	var cd_sizes: Dictionary = cd_check.get("entry_sizes", {})
	for entry_name in entries:
		if entry_name.ends_with("/") or is_ignorable_save_archive_entry(entry_name):
			continue
		if not is_valid_save_archive_entry(entry_name):
			unregister_active_transfer_path(extract_stage)
			remove_dir_recursive(extract_stage)
			return {"ok": false, "error": "压缩包包含不支持或非法的路径：%s" % _truncate_ui_name(entry_name)}
		var declared_size := int(cd_sizes.get(entry_name, -1))
		if declared_size < 0 or declared_size > SAVE_ARCHIVE_MAX_ENTRY_BYTES:
			unregister_active_transfer_path(extract_stage)
			remove_dir_recursive(extract_stage)
			return {"ok": false, "error": "单个文件超过 32 MiB 上限或目录不一致：%s" % _truncate_ui_name(entry_name)}
		var leaf := entry_name.replace("\\", "/").get_file()
		var leaf_lower := leaf.to_lower()
		if leaf_lower == "config.rpgsave":
			if seen_targets.has("config.rpgsave"):
				unregister_active_transfer_path(extract_stage)
				remove_dir_recursive(extract_stage)
				return {"ok": false, "error": "压缩包内存在冲突的目标文件：%s" % leaf}
			seen_targets["config.rpgsave"] = true
			if declared_size <= 0:
				unregister_active_transfer_path(extract_stage)
				remove_dir_recursive(extract_stage)
				return {"ok": false, "error": "%s 为空文件" % leaf}
			metadata_entries.append(entry_name)
			var vn_cfg: PackedStringArray = state["valid_names"]
			vn_cfg.append(leaf)
			state["valid_names"] = vn_cfg
			if not detected_formats.has("hbox.rmmv"):
				detected_formats.append("hbox.rmmv")
			continue
		var entry_read: Dictionary = _RetailBridge._read_staged_entry_bytes(entry_files, entry_name)
		if not entry_read["ok"]:
			unregister_active_transfer_path(extract_stage)
			remove_dir_recursive(extract_stage)
			return entry_read
		var data: PackedByteArray = entry_read["data"]

		var thumb_slot := thumbnail_slot_from_name(leaf_lower)
		if thumb_slot > 0:
			if thumb_slot > MAX_VISIBLE_SAVE_SLOTS:
				var skip_thumb := "save%d.jpg" % thumb_slot
				_append_unique_strings(issues, ["已跳过超出 %d 槽显示上限的缩略图 %s" % [MAX_VISIBLE_SAVE_SLOTS, skip_thumb]])
				continue
			if not is_valid_jpeg_bytes(data):
				issues.append("忽略无效缩略图：%s" % leaf)
				continue
			thumbnail_entries.append(entry_name)
			var vn_th: PackedStringArray = state["valid_names"]
			vn_th.append(leaf)
			state["valid_names"] = vn_th
			var thumb_target := "save%d.jpg" % thumb_slot
			if seen_targets.has(thumb_target):
				return {"ok": false, "error": "压缩包内存在冲突的缩略图目标：%s" % thumb_target}
			seen_targets[thumb_target] = true
			if not save_dir.is_empty() and FileAccess.file_exists(save_dir.path_join(thumb_target)):
				var cf_th: PackedStringArray = state["conflicts"]
				if not cf_th.has(thumb_target):
					cf_th.append(thumb_target)
					state["conflicts"] = cf_th
			continue

		var entry_err := ""
		if leaf_lower == "hbox_localstorage.json":
			entry_err = _RetailBridge.inspect_zip_hbox_bundle(entry_name, leaf, data, save_dir, session_ctrl, state)
		elif leaf_lower.ends_with(".rpgsave"):
			entry_err = _RetailBridge.inspect_zip_rpgsave(entry_name, leaf, leaf_lower, data, save_dir, session_ctrl, state)
		elif leaf_lower.ends_with(".json"):
			entry_err = _RetailBridge.inspect_zip_json(entry_name, leaf, leaf_lower, data, save_dir, session_ctrl, state)
		elif leaf_lower.ends_with(".sav"):
			entry_err = _RetailBridge.inspect_zip_sav(entry_name, leaf, leaf_lower, data, save_dir, session_ctrl, state)
		elif leaf_lower.ends_with(".wsv"):
			entry_err = _RetailBridge.inspect_zip_wsv(entry_name, leaf, leaf_lower, data, save_dir, session_ctrl, state)
		if not entry_err.is_empty():
			unregister_active_transfer_path(extract_stage)
			remove_dir_recursive(extract_stage)
			return {"ok": false, "error": entry_err}

	var valid_names: PackedStringArray = state["valid_names"]
	var conflicts: PackedStringArray = state["conflicts"]
	var has_hbox_bundle := bool(state["has_hbox_bundle"])
	var has_quicksave := bool(state["has_quicksave"])
	var detected_format_label := str(state["detected_format_label"])
	var has_any_save := not slot_entries.is_empty() or not system_entries.is_empty() or has_hbox_bundle or has_quicksave
	if valid_names.is_empty() or not has_any_save:
		unregister_active_transfer_path(extract_stage)
		remove_dir_recursive(extract_stage)
		if not skipped_over_limit.is_empty():
			return {"ok": false, "error": "已跳过超出 %d 槽显示上限的存档 %s，未找到可导入的 1..%d 槽存档" % [
				MAX_VISIBLE_SAVE_SLOTS, "、".join(skipped_over_limit), MAX_VISIBLE_SAVE_SLOTS
			]}
		return {"ok": false, "error": "压缩包内未找到有效存档文件"}
	slots.sort()
	var format_id := "unknown"
	if detected_formats.size() == 1:
		format_id = detected_formats[0]
		if detected_format_label.is_empty():
			detected_format_label = _default_format_label(format_id)
	elif detected_formats.size() > 1:
		format_id = "mixed"
		detected_format_label = _default_format_label("mixed")
	var result := {
		"ok": true,
		"error": "",
		"files": valid_names,
		"conflicts": conflicts,
		"slots": slots,
		"slot_entries": slot_entries,
		"system_entries": system_entries,
		"thumbnail_entries": thumbnail_entries,
		"metadata_entries": metadata_entries,
		"has_hbox_bundle": has_hbox_bundle,
		"has_quicksave": has_quicksave,
		"format_id": format_id,
		"format_label": detected_format_label,
		"source_version": int(state["detected_version"]),
		"losses": losses,
		"issues": issues,
		"summary": str(state["summary"]),
	}
	if keep_stage:
		result["entry_files"] = entry_files
		result["extract_stage"] = extract_stage
	else:
		unregister_active_transfer_path(extract_stage)
		remove_dir_recursive(extract_stage)
	return result


static func _matching_single_thumbnail(entry: String, source_slot: int, issues: Array[String]) -> String:
	if entry.is_empty():
		return ""
	if source_slot > 0 and thumbnail_slot_from_name(entry) == source_slot:
		return entry
	issues.append("缩略图与源存档的栏位不一致，已跳过缩略图")
	return ""


static func inspect_import_file(path: String, session_ctrl: Object = null, save_dir: String = "", orig_name: String = "") -> Dictionary:
	if path.is_empty() or not FileAccess.file_exists(path):
		return {"ok": false, "error": "无法读取所选存档文件"}
	var kind := detect_import_kind(path)
	if kind == "zip":
		var zip_info := inspect_save_zip(path, save_dir, session_ctrl)
		if not bool(zip_info.get("ok", false)):
			return {
				"ok": false,
				"error": str(zip_info.get("error", "ZIP 校验失败")),
				"mode": "",
				"source_kind": "zip",
				"zip_info": zip_info,
			}
		var slot_entries: Array = zip_info.get("slot_entries", [])
		var system_entries: Array = zip_info.get("system_entries", [])
		var thumb_entries: Array = zip_info.get("thumbnail_entries", [])
		var meta_entries: Array = zip_info.get("metadata_entries", [])
		var has_hbox_bundle := bool(zip_info.get("has_hbox_bundle", false))
		var has_quicksave := bool(zip_info.get("has_quicksave", false))
		var slots: Array[int] = _to_int_array(zip_info.get("slots", []))
		var issues := _to_string_array(zip_info.get("issues", []))
		var mode := "batch"
		var single_entry := ""
		var single_thumb := ""
		var suggested_slot := -1
		if slot_entries.size() == 1 and system_entries.is_empty() and not has_hbox_bundle \
				and not has_quicksave and meta_entries.is_empty() and thumb_entries.size() <= 1:
			mode = "single"
			single_entry = str(slot_entries[0])
			suggested_slot = slots[0] if not slots.is_empty() else slot_from_entry_name(single_entry)
			if thumb_entries.size() == 1:
				single_thumb = _matching_single_thumbnail(str(thumb_entries[0]), suggested_slot, issues)
		elif slot_entries.is_empty() and system_entries.size() == 1 and not has_hbox_bundle \
				and not has_quicksave and thumb_entries.is_empty():
			mode = "system_only"
			single_entry = str(system_entries[0])
		return {
			"ok": true,
			"error": "",
			"mode": mode,
			"source_kind": "zip",
			"format_id": str(zip_info.get("format_id", "unknown")),
			"format_label": str(zip_info.get("format_label", _default_format_label("unknown"))),
			"source_version": int(zip_info.get("source_version", 0)),
			"slot_count": slots.size(),
			"slots": slots,
			"suggested_slot": suggested_slot,
			"has_system": not system_entries.is_empty(),
			"has_quicksave": has_quicksave,
			"thumbnail_count": 0 if mode == "single" and single_thumb.is_empty() else thumb_entries.size(),
			"single_entry_name": single_entry,
			"single_thumbnail_entry": single_thumb,
			"summary": str(zip_info.get("summary", "")),
			"losses": _to_string_array(zip_info.get("losses", [])),
			"issues": issues,
			"zip_info": zip_info,
		}

	var size_check := _check_single_file_size(path)
	if not bool(size_check.get("ok", false)):
		return {
			"ok": false,
			"error": str(size_check.get("error", "单个存档文件大小超出允许范围")),
			"mode": "",
			"source_kind": "file",
			"zip_info": {},
		}

	var leaf_for_hint := orig_name.get_file().to_lower() if not orig_name.is_empty() else path.get_file().to_lower()
	if leaf_for_hint == "bg_resume.json" or leaf_for_hint == "bg_resume.json.bak":
		return {
			"ok": false,
			"error": "bg_resume.json 为后台自动续玩快照，不可作为手动存档导入",
			"mode": "",
			"source_kind": "file",
			"zip_info": {},
		}
	return _RetailBridge.inspect_single_import_file(path, kind, leaf_for_hint, session_ctrl)


static func _snapshot_rollback_files(save_dir: String, result: PackedStringArray) -> bool:
	var dir := DirAccess.open(save_dir)
	if dir == null or dir.list_dir_begin() != OK:
		return false
	var entry := dir.get_next()
	while entry != "":
		if not dir.current_is_dir():
			var lower := entry.to_lower()
			var include_file := is_valid_save_archive_entry(entry)
			if not include_file and lower.ends_with(".bak"):
				var base_name := entry.substr(0, entry.length() - 4)
				include_file = is_valid_save_archive_entry(base_name)
			if not include_file and (lower.ends_with(".png") or lower.ends_with(".bmp")) and lower.begins_with("save"):
				var stem := lower.substr(4, lower.length() - 8)
				include_file = _is_ascii_digits(stem) and int(stem) >= 1 and int(stem) <= MAX_VISIBLE_SAVE_SLOTS
			if include_file:
				result.append(entry)
		entry = dir.get_next()
	dir.list_dir_end()
	result.sort()
	return true


static func _copy_file_streaming_atomic(src_path: String, dst_path: String) -> bool:
	const COPY_CHUNK := 65536
	var src := FileAccess.open(src_path, FileAccess.READ)
	if src == null:
		return false
	var expected_len := src.get_length()
	if expected_len < 0 or src.get_error() != OK:
		src.close()
		return false
	var part_path: String = _ZipCodec.unique_temp_path(dst_path, "copy")
	var dst := FileAccess.open(part_path, FileAccess.WRITE)
	if dst == null:
		src.close()
		return false
	var copied := 0
	var ok := true
	while copied < expected_len:
		var want := mini(COPY_CHUNK, expected_len - copied)
		var buf := src.get_buffer(want)
		var read_err := src.get_error()
		if buf.size() != want or (read_err != OK and read_err != ERR_FILE_EOF):
			ok = false
			break
		if not dst.store_buffer(buf) or dst.get_error() != OK:
			ok = false
			break
		copied += buf.size()
	if ok:
		dst.flush()
		if dst.get_error() != OK or copied != expected_len:
			ok = false
	src.close()
	dst.close()
	if not ok:
		DirAccess.remove_absolute(part_path)
		return false
	if not _ZipCodec.commit_part_file(part_path, dst_path):
		DirAccess.remove_absolute(part_path)
		return false
	return true


static func _snapshot_save_dir(save_dir: String) -> Dictionary:
	var dir_err := _validate_save_dir(save_dir)
	if not dir_err.is_empty():
		return {"ok": false, "dir": "", "files": PackedStringArray(), "error": dir_err}
	var snap_dir := ProjectSettings.globalize_path("user://cache/rollback_%d_%d" % [Time.get_ticks_usec(), randi() & 0xFFFF])
	if DirAccess.make_dir_recursive_absolute(snap_dir) != OK:
		return {"ok": false, "dir": snap_dir, "files": PackedStringArray(), "error": "无法创建回滚目录"}
	var existing := PackedStringArray()
	if not _snapshot_rollback_files(save_dir, existing):
		remove_dir_recursive(snap_dir)
		return {"ok": false, "dir": "", "files": existing, "error": "无法列出存档目录"}
	var ok := true
	for name in existing:
		if not _copy_file_streaming_atomic(save_dir.path_join(name), snap_dir.path_join(name)):
			ok = false
			break
	if not ok:
		remove_dir_recursive(snap_dir)
		return {"ok": false, "dir": "", "files": existing, "error": "快照复制失败"}
	return {"ok": true, "dir": snap_dir, "files": existing, "error": ""}


static func mark_recovery_snapshot_keep(snap_dir: String) -> bool:
	var clean := snap_dir.strip_edges()
	if clean.is_empty() or not DirAccess.dir_exists_absolute(clean):
		return false
	return write_bytes_atomic(clean.path_join(RECOVERY_KEEP_MARKER), "keep\n".to_utf8_buffer())


static func _rollback_save_dir_detailed(save_dir: String, snap: Dictionary) -> Dictionary:
	var snap_dir := str(snap.get("dir", ""))
	var dir_err := _validate_save_dir(save_dir)
	if not dir_err.is_empty():
		mark_recovery_snapshot_keep(snap_dir)
		return {"ok": false, "error": dir_err, "snapshot_dir": snap_dir}
	if not bool(snap.get("ok", false)) or snap_dir.is_empty() or not DirAccess.dir_exists_absolute(snap_dir):
		return {"ok": false, "error": "回滚快照不可用或已被删除", "snapshot_dir": snap_dir}
	var orig_files: PackedStringArray = snap.get("files", PackedStringArray())
	var current_files := PackedStringArray()
	var failed_steps: PackedStringArray = PackedStringArray()
	if not _snapshot_rollback_files(save_dir, current_files):
		failed_steps.append("无法列出存档目录")
	for cur_name in current_files:
		if not orig_files.has(cur_name):
			if DirAccess.remove_absolute(save_dir.path_join(cur_name)) != OK:
				failed_steps.append("删除新增文件失败：%s" % cur_name)
	for orig_name in orig_files:
		if not _copy_file_streaming_atomic(snap_dir.path_join(orig_name), save_dir.path_join(orig_name)):
			failed_steps.append("恢复文件失败：%s" % orig_name)
	if failed_steps.is_empty():
		remove_dir_recursive(snap_dir)
		return {"ok": true, "error": "", "snapshot_dir": ""}
	mark_recovery_snapshot_keep(snap_dir)
	return {
		"ok": false,
		"error": "；".join(failed_steps),
		"snapshot_dir": snap_dir,
	}


static func _rollback_save_dir(save_dir: String, snap: Dictionary) -> bool:
	return bool(_rollback_save_dir_detailed(save_dir, snap).get("ok", false))


static func prune_backup_archives(backup_dir: String, max_keep: int = MAX_BACKUP_ARCHIVES) -> int:
	if backup_dir.strip_edges().is_empty() or max_keep < 0:
		return 0
	var abs_dir := ProjectSettings.globalize_path(backup_dir) if backup_dir.contains("://") else backup_dir
	if not DirAccess.dir_exists_absolute(abs_dir):
		return 0
	var entries: Array[Dictionary] = []
	for fname in DirAccess.get_files_at(abs_dir):
		var s := str(fname)
		if s.begins_with("pre_import_backup_") and s.ends_with(".zip"):
			var full := abs_dir.path_join(s)
			entries.append({"name": s, "path": full, "mtime": FileAccess.get_modified_time(full)})
	if entries.size() <= max_keep:
		return 0
	entries.sort_custom(func(a: Dictionary, b: Dictionary) -> bool:
		var ma := int(a["mtime"])
		var mb := int(b["mtime"])
		if ma != mb:
			return ma > mb
		return str(a["name"]) > str(b["name"])
	)
	var removed := 0
	for i in range(max_keep, entries.size()):
		if DirAccess.remove_absolute(str(entries[i]["path"])) == OK:
			removed += 1
	return removed


static func _is_stale_transfer_entry_name(name: String) -> bool:
	return name.begins_with("ios_export_") \
		or name.begins_with("android_export_") \
		or name.begins_with("transfer_") \
		or name.begins_with("export_") \
		or name.begins_with("single_export_") \
		or name.begins_with("r24_b1_export_") \
		or name.begins_with("zip_snap_")


static func cleanup_stale_transfer_caches(save_dir: String = "", max_backups: int = MAX_BACKUP_ARCHIVES, active_paths: Array[String] = []) -> void:
	var cache_root := ProjectSettings.globalize_path("user://cache")
	if DirAccess.dir_exists_absolute(cache_root):
		prune_backup_archives(cache_root.path_join("backup"), max_backups)
		for dname in DirAccess.get_directories_at(cache_root):
			var ds := str(dname)
			if ds.begins_with("rollback_") or ds.begins_with("single_stage_") \
					or ds.begins_with("retail_export_") or ds.begins_with("format_export_"):
				var full_dir := cache_root.path_join(ds)
				if _is_active_transfer_path(full_dir, active_paths):
					continue
				if ds.begins_with("rollback_") and FileAccess.file_exists(full_dir.path_join(RECOVERY_KEEP_MARKER)):
					continue
				remove_dir_recursive(full_dir)
		for fname in DirAccess.get_files_at(cache_root):
			var fs := str(fname)
			if fs.begins_with("inspect_") or fs.begins_with("single_"):
				var full_f := cache_root.path_join(fs)
				if _is_active_transfer_path(full_f, active_paths):
					continue
				DirAccess.remove_absolute(full_f)
		var transfer_dir := cache_root.path_join("transfer")
		if DirAccess.dir_exists_absolute(transfer_dir):
			for td in DirAccess.get_directories_at(transfer_dir):
				var tds := str(td)
				if _is_stale_transfer_entry_name(tds):
					var full_td := transfer_dir.path_join(tds)
					if _is_active_transfer_path(full_td, active_paths):
						continue
					if FileAccess.file_exists(full_td.path_join(RECOVERY_KEEP_MARKER)):
						continue
					remove_dir_recursive(full_td)
			for tf in DirAccess.get_files_at(transfer_dir):
				var tfs := str(tf)
				if _is_stale_transfer_entry_name(tfs):
					var full_tf := transfer_dir.path_join(tfs)
					if _is_active_transfer_path(full_tf, active_paths):
						continue
					DirAccess.remove_absolute(full_tf)
	if not save_dir.strip_edges().is_empty():
		var save_abs := ProjectSettings.globalize_path(save_dir) if save_dir.contains("://") else save_dir
		if DirAccess.dir_exists_absolute(save_abs):
			for sd in DirAccess.get_directories_at(save_abs):
				if str(sd).begins_with(".import_stage_"):
					var full_sd := save_abs.path_join(str(sd))
					if _is_active_transfer_path(full_sd, active_paths):
						continue
					remove_dir_recursive(full_sd)


static func _remove_stale_slot_thumbnail(save_dir: String, slot: int) -> void:
	if slot < 1 or slot > MAX_VISIBLE_SAVE_SLOTS:
		return
	for ext in [".jpg", ".png", ".bmp"]:
		var thumb_abs := save_dir.path_join("save%d%s" % [slot, ext])
		if FileAccess.file_exists(thumb_abs):
			DirAccess.remove_absolute(thumb_abs)


static func _snapshot_slot_digests(save_dir: String) -> Dictionary:
	var digests: Dictionary = {}
	for slot in range(1, MAX_VISIBLE_SAVE_SLOTS + 1):
		var p := save_dir.path_join("save_%02d.json" % slot)
		if FileAccess.file_exists(p):
			digests[slot] = FileAccess.get_sha256(p)
	return digests


static func _session_matches_save_dir(session_ctrl: Object, save_dir: String) -> bool:
	return _RetailBridge.session_matches_save_dir(session_ctrl, save_dir)


static func _import_slot_file_via_session(tmp_path: String, slot_num: int, is_sav: bool, session_ctrl: Object) -> Dictionary:
	return _RetailBridge.import_slot_file_via_session(tmp_path, slot_num, is_sav, session_ctrl)


static func _import_system_file_via_session(tmp_path: String, orig_leaf_lower: String, target_name: String, session_ctrl: Object) -> Dictionary:
	return _RetailBridge.import_system_file_via_session(tmp_path, orig_leaf_lower, target_name, session_ctrl)


static func apply_save_zip(zip_path: String, save_dir: String, backup_dir: String, session_ctrl: Object = null, create_snapshot: bool = true) -> Dictionary:
	var dir_err := _validate_save_dir(save_dir)
	if not dir_err.is_empty():
		return {"ok": false, "error": dir_err, "imported": 0, "backup_path": "", "rolled_back": false}
	var zip_snap := _snapshot_zip_to_temp(zip_path)
	if not bool(zip_snap.get("ok", false)):
		return {"ok": false, "error": str(zip_snap.get("error", "无法打开压缩包")), "imported": 0, "backup_path": "", "rolled_back": false}
	var snap_zip_path := str(zip_snap.get("path", ""))
	var check := _inspect_zip_snapshot(snap_zip_path, save_dir, session_ctrl, true)
	_release_zip_snapshot(snap_zip_path)
	if not bool(check.get("ok", false)):
		return check
	var entry_files: Dictionary = check.get("entry_files", {})
	var extract_stage := str(check.get("extract_stage", ""))
	check.erase("entry_files")
	check.erase("extract_stage")

	var backup_path := ""
	if create_snapshot or not backup_dir.is_empty():
		var backup := create_import_backup(save_dir, backup_dir)
		if not backup.ok:
			unregister_active_transfer_path(extract_stage)
			remove_dir_recursive(extract_stage)
			return {"ok": false, "error": backup.error, "imported": 0, "backup_path": ""}
		backup_path = backup.backup_path

	var snap: Dictionary = {}
	var snap_dir := ""
	if create_snapshot:
		snap = _snapshot_save_dir(save_dir)
		snap_dir = str(snap.get("dir", ""))
		if not bool(snap.get("ok", false)):
			unregister_active_transfer_path(extract_stage)
			remove_dir_recursive(extract_stage)
			remove_dir_recursive(snap_dir)
			return {"ok": false, "error": "无法创建存档回滚快照", "imported": 0, "backup_path": backup_path, "rolled_back": false}
	var stage_dir := save_dir.path_join(".import_stage_%d_%s" % [Time.get_ticks_usec(), _RetailBridge._rand_hex_suffix()])
	if DirAccess.make_dir_recursive_absolute(stage_dir) != OK:
		unregister_active_transfer_path(extract_stage)
		remove_dir_recursive(extract_stage)
		if create_snapshot:
			remove_dir_recursive(snap_dir)
		return {"ok": false, "error": "无法创建存档导入暂存目录", "imported": 0, "backup_path": backup_path, "rolled_back": false}
	register_active_transfer_path(stage_dir)

	# Import regular slot saves and thumbnails first, then system saves last so authoritative
	# system variables (NG+ var550, clear unlocks) are never overwritten by slot syncs.
	var regular_entries: Array[String] = []
	var system_entries: Array[String] = []
	var global_rpgsave_entry := ""
	for raw_entry_name in entry_files.keys():
		var entry_name := str(raw_entry_name)
		if entry_name.ends_with("/") or is_ignorable_save_archive_entry(entry_name) or not is_valid_save_archive_entry(entry_name):
			continue
		var leaf_lower := entry_name.replace("\\", "/").get_file().to_lower()
		if leaf_lower == "config.rpgsave":
			continue
		if leaf_lower == "global.rpgsave":
			global_rpgsave_entry = entry_name
		elif is_system_entry_name(leaf_lower):
			system_entries.append(entry_name)
		else:
			regular_entries.append(entry_name)

	var ordered_entries: Array[String] = []
	ordered_entries.append_array(regular_entries)
	ordered_entries.append_array(system_entries)

	var imported := 0
	var imported_slots: Dictionary = {}
	var imported_thumb_slots: Dictionary = {}
	var issues: Array[String] = _to_string_array(check.get("issues", []))
	var fail_error := ""
	var total_uncompressed := 0
	var matched_session: Object = session_ctrl if _session_matches_save_dir(session_ctrl, save_dir) else null
	if not global_rpgsave_entry.is_empty():
		var global_read: Dictionary = _RetailBridge._read_staged_entry_bytes(entry_files, global_rpgsave_entry)
		if not global_read["ok"]:
			fail_error = global_read["error"]
		elif global_read["data"].size() > SAVE_ARCHIVE_MAX_ENTRY_BYTES:
			fail_error = "单个文件超过 32 MiB 上限：%s" % _truncate_ui_name(global_rpgsave_entry)
		else:
			var global_bytes: PackedByteArray = global_read["data"]
			total_uncompressed += global_bytes.size()
			if total_uncompressed > SAVE_ARCHIVE_MAX_BYTES:
				fail_error = "解压总大小超过 256 MiB 上限"
			elif not global_bytes.is_empty():
				if not write_bytes_atomic(stage_dir.path_join("global.rpgsave"), global_bytes):
					fail_error = "暂存全局存档元数据失败：global.rpgsave"

	for entry_name in ordered_entries:
		if not fail_error.is_empty():
			break
		var leaf := entry_name.replace("\\", "/").get_file()
		var leaf_lower := leaf.to_lower()
		if leaf_lower in ["global.rpgsave", "config.rpgsave"]:
			continue

		var thumb_slot := thumbnail_slot_from_name(leaf_lower)
		if thumb_slot > 0:
			if thumb_slot > MAX_VISIBLE_SAVE_SLOTS:
				_append_unique_strings(issues, ["已跳过超出 %d 槽显示上限的缩略图 save%d.jpg" % [MAX_VISIBLE_SAVE_SLOTS, thumb_slot]])
				continue
		elif not leaf_lower.ends_with(".rpgsave") and not leaf_lower.ends_with(".sav"):
			var pre_sys_json := retail_system_target_name(leaf_lower)
			if pre_sys_json.is_empty() and leaf_lower != "quicksave.json":
				var pre_j_slot := slot_from_entry_name(leaf_lower)
				if pre_j_slot > MAX_VISIBLE_SAVE_SLOTS:
					_append_unique_strings(issues, ["已跳过超出 %d 槽显示上限的存档 save_%02d" % [MAX_VISIBLE_SAVE_SLOTS, pre_j_slot]])
					continue
		elif not is_system_entry_name(leaf_lower):
			var pre_slot := slot_from_entry_name(leaf_lower)
			if pre_slot > MAX_VISIBLE_SAVE_SLOTS:
				_append_unique_strings(issues, ["已跳过超出 %d 槽显示上限的存档 save_%02d" % [MAX_VISIBLE_SAVE_SLOTS, pre_slot]])
				continue

		var entry_read: Dictionary = _RetailBridge._read_staged_entry_bytes(entry_files, entry_name)
		if not entry_read["ok"]:
			fail_error = entry_read["error"]
			break
		var data: PackedByteArray = entry_read["data"]
		if data.size() > SAVE_ARCHIVE_MAX_ENTRY_BYTES:
			fail_error = "单个文件超过 32 MiB 上限：%s" % _truncate_ui_name(leaf)
			break
		total_uncompressed += data.size()
		if total_uncompressed > SAVE_ARCHIVE_MAX_BYTES:
			fail_error = "解压总大小超过 256 MiB 上限"
			break

		if thumb_slot > 0:
			if not is_valid_jpeg_bytes(data):
				issues.append("跳过无效缩略图：%s" % _truncate_ui_name(leaf))
				continue
			var thumb_name := "save%d.jpg" % thumb_slot
			if not write_bytes_atomic(save_dir.path_join(thumb_name), data):
				fail_error = "写入缩略图失败：%s" % thumb_name
				break
			imported_thumb_slots[thumb_slot] = true
			imported += 1
			continue

		if leaf_lower == "hbox_localstorage.json":
			var tmp_bundle := stage_dir.path_join("bundle_%d.json" % imported)
			if not write_bytes_atomic(tmp_bundle, data):
				fail_error = "暂存 HBOX 存档包失败：%s" % _truncate_ui_name(leaf)
				break
			if matched_session == null or not matched_session.has_method("ImportHboxBundleToSaveDir"):
				fail_error = "当前会话不支持 HBOX 存档包导入"
				break
			var before_digests := _snapshot_slot_digests(save_dir)
			var b_cnt := int(matched_session.call("ImportHboxBundleToSaveDir", tmp_bundle))
			if b_cnt <= 0:
				var raw_err = matched_session.get("LastError")
				var b_err := str(raw_err) if raw_err != null else ""
				fail_error = "导入 HBOX 存档包失败：%s" % (b_err if not b_err.is_empty() else "HBOX 存档包内没有可导入的有效存档")
				break
			var after_digests := _snapshot_slot_digests(save_dir)
			for s_key in after_digests.keys():
				var s_int := int(s_key)
				if not before_digests.has(s_int) or str(before_digests[s_int]) != str(after_digests[s_int]):
					imported_slots[s_int] = true
			imported += b_cnt
			continue

		if leaf_lower.ends_with(".sav") or leaf_lower.ends_with(".rpgsave") or leaf_lower.ends_with(".wsv"):
			if not is_system_entry_name(leaf_lower):
				var pre_slot := slot_from_entry_name(leaf_lower)
				if pre_slot > MAX_VISIBLE_SAVE_SLOTS:
					_append_unique_strings(issues, ["已跳过超出 %d 槽显示上限的存档 save_%02d" % [MAX_VISIBLE_SAVE_SLOTS, pre_slot]])
					continue
			var fmt_res: Dictionary = _RetailBridge.apply_zip_format_entry(stage_dir, leaf, leaf_lower, data, matched_session, imported)
			if not bool(fmt_res.get("ok", false)):
				fail_error = str(fmt_res.get("error", "导入存档失败"))
				break
			var slot_num := int(fmt_res.get("slot_num", -1))
			if slot_num > 0:
				imported_slots[slot_num] = true
			imported += 1
			continue

		var sys_json := retail_system_target_name(leaf_lower)
		var json_slot := -1
		if sys_json.is_empty() and leaf_lower != "quicksave.json":
			json_slot = slot_from_entry_name(leaf_lower)
			if json_slot > MAX_VISIBLE_SAVE_SLOTS:
				_append_unique_strings(issues, ["已跳过超出 %d 槽显示上限的存档 save_%02d" % [MAX_VISIBLE_SAVE_SLOTS, json_slot]])
				continue
		var target_leaf := sys_json if not sys_json.is_empty() else leaf_lower
		if not write_bytes_atomic(save_dir.path_join(target_leaf), data):
			fail_error = "写入存档文件失败：%s" % target_leaf
			break
		if json_slot > 0:
			imported_slots[json_slot] = true
		imported += 1

	unregister_active_transfer_path(stage_dir)
	remove_dir_recursive(stage_dir)
	unregister_active_transfer_path(extract_stage)
	remove_dir_recursive(extract_stage)

	if not fail_error.is_empty():
		var rb := _rollback_save_dir_detailed(save_dir, snap) if create_snapshot else {"ok": false, "error": "", "snapshot_dir": ""}
		return {
			"ok": false,
			"error": fail_error,
			"imported": 0,
			"backup_path": backup_path,
			"rolled_back": bool(rb.get("ok", false)),
			"rollback_error": str(rb.get("error", "")),
			"rollback_dir": str(rb.get("snapshot_dir", "")),
			"issues": issues,
		}

	for imp_slot in imported_slots.keys():
		if not imported_thumb_slots.has(imp_slot):
			_remove_stale_slot_thumbnail(save_dir, int(imp_slot))

	if create_snapshot:
		remove_dir_recursive(snap_dir)
	return {
		"ok": true,
		"error": "",
		"imported": imported,
		"backup_path": backup_path,
		"rolled_back": false,
		"rollback_error": "",
		"rollback_dir": "",
		"issues": issues,
	}


static func apply_single_import_to_slot(inspect_info: Dictionary, path: String, target_slot: int, save_dir: String, session_ctrl: Object = null, create_snapshot: bool = true) -> Dictionary:
	var dir_err := _validate_save_dir(save_dir)
	if not dir_err.is_empty():
		return {"ok": false, "error": dir_err, "imported": 0}
	if target_slot < 1 or target_slot > MAX_VISIBLE_SAVE_SLOTS:
		return {"ok": false, "error": "目标栏位必须在 1..%d 之间" % MAX_VISIBLE_SAVE_SLOTS, "imported": 0}
	var source_kind := str(inspect_info.get("source_kind", "file"))
	var snap_zip_path := ""
	var cd_sizes: Dictionary = {}
	var cd_meta: Dictionary = {}
	if source_kind == "zip":
		var zip_snap := _snapshot_zip_to_temp(path)
		if not bool(zip_snap.get("ok", false)):
			return {"ok": false, "error": str(zip_snap.get("error", "无法打开压缩包")), "imported": 0}
		snap_zip_path = str(zip_snap.get("path", ""))
		var cd_check := _preflight_zip_central_directory(snap_zip_path)
		if not bool(cd_check.get("ok", false)):
			_release_zip_snapshot(snap_zip_path)
			return {"ok": false, "error": str(cd_check.get("error", "无法解析压缩包")), "imported": 0}
		cd_sizes = cd_check.get("entry_sizes", {})
		cd_meta = cd_check.get("entry_meta", {})
	else:
		var size_check := _check_single_file_size(path)
		if not bool(size_check.get("ok", false)):
			return {"ok": false, "error": str(size_check.get("error", "单个存档文件大小超出允许范围")), "imported": 0}
	var snap: Dictionary = {}
	var snap_dir := ""
	if create_snapshot:
		snap = _snapshot_save_dir(save_dir)
		snap_dir = str(snap.get("dir", ""))
		if not bool(snap.get("ok", false)):
			_release_zip_snapshot(snap_zip_path)
			remove_dir_recursive(snap_dir)
			return {"ok": false, "error": "无法创建存档回滚快照", "imported": 0}
	var matched_session: Object = session_ctrl if _session_matches_save_dir(session_ctrl, save_dir) else null
	var issues: Array[String] = []
	var notice := ""
	var thumb_imported := false
	var target_json := "save_%02d.json" % target_slot

	if source_kind == "zip":
		var entry_name := str(inspect_info.get("single_entry_name", ""))
		var thumb_entry := _matching_single_thumbnail(
			str(inspect_info.get("single_thumbnail_entry", "")), slot_from_entry_name(entry_name), issues
		)
		if entry_name.is_empty():
			_release_zip_snapshot(snap_zip_path)
			if create_snapshot:
				remove_dir_recursive(snap_dir)
			return {"ok": false, "error": "压缩包缺少单存档条目", "imported": 0}
		var decl_entry := int(cd_sizes.get(entry_name, -1))
		if decl_entry < 0 or decl_entry > SAVE_ARCHIVE_MAX_ENTRY_BYTES:
			_release_zip_snapshot(snap_zip_path)
			if create_snapshot:
				remove_dir_recursive(snap_dir)
			return {"ok": false, "error": "单个文件超过 32 MiB 上限或目录不一致", "imported": 0}
		if not thumb_entry.is_empty():
			var decl_thumb := int(cd_sizes.get(thumb_entry, -1))
			if decl_thumb < 0 or decl_thumb > SAVE_ARCHIVE_MAX_ENTRY_BYTES:
				_release_zip_snapshot(snap_zip_path)
				if create_snapshot:
					remove_dir_recursive(snap_dir)
				return {"ok": false, "error": "缩略图超过 32 MiB 上限或目录不一致", "imported": 0}
		var global_entry: String = _ZipCodec.find_global_rpgsave_entry(snap_zip_path)
		if not global_entry.is_empty() and not is_valid_save_archive_entry(global_entry):
			global_entry = ""
		var zip_entries: Dictionary = _ZipCodec.read_single_zip_import_entries(snap_zip_path, entry_name, thumb_entry, cd_meta, global_entry)
		_release_zip_snapshot(snap_zip_path)
		if not bool(zip_entries.get("ok", false)):
			if create_snapshot:
				remove_dir_recursive(snap_dir)
			return {"ok": false, "error": str(zip_entries.get("error", "无法打开压缩包")), "imported": 0}
		_append_unique_strings(issues, _to_string_array(zip_entries.get("issues", [])))
		var save_bytes: PackedByteArray = zip_entries.get("save_bytes", PackedByteArray())
		var thumb_bytes: PackedByteArray = zip_entries.get("thumb_bytes", PackedByteArray())
		var global_bytes: PackedByteArray = zip_entries.get("global_bytes", PackedByteArray())
		var pay_res: Dictionary = _RetailBridge.apply_single_zip_payload(save_dir, target_json, target_slot, entry_name, save_bytes, global_bytes, matched_session)
		var ok := bool(pay_res.get("ok", false))
		var err := str(pay_res.get("error", ""))
		notice = str(pay_res.get("notice", ""))
		if not ok:
			var rb1 := _rollback_save_dir_detailed(save_dir, snap) if create_snapshot else {"ok": false, "error": "", "snapshot_dir": ""}
			return {
				"ok": false,
				"error": err if not err.is_empty() else "单存档导入失败",
				"imported": 0,
				"rolled_back": bool(rb1.get("ok", false)),
				"rollback_error": str(rb1.get("error", "")),
				"rollback_dir": str(rb1.get("snapshot_dir", "")),
			}
		if not thumb_bytes.is_empty():
			if is_valid_jpeg_bytes(thumb_bytes):
				var thumb_target := save_dir.path_join("save%d.jpg" % target_slot)
				if write_bytes_atomic(thumb_target, thumb_bytes):
					thumb_imported = true
				else:
					issues.append("缩略图写入失败，已保留存档本体")
			else:
				issues.append("包内缩略图不是有效 JPEG，已跳过")
		if not thumb_imported:
			_remove_stale_slot_thumbnail(save_dir, target_slot)
		if create_snapshot:
			remove_dir_recursive(snap_dir)
		return {
			"ok": true,
			"error": "",
			"imported": 1,
			"slot": target_slot,
			"thumbnail_imported": thumb_imported,
			"notice": notice,
			"issues": issues,
		}

	var fmt_id := str(inspect_info.get("format_id", ""))
	var is_json := fmt_id == "native.json" or detect_import_kind(path) == "json"
	var ok_file := false
	var err_file := ""
	if is_json and not (matched_session != null and matched_session.has_method("ImportSaveFileToSlot")):
		var f_raw := FileAccess.open(path, FileAccess.READ)
		var raw_bytes := f_raw.get_buffer(f_raw.get_length()) if f_raw != null else PackedByteArray()
		if f_raw != null:
			f_raw.close()
		var fb_err: String = _RetailBridge._validate_native_json_bytes_fallback(raw_bytes, false)
		if not fb_err.is_empty():
			ok_file = false
			err_file = fb_err
		else:
			ok_file = write_bytes_atomic(save_dir.path_join(target_json), raw_bytes)
			if not ok_file:
				err_file = "写入 JSON 存档失败"
	else:
		var is_sav := fmt_id == "steam.wolf" or fmt_id == "dlsite.wolf" or path.to_lower().ends_with(".sav")
		var fres := _import_slot_file_via_session(path, target_slot, is_sav, matched_session)
		ok_file = bool(fres.get("ok", false))
		err_file = str(fres.get("error", ""))
		notice = str(fres.get("notice", ""))

	if not ok_file:
		var rb2 := _rollback_save_dir_detailed(save_dir, snap) if create_snapshot else {"ok": false, "error": "", "snapshot_dir": ""}
		return {
			"ok": false,
			"error": err_file if not err_file.is_empty() else "导入存档失败",
			"imported": 0,
			"rolled_back": bool(rb2.get("ok", false)),
			"rollback_error": str(rb2.get("error", "")),
			"rollback_dir": str(rb2.get("snapshot_dir", "")),
		}
	_remove_stale_slot_thumbnail(save_dir, target_slot)
	if create_snapshot:
		remove_dir_recursive(snap_dir)
	return {
		"ok": true,
		"error": "",
		"imported": 1,
		"slot": target_slot,
		"thumbnail_imported": false,
		"notice": notice,
		"issues": issues,
	}


static func apply_system_import(path: String, orig_leaf: String, save_dir: String, session_ctrl: Object = null, inspect_info: Dictionary = {}, create_snapshot: bool = true) -> Dictionary:
	var dir_err := _validate_save_dir(save_dir)
	if not dir_err.is_empty():
		return {"ok": false, "error": dir_err, "imported": 0, "target": "", "notice": ""}
	var source_kind := str(inspect_info.get("source_kind", "file"))
	if source_kind == "zip":
		return apply_save_zip(path, save_dir, ProjectSettings.globalize_path("user://cache/backup") if create_snapshot else "", session_ctrl, create_snapshot)
	var size_check := _check_single_file_size(path)
	if not bool(size_check.get("ok", false)):
		return {"ok": false, "error": str(size_check.get("error", "单个存档文件大小超出允许范围")), "imported": 0, "target": "", "notice": ""}
	var leaf_lower := orig_leaf.get_file().to_lower() if not orig_leaf.is_empty() else path.get_file().to_lower()
	var sys_target := retail_system_target_name(leaf_lower)
	if sys_target.is_empty():
		sys_target = "System.json"
	var snap: Dictionary = {}
	var snap_dir := ""
	if create_snapshot:
		snap = _snapshot_save_dir(save_dir)
		snap_dir = str(snap.get("dir", ""))
		if not bool(snap.get("ok", false)):
			remove_dir_recursive(snap_dir)
			return {"ok": false, "error": "无法创建存档回滚快照", "imported": 0, "target": sys_target, "notice": ""}
	var matched_session: Object = session_ctrl if _session_matches_save_dir(session_ctrl, save_dir) else null
	var fmt_id := str(inspect_info.get("format_id", ""))
	var ok := false
	var err := ""
	var notice := ""
	if fmt_id == "native.json" or detect_import_kind(path) == "json":
		if matched_session != null and matched_session.has_method("ImportSystemSaveFile"):
			var sres := _import_system_file_via_session(path, leaf_lower, sys_target, matched_session)
			ok = bool(sres.get("ok", false))
			err = str(sres.get("error", ""))
			notice = str(sres.get("notice", ""))
		else:
			var f_sys := FileAccess.open(path, FileAccess.READ)
			var raw := f_sys.get_buffer(f_sys.get_length()) if f_sys != null else PackedByteArray()
			if f_sys != null:
				f_sys.close()
			var fb_sys_err: String = _RetailBridge._validate_native_json_bytes_fallback(raw, true)
			if not fb_sys_err.is_empty():
				ok = false
				err = fb_sys_err
			else:
				ok = write_bytes_atomic(save_dir.path_join(sys_target), raw)
				if not ok:
					err = "写入系统档失败"
	else:
		var res := _import_system_file_via_session(path, leaf_lower, sys_target, matched_session)
		ok = bool(res.get("ok", false))
		err = str(res.get("error", ""))
		notice = str(res.get("notice", ""))
	if not ok:
		var rb3 := _rollback_save_dir_detailed(save_dir, snap) if create_snapshot else {"ok": false, "error": "", "snapshot_dir": ""}
		return {
			"ok": false,
			"error": err if not err.is_empty() else "系统档导入失败",
			"imported": 0,
			"target": sys_target,
			"notice": notice,
			"rolled_back": bool(rb3.get("ok", false)),
			"rollback_error": str(rb3.get("error", "")),
			"rollback_dir": str(rb3.get("snapshot_dir", "")),
		}
	if create_snapshot:
		remove_dir_recursive(snap_dir)
	return {
		"ok": true,
		"error": "",
		"imported": 1,
		"target": sys_target,
		"notice": notice,
	}

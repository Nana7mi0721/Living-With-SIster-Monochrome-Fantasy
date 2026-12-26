class_name SaveTransferArchive
extends RefCounted
## Cross-platform save archive validation, content-first inspection, transactional
## ZIP pack/unpack, URI staging, and atomic file writes.

const _ImportStagingQueue := preload("res://presentation/ImportStagingQueue.cs")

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

static var _active_transfer_mutex := Mutex.new()
static var _active_transfer_paths: Dictionary = {}


static func _norm_abs_path(path: String) -> String:
	var clean := path.strip_edges()
	if clean.is_empty():
		return ""
	var abs_p := ProjectSettings.globalize_path(clean) if clean.contains("://") else clean
	abs_p = abs_p.replace("\\", "/").rstrip("/")
	return abs_p.to_lower() if OS.get_name() == "Windows" else abs_p


static func register_active_transfer_path(path: String) -> void:
	var norm := _norm_abs_path(path)
	if norm.is_empty():
		return
	_active_transfer_mutex.lock()
	_active_transfer_paths[norm] = int(_active_transfer_paths.get(norm, 0)) + 1
	_active_transfer_mutex.unlock()


static func unregister_active_transfer_path(path: String) -> void:
	var norm := _norm_abs_path(path)
	if norm.is_empty():
		return
	_active_transfer_mutex.lock()
	if _active_transfer_paths.has(norm):
		var next_cnt := int(_active_transfer_paths[norm]) - 1
		if next_cnt <= 0:
			_active_transfer_paths.erase(norm)
		else:
			_active_transfer_paths[norm] = next_cnt
	_active_transfer_mutex.unlock()


static func _is_active_transfer_path(path: String, extra_active: Array[String] = []) -> bool:
	var norm := _norm_abs_path(path)
	if norm.is_empty():
		return false
	for raw in extra_active:
		var en := _norm_abs_path(raw)
		if not en.is_empty() and (norm == en or norm.begins_with(en + "/") or en.begins_with(norm + "/")):
			return true
	_active_transfer_mutex.lock()
	var matched := false
	for key in _active_transfer_paths.keys():
		var kn := str(key)
		if norm == kn or norm.begins_with(kn + "/") or kn.begins_with(norm + "/"):
			matched = true
			break
	_active_transfer_mutex.unlock()
	return matched


static func unique_backup_path(backup_dir: String) -> String:
	var sec := int(Time.get_unix_time_from_system())
	var usec := Time.get_ticks_usec()
	return backup_dir.path_join("pre_import_backup_%d_%d_%d.zip" % [sec, usec, randi() & 0xFFFF])


static func _unique_temp_path(target_abs: String, tag: String = "part") -> String:
	return "%s.%s.%d.%d.%d.tmp" % [target_abs, tag, OS.get_process_id(), Time.get_ticks_usec(), randi()]


static func _truncate_ui_name(raw: String, max_len: int = MAX_UI_ENTRY_NAME_LEN) -> String:
	var clean := raw.replace("\r", " ").replace("\n", " ")
	if clean.length() <= max_len:
		return clean
	return clean.substr(0, maxi(1, max_len - 1)) + "…"


static func _validate_save_dir(save_dir: String) -> String:
	var clean := save_dir.strip_edges()
	if clean.is_empty():
		return "存档目录路径为空，已拒绝写入"
	var resolved := ProjectSettings.globalize_path(clean) if clean.contains("://") else clean
	if resolved.strip_edges().is_empty() or not resolved.is_absolute_path():
		return "存档目录必须为有效绝对路径，已拒绝写入"
	return ""


static func _swap_commit_part_file(part_abs: String, target_abs: String) -> bool:
	# Fallback for filesystems where rename_absolute cannot overwrite an existing target directly;
	# isolate the swap suffix so disaster-recovery .bak files are never touched.
	var swap_abs := _unique_temp_path(target_abs, "swap")
	if FileAccess.file_exists(swap_abs):
		if DirAccess.remove_absolute(swap_abs) != OK:
			DirAccess.remove_absolute(part_abs)
			return false
	if DirAccess.rename_absolute(target_abs, swap_abs) != OK:
		DirAccess.remove_absolute(part_abs)
		return false
	if DirAccess.rename_absolute(part_abs, target_abs) != OK:
		var restore_err := DirAccess.rename_absolute(swap_abs, target_abs)
		DirAccess.remove_absolute(part_abs)
		if restore_err != OK:
			push_warning("[SaveTransferArchive] swap rollback failed for %s (backup kept at %s)" % [target_abs.replace("\\", "/").get_file(), swap_abs.replace("\\", "/").get_file()])
		return false
	if FileAccess.file_exists(swap_abs):
		DirAccess.remove_absolute(swap_abs)
	return true


static func _commit_part_file(part_abs: String, target_abs: String) -> bool:
	if part_abs.strip_edges().is_empty() or target_abs.strip_edges().is_empty():
		return false
	if DirAccess.rename_absolute(part_abs, target_abs) == OK:
		return true
	if not FileAccess.file_exists(target_abs):
		DirAccess.remove_absolute(part_abs)
		return false
	return _swap_commit_part_file(part_abs, target_abs)


static func write_bytes_atomic(target_path: String, bytes: PackedByteArray) -> bool:
	var clean := target_path.strip_edges()
	if clean.is_empty():
		return false
	var target_abs := ProjectSettings.globalize_path(clean) if clean.contains("://") else clean
	var base_dir := target_abs.get_base_dir()
	if base_dir.is_empty() or not target_abs.is_absolute_path():
		return false
	var dir_err := DirAccess.make_dir_recursive_absolute(base_dir)
	if dir_err != OK:
		return false
	var part_abs := _unique_temp_path(target_abs, "part")
	var f := FileAccess.open(part_abs, FileAccess.WRITE)
	if f == null:
		return false
	var ok := f.store_buffer(bytes) and f.get_error() == OK
	if ok:
		f.flush()
		ok = f.get_error() == OK
	f.close()
	if not ok:
		DirAccess.remove_absolute(part_abs)
		return false
	return _commit_part_file(part_abs, target_abs)


static func write_text_atomic(target_path: String, content: String) -> bool:
	var clean := target_path.strip_edges()
	if clean.is_empty():
		return false
	var target_abs := ProjectSettings.globalize_path(clean) if clean.contains("://") else clean
	var base_dir := target_abs.get_base_dir()
	if base_dir.is_empty() or not target_abs.is_absolute_path():
		return false
	var dir_err := DirAccess.make_dir_recursive_absolute(base_dir)
	if dir_err != OK:
		return false
	var part_abs := _unique_temp_path(target_abs, "part")
	var f := FileAccess.open(part_abs, FileAccess.WRITE)
	if f == null:
		return false
	var ok := f.store_string(content) and f.get_error() == OK
	if ok:
		f.flush()
		ok = f.get_error() == OK
	f.close()
	if not ok:
		DirAccess.remove_absolute(part_abs)
		return false
	return _commit_part_file(part_abs, target_abs)


static func _is_ascii_digits(text: String) -> bool:
	if text.is_empty():
		return false
	for i in range(text.length()):
		var c := text.unicode_at(i)
		if c < 48 or c > 57:
			return false
	return true


static func is_safe_save_archive_path(entry_name: String) -> bool:
	if entry_name.is_empty() or entry_name != entry_name.strip_edges():
		return false
	var norm := entry_name.replace("\\", "/")
	if norm.begins_with("/") or norm.ends_with("/"):
		return false
	if entry_name.to_utf8_buffer().has(0) or norm.contains(":"):
		return false
	var parts := norm.split("/", false)
	if parts.is_empty():
		return false
	for part in parts:
		if part.is_empty() or part != part.strip_edges() or part == "." or part == "..":
			return false
	return true


static func is_ignorable_save_archive_entry(entry_name: String) -> bool:
	if not is_safe_save_archive_path(entry_name):
		return false
	var parts := entry_name.replace("\\", "/").strip_edges().split("/", false)
	if parts[0].to_lower() == "__macosx":
		return true
	var file_name := parts[-1].to_lower()
	if file_name.begins_with("._") or file_name.ends_with(".bak") or file_name.ends_with(".tmp"):
		return true
	return file_name in [
		"steam_autocloud.vdf",
		"remotecache.vdf",
		".ds_store",
		"thumbs.db",
		"desktop.ini",
		"bg_resume.json",
		"bg_resume.json.bak",
	]


static func retail_system_target_name(file_name: String) -> String:
	match file_name.get_file().to_lower():
		"system.sav", "system.json":
			return "System.json"
		"system2.sav", "system2.json":
			return "system2.json"
		_:
			return ""


static func is_system_entry_name(file_name: String) -> bool:
	var lower := file_name.get_file().to_lower()
	return not retail_system_target_name(lower).is_empty() or lower == "common.rpgsave"


static func retail_sav_slot_from_name(file_name: String) -> int:
	var lower := file_name.get_file().to_lower()
	if lower.begins_with("savedata") and lower.ends_with(".sav") and lower.length() == 14:
		var digits := lower.substr(8, 2)
		if _is_ascii_digits(digits):
			var slot := int(digits)
			if slot >= 1 and slot <= 99:
				return slot
	return -1


static func slot_from_entry_name(file_name: String) -> int:
	var lower := file_name.get_file().to_lower()
	var sav_slot := retail_sav_slot_from_name(lower)
	if sav_slot > 0:
		return sav_slot
	if lower.begins_with("save_") and lower.ends_with(".json") and lower.length() == 12:
		var j_digits := lower.substr(5, 2)
		if _is_ascii_digits(j_digits):
			var j_slot := int(j_digits)
			if j_slot >= 1 and j_slot <= 99:
				return j_slot
	if lower.begins_with("file") and lower.ends_with(".rpgsave"):
		var r_digits := lower.substr(4, lower.length() - 12)
		if r_digits.length() >= 1 and r_digits.length() <= 2 and _is_ascii_digits(r_digits):
			var r_slot := int(r_digits)
			if r_slot >= 1 and r_slot <= 99:
				return r_slot
	if lower.begins_with("slot") and lower.ends_with(".wsv"):
		var w_digits := lower.substr(4, lower.length() - 8)
		if w_digits.length() >= 1 and w_digits.length() <= 2 and _is_ascii_digits(w_digits):
			var w_slot := int(w_digits)
			if w_slot >= 1 and w_slot <= 99:
				return w_slot
	return -1


static func thumbnail_slot_from_name(file_name: String) -> int:
	var lower := file_name.get_file().to_lower()
	var ext_len := 0
	if lower.ends_with(".jpeg"):
		ext_len = 5
	elif lower.ends_with(".jpg"):
		ext_len = 4
	else:
		return -1
	if not lower.begins_with("save"):
		return -1
	var digits := lower.substr(4, lower.length() - 4 - ext_len)
	if digits.length() < 1 or digits.length() > 2 or not _is_ascii_digits(digits):
		return -1
	var slot := int(digits)
	return slot if slot >= 1 and slot <= 99 else -1


static func is_valid_jpeg_bytes(data: PackedByteArray) -> bool:
	if data.size() < 4:
		return false
	if data[0] != 0xFF or data[1] != 0xD8 or data[2] != 0xFF:
		return false
	var end := data.size() - 1
	while end >= 3 and data[end] == 0x00:
		end -= 1
	return end >= 3 and data[end - 1] == 0xFF and data[end] == 0xD9


static func is_valid_save_archive_entry(entry_name: String) -> bool:
	if not is_safe_save_archive_path(entry_name):
		return false
	var parts := entry_name.replace("\\", "/").strip_edges().split("/", false)
	var file_name := parts[-1].to_lower()
	if file_name == "quicksave.json" or is_system_entry_name(file_name):
		return true
	if file_name in ["global.rpgsave", "config.rpgsave", "hbox_localstorage.json"]:
		return true
	if slot_from_entry_name(file_name) > 0:
		return true
	if thumbnail_slot_from_name(file_name) > 0:
		return true
	return false


static func _is_pure_base64_or_text(buf: PackedByteArray) -> bool:
	if buf.is_empty():
		return false
	for b in buf:
		var is_alnum := (b >= 0x30 and b <= 0x39) or (b >= 0x41 and b <= 0x5A) or (b >= 0x61 and b <= 0x7A)
		var is_b64_sym := b == 0x2B or b == 0x2F or b == 0x3D or b == 0x2D or b == 0x5F
		var is_ws := b == 0x20 or b == 0x09 or b == 0x0A or b == 0x0D
		if not (is_alnum or is_b64_sym or is_ws):
			return false
	return true


static func _looks_like_wolf_sav_head(head: PackedByteArray) -> bool:
	if head.size() <= 0x14 or _is_pure_base64_or_text(head):
		return false
	# WOLF .sav encrypts byte 0x14 (StartByte = 0x19) via 3 LCG passes seeded by raw[0], raw[3], raw[9].
	var dec20: int = int(head[0x14])
	var seeds: Array[int] = [int(head[0]), int(head[3]), int(head[9])]
	for seed_byte: int in seeds:
		var state: int = (seed_byte * 214013 + 2531011) & 0xFFFFFFFF
		var rand_val: int = (state >> 16) & 0x7FFF
		dec20 ^= (rand_val >> 12) & 0xFF
	return dec20 == 0x19


static func detect_import_kind(file_path: String) -> String:
	var f := FileAccess.open(file_path, FileAccess.READ)
	if f == null:
		return "unknown"
	var head := f.get_buffer(64)
	f.close()
	if head.is_empty():
		return "unknown"
	if head.size() >= 2 and head[0] == 0x50 and head[1] == 0x4B:
		return "zip"
	var i := 0
	if head.size() >= 3 and head[0] == 0xEF and head[1] == 0xBB and head[2] == 0xBF:
		i = 3
	while i < head.size():
		var b := head[i]
		if b == 0x20 or b == 0x09 or b == 0x0A or b == 0x0D:
			i += 1
			continue
		if b == 0x7B: # '{'
			return "json"
		break
	if _looks_like_wolf_sav_head(head):
		return "sav"
	return "binary_or_text"


static func remove_dir_recursive(dir_path: String) -> void:
	var dir := DirAccess.open(dir_path)
	if dir == null:
		return
	dir.include_hidden = true
	dir.list_dir_begin()
	var entry := dir.get_next()
	while entry != "":
		if entry != "." and entry != "..":
			var child := dir_path.path_join(entry)
			if dir.current_is_dir():
				remove_dir_recursive(child)
			else:
				DirAccess.remove_absolute(child)
		entry = dir.get_next()
	dir.list_dir_end()
	DirAccess.remove_absolute(dir_path)


static func save_transfer_files(save_dir: String) -> PackedStringArray:
	var result := PackedStringArray()
	var dir := DirAccess.open(save_dir)
	if dir == null:
		return result
	dir.list_dir_begin()
	var entry := dir.get_next()
	while entry != "":
		if not dir.current_is_dir() and is_valid_save_archive_entry(entry):
			result.append(entry)
		entry = dir.get_next()
	dir.list_dir_end()
	result.sort()
	return result


static func _default_format_label(format_id: String) -> String:
	match format_id:
		"steam.wolf":
			return "Steam 版（WOLF .sav）"
		"dlsite.wolf":
			return "DLsite 日文版（WOLF .sav）"
		"hbox.rmmv":
			return "HBOX 安卓版（RPG Maker MV）"
		"r24.wsv":
			return "Unity 重制版 R24（.wsv）"
		"r24.z1":
			return "Unity 重制版 R24（WOLFSAVE-Z1）"
		"r24.b1":
			return "Unity 重制版 R24 整包（WOLFSAVE-B1）"
		"native.json":
			return "重制版原生存档（JSON）"
		"mixed":
			return "混合格式存档包"
		_:
			return "未知格式"


static func _to_string_array(raw: Variant) -> Array[String]:
	var out: Array[String] = []
	if raw is Array:
		for item in raw:
			var s := str(item).strip_edges()
			if not s.is_empty() and not out.has(s):
				out.append(s)
	return out


static func _to_int_array(raw: Variant) -> Array[int]:
	var out: Array[int] = []
	if raw is Array:
		for item in raw:
			var n := int(item)
			if n >= 1 and n <= 99 and not out.has(n):
				out.append(n)
	out.sort()
	return out


static func _append_unique_strings(dst: Array[String], src: Array[String]) -> void:
	for s in src:
		if not s.is_empty() and not dst.has(s):
			dst.append(s)


static func _probe_via_session(file_path: String, session_ctrl: Object) -> Dictionary:
	if session_ctrl == null or not session_ctrl.has_method("ProbeSaveFile"):
		return {}
	var raw := str(session_ctrl.call("ProbeSaveFile", file_path))
	if raw.is_empty():
		return {}
	var parsed: Variant = JSON.parse_string(raw)
	if parsed is Dictionary:
		return parsed
	return {}


static func _is_hbox_bundle_dict(d: Dictionary) -> bool:
	for k in d.keys():
		var ks := str(k)
		if ks.begins_with("RPG File") or ks == "RPG Global" or ks == "RPG Common" or ks == "RPG Config":
			return true
	return false


static func _hbox_bundle_slots(d: Dictionary) -> Array[int]:
	var slots: Array[int] = []
	for k in d.keys():
		var ks := str(k)
		if ks.begins_with("RPG File") and not ks.ends_with("bak"):
			var num_str := ks.substr(8)
			if _is_ascii_digits(num_str):
				var n := int(num_str)
				if n >= 1 and n <= 99 and not slots.has(n):
					slots.append(n)
	slots.sort()
	return slots


static func export_retail_sav_zip(dest_zip: String, session_ctrl: Object) -> Dictionary:
	if session_ctrl == null or not session_ctrl.has_method("ExportAllToRetailSavDir"):
		return {"ok": false, "error": "当前会话不支持原版 .sav 导出", "count": 0, "path": ""}
	var stage_dir := ProjectSettings.globalize_path("user://cache/retail_export_%d" % Time.get_ticks_usec())
	var exported_count := int(session_ctrl.call("ExportAllToRetailSavDir", stage_dir, true))
	if exported_count <= 0:
		var err := str(session_ctrl.get("LastError"))
		remove_dir_recursive(stage_dir)
		return {"ok": false, "error": err if not err.is_empty() else "当前存档目录没有可导出的槽位", "count": 0, "path": ""}
	var zip_res := export_saves_zip(stage_dir, dest_zip)
	remove_dir_recursive(stage_dir)
	return zip_res


static func export_format_zip(format_id: String, dest_zip_path: String, session_ctrl: Object, include_thumbnails: bool = true) -> Dictionary:
	if session_ctrl != null and session_ctrl.has_method("ExportAllToFormatDir"):
		var stage_dir := ProjectSettings.globalize_path("user://cache/format_export_%d" % Time.get_ticks_usec())
		var exported_count := int(session_ctrl.call("ExportAllToFormatDir", format_id, stage_dir, include_thumbnails))
		if exported_count <= 0:
			var err := str(session_ctrl.get("LastError"))
			remove_dir_recursive(stage_dir)
			return {"ok": false, "error": err if not err.is_empty() else "当前存档目录没有可导出的槽位", "count": 0, "path": ""}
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


## Stream a staged local file out to a SAF content:// or virtual URI destination.
static func commit_staged_file_to_uri(staged_abs: String, dest_uri: String) -> bool:
	if staged_abs.is_empty() or dest_uri.is_empty():
		return false
	var src := FileAccess.open(staged_abs, FileAccess.READ)
	if src == null:
		return false
	var dst := FileAccess.open(dest_uri, FileAccess.WRITE)
	if dst == null:
		src.close()
		return false
	var ok := true
	while true:
		var buf := src.get_buffer(URI_COPY_CHUNK_BYTES)
		if buf.is_empty():
			if not src.eof_reached():
				ok = false
			break
		if not dst.store_buffer(buf) or dst.get_error() != OK:
			ok = false
			break
		if src.eof_reached():
			break
	if ok:
		dst.flush()
	if dst.get_error() != OK:
		ok = false
	dst.close()
	src.close()
	if not ok and not dest_uri.begins_with("content://"):
		var dest_abs := ProjectSettings.globalize_path(dest_uri) if dest_uri.contains("://") else dest_uri
		if FileAccess.file_exists(dest_abs):
			DirAccess.remove_absolute(dest_abs)
	return ok


static func export_saves_zip(save_dir: String, dest_zip: String) -> Dictionary:
	var dir_err := _validate_save_dir(save_dir)
	if not dir_err.is_empty():
		return {"ok": false, "error": dir_err, "count": 0, "path": ""}
	var files := save_transfer_files(save_dir)
	if files.is_empty():
		return {"ok": false, "error": "当前存档目录没有可导出的存档文件", "count": 0, "path": ""}
	var is_content_uri := dest_zip.begins_with("content://")
	var target_abs := dest_zip
	if is_content_uri:
		var transfer_dir := ProjectSettings.globalize_path("user://cache/transfer")
		if DirAccess.make_dir_recursive_absolute(transfer_dir) != OK:
			return {"ok": false, "error": "无法创建导出缓存目录", "count": 0, "path": ""}
		target_abs = transfer_dir.path_join("export_%d.zip" % Time.get_ticks_usec())
	else:
		if target_abs.contains("://"):
			target_abs = ProjectSettings.globalize_path(target_abs)
		if DirAccess.make_dir_recursive_absolute(target_abs.get_base_dir()) != OK:
			return {"ok": false, "error": "无法创建导出目录", "count": 0, "path": ""}
	var tmp_zip := _unique_temp_path(target_abs, "zip")
	var packer := ZIPPacker.new()
	if packer.open(tmp_zip) != OK:
		return {"ok": false, "error": "无法创建压缩包文件", "count": 0, "path": ""}
	var count := 0
	for name in files:
		var f := FileAccess.open(save_dir.path_join(name), FileAccess.READ)
		if f == null:
			continue
		var expected_len := f.get_length()
		var data := f.get_buffer(expected_len)
		var read_err := f.get_error()
		f.close()
		if read_err != OK or data.size() != expected_len:
			packer.close()
			DirAccess.remove_absolute(tmp_zip)
			return {"ok": false, "error": "读取存档文件失败：%s" % name, "count": 0, "path": ""}
		if packer.start_file(name) != OK:
			packer.close()
			DirAccess.remove_absolute(tmp_zip)
			return {"ok": false, "error": "写入压缩包失败（可能磁盘空间不足）", "count": 0, "path": ""}
		if packer.write_file(data) != OK:
			packer.close_file()
			packer.close()
			DirAccess.remove_absolute(tmp_zip)
			return {"ok": false, "error": "写入压缩包失败（可能磁盘空间不足）", "count": 0, "path": ""}
		if packer.close_file() != OK:
			packer.close()
			DirAccess.remove_absolute(tmp_zip)
			return {"ok": false, "error": "写入压缩包失败（可能磁盘空间不足）", "count": 0, "path": ""}
		count += 1
	if packer.close() != OK:
		DirAccess.remove_absolute(tmp_zip)
		return {"ok": false, "error": "写入压缩包失败（可能磁盘空间不足）", "count": 0, "path": ""}
	if count == 0:
		DirAccess.remove_absolute(tmp_zip)
		return {"ok": false, "error": "未能读取任何存档内容", "count": 0, "path": ""}
	if is_content_uri:
		var committed := commit_staged_file_to_uri(tmp_zip, dest_zip)
		DirAccess.remove_absolute(tmp_zip)
		if not committed:
			return {"ok": false, "error": "无法写入目标导出路径", "count": 0, "path": ""}
		return {"ok": true, "error": "", "count": count, "path": dest_zip}
	if not _commit_part_file(tmp_zip, target_abs):
		return {"ok": false, "error": "无法写入目标导出路径", "count": 0, "path": ""}
	return {"ok": true, "error": "", "count": count, "path": dest_zip}


static func _u16le(buf: PackedByteArray, off: int) -> int:
	return int(buf[off]) | (int(buf[off + 1]) << 8)


static func _u32le(buf: PackedByteArray, off: int) -> int:
	return int(buf[off]) | (int(buf[off + 1]) << 8) | (int(buf[off + 2]) << 16) | (int(buf[off + 3]) << 24)


static func _u64le(buf: PackedByteArray, off: int) -> int:
	var lo := _u32le(buf, off)
	var hi := _u32le(buf, off + 4)
	if hi < 0 or hi >= 0x80000000:
		return -1
	return lo | (hi << 32)


static func _is_valid_utf8(bytes: PackedByteArray) -> bool:
	var i := 0
	var n := bytes.size()
	while i < n:
		var b0 := bytes[i]
		if b0 <= 0x7F:
			i += 1
		elif b0 >= 0xC2 and b0 <= 0xDF:
			if i + 1 >= n:
				return false
			var b1 := bytes[i + 1]
			if b1 < 0x80 or b1 > 0xBF:
				return false
			i += 2
		elif b0 >= 0xE0 and b0 <= 0xEF:
			if i + 2 >= n:
				return false
			var b1 := bytes[i + 1]
			var b2 := bytes[i + 2]
			if (b0 == 0xE0 and b1 < 0xA0) or (b0 == 0xED and b1 > 0x9F) or b1 < 0x80 or b1 > 0xBF or b2 < 0x80 or b2 > 0xBF:
				return false
			i += 3
		elif b0 >= 0xF0 and b0 <= 0xF4:
			if i + 3 >= n:
				return false
			var b1 := bytes[i + 1]
			var b2 := bytes[i + 2]
			var b3 := bytes[i + 3]
			if (b0 == 0xF0 and b1 < 0x90) or (b0 == 0xF4 and b1 > 0x8F) or b1 < 0x80 or b1 > 0xBF or b2 < 0x80 or b2 > 0xBF or b3 < 0x80 or b3 > 0xBF:
				return false
			i += 4
		else:
			return false
	return true


static func _snapshot_zip_to_temp(zip_path: String) -> Dictionary:
	var f := FileAccess.open(zip_path, FileAccess.READ)
	if f == null:
		return {"ok": false, "error": "无法打开压缩包"}
	var file_bytes := f.get_length()
	if file_bytes <= 0:
		f.close()
		return {"ok": false, "error": "压缩包为空文件"}
	if file_bytes < 4:
		f.close()
		return {"ok": false, "error": "压缩包不完整或已被截断"}
	if file_bytes > SAVE_ARCHIVE_MAX_BYTES:
		f.close()
		return {"ok": false, "error": "压缩包体积超出允许范围（上限 256 MiB）"}
	var magic := f.get_buffer(4)
	if magic.size() < 4 or magic[0] != 0x50 or magic[1] != 0x4B:
		f.close()
		return {"ok": false, "error": "无效的 ZIP 压缩包签名"}
	var snap_dir := ProjectSettings.globalize_path("user://cache/transfer")
	if DirAccess.make_dir_recursive_absolute(snap_dir) != OK:
		f.close()
		return {"ok": false, "error": "无法创建 ZIP 快照目录"}
	var snap_path := snap_dir.path_join("zip_snap_%d_%d_%d.zip" % [OS.get_process_id(), Time.get_ticks_usec(), randi() & 0xFFFF])
	var dst := FileAccess.open(snap_path, FileAccess.WRITE)
	if dst == null:
		f.close()
		return {"ok": false, "error": "无法创建 ZIP 快照文件"}
	register_active_transfer_path(snap_path)
	var copied := magic.size()
	if not dst.store_buffer(magic) or dst.get_error() != OK:
		dst.close()
		f.close()
		_release_zip_snapshot(snap_path)
		return {"ok": false, "error": "写入 ZIP 快照失败"}
	while true:
		var chunk := f.get_buffer(URI_COPY_CHUNK_BYTES)
		if chunk.is_empty():
			if f.eof_reached():
				break
			dst.close()
			f.close()
			_release_zip_snapshot(snap_path)
			return {"ok": false, "error": "读取 ZIP 压缩包失败"}
		copied += chunk.size()
		if copied > SAVE_ARCHIVE_MAX_BYTES:
			dst.close()
			f.close()
			_release_zip_snapshot(snap_path)
			return {"ok": false, "error": "压缩包体积超出允许范围（上限 256 MiB）"}
		if not dst.store_buffer(chunk) or dst.get_error() != OK:
			dst.close()
			f.close()
			_release_zip_snapshot(snap_path)
			return {"ok": false, "error": "写入 ZIP 快照失败"}
		if f.eof_reached():
			break
	dst.flush()
	var write_err := dst.get_error()
	dst.close()
	f.close()
	if write_err != OK or copied < 22:
		_release_zip_snapshot(snap_path)
		return {"ok": false, "error": "压缩包不完整或已被截断"}
	return {"ok": true, "path": snap_path}


static func _release_zip_snapshot(snap_path: String) -> void:
	if snap_path.is_empty():
		return
	unregister_active_transfer_path(snap_path)
	if FileAccess.file_exists(snap_path):
		DirAccess.remove_absolute(snap_path)


static func _read_zip_entry_checked(f: FileAccess, entry_name: String, meta: Dictionary, max_entry_bytes: int, inflater: Object = null) -> Dictionary:
	var declared_size := int(meta.get("uncomp_size", -1))
	var comp_size := int(meta.get("comp_size", -1))
	var method := int(meta.get("method", -1))
	var data_offset := int(meta.get("data_offset", -1))
	var cd_offset := int(meta.get("cd_offset", -1))
	var expected_crc32 := int(meta.get("crc32", -1))
	if declared_size < 0 or declared_size > max_entry_bytes:
		return {"ok": false, "error": "单个文件超过 32 MiB 上限或目录不一致：%s" % _truncate_ui_name(entry_name)}
	var data := PackedByteArray()
	if method == 0:
		if comp_size != declared_size or data_offset < 0 or (cd_offset >= 0 and data_offset + comp_size > cd_offset):
			return {"ok": false, "error": "ZIP 条目边界无效：%s" % _truncate_ui_name(entry_name)}
		if comp_size > 0:
			f.seek(data_offset)
			data = f.get_buffer(comp_size)
	elif method == 8:
		if comp_size < 0 or comp_size > max_entry_bytes + SAVE_ARCHIVE_MAX_DEFLATE_COMP_SLACK:
			return {"ok": false, "error": "ZIP 条目压缩大小超出允许范围：%s" % _truncate_ui_name(entry_name)}
		if data_offset < 0 or (cd_offset >= 0 and data_offset + comp_size > cd_offset):
			return {"ok": false, "error": "ZIP 条目边界无效：%s" % _truncate_ui_name(entry_name)}
		if declared_size == 0 and comp_size > 2:
			return {"ok": false, "error": "检测到异常压缩条目：%s" % _truncate_ui_name(entry_name)}
		if declared_size > 0 and comp_size == 0:
			return {"ok": false, "error": "检测到异常压缩条目：%s" % _truncate_ui_name(entry_name)}
		f.seek(data_offset)
		var comp_bytes := f.get_buffer(comp_size) if comp_size > 0 else PackedByteArray()
		if comp_bytes.size() != comp_size:
			return {"ok": false, "error": "读取 ZIP 压缩数据失败：%s" % _truncate_ui_name(entry_name)}
		var helper: Object = inflater if inflater != null else _ImportStagingQueue.new()
		if helper == null or not helper.has_method("InflateZipEntryBounded"):
			return {"ok": false, "error": "ZIP 有界解压组件不可用：%s" % _truncate_ui_name(entry_name)}
		var inflated: Dictionary = helper.call("InflateZipEntryBounded", comp_bytes, max_entry_bytes, declared_size, expected_crc32)
		if not bool(inflated.get("ok", false)):
			var err_msg := str(inflated.get("error", "ZIP 条目解压失败"))
			return {"ok": false, "error": "%s：%s" % [err_msg, _truncate_ui_name(entry_name)]}
		data = inflated.get("data", PackedByteArray())
	else:
		return {"ok": false, "error": "不支持的 ZIP 压缩方式：%s" % _truncate_ui_name(entry_name)}
	if data.size() > max_entry_bytes:
		return {"ok": false, "error": "单个文件超过 32 MiB 上限：%s" % _truncate_ui_name(entry_name)}
	if data.size() != declared_size:
		return {"ok": false, "error": "ZIP 条目解压长度与目录不一致：%s" % _truncate_ui_name(entry_name)}
	return {"ok": true, "data": data}


static func _preflight_zip_central_directory(zip_path: String) -> Dictionary:
	var f := FileAccess.open(zip_path, FileAccess.READ)
	if f == null:
		return {"ok": false, "error": "无法打开压缩包"}
	var file_bytes := f.get_length()
	if file_bytes <= 0:
		f.close()
		return {"ok": false, "error": "压缩包为空文件"}
	if file_bytes < 22:
		f.close()
		return {"ok": false, "error": "压缩包不完整或已被截断"}
	if file_bytes > SAVE_ARCHIVE_MAX_BYTES:
		f.close()
		return {"ok": false, "error": "压缩包体积超出允许范围（上限 256 MiB）"}
	var search_len := mini(file_bytes, 22 + 65535)
	var search_start := file_bytes - search_len
	f.seek(search_start)
	var tail := f.get_buffer(search_len)
	if tail.size() != search_len:
		f.close()
		return {"ok": false, "error": "无效的 ZIP 压缩包目录"}
	var eocd_tail_off := -1
	var eocd_pos := -1
	var valid_eocd_count := 0
	var extra_eocd_positions: Array[int] = []
	for i in range(tail.size() - 22, -1, -1):
		if tail[i] == 0x50 and tail[i + 1] == 0x4B and tail[i + 2] == 0x05 and tail[i + 3] == 0x06:
			var comment_len := _u16le(tail, i + 20)
			if i + 22 + comment_len == tail.size():
				valid_eocd_count += 1
				if eocd_pos < 0:
					eocd_tail_off = i
					eocd_pos = search_start + i
			elif eocd_pos >= 0:
				extra_eocd_positions.append(i)
	if eocd_pos < 0:
		f.close()
		return {"ok": false, "error": "无效的 ZIP 压缩包目录"}
	if valid_eocd_count > 1:
		f.close()
		return {"ok": false, "error": "检测到异常多 EOCD 签名，已拒绝可疑 ZIP 压缩包"}
	for alt_off in extra_eocd_positions:
		var alt_pos := search_start + alt_off
		var alt_cd_size := _u32le(tail, alt_off + 12)
		var alt_cd_off := _u32le(tail, alt_off + 16)
		if alt_cd_size > 0 and alt_cd_off >= 0 and alt_cd_off + alt_cd_size <= alt_pos:
			f.seek(alt_cd_off)
			var sig := f.get_buffer(4)
			if sig.size() == 4 and sig[0] == 0x50 and sig[1] == 0x4B and sig[2] == 0x01 and sig[3] == 0x02:
				f.close()
				return {"ok": false, "error": "检测到异常多 EOCD 签名，已拒绝可疑 ZIP 压缩包"}
	var disk_num := _u16le(tail, eocd_tail_off + 4)
	var cd_disk := _u16le(tail, eocd_tail_off + 6)
	var disk_entries := _u16le(tail, eocd_tail_off + 8)
	var cd_total := _u16le(tail, eocd_tail_off + 10)
	var cd_size := _u32le(tail, eocd_tail_off + 12)
	var cd_offset := _u32le(tail, eocd_tail_off + 16)
	var cd_limit := eocd_pos
	var has_z64_sentinel := (
		disk_num == 0xFFFF
		or cd_disk == 0xFFFF
		or disk_entries == 0xFFFF
		or cd_total == 0xFFFF
		or cd_size == 0xFFFFFFFF
		or cd_offset == 0xFFFFFFFF
	)
	if eocd_pos >= 20:
		var loc_buf := PackedByteArray()
		if eocd_tail_off >= 20:
			loc_buf = tail.slice(eocd_tail_off - 20, eocd_tail_off)
		else:
			f.seek(eocd_pos - 20)
			loc_buf = f.get_buffer(20)
		var has_z64_loc := (
			loc_buf.size() == 20
			and loc_buf[0] == 0x50
			and loc_buf[1] == 0x4B
			and loc_buf[2] == 0x06
			and loc_buf[3] == 0x07
		)
		if has_z64_loc and not has_z64_sentinel:
			f.close()
			return {"ok": false, "error": "检测到异常 ZIP64 定位器，已拒绝可疑 ZIP 压缩包"}
	if has_z64_sentinel:
		# ZIP64 EOCD (56 B) precedes the 20 B Locator right before EOCD.
		if eocd_pos < 76:
			f.close()
			return {"ok": false, "error": "无效的 ZIP64 目录"}
		f.seek(eocd_pos - 20)
		var loc := f.get_buffer(20)
		if loc.size() != 20 or loc[0] != 0x50 or loc[1] != 0x4B or loc[2] != 0x06 or loc[3] != 0x07:
			f.close()
			return {"ok": false, "error": "无效的 ZIP64 定位器"}
		var z64_off := _u64le(loc, 8)
		if z64_off < 0 or z64_off > eocd_pos - 76:
			f.close()
			return {"ok": false, "error": "无效的 ZIP64 偏移"}
		f.seek(z64_off)
		var z64 := f.get_buffer(56)
		if z64.size() != 56 or z64[0] != 0x50 or z64[1] != 0x4B or z64[2] != 0x06 or z64[3] != 0x06:
			f.close()
			return {"ok": false, "error": "无效的 ZIP64 EOCD"}
		disk_num = _u32le(z64, 16)
		cd_disk = _u32le(z64, 20)
		cd_total = _u64le(z64, 32)
		cd_size = _u64le(z64, 40)
		cd_offset = _u64le(z64, 48)
		cd_limit = z64_off
	if disk_num != 0 or cd_disk != 0:
		f.close()
		return {"ok": false, "error": "不支持分卷 ZIP 压缩包"}
	if cd_total == 0:
		f.close()
		return {"ok": false, "error": "压缩包为空"}
	if cd_total < 0 or cd_total > SAVE_ARCHIVE_MAX_ENTRIES:
		f.close()
		return {"ok": false, "error": "压缩包内文件数量超过上限（256 项）"}
	if cd_size <= 0 or cd_offset < 0 or cd_offset > cd_limit or cd_size > cd_limit - cd_offset or cd_size > SAVE_ARCHIVE_MAX_CD_BYTES:
		f.close()
		return {"ok": false, "error": "ZIP 中央目录边界无效"}
	# Reject an appended secondary EOCD hiding inside the archive comment or trailing region after CD.
	var cd_end_in_tail := maxi(0, (cd_offset + cd_size) - search_start)
	for j in range(cd_end_in_tail, tail.size() - 21):
		if j == eocd_tail_off:
			continue
		if tail[j] == 0x50 and tail[j + 1] == 0x4B and tail[j + 2] == 0x05 and tail[j + 3] == 0x06:
			f.close()
			return {"ok": false, "error": "检测到异常多 EOCD 签名，已拒绝可疑 ZIP 压缩包"}
	f.seek(cd_offset)
	var cd_buf := f.get_buffer(cd_size)
	if cd_buf.size() != cd_size:
		f.close()
		return {"ok": false, "error": "无法读取 ZIP 中央目录"}

	var pos := 0
	var total_uncompressed := 0
	var entry_sizes: Dictionary = {}
	var entry_meta: Dictionary = {}
	var seen_raw_names: Dictionary = {}
	var seen_norm_names: Dictionary = {}
	var pending_lfh_checks: Array[Dictionary] = []
	for _idx in range(cd_total):
		if pos + 46 > cd_buf.size():
			f.close()
			return {"ok": false, "error": "ZIP 中央目录损坏"}
		if cd_buf[pos] != 0x50 or cd_buf[pos + 1] != 0x4B or cd_buf[pos + 2] != 0x01 or cd_buf[pos + 3] != 0x02:
			f.close()
			return {"ok": false, "error": "ZIP 中央目录记录签名无效"}
		var version_made_by := _u16le(cd_buf, pos + 4)
		var host_os := (version_made_by >> 8) & 0xFF
		var flags := _u16le(cd_buf, pos + 8)
		var comp_method := _u16le(cd_buf, pos + 10)
		var cd_crc32 := _u32le(cd_buf, pos + 16)
		var comp_size := _u32le(cd_buf, pos + 20)
		var uncomp_size := _u32le(cd_buf, pos + 24)
		var is_z64_entry := uncomp_size == 0xFFFFFFFF or comp_size == 0xFFFFFFFF
		var name_len := _u16le(cd_buf, pos + 28)
		var extra_len := _u16le(cd_buf, pos + 30)
		var comment_len := _u16le(cd_buf, pos + 32)
		var ext_attr := _u32le(cd_buf, pos + 38)
		var lfh_offset := _u32le(cd_buf, pos + 42)
		var next_pos := pos + 46 + name_len + extra_len + comment_len
		if next_pos > cd_buf.size():
			f.close()
			return {"ok": false, "error": "ZIP 中央目录记录越界"}
		if name_len <= 0:
			f.close()
			return {"ok": false, "error": "ZIP 条目文件名为空"}
		var raw_name := cd_buf.slice(pos + 46, pos + 46 + name_len)
		if raw_name.has(0) or not _is_valid_utf8(raw_name):
			f.close()
			return {"ok": false, "error": "ZIP 条目包含无效 UTF-8 文件名"}
		var entry_name := raw_name.get_string_from_utf8()
		var mode_type := (ext_attr >> 16) & 0xF000
		if (host_os == 3 or host_os == 19 or mode_type == 0xA000) and mode_type == 0xA000:
			f.close()
			return {"ok": false, "error": "压缩包包含符号链接条目，已拒绝：%s" % _truncate_ui_name(entry_name)}
		var norm_name := entry_name.replace("\\", "/").to_lower()
		if seen_raw_names.has(entry_name) or seen_norm_names.has(norm_name):
			f.close()
			return {"ok": false, "error": "压缩包内存在重复条目：%s" % _truncate_ui_name(entry_name)}
		seen_raw_names[entry_name] = true
		seen_norm_names[norm_name] = true
		if uncomp_size == 0xFFFFFFFF or comp_size == 0xFFFFFFFF or lfh_offset == 0xFFFFFFFF:
			var ex_pos := pos + 46 + name_len
			var ex_end := ex_pos + extra_len
			while ex_pos + 4 <= ex_end:
				var hid := _u16le(cd_buf, ex_pos)
				var hlen := _u16le(cd_buf, ex_pos + 2)
				var data_pos := ex_pos + 4
				var data_end := mini(ex_end, data_pos + hlen)
				if hid == 0x0001:
					var zpos := data_pos
					if uncomp_size == 0xFFFFFFFF and zpos + 8 <= data_end:
						uncomp_size = _u64le(cd_buf, zpos)
						zpos += 8
					if comp_size == 0xFFFFFFFF and zpos + 8 <= data_end:
						comp_size = _u64le(cd_buf, zpos)
						zpos += 8
					if lfh_offset == 0xFFFFFFFF and zpos + 8 <= data_end:
						lfh_offset = _u64le(cd_buf, zpos)
					break
				ex_pos = data_pos + hlen
		pos = next_pos
		if entry_name.ends_with("/"):
			continue
		if uncomp_size < 0 or uncomp_size > SAVE_ARCHIVE_MAX_ENTRY_BYTES:
			f.close()
			return {"ok": false, "error": "单个文件超过 32 MiB 上限：%s" % _truncate_ui_name(entry_name)}
		total_uncompressed += uncomp_size
		if total_uncompressed > SAVE_ARCHIVE_MAX_BYTES:
			f.close()
			return {"ok": false, "error": "解压总大小超过 256 MiB 上限"}
		entry_sizes[entry_name] = uncomp_size
		var leaf_lower := entry_name.replace("\\", "/").get_file().to_lower()
		# config.rpgsave is metadata-only and never decompressed.
		if leaf_lower == "config.rpgsave":
			continue
		pending_lfh_checks.append({
			"entry_name": entry_name,
			"flags": flags,
			"comp_method": comp_method,
			"crc32": cd_crc32,
			"comp_size": comp_size,
			"uncomp_size": uncomp_size,
			"lfh_offset": lfh_offset,
			"is_z64_entry": is_z64_entry,
		})
	if pos != cd_buf.size():
		f.close()
		return {"ok": false, "error": "ZIP 中央目录存在异常尾随字节"}
	for rec in pending_lfh_checks:
		var entry_name: String = rec["entry_name"]
		var flags: int = rec["flags"]
		var comp_method: int = rec["comp_method"]
		var cd_crc32: int = rec["crc32"]
		var comp_size: int = rec["comp_size"]
		var uncomp_size: int = rec["uncomp_size"]
		var lfh_offset: int = rec["lfh_offset"]
		var is_z64_entry: bool = bool(rec.get("is_z64_entry", false))
		if (flags & 0x01) != 0:
			f.close()
			return {"ok": false, "error": "不支持加密的 ZIP 条目：%s" % _truncate_ui_name(entry_name)}
		if comp_method != 0 and comp_method != 8:
			f.close()
			return {"ok": false, "error": "不支持的 ZIP 压缩方式：%s" % _truncate_ui_name(entry_name)}
		if comp_size < 0 or comp_size > SAVE_ARCHIVE_MAX_BYTES:
			f.close()
			return {"ok": false, "error": "ZIP 条目压缩大小无效：%s" % _truncate_ui_name(entry_name)}
		if comp_method == 8:
			if comp_size > SAVE_ARCHIVE_MAX_ENTRY_BYTES + SAVE_ARCHIVE_MAX_DEFLATE_COMP_SLACK:
				f.close()
				return {"ok": false, "error": "ZIP 条目压缩大小超出允许范围：%s" % _truncate_ui_name(entry_name)}
			if uncomp_size == 0 and comp_size > 2:
				f.close()
				return {"ok": false, "error": "检测到异常压缩条目：%s" % _truncate_ui_name(entry_name)}
			if uncomp_size > 0 and comp_size == 0:
				f.close()
				return {"ok": false, "error": "检测到异常压缩条目：%s" % _truncate_ui_name(entry_name)}
			if uncomp_size > 1024 and comp_size > 0 and uncomp_size > comp_size * SAVE_ARCHIVE_MAX_DEFLATE_RATIO:
				f.close()
				return {"ok": false, "error": "检测到异常压缩比 ZIP 炸弹：%s" % _truncate_ui_name(entry_name)}
		if lfh_offset < 0 or lfh_offset + 30 > cd_offset:
			f.close()
			return {"ok": false, "error": "ZIP 本地文件头偏移无效：%s" % _truncate_ui_name(entry_name)}
		f.seek(lfh_offset)
		var lfh := f.get_buffer(30)
		if lfh.size() != 30 or lfh[0] != 0x50 or lfh[1] != 0x4B or lfh[2] != 0x03 or lfh[3] != 0x04:
			f.close()
			return {"ok": false, "error": "ZIP 本地文件头签名无效：%s" % _truncate_ui_name(entry_name)}
		var lfh_flags := _u16le(lfh, 6)
		var lfh_method := _u16le(lfh, 8)
		var lfh_crc32 := _u32le(lfh, 14)
		var lfh_comp := _u32le(lfh, 18)
		var lfh_uncomp := _u32le(lfh, 22)
		var lfh_name_len := _u16le(lfh, 26)
		var lfh_extra_len := _u16le(lfh, 28)
		if lfh_method != comp_method:
			f.close()
			return {"ok": false, "error": "ZIP 本地头与中央目录不一致：%s" % _truncate_ui_name(entry_name)}
		if (flags & 0x08) != (lfh_flags & 0x08):
			f.close()
			return {"ok": false, "error": "ZIP 本地头与中央目录标志不一致：%s" % _truncate_ui_name(entry_name)}
		var data_offset := lfh_offset + 30 + lfh_name_len + lfh_extra_len
		if data_offset > cd_offset or comp_size > cd_offset - data_offset:
			f.close()
			return {"ok": false, "error": "ZIP 条目数据越界：%s" % _truncate_ui_name(entry_name)}
		if (flags & 0x08) == 0:
			if lfh_crc32 != cd_crc32:
				f.close()
				return {"ok": false, "error": "ZIP 本地头 CRC32 不一致：%s" % _truncate_ui_name(entry_name)}
			if lfh_comp != 0xFFFFFFFF and lfh_comp != comp_size:
				f.close()
				return {"ok": false, "error": "ZIP 本地头压缩大小不一致：%s" % _truncate_ui_name(entry_name)}
			if lfh_uncomp != 0xFFFFFFFF and lfh_uncomp != uncomp_size:
				f.close()
				return {"ok": false, "error": "ZIP 本地头解压大小不一致：%s" % _truncate_ui_name(entry_name)}
		else:
			if (lfh_crc32 != 0 and lfh_crc32 != cd_crc32) \
					or (lfh_comp != 0 and lfh_comp != 0xFFFFFFFF and lfh_comp != comp_size) \
					or (lfh_uncomp != 0 and lfh_uncomp != 0xFFFFFFFF and lfh_uncomp != uncomp_size):
				f.close()
				return {"ok": false, "error": "ZIP 本地头数据描述符字段不一致：%s" % _truncate_ui_name(entry_name)}
			var dd_offset := data_offset + comp_size
			var dd_avail := cd_offset - dd_offset
			var min_dd_bytes := 20 if is_z64_entry else 12
			if dd_avail < min_dd_bytes:
				f.close()
				return {"ok": false, "error": "ZIP 数据描述符缺失或截断：%s" % _truncate_ui_name(entry_name)}
			f.seek(dd_offset)
			var dd_buf := f.get_buffer(mini(dd_avail, 24))
			var has_dd_sig := dd_buf.size() >= 4 and dd_buf[0] == 0x50 and dd_buf[1] == 0x4B and dd_buf[2] == 0x07 and dd_buf[3] == 0x08
			var dd_base := 4 if has_dd_sig else 0
			if dd_buf.size() < dd_base + min_dd_bytes:
				f.close()
				return {"ok": false, "error": "ZIP 数据描述符截断：%s" % _truncate_ui_name(entry_name)}
			var dd_crc := _u32le(dd_buf, dd_base)
			var dd_comp := _u64le(dd_buf, dd_base + 4) if is_z64_entry else _u32le(dd_buf, dd_base + 4)
			var dd_uncomp := _u64le(dd_buf, dd_base + 12) if is_z64_entry else _u32le(dd_buf, dd_base + 8)
			if dd_crc != cd_crc32 or dd_comp != comp_size or dd_uncomp != uncomp_size:
				f.close()
				return {"ok": false, "error": "ZIP 数据描述符与中央目录不一致：%s" % _truncate_ui_name(entry_name)}
		entry_meta[entry_name] = {
			"uncomp_size": uncomp_size,
			"comp_size": comp_size,
			"method": comp_method,
			"data_offset": data_offset,
			"cd_offset": cd_offset,
			"flags": flags,
			"crc32": cd_crc32,
		}
	f.close()
	return {"ok": true, "total_uncompressed": total_uncompressed, "entry_sizes": entry_sizes, "entry_meta": entry_meta}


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


static func _read_all_zip_entries_checked(zip_path: String, cd_check: Dictionary) -> Dictionary:
	var raw_file := FileAccess.open(zip_path, FileAccess.READ)
	if raw_file == null:
		return {"ok": false, "error": "无法解析 ZIP 压缩包"}
	var reader := ZIPReader.new()
	if reader.open(zip_path) != OK:
		raw_file.close()
		return {"ok": false, "error": "无法解析 ZIP 压缩包"}
	var entries := reader.get_files()
	if entries.is_empty():
		reader.close()
		raw_file.close()
		return {"ok": false, "error": "压缩包为空"}
	if entries.size() > SAVE_ARCHIVE_MAX_ENTRIES:
		reader.close()
		raw_file.close()
		return {"ok": false, "error": "压缩包内文件数量超过上限（256 项）"}
	var cd_sizes: Dictionary = cd_check.get("entry_sizes", {})
	var cd_meta: Dictionary = cd_check.get("entry_meta", {})
	var inflater := _ImportStagingQueue.new()
	var entry_bytes: Dictionary = {}
	var total_uncompressed := 0
	for entry_name in entries:
		if entry_name.ends_with("/") or is_ignorable_save_archive_entry(entry_name):
			continue
		if not is_valid_save_archive_entry(entry_name):
			reader.close()
			raw_file.close()
			return {"ok": false, "error": "压缩包包含不支持或非法的路径：%s" % _truncate_ui_name(entry_name)}
		var declared_size := int(cd_sizes.get(entry_name, -1))
		if declared_size < 0 or declared_size > SAVE_ARCHIVE_MAX_ENTRY_BYTES:
			reader.close()
			raw_file.close()
			return {"ok": false, "error": "单个文件超过 32 MiB 上限或目录不一致：%s" % _truncate_ui_name(entry_name)}
		var leaf_lower := entry_name.replace("\\", "/").get_file().to_lower()
		if leaf_lower == "config.rpgsave":
			continue
		var entry_read := _read_zip_entry_checked(raw_file, entry_name, cd_meta.get(entry_name, {}), SAVE_ARCHIVE_MAX_ENTRY_BYTES, inflater)
		if not bool(entry_read.get("ok", false)):
			reader.close()
			raw_file.close()
			return {"ok": false, "error": str(entry_read.get("error", "读取 ZIP 条目失败"))}
		var data: PackedByteArray = entry_read["data"]
		total_uncompressed += data.size()
		if total_uncompressed > SAVE_ARCHIVE_MAX_BYTES:
			reader.close()
			raw_file.close()
			return {"ok": false, "error": "解压总大小超过 256 MiB 上限"}
		entry_bytes[entry_name] = data
	reader.close()
	raw_file.close()
	return {"ok": true, "entries": entries, "entry_bytes": entry_bytes}


static func _inspect_zip_snapshot(zip_path: String, save_dir: String = "", session_ctrl: Object = null, collect_data: bool = false) -> Dictionary:
	var cd_check := _preflight_zip_central_directory(zip_path)
	if not bool(cd_check.get("ok", false)):
		return {"ok": false, "error": str(cd_check.get("error", "无法解析 ZIP 压缩包"))}

	var read_all := _read_all_zip_entries_checked(zip_path, cd_check)
	if not bool(read_all.get("ok", false)):
		return {"ok": false, "error": str(read_all.get("error", "无法解析 ZIP 压缩包"))}
	var entries: PackedStringArray = read_all["entries"]
	var entry_bytes: Dictionary = read_all["entry_bytes"]

	var valid_names := PackedStringArray()
	var conflicts := PackedStringArray()
	var slots: Array[int] = []
	var slot_entries: Array[String] = []
	var system_entries: Array[String] = []
	var thumbnail_entries: Array[String] = []
	var metadata_entries: Array[String] = []
	var detected_formats: Array[String] = []
	var detected_format_label := ""
	var detected_version := 0
	var losses: Array[String] = []
	var issues: Array[String] = []
	var skipped_over_limit: Array[String] = []
	var summary := ""
	var has_hbox_bundle := false
	var has_quicksave := false
	var seen_targets: Dictionary = {}

	var cd_sizes: Dictionary = cd_check.get("entry_sizes", {})
	for entry_name in entries:
		if entry_name.ends_with("/") or is_ignorable_save_archive_entry(entry_name):
			continue
		if not is_valid_save_archive_entry(entry_name):
			return {"ok": false, "error": "压缩包包含不支持或非法的路径：%s" % _truncate_ui_name(entry_name)}
		var declared_size := int(cd_sizes.get(entry_name, -1))
		if declared_size < 0 or declared_size > SAVE_ARCHIVE_MAX_ENTRY_BYTES:
			return {"ok": false, "error": "单个文件超过 32 MiB 上限或目录不一致：%s" % _truncate_ui_name(entry_name)}
		var leaf := entry_name.replace("\\", "/").get_file()
		var leaf_lower := leaf.to_lower()
		if leaf_lower == "config.rpgsave":
			if seen_targets.has("config.rpgsave"):
				return {"ok": false, "error": "压缩包内存在冲突的目标文件：%s" % leaf}
			seen_targets["config.rpgsave"] = true
			if declared_size <= 0:
				return {"ok": false, "error": "%s 为空文件" % leaf}
			metadata_entries.append(entry_name)
			valid_names.append(leaf)
			if not detected_formats.has("hbox.rmmv"):
				detected_formats.append("hbox.rmmv")
			continue
		var data: PackedByteArray = entry_bytes.get(entry_name, PackedByteArray())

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
			valid_names.append(leaf)
			var thumb_target := "save%d.jpg" % thumb_slot
			if seen_targets.has(thumb_target):
				return {"ok": false, "error": "压缩包内存在冲突的缩略图目标：%s" % thumb_target}
			seen_targets[thumb_target] = true
			if not save_dir.is_empty() and FileAccess.file_exists(save_dir.path_join(thumb_target)) and not conflicts.has(thumb_target):
				conflicts.append(thumb_target)
			continue

		if leaf_lower == "hbox_localstorage.json":
			if seen_targets.has("hbox_localstorage.json"):
				return {"ok": false, "error": "压缩包内存在冲突的目标文件：hbox_localstorage.json"}
			seen_targets["hbox_localstorage.json"] = true
			var tmp_bundle := ProjectSettings.globalize_path("user://cache/inspect_hbox_%d.json" % Time.get_ticks_usec())
			var bundle_probe: Dictionary = {}
			if write_bytes_atomic(tmp_bundle, data):
				bundle_probe = _probe_via_session(tmp_bundle, session_ctrl)
				DirAccess.remove_absolute(tmp_bundle)
			var bundle_slots: Array[int] = []
			var bundle_has_system := false
			if not bundle_probe.is_empty():
				if not bool(bundle_probe.get("ok", false)):
					return {"ok": false, "error": "%s 校验失败：%s" % [leaf, str(bundle_probe.get("error", "无效 HBOX 存档包"))]}
				has_hbox_bundle = true
				bundle_slots = _to_int_array(bundle_probe.get("bundle_slots", []))
				bundle_has_system = bool(bundle_probe.get("is_system", false))
				var bf := str(bundle_probe.get("format_id", "hbox.rmmv"))
				if not detected_formats.has(bf):
					detected_formats.append(bf)
				if detected_format_label.is_empty():
					detected_format_label = str(bundle_probe.get("format_label", _default_format_label(bf)))
				_append_unique_strings(losses, _to_string_array(bundle_probe.get("losses", [])))
				_append_unique_strings(issues, _to_string_array(bundle_probe.get("issues", [])))
				if summary.is_empty():
					summary = str(bundle_probe.get("summary", ""))
			else:
				var parsed_bundle: Variant = JSON.parse_string(data.get_string_from_utf8())
				if not (parsed_bundle is Dictionary) or not _is_hbox_bundle_dict(parsed_bundle):
					return {"ok": false, "error": "%s 不是有效的 HBOX localStorage 存档包" % leaf}
				has_hbox_bundle = true
				bundle_slots = _hbox_bundle_slots(parsed_bundle)
				bundle_has_system = parsed_bundle.has("RPG Common")
				if not detected_formats.has("hbox.rmmv"):
					detected_formats.append("hbox.rmmv")
			for bs in bundle_slots:
				var b_target := "save_%02d.json" % bs
				if bs > MAX_VISIBLE_SAVE_SLOTS:
					var b_label := "save_%02d" % bs
					_append_unique_strings(issues, ["已跳过超出 %d 槽显示上限的存档 %s" % [MAX_VISIBLE_SAVE_SLOTS, b_label]])
					if not skipped_over_limit.has(b_label):
						skipped_over_limit.append(b_label)
					continue
				if not slots.has(bs):
					slots.append(bs)
				if seen_targets.has(b_target):
					return {"ok": false, "error": "压缩包内存在冲突的槽位目标：%s" % b_target}
				seen_targets[b_target] = true
				if not save_dir.is_empty() and FileAccess.file_exists(save_dir.path_join(b_target)) and not conflicts.has(b_target):
					conflicts.append(b_target)
			if bundle_has_system:
				if seen_targets.has("System.json"):
					return {"ok": false, "error": "压缩包内存在冲突的目标文件：System.json"}
				seen_targets["System.json"] = true
				system_entries.append(entry_name)
				if not save_dir.is_empty() and FileAccess.file_exists(save_dir.path_join("System.json")) and not conflicts.has("System.json"):
					conflicts.append("System.json")
			valid_names.append(leaf)
			continue

		if leaf_lower.ends_with(".rpgsave"):
			if leaf_lower == "global.rpgsave":
				if seen_targets.has("global.rpgsave"):
					return {"ok": false, "error": "压缩包内存在冲突的目标文件：%s" % leaf}
				seen_targets["global.rpgsave"] = true
				if data.is_empty():
					return {"ok": false, "error": "%s 为空文件" % leaf}
				metadata_entries.append(entry_name)
				valid_names.append(leaf)
				if not detected_formats.has("hbox.rmmv"):
					detected_formats.append("hbox.rmmv")
				continue
			var tmp_rpg := ProjectSettings.globalize_path("user://cache/inspect_%d.rpgsave" % Time.get_ticks_usec())
			var rpg_probe: Dictionary = {}
			if write_bytes_atomic(tmp_rpg, data):
				rpg_probe = _probe_via_session(tmp_rpg, session_ctrl)
				DirAccess.remove_absolute(tmp_rpg)
			if not rpg_probe.is_empty():
				if not bool(rpg_probe.get("ok", false)):
					return {"ok": false, "error": "%s 校验失败：%s" % [leaf, str(rpg_probe.get("error", "无效 .rpgsave"))]}
				var rf := str(rpg_probe.get("format_id", "hbox.rmmv"))
				if not detected_formats.has(rf):
					detected_formats.append(rf)
				if detected_format_label.is_empty():
					detected_format_label = str(rpg_probe.get("format_label", _default_format_label(rf)))
				if detected_version == 0:
					detected_version = int(rpg_probe.get("source_version", 0))
				_append_unique_strings(losses, _to_string_array(rpg_probe.get("losses", [])))
				_append_unique_strings(issues, _to_string_array(rpg_probe.get("issues", [])))
				if summary.is_empty():
					summary = str(rpg_probe.get("summary", ""))
			elif data.is_empty() or not _is_pure_base64_or_text(data.slice(0, mini(64, data.size()))):
				return {"ok": false, "error": "%s 不是有效的 RPG Maker MV 存档" % leaf}
			else:
				if not detected_formats.has("hbox.rmmv"):
					detected_formats.append("hbox.rmmv")

			if leaf_lower == "common.rpgsave":
				if seen_targets.has("System.json"):
					return {"ok": false, "error": "压缩包内存在冲突的目标文件：System.json"}
				seen_targets["System.json"] = true
				system_entries.append(entry_name)
				valid_names.append(leaf)
				if not save_dir.is_empty() and FileAccess.file_exists(save_dir.path_join("System.json")) and not conflicts.has("System.json"):
					conflicts.append("System.json")
			else:
				var r_slot := slot_from_entry_name(leaf_lower)
				if r_slot <= 0:
					return {"ok": false, "error": "不支持的 HBOX 存档槽位名：%s" % leaf}
				if r_slot > MAX_VISIBLE_SAVE_SLOTS:
					var r_label := "save_%02d" % r_slot
					_append_unique_strings(issues, ["已跳过超出 %d 槽显示上限的存档 %s" % [MAX_VISIBLE_SAVE_SLOTS, r_label]])
					if not skipped_over_limit.has(r_label):
						skipped_over_limit.append(r_label)
					continue
				slot_entries.append(entry_name)
				if not slots.has(r_slot):
					slots.append(r_slot)
				valid_names.append(leaf)
				var r_target := "save_%02d.json" % r_slot
				if seen_targets.has(r_target):
					return {"ok": false, "error": "压缩包内存在冲突的槽位目标：%s" % r_target}
				seen_targets[r_target] = true
				if not save_dir.is_empty() and FileAccess.file_exists(save_dir.path_join(r_target)) and not conflicts.has(r_target):
					conflicts.append(r_target)
			continue

		if leaf_lower.ends_with(".json"):
			var json_text := data.get_string_from_utf8()
			if session_ctrl != null and session_ctrl.has_method("ValidateSaveJson"):
				var err := str(session_ctrl.call("ValidateSaveJson", json_text))
				if not err.is_empty():
					return {"ok": false, "error": "%s 校验失败：%s" % [leaf, err]}
			elif not (JSON.parse_string(json_text) is Dictionary):
				return {"ok": false, "error": "%s 不是有效 JSON" % leaf}
			if not detected_formats.has("native.json"):
				detected_formats.append("native.json")
			if detected_format_label.is_empty():
				detected_format_label = _default_format_label("native.json")
			var sys_json_target := retail_system_target_name(leaf_lower)
			var j_target := leaf
			if not sys_json_target.is_empty():
				system_entries.append(entry_name)
				j_target = sys_json_target
			elif leaf_lower == "quicksave.json":
				has_quicksave = true
				j_target = "quicksave.json"
			else:
				var j_slot := slot_from_entry_name(leaf_lower)
				if j_slot > MAX_VISIBLE_SAVE_SLOTS:
					var j_label := "save_%02d" % j_slot
					_append_unique_strings(issues, ["已跳过超出 %d 槽显示上限的存档 %s" % [MAX_VISIBLE_SAVE_SLOTS, j_label]])
					if not skipped_over_limit.has(j_label):
						skipped_over_limit.append(j_label)
					continue
				if j_slot > 0:
					slot_entries.append(entry_name)
					if not slots.has(j_slot):
						slots.append(j_slot)
					j_target = "save_%02d.json" % j_slot
			if seen_targets.has(j_target):
				return {"ok": false, "error": "压缩包内存在冲突的目标文件：%s" % j_target}
			seen_targets[j_target] = true
			valid_names.append(leaf)
			if not save_dir.is_empty() and FileAccess.file_exists(save_dir.path_join(j_target)) and not conflicts.has(j_target):
				conflicts.append(j_target)
			continue

		if leaf_lower.ends_with(".sav"):
			if data.size() <= 0x14:
				return {"ok": false, "error": "%s 体积过小，不是有效的原版存档" % leaf}
			var tmp_sav := ProjectSettings.globalize_path("user://cache/inspect_%d.sav" % Time.get_ticks_usec())
			var sav_probe: Dictionary = {}
			if write_bytes_atomic(tmp_sav, data):
				sav_probe = _probe_via_session(tmp_sav, session_ctrl)
				if sav_probe.is_empty() and session_ctrl != null and session_ctrl.has_method("ValidateRetailSave"):
					var sav_err := str(session_ctrl.call("ValidateRetailSave", tmp_sav))
					DirAccess.remove_absolute(tmp_sav)
					if not sav_err.is_empty():
						return {"ok": false, "error": "%s 校验失败：%s" % [leaf, sav_err]}
				else:
					DirAccess.remove_absolute(tmp_sav)
			if not sav_probe.is_empty():
				if not bool(sav_probe.get("ok", false)):
					return {"ok": false, "error": "%s 校验失败：%s" % [leaf, str(sav_probe.get("error", "原版存档校验失败"))]}
				var sf := str(sav_probe.get("format_id", "steam.wolf"))
				if not detected_formats.has(sf):
					detected_formats.append(sf)
				if detected_format_label.is_empty():
					detected_format_label = str(sav_probe.get("format_label", _default_format_label(sf)))
				if detected_version == 0:
					detected_version = int(sav_probe.get("source_version", 0))
				_append_unique_strings(losses, _to_string_array(sav_probe.get("losses", [])))
				_append_unique_strings(issues, _to_string_array(sav_probe.get("issues", [])))
				if summary.is_empty():
					summary = str(sav_probe.get("summary", ""))
			else:
				if not detected_formats.has("steam.wolf"):
					detected_formats.append("steam.wolf")
				if detected_format_label.is_empty():
					detected_format_label = _default_format_label("steam.wolf")

			var sys_sav_target := retail_system_target_name(leaf_lower)
			var sav_target := leaf
			if not sys_sav_target.is_empty():
				system_entries.append(entry_name)
				sav_target = sys_sav_target
			else:
				var sav_slot := retail_sav_slot_from_name(leaf_lower)
				if sav_slot <= 0:
					return {"ok": false, "error": "不支持的原版存档槽位名：%s" % leaf}
				if sav_slot > MAX_VISIBLE_SAVE_SLOTS:
					var s_label := "save_%02d" % sav_slot
					_append_unique_strings(issues, ["已跳过超出 %d 槽显示上限的存档 %s" % [MAX_VISIBLE_SAVE_SLOTS, s_label]])
					if not skipped_over_limit.has(s_label):
						skipped_over_limit.append(s_label)
					continue
				slot_entries.append(entry_name)
				if not slots.has(sav_slot):
					slots.append(sav_slot)
				sav_target = "save_%02d.json" % sav_slot
			if seen_targets.has(sav_target):
				return {"ok": false, "error": "压缩包内存在冲突的目标文件：%s" % sav_target}
			seen_targets[sav_target] = true
			valid_names.append(leaf)
			if not save_dir.is_empty() and FileAccess.file_exists(save_dir.path_join(sav_target)) and not conflicts.has(sav_target):
				conflicts.append(sav_target)
			continue

		if leaf_lower.ends_with(".wsv"):
			var tmp_wsv := ProjectSettings.globalize_path("user://cache/inspect_%d.wsv" % Time.get_ticks_usec())
			var wsv_probe: Dictionary = {}
			if write_bytes_atomic(tmp_wsv, data):
				wsv_probe = _probe_via_session(tmp_wsv, session_ctrl)
				DirAccess.remove_absolute(tmp_wsv)
			if not wsv_probe.is_empty():
				if not bool(wsv_probe.get("ok", false)):
					return {"ok": false, "error": "%s 校验失败：%s" % [leaf, str(wsv_probe.get("error", "无效 .wsv 存档"))]}
				var wf := str(wsv_probe.get("format_id", "r24.wsv"))
				if not detected_formats.has(wf):
					detected_formats.append(wf)
				if detected_format_label.is_empty():
					detected_format_label = str(wsv_probe.get("format_label", _default_format_label(wf)))
				if summary.is_empty():
					summary = str(wsv_probe.get("summary", ""))
			else:
				if not detected_formats.has("r24.wsv"):
					detected_formats.append("r24.wsv")
				if detected_format_label.is_empty():
					detected_format_label = _default_format_label("r24.wsv")
			var wsv_slot := slot_from_entry_name(leaf_lower)
			if wsv_slot <= 0:
				return {"ok": false, "error": "不支持的 Unity R24 存档槽位名：%s" % leaf}
			if wsv_slot > MAX_VISIBLE_SAVE_SLOTS:
				var w_label := "save_%02d" % wsv_slot
				_append_unique_strings(issues, ["已跳过超出 %d 槽显示上限的存档 %s" % [MAX_VISIBLE_SAVE_SLOTS, w_label]])
				if not skipped_over_limit.has(w_label):
					skipped_over_limit.append(w_label)
				continue
			slot_entries.append(entry_name)
			if not slots.has(wsv_slot):
				slots.append(wsv_slot)
			var wsv_target := "save_%02d.json" % wsv_slot
			if seen_targets.has(wsv_target):
				return {"ok": false, "error": "压缩包内存在冲突的目标文件：%s" % wsv_target}
			seen_targets[wsv_target] = true
			valid_names.append(leaf)
			if not save_dir.is_empty() and FileAccess.file_exists(save_dir.path_join(wsv_target)) and not conflicts.has(wsv_target):
				conflicts.append(wsv_target)

	var has_any_save := not slot_entries.is_empty() or not system_entries.is_empty() or has_hbox_bundle or has_quicksave
	if valid_names.is_empty() or not has_any_save:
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
		"source_version": detected_version,
		"losses": losses,
		"issues": issues,
		"summary": summary,
	}
	if collect_data:
		result["entry_bytes"] = entry_bytes
	return result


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
		var mode := "batch"
		var single_entry := ""
		var single_thumb := ""
		var suggested_slot := -1
		if slot_entries.size() == 1 and system_entries.is_empty() and not has_hbox_bundle \
				and not has_quicksave and meta_entries.is_empty() and thumb_entries.size() <= 1:
			mode = "single"
			single_entry = str(slot_entries[0])
			if thumb_entries.size() == 1:
				single_thumb = str(thumb_entries[0])
			suggested_slot = slots[0] if not slots.is_empty() else slot_from_entry_name(single_entry)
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
			"thumbnail_count": thumb_entries.size(),
			"single_entry_name": single_entry,
			"single_thumbnail_entry": single_thumb,
			"summary": str(zip_info.get("summary", "")),
			"losses": _to_string_array(zip_info.get("losses", [])),
			"issues": _to_string_array(zip_info.get("issues", [])),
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
	var probe := _probe_via_session(path, session_ctrl)
	if not probe.is_empty():
		if not bool(probe.get("ok", false)):
			return {
				"ok": false,
				"error": str(probe.get("error", "无法识别的存档文件格式")),
				"mode": "",
				"source_kind": "file",
				"zip_info": {},
			}
		var fmt_id := str(probe.get("format_id", "unknown"))
		var fmt_label := str(probe.get("format_label", _default_format_label(fmt_id)))
		if fmt_label.is_empty():
			fmt_label = _default_format_label(fmt_id)
		var src_ver := int(probe.get("source_version", 0))
		var is_sys := bool(probe.get("is_system", false)) or is_system_entry_name(leaf_for_hint)
		var is_bundle := bool(probe.get("is_bundle", false))
		var bundle_slots := _to_int_array(probe.get("bundle_slots", []))
		var losses := _to_string_array(probe.get("losses", []))
		var issues := _to_string_array(probe.get("issues", []))
		var summary := str(probe.get("summary", ""))
		if is_bundle:
			var bundle_source_kind := "r24_bundle" if fmt_id == "r24.wsv" else "hbox_bundle"
			return {
				"ok": true,
				"error": "",
				"mode": "batch",
				"source_kind": bundle_source_kind,
				"format_id": fmt_id,
				"format_label": fmt_label,
				"source_version": src_ver,
				"slot_count": bundle_slots.size(),
				"slots": bundle_slots,
				"suggested_slot": -1,
				"has_system": is_sys,
				"thumbnail_count": 0,
				"single_entry_name": "",
				"single_thumbnail_entry": "",
				"summary": summary,
				"losses": losses,
				"issues": issues,
				"zip_info": {},
			}
		if is_sys:
			var empty_slots: Array[int] = []
			return {
				"ok": true,
				"error": "",
				"mode": "system_only",
				"source_kind": "file",
				"format_id": fmt_id,
				"format_label": fmt_label,
				"source_version": src_ver,
				"slot_count": 0,
				"slots": empty_slots,
				"suggested_slot": -1,
				"has_system": true,
				"thumbnail_count": 0,
				"single_entry_name": leaf_for_hint,
				"single_thumbnail_entry": "",
				"summary": summary,
				"losses": losses,
				"issues": issues,
				"zip_info": {},
			}
		var sug := slot_from_entry_name(leaf_for_hint)
		if sug <= 0 and bundle_slots.size() == 1:
			sug = int(bundle_slots[0])
		var single_slots: Array[int] = []
		if sug > 0:
			single_slots.append(sug)
		return {
			"ok": true,
			"error": "",
			"mode": "single",
			"source_kind": "file",
			"format_id": fmt_id,
			"format_label": fmt_label,
			"source_version": src_ver,
			"slot_count": 1,
			"slots": single_slots,
			"suggested_slot": sug,
			"has_system": false,
			"thumbnail_count": 0,
			"single_entry_name": leaf_for_hint,
			"single_thumbnail_entry": "",
			"summary": summary,
			"losses": losses,
			"issues": issues,
			"zip_info": {},
		}

	# Fallback when session does not expose ProbeSaveFile.
	if kind == "json":
		var text := FileAccess.get_file_as_string(path)
		var parsed: Variant = JSON.parse_string(text)
		if not (parsed is Dictionary):
			return {"ok": false, "error": "JSON 存档格式无效"}
		if _is_hbox_bundle_dict(parsed):
			var b_slots := _hbox_bundle_slots(parsed)
			var empty_l: Array[String] = []
			var empty_i: Array[String] = []
			return {
				"ok": true,
				"error": "",
				"mode": "batch",
				"source_kind": "hbox_bundle",
				"format_id": "hbox.rmmv",
				"format_label": _default_format_label("hbox.rmmv"),
				"source_version": 0,
				"slot_count": b_slots.size(),
				"slots": b_slots,
				"suggested_slot": -1,
				"has_system": parsed.has("RPG Common"),
				"thumbnail_count": 0,
				"single_entry_name": "",
				"single_thumbnail_entry": "",
				"summary": "",
				"losses": empty_l,
				"issues": empty_i,
				"zip_info": {},
			}
		if session_ctrl != null and session_ctrl.has_method("ValidateSaveJson"):
			var jerr := str(session_ctrl.call("ValidateSaveJson", text))
			if not jerr.is_empty():
				return {"ok": false, "error": "JSON 存档校验失败：" + jerr}
		var is_sys_j := is_system_entry_name(leaf_for_hint)
		var sug_j := slot_from_entry_name(leaf_for_hint)
		var j_slots: Array[int] = []
		if not is_sys_j and sug_j > 0:
			j_slots.append(sug_j)
		var empty_l2: Array[String] = []
		var empty_i2: Array[String] = []
		return {
			"ok": true,
			"error": "",
			"mode": "system_only" if is_sys_j else "single",
			"source_kind": "file",
			"format_id": "native.json",
			"format_label": _default_format_label("native.json"),
			"source_version": int(parsed.get("schema_version", 1)),
			"slot_count": 0 if is_sys_j else 1,
			"slots": j_slots,
			"suggested_slot": -1 if is_sys_j else sug_j,
			"has_system": is_sys_j,
			"thumbnail_count": 0,
			"single_entry_name": leaf_for_hint,
			"single_thumbnail_entry": "",
			"summary": "",
			"losses": empty_l2,
			"issues": empty_i2,
			"zip_info": {},
		}

	if kind == "sav":
		if session_ctrl != null and session_ctrl.has_method("ValidateRetailSave"):
			var serr := str(session_ctrl.call("ValidateRetailSave", path))
			if not serr.is_empty():
				return {"ok": false, "error": "原版 .sav 校验失败：" + serr}
		var is_sys_s := is_system_entry_name(leaf_for_hint)
		var sug_s := retail_sav_slot_from_name(leaf_for_hint)
		var s_slots: Array[int] = []
		if not is_sys_s and sug_s > 0:
			s_slots.append(sug_s)
		var empty_l3: Array[String] = []
		var empty_i3: Array[String] = []
		return {
			"ok": true,
			"error": "",
			"mode": "system_only" if is_sys_s else "single",
			"source_kind": "file",
			"format_id": "steam.wolf",
			"format_label": _default_format_label("steam.wolf"),
			"source_version": 140,
			"slot_count": 0 if is_sys_s else 1,
			"slots": s_slots,
			"suggested_slot": -1 if is_sys_s else sug_s,
			"has_system": is_sys_s,
			"thumbnail_count": 0,
			"single_entry_name": leaf_for_hint,
			"single_thumbnail_entry": "",
			"summary": "",
			"losses": empty_l3,
			"issues": empty_i3,
			"zip_info": {},
		}

	return {"ok": false, "error": "无法识别的存档文件格式"}


static func _snapshot_save_dir(save_dir: String) -> Dictionary:
	var dir_err := _validate_save_dir(save_dir)
	if not dir_err.is_empty():
		return {"ok": false, "dir": "", "files": PackedStringArray(), "error": dir_err}
	var snap_dir := ProjectSettings.globalize_path("user://cache/rollback_%d_%d" % [Time.get_ticks_usec(), randi() & 0xFFFF])
	if DirAccess.make_dir_recursive_absolute(snap_dir) != OK:
		return {"ok": false, "dir": snap_dir, "files": PackedStringArray(), "error": "无法创建回滚目录"}
	var existing := save_transfer_files(save_dir)
	var ok := true
	for name in existing:
		var src := FileAccess.open(save_dir.path_join(name), FileAccess.READ)
		if src == null:
			ok = false
			break
		var raw := src.get_buffer(src.get_length())
		var read_ok := src.get_error() == OK or src.eof_reached()
		src.close()
		if not read_ok or not write_bytes_atomic(snap_dir.path_join(name), raw):
			ok = false
			break
	return {"ok": ok, "dir": snap_dir, "files": existing, "error": "" if ok else "快照复制失败"}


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
	var current_files := save_transfer_files(save_dir)
	var failed_steps: PackedStringArray = PackedStringArray()
	for cur_name in current_files:
		if not orig_files.has(cur_name):
			if DirAccess.remove_absolute(save_dir.path_join(cur_name)) != OK:
				failed_steps.append("删除新增文件失败：%s" % cur_name)
	for orig_name in orig_files:
		var src_path := snap_dir.path_join(orig_name)
		var src := FileAccess.open(src_path, FileAccess.READ)
		if src == null:
			failed_steps.append("读取快照失败：%s" % orig_name)
			continue
		var raw := src.get_buffer(src.get_length())
		var read_ok := src.get_error() == OK or src.eof_reached()
		src.close()
		if not read_ok or not write_bytes_atomic(save_dir.path_join(orig_name), raw):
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
	if session_ctrl == null:
		return false
	var sess_dir := str(session_ctrl.get("SaveDirectory"))
	if sess_dir.is_empty():
		return false
	return sess_dir.replace("\\", "/").rstrip("/") == save_dir.replace("\\", "/").rstrip("/")


static func _import_slot_file_via_session(tmp_path: String, slot_num: int, is_sav: bool, session_ctrl: Object) -> Dictionary:
	if session_ctrl != null and session_ctrl.has_method("ImportSaveFileToSlot"):
		var ok := bool(session_ctrl.call("ImportSaveFileToSlot", tmp_path, slot_num))
		return {"ok": ok, "error": str(session_ctrl.get("LastError")), "notice": str(session_ctrl.get("LastImportNotice"))}
	if is_sav and session_ctrl != null and session_ctrl.has_method("ImportRetailSaveToSlot"):
		var ok_r := bool(session_ctrl.call("ImportRetailSaveToSlot", tmp_path, slot_num))
		return {"ok": ok_r, "error": str(session_ctrl.get("LastError")), "notice": str(session_ctrl.get("LastImportNotice"))}
	return {"ok": false, "error": "当前会话不支持该存档格式导入", "notice": ""}


static func _import_system_file_via_session(tmp_path: String, orig_leaf_lower: String, target_name: String, session_ctrl: Object) -> Dictionary:
	if session_ctrl != null and session_ctrl.has_method("ImportSystemSaveFile"):
		var ok := bool(session_ctrl.call("ImportSystemSaveFile", tmp_path, target_name))
		return {"ok": ok, "error": str(session_ctrl.get("LastError")), "notice": str(session_ctrl.get("LastImportNotice"))}
	if orig_leaf_lower.ends_with(".sav"):
		if target_name == "System.json" and session_ctrl != null and session_ctrl.has_method("ImportRetailSystemSave"):
			var ok1 := bool(session_ctrl.call("ImportRetailSystemSave", tmp_path))
			return {"ok": ok1, "error": str(session_ctrl.get("LastError")), "notice": str(session_ctrl.get("LastImportNotice"))}
		if session_ctrl != null and session_ctrl.has_method("ImportRetailSystemSaveTo"):
			var ok2 := bool(session_ctrl.call("ImportRetailSystemSaveTo", tmp_path, orig_leaf_lower))
			return {"ok": ok2, "error": str(session_ctrl.get("LastError")), "notice": str(session_ctrl.get("LastImportNotice"))}
	return {"ok": false, "error": "当前会话不支持系统档导入", "notice": ""}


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
	var entry_bytes: Dictionary = check.get("entry_bytes", {})
	check.erase("entry_bytes")

	var backup_path := ""
	if not save_transfer_files(save_dir).is_empty() and not backup_dir.is_empty():
		var bak_target := unique_backup_path(backup_dir)
		var bak_res := export_saves_zip(save_dir, bak_target)
		if bool(bak_res.get("ok", false)):
			backup_path = str(bak_res.get("path", ""))
			prune_backup_archives(backup_dir)

	var snap: Dictionary = {}
	var snap_dir := ""
	if create_snapshot:
		snap = _snapshot_save_dir(save_dir)
		snap_dir = str(snap.get("dir", ""))
		if not bool(snap.get("ok", false)):
			remove_dir_recursive(snap_dir)
			return {"ok": false, "error": "无法创建存档回滚快照", "imported": 0, "backup_path": backup_path, "rolled_back": false}
	var stage_dir := save_dir.path_join(".import_stage_%d" % Time.get_ticks_usec())
	DirAccess.make_dir_recursive_absolute(stage_dir)
	register_active_transfer_path(stage_dir)

	# Import regular slot saves and thumbnails first, then system saves last so authoritative
	# system variables (NG+ var550, clear unlocks) are never overwritten by slot syncs.
	var regular_entries: Array[String] = []
	var system_entries: Array[String] = []
	var global_rpgsave_entry := ""
	for raw_entry_name in entry_bytes.keys():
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
		var global_bytes: PackedByteArray = entry_bytes.get(global_rpgsave_entry, PackedByteArray())
		if global_bytes.size() > SAVE_ARCHIVE_MAX_ENTRY_BYTES:
			fail_error = "单个文件超过 32 MiB 上限：%s" % _truncate_ui_name(global_rpgsave_entry)
		else:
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

		var data: PackedByteArray = entry_bytes.get(entry_name, PackedByteArray())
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
			var ext := "sav" if leaf_lower.ends_with(".sav") else ("wsv" if leaf_lower.ends_with(".wsv") else "rpgsave")
			var slot_num := -1 if is_system_entry_name(leaf_lower) else slot_from_entry_name(leaf_lower)
			var tmp_name := ("file%d.rpgsave" % slot_num) if (ext == "rpgsave" and slot_num > 0) else ("apply_%d.%s" % [imported, ext])
			var tmp_file := stage_dir.path_join(tmp_name)
			if not write_bytes_atomic(tmp_file, data):
				fail_error = "暂存存档失败：%s" % _truncate_ui_name(leaf)
				break
			var res: Dictionary
			if is_system_entry_name(leaf_lower):
				var sys_target := retail_system_target_name(leaf_lower)
				if sys_target.is_empty():
					sys_target = "System.json"
				res = _import_system_file_via_session(tmp_file, leaf_lower, sys_target, matched_session)
			else:
				if slot_num <= 0:
					res = {"ok": false, "error": "非法存档槽位号：%s" % _truncate_ui_name(leaf)}
				else:
					res = _import_slot_file_via_session(tmp_file, slot_num, ext == "sav", matched_session)
			DirAccess.remove_absolute(tmp_file)
			if not bool(res.get("ok", false)):
				fail_error = "导入存档 %s 失败：%s" % [_truncate_ui_name(leaf), str(res.get("error", "未知错误"))]
				break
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
		var thumb_entry := str(inspect_info.get("single_thumbnail_entry", ""))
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
		var raw_zip := FileAccess.open(snap_zip_path, FileAccess.READ)
		var reader := ZIPReader.new()
		if raw_zip == null or reader.open(snap_zip_path) != OK:
			if raw_zip != null:
				raw_zip.close()
			_release_zip_snapshot(snap_zip_path)
			if create_snapshot:
				remove_dir_recursive(snap_dir)
			return {"ok": false, "error": "无法打开压缩包", "imported": 0}
		var inflater := _ImportStagingQueue.new()
		var save_read := _read_zip_entry_checked(raw_zip, entry_name, cd_meta.get(entry_name, {}), SAVE_ARCHIVE_MAX_ENTRY_BYTES, inflater)
		if not bool(save_read.get("ok", false)):
			reader.close()
			raw_zip.close()
			_release_zip_snapshot(snap_zip_path)
			if create_snapshot:
				remove_dir_recursive(snap_dir)
			return {"ok": false, "error": str(save_read.get("error", "读取存档条目失败")), "imported": 0}
		var save_bytes: PackedByteArray = save_read["data"]
		var thumb_bytes := PackedByteArray()
		if not thumb_entry.is_empty():
			var thumb_read := _read_zip_entry_checked(raw_zip, thumb_entry, cd_meta.get(thumb_entry, {}), SAVE_ARCHIVE_MAX_ENTRY_BYTES, inflater)
			if bool(thumb_read.get("ok", false)):
				thumb_bytes = thumb_read["data"]
			else:
				issues.append("包内缩略图校验失败，已跳过")
		var global_bytes := PackedByteArray()
		for z_entry in reader.get_files():
			if not z_entry.ends_with("/") and is_valid_save_archive_entry(z_entry) \
					and z_entry.replace("\\", "/").get_file().to_lower() == "global.rpgsave":
				var g_read := _read_zip_entry_checked(raw_zip, z_entry, cd_meta.get(z_entry, {}), SAVE_ARCHIVE_MAX_ENTRY_BYTES, inflater)
				if bool(g_read.get("ok", false)):
					global_bytes = g_read["data"]
				break
		reader.close()
		raw_zip.close()
		_release_zip_snapshot(snap_zip_path)
		if save_bytes.size() > SAVE_ARCHIVE_MAX_ENTRY_BYTES or thumb_bytes.size() > SAVE_ARCHIVE_MAX_ENTRY_BYTES \
				or global_bytes.size() > SAVE_ARCHIVE_MAX_ENTRY_BYTES:
			if create_snapshot:
				remove_dir_recursive(snap_dir)
			return {"ok": false, "error": "单个文件超过 32 MiB 上限", "imported": 0}

		var leaf_lower := entry_name.replace("\\", "/").get_file().to_lower()
		var ok := false
		var err := ""
		if leaf_lower.ends_with(".json"):
			if matched_session != null and matched_session.has_method("ImportSaveFileToSlot"):
				var tmp_j := ProjectSettings.globalize_path("user://cache/single_%d.json" % Time.get_ticks_usec())
				if write_bytes_atomic(tmp_j, save_bytes):
					var jres := _import_slot_file_via_session(tmp_j, target_slot, false, matched_session)
					DirAccess.remove_absolute(tmp_j)
					ok = bool(jres.get("ok", false))
					err = str(jres.get("error", ""))
					notice = str(jres.get("notice", ""))
				else:
					err = "暂存 JSON 存档失败"
			else:
				ok = not save_bytes.is_empty() and write_bytes_atomic(save_dir.path_join(target_json), save_bytes)
				if not ok:
					err = "写入 JSON 存档失败"
		else:
			var ext := leaf_lower.get_extension()
			if ext.is_empty():
				ext = "bin"
			var tmp_dir := ProjectSettings.globalize_path("user://cache/single_stage_%d" % Time.get_ticks_usec())
			DirAccess.make_dir_recursive_absolute(tmp_dir)
			var src_slot := slot_from_entry_name(leaf_lower)
			var staged_name := ("file%d.rpgsave" % src_slot) if (ext == "rpgsave" and src_slot > 0) else ("single.%s" % ext)
			var tmp_s := tmp_dir.path_join(staged_name)
			if not global_bytes.is_empty():
				write_bytes_atomic(tmp_dir.path_join("global.rpgsave"), global_bytes)
			if write_bytes_atomic(tmp_s, save_bytes):
				var sres := _import_slot_file_via_session(tmp_s, target_slot, ext == "sav", matched_session)
				ok = bool(sres.get("ok", false))
				err = str(sres.get("error", ""))
				notice = str(sres.get("notice", ""))
			else:
				err = "暂存存档文件失败"
			remove_dir_recursive(tmp_dir)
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
		ok_file = not raw_bytes.is_empty() and write_bytes_atomic(save_dir.path_join(target_json), raw_bytes)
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
			ok = not raw.is_empty() and write_bytes_atomic(save_dir.path_join(sys_target), raw)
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

class_name SaveTransferRetailBridge
extends RefCounted
## Retail (.sav), Unity R24 (.wsv), HBOX (.rpgsave / hbox_localstorage.json), and
## native JSON save naming, probing, format-specific inspection, and session glue.

const _ZipCodec := preload("res://presentation_gd/SaveTransferZipCodec.gd")

const MAX_VISIBLE_SAVE_SLOTS := 32


static func is_ascii_digits(text: String) -> bool:
	if text.is_empty():
		return false
	for i in range(text.length()):
		var c := text.unicode_at(i)
		if c < 48 or c > 57:
			return false
	return true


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
		if is_ascii_digits(digits):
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
		if is_ascii_digits(j_digits):
			var j_slot := int(j_digits)
			if j_slot >= 1 and j_slot <= 99:
				return j_slot
	if lower.begins_with("file") and lower.ends_with(".rpgsave"):
		var r_digits := lower.substr(4, lower.length() - 12)
		if r_digits.length() >= 1 and r_digits.length() <= 2 and is_ascii_digits(r_digits):
			var r_slot := int(r_digits)
			if r_slot >= 1 and r_slot <= 99:
				return r_slot
	if lower.begins_with("slot") and lower.ends_with(".wsv"):
		var w_digits := lower.substr(4, lower.length() - 8)
		if w_digits.length() >= 1 and w_digits.length() <= 2 and is_ascii_digits(w_digits):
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
	if digits.length() < 1 or digits.length() > 2 or not is_ascii_digits(digits):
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
	if not _ZipCodec.is_safe_save_archive_path(entry_name):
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


static func is_pure_base64_or_text(buf: PackedByteArray) -> bool:
	if buf.is_empty():
		return false
	for b in buf:
		var is_alnum := (b >= 0x30 and b <= 0x39) or (b >= 0x41 and b <= 0x5A) or (b >= 0x61 and b <= 0x7A)
		var is_b64_sym := b == 0x2B or b == 0x2F or b == 0x3D or b == 0x2D or b == 0x5F
		var is_ws := b == 0x20 or b == 0x09 or b == 0x0A or b == 0x0D
		if not (is_alnum or is_b64_sym or is_ws):
			return false
	return true


static func looks_like_wolf_sav_head(head: PackedByteArray) -> bool:
	if head.size() <= 0x14 or is_pure_base64_or_text(head):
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
	if looks_like_wolf_sav_head(head):
		return "sav"
	return "binary_or_text"


static func default_format_label(format_id: String) -> String:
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


static func to_string_array(raw: Variant) -> Array[String]:
	var out: Array[String] = []
	if raw is Array:
		for item in raw:
			var s := str(item).strip_edges()
			if not s.is_empty() and not out.has(s):
				out.append(s)
	return out


static func to_int_array(raw: Variant) -> Array[int]:
	var out: Array[int] = []
	if raw is Array:
		for item in raw:
			var n := int(item)
			if n >= 1 and n <= 99 and not out.has(n):
				out.append(n)
	out.sort()
	return out


static func append_unique_strings(dst: Array[String], src: Array[String]) -> void:
	for s in src:
		if not s.is_empty() and not dst.has(s):
			dst.append(s)


static func probe_via_session(file_path: String, session_ctrl: Object) -> Dictionary:
	if session_ctrl == null or not session_ctrl.has_method("ProbeSaveFile"):
		return {}
	var raw := str(session_ctrl.call("ProbeSaveFile", file_path))
	if raw.is_empty():
		return {}
	var parsed: Variant = JSON.parse_string(raw)
	if parsed is Dictionary:
		return parsed
	return {}


static func is_hbox_bundle_dict(d: Dictionary) -> bool:
	for k in d.keys():
		var ks := str(k)
		if ks.begins_with("RPG File") or ks == "RPG Global" or ks == "RPG Common" or ks == "RPG Config":
			return true
	return false


static func hbox_bundle_slots(d: Dictionary) -> Array[int]:
	var slots: Array[int] = []
	for k in d.keys():
		var ks := str(k)
		if ks.begins_with("RPG File") and not ks.ends_with("bak"):
			var num_str := ks.substr(8)
			if is_ascii_digits(num_str):
				var n := int(num_str)
				if n >= 1 and n <= 99 and not slots.has(n):
					slots.append(n)
	slots.sort()
	return slots


static func session_matches_save_dir(session_ctrl: Object, save_dir: String) -> bool:
	if session_ctrl == null:
		return false
	var sess_dir := str(session_ctrl.get("SaveDirectory"))
	if sess_dir.is_empty():
		return false
	return sess_dir.replace("\\", "/").rstrip("/") == save_dir.replace("\\", "/").rstrip("/")


static func import_slot_file_via_session(tmp_path: String, slot_num: int, is_sav: bool, session_ctrl: Object) -> Dictionary:
	if session_ctrl != null and session_ctrl.has_method("ImportSaveFileToSlot"):
		var ok := bool(session_ctrl.call("ImportSaveFileToSlot", tmp_path, slot_num))
		return {"ok": ok, "error": str(session_ctrl.get("LastError")), "notice": str(session_ctrl.get("LastImportNotice"))}
	if is_sav and session_ctrl != null and session_ctrl.has_method("ImportRetailSaveToSlot"):
		var ok_r := bool(session_ctrl.call("ImportRetailSaveToSlot", tmp_path, slot_num))
		return {"ok": ok_r, "error": str(session_ctrl.get("LastError")), "notice": str(session_ctrl.get("LastImportNotice"))}
	return {"ok": false, "error": "当前会话不支持该存档格式导入", "notice": ""}


static func import_system_file_via_session(tmp_path: String, orig_leaf_lower: String, target_name: String, session_ctrl: Object) -> Dictionary:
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


static func stage_retail_sav_export_dir(session_ctrl: Object) -> Dictionary:
	if session_ctrl == null or not session_ctrl.has_method("ExportAllToRetailSavDir"):
		return {"ok": false, "error": "当前会话不支持原版 .sav 导出", "stage_dir": ""}
	var stage_dir := ProjectSettings.globalize_path("user://cache/retail_export_%d" % Time.get_ticks_usec())
	var exported_count := int(session_ctrl.call("ExportAllToRetailSavDir", stage_dir, true))
	if exported_count <= 0:
		var err := str(session_ctrl.get("LastError"))
		_ZipCodec.remove_dir_recursive(stage_dir)
		return {"ok": false, "error": err if not err.is_empty() else "当前存档目录没有可导出的槽位", "stage_dir": ""}
	return {"ok": true, "error": "", "stage_dir": stage_dir}


static func stage_format_export_dir(format_id: String, session_ctrl: Object, include_thumbnails: bool = true) -> Dictionary:
	if session_ctrl == null or not session_ctrl.has_method("ExportAllToFormatDir"):
		return {"ok": false, "error": "", "stage_dir": "", "supported": false}
	var stage_dir := ProjectSettings.globalize_path("user://cache/format_export_%d" % Time.get_ticks_usec())
	var exported_count := int(session_ctrl.call("ExportAllToFormatDir", format_id, stage_dir, include_thumbnails))
	if exported_count <= 0:
		var err := str(session_ctrl.get("LastError"))
		_ZipCodec.remove_dir_recursive(stage_dir)
		return {"ok": false, "error": err if not err.is_empty() else "当前存档目录没有可导出的槽位", "stage_dir": "", "supported": true}
	return {"ok": true, "error": "", "stage_dir": stage_dir, "supported": true}


static func _rand_hex_suffix() -> String:
	var rng := Crypto.new()
	var bytes := rng.generate_random_bytes(6)
	return bytes.hex_encode()


static func _make_tracked_cache_path(prefix: String, ext: String) -> String:
	var p := ProjectSettings.globalize_path("user://cache/%s_%d_%s%s" % [prefix, Time.get_ticks_usec(), _rand_hex_suffix(), ext])
	_ZipCodec.register_active_transfer_path(p)
	return p


static func _cleanup_tracked_cache_file(path: String) -> void:
	if not path.is_empty():
		if FileAccess.file_exists(path):
			DirAccess.remove_absolute(path)
		_ZipCodec.unregister_active_transfer_path(path)


static func _cleanup_tracked_cache_dir(dir_path: String) -> void:
	if not dir_path.is_empty():
		_ZipCodec.remove_dir_recursive(dir_path)
		_ZipCodec.unregister_active_transfer_path(dir_path)


static func _read_staged_entry_bytes(entry_files: Dictionary, entry_name: String) -> Dictionary:
	var entry: Dictionary = entry_files[entry_name]
	var expected_len: int = entry["size"]
	var f := FileAccess.open(entry["path"], FileAccess.READ)
	if f == null or f.get_length() != expected_len:
		return {"ok": false, "error": "无法读取暂存文件：%s" % _ZipCodec.truncate_ui_name(entry_name)}
	var data := f.get_buffer(expected_len)
	var read_err := f.get_error()
	f.close()
	if read_err != OK or data.size() != expected_len:
		return {"ok": false, "error": "读取暂存文件失败：%s" % _ZipCodec.truncate_ui_name(entry_name)}
	return {"ok": true, "data": data}


static func _validate_native_json_bytes_fallback(raw: PackedByteArray, is_system: bool) -> String:
	if raw.is_empty():
		return "存档文件为空"
	if not _ZipCodec.is_valid_utf8(raw):
		return "存档不是有效的 UTF-8 JSON"
	var parsed: Variant = JSON.parse_string(raw.get_string_from_utf8())
	if not (parsed is Dictionary):
		return "存档不是有效的 JSON 对象"
	var dict := parsed as Dictionary
	var expected_schema := "lwsmf.system" if is_system else "lwsmf.save"
	if dict.has("schema") and str(dict.get("schema", "")) != expected_schema:
		return "存档 schema 不匹配"
	if not is_system and not dict.has("schema") and not dict.has("map_id") and not dict.has("vars"):
		return "缺少必要存档字段"
	return ""


static func extract_all_zip_entries_to_stage(zip_path: String, cd_check: Dictionary, stage_dir: String) -> Dictionary:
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
	if entries.size() > _ZipCodec.SAVE_ARCHIVE_MAX_ENTRIES:
		reader.close()
		raw_file.close()
		return {"ok": false, "error": "压缩包内文件数量超过上限（256 项）"}
	if DirAccess.make_dir_recursive_absolute(stage_dir) != OK:
		reader.close()
		raw_file.close()
		return {"ok": false, "error": "无法创建 ZIP 解压暂存目录"}
	var cd_sizes: Dictionary = cd_check.get("entry_sizes", {})
	var cd_meta: Dictionary = cd_check.get("entry_meta", {})
	var inflater := _ZipCodec.create_inflater()
	var entry_files: Dictionary = {}
	var total_uncompressed := 0
	var seq := 0
	for entry_name in entries:
		if entry_name.ends_with("/") or _ZipCodec.is_ignorable_save_archive_entry(entry_name):
			continue
		if not is_valid_save_archive_entry(entry_name):
			reader.close()
			raw_file.close()
			return {"ok": false, "error": "压缩包包含不支持或非法的路径：%s" % _ZipCodec.truncate_ui_name(entry_name)}
		var declared_size := int(cd_sizes.get(entry_name, -1))
		if declared_size < 0 or declared_size > _ZipCodec.SAVE_ARCHIVE_MAX_ENTRY_BYTES:
			reader.close()
			raw_file.close()
			return {"ok": false, "error": "单个文件超过 32 MiB 上限或目录不一致：%s" % _ZipCodec.truncate_ui_name(entry_name)}
		var leaf_lower := entry_name.replace("\\", "/").get_file().to_lower()
		if leaf_lower == "config.rpgsave":
			continue
		var entry_read := _ZipCodec.read_zip_entry_checked(raw_file, entry_name, cd_meta.get(entry_name, {}), _ZipCodec.SAVE_ARCHIVE_MAX_ENTRY_BYTES, inflater)
		if not bool(entry_read.get("ok", false)):
			reader.close()
			raw_file.close()
			return {"ok": false, "error": str(entry_read.get("error", "读取 ZIP 条目失败"))}
		var data: PackedByteArray = entry_read["data"]
		total_uncompressed += data.size()
		if total_uncompressed > _ZipCodec.SAVE_ARCHIVE_MAX_BYTES:
			reader.close()
			raw_file.close()
			return {"ok": false, "error": "解压总大小超过 256 MiB 上限"}
		var out_path := stage_dir.path_join("e_%d_%s.bin" % [seq, _rand_hex_suffix()])
		seq += 1
		if not _ZipCodec.write_bytes_atomic(out_path, data):
			reader.close()
			raw_file.close()
			return {"ok": false, "error": "写入 ZIP 解压暂存文件失败"}
		entry_files[entry_name] = {"path": out_path, "size": declared_size}
	reader.close()
	raw_file.close()
	return {"ok": true, "entries": entries, "entry_files": entry_files}


static func read_all_zip_entries_checked(zip_path: String, cd_check: Dictionary) -> Dictionary:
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
	if entries.size() > _ZipCodec.SAVE_ARCHIVE_MAX_ENTRIES:
		reader.close()
		raw_file.close()
		return {"ok": false, "error": "压缩包内文件数量超过上限（256 项）"}
	var cd_sizes: Dictionary = cd_check.get("entry_sizes", {})
	var cd_meta: Dictionary = cd_check.get("entry_meta", {})
	var inflater := _ZipCodec.create_inflater()
	var entry_bytes: Dictionary = {}
	var total_uncompressed := 0
	for entry_name in entries:
		if entry_name.ends_with("/") or _ZipCodec.is_ignorable_save_archive_entry(entry_name):
			continue
		if not is_valid_save_archive_entry(entry_name):
			reader.close()
			raw_file.close()
			return {"ok": false, "error": "压缩包包含不支持或非法的路径：%s" % _ZipCodec.truncate_ui_name(entry_name)}
		var declared_size := int(cd_sizes.get(entry_name, -1))
		if declared_size < 0 or declared_size > _ZipCodec.SAVE_ARCHIVE_MAX_ENTRY_BYTES:
			reader.close()
			raw_file.close()
			return {"ok": false, "error": "单个文件超过 32 MiB 上限或目录不一致：%s" % _ZipCodec.truncate_ui_name(entry_name)}
		var leaf_lower := entry_name.replace("\\", "/").get_file().to_lower()
		if leaf_lower == "config.rpgsave":
			continue
		var entry_read := _ZipCodec.read_zip_entry_checked(raw_file, entry_name, cd_meta.get(entry_name, {}), _ZipCodec.SAVE_ARCHIVE_MAX_ENTRY_BYTES, inflater)
		if not bool(entry_read.get("ok", false)):
			reader.close()
			raw_file.close()
			return {"ok": false, "error": str(entry_read.get("error", "读取 ZIP 条目失败"))}
		var data: PackedByteArray = entry_read["data"]
		total_uncompressed += data.size()
		if total_uncompressed > _ZipCodec.SAVE_ARCHIVE_MAX_BYTES:
			reader.close()
			raw_file.close()
			return {"ok": false, "error": "解压总大小超过 256 MiB 上限"}
		entry_bytes[entry_name] = data
	reader.close()
	raw_file.close()
	return {"ok": true, "entries": entries, "entry_bytes": entry_bytes}


static func _append_valid_name(state: Dictionary, leaf: String) -> void:
	var vn: PackedStringArray = state["valid_names"]
	vn.append(leaf)
	state["valid_names"] = vn


static func _append_conflict(state: Dictionary, target: String) -> void:
	var cf: PackedStringArray = state["conflicts"]
	if not cf.has(target):
		cf.append(target)
		state["conflicts"] = cf


static func _record_probe_metadata(state: Dictionary, probe: Dictionary, fallback_fmt: String) -> void:
	var detected_formats: Array[String] = state["detected_formats"]
	var losses: Array[String] = state["losses"]
	var issues: Array[String] = state["issues"]
	var fmt := str(probe.get("format_id", fallback_fmt))
	if not detected_formats.has(fmt):
		detected_formats.append(fmt)
	if str(state["detected_format_label"]).is_empty():
		state["detected_format_label"] = str(probe.get("format_label", default_format_label(fmt)))
	if int(state["detected_version"]) == 0 and probe.has("source_version"):
		state["detected_version"] = int(probe.get("source_version", 0))
	append_unique_strings(losses, to_string_array(probe.get("losses", [])))
	append_unique_strings(issues, to_string_array(probe.get("issues", [])))
	if str(state["summary"]).is_empty():
		state["summary"] = str(probe.get("summary", ""))


static func inspect_zip_hbox_bundle(entry_name: String, leaf: String, data: PackedByteArray, save_dir: String, session_ctrl: Object, state: Dictionary) -> String:
	var seen_targets: Dictionary = state["seen_targets"]
	var slots: Array[int] = state["slots"]
	var system_entries: Array[String] = state["system_entries"]
	var detected_formats: Array[String] = state["detected_formats"]
	var issues: Array[String] = state["issues"]
	var skipped_over_limit: Array[String] = state["skipped_over_limit"]
	var conflicts: PackedStringArray = state["conflicts"]
	if seen_targets.has("hbox_localstorage.json"):
		return "压缩包内存在冲突的目标文件：hbox_localstorage.json"
	seen_targets["hbox_localstorage.json"] = true
	var tmp_bundle := _make_tracked_cache_path("inspect_hbox", ".json")
	var bundle_probe: Dictionary = {}
	if _ZipCodec.write_bytes_atomic(tmp_bundle, data):
		bundle_probe = probe_via_session(tmp_bundle, session_ctrl)
	_cleanup_tracked_cache_file(tmp_bundle)
	var bundle_slots: Array[int] = []
	var bundle_has_system := false
	if not bundle_probe.is_empty():
		if not bool(bundle_probe.get("ok", false)):
			return "%s 校验失败：%s" % [leaf, str(bundle_probe.get("error", "无效 HBOX 存档包"))]
		state["has_hbox_bundle"] = true
		bundle_slots = to_int_array(bundle_probe.get("bundle_slots", []))
		bundle_has_system = bool(bundle_probe.get("is_system", false))
		var bf := str(bundle_probe.get("format_id", "hbox.rmmv"))
		if not detected_formats.has(bf):
			detected_formats.append(bf)
		if str(state["detected_format_label"]).is_empty():
			state["detected_format_label"] = str(bundle_probe.get("format_label", default_format_label(bf)))
		var losses: Array[String] = state["losses"]
		append_unique_strings(losses, to_string_array(bundle_probe.get("losses", [])))
		append_unique_strings(issues, to_string_array(bundle_probe.get("issues", [])))
		if str(state["summary"]).is_empty():
			state["summary"] = str(bundle_probe.get("summary", ""))
	else:
		var parsed_bundle: Variant = JSON.parse_string(data.get_string_from_utf8())
		if not (parsed_bundle is Dictionary) or not is_hbox_bundle_dict(parsed_bundle):
			return "%s 不是有效的 HBOX localStorage 存档包" % leaf
		state["has_hbox_bundle"] = true
		bundle_slots = hbox_bundle_slots(parsed_bundle)
		bundle_has_system = parsed_bundle.has("RPG Common")
		if not detected_formats.has("hbox.rmmv"):
			detected_formats.append("hbox.rmmv")
	for bs in bundle_slots:
		var b_target := "save_%02d.json" % bs
		if bs > MAX_VISIBLE_SAVE_SLOTS:
			var b_label := "save_%02d" % bs
			append_unique_strings(issues, ["已跳过超出 %d 槽显示上限的存档 %s" % [MAX_VISIBLE_SAVE_SLOTS, b_label]])
			if not skipped_over_limit.has(b_label):
				skipped_over_limit.append(b_label)
			continue
		if not slots.has(bs):
			slots.append(bs)
		if seen_targets.has(b_target):
			return "压缩包内存在冲突的槽位目标：%s" % b_target
		seen_targets[b_target] = true
		if not save_dir.is_empty() and FileAccess.file_exists(save_dir.path_join(b_target)) and not conflicts.has(b_target):
			_append_conflict(state, b_target)
			conflicts = state["conflicts"]
	if bundle_has_system:
		if seen_targets.has("System.json"):
			return "压缩包内存在冲突的目标文件：System.json"
		seen_targets["System.json"] = true
		system_entries.append(entry_name)
		if not save_dir.is_empty() and FileAccess.file_exists(save_dir.path_join("System.json")) and not conflicts.has("System.json"):
			_append_conflict(state, "System.json")
	_append_valid_name(state, leaf)
	return ""


static func inspect_zip_rpgsave(entry_name: String, leaf: String, leaf_lower: String, data: PackedByteArray, save_dir: String, session_ctrl: Object, state: Dictionary) -> String:
	var seen_targets: Dictionary = state["seen_targets"]
	var slots: Array[int] = state["slots"]
	var slot_entries: Array[String] = state["slot_entries"]
	var system_entries: Array[String] = state["system_entries"]
	var metadata_entries: Array[String] = state["metadata_entries"]
	var detected_formats: Array[String] = state["detected_formats"]
	var issues: Array[String] = state["issues"]
	var skipped_over_limit: Array[String] = state["skipped_over_limit"]
	if leaf_lower == "global.rpgsave":
		if seen_targets.has("global.rpgsave"):
			return "压缩包内存在冲突的目标文件：%s" % leaf
		seen_targets["global.rpgsave"] = true
		if data.is_empty():
			return "%s 为空文件" % leaf
		metadata_entries.append(entry_name)
		_append_valid_name(state, leaf)
		if not detected_formats.has("hbox.rmmv"):
			detected_formats.append("hbox.rmmv")
		return ""
	var tmp_rpg := _make_tracked_cache_path("inspect_rpg", ".rpgsave")
	var rpg_probe: Dictionary = {}
	if _ZipCodec.write_bytes_atomic(tmp_rpg, data):
		rpg_probe = probe_via_session(tmp_rpg, session_ctrl)
	_cleanup_tracked_cache_file(tmp_rpg)
	if not rpg_probe.is_empty():
		if not bool(rpg_probe.get("ok", false)):
			return "%s 校验失败：%s" % [leaf, str(rpg_probe.get("error", "无效 .rpgsave"))]
		_record_probe_metadata(state, rpg_probe, "hbox.rmmv")
	elif data.is_empty() or not is_pure_base64_or_text(data.slice(0, mini(64, data.size()))):
		return "%s 不是有效的 RPG Maker MV 存档" % leaf
	else:
		if not detected_formats.has("hbox.rmmv"):
			detected_formats.append("hbox.rmmv")

	if leaf_lower == "common.rpgsave":
		if seen_targets.has("System.json"):
			return "压缩包内存在冲突的目标文件：System.json"
		seen_targets["System.json"] = true
		system_entries.append(entry_name)
		_append_valid_name(state, leaf)
		if not save_dir.is_empty() and FileAccess.file_exists(save_dir.path_join("System.json")):
			_append_conflict(state, "System.json")
	else:
		var r_slot := slot_from_entry_name(leaf_lower)
		if r_slot <= 0:
			return "不支持的 HBOX 存档槽位名：%s" % leaf
		if r_slot > MAX_VISIBLE_SAVE_SLOTS:
			var r_label := "save_%02d" % r_slot
			append_unique_strings(issues, ["已跳过超出 %d 槽显示上限的存档 %s" % [MAX_VISIBLE_SAVE_SLOTS, r_label]])
			if not skipped_over_limit.has(r_label):
				skipped_over_limit.append(r_label)
			return ""
		slot_entries.append(entry_name)
		if not slots.has(r_slot):
			slots.append(r_slot)
		_append_valid_name(state, leaf)
		var r_target := "save_%02d.json" % r_slot
		if seen_targets.has(r_target):
			return "压缩包内存在冲突的槽位目标：%s" % r_target
		seen_targets[r_target] = true
		if not save_dir.is_empty() and FileAccess.file_exists(save_dir.path_join(r_target)):
			_append_conflict(state, r_target)
	return ""


static func inspect_zip_json(entry_name: String, leaf: String, leaf_lower: String, data: PackedByteArray, save_dir: String, session_ctrl: Object, state: Dictionary) -> String:
	var seen_targets: Dictionary = state["seen_targets"]
	var slots: Array[int] = state["slots"]
	var slot_entries: Array[String] = state["slot_entries"]
	var system_entries: Array[String] = state["system_entries"]
	var detected_formats: Array[String] = state["detected_formats"]
	var issues: Array[String] = state["issues"]
	var skipped_over_limit: Array[String] = state["skipped_over_limit"]
	if not _ZipCodec.is_valid_utf8(data):
		return "%s 不是有效的 UTF-8 JSON" % leaf
	var json_text := data.get_string_from_utf8()
	if session_ctrl != null and session_ctrl.has_method("ValidateSaveJson"):
		var err := str(session_ctrl.call("ValidateSaveJson", json_text))
		if not err.is_empty():
			return "%s 校验失败：%s" % [leaf, err]
	elif not (JSON.parse_string(json_text) is Dictionary):
		return "%s 不是有效 JSON" % leaf
	if not detected_formats.has("native.json"):
		detected_formats.append("native.json")
	if str(state["detected_format_label"]).is_empty():
		state["detected_format_label"] = default_format_label("native.json")
	var sys_json_target := retail_system_target_name(leaf_lower)
	var j_target := leaf
	if not sys_json_target.is_empty():
		system_entries.append(entry_name)
		j_target = sys_json_target
	elif leaf_lower == "quicksave.json":
		state["has_quicksave"] = true
		j_target = "quicksave.json"
	else:
		var j_slot := slot_from_entry_name(leaf_lower)
		if j_slot > MAX_VISIBLE_SAVE_SLOTS:
			var j_label := "save_%02d" % j_slot
			append_unique_strings(issues, ["已跳过超出 %d 槽显示上限的存档 %s" % [MAX_VISIBLE_SAVE_SLOTS, j_label]])
			if not skipped_over_limit.has(j_label):
				skipped_over_limit.append(j_label)
			return ""
		if j_slot > 0:
			slot_entries.append(entry_name)
			if not slots.has(j_slot):
				slots.append(j_slot)
			j_target = "save_%02d.json" % j_slot
	if seen_targets.has(j_target):
		return "压缩包内存在冲突的目标文件：%s" % j_target
	seen_targets[j_target] = true
	_append_valid_name(state, leaf)
	if not save_dir.is_empty() and FileAccess.file_exists(save_dir.path_join(j_target)):
		_append_conflict(state, j_target)
	return ""


static func inspect_zip_sav(entry_name: String, leaf: String, leaf_lower: String, data: PackedByteArray, save_dir: String, session_ctrl: Object, state: Dictionary) -> String:
	var seen_targets: Dictionary = state["seen_targets"]
	var slots: Array[int] = state["slots"]
	var slot_entries: Array[String] = state["slot_entries"]
	var system_entries: Array[String] = state["system_entries"]
	var detected_formats: Array[String] = state["detected_formats"]
	var issues: Array[String] = state["issues"]
	var skipped_over_limit: Array[String] = state["skipped_over_limit"]
	if data.size() <= 0x14:
		return "%s 体积过小，不是有效的原版存档" % leaf
	var tmp_sav := _make_tracked_cache_path("inspect_sav", ".sav")
	var sav_probe: Dictionary = {}
	if _ZipCodec.write_bytes_atomic(tmp_sav, data):
		sav_probe = probe_via_session(tmp_sav, session_ctrl)
		if sav_probe.is_empty() and session_ctrl != null and session_ctrl.has_method("ValidateRetailSave"):
			var sav_err := str(session_ctrl.call("ValidateRetailSave", tmp_sav))
			_cleanup_tracked_cache_file(tmp_sav)
			if not sav_err.is_empty():
				return "%s 校验失败：%s" % [leaf, sav_err]
		else:
			_cleanup_tracked_cache_file(tmp_sav)
	else:
		_cleanup_tracked_cache_file(tmp_sav)
	if not sav_probe.is_empty():
		if not bool(sav_probe.get("ok", false)):
			return "%s 校验失败：%s" % [leaf, str(sav_probe.get("error", "原版存档校验失败"))]
		_record_probe_metadata(state, sav_probe, "steam.wolf")
	else:
		if not detected_formats.has("steam.wolf"):
			detected_formats.append("steam.wolf")
		if str(state["detected_format_label"]).is_empty():
			state["detected_format_label"] = default_format_label("steam.wolf")

	var sys_sav_target := retail_system_target_name(leaf_lower)
	var sav_target := leaf
	if not sys_sav_target.is_empty():
		system_entries.append(entry_name)
		sav_target = sys_sav_target
	else:
		var sav_slot := retail_sav_slot_from_name(leaf_lower)
		if sav_slot <= 0:
			return "不支持的原版存档槽位名：%s" % leaf
		if sav_slot > MAX_VISIBLE_SAVE_SLOTS:
			var s_label := "save_%02d" % sav_slot
			append_unique_strings(issues, ["已跳过超出 %d 槽显示上限的存档 %s" % [MAX_VISIBLE_SAVE_SLOTS, s_label]])
			if not skipped_over_limit.has(s_label):
				skipped_over_limit.append(s_label)
			return ""
		slot_entries.append(entry_name)
		if not slots.has(sav_slot):
			slots.append(sav_slot)
		sav_target = "save_%02d.json" % sav_slot
	if seen_targets.has(sav_target):
		return "压缩包内存在冲突的目标文件：%s" % sav_target
	seen_targets[sav_target] = true
	_append_valid_name(state, leaf)
	if not save_dir.is_empty() and FileAccess.file_exists(save_dir.path_join(sav_target)):
		_append_conflict(state, sav_target)
	return ""


static func inspect_zip_wsv(entry_name: String, leaf: String, leaf_lower: String, data: PackedByteArray, save_dir: String, session_ctrl: Object, state: Dictionary) -> String:
	var seen_targets: Dictionary = state["seen_targets"]
	var slots: Array[int] = state["slots"]
	var slot_entries: Array[String] = state["slot_entries"]
	var detected_formats: Array[String] = state["detected_formats"]
	var issues: Array[String] = state["issues"]
	var skipped_over_limit: Array[String] = state["skipped_over_limit"]
	var tmp_wsv := _make_tracked_cache_path("inspect_wsv", ".wsv")
	var wsv_probe: Dictionary = {}
	if _ZipCodec.write_bytes_atomic(tmp_wsv, data):
		wsv_probe = probe_via_session(tmp_wsv, session_ctrl)
	_cleanup_tracked_cache_file(tmp_wsv)
	if not wsv_probe.is_empty():
		if not bool(wsv_probe.get("ok", false)):
			return "%s 校验失败：%s" % [leaf, str(wsv_probe.get("error", "无效 .wsv 存档"))]
		var wf := str(wsv_probe.get("format_id", "r24.wsv"))
		if not detected_formats.has(wf):
			detected_formats.append(wf)
		if str(state["detected_format_label"]).is_empty():
			state["detected_format_label"] = str(wsv_probe.get("format_label", default_format_label(wf)))
		if str(state["summary"]).is_empty():
			state["summary"] = str(wsv_probe.get("summary", ""))
	else:
		if not detected_formats.has("r24.wsv"):
			detected_formats.append("r24.wsv")
		if str(state["detected_format_label"]).is_empty():
			state["detected_format_label"] = default_format_label("r24.wsv")
	var wsv_slot := slot_from_entry_name(leaf_lower)
	if wsv_slot <= 0:
		return "不支持的 Unity R24 存档槽位名：%s" % leaf
	if wsv_slot > MAX_VISIBLE_SAVE_SLOTS:
		var w_label := "save_%02d" % wsv_slot
		append_unique_strings(issues, ["已跳过超出 %d 槽显示上限的存档 %s" % [MAX_VISIBLE_SAVE_SLOTS, w_label]])
		if not skipped_over_limit.has(w_label):
			skipped_over_limit.append(w_label)
		return ""
	slot_entries.append(entry_name)
	if not slots.has(wsv_slot):
		slots.append(wsv_slot)
	var wsv_target := "save_%02d.json" % wsv_slot
	if seen_targets.has(wsv_target):
		return "压缩包内存在冲突的目标文件：%s" % wsv_target
	seen_targets[wsv_target] = true
	_append_valid_name(state, leaf)
	if not save_dir.is_empty() and FileAccess.file_exists(save_dir.path_join(wsv_target)):
		_append_conflict(state, wsv_target)
	return ""


static func inspect_single_import_file(path: String, kind: String, leaf_for_hint: String, session_ctrl: Object) -> Dictionary:
	var probe := probe_via_session(path, session_ctrl)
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
		var fmt_label := str(probe.get("format_label", default_format_label(fmt_id)))
		if fmt_label.is_empty():
			fmt_label = default_format_label(fmt_id)
		var src_ver := int(probe.get("source_version", 0))
		var is_sys := bool(probe.get("is_system", false)) or is_system_entry_name(leaf_for_hint)
		var is_bundle := bool(probe.get("is_bundle", false))
		var bundle_slots := to_int_array(probe.get("bundle_slots", []))
		var losses := to_string_array(probe.get("losses", []))
		var issues := to_string_array(probe.get("issues", []))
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
		if is_hbox_bundle_dict(parsed):
			var b_slots := hbox_bundle_slots(parsed)
			var empty_l: Array[String] = []
			var empty_i: Array[String] = []
			return {
				"ok": true,
				"error": "",
				"mode": "batch",
				"source_kind": "hbox_bundle",
				"format_id": "hbox.rmmv",
				"format_label": default_format_label("hbox.rmmv"),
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
			"format_label": default_format_label("native.json"),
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
			"format_label": default_format_label("steam.wolf"),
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


static func apply_zip_format_entry(
	stage_dir: String,
	leaf: String,
	leaf_lower: String,
	data: PackedByteArray,
	matched_session: Object,
	imported: int
) -> Dictionary:
	var ext := "sav" if leaf_lower.ends_with(".sav") else ("wsv" if leaf_lower.ends_with(".wsv") else "rpgsave")
	var slot_num := -1 if is_system_entry_name(leaf_lower) else slot_from_entry_name(leaf_lower)
	var tmp_name := ("file%d.rpgsave" % slot_num) if (ext == "rpgsave" and slot_num > 0) else ("apply_%d.%s" % [imported, ext])
	var tmp_file := stage_dir.path_join(tmp_name)
	if not _ZipCodec.write_bytes_atomic(tmp_file, data):
		return {"ok": false, "error": "暂存存档失败：%s" % _ZipCodec.truncate_ui_name(leaf), "slot_num": slot_num}
	var res: Dictionary
	if is_system_entry_name(leaf_lower):
		var sys_target := retail_system_target_name(leaf_lower)
		if sys_target.is_empty():
			sys_target = "System.json"
		res = import_system_file_via_session(tmp_file, leaf_lower, sys_target, matched_session)
	else:
		if slot_num <= 0:
			res = {"ok": false, "error": "非法存档槽位号：%s" % _ZipCodec.truncate_ui_name(leaf)}
		else:
			res = import_slot_file_via_session(tmp_file, slot_num, ext == "sav", matched_session)
	DirAccess.remove_absolute(tmp_file)
	if not bool(res.get("ok", false)):
		return {"ok": false, "error": "导入存档 %s 失败：%s" % [_ZipCodec.truncate_ui_name(leaf), str(res.get("error", "未知错误"))], "slot_num": slot_num}
	return {"ok": true, "error": "", "slot_num": slot_num}


static func apply_single_zip_payload(
	save_dir: String,
	target_json: String,
	target_slot: int,
	entry_name: String,
	save_bytes: PackedByteArray,
	global_bytes: PackedByteArray,
	matched_session: Object
) -> Dictionary:
	var leaf_lower := entry_name.replace("\\", "/").get_file().to_lower()
	var ok := false
	var err := ""
	var notice := ""
	if leaf_lower.ends_with(".json"):
		if matched_session != null and matched_session.has_method("ImportSaveFileToSlot"):
			var tmp_j := _make_tracked_cache_path("single", ".json")
			if _ZipCodec.write_bytes_atomic(tmp_j, save_bytes):
				var jres := import_slot_file_via_session(tmp_j, target_slot, false, matched_session)
				ok = bool(jres.get("ok", false))
				err = str(jres.get("error", ""))
				notice = str(jres.get("notice", ""))
			else:
				err = "暂存 JSON 存档失败"
			_cleanup_tracked_cache_file(tmp_j)
		else:
			var fb_err := _validate_native_json_bytes_fallback(save_bytes, false)
			if not fb_err.is_empty():
				err = fb_err
			else:
				ok = _ZipCodec.write_bytes_atomic(save_dir.path_join(target_json), save_bytes)
				if not ok:
					err = "写入 JSON 存档失败"
	else:
		var ext := leaf_lower.get_extension()
		if ext.is_empty():
			ext = "bin"
		var tmp_dir := ProjectSettings.globalize_path("user://cache/single_stage_%d_%s" % [Time.get_ticks_usec(), _rand_hex_suffix()])
		_ZipCodec.register_active_transfer_path(tmp_dir)
		DirAccess.make_dir_recursive_absolute(tmp_dir)
		var src_slot := slot_from_entry_name(leaf_lower)
		var staged_name := ("file%d.rpgsave" % src_slot) if (ext == "rpgsave" and src_slot > 0) else ("single.%s" % ext)
		var tmp_s := tmp_dir.path_join(staged_name)
		if not global_bytes.is_empty():
			_ZipCodec.write_bytes_atomic(tmp_dir.path_join("global.rpgsave"), global_bytes)
		if _ZipCodec.write_bytes_atomic(tmp_s, save_bytes):
			var sres := import_slot_file_via_session(tmp_s, target_slot, ext == "sav", matched_session)
			ok = bool(sres.get("ok", false))
			err = str(sres.get("error", ""))
			notice = str(sres.get("notice", ""))
		else:
			err = "暂存存档文件失败"
		_cleanup_tracked_cache_dir(tmp_dir)
	return {"ok": ok, "error": err, "notice": notice}

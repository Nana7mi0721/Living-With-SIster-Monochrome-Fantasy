class_name SaveTransferZipCodec
extends RefCounted
## Bounded ZIP read/write, central-directory/ZIP64 preflight, streaming Deflate
## bounds, active-transfer path tracking, and atomic file commit primitives.

const _ImportStagingQueue := preload("res://presentation/ImportStagingQueue.cs")

const SAVE_ARCHIVE_MAX_BYTES := 256 * 1024 * 1024
const SAVE_ARCHIVE_MAX_CD_BYTES := 4 * 1024 * 1024
const SAVE_ARCHIVE_MAX_ENTRIES := 256
const SAVE_ARCHIVE_MAX_ENTRY_BYTES := 32 * 1024 * 1024
const SAVE_ARCHIVE_MAX_DEFLATE_COMP_SLACK := 65536
const SAVE_ARCHIVE_MAX_DEFLATE_RATIO := 1032
const URI_COPY_CHUNK_BYTES := 1024 * 1024
const MAX_UI_ENTRY_NAME_LEN := 64

static var _active_transfer_mutex := Mutex.new()
static var _active_transfer_paths: Dictionary = {}


static var _crc32_table: PackedInt64Array = PackedInt64Array()


static func _compute_crc32(data: PackedByteArray) -> int:
	if _crc32_table.is_empty():
		_crc32_table.resize(256)
		for i in range(256):
			var c: int = i
			for _bit in range(8):
				if (c & 1) != 0:
					c = (c >> 1) ^ 0xEDB88320
				else:
					c = c >> 1
			_crc32_table[i] = c
	var crc: int = 0xFFFFFFFF
	for b in data:
		crc = (_crc32_table[(crc ^ b) & 0xFF] ^ (crc >> 8)) & 0xFFFFFFFF
	return (crc ^ 0xFFFFFFFF) & 0xFFFFFFFF


static func create_inflater() -> Object:
	return _ImportStagingQueue.new()


static func norm_abs_path(path: String) -> String:
	var clean := path.strip_edges()
	if clean.is_empty():
		return ""
	var abs_p := ProjectSettings.globalize_path(clean) if clean.contains("://") else clean
	abs_p = abs_p.replace("\\", "/").rstrip("/")
	return abs_p.to_lower() if OS.get_name() == "Windows" else abs_p


static func register_active_transfer_path(path: String) -> void:
	var norm := norm_abs_path(path)
	if norm.is_empty():
		return
	_active_transfer_mutex.lock()
	_active_transfer_paths[norm] = int(_active_transfer_paths.get(norm, 0)) + 1
	_active_transfer_mutex.unlock()


static func unregister_active_transfer_path(path: String) -> void:
	var norm := norm_abs_path(path)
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


static func is_active_transfer_path(path: String, extra_active: Array[String] = []) -> bool:
	var norm := norm_abs_path(path)
	if norm.is_empty():
		return false
	for raw in extra_active:
		var en := norm_abs_path(raw)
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


static func unique_temp_path(target_abs: String, tag: String = "part") -> String:
	return "%s.%s.%d.%d.%d.tmp" % [target_abs, tag, OS.get_process_id(), Time.get_ticks_usec(), randi()]


static func truncate_ui_name(raw: String, max_len: int = MAX_UI_ENTRY_NAME_LEN) -> String:
	var clean := raw.replace("\r", " ").replace("\n", " ")
	if clean.length() <= max_len:
		return clean
	return clean.substr(0, maxi(1, max_len - 1)) + "…"


static func swap_commit_part_file(part_abs: String, target_abs: String) -> bool:
	# Fallback for filesystems where rename_absolute cannot overwrite an existing target directly;
	# isolate the swap suffix so disaster-recovery .bak files are never touched.
	var swap_abs := unique_temp_path(target_abs, "swap")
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


static func commit_part_file(part_abs: String, target_abs: String) -> bool:
	if part_abs.strip_edges().is_empty() or target_abs.strip_edges().is_empty():
		return false
	if DirAccess.rename_absolute(part_abs, target_abs) == OK:
		return true
	if not FileAccess.file_exists(target_abs):
		DirAccess.remove_absolute(part_abs)
		return false
	return swap_commit_part_file(part_abs, target_abs)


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
	var part_abs := unique_temp_path(target_abs, "part")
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
	return commit_part_file(part_abs, target_abs)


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
	var part_abs := unique_temp_path(target_abs, "part")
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
	return commit_part_file(part_abs, target_abs)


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


static func u16le(buf: PackedByteArray, off: int) -> int:
	return int(buf[off]) | (int(buf[off + 1]) << 8)


static func u32le(buf: PackedByteArray, off: int) -> int:
	return int(buf[off]) | (int(buf[off + 1]) << 8) | (int(buf[off + 2]) << 16) | (int(buf[off + 3]) << 24)


static func u64le(buf: PackedByteArray, off: int) -> int:
	var lo := u32le(buf, off)
	var hi := u32le(buf, off + 4)
	if hi < 0 or hi >= 0x80000000:
		return -1
	return lo | (hi << 32)


static func is_valid_utf8(bytes: PackedByteArray) -> bool:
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


static func pack_files_to_zip(save_dir: String, files: PackedStringArray, tmp_zip: String) -> Dictionary:
	var packer := ZIPPacker.new()
	if packer.open(tmp_zip) != OK:
		return {"ok": false, "error": "无法创建压缩包文件", "count": 0}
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
			return {"ok": false, "error": "读取存档文件失败：%s" % name, "count": 0}
		if packer.start_file(name) != OK:
			packer.close()
			DirAccess.remove_absolute(tmp_zip)
			return {"ok": false, "error": "写入压缩包失败（可能磁盘空间不足）", "count": 0}
		if packer.write_file(data) != OK:
			packer.close_file()
			packer.close()
			DirAccess.remove_absolute(tmp_zip)
			return {"ok": false, "error": "写入压缩包失败（可能磁盘空间不足）", "count": 0}
		if packer.close_file() != OK:
			packer.close()
			DirAccess.remove_absolute(tmp_zip)
			return {"ok": false, "error": "写入压缩包失败（可能磁盘空间不足）", "count": 0}
		count += 1
	if packer.close() != OK:
		DirAccess.remove_absolute(tmp_zip)
		return {"ok": false, "error": "写入压缩包失败（可能磁盘空间不足）", "count": 0}
	if count == 0:
		DirAccess.remove_absolute(tmp_zip)
		return {"ok": false, "error": "未能读取任何存档内容", "count": 0}
	return {"ok": true, "error": "", "count": count}


static func snapshot_zip_to_temp(zip_path: String) -> Dictionary:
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
		release_zip_snapshot(snap_path)
		return {"ok": false, "error": "写入 ZIP 快照失败"}
	while true:
		var chunk := f.get_buffer(URI_COPY_CHUNK_BYTES)
		if chunk.is_empty():
			if f.eof_reached():
				break
			dst.close()
			f.close()
			release_zip_snapshot(snap_path)
			return {"ok": false, "error": "读取 ZIP 压缩包失败"}
		copied += chunk.size()
		if copied > SAVE_ARCHIVE_MAX_BYTES:
			dst.close()
			f.close()
			release_zip_snapshot(snap_path)
			return {"ok": false, "error": "压缩包体积超出允许范围（上限 256 MiB）"}
		if not dst.store_buffer(chunk) or dst.get_error() != OK:
			dst.close()
			f.close()
			release_zip_snapshot(snap_path)
			return {"ok": false, "error": "写入 ZIP 快照失败"}
		if f.eof_reached():
			break
	dst.flush()
	var write_err := dst.get_error()
	dst.close()
	f.close()
	if write_err != OK or copied < 22:
		release_zip_snapshot(snap_path)
		return {"ok": false, "error": "压缩包不完整或已被截断"}
	return {"ok": true, "path": snap_path}


static func release_zip_snapshot(snap_path: String) -> void:
	if snap_path.is_empty():
		return
	unregister_active_transfer_path(snap_path)
	if FileAccess.file_exists(snap_path):
		DirAccess.remove_absolute(snap_path)


static func read_zip_entry_checked(f: FileAccess, entry_name: String, meta: Dictionary, max_entry_bytes: int, inflater: Object = null) -> Dictionary:
	var declared_size := int(meta.get("uncomp_size", -1))
	var comp_size := int(meta.get("comp_size", -1))
	var method := int(meta.get("method", -1))
	var data_offset := int(meta.get("data_offset", -1))
	var cd_offset := int(meta.get("cd_offset", -1))
	var expected_crc32 := int(meta.get("crc32", -1))
	if declared_size < 0 or declared_size > max_entry_bytes:
		return {"ok": false, "error": "单个文件超过 32 MiB 上限或目录不一致：%s" % truncate_ui_name(entry_name)}
	var data := PackedByteArray()
	if method == 0:
		if comp_size != declared_size or data_offset < 0 or (cd_offset >= 0 and data_offset + comp_size > cd_offset):
			return {"ok": false, "error": "ZIP 条目边界无效：%s" % truncate_ui_name(entry_name)}
		if comp_size > 0:
			f.seek(data_offset)
			data = f.get_buffer(comp_size)
			if data.size() != comp_size:
				return {"ok": false, "error": "读取 ZIP 存储数据失败：%s" % truncate_ui_name(entry_name)}
		if expected_crc32 >= 0:
			var actual_crc32 := _compute_crc32(data)
			if actual_crc32 != (expected_crc32 & 0xFFFFFFFF):
				return {"ok": false, "error": "ZIP 条目 CRC32 校验失败：%s" % truncate_ui_name(entry_name)}
	elif method == 8:
		if comp_size < 0 or comp_size > max_entry_bytes + SAVE_ARCHIVE_MAX_DEFLATE_COMP_SLACK:
			return {"ok": false, "error": "ZIP 条目压缩大小超出允许范围：%s" % truncate_ui_name(entry_name)}
		if data_offset < 0 or (cd_offset >= 0 and data_offset + comp_size > cd_offset):
			return {"ok": false, "error": "ZIP 条目边界无效：%s" % truncate_ui_name(entry_name)}
		if declared_size == 0 and comp_size > 2:
			return {"ok": false, "error": "检测到异常压缩条目：%s" % truncate_ui_name(entry_name)}
		if declared_size > 0 and comp_size == 0:
			return {"ok": false, "error": "检测到异常压缩条目：%s" % truncate_ui_name(entry_name)}
		f.seek(data_offset)
		var comp_bytes := f.get_buffer(comp_size) if comp_size > 0 else PackedByteArray()
		if comp_bytes.size() != comp_size:
			return {"ok": false, "error": "读取 ZIP 压缩数据失败：%s" % truncate_ui_name(entry_name)}
		var helper: Object = inflater if inflater != null else _ImportStagingQueue.new()
		if helper == null or not helper.has_method("InflateZipEntryBounded"):
			return {"ok": false, "error": "ZIP 有界解压组件不可用：%s" % truncate_ui_name(entry_name)}
		var inflated: Dictionary = helper.call("InflateZipEntryBounded", comp_bytes, max_entry_bytes, declared_size, expected_crc32)
		if not bool(inflated.get("ok", false)):
			var err_msg := str(inflated.get("error", "ZIP 条目解压失败"))
			return {"ok": false, "error": "%s：%s" % [err_msg, truncate_ui_name(entry_name)]}
		data = inflated.get("data", PackedByteArray())
	else:
		return {"ok": false, "error": "不支持的 ZIP 压缩方式：%s" % truncate_ui_name(entry_name)}
	if data.size() > max_entry_bytes:
		return {"ok": false, "error": "单个文件超过 32 MiB 上限：%s" % truncate_ui_name(entry_name)}
	if data.size() != declared_size:
		return {"ok": false, "error": "ZIP 条目解压长度与目录不一致：%s" % truncate_ui_name(entry_name)}
	return {"ok": true, "data": data}


static func preflight_zip_central_directory(zip_path: String) -> Dictionary:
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
			var comment_len := u16le(tail, i + 20)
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
		var alt_cd_size := u32le(tail, alt_off + 12)
		var alt_cd_off := u32le(tail, alt_off + 16)
		if alt_cd_size > 0 and alt_cd_off >= 0 and alt_cd_off + alt_cd_size <= alt_pos:
			f.seek(alt_cd_off)
			var sig := f.get_buffer(4)
			if sig.size() == 4 and sig[0] == 0x50 and sig[1] == 0x4B and sig[2] == 0x01 and sig[3] == 0x02:
				f.close()
				return {"ok": false, "error": "检测到异常多 EOCD 签名，已拒绝可疑 ZIP 压缩包"}
	var disk_num := u16le(tail, eocd_tail_off + 4)
	var cd_disk := u16le(tail, eocd_tail_off + 6)
	var disk_entries := u16le(tail, eocd_tail_off + 8)
	var cd_total := u16le(tail, eocd_tail_off + 10)
	var cd_size := u32le(tail, eocd_tail_off + 12)
	var cd_offset := u32le(tail, eocd_tail_off + 16)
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
		var z64_off := u64le(loc, 8)
		if z64_off < 0 or z64_off > eocd_pos - 76:
			f.close()
			return {"ok": false, "error": "无效的 ZIP64 偏移"}
		f.seek(z64_off)
		var z64 := f.get_buffer(56)
		if z64.size() != 56 or z64[0] != 0x50 or z64[1] != 0x4B or z64[2] != 0x06 or z64[3] != 0x06:
			f.close()
			return {"ok": false, "error": "无效的 ZIP64 EOCD"}
		disk_num = u32le(z64, 16)
		cd_disk = u32le(z64, 20)
		cd_total = u64le(z64, 32)
		cd_size = u64le(z64, 40)
		cd_offset = u64le(z64, 48)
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
		var version_made_by := u16le(cd_buf, pos + 4)
		var host_os := (version_made_by >> 8) & 0xFF
		var flags := u16le(cd_buf, pos + 8)
		var comp_method := u16le(cd_buf, pos + 10)
		var cd_crc32 := u32le(cd_buf, pos + 16)
		var comp_size := u32le(cd_buf, pos + 20)
		var uncomp_size := u32le(cd_buf, pos + 24)
		var is_z64_entry := uncomp_size == 0xFFFFFFFF or comp_size == 0xFFFFFFFF
		var name_len := u16le(cd_buf, pos + 28)
		var extra_len := u16le(cd_buf, pos + 30)
		var comment_len := u16le(cd_buf, pos + 32)
		var ext_attr := u32le(cd_buf, pos + 38)
		var lfh_offset := u32le(cd_buf, pos + 42)
		var next_pos := pos + 46 + name_len + extra_len + comment_len
		if next_pos > cd_buf.size():
			f.close()
			return {"ok": false, "error": "ZIP 中央目录记录越界"}
		if name_len <= 0:
			f.close()
			return {"ok": false, "error": "ZIP 条目文件名为空"}
		var raw_name := cd_buf.slice(pos + 46, pos + 46 + name_len)
		if raw_name.has(0) or not is_valid_utf8(raw_name):
			f.close()
			return {"ok": false, "error": "ZIP 条目包含无效 UTF-8 文件名"}
		var entry_name := raw_name.get_string_from_utf8()
		var mode_type := (ext_attr >> 16) & 0xF000
		if (host_os == 3 or host_os == 19 or mode_type == 0xA000) and mode_type == 0xA000:
			f.close()
			return {"ok": false, "error": "压缩包包含符号链接条目，已拒绝：%s" % truncate_ui_name(entry_name)}
		var norm_name := entry_name.replace("\\", "/").to_lower()
		if seen_raw_names.has(entry_name) or seen_norm_names.has(norm_name):
			f.close()
			return {"ok": false, "error": "压缩包内存在重复条目：%s" % truncate_ui_name(entry_name)}
		seen_raw_names[entry_name] = true
		seen_norm_names[norm_name] = true
		if uncomp_size == 0xFFFFFFFF or comp_size == 0xFFFFFFFF or lfh_offset == 0xFFFFFFFF:
			var ex_pos := pos + 46 + name_len
			var ex_end := ex_pos + extra_len
			while ex_pos + 4 <= ex_end:
				var hid := u16le(cd_buf, ex_pos)
				var hlen := u16le(cd_buf, ex_pos + 2)
				var data_pos := ex_pos + 4
				var data_end := mini(ex_end, data_pos + hlen)
				if hid == 0x0001:
					var zpos := data_pos
					if uncomp_size == 0xFFFFFFFF and zpos + 8 <= data_end:
						uncomp_size = u64le(cd_buf, zpos)
						zpos += 8
					if comp_size == 0xFFFFFFFF and zpos + 8 <= data_end:
						comp_size = u64le(cd_buf, zpos)
						zpos += 8
					if lfh_offset == 0xFFFFFFFF and zpos + 8 <= data_end:
						lfh_offset = u64le(cd_buf, zpos)
					break
				ex_pos = data_pos + hlen
		pos = next_pos
		if entry_name.ends_with("/"):
			continue
		if uncomp_size < 0 or uncomp_size > SAVE_ARCHIVE_MAX_ENTRY_BYTES:
			f.close()
			return {"ok": false, "error": "单个文件超过 32 MiB 上限：%s" % truncate_ui_name(entry_name)}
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
	var entry_ranges: Array[Dictionary] = []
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
			return {"ok": false, "error": "不支持加密的 ZIP 条目：%s" % truncate_ui_name(entry_name)}
		if comp_method != 0 and comp_method != 8:
			f.close()
			return {"ok": false, "error": "不支持的 ZIP 压缩方式：%s" % truncate_ui_name(entry_name)}
		if comp_size < 0 or comp_size > SAVE_ARCHIVE_MAX_BYTES:
			f.close()
			return {"ok": false, "error": "ZIP 条目压缩大小无效：%s" % truncate_ui_name(entry_name)}
		if comp_method == 8:
			if comp_size > SAVE_ARCHIVE_MAX_ENTRY_BYTES + SAVE_ARCHIVE_MAX_DEFLATE_COMP_SLACK:
				f.close()
				return {"ok": false, "error": "ZIP 条目压缩大小超出允许范围：%s" % truncate_ui_name(entry_name)}
			if uncomp_size == 0 and comp_size > 2:
				f.close()
				return {"ok": false, "error": "检测到异常压缩条目：%s" % truncate_ui_name(entry_name)}
			if uncomp_size > 0 and comp_size == 0:
				f.close()
				return {"ok": false, "error": "检测到异常压缩条目：%s" % truncate_ui_name(entry_name)}
			if uncomp_size > 1024 and comp_size > 0 and uncomp_size > comp_size * SAVE_ARCHIVE_MAX_DEFLATE_RATIO:
				f.close()
				return {"ok": false, "error": "检测到异常压缩比 ZIP 炸弹：%s" % truncate_ui_name(entry_name)}
		if lfh_offset < 0 or lfh_offset + 30 > cd_offset:
			f.close()
			return {"ok": false, "error": "ZIP 本地文件头偏移无效：%s" % truncate_ui_name(entry_name)}
		f.seek(lfh_offset)
		var lfh := f.get_buffer(30)
		if lfh.size() != 30 or lfh[0] != 0x50 or lfh[1] != 0x4B or lfh[2] != 0x03 or lfh[3] != 0x04:
			f.close()
			return {"ok": false, "error": "ZIP 本地文件头签名无效：%s" % truncate_ui_name(entry_name)}
		var lfh_flags := u16le(lfh, 6)
		var lfh_method := u16le(lfh, 8)
		var lfh_crc32 := u32le(lfh, 14)
		var lfh_comp := u32le(lfh, 18)
		var lfh_uncomp := u32le(lfh, 22)
		var lfh_name_len := u16le(lfh, 26)
		var lfh_extra_len := u16le(lfh, 28)
		if lfh_method != comp_method:
			f.close()
			return {"ok": false, "error": "ZIP 本地头与中央目录不一致：%s" % truncate_ui_name(entry_name)}
		if (flags & 0x08) != (lfh_flags & 0x08):
			f.close()
			return {"ok": false, "error": "ZIP 本地头与中央目录标志不一致：%s" % truncate_ui_name(entry_name)}
		var data_offset := lfh_offset + 30 + lfh_name_len + lfh_extra_len
		if data_offset > cd_offset or comp_size > cd_offset - data_offset:
			f.close()
			return {"ok": false, "error": "ZIP 条目数据越界：%s" % truncate_ui_name(entry_name)}
		var entry_end := data_offset + comp_size
		if (flags & 0x08) == 0:
			if lfh_crc32 != cd_crc32:
				f.close()
				return {"ok": false, "error": "ZIP 本地头 CRC32 不一致：%s" % truncate_ui_name(entry_name)}
			if lfh_comp != 0xFFFFFFFF and lfh_comp != comp_size:
				f.close()
				return {"ok": false, "error": "ZIP 本地头压缩大小不一致：%s" % truncate_ui_name(entry_name)}
			if lfh_uncomp != 0xFFFFFFFF and lfh_uncomp != uncomp_size:
				f.close()
				return {"ok": false, "error": "ZIP 本地头解压大小不一致：%s" % truncate_ui_name(entry_name)}
		else:
			if (lfh_crc32 != 0 and lfh_crc32 != cd_crc32) \
					or (lfh_comp != 0 and lfh_comp != 0xFFFFFFFF and lfh_comp != comp_size) \
					or (lfh_uncomp != 0 and lfh_uncomp != 0xFFFFFFFF and lfh_uncomp != uncomp_size):
				f.close()
				return {"ok": false, "error": "ZIP 本地头数据描述符字段不一致：%s" % truncate_ui_name(entry_name)}
			var dd_offset := data_offset + comp_size
			var dd_avail := cd_offset - dd_offset
			var min_dd_bytes := 20 if is_z64_entry else 12
			if dd_avail < min_dd_bytes:
				f.close()
				return {"ok": false, "error": "ZIP 数据描述符缺失或截断：%s" % truncate_ui_name(entry_name)}
			f.seek(dd_offset)
			var dd_buf := f.get_buffer(mini(dd_avail, 24))
			var has_dd_sig := dd_buf.size() >= 4 and dd_buf[0] == 0x50 and dd_buf[1] == 0x4B and dd_buf[2] == 0x07 and dd_buf[3] == 0x08
			var dd_base := 4 if has_dd_sig else 0
			if dd_buf.size() < dd_base + min_dd_bytes:
				f.close()
				return {"ok": false, "error": "ZIP 数据描述符截断：%s" % truncate_ui_name(entry_name)}
			var dd_crc := u32le(dd_buf, dd_base)
			var dd_comp := u64le(dd_buf, dd_base + 4) if is_z64_entry else u32le(dd_buf, dd_base + 4)
			var dd_uncomp := u64le(dd_buf, dd_base + 12) if is_z64_entry else u32le(dd_buf, dd_base + 8)
			if dd_crc != cd_crc32 or dd_comp != comp_size or dd_uncomp != uncomp_size:
				f.close()
				return {"ok": false, "error": "ZIP 数据描述符与中央目录不一致：%s" % truncate_ui_name(entry_name)}
			entry_end = dd_offset + dd_base + min_dd_bytes
		entry_ranges.append({
			"start": lfh_offset,
			"end": entry_end,
			"name": entry_name,
		})
		entry_meta[entry_name] = {
			"uncomp_size": uncomp_size,
			"comp_size": comp_size,
			"method": comp_method,
			"data_offset": data_offset,
			"cd_offset": cd_offset,
			"flags": flags,
			"crc32": cd_crc32,
		}
	entry_ranges.sort_custom(func(a: Dictionary, b: Dictionary) -> bool:
		var sa := int(a["start"])
		var sb := int(b["start"])
		if sa != sb:
			return sa < sb
		return int(a["end"]) < int(b["end"])
	)
	for r_idx in range(1, entry_ranges.size()):
		var prev_range: Dictionary = entry_ranges[r_idx - 1]
		var curr_range: Dictionary = entry_ranges[r_idx]
		if int(prev_range["end"]) > int(curr_range["start"]):
			f.close()
			return {"ok": false, "error": "检测到重叠的 ZIP 条目区间：%s" % truncate_ui_name(str(curr_range["name"]))}
	f.close()
	return {"ok": true, "total_uncompressed": total_uncompressed, "entry_sizes": entry_sizes, "entry_meta": entry_meta}


static func read_single_zip_import_entries(
	snap_zip_path: String,
	entry_name: String,
	thumb_entry: String,
	cd_meta: Dictionary,
	global_entry_name: String = ""
) -> Dictionary:
	var raw_zip := FileAccess.open(snap_zip_path, FileAccess.READ)
	var reader := ZIPReader.new()
	if raw_zip == null or reader.open(snap_zip_path) != OK:
		if raw_zip != null:
			raw_zip.close()
		return {"ok": false, "error": "无法打开压缩包"}
	var inflater := _ImportStagingQueue.new()
	var save_read := read_zip_entry_checked(raw_zip, entry_name, cd_meta.get(entry_name, {}), SAVE_ARCHIVE_MAX_ENTRY_BYTES, inflater)
	if not bool(save_read.get("ok", false)):
		reader.close()
		raw_zip.close()
		return {"ok": false, "error": str(save_read.get("error", "读取存档条目失败"))}
	var save_bytes: PackedByteArray = save_read["data"]
	var thumb_bytes := PackedByteArray()
	var issues: Array[String] = []
	if not thumb_entry.is_empty():
		var thumb_read := read_zip_entry_checked(raw_zip, thumb_entry, cd_meta.get(thumb_entry, {}), SAVE_ARCHIVE_MAX_ENTRY_BYTES, inflater)
		if bool(thumb_read.get("ok", false)):
			thumb_bytes = thumb_read["data"]
		else:
			issues.append("包内缩略图校验失败，已跳过")
	var global_bytes := PackedByteArray()
	if not global_entry_name.is_empty():
		var g_read := read_zip_entry_checked(raw_zip, global_entry_name, cd_meta.get(global_entry_name, {}), SAVE_ARCHIVE_MAX_ENTRY_BYTES, inflater)
		if bool(g_read.get("ok", false)):
			global_bytes = g_read["data"]
	reader.close()
	raw_zip.close()
	if save_bytes.size() > SAVE_ARCHIVE_MAX_ENTRY_BYTES or thumb_bytes.size() > SAVE_ARCHIVE_MAX_ENTRY_BYTES \
			or global_bytes.size() > SAVE_ARCHIVE_MAX_ENTRY_BYTES:
		return {"ok": false, "error": "单个文件超过 32 MiB 上限"}
	return {
		"ok": true,
		"error": "",
		"save_bytes": save_bytes,
		"thumb_bytes": thumb_bytes,
		"global_bytes": global_bytes,
		"issues": issues,
	}


static func find_global_rpgsave_entry(snap_zip_path: String) -> String:
	var reader := ZIPReader.new()
	if reader.open(snap_zip_path) != OK:
		return ""
	var matched := ""
	for z_entry in reader.get_files():
		if not z_entry.ends_with("/") and is_safe_save_archive_path(z_entry) \
				and z_entry.replace("\\", "/").get_file().to_lower() == "global.rpgsave":
			matched = z_entry
			break
	reader.close()
	return matched

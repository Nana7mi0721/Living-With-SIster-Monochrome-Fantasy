extends RefCounted
## Worker-side source reads and admission checks for speculative texture and audio decodes.

const MAX_LOOKAHEAD_BYTES := 4 * 1024 * 1024
const MAX_THUMBNAIL_ENCODED_BYTES := 4 * 1024 * 1024
const MAX_THUMBNAIL_PIXELS := 1 * 1024 * 1024


class TextureJob:
	extends RefCounted

	var task_id := -1
	var wanted := true
	var started := false
	var claimed := false
	var result: Dictionary


static func invalidate_thumbnails(db: AssetDB) -> void:
	db._prefetch_mutex.lock()
	var keys := db._inflight_decode.keys() + db._pending_images.keys() + db._cache.keys()
	db._prefetch_mutex.unlock()
	for key in keys:
		if key.begins_with("tex:save/"):
			db.invalidate_path(key.substr(4))
	db._thumbnail_writes.clear()


static func defer_save_preview(db: AssetDB, logical: String) -> bool:
	var key := AssetDB._tex_cache_key(logical)
	if not key.begins_with("tex:save/") or db._cache.has(key):
		return false
	if not db._thumbnail_writes.has(key.substr(4)):
		db.prefetch_texture_async(logical)
	return true


static func resolve_thumbnail(save_dir: String, key: String, logical: String) -> String:
	if save_dir.is_empty() or key.get_base_dir() != "save":
		return ""
	var file_name := key.get_file()
	var raw_name := logical.replace("\\", "/").strip_edges().get_file()
	var candidates: Array[String] = [
		save_dir.path_join(file_name),
		save_dir.path_join("Save").path_join(file_name),
	]
	if not raw_name.is_empty() and raw_name != "." and raw_name != ".." and raw_name != file_name:
		candidates.append(save_dir.path_join(raw_name))
		candidates.append(save_dir.path_join("Save").path_join(raw_name))
	for candidate in candidates:
		if FileAccess.file_exists(candidate):
			return candidate
	# Windows paths are already matched case-insensitively by FileAccess.file_exists.
	if OS.get_name() != "Windows":
		var matched := _find_save_dir_file_ci(save_dir, file_name)
		if not matched.is_empty():
			return matched
	return ""


static func _find_save_dir_file_ci(base_save_dir: String, lower_file_name: String) -> String:
	if base_save_dir.is_empty() or lower_file_name.is_empty():
		return ""
	for dir_path in [base_save_dir, base_save_dir.path_join("Save")]:
		var dir := DirAccess.open(dir_path)
		if dir == null:
			continue
		dir.list_dir_begin()
		var entry := dir.get_next()
		while entry != "":
			if not dir.current_is_dir() and entry.to_lower() == lower_file_name:
				dir.list_dir_end()
				return dir_path.path_join(entry)
			entry = dir.get_next()
		dir.list_dir_end()
	return ""


static func _decode_thumbnail(path: String) -> Image:
	# A save can be replaced or deleted after the main thread resolves it.
	var file := FileAccess.open(path, FileAccess.READ)
	if file == null or file.get_length() > MAX_THUMBNAIL_ENCODED_BYTES:
		return null
	var data := file.get_buffer(file.get_length())
	var dims := _header_size(data)
	if dims.x <= 0 or dims.y <= 0 or dims.x * dims.y > MAX_THUMBNAIL_PIXELS:
		return null
	return AssetDB.MediaSniffer.image_from_bytes(data, path.get_extension())


static func decode_thumbnail_bounded(path: String) -> Image:
	return _decode_thumbnail(path)


static func decode_save_thumbnail(db: AssetDB, key: String, logical: String) -> Texture2D:
	if db.is_preload_suspended():
		return null
	var path := db.resolve(logical, "texture", true)
	if path.is_empty():
		db._record_miss(logical)
		return null
	var image := decode_thumbnail_bounded(path)
	if image == null:
		db._record_miss(logical)
		return null
	var decoded_bytes := db._image_byte_size(image)
	var tex := ImageTexture.create_from_image(image)
	db._store(key, tex, decoded_bytes)
	return tex


static func decode_texture(source_kind: String, target_path: String, source_reader: Object, lookahead: bool) -> Image:
	if lookahead and not _fits_lookahead(source_kind, target_path, source_reader):
		return null
	var image: Image = null
	match source_kind:
		"mod":
			if source_reader != null:
				if source_reader.has_method("TryReadImage"):
					var mod_res: Variant = source_reader.call("TryReadImage", target_path)
					if mod_res is Dictionary:
						var res_dict := mod_res as Dictionary
						if str(res_dict.get("status", "")) == "ok":
							var decoded: Variant = res_dict.get("image", null)
							if decoded is Image:
								image = decoded
				elif source_reader.has_method("ReadImage"):
					image = source_reader.call("ReadImage", target_path)
		"hd", "media":
			if source_reader != null:
				image = AssetDB._read_packed_image(source_reader, target_path)
		"thumbnail":
			image = _decode_thumbnail(target_path)
		"file":
			image = AssetDB._image_from_file(target_path)
	return image


# Only the worker probes headers. Unknown dimensions are left for an explicit draw.
static func _fits_lookahead(kind: String, path: String, reader: Object) -> bool:
	var data: PackedByteArray
	if kind == "file":
		var file := FileAccess.open(path, FileAccess.READ)
		if file == null:
			return false
		data = file.get_buffer(mini(32768, file.get_length()))
	elif kind == "media" or kind == "hd":
		if not reader.has_method("GetEntrySize") or not reader.has_method("Read"):
			return false
		var size := int(reader.call("GetEntrySize", path))
		if size <= 0 or size > MAX_LOOKAHEAD_BYTES:
			return false
		var raw: Variant = reader.call("Read", path)
		if not raw is PackedByteArray:
			return false
		data = raw
	else:
		return false
	var dims := _header_size(data)
	return dims.x > 0 and dims.y > 0 and dims.x * dims.y <= MAX_LOOKAHEAD_BYTES / 4


static func _be16(data: PackedByteArray, offset: int) -> int:
	return (data[offset] << 8) | data[offset + 1]


static func _header_size(data: PackedByteArray) -> Vector2i:
	if data.size() < 24:
		return Vector2i.ZERO
	match AssetDB.MediaSniffer.sniff_image_format(data):
		"png":
			if data.decode_u16(16) == 0 and data.decode_u16(20) == 0:
				return Vector2i(_be16(data, 18), _be16(data, 22))
		"jpg":
			var offset := 2
			while offset + 9 <= data.size() and data[offset] == 0xff:
				var marker := data[offset + 1]
				if marker >= 0xc0 and marker <= 0xc3:
					return Vector2i(_be16(data, offset + 7), _be16(data, offset + 5))
				var length := _be16(data, offset + 2)
				if length < 2 or marker == 0xda:
					break
				offset += 2 + length
		"webp":
			if data.size() >= 30:
				match data.slice(12, 16).get_string_from_ascii():
					"VP8X":
						return Vector2i(1 + (data.decode_u32(24) & 0xffffff), 1 + (data.decode_u32(26) >> 8))
					"VP8L":
						var packed := data.decode_u32(21)
						return Vector2i(1 + (packed & 0x3fff), 1 + ((packed >> 14) & 0x3fff))
					"VP8 ":
						return Vector2i(data.decode_u16(26) & 0x3fff, data.decode_u16(28) & 0x3fff)
		"bmp":
			if data.size() >= 26:
				return Vector2i(data.decode_s32(18), absi(data.decode_s32(22)))
		_:
			match data.slice(0, 8).get_string_from_ascii():
				"WOLFDLT2":
					return Vector2i(data.decode_u16(12), data.decode_u16(14))
				"WOLFASTC":
					return Vector2i(data.decode_s32(12), data.decode_s32(16))
	return Vector2i.ZERO


static func decode_audio(source_kind: String, target_path: String, source_reader: Object, is_long: bool, available: int) -> Dictionary:
	var stream: AudioStream = null
	var raw_size := 0
	if is_long and source_reader != null:
		var size_method := "GetAudioEntrySize" if source_kind == "mod" else "GetEntrySize"
		if source_reader.has_method(size_method):
			raw_size = maxi(0, int(source_reader.call(size_method, target_path)))
			if raw_size > available:
				return {}
	match source_kind:
		"mod":
			if source_reader != null and source_reader.has_method("ReadAudioStream"):
				stream = source_reader.call("ReadAudioStream", target_path)
				if not is_long and stream != null and source_reader.has_method("GetAudioEntrySize"):
					raw_size = maxi(0, int(source_reader.call("GetAudioEntrySize", target_path)))
		"media":
			if source_reader != null:
				if source_reader.has_method("ReadAudioStream"):
					stream = source_reader.call("ReadAudioStream", target_path)
					if not is_long and stream != null and source_reader.has_method("GetEntrySize"):
						raw_size = maxi(0, int(source_reader.call("GetEntrySize", target_path)))
				elif source_reader.has_method("Read"):
					var bytes: Variant = source_reader.call("Read", target_path)
					if bytes is PackedByteArray and not (bytes as PackedByteArray).is_empty():
						raw_size = (bytes as PackedByteArray).size()
						stream = AssetDB.MediaSniffer.audio_from_bytes(bytes as PackedByteArray, target_path.get_extension())
		"file":
			var file := FileAccess.open(target_path, FileAccess.READ)
			if file == null or (is_long and file.get_length() > available):
				return {}
			var bytes := file.get_buffer(file.get_length())
			if not bytes.is_empty():
				raw_size = bytes.size()
				stream = AssetDB.MediaSniffer.audio_from_bytes(bytes, target_path.get_extension())
	if stream != null:
		if "loop" in stream:
			stream.set("loop", false)
		if "loop_mode" in stream and stream is AudioStreamWAV:
			(stream as AudioStreamWAV).loop_mode = AudioStreamWAV.LOOP_DISABLED
	var aud_bytes := AssetDB._audio_byte_size(stream, raw_size) if stream != null else 0
	return {"stream": stream, "bytes": aud_bytes, "is_long": is_long}

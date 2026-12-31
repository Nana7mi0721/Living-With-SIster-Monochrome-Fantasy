extends RefCounted
## Absolute filesystem roots shared by editor and exported builds.
##
## res:// is a real project directory in the editor, but a virtual PCK prefix in
## exported builds; package data lives beside the executable there.

const DATA_FILES := ["manifest.json", "programs.json", "database.json", "map_tiles.json"]
const BROTLI_CAPABLE_FILES := ["programs.json", "database.json", "map_tiles.json"]
const MOBILE_DATA_ROOT := "user://mobile_data"
const MOBILE_MODS_ROOT := "user://mods"


static func is_android() -> bool:
	return OS.has_feature("android")


static func is_ios() -> bool:
	return OS.has_feature("ios")


static func resource_root() -> String:
	if is_android():
		return "res://"
	if OS.has_feature("template"):
		return OS.get_executable_path().get_base_dir()
	return ProjectSettings.globalize_path("res://")


static func resolve_package_root(
		p_is_android: bool,
		p_is_ios: bool,
		is_template: bool,
		res_root: String,
		user_mobile_root: String
	) -> String:
	if p_is_android:
		return user_mobile_root
	# iOS bundles inject game_data/ and work/all/ directly inside Payload/<App>.app/.
	if p_is_ios and is_template:
		return res_root.simplify_path()
	return res_root.path_join("..").simplify_path()


static func package_root() -> String:
	var android := is_android()
	var user_mobile := ProjectSettings.globalize_path(MOBILE_DATA_ROOT) if android else ""
	var res_root := "" if android else resource_root()
	return resolve_package_root(android, is_ios(), OS.has_feature("template"), res_root, user_mobile)


static func game_data_dir() -> String:
	return package_root().path_join("game_data")


static func resolve_mods_dir(
		p_is_android: bool,
		p_is_ios: bool,
		pkg_root: String,
		user_mods_root: String
	) -> String:
	# Mobile platforms keep mods under user://mods, isolated from user://mobile_data/work/all cleanup.
	if p_is_android or p_is_ios:
		return user_mods_root.simplify_path()
	return pkg_root.path_join("mods").simplify_path()


static func mods_dir() -> String:
	var env_override := OS.get_environment("LWSMF_MODS_DIR").strip_edges()
	if not env_override.is_empty():
		return env_override.simplify_path()
	var user_mods := ProjectSettings.globalize_path(MOBILE_MODS_ROOT)
	return resolve_mods_dir(is_android(), is_ios(), package_root(), user_mods)


static func _is_valid_utf8(bytes: PackedByteArray, start: int, size: int) -> bool:
	var i := start
	var stop := start + size
	while i < stop:
		var b0 := bytes[i]
		if b0 <= 0x7F:
			i += 1
		elif b0 >= 0xC2 and b0 <= 0xDF:
			if i + 1 >= stop or bytes[i + 1] < 0x80 or bytes[i + 1] > 0xBF:
				return false
			i += 2
		elif b0 >= 0xE0 and b0 <= 0xEF:
			if i + 2 >= stop:
				return false
			var b1 := bytes[i + 1]
			var b2 := bytes[i + 2]
			if (b0 == 0xE0 and b1 < 0xA0) or (b0 == 0xED and b1 > 0x9F) \
					or b1 < 0x80 or b1 > 0xBF or b2 < 0x80 or b2 > 0xBF:
				return false
			i += 3
		elif b0 >= 0xF0 and b0 <= 0xF4:
			if i + 3 >= stop:
				return false
			var b1 := bytes[i + 1]
			var b2 := bytes[i + 2]
			var b3 := bytes[i + 3]
			if (b0 == 0xF0 and b1 < 0x90) or (b0 == 0xF4 and b1 > 0x8F) \
					or b1 < 0x80 or b1 > 0xBF or b2 < 0x80 or b2 > 0xBF or b3 < 0x80 or b3 > 0xBF:
				return false
			i += 4
		else:
			return false
	return true


static func _valid_program_pool(metadata: PackedByteArray, strings: int, pool_size: int) -> bool:
	var pos := 0
	for i in range(strings):
		if pos + 4 > pool_size:
			return false
		var size := metadata.decode_s32(pos)
		pos += 4
		if size < 0 or size > 1024 * 1024 or pos + size > pool_size:
			return false
		if not _is_valid_utf8(metadata, pos, size):
			return false
		pos += size
	return pos == pool_size


static func _valid_program_binary(path: String) -> bool:
	const HEADER := 60
	const EVENT_ROW := 36
	const MAP_ROW := 16
	const MIB := 1024 * 1024
	var file := FileAccess.open(path, FileAccess.READ)
	if file == null or file.get_length() < HEADER:
		return false
	var length := file.get_length()
	var header := file.get_buffer(HEADER)
	if header.size() != HEADER or header.slice(0, 8) != "LWSBIN01".to_ascii_buffer() \
			or header.decode_u32(8) != 1 or header.decode_u32(12) != 0:
		return false
	var strings := header.decode_u32(16)
	var events := header.decode_u32(20)
	var maps := header.decode_u32(24)
	var events_at := header.decode_s64(36)
	var maps_at := header.decode_s64(44)
	var data_at := header.decode_s64(52)
	if strings > 512 * 1024 or events > 65536 or maps > 16384 or maps > strings \
			or header.decode_s64(28) != HEADER or events_at < HEADER + strings * 4 \
			or events_at > HEADER + 32 * MIB or maps_at != events_at + events * EVENT_ROW \
			or data_at != maps_at + maps * MAP_ROW or data_at > length or length - data_at > 32 * MIB:
		return false
	var metadata := file.get_buffer(data_at - HEADER)
	file.close()
	var pos := events_at - HEADER
	if metadata.size() != data_at - HEADER or not _valid_program_pool(metadata, strings, pos):
		return false
	var next_offset := data_at
	var previous := 0
	for i in range(events + maps):
		var is_event := i < events
		var record_id := metadata.decode_s32(pos)
		var size := metadata.decode_s32(pos + 12)
		if i != 0 and i != events and record_id <= previous:
			return false
		if metadata.decode_s64(pos + 4) != next_offset or size < (4 if is_event else 5) \
				or size > 16 * MIB or size > length - next_offset:
			return false
		if is_event and metadata.decode_u32(pos + 32) >= strings:
			return false
		previous = record_id
		next_offset += size
		pos += EVENT_ROW if is_event else MAP_ROW
	return next_offset == length


static func missing_data_files_in(base_dir: String) -> Array[String]:
	var missing: Array[String] = []
	for name in DATA_FILES:
		var path := base_dir.path_join(name)
		if FileAccess.file_exists(path):
			continue
		if name in BROTLI_CAPABLE_FILES and FileAccess.file_exists(path + ".br"):
			continue
		if name == "programs.json" and _valid_program_binary(base_dir.path_join("programs.lwsbin")):
			continue
		missing.append(path)
	return missing


static func data_ready() -> bool:
	return missing_data_files_in(game_data_dir()).is_empty()


static func env_value(upper_name: String, legacy_name: String) -> String:
	var val := OS.get_environment(upper_name)
	if not val.is_empty():
		return val
	return OS.get_environment(legacy_name)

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


static func missing_data_files_in(base_dir: String) -> Array[String]:
	var missing: Array[String] = []
	for name in DATA_FILES:
		var path := base_dir.path_join(name)
		if FileAccess.file_exists(path):
			continue
		if name in BROTLI_CAPABLE_FILES and FileAccess.file_exists(path + ".br"):
			continue
		if name == "programs.json" and FileAccess.file_exists(base_dir.path_join("programs.lwsbin")):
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

class_name UiSkin
extends RefCounted
## Shared drawing helpers for the GDScript presentation layer.
##
## Every panel uses the 18x18 nine-patch (SystemFile/WindowBase.png) stretched with a 3 px
## corner, and every measurement is taken at the 1024x576 logical resolution.

const _AppPaths = preload("res://presentation_gd/AppPaths.gd")
const _AssetDB = preload("res://presentation_gd/AssetDB.gd")
const _MediaPakReader = preload("res://presentation/MediaPakReader.cs")
const WINDOW_BASE := "SystemFile/WindowBase.png"
const WINDOW_CORNER := 3
const BASE_FONT_SIZE := 20
const TEXT_OUTLINE_SIZE := 2

const FONT_NAMES: Array[String] = [
	"Microsoft YaHei UI",
	"Microsoft YaHei",
	"Noto Sans CJK SC",
	"Source Han Sans SC",
	"PingFang SC",
	"YouYuan",
	"Segoe UI Symbol",
	"sans-serif",
]

# Simplified Chinese font priority avoids Android FontConfig mixing Japanese glyphs when Lolita.ttf is absent.
const ANDROID_FONT_NAMES: Array[String] = [
	"Noto Sans CJK SC",
	"Noto Sans SC",
	"Source Han Sans SC",
	"Droid Sans Fallback",
	"MiSans",
	"sans-serif",
]

const IOS_FONT_NAMES: Array[String] = [
	"PingFang SC",
	"Hiragino Sans GB",
	"Noto Sans CJK SC",
	"Source Han Sans SC",
	"sans-serif",
]

## Actual bold faces are preferred; this embolden keeps regular-only CJK faces legible.
const FALLBACK_EMBOLDEN := 0.32
const RETAIL_EMBOLDEN := 0.22

## SystemDB Type 12 text colour palette (color[0..29]).
const TEXT_COLORS: Array[Color] = [
	Color8(255, 255, 255), # 0 white
	Color8(140, 175, 255), # 1 blue (weekday Sat)
	Color8(210, 130, 130), # 2 soft red (weekday Sun)
	Color8(180, 255, 180), # 3 green
	Color8(90, 40, 0),     # 4 dark brown
	Color8(160, 80, 80),   # 5 muted red
	Color8(255, 140, 0),   # 6 orange
	Color8(255, 220, 150), # 7 warm cream
	Color8(100, 100, 100), # 8 mid grey
	Color8(0, 0, 0),       # 9 black (HUD stats on white panels)
	Color8(255, 255, 255), # 10 white
	Color8(170, 170, 200), # 11 lavender
	Color8(255, 100, 100), # 12 red
	Color8(255, 255, 255), # 13 white
	Color8(150, 150, 150), # 14 light grey
	Color8(75, 75, 75),    # 15 dark grey
	Color8(200, 255, 200), # 16 pale green
	Color8(255, 200, 200), # 17 pale red
	Color8(200, 200, 255), # 18 pale blue
	Color8(200, 200, 200), # 19 light grey
	Color8(0, 0, 0),       # 20 black
	Color8(0, 0, 0),       # 21 black
	Color8(0, 0, 0),       # 22 black
	Color8(0, 0, 0),       # 23 black
	Color8(0, 0, 0),       # 24 black
	Color8(0, 0, 0),       # 25 black
	Color8(0, 0, 0),       # 26 black
	Color8(0, 0, 0),       # 27 black
	Color8(0, 0, 0),       # 28 black
	Color8(0, 0, 0),       # 29 black
]

static var _font: Font = null
static var _bold_font: Font = null
static var _base_retail_font: FontFile = null
static var _base_retail_source: String = ""
static var _base_retail_probed := false
static var _base_retail_is_retail_lolita := false
static var _sys_ui_font: Font = null
static var _sys_ui_bold_font: Font = null
static var _base_sys_ui_font: FontFile = null
static var _base_sys_ui_source: String = ""
static var _base_sys_ui_probed := false
static var _sys_bold_face: Font = null
static var _sys_bold_face_probed := false
static var _sys_font_regular: Font = null
static var _sys_font_bold: Font = null
static var _strict_font_override: int = -1
static var _font_source: String = "unloaded"
static var _font_logged := false
static var _mod_vfs: Object = null
static var _faulted_mod_fonts: Array[Dictionary] = []
static var _mod_font_empty_cjk_samples: PackedStringArray = PackedStringArray()

const _MOD_FONT_EMPTY_CJK_PROBES: Array[int] = [
	0x9ED1, # 黑
	0x542F, # 启
	0x6863, # 档
	0x6548, # 效
	0x6E38, # 游
	0x9ED8, # 默
]
const MOD_FONT_CACHE_MAX_FILES := 5
const MOD_FONT_CACHE_MAX_BYTES := 64 * 1024 * 1024


static func _env_value(upper_name: String, legacy_name: String) -> String:
	var val := OS.get_environment(upper_name)
	return val if not val.is_empty() else OS.get_environment(legacy_name)


static func set_mod_vfs(vfs: Object) -> void:
	_mod_vfs = vfs
	_faulted_mod_fonts.clear()
	reset_font_cache()


static func faulted_mod_fonts() -> Array[Dictionary]:
	return _faulted_mod_fonts.duplicate(true)


static func mod_font_empty_cjk_samples() -> PackedStringArray:
	return _mod_font_empty_cjk_samples.duplicate()


static func _record_faulted_mod_font(mod_name: String, logical_path: String) -> void:
	var clean_mod := mod_name.strip_edges() if not mod_name.strip_edges().is_empty() else "Mod"
	var clean_path := logical_path.strip_edges()
	for existing in _faulted_mod_fonts:
		if str(existing.get("mod", "")) == clean_mod and str(existing.get("path", "")) == clean_path:
			return
	_faulted_mod_fonts.append({"kind": "font", "mod": clean_mod, "path": clean_path})
	push_warning("[ModFallback] kind=font mod=%s path=%s" % [clean_mod, clean_path])


static func reset_font_cache() -> void:
	_font = null
	_bold_font = null
	_base_retail_font = null
	_base_retail_source = ""
	_base_retail_probed = false
	_base_retail_is_retail_lolita = false
	_sys_ui_font = null
	_sys_ui_bold_font = null
	_base_sys_ui_font = null
	_base_sys_ui_source = ""
	_base_sys_ui_probed = false
	_font_source = "unloaded"
	_font_logged = false
	_mod_font_empty_cjk_samples = PackedStringArray()


## Strict retail font mode: when enabled (or LWSMF_STRICT_FONT=1 / LWsmf_STRICT_FONT=1), skip the OS/CJK
## fallback chain once Lolita.ttf loads, so out-of-corpus glyphs behave like DxLib.
static func is_strict_font_mode() -> bool:
	if _strict_font_override >= 0:
		return _strict_font_override == 1
	return _env_value("LWSMF_STRICT_FONT", "LWsmf_STRICT_FONT") == "1"


static func set_strict_font_mode(enabled: bool) -> void:
	_strict_font_override = 1 if enabled else 0
	_font = null
	_bold_font = null
	_base_retail_font = null
	_base_retail_source = ""
	_base_retail_probed = false
	_base_retail_is_retail_lolita = false


static func clear_strict_font_mode_override() -> void:
	_strict_font_override = -1
	_font = null
	_bold_font = null
	_base_retail_font = null
	_base_retail_source = ""
	_base_retail_probed = false
	_base_retail_is_retail_lolita = false


static func _find_retail_font_path(include_env: bool = true) -> String:
	var candidates: Array[String] = []
	if include_env:
		var env_font := OS.get_environment("LWSMF_FONT_PATH").strip_edges()
		if not env_font.is_empty():
			candidates.append(env_font)
	var pkg_root := _AppPaths.package_root()
	var res_root := _AppPaths.resource_root()
	var exe_dir := OS.get_executable_path().get_base_dir()
	var user_root := ProjectSettings.globalize_path("user://")
	var data_root := pkg_root.path_join("work/all").simplify_path()
	var raw_dirs: Array[String] = [
		data_root,
		data_root.path_join("Data"),
		pkg_root,
		pkg_root.path_join("Data"),
		res_root.path_join("Data"),
		exe_dir.path_join("Data"),
		exe_dir.path_join("work/all"),
		exe_dir,
		res_root,
		res_root.path_join("work/all"),
		user_root,
		user_root.path_join("Data"),
	]
	if OS.has_feature("editor"):
		raw_dirs.insert(7, pkg_root.path_join("work/out/retail_pairing/game").simplify_path())
	var dirs: Array[String] = []
	var seen_dirs: Dictionary = {}
	for raw_d in raw_dirs:
		if raw_d.is_empty():
			continue
		var norm_d := raw_d.simplify_path()
		var key_d := norm_d.to_lower() if OS.has_feature("windows") else norm_d
		if seen_dirs.has(key_d):
			continue
		seen_dirs[key_d] = true
		if DirAccess.dir_exists_absolute(norm_d):
			dirs.append(norm_d)
	for d in dirs:
		for name in ["Lolita.ttf", "LOLITA.TTF", "lolita.ttf"]:
			candidates.append(d.path_join(name))
	for p in candidates:
		if not p.is_empty() and FileAccess.file_exists(p):
			return p
	for d in dirs:
		var dir := DirAccess.open(d)
		if dir == null:
			continue
		dir.list_dir_begin()
		var item := dir.get_next()
		while not item.is_empty():
			if not dir.current_is_dir() and item.to_lower() == "lolita.ttf":
				dir.list_dir_end()
				return d.path_join(item)
			item = dir.get_next()
		dir.list_dir_end()
	return ""


static func _read_font_entry_from_pak(reader: Object) -> Dictionary:
	if reader == null:
		return {}
	for entry_name in ["Lolita.ttf", "LOLITA.TTF", "lolita.ttf", "Data/Lolita.ttf", "Data/LOLITA.TTF"]:
		if reader.Has(entry_name):
			var bytes = reader.Read(entry_name)
			if bytes != null and bytes.size() > 0:
				return {"entry": entry_name, "bytes": bytes}
	return {}


static func _find_retail_font_bytes_in_pak() -> Dictionary:
	var env_pak := _env_value("LWSMF_MEDIA_PAK", "LWsmf_MEDIA_PAK").strip_edges()
	if not env_pak.is_empty() and FileAccess.file_exists(env_pak):
		var env_reader = _MediaPakReader.new()
		if env_reader.Open(env_pak):
			var env_hit := _read_font_entry_from_pak(env_reader)
			env_reader.Close()
			if not env_hit.is_empty():
				return env_hit
	var shared_reader := _AssetDB.get_shared_media_pak()
	if shared_reader != null:
		var shared_hit := _read_font_entry_from_pak(shared_reader)
		if not shared_hit.is_empty():
			return shared_hit
	var pak_candidates: Array[String] = []
	var pkg_root := _AppPaths.package_root()
	var res_root := _AppPaths.resource_root()
	var exe_dir := OS.get_executable_path().get_base_dir()
	var user_root := ProjectSettings.globalize_path("user://")
	pak_candidates.append_array([
		pkg_root.path_join("work/all/media.pak").simplify_path(),
		pkg_root.path_join("media.pak").simplify_path(),
		exe_dir.path_join("media.pak"),
		exe_dir.path_join("work/all/media.pak"),
		res_root.path_join("work/all/media.pak").simplify_path(),
		exe_dir.path_join("Data/media.pak"),
		user_root.path_join("work/all/media.pak").simplify_path(),
		user_root.path_join("media.pak").simplify_path(),
	])
	if OS.has_feature("android"):
		pak_candidates.append("res://mobile_data/work/all/media.pak.blob.cfb")
	if OS.has_feature("ios"):
		pak_candidates.append(res_root.path_join("media.pak").simplify_path())
	for pak_path in pak_candidates:
		if pak_path.is_empty() or not FileAccess.file_exists(pak_path):
			continue
		var reader := _AssetDB.acquire_shared_media_pak(pak_path)
		var hit := _read_font_entry_from_pak(reader)
		if not hit.is_empty():
			return hit
	return {}


static func _system_font_names() -> Array[String]:
	if OS.has_feature("ios"):
		return IOS_FONT_NAMES
	if OS.has_feature("android"):
		return ANDROID_FONT_NAMES
	return FONT_NAMES


static func _find_system_bold_face() -> Font:
	if _sys_bold_face_probed:
		return _sys_bold_face
	_sys_bold_face_probed = true
	for font_name in _system_font_names():
		if font_name == "sans-serif":
			continue
		var path := OS.get_system_font_path(font_name, 700)
		if path.is_empty() or not FileAccess.file_exists(path):
			continue
		var ff := FontFile.new()
		if ff.load_dynamic_font(path) != OK:
			continue
		ff.oversampling = 0.0
		ff.antialiasing = TextServer.FONT_ANTIALIASING_GRAY
		ff.subpixel_positioning = TextServer.SUBPIXEL_POSITIONING_DISABLED
		ff.hinting = TextServer.HINTING_NORMAL
		ff.generate_mipmaps = false
		ff.allow_system_fallback = true
		_sys_bold_face = ff
		return _sys_bold_face
	return null


static func _make_system_font(bold: bool) -> Font:
	if bold:
		if _sys_font_bold != null:
			return _sys_font_bold
		var bold_face := _find_system_bold_face()
		if bold_face != null:
			_sys_font_bold = bold_face
			return _sys_font_bold
	elif _sys_font_regular != null:
		return _sys_font_regular
	var sys := SystemFont.new()
	sys.font_names = PackedStringArray(_system_font_names())
	if bold:
		sys.font_weight = 700
	sys.allow_system_fallback = true
	sys.antialiasing = TextServer.FONT_ANTIALIASING_GRAY
	sys.subpixel_positioning = TextServer.SUBPIXEL_POSITIONING_DISABLED
	sys.hinting = TextServer.HINTING_NORMAL
	if bold:
		var fv := FontVariation.new()
		fv.base_font = sys
		fv.variation_embolden = FALLBACK_EMBOLDEN
		_sys_font_bold = fv
		return _sys_font_bold
	_sys_font_regular = sys
	return _sys_font_regular


static func _configure_font_file(ff: FontFile, bold: bool, strict: bool) -> Font:
	ff.oversampling = 0.0
	ff.antialiasing = TextServer.FONT_ANTIALIASING_GRAY
	ff.subpixel_positioning = TextServer.SUBPIXEL_POSITIONING_DISABLED
	ff.hinting = TextServer.HINTING_NORMAL
	ff.generate_mipmaps = false
	ff.multichannel_signed_distance_field = false
	ff.allow_system_fallback = not strict
	ff.fallbacks = [] if strict else [_make_system_font(bold)]
	if bold:
		var fv := FontVariation.new()
		fv.base_font = ff
		fv.variation_embolden = RETAIL_EMBOLDEN
		return fv
	return ff


static func _read_u16_be(buf: PackedByteArray, off: int) -> int:
	return (int(buf[off]) << 8) | int(buf[off + 1])


static func _read_i16_be(buf: PackedByteArray, off: int) -> int:
	var v := _read_u16_be(buf, off)
	return v - 65536 if v >= 32768 else v


static func _read_u32_be(buf: PackedByteArray, off: int) -> int:
	return (int(buf[off]) << 24) | (int(buf[off + 1]) << 16) | (int(buf[off + 2]) << 8) | int(buf[off + 3])


static func _ttf_cmap_format4_gid(buf: PackedByteArray, base: int, cp: int) -> int:
	if cp < 0 or cp > 0xFFFF or base + 14 > buf.size():
		return 0
	var seg_count := _read_u16_be(buf, base + 6) >> 1
	if seg_count <= 0:
		return 0
	var end_off := base + 14
	var start_off := end_off + seg_count * 2 + 2
	var delta_off := start_off + seg_count * 2
	var range_off := delta_off + seg_count * 2
	if range_off + seg_count * 2 > buf.size():
		return 0
	for i in range(seg_count):
		var ec := _read_u16_be(buf, end_off + i * 2)
		if cp > ec:
			continue
		var sc := _read_u16_be(buf, start_off + i * 2)
		if cp < sc:
			return 0
		var delta := _read_i16_be(buf, delta_off + i * 2)
		var ro := _read_u16_be(buf, range_off + i * 2)
		if ro == 0:
			return (cp + delta) & 0xFFFF
		var gid_off := range_off + i * 2 + ro + (cp - sc) * 2
		if gid_off < 0 or gid_off + 2 > buf.size():
			return 0
		var gid := _read_u16_be(buf, gid_off)
		return ((gid + delta) & 0xFFFF) if gid != 0 else 0
	return 0


static func _ttf_cmap_format12_gid(buf: PackedByteArray, base: int, cp: int) -> int:
	if base + 16 > buf.size():
		return 0
	var num_groups := _read_u32_be(buf, base + 12)
	if num_groups <= 0 or base + 16 + num_groups * 12 > buf.size():
		return 0
	var lo := 0
	var hi := num_groups - 1
	while lo <= hi:
		var mid := (lo + hi) >> 1
		var entry_off := base + 16 + mid * 12
		var sc := _read_u32_be(buf, entry_off)
		var ec := _read_u32_be(buf, entry_off + 4)
		if cp < sc:
			hi = mid - 1
		elif cp > ec:
			lo = mid + 1
		else:
			var sg := _read_u32_be(buf, entry_off + 8)
			return sg + (cp - sc)
	return 0


## Inspect TrueType cmap + loca tables to detect codepoints mapped to non-zero glyph IDs
## whose glyf outline is zero bytes (rendered as blank spaces without invoking fallbacks).
static func detect_ttf_empty_outline_chars(font_bytes: PackedByteArray, codepoints: PackedInt32Array) -> PackedInt32Array:
	var empty_cps := PackedInt32Array()
	var n := font_bytes.size()
	if n < 12 or codepoints.is_empty():
		return empty_cps
	var num_tables := _read_u16_be(font_bytes, 4)
	if num_tables <= 0 or 12 + num_tables * 16 > n:
		return empty_cps
	var head_off := -1
	var loca_off := -1
	var loca_len := 0
	var cmap_off := -1
	var has_glyf := false
	for i in range(num_tables):
		var rec := 12 + i * 16
		var tag := font_bytes.slice(rec, rec + 4).get_string_from_ascii()
		var off := _read_u32_be(font_bytes, rec + 8)
		var length := _read_u32_be(font_bytes, rec + 12)
		if off < 0 or length < 0 or off + length > n:
			continue
		match tag:
			"head":
				head_off = off
			"loca":
				loca_off = off
				loca_len = length
			"cmap":
				cmap_off = off
			"glyf":
				has_glyf = true
	if not has_glyf or head_off < 0 or loca_off < 0 or cmap_off < 0:
		return empty_cps
	if head_off + 52 > n or cmap_off + 4 > n:
		return empty_cps
	var idx_to_loc_fmt := _read_i16_be(font_bytes, head_off + 50)
	if idx_to_loc_fmt != 0 and idx_to_loc_fmt != 1:
		return empty_cps
	var num_sub := _read_u16_be(font_bytes, cmap_off + 2)
	if cmap_off + 4 + num_sub * 8 > n:
		return empty_cps
	var f4_base := -1
	var f12_base := -1
	for i in range(num_sub):
		var sub_rec := cmap_off + 4 + i * 8
		var plat := _read_u16_be(font_bytes, sub_rec)
		var enc := _read_u16_be(font_bytes, sub_rec + 2)
		var rel := _read_u32_be(font_bytes, sub_rec + 4)
		var abs_off := cmap_off + rel
		if abs_off < 0 or abs_off + 2 > n:
			continue
		var fmt := _read_u16_be(font_bytes, abs_off)
		if fmt == 12 and (plat == 0 or (plat == 3 and enc == 10)):
			f12_base = abs_off
		elif fmt == 4 and (plat == 0 or (plat == 3 and enc == 1)):
			if f4_base < 0 or plat == 3:
				f4_base = abs_off
	if f12_base < 0 and f4_base < 0:
		return empty_cps
	var stride := 2 if idx_to_loc_fmt == 0 else 4
	for cp in codepoints:
		var gid := _ttf_cmap_format12_gid(font_bytes, f12_base, cp) if f12_base >= 0 else _ttf_cmap_format4_gid(font_bytes, f4_base, cp)
		if gid <= 0:
			continue
		var pos0 := loca_off + gid * stride
		var pos1 := pos0 + stride
		if pos1 + stride > loca_off + loca_len or pos1 + stride > n:
			continue
		var g0 := (_read_u16_be(font_bytes, pos0) * 2) if stride == 2 else _read_u32_be(font_bytes, pos0)
		var g1 := (_read_u16_be(font_bytes, pos1) * 2) if stride == 2 else _read_u32_be(font_bytes, pos1)
		if g1 <= g0:
			empty_cps.append(cp)
	return empty_cps


static func _record_font_source(src: String, built: Font) -> void:
	var cjk := built.has_char(0x4E2D)
	var s_wo := built.has_char(0x6211)
	var s_mei := built.has_char(0x59B9)
	var s_cun := built.has_char(0x5B58)
	var empty_note := ""
	if not _mod_font_empty_cjk_samples.is_empty():
		empty_note = " empty_cjk=%s" % "".join(_mod_font_empty_cjk_samples)
	_font_source = "%s (cjk=%s samples=%s/%s/%s%s)" % [src, str(cjk), str(s_wo), str(s_mei), str(s_cun), empty_note]
	if not _font_logged:
		_font_logged = true
		print("[UiSkin] font=%s" % _font_source)


static func font_status() -> String:
	if _font_source == "unloaded":
		font()
	return _font_source


static func _load_retail_lolita_font(strict: bool, include_env: bool, out_source: Array[String]) -> FontFile:
	var ttf_path := _find_retail_font_path(include_env)
	if not ttf_path.is_empty():
		var ff := FontFile.new()
		if ff.load_dynamic_font(ttf_path) == OK and ff.has_char(0x4E2D):
			_configure_font_file(ff, false, strict)
			out_source.append("file:" + ttf_path.get_file())
			return ff
	var cache_dir := ProjectSettings.globalize_path("user://cache")
	var cache_path := cache_dir.path_join("Lolita.ttf")
	if FileAccess.file_exists(cache_path):
		var ff_pre := FontFile.new()
		if ff_pre.load_dynamic_font(cache_path) == OK and ff_pre.has_char(0x4E2D):
			_configure_font_file(ff_pre, false, strict)
			out_source.append("cache:Lolita.ttf")
			return ff_pre
		DirAccess.remove_absolute(cache_path)
	var pak_info := _find_retail_font_bytes_in_pak()
	if not pak_info.is_empty():
		var pak_bytes: PackedByteArray = pak_info["bytes"]
		var entry := str(pak_info.get("entry", "Lolita.ttf"))
		DirAccess.make_dir_recursive_absolute(cache_dir)
		var needs_write := true
		if FileAccess.file_exists(cache_path):
			var existing := FileAccess.open(cache_path, FileAccess.READ)
			if existing != null:
				if existing.get_length() == pak_bytes.size():
					needs_write = false
				existing.close()
		if needs_write:
			_write_bytes_atomic_font(cache_path, pak_bytes)
		var ff_cached := FontFile.new()
		if ff_cached.load_dynamic_font(cache_path) == OK and ff_cached.has_char(0x4E2D):
			_configure_font_file(ff_cached, false, strict)
			out_source.append("pak:" + entry)
			return ff_cached
		var ff := FontFile.new()
		ff.data = pak_bytes
		if ff.has_char(0x4E2D) or ff.get_face_count() > 0:
			_configure_font_file(ff, false, strict)
			out_source.append("pak_mem:" + entry)
			return ff
	return null


static func _sanitize_font_cache_leaf(raw_name: String) -> String:
	var out := ""
	for i in range(raw_name.length()):
		var ch := raw_name.substr(i, 1)
		var code := raw_name.unicode_at(i)
		if (code >= 48 and code <= 57) or (code >= 65 and code <= 90) or (code >= 97 and code <= 122) \
				or ch == "." or ch == "_" or ch == "-":
			out += ch
		else:
			out += "_"
	return out if not out.is_empty() else "mod_font.ttf"


static func _compute_font_fingerprint(font_bytes: PackedByteArray) -> String:
	var hc := HashingContext.new()
	hc.start(HashingContext.HASH_SHA256)
	if not font_bytes.is_empty():
		hc.update(font_bytes)
	var digest := hc.finish()
	return digest.hex_encode()


## True when the cached font still is the file that was written for the current fingerprint.
## The cache leaf is content-addressed, so the recorded length and mtime are enough to
## skip reading and re-hashing the whole font on every cold start.
static func _font_cache_meta_matches(meta_path: String, cache_path: String, expected_length: int) -> bool:
	if not FileAccess.file_exists(meta_path):
		return false
	if not FileAccess.file_exists(cache_path):
		return false
	var parts := FileAccess.get_file_as_string(meta_path).strip_edges().split(":")
	if parts.size() < 2:
		return false
	if parts[0].to_int() != expected_length:
		return false
	if parts[1].to_int() != int(FileAccess.get_modified_time(cache_path)):
		return false
	var cached := FileAccess.open(cache_path, FileAccess.READ)
	if cached == null:
		return false
	var length := int(cached.get_length())
	cached.close()
	return length == expected_length


static func _write_font_cache_meta(meta_path: String, cache_path: String) -> void:
	if not FileAccess.file_exists(cache_path):
		return
	var cached := FileAccess.open(cache_path, FileAccess.READ)
	if cached == null:
		return
	var length := int(cached.get_length())
	cached.close()
	var meta := FileAccess.open(meta_path, FileAccess.WRITE)
	if meta == null:
		return
	var access_usec := int(Time.get_unix_time_from_system() * 1000000.0)
	meta.store_string("%d:%d:%d" % [length, int(FileAccess.get_modified_time(cache_path)), access_usec])
	meta.close()


static func _read_font_cache_access_key(font_path: String, meta_path: String) -> int:
	if FileAccess.file_exists(meta_path):
		var parts := FileAccess.get_file_as_string(meta_path).strip_edges().split(":")
		if parts.size() >= 3:
			var ts := parts[2].to_int()
			if ts > 0:
				return ts
		return maxi(int(FileAccess.get_modified_time(meta_path)), int(FileAccess.get_modified_time(font_path))) * 1000000
	return int(FileAccess.get_modified_time(font_path)) * 1000000


## Keep at most max_files font entries and max_bytes total in the Mod font cache (LRU).
static func _prune_mod_font_cache(
		cache_dir: String,
		protect_path: String = "",
		max_files: int = MOD_FONT_CACHE_MAX_FILES,
		max_bytes: int = MOD_FONT_CACHE_MAX_BYTES
	) -> void:
	var dir := DirAccess.open(cache_dir)
	if dir == null:
		return
	var norm_protect := protect_path.replace("\\", "/").simplify_path() if not protect_path.is_empty() else ""
	var items: Array[Dictionary] = []
	dir.list_dir_begin()
	var entry := dir.get_next()
	while not entry.is_empty():
		if entry != "." and entry != ".." and not dir.current_is_dir() and not entry.ends_with(".meta") and not entry.ends_with(".tmp"):
			var full := cache_dir.path_join(entry)
			var norm_full := full.replace("\\", "/").simplify_path()
			var meta_p := full + ".meta"
			var fh := FileAccess.open(full, FileAccess.READ)
			var fsize := int(fh.get_length()) if fh != null else 0
			if fh != null:
				fh.close()
			items.append({
				"path": full,
				"meta_path": meta_p,
				"size": fsize,
				"access": _read_font_cache_access_key(full, meta_p),
				"protected": not norm_protect.is_empty() and norm_full == norm_protect,
			})
		entry = dir.get_next()
	dir.list_dir_end()
	items.sort_custom(func(a: Dictionary, b: Dictionary) -> bool:
		var ap := bool(a.get("protected", false))
		var bp := bool(b.get("protected", false))
		if ap != bp:
			return ap
		var at := int(a.get("access", 0))
		var bt := int(b.get("access", 0))
		if at != bt:
			return at > bt
		return str(a.get("path", "")) > str(b.get("path", ""))
	)
	var kept_count := 0
	var kept_bytes := 0
	for item in items:
		var is_prot := bool(item.get("protected", false))
		var item_size := maxi(0, int(item.get("size", 0)))
		var fits := kept_count < max_files and (kept_bytes + item_size <= max_bytes)
		if is_prot or fits:
			kept_count += 1
			kept_bytes += item_size
		else:
			var f_path := str(item.get("path", ""))
			var m_path := str(item.get("meta_path", ""))
			if FileAccess.file_exists(f_path):
				DirAccess.remove_absolute(f_path)
			if FileAccess.file_exists(m_path):
				DirAccess.remove_absolute(m_path)


static func _write_bytes_atomic_font(target_abs: String, data: PackedByteArray) -> bool:
	var base_dir := target_abs.get_base_dir()
	if base_dir.is_empty() or DirAccess.make_dir_recursive_absolute(base_dir) != OK:
		return false
	var tmp_abs := "%s.part.%d.%d.%d.tmp" % [target_abs, OS.get_process_id(), Time.get_ticks_usec(), randi()]
	var cf := FileAccess.open(tmp_abs, FileAccess.WRITE)
	if cf == null:
		return false
	var ok := cf.store_buffer(data) and cf.get_error() == OK
	if ok:
		cf.flush()
		ok = cf.get_error() == OK
	cf.close()
	if not ok:
		DirAccess.remove_absolute(tmp_abs)
		return false
	if DirAccess.rename_absolute(tmp_abs, target_abs) == OK:
		return true
	var swap_abs := "%s.swap.%d.%d.tmp" % [target_abs, OS.get_process_id(), Time.get_ticks_usec()]
	if FileAccess.file_exists(target_abs):
		if DirAccess.rename_absolute(target_abs, swap_abs) != OK:
			DirAccess.remove_absolute(tmp_abs)
			return false
		if DirAccess.rename_absolute(tmp_abs, target_abs) != OK:
			DirAccess.rename_absolute(swap_abs, target_abs)
			DirAccess.remove_absolute(tmp_abs)
			return false
		DirAccess.remove_absolute(swap_abs)
		return true
	DirAccess.remove_absolute(tmp_abs)
	return false


static func _load_mod_primary_font(strict: bool, out_source: Array[String]) -> FontFile:
	if _mod_vfs == null or not _mod_vfs.has_method("FindPrimaryFont"):
		return null
	var info_var: Variant = _mod_vfs.call("FindPrimaryFont")
	if not (info_var is Dictionary):
		return null
	var info: Dictionary = info_var
	if info.is_empty():
		return null
	var mod_id := str(info.get("mod_id", "mod")).strip_edges()
	var mod_name := str(info.get("mod_name", mod_id)).strip_edges()
	var font_path := str(info.get("path", info.get("file_name", "font.ttf"))).strip_edges()
	var file_name := str(info.get("file_name", "font.ttf")).strip_edges()
	if mod_id.is_empty():
		mod_id = "mod"
	if mod_name.is_empty():
		mod_name = mod_id
	if file_name.is_empty():
		file_name = "font.ttf"
	var font_bytes: PackedByteArray = info.get("bytes", PackedByteArray())
	if font_bytes.is_empty():
		_record_faulted_mod_font(mod_name, font_path)
		return null

	var cache_dir := ProjectSettings.globalize_path("user://cache/mod_fonts")
	DirAccess.make_dir_recursive_absolute(cache_dir)
	var content_hash := _compute_font_fingerprint(font_bytes)
	var safe_leaf := _sanitize_font_cache_leaf("%s_%s_%s" % [mod_id.left(32), content_hash, file_name.right(64)])
	var cache_path := cache_dir.path_join(safe_leaf)
	var meta_path := cache_path + ".meta"
	var needs_write := true
	if FileAccess.file_exists(cache_path):
		if _font_cache_meta_matches(meta_path, cache_path, font_bytes.size()):
			needs_write = false
		else:
			DirAccess.remove_absolute(cache_path)
			DirAccess.remove_absolute(meta_path)
	if needs_write:
		_write_bytes_atomic_font(cache_path, font_bytes)
		_write_font_cache_meta(meta_path, cache_path)
	else:
		_write_font_cache_meta(meta_path, cache_path)
	_prune_mod_font_cache(cache_dir, cache_path)

	var ff := FontFile.new()
	var loaded := false
	if FileAccess.file_exists(cache_path) and ff.load_dynamic_font(cache_path) == OK and ff.get_face_count() > 0:
		loaded = true
	else:
		if FileAccess.file_exists(cache_path):
			DirAccess.remove_absolute(cache_path)
		if not needs_write and _write_bytes_atomic_font(cache_path, font_bytes):
			_write_font_cache_meta(meta_path, cache_path)
			ff = FontFile.new()
			if ff.load_dynamic_font(cache_path) == OK and ff.get_face_count() > 0:
				loaded = true
		if not loaded:
			if FileAccess.file_exists(cache_path):
				DirAccess.remove_absolute(cache_path)
			DirAccess.remove_absolute(meta_path)
			ff = FontFile.new()
			ff.data = font_bytes
			loaded = ff.get_face_count() > 0
	if not loaded:
		if FileAccess.file_exists(cache_path):
			DirAccess.remove_absolute(cache_path)
		DirAccess.remove_absolute(meta_path)
		_record_faulted_mod_font(mod_name, font_path)
		return null

	_configure_font_file(ff, false, strict)
	if not strict:
		var fallback_chain: Array[Font] = []
		var retail_src: Array[String] = []
		var retail_fallback := _load_retail_lolita_font(true, false, retail_src)
		if retail_fallback != null:
			fallback_chain.append(retail_fallback)
		fallback_chain.append(_make_system_font(false))
		ff.fallbacks = fallback_chain
	var empty_cps := detect_ttf_empty_outline_chars(font_bytes, PackedInt32Array(_MOD_FONT_EMPTY_CJK_PROBES))
	_mod_font_empty_cjk_samples = PackedStringArray()
	if not empty_cps.is_empty():
		for cp in empty_cps:
			_mod_font_empty_cjk_samples.append(char(cp))
		push_warning(
			"[UiSkin] Mod font '%s/%s' maps CJK characters to empty-outline glyphs (samples=%s); system overlays remain isolated, dialogue text may show blanks for those characters." % [
				mod_id,
				file_name,
				"".join(_mod_font_empty_cjk_samples),
			]
		)
	out_source.append("mod:%s/%s" % [mod_id, file_name])
	return ff


static func _load_base_retail_font(strict: bool) -> FontFile:
	if _base_retail_probed:
		return _base_retail_font
	_base_retail_probed = true
	_base_retail_is_retail_lolita = false

	var env_font := OS.get_environment("LWSMF_FONT_PATH").strip_edges()
	if not env_font.is_empty() and FileAccess.file_exists(env_font):
		var ff_env := FontFile.new()
		if ff_env.load_dynamic_font(env_font) == OK and ff_env.get_face_count() > 0:
			_configure_font_file(ff_env, false, strict)
			_base_retail_font = ff_env
			_base_retail_source = "file:" + env_font.get_file()
			return _base_retail_font

	var mod_src: Array[String] = []
	var mod_font := _load_mod_primary_font(strict, mod_src)
	if mod_font != null:
		_base_retail_font = mod_font
		_base_retail_source = mod_src[0] if not mod_src.is_empty() else "mod:font"
		return _base_retail_font

	# Reuse the already-loaded non-strict retail font when no Mod/env override is active.
	if not strict and _base_sys_ui_probed and _base_sys_ui_font != null:
		_base_retail_font = _base_sys_ui_font
		_base_retail_source = _base_sys_ui_source if not _base_sys_ui_source.is_empty() else "retail"
		_base_retail_is_retail_lolita = true
		return _base_retail_font

	var retail_src: Array[String] = []
	var retail_font := _load_retail_lolita_font(strict, false, retail_src)
	if retail_font != null:
		_base_retail_font = retail_font
		_base_retail_source = retail_src[0] if not retail_src.is_empty() else "retail"
		_base_retail_is_retail_lolita = not strict
		return _base_retail_font
	return null


static func _make_bold_variation_fallbacks(base: FontFile, strict: bool) -> Array[Font]:
	if strict:
		return []
	var out: Array[Font] = []
	for fb in base.fallbacks:
		if fb is FontFile:
			var fb_bold := FontVariation.new()
			fb_bold.base_font = fb
			fb_bold.variation_embolden = RETAIL_EMBOLDEN
			out.append(fb_bold)
		elif fb != null:
			out.append(_make_system_font(true))
	if out.is_empty():
		out.append(_make_system_font(true))
	return out


static func _build_font(bold: bool) -> Font:
	var strict := is_strict_font_mode()
	var base := _load_base_retail_font(strict)
	if base != null:
		if bold:
			if not strict and _base_retail_is_retail_lolita and _sys_ui_bold_font != null and _base_sys_ui_font == base:
				_record_font_source(_base_retail_source, _sys_ui_bold_font)
				return _sys_ui_bold_font
			var fv := FontVariation.new()
			fv.base_font = base
			fv.variation_embolden = RETAIL_EMBOLDEN
			fv.fallbacks = _make_bold_variation_fallbacks(base, strict)
			_record_font_source(_base_retail_source, fv)
			return fv
		_record_font_source(_base_retail_source, base)
		return base
	var fallback := _make_system_font(bold)
	_record_font_source("system", fallback)
	return fallback


static func _load_base_system_ui_font() -> FontFile:
	if _base_sys_ui_probed:
		return _base_sys_ui_font
	_base_sys_ui_probed = true
	# Share the non-strict retail Lolita FontFile when already loaded without a Mod/env override.
	if _base_retail_probed and _base_retail_is_retail_lolita and _base_retail_font != null:
		_base_sys_ui_font = _base_retail_font
		_base_sys_ui_source = _base_retail_source
		return _base_sys_ui_font
	var sys_src: Array[String] = []
	_base_sys_ui_font = _load_retail_lolita_font(false, false, sys_src)
	_base_sys_ui_source = sys_src[0] if not sys_src.is_empty() else "retail"
	return _base_sys_ui_font


static func _build_system_ui_font(bold: bool) -> Font:
	var base := _load_base_system_ui_font()
	if base != null:
		if bold:
			if not is_strict_font_mode() and _base_retail_is_retail_lolita and _bold_font != null and _base_retail_font == base:
				return _bold_font
			var fv := FontVariation.new()
			fv.base_font = base
			fv.variation_embolden = RETAIL_EMBOLDEN
			fv.fallbacks = _make_bold_variation_fallbacks(base, false)
			return fv
		return base
	return _make_system_font(bold)


## One shared retail/system font chain (with Mod primary font when mounted).
static func font() -> Font:
	if _font == null:
		_font = _build_font(false)
	return _font


## Bold font for dialogue, options and outlined labels (with Mod primary font when mounted).
static func bold_font() -> Font:
	if _bold_font == null:
		_bold_font = _build_font(true)
	return _bold_font


## Isolated system UI font channel: never loads Mod fonts and always keeps OS CJK fallbacks.
static func system_ui_font() -> Font:
	if _sys_ui_font == null:
		_sys_ui_font = _build_system_ui_font(false)
	return _sys_ui_font


## Bold variant of the isolated system UI font channel for overlays and system modals.
static func system_ui_bold_font() -> Font:
	if _sys_ui_bold_font == null:
		_sys_ui_bold_font = _build_system_ui_font(true)
	return _sys_ui_bold_font


static func color_for_index(index: int) -> Color:
	if index < 0 or index >= TEXT_COLORS.size():
		return Color.WHITE
	return TEXT_COLORS[index]


## Draw an 18x18 nine-patch into [param rect]. Falls back to a flat box when the
## install has no window skin, so a missing asset never blanks the dialog.
## [param art_scale] is the texture-pixels-per-design-pixel ratio from AssetDB.hd_scale().
static func nine_patch(ci: CanvasItem, texture: Texture2D, rect: Rect2, corner: int = WINDOW_CORNER, art_scale: float = 1.0) -> void:
	if texture == null:
		ci.draw_rect(rect, Color(0.12, 0.14, 0.15, 0.87))
		ci.draw_rect(rect, Color(0.95, 0.95, 0.95, 0.55), false, 1.0)
		return
	if rect.size.x <= 0.0 or rect.size.y <= 0.0:
		return
	var tex_size := texture.get_size()
	if tex_size.x <= 0.0 or tex_size.y <= 0.0:
		return
	# The 18x18 design keeps a 3px corner in layout; 2x art must sample 6px there
	# while still drawing it at 3 design pixels, or the frame becomes 2x too thick.
	var dst := clampf(float(maxi(0, corner)), 0.0, minf(rect.size.x, rect.size.y) * 0.5)
	var src := dst
	if art_scale > 1.01:
		src = dst * art_scale
	src = clampf(src, 0.0, minf(tex_size.x, tex_size.y) * 0.5)
	var inner := Vector2(maxf(0.0, tex_size.x - src * 2.0), maxf(0.0, tex_size.y - src * 2.0))
	var mid_w := maxf(0.0, rect.size.x - dst * 2.0)
	var mid_h := maxf(0.0, rect.size.y - dst * 2.0)
	if dst > 0.0 and src > 0.0:
		ci.draw_texture_rect_region(texture, Rect2(rect.position, Vector2(dst, dst)), Rect2(0, 0, src, src))
		ci.draw_texture_rect_region(texture, Rect2(rect.position + Vector2(rect.size.x - dst, 0), Vector2(dst, dst)), Rect2(tex_size.x - src, 0, src, src))
		ci.draw_texture_rect_region(texture, Rect2(rect.position + Vector2(0, rect.size.y - dst), Vector2(dst, dst)), Rect2(0, tex_size.y - src, src, src))
		ci.draw_texture_rect_region(texture, Rect2(rect.position + rect.size - Vector2(dst, dst), Vector2(dst, dst)), Rect2(tex_size.x - src, tex_size.y - src, src, src))
	if mid_w > 0.0 and dst > 0.0 and inner.x > 0.0 and src > 0.0:
		ci.draw_texture_rect_region(texture, Rect2(rect.position + Vector2(dst, 0), Vector2(mid_w, dst)), Rect2(src, 0, inner.x, src))
		ci.draw_texture_rect_region(texture, Rect2(rect.position + Vector2(dst, rect.size.y - dst), Vector2(mid_w, dst)), Rect2(src, tex_size.y - src, inner.x, src))
	if mid_h > 0.0 and dst > 0.0 and inner.y > 0.0 and src > 0.0:
		ci.draw_texture_rect_region(texture, Rect2(rect.position + Vector2(0, dst), Vector2(dst, mid_h)), Rect2(0, src, src, inner.y))
		ci.draw_texture_rect_region(texture, Rect2(rect.position + Vector2(rect.size.x - dst, dst), Vector2(dst, mid_h)), Rect2(tex_size.x - src, src, src, inner.y))
	if mid_w > 0.0 and mid_h > 0.0 and inner.x > 0.0 and inner.y > 0.0:
		ci.draw_texture_rect_region(texture, Rect2(rect.position + Vector2(dst, dst), Vector2(mid_w, mid_h)), Rect2(src, src, inner.x, inner.y))


## WOLF packs two shorts into one int when a value exceeds 100,000 (opcode 150 x/y args).
static func unit(raw: int) -> int:
	return (raw & 0xFFFF) if raw > 100_000 else raw


## Picture anchor: 0 top-left, 1 centre, 2 bottom-left, 3 top-right, 4 bottom-right,
## 5 top-centre, 6 bottom-centre.
static func anchor_position(anchor: int, x: int, y: int, size: Vector2) -> Vector2:
	match anchor:
		1:
			return Vector2(x - size.x * 0.5, y - size.y * 0.5)
		2:
			return Vector2(x, y - size.y)
		3:
			return Vector2(x - size.x, y)
		4:
			return Vector2(x - size.x, y - size.y)
		5:
			return Vector2(x - size.x * 0.5, y)
		6:
			return Vector2(x - size.x * 0.5, y - size.y)
		_:
			return Vector2(x, y)


## Stable pastel for a missing picture placeholder.
static func placeholder_color(number: int, file: String) -> Color:
	var h := hash([number, file])
	var r := 0.10 + (h % 40) / 200.0
	var g := 0.12 + ((h >> 8) % 40) / 200.0
	var b := 0.18 + ((h >> 16) % 40) / 200.0
	return Color(r, g, b, 0.92)

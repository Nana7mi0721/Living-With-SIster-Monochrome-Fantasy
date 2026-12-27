class_name AssetDB
extends RefCounted

signal mod_asset_fallback(mod_name: String, logical_path: String, kind: String)
signal large_texture_loaded(logical_path: String, decoded_bytes: int, dims: Vector2i)

const AppPaths := preload("res://presentation_gd/AppPaths.gd")
const MediaPakReader := preload("res://presentation/MediaPakReader.cs")
const _CrashFlightRecorder := preload("res://presentation_gd/CrashFlightRecorder.gd")
const MEDIA_PREFIX := "media://"
const MOD_PREFIX := "mod://"
const MOD_LARGE_TEX_THRESHOLD_BYTES := 10 * 1024 * 1024
const LARGE_TEXTURE_SIGNAL_BYTES := 4 * 1024 * 1024
## WOLF asset database for the GDScript presentation layer.
## Resolves logical paths lazily and bounds decoded textures/short SE audio in an LRU.
## Long BGM/BGS tracks use a separate 2-slot MRU so streaming music cannot evict textures.
## Eviction drops only cache references, so assets attached to live nodes stay alive.

const DEFAULT_BUDGET_BYTES := 256 * 1024 * 1024
const ANDROID_BUDGET_BYTES := 128 * 1024 * 1024
# 64 MB keeps texture memory well under Jetsam limits on 3 GB RAM iOS devices.
const IOS_BUDGET_BYTES := 64 * 1024 * 1024
const MOBILE_BUDGET_BYTES := ANDROID_BUDGET_BYTES
const LONG_AUDIO_CACHE_CAPACITY := 2
const DEFAULT_LONG_AUDIO_BUDGET_BYTES := 32 * 1024 * 1024
const IOS_LONG_AUDIO_BUDGET_BYTES := 16 * 1024 * 1024
const DESKTOP_BACKGROUND_TRIM_RATIO := 1.0
const MOBILE_BACKGROUND_TRIM_RATIO := 0.25
# iOS Jetsam treats backgrounded processes aggressively; drop cached non-active entries on pause.
const IOS_BACKGROUND_TRIM_RATIO := 0.0
const PREFETCH_BUDGET_RATIO := 0.85
const MAX_PREFETCH_INFLIGHT := 4
const MAX_PREFETCH_PENDING := 8
const MAX_PREFETCH_KEY_EPOCHS := 512
const MAX_MISS_CACHE_ENTRIES := 1024
const ESTIMATED_AUDIO_BYTES_PER_SEC := 24 * 1024 # ~192 kbps fallback when encoded byte size is unknown
const MIN_ESTIMATED_AUDIO_BYTES := 64 * 1024
const LOW_MEMORY_PRELOAD_COOLDOWN_MSEC := 60_000


class MemoryPolicy:
	extends RefCounted

	var platform_name: String
	var budget_bytes: int
	var background_trim_ratio: float
	var hd_enabled: bool
	var long_audio_budget_bytes: int

	func _init(
			p_platform_name: String = "desktop",
			p_budget_bytes: int = DEFAULT_BUDGET_BYTES,
			p_background_trim_ratio: float = DESKTOP_BACKGROUND_TRIM_RATIO,
			p_hd_enabled: bool = true,
			p_long_audio_budget_bytes: int = -1
		) -> void:
		platform_name = p_platform_name
		budget_bytes = maxi(0, p_budget_bytes)
		background_trim_ratio = clampf(p_background_trim_ratio, 0.0, 1.0)
		hd_enabled = p_hd_enabled
		if p_long_audio_budget_bytes >= 0:
			long_audio_budget_bytes = p_long_audio_budget_bytes
		elif p_platform_name == "ios":
			long_audio_budget_bytes = IOS_LONG_AUDIO_BUDGET_BYTES
		else:
			long_audio_budget_bytes = DEFAULT_LONG_AUDIO_BUDGET_BYTES

	func background_target_bytes(current_budget: int = -1) -> int:
		var effective_budget := budget_bytes if current_budget < 0 else maxi(0, current_budget)
		if background_trim_ratio >= 1.0:
			return effective_budget
		return int(floorf(float(effective_budget) * background_trim_ratio))
const ANDROID_MEDIA_PAK_RES := "res://mobile_data/work/all/media.pak.blob.cfb"
const TEXTURE_EXTENSIONS: Array[String] = [".png", ".jpg", ".jpeg", ".bmp", ".webp"]
## Deterministic bare-basename fallback order (SystemGraphic vs SystemFile, hword vs picture).
const DIR_PRIORITY: Array[String] = [
	"systemgraphic",
	"hword",
	"systemfile",
	"picture",
	"dlc_data",
	"cg",
	"hscene",
	"cutin",
	"1.4.0",
	"kagura",
	"charachip",
	"ficon",
	"battleeffect",
	"enemygraphic",
	"mapchip",
]
const AUDIO_EXTENSIONS: Array[String] = [".ogg", ".mp3", ".wav"]

class AssetIndex:
	extends RefCounted

	var files: Dictionary = {}                 # lowercase relative path -> canonical/absolute path
	var tex_basenames: Dictionary = {}         # lowercase bare basename -> canonical/absolute path
	var tex_ranks: Dictionary = {}             # lowercase bare basename -> DIR_PRIORITY rank
	var tex_keys: Dictionary = {}              # lowercase bare basename -> winning lowercase relative path
	var audio_basenames: Dictionary = {}       # lowercase bare basename -> canonical/absolute path
	var audio_ranks: Dictionary = {}           # lowercase bare basename -> DIR_PRIORITY rank
	var audio_keys: Dictionary = {}            # lowercase bare basename -> winning lowercase relative path

	func clear() -> void:
		files.clear()
		tex_basenames.clear()
		tex_ranks.clear()
		tex_keys.clear()
		audio_basenames.clear()
		audio_ranks.clear()
		audio_keys.clear()

	func add_entry(lower_rel: String, value: String, bare: String, rank: int, is_tex: bool, is_audio: bool) -> void:
		files[lower_rel] = value
		if is_tex:
			AssetDB._record_basename(tex_basenames, tex_ranks, tex_keys, bare, rank, lower_rel, value)
		elif is_audio:
			AssetDB._record_basename(audio_basenames, audio_ranks, audio_keys, bare, rank, lower_rel, value)


class MediaSniffer:
	extends RefCounted

	static func sniff_image_format(bytes: PackedByteArray, fallback_ext: String = "") -> String:
		if bytes.size() >= 12:
			if bytes[0] == 0x52 and bytes[1] == 0x49 and bytes[2] == 0x46 and bytes[3] == 0x46 \
					and bytes[8] == 0x57 and bytes[9] == 0x45 and bytes[10] == 0x42 and bytes[11] == 0x50:
				return "webp"
		if bytes.size() >= 8 and bytes[0] == 0x89 and bytes[1] == 0x50 and bytes[2] == 0x4E and bytes[3] == 0x47:
			return "png"
		if bytes.size() >= 3 and bytes[0] == 0xFF and bytes[1] == 0xD8 and bytes[2] == 0xFF:
			return "jpg"
		if bytes.size() >= 2 and bytes[0] == 0x42 and bytes[1] == 0x4D:
			return "bmp"
		return fallback_ext.to_lower()

	static func sniff_audio_format(bytes: PackedByteArray, fallback_ext: String = "") -> String:
		if bytes.size() >= 4 and bytes[0] == 0x4F and bytes[1] == 0x67 and bytes[2] == 0x67 and bytes[3] == 0x53:
			return "ogg"
		if bytes.size() >= 12 and bytes[0] == 0x52 and bytes[1] == 0x49 and bytes[2] == 0x46 and bytes[3] == 0x46 \
				and bytes[8] == 0x57 and bytes[9] == 0x41 and bytes[10] == 0x56 and bytes[11] == 0x45:
			return "wav"
		if bytes.size() >= 3 and bytes[0] == 0x49 and bytes[1] == 0x44 and bytes[2] == 0x33:
			return "mp3"
		if bytes.size() >= 2 and bytes[0] == 0xFF and (bytes[1] & 0xE0) == 0xE0:
			return "mp3"
		return fallback_ext.to_lower()

	static func image_from_bytes(bytes: PackedByteArray, fallback_ext: String = "") -> Image:
		if bytes.is_empty():
			return null
		var image := Image.new()
		var error := OK
		match sniff_image_format(bytes, fallback_ext):
			"png":
				error = image.load_png_from_buffer(bytes)
			"jpg", "jpeg":
				error = image.load_jpg_from_buffer(bytes)
			"webp":
				error = image.load_webp_from_buffer(bytes)
			"bmp":
				error = image.load_bmp_from_buffer(bytes)
			"tga":
				error = image.load_tga_from_buffer(bytes)
			_:
				return null
		return image if error == OK else null

	static func decode_image_texture(bytes: PackedByteArray, fallback_ext: String = "") -> Texture2D:
		var image := image_from_bytes(bytes, fallback_ext)
		if image == null:
			return null
		return ImageTexture.create_from_image(image)

	static func sanitize_wav_bytes(bytes: PackedByteArray) -> PackedByteArray:
		var total_len := bytes.size()
		if total_len < 12:
			return bytes
		if bytes[0] != 0x52 or bytes[1] != 0x49 or bytes[2] != 0x46 or bytes[3] != 0x46 \
				or bytes[8] != 0x57 or bytes[9] != 0x41 or bytes[10] != 0x56 or bytes[11] != 0x45:
			return bytes
		var max_riff := total_len - 8
		var riff_size := bytes.decode_u32(4)
		var needs_clamp := riff_size > max_riff
		if not needs_clamp:
			var pos := 12
			while pos + 8 <= total_len:
				var chunk_size := bytes.decode_u32(pos + 4)
				var avail := total_len - (pos + 8)
				if chunk_size > avail:
					needs_clamp = true
					break
				var next_pos := pos + 8 + chunk_size + (chunk_size & 1)
				if next_pos > total_len or next_pos <= pos:
					break
				pos = next_pos
		if not needs_clamp:
			return bytes
		var copy := bytes.duplicate()
		if riff_size > max_riff:
			copy.encode_u32(4, max_riff)
		var write_pos := 12
		while write_pos + 8 <= total_len:
			var chunk_size := copy.decode_u32(write_pos + 4)
			var avail := total_len - (write_pos + 8)
			if chunk_size > avail:
				copy.encode_u32(write_pos + 4, avail)
				break
			var next_pos := write_pos + 8 + chunk_size + (chunk_size & 1)
			if next_pos > total_len or next_pos <= write_pos:
				break
			write_pos = next_pos
		return copy

	static func audio_from_bytes(bytes: PackedByteArray, fallback_ext: String = "") -> AudioStream:
		if bytes.is_empty():
			return null
		match sniff_audio_format(bytes, fallback_ext):
			"ogg":
				return AudioStreamOggVorbis.load_from_buffer(bytes)
			"mp3":
				return AudioStreamMP3.load_from_buffer(bytes)
			"wav":
				return AudioStreamWAV.load_from_buffer(sanitize_wav_bytes(bytes))
		return null


static var _shared_media_paks: Dictionary = {}  # pak_path -> MediaPakReader
static var _last_shared_pak_path := ""
static var _active_instances: Array[WeakRef] = []

var root_dir: String
## Directory shared with the active save slots; dynamic Save/*.jpg thumbnails live here.
var save_dir := ""
## True when the retail install was missing and the committed stub tree took over.
var using_fallback := false
var memory_policy: MemoryPolicy
var budget_bytes: int = DEFAULT_BUDGET_BYTES:
	set(value):
		budget_bytes = value
		if _prefetch_mutex != null:
			_prefetch_mutex.lock()
			_prefetch_live_budget_bytes = value
			_prefetch_mutex.unlock()
var hd_enabled := true
var long_audio_budget_bytes: int = DEFAULT_LONG_AUDIO_BUDGET_BYTES
var long_audio_used_bytes: int = 0
var used_bytes: int = 0:
	set(value):
		used_bytes = value
		if _prefetch_mutex != null:
			_prefetch_mutex.lock()
			_prefetch_live_used_bytes = value
			_prefetch_mutex.unlock()
var hits: int = 0
var misses: int = 0
var evictions: int = 0
var background_trims: int = 0
var prefetch_hits: int = 0
var miss_paths: Array[String] = []

var _loose_index := AssetIndex.new()
var mod_vfs: Object = null
var _logged_large_mod_textures: Dictionary = {}
var _emitted_large_textures: Dictionary = {}
var _faulted_mod_assets: Dictionary = {}    # "<kind>:<norm_logical>" -> {kind, mod, path}
var _mod_tex_misses: Dictionary = {}        # norm_logical -> true for current (mod_vfs, MountEpoch)
var _mod_tex_miss_vfs_id: int = 0
var _mod_tex_miss_epoch: int = -1
var media_pak_path := ""
var media_pak = null                        # MediaPakReader, or null when no pack is present
var _media_index := AssetIndex.new()
## Optional 2x art pack. Entries are logical-path -> {path, scale}; a miss falls
## back to the 1x pack, so a partial HD build is always safe to ship.
var hd_pak_path := ""
var hd_pak = null
var _hd_index := AssetIndex.new()           # files: norm_key -> norm_key; tex_basenames: bare -> winning norm_key
var _hd_entries: Dictionary = {}            # norm_key -> {path, scale}
var _hd_failed: Dictionary = {}             # HD pack path -> true when it failed to decode
var _hd_verified: Dictionary = {}           # HD pack path -> true once it decoded
var _cache: Dictionary = {}                 # normalized key -> Resource (insertion-ordered MRU at tail)
var _sizes: Dictionary = {}                 # normalized key -> bytes
var _long_audio_cache: Dictionary = {}      # normalized key -> AudioStream (2-slot MRU at tail)
var _long_audio_sizes: Dictionary = {}      # normalized key -> bytes
var _logged_misses: Dictionary = {}
var _explicit_root := false
var _injected_media_pak = null
var _injected_media_pak_path := ""
var _owns_media_pak := false
var _prefetch_mutex := Mutex.new()
var _prefetch_epoch: int = 0
var _prefetch_key_epochs: Dictionary = {}   # texture cache key -> invalidation counter
var _prefetch_key_epoch_counter: int = 0
var _prefetch_live_used_bytes: int = 0
var _prefetch_live_budget_bytes: int = DEFAULT_BUDGET_BYTES
var _inflight_decode: Dictionary = {}
var _pending_images: Dictionary = {}
var _inflight_audio_decode: Dictionary = {}
var _pending_audio: Dictionary = {}
var _pending_bytes: int = 0
var _prefetch_task_ids: Array[int] = []
var low_memory_count: int = 0
var _preload_suspended_until_msec: int = 0
var _now_msec_override: int = -1


static func acquire_shared_media_pak(pak_path: String) -> Object:
	if pak_path.is_empty() or not FileAccess.file_exists(pak_path):
		return null
	if _shared_media_paks.has(pak_path):
		var existing = _shared_media_paks[pak_path]
		if existing != null and existing.IsOpen:
			_last_shared_pak_path = pak_path
			return existing
		_shared_media_paks.erase(pak_path)
	var reader = MediaPakReader.new()
	if reader != null and reader.Open(pak_path):
		_shared_media_paks[pak_path] = reader
		_last_shared_pak_path = pak_path
		return reader
	return null


static func get_shared_media_pak(pak_path: String = "") -> Object:
	var key := pak_path if not pak_path.is_empty() else _last_shared_pak_path
	if key.is_empty() or not _shared_media_paks.has(key):
		return null
	var reader = _shared_media_paks[key]
	if reader != null and reader.IsOpen:
		return reader
	_shared_media_paks.erase(key)
	if _last_shared_pak_path == key:
		_last_shared_pak_path = ""
	return null


static func _drain_all_active_prefetches() -> void:
	var alive: Array[WeakRef] = []
	for ref in _active_instances:
		if ref == null:
			continue
		var inst = ref.get_ref()
		if inst != null and inst is AssetDB:
			alive.append(ref)
			inst.drain_prefetch_tasks()
	_active_instances = alive


static func release_shared_media_pak(pak_path: String = "") -> void:
	_drain_all_active_prefetches()
	if pak_path.is_empty():
		for k in _shared_media_paks.keys():
			var reader = _shared_media_paks[k]
			if reader != null and reader.has_method("Close"):
				reader.Close()
		_shared_media_paks.clear()
		_last_shared_pak_path = ""
		return
	if _shared_media_paks.has(pak_path):
		var reader = _shared_media_paks[pak_path]
		if reader != null and reader.has_method("Close"):
			reader.Close()
		_shared_media_paks.erase(pak_path)
		if _last_shared_pak_path == pak_path:
			_last_shared_pak_path = ""


static func image_from_bytes(bytes: PackedByteArray, fallback_ext: String = "") -> Image:
	return MediaSniffer.image_from_bytes(bytes, fallback_ext)


static func decode_image_texture(bytes: PackedByteArray, fallback_ext: String = "") -> Texture2D:
	return MediaSniffer.decode_image_texture(bytes, fallback_ext)


static func platform_memory_policy(
		is_android: bool = OS.has_feature("android"),
		is_ios: bool = OS.has_feature("ios"),
		is_mobile: bool = OS.has_feature("mobile")
	) -> MemoryPolicy:
	if is_ios:
		return MemoryPolicy.new("ios", IOS_BUDGET_BYTES, IOS_BACKGROUND_TRIM_RATIO, false, IOS_LONG_AUDIO_BUDGET_BYTES)
	if is_android or is_mobile:
		return MemoryPolicy.new("android", ANDROID_BUDGET_BYTES, MOBILE_BACKGROUND_TRIM_RATIO, false, DEFAULT_LONG_AUDIO_BUDGET_BYTES)
	return MemoryPolicy.new("desktop", DEFAULT_BUDGET_BYTES, DESKTOP_BACKGROUND_TRIM_RATIO, true, DEFAULT_LONG_AUDIO_BUDGET_BYTES)


static func platform_budget_bytes(
		is_android: bool = OS.has_feature("android"),
		is_ios: bool = OS.has_feature("ios"),
		is_mobile: bool = OS.has_feature("mobile")
	) -> int:
	return platform_memory_policy(is_android, is_ios, is_mobile).budget_bytes


static func default_hd_enabled(
		is_android: bool = OS.has_feature("android"),
		is_ios: bool = OS.has_feature("ios"),
		is_mobile: bool = OS.has_feature("mobile")
	) -> bool:
	return platform_memory_policy(is_android, is_ios, is_mobile).hd_enabled


func set_memory_policy(policy: MemoryPolicy) -> void:
	if policy == null:
		return
	memory_policy = policy
	budget_bytes = policy.budget_bytes
	long_audio_budget_bytes = policy.long_audio_budget_bytes
	set_hd_enabled(policy.hd_enabled)
	_evict()
	_evict_long_audio(long_audio_budget_bytes, LONG_AUDIO_CACHE_CAPACITY)


func _init(p_root: String = "", p_policy: MemoryPolicy = null, p_media_pak: Object = null, p_media_pak_path: String = "", p_mod_vfs: Object = null) -> void:
	_active_instances.append(weakref(self))
	_explicit_root = p_root != ""
	_injected_media_pak = p_media_pak
	_injected_media_pak_path = p_media_pak_path
	# Bind the Mod VFS before the indexes are built so the first lookup pass already
	# resolves Mod assets and the index tables are never rebuilt afterwards.
	mod_vfs = p_mod_vfs
	root_dir = p_root if _explicit_root else default_root()
	if p_policy != null:
		memory_policy = p_policy
	else:
		var is_android := OS.has_feature("android")
		var is_ios := OS.has_feature("ios")
		var is_mobile := OS.has_feature("mobile")
		memory_policy = platform_memory_policy(is_android, is_ios, is_mobile)
	budget_bytes = memory_policy.budget_bytes
	long_audio_budget_bytes = memory_policy.long_audio_budget_bytes
	hd_enabled = memory_policy.hd_enabled
	_index()
	_open_media_pack()
	_open_hd_pack()
	# Only the implicit default root falls back to the committed stub tree; an explicit root
	# (tests, custom installs) keeps reporting its real contents so misses stay visible.
	if not _explicit_root and _loose_index.files.is_empty() and media_pak == null:
		root_dir = fallback_root()
		using_fallback = true
		_index()
		_open_media_pack()
		_open_hd_pack()


func _notification(what: int) -> void:
	if what == NOTIFICATION_PREDELETE:
		if not _prefetch_task_ids.is_empty():
			var ids := _prefetch_task_ids.duplicate()
			_prefetch_task_ids.clear()
			for tid in ids:
				WorkerThreadPool.wait_for_task_completion(tid)
		if hd_pak != null and hd_pak.has_method("Close"):
			hd_pak.Close()
		hd_pak = null
		if _owns_media_pak and media_pak != null and media_pak.has_method("Close"):
			media_pak.Close()
		if _owns_media_pak:
			media_pak = null


static func default_root() -> String:
	return AppPaths.package_root().path_join("work/all").simplify_path()


## Non-copyright 18x18 PNG / silent WAV fallback tree; regenerate via `python tools/make_asset_stub.py`.
static func fallback_root() -> String:
	return AppPaths.resource_root().path_join("tests/fixtures/asset_stub")


static func _norm_key(logical: String) -> String:
	var key := logical.replace("\\", "/").strip_edges().to_lower()
	while key.begins_with("./") or key.begins_with("../"):
		key = key.substr(2) if key.begins_with("./") else key.substr(3)
	return key.lstrip("/")


static func _tex_cache_key(logical: String) -> String:
	return "tex:" + _norm_key(logical)


static func _audio_cache_key(logical: String) -> String:
	return "aud:" + _norm_key(logical)


static func _is_long_audio_key(logical: String) -> bool:
	var norm := _norm_key(logical)
	return norm.begins_with("bgm/") \
		or norm.begins_with("bgs/") \
		or norm.contains("/bgm/") \
		or norm.contains("/bgs/") \
		or norm.begins_with("dlc_data/bgm") \
		or norm.contains("/dlc_data/bgm")


static func _env_value(upper_name: String, legacy_name: String) -> String:
	var val := OS.get_environment(upper_name)
	return val if not val.is_empty() else OS.get_environment(legacy_name)


static func _record_capped_flag(dict: Dictionary, key: String, cap: int = MAX_MISS_CACHE_ENTRIES) -> void:
	if dict.has(key):
		return
	if dict.size() >= cap:
		var oldest := ""
		for k in dict:
			oldest = str(k)
			break
		if not oldest.is_empty():
			dict.erase(oldest)
	dict[key] = true


static func _audio_byte_size(stream: AudioStream, fallback_bytes: int) -> int:
	if fallback_bytes > 0:
		return fallback_bytes
	if stream is AudioStreamWAV:
		return (stream as AudioStreamWAV).data.size()
	if stream is AudioStreamOggVorbis:
		var ogg := stream as AudioStreamOggVorbis
		if ogg.packet_sequence == null:
			return MIN_ESTIMATED_AUDIO_BYTES
		var ogg_dur := ogg.get_length()
		if ogg_dur > 0.0 and is_finite(ogg_dur):
			return maxi(MIN_ESTIMATED_AUDIO_BYTES, int(ceilf(ogg_dur * float(ESTIMATED_AUDIO_BYTES_PER_SEC))))
		return MIN_ESTIMATED_AUDIO_BYTES
	if stream is AudioStreamMP3:
		var mp3_dur := stream.get_length()
		if mp3_dur > 0.0 and is_finite(mp3_dur):
			return maxi(MIN_ESTIMATED_AUDIO_BYTES, int(ceilf(mp3_dur * float(ESTIMATED_AUDIO_BYTES_PER_SEC))))
		return MIN_ESTIMATED_AUDIO_BYTES
	return 0


func _is_long_audio_path(resolved_path: String) -> bool:
	var rel := resolved_path
	if rel.begins_with(MEDIA_PREFIX):
		rel = rel.substr(MEDIA_PREFIX.length())
	elif not root_dir.is_empty() and rel.begins_with(root_dir):
		rel = rel.substr(root_dir.length())
	return _is_long_audio_key(rel)


static func _image_byte_size(image: Image) -> int:
	if image == null:
		return 0
	if not image.has_mipmaps():
		var bpp := 0
		match image.get_format():
			Image.FORMAT_L8, Image.FORMAT_R8:
				bpp = 1
			Image.FORMAT_LA8, Image.FORMAT_RG8:
				bpp = 2
			Image.FORMAT_RGB8:
				bpp = 3
			Image.FORMAT_RGBA8, Image.FORMAT_RF:
				bpp = 4
			Image.FORMAT_RGF:
				bpp = 8
			Image.FORMAT_RGBF:
				bpp = 12
			Image.FORMAT_RGBAF:
				bpp = 16
		if bpp > 0:
			return image.get_width() * image.get_height() * bpp
	var data_size := image.get_data_size()
	return data_size if data_size > 0 else image.get_width() * image.get_height() * 4


func set_save_dir(path: String) -> void:
	save_dir = path


func set_mod_vfs(vfs: Object) -> void:
	drain_prefetch_tasks()
	mod_vfs = vfs
	_logged_large_mod_textures.clear()
	_emitted_large_textures.clear()
	_faulted_mod_assets.clear()
	_clear_mod_tex_miss_cache()
	clear()


func _clear_mod_tex_miss_cache() -> void:
	_mod_tex_misses.clear()
	_mod_tex_miss_vfs_id = 0
	_mod_tex_miss_epoch = -1


func _sync_mod_vfs_cache_state() -> void:
	if mod_vfs == null or not is_instance_valid(mod_vfs):
		if _mod_tex_miss_vfs_id != 0 or _mod_tex_miss_epoch != -1 or not _mod_tex_misses.is_empty():
			_clear_mod_tex_miss_cache()
		return
	var vfs_id := mod_vfs.get_instance_id()
	var raw_epoch: Variant = mod_vfs.get("MountEpoch")
	var epoch := int(raw_epoch) if raw_epoch != null else -1
	if vfs_id != _mod_tex_miss_vfs_id or epoch != _mod_tex_miss_epoch:
		_mod_tex_misses.clear()
		_mod_tex_miss_vfs_id = vfs_id
		_mod_tex_miss_epoch = epoch


func faulted_mod_assets() -> Array[Dictionary]:
	var out: Array[Dictionary] = []
	for key in _faulted_mod_assets.keys():
		var item: Variant = _faulted_mod_assets[key]
		if item is Dictionary:
			out.append((item as Dictionary).duplicate())
	return out


func faulted_mod_asset_count() -> int:
	return _faulted_mod_assets.size()


func _trip_mod_asset_circuit_breaker(kind: String, norm_log: String, logical: String, resolved_key: String, mod_name_override: String = "") -> void:
	var fault_key := "%s:%s" % [kind, norm_log]
	if _faulted_mod_assets.has(fault_key):
		return
	var mod_name := mod_name_override.strip_edges()
	if mod_name.is_empty():
		mod_name = "Mod"
		if mod_vfs != null and is_instance_valid(mod_vfs):
			var src_method := "ResolveTextureSourceName" if kind == "texture" else "ResolveAudioSourceName"
			if mod_vfs.has_method(src_method):
				var resolved_mod := str(mod_vfs.call(src_method, logical)).strip_edges()
				if not resolved_mod.is_empty():
					mod_name = resolved_mod
	var safe_path := resolved_key if not resolved_key.is_empty() else norm_log
	_faulted_mod_assets[fault_key] = {
		"kind": kind,
		"mod": mod_name,
		"path": safe_path,
	}
	push_warning("[ModFallback] kind=%s mod=%s path=%s" % [kind, mod_name, safe_path])
	mod_asset_fallback.emit(mod_name, safe_path, kind)


func _mod_has_texture(logical: String) -> bool:
	if mod_vfs == null or not is_instance_valid(mod_vfs):
		return false
	var key := _norm_key(logical)
	if key.is_empty() or key.begins_with("save/"):
		return false
	if _faulted_mod_assets.has("texture:" + key):
		return false
	_sync_mod_vfs_cache_state()
	if _mod_tex_misses.has(key):
		return false
	if mod_vfs.has_method("ResolveTextureKey"):
		var found := not str(mod_vfs.call("ResolveTextureKey", logical)).is_empty()
		if not found:
			_record_capped_flag(_mod_tex_misses, key)
		return found
	return false


static func _has_ext(key: String, exts: Array[String]) -> bool:
	var ext := key.get_extension()
	if ext.is_empty():
		return false
	return ("." + ext) in exts


func _index() -> void:
	_loose_index.clear()
	var dir := DirAccess.open(root_dir)
	if dir == null:
		return
	_index_dir(dir, "")


static func _record_basename(
		basenames: Dictionary,
		ranks: Dictionary,
		keys: Dictionary,
		base: String,
		rank: int,
		lower_rel: String,
		value: String
	) -> void:
	if basenames.has(base):
		var best_rank := int(ranks.get(base, 1 << 30))
		if rank > best_rank:
			return
		if rank == best_rank and lower_rel >= str(keys.get(base, "")):
			return
	basenames[base] = value
	ranks[base] = rank
	keys[base] = lower_rel


func _index_dir(dir: DirAccess, prefix: String) -> void:
	var subdirs: Array[String] = []
	var files: Array[String] = []
	dir.list_dir_begin()
	var entry := dir.get_next()
	while entry != "":
		if entry != "." and entry != "..":
			if dir.current_is_dir():
				subdirs.append(entry)
			else:
				files.append(entry)
		entry = dir.get_next()
	dir.list_dir_end()
	files.sort()
	subdirs.sort()
	for file_name in files:
		var rel := file_name if prefix == "" else prefix + "/" + file_name
		var abs_path := root_dir.path_join(rel)
		var lower_rel := rel.to_lower()
		var bare := file_name.get_basename().to_lower()
		var rank := _dir_rank(lower_rel)
		var is_tex := _has_ext(lower_rel, TEXTURE_EXTENSIONS)
		var is_aud := not is_tex and _has_ext(lower_rel, AUDIO_EXTENSIONS)
		_loose_index.add_entry(lower_rel, abs_path, bare, rank, is_tex, is_aud)
	for sub_name in subdirs:
		var rel := sub_name if prefix == "" else prefix + "/" + sub_name
		var sub := DirAccess.open(root_dir.path_join(rel))
		if sub != null:
			_index_dir(sub, rel)


static func _dir_rank(logical: String) -> int:
	var dir := logical.replace("\\", "/").get_base_dir().to_lower()
	var index := DIR_PRIORITY.find(dir)
	return index if index >= 0 else DIR_PRIORITY.size()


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


## Resolve a WOLF logical path to an absolute/media path, or "" when absent.
func resolve(logical: String, media_kind: String = "any", skip_mod: bool = false) -> String:
	if logical.is_empty():
		return ""
	var key := _norm_key(logical)
	var kind := media_kind
	if kind == "any":
		if _has_ext(key, TEXTURE_EXTENSIONS):
			kind = "texture"
		elif _has_ext(key, AUDIO_EXTENSIONS):
			kind = "audio"

	var allow_tex := kind == "texture" or kind == "any"
	var allow_audio := kind == "audio" or kind == "any"

	# Runtime screenshots are outside the immutable retail/pack index and must win over stale
	# basename matches.
	if allow_tex and key.begins_with("save/") and not save_dir.is_empty():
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

	if not skip_mod and mod_vfs != null and is_instance_valid(mod_vfs) and not key.begins_with("save/"):
		if allow_tex and not _faulted_mod_assets.has("texture:" + key) and mod_vfs.has_method("ResolveTextureKey"):
			_sync_mod_vfs_cache_state()
			if not _mod_tex_misses.has(key):
				var mod_tex_key := str(mod_vfs.call("ResolveTextureKey", logical))
				if not mod_tex_key.is_empty():
					return MOD_PREFIX + mod_tex_key
				_record_capped_flag(_mod_tex_misses, key)
		if allow_audio and not _faulted_mod_assets.has("audio:" + key) and mod_vfs.has_method("ResolveAudioKey"):
			var mod_aud_key := str(mod_vfs.call("ResolveAudioKey", logical))
			if not mod_aud_key.is_empty():
				return MOD_PREFIX + mod_aud_key

	if _loose_index.files.has(key):
		if (allow_tex and not _has_ext(key, AUDIO_EXTENSIONS)) or (allow_audio and not _has_ext(key, TEXTURE_EXTENSIONS)):
			return _loose_index.files[key]
	if _media_index.files.has(key):
		if (allow_tex and not _has_ext(key, AUDIO_EXTENSIONS)) or (allow_audio and not _has_ext(key, TEXTURE_EXTENSIONS)):
			return MEDIA_PREFIX + str(_media_index.files[key])

	# Word-effect art lives in hword/word_effect* while some scripts reference Picture/word_effect*.
	if allow_tex and key.begins_with("picture/word_effect"):
		var alias := "hword/" + key.get_file()
		if _loose_index.files.has(alias):
			return _loose_index.files[alias]
		if _media_index.files.has(alias):
			return MEDIA_PREFIX + str(_media_index.files[alias])
		var alias_base := alias.get_basename()
		for ext in TEXTURE_EXTENSIONS:
			if _loose_index.files.has(alias_base + ext):
				return _loose_index.files[alias_base + ext]
			if _media_index.files.has(alias_base + ext):
				return MEDIA_PREFIX + str(_media_index.files[alias_base + ext])

	var base := key.get_basename()
	if allow_tex:
		for ext in TEXTURE_EXTENSIONS:
			if _loose_index.files.has(base + ext):
				return _loose_index.files[base + ext]
			if _media_index.files.has(base + ext):
				return MEDIA_PREFIX + str(_media_index.files[base + ext])
	if allow_audio:
		for ext in AUDIO_EXTENSIONS:
			if _loose_index.files.has(base + ext):
				return _loose_index.files[base + ext]
			if _media_index.files.has(base + ext):
				return MEDIA_PREFIX + str(_media_index.files[base + ext])

	var bare := key.get_file().get_basename()
	if allow_tex:
		if _loose_index.tex_basenames.has(bare):
			return _loose_index.tex_basenames[bare]
		if _media_index.tex_basenames.has(bare):
			return MEDIA_PREFIX + str(_media_index.tex_basenames[bare])
	if allow_audio:
		if _loose_index.audio_basenames.has(bare):
			return _loose_index.audio_basenames[bare]
		if _media_index.audio_basenames.has(bare):
			return MEDIA_PREFIX + str(_media_index.audio_basenames[bare])

	if not key.begins_with("<") and not _logged_misses.has(key):
		_record_capped_flag(_logged_misses, key)
		push_warning("[ASSET_MISS] %s" % logical)
	return ""


func texture(logical: String) -> Texture2D:
	var key := _tex_cache_key(logical)
	if _cache.has(key) and _cache[key] is Texture2D:
		hits += 1
		_touch(key)
		return _cache[key]
	var prefetched := _take_pending_prefetch(key)
	if not prefetched.is_empty():
		var pre_img: Image = prefetched.get("image", null)
		if pre_img != null:
			var pre_bytes := int(prefetched.get("bytes", _image_byte_size(pre_img)))
			var pre_source := str(prefetched.get("source", ""))
			var pre_norm := str(prefetched.get("norm_log", _norm_key(logical)))
			if pre_source == "hd":
				var pre_hd_path := str(prefetched.get("hd_path", ""))
				if not pre_hd_path.is_empty():
					_hd_verified[pre_hd_path] = true
			elif pre_source == "mod" and pre_bytes > MOD_LARGE_TEX_THRESHOLD_BYTES and not _logged_large_mod_textures.has(pre_norm):
				_logged_large_mod_textures[pre_norm] = true
				print("[MOD_LARGE_TEX] %s (%dx%d, %.2f MiB)" % [
					logical,
					pre_img.get_width(),
					pre_img.get_height(),
					float(pre_bytes) / (1024.0 * 1024.0),
				])
			var pre_tex := ImageTexture.create_from_image(pre_img)
			_store(key, pre_tex, pre_bytes)
			_emit_large_texture_if_needed(logical, pre_img, pre_bytes)
			hits += 1
			prefetch_hits += 1
			return pre_tex
	misses += 1
	var norm_log := _norm_key(logical)
	var tex_fault_key := "texture:" + norm_log
	if mod_vfs != null and is_instance_valid(mod_vfs) and not norm_log.begins_with("save/") and not _faulted_mod_assets.has(tex_fault_key):
		_sync_mod_vfs_cache_state()
		if not _mod_tex_misses.has(norm_log):
			if mod_vfs.has_method("TryReadImage"):
				var mod_res: Variant = mod_vfs.call("TryReadImage", logical)
				if mod_res is Dictionary:
					var res_dict := mod_res as Dictionary
					var status := str(res_dict.get("status", "miss"))
					if status == "ok":
						var mod_image: Image = res_dict.get("image", null)
						if mod_image != null:
							return _commit_mod_texture(key, norm_log, logical, mod_image)
						_trip_mod_asset_circuit_breaker(
							"texture",
							norm_log,
							logical,
							str(res_dict.get("resolved_key", "")),
							str(res_dict.get("mod_name", ""))
						)
					elif status == "decode_failed":
						_trip_mod_asset_circuit_breaker(
							"texture",
							norm_log,
							logical,
							str(res_dict.get("resolved_key", "")),
							str(res_dict.get("mod_name", ""))
						)
					else:
						_record_capped_flag(_mod_tex_misses, norm_log)
			elif mod_vfs.has_method("ReadImage"):
				var mod_tex_key := str(mod_vfs.call("ResolveTextureKey", logical)) if mod_vfs.has_method("ResolveTextureKey") else ""
				if not mod_tex_key.is_empty():
					var mod_image: Image = mod_vfs.call("ReadImage", logical)
					if mod_image != null:
						return _commit_mod_texture(key, norm_log, logical, mod_image)
					_trip_mod_asset_circuit_breaker("texture", norm_log, logical, mod_tex_key)
				elif mod_vfs.has_method("ResolveTextureKey"):
					_record_capped_flag(_mod_tex_misses, norm_log)
	var hd_image := _image_from_hd(hd_path(logical, true))
	if hd_image != null:
		var hd_bytes := _image_byte_size(hd_image)
		var hd_tex := ImageTexture.create_from_image(hd_image)
		_store(key, hd_tex, hd_bytes)
		_emit_large_texture_if_needed(logical, hd_image, hd_bytes)
		return hd_tex
	var path := resolve(logical, "texture", true)
	if path.is_empty():
		_record_miss(logical)
		return null
	var image: Image = null
	if path.begins_with(MEDIA_PREFIX):
		image = _image_from_media(path)
	else:
		image = _image_from_file(path)
	if image == null:
		_record_miss(logical)
		return null
	var decoded_bytes := _image_byte_size(image)
	var tex := ImageTexture.create_from_image(image)
	_store(key, tex, decoded_bytes)
	_emit_large_texture_if_needed(logical, image, decoded_bytes)
	return tex


func _commit_mod_texture(key: String, norm_log: String, logical: String, mod_image: Image) -> Texture2D:
	var mod_bytes := _image_byte_size(mod_image)
	if mod_bytes > MOD_LARGE_TEX_THRESHOLD_BYTES and not _logged_large_mod_textures.has(norm_log):
		_logged_large_mod_textures[norm_log] = true
		print("[MOD_LARGE_TEX] %s (%dx%d, %.2f MiB)" % [
			logical,
			mod_image.get_width(),
			mod_image.get_height(),
			float(mod_bytes) / (1024.0 * 1024.0),
		])
	var mod_tex := ImageTexture.create_from_image(mod_image)
	_store(key, mod_tex, mod_bytes)
	_emit_large_texture_if_needed(logical, mod_image, mod_bytes)
	return mod_tex


func _emit_large_texture_if_needed(logical: String, image: Image, decoded_bytes: int) -> void:
	if image == null or decoded_bytes < LARGE_TEXTURE_SIGNAL_BYTES:
		return
	var norm := _norm_key(logical)
	if norm.is_empty() or _emitted_large_textures.has(norm):
		return
	_emitted_large_textures[norm] = true
	large_texture_loaded.emit(logical, decoded_bytes, Vector2i(image.get_width(), image.get_height()))


func audio(logical: String) -> AudioStream:
	var key := _audio_cache_key(logical)
	if _long_audio_cache.has(key) and _long_audio_cache[key] is AudioStream:
		hits += 1
		_touch_dict(_long_audio_cache, key)
		return _long_audio_cache[key]
	if _cache.has(key) and _cache[key] is AudioStream:
		hits += 1
		_touch(key)
		return _cache[key]
	var pre_aud := _take_pending_audio(key)
	if not pre_aud.is_empty():
		var pre_stream: AudioStream = pre_aud.get("stream", null)
		if pre_stream != null:
			var pre_aud_bytes := int(pre_aud.get("bytes", 0))
			if bool(pre_aud.get("is_long", false)):
				_store_long_audio(key, pre_stream, pre_aud_bytes)
			else:
				_store(key, pre_stream, pre_aud_bytes)
			prefetch_hits += 1
			hits += 1
			return pre_stream
	misses += 1
	var norm_aud := _norm_key(logical)
	var aud_fault_key := "audio:" + norm_aud
	if mod_vfs != null and not _faulted_mod_assets.has(aud_fault_key) and mod_vfs.has_method("ReadAudioStream"):
		var mod_aud_key := str(mod_vfs.call("ResolveAudioKey", logical)) if mod_vfs.has_method("ResolveAudioKey") else ""
		if not mod_aud_key.is_empty():
			var mod_stream: AudioStream = mod_vfs.call("ReadAudioStream", logical)
			if mod_stream != null:
				if "loop" in mod_stream:
					mod_stream.set("loop", false)
				if "loop_mode" in mod_stream and mod_stream is AudioStreamWAV:
					(mod_stream as AudioStreamWAV).loop_mode = AudioStreamWAV.LOOP_DISABLED
				var mod_size := maxi(0, int(mod_vfs.call("GetAudioEntrySize", logical))) if mod_vfs.has_method("GetAudioEntrySize") else 0
				var mod_is_long := _is_long_audio_key(logical) or _is_long_audio_key(mod_aud_key)
				var accounted_mod_size := _audio_byte_size(mod_stream, mod_size)
				if mod_is_long:
					_store_long_audio(key, mod_stream, accounted_mod_size)
				else:
					_store(key, mod_stream, accounted_mod_size)
				return mod_stream
			_trip_mod_asset_circuit_breaker("audio", norm_aud, logical, mod_aud_key)
	var path := resolve(logical, "audio", true)
	if path.is_empty():
		_record_miss(logical)
		return null
	var is_long := _is_long_audio_key(logical) or _is_long_audio_path(path)
	var stream: AudioStream = null
	var size := 0
	if path.begins_with(MEDIA_PREFIX):
		var media_rel := path.substr(MEDIA_PREFIX.length())
		if media_pak != null and media_pak.has_method("ReadAudioStream"):
			stream = media_pak.ReadAudioStream(media_rel)
			if stream == null:
				_record_miss(logical)
				return null
			if media_pak.has_method("GetEntrySize"):
				size = maxi(0, int(media_pak.GetEntrySize(media_rel)))
		else:
			var bytes := _bytes_from_media(path)
			if bytes.is_empty():
				_record_miss(logical)
				return null
			stream = _audio_from_bytes(bytes, path.get_extension())
			size = bytes.size()
	else:
		var file := FileAccess.open(path, FileAccess.READ)
		var header := PackedByteArray()
		if file != null:
			size = int(file.get_length())
			header = file.get_buffer(mini(16, size))
			file.close()
		var ext := path.get_extension().to_lower()
		var sniffed := _sniff_audio_format(header, ext)
		if sniffed != ext or ext == "wav":
			var bytes := FileAccess.get_file_as_bytes(path)
			stream = _audio_from_bytes(bytes, sniffed)
		else:
			match ext:
				"ogg":
					stream = AudioStreamOggVorbis.load_from_file(path)
				"mp3":
					stream = AudioStreamMP3.load_from_file(path)
	if stream == null:
		_record_miss(logical)
		return null
	if "loop" in stream:
		stream.set("loop", false)
	if "loop_mode" in stream and stream is AudioStreamWAV:
		(stream as AudioStreamWAV).loop_mode = AudioStreamWAV.LOOP_DISABLED
	var accounted_size := _audio_byte_size(stream, size)
	if is_long:
		_store_long_audio(key, stream, accounted_size)
	else:
		_store(key, stream, accounted_size)
	return stream


func is_media_pack_open() -> bool:
	return media_pak != null


func media_pak_count() -> int:
	return media_pak.Count if media_pak != null else 0


## Opens <root>/media.pak, or the path in LWSMF_MEDIA_PAK (fallback LWsmf_MEDIA_PAK) when set.
## An absent or malformed pack leaves the loose tree in charge.
func _open_media_pack() -> void:
	if _owns_media_pak and media_pak != null and media_pak.has_method("Close"):
		media_pak.Close()
	media_pak = null
	media_pak_path = ""
	_owns_media_pak = false
	_media_index.clear()
	if _injected_media_pak != null and _injected_media_pak.IsOpen:
		media_pak = _injected_media_pak
		media_pak_path = _injected_media_pak_path if not _injected_media_pak_path.is_empty() else str(_injected_media_pak.PackPath)
		_index_media_pak_entries(media_pak)
		return
	var candidates: Array[String] = []
	var override := _env_value("LWSMF_MEDIA_PAK", "LWsmf_MEDIA_PAK")
	if not override.is_empty():
		candidates.append(override)
	candidates.append(root_dir.path_join("media.pak"))
	if not _explicit_root and not using_fallback and AppPaths.is_android():
		candidates.append(ANDROID_MEDIA_PAK_RES)
	for candidate in candidates:
		if not FileAccess.file_exists(candidate):
			continue
		var is_override := not override.is_empty() and candidate == override
		var reader = null
		var owns := false
		if not is_override:
			reader = get_shared_media_pak(candidate)
			if reader == null:
				reader = acquire_shared_media_pak(candidate)
		else:
			reader = MediaPakReader.new()
			if reader != null and reader.Open(candidate):
				owns = true
			else:
				push_warning(_CrashFlightRecorder.redact_text("AssetDB: cannot open media pack %s: %s" % [candidate, reader.LastError if reader != null else "null"]))
				continue
		if reader != null and reader.IsOpen:
			media_pak = reader
			media_pak_path = candidate
			_owns_media_pak = owns
			_index_media_pak_entries(reader)
			return
		push_warning(_CrashFlightRecorder.redact_text("AssetDB: cannot open media pack %s" % candidate))


func _index_media_pak_entries(reader: Object) -> void:
	var pak_paths: Array[String] = []
	for entry in reader.Paths():
		pak_paths.append(str(entry))
	pak_paths.sort()
	for canonical in pak_paths:
		var key := _norm_key(canonical)
		var bare := key.get_file().get_basename()
		var rank := _dir_rank(key)
		var is_tex := _has_ext(key, TEXTURE_EXTENSIONS)
		var is_aud := not is_tex and _has_ext(key, AUDIO_EXTENSIONS)
		_media_index.add_entry(key, canonical, bare, rank, is_tex, is_aud)


## Opens the optional <root>/media_hd.pak (or LWSMF_HD_PAK / LWsmf_HD_PAK); failures leave lookups on 1x.
func _open_hd_pack() -> void:
	if hd_pak != null:
		hd_pak.Close()
	hd_pak = null
	hd_pak_path = ""
	_hd_entries.clear()
	_hd_index.clear()
	_hd_failed.clear()
	_hd_verified.clear()
	if not hd_enabled:
		return
	var candidates: Array[String] = []
	var override := _env_value("LWSMF_HD_PAK", "LWsmf_HD_PAK")
	if not override.is_empty():
		candidates.append(override)
	candidates.append(root_dir.path_join("media_hd.pak"))
	for candidate in candidates:
		if not FileAccess.file_exists(candidate):
			continue
		var reader = MediaPakReader.new()
		if not reader.Open(candidate):
			push_warning(_CrashFlightRecorder.redact_text("AssetDB: cannot open HD pack %s: %s" % [candidate, reader.LastError]))
			continue
		var manifest_bytes = reader.Read("hd_manifest.json")
		if manifest_bytes == null:
			push_warning(_CrashFlightRecorder.redact_text("AssetDB: HD pack %s has no hd_manifest.json" % candidate))
			reader.Close()
			continue
		var parsed = JSON.parse_string(manifest_bytes.get_string_from_utf8())
		if typeof(parsed) != TYPE_DICTIONARY:
			push_warning(_CrashFlightRecorder.redact_text("AssetDB: HD pack %s has an unreadable manifest" % candidate))
			reader.Close()
			continue
		var entries_value = parsed.get("entries", {})
		if typeof(entries_value) != TYPE_DICTIONARY:
			push_warning(_CrashFlightRecorder.redact_text("AssetDB: HD pack %s manifest has no entries table" % candidate))
			reader.Close()
			continue
		var entries: Dictionary = entries_value
		_index_hd_entries(entries)
		hd_pak = reader
		hd_pak_path = candidate
		return


func _index_hd_entries(entries: Dictionary) -> void:
	var raw_keys: Array = entries.keys()
	raw_keys.sort()
	for raw_key in raw_keys:
		var item = entries[raw_key]
		if typeof(item) != TYPE_DICTIONARY:
			continue
		var path := str(item.get("path", ""))
		var scale := float(item.get("scale", 1.0))
		if path.is_empty() or scale <= 1.0:
			continue
		var key := _norm_key(str(raw_key))
		_hd_entries[key] = {"path": path, "scale": scale}
		var bare := key.get_file().get_basename()
		var rank := _dir_rank(key)
		_hd_index.add_entry(key, key, bare, rank, true, false)


func hd_available() -> bool:
	return hd_pak != null


func set_hd_enabled(enabled: bool) -> void:
	if enabled == hd_enabled:
		return
	drain_prefetch_tasks()
	hd_enabled = enabled
	_open_hd_pack()
	clear()


func hd_entry_count() -> int:
	return _hd_entries.size()


## Exact 1x presence (extension variants included) blocks HD basename fallbacks from another folder.
func _has_exact_1x(key: String) -> bool:
	if _loose_index.files.has(key) or _media_index.files.has(key):
		return true
	var base := key.get_basename()
	for ext in TEXTURE_EXTENSIONS:
		if _loose_index.files.has(base + ext) or _media_index.files.has(base + ext):
			return true
	return false


## Resolve through the same aliases as resolve(); empty when no usable 2x art exists.
func _hd_entry(logical: String, skip_mod_check: bool = false) -> Dictionary:
	if _hd_entries.is_empty():
		return {}
	var key := _norm_key(logical)
	if key.is_empty() or key.begins_with("save/"):
		return {}
	if not skip_mod_check and _mod_has_texture(logical):
		return {}
	var entry := _hd_entry_unchecked(key)
	if entry.is_empty() or _hd_failed.has(str(entry.get("path", ""))):
		return {}
	return entry


func _hd_entry_unchecked(key: String) -> Dictionary:
	var direct: Dictionary = _hd_entries.get(key, {})
	if not direct.is_empty():
		return direct
	var base := key.get_basename()
	for ext in TEXTURE_EXTENSIONS:
		var variant: Dictionary = _hd_entries.get(base + ext, {})
		if not variant.is_empty():
			return variant
	if _has_exact_1x(key):
		return {}
	if key.begins_with("picture/word_effect"):
		var alias_key := "hword/" + key.get_file()
		var alias: Dictionary = _hd_entries.get(alias_key, {})
		if not alias.is_empty():
			return alias
		var alias_base := alias_key.get_basename()
		for ext in TEXTURE_EXTENSIONS:
			var alias_variant: Dictionary = _hd_entries.get(alias_base + ext, {})
			if not alias_variant.is_empty():
				return alias_variant
		if _has_exact_1x(alias_key):
			return {}
	var bare := key.get_file().get_basename()
	if _hd_index.tex_basenames.has(bare):
		return _hd_entries.get(_hd_index.tex_basenames[bare], {})
	return {}


## HD ratio for layout code, or 1.0. Never triggers synchronous texture decoding;
## entries marked failed by prior decode attempts report 1.0.
func hd_scale(logical: String) -> float:
	var entry := _hd_entry(logical)
	if entry.is_empty():
		return 1.0
	return float(entry.get("scale", 1.0))


func hd_path(logical: String, skip_mod_check: bool = false) -> String:
	var entry := _hd_entry(logical, skip_mod_check)
	return str(entry.get("path", "")) if not entry.is_empty() else ""


func _image_from_hd(path: String) -> Image:
	if path.is_empty() or hd_pak == null:
		return null
	var image: Image = null
	if hd_pak.has_method("ReadImage"):
		image = hd_pak.ReadImage(path)
	else:
		var bytes = hd_pak.Read(path)
		if bytes != null:
			image = _image_from_bytes(bytes, path.get_extension())
	if image == null:
		_hd_verified.erase(path)
		_hd_failed[path] = true
	else:
		_hd_verified[path] = true
	return image


func _bytes_from_media(path: String) -> PackedByteArray:
	if media_pak == null:
		return PackedByteArray()
	var bytes = media_pak.Read(path.substr(MEDIA_PREFIX.length()))
	if bytes == null:
		return PackedByteArray()
	return bytes


static func _sniff_image_format(bytes: PackedByteArray, fallback_ext: String) -> String:
	return MediaSniffer.sniff_image_format(bytes, fallback_ext)


static func _sniff_audio_format(bytes: PackedByteArray, fallback_ext: String) -> String:
	return MediaSniffer.sniff_audio_format(bytes, fallback_ext)


static func _image_from_bytes(bytes: PackedByteArray, fallback_ext: String) -> Image:
	return MediaSniffer.image_from_bytes(bytes, fallback_ext)


static func _image_from_file(path: String) -> Image:
	var ext := path.get_extension().to_lower()
	var file := FileAccess.open(path, FileAccess.READ)
	if file != null:
		var header := file.get_buffer(mini(16, int(file.get_length())))
		file.close()
		var sniffed := _sniff_image_format(header, ext)
		if sniffed != ext and not (sniffed == "jpg" and ext == "jpeg"):
			return _image_from_bytes(FileAccess.get_file_as_bytes(path), sniffed)
	return Image.load_from_file(path)


func _image_from_media(path: String) -> Image:
	if media_pak == null:
		return null
	if media_pak.has_method("ReadImage"):
		return media_pak.ReadImage(path.substr(MEDIA_PREFIX.length()))
	var bytes := _bytes_from_media(path)
	return _image_from_bytes(bytes, path.get_extension())


static func _audio_from_bytes(bytes: PackedByteArray, fallback_ext: String) -> AudioStream:
	return MediaSniffer.audio_from_bytes(bytes, fallback_ext)


func has_cached(logical: String, media_kind: String = "any") -> bool:
	if media_kind == "texture":
		return _cache.has(_tex_cache_key(logical))
	var aud_key := _audio_cache_key(logical)
	if media_kind == "audio":
		return _cache.has(aud_key) or _long_audio_cache.has(aud_key)
	return _cache.has(_tex_cache_key(logical)) or _cache.has(aud_key) or _long_audio_cache.has(aud_key)


func _erase_cache_key(key: String) -> void:
	if _sizes.has(key):
		used_bytes -= int(_sizes[key])
	_sizes.erase(key)
	_cache.erase(key)


## Read-only existence probe for speculative prefetch; never logs [ASSET_MISS].
func has_texture_candidate(logical: String) -> bool:
	if logical.is_empty():
		return false
	var key := _norm_key(logical)
	if key.is_empty() or key.begins_with("save/") or key.begins_with("<"):
		return false
	if _mod_has_texture(logical):
		return true
	return _has_non_mod_texture_candidate(key, logical)


func _has_non_mod_texture_candidate(key: String, logical: String) -> bool:
	if not _hd_entry(logical, true).is_empty():
		return true
	if (_loose_index.files.has(key) or _media_index.files.has(key)) and not _has_ext(key, AUDIO_EXTENSIONS):
		return true
	if key.begins_with("picture/word_effect"):
		var alias := "hword/" + key.get_file()
		if _loose_index.files.has(alias) or _media_index.files.has(alias):
			return true
		var alias_base := alias.get_basename()
		for ext in TEXTURE_EXTENSIONS:
			if _loose_index.files.has(alias_base + ext) or _media_index.files.has(alias_base + ext):
				return true
	var base := key.get_basename()
	for ext in TEXTURE_EXTENSIONS:
		if _loose_index.files.has(base + ext) or _media_index.files.has(base + ext):
			return true
	var bare := key.get_file().get_basename()
	return _loose_index.tex_basenames.has(bare) or _media_index.tex_basenames.has(bare)


func _current_msec() -> int:
	return _now_msec_override if _now_msec_override >= 0 else Time.get_ticks_msec()


func is_preload_suspended() -> bool:
	return _preload_suspended_until_msec > 0 and _current_msec() < _preload_suspended_until_msec


func clear_preload_suspension() -> void:
	_preload_suspended_until_msec = 0


## CPU-decode on WorkerThreadPool so texture() only uploads on the main thread. Skip when
## cached, inflight, suspended by low-memory circuit breaker, or at/above 85% of budget.
func prefetch_texture_async(logical: String) -> void:
	_reap_completed_prefetch_tasks()
	if logical.is_empty() or budget_bytes <= 0 or is_preload_suspended():
		return
	var norm_log := _norm_key(logical)
	if norm_log.is_empty() or norm_log.begins_with("save/") or norm_log.begins_with("<"):
		return
	var key := _tex_cache_key(logical)
	if _cache.has(key) and _cache[key] is Texture2D:
		return
	var has_mod_tex := _mod_has_texture(logical)
	if not has_mod_tex and not _has_non_mod_texture_candidate(norm_log, logical):
		return
	var max_prefetch_bytes := int(floorf(float(budget_bytes) * PREFETCH_BUDGET_RATIO))
	_prefetch_mutex.lock()
	var skip := _inflight_decode.has(key) \
		or _pending_images.has(key) \
		or _inflight_decode.size() >= MAX_PREFETCH_INFLIGHT \
		or (_pending_images.size() + _inflight_decode.size()) >= MAX_PREFETCH_PENDING \
		or (used_bytes + _pending_bytes) >= max_prefetch_bytes
	_prefetch_mutex.unlock()
	if skip:
		return

	# Resolve the backing source on the main thread so workers never touch GDScript indices.
	var source_kind := ""
	var target_path := ""
	var source_reader: Object = null
	if has_mod_tex and mod_vfs != null and is_instance_valid(mod_vfs) and (mod_vfs.has_method("TryReadImage") or mod_vfs.has_method("ReadImage")):
		source_kind = "mod"
		target_path = logical
		source_reader = mod_vfs
	else:
		var hd_p := hd_path(logical, true)
		if not hd_p.is_empty() and hd_pak != null:
			source_kind = "hd"
			target_path = hd_p
			source_reader = hd_pak
		else:
			var resolved := resolve(logical, "texture", true)
			if resolved.is_empty():
				return
			if resolved.begins_with(MEDIA_PREFIX):
				if media_pak == null:
					return
				source_kind = "media"
				target_path = resolved.substr(MEDIA_PREFIX.length())
				source_reader = media_pak
			else:
				source_kind = "file"
				target_path = resolved

	_prefetch_mutex.lock()
	if _inflight_decode.has(key) or _pending_images.has(key) \
			or _inflight_decode.size() >= MAX_PREFETCH_INFLIGHT \
			or (_pending_images.size() + _inflight_decode.size()) >= MAX_PREFETCH_PENDING \
			or (used_bytes + _pending_bytes) >= max_prefetch_bytes:
		_prefetch_mutex.unlock()
		return
	_inflight_decode[key] = true
	var task_epoch := _prefetch_epoch
	var task_key_epoch := int(_prefetch_key_epochs.get(key, 0))
	_prefetch_live_used_bytes = used_bytes
	_prefetch_live_budget_bytes = budget_bytes
	_prefetch_mutex.unlock()

	var task_id := WorkerThreadPool.add_task(
		_run_prefetch_decode.bind(key, logical, norm_log, source_kind, target_path, source_reader, task_epoch, task_key_epoch),
		false,
		"AssetDB.prefetch"
	)
	if task_id >= 0:
		_prefetch_task_ids.append(task_id)
	else:
		_prefetch_mutex.lock()
		_inflight_decode.erase(key)
		_prefetch_mutex.unlock()


func _run_prefetch_decode(
		key: String,
		logical: String,
		norm_log: String,
		source_kind: String,
		target_path: String,
		source_reader: Object,
		task_epoch: int,
		task_key_epoch: int
	) -> void:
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
				if source_reader.has_method("ReadImage"):
					image = source_reader.call("ReadImage", target_path)
				elif source_reader.has_method("Read"):
					var bytes: Variant = source_reader.call("Read", target_path)
					if bytes is PackedByteArray and not (bytes as PackedByteArray).is_empty():
						image = MediaSniffer.image_from_bytes(bytes as PackedByteArray, target_path.get_extension())
		"file":
			image = AssetDB._image_from_file(target_path)
	var img_bytes := AssetDB._image_byte_size(image) if image != null else 0
	_prefetch_mutex.lock()
	_inflight_decode.erase(key)
	var live_used := _prefetch_live_used_bytes
	var live_budget := _prefetch_live_budget_bytes
	if image != null and task_epoch == _prefetch_epoch \
			and int(_prefetch_key_epochs.get(key, 0)) == task_key_epoch \
			and _pending_images.size() < MAX_PREFETCH_PENDING \
			and (live_used + _pending_bytes + img_bytes <= live_budget):
		_pending_images[key] = {
			"image": image,
			"bytes": img_bytes,
			"source": source_kind,
			"hd_path": target_path if source_kind == "hd" else "",
			"norm_log": norm_log,
			"logical": logical,
		}
		_pending_bytes += img_bytes
	_prefetch_mutex.unlock()


func _pending_prefetch_bytes() -> int:
	_prefetch_mutex.lock()
	var bytes := _pending_bytes
	_prefetch_mutex.unlock()
	return bytes


func _trim_pending_prefetch_to(max_pending_bytes: int) -> int:
	var limit := maxi(0, max_pending_bytes)
	_prefetch_mutex.lock()
	var dropped := 0
	while _pending_bytes > limit and not _pending_images.is_empty():
		var oldest := ""
		for k in _pending_images:
			oldest = str(k)
			break
		if oldest.is_empty():
			break
		var entry: Dictionary = _pending_images[oldest]
		_pending_images.erase(oldest)
		_pending_bytes = maxi(0, _pending_bytes - int(entry.get("bytes", 0)))
		dropped += 1
	if _pending_images.is_empty():
		_pending_bytes = 0
	_prefetch_mutex.unlock()
	return dropped


## Decode audio on WorkerThreadPool so common UI SEs and save-slot BGM/BGS are ready
## without stalling the main thread on first playback.
func prefetch_audio_async(logical: String) -> void:
	_reap_completed_prefetch_tasks()
	if logical.is_empty() or budget_bytes <= 0 or is_preload_suspended():
		return
	var norm_aud := _norm_key(logical)
	if norm_aud.is_empty():
		return
	var key := _audio_cache_key(logical)
	if (_long_audio_cache.has(key) and _long_audio_cache[key] is AudioStream) \
			or (_cache.has(key) and _cache[key] is AudioStream):
		return
	var max_prefetch_bytes := int(floorf(float(budget_bytes) * PREFETCH_BUDGET_RATIO))
	_prefetch_mutex.lock()
	var skip := _inflight_audio_decode.has(key) \
		or _pending_audio.has(key) \
		or (_inflight_decode.size() + _inflight_audio_decode.size()) >= MAX_PREFETCH_INFLIGHT \
		or _pending_audio.size() >= MAX_PREFETCH_PENDING \
		or (used_bytes + _pending_bytes) >= max_prefetch_bytes
	_prefetch_mutex.unlock()
	if skip:
		return

	var source_kind := ""
	var target_path := ""
	var source_reader: Object = null
	var is_long := _is_long_audio_key(logical)
	var aud_fault_key := "audio:" + norm_aud
	if mod_vfs != null and is_instance_valid(mod_vfs) and not _faulted_mod_assets.has(aud_fault_key) and mod_vfs.has_method("ReadAudioStream"):
		var mod_aud_key := str(mod_vfs.call("ResolveAudioKey", logical)) if mod_vfs.has_method("ResolveAudioKey") else ""
		if not mod_aud_key.is_empty():
			source_kind = "mod"
			target_path = logical
			source_reader = mod_vfs
			is_long = is_long or _is_long_audio_key(mod_aud_key)
	if source_kind.is_empty():
		var resolved := resolve(logical, "audio", true)
		if resolved.is_empty():
			return
		is_long = is_long or _is_long_audio_path(resolved)
		if resolved.begins_with(MEDIA_PREFIX):
			if media_pak == null:
				return
			source_kind = "media"
			target_path = resolved.substr(MEDIA_PREFIX.length())
			source_reader = media_pak
		else:
			source_kind = "file"
			target_path = resolved

	_prefetch_mutex.lock()
	if _inflight_audio_decode.has(key) or _pending_audio.has(key) \
			or (_inflight_decode.size() + _inflight_audio_decode.size()) >= MAX_PREFETCH_INFLIGHT \
			or _pending_audio.size() >= MAX_PREFETCH_PENDING \
			or (used_bytes + _pending_bytes) >= max_prefetch_bytes:
		_prefetch_mutex.unlock()
		return
	_inflight_audio_decode[key] = true
	var task_epoch := _prefetch_epoch
	var task_key_epoch := int(_prefetch_key_epochs.get(key, 0))
	_prefetch_live_used_bytes = used_bytes
	_prefetch_live_budget_bytes = budget_bytes
	_prefetch_mutex.unlock()

	var task_id := WorkerThreadPool.add_task(
		_run_prefetch_audio_decode.bind(key, source_kind, target_path, source_reader, is_long, task_epoch, task_key_epoch),
		false,
		"AssetDB.prefetch_audio"
	)
	if task_id >= 0:
		_prefetch_task_ids.append(task_id)
	else:
		_prefetch_mutex.lock()
		_inflight_audio_decode.erase(key)
		_prefetch_mutex.unlock()


func _run_prefetch_audio_decode(
		key: String,
		source_kind: String,
		target_path: String,
		source_reader: Object,
		is_long: bool,
		task_epoch: int,
		task_key_epoch: int
	) -> void:
	var stream: AudioStream = null
	var raw_size := 0
	match source_kind:
		"mod":
			if source_reader != null and source_reader.has_method("ReadAudioStream"):
				stream = source_reader.call("ReadAudioStream", target_path)
				if stream != null and source_reader.has_method("GetAudioEntrySize"):
					raw_size = maxi(0, int(source_reader.call("GetAudioEntrySize", target_path)))
		"media":
			if source_reader != null:
				if source_reader.has_method("ReadAudioStream"):
					stream = source_reader.call("ReadAudioStream", target_path)
					if stream != null and source_reader.has_method("GetEntrySize"):
						raw_size = maxi(0, int(source_reader.call("GetEntrySize", target_path)))
				elif source_reader.has_method("Read"):
					var bytes: Variant = source_reader.call("Read", target_path)
					if bytes is PackedByteArray and not (bytes as PackedByteArray).is_empty():
						raw_size = (bytes as PackedByteArray).size()
						stream = MediaSniffer.audio_from_bytes(bytes as PackedByteArray, target_path.get_extension())
		"file":
			var bytes := FileAccess.get_file_as_bytes(target_path)
			if not bytes.is_empty():
				raw_size = bytes.size()
				stream = MediaSniffer.audio_from_bytes(bytes, target_path.get_extension())
	if stream != null:
		if "loop" in stream:
			stream.set("loop", false)
		if "loop_mode" in stream and stream is AudioStreamWAV:
			(stream as AudioStreamWAV).loop_mode = AudioStreamWAV.LOOP_DISABLED
	var aud_bytes := _audio_byte_size(stream, raw_size) if stream != null else 0
	_prefetch_mutex.lock()
	_inflight_audio_decode.erase(key)
	var live_used := _prefetch_live_used_bytes
	var live_budget := _prefetch_live_budget_bytes
	if stream != null and task_epoch == _prefetch_epoch \
			and int(_prefetch_key_epochs.get(key, 0)) == task_key_epoch \
			and _pending_audio.size() < MAX_PREFETCH_PENDING \
			and (is_long or (live_used + _pending_bytes + aud_bytes <= live_budget)):
		_pending_audio[key] = {
			"stream": stream,
			"bytes": aud_bytes,
			"is_long": is_long,
		}
		if not is_long:
			_pending_bytes += aud_bytes
	_prefetch_mutex.unlock()


func _take_pending_audio(key: String) -> Dictionary:
	_reap_completed_prefetch_tasks()
	_prefetch_mutex.lock()
	var entry: Dictionary = {}
	if _pending_audio.has(key):
		entry = _pending_audio[key]
		_pending_audio.erase(key)
		if not bool(entry.get("is_long", false)):
			_pending_bytes = maxi(0, _pending_bytes - int(entry.get("bytes", 0)))
	_prefetch_mutex.unlock()
	return entry


func _take_pending_prefetch(key: String) -> Dictionary:
	_reap_completed_prefetch_tasks()
	_prefetch_mutex.lock()
	var entry: Dictionary = {}
	if _pending_images.has(key):
		entry = _pending_images[key]
		_pending_images.erase(key)
		_pending_bytes = maxi(0, _pending_bytes - int(entry.get("bytes", 0)))
	_prefetch_mutex.unlock()
	return entry


func _clear_pending_prefetch() -> int:
	_reap_completed_prefetch_tasks()
	_prefetch_mutex.lock()
	_prefetch_epoch += 1
	var dropped := _pending_images.size() + _pending_audio.size()
	_pending_images.clear()
	_pending_audio.clear()
	_pending_bytes = 0
	_prefetch_mutex.unlock()
	return dropped


func _reap_completed_prefetch_tasks() -> void:
	if _prefetch_task_ids.is_empty():
		return
	var remaining: Array[int] = []
	for tid in _prefetch_task_ids:
		if WorkerThreadPool.is_task_completed(tid):
			WorkerThreadPool.wait_for_task_completion(tid)
		else:
			remaining.append(tid)
	_prefetch_task_ids = remaining


func drain_prefetch_tasks() -> void:
	if _prefetch_task_ids.is_empty():
		return
	var ids := _prefetch_task_ids.duplicate()
	_prefetch_task_ids.clear()
	for tid in ids:
		WorkerThreadPool.wait_for_task_completion(tid)


func has_pending_prefetch(logical: String) -> bool:
	var key := _tex_cache_key(logical)
	_prefetch_mutex.lock()
	var found := _pending_images.has(key)
	_prefetch_mutex.unlock()
	return found


func has_pending_prefetches() -> bool:
	_prefetch_mutex.lock()
	var any_ready := not _pending_images.is_empty() or not _inflight_decode.is_empty() \
		or not _pending_audio.is_empty() or not _inflight_audio_decode.is_empty()
	_prefetch_mutex.unlock()
	return any_ready


func has_ready_prefetches() -> bool:
	_prefetch_mutex.lock()
	var ready := not _pending_images.is_empty() or not _pending_audio.is_empty()
	_prefetch_mutex.unlock()
	return ready


func can_accept_prefetch() -> bool:
	_reap_completed_prefetch_tasks()
	if budget_bytes <= 0 or is_preload_suspended():
		return false
	var max_prefetch_bytes := int(floorf(float(budget_bytes) * PREFETCH_BUDGET_RATIO))
	_prefetch_mutex.lock()
	var ok := _inflight_decode.size() < MAX_PREFETCH_INFLIGHT \
		and (_pending_images.size() + _inflight_decode.size()) < MAX_PREFETCH_PENDING \
		and (used_bytes + _pending_bytes) < max_prefetch_bytes
	_prefetch_mutex.unlock()
	return ok


## Promote up to [param max_items] worker-decoded images (and ready prefetched audio)
## into the main LRU on the main thread so subsequent async prefetch batches can decode
## without hitting MAX_PREFETCH_PENDING.
func commit_ready_prefetches(max_items: int = 4) -> int:
	return commit_ready_prefetches_budgeted(max_items, 0)


## Time-budgeted variant of commit_ready_prefetches() for idle frame slicing.
func commit_ready_prefetches_budgeted(max_items: int = 4, budget_usec: int = 0) -> int:
	_reap_completed_prefetch_tasks()
	var limit := maxi(1, max_items)
	var committed := 0

	# Drain ready audio prefetches first (no GPU upload cost).
	var ready_audio: Array[Dictionary] = []
	_prefetch_mutex.lock()
	if not _pending_audio.is_empty():
		var akeys := _pending_audio.keys()
		for ak in akeys:
			var akey := str(ak)
			var aentry: Dictionary = _pending_audio[akey]
			_pending_audio.erase(akey)
			if not bool(aentry.get("is_long", false)):
				_pending_bytes = maxi(0, _pending_bytes - int(aentry.get("bytes", 0)))
			aentry["_cache_key"] = akey
			ready_audio.append(aentry)
		if _pending_images.is_empty() and _pending_audio.is_empty():
			_pending_bytes = 0
	_prefetch_mutex.unlock()
	for aentry in ready_audio:
		var akey := str(aentry.get("_cache_key", ""))
		var astream: AudioStream = aentry.get("stream", null)
		if akey.is_empty() or astream == null:
			continue
		if (_long_audio_cache.has(akey) and _long_audio_cache[akey] is AudioStream) \
				or (_cache.has(akey) and _cache[akey] is AudioStream):
			continue
		var abytes := int(aentry.get("bytes", 0))
		if bool(aentry.get("is_long", false)):
			_store_long_audio(akey, astream, abytes)
		else:
			_store(akey, astream, abytes)
		prefetch_hits += 1
		committed += 1

	var start_usec := Time.get_ticks_usec() if budget_usec > 0 else 0
	var tex_committed := 0
	while tex_committed < limit:
		if budget_usec > 0 and tex_committed > 0 and (Time.get_ticks_usec() - start_usec) >= budget_usec:
			break
		var entry: Dictionary = {}
		_prefetch_mutex.lock()
		if not _pending_images.is_empty():
			var first_key := ""
			for k in _pending_images:
				first_key = str(k)
				break
			if not first_key.is_empty():
				entry = _pending_images[first_key]
				_pending_images.erase(first_key)
				_pending_bytes = maxi(0, _pending_bytes - int(entry.get("bytes", 0)))
				entry["_cache_key"] = first_key
			if _pending_images.is_empty() and _pending_audio.is_empty():
				_pending_bytes = 0
		_prefetch_mutex.unlock()
		if entry.is_empty():
			break
		var key: String = str(entry.get("_cache_key", ""))
		if key.is_empty() or (_cache.has(key) and _cache[key] is Texture2D):
			continue
		var pre_img: Image = entry.get("image", null)
		if pre_img == null:
			continue
		var pre_bytes := int(entry.get("bytes", _image_byte_size(pre_img)))
		var pre_source := str(entry.get("source", ""))
		var pre_norm := str(entry.get("norm_log", ""))
		var logical := str(entry.get("logical", pre_norm))
		if pre_source == "hd":
			var pre_hd_path := str(entry.get("hd_path", ""))
			if not pre_hd_path.is_empty():
				_hd_verified[pre_hd_path] = true
		elif pre_source == "mod" and pre_bytes > MOD_LARGE_TEX_THRESHOLD_BYTES and not _logged_large_mod_textures.has(pre_norm):
			_logged_large_mod_textures[pre_norm] = true
			print("[MOD_LARGE_TEX] %s (%dx%d, %.2f MiB)" % [
				logical,
				pre_img.get_width(),
				pre_img.get_height(),
				float(pre_bytes) / (1024.0 * 1024.0),
			])
		var pre_tex := ImageTexture.create_from_image(pre_img)
		_store(key, pre_tex, pre_bytes)
		_emit_large_texture_if_needed(logical, pre_img, pre_bytes)
		prefetch_hits += 1
		tex_committed += 1
		committed += 1
	return committed


func pending_prefetch_count() -> int:
	_prefetch_mutex.lock()
	var count := _pending_images.size()
	_prefetch_mutex.unlock()
	return count


func invalidate(logical: String) -> void:
	var tex_key := _tex_cache_key(logical)
	var aud_key := _audio_cache_key(logical)
	_prefetch_mutex.lock()
	# Only the invalidated keys are retired: bumping the shared epoch here would
	# discard every unrelated prefetch that is still decoding.
	_prefetch_key_epoch_counter += 1
	_prefetch_key_epochs[tex_key] = _prefetch_key_epoch_counter
	_prefetch_key_epochs[aud_key] = _prefetch_key_epoch_counter
	if _prefetch_key_epochs.size() > MAX_PREFETCH_KEY_EPOCHS:
		_prune_prefetch_key_epochs()
	if _pending_images.has(tex_key):
		var old_entry: Dictionary = _pending_images[tex_key]
		_pending_images.erase(tex_key)
		_pending_bytes = maxi(0, _pending_bytes - int(old_entry.get("bytes", 0)))
	if _pending_audio.has(aud_key):
		var old_aud: Dictionary = _pending_audio[aud_key]
		_pending_audio.erase(aud_key)
		if not bool(old_aud.get("is_long", false)):
			_pending_bytes = maxi(0, _pending_bytes - int(old_aud.get("bytes", 0)))
	_prefetch_mutex.unlock()
	_erase_cache_key(tex_key)
	_erase_cache_key(aud_key)
	_long_audio_cache.erase(aud_key)
	if _long_audio_sizes.has(aud_key):
		long_audio_used_bytes = maxi(0, long_audio_used_bytes - int(_long_audio_sizes[aud_key]))
		_long_audio_sizes.erase(aud_key)
	_logged_misses.erase(_norm_key(logical))
	_mod_tex_misses.erase(_norm_key(logical))


## Keeps the per-key invalidation table bounded. Dropping an entry only makes an
## in-flight prefetch for that key look stale, so prefetches for other keys are
## never discarded by the pruning.
func _prune_prefetch_key_epochs() -> void:
	var target := MAX_PREFETCH_KEY_EPOCHS / 2
	while _prefetch_key_epochs.size() > target:
		var oldest := -1
		for key in _prefetch_key_epochs:
			var epoch := int(_prefetch_key_epochs[key])
			if oldest < 0 or epoch < oldest:
				oldest = epoch
		if oldest < 0:
			break
		for key in _prefetch_key_epochs.keys():
			if int(_prefetch_key_epochs[key]) == oldest:
				_prefetch_key_epochs.erase(key)


func invalidate_path(logical: String) -> void:
	invalidate(logical)


func clear() -> void:
	_clear_pending_prefetch()
	drain_prefetch_tasks()
	_cache.clear()
	_sizes.clear()
	_long_audio_cache.clear()
	_long_audio_sizes.clear()
	long_audio_used_bytes = 0
	_logged_misses.clear()
	_logged_large_mod_textures.clear()
	_emitted_large_textures.clear()
	_clear_mod_tex_miss_cache()
	miss_paths.clear()
	used_bytes = 0


func _store(key: String, resource: Resource, size_bytes: int) -> void:
	if _sizes.has(key):
		used_bytes -= int(_sizes[key])
	_cache.erase(key)
	_cache[key] = resource
	_sizes[key] = size_bytes
	used_bytes += size_bytes
	_evict()


func _store_long_audio(key: String, stream: AudioStream, size_bytes: int = 0) -> void:
	var clamped_size := maxi(0, size_bytes)
	if _long_audio_sizes.has(key):
		long_audio_used_bytes = maxi(0, long_audio_used_bytes - int(_long_audio_sizes[key]))
		_long_audio_sizes.erase(key)
	_long_audio_cache.erase(key)
	if long_audio_budget_bytes <= 0 or clamped_size > long_audio_budget_bytes:
		_evict_long_audio(long_audio_budget_bytes, LONG_AUDIO_CACHE_CAPACITY)
		return
	_long_audio_cache[key] = stream
	_long_audio_sizes[key] = clamped_size
	long_audio_used_bytes += clamped_size
	_evict_long_audio(long_audio_budget_bytes, LONG_AUDIO_CACHE_CAPACITY)


func _evict_long_audio(target_bytes: int, max_entries: int) -> int:
	var limit := maxi(0, target_bytes)
	var evicted := 0
	while (_long_audio_cache.size() > max_entries or long_audio_used_bytes > limit) and not _long_audio_cache.is_empty():
		var oldest := ""
		for k in _long_audio_cache:
			oldest = str(k)
			break
		if oldest.is_empty():
			break
		long_audio_used_bytes = maxi(0, long_audio_used_bytes - int(_long_audio_sizes.get(oldest, 0)))
		_long_audio_sizes.erase(oldest)
		_long_audio_cache.erase(oldest)
		evictions += 1
		evicted += 1
	if _long_audio_cache.is_empty():
		long_audio_used_bytes = 0
	return evicted


static func _touch_dict(dict: Dictionary, key: String) -> void:
	if dict.has(key):
		var value = dict[key]
		dict.erase(key)
		dict[key] = value


func _touch(key: String) -> void:
	_touch_dict(_cache, key)


func _evict_to(target_bytes: int, min_entries: int) -> int:
	var clamped_target := maxi(0, target_bytes)
	var pending := _pending_prefetch_bytes()
	var evicted := 0
	while (used_bytes + pending > clamped_target or (clamped_target == 0 and not _cache.is_empty())) and _cache.size() > min_entries:
		var oldest := ""
		for k in _cache:
			oldest = str(k)
			break
		if oldest.is_empty():
			break
		used_bytes = maxi(0, used_bytes - int(_sizes.get(oldest, 0)))
		_sizes.erase(oldest)
		_cache.erase(oldest)
		evictions += 1
		evicted += 1
	if _cache.is_empty():
		used_bytes = 0
	if used_bytes + pending > clamped_target:
		evicted += _trim_pending_prefetch_to(maxi(0, clamped_target - used_bytes))
	_prefetch_mutex.lock()
	_prefetch_live_used_bytes = used_bytes
	_prefetch_live_budget_bytes = budget_bytes
	_prefetch_mutex.unlock()
	return evicted


func _evict() -> void:
	_evict_to(budget_bytes, 1)


## Evict LRU references to target; RefCounted ownership keeps live nodes/audio valid.
func trim_to(target_bytes: int) -> int:
	return _evict_to(target_bytes, 0)


func _clear_long_audio_cache(count_as_eviction: bool = true) -> int:
	var extra := _long_audio_cache.size()
	if extra > 0:
		_long_audio_cache.clear()
		_long_audio_sizes.clear()
		long_audio_used_bytes = 0
		if count_as_eviction:
			evictions += extra
	return extra


func trim_buffer_pools() -> void:
	_trim_pak_buffer_pools()


func _trim_pak_buffer_pools() -> void:
	if media_pak != null and media_pak.has_method("TrimBufferPool"):
		media_pak.call("TrimBufferPool")
	if hd_pak != null and hd_pak.has_method("TrimBufferPool"):
		hd_pak.call("TrimBufferPool")
	if mod_vfs != null and mod_vfs.has_method("TrimCache"):
		mod_vfs.call("TrimCache")


func on_app_paused() -> int:
	var dropped_prefetch := _clear_pending_prefetch()
	drain_prefetch_tasks()
	# Reclaim transient buffer pools and idle long-audio entries across all platforms on pause
	# without counting toward main-cache evictions or trimming desktop textures.
	_trim_pak_buffer_pools()
	_clear_long_audio_cache(false)
	if memory_policy == null or memory_policy.background_trim_ratio >= 1.0:
		return dropped_prefetch
	var target := memory_policy.background_target_bytes(budget_bytes)
	var evicted := trim_to(target)
	if evicted > 0:
		background_trims += 1
	return evicted + dropped_prefetch


## Drop all cache references under OS memory pressure while keeping live RefCounted users valid.
## Engages a 60 s preload circuit breaker so low-RAM mobile devices never thrash evict -> prefetch.
func on_low_memory() -> int:
	low_memory_count += 1
	_preload_suspended_until_msec = _current_msec() + LOW_MEMORY_PRELOAD_COOLDOWN_MSEC
	var dropped_prefetch := _clear_pending_prefetch()
	drain_prefetch_tasks()
	var evicted := trim_to(0) + _clear_long_audio_cache(true)
	_trim_pak_buffer_pools()
	return evicted + dropped_prefetch


func memory_stats() -> Dictionary:
	return {
		"platform": memory_policy.platform_name if memory_policy != null else "desktop",
		"used_bytes": used_bytes,
		"budget_bytes": budget_bytes,
		"evictions": evictions,
		"background_trims": background_trims,
		"background_trim_ratio": memory_policy.background_trim_ratio if memory_policy != null else DESKTOP_BACKGROUND_TRIM_RATIO,
		"cached_entries": _cache.size(),
		"long_audio_entries": _long_audio_cache.size(),
		"long_audio_bytes": long_audio_used_bytes,
		"long_audio_budget_bytes": long_audio_budget_bytes,
		"pending_prefetch": pending_prefetch_count(),
		"pending_bytes": _pending_prefetch_bytes(),
		"prefetch_hits": prefetch_hits,
		"low_memory_count": low_memory_count,
		"preload_suspended": is_preload_suspended(),
	}


func _record_miss(logical: String) -> void:
	var norm := _norm_key(logical)
	if norm.is_empty() or miss_paths.has(norm) or miss_paths.size() >= 64:
		return
	miss_paths.append(norm)

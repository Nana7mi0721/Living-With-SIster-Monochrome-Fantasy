extends Node
## The asset cache is bounded by its byte budget and loads .wav.

const TEMP_DIR := "user://assetdb_test"
const AppPaths := preload("res://presentation_gd/AppPaths.gd")
const MediaPakReader := preload("res://presentation/MediaPakReader.cs")
const ModVfsBridge := preload("res://presentation/ModVfsBridge.cs")


class _StubHdPak extends RefCounted:
	var files: Dictionary = {}
	var read_calls: Array[String] = []

	func Read(path: String):
		read_calls.append(path)
		if files.has(path):
			return files[path]
		return null

	func Close() -> void:
		pass


class _StubTrimMediaPak extends RefCounted:
	var IsOpen := true
	var PackPath := ""
	var trim_calls := 0

	func Paths() -> Array:
		return []

	func TrimBufferPool() -> void:
		trim_calls += 1


class _StubModProbe extends RefCounted:
	var resolve_tex_calls := 0

	func ResolveTextureKey(_logical: String) -> String:
		resolve_tex_calls += 1
		return ""

	func TrimCache() -> void:
		pass


class _CountingModBridgeStub extends RefCounted:
	var inner: Object = null
	var MountEpoch: int = 0
	var try_read_calls := 0
	var resolve_tex_calls := 0
	var read_image_calls := 0
	var source_name_calls := 0

	func _init(p_inner: Object) -> void:
		inner = p_inner
		if inner != null:
			var raw_ep: Variant = inner.get("MountEpoch")
			MountEpoch = int(raw_ep) if raw_ep != null else 0

	func sync_epoch() -> void:
		if inner != null:
			var raw_ep: Variant = inner.get("MountEpoch")
			MountEpoch = int(raw_ep) if raw_ep != null else 0

	func TryReadImage(logical: String) -> Dictionary:
		try_read_calls += 1
		return inner.call("TryReadImage", logical)

	func ResolveTextureKey(logical: String) -> String:
		resolve_tex_calls += 1
		return str(inner.call("ResolveTextureKey", logical))

	func ReadImage(logical: String) -> Image:
		read_image_calls += 1
		return inner.call("ReadImage", logical)

	func ResolveTextureSourceName(logical: String) -> String:
		source_name_calls += 1
		return str(inner.call("ResolveTextureSourceName", logical))

	func TrimCache() -> void:
		if inner != null and inner.has_method("TrimCache"):
			inner.call("TrimCache")


class _LegacyModStub extends RefCounted:
	var images: Dictionary = {}
	var resolve_calls := 0
	var read_calls := 0

	func ResolveTextureKey(logical: String) -> String:
		resolve_calls += 1
		var norm := logical.replace("\\", "/").to_lower()
		return norm if images.has(norm) else ""

	func ReadImage(logical: String) -> Image:
		read_calls += 1
		var norm := logical.replace("\\", "/").to_lower()
		return images.get(norm, null)

	func ResolveTextureSourceName(_logical: String) -> String:
		return "LegacyStubMod"

	func TrimCache() -> void:
		pass


func _ready() -> void:
	if get_meta("_unified_runner", false):
		return
	var ok: bool = run_suite()
	get_tree().quit(0 if ok else 1)


func run_suite() -> bool:
	print("ASSETDB_TEST_START")
	var failures: Array[String] = []
	var dir := DirAccess.open("user://")
	if dir != null and not dir.dir_exists("assetdb_test"):
		dir.make_dir("assetdb_test")
	var base := ProjectSettings.globalize_path(TEMP_DIR)

	# 1. The real install resolves a known skin and misses an unknown path.
	var real := AssetDB.new()
	if real.resolve("SystemFile/WindowBase.png").is_empty():
		failures.append("resolve should find SystemFile/WindowBase.png")
	if not real.resolve("Picture/definitely_absent_xyz.png").is_empty():
		failures.append("resolve should miss an absent picture")
	var texture := real.texture("SystemFile/WindowBase.png")
	if texture == null:
		failures.append("texture should load WindowBase.png")
	else:
		if real.used_bytes <= 0:
			failures.append("a decoded texture must be accounted against the budget")
		var again := real.texture("SystemFile/WindowBase.png")
		if again != texture:
			failures.append("second fetch should hit the cache, not reload")
		if real.hits < 1:
			failures.append("cache hit not counted")

	# 1b. The committed stub tree must resolve and decode on its own, and an implicit
	# root with no retail files must switch to it (DECISIONS D-13).
	var stub := AssetDB.new(AssetDB.fallback_root())
	if stub.resolve("Picture/face01.png").is_empty():
		failures.append("stub should resolve Picture/face01.png")
	if stub.texture("Picture/face01.png") == null:
		failures.append("stub texture should load")
	if not (stub.audio("Sound/stub.wav") is AudioStreamWAV):
		failures.append("stub wav should decode")
	if not FileAccess.file_exists(AssetDB.default_root().path_join("SystemFile/WindowBase.png")):
		if not real.using_fallback and not real.is_media_pack_open():
			failures.append("missing retail root must fall back to the stub tree")

	# 1c. The committed tiny media pack exercises the Rust pack format end to end:
	# header, offset-indexed XOR stream, CRC-32 and extension probing.
	var pack_path := ProjectSettings.globalize_path("res://tests/fixtures/media_pack_tiny.pak")
	var reader = MediaPakReader.new()
	if not reader.Open(pack_path):
		failures.append("media pack should open: %s" % reader.LastError)
	else:
		if reader.Count != 3:
			failures.append("tiny media pack should hold 3 entries (got %d)" % reader.Count)
		var bytes = reader.Read("SystemFile/WindowBase.png")
		if bytes.size() != 85 or bytes.slice(0, 8).hex_encode() != "89504e470d0a1a0a":
			failures.append("media pack PNG bytes should match the stub image")
		if reader.Read("SystemFile/WindowBase").size() != 85:
			failures.append("media pack should probe a missing extension")
		var direct_img: Image = reader.ReadImage("SystemFile/WindowBase.png")
		if direct_img == null or direct_img.is_empty():
			failures.append("ReadImage should decode PNG directly from media pack")
		if reader.ReadImage("no/such.png") != null:
			failures.append("ReadImage should return null for absent entry")
		if reader.Has("no/such.png"):
			failures.append("media pack should miss an absent path")

	# 1c-virt. MediaPakReader also supports Godot res:// virtual paths directly (used for APK zero-copy reads).
	var res_reader = MediaPakReader.new()
	if not res_reader.Open("res://tests/fixtures/media_pack_tiny.pak"):
		failures.append("res:// media pack should open: %s" % res_reader.LastError)
	else:
		if res_reader.Count != 3:
			failures.append("res:// tiny media pack should hold 3 entries (got %d)" % res_reader.Count)
		var res_bytes = res_reader.Read("SystemFile/WindowBase.png")
		if res_bytes == null or res_bytes.size() != 85 or res_bytes.slice(0, 8).hex_encode() != "89504e470d0a1a0a":
			failures.append("res:// media pack PNG bytes should match the stub image")
		if res_reader.Read("SystemFile/WindowBase").size() != 85:
			failures.append("res:// media pack should probe a missing extension")
		if res_reader.Has("no/such.png"):
			failures.append("res:// media pack should miss an absent path")
		res_reader.Close()

	# 1d. AssetDB resolves and decodes through the pack when LWsmf_MEDIA_PAK points at it.
	OS.set_environment("LWsmf_MEDIA_PAK", pack_path)
	var packed := AssetDB.new(base)
	OS.set_environment("LWsmf_MEDIA_PAK", "")
	if not packed.is_media_pack_open():
		failures.append("AssetDB should open LWsmf_MEDIA_PAK")
	elif packed.media_pak_count() != 3:
		failures.append("AssetDB should index all pack entries")
	if not packed.resolve("Picture/face01.png").begins_with("media://"):
		failures.append("AssetDB should resolve a pack-only picture")
	if packed.texture("Picture/face01.png") == null:
		failures.append("AssetDB should decode a picture from the pack")
	if not (packed.audio("SE/test.wav") is AudioStreamWAV):
		failures.append("AssetDB should decode audio from the pack")

	# 2. Platform cache budgets & package root resolution.
	if AssetDB.DEFAULT_BUDGET_BYTES != 256 * 1024 * 1024:
		failures.append("default budget should be 256 MB")
	if AssetDB.DEFAULT_LONG_AUDIO_BUDGET_BYTES != 32 * 1024 * 1024:
		failures.append("default long audio budget should be 32 MB")
	if AssetDB.IOS_LONG_AUDIO_BUDGET_BYTES != 12 * 1024 * 1024:
		failures.append("iOS long audio budget should be 12 MiB")
	if AssetDB.ANDROID_BUDGET_BYTES != 64 * 1024 * 1024:
		failures.append("Android budget should be 64 MiB")
	if AssetDB.IOS_BUDGET_BYTES != 64 * 1024 * 1024:
		failures.append("iOS budget should be 64 MB")
	if AssetDB.MOBILE_BUDGET_BYTES != AssetDB.ANDROID_BUDGET_BYTES:
		failures.append("MOBILE_BUDGET_BYTES alias must match ANDROID_BUDGET_BYTES")
	if AssetDB.platform_budget_bytes(false, false, false) != AssetDB.DEFAULT_BUDGET_BYTES:
		failures.append("desktop platform budget should return DEFAULT_BUDGET_BYTES")
	if AssetDB.platform_budget_bytes(true, false, true) != AssetDB.ANDROID_BUDGET_BYTES:
		failures.append("Android platform budget should return ANDROID_BUDGET_BYTES")
	if AssetDB.platform_budget_bytes(false, false, true) != AssetDB.ANDROID_BUDGET_BYTES:
		failures.append("generic mobile platform budget should return ANDROID_BUDGET_BYTES")
	if AssetDB.platform_budget_bytes(false, true, true) != AssetDB.IOS_BUDGET_BYTES:
		failures.append("iOS platform budget should return IOS_BUDGET_BYTES")
	if AssetDB.platform_budget_bytes(false, true, false) != AssetDB.IOS_BUDGET_BYTES:
		failures.append("iOS platform budget without mobile flag should still return IOS_BUDGET_BYTES")
	if AppPaths.resolve_package_root(false, true, true, "/var/Payload/Lwsmf.app", "/user/mobile") != "/var/Payload/Lwsmf.app":
		failures.append("iOS exported template package_root must point inside Payload/<App>.app/")
	if AppPaths.resolve_package_root(false, false, true, "/opt/lwsmf/bin", "/user/mobile") != "/opt/lwsmf":
		failures.append("desktop exported package_root must stay at parent of executable dir")
	if AppPaths.resolve_package_root(true, false, true, "res://", "/user/mobile") != "/user/mobile":
		failures.append("Android package_root must use user://mobile_data")

	# 3. A tiny budget evicts least-recently-used entries and stays under the cap.
	# The probe tree lives under user://, so the cache must be rooted there.
	for i in 6:
		var image := Image.create(32, 32, false, Image.FORMAT_RGBA8)
		image.fill(Color(0.2 * i, 0.3, 0.4))
		image.save_png(base.path_join("probe_%d.png" % i))
	var wav_path := base.path_join("probe.wav")
	_write_silence_wav(wav_path, 8)
	var tiny := AssetDB.new(base)
	tiny.budget_bytes = 4096
	var loaded := 0
	for i in 6:
		if tiny.texture("probe_%d.png" % i) != null:
			loaded += 1
	if loaded != 6:
		failures.append("all six probes should load (got %d)" % loaded)
	if tiny.used_bytes > tiny.budget_bytes:
		failures.append("used_bytes %d exceeded budget %d" % [tiny.used_bytes, tiny.budget_bytes])
	if tiny.evictions <= 0:
		failures.append("a budget smaller than the working set must evict")

	# 4. .wav is supported even though the retail SE tree is .ogg.
	var stream := tiny.audio("probe.wav")
	if stream == null:
		failures.append("audio() should load a .wav file")
	elif not (stream is AudioStreamWAV):
		failures.append("a .wav should decode to AudioStreamWAV (got %s)" % stream.get_class())

	# 5. The retail SE tree loads through the .ogg path (skipped when CI uses the stub,
	# which ships a .wav instead of retail .ogg files).
	if not real.using_fallback:
		var ogg := real.audio("SystemFile/[SE]Enter.ogg")
		if ogg == null:
			failures.append("audio() should load an .ogg SE")
		elif not (ogg is AudioStreamOggVorbis):
			failures.append(".ogg should decode to AudioStreamOggVorbis (got %s)" % ogg.get_class())

	# 6. Cache key normalization, _store overwrite byte accounting, WebP-in-PNG magic sniffing,
	#    and split texture vs audio basename resolution.
	var harden_dir := base.path_join("harden")
	DirAccess.make_dir_recursive_absolute(harden_dir.path_join("hword"))
	DirAccess.make_dir_recursive_absolute(harden_dir.path_join("Picture"))
	DirAccess.make_dir_recursive_absolute(harden_dir.path_join("Sound"))
	var img_a := Image.create(4, 4, false, Image.FORMAT_RGBA8)
	img_a.fill(Color.WHITE)
	img_a.save_png(harden_dir.path_join("Picture/shared.png"))
	img_a.save_png(harden_dir.path_join("hword/word_effect_test.png"))
	img_a.save_webp(harden_dir.path_join("Picture/webp_as_png.png"))
	_write_silence_wav(harden_dir.path_join("Sound/shared.wav"), 8)
	var harden_db := AssetDB.new(harden_dir)
	var t_slash := harden_db.texture("Picture/shared.png")
	var t_backslash := harden_db.texture("Picture\\shared.png")
	if t_slash == null or t_backslash != t_slash:
		failures.append("normalized cache keys must hit across slashes and case")
	var bytes_before_overwrite := harden_db.used_bytes
	harden_db._store("tex:picture/shared.png", t_slash, 64)
	if harden_db.used_bytes != 64:
		failures.append("_store overwrite must subtract prior entry bytes (got %d want 64)" % harden_db.used_bytes)
	if bytes_before_overwrite <= 0:
		failures.append("used_bytes should be positive before overwrite")
	if harden_db.texture("Picture/webp_as_png.png") == null:
		failures.append("magic-byte sniffing must decode WebP bytes inside a .png file")
	if not harden_db.resolve("Picture/word_effect_test").to_lower().ends_with("hword/word_effect_test.png"):
		failures.append("word_effect hword/ alias must probe texture extensions")
	if not harden_db.resolve("shared", "texture").to_lower().ends_with("shared.png"):
		failures.append("texture resolution must prefer image basenames over audio basenames")
	if not harden_db.resolve("shared", "audio").to_lower().ends_with("shared.wav"):
		failures.append("audio resolution must prefer audio basenames over image basenames")
	var thumb_dir := base.path_join("save_thumbs")
	DirAccess.make_dir_recursive_absolute(thumb_dir)
	img_a.save_png(thumb_dir.path_join("save1.jpg"))
	img_a.save_png(thumb_dir.path_join("SaveData03.jpg"))
	harden_db.set_save_dir(thumb_dir)
	if harden_db.resolve("../save/save1.jpg", "texture").is_empty():
		failures.append("../save/ relative thumbnail path must resolve against save_dir")
	if harden_db.resolve("Save/savedata03.jpg", "texture").is_empty() or harden_db.resolve("Save/SaveData03.jpg", "texture").is_empty():
		failures.append("Save/ thumbnail lookup must resolve mixed-case filenames case-insensitively")
	if harden_db.texture("../save/save1.jpg") == null:
		failures.append("../save/ relative thumbnail texture must decode")
	var bytes_before_inv := harden_db.used_bytes
	harden_db.invalidate_path("Save/save1.jpg")
	if harden_db.has_cached("Save/save1.jpg", "texture") or harden_db.used_bytes >= bytes_before_inv:
		failures.append("invalidate_path must evict Save/save1.jpg texture and subtract used_bytes")
	_test_save_thumbnail_prefetch(harden_dir, thumb_dir, failures)
	_test_bounded_thumbnail_decoding(harden_dir, failures)
	_test_save_thumbnail_retry_and_epoch(harden_dir, thumb_dir, failures)
	# Texture and audio caches use disjoint prefixes so the same logical basename never collides.
	var shared_tex := harden_db.texture("shared")
	var shared_aud := harden_db.audio("shared")
	if shared_tex == null or shared_aud == null:
		failures.append("shared basename must load both texture and audio without cache key collision")
	if harden_db.texture("shared") != shared_tex or harden_db.audio("shared") != shared_aud:
		failures.append("texture and audio caches must stay independent for identical logical keys")
	# Corrupt files record into miss_paths on decode failure, and clear() empties miss_paths.
	var bad_png := FileAccess.open(harden_dir.path_join("Picture/corrupt.png"), FileAccess.WRITE)
	if bad_png != null:
		bad_png.store_buffer(PackedByteArray([1, 2, 3, 4]))
		bad_png.close()
	var corrupt_db := AssetDB.new(harden_dir)
	if corrupt_db.texture("Picture/corrupt.png") != null:
		failures.append("corrupt png must fail decoding")
	if not corrupt_db.miss_paths.has("picture/corrupt.png"):
		failures.append("decode failure must record into miss_paths")
	corrupt_db.clear()
	if not corrupt_db.miss_paths.is_empty():
		failures.append("clear() must also clear miss_paths")

	# 7. Platform MemoryPolicy, background trim, and low-memory eviction.
	var desktop_policy := AssetDB.platform_memory_policy(false, false, false)
	var android_policy := AssetDB.platform_memory_policy(true, false, true)
	var ios_policy := AssetDB.platform_memory_policy(false, true, true)
	if desktop_policy.budget_bytes != AssetDB.DEFAULT_BUDGET_BYTES or not is_equal_approx(desktop_policy.background_trim_ratio, 1.0) or not desktop_policy.hd_enabled or desktop_policy.long_audio_budget_bytes != AssetDB.DEFAULT_LONG_AUDIO_BUDGET_BYTES:
		failures.append("desktop MemoryPolicy must use 256 MiB, ratio 1.0, hd_enabled=true, 32 MiB long audio")
	if android_policy.budget_bytes != AssetDB.ANDROID_BUDGET_BYTES or not is_equal_approx(android_policy.background_trim_ratio, 0.25) or android_policy.hd_enabled or android_policy.long_audio_budget_bytes != 12 * 1024 * 1024:
		failures.append("Android MemoryPolicy must use 64 MiB, ratio 0.25, hd_enabled=false, 12 MiB long audio")
	if ios_policy.budget_bytes != AssetDB.IOS_BUDGET_BYTES or not is_equal_approx(ios_policy.background_trim_ratio, 0.0) or ios_policy.hd_enabled or ios_policy.long_audio_budget_bytes != AssetDB.IOS_LONG_AUDIO_BUDGET_BYTES:
		failures.append("iOS MemoryPolicy must use 64 MiB, ratio 0.0, hd_enabled=false, 12 MiB long audio")
	_test_stable_cache_budgets(base, failures)

	var desktop_db := AssetDB.new(base, AssetDB.MemoryPolicy.new("desktop", 16384, 1.0, true))
	for i in 4:
		desktop_db.texture("probe_%d.png" % i)
	var desktop_used_before := desktop_db.used_bytes
	if desktop_db.on_app_paused() != 0 or desktop_db.evictions != 0 or desktop_db.background_trims != 0 or desktop_db.used_bytes != desktop_used_before:
		failures.append("desktop on_app_paused must perform 0 evictions and keep cache intact")

	var android_db := AssetDB.new(base, AssetDB.MemoryPolicy.new("android", 16384, 0.25, false))
	var live_tex: Texture2D = null
	for i in 4:
		var t := android_db.texture("probe_%d.png" % i)
		if i == 1:
			live_tex = t
	# Touch probe_0 so it becomes MRU and survives the 25% background trim (4096 bytes = 1 texture).
	android_db.texture("probe_0.png")
	var paused_evicted := android_db.on_app_paused()
	if paused_evicted != 3 or android_db.used_bytes > 4096 or android_db.background_trims != 1 or android_db.evictions != 3:
		failures.append("mobile on_app_paused must trim to <=25%% budget and increment background_trims (evicted=%d used=%d trims=%d evictions=%d)" % [paused_evicted, android_db.used_bytes, android_db.background_trims, android_db.evictions])
	if not android_db.has_cached("probe_0.png", "texture") or android_db.has_cached("probe_1.png", "texture"):
		failures.append("mobile on_app_paused must evict LRU entries first and retain MRU entry")
	if android_db.on_app_paused() != 0 or android_db.background_trims != 1:
		failures.append("mobile on_app_paused at/below target must not increment background_trims again")

	var ios_db := AssetDB.new(base, AssetDB.MemoryPolicy.new("ios", 16384, 0.0, false))
	var ios_live_tex: Texture2D = null
	for i in 4:
		var t := ios_db.texture("probe_%d.png" % i)
		if i == 0:
			ios_live_tex = t
	var ios_evicted := ios_db.on_app_paused()
	if ios_evicted != 4 or ios_db.used_bytes != 0 or ios_db.background_trims != 1:
		failures.append("iOS on_app_paused must trim cache to 0 bytes and increment background_trims (evicted=%d used=%d trims=%d)" % [ios_evicted, ios_db.used_bytes, ios_db.background_trims])
	if ios_live_tex == null or not is_instance_valid(ios_live_tex) or ios_live_tex.get_width() != 32:
		failures.append("iOS on_app_paused must keep externally referenced Texture2D valid via RefCounted")

	var live_rect := TextureRect.new()
	live_rect.texture = live_tex
	var live_audio := android_db.audio("probe.wav")
	var low_mem_evicted := android_db.on_low_memory()
	if low_mem_evicted < 1 or android_db.used_bytes != 0 or android_db.has_cached("probe_0.png", "texture") or android_db.has_cached("probe.wav", "audio"):
		failures.append("on_low_memory must trim cache down to 0 bytes (evicted=%d used=%d)" % [low_mem_evicted, android_db.used_bytes])
	if live_tex == null or not is_instance_valid(live_tex) or live_tex.get_width() != 32 or live_rect.texture != live_tex:
		failures.append("on_low_memory must keep externally referenced Texture2D valid via RefCounted")
	if live_audio == null or not is_instance_valid(live_audio):
		failures.append("on_low_memory must keep externally referenced AudioStream valid via RefCounted")
	live_rect.free()

	var stats: Dictionary = android_db.memory_stats()
	if str(stats.get("platform", "")) != "android" or int(stats.get("used_bytes", -1)) != 0 or int(stats.get("budget_bytes", -1)) != 16384 or int(stats.get("background_trims", -1)) != 1 or int(stats.get("evictions", -1)) != android_db.evictions:
		failures.append("memory_stats must expose accurate platform/used/budget/evictions/background_trims: %s" % str(stats))

	# 7b. Low-memory preload circuit breaker suspends background prefetch for 60s and counts pressure events.
	var cb_db := AssetDB.new(base, AssetDB.MemoryPolicy.new("android", 16384, 0.25, false))
	cb_db._now_msec_override = 10_000
	if cb_db.low_memory_count != 0 or cb_db.is_preload_suspended() or not cb_db.can_accept_prefetch():
		failures.append("fresh AssetDB must start with low_memory_count=0 and preload enabled")
	cb_db.texture("probe_0.png")
	cb_db.on_low_memory()
	if cb_db.low_memory_count != 1 or not cb_db.is_preload_suspended() or cb_db.can_accept_prefetch():
		failures.append("on_low_memory must increment low_memory_count and suspend prefetch circuit breaker")
	cb_db.prefetch_texture_async("probe_1.png")
	cb_db.drain_prefetch_tasks()
	if cb_db.pending_prefetch_count() != 0:
		failures.append("prefetch_texture_async must short-circuit while low-memory circuit breaker is open")
	var cb_stats := cb_db.memory_stats()
	if int(cb_stats.get("low_memory_count", 0)) != 1 or not bool(cb_stats.get("preload_suspended", false)):
		failures.append("memory_stats must expose low_memory_count=1 and preload_suspended=true")
	cb_db._now_msec_override = 10_000 + AssetDB.LOW_MEMORY_PRELOAD_COOLDOWN_MSEC
	if cb_db.is_preload_suspended() or not cb_db.can_accept_prefetch():
		failures.append("low-memory circuit breaker must re-enable prefetch after cooldown expires")

	# 8. set_memory_policy syncs hd_enabled and enforces budget immediately; static decode & shared pak reuse.
	var policy_db := AssetDB.new(base, AssetDB.MemoryPolicy.new("desktop", 16384, 1.0, true))
	policy_db.set_memory_policy(AssetDB.MemoryPolicy.new("android", 16384, 0.25, false))
	if policy_db.hd_enabled:
		failures.append("set_memory_policy must sync hd_enabled")
	for i in 4:
		policy_db.texture("probe_%d.png" % i)
	policy_db.texture("probe_0.png")  # promote probe_0 to MRU so probe_1 is LRU
	policy_db.set_memory_policy(AssetDB.MemoryPolicy.new("android", 4096, 0.25, false))
	if policy_db.used_bytes > 4096 or not policy_db.has_cached("probe_0.png", "texture") or policy_db.has_cached("probe_1.png", "texture"):
		failures.append("set_memory_policy must evict LRU entries down to new budget")
	var static_png := Image.create(2, 2, false, Image.FORMAT_RGBA8).save_png_to_buffer()
	if AssetDB.decode_image_texture(static_png, "png") == null:
		failures.append("AssetDB.decode_image_texture must decode PNG bytes statically")
	var shared_a := AssetDB.acquire_shared_media_pak(pack_path)
	var shared_b := AssetDB.acquire_shared_media_pak(pack_path)
	if shared_a == null or shared_a != shared_b or AssetDB.get_shared_media_pak(pack_path) != shared_a:
		failures.append("acquire_shared_media_pak must reuse the open MediaPakReader for the same path")
	var injected_db := AssetDB.new(base, null, shared_a, pack_path)
	if not injected_db.is_media_pack_open() or injected_db.media_pak != shared_a:
		failures.append("AssetDB must reuse an injected shared MediaPakReader")
	AssetDB.release_shared_media_pak(pack_path)

	# 9. Pixel-format byte accounting (L8 = 1 byte/px vs RGBA8 = 4 bytes/px).
	var fmt_dir := base.path_join("fmt_probe")
	DirAccess.make_dir_recursive_absolute(fmt_dir)
	var l8_img := Image.create(16, 16, false, Image.FORMAT_L8)
	l8_img.fill(Color(0.5, 0.5, 0.5, 1.0))
	l8_img.save_png(fmt_dir.path_join("gray_16.png"))
	var rgba8_img := Image.create(16, 16, false, Image.FORMAT_RGBA8)
	rgba8_img.fill(Color(0.5, 0.5, 0.5, 1.0))
	rgba8_img.save_png(fmt_dir.path_join("rgba_16.png"))
	if AssetDB._image_byte_size(l8_img) != 16 * 16 or AssetDB._image_byte_size(rgba8_img) != 16 * 16 * 4:
		failures.append("_image_byte_size must account L8 at 1 B/px and RGBA8 at 4 B/px")
	var l8_db := AssetDB.new(fmt_dir)
	var rgba8_db := AssetDB.new(fmt_dir)
	if l8_db.texture("gray_16.png") == null or rgba8_db.texture("rgba_16.png") == null:
		failures.append("pixel-format probe textures should load")
	elif l8_db.used_bytes != 16 * 16 or l8_db.used_bytes >= rgba8_db.used_bytes:
		failures.append("L8 texture used_bytes (%d) must equal w*h (%d) and stay below RGBA8 (%d)" % [l8_db.used_bytes, 16 * 16, rgba8_db.used_bytes])

	# 10. Long-audio 2-slot MRU cache isolates BGM/BGS from texture byte budget, and on_low_memory clears both.
	var bgm_dir := base.path_join("bgm_probe")
	DirAccess.make_dir_recursive_absolute(bgm_dir.path_join("BGM"))
	DirAccess.make_dir_recursive_absolute(bgm_dir.path_join("DLC_data"))
	DirAccess.make_dir_recursive_absolute(bgm_dir.path_join("Picture"))
	var pic_img := Image.create(32, 32, false, Image.FORMAT_RGBA8)
	pic_img.fill(Color.WHITE)
	pic_img.save_png(bgm_dir.path_join("Picture/keep.png"))
	for i in range(1, 4):
		_write_silence_wav(bgm_dir.path_join("BGM/bgm_%d.wav" % i), 16)
	_write_silence_wav(bgm_dir.path_join("DLC_data/bgm_dlc.wav"), 16)
	_test_shared_decode_limits(bgm_dir, failures)
	_test_texture_job_ownership(bgm_dir, failures)
	var bgm_only_db := AssetDB.new(bgm_dir, AssetDB.MemoryPolicy.new("ios", 4096, 0.0, false))
	if bgm_only_db.audio("BGM/bgm_1.wav") == null or bgm_only_db.audio("BGM/bgm_2.wav") == null or bgm_only_db.audio("BGM/bgm_3.wav") == null:
		failures.append("BGM wav files should decode")
	elif bgm_only_db.used_bytes != 0:
		failures.append("BGM/BGS tracks must not add to main cache used_bytes (got %d)" % bgm_only_db.used_bytes)
	if bgm_only_db.has_cached("BGM/bgm_1.wav", "audio") or not bgm_only_db.has_cached("BGM/bgm_2.wav", "audio") or not bgm_only_db.has_cached("BGM/bgm_3.wav", "audio"):
		failures.append("2-slot long audio cache must evict oldest entry and keep latest 2")
	if bgm_only_db.long_audio_used_bytes <= 0:
		failures.append("long_audio_used_bytes must track cached BGM/BGS byte footprint")
	if not AssetDB._is_long_audio_key("DLC_data/bgm_dlc.wav") or bgm_only_db.audio("DLC_data/bgm_dlc.wav") == null:
		failures.append("DLC_data/bgm* must be classified as long audio and decode")
	elif bgm_only_db.used_bytes != 0 or not bgm_only_db.has_cached("DLC_data/bgm_dlc.wav", "audio"):
		failures.append("DLC_data/bgm* must enter _long_audio_cache without adding to main cache used_bytes")

	var bounded_bgm_db := AssetDB.new(bgm_dir, AssetDB.MemoryPolicy.new("desktop", 4096, 1.0, false, 100))
	if bounded_bgm_db.audio("BGM/bgm_1.wav") == null or bounded_bgm_db.audio("BGM/bgm_2.wav") == null:
		failures.append("bounded long audio wav files should decode")
	if bounded_bgm_db.used_bytes != 0 or bounded_bgm_db.long_audio_used_bytes > 100 or bounded_bgm_db._long_audio_cache.size() != 1:
		failures.append("long audio cache must enforce independent byte cap without affecting used_bytes (used=%d long_used=%d entries=%d)" % [
			bounded_bgm_db.used_bytes, bounded_bgm_db.long_audio_used_bytes, bounded_bgm_db._long_audio_cache.size()
		])
	if bounded_bgm_db.has_cached("BGM/bgm_1.wav", "audio") or not bounded_bgm_db.has_cached("BGM/bgm_2.wav", "audio"):
		failures.append("long audio byte cap must evict oldest long audio entry and keep latest fitting entry")

	var mix_db := AssetDB.new(bgm_dir, AssetDB.MemoryPolicy.new("ios", 4096, 0.0, false))
	if mix_db.texture("Picture/keep.png") == null:
		failures.append("Picture/keep.png should load")
	var tex_bytes_before_bgm := mix_db.used_bytes
	for i in range(1, 4):
		mix_db.audio("BGM/bgm_%d.wav" % i)
	if not mix_db.has_cached("Picture/keep.png", "texture") or mix_db.used_bytes != tex_bytes_before_bgm:
		failures.append("loading 3 BGM tracks must not evict pre-cached textures or change used_bytes")
	var cleared_total := mix_db.on_low_memory()
	if cleared_total != 3 or mix_db.used_bytes != 0 or mix_db.long_audio_used_bytes != 0 or mix_db.has_cached("Picture/keep.png", "texture") or mix_db.has_cached("BGM/bgm_2.wav", "audio") or mix_db.has_cached("BGM/bgm_3.wav", "audio"):
		failures.append("on_low_memory must clear both _cache and _long_audio_cache (evicted=%d used=%d)" % [cleared_total, mix_db.used_bytes])

	# 11. on_app_paused across all platforms and on_low_memory invoke media_pak.TrimBufferPool()
	#     and clear idle _long_audio_cache without counting pool/long-audio reclaim as desktop/mobile evictions.
	var trim_pak := _StubTrimMediaPak.new()
	var trim_db := AssetDB.new(bgm_dir, AssetDB.MemoryPolicy.new("ios", 4096, 0.0, false), trim_pak)
	trim_db.on_app_paused()
	if trim_pak.trim_calls != 1:
		failures.append("iOS on_app_paused must invoke media_pak.TrimBufferPool() (calls=%d)" % trim_pak.trim_calls)
	trim_db.on_low_memory()
	if trim_pak.trim_calls != 2:
		failures.append("on_low_memory must invoke media_pak.TrimBufferPool() (calls=%d)" % trim_pak.trim_calls)

	var desk_trim_pak := _StubTrimMediaPak.new()
	var desk_trim_db := AssetDB.new(bgm_dir, AssetDB.MemoryPolicy.new("desktop", 16384, 1.0, false), desk_trim_pak)
	desk_trim_db.texture("Picture/keep.png")
	desk_trim_db.audio("BGM/bgm_1.wav")
	var desk_used_before := desk_trim_db.used_bytes
	var desk_pause_ret := desk_trim_db.on_app_paused()
	if desk_pause_ret != 0 or desk_trim_db.evictions != 0 or desk_trim_db.background_trims != 0 or desk_trim_db.used_bytes != desk_used_before:
		failures.append("desktop on_app_paused must return 0, keep evictions=0, and preserve textures (ret=%d ev=%d trims=%d)" % [
			desk_pause_ret, desk_trim_db.evictions, desk_trim_db.background_trims
		])
	if desk_trim_pak.trim_calls != 1 or desk_trim_db.has_cached("BGM/bgm_1.wav", "audio") or desk_trim_db.long_audio_used_bytes != 0:
		failures.append("desktop on_app_paused must trim buffer pools and clear idle long audio cache (trim_calls=%d long_used=%d)" % [
			desk_trim_pak.trim_calls, desk_trim_db.long_audio_used_bytes
		])

	var and_trim_pak := _StubTrimMediaPak.new()
	var and_trim_db := AssetDB.new(bgm_dir, AssetDB.MemoryPolicy.new("android", 16384, 0.25, false), and_trim_pak)
	and_trim_db.texture("Picture/keep.png")
	and_trim_db.audio("BGM/bgm_1.wav")
	var and_pause_ret := and_trim_db.on_app_paused()
	if and_trim_pak.trim_calls != 1 or and_trim_db.has_cached("BGM/bgm_1.wav", "audio") or and_pause_ret != 0 or and_trim_db.evictions != 0:
		failures.append("Android on_app_paused must trim buffer pools and clear long audio without counting them as cache evictions (calls=%d ret=%d ev=%d)" % [
			and_trim_pak.trim_calls, and_pause_ret, and_trim_db.evictions
		])

	# 11b. Empty _hd_entries short-circuits _hd_entry() before calling ModVfsBridge.ResolveTextureKey().
	var mod_probe := _StubModProbe.new()
	var hd_short_db := AssetDB.new(bgm_dir, AssetDB.MemoryPolicy.new("desktop", 16384, 1.0, true))
	hd_short_db.mod_vfs = mod_probe
	if not is_equal_approx(hd_short_db.hd_scale("Picture/keep.png"), 1.0) or not hd_short_db.hd_path("Picture/keep.png").is_empty():
		failures.append("empty HD table must report hd_scale=1.0 and empty hd_path")
	if mod_probe.resolve_tex_calls != 0:
		failures.append("_hd_entry() must short-circuit when _hd_entries is empty without calling ResolveTextureKey (calls=%d)" % mod_probe.resolve_tex_calls)

	# 12. AssetDB decodes WOLFDLT2 Mode 1 deltas via MediaPakReader, rejects bad base_crc32,
	#     and clears cached base images on on_low_memory().
	var delta_pack_path := ProjectSettings.globalize_path("res://tests/fixtures/media_pack_delta_tiny.pak")
	OS.set_environment("LWsmf_MEDIA_PAK", delta_pack_path)
	var delta_db := AssetDB.new(base)
	OS.set_environment("LWsmf_MEDIA_PAK", "")
	if not delta_db.is_media_pack_open():
		failures.append("AssetDB should open media_pack_delta_tiny.pak")
	else:
		var delta_tex := delta_db.texture("Picture/variant.png")
		if delta_tex == null:
			failures.append("AssetDB should decode WOLFDLT2 delta texture Picture/variant.png")
		else:
			var recon_img: Image = delta_tex.get_image()
			var bg_px := recon_img.get_pixel(0, 0)
			var fg_px := recon_img.get_pixel(5, 6)
			if not is_equal_approx(bg_px.r, 30.0 / 255.0) or not is_equal_approx(bg_px.g, 60.0 / 255.0) or not is_equal_approx(bg_px.b, 90.0 / 255.0):
				failures.append("WOLFDLT2 base pixel mismatch at (0,0): %s" % str(bg_px))
			if not is_equal_approx(fg_px.r, 200.0 / 255.0) or not is_equal_approx(fg_px.g, 120.0 / 255.0) or not is_equal_approx(fg_px.b, 40.0 / 255.0):
				failures.append("WOLFDLT2 patch pixel mismatch at (5,6): %s" % str(fg_px))
		if delta_db.texture("Picture/bad_crc.png") != null:
			failures.append("AssetDB must reject WOLFDLT2 entry with mismatched base_crc32")
		elif not delta_db.miss_paths.has("picture/bad_crc.png"):
			failures.append("AssetDB must record rejected WOLFDLT2 bad_crc.png into miss_paths")
		delta_db.on_low_memory()

	# 13. ModVfs + AssetDB integration: WOLFDLT2 coexistence, HD pack bypass, cross-ext .zip override,
	#     AppPaths.mods_dir isolation, and non-CJK Mod font acceptance in UiSkin.
	_test_mod_vfs_and_font_integration(base, delta_pack_path, failures)

	# 14. Async texture pre-decoding (WorkerThreadPool), cache hit commit, 85% budget cap, and low-memory clear.
	var pre_dir := base.path_join("prefetch_probe")
	DirAccess.make_dir_recursive_absolute(pre_dir.path_join("Picture"))
	for pre_name in ["p1.png", "p2.png", "p3.png"]:
		var pimg := Image.create(16, 16, false, Image.FORMAT_RGBA8)
		pimg.fill(Color(0.25, 0.5, 0.75, 1.0))
		pimg.save_png(pre_dir.path_join("Picture").path_join(pre_name))
	var pre_db := AssetDB.new(pre_dir, AssetDB.MemoryPolicy.new("desktop", 16 * 1024 * 1024, 1.0, false))
	_test_adjacent_lookahead(pre_dir, failures)
	pre_db.prefetch_texture_async("Picture/p1.png")
	pre_db.drain_prefetch_tasks()
	if not pre_db.has_pending_prefetch("Picture/p1.png") or pre_db.pending_prefetch_count() != 1:
		failures.append("prefetch_texture_async must queue decoded Image into pending buffer")
	var pre_tex := pre_db.texture("Picture/p1.png")
	if pre_tex == null or pre_db.prefetch_hits != 1 or pre_db.pending_prefetch_count() != 0:
		failures.append("texture() must consume pending prefetched Image into ImageTexture (hits=%d pending=%d)" % [pre_db.prefetch_hits, pre_db.pending_prefetch_count()])
	pre_db.prefetch_texture_async("Picture/p2.png")
	pre_db.drain_prefetch_tasks()
	if pre_db.pending_prefetch_count() != 1:
		failures.append("second prefetch_texture_async must populate pending queue")
	pre_db.on_low_memory()
	if pre_db.pending_prefetch_count() != 0 or not pre_db._prefetch_task_ids.is_empty():
		failures.append("on_low_memory must clear pending prefetched Images and drain in-flight prefetch tasks")
	pre_db.prefetch_texture_async("Picture/p2.png")
	pre_db.on_low_memory()
	if pre_db.pending_prefetch_count() != 0 or not pre_db._prefetch_task_ids.is_empty():
		failures.append("on_low_memory must cancel/drain an in-flight prefetch before trimming")
	pre_db.prefetch_texture_async("Picture/p3.png")
	pre_db.drain_prefetch_tasks()
	pre_db.on_app_paused()
	if pre_db.pending_prefetch_count() != 0 or not pre_db._prefetch_task_ids.is_empty():
		failures.append("on_app_paused must clear pending prefetched Images and drain tasks even on desktop")
	# Budget >= 85% skips async prefetch.
	var tight_db := AssetDB.new(pre_dir, AssetDB.MemoryPolicy.new("ios", 1024, 0.0, false))
	tight_db.used_bytes = 900
	tight_db.prefetch_texture_async("Picture/p1.png")
	tight_db.drain_prefetch_tasks()
	if tight_db.pending_prefetch_count() != 0:
		failures.append("prefetch_texture_async must skip when used_bytes >= 85% of budget")

	# A single-key invalidation retires only that key: an unrelated prefetch that
	# is still decoding must survive it.
	var epoch_db := AssetDB.new(pre_dir, AssetDB.MemoryPolicy.new("desktop", 32 * 1024 * 1024, 1.0, false))
	var key_p1 := AssetDB._tex_cache_key("Picture/p1.png")
	var key_p2 := AssetDB._tex_cache_key("Picture/p2.png")
	var shared_epoch_before := epoch_db._prefetch_epoch
	epoch_db.invalidate("Picture/p1.png")
	if epoch_db._prefetch_epoch != shared_epoch_before:
		failures.append("single-key invalidate must not bump the shared prefetch epoch")
	if int(epoch_db._prefetch_key_epochs.get(key_p1, 0)) <= 0:
		failures.append("single-key invalidate must record an epoch for the invalidated texture")
	if epoch_db._prefetch_key_epochs.has(key_p2):
		failures.append("single-key invalidate must not record an epoch for unrelated texture keys")

	var keep_db := AssetDB.new(pre_dir, AssetDB.MemoryPolicy.new("desktop", 32 * 1024 * 1024, 1.0, false))
	keep_db.prefetch_texture_async("Picture/p2.png")
	keep_db.invalidate("Picture/p1.png")
	keep_db.drain_prefetch_tasks()
	if not keep_db.has_pending_prefetch("Picture/p2.png"):
		failures.append("single-key invalidate must not discard an unrelated in-flight prefetch")
	if not keep_db.can_accept_prefetch():
		failures.append("can_accept_prefetch must be true under budget and pending cap")
	var committed_count := keep_db.commit_ready_prefetches(4)
	if committed_count != 1 or not keep_db.has_cached("Picture/p2.png", "texture") or keep_db.pending_prefetch_count() != 0:
		failures.append("commit_ready_prefetches must promote pending decoded images into texture cache (committed=%d cached=%s pending=%d)" % [
			committed_count, str(keep_db.has_cached("Picture/p2.png", "texture")), keep_db.pending_prefetch_count()
		])

	var drop_db := AssetDB.new(pre_dir, AssetDB.MemoryPolicy.new("desktop", 32 * 1024 * 1024, 1.0, false))
	drop_db.prefetch_texture_async("Picture/p2.png")
	drop_db.invalidate("Picture/p2.png")
	drop_db.drain_prefetch_tasks()
	if drop_db.has_pending_prefetch("Picture/p2.png"):
		failures.append("single-key invalidate must discard the prefetch of the invalidated texture")

	# 14b. A1/A2/A3: set_mod_vfs() & PREDELETE drain inflight prefetches cleanly; has_texture_candidate()
	# avoids miss pollution; large_texture_loaded fires once for >= 4 MiB textures.
	var drain_db := AssetDB.new(pre_dir, AssetDB.MemoryPolicy.new("desktop", 32 * 1024 * 1024, 1.0, false))
	if drain_db.has_texture_candidate("Picture/does_not_exist_probe.png"):
		failures.append("has_texture_candidate must return false for absent paths")
	drain_db.prefetch_texture_async("Picture/does_not_exist_probe.png")
	if not drain_db.miss_paths.is_empty():
		failures.append("prefetch_texture_async on absent candidate must not pollute miss_paths")
	drain_db.prefetch_texture_async("Picture/p1.png")
	drain_db.prefetch_texture_async("Picture/p2.png")
	drain_db.set_mod_vfs(null)
	if not drain_db._prefetch_task_ids.is_empty() or drain_db.pending_prefetch_count() != 0:
		failures.append("set_mod_vfs must drain inflight prefetch tasks and clear pending queue before swap")
	drain_db.prefetch_texture_async("Picture/p3.png")
	drain_db.notification(Object.NOTIFICATION_PREDELETE)
	if not drain_db._prefetch_task_ids.is_empty():
		failures.append("NOTIFICATION_PREDELETE must drain inflight prefetch tasks before closing packs")

	var big_dir := base.path_join("large_tex_probe")
	DirAccess.make_dir_recursive_absolute(big_dir.path_join("cg"))
	var big_img := Image.create(1024, 1024, false, Image.FORMAT_RGBA8) # 4 MiB decoded
	big_img.fill(Color(0.2, 0.3, 0.4, 1.0))
	big_img.save_png(big_dir.path_join("cg/big_4m.png"))
	var big_db := AssetDB.new(big_dir, AssetDB.MemoryPolicy.new("desktop", 32 * 1024 * 1024, 1.0, false))
	var big_events: Array[Dictionary] = []
	big_db.large_texture_loaded.connect(func(lpath: String, nbytes: int, dims: Vector2i) -> void:
		big_events.append({"path": lpath, "bytes": nbytes, "dims": dims})
	)
	if big_db.texture("cg/big_4m.png") == null or big_events.size() != 1 \
			or int(big_events[0].get("bytes", 0)) < AssetDB.LARGE_TEXTURE_SIGNAL_BYTES:
		failures.append("large_texture_loaded signal must fire for >=4 MiB decoded textures (events=%s)" % str(big_events))
	big_db.invalidate("cg/big_4m.png")
	big_db.texture("cg/big_4m.png")
	if big_events.size() != 1:
		failures.append("large_texture_loaded must fire at most once per unique normalized path per cache epoch")

	# 15. Mod corrupt image/audio/font circuit-breaker falls back seamlessly to retail assets and fires signal once.
	var retail_fb_dir := base.path_join("mod_fb_retail")
	DirAccess.make_dir_recursive_absolute(retail_fb_dir.path_join("Picture"))
	DirAccess.make_dir_recursive_absolute(retail_fb_dir.path_join("Sound"))
	var fb_img := Image.create(8, 8, false, Image.FORMAT_RGBA8)
	fb_img.fill(Color(0.2, 0.8, 0.4, 1.0))
	fb_img.save_png(retail_fb_dir.path_join("Picture/fb_sprite.png"))
	_write_silence_wav(retail_fb_dir.path_join("Sound/fb_se.wav"), 128)
	var bad_mods_dir := base.path_join("mod_fb_mods")
	var bad_mod_root := bad_mods_dir.path_join("BrokenMod")
	DirAccess.make_dir_recursive_absolute(bad_mod_root.path_join("Picture"))
	DirAccess.make_dir_recursive_absolute(bad_mod_root.path_join("Sound"))
	var mod_bad_png := FileAccess.open(bad_mod_root.path_join("Picture/fb_sprite.png"), FileAccess.WRITE)
	if mod_bad_png != null:
		mod_bad_png.store_string("NOT_A_VALID_PNG_PAYLOAD")
		mod_bad_png.close()
	var mod_bad_wav := FileAccess.open(bad_mod_root.path_join("Sound/fb_se.wav"), FileAccess.WRITE)
	if mod_bad_wav != null:
		mod_bad_wav.store_string("NOT_A_VALID_WAV_PAYLOAD")
		mod_bad_wav.close()
	var mod_bad_ttf := FileAccess.open(bad_mod_root.path_join("broken_mod_font.ttf"), FileAccess.WRITE)
	if mod_bad_ttf != null:
		mod_bad_ttf.store_string("NOT_A_VALID_TTF_PAYLOAD")
		mod_bad_ttf.close()
	var bad_vfs := ModVfsBridge.new()
	bad_vfs.MountFromModsDir(bad_mods_dir, false)
	var fb_db := AssetDB.new(retail_fb_dir, AssetDB.MemoryPolicy.new("desktop", 16 * 1024 * 1024, 1.0, false))
	var fb_events: Array[Dictionary] = []
	fb_db.mod_asset_fallback.connect(func(mod_name: String, logical_path: String, kind: String) -> void:
		fb_events.append({"mod": mod_name, "path": logical_path, "kind": kind})
	)
	fb_db.set_mod_vfs(bad_vfs)
	var fb_tex_1 := fb_db.texture("Picture/fb_sprite.png")
	fb_db.invalidate("Picture/fb_sprite.png")
	var fb_tex_2 := fb_db.texture("Picture/fb_sprite.png")
	if fb_tex_1 == null or fb_tex_2 == null:
		failures.append("corrupt Mod texture must seamlessly fall back to retail texture")
	var fb_aud_1 := fb_db.audio("Sound/fb_se.wav")
	fb_db.invalidate("Sound/fb_se.wav")
	var fb_aud_2 := fb_db.audio("Sound/fb_se.wav")
	if fb_aud_1 == null or fb_aud_2 == null:
		failures.append("corrupt Mod audio must seamlessly fall back to retail audio")
	if fb_events.size() != 2 or fb_db.faulted_mod_asset_count() != 2:
		failures.append("mod_asset_fallback circuit breaker must fire exactly once per broken asset (events=%d faulted=%d)" % [fb_events.size(), fb_db.faulted_mod_asset_count()])
	UiSkin.set_mod_vfs(bad_vfs)
	var fb_font := UiSkin.font()
	if fb_font == null or UiSkin.faulted_mod_fonts().is_empty():
		failures.append("corrupt Mod font must fall back to retail/system font and record faulted_mod_fonts")
	UiSkin.set_mod_vfs(null)
	bad_vfs.Close()

	# 16. B4.4: DisplayAndHotkeyPrefs strict numeric/is_finite validation; UiSkin full SHA-256 & rebuild;
	#     AssetDB _pending_images counted toward unified memory budget.
	var prefs := DisplayAndHotkeyPrefs.new()
	var bad_cfg_path := base.path_join("corrupt_display.cfg")
	var bad_cfg := FileAccess.open(bad_cfg_path, FileAccess.WRITE)
	if bad_cfg != null:
		bad_cfg.store_string("[display]\nscale_mode=\"oops\"\nperf_tier=inf\nshow_title_fps=\"yes\"\n[audio]\naudio_bgm_level=\"nan\"\n[gamepad]\ncursor_sensitivity=nan\n")
		bad_cfg.close()
	prefs.load_display_settings(self, null, null, bad_cfg_path, true)
	if not is_finite(prefs.gamepad_cursor_sensitivity) or prefs.gamepad_cursor_sensitivity < 0.5 or prefs.gamepad_cursor_sensitivity > 2.0:
		failures.append("DisplayAndHotkeyPrefs must reject NaN/non-numeric cursor_sensitivity (got %s)" % str(prefs.gamepad_cursor_sensitivity))
	if prefs.scale_mode_idx != 2 or prefs.perf_tier != 0 or prefs.audio_bgm_level != 10:
		failures.append("DisplayAndHotkeyPrefs must safely fall back on invalid cfg types (scale=%d tier=%d bgm=%d)" % [
			prefs.scale_mode_idx, prefs.perf_tier, prefs.audio_bgm_level
		])
	prefs.set_gamepad_prefs(true, NAN)
	if not is_finite(prefs.gamepad_cursor_sensitivity) or not is_equal_approx(prefs.gamepad_cursor_sensitivity, 1.0):
		failures.append("set_gamepad_prefs(NAN) must fall back to 1.0 (got %s)" % str(prefs.gamepad_cursor_sensitivity))

	var bytes_a := PackedByteArray()
	bytes_a.resize(70000)
	bytes_a.fill(0x41)
	var bytes_b := bytes_a.duplicate()
	bytes_b[68000] = 0x42
	if UiSkin._compute_font_fingerprint(bytes_a) == UiSkin._compute_font_fingerprint(bytes_b):
		failures.append("UiSkin._compute_font_fingerprint must hash full file beyond 64 KiB")

	var valid_ttf := _build_minimal_ascii_ttf()
	var cache_dir := ProjectSettings.globalize_path("user://cache/mod_fonts")
	DirAccess.make_dir_recursive_absolute(cache_dir)
	var full_hash := UiSkin._compute_font_fingerprint(valid_ttf)
	var cache_leaf := UiSkin._sanitize_font_cache_leaf("%s_%s_%s" % ["CorruptCacheMod", full_hash, "test.ttf"])
	var corrupt_cache_path := cache_dir.path_join(cache_leaf)
	var corrupt_bytes := PackedByteArray()
	corrupt_bytes.resize(valid_ttf.size())
	corrupt_bytes.fill(0x00)
	var cfh := FileAccess.open(corrupt_cache_path, FileAccess.WRITE)
	if cfh != null:
		cfh.store_buffer(corrupt_bytes)
		cfh.close()
	var cache_mods_dir := base.path_join("mods_cache_rebuild")
	var cache_mod_root := cache_mods_dir.path_join("CorruptCacheMod/Data")
	DirAccess.make_dir_recursive_absolute(cache_mod_root)
	var mff := FileAccess.open(cache_mod_root.path_join("test.ttf"), FileAccess.WRITE)
	if mff != null:
		mff.store_buffer(valid_ttf)
		mff.close()
	var rebuild_vfs := ModVfsBridge.new()
	rebuild_vfs.MountFromModsDir(cache_mods_dir, false)
	UiSkin.set_mod_vfs(rebuild_vfs)
	var rebuilt_out: Array[String] = []
	var rebuilt_font := UiSkin._load_mod_primary_font(true, rebuilt_out)
	if rebuilt_font == null or UiSkin._compute_font_fingerprint(FileAccess.get_file_as_bytes(corrupt_cache_path)) != full_hash:
		failures.append("UiSkin must detect/delete same-size corrupt Mod font cache and rebuild it cleanly")
	UiSkin.set_mod_vfs(null)
	rebuild_vfs.Close()
	DirAccess.remove_absolute(corrupt_cache_path)

	var pend_dir := base.path_join("pending_budget_probe")
	DirAccess.make_dir_recursive_absolute(pend_dir.path_join("Picture"))
	for pname in ["a.png", "b.png"]:
		var pi := Image.create(16, 16, false, Image.FORMAT_RGBA8) # 1024 bytes decoded
		pi.fill(Color(0.5, 0.5, 0.5, 1.0))
		pi.save_png(pend_dir.path_join("Picture").path_join(pname))
	var pend_db := AssetDB.new(pend_dir, AssetDB.MemoryPolicy.new("ios", 1536, 0.0, false))
	pend_db.prefetch_texture_async("Picture/a.png")
	pend_db.drain_prefetch_tasks()
	if pend_db.pending_prefetch_count() != 1 or pend_db._pending_prefetch_bytes() != 1024:
		failures.append("setup: pending_prefetch must hold 1024 bytes (count=%d bytes=%d)" % [pend_db.pending_prefetch_count(), pend_db._pending_prefetch_bytes()])
	# Loading b.png (1024 bytes) pushes used_bytes (1024) + pending (1024) > budget (1536), so pending must be trimmed.
	var loaded_b := pend_db.texture("Picture/b.png")
	if loaded_b == null or pend_db.used_bytes + pend_db._pending_prefetch_bytes() > 1536:
		failures.append("AssetDB unified budget must account for _pending_images (used=%d pending=%d budget=1536)" % [pend_db.used_bytes, pend_db._pending_prefetch_bytes()])

	# 17. Mod TryReadImage single-call 3-state semantics, bridge call reduction, legacy stub fallback,
	#     MountEpoch negative-cache invalidation, and WorkerThreadPool Mod prefetch safety.
	_test_mod_try_read_image_and_epoch_cache(base, failures)

	# 18. Bounded miss caches (1024 cap), duration-based OGG/MP3 byte estimate, LWSMF_* env precedence,
	#     and UiSkin mod_fonts LRU disk cap.
	_test_bounded_miss_and_font_caches(base, pack_path, failures)

	if failures.is_empty():
		print("ASSETDB_TEST_OK")
		return true
	for failure in failures:
		print("ASSETDB_TEST_FAILED: ", failure)
	return false


func _test_stable_cache_budgets(base: String, failures: Array[String]) -> void:
	const MIB := 1024 * 1024
	var db := AssetDB.new(base, AssetDB.platform_memory_policy(true, false, true))
	var live := ImageTexture.create_from_image(Image.create(4, 4, false, Image.FORMAT_RGBA8))
	for key in ["SystemFile/logo.jpg", "SystemFile/logo2.png", "Picture/title01.jpg", "SystemGraphic/TitleGraphic.png"]:
		db._store(AssetDB._tex_cache_key(key), live, 2 * MIB)
	db._store("tex:picture/keep.png", live, 8 * MIB)
	db.release_startup_textures()
	if db.used_bytes != 8 * MIB or not db.has_cached("Picture/keep.png", "texture"):
		failures.append("startup cleanup must release both logos and retired title art only")
	for i in 6:
		db._store("tex:scene%d" % i, live, 8 * MIB)
	if db.trim_for_stable_bedroom() != 1 or db.used_bytes != 48 * MIB or db.budget_bytes != 64 * MIB:
		failures.append("stable bedroom must trim LRU references to 48 MiB without lowering the hard limit")
	if live.get_width() != 4 or db.has_cached("Picture/keep.png", "texture") or not db.has_cached("scene5", "texture"):
		failures.append("the oldest cache reference may retire while live nodes retain their texture")
	db.trim_for_stable_bedroom({121: "scene5"})
	if db.has_cached("scene5", "texture") or db.used_bytes != 40 * MIB:
		failures.append("large hidden slot references must retire even below the soft target")
	db._store("tex:oversized", live, 65 * MIB)
	if db.used_bytes > 64 * MIB or not db.has_cached("scene4", "texture"):
		failures.append("one oversized resource must not exceed the mobile cache limit")
	var desktop := AssetDB.new(base, AssetDB.platform_memory_policy(false, false, false))
	desktop._store("tex:scene", live, 56 * MIB)
	if desktop.trim_for_stable_bedroom() != 0 or desktop.used_bytes != 56 * MIB:
		failures.append("desktop must keep its own cache policy when entering the bedroom")


class _AudioSizeProbe extends RefCounted:
	var reads := 0

	func ReadAudioStream(_path: String) -> AudioStream:
		reads += 1
		return AudioStreamWAV.new()

	func GetEntrySize(_path: String) -> int:
		return 4 * 1024 * 1024


func _test_shared_decode_limits(base: String, failures: Array[String]) -> void:
	var db := AssetDB.new(base, AssetDB.platform_memory_policy(false, true, true))
	var reader := _AudioSizeProbe.new()
	db._run_prefetch_audio_decode("aud:bgm/large.wav", "media", "music", reader, true, db._prefetch_epoch, 0, 1024)
	if reader.reads != 0 or db.has_pending_prefetches():
		failures.append("an entry larger than the available long audio budget must be rejected before decode")
	for i in 3:
		var key := AssetDB._audio_cache_key("BGM/%d.wav" % i)
		db._run_prefetch_audio_decode(key, "media", "music", reader, true, db._prefetch_epoch, 0)
	if db._pending_audio.size() != 2 or db.memory_stats().pending_long_audio_bytes != 8 * 1024 * 1024 \
			or db._pending_prefetch_bytes() != 0 or db.long_audio_used_bytes != 0:
		failures.append("long audio pending bytes must cap at 8 MiB independently of both LRUs")
	if db.audio("BGM/0.wav") == null or db._pending_long_audio_bytes != 4 * 1024 * 1024:
		failures.append("on-demand playback must debit pending long audio exactly once")
	db.invalidate("BGM/1.wav")
	if db._pending_long_audio_bytes != 0 or not db._pending_audio.is_empty():
		failures.append("invalidation must release pending long audio bytes")
	db._run_prefetch_audio_decode("aud:bgm/2.wav", "media", "music", reader, true, db._prefetch_epoch, 0)
	db.commit_ready_prefetches_budgeted(2, 2000)
	if db._pending_long_audio_bytes != 0 or db.long_audio_used_bytes != 8 * 1024 * 1024:
		failures.append("idle audio promotion must move charges between independent budgets")
	db._run_prefetch_audio_decode("aud:bgm/3.wav", "media", "music", reader, true, db._prefetch_epoch, 0)
	db.on_app_paused()
	if db._pending_long_audio_bytes != 0 or db.has_ready_prefetches():
		failures.append("pause must clear pending audio and byte accounting")
	db._inflight_audio_decode = {"a": true, "b": true, "c": true}
	db._inflight_decode["tex:d"] = AssetDB._Prefetch.TextureJob.new()
	if db.can_accept_prefetch():
		failures.append("one image and three audio decoders must saturate the shared pool")
	db.prefetch_texture_async("Picture/keep.png")
	db.prefetch_audio_async("BGM/bgm_1.wav")
	db.drain_prefetch_tasks()
	if db.has_ready_prefetches() or db._inflight_decode.size() + db._inflight_audio_decode.size() != 4:
		failures.append("neither decoder may admit a fifth task")
	db._inflight_audio_decode.erase("a")
	if not db.can_accept_prefetch():
		failures.append("releasing an audio slot must unblock texture dispatch")
	db.prefetch_texture_async("Picture/keep.png")
	db.drain_prefetch_tasks()
	if not db.has_pending_prefetch("Picture/keep.png"):
		failures.append("the fourth shared worker must accept a texture")
	var full := AssetDB.new(base, AssetDB.MemoryPolicy.new("android", 4096, 0.25, false))
	full.texture("Picture/keep.png")
	full.prefetch_audio_async("BGM/bgm_1.wav")
	full.drain_prefetch_tasks()
	if full.used_bytes != 4096 or full._pending_long_audio_bytes <= 0 or full._pending_prefetch_bytes() != 0:
		failures.append("a full texture cache must not consume the long audio pending budget")


func _test_save_thumbnail_prefetch(base: String, directory: String, failures: Array[String]) -> void:
	const LOGICAL := "Save/save1.jpg"
	var path := directory.path_join("save1.jpg")
	var db := AssetDB.new(base)
	db.set_save_dir(directory)
	var image := Image.create(64, 32, false, Image.FORMAT_RGB8)
	image.fill(Color.RED)
	image.save_jpg(path)
	if not db.has_texture_candidate("../save/Save1.jpg") or db.has_texture_candidate("Save/missing.jpg"):
		failures.append("thumbnail candidate probe must use the live save directory")
	db.prefetch_texture_async(LOGICAL)
	db.drain_prefetch_tasks()
	if not db.has_pending_prefetch(LOGICAL) or db.has_cached(LOGICAL) or db._pending_prefetch_bytes() <= 0:
		failures.append("worker must stage decoded thumbnail pixels before any upload")
	var stage := PictureStage.new(db)
	add_child(stage)
	var preview := stage.draw_picture(12502, 0, "../save/save1.jpg", "", [0, 1, 1, 1, 255, 855, 430, 25], 1, 0)
	if not db.has_pending_prefetch(LOGICAL) or db.has_cached(LOGICAL) or preview.size != Vector2.ZERO:
		failures.append("a hover before the frame budget must not force a thumbnail upload")
	if db.commit_ready_prefetches_budgeted(2, 2000) != 1 or not db.has_cached(LOGICAL, "texture"):
		failures.append("frame budget must promote the thumbnail into the shared cache")
	var first := db.texture(LOGICAL)
	if first == null or first != db.texture("../SAVE/save1.jpg") or db.misses != 0 or db.prefetch_hits != 1:
		failures.append("a normalized save preview must reuse the uploaded texture without decoding again")
	if preview.get_child(0).texture != first or stage.picture_rect(12502) != Rect2(847, 470, 16, 8):
		failures.append("budgeted thumbnail arrival must refresh the visible hover card and its hit rect")
	db.invalidate_path(LOGICAL)
	if db.has_cached(LOGICAL) or db.used_bytes != 0 or preview.get_child(0).texture != null or stage.picture_rect(12502).has_area():
		failures.append("invalidating a cached thumbnail must retire the visible texture and its geometry")
	db.prefetch_texture_async(LOGICAL)
	db.drain_prefetch_tasks()
	db.invalidate_path("../save/SAVE1.jpg")
	if db.has_pending_prefetches() or db._pending_prefetch_bytes() != 0 or db.commit_ready_prefetches(2) != 0:
		failures.append("invalidating a pending thumbnail must release its byte charge and prevent upload")
	var key := AssetDB._tex_cache_key(LOGICAL)
	var retired := AssetDB._Prefetch.TextureJob.new()
	retired.started = true
	db._inflight_decode[key] = retired
	db.invalidate_path(LOGICAL)
	if db.has_pending_prefetches():
		failures.append("mid-decode thumbnail must relinquish ownership immediately on invalidation")
	image.fill(Color.BLUE)
	image.save_jpg(path)
	db.prefetch_texture_async(LOGICAL)
	db._run_prefetch_decode(key, LOGICAL, LOGICAL.to_lower(), "thumbnail", path, null, 0, 0, retired, false)
	db.drain_prefetch_tasks()
	if db.commit_ready_prefetches_budgeted(2, 2000) != 1 or db.texture(LOGICAL) == first \
			or preview.get_child(0).texture != db.texture(LOGICAL) or db.texture(LOGICAL).get_image().get_pixel(0, 0).b < 0.9:
		failures.append("a retired mid-decode worker cannot replace or cancel the new thumbnail")
	db.set_thumbnail_writing(LOGICAL, true)
	db.prefetch_texture_async(LOGICAL)
	if db.has_cached(LOGICAL) or db.has_pending_prefetches() or db.has_texture_candidate(LOGICAL):
		failures.append("during an atomic overwrite the previous file must stay unavailable")
	db.set_thumbnail_writing(LOGICAL, false)
	db.prefetch_texture_async(LOGICAL)
	db.invalidate_path(LOGICAL)
	db.drain_prefetch_tasks()
	DirAccess.remove_absolute(path)
	if db.has_ready_prefetches() or db.has_cached(LOGICAL) or db.has_texture_candidate(LOGICAL):
		failures.append("an invalidated worker cannot resurrect a deleted save")
	stage.free()

	for slot in range(1, 6):
		image.save_jpg(directory.path_join("save%d.jpg" % slot))
	var flow := GameImportAndSaveFlowHelper.new()
	var session := GameSessionController.new()
	flow.sync_save_page_thumbnails(true, db, session)
	db.drain_prefetch_tasks()
	if db.pending_prefetch_count() != 4 or db.has_pending_prefetch("Save/save5.jpg"):
		failures.append("page prefetch must stage only its four visible rows")
	flow.sync_save_page_thumbnails(true, db, session)
	var hits := db.prefetch_hits
	flow.sync_save_page_thumbnails(true, db, session)
	if db.pending_prefetch_count() < 2 or db.pending_prefetch_count() >= 4 or db.prefetch_hits != hits:
		failures.append("multiple save UI updates in one frame must share a single two-upload budget")
	flow.sync_save_page_thumbnails(false, db, session)
	if db.has_pending_prefetches() or db._pending_prefetch_bytes() != 0:
		failures.append("leaving the save screen must release unconsumed thumbnail decodes")
	session.free()


func _test_bounded_thumbnail_decoding(base: String, failures: Array[String]) -> void:
	var directory := base.path_join("bounded_save_thumbs")
	DirAccess.make_dir_recursive_absolute(directory)
	var encoded_path := directory.path_join("encoded_limit.jpg")
	var encoded_file := FileAccess.open(encoded_path, FileAccess.WRITE)
	if encoded_file != null:
		var oversized := PackedByteArray()
		oversized.resize(AssetDB._Prefetch.MAX_THUMBNAIL_ENCODED_BYTES + 1)
		encoded_file.store_buffer(oversized)
		encoded_file.close()
	var encoded_db := AssetDB.new(base)
	encoded_db.set_save_dir(directory)
	encoded_db.prefetch_texture_async("../save/encoded_limit.jpg")
	encoded_db.drain_prefetch_tasks()
	if encoded_db.has_pending_prefetches() or encoded_db.texture("../save/encoded_limit.jpg") != null:
		failures.append("save thumbnail worker and direct decode must reject encoded bytes over the cap")

	var pixel_path := directory.path_join("pixel_limit.jpg")
	var large_image := Image.create(1025, 1024, false, Image.FORMAT_RGB8)
	large_image.fill(Color.WHITE)
	large_image.save_jpg(pixel_path)
	var pixel_db := AssetDB.new(base)
	pixel_db.set_save_dir(directory)
	pixel_db.prefetch_texture_async("Save/pixel_limit.jpg")
	pixel_db.drain_prefetch_tasks()
	if pixel_db.has_pending_prefetches() or pixel_db.texture("Save/pixel_limit.jpg") != null:
		failures.append("save thumbnail worker and direct decode must reject pixels over the cap")
	DirAccess.remove_absolute(encoded_path)
	DirAccess.remove_absolute(pixel_path)
	DirAccess.remove_absolute(directory)


func _test_save_thumbnail_retry_and_epoch(base: String, directory: String, failures: Array[String]) -> void:
	var db := AssetDB.new(base)
	db.set_save_dir(directory)
	var session := GameSessionController.new()
	var flow := GameImportAndSaveFlowHelper.new()
	for i in 4:
		db._inflight_decode["tex:busy_%d" % i] = AssetDB._Prefetch.TextureJob.new()
	flow.sync_save_page_thumbnails(true, db, session)
	if flow._thumbnail_queue.size() != 4:
		failures.append("save thumbnail queue must retain visible rows while all workers are busy")
	db._inflight_decode.clear()
	flow.sync_save_page_thumbnails(true, db, session)
	db.drain_prefetch_tasks()
	if flow._thumbnail_queue.size() != 0:
		failures.append("save thumbnail queue must retry after worker capacity returns")

	db._now_msec_override = 0
	db.on_low_memory()
	var suspended_epoch := db._thumbnail_sync_epoch
	flow.sync_save_page_thumbnails(true, db, session)
	if db._thumbnail_sync_epoch != suspended_epoch or flow._thumbnail_prefetch_epoch != suspended_epoch \
			or flow._thumbnail_queue.size() != 4:
		failures.append("save page must rebuild its visible queue while preloading is suspended")
	db.clear_preload_suspension()
	flow.sync_save_page_thumbnails(true, db, session)
	db.drain_prefetch_tasks()

	var pause_epoch := db._thumbnail_sync_epoch
	db.on_app_paused()
	flow.sync_save_page_thumbnails(true, db, session)
	if db._thumbnail_sync_epoch <= pause_epoch or flow._thumbnail_prefetch_epoch != db._thumbnail_sync_epoch:
		failures.append("save page must recover its queue after app pause without a page change")
	db.drain_prefetch_tasks()

	var import_epoch := db._thumbnail_sync_epoch
	var shared_before_import := db._prefetch_epoch
	db.invalidate_path("Save/save1.jpg")
	flow.sync_save_page_thumbnails(true, db, session)
	if db._thumbnail_sync_epoch <= import_epoch or flow._thumbnail_prefetch_epoch != db._thumbnail_sync_epoch \
			or db._prefetch_epoch != shared_before_import:
		failures.append("save thumbnail invalidation must advance thumbnail epoch without cancelling unrelated prefetches")
	flow.sync_save_page_thumbnails(false, db, session)
	db.drain_prefetch_tasks()
	session.free()


func _test_texture_job_ownership(base: String, failures: Array[String]) -> void:
	var bridge := _LegacyModStub.new()
	var logical := "Picture/keep.png"
	bridge.images[logical.to_lower()] = Image.create(8, 8, false, Image.FORMAT_RGBA8)
	var db := AssetDB.new(base, null, null, "", bridge)
	var key := AssetDB._tex_cache_key(logical)
	var queued := AssetDB._Prefetch.TextureJob.new()
	db._inflight_decode[key] = queued
	if db.texture(logical) == null or db._inflight_decode.has(key):
		failures.append("synchronous takeover must retire a queued decode immediately")
	db._run_prefetch_decode(key, logical, logical.to_lower(), "mod", logical, bridge, 0, 0, queued, false)
	if bridge.read_calls != 1 or db.has_ready_prefetches() or db.used_bytes != 256:
		failures.append("a retired worker must neither decode nor publish a second copy")
	for i in 12:
		db.invalidate(logical)
		db.prefetch_texture_async(logical)
		var tex := db.texture(logical)
		db.drain_prefetch_tasks()
		if tex == null or bridge.read_calls != i + 2 or db.has_pending_prefetches() or db._pending_prefetch_bytes() != 0:
			failures.append("competing worker and synchronous draw must share one decode at iteration %d" % i)


func _test_adjacent_lookahead(base: String, failures: Array[String]) -> void:
	var small := Image.create(8, 8, false, Image.FORMAT_RGBA8)
	var large := Image.create(1025, 1024, false, Image.FORMAT_RGBA8)
	for i in 5:
		var image := large if i == 2 else small
		image.save_png(base.path_join("Picture/stand_test%d.png" % i))
	var db := AssetDB.new(base)
	var stage := PictureStage.new(db)
	add_child(stage)
	for i in [0, 1, 2, 3]:
		var opacity := 0 if i == 0 else 255
		stage.draw_picture(121, 0, "Picture/stand_test%d.png" % i, "", [0, 1, 1, 1, opacity, 0, 0, 100, 0])
		db.drain_prefetch_tasks()
		if db.has_pending_prefetch("Picture/stand_test%d.png" % (i + 1)) != (i == 3):
			failures.append("only visible small sources and small adjacent textures qualify for lookahead at %d" % i)
	stage.free()


func _test_bounded_miss_and_font_caches(base: String, pack_path: String, failures: Array[String]) -> void:
	# Miss caches must remain capped at 1024 entries.
	var miss_db := AssetDB.new(base, AssetDB.MemoryPolicy.new("desktop", 16384, 1.0, false))
	var mod_probe := _StubModProbe.new()
	miss_db.mod_vfs = mod_probe
	for i in range(1100):
		var key := "missing_%d" % i
		AssetDB._record_capped_flag(miss_db._logged_misses, key)
		AssetDB._record_capped_flag(miss_db._mod_tex_misses, key)
	if miss_db._logged_misses.size() != AssetDB.MAX_MISS_CACHE_ENTRIES:
		failures.append("_logged_misses must cap at %d (got %d)" % [AssetDB.MAX_MISS_CACHE_ENTRIES, miss_db._logged_misses.size()])
	if miss_db._mod_tex_misses.size() != AssetDB.MAX_MISS_CACHE_ENTRIES:
		failures.append("_mod_tex_misses must cap at %d (got %d)" % [AssetDB.MAX_MISS_CACHE_ENTRIES, miss_db._mod_tex_misses.size()])
	if miss_db._logged_misses.has("missing_0") or not miss_db._logged_misses.has("missing_1099"):
		failures.append("_logged_misses FIFO eviction must drop oldest entry and retain newest")

	# OGG/MP3 byte estimation fallback when byte size is unknown.
	var mp3_stream := AudioStreamMP3.new()
	if AssetDB._audio_byte_size(mp3_stream, 0) < AssetDB.MIN_ESTIMATED_AUDIO_BYTES:
		failures.append("unknown-size AudioStreamMP3 must estimate at least MIN_ESTIMATED_AUDIO_BYTES")
	var ogg_stream := AudioStreamOggVorbis.new()
	if AssetDB._audio_byte_size(ogg_stream, 0) < AssetDB.MIN_ESTIMATED_AUDIO_BYTES:
		failures.append("unknown-size AudioStreamOggVorbis must estimate at least MIN_ESTIMATED_AUDIO_BYTES")
	if AssetDB._audio_byte_size(mp3_stream, 1234) != 1234:
		failures.append("_audio_byte_size must keep explicit positive fallback bytes")

	# LWSMF_* env vars take precedence over legacy LWsmf_* fallbacks.
	OS.set_environment("LWsmf_MEDIA_PAK", "/nonexistent/legacy.pak")
	OS.set_environment("LWSMF_MEDIA_PAK", pack_path)
	var upper_db := AssetDB.new(base)
	OS.set_environment("LWSMF_MEDIA_PAK", "")
	OS.set_environment("LWsmf_MEDIA_PAK", "")
	if not upper_db.is_media_pack_open():
		failures.append("AssetDB must prefer LWSMF_MEDIA_PAK over legacy LWsmf_MEDIA_PAK")
	OS.set_environment("LWsmf_STRICT_FONT", "0")
	OS.set_environment("LWSMF_STRICT_FONT", "1")
	UiSkin.clear_strict_font_mode_override()
	if not UiSkin.is_strict_font_mode():
		failures.append("UiSkin must prefer LWSMF_STRICT_FONT over legacy LWsmf_STRICT_FONT")
	OS.set_environment("LWSMF_STRICT_FONT", "")
	OS.set_environment("LWsmf_STRICT_FONT", "1")
	if not UiSkin.is_strict_font_mode():
		failures.append("UiSkin must still fall back to legacy LWsmf_STRICT_FONT")
	OS.set_environment("LWsmf_STRICT_FONT", "")

	# UiSkin mod_fonts LRU cap: max 5 files and max byte budget.
	var lru_dir := base.path_join("mod_font_lru_probe")
	DirAccess.make_dir_recursive_absolute(lru_dir)
	var payload := PackedByteArray()
	payload.resize(2048)
	payload.fill(0x5A)
	for i in range(8):
		var fp := lru_dir.path_join("font_%d.ttf" % i)
		var fh := FileAccess.open(fp, FileAccess.WRITE)
		if fh != null:
			fh.store_buffer(payload)
			fh.close()
		var mf := FileAccess.open(fp + ".meta", FileAccess.WRITE)
		if mf != null:
			mf.store_string("%d:%d:%d" % [payload.size(), int(FileAccess.get_modified_time(fp)), 1000 + i])
			mf.close()
	UiSkin._prune_mod_font_cache(lru_dir, lru_dir.path_join("font_7.ttf"))
	var kept_fonts: Array[String] = []
	var d := DirAccess.open(lru_dir)
	if d != null:
		d.list_dir_begin()
		var nm := d.get_next()
		while not nm.is_empty():
			if not d.current_is_dir() and nm.ends_with(".ttf"):
				kept_fonts.append(nm)
			nm = d.get_next()
		d.list_dir_end()
	kept_fonts.sort()
	if kept_fonts != ["font_3.ttf", "font_4.ttf", "font_5.ttf", "font_6.ttf", "font_7.ttf"]:
		failures.append("UiSkin mod_fonts LRU must keep latest 5 font files (got %s)" % str(kept_fonts))
	if FileAccess.file_exists(lru_dir.path_join("font_0.ttf.meta")):
		failures.append("UiSkin mod_fonts LRU must also remove paired .meta files")
	UiSkin._prune_mod_font_cache(lru_dir, lru_dir.path_join("font_7.ttf"), 5, 4096)
	var byte_kept: Array[String] = []
	var d2 := DirAccess.open(lru_dir)
	if d2 != null:
		d2.list_dir_begin()
		var nm2 := d2.get_next()
		while not nm2.is_empty():
			if not d2.current_is_dir() and nm2.ends_with(".ttf"):
				byte_kept.append(nm2)
			nm2 = d2.get_next()
		d2.list_dir_end()
	if byte_kept.size() != 2:
		failures.append("UiSkin mod_fonts LRU must enforce byte cap (expected 2 x 2048 <= 4096, got %s)" % str(byte_kept))


## Minimal 16-bit mono PCM WAV so the loader has a real file to open.
static func _write_silence_wav(path: String, samples: int) -> void:
	var data := PackedByteArray()
	var data_bytes := samples * 2
	data.resize(44 + data_bytes)
	_put_ascii(data, 0, "RIFF")
	_put_u32(data, 4, 36 + data_bytes)
	_put_ascii(data, 8, "WAVE")
	_put_ascii(data, 12, "fmt ")
	_put_u32(data, 16, 16)
	_put_u16(data, 20, 1)
	_put_u16(data, 22, 1)
	_put_u32(data, 24, 22050)
	_put_u32(data, 28, 44100)
	_put_u16(data, 32, 2)
	_put_u16(data, 34, 16)
	_put_ascii(data, 36, "data")
	_put_u32(data, 40, data_bytes)
	var file := FileAccess.open(path, FileAccess.WRITE)
	if file != null:
		file.store_buffer(data)
		file.close()


static func _put_ascii(data: PackedByteArray, offset: int, text: String) -> void:
	for i in text.length():
		data[offset + i] = text.unicode_at(i)


static func _put_u16(data: PackedByteArray, offset: int, value: int) -> void:
	data[offset] = value & 0xFF
	data[offset + 1] = (value >> 8) & 0xFF


static func _put_u32(data: PackedByteArray, offset: int, value: int) -> void:
	data[offset] = value & 0xFF
	data[offset + 1] = (value >> 8) & 0xFF
	data[offset + 2] = (value >> 16) & 0xFF
	data[offset + 3] = (value >> 24) & 0xFF


static func _put_be16(buf: PackedByteArray, offset: int, value: int) -> void:
	buf[offset] = (value >> 8) & 0xFF
	buf[offset + 1] = value & 0xFF


static func _put_be32(buf: PackedByteArray, offset: int, value: int) -> void:
	buf[offset] = (value >> 24) & 0xFF
	buf[offset + 1] = (value >> 16) & 0xFF
	buf[offset + 2] = (value >> 8) & 0xFF
	buf[offset + 3] = value & 0xFF


static func _ttf_table_checksum(data: PackedByteArray) -> int:
	var sum: int = 0
	var padded_len := ((data.size() + 3) / 4) * 4
	for i in range(0, padded_len, 4):
		var b0 := data[i] if i < data.size() else 0
		var b1 := data[i + 1] if i + 1 < data.size() else 0
		var b2 := data[i + 2] if i + 2 < data.size() else 0
		var b3 := data[i + 3] if i + 3 < data.size() else 0
		sum = (sum + ((b0 << 24) | (b1 << 16) | (b2 << 8) | b3)) & 0xFFFFFFFF
	return sum


## Synthesizes a valid minimal TrueType font with only ASCII 'A' (U+0041) and NO CJK glyph 0x4E2D.
static func _build_minimal_ascii_ttf() -> PackedByteArray:
	return _build_minimal_empty_glyph_ttf(PackedInt32Array([0x0041]))


## Synthesizes a valid minimal TrueType font mapping sorted [param codepoints] to zero-byte glyf outlines.
static func _build_minimal_empty_glyph_ttf(codepoints: PackedInt32Array) -> PackedByteArray:
	var cps: Array[int] = []
	for cp in codepoints:
		cps.append(int(cp))
	cps.sort()
	var seg_count := cps.size() + 1
	var sub_len := 14 + seg_count * 8 + 2
	var cmap := PackedByteArray()
	cmap.resize(12 + sub_len)
	_put_be16(cmap, 0, 0)     # version
	_put_be16(cmap, 2, 1)     # numTables
	_put_be16(cmap, 4, 3)     # platformID = Windows
	_put_be16(cmap, 6, 1)     # encodingID = Unicode BMP
	_put_be32(cmap, 8, 12)    # offset to subtable
	var search_pow := 1
	var entry_sel := 0
	while search_pow * 2 <= seg_count:
		search_pow *= 2
		entry_sel += 1
	_put_be16(cmap, 12, 4)    # format
	_put_be16(cmap, 14, sub_len)
	_put_be16(cmap, 16, 0)    # language
	_put_be16(cmap, 18, seg_count * 2)
	_put_be16(cmap, 20, search_pow * 2)
	_put_be16(cmap, 22, entry_sel)
	_put_be16(cmap, 24, (seg_count - search_pow) * 2)
	var end_off := 26
	var start_off := end_off + seg_count * 2 + 2
	var delta_off := start_off + seg_count * 2
	for i in range(cps.size()):
		var cp := cps[i]
		var gid := i + 1
		_put_be16(cmap, end_off + i * 2, cp)
		_put_be16(cmap, start_off + i * 2, cp)
		_put_be16(cmap, delta_off + i * 2, (gid - cp) & 0xFFFF)
	_put_be16(cmap, end_off + cps.size() * 2, 0xFFFF)
	_put_be16(cmap, start_off + cps.size() * 2, 0xFFFF)
	_put_be16(cmap, delta_off + cps.size() * 2, 1)
	var num_glyphs := cps.size() + 1

	var glyf := PackedByteArray()
	glyf.resize(4) # empty contours for .notdef and mapped glyphs

	var head := PackedByteArray()
	head.resize(54)
	_put_be32(head, 0, 0x00010000) # version
	_put_be32(head, 4, 0x00010000) # fontRevision
	_put_be32(head, 12, 0x5F0F3CF5) # magicNumber
	_put_be16(head, 16, 0x000B) # flags
	_put_be16(head, 18, 1000)   # unitsPerEm
	_put_be16(head, 40, 600)    # xMax
	_put_be16(head, 42, 800)    # yMax
	_put_be16(head, 46, 8)      # lowestRecPPEM
	_put_be16(head, 48, 2)      # fontDirectionHint
	_put_be16(head, 50, 0)      # indexToLocFormat = short

	var hhea := PackedByteArray()
	hhea.resize(36)
	_put_be32(hhea, 0, 0x00010000)
	_put_be16(hhea, 4, 800)     # ascender
	_put_be16(hhea, 6, (-200) & 0xFFFF) # descender
	_put_be16(hhea, 10, 1000)   # advanceWidthMax
	_put_be16(hhea, 34, num_glyphs) # numberOfHMetrics

	var hmtx := PackedByteArray()
	hmtx.resize(num_glyphs * 4)
	for g in range(num_glyphs):
		_put_be16(hmtx, g * 4, 1000 if g > 0 else 500)

	var loca := PackedByteArray()
	loca.resize((num_glyphs + 1) * 2) # all 0 offsets -> 0-byte glyf per glyph

	var maxp := PackedByteArray()
	maxp.resize(32)
	_put_be32(maxp, 0, 0x00010000)
	_put_be16(maxp, 4, num_glyphs)

	var name_tbl := PackedByteArray()
	var family := "TestNonCjk".to_ascii_buffer()
	name_tbl.resize(6 + 12 + family.size())
	_put_be16(name_tbl, 0, 0)
	_put_be16(name_tbl, 2, 1)
	_put_be16(name_tbl, 4, 18)
	_put_be16(name_tbl, 6, 1) # Mac Roman
	_put_be16(name_tbl, 8, 0)
	_put_be16(name_tbl, 10, 0)
	_put_be16(name_tbl, 12, 1) # Family name
	_put_be16(name_tbl, 14, family.size())
	_put_be16(name_tbl, 16, 0)
	for i in range(family.size()):
		name_tbl[18 + i] = family[i]

	var post := PackedByteArray()
	post.resize(32)
	_put_be32(post, 0, 0x00030000) # format 3.0

	var tables: Array[Dictionary] = [
		{"tag": "cmap", "data": cmap},
		{"tag": "glyf", "data": glyf},
		{"tag": "head", "data": head},
		{"tag": "hhea", "data": hhea},
		{"tag": "hmtx", "data": hmtx},
		{"tag": "loca", "data": loca},
		{"tag": "maxp", "data": maxp},
		{"tag": "name", "data": name_tbl},
		{"tag": "post", "data": post},
	]
	var num_tables := tables.size()
	var header_size := 12 + num_tables * 16
	var out := PackedByteArray()
	out.resize(header_size)
	_put_be32(out, 0, 0x00010000)
	_put_be16(out, 4, num_tables)
	_put_be16(out, 6, 128) # searchRange = 8 * 16
	_put_be16(out, 8, 3)   # entrySelector = log2(8)
	_put_be16(out, 10, num_tables * 16 - 128) # rangeShift

	var head_offset := 0
	for i in range(num_tables):
		var tbl: Dictionary = tables[i]
		var tag: String = tbl["tag"]
		var data: PackedByteArray = tbl["data"]
		var offset := out.size()
		if tag == "head":
			head_offset = offset
		var rec := 12 + i * 16
		for j in range(4):
			out[rec + j] = tag.unicode_at(j)
		_put_be32(out, rec + 4, _ttf_table_checksum(data))
		_put_be32(out, rec + 8, offset)
		_put_be32(out, rec + 12, data.size())
		out.append_array(data)
		while out.size() % 4 != 0:
			out.append(0)

	var total_sum := _ttf_table_checksum(out)
	_put_be32(out, head_offset + 8, (0xB1B0AFBA - total_sum) & 0xFFFFFFFF)
	return out


func _test_mod_vfs_and_font_integration(base: String, delta_pack_path: String, failures: Array[String]) -> void:
	# 13a. AppPaths.resolve_mods_dir isolates mobile from user://mobile_data/work/all.
	var android_mods := AppPaths.resolve_mods_dir(true, false, "/data/user/0/app/mobile_data", "/data/user/0/app/mods")
	var ios_mods := AppPaths.resolve_mods_dir(false, true, "/var/mobile/App.app", "/var/mobile/Documents/mods")
	var desktop_mods := AppPaths.resolve_mods_dir(false, false, "/game/pkg", "/user/mods")
	if android_mods != "/data/user/0/app/mods" or ios_mods != "/var/mobile/Documents/mods" or desktop_mods != "/game/pkg/mods":
		failures.append("AppPaths.resolve_mods_dir mismatch: android=%s ios=%s desktop=%s" % [android_mods, ios_mods, desktop_mods])

	var mods_root := base.path_join("mods_integration_test")
	DirAccess.make_dir_recursive_absolute(mods_root)

	# Build a Mod .zip containing:
	#  - Daseson/data/Picture/base.png (overrides base image in delta pack, must NOT break delta variant.png!)
	#  - Daseson/data/Picture/title01.png (cross-extension override for Picture/title01.jpg + HD bypass)
	#  - Daseson/NonCjkMod.ttf (valid ASCII-only TTF without 0x4E2D)
	var mod_img_base := Image.create(8, 8, false, Image.FORMAT_RGBA8)
	mod_img_base.fill(Color8(12, 234, 56, 255))
	var mod_img_title := Image.create(16, 16, false, Image.FORMAT_RGBA8)
	mod_img_title.fill(Color8(240, 20, 180, 255))
	var non_cjk_ttf := _build_minimal_ascii_ttf()

	var mod_zip_path := mods_root.path_join("daseson_test.zip")
	var zp := ZIPPacker.new()
	if zp.open(mod_zip_path) != OK:
		failures.append("failed to create test Mod .zip")
		return
	zp.start_file("Daseson/data/Picture/base.png")
	zp.write_file(mod_img_base.save_png_to_buffer())
	zp.close_file()
	zp.start_file("Daseson/data/Picture/title01.png")
	zp.write_file(mod_img_title.save_png_to_buffer())
	zp.close_file()
	zp.start_file("Daseson/NonCjkMod.ttf")
	zp.write_file(non_cjk_ttf)
	zp.close_file()
	zp.close()

	var vfs = ModVfsBridge.new()
	if not vfs.MountFromModsDir(mods_root, false) or vfs.MountedModCount != 1:
		failures.append("ModVfsBridge failed to mount test Mod .zip (mounted=%d)" % vfs.MountedModCount)
		return

	# 13b. Mod overrides base image while untouched WOLFDLT2 delta variant.png still reconstructs cleanly.
	OS.set_environment("LWsmf_MEDIA_PAK", delta_pack_path)
	var mod_delta_db := AssetDB.new(base)
	OS.set_environment("LWsmf_MEDIA_PAK", "")
	mod_delta_db.set_mod_vfs(vfs)

	var base_tex := mod_delta_db.texture("Picture/base.png")
	if base_tex == null:
		failures.append("Mod override Picture/base.png must decode")
	else:
		var base_px := base_tex.get_image().get_pixel(0, 0)
		if not is_equal_approx(base_px.r, 12.0 / 255.0) or not is_equal_approx(base_px.g, 234.0 / 255.0) or not is_equal_approx(base_px.b, 56.0 / 255.0):
			failures.append("Mod override Picture/base.png returned wrong pixel: %s" % str(base_px))

	var intact_variant := mod_delta_db.texture("Picture/variant.png")
	if intact_variant == null:
		failures.append("Non-overridden WOLFDLT2 Picture/variant.png must still decode when base is modded")
	else:
		var var_bg := intact_variant.get_image().get_pixel(0, 0)
		var var_fg := intact_variant.get_image().get_pixel(5, 6)
		if not is_equal_approx(var_bg.r, 30.0 / 255.0) or not is_equal_approx(var_fg.r, 200.0 / 255.0):
			failures.append("Non-overridden WOLFDLT2 delta must keep intact pack reconstruction (bg=%s fg=%s)" % [str(var_bg), str(var_fg)])

	# 13c. Cross-extension Mod hit (Picture/title01.png for Picture/title01.jpg) bypasses media_hd.pak.
	var hd_stub := _StubHdPak.new()
	var hd_img := Image.create(32, 32, false, Image.FORMAT_RGBA8)
	hd_img.fill(Color8(10, 10, 10, 255))
	hd_stub.files["picture/title01.jpg"] = hd_img.save_png_to_buffer()
	mod_delta_db.hd_pak = hd_stub
	mod_delta_db._index_hd_entries({"Picture/title01.jpg": {"path": "picture/title01.jpg", "scale": 2.0}})
	if not mod_delta_db.hd_path("Picture/title01.jpg").is_empty() or not is_equal_approx(mod_delta_db.hd_scale("Picture/title01.jpg"), 1.0):
		failures.append("Mod override must suppress hd_path and report hd_scale=1.0")
	var title_tex := mod_delta_db.texture("Picture/title01.jpg")
	if title_tex == null:
		failures.append("Cross-extension Mod override Picture/title01.png must resolve for Picture/title01.jpg")
	else:
		var t_px := title_tex.get_image().get_pixel(0, 0)
		if not is_equal_approx(t_px.r, 240.0 / 255.0) or not is_equal_approx(t_px.b, 180.0 / 255.0):
			failures.append("Mod override must win over HD pack (pixel=%s)" % str(t_px))
	if not hd_stub.read_calls.is_empty():
		failures.append("HD pack Read() must be skipped when Mod overrides the texture (calls=%s)" % str(hd_stub.read_calls))

	# 13d. Non-CJK Mod font is accepted by UiSkin without 0x4E2D rejection, and surfaces in font_status().
	var prev_font_env := OS.get_environment("LWSMF_FONT_PATH")
	OS.set_environment("LWSMF_FONT_PATH", "")
	UiSkin.set_mod_vfs(vfs)
	var loaded_font: Font = UiSkin.font()
	var loaded_bold_font: Font = UiSkin.bold_font()
	var f_status: String = UiSkin.font_status()
	if loaded_font == null or not f_status.begins_with("mod:daseson_test/noncjkmod.ttf"):
		failures.append("UiSkin must accept non-CJK Mod font without 0x4E2D rejection (status=%s)" % f_status)
	if loaded_bold_font == null or not loaded_bold_font.has_char(0x9ED1):
		failures.append("UiSkin.bold_font() FontVariation must preserve CJK fallback for U+9ED1")

	# 13d2. Empty-outline CJK Mod font triggers diagnostic detection while system UI font channel stays isolated.
	var empty_cjk_root := base.path_join("mods_empty_cjk_test")
	DirAccess.make_dir_recursive_absolute(empty_cjk_root)
	var empty_cjk_ttf := _build_minimal_empty_glyph_ttf(PackedInt32Array([0x0041, 0x542F, 0x6863, 0x9ED1]))
	var detected_empty := UiSkin.detect_ttf_empty_outline_chars(empty_cjk_ttf, PackedInt32Array([0x9ED1, 0x542F, 0x6863]))
	if detected_empty.size() != 3:
		failures.append("UiSkin.detect_ttf_empty_outline_chars must detect empty-outline CJK glyphs (got %s)" % str(detected_empty))
	var empty_mod_zip := empty_cjk_root.path_join("empty_cjk_mod.zip")
	var zp_ec := ZIPPacker.new()
	if zp_ec.open(empty_mod_zip) == OK:
		zp_ec.start_file("EmptyCjkMod/Data/EmptyCjk.ttf")
		zp_ec.write_file(empty_cjk_ttf)
		zp_ec.close_file()
		zp_ec.close()
	var empty_vfs = ModVfsBridge.new()
	if empty_vfs.MountFromModsDir(empty_cjk_root, false) and empty_vfs.MountedModCount == 1:
		UiSkin.set_mod_vfs(empty_vfs)
		var mod_story_font: Font = UiSkin.font()
		var mod_story_bold_font: Font = UiSkin.bold_font()
		var sys_font: Font = UiSkin.system_ui_font()
		var sys_bold_font: Font = UiSkin.system_ui_bold_font()
		if UiSkin.mod_font_empty_cjk_samples().size() < 3:
			failures.append("UiSkin must record empty-outline CJK samples when loading defective Mod font (got %s)" % str(UiSkin.mod_font_empty_cjk_samples()))
		if sys_font == null or sys_bold_font == null or sys_font == mod_story_font or sys_bold_font == mod_story_bold_font:
			failures.append("UiSkin.system_ui_font()/system_ui_bold_font() must stay isolated from mounted Mod font")
		for probe_cp in [0x9ED1, 0x542F, 0x6863]:
			if not sys_font.has_char(probe_cp) or not sys_bold_font.has_char(probe_cp):
				failures.append("UiSkin system UI font missing U+%04X while Mod font mounted" % probe_cp)
		UiSkin.reset_font_cache()
		var rev_sys_font: Font = UiSkin.system_ui_font()
		var rev_sys_bold_font: Font = UiSkin.system_ui_bold_font()
		var rev_mod_font: Font = UiSkin.font()
		var rev_mod_bold_font: Font = UiSkin.bold_font()
		if rev_sys_font == null or rev_sys_bold_font == null or rev_mod_font == rev_sys_font or rev_mod_bold_font == rev_sys_bold_font:
			failures.append("UiSkin Mod font and system UI font must stay isolated in reverse call order")
		empty_vfs.Close()
	else:
		failures.append("failed to mount empty-outline CJK test Mod")
	UiSkin.set_mod_vfs(null)
	var prev_strict_env := OS.get_environment("LWsmf_STRICT_FONT")
	OS.set_environment("LWsmf_STRICT_FONT", "")
	OS.set_environment("LWSMF_FONT_PATH", "")
	UiSkin.clear_strict_font_mode_override()
	UiSkin.reset_font_cache()

	# Non-strict default shares retail/system font instances across both call orders.
	var def_story: Font = UiSkin.font()
	var def_story_bold: Font = UiSkin.bold_font()
	var def_sys: Font = UiSkin.system_ui_font()
	var def_sys_bold: Font = UiSkin.system_ui_bold_font()
	if def_story == null or def_story_bold == null or def_story != def_sys or def_story_bold != def_sys_bold:
		failures.append("non-strict default UiSkin must share font/bold_font instances with system_ui channels (forward order)")
	if not def_story_bold.has_char(0x9ED1) or not def_sys_bold.has_char(0x9ED1):
		failures.append("non-strict default bold_font/system_ui_bold_font must support U+9ED1 (forward order)")
	UiSkin.reset_font_cache()
	var rev_def_sys: Font = UiSkin.system_ui_font()
	var rev_def_sys_bold: Font = UiSkin.system_ui_bold_font()
	var rev_def_story: Font = UiSkin.font()
	var rev_def_story_bold: Font = UiSkin.bold_font()
	if rev_def_story == null or rev_def_story_bold == null or rev_def_story != rev_def_sys or rev_def_story_bold != rev_def_sys_bold:
		failures.append("non-strict default UiSkin must share font/bold_font instances with system_ui channels (reverse order)")
	if not rev_def_story_bold.has_char(0x9ED1) or not rev_def_sys_bold.has_char(0x9ED1):
		failures.append("non-strict default bold_font/system_ui_bold_font must support U+9ED1 (reverse order)")

	# Strict mode separates story font instances from the non-strict system UI channel.
	UiSkin.reset_font_cache()
	var strict_sys: Font = UiSkin.system_ui_font()
	var strict_sys_bold: Font = UiSkin.system_ui_bold_font()
	UiSkin.set_strict_font_mode(true)
	var strict_story: Font = UiSkin.font()
	var strict_story_bold: Font = UiSkin.bold_font()
	if strict_story == null or strict_story_bold == null:
		failures.append("strict mode UiSkin font/bold_font must not be null")
	elif not UiSkin._find_retail_font_path(false).is_empty():
		if strict_story == strict_sys or strict_story_bold == strict_sys_bold \
				or strict_story == UiSkin.system_ui_font() or strict_story_bold == UiSkin.system_ui_bold_font():
			failures.append("strict mode UiSkin font/bold_font must stay separated from system_ui channels")

	# System fallback bold font is cached as a singleton with CJK glyph support.
	var sys_fb_a: Font = UiSkin._make_system_font(true)
	var sys_fb_b: Font = UiSkin._make_system_font(true)
	if sys_fb_a == null or sys_fb_a != sys_fb_b or not sys_fb_a.has_char(0x9ED1):
		failures.append("UiSkin._make_system_font(true) must return a cached instance supporting U+9ED1")

	UiSkin.clear_strict_font_mode_override()
	OS.set_environment("LWsmf_STRICT_FONT", prev_strict_env)
	OS.set_environment("LWSMF_FONT_PATH", prev_font_env)
	UiSkin.reset_font_cache()

	# 13d3. Multi-Data patch archive detection & one-click ExtractNestedPatchZip overlay in ModVfsBridge.
	var multi_dir := base.path_join("mods_multi_patch_test")
	DirAccess.make_dir_recursive_absolute(multi_dir)
	var multi_src_zip := base.path_join("multi_source_bundle.zip")
	var zp_mp := ZIPPacker.new()
	if zp_mp.open(multi_src_zip) == OK:
		zp_mp.start_file("BundleMod/Data/Picture/base.png")
		zp_mp.write_file(mod_img_base.save_png_to_buffer())
		zp_mp.close_file()
		zp_mp.start_file("BundleMod/Compat Patch/Data/Kitsune/marker.png")
		zp_mp.write_file(mod_img_title.save_png_to_buffer())
		zp_mp.close_file()
		zp_mp.close()
	var mp_bridge = ModVfsBridge.new()
	var mp_inspect: Dictionary = mp_bridge.InspectZipForMod(multi_src_zip)
	var mp_patches: Array = mp_inspect.get("nested_patch_dirs", [])
	if mp_patches.size() != 1 or str(mp_patches[0]) != "Compat Patch":
		failures.append("InspectZipForMod must surface nested_patch_dirs=['Compat Patch'] (got %s)" % str(mp_inspect))
	var mp_imp: Dictionary = mp_bridge.ImportModZip(multi_dir, multi_src_zip, "BundleMod.zip")
	if not bool(mp_imp.get("ok", false)) or (mp_imp.get("nested_patch_dirs", []) as Array).size() != 1:
		failures.append("ImportModZip must return nested_patch_dirs for multi-Data Mod (got %s)" % str(mp_imp))
	var parent_id := str(mp_imp.get("id", ""))
	var mp_ext: Dictionary = mp_bridge.ExtractNestedPatchZip(multi_dir, parent_id, "Compat Patch")
	if not bool(mp_ext.get("ok", false)) or int(mp_ext.get("entry_count", 0)) != 1:
		failures.append("ExtractNestedPatchZip must extract overlay .zip (got %s)" % str(mp_ext))
	var mp_list: Array = mp_bridge.GetModList(multi_dir)
	if mp_list.size() < 2 or str((mp_list[0] as Dictionary).get("id", "")) != str(mp_ext.get("id", "")):
		failures.append("Extracted patch overlay must be inserted directly above parent Mod (list=%s)" % str(mp_list))
	if not mp_bridge.MountFromModsDir(multi_dir, false) or not mp_bridge.HasFile("Data/Kitsune/marker.png"):
		failures.append("Mounted extracted patch overlay must expose Data/Kitsune/marker.png")
	mp_bridge.Close()

	# 13d4. Safe Boot (unmounted) GetModList must run directory heuristics for folder-type Mods too.
	var safe_dir_mods := base.path_join("mods_safe_boot_dir_test")
	var folder_mod := safe_dir_mods.path_join("FolderPackMod")
	DirAccess.make_dir_recursive_absolute(folder_mod.path_join("Data/BasicData"))
	DirAccess.make_dir_recursive_absolute(folder_mod.path_join("Hotfix Patch/Data/Kitsune"))
	var gf := FileAccess.open(folder_mod.path_join("Data/BasicData/Game.dat"), FileAccess.WRITE)
	if gf != null:
		gf.store_buffer(PackedByteArray([1, 2, 3, 4]))
		gf.close()
	var hf := FileAccess.open(folder_mod.path_join("Hotfix Patch/Data/Kitsune/marker.png"), FileAccess.WRITE)
	if hf != null:
		hf.store_buffer(mod_img_title.save_png_to_buffer())
		hf.close()
	var safe_bridge = ModVfsBridge.new()
	var safe_list: Array = safe_bridge.GetModList(safe_dir_mods)
	if safe_list.size() != 1:
		failures.append("unmounted GetModList must discover folder-type Mod (got %d)" % safe_list.size())
	else:
		var fitem: Dictionary = safe_list[0]
		var fpatches: Array = fitem.get("nested_patch_dirs", [])
		if not bool(fitem.get("has_scripts", false)) or fpatches.size() != 1 or str(fpatches[0]) != "Hotfix Patch":
			failures.append("Safe Boot unmounted GetModList must detect folder-type Mod scripts & nested_patch_dirs (got %s)" % str(fitem))
	safe_bridge.Close()

	# 13e. Safe Boot marker + ImportModZip atomic install without extraction.
	var import_dest := base.path_join("mods_import_dest")
	DirAccess.make_dir_recursive_absolute(import_dest)
	var imp_res: Dictionary = vfs.ImportModZip(import_dest, mod_zip_path, "Daseson Color.zip")
	if not bool(imp_res.get("ok", false)) or not FileAccess.file_exists(import_dest.path_join("Daseson Color.zip")):
		failures.append("ModVfsBridge.ImportModZip must copy .zip atomically without extraction: %s" % str(imp_res))
	vfs.WriteSafeBootMarker(import_dest)
	if not vfs.HasSafeBootMarker(import_dest):
		failures.append("WriteSafeBootMarker must create .booting marker")
	vfs.ClearSafeBootMarker(import_dest)
	if vfs.HasSafeBootMarker(import_dest):
		failures.append("ClearSafeBootMarker must remove .booting marker")

	# 13f. PlayOverlays Mod Manager modal, Safe Boot notice, and smart Mod .zip batch routing.
	var overlays := PlayOverlays.new()
	add_child(overlays)
	var batch_mods_dir := base.path_join("mods_batch_dest")
	DirAccess.make_dir_recursive_absolute(batch_mods_dir)
	var prev_mods_env := OS.get_environment("LWSMF_MODS_DIR")
	OS.set_environment("LWSMF_MODS_DIR", batch_mods_dir)
	var acked_batches: Array[String] = []
	overlays.import_batch_acknowledged.connect(func(bid: String) -> void: acked_batches.append(bid))
	overlays.open_save_transfer(base.path_join("dummy_saves"), null)
	overlays.present_import_batch({
		"batch_id": "mod_batch_01",
		"source": "lan_http_upload",
		"files": [{
			"staging_path": mod_zip_path,
			"display_name": "LAN_Daseson.zip",
			"size_bytes": 128,
		}],
		"warnings": [],
	})
	if FileAccess.file_exists(batch_mods_dir.path_join("LAN_Daseson.zip")) or not acked_batches.has("mod_batch_01"):
		failures.append("present_import_batch must reject silent Mod .zip install from save-mode LAN upload and ack batch")
	overlays.present_import_batch({
		"batch_id": "mod_batch_02",
		"source": "android_open_in",
		"files": [{
			"staging_path": mod_zip_path,
			"display_name": "OpenIn_Daseson.zip",
			"size_bytes": 128,
		}],
		"warnings": [],
	})
	if not FileAccess.file_exists(batch_mods_dir.path_join("OpenIn_Daseson.zip")) or not acked_batches.has("mod_batch_02"):
		failures.append("present_import_batch must still route system open-in Mod .zip into mods_dir and ack batch")
	overlays.close_save_transfer()
	overlays.open_mod_manager(batch_mods_dir, vfs, true)
	if not overlays.mod_manager_open() or not overlays.is_modal_open():
		failures.append("open_mod_manager must open blocking modal")
	overlays.close_mod_manager()
	overlays.show_safe_boot_notice(batch_mods_dir, vfs)
	if not overlays.safe_boot_notice_open() or not overlays.is_modal_open():
		failures.append("show_safe_boot_notice must open blocking modal")
	overlays.close_safe_boot_notice()
	OS.set_environment("LWSMF_MODS_DIR", prev_mods_env)
	overlays.queue_free()

	vfs.Close()


func _test_mod_try_read_image_and_epoch_cache(base: String, failures: Array[String]) -> void:
	var retail_dir := base.path_join("mod_try_read_retail")
	DirAccess.make_dir_recursive_absolute(retail_dir.path_join("Picture"))
	var retail_valid := Image.create(8, 8, false, Image.FORMAT_RGBA8)
	retail_valid.fill(Color8(20, 40, 200, 255))
	retail_valid.save_png(retail_dir.path_join("Picture/valid.png"))
	retail_valid.save_png(retail_dir.path_join("Picture/corrupt.png"))
	retail_valid.save_png(retail_dir.path_join("Picture/unmodded.png"))

	var mods_dir := base.path_join("mod_try_read_mods")
	var mod_a_pic := mods_dir.path_join("ModA/Data/Picture")
	DirAccess.make_dir_recursive_absolute(mod_a_pic)
	var mod_valid := Image.create(8, 8, false, Image.FORMAT_RGBA8)
	mod_valid.fill(Color8(230, 50, 70, 255))
	mod_valid.save_png(mod_a_pic.path_join("valid.png"))
	var bad_file := FileAccess.open(mod_a_pic.path_join("corrupt.png"), FileAccess.WRITE)
	if bad_file != null:
		bad_file.store_string("CORRUPT_MOD_IMAGE")
		bad_file.close()

	var vfs = ModVfsBridge.new()
	var ep0 := int(vfs.MountEpoch)
	var pre_mount_res: Dictionary = vfs.TryReadImage("Picture/valid.png")
	if str(pre_mount_res.get("status", "")) != "miss" or not str(pre_mount_res.get("resolved_key", "")).is_empty():
		failures.append("unmounted TryReadImage must return status=miss (got %s)" % str(pre_mount_res))

	if not vfs.MountFromModsDir(mods_dir, false) or int(vfs.MountEpoch) <= ep0:
		failures.append("MountFromModsDir must mount ModA and advance MountEpoch")
		vfs.Close()
		return

	var miss_res: Dictionary = vfs.TryReadImage("Picture/unmodded.png")
	if str(miss_res.get("status", "")) != "miss" or not str(miss_res.get("resolved_key", "")).is_empty() or miss_res.has("image"):
		failures.append("ModVfsBridge.TryReadImage miss contract failed: %s" % str(miss_res))

	var ok_res: Dictionary = vfs.TryReadImage("Picture/valid.png")
	var ok_img: Variant = ok_res.get("image", null)
	if str(ok_res.get("status", "")) != "ok" or str(ok_res.get("resolved_key", "")) != "picture/valid.png" or not (ok_img is Image):
		failures.append("ModVfsBridge.TryReadImage ok contract failed: %s" % str(ok_res))

	var fail_res: Dictionary = vfs.TryReadImage("Picture/corrupt.png")
	if str(fail_res.get("status", "")) != "decode_failed" or str(fail_res.get("resolved_key", "")) != "picture/corrupt.png" or str(fail_res.get("mod_name", "")) != "ModA":
		failures.append("ModVfsBridge.TryReadImage decode_failed contract failed: %s" % str(fail_res))

	# Bridge call reduction + circuit breaker + HD negative-cache reuse.
	var counting_stub := _CountingModBridgeStub.new(vfs)
	var db := AssetDB.new(retail_dir, AssetDB.MemoryPolicy.new("desktop", 16 * 1024 * 1024, 1.0, false))
	var hd_stub := _StubHdPak.new()
	var hd_img := Image.create(16, 16, false, Image.FORMAT_RGBA8)
	hd_img.fill(Color8(10, 220, 10, 255))
	hd_stub.files["picture/unmodded.png"] = hd_img.save_png_to_buffer()
	db.hd_pak = hd_stub
	db._index_hd_entries({"Picture/unmodded.png": {"path": "picture/unmodded.png", "scale": 2.0}})
	var fb_events: Array[Dictionary] = []
	db.mod_asset_fallback.connect(func(mod_name: String, logical_path: String, kind: String) -> void:
		fb_events.append({"mod": mod_name, "path": logical_path, "kind": kind})
	)
	db.set_mod_vfs(counting_stub)

	var loaded_mod := db.texture("Picture/valid.png")
	if loaded_mod == null or not is_equal_approx(loaded_mod.get_image().get_pixel(0, 0).r, 230.0 / 255.0):
		failures.append("AssetDB.texture must decode Mod texture via TryReadImage")
	if counting_stub.try_read_calls != 1 or counting_stub.resolve_tex_calls != 0 or counting_stub.read_image_calls != 0:
		failures.append("uncached Mod texture must use exactly 1 TryReadImage call (try=%d resolve=%d read=%d)" % [
			counting_stub.try_read_calls, counting_stub.resolve_tex_calls, counting_stub.read_image_calls
		])

	var loaded_unmodded := db.texture("Picture/unmodded.png")
	if loaded_unmodded == null or loaded_unmodded.get_size() != Vector2(16, 16):
		failures.append("unmodded texture must fall back silently to HD/retail")
	if counting_stub.try_read_calls != 2 or counting_stub.resolve_tex_calls != 0:
		failures.append("unmodded texture with HD pack must issue 1 TryReadImage call and 0 ResolveTextureKey calls (try=%d resolve=%d)" % [
			counting_stub.try_read_calls, counting_stub.resolve_tex_calls
		])
	if db.has_texture_candidate("Picture/unmodded.png") != true or counting_stub.resolve_tex_calls != 0:
		failures.append("negative cache must suppress repeated ResolveTextureKey probes for unmodded textures")

	var loaded_corrupt_fb := db.texture("Picture/corrupt.png")
	if loaded_corrupt_fb == null or not is_equal_approx(loaded_corrupt_fb.get_image().get_pixel(0, 0).b, 200.0 / 255.0):
		failures.append("decode_failed Mod texture must trip circuit breaker and fall back to retail")
	if fb_events.size() != 1 or db.faulted_mod_asset_count() != 1 or counting_stub.try_read_calls != 3:
		failures.append("decode_failed must trip circuit breaker once in 1 TryReadImage call (fb=%d faulted=%d try=%d)" % [
			fb_events.size(), db.faulted_mod_asset_count(), counting_stub.try_read_calls
		])
	db.invalidate("Picture/corrupt.png")
	db.texture("Picture/corrupt.png")
	if fb_events.size() != 1 or counting_stub.try_read_calls != 3:
		failures.append("faulted Mod texture must short-circuit without re-calling TryReadImage")

	# Direct MountFromModsDir() and Close() invalidate negative cache via MountEpoch; clear() / set_mod_vfs() also clear it.
	var dyn_mods_dir := base.path_join("mod_epoch_dyn_mods")
	var dyn_pic := dyn_mods_dir.path_join("DynMod/Data/Picture")
	DirAccess.make_dir_recursive_absolute(dyn_pic)
	mod_valid.save_png(dyn_pic.path_join("only_in_mod.png"))
	var dyn_vfs = ModVfsBridge.new()
	var dyn_db := AssetDB.new(retail_dir, AssetDB.MemoryPolicy.new("desktop", 16 * 1024 * 1024, 1.0, false))
	dyn_db.set_mod_vfs(dyn_vfs)
	if dyn_db.has_texture_candidate("Picture/only_in_mod.png") or not dyn_db.resolve("Picture/only_in_mod.png", "texture").is_empty():
		failures.append("unmounted dyn_vfs must not find Picture/only_in_mod.png")
	if not dyn_vfs.MountFromModsDir(dyn_mods_dir, false):
		failures.append("dyn_vfs MountFromModsDir failed")
	if not dyn_db.has_texture_candidate("Picture/only_in_mod.png") or dyn_db.texture("Picture/only_in_mod.png") == null:
		failures.append("direct MountFromModsDir() must invalidate negative cache via MountEpoch")
	dyn_vfs.Close()
	dyn_db._cache.clear()
	dyn_db._sizes.clear()
	dyn_db.used_bytes = 0
	if dyn_db.has_texture_candidate("Picture/only_in_mod.png") or not dyn_db.resolve("Picture/only_in_mod.png", "texture").is_empty():
		failures.append("direct Close() must invalidate negative cache via MountEpoch")
	dyn_vfs.MountFromModsDir(dyn_mods_dir, false)
	dyn_db.clear()
	if not dyn_db.has_texture_candidate("Picture/only_in_mod.png"):
		failures.append("clear() must clear negative cache")
	dyn_vfs.Close()

	# WorkerThreadPool prefetch with Mod override and corrupt Mod texture.
	var pre_stub := _CountingModBridgeStub.new(vfs)
	var pre_db := AssetDB.new(retail_dir, AssetDB.MemoryPolicy.new("desktop", 16 * 1024 * 1024, 1.0, false))
	pre_db.set_mod_vfs(pre_stub)
	pre_db.prefetch_texture_async("Picture/valid.png")
	pre_db.drain_prefetch_tasks()
	if pre_stub.resolve_tex_calls != 1 or pre_stub.try_read_calls != 1 or pre_stub.read_image_calls != 0:
		failures.append("prefetch_texture_async Mod hit must resolve once on main thread and decode once on worker (resolve=%d try=%d read=%d)" % [
			pre_stub.resolve_tex_calls, pre_stub.try_read_calls, pre_stub.read_image_calls
		])
	var pre_mod_tex := pre_db.texture("Picture/valid.png")
	if pre_mod_tex == null or pre_db.prefetch_hits != 1:
		failures.append("texture() must consume prefetched Mod Image")
	pre_db.prefetch_texture_async("Picture/corrupt.png")
	pre_db.drain_prefetch_tasks()
	if pre_db.pending_prefetch_count() != 0:
		failures.append("corrupt Mod prefetch must not queue pending Image")
	var post_pre_fb := pre_db.texture("Picture/corrupt.png")
	if post_pre_fb == null or pre_db.faulted_mod_asset_count() != 1:
		failures.append("corrupt Mod texture after failed prefetch must trip circuit breaker on main thread")

	# Legacy stub without TryReadImage still works and trips circuit breaker when ReadImage returns null.
	var legacy_stub := _LegacyModStub.new()
	legacy_stub.images["picture/valid.png"] = mod_valid
	legacy_stub.images["picture/corrupt.png"] = null
	var legacy_db := AssetDB.new(retail_dir, AssetDB.MemoryPolicy.new("desktop", 16 * 1024 * 1024, 1.0, false))
	legacy_db.set_mod_vfs(legacy_stub)
	var leg_tex := legacy_db.texture("Picture/valid.png")
	if leg_tex == null or not is_equal_approx(leg_tex.get_image().get_pixel(0, 0).r, 230.0 / 255.0):
		failures.append("legacy stub without TryReadImage must still load valid Mod texture")
	var leg_fb := legacy_db.texture("Picture/corrupt.png")
	if leg_fb == null or legacy_db.faulted_mod_asset_count() != 1:
		failures.append("legacy stub ReadImage==null must trip circuit breaker and fall back to retail")

	vfs.Close()

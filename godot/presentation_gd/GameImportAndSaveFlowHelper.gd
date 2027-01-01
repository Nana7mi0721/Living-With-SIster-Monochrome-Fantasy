class_name GameImportAndSaveFlowHelper
extends RefCounted
## Async save thumbnail worker/invalidation, asset prefetch queues, quick save/load,
## and external iOS/Android/staging import batch orchestration for GameRoot.

const _AtomicFiles := preload("res://presentation_gd/AtomicFiles.gd")
const AppPaths := preload("res://presentation_gd/AppPaths.gd")
const _Scripts := preload("res://presentation_gd/DeferredScripts.gd")

const IDLE_PREFETCH_UPLOAD_BUDGET_USEC := 2000
const ALL_TEXTURE_KEYS: Dictionary = {}
const MAP_SCENE_PREFETCH_CANDIDATES: Array[String] = [
	"hscene/header_bar.jpg",
	"Picture/speaker.png",
	"Picture/policy.png",
	"Picture/sub_button01.png",
]
const MAP_AUDIO_PREFETCH_CANDIDATES: Array[String] = [
	"SystemFile/[SE]Cursor.ogg",
]
# The bedroom status button opens the same panel at every hour. Skill visibility
# depends on save progress, so speculative requests stay within a fixed set.
const STATUS_SKILL_PREFETCH_CANDIDATES: Array[String] = [
	"Picture/skill_a_01.png",
	"Picture/skill_a_02.png",
	"Picture/skill_a_03.png",
	"Picture/skill_a_04.png",
	"Picture/skill_a_05.png",
	"Picture/skill_a_06.png",
	"Picture/skill_a_07.png",
	"Picture/skill_a_08.png",
	"Picture/skill_a_09.png",
	"Picture/skill_a_10.png",
	"Picture/skill_a_11.png",
	"Picture/skill_a_12.png",
	"Picture/skill_a_13.png",
	"Picture/skill_a_14.png",
	"Picture/skill_a_15.png",
	"Picture/skill_b_01.png",
	"Picture/skill_b_02.png",
	"Picture/skill_b_03.png",
	"Picture/skill_b_04.png",
	"Picture/skill_b_05.png",
	"Picture/skill_c_01.png",
	"Picture/skill_c_02.png",
	"Picture/skill_c_03.png",
	"Picture/skill_c_04.png",
	"Picture/skill_c_06.png",
	"Picture/skill_d_01.png",
	"Picture/skill_d_04.png",
	"Picture/skill_d_05.png",
	"Picture/skill_d_06.png",
	"Picture/skill_d_07.png",
	"Picture/skill_d_08.png",
	"Picture/skill_d_10.png",
	"Picture/skill_d_12.png",
	"Picture/skill_d_14.png",
	"Picture/skill_d_19.png",
	"Picture/skill_d_20.png",
	"Picture/skill_e_01.png",
]
const NIGHT_UI_PREFETCH_CANDIDATES: Array[String] = [
	"hscene/h_bg_002.png",
	"hscene/h_frame.png",
	"hscene/h_bg_001.jpg",
	"hscene/h_s04_pose01.png",
	"hscene/h_s04_pose01_paja.png",
	"hscene/h_s04_shortpants.png",
	"hscene/h_s04_pose01_pantu01.png",
	"hscene/h_bg_005.png",
	"hscene/pose_01.png",
	"hscene/pose_02.png",
	"hscene/pose_03.png",
	"hscene/pose_04.png",
	"hscene/pose_07.png",
	"dlc_data/pose_10.png",
	"cutin/cutin_193.png",
	"Picture/endbutton.png",
	"Picture/h_button_s01.png",
	"Picture/h_button_s02.png",
	"Picture/h_button_s03.png",
	"Picture/h_button_s06.png",
	"Picture/h_button_s07.png",
	"Picture/hbutton_m37.png",
	"Picture/sleeping_staus.png",
]

# The battle event draws these before setting the battle-active variable.
const BATTLE_ENTRY_PREFETCH_CANDIDATES: Array[String] = [
	"cg/battle_bg1.png",
	"Picture/battle_icon_08.png",
	"Picture/icon_battle.png",
	"Picture/battle_member01a.png",
	"Picture/member_00_s.png",
]

var thumb_mutex := Mutex.new()
var thumb_generations: Dictionary = {}
var thumb_tasks: Dictionary = {}
var force_async_thumbnails := false
var save_slot_prefetch_queue: Array[String] = []
var _save_slot_texture_keys: Dictionary = {}
var thumbnail_page := -1
var _thumbnail_prefetch_epoch := -1
var _thumbnail_queue: Array[String] = []
var _thumbnail_keys: Dictionary = {}
var _preserving_save_load_prefetch := false
var idle_prefetch_queue: Array[String] = []
var pending_map_id := -1
var map_ready_frame := -1
var _upload_frame := -1
var pending_post_import_refresh := false
var import_staging_queue: Object = null
var ios_import_bridge: Object = null
var android_importer_override: Object = null
var android_importer_signal_connected := false
var pending_import_batches: Array[Dictionary] = []
var active_import_batch_id := ""
var orphan_cleanup_task_id: int = -1


func shutdown() -> void:
	flush_pending_thumbnail_tasks()
	if orphan_cleanup_task_id >= 0:
		WorkerThreadPool.wait_for_task_completion(orphan_cleanup_task_id)
		orphan_cleanup_task_id = -1
	_clear_save_slot_prefetch()
	_clear_thumbnail_page()
	idle_prefetch_queue.clear()
	clear_refs()


func clear_refs() -> void:
	import_staging_queue = null
	ios_import_bridge = null
	android_importer_override = null
	android_importer_signal_connected = false


static func invalidate_slot_thumbnails(assets: AssetDB, slot: int) -> void:
	if assets == null or slot <= 0:
		return
	for ext in [".jpg", ".png", ".bmp"]:
		assets.invalidate_path("Save/save%d%s" % [slot, ext])


static func invalidate_thumbnail_file(assets: AssetDB, logical: String, file_name: String) -> void:
	if assets == null:
		return
	if not logical.is_empty() and AssetDB._norm_key(logical) != "save/" + file_name.to_lower():
		assets.invalidate_path(logical)
	if not file_name.is_empty():
		var slot: int = _Scripts.save_transfer_archive.thumbnail_slot_from_name(file_name)
		if slot > 0:
			invalidate_slot_thumbnails(assets, slot)
		if slot <= 0 or file_name.to_lower() != "save%d.jpg" % slot:
			assets.invalidate_path("Save/" + file_name)


func bump_thumbnail_generation(task_key: String) -> int:
	thumb_mutex.lock()
	var next_gen := int(thumb_generations.get(task_key, 0)) + 1
	thumb_generations[task_key] = next_gen
	thumb_mutex.unlock()
	return next_gen


func is_thumbnail_generation_current(task_key: String, gen: int) -> bool:
	thumb_mutex.lock()
	var current := int(thumb_generations.get(task_key, 0)) == gen
	thumb_mutex.unlock()
	return current


func wait_thumbnail_task(task_key: String) -> void:
	if not thumb_tasks.has(task_key):
		return
	var entry: Variant = thumb_tasks[task_key]
	thumb_tasks.erase(task_key)
	var task_id := int(entry.get("id", -1)) if entry is Dictionary else int(entry)
	if task_id >= 0:
		WorkerThreadPool.wait_for_task_completion(task_id)


func flush_pending_thumbnail_tasks() -> void:
	if thumb_tasks.is_empty():
		return
	var keys := thumb_tasks.keys()
	for raw_key in keys:
		wait_thumbnail_task(str(raw_key))


func handle_save_thumbnail_request(
		kind: int,
		path: String,
		refresh_slot: int,
		session: GameSessionController,
		assets: AssetDB,
		is_headless: bool,
		source_image_cb: Callable,
		status_cb: Callable,
		host: Node,
		save_ui_active: bool
	) -> void:
	var logical := path.replace("\\", "/").strip_edges()
	if not logical.to_lower().begins_with("save/"):
		return
	var rel_after_save := logical.substr(5)
	if rel_after_save.is_empty() or rel_after_save.contains("/") or rel_after_save == "." or rel_after_save == "..":
		return
	var raw_name := logical.get_file()
	var file_name := raw_name.to_lower()
	if file_name.is_empty():
		return
	var ext := ("." + file_name.get_extension()) if not file_name.get_extension().is_empty() else ""
	if ext not in [".png", ".jpg", ".bmp"]:
		return
	var directory: String = session.SaveDirectory
	if directory.is_empty():
		status_cb.call("pro-feature %d: save directory unavailable" % kind)
		return
	var target: String = directory.path_join(file_name)
	var task_key := target.replace("\\", "/").to_lower()
	match kind:
		0:
			var image: Image = source_image_cb.call() if source_image_cb.is_valid() else null
			if image == null:
				status_cb.call("save thumbnail failed: no viewport image")
				return
			var dir_error := DirAccess.make_dir_recursive_absolute(directory)
			if dir_error != OK:
				status_cb.call("save thumbnail failed: %s" % error_string(dir_error))
				return
			# Supersede any prior in-flight write for this slot before waiting so stale work exits early.
			var gen := bump_thumbnail_generation(task_key)
			wait_thumbnail_task(task_key)
			var run_async := (not is_headless) or force_async_thumbnails
			if run_async:
				assets.set_thumbnail_writing(logical, true)
				var task_id := WorkerThreadPool.add_task(
					Callable(self, "run_thumbnail_write_worker").bind(
						image, target, task_key, gen, logical, file_name, refresh_slot, true, host, assets, session, status_cb, save_ui_active
					)
				)
				thumb_tasks[task_key] = {"id": task_id, "gen": gen}
			else:
				run_thumbnail_write_worker(
					image, target, task_key, gen, logical, file_name, refresh_slot, false, host, assets, session, status_cb, save_ui_active
				)
		3:
			bump_thumbnail_generation(task_key)
			wait_thumbnail_task(task_key)
			assets.set_thumbnail_writing(logical, false)
			if FileAccess.file_exists(target):
				var delete_error := DirAccess.remove_absolute(target)
				if delete_error != OK:
					status_cb.call("save thumbnail delete failed: %s" % error_string(delete_error))
					return
			if raw_name != file_name:
				var raw_target: String = directory.path_join(raw_name)
				if FileAccess.file_exists(raw_target):
					var raw_delete_error := DirAccess.remove_absolute(raw_target)
					if raw_delete_error != OK:
						status_cb.call("save thumbnail delete failed: %s" % error_string(raw_delete_error))
						return
			invalidate_thumbnail_file(assets, logical, file_name)
			status_cb.call("save thumbnail deleted: %s" % file_name)


func run_thumbnail_write_worker(
		image: Image,
		target: String,
		task_key: String,
		gen: int,
		logical: String,
		file_name: String,
		refresh_slot: int,
		deferred_finish: bool,
		host: Node,
		assets: AssetDB,
		session: GameSessionController,
		status_cb: Callable,
		save_ui_active: bool
	) -> void:
	if not is_thumbnail_generation_current(task_key, gen):
		return
	if image.get_width() != 1024 or image.get_height() != 576:
		image.resize(1024, 576, Image.INTERPOLATE_BILINEAR)
	if not is_thumbnail_generation_current(task_key, gen):
		return
	var jpg_bytes := image.save_jpg_to_buffer(0.90)
	var ok := false
	if not jpg_bytes.is_empty() and is_thumbnail_generation_current(task_key, gen):
		ok = _AtomicFiles.write_bytes_atomic(target, jpg_bytes)
	if not is_thumbnail_generation_current(task_key, gen):
		return
	if deferred_finish and host != null:
		host.call_deferred("_on_thumbnail_write_completed", task_key, gen, logical, file_name, ok, refresh_slot)
	else:
		on_thumbnail_write_completed(task_key, gen, logical, file_name, ok, refresh_slot, assets, session, save_ui_active, status_cb)


func on_thumbnail_write_completed(
		task_key: String,
		gen: int,
		logical: String,
		file_name: String,
		ok: bool,
		refresh_slot: int,
		assets: AssetDB,
		session: GameSessionController,
		save_ui_active: bool,
		status_cb: Callable
	) -> void:
	if thumb_tasks.has(task_key):
		var entry: Variant = thumb_tasks[task_key]
		if entry is Dictionary and int(entry.get("gen", -1)) == gen:
			wait_thumbnail_task(task_key)
	if not is_thumbnail_generation_current(task_key, gen):
		return
	assets.set_thumbnail_writing(logical, false)
	if not ok:
		status_cb.call("save thumbnail failed: %s" % file_name)
		return
	invalidate_thumbnail_file(assets, logical, file_name)
	if _thumbnail_keys.has(AssetDB._tex_cache_key(logical)):
		_thumbnail_queue.push_front(logical)
	if refresh_slot > 0 and session != null and save_ui_active:
		session.RefreshSaveUiForSlot(refresh_slot)
	status_cb.call("save thumbnail written: %s" % file_name)


func defer_map_prefetch(map_id: int) -> void:
	if map_id == pending_map_id:
		return
	idle_prefetch_queue.clear()
	pending_map_id = map_id
	map_ready_frame = -1


func begin_stable_map(assets: AssetDB, vm: VmController, stage: PictureStage, _mobile: bool) -> void:
	var map_id := pending_map_id
	pending_map_id = -1
	if map_id == 1005:
		stage.trim_for_stable_bedroom()
	for candidate in MAP_SCENE_PREFETCH_CANDIDATES:
		_queue_idle_texture(assets, candidate)
	for candidate in MAP_AUDIO_PREFETCH_CANDIDATES:
		assets.prefetch_audio_async(candidate)
	if map_id != 1005:
		return
	var hour := int(vm.GetVar(4)) if vm != null else -1
	var allow_night_prefetch := assets != null and not assets.is_preload_suspended() \
		and assets.budget_bytes > 0 and assets.used_bytes < int(assets.budget_bytes * 0.70)
	if allow_night_prefetch and (hour >= 22 or (hour >= 0 and hour < 6)):
		for night_tex in NIGHT_UI_PREFETCH_CANDIDATES:
			_queue_idle_texture(assets, night_tex)
	var panel := "Picture/status_02.png" if vm != null and vm.GetVar(44) >= 1 else "Picture/status_01.png"
	_queue_idle_texture(assets, panel)
	for skill in STATUS_SKILL_PREFETCH_CANDIDATES:
		_queue_idle_texture(assets, skill)


func prefetch_battle_entry(assets: AssetDB) -> void:
	for i in range(BATTLE_ENTRY_PREFETCH_CANDIDATES.size() - 1, -1, -1):
		var path := BATTLE_ENTRY_PREFETCH_CANDIDATES[i]
		idle_prefetch_queue.erase(path)
		if not assets.has_cached(path, "texture") and assets.has_texture_candidate(path):
			idle_prefetch_queue.push_front(path)


func _queue_idle_texture(assets: AssetDB, path: String) -> void:
	if not idle_prefetch_queue.has(path) and not assets.has_cached(path, "texture") \
			and assets.has_texture_candidate(path):
		idle_prefetch_queue.append(path)


func pump_idle_asset_prefetches(assets: AssetDB, uploads_ready: bool) -> void:
	if _preserving_save_load_prefetch or not _save_slot_texture_keys.is_empty():
		return
	if uploads_ready:
		_commit_frame_uploads(assets, ALL_TEXTURE_KEYS)
	_dispatch_prefetches(assets, idle_prefetch_queue)


func _dispatch_prefetches(assets: AssetDB, queue: Array[String]) -> void:
	var dispatched := 0
	while not queue.is_empty() and dispatched < 4:
		var path := queue[0]
		if assets.has_cached(path, "texture"):
			queue.remove_at(0)
			continue
		if not assets.can_accept_prefetch():
			break
		queue.remove_at(0)
		assets.prefetch_texture_async(path)
		dispatched += 1


func _clear_thumbnail_page() -> void:
	thumbnail_page = -1
	_thumbnail_prefetch_epoch = -1
	_thumbnail_keys.clear()
	_thumbnail_queue.clear()


func sync_save_page_thumbnails(active: bool, assets: AssetDB, session: GameSessionController) -> void:
	var page := maxi(0, session.GetCommonEventSelf(131, 11)) if active else -1
	var epoch := assets._thumbnail_sync_epoch
	if page != thumbnail_page or epoch != _thumbnail_prefetch_epoch:
		if not _thumbnail_keys.is_empty():
			assets.cancel_texture_prefetches(_thumbnail_keys)
		_clear_thumbnail_page()
		if not active:
			return
		thumbnail_page = page
		var rows := int(session.GetCommonEventSelf(131, 27))
		if rows <= 0:
			rows = 4
		_thumbnail_prefetch_epoch = epoch
		var first := page * rows + 1
		var limit: int = _Scripts.play_overlays.MAX_VISIBLE_SAVE_SLOTS
		for slot in range(first, mini(first + rows, limit + 1)):
			var path := "Save/save%d.jpg" % slot
			_thumbnail_keys[AssetDB._tex_cache_key(path)] = true
			_thumbnail_queue.append(path)
	if _preserving_save_load_prefetch or not _save_slot_texture_keys.is_empty() or _thumbnail_keys.is_empty():
		return
	if assets.has_ready_prefetches():
		_commit_frame_uploads(assets, _thumbnail_keys)
	if not _thumbnail_queue.is_empty():
		_dispatch_prefetches(assets, _thumbnail_queue)


func prefetch_save_slot_assets(slot: int, assets: AssetDB, session: Object, overlays: Control) -> void:
	cancel_save_slot_prefetch(assets)
	if assets == null or session == null:
		return
	var tiles_path := AppPaths.package_root().path_join("game_data/map_tiles.json").simplify_path()
	session.WarmMapTilesAsync(tiles_path)
	var info: Dictionary = session.GetCachedSlotPrefetchAssets(slot)
	var map_id := int(info.get("map_id", -1))
	if map_id > 0:
		session.WarmMapProgramAsync(map_id)
	for path in info.get("pictures", []):
		if not path.is_empty() and not assets.has_cached(path, "texture"):
			save_slot_prefetch_queue.append(path)
			_save_slot_texture_keys[AssetDB._tex_cache_key(path)] = true
	for path in info.get("audio", []):
		if not path.is_empty():
			assets.prefetch_audio_async(path)
	pump_save_slot_prefetch(assets, overlays)


func _commit_frame_uploads(assets: AssetDB, keys: Dictionary) -> void:
	var frame := Engine.get_process_frames()
	if frame == _upload_frame:
		return
	_upload_frame = frame
	assets.commit_ready_prefetches_budgeted(2, IDLE_PREFETCH_UPLOAD_BUDGET_USEC, keys)


func prepare_confirmed_save_load(_assets: AssetDB) -> void:
	_preserving_save_load_prefetch = true


func _clear_save_slot_prefetch() -> void:
	_preserving_save_load_prefetch = false
	save_slot_prefetch_queue.clear()
	_save_slot_texture_keys.clear()


func cancel_save_slot_prefetch(assets: AssetDB) -> void:
	if assets != null and not _save_slot_texture_keys.is_empty():
		assets.cancel_texture_prefetches(_save_slot_texture_keys)
	_clear_save_slot_prefetch()


func reset_save_slot_prefetch(assets: AssetDB) -> void:
	if not _thumbnail_keys.is_empty():
		assets.cancel_texture_prefetches(_thumbnail_keys)
		_clear_thumbnail_page()
	# RestorePictures and the first post-load frame share the preview decodes.
	if _preserving_save_load_prefetch:
		_clear_save_slot_prefetch()
	else:
		cancel_save_slot_prefetch(assets)


func pump_save_slot_prefetch(assets: AssetDB, overlays: Control) -> void:
	if _preserving_save_load_prefetch:
		return
	if assets == null or overlays == null or not overlays.save_confirm_open():
		if not save_slot_prefetch_queue.is_empty() or not _save_slot_texture_keys.is_empty():
			cancel_save_slot_prefetch(assets)
		return
	if not _save_slot_texture_keys.is_empty() and assets.has_ready_prefetches():
		_commit_frame_uploads(assets, _save_slot_texture_keys)
	_dispatch_prefetches(assets, save_slot_prefetch_queue)


static func show_load_result_toast(default_msg: String, session: GameSessionController, toast_cb: Callable) -> void:
	var raw_warn: Variant = session.get("LastLoadWarning") if session != null else null
	var warn := "" if raw_warn == null else str(raw_warn)
	var from_backup := session != null and bool(session.LoadedFromBackup)
	if not warn.is_empty():
		# Preserve the 4500ms downgrade warning emitted by _on_load_completed() instead of overwriting it.
		if from_backup:
			toast_cb.call("主存档已损坏，已自动从上一代备份恢复；%s" % warn, 4500)
		return
	if from_backup:
		toast_cb.call("主存档已损坏，已自动从上一代备份恢复")
	else:
		toast_cb.call(default_msg)


func ensure_import_staging_queue() -> Object:
	if import_staging_queue == null:
		import_staging_queue = _Scripts.import_staging_queue.new()
	return import_staging_queue


func ensure_ios_import_bridge(is_ios: bool, overlays: Control) -> Object:
	if ios_import_bridge != null:
		return ios_import_bridge
	if overlays != null and overlays._ios_picker != null:
		return overlays._ios_picker
	if not is_ios:
		return null
	ios_import_bridge = _Scripts.ios_file_picker_bridge.new()
	return ios_import_bridge


func get_android_importer() -> Object:
	if android_importer_override != null:
		return android_importer_override
	if Engine.has_singleton("LwsmfAndroidImporter"):
		return Engine.get_singleton("LwsmfAndroidImporter")
	return null


# Godot 4 JNISingleton reports false for Java @UsedByGodot methods and plugin signals in has_method/has_signal.
static func is_jni_singleton(obj: Object) -> bool:
	return obj != null and (obj.get_class() == "JNISingleton" or obj.is_class("JNISingleton"))


static func android_plugin_can_call(obj: Object, method_name: String) -> bool:
	return obj != null and (is_jni_singleton(obj) or obj.has_method(method_name))


static func android_plugin_can_connect(obj: Object, signal_name: String) -> bool:
	return obj != null and (is_jni_singleton(obj) or obj.has_signal(signal_name))


func has_external_import_sources(is_ios: bool, overlays: Control) -> bool:
	return ensure_ios_import_bridge(is_ios, overlays) != null or get_android_importer() != null


func connect_android_importer_signal(callback: Callable) -> void:
	if android_importer_signal_connected:
		return
	var imp := get_android_importer()
	if android_plugin_can_connect(imp, "import_batch_ready"):
		if not imp.is_connected("import_batch_ready", callback):
			if imp.connect("import_batch_ready", callback) != OK:
				return
		android_importer_signal_connected = true


func run_startup_orphan_cleanup(session: GameSessionController, is_headless: bool) -> void:
	var save_dir: String = str(session.SaveDirectory) if session != null else ""
	_Scripts.save_transfer_archive.cleanup_stale_transfer_caches(save_dir)
	var q := ensure_import_staging_queue()
	if q == null or not q.has_method("CleanupOrphanStagingDirs"):
		return
	var staging_root := str(q.call("GetStagingRoot")) if q.has_method("GetStagingRoot") else ""
	if is_headless:
		q.call("CleanupOrphanStagingDirs", 24)
		return
	var queue_script := _Scripts.import_staging_queue
	orphan_cleanup_task_id = WorkerThreadPool.add_task(func() -> void:
		var bg_q: Object = queue_script.new()
		if not staging_root.is_empty() and bg_q.has_method("SetStagingRoot"):
			bg_q.call("SetStagingRoot", staging_root)
		bg_q.call("CleanupOrphanStagingDirs", 24)
	)


func poll_pending_import_batches(
		is_ios: bool,
		overlays: Control,
		connect_cb: Callable,
		present_cb: Callable
	) -> Array[Dictionary]:
	var queue := ensure_import_staging_queue()
	if queue == null:
		return []

	var ios_bridge := ensure_ios_import_bridge(is_ios, overlays)
	if ios_bridge != null and ios_bridge.has_method("PollPendingBatchJson"):
		var ios_json := str(ios_bridge.call("PollPendingBatchJson"))
		if not ios_json.is_empty() and queue.has_method("IngestExternalBatchJson"):
			queue.call("IngestExternalBatchJson", ios_json)

	connect_android_importer_signal(connect_cb)
	var android_imp := get_android_importer()
	if android_plugin_can_call(android_imp, "poll_pending_batches"):
		var android_json := str(android_imp.call("poll_pending_batches"))
		if not android_json.is_empty() and android_json != "[]" and queue.has_method("IngestExternalBatchJson"):
			queue.call("IngestExternalBatchJson", android_json)

	var next_batches: Array[Dictionary] = []
	if queue.has_method("PollPendingBatches"):
		var raw_var: Variant = queue.call("PollPendingBatches")
		if raw_var is Array:
			for item in raw_var:
				if item is Dictionary:
					next_batches.append(item)
	pending_import_batches = next_batches
	present_cb.call()
	return pending_import_batches


func can_present_pending_import_batch(
		faulted: bool,
		session: GameSessionController,
		overlays: Control,
		phase: String,
		app_paused: bool,
		splash_blocking: bool,
		transition_active: bool
	) -> bool:
	if faulted or session == null or overlays == null:
		return false
	if phase in ["boot", "bootstrap", "setup", "failed", "faulted"]:
		return false
	if app_paused or splash_blocking or transition_active:
		return false
	var picker_owner: String = overlays.pending_picker_owner() if overlays.has_method("pending_picker_owner") else ""
	if not picker_owner.is_empty() and overlays.has_method("is_blocking_modal_for_picker"):
		if bool(overlays.call("is_blocking_modal_for_picker", picker_owner)):
			return false
	elif overlays.is_modal_open() or overlays.fault_modal_visible():
		return false
	if not active_import_batch_id.is_empty():
		return false
	return true


func try_present_pending_import_batch(can_present: bool, overlays: Control, session: GameSessionController) -> void:
	if pending_import_batches.is_empty() or not can_present:
		return
	var batch_id := str(pending_import_batches[0].get("batch_id", "")).strip_edges()
	var picker_owner: String = overlays.pending_picker_owner() if overlays.has_method("pending_picker_owner") else ""
	if overlays.has_method("clear_pending_picker_owner"):
		overlays.call("clear_pending_picker_owner")
	var queue := ensure_import_staging_queue()
	var next_batch: Dictionary = queue.call("GetVerifiedPendingBatch", batch_id)
	if next_batch.is_empty():
		pending_import_batches.pop_front()
		return
	active_import_batch_id = batch_id
	pending_post_import_refresh = false
	if picker_owner == "mods" and overlays.mod_manager_open() and overlays.has_method("present_mod_import_batch"):
		overlays.call("present_mod_import_batch", next_batch)
		return
	overlays.open_save_transfer_for_batch(next_batch, session.SaveDirectory, session)


func ack_import_batch(batch_id: String, is_ios: bool, overlays: Control) -> bool:
	var clean_id := batch_id.strip_edges()
	if clean_id.is_empty():
		return false
	if active_import_batch_id == clean_id:
		active_import_batch_id = ""
	var remaining: Array[Dictionary] = []
	for item in pending_import_batches:
		if str(item.get("batch_id", "")) != clean_id:
			remaining.append(item)
	pending_import_batches = remaining

	var ok := true
	var queue := ensure_import_staging_queue()
	if queue != null and queue.has_method("AckImportBatch"):
		ok = bool(queue.call("AckImportBatch", clean_id)) and ok
	var ios_bridge := ensure_ios_import_bridge(is_ios, overlays)
	if ios_bridge != null and ios_bridge.has_method("AckPendingBatch"):
		ios_bridge.call("AckPendingBatch", clean_id)
	var android_imp := get_android_importer()
	if android_plugin_can_call(android_imp, "ack_batch"):
		android_imp.call("ack_batch", clean_id)
	return ok

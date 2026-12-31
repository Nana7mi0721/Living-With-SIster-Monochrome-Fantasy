class_name MobileDataBootstrap
extends Control
## First-run Android staging for the APK's raw mobile_data payload.
##
## Small JSON/schema payloads under res://mobile_data are copied to user://mobile_data
## on a worker thread once per staging_version, while media.pak (.blob.cfb) is read
## directly from res:// without duplicating ~750 MB.

signal completed(ok: bool)

const _BootSplashOverlayScript = preload("res://presentation_gd/BootSplashOverlay.gd")
const _AtomicFiles := preload("res://presentation_gd/AtomicFiles.gd")

const SOURCE_ROOT := "res://mobile_data"
const TARGET_ROOT := "user://mobile_data"
const MANIFEST_NAME := "mobile_data_manifest.json"
const MARKER_NAME := ".staging_version"
const CHUNK_BYTES := 1024 * 1024
const SPLASH_REVEAL_SPEED := 3.2

var source_root := SOURCE_ROOT
var target_root := TARGET_ROOT
var show_ui := true

var _manifest: Dictionary = {}
var _entries: Array = []
var _total_bytes := 0
var _copied_bytes := 0
var _running := false

var _mutex := Mutex.new()
var _worker_thread: Thread = null
var _abort_requested := false
var _worker_done := false
var _worker_ok := false
var _worker_error := ""

var _splash_stage: Control
var _splash_dual: Control
var _splash_base_rect: TextureRect
var _splash_reveal_clip: Control
var _splash_progress_rect: TextureRect
var _splash_target_progress := 0.0
var _splash_display_progress := 0.0
var _bar: ProgressBar
var _status: Label
var _retry: Button


static func needs_bootstrap(is_android: bool = OS.has_feature("android"), src_root: String = SOURCE_ROOT, dst_root: String = TARGET_ROOT) -> bool:
	if not is_android:
		return false
	return not is_staged(src_root, dst_root)


static func source_manifest_path(root := SOURCE_ROOT) -> String:
	return root.path_join(MANIFEST_NAME)


static func target_manifest_path(root := TARGET_ROOT) -> String:
	return root.path_join(MANIFEST_NAME)


static func is_staged(src_root := SOURCE_ROOT, dst_root := TARGET_ROOT) -> bool:
	var manifest := _read_manifest(src_root)
	if manifest.is_empty():
		return false
	var version := str(manifest.get("staging_version", "")).strip_edges()
	if version.is_empty():
		return false
	var dst_abs := _resolve_root_abs(dst_root)
	if dst_abs.is_empty() or not DirAccess.dir_exists_absolute(dst_abs):
		return false
	var marker_path := dst_root.path_join(MARKER_NAME)
	if not FileAccess.file_exists(marker_path):
		return false
	var marker := FileAccess.get_file_as_string(marker_path).strip_edges()
	if marker != version:
		return false
	var dst_manifest := _read_manifest_file(target_manifest_path(dst_root))
	if not _verify_manifest_integrity(manifest, dst_manifest):
		return false
	var entries = manifest.get("files", [])
	if not entries is Array or entries.is_empty():
		return false
	for entry in entries:
		if not entry is Dictionary:
			return false
		var expected_bytes := _entry_expected_bytes(entry)
		if expected_bytes < 0:
			return false
		var logical := str(entry.get("logical", ""))
		if not _safe_relative(logical):
			return false
		var expected_sha := str(entry.get("sha256", "")).strip_edges().to_lower()
		if not expected_sha.is_empty() and not _is_valid_sha256_hex(expected_sha):
			return false
		if bool(entry.get("direct_res", false)):
			var staged := str(entry.get("staged", ""))
			if not _safe_relative(staged):
				return false
			# The staging version marker already pins the packaged payload, so a direct
			# resource only needs its size; re-hashing media.pak on every boot is wasteful.
			if not _verify_file_match(src_root.path_join(staged), expected_bytes, "", true):
				return false
			continue
		if not _verify_file_match(dst_root.path_join(logical), expected_bytes, expected_sha, false):
			return false
	return true


static func _entry_expected_bytes(entry: Dictionary) -> int:
	if not entry.has("bytes"):
		return -1
	var raw: Variant = entry["bytes"]
	if typeof(raw) != TYPE_INT and typeof(raw) != TYPE_FLOAT:
		return -1
	var count := int(raw)
	return count if count >= 0 else -1


## Cheap completeness gate for a finished staging run: the packaged payload is pinned by
## the staging version marker, so the copied files do not need a second hash pass.
static func _staging_markers_present(src_root: String, dst_root: String, version: String) -> bool:
	var manifest := _read_manifest(src_root)
	if manifest.is_empty():
		return false
	var staging_version := str(manifest.get("staging_version", "")).strip_edges()
	if staging_version.is_empty() or staging_version != version.strip_edges():
		return false
	var marker_path := dst_root.path_join(MARKER_NAME)
	if not FileAccess.file_exists(marker_path):
		return false
	if FileAccess.get_file_as_string(marker_path).strip_edges() != staging_version:
		return false
	var dst_manifest := _read_manifest_file(target_manifest_path(dst_root))
	if dst_manifest.is_empty():
		return false
	return str(dst_manifest.get("staging_version", "")).strip_edges() == staging_version


static func _read_manifest(root: String) -> Dictionary:
	var path := source_manifest_path(root)
	if not FileAccess.file_exists(path):
		return {}
	var file := FileAccess.open(path, FileAccess.READ)
	if file == null:
		return {}
	var parsed = JSON.parse_string(file.get_as_text())
	file.close()
	return parsed if parsed is Dictionary else {}


static func _safe_relative(rel: String) -> bool:
	if rel.is_empty() or rel.begins_with("/") or rel.contains("\\"):
		return false
	var parts := rel.split("/", false)
	if parts.is_empty():
		return false
	for part in parts:
		if part.is_empty() or part == "." or part == "..":
			return false
	return true


func _ready() -> void:
	set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
	mouse_filter = Control.MOUSE_FILTER_STOP
	z_index = 200
	if show_ui:
		_apply_bootstrap_theme()
		_build_ui()
	call_deferred("_begin")


func _exit_tree() -> void:
	_running = false
	_mutex.lock()
	_abort_requested = true
	_mutex.unlock()
	_join_worker()


func _join_worker() -> void:
	if _worker_thread != null:
		if _worker_thread.is_started():
			_worker_thread.wait_to_finish()
		_worker_thread = null


## Uses a system CJK fallback directly so UiSkin does not cache the fallback font
## before media.pak (containing Lolita.ttf) has been extracted.
func _apply_bootstrap_theme() -> void:
	var sys := SystemFont.new()
	sys.font_names = PackedStringArray([
		"Noto Sans CJK SC",
		"Noto Sans SC",
		"Droid Sans Fallback",
		"MiSans",
		"PingFang SC",
		"Microsoft YaHei UI",
		"Microsoft YaHei",
		"Source Han Sans SC",
		"sans-serif",
	])
	sys.allow_system_fallback = true
	sys.subpixel_positioning = TextServer.SUBPIXEL_POSITIONING_DISABLED
	sys.hinting = TextServer.HINTING_LIGHT
	var ui_theme := Theme.new()
	ui_theme.default_font = sys
	theme = ui_theme


func _build_ui() -> void:
	var dim := ColorRect.new()
	dim.color = Color(0, 0, 0, 1)
	dim.set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
	add_child(dim)

	var center := CenterContainer.new()
	center.set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
	add_child(center)

	var root_column := VBoxContainer.new()
	root_column.alignment = BoxContainer.ALIGNMENT_CENTER
	root_column.add_theme_constant_override("separation", 18)
	center.add_child(root_column)

	var boot_script: Script = _BootSplashOverlayScript as Script
	var dual_cls: Variant = boot_script.get_script_constant_map().get("DualLogoReveal", null) if boot_script != null else null
	if dual_cls != null:
		_splash_dual = dual_cls.new()
		_splash_dual.custom_minimum_size = Vector2(384, 216)
		_splash_dual.size = Vector2(384, 216)
		_splash_dual.size_flags_horizontal = Control.SIZE_SHRINK_CENTER
		_splash_dual.mouse_filter = Control.MOUSE_FILTER_IGNORE
		_splash_stage = _splash_dual
		root_column.add_child(_splash_dual)
		_splash_dual.resized.connect(_sync_splash_reveal)
		_load_splash_textures()
		_sync_splash_reveal()
	else:
		_splash_stage = Control.new()
		_splash_stage.custom_minimum_size = Vector2(384, 216)
		_splash_stage.size = Vector2(384, 216)
		_splash_stage.size_flags_horizontal = Control.SIZE_SHRINK_CENTER
		_splash_stage.mouse_filter = Control.MOUSE_FILTER_IGNORE
		root_column.add_child(_splash_stage)

		_splash_base_rect = TextureRect.new()
		_splash_base_rect.expand_mode = TextureRect.EXPAND_IGNORE_SIZE
		_splash_base_rect.stretch_mode = TextureRect.STRETCH_KEEP_ASPECT_CENTERED
		_splash_base_rect.set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
		_splash_base_rect.mouse_filter = Control.MOUSE_FILTER_IGNORE
		_splash_stage.add_child(_splash_base_rect)

		_splash_reveal_clip = Control.new()
		_splash_reveal_clip.clip_contents = true
		_splash_reveal_clip.position = Vector2.ZERO
		_splash_reveal_clip.size = Vector2(0.0, 216.0)
		_splash_reveal_clip.mouse_filter = Control.MOUSE_FILTER_IGNORE
		_splash_stage.add_child(_splash_reveal_clip)

		_splash_progress_rect = TextureRect.new()
		_splash_progress_rect.expand_mode = TextureRect.EXPAND_IGNORE_SIZE
		_splash_progress_rect.stretch_mode = TextureRect.STRETCH_KEEP_ASPECT_CENTERED
		_splash_progress_rect.position = Vector2.ZERO
		_splash_progress_rect.size = Vector2(384.0, 216.0)
		_splash_progress_rect.mouse_filter = Control.MOUSE_FILTER_IGNORE
		_splash_reveal_clip.add_child(_splash_progress_rect)

		_splash_stage.resized.connect(_sync_splash_reveal)
		_load_splash_textures()
		_splash_stage.visible = _splash_base_rect.texture != null
		_sync_splash_reveal()

	var panel := PanelContainer.new()
	panel.custom_minimum_size = Vector2(720, 0)
	root_column.add_child(panel)

	var margin := MarginContainer.new()
	for side in ["left", "right"]:
		margin.add_theme_constant_override("margin_" + side, 28)
	margin.add_theme_constant_override("margin_top", 24)
	margin.add_theme_constant_override("margin_bottom", 24)
	panel.add_child(margin)

	var column := VBoxContainer.new()
	column.add_theme_constant_override("separation", 12)
	margin.add_child(column)

	var title := Label.new()
	title.text = "首次启动：正在准备游戏数据"
	title.add_theme_font_size_override("font_size", 24)
	column.add_child(title)

	var intro := Label.new()
	intro.text = "首次启动仅需准备轻量游戏配置数据，大型媒体包将直接从安装包内免拷贝读取，不会额外占用 750 MB 空间。请保持应用在前台，之后启动不会重复准备。"
	intro.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	intro.custom_minimum_size = Vector2(0, 54)
	column.add_child(intro)

	_bar = ProgressBar.new()
	_bar.min_value = 0
	_bar.max_value = 100
	_bar.value = 0
	_bar.show_percentage = false
	_bar.custom_minimum_size = Vector2(0, 22)
	column.add_child(_bar)

	_status = Label.new()
	_status.text = "准备开始…"
	_status.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	column.add_child(_status)

	_retry = Button.new()
	_retry.text = "重试解压"
	_retry.visible = false
	_retry.pressed.connect(_retry_copy)
	column.add_child(_retry)


func _begin() -> void:
	if _running:
		return
	_join_worker()
	_running = true
	_entries.clear()
	_mutex.lock()
	_total_bytes = 0
	_copied_bytes = 0
	_abort_requested = false
	_worker_done = false
	_worker_ok = false
	_worker_error = ""
	_mutex.unlock()

	var target_abs := _resolve_root_abs(target_root)
	var staging_abs := staging_root_for(target_root)
	var prev_abs := prev_root_for(target_root)
	if target_abs.is_empty() or staging_abs.is_empty() or prev_abs.is_empty():
		_fail("mobile_data 目标路径无效。")
		return

	if _retry != null:
		_retry.visible = false
	_set_progress(0, 0)
	set_process(true)

	# Perform manifest parsing and source file pre-scan inside worker phase 1
	# so the main thread does not block on asset I/O.
	var job := {
		"source_root": source_root,
		"target_abs_root": target_abs,
		"staging_abs_root": staging_abs,
		"prev_abs_root": prev_abs,
		"manifest_dst_abs": staging_abs.path_join(MANIFEST_NAME),
		"marker_dst_abs": staging_abs.path_join(MARKER_NAME),
		"simulate_swap_fail": bool(get_meta("_simulate_swap_failure", false)),
	}
	_worker_thread = Thread.new()
	if _worker_thread.start(_worker_run.bind(job)) != OK:
		_worker_thread = null
		_fail("无法启动后台数据准备线程。")


func _is_abort_requested() -> bool:
	_mutex.lock()
	var aborted := _abort_requested
	_mutex.unlock()
	return aborted


func _finish_worker(ok: bool, error_msg: String = "") -> void:
	_mutex.lock()
	_worker_done = true
	_worker_ok = ok
	_worker_error = error_msg
	_mutex.unlock()
	if not _is_abort_requested():
		call_deferred("_on_worker_finished")


func _worker_run(job: Dictionary) -> void:
	if _is_abort_requested():
		return
	var job_source_root: String = str(job.get("source_root", SOURCE_ROOT))
	var manifest_src_path := source_manifest_path(job_source_root)
	if not FileAccess.file_exists(manifest_src_path):
		_finish_worker(false, "安装包内缺少游戏数据包清单（%s），请重新安装完整 APK。" % MANIFEST_NAME)
		return
	var manifest_text := FileAccess.get_file_as_string(manifest_src_path)
	if manifest_text.is_empty():
		_finish_worker(false, "无法读取 mobile_data 清单文本。")
		return
	var parsed_manifest: Variant = JSON.parse_string(manifest_text)
	if not (parsed_manifest is Dictionary) or (parsed_manifest as Dictionary).is_empty():
		_finish_worker(false, "安装包内缺少可读取的 %s。" % MANIFEST_NAME)
		return
	var manifest: Dictionary = parsed_manifest
	var version := str(manifest.get("staging_version", "")).strip_edges()
	if version.is_empty():
		_finish_worker(false, "mobile_data 清单缺少 staging_version。")
		return
	var entries: Variant = manifest.get("files", [])
	if not (entries is Array) or (entries as Array).is_empty():
		_finish_worker(false, "mobile_data 清单没有文件项。")
		return

	var target_abs: String = job.get("target_abs_root", "")
	var staging_abs: String = job.get("staging_abs_root", "")
	var prev_abs: String = job.get("prev_abs_root", "")
	var copy_jobs: Array[Dictionary] = []
	var direct_checks: Array[Dictionary] = []
	var scan_total_bytes := 0
	for entry in (entries as Array):
		if _is_abort_requested():
			return
		if not (entry is Dictionary):
			_finish_worker(false, "mobile_data 清单格式错误。")
			return
		var expected_bytes := _entry_expected_bytes(entry)
		if expected_bytes < 0:
			_finish_worker(false, "mobile_data 清单缺少有效的文件大小。")
			return
		var logical := str(entry.get("logical", ""))
		var staged := str(entry.get("staged", ""))
		if not _safe_relative(logical) or not _safe_relative(staged):
			_finish_worker(false, "mobile_data 清单包含非法路径：%s" % logical)
			return
		var expected_sha := str(entry.get("sha256", "")).strip_edges().to_lower()
		if not expected_sha.is_empty() and not _is_valid_sha256_hex(expected_sha):
			_finish_worker(false, "mobile_data 清单包含无效的摘要格式：%s" % logical)
			return
		var source_path := job_source_root.path_join(staged)
		if not FileAccess.file_exists(source_path):
			_finish_worker(false, "安装包内缺少资源：%s" % staged)
			return
		var source_file := FileAccess.open(source_path, FileAccess.READ)
		if source_file == null:
			_finish_worker(false, "无法读取安装包资源：%s" % staged)
			return
		var src_len := source_file.get_length()
		source_file.close()
		var direct_res := bool(entry.get("direct_res", false))
		if direct_res:
			if src_len != expected_bytes:
				_finish_worker(false, "安装包资源大小不符：%s" % staged)
				return
			if not expected_sha.is_empty():
				scan_total_bytes += src_len
				direct_checks.append({
					"staged": staged,
					"src_path": source_path,
					"expected_bytes": expected_bytes,
					"expected_sha256": expected_sha,
				})
		else:
			if src_len != expected_bytes:
				_finish_worker(false, "安装包资源大小不符：%s" % staged)
				return
			scan_total_bytes += src_len
			var dst_abs := staging_abs.path_join(logical)
			copy_jobs.append({
				"logical": logical,
				"staged": staged,
				"expected_bytes": expected_bytes,
				"expected_sha256": expected_sha,
				"src_path": source_path,
				"dst_abs": dst_abs,
				"dir_abs": dst_abs.get_base_dir(),
			})

	_mutex.lock()
	_manifest = manifest.duplicate(true)
	_entries = (entries as Array).duplicate(true)
	_total_bytes = scan_total_bytes
	_mutex.unlock()

	if _is_abort_requested():
		return
	if not DirAccess.dir_exists_absolute(target_abs) and DirAccess.dir_exists_absolute(prev_abs):
		if DirAccess.rename_absolute(prev_abs, target_abs) != OK:
			_finish_worker(false, "无法从上次中断的备份恢复数据目录。")
			return
	if DirAccess.dir_exists_absolute(prev_abs):
		_AtomicFiles.remove_dir_recursive(prev_abs)
	if DirAccess.dir_exists_absolute(staging_abs):
		_AtomicFiles.remove_dir_recursive(staging_abs)
	if DirAccess.make_dir_recursive_absolute(staging_abs) != OK:
		_finish_worker(false, "无法创建数据暂存目录。")
		return

	for raw_item in copy_jobs:
		if _is_abort_requested():
			_AtomicFiles.remove_dir_recursive(staging_abs)
			return
		var item: Dictionary = raw_item
		var logical: String = item["logical"]
		var staged: String = item["staged"]
		var src_path: String = item["src_path"]
		var dst_abs: String = item["dst_abs"]
		var dir_abs: String = item["dir_abs"]
		var expected_bytes: int = item["expected_bytes"]
		var expected_sha: String = item.get("expected_sha256", "")

		if DirAccess.make_dir_recursive_absolute(dir_abs) != OK:
			_AtomicFiles.remove_dir_recursive(staging_abs)
			_finish_worker(false, "无法创建数据目录：%s" % logical.get_base_dir())
			return

		var src := FileAccess.open(src_path, FileAccess.READ)
		if src == null:
			_AtomicFiles.remove_dir_recursive(staging_abs)
			_finish_worker(false, "无法读取安装包资源：%s" % staged)
			return
		var dst := FileAccess.open(dst_abs, FileAccess.WRITE)
		if dst == null:
			src.close()
			_AtomicFiles.remove_dir_recursive(staging_abs)
			_finish_worker(false, "无法写入数据，可能是存储空间不足。")
			return

		var hasher: HashingContext = HashingContext.new() if not expected_sha.is_empty() else null
		if hasher != null and hasher.start(HashingContext.HASH_SHA256) != OK:
			src.close()
			dst.close()
			_AtomicFiles.remove_dir_recursive(staging_abs)
			_finish_worker(false, "无法初始化数据摘要校验：%s" % logical)
			return

		var remaining := src.get_length()
		while remaining > 0:
			if _is_abort_requested():
				src.close()
				dst.close()
				_AtomicFiles.remove_dir_recursive(staging_abs)
				return
			var to_read := remaining if remaining < CHUNK_BYTES else CHUNK_BYTES
			var chunk: PackedByteArray = src.get_buffer(to_read)
			var src_err := src.get_error()
			if chunk.size() != to_read or (src_err != OK and src_err != ERR_FILE_EOF):
				src.close()
				dst.close()
				_AtomicFiles.remove_dir_recursive(staging_abs)
				_finish_worker(false, "读取安装包资源失败：%s" % logical)
				return
			if not dst.store_buffer(chunk) or dst.get_error() != OK:
				src.close()
				dst.close()
				_AtomicFiles.remove_dir_recursive(staging_abs)
				_finish_worker(false, "写入数据失败，可能是存储空间不足。")
				return
			if hasher != null and hasher.update(chunk) != OK:
				src.close()
				dst.close()
				_AtomicFiles.remove_dir_recursive(staging_abs)
				_finish_worker(false, "更新数据摘要校验失败：%s" % logical)
				return
			remaining -= chunk.size()
			_mutex.lock()
			_copied_bytes += chunk.size()
			_mutex.unlock()

		dst.flush()
		var flush_err := dst.get_error()
		src.close()
		dst.close()
		if flush_err != OK:
			_AtomicFiles.remove_dir_recursive(staging_abs)
			_finish_worker(false, "刷新数据文件失败：%s" % logical)
			return

		var file := FileAccess.open(dst_abs, FileAccess.READ)
		if file == null:
			_AtomicFiles.remove_dir_recursive(staging_abs)
			_finish_worker(false, "解压后文件缺失：%s" % logical)
			return
		var actual := file.get_length()
		file.close()
		if actual != expected_bytes:
			_AtomicFiles.remove_dir_recursive(staging_abs)
			_finish_worker(false, "解压后文件大小不符：%s" % logical)
			return
		if hasher != null:
			var actual_sha := hasher.finish().hex_encode().to_lower()
			if actual_sha != expected_sha:
				_AtomicFiles.remove_dir_recursive(staging_abs)
				_finish_worker(false, "解压后文件摘要校验失败：%s" % logical)
				return

	for raw_direct in direct_checks:
		if _is_abort_requested():
			_AtomicFiles.remove_dir_recursive(staging_abs)
			return
		var d_item: Dictionary = raw_direct
		var d_sha: String = str(d_item.get("expected_sha256", ""))
		if not d_sha.is_empty():
			var actual_d_sha := _file_sha256_abortable(str(d_item.get("src_path", "")))
			if actual_d_sha.is_empty() and _is_abort_requested():
				_AtomicFiles.remove_dir_recursive(staging_abs)
				return
			if actual_d_sha != d_sha:
				_AtomicFiles.remove_dir_recursive(staging_abs)
				_finish_worker(false, "安装包资源摘要校验失败：%s" % str(d_item.get("staged", "")))
				return

	if _is_abort_requested():
		_AtomicFiles.remove_dir_recursive(staging_abs)
		return
	if DirAccess.dir_exists_absolute(target_abs):
		if not _preserve_save_trees(target_abs, staging_abs):
			_AtomicFiles.remove_dir_recursive(staging_abs)
			_finish_worker(false, "备份现有存档目录失败。")
			return

	_prune_stale_files(staging_abs, manifest)

	if not _write_text_atomic_abs(job["manifest_dst_abs"], manifest_text):
		_AtomicFiles.remove_dir_recursive(staging_abs)
		_finish_worker(false, "无法写入 mobile_data 清单。")
		return
	if not _write_text_atomic_abs(job["marker_dst_abs"], version + "\n"):
		_AtomicFiles.remove_dir_recursive(staging_abs)
		_finish_worker(false, "无法写入数据版本标记。")
		return
	# The worker already verified every copied file and every direct resource, so the
	# final gate only checks the staged manifest and the version marker.
	if not _staging_markers_present(job_source_root, staging_abs, version):
		_AtomicFiles.remove_dir_recursive(staging_abs)
		_finish_worker(false, "暂存数据完整性校验失败。")
		return

	if _is_abort_requested():
		_AtomicFiles.remove_dir_recursive(staging_abs)
		return
	var swap_res := _swap_staging_dir(staging_abs, target_abs, prev_abs, bool(job.get("simulate_swap_fail", false)))
	if not bool(swap_res.get("ok", false)):
		_finish_worker(false, str(swap_res.get("error", "原子升级目录切换失败。")))
		return

	_finish_worker(true)


func _load_splash_textures() -> void:
	var pair: Dictionary = _BootSplashOverlayScript.load_logo_pair(null)
	var base_tex: Texture2D = pair.get("base", null)
	var prog_tex: Texture2D = pair.get("progress", null)
	if _splash_dual != null:
		_splash_dual.call("set_textures", base_tex, prog_tex)
		_splash_dual.visible = base_tex != null
		return
	if _splash_base_rect != null:
		_splash_base_rect.texture = base_tex
	if _splash_progress_rect != null:
		_splash_progress_rect.texture = prog_tex
	if _splash_reveal_clip != null:
		_splash_reveal_clip.visible = prog_tex != null


func _sync_splash_reveal() -> void:
	if _splash_dual != null:
		_splash_dual.call("set_reveal_progress", clampf(_splash_display_progress, 0.0, 1.0))
		_splash_dual.call("sync_geometry", _splash_dual.custom_minimum_size)
		return
	if _splash_stage == null:
		return
	var stage_size := _splash_stage.size
	if stage_size.x <= 0.0 or stage_size.y <= 0.0:
		stage_size = _splash_stage.custom_minimum_size
	if _splash_progress_rect != null:
		_splash_progress_rect.position = Vector2.ZERO
		_splash_progress_rect.size = stage_size
	if _splash_reveal_clip != null:
		_splash_reveal_clip.position = Vector2.ZERO
		_splash_reveal_clip.size = Vector2(stage_size.x * clampf(_splash_display_progress, 0.0, 1.0), stage_size.y)


func _process(delta: float) -> void:
	if absf(_splash_display_progress - _splash_target_progress) > 0.0001:
		_splash_display_progress = move_toward(_splash_display_progress, _splash_target_progress, maxf(delta, 0.0) * SPLASH_REVEAL_SPEED)
		_sync_splash_reveal()
	if not _running:
		return
	_mutex.lock()
	var copied := _copied_bytes
	var total := _total_bytes
	_mutex.unlock()
	_set_progress(copied, total)


func _on_worker_finished() -> void:
	_join_worker()
	if not _running:
		return
	_mutex.lock()
	var ok := _worker_ok
	var err := _worker_error
	var total := _total_bytes
	_mutex.unlock()
	if not ok:
		_fail(err)
		return
	_running = false
	set_process(false)
	_set_progress(total, total)
	_splash_display_progress = 1.0
	_sync_splash_reveal()
	if _status != null:
		_status.text = "数据准备完成，正在进入游戏…"
	completed.emit(true)


var _last_progress_tenths := -1


func _set_progress(done_bytes: int, total_bytes: int = -1) -> void:
	var eff_total := _total_bytes if total_bytes < 0 else total_bytes
	var ratio := 1.0 if eff_total <= 0 else clampf(float(done_bytes) / float(eff_total), 0.0, 1.0)
	_splash_target_progress = ratio
	_sync_splash_reveal()
	if _bar != null:
		_bar.value = 100.0 * ratio
	if _status != null and eff_total > 0:
		var tenths := int(round((float(done_bytes) / 1048576.0) * 10.0))
		if tenths != _last_progress_tenths:
			_last_progress_tenths = tenths
			_status.text = "已准备 %.1f / %.1f MB" % [
				float(done_bytes) / 1048576.0,
				float(eff_total) / 1048576.0,
			]


static func _resolve_root_abs(root: String) -> String:
	var clean := root.strip_edges()
	if clean.is_empty():
		return ""
	var abs_path := ProjectSettings.globalize_path(clean) if clean.contains("://") else clean
	return abs_path.rstrip("/\\")


static func staging_root_for(dst_root: String = TARGET_ROOT) -> String:
	var abs_target := _resolve_root_abs(dst_root)
	return "" if abs_target.is_empty() else (abs_target + ".staging")


static func prev_root_for(dst_root: String = TARGET_ROOT) -> String:
	var abs_target := _resolve_root_abs(dst_root)
	return "" if abs_target.is_empty() else (abs_target + ".prev")


static func _read_manifest_file(path: String) -> Dictionary:
	if not FileAccess.file_exists(path):
		return {}
	var file := FileAccess.open(path, FileAccess.READ)
	if file == null:
		return {}
	var parsed = JSON.parse_string(file.get_as_text())
	file.close()
	return parsed if parsed is Dictionary else {}


static func _is_valid_sha256_hex(hex_str: String) -> bool:
	if hex_str.length() != 64:
		return false
	for i in range(64):
		var c := hex_str.unicode_at(i)
		var is_hex := (c >= 48 and c <= 57) or (c >= 65 and c <= 70) or (c >= 97 and c <= 102)
		if not is_hex:
			return false
	return true


static func _file_sha256(path: String) -> String:
	return _file_sha256_impl(path, Callable(), Callable())


func _file_sha256_abortable(path: String) -> String:
	return _file_sha256_impl(path, Callable(self, "_is_abort_requested"), Callable(self, "_add_copied_progress"))


func _add_copied_progress(n: int) -> void:
	_mutex.lock()
	_copied_bytes = mini(_copied_bytes + n, _total_bytes) if _total_bytes > 0 else (_copied_bytes + n)
	_mutex.unlock()


static func _file_sha256_impl(path: String, should_abort: Callable, on_progress: Callable) -> String:
	var f := FileAccess.open(path, FileAccess.READ)
	if f == null:
		return ""
	var ctx := HashingContext.new()
	if ctx.start(HashingContext.HASH_SHA256) != OK:
		f.close()
		return ""
	var remaining := f.get_length()
	while remaining > 0:
		if should_abort.is_valid() and bool(should_abort.call()):
			f.close()
			return ""
		var to_read := remaining if remaining < CHUNK_BYTES else CHUNK_BYTES
		var buf := f.get_buffer(to_read)
		var err := f.get_error()
		if buf.size() != to_read or (err != OK and err != ERR_FILE_EOF):
			f.close()
			return ""
		if ctx.update(buf) != OK:
			f.close()
			return ""
		remaining -= buf.size()
		if on_progress.is_valid():
			on_progress.call(buf.size())
	f.close()
	return ctx.finish().hex_encode().to_lower()


static func _verify_file_match(path: String, expected_bytes: int, expected_sha: String, allow_larger: bool) -> bool:
	if not FileAccess.file_exists(path):
		return false
	var f := FileAccess.open(path, FileAccess.READ)
	if f == null:
		return false
	var actual := f.get_length()
	f.close()
	if actual != expected_bytes:
		return false
	if not expected_sha.is_empty():
		return _file_sha256(path) == expected_sha
	return true


static func _verify_manifest_integrity(src_manifest: Dictionary, dst_manifest: Dictionary) -> bool:
	if src_manifest.is_empty() or dst_manifest.is_empty():
		return false
	var src_ver := str(src_manifest.get("staging_version", "")).strip_edges()
	var dst_ver := str(dst_manifest.get("staging_version", "")).strip_edges()
	if src_ver.is_empty() or dst_ver != src_ver:
		return false
	for str_key in ["schema", "version"]:
		if src_manifest.has(str_key) and str(dst_manifest.get(str_key, "")) != str(src_manifest.get(str_key, "")):
			return false
	if src_manifest.has("schema_version") and int(dst_manifest.get("schema_version", -1)) != int(src_manifest.get("schema_version", -1)):
		return false
	if src_manifest.has("payload_digest"):
		var src_dig := str(src_manifest.get("payload_digest", "")).strip_edges().to_lower()
		var dst_dig := str(dst_manifest.get("payload_digest", "")).strip_edges().to_lower()
		if src_dig.is_empty() or dst_dig != src_dig:
			return false
	var src_files = src_manifest.get("files", [])
	var dst_files = dst_manifest.get("files", [])
	if not src_files is Array or not dst_files is Array or src_files.is_empty() or src_files.size() != dst_files.size():
		return false
	for i in range(src_files.size()):
		var s = src_files[i]
		var d = dst_files[i]
		if not s is Dictionary or not d is Dictionary:
			return false
		if str(s.get("logical", "")) != str(d.get("logical", "")):
			return false
		if str(s.get("staged", "")) != str(d.get("staged", "")):
			return false
		var s_bytes := _entry_expected_bytes(s)
		var d_bytes := _entry_expected_bytes(d)
		if s_bytes < 0 or s_bytes != d_bytes:
			return false
		if bool(s.get("direct_res", false)) != bool(d.get("direct_res", false)):
			return false
		if str(s.get("sha256", "")).strip_edges().to_lower() != str(d.get("sha256", "")).strip_edges().to_lower():
			return false
	return true


static func _copy_file_checked(src_path: String, dst_path: String) -> bool:
	var dir_abs := dst_path.get_base_dir()
	if not dir_abs.is_empty() and DirAccess.make_dir_recursive_absolute(dir_abs) != OK:
		return false
	var src := FileAccess.open(src_path, FileAccess.READ)
	if src == null:
		return false
	var expected_len := src.get_length()
	var dst := FileAccess.open(dst_path, FileAccess.WRITE)
	if dst == null:
		src.close()
		return false
	var remaining := expected_len
	while remaining > 0:
		var to_read := remaining if remaining < CHUNK_BYTES else CHUNK_BYTES
		var chunk := src.get_buffer(to_read)
		var src_err := src.get_error()
		if chunk.size() != to_read or (src_err != OK and src_err != ERR_FILE_EOF):
			src.close()
			dst.close()
			return false
		if not dst.store_buffer(chunk) or dst.get_error() != OK:
			src.close()
			dst.close()
			return false
		remaining -= chunk.size()
	dst.flush()
	var flush_err := dst.get_error()
	src.close()
	dst.close()
	if flush_err != OK:
		return false
	var check_f := FileAccess.open(dst_path, FileAccess.READ)
	if check_f == null:
		return false
	var actual_len := check_f.get_length()
	check_f.close()
	return actual_len == expected_len


static func _copy_tree_checked(src_dir: String, dst_dir: String) -> bool:
	if DirAccess.make_dir_recursive_absolute(dst_dir) != OK:
		return false
	var dir := DirAccess.open(src_dir)
	if dir == null:
		return false
	dir.include_hidden = true
	if dir.list_dir_begin() != OK:
		return false
	var entry := dir.get_next()
	var subdirs: Array[String] = []
	var files: Array[String] = []
	while entry != "":
		if entry != "." and entry != "..":
			if dir.current_is_dir():
				subdirs.append(entry)
			else:
				files.append(entry)
		entry = dir.get_next()
	dir.list_dir_end()
	for sub in subdirs:
		if not _copy_tree_checked(src_dir.path_join(sub), dst_dir.path_join(sub)):
			return false
	for fname in files:
		if not _copy_file_checked(src_dir.path_join(fname), dst_dir.path_join(fname)):
			return false
	return true


static func _preserve_save_trees(src_dir: String, dst_dir: String) -> bool:
	var dir := DirAccess.open(src_dir)
	if dir == null:
		return false
	dir.include_hidden = true
	var subdirs: Array[String] = []
	if dir.list_dir_begin() != OK:
		return false
	var entry := dir.get_next()
	while entry != "":
		if entry != "." and entry != ".." and dir.current_is_dir():
			subdirs.append(entry)
		entry = dir.get_next()
	dir.list_dir_end()
	for sub in subdirs:
		var child_src := src_dir.path_join(sub)
		var child_dst := dst_dir.path_join(sub)
		if sub.to_lower() == "save":
			if not _copy_tree_checked(child_src, child_dst):
				return false
		else:
			if not _preserve_save_trees(child_src, child_dst):
				return false
	return true


static func _swap_staging_dir(staging_abs: String, target_abs: String, prev_abs: String, simulate_swap_fail: bool = false) -> Dictionary:
	var had_target := DirAccess.dir_exists_absolute(target_abs)
	if had_target:
		if DirAccess.dir_exists_absolute(prev_abs):
			_AtomicFiles.remove_dir_recursive(prev_abs)
		if DirAccess.rename_absolute(target_abs, prev_abs) != OK:
			_AtomicFiles.remove_dir_recursive(staging_abs)
			return {"ok": false, "error": "无法备份现有数据目录以进行原子升级。"}
	else:
		var parent_dir := target_abs.get_base_dir()
		if not parent_dir.is_empty():
			DirAccess.make_dir_recursive_absolute(parent_dir)
	var activate_err := ERR_CANT_CREATE if simulate_swap_fail else DirAccess.rename_absolute(staging_abs, target_abs)
	if activate_err != OK:
		var rolled_back := false
		if had_target and DirAccess.dir_exists_absolute(prev_abs):
			rolled_back = DirAccess.rename_absolute(prev_abs, target_abs) == OK
		_AtomicFiles.remove_dir_recursive(staging_abs)
		if had_target:
			return {
				"ok": false,
				"error": "原子升级目录切换失败，已自动回滚旧版数据。" if rolled_back else "原子升级目录切换失败，且自动回滚失败。",
			}
		return {"ok": false, "error": "无法激活已准备的数据目录。"}
	if had_target and DirAccess.dir_exists_absolute(prev_abs):
		_AtomicFiles.remove_dir_recursive(prev_abs)
	return {"ok": true, "error": ""}


static func _prune_stale_files(p_target_root: String, manifest: Dictionary) -> void:
	var abs_root := _resolve_root_abs(p_target_root)
	if abs_root.is_empty() or not DirAccess.dir_exists_absolute(abs_root):
		return
	var keep: Dictionary = {}
	var entries = manifest.get("files", [])
	if entries is Array:
		for entry in entries:
			if not entry is Dictionary:
				continue
			if bool(entry.get("direct_res", false)):
				continue
			var logical := str(entry.get("logical", "")).replace("\\", "/")
			if _safe_relative(logical):
				keep[logical] = true
	_prune_dir(abs_root, "", keep)


static func _prune_dir(abs_dir: String, rel_prefix: String, keep: Dictionary) -> bool:
	var dir := DirAccess.open(abs_dir)
	if dir == null:
		return false
	dir.include_hidden = true
	var files: Array[String] = []
	var subdirs: Array[String] = []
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

	var has_kept := false
	for sub in subdirs:
		if sub.to_lower() == "save":
			has_kept = true
			continue
		var child_abs := abs_dir.path_join(sub)
		var child_rel := sub if rel_prefix.is_empty() else (rel_prefix + "/" + sub)
		if _prune_dir(child_abs, child_rel, keep):
			DirAccess.remove_absolute(child_abs)
		else:
			has_kept = true
	for name in files:
		if rel_prefix.is_empty() and (name == MANIFEST_NAME or name == MARKER_NAME):
			has_kept = true
			continue
		var child_rel := name if rel_prefix.is_empty() else (rel_prefix + "/" + name)
		if keep.has(child_rel):
			has_kept = true
		else:
			DirAccess.remove_absolute(abs_dir.path_join(name))
	return not has_kept


static func _write_text_atomic(target_path: String, content: String) -> bool:
	return _AtomicFiles.write_text_atomic(target_path, content)


static func _write_text_atomic_abs(target_abs: String, content: String) -> bool:
	return _AtomicFiles.write_text_atomic(target_abs, content)


func _fail(message: String) -> void:
	_join_worker()
	_running = false
	set_process(false)
	push_error("[MobileDataBootstrap] " + message)
	if _status != null:
		_status.text = "准备失败：" + message
	if _retry != null:
		_retry.visible = true
	completed.emit(false)


func _retry_copy() -> void:
	if _running:
		return
	set_process(true)
	_begin()

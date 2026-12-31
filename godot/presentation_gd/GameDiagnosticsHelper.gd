class_name GameDiagnosticsHelper
extends RefCounted
## Status log ring buffer, debug overlay text assembly, mobile heartbeat recording,
## version/renderer diagnostics report formatting, and diagnostic export for GameRoot.

const AppPaths := preload("res://presentation_gd/AppPaths.gd")
const _CrashFlightRecorder := preload("res://presentation_gd/CrashFlightRecorder.gd")
const _DisplayAndHotkeyPrefs := preload("res://presentation_gd/DisplayAndHotkeyPrefs.gd")

var status_lines: Array[String] = []
var status_seq := 0
var recent_logs: Array[String] = []
var low_memory_events := 0


func status(line: String, quiet: bool = false) -> void:
	var clean_line := _CrashFlightRecorder.redact_text(line)
	status_seq += 1
	status_lines.append(clean_line)
	while status_lines.size() > 3:
		status_lines.pop_front()
	recent_logs.append(clean_line)
	while recent_logs.size() > 30:
		recent_logs.pop_front()
	if not quiet:
		print("[GameRoot] ", clean_line)


func get_status_lines() -> Array[String]:
	return status_lines.duplicate()


static func format_android_memory_fragment(mem: Dictionary) -> String:
	if mem.is_empty():
		return ""
	var avail_mb := float(int(mem.get("availMem", 0))) / (1024.0 * 1024.0)
	var total_mb := float(int(mem.get("totalMem", 0))) / (1024.0 * 1024.0)
	var thresh_mb := float(int(mem.get("threshold", 0))) / (1024.0 * 1024.0)
	var low_flag := bool(mem.get("lowMemory", false))
	return " android_mem=%.0f/%.0fMiB(thr=%.0fMiB,low=%s)" % [avail_mb, total_mb, thresh_mb, str(low_flag)]


func record_mobile_heartbeat(
		phase: String,
		session: GameSessionController,
		assets: AssetDB,
		dropped_steps: int,
		prefs: _DisplayAndHotkeyPrefs,
		flight_recorder: _CrashFlightRecorder
	) -> String:
	var map_id: int = int(session.MapId) if session != null else -1
	var low_mem_cnt: int = assets.low_memory_count if assets != null else low_memory_events
	var android_mem := prefs.query_android_memory_info()
	var detail := "phase=%s map=%d low_mem=%d dropped_steps=%d%s" % [
		phase,
		map_id,
		low_mem_cnt,
		dropped_steps,
		format_android_memory_fragment(android_mem),
	]
	if flight_recorder != null:
		var line := flight_recorder.record("HEARTBEAT", detail, assets, false)
		flight_recorder.flush_to_disk_async()
		return line
	return detail


func refresh_debug_overlay(
		overlays: PlayOverlays,
		router: InputRouter,
		session: GameSessionController,
		stage: PictureStage,
		vm: VmController,
		assets: AssetDB,
		phase: String,
		frames: int,
		modal_release_guard: bool
	) -> void:
	var ptr := router.hover_position if router != null else Vector2.ZERO
	var seen := router.mouse_seen if router != null else false
	var inst_str := session.DescribeInstances() if session != null else ""
	var pic_cnt := stage.picture_count() if stage != null else 0
	var diag_line := ""
	if session != null and vm != null and router != null:
		diag_line = "Deny=basic:%d/dev:%s  Guard=modal:%s/act:%s  v295=%d" % [
			int(session.BasicAllDeny), str(vm.DeviceDeny),
			str(modal_release_guard), str(router.action_entry_suppressed()),
			int(vm.GetVar(295)),
		]
	overlays.refresh_debug(Engine.get_frames_per_second(), frames, phase, inst_str, pic_cnt, ptr, seen, assets, diag_line)


func dump_diagnostic_snapshot(write_file: bool, ctx: Dictionary) -> String:
	var session: GameSessionController = ctx.get("session")
	var assets: AssetDB = ctx.get("assets")
	var router: InputRouter = ctx.get("router")
	var vm: VmController = ctx.get("vm")
	var stage: PictureStage = ctx.get("stage")
	var mod_vfs: Object = ctx.get("mod_vfs")
	var phase := str(ctx.get("phase", ""))
	var frames := int(ctx.get("frames", 0))
	var dropped_steps := int(ctx.get("dropped_steps", 0))
	var modal_open := bool(ctx.get("modal_open", false))
	var safe_boot_triggered := bool(ctx.get("safe_boot_triggered", false))

	var inst_summary := session.DescribeInstances() if session != null else "none"
	var miss_count := assets.misses if assets != null else 0
	var miss_list := ", ".join(assets.miss_paths) if assets != null and not assets.miss_paths.is_empty() else "none"
	var asset_stats: Dictionary = assets.memory_stats() if assets != null else {}
	var asset_used := int(asset_stats.get("used_bytes", 0))
	var asset_budget := int(asset_stats.get("budget_bytes", 0))
	var asset_evictions := int(asset_stats.get("evictions", 0))
	var asset_bg_trims := int(asset_stats.get("background_trims", 0))
	var save_audit := "none"
	if session != null and session.has_method("GetLastSaveAuditSummary"):
		var raw_audit := str(session.call("GetLastSaveAuditSummary"))
		if not raw_audit.is_empty():
			save_audit = raw_audit
	var ptr_pos := str(router.hover_position) if router != null else "(0, 0)"
	var ptr_pressed := str(router.pointer_pressed) if router != null else "false"
	var right_pressed := str(router.right_pressed) if router != null else "false"
	var suppressed := str(router.action_entry_suppressed()) if router != null else "false"
	var click_latched := str(router.click_latched()) if router != null else "false"
	var leader_text := "%d,%d facing=%d" % [vm.LeaderX, vm.LeaderY, vm.LeaderFacing] if vm != null else "0,0 facing=0"
	var pic_dump := stage.dump_pictures(write_file) if stage != null else "stage=null"
	var recent := "\n".join(recent_logs) if not recent_logs.is_empty() else "none"
	var mod_mounted := int(mod_vfs.get("MountedModCount")) if mod_vfs != null else 0
	var mod_files := int(mod_vfs.get("FileCount")) if mod_vfs != null else 0
	var mod_profile := str(mod_vfs.get("ScriptProfileHash")) if mod_vfs != null else ""
	if mod_profile.is_empty():
		mod_profile = "default"
	var report := _CrashFlightRecorder.redact_text("\n".join([
		"[Font] %s" % UiSkin.font_status(),
		"[Mods] mounted=%d files=%d profile=%s safe_boot=%s" % [mod_mounted, mod_files, mod_profile, str(safe_boot_triggered)],
		"[Assets] misses=%d paths=[%s]" % [miss_count, miss_list],
		"[AssetDB] used_bytes=%d budget_bytes=%d evictions=%d background_trims=%d low_memory_count=%d" % [
			asset_used, asset_budget, asset_evictions, asset_bg_trims, int(asset_stats.get("low_memory_count", low_memory_events))
		],
		"[SaveAudit] %s" % save_audit,
		"[VM] phase=%s frames=%d dropped_steps=%d modal=%s leader=%s instances=%s" % [
			phase, frames, dropped_steps, str(modal_open), leader_text, inst_summary
		],
		"[Input] hover=%s left=%s right=%s suppressed=%s click_latch=%s" % [
			ptr_pos, ptr_pressed, right_pressed, suppressed, click_latched
		],
		"[PictureDump]\n%s" % pic_dump,
		"[RecentLogs]\n%s" % recent,
	]))
	if write_file:
		var f := FileAccess.open("user://diagnostic_snapshot.txt", FileAccess.WRITE)
		if f != null:
			f.store_string(report + "\n")
			f.close()
	return report


func failure_reason(vm: VmController) -> String:
	var reason: String = vm.FaultReason if vm != null else ""
	if not reason.is_empty():
		return reason
	var vm_err: String = str(vm.LastError) if vm != null else ""
	if not vm_err.is_empty():
		return vm_err
	if not status_lines.is_empty():
		return status_lines[-1]
	return "session failed"


func build_diagnostics_report(ctx: Dictionary) -> String:
	var default_ver := str(ctx.get("default_app_version", "0.1.2"))
	var is_headless := bool(ctx.get("is_headless", false)) or _DisplayAndHotkeyPrefs.is_headless()
	var prefs: _DisplayAndHotkeyPrefs = ctx.get("prefs")
	var assets: AssetDB = ctx.get("assets")
	var session: GameSessionController = ctx.get("session")
	var vm: VmController = ctx.get("vm")
	var mod_vfs: Object = ctx.get("mod_vfs")
	var flight_recorder: _CrashFlightRecorder = ctx.get("flight_recorder")
	var phase := str(ctx.get("phase", ""))
	var frames := int(ctx.get("frames", 0))
	var dropped_steps := int(ctx.get("dropped_steps", 0))
	var faulted := bool(ctx.get("faulted", false))
	var target_fps_val := int(ctx.get("target_fps", 60))
	var safe_boot_triggered := bool(ctx.get("safe_boot_triggered", false))

	var ver := str(ProjectSettings.get_setting("application/config/version", default_ver))
	var eng_ver := Engine.get_version_info()
	var godot_ver := "%d.%d.%d" % [int(eng_ver.get("major", 4)), int(eng_ver.get("minor", 0)), int(eng_ver.get("patch", 0))]
	var win_size := DisplayServer.window_get_size() if not is_headless else Vector2i(1024, 576)
	var safe_rect := DisplayServer.get_display_safe_area() if not is_headless else Rect2i()
	var renderer := "headless" if is_headless else RenderingServer.get_current_rendering_method()
	var driver := "headless" if is_headless else RenderingServer.get_current_rendering_driver_name()
	var asset_stats: Dictionary = assets.memory_stats() if assets != null else {}
	var faulted_assets: Array = assets.faulted_mod_assets() if assets != null else []
	var faulted_fonts := UiSkin.faulted_mod_fonts()
	var total_mod_faults := faulted_assets.size() + faulted_fonts.size()
	var save_audit := str(session.call("GetLastSaveAuditSummary")) if session != null and session.has_method("GetLastSaveAuditSummary") else "none"
	var from_backup := bool(session.LoadedFromBackup) if session != null else false
	var lines := PackedStringArray()
	lines.append("=== LWSMF Diagnostic Report ===")
	lines.append("version=%s godot=%s" % [ver, godot_ver])
	lines.append("time=%s" % Time.get_datetime_string_from_system())
	lines.append("os=%s model=%s res=%dx%d safe=%s" % [
		OS.get_name(),
		OS.get_model_name(),
		win_size.x,
		win_size.y,
		str(safe_rect),
	])
	var supported_hz := prefs.supported_refresh_rates_hz()
	var supported_hz_parts := PackedStringArray()
	for hz in supported_hz:
		supported_hz_parts.append("%.2f" % hz)
	lines.append("renderer=%s driver=%s perf_tier=%s target_fps=%d max_fps=%d max_supported_hz=%.2f screen_hz=%.2f supported_hz=[%s]" % [
		renderer if not renderer.is_empty() else "unavailable",
		driver if not driver.is_empty() else "unavailable",
		prefs.perf_label(),
		target_fps_val,
		Engine.max_fps,
		prefs.current_refresh_rate_hz(),
		prefs.raw_screen_refresh_rate_hz(),
		",".join(supported_hz_parts),
	])
	lines.append("phase=%s frames=%d dropped_steps=%d faulted=%s reason=%s" % [
		phase,
		frames,
		dropped_steps,
		str(faulted),
		vm.FaultReason if vm != null else "",
	])
	lines.append("vm_running=%s wait_msg=%s wait_choice=%s map=%d leader=%d,%d facing=%d" % [
		str(vm.IsRunning() if vm != null else false),
		str(vm.IsWaitingForMessage() if vm != null else false),
		str(vm.IsWaitingForChoice() if vm != null else false),
		int(session.MapId) if session != null else -1,
		vm.LeaderX if vm != null else 0,
		vm.LeaderY if vm != null else 0,
		vm.LeaderFacing if vm != null else 0,
	])
	lines.append("instances=%s" % (session.DescribeInstances() if session != null else "none"))
	lines.append("save_audit=%s loaded_from_backup=%s" % [save_audit, str(from_backup)])
	lines.append("assetdb=platform:%s used:%d budget:%d cached:%d long_audio:%d evictions:%d bg_trims:%d prefetch_hits:%d low_memory_count:%d preload_suspended:%s" % [
		str(asset_stats.get("platform", "desktop")),
		int(asset_stats.get("used_bytes", 0)),
		int(asset_stats.get("budget_bytes", 0)),
		int(asset_stats.get("cached_entries", 0)),
		int(asset_stats.get("long_audio_entries", 0)),
		int(asset_stats.get("evictions", 0)),
		int(asset_stats.get("background_trims", 0)),
		int(asset_stats.get("prefetch_hits", 0)),
		int(asset_stats.get("low_memory_count", low_memory_events)),
		str(bool(asset_stats.get("preload_suspended", false))),
	])
	var diag_android_mem := prefs.query_android_memory_info()
	if not diag_android_mem.is_empty():
		lines.append("android_memory=avail:%d total:%d threshold:%d low_memory:%s" % [
			int(diag_android_mem.get("availMem", 0)),
			int(diag_android_mem.get("totalMem", 0)),
			int(diag_android_mem.get("threshold", 0)),
			str(bool(diag_android_mem.get("lowMemory", false))),
		])
	lines.append("font=%s" % UiSkin.font_status())
	var mod_count := int(mod_vfs.get("MountedModCount")) if mod_vfs != null else 0
	var mod_profile := str(mod_vfs.get("ScriptProfileHash")) if mod_vfs != null else ""
	lines.append("mods=mounted:%d profile:%s safe_boot:%s faulted_assets:%d" % [
		mod_count,
		mod_profile if not mod_profile.is_empty() else "default",
		str(safe_boot_triggered),
		total_mod_faults,
	])
	if mod_vfs != null and mod_vfs.has_method("GetModList"):
		var raw_mods: Variant = mod_vfs.call("GetModList", AppPaths.mods_dir())
		if raw_mods is Array:
			for m in raw_mods:
				if m is Dictionary and bool(m.get("enabled", false)):
					lines.append("  mod name=%s order=%d ignore_scripts=%s mounted=%s files=%d" % [
						str(m.get("name", "")),
						int(m.get("order", 0)),
						str(bool(m.get("ignore_scripts", false))),
						str(bool(m.get("mounted", false))),
						int(m.get("file_count", 0)),
					])
	if not faulted_assets.is_empty() or not faulted_fonts.is_empty():
		lines.append("mod_fallbacks:")
		for fa in faulted_assets:
			lines.append("  [%s] mod=%s path=%s" % [str(fa.get("kind", "")), str(fa.get("mod", "")), str(fa.get("path", ""))])
		for ff in faulted_fonts:
			lines.append("  [font] mod=%s path=%s" % [str(ff.get("mod", "")), str(ff.get("path", ""))])
	lines.append("recent_logs:")
	var start_idx := maxi(0, recent_logs.size() - 20)
	if recent_logs.is_empty():
		lines.append("  (none)")
	else:
		for i in range(start_idx, recent_logs.size()):
			lines.append("  %s" % recent_logs[i])
	if flight_recorder != null:
		for fl in flight_recorder.format_diagnostics_lines():
			lines.append(fl)
	return _CrashFlightRecorder.redact_text("\n".join(lines))


static func export_diagnostics(
		trigger_ui: bool,
		overlays: PlayOverlays,
		is_headless: bool,
		is_ios: bool,
		report: String,
		toast_cb: Callable
	) -> String:
	if overlays == null:
		return ""
	var lines := PackedStringArray(report.split("\n"))
	var path := overlays.export_diagnostics(lines, 5)
	if path.is_empty():
		return ""
	if trigger_ui and not is_headless:
		DisplayServer.clipboard_set(report)
		var abs_path := ProjectSettings.globalize_path(path)
		var leaf := path.get_file()
		if OS.has_feature("android") or is_ios:
			toast_cb.call("诊断日志已复制到剪贴板，可直接粘贴反馈")
			overlays.share_exported_file(abs_path, leaf, "导出诊断日志", "diagnostics")
		else:
			var diag_dir_abs := ProjectSettings.globalize_path("user://diagnostics")
			overlays.show_toast_with_action(
				"诊断日志已复制到剪贴板，可直接粘贴反馈",
				"打开诊断目录",
				func() -> void: OS.shell_open(diag_dir_abs),
				5000
			)
	return path


static func format_settings_runtime_status(
		default_app_version: String,
		is_headless: bool,
		prefs: _DisplayAndHotkeyPrefs,
		assets: AssetDB,
		dropped_steps: int
	) -> String:
	var ver := str(ProjectSettings.get_setting("application/config/version", default_app_version))
	var plat := OS.get_name()
	var res_vec := Vector2i(1024, 576) if is_headless else DisplayServer.window_get_size()
	var refresh_hz := int(round(prefs.current_refresh_rate_hz()))
	var used_mb := float(assets.used_bytes) / (1024.0 * 1024.0) if assets != null else 0.0
	var budget_mb := float(assets.budget_bytes) / (1024.0 * 1024.0) if assets != null else 0.0
	var low_mem_cnt := int(assets.low_memory_count) if assets != null else 0
	var lines := PackedStringArray([
		"版本：v%s" % ver,
		"平台 / 分辨率：%s · %d×%d" % [plat, res_vec.x, res_vec.y],
		"帧率档位：%s（屏幕上限 %d Hz）" % [prefs.perf_label(), maxi(1, refresh_hz)],
		"资源缓存：%.1f / %.1f MB | 低内存触发：%d 次 | 丢步计数：%d" % [used_mb, budget_mb, low_mem_cnt, dropped_steps],
	])
	var android_mem := prefs.query_android_memory_info()
	if not android_mem.is_empty():
		var avail_mb := float(int(android_mem.get("availMem", 0))) / (1024.0 * 1024.0)
		var total_mb := float(int(android_mem.get("totalMem", 0))) / (1024.0 * 1024.0)
		lines.append("系统可用内存：%.0f / %.0f MB（lowMemory=%s）" % [avail_mb, total_mb, str(bool(android_mem.get("lowMemory", false)))])
	return "\n".join(lines)

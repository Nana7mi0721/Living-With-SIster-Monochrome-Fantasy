class_name GameSafeBootAndModHelper
extends RefCounted
## Safe-boot marker management, Shift key probe, Mod VFS mounting/teardown,
## mounted Mod count tracking, and script/asset fallback notices for GameRoot.

const AppPaths := preload("res://presentation_gd/AppPaths.gd")
const _CrashFlightRecorder := preload("res://presentation_gd/CrashFlightRecorder.gd")
const _ModVfsBridge := preload("res://presentation/ModVfsBridge.cs")

var mounted_mod_count := 0
var mod_vfs: Object = null:
	set(value):
		mod_vfs = value
		refresh_mounted_mod_count()
var safe_boot_triggered := false
var safe_boot_manual := false
var safe_boot_notice_shown := false
var startup_shift_held := false
var force_safe_boot_override: int = -1
var script_mod_hint_toast_shown := false
var mod_fallback_toast_shown := false


static func env_value(upper_name: String, legacy_name: String) -> String:
	var val := OS.get_environment(upper_name)
	if not val.is_empty():
		return val
	return OS.get_environment(legacy_name)


static func probe_shift_key_held(is_headless: bool) -> bool:
	if is_headless or OS.has_feature("mobile"):
		return false
	return Input.is_key_pressed(KEY_SHIFT) or Input.is_physical_key_pressed(KEY_SHIFT)


func is_force_safe_boot_requested(is_headless: bool) -> bool:
	if force_safe_boot_override >= 0:
		return force_safe_boot_override == 1
	if env_value("LWSMF_SAFE_BOOT", "LWsmf_SAFE_BOOT") == "1":
		return true
	return startup_shift_held or probe_shift_key_held(is_headless)


func maybe_show_script_mod_hint_toast(
		phase: String,
		overlays: PlayOverlays,
		hotkeys: Dictionary,
		toast_cb: Callable
	) -> void:
	if script_mod_hint_toast_shown or safe_boot_triggered or overlays == null:
		return
	if phase != "title":
		return
	if OS.has_feature("mobile"):
		return
	if mod_vfs == null or not bool(mod_vfs.get("HasActiveScriptOverrides")):
		return
	script_mod_hint_toast_shown = true
	var key_name := OS.get_keycode_string(int(hotkeys.get("save_transfer", KEY_F8)))
	if key_name.is_empty():
		key_name = "F8"
	toast_cb.call("已加载脚本 Mod · 按 Shift+%s 可随时管理或卸载" % key_name, 5500)


func refresh_mounted_mod_count() -> void:
	if mod_vfs == null:
		mounted_mod_count = 0
		return
	var raw: Variant = mod_vfs.get("MountedModCount")
	mounted_mod_count = int(raw) if raw != null else 0


func init_mod_vfs(is_headless: bool) -> void:
	if mod_vfs != null and mod_vfs.has_method("Close"):
		mod_vfs.call("Close")
	mod_vfs = null
	safe_boot_triggered = false
	safe_boot_manual = false
	safe_boot_notice_shown = false
	script_mod_hint_toast_shown = false
	if _ModVfsBridge == null:
		UiSkin.set_mod_vfs(null)
		return
	var mods_dir := AppPaths.mods_dir()
	var bridge: Object = _ModVfsBridge.new()
	if bridge == null:
		UiSkin.set_mod_vfs(null)
		return
	if is_force_safe_boot_requested(is_headless):
		safe_boot_triggered = true
		safe_boot_manual = true
		bridge.call("ClearSafeBootMarker", mods_dir)
		UiSkin.set_mod_vfs(null)
		push_warning("[ModVfs] Safe Boot triggered manually (Shift held): skipped mounting mods")
		return
	if bool(bridge.call("HasSafeBootMarker", mods_dir)):
		safe_boot_triggered = true
		bridge.call("ClearSafeBootMarker", mods_dir)
		UiSkin.set_mod_vfs(null)
		push_warning("[ModVfs] Safe Boot triggered: skipped mounting mods after previous abnormal startup")
		return
	if DirAccess.dir_exists_absolute(mods_dir) and bool(bridge.call("HasAnyEnabledMod", mods_dir)):
		bridge.call("WriteSafeBootMarker", mods_dir)
		bridge.call("MountFromModsDir", mods_dir, false)
		var errs_var: Variant = bridge.call("GetMountErrors")
		if errs_var is Array:
			for err_item in errs_var:
				push_warning("[ModVfs] %s" % str(err_item))
		if int(bridge.get("MountedModCount")) > 0:
			mod_vfs = bridge
			UiSkin.set_mod_vfs(mod_vfs)
			return
		bridge.call("ClearSafeBootMarker", mods_dir)
	UiSkin.set_mod_vfs(null)


func clear_mod_safe_boot_marker() -> void:
	var mods_dir := AppPaths.mods_dir()
	if mod_vfs != null and mod_vfs.has_method("ClearSafeBootMarker"):
		mod_vfs.call("ClearSafeBootMarker", mods_dir)
		return
	if _ModVfsBridge != null:
		var bridge: Object = _ModVfsBridge.new()
		if bridge != null and bridge.has_method("ClearSafeBootMarker"):
			bridge.call("ClearSafeBootMarker", mods_dir)


func close_mod_vfs() -> void:
	if mod_vfs != null and mod_vfs.has_method("Close"):
		mod_vfs.call("Close")
	mod_vfs = null


func on_mod_asset_fallback(
		mod_name: String,
		logical_path: String,
		kind: String,
		status_cb: Callable,
		toast_cb: Callable
	) -> void:
	status_cb.call("[ModFallback] kind=%s mod=%s path=%s" % [kind, mod_name, logical_path])
	if not mod_fallback_toast_shown:
		mod_fallback_toast_shown = true
		toast_cb.call("部分 Mod 资源损坏，已自动回退原版")


func check_faulted_mod_fonts(status_cb: Callable, toast_cb: Callable) -> void:
	var faulted_fonts := UiSkin.faulted_mod_fonts()
	if faulted_fonts.is_empty():
		return
	for item in faulted_fonts:
		status_cb.call("[ModFallback] kind=font mod=%s path=%s" % [str(item.get("mod", "Mod")), str(item.get("path", ""))])
	if not mod_fallback_toast_shown:
		mod_fallback_toast_shown = true
		toast_cb.call("部分 Mod 资源损坏，已自动回退原版")


func reload_mods(
		assets: AssetDB,
		vm: VmController,
		flight_recorder: _CrashFlightRecorder,
		host: Node
	) -> void:
	startup_shift_held = false
	if assets != null:
		assets.set_mod_vfs(null)
		assets.drain_prefetch_tasks()
	if vm != null and vm.has_method("SetModVfs"):
		vm.call("SetModVfs", null)
	close_mod_vfs()
	clear_mod_safe_boot_marker()
	UiSkin.set_mod_vfs(null)
	if flight_recorder != null:
		flight_recorder.record_clean_exit(assets)
	if host != null and host.is_inside_tree():
		host.get_tree().call_deferred("reload_current_scene")

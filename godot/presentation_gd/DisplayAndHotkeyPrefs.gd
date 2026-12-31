class_name DisplayAndHotkeyPrefs
extends RefCounted
## Desktop/mobile display settings, window sizing, safe-area inset calculation,
## performance tier selection, and versioned hotkeys.cfg persistence.

const _AtomicFiles := preload("res://presentation_gd/AtomicFiles.gd")

const SCALE_MODES: Array[String] = ["Integer", "Fit-Nearest", "Fit-Linear"]
const ALL_FPS_TIERS: Array[int] = [120, 90, 80, 60, 30, 15]
const FPS_TIER_LABELS: Dictionary = {
	120: "极高 (120 fps)",
	90: "高刷 (90 fps)",
	80: "高刷 (80 fps)",
	60: "高 (60 fps)",
	30: "中 (30 fps)",
	15: "低 (15 fps)",
}
const PERF_FPS_LEVELS: Array[int] = [60, 30, 15]
const PERF_FPS_LABELS: Array[String] = ["高 (60 fps)", "中 (30 fps)", "低 (15 fps)"]
const REFRESH_RATE_TOLERANCE_HZ := 1.5
const IOS_PROMOTION_MIN_HZ := 119.5
const ANDROID_120_MIN_HZ := 119.5
const REFRESH_POLL_EVERY_N_TICKS := 4
const AUTO_READ_SPEED_LABELS: Array[String] = ["慢", "中", "快"]
const GAMEPAD_SENS_LEVELS: Array[float] = [0.5, 0.75, 1.0, 1.25, 1.5, 2.0]
const BASE_WINDOW_SIZE := Vector2i(1024, 576)
const DESKTOP_WINDOW_TITLE := "妹相随～黑白世界的缤纷冒险～"
const DISPLAY_SETTINGS_PATH := "user://display_settings.cfg"
const HOTKEYS_SETTINGS_PATH := "user://hotkeys.cfg"
const HOTKEYS_CONFIG_VERSION := 2
const DEFAULT_HOTKEYS: Dictionary = {
	"stats": KEY_F2,
	"debug": KEY_F3,
	"window_size": KEY_F4,
	"frame_rate": KEY_F5,
	"quick_save": KEY_F6,
	"quick_load": KEY_F7,
	"save_transfer": KEY_F8,
	"backlog": KEY_F9,
	"diag_snapshot": KEY_F10,
	"fullscreen": KEY_F11,
	"return_to_title": KEY_F12,
}
const RESERVED_OR_MODIFIER_HOTKEYS: Array[int] = [
	KEY_Z, KEY_ENTER, KEY_KP_ENTER, KEY_SPACE,
	KEY_X, KEY_ESCAPE, KEY_BACKSPACE,
	KEY_W, KEY_A, KEY_S, KEY_D,
	KEY_UP, KEY_DOWN, KEY_LEFT, KEY_RIGHT,
	KEY_SHIFT, KEY_CTRL, KEY_ALT, KEY_META, KEY_CAPSLOCK,
]

var fullscreen := false
var windowed_position := Vector2i.ZERO
var windowed_size := Vector2i.ZERO
var scale_mode_idx := 2  # Default Fit-Linear
var preferred_target_fps: int = 60:
	set(value):
		preferred_target_fps = value
		_invalidate_target_fps_cache()
var perf_tier := 0
var low_power_idle_throttle := false
var refresh_rate_override_hz: float = -1.0:
	set(value):
		refresh_rate_override_hz = value
		_invalidate_target_fps_cache()
var screen_refresh_rate_override_hz: float = -1.0:
	set(value):
		screen_refresh_rate_override_hz = value
		_has_android_refresh_sample = false
		_invalidate_target_fps_cache()
var platform_mobile_override := -1:
	set(value):
		platform_mobile_override = value
		_invalidate_target_fps_cache()
var platform_kind_override: String = "":
	set(value):
		platform_kind_override = value
		_invalidate_target_fps_cache()
var android_plugin_override: Object = null:
	set(value):
		android_plugin_override = value
		_cached_supported_hz = PackedFloat32Array()
		reset_android_applied_frame_rate()
		_bind_android_refresh_plugin(_get_android_refresh_plugin())
		_invalidate_target_fps_cache()
var ios_refresh_bridge_override: Object = null:
	set(value):
		ios_refresh_bridge_override = value
		_invalidate_target_fps_cache()
var show_title_fps := false
var title_fps_timer := 0.0
var last_safe_area := Rect2i()
var safe_area_poll_timer := 0.0
var _mobile_resize_pending := false
var _mobile_scene_surface: TextureRect
var _mobile_scene_viewport: SubViewport
var _last_screen_id := -1
var _last_active_refresh_hz := -1.0
var _last_refresh_hz: float = -1.0:
	set(value):
		_last_refresh_hz = value
		_invalidate_target_fps_cache()
var _cached_supported_hz := PackedFloat32Array()
var _mobile_display_host: WeakRef
var _android_refresh_plugin: Object
var _has_android_refresh_sample := false
var _android_async_sync := false
var _android_pending_fps := -1
var _last_android_applied_fps: int = -1
var _android_sync_fail_logged_fps: int = -1
var _refresh_poll_tick := 0
var _applied_vsync_mode := -1
var _effective_target_fps_cache: int = 0
var _perf_label_cache: String = ""
var _gamepad_sensitivity_label_cache: String = ""
var _active_pacing_policy: Dictionary = {
	"vsync_mode": DisplayServer.VSYNC_ENABLED,
	"engine_max_fps": 60,
	"use_win_pacer": false,
	"use_win_timer_period": false,
}
var audio_bgm_level := 10
var audio_bgs_level := 10
var audio_se_level := 10
var audio_muted := false
var auto_read_speed := 1
var touch_choice_double_tap := false
var gamepad_swap_confirm_cancel := false
var gamepad_cursor_sensitivity: float = 1.0:
	set(value):
		gamepad_cursor_sensitivity = value
		_invalidate_gamepad_label_cache()
var hotkeys: Dictionary = DEFAULT_HOTKEYS.duplicate()


func _init() -> void:
	low_power_idle_throttle = default_low_power_idle_throttle()


static func is_headless() -> bool:
	return DisplayServer.get_name() == "headless" or OS.has_feature("headless")


static func is_desktop_platform() -> bool:
	return not (OS.has_feature("android") or OS.has_feature("ios") or OS.has_feature("mobile"))


static func is_mobile_platform() -> bool:
	return not is_desktop_platform()


static func is_windows_platform() -> bool:
	return OS.has_feature("windows") or OS.get_name() == "Windows"


func effective_platform_kind() -> String:
	if not platform_kind_override.is_empty():
		return platform_kind_override
	if platform_mobile_override == 0:
		return "desktop"
	if OS.has_feature("ios"):
		return "ios"
	if OS.has_feature("android"):
		return "android"
	if platform_mobile_override == 1:
		return "android"
	return "desktop"


func is_mobile_effective() -> bool:
	if not platform_kind_override.is_empty():
		return platform_kind_override == "android" or platform_kind_override == "ios"
	if platform_mobile_override >= 0:
		return platform_mobile_override == 1
	return is_mobile_platform()


func default_low_power_idle_throttle() -> bool:
	return is_mobile_effective()


static func parse_supported_refresh_rates(raw: Variant) -> PackedFloat32Array:
	var vals: Array[float] = []
	if raw is PackedFloat32Array:
		for v in raw:
			if is_finite(v) and v > 0.0:
				vals.append(float(v))
	elif raw is PackedFloat64Array:
		for v in raw:
			if is_finite(v) and v > 0.0:
				vals.append(float(v))
	elif raw is Array:
		for item in raw:
			if item is float or item is int:
				var f := float(item)
				if is_finite(f) and f > 0.0:
					vals.append(f)
	elif raw is String:
		var s := (raw as String).strip_edges()
		if s.begins_with("["):
			var parsed: Variant = JSON.parse_string(s)
			if parsed is Array:
				return parse_supported_refresh_rates(parsed)
		elif not s.is_empty():
			for tok in s.split(",", false):
				var t := tok.strip_edges()
				if t.is_valid_float():
					var f := float(t)
					if is_finite(f) and f > 0.0:
						vals.append(f)
	vals.sort()
	vals.reverse()
	var out := PackedFloat32Array()
	for v in vals:
		if out.is_empty() or absf(out[out.size() - 1] - v) > 0.15:
			out.append(v)
	return out


static func available_fps_tiers(
		refresh_hz: float,
		platform_kind: String = "desktop",
		supported_hz: PackedFloat32Array = PackedFloat32Array()
	) -> Array[int]:
	if platform_kind == "ios":
		var max_hz := refresh_hz if (is_finite(refresh_hz) and refresh_hz > 0.0) else 0.0
		for hz in supported_hz:
			if is_finite(hz) and hz > max_hz:
				max_hz = hz
		if max_hz >= IOS_PROMOTION_MIN_HZ:
			return [120, 80, 60, 30, 15]
		return [60, 30, 15]
	if platform_kind == "android" and not supported_hz.is_empty():
		var has_valid := false
		var has_120 := false
		var has_90 := false
		var has_80 := false
		for hz in supported_hz:
			if not is_finite(hz) or hz <= 0.0:
				continue
			has_valid = true
			if absf(hz - 120.0) <= REFRESH_RATE_TOLERANCE_HZ or hz >= ANDROID_120_MIN_HZ:
				has_120 = true
			if absf(hz - 90.0) <= REFRESH_RATE_TOLERANCE_HZ:
				has_90 = true
			if absf(hz - 80.0) <= REFRESH_RATE_TOLERANCE_HZ:
				has_80 = true
		if has_valid:
			var tiers: Array[int] = []
			if has_120:
				tiers.append(120)
			if has_90:
				tiers.append(90)
			if has_80:
				tiers.append(80)
			tiers.append(60)
			tiers.append(30)
			tiers.append(15)
			return tiers
	if not is_finite(refresh_hz) or refresh_hz <= 0.0:
		return [60, 30, 15]
	if refresh_hz >= 120.0 - REFRESH_RATE_TOLERANCE_HZ:
		return [120, 90, 60, 30, 15]
	if refresh_hz >= 90.0 - REFRESH_RATE_TOLERANCE_HZ:
		return [90, 60, 30, 15]
	return [60, 30, 15]


static func clamp_target_fps_to_refresh(
		preferred_fps: int,
		refresh_hz: float,
		platform_kind: String = "desktop",
		supported_hz: PackedFloat32Array = PackedFloat32Array()
	) -> int:
	var tiers := available_fps_tiers(refresh_hz, platform_kind, supported_hz)
	var normalized := preferred_fps if preferred_fps in ALL_FPS_TIERS else 60
	if normalized in tiers:
		return normalized
	for tier in tiers:
		if tier <= normalized:
			return tier
	return tiers[tiers.size() - 1]


static func _mobile_fps_cap(target: int, active_hz: float, native_rate_locked: bool) -> int:
	# A second clock can miss VSync even when its nominal period matches the display.
	if target >= 60 and (native_rate_locked or active_hz <= float(target) + REFRESH_RATE_TOLERANCE_HZ):
		return 0
	return target


static func compute_frame_pacing_policy(
		target: int,
		refresh_hz: float,
		is_windows: bool,
		is_desktop: bool,
		is_exclusive_fullscreen: bool,
		mobile_native_rate_locked: bool = false
	) -> Dictionary:
	var safe_refresh := refresh_hz if (is_finite(refresh_hz) and refresh_hz > 0.0) else 60.0
	if not is_desktop or target < 60:
		return {
			"vsync_mode": DisplayServer.VSYNC_ENABLED,
			"engine_max_fps": target if is_desktop else _mobile_fps_cap(target, safe_refresh, mobile_native_rate_locked),
			"use_win_pacer": false,
			"use_win_timer_period": false,
		}
	if safe_refresh >= float(target) - REFRESH_RATE_TOLERANCE_HZ and is_windows and not is_exclusive_fullscreen:
		# DWM composites windowed and borderless fullscreen frames without tearing on Windows;
		# pre-present QPC pacing absorbs CPU variance before SwapBuffers at both matching (60 Hz)
		# and high-refresh (90/120/240 Hz) rates instead of letting OpenGL wglSwapIntervalEXT(1)
		# expose per-frame CPU deltas directly in Present intervals.
		return {
			"vsync_mode": DisplayServer.VSYNC_DISABLED,
			"engine_max_fps": 0,
			"use_win_pacer": true,
			"use_win_timer_period": true,
		}
	if absf(safe_refresh - float(target)) <= REFRESH_RATE_TOLERANCE_HZ:
		return {
			"vsync_mode": DisplayServer.VSYNC_ENABLED,
			"engine_max_fps": 0,
			"use_win_pacer": false,
			"use_win_timer_period": is_windows,
		}
	return {
		"vsync_mode": DisplayServer.VSYNC_ENABLED,
		"engine_max_fps": target,
		"use_win_pacer": false,
		"use_win_timer_period": is_windows,
	}


static func clamp_window_size(desired: Vector2i, usable: Rect2i) -> Vector2i:
	if usable.size.x <= 0 or usable.size.y <= 0:
		return desired
	return Vector2i(
		clampi(desired.x, mini(320, usable.size.x), usable.size.x),
		clampi(desired.y, mini(180, usable.size.y), usable.size.y)
	)


## Next F4 window size: double the current content, but return an empty vector
## when the doubled window no longer fits and the caller should enter fullscreen.
static func window_growth_target(current: Vector2i, usable: Rect2i) -> Vector2i:
	var from := Vector2i(
		maxi(BASE_WINDOW_SIZE.x, current.x),
		maxi(BASE_WINDOW_SIZE.y, current.y)
	)
	var target := from * 2
	if usable.size.x <= 0 or usable.size.y <= 0:
		return target
	if target.x <= usable.size.x and target.y <= usable.size.y:
		return target
	return Vector2i.ZERO


## Shrinks [param desired] uniformly until it fits [param usable]; never enlarges.
static func fit_window_size(desired: Vector2i, usable: Rect2i) -> Vector2i:
	if usable.size.x <= 0 or usable.size.y <= 0 or desired.x <= 0 or desired.y <= 0:
		return desired
	var factor := minf(1.0, minf(float(usable.size.x) / float(desired.x), float(usable.size.y) / float(desired.y)))
	if factor >= 1.0:
		return desired
	return Vector2i(maxi(1, int(floorf(desired.x * factor))), maxi(1, int(floorf(desired.y * factor))))


## Integer stretch is only meaningful when both axes reach at least 2x; anything
## under 2x would floor to a 1x picture surrounded by letterboxing.
static func integer_scale_fits(window_size: Vector2i, base_size: Vector2i) -> bool:
	if base_size.x <= 0 or base_size.y <= 0:
		return false
	var fit := minf(float(window_size.x) / float(base_size.x), float(window_size.y) / float(base_size.y))
	return fit >= 2.0


## Display safe-area insets in design pixels. Under aspect keep the content is centred
## with letterbox bars, so only the part of the cutout that overlaps the content counts.
static func safe_area_insets(win_size: Vector2i, safe: Rect2i, base: Vector2i, integer_stretch: bool = false, win_pos: Vector2i = Vector2i.ZERO) -> Dictionary:
	if win_size.x <= 0 or win_size.y <= 0 or base.x <= 0 or base.y <= 0:
		return {}
	# Translate display-space safe rect into window-local coordinates.
	var local_safe := Rect2i(safe.position - win_pos, safe.size)
	var ratio := minf(float(win_size.x) / float(base.x), float(win_size.y) / float(base.y))
	if integer_stretch and ratio >= 1.0:
		ratio = floorf(ratio)
	var bar_x := maxf(0.0, (float(win_size.x) - float(base.x) * ratio) * 0.5)
	var bar_y := maxf(0.0, (float(win_size.y) - float(base.y) * ratio) * 0.5)
	return {
		"left": maxf(0.0, float(local_safe.position.x) - bar_x) / ratio,
		"top": maxf(0.0, float(local_safe.position.y) - bar_y) / ratio,
		"right": maxf(0.0, float(win_size.x - local_safe.end.x) - bar_x) / ratio,
		"bottom": maxf(0.0, float(win_size.y - local_safe.end.y) - bar_y) / ratio,
	}


static func parse_hotkeys_text(raw: String, base: Dictionary = DEFAULT_HOTKEYS, out_meta: Dictionary = {}) -> Dictionary:
	var result := base.duplicate()
	var explicit: Dictionary = {}
	var explicit_order: Array[String] = []
	for line in raw.split("\n", false):
		var trimmed := line.strip_edges()
		if trimmed.is_empty() or trimmed.begins_with("#") or trimmed.begins_with("["):
			continue
		var eq := trimmed.find("=")
		if eq <= 0:
			continue
		var action := trimmed.left(eq).strip_edges().to_lower()
		var key_str := trimmed.substr(eq + 1).strip_edges().trim_prefix("\"").trim_suffix("\"")
		if action == "version":
			if key_str.is_valid_int():
				out_meta["version"] = int(key_str)
			continue
		if not result.has(action) or key_str.is_empty():
			continue
		var code := KEY_NONE
		if key_str.to_lower() == "none":
			var prev_none := explicit_order.find(action)
			if prev_none >= 0:
				explicit_order.remove_at(prev_none)
			explicit[action] = KEY_NONE
			explicit_order.append(action)
			continue
		code = OS.find_keycode_from_string(key_str)
		if code != KEY_NONE and code not in RESERVED_OR_MODIFIER_HOTKEYS:
			var prev_idx := explicit_order.find(action)
			if prev_idx >= 0:
				explicit_order.remove_at(prev_idx)
			explicit[action] = code
			explicit_order.append(action)
	# Apply explicit bindings in order and clear conflicting untouched defaults or earlier duplicates.
	for action in explicit_order:
		var code: int = int(explicit[action])
		result[action] = code
		if code == KEY_NONE:
			continue
		for other in result.keys():
			if other != action and int(result[other]) == code:
				result[other] = KEY_NONE
	return result


static func format_hotkeys_text(bindings: Dictionary) -> String:
	var lines: PackedStringArray = PackedStringArray(["version=%d" % HOTKEYS_CONFIG_VERSION])
	var keys := bindings.keys()
	keys.sort()
	for action in keys:
		var code := int(bindings.get(action, KEY_NONE))
		var key_str := "None" if code == KEY_NONE else OS.get_keycode_string(code)
		lines.append("%s=%s" % [str(action), key_str])
	return "\n".join(lines) + "\n"


func load_hotkeys(settings_path: String = HOTKEYS_SETTINGS_PATH) -> void:
	hotkeys = DEFAULT_HOTKEYS.duplicate()
	var path := ""
	var explicit_path := false
	for args in [OS.get_cmdline_user_args(), OS.get_cmdline_args()]:
		for i in args.size():
			var arg := String(args[i])
			if arg.begins_with("--hotkeys="):
				path = arg.substr(10)
				explicit_path = true
			elif arg == "--hotkeys" and i + 1 < args.size():
				path = String(args[i + 1])
				explicit_path = true
	if path.is_empty() and FileAccess.file_exists(settings_path):
		path = settings_path
	if path.is_empty() or not FileAccess.file_exists(path):
		return
	var text := FileAccess.get_file_as_string(path)
	if text.is_empty():
		return
	var meta: Dictionary = {}
	var parsed := parse_hotkeys_text(text, DEFAULT_HOTKEYS, meta)
	if not explicit_path and int(meta.get("version", 0)) < HOTKEYS_CONFIG_VERSION:
		hotkeys = DEFAULT_HOTKEYS.duplicate()
		_AtomicFiles.write_text_atomic(settings_path, format_hotkeys_text(hotkeys))
		return
	hotkeys = parsed


# JNISingleton does not reliably expose plugin methods or signals to introspection.
static func _is_jni_singleton(obj: Object) -> bool:
	return obj.get_class() == "JNISingleton" or obj.is_class("JNISingleton")


static func _plugin_can_call(obj: Object, method_name: String) -> bool:
	return obj != null and (_is_jni_singleton(obj) or obj.has_method(method_name))


func _get_android_refresh_plugin() -> Object:
	if android_plugin_override != null:
		return android_plugin_override
	if effective_platform_kind() != "android":
		return null
	if Engine.has_singleton("LwsmfAndroidImporter"):
		return Engine.get_singleton("LwsmfAndroidImporter")
	return null


func _bind_mobile_display(host: Node) -> void:
	_mobile_display_host = weakref(host)
	_bind_android_refresh_plugin(_get_android_refresh_plugin())


func _bind_android_refresh_plugin(plugin: Object) -> void:
	if plugin == _android_refresh_plugin:
		return
	if is_instance_valid(_android_refresh_plugin):
		if _android_refresh_plugin.is_connected("display_refresh_changed", _on_android_display_refresh_changed):
			_android_refresh_plugin.disconnect("display_refresh_changed", _on_android_display_refresh_changed)
		if _android_refresh_plugin.is_connected("frame_rate_sync_completed", _on_android_frame_rate_sync_completed):
			_android_refresh_plugin.disconnect("frame_rate_sync_completed", _on_android_frame_rate_sync_completed)
	_android_refresh_plugin = plugin
	_android_async_sync = false
	if plugin == null:
		return
	var jni := _is_jni_singleton(plugin)
	if jni or plugin.has_signal("display_refresh_changed"):
		plugin.connect("display_refresh_changed", _on_android_display_refresh_changed)
	_android_async_sync = jni or plugin.has_signal("frame_rate_sync_completed")
	if _android_async_sync:
		plugin.connect("frame_rate_sync_completed", _on_android_frame_rate_sync_completed)


func _on_android_display_refresh_changed(active_hz: float) -> void:
	if not is_finite(active_hz) or active_hz <= 0.0:
		return
	if _has_android_refresh_sample and is_equal_approx(active_hz, _last_active_refresh_hz):
		return
	_last_active_refresh_hz = active_hz
	_has_android_refresh_sample = true
	if _mobile_display_host != null:
		var host: Node = _mobile_display_host.get_ref()
		if host == null or not host.is_inside_tree() or host.is_queued_for_deletion() \
				or not host._window_focused or host._app_paused or host.is_idle_throttled():
			return
	# Only the VSync cap depends on instantaneous Hz. Reapplying the tier would resample
	# the screen and could submit another native request from its own completion.
	var cap := _mobile_fps_cap(effective_target_fps(), active_hz, false)
	_active_pacing_policy["engine_max_fps"] = cap
	Engine.max_fps = cap


func _on_android_frame_rate_sync_completed(target: int, applied: bool, active_hz: float) -> void:
	if target != _android_pending_fps:
		return
	_android_pending_fps = -1
	_last_android_applied_fps = target if applied else -1
	_on_android_display_refresh_changed(active_hz)


func query_supported_refresh_rates() -> PackedFloat32Array:
	if effective_platform_kind() != "android" and android_plugin_override == null:
		_cached_supported_hz = PackedFloat32Array()
		return _cached_supported_hz
	var plugin := _get_android_refresh_plugin()
	if _plugin_can_call(plugin, "getSupportedRefreshRates"):
		var raw: Variant = plugin.call("getSupportedRefreshRates")
		_cached_supported_hz = parse_supported_refresh_rates(raw)
		return _cached_supported_hz
	_cached_supported_hz = PackedFloat32Array()
	return _cached_supported_hz


func supported_refresh_rates_hz() -> PackedFloat32Array:
	if effective_platform_kind() != "android" and android_plugin_override == null:
		return PackedFloat32Array()
	if _cached_supported_hz.is_empty():
		return query_supported_refresh_rates()
	return _cached_supported_hz


func _query_ios_max_refresh_rate_hz() -> float:
	if ios_refresh_bridge_override != null and ios_refresh_bridge_override.has_method("GetMaxSupportedRefreshRateHz"):
		var hz := float(ios_refresh_bridge_override.call("GetMaxSupportedRefreshRateHz"))
		if is_finite(hz) and hz > 0.0:
			return hz
	return 0.0


func raw_screen_refresh_rate_hz() -> float:
	if _has_android_refresh_sample:
		return _last_active_refresh_hz
	if is_finite(screen_refresh_rate_override_hz) and screen_refresh_rate_override_hz > 0.0:
		return screen_refresh_rate_override_hz
	if is_headless():
		return 60.0
	var screen := DisplayServer.window_get_current_screen()
	var hz := DisplayServer.screen_get_refresh_rate(screen)
	return hz if (is_finite(hz) and hz > 0.0) else 60.0


func active_refresh_rate_hz() -> float:
	if not is_mobile_effective() and is_finite(refresh_rate_override_hz) and refresh_rate_override_hz > 0.0:
		return refresh_rate_override_hz
	return raw_screen_refresh_rate_hz()


## LTPO downclocking must not remove the user's preferred tier from the menu.
func _sample_max_supported_refresh_rate_hz(active_hz: float) -> float:
	if is_finite(refresh_rate_override_hz) and refresh_rate_override_hz > 0.0:
		return refresh_rate_override_hz
	var kind := effective_platform_kind()
	if kind == "android":
		var rates := supported_refresh_rates_hz()
		if not rates.is_empty():
			return maxf(rates[0], active_hz)
	elif kind == "ios":
		return maxf(_query_ios_max_refresh_rate_hz(), active_hz)
	return active_hz


func update_refresh_rate_cache() -> float:
	_last_active_refresh_hz = active_refresh_rate_hz()
	_last_refresh_hz = _sample_max_supported_refresh_rate_hz(_last_active_refresh_hz)
	return _last_refresh_hz


## Windows refresh queries enumerate displays, so per-frame tier and label reads use the cache.
func max_supported_refresh_rate_hz() -> float:
	if is_finite(refresh_rate_override_hz) and refresh_rate_override_hz > 0.0:
		return refresh_rate_override_hz
	if is_finite(_last_refresh_hz) and _last_refresh_hz > 0.0:
		return _last_refresh_hz
	return update_refresh_rate_cache()


func current_refresh_rate_hz() -> float:
	return max_supported_refresh_rate_hz()


func available_tiers_for_current_screen() -> Array[int]:
	return available_fps_tiers(
		max_supported_refresh_rate_hz(),
		effective_platform_kind(),
		supported_refresh_rates_hz()
	)


## The target tier and its label are read every frame, so both are cached until a
## tier, refresh rate or override changes.
func _invalidate_target_fps_cache() -> void:
	_effective_target_fps_cache = 0
	_perf_label_cache = ""


func _invalidate_gamepad_label_cache() -> void:
	_gamepad_sensitivity_label_cache = ""


func effective_target_fps() -> int:
	if _effective_target_fps_cache > 0:
		return _effective_target_fps_cache
	_effective_target_fps_cache = clamp_target_fps_to_refresh(
		preferred_target_fps,
		max_supported_refresh_rate_hz(),
		effective_platform_kind(),
		supported_refresh_rates_hz()
	)
	return _effective_target_fps_cache


func target_fps() -> int:
	return effective_target_fps()


func set_preferred_target_fps(fps: int) -> int:
	preferred_target_fps = fps if fps in ALL_FPS_TIERS else 60
	_sync_legacy_perf_tier()
	return effective_target_fps()


func cycle_target_fps() -> int:
	update_refresh_rate_cache()
	var tiers := available_tiers_for_current_screen()
	var cur := effective_target_fps()
	var idx := tiers.find(cur)
	var next_fps: int = tiers[(idx + 1) % tiers.size()] if idx >= 0 else 60
	preferred_target_fps = next_fps
	_sync_legacy_perf_tier()
	return effective_target_fps()


func _sync_legacy_perf_tier() -> void:
	var eff := effective_target_fps()
	if eff <= 15:
		perf_tier = 2
	elif eff <= 30:
		perf_tier = 1
	else:
		perf_tier = 0


func perf_label() -> String:
	if not _perf_label_cache.is_empty():
		return _perf_label_cache
	var fps := effective_target_fps()
	_perf_label_cache = str(FPS_TIER_LABELS.get(fps, "%d fps" % fps))
	return _perf_label_cache


func low_power_idle_label() -> String:
	return "开" if low_power_idle_throttle else "关"


func should_use_windows_frame_pacer() -> bool:
	return bool(_active_pacing_policy.get("use_win_pacer", false))


func should_use_windows_timer_period() -> bool:
	return bool(_active_pacing_policy.get("use_win_timer_period", false))


func uses_managed_frame_pacing() -> bool:
	return int(_active_pacing_policy.get("engine_max_fps", 60)) == 0


func active_pacing_policy() -> Dictionary:
	return _active_pacing_policy.duplicate()


func scaling_mode_name() -> String:
	return SCALE_MODES[scale_mode_idx]


func auto_read_speed_label() -> String:
	return AUTO_READ_SPEED_LABELS[clampi(auto_read_speed, 0, AUTO_READ_SPEED_LABELS.size() - 1)]


func set_gamepad_prefs(swap_confirm_cancel: bool, cursor_sensitivity: float) -> void:
	gamepad_swap_confirm_cancel = swap_confirm_cancel
	var safe_sens := cursor_sensitivity if is_finite(cursor_sensitivity) else 1.0
	gamepad_cursor_sensitivity = clampf(safe_sens, 0.5, 2.0)


static func _safe_int(val: Variant, fallback: int) -> int:
	if val is int:
		return val
	if val is float:
		if is_finite(val):
			return int(val)
		return fallback
	return fallback


static func _safe_float(val: Variant, fallback: float) -> float:
	if val is float:
		return val if is_finite(val) else fallback
	if val is int:
		return float(val)
	return fallback


static func _safe_bool(val: Variant, fallback: bool) -> bool:
	if val is bool:
		return val
	return fallback


func gamepad_swap_label() -> String:
	return "B 确认 (日系)" if gamepad_swap_confirm_cancel else "A 确认 (美式)"


func gamepad_sensitivity_label() -> String:
	if not _gamepad_sensitivity_label_cache.is_empty():
		return _gamepad_sensitivity_label_cache
	var v := snappedf(clampf(gamepad_cursor_sensitivity, 0.5, 2.0), 0.05)
	if is_equal_approx(v * 10.0, roundf(v * 10.0)):
		_gamepad_sensitivity_label_cache = "%.1fx" % v
	else:
		_gamepad_sensitivity_label_cache = "%.2fx" % v
	return _gamepad_sensitivity_label_cache


func reset_android_applied_frame_rate() -> void:
	_has_android_refresh_sample = false
	_android_pending_fps = -1
	_last_android_applied_fps = -1
	_android_sync_fail_logged_fps = -1


## On-demand Android ActivityManager.MemoryInfo snapshot (never call per-frame).
func query_android_memory_info() -> Dictionary:
	if effective_platform_kind() != "android" and android_plugin_override == null:
		return {}
	var plugin := _get_android_refresh_plugin()
	if not _plugin_can_call(plugin, "getMemoryInfo"):
		return {}
	var raw_var: Variant = plugin.call("getMemoryInfo")
	if raw_var is Dictionary:
		return (raw_var as Dictionary).duplicate()
	var raw_text := str(raw_var).strip_edges()
	if raw_text.is_empty() or raw_text == "{}":
		return {}
	var parsed: Variant = JSON.parse_string(raw_text)
	if parsed is Dictionary:
		return parsed as Dictionary
	return {}


## Returns request acceptance. A queued request does not establish a display lock.
func sync_android_target_frame_rate(target: int, force: bool = false) -> bool:
	if effective_platform_kind() != "android" and android_plugin_override == null:
		return false
	if not force and (_last_android_applied_fps == target or _android_pending_fps == target):
		return true
	# A failed mode change can leave the surface and window at different rates.
	_last_android_applied_fps = -1
	_android_pending_fps = -1
	var plugin := _get_android_refresh_plugin()
	if not _plugin_can_call(plugin, "setTargetFrameRate"):
		return false
	_bind_android_refresh_plugin(plugin)
	if _android_async_sync:
		_android_pending_fps = target
	var accepted := bool(plugin.call("setTargetFrameRate", target))
	if accepted:
		if not _android_async_sync:
			_last_android_applied_fps = target
		_android_sync_fail_logged_fps = -1
	else:
		_android_pending_fps = -1
		if _android_sync_fail_logged_fps != target:
			_android_sync_fail_logged_fps = target
			push_warning("[DisplayAndHotkeyPrefs] Android setTargetFrameRate(%d) returned false; keeping retry open" % target)
	return accepted


func apply_performance_tier(win_pacer_available: bool = true, force_native_refresh_sync: bool = false) -> Dictionary:
	var headless := is_headless()
	var mobile := is_mobile_effective()
	if not headless:
		_last_screen_id = DisplayServer.window_get_current_screen()
	update_refresh_rate_cache()
	_sync_legacy_perf_tier()
	var target := effective_target_fps()
	sync_android_target_frame_rate(target, force_native_refresh_sync)
	var native_rate_locked := _last_android_applied_fps == target and (not _android_async_sync \
			or absf(_last_active_refresh_hz - float(target)) <= REFRESH_RATE_TOLERANCE_HZ)
	if headless and not mobile:
		_active_pacing_policy = {
			"vsync_mode": DisplayServer.VSYNC_ENABLED,
			"engine_max_fps": 0,
			"use_win_pacer": false,
			"use_win_timer_period": false,
		}
		Engine.max_fps = 0
		return _active_pacing_policy
	var exclusive_fs := not headless and DisplayServer.window_get_mode() == DisplayServer.WINDOW_MODE_EXCLUSIVE_FULLSCREEN
	var policy := compute_frame_pacing_policy(
		target,
		_last_active_refresh_hz,
		is_windows_platform(),
		not mobile,
		exclusive_fs,
		native_rate_locked
	)
	if bool(policy["use_win_pacer"]) and not win_pacer_available:
		policy["use_win_pacer"] = false
		policy["vsync_mode"] = DisplayServer.VSYNC_ENABLED
		policy["engine_max_fps"] = target
	_active_pacing_policy = policy
	var desired_vsync := int(policy["vsync_mode"])
	if not headless and _applied_vsync_mode != desired_vsync:
		DisplayServer.window_set_vsync_mode(desired_vsync)
		_applied_vsync_mode = desired_vsync
	Engine.max_fps = int(policy["engine_max_fps"])
	return _active_pacing_policy


func set_background_vsync_safe() -> void:
	if is_headless():
		return
	if _applied_vsync_mode != DisplayServer.VSYNC_ENABLED:
		DisplayServer.window_set_vsync_mode(DisplayServer.VSYNC_ENABLED)
		_applied_vsync_mode = DisplayServer.VSYNC_ENABLED
	_active_pacing_policy["vsync_mode"] = DisplayServer.VSYNC_ENABLED
	_active_pacing_policy["engine_max_fps"] = 10
	_active_pacing_policy["use_win_pacer"] = false
	_active_pacing_policy["use_win_timer_period"] = false
	Engine.max_fps = 10


func fit_window_to_usable_area() -> void:
	if is_headless() or not is_desktop_platform() or DisplayServer.window_get_mode() != DisplayServer.WINDOW_MODE_WINDOWED:
		return
	var usable := DisplayServer.screen_get_usable_rect()
	var current := DisplayServer.window_get_size()
	var fitted := fit_window_size(current, usable)
	if fitted == current:
		return
	DisplayServer.window_set_size(fitted)
	var pos := DisplayServer.window_get_position()
	DisplayServer.window_set_position(Vector2i(
		clampi(pos.x, usable.position.x, maxi(usable.position.x, usable.end.x - fitted.x)),
		clampi(pos.y, usable.position.y, maxi(usable.position.y, usable.end.y - fitted.y))))


func apply_mobile_viewport_scaling(window: Window) -> void:
	if not is_mobile_effective():
		return
	# VIEWPORT floors size / factor and forces a nearest blit of the HUD too.
	# CANVAS_ITEMS keeps the design rect for input and rasterizes text at screen scale.
	if window.content_scale_size != BASE_WINDOW_SIZE:
		window.content_scale_size = BASE_WINDOW_SIZE
	if window.content_scale_factor != 1.0:
		window.content_scale_factor = 1.0
	if window.content_scale_aspect != Window.CONTENT_SCALE_ASPECT_KEEP:
		window.content_scale_aspect = Window.CONTENT_SCALE_ASPECT_KEEP
	if window.content_scale_mode != Window.CONTENT_SCALE_MODE_CANVAS_ITEMS:
		window.content_scale_mode = Window.CONTENT_SCALE_MODE_CANVAS_ITEMS


func setup_mobile_scene(stage: PictureStage) -> void:
	if not is_mobile_effective():
		return
	_bind_mobile_display(stage.get_parent())
	var scene := SubViewport.new()
	scene.size = BASE_WINDOW_SIZE
	scene.disable_3d = true
	scene.gui_disable_input = true
	scene.render_target_update_mode = SubViewport.UPDATE_ONCE
	_mobile_scene_viewport = scene
	stage.add_child(scene)
	stage.layer(PictureStage.LAYER_MAP).reparent(scene, false)
	stage.setup_scene_pictures(scene)

	var surface := TextureRect.new()
	surface.mouse_filter = Control.MOUSE_FILTER_IGNORE
	surface.texture = scene.get_texture()
	stage.add_child(surface)
	surface.set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
	_mobile_scene_surface = surface
	_sync_mobile_scene_filter()


func _sync_mobile_scene_filter() -> void:
	if not is_instance_valid(_mobile_scene_surface):
		return
	var nearest := scale_mode_idx == 1
	if scale_mode_idx == 0:
		nearest = integer_scale_fits(_mobile_scene_surface.get_window().size, BASE_WINDOW_SIZE)
	_mobile_scene_surface.texture_filter = CanvasItem.TEXTURE_FILTER_NEAREST if nearest else CanvasItem.TEXTURE_FILTER_LINEAR


func refresh_mobile_scene() -> void:
	if is_instance_valid(_mobile_scene_viewport):
		_mobile_scene_viewport.render_target_update_mode = SubViewport.UPDATE_ONCE
		if OS.low_processor_usage_mode:
			var scene := _mobile_scene_viewport
			var canvas := scene.get_parent() as CanvasItem
			if canvas != null:
				canvas.queue_redraw()


func apply_scaling_mode(host: Node) -> void:
	_sync_mobile_scene_filter()
	refresh_mobile_scene()
	if is_headless() or host == null or not is_instance_valid(host) or not host.is_inside_tree():
		return
	var win := host.get_window()
	if win == null:
		return
	apply_mobile_viewport_scaling(win)
	var base: Vector2i = win.content_scale_size
	if base.x <= 0 or base.y <= 0:
		base = Vector2i(1024, 576)
	var integer_fit := integer_scale_fits(win.size, base)
	match scale_mode_idx:
		0:  # Integer
			if integer_fit:
				win.content_scale_stretch = Window.CONTENT_SCALE_STRETCH_INTEGER
				win.canvas_item_default_texture_filter = Viewport.DEFAULT_CANVAS_ITEM_TEXTURE_FILTER_NEAREST
			else:
				# Below 2x the integer floor collapses to 1x and shrinks the picture into a
				# corner of an oversized window; fitting beats pixel-perfect there.
				win.content_scale_stretch = Window.CONTENT_SCALE_STRETCH_FRACTIONAL
				win.canvas_item_default_texture_filter = Viewport.DEFAULT_CANVAS_ITEM_TEXTURE_FILTER_LINEAR
		1:  # Fit-Nearest
			win.content_scale_stretch = Window.CONTENT_SCALE_STRETCH_FRACTIONAL
			win.canvas_item_default_texture_filter = Viewport.DEFAULT_CANVAS_ITEM_TEXTURE_FILTER_NEAREST
		_:  # Fit-Linear
			win.content_scale_stretch = Window.CONTENT_SCALE_STRETCH_FRACTIONAL
			win.canvas_item_default_texture_filter = Viewport.DEFAULT_CANVAS_ITEM_TEXTURE_FILTER_LINEAR


func set_audio_mix(bgm_level: int, bgs_level: int, se_level: int, muted: bool) -> void:
	audio_bgm_level = clampi(bgm_level, 0, 10)
	audio_bgs_level = clampi(bgs_level, 0, 10)
	audio_se_level = clampi(se_level, 0, 10)
	audio_muted = muted


func apply_audio_settings(audio: Object) -> void:
	if audio != null and audio.has_method("set_user_mix"):
		audio.call("set_user_mix", audio_bgm_level, audio_bgs_level, audio_se_level, audio_muted)


func save_display_settings(assets: Object, settings_path: String = DISPLAY_SETTINGS_PATH, allow_headless: bool = false) -> void:
	if is_headless() and not allow_headless:
		return
	var cfg := ConfigFile.new()
	var win_size := windowed_size
	if not is_headless() and not fullscreen and DisplayServer.window_get_mode() == DisplayServer.WINDOW_MODE_WINDOWED:
		win_size = DisplayServer.window_get_size()
	cfg.set_value("display", "scale_mode", scale_mode_idx)
	cfg.set_value("display", "fullscreen", fullscreen)
	cfg.set_value("display", "target_fps", preferred_target_fps)
	cfg.set_value("display", "perf_tier", 2 if preferred_target_fps <= 15 else (1 if preferred_target_fps <= 30 else 0))
	cfg.set_value("display", "low_power_idle_throttle", low_power_idle_throttle)
	cfg.set_value("display", "show_title_fps", show_title_fps)
	if assets != null:
		cfg.set_value("display", "hd_textures", assets.hd_enabled)
	if win_size.x > 0 and win_size.y > 0:
		cfg.set_value("display", "window_width", win_size.x)
		cfg.set_value("display", "window_height", win_size.y)
	cfg.set_value("audio", "audio_bgm_level", clampi(audio_bgm_level, 0, 10))
	cfg.set_value("audio", "audio_bgs_level", clampi(audio_bgs_level, 0, 10))
	cfg.set_value("audio", "audio_se_level", clampi(audio_se_level, 0, 10))
	cfg.set_value("audio", "audio_muted", audio_muted)
	cfg.set_value("gameplay", "auto_read_speed", clampi(auto_read_speed, 0, AUTO_READ_SPEED_LABELS.size() - 1))
	cfg.set_value("gameplay", "touch_choice_double_tap", touch_choice_double_tap)
	cfg.set_value("gamepad", "swap_confirm_cancel", gamepad_swap_confirm_cancel)
	cfg.set_value("gamepad", "cursor_sensitivity", clampf(gamepad_cursor_sensitivity, 0.5, 2.0))
	_AtomicFiles.write_text_atomic(settings_path, cfg.encode_to_text())


func load_display_settings(host: Node, assets: Object, audio: Object = null, settings_path: String = DISPLAY_SETTINGS_PATH, allow_headless: bool = false) -> void:
	if is_headless() and not allow_headless:
		apply_audio_settings(audio)
		return
	var cfg := ConfigFile.new()
	if cfg.load(settings_path) != OK:
		low_power_idle_throttle = default_low_power_idle_throttle()
		if is_mobile_effective() and not is_headless():
			var tiers := available_tiers_for_current_screen()
			preferred_target_fps = 60 if low_power_idle_throttle and tiers.has(60) else (int(tiers[0]) if not tiers.is_empty() else 60)
		else:
			preferred_target_fps = 60
		_sync_legacy_perf_tier()
		apply_audio_settings(audio)
		if not is_headless():
			fit_window_to_usable_area()
			apply_scaling_mode(host)
			apply_performance_tier()
		return
	scale_mode_idx = clampi(_safe_int(cfg.get_value("display", "scale_mode", scale_mode_idx), scale_mode_idx), 0, SCALE_MODES.size() - 1)
	if cfg.has_section_key("display", "target_fps"):
		var raw_fps := _safe_int(cfg.get_value("display", "target_fps", 60), 60)
		preferred_target_fps = raw_fps if raw_fps in ALL_FPS_TIERS else 60
	else:
		var legacy_tier := clampi(_safe_int(cfg.get_value("display", "perf_tier", 0), 0), 0, PERF_FPS_LEVELS.size() - 1)
		preferred_target_fps = PERF_FPS_LEVELS[legacy_tier]
	_sync_legacy_perf_tier()
	var default_low_power := default_low_power_idle_throttle()
	low_power_idle_throttle = _safe_bool(cfg.get_value("display", "low_power_idle_throttle", default_low_power), default_low_power)
	show_title_fps = _safe_bool(cfg.get_value("display", "show_title_fps", false), false)
	var bgm_raw: Variant = cfg.get_value("audio", "audio_bgm_level", cfg.get_value("display", "audio_bgm_level", 10))
	var bgs_raw: Variant = cfg.get_value("audio", "audio_bgs_level", cfg.get_value("display", "audio_bgs_level", 10))
	var se_raw: Variant = cfg.get_value("audio", "audio_se_level", cfg.get_value("display", "audio_se_level", 10))
	var muted_raw: Variant = cfg.get_value("audio", "audio_muted", cfg.get_value("display", "audio_muted", false))
	set_audio_mix(_safe_int(bgm_raw, 10), _safe_int(bgs_raw, 10), _safe_int(se_raw, 10), _safe_bool(muted_raw, false))
	var speed_raw: Variant = cfg.get_value("gameplay", "auto_read_speed", cfg.get_value("display", "auto_read_speed", 1))
	auto_read_speed = clampi(_safe_int(speed_raw, 1), 0, AUTO_READ_SPEED_LABELS.size() - 1)
	var double_tap_raw: Variant = cfg.get_value("gameplay", "touch_choice_double_tap", cfg.get_value("display", "touch_choice_double_tap", false))
	touch_choice_double_tap = _safe_bool(double_tap_raw, false)
	gamepad_swap_confirm_cancel = _safe_bool(cfg.get_value("gamepad", "swap_confirm_cancel", false), false)
	gamepad_cursor_sensitivity = clampf(_safe_float(cfg.get_value("gamepad", "cursor_sensitivity", 1.0), 1.0), 0.5, 2.0)
	apply_audio_settings(audio)
	if is_headless():
		return
	apply_performance_tier()
	if assets != null and cfg.has_section_key("display", "hd_textures"):
		assets.set_hd_enabled(_safe_bool(cfg.get_value("display", "hd_textures", assets.hd_enabled), assets.hd_enabled))
	if is_desktop_platform():
		var w := _safe_int(cfg.get_value("display", "window_width", 0), 0)
		var h := _safe_int(cfg.get_value("display", "window_height", 0), 0)
		var want_fs := _safe_bool(cfg.get_value("display", "fullscreen", false), false)
		if w > 0 and h > 0:
			var usable := DisplayServer.screen_get_usable_rect()
			var clamped := clamp_window_size(Vector2i(w, h), usable)
			windowed_size = clamped
			if not want_fs:
				DisplayServer.window_set_size(clamped)
		elif not want_fs:
			fit_window_to_usable_area()
		if want_fs:
			windowed_position = DisplayServer.window_get_position()
			if windowed_size == Vector2i.ZERO:
				windowed_size = BASE_WINDOW_SIZE
			DisplayServer.window_set_mode(DisplayServer.WINDOW_MODE_FULLSCREEN)
			fullscreen = true
	apply_scaling_mode(host)
	if is_desktop_platform() and host != null and is_instance_valid(host):
		apply_scaling_mode.call_deferred(host)


func display_is_fullscreen() -> bool:
	return fullscreen or (
		DisplayServer.window_get_mode() == DisplayServer.WINDOW_MODE_FULLSCREEN
		or DisplayServer.window_get_mode() == DisplayServer.WINDOW_MODE_EXCLUSIVE_FULLSCREEN
	)


func center_window(win_size: Vector2i) -> void:
	var usable := DisplayServer.screen_get_usable_rect()
	if usable.size.x <= 0 or usable.size.y <= 0:
		return
	var pos := Vector2i(
		usable.position.x + maxi(0, (usable.size.x - win_size.x) / 2),
		usable.position.y + maxi(0, (usable.size.y - win_size.y) / 2)
	)
	DisplayServer.window_set_position(Vector2i(
		clampi(pos.x, usable.position.x, maxi(usable.position.x, usable.end.x - win_size.x)),
		clampi(pos.y, usable.position.y, maxi(usable.position.y, usable.end.y - win_size.y))))


func apply_windowed_size(host: Node, desired: Vector2i, overlays: Control, assets: Object) -> void:
	var usable := DisplayServer.screen_get_usable_rect()
	var fitted := clamp_window_size(fit_window_size(desired, usable), usable)
	DisplayServer.window_set_mode(DisplayServer.WINDOW_MODE_WINDOWED)
	DisplayServer.window_set_size(fitted)
	windowed_size = fitted
	fullscreen = false
	center_window(fitted)
	call_deferred("_apply_windowed_layout_deferred", host, overlays)
	save_display_settings(assets)


func _apply_windowed_layout_deferred(host: Node, overlays: Control) -> void:
	if host != null and is_instance_valid(host):
		apply_scaling_mode(host)
	if overlays != null and is_instance_valid(overlays):
		apply_safe_area(host, overlays)


func enter_fullscreen(assets: Object) -> void:
	windowed_position = DisplayServer.window_get_position()
	windowed_size = DisplayServer.window_get_size()
	DisplayServer.window_set_mode(DisplayServer.WINDOW_MODE_FULLSCREEN)
	fullscreen = true
	save_display_settings(assets)


func apply_safe_area(host: Node, overlays: Control) -> Dictionary:
	if overlays == null:
		return {}
	if is_headless():
		overlays.apply_safe_area({})
		return {}
	var win_pos := DisplayServer.window_get_position()
	var win_size := DisplayServer.window_get_size()
	var safe := DisplayServer.get_display_safe_area()
	last_safe_area = safe
	if win_size.x <= 0 or win_size.y <= 0 or safe.size.x <= 0 or safe.size.y <= 0:
		overlays.apply_safe_area({})
		return {}
	var base := Vector2i(1024, 576)
	var integer_stretch := false
	var win := host.get_window() if host != null and host.is_inside_tree() else null
	if win != null:
		if win.content_scale_size.x > 0 and win.content_scale_size.y > 0:
			base = win.content_scale_size
		integer_stretch = win.content_scale_stretch == Window.CONTENT_SCALE_STRETCH_INTEGER
	var insets := safe_area_insets(win_size, safe, base, integer_stretch, win_pos)
	overlays.apply_safe_area(insets)
	return insets


func on_window_size_changed(host: Node) -> void:
	var mobile := is_mobile_effective()
	if mobile:
		# A fold or rotation can deliver both the window signal and the OS notification.
		if _mobile_resize_pending:
			return
		_bind_mobile_display(host)
		_has_android_refresh_sample = false
		_mobile_resize_pending = true
		await host.get_tree().process_frame
		_mobile_resize_pending = false
		if not is_instance_valid(host) or not host.is_inside_tree() or host.is_queued_for_deletion():
			return
		_cached_supported_hz.clear()
	apply_scaling_mode(host)
	host._apply_safe_area()
	if mobile and host._window_focused and not host._app_paused:
		host._apply_performance_tier(true)


func poll_safe_area_and_title_fps(delta: float, host: Node, overlays: Control) -> void:
	if is_mobile_effective():
		if _mobile_display_host == null:
			_bind_mobile_display(host)
		return
	if not is_headless():
		safe_area_poll_timer += delta
		if safe_area_poll_timer >= 0.5:
			safe_area_poll_timer = 0.0
			var screen_changed := false
			var cur_screen := DisplayServer.window_get_current_screen()
			_refresh_poll_tick += 1
			if cur_screen != _last_screen_id:
				screen_changed = true
				_refresh_poll_tick = 0
			if screen_changed or _refresh_poll_tick >= REFRESH_POLL_EVERY_N_TICKS:
				_refresh_poll_tick = 0
				var active_hz := active_refresh_rate_hz()
				var cur_hz := _sample_max_supported_refresh_rate_hz(active_hz)
				if screen_changed or absf(cur_hz - _last_refresh_hz) > 0.5:
					_last_screen_id = cur_screen
					_last_refresh_hz = cur_hz
					if host != null and host.has_method("_apply_performance_tier"):
						host.call("_apply_performance_tier")
					else:
						apply_performance_tier()
			if screen_changed:
				var current_safe := DisplayServer.get_display_safe_area()
				if current_safe != last_safe_area:
					if host != null and host.has_method("_apply_safe_area"):
						host.call("_apply_safe_area")
					else:
						apply_safe_area(host, overlays)
	if show_title_fps and not is_headless() and is_desktop_platform():
		title_fps_timer += delta
		if title_fps_timer >= 0.5:
			title_fps_timer = 0.0
			DisplayServer.window_set_title(format_titlebar_fps())


func format_titlebar_fps() -> String:
	return "%s | Screen:%d VM:%d | %s" % [
		DESKTOP_WINDOW_TITLE,
		int(Engine.get_frames_per_second()),
		target_fps(),
		perf_label(),
	]

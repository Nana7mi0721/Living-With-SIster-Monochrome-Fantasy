class_name NativeFilePickerHelper
extends RefCounted
## Android SAF / ShareSheet JNI bridge and iOS file picker bridge glue.

const _SaveTransferArchive := preload("res://presentation_gd/SaveTransferArchive.gd")
const _CrashFlightRecorder := preload("res://presentation_gd/CrashFlightRecorder.gd")
const _Scripts := preload("res://presentation_gd/DeferredScripts.gd")
const _LEGACY_TOKEN := 0

# The Android importer outlives scenes. A late callback must never match a new scene's export.
static var _export_token_mutex := Mutex.new()
static var _export_sequence := 0
static var _detached_exports: Dictionary = {}
# Tokenless callbacks identify only the importer, even after the transfer panel closes.
static var _legacy_exports: Dictionary = {}

var _host_ref: WeakRef


func _init(host: Control) -> void:
	_host_ref = weakref(host)


func _host() -> Control:
	if _host_ref == null:
		return null
	return _host_ref.get_ref() as Control


static func is_ios_import_temp_path(file_path: String) -> bool:
	return file_path.replace("\\", "/").get_base_dir().get_file().begins_with("Lwsmf-import-")


static func _normalize_abs_path(raw: String) -> String:
	var norm := raw.replace("\\", "/").simplify_path()
	if norm.length() > 1:
		norm = norm.trim_suffix("/")
	return norm


static func _is_within_allowed_temp_root(file_path: String) -> bool:
	var candidate := _normalize_abs_path(file_path)
	if candidate.is_empty():
		return false
	if _SaveTransferArchive._is_active_transfer_path(candidate):
		return true
	var ios_temp := is_ios_import_temp_path(candidate)
	if ios_temp and _SaveTransferArchive._is_active_transfer_path(candidate.get_base_dir()):
		return true
	var roots: Array[String] = [
		OS.get_cache_dir(),
		OS.get_user_data_dir().path_join("cache"),
	]
	if ios_temp:
		roots.append(OS.get_user_data_dir())
	for raw_root in roots:
		var root := _normalize_abs_path(raw_root)
		if root.is_empty():
			continue
		var prefix := root + "/"
		if OS.has_feature("windows"):
			if candidate.to_lower().begins_with(prefix.to_lower()):
				return true
		elif candidate.begins_with(prefix):
			return true
	return false


static func cleanup_temp_import_file(file_path: String) -> void:
	if not _is_within_allowed_temp_root(file_path):
		_SaveTransferArchive.unregister_active_transfer_path(file_path)
		return
	if is_ios_import_temp_path(file_path):
		var base_dir := file_path.get_base_dir()
		_SaveTransferArchive.unregister_active_transfer_path(base_dir)
		_SaveTransferArchive.remove_dir_recursive(base_dir)
	else:
		_SaveTransferArchive.unregister_active_transfer_path(file_path)
		if FileAccess.file_exists(file_path):
			DirAccess.remove_absolute(file_path)


func cleanup_ios_export_temp() -> void:
	var h := _host()
	if h == null or h._ios_export_temp_dir.is_empty():
		return
	_SaveTransferArchive.unregister_active_transfer_path(h._ios_export_temp_dir)
	_SaveTransferArchive.remove_dir_recursive(h._ios_export_temp_dir)
	h._ios_export_temp_dir = ""


func is_ios_picker_active() -> bool:
	var h := _host()
	return h != null and not h._ios_picker_mode.is_empty()


func reject_if_ios_picker_busy(target_panel: String = "") -> bool:
	var h := _host()
	if h == null:
		return false
	if h._ios_picker_mode == "abandoned":
		poll_ios_file_picker()
	if h._ios_picker_mode.is_empty():
		return false
	var msg := "请先完成或取消当前系统文件选择。"
	var use_mods: bool = target_panel == "mods" or (target_panel.is_empty() and h._mods_open and not h._transfer_open)
	if use_mods and h._mods_status_label != null:
		h._mods_status_label.text = msg
	elif h._transfer_status != null:
		h._transfer_status.text = msg
	return true


func get_android_importer() -> Object:
	var h := _host()
	if h != null and h._android_importer_override != null:
		return h._android_importer_override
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


static func read_ios_picker_error(picker: Object, fallback: String = "") -> String:
	if picker != null:
		var raw_err: Variant = picker.get("LastError")
		if raw_err != null:
			var msg := str(raw_err).strip_edges()
			if not msg.is_empty():
				return msg
	return fallback if not fallback.is_empty() else "原生桥接不可用"


func ensure_ios_picker() -> Object:
	var h := _host()
	if h == null:
		return null
	if h._ios_picker != null:
		return h._ios_picker
	if not h._is_ios_platform():
		h._ios_picker_last_error = ""
		return null
	var bridge: Object = _Scripts.ios_file_picker_bridge.new()
	if bridge == null:
		h._ios_picker_last_error = "无法初始化系统文件选择器桥接"
		return null
	if not bridge.has_method("IsAvailable") or not bool(bridge.call("IsAvailable")):
		h._ios_picker_last_error = read_ios_picker_error(bridge, "系统文件选择器符号不可用")
		return null
	h._ios_picker_last_error = ""
	h._ios_picker = bridge
	return h._ios_picker


func poll_ios_file_picker() -> void:
	var h := _host()
	if h == null or h._ios_picker_mode.is_empty():
		return
	if h._ios_picker == null or not h._ios_picker.has_method("PollResult"):
		return
	var res_var: Variant = h._ios_picker.call("PollResult")
	if not (res_var is Dictionary):
		return
	var res: Dictionary = res_var
	if res.is_empty():
		return
	var mode: String = h._ios_picker_mode
	h._ios_picker_mode = ""
	var status := int(res.get("status", 2))
	var path := str(res.get("path", ""))
	var raw_err := str(res.get("error", "")).strip_edges()
	if raw_err.is_empty() and status != 0 and status != 1:
		raw_err = read_ios_picker_error(h._ios_picker, "")
		if raw_err == "原生桥接不可用":
			raw_err = ""
	var safe_err := _CrashFlightRecorder.redact_text(raw_err) if not raw_err.is_empty() else ""
	# Only the iOS picker supplies a private import directory. Desktop dialogs return originals.
	var staged_copy := is_ios_import_temp_path(path)
	if staged_copy and status == 0 and not path.is_empty():
		_SaveTransferArchive.register_active_transfer_path(path.get_base_dir())
	if mode == "import":
		if status == 0 and not path.is_empty():
			if h._transfer_open:
				Callable(h, "_on_transfer_file_selected").call(path, staged_copy)
			elif staged_copy:
				cleanup_temp_import_file(path)
		elif status == 1:
			if h._transfer_status != null:
				h._transfer_status.text = "已取消选择导入文件。"
		else:
			if h._transfer_status != null:
				h._transfer_status.text = ("无法从“文件”应用读取所选存档（%s）。" % safe_err) \
					if not safe_err.is_empty() else "无法从“文件”应用读取所选存档。"
	elif mode == "import_mod":
		if status == 0 and not path.is_empty():
			if h._mods_open:
				Callable(h, "_on_mod_zip_file_selected").call(path, staged_copy)
			elif staged_copy:
				cleanup_temp_import_file(path)
		elif status == 1:
			if h._mods_status_label != null:
				h._mods_status_label.text = "已取消选择 Mod 文件。"
		else:
			if h._mods_status_label != null:
				h._mods_status_label.text = ("无法从“文件”应用读取所选 Mod（%s）。" % safe_err) \
					if not safe_err.is_empty() else "无法从“文件”应用读取所选 Mod。"
	elif mode == "export":
		cleanup_ios_export_temp()
		h._set_transfer_view("main")
		if status == 0:
			if h._transfer_status != null:
				h._transfer_status.text = "已通过系统“文件”应用导出存档。"
			h.show_toast("存档导出成功")
		elif status == 1:
			if h._transfer_status != null:
				h._transfer_status.text = "已取消导出存档。"
		else:
			if h._transfer_status != null:
				h._transfer_status.text = "系统“文件”应用导出失败。"
	elif mode == "export_diagnostics":
		if status == 0:
			h.show_toast("诊断日志已通过系统“文件”导出")
		elif status != 1:
			h.show_toast("诊断日志已复制到剪贴板")
	else:
		if mode == "abandoned" and h._ios_export_temp_dir.is_empty() and staged_copy:
			cleanup_temp_import_file(path)
		cleanup_ios_export_temp()


## iOS has no save-file dialog, so materialize the export locally and hand it to the system picker.
func export_via_ios_picker(mode: String, default_name: String) -> bool:
	var h := _host()
	if h == null or reject_if_ios_picker_busy():
		return false
	var ios_picker := ensure_ios_picker()
	if ios_picker == null:
		if h._transfer_status != null:
			h._transfer_status.text = "无法打开系统“文件”应用进行导出（%s）" % read_ios_picker_error(null, h._ios_picker_last_error)
		return false
	cleanup_ios_export_temp()
	var temp_dir := ProjectSettings.globalize_path("user://cache/transfer/ios_export_%d" % Time.get_ticks_usec())
	DirAccess.make_dir_recursive_absolute(temp_dir)
	var safe_name := default_name.replace("\\", "/").get_file()
	if safe_name.is_empty() or safe_name == "." or safe_name == "..":
		safe_name = "lwsmf_saves.zip"
	var temp_path := temp_dir.path_join(safe_name)
	var export_ok := bool(Callable(h, "_execute_single_export").call(h._export_slot, h._export_format_id, temp_path, false)) \
		if mode == "export_wizard_single" \
		else bool(Callable(h, "_execute_all_export").call(h._export_format_id, temp_path, false))
	if not export_ok or not FileAccess.file_exists(temp_path):
		_SaveTransferArchive.remove_dir_recursive(temp_dir)
		if h._transfer_status != null:
			h._transfer_status.text = "导出失败：未能生成待导出文件。"
		return false
	if bool(ios_picker.call("ExportFile", temp_path, default_name)):
		h._ios_picker_mode = "export"
		h._ios_export_temp_dir = temp_dir
		_SaveTransferArchive.register_active_transfer_path(temp_dir)
		if h._transfer_status != null:
			h._transfer_status.text = "请在“文件”应用中选择导出保存位置..."
		return true
	_SaveTransferArchive.remove_dir_recursive(temp_dir)
	if h._transfer_status != null:
		h._transfer_status.text = "无法打开系统“文件”应用进行导出（%s）" % read_ios_picker_error(ios_picker, "调用系统导出选择器失败")
	return false


func open_file_dialog(mode: String, filters: PackedStringArray, default_name: String = "") -> void:
	var h := _host()
	if h == null:
		return
	h._file_dialog_mode = mode
	var is_save := mode.begins_with("export_")
	if h._is_ios_platform():
		if is_save:
			export_via_ios_picker(mode, default_name)
			return
		if reject_if_ios_picker_busy():
			return
		var ios_picker := ensure_ios_picker()
		if ios_picker != null and bool(ios_picker.call("PickImportFile")):
			h._ios_picker_mode = "import"
			if h._transfer_status != null:
				h._transfer_status.text = "请在“文件”应用中选择要导入的存档..."
			return
		var imp_err := read_ios_picker_error(ios_picker, h._ios_picker_last_error)
		if h._transfer_status != null:
			h._transfer_status.text = "无法打开系统“文件”应用进行导入（%s）" % imp_err
		return
	if not is_save and h._is_android_platform():
		var android_importer := get_android_importer()
		if android_importer != null:
			if android_plugin_can_call(android_importer, "launch_smart_file_picker") and bool(android_importer.call("launch_smart_file_picker")):
				h._pending_picker_owner = "transfer"
				if h._transfer_status != null:
					h._transfer_status.text = "请在文件管理器中选择要导入的存档..."
				return
			if h._transfer_status != null:
				h._transfer_status.text = "当前设备未检测到可用的文件选择器，请使用上方「局域网扫码传档」，或在微信/QQ 中选择存档“用其他应用打开”直接导入。"
			return
	if DisplayServer.get_name() == "headless":
		return
	if DisplayServer.has_feature(DisplayServer.FEATURE_NATIVE_DIALOG_FILE):
		var native_mode := DisplayServer.FILE_DIALOG_MODE_SAVE_FILE if is_save else DisplayServer.FILE_DIALOG_MODE_OPEN_FILE
		var title := "导出存档" if is_save else ("选择 Mod 压缩包 (.zip)" if mode == "import_mod_zip" else "选择存档文件")
		var start_dir := OS.get_system_dir(OS.SYSTEM_DIR_DOWNLOADS) if not OS.has_feature("mobile") else ""
		var err := DisplayServer.file_dialog_show(
			title, start_dir, default_name if is_save else "", false, native_mode, filters,
			Callable(h, "_on_native_file_dialog_result")
		)
		if err == OK:
			return
	var is_android := OS.has_feature("android")
	if h._file_dialog == null:
		h._file_dialog = FileDialog.new()
		h._file_dialog.access = FileDialog.ACCESS_USERDATA if is_android else FileDialog.ACCESS_FILESYSTEM
		h._file_dialog.use_native_dialog = true
		h._file_dialog.theme = h.theme
		if is_android:
			h._file_dialog.current_dir = "user://"
		else:
			var user_dir := OS.get_user_data_dir()
			if not user_dir.is_empty() and DirAccess.dir_exists_absolute(user_dir):
				h._file_dialog.current_dir = user_dir
		h._file_dialog.file_selected.connect(Callable(h, "_on_file_dialog_file_selected"))
		h.add_child(h._file_dialog)
	if is_android and h._transfer_status != null:
		h._transfer_status.text = "Android 回退目录为应用私有目录，或请优先通过「局域网扫码传档」或系统分享导入。"
	h._file_dialog.filters = filters
	if is_save:
		h._file_dialog.file_mode = FileDialog.FILE_MODE_SAVE_FILE
		h._file_dialog.current_file = default_name
	else:
		h._file_dialog.file_mode = FileDialog.FILE_MODE_OPEN_FILE
		h._file_dialog.current_file = ""
	h._file_dialog.popup_centered_ratio(0.75)


func has_android_export_plugin() -> bool:
	var android_importer := get_android_importer()
	return android_plugin_can_call(android_importer, "export_via_sharesheet") \
		and android_plugin_can_call(android_importer, "export_to_local_storage")


func refresh_android_export_options() -> void:
	var h := _host()
	if h == null:
		return
	var has_plugin := has_android_export_plugin()
	if h._transfer_android_export_label != null:
		h._transfer_android_export_label.text = "已选择格式：%s\n文件：%s" % [
			h._format_display_name(h._export_format_id),
			h._pending_android_export_name,
		]
	if h._transfer_android_share_btn != null:
		h._transfer_android_share_btn.visible = has_plugin
	if h._transfer_android_fallback_hint != null:
		h._transfer_android_fallback_hint.visible = not has_plugin
	if h._transfer_status != null:
		h._transfer_status.text = "请选择「系统分享」或「保存到手机目录」完成导出。" \
			if has_plugin \
			else "当前未启用完整导出插件，「系统分享」已隐藏，请点击「保存到手机目录」。"


static func _remove_android_export_dir(dir_path: String) -> void:
	if dir_path.is_empty():
		return
	_SaveTransferArchive.unregister_active_transfer_path(dir_path)
	_SaveTransferArchive.remove_dir_recursive(dir_path)


func cleanup_android_export_temp() -> void:
	var h := _host()
	if h == null:
		return
	_remove_android_export_dir(h._android_export_temp_dir)
	h._android_export_temp_dir = ""


func retire_active_android_export(token: int) -> void:
	var h := _host()
	if h == null:
		return
	if token > 0 and not h._android_export_temp_dir.is_empty():
		var dir_path: String = h._android_export_temp_dir
		h._android_retired_export_dirs.append(dir_path)
		h._android_retired_export_tokens.append({"token": token, "dir": dir_path})
	h._android_export_temp_dir = ""
	set_android_export_state(false, "save", 0)


func detach_android_exports() -> void:
	var h := _host()
	var importer := get_android_importer()
	if h == null or importer == null:
		return
	var id := importer.get_instance_id()
	var legacy := _take_legacy_export(importer)
	if legacy.is_empty() and h._android_retired_export_tokens.is_empty():
		return
	if not _detached_exports.has(id):
		_detached_exports[id] = {}
		_set_detached_export_callbacks(importer, true)
	var pending: Dictionary = _detached_exports[id]
	if not legacy.is_empty():
		pending[_LEGACY_TOKEN] = legacy["dir"]
	for entry in h._android_retired_export_tokens:
		pending[entry["token"]] = entry["dir"]
	h._android_retired_export_tokens.clear()
	h._android_retired_export_dirs.clear()


static func _set_detached_export_callbacks(importer: Object, enabled: bool) -> void:
	for event: String in ["save_exported", "save_export_failed", "save_exported_with_token", "save_export_failed_with_token"]:
		if not android_plugin_can_connect(importer, event):
			continue
		var callback := _finish_detached_export.bind(importer) if event.ends_with("_with_token") \
			else _finish_detached_export.bind(_LEGACY_TOKEN, importer)
		if enabled:
			importer.connect(event, callback)
		else:
			importer.disconnect(event, callback)


static func _finish_detached_export(_message: String, token: int, importer: Object) -> void:
	var id := importer.get_instance_id()
	var pending: Dictionary = _detached_exports[id]
	if token <= 0:
		token = _LEGACY_TOKEN
	if not pending.has(token):
		return
	var dir_path: String = pending[token]
	pending.erase(token)
	_remove_android_export_dir(dir_path)
	if pending.is_empty():
		_set_detached_export_callbacks(importer, false)
		_detached_exports.erase(id)


func cleanup_retired_android_export_dirs() -> void:
	var h := _host()
	if h == null:
		return
	h._android_retired_export_tokens.clear()
	for dir_path in h._android_retired_export_dirs:
		_remove_android_export_dir(dir_path)
	h._android_retired_export_dirs.clear()


func pop_retired_android_export_dir(expected_token: int = -1) -> String:
	var h := _host()
	if h == null or expected_token <= 0:
		return ""
	for i in range(h._android_retired_export_tokens.size()):
		var entry: Dictionary = h._android_retired_export_tokens[i]
		if entry["token"] == expected_token:
			h._android_retired_export_tokens.remove_at(i)
			h._android_retired_export_dirs.erase(entry["dir"])
			return entry["dir"]
	return ""


func reject_if_android_export_busy() -> bool:
	var h := _host()
	if h == null:
		return false
	var importer := get_android_importer()
	var id := importer.get_instance_id() if importer != null else 0
	var waiting_for_legacy: bool = _legacy_exports.has(id) or _detached_exports.get(id, {}).has(_LEGACY_TOKEN)
	if not waiting_for_legacy and not bool(android_export_state_snapshot().get("in_flight", false)):
		return false
	if h._transfer_status != null:
		h._transfer_status.text = "正在导出存档，请等待当前导出完成..."
	return true


func android_plugin_supports_tokenized_export(importer: Object, method_name: String) -> bool:
	return android_plugin_can_call(importer, method_name) \
		and android_plugin_can_connect(importer, "save_exported_with_token") \
		and android_plugin_can_connect(importer, "save_export_failed_with_token")


func connect_android_export_signals(importer: Object) -> void:
	var h := _host()
	if h == null or importer == null or not is_instance_valid(importer):
		return
	if android_plugin_can_connect(importer, "save_exported_with_token"):
		var cb_tok_ok := Callable(h, "_on_android_save_exported_with_token")
		if not importer.is_connected("save_exported_with_token", cb_tok_ok):
			importer.connect("save_exported_with_token", cb_tok_ok)
	if android_plugin_can_connect(importer, "save_export_failed_with_token"):
		var cb_tok_fail := Callable(h, "_on_android_save_export_failed_with_token")
		if not importer.is_connected("save_export_failed_with_token", cb_tok_fail):
			importer.connect("save_export_failed_with_token", cb_tok_fail)
	if android_plugin_can_connect(importer, "save_exported"):
		var cb_ok := Callable(h, "_on_android_save_exported")
		if not importer.is_connected("save_exported", cb_ok):
			importer.connect("save_exported", cb_ok)
	if android_plugin_can_connect(importer, "save_export_failed"):
		var cb_fail := Callable(h, "_on_android_save_export_failed")
		if not importer.is_connected("save_export_failed", cb_fail):
			importer.connect("save_export_failed", cb_fail)
	if android_plugin_can_connect(importer, "import_failed"):
		var cb_imp_fail := Callable(h, "_on_android_import_failed")
		if not importer.is_connected("import_failed", cb_imp_fail):
			importer.connect("import_failed", cb_imp_fail)


func on_android_import_failed(reason: String) -> void:
	var h := _host()
	if h == null:
		return
	var safe_reason := _CrashFlightRecorder.redact_text(reason.strip_edges())
	if safe_reason.is_empty():
		safe_reason = "所选文件未通过安全校验"
	var owner: String = h._pending_picker_owner
	h._pending_picker_owner = ""
	if owner == "mods" or h._mods_open:
		h._mods_picker_active = false
		if h._mods_status_label != null:
			h._mods_status_label.text = "导入 Mod 失败：%s" % safe_reason
		h.show_toast("导入 Mod 失败")
	elif h._transfer_status != null:
		h._transfer_status.text = "导入文件失败：%s" % safe_reason
		h.show_toast("导入失败")


func disconnect_android_export_signals() -> void:
	var h := _host()
	if h == null:
		return
	var importers: Array = []
	if h._android_importer_override != null and is_instance_valid(h._android_importer_override):
		importers.append(h._android_importer_override)
	if Engine.has_singleton("LwsmfAndroidImporter"):
		var singleton := Engine.get_singleton("LwsmfAndroidImporter")
		if singleton != null and is_instance_valid(singleton):
			importers.append(singleton)
	for importer in importers:
		if android_plugin_can_connect(importer, "save_exported_with_token"):
			var cb_tok_ok := Callable(h, "_on_android_save_exported_with_token")
			if importer.is_connected("save_exported_with_token", cb_tok_ok):
				importer.disconnect("save_exported_with_token", cb_tok_ok)
		if android_plugin_can_connect(importer, "save_export_failed_with_token"):
			var cb_tok_fail := Callable(h, "_on_android_save_export_failed_with_token")
			if importer.is_connected("save_export_failed_with_token", cb_tok_fail):
				importer.disconnect("save_export_failed_with_token", cb_tok_fail)
		if android_plugin_can_connect(importer, "save_exported"):
			var cb_ok := Callable(h, "_on_android_save_exported")
			if importer.is_connected("save_exported", cb_ok):
				importer.disconnect("save_exported", cb_ok)
		if android_plugin_can_connect(importer, "save_export_failed"):
			var cb_fail := Callable(h, "_on_android_save_export_failed")
			if importer.is_connected("save_export_failed", cb_fail):
				importer.disconnect("save_export_failed", cb_fail)
		if android_plugin_can_connect(importer, "import_failed"):
			var cb_imp_fail := Callable(h, "_on_android_import_failed")
			if importer.is_connected("import_failed", cb_imp_fail):
				importer.disconnect("import_failed", cb_imp_fail)


func next_android_export_token() -> int:
	_export_token_mutex.lock()
	_export_sequence += 1
	var token := _export_sequence
	_export_token_mutex.unlock()
	return token


func _begin_android_export(importer: Object, token: int, kind: String, temp_dir: String = "") -> void:
	if token == _LEGACY_TOKEN:
		_legacy_exports[importer.get_instance_id()] = {"owner": get_instance_id(), "dir": temp_dir}
	set_android_export_state(true, kind, token)


func _take_legacy_export(importer: Object) -> Dictionary:
	var id := importer.get_instance_id()
	var legacy: Dictionary = _legacy_exports.get(id, {})
	if legacy.get("owner") != get_instance_id():
		return {}
	_legacy_exports.erase(id)
	return legacy


func set_android_export_state(in_flight: bool, kind: String = "", token: int = -1) -> void:
	var h := _host()
	if h == null:
		return
	h._android_export_state_mutex.lock()
	h._android_export_in_flight = in_flight
	if token >= 0:
		h._android_export_token = token
	elif not in_flight:
		h._android_export_token = 0
	if not kind.is_empty():
		h._android_export_kind = kind
	elif not in_flight:
		h._android_export_kind = "save"
	h._android_export_state_mutex.unlock()


func android_export_state_snapshot() -> Dictionary:
	var h := _host()
	if h == null:
		return {"in_flight": false, "kind": "save", "token": 0}
	h._android_export_state_mutex.lock()
	var snapshot := {
		"in_flight": h._android_export_in_flight,
		"kind": h._android_export_kind,
		"token": h._android_export_token,
	}
	h._android_export_state_mutex.unlock()
	return snapshot


func prepare_android_export_temp_file(format_id: String, default_name: String, export_token: int = -1) -> String:
	var h := _host()
	if h == null:
		return ""
	cleanup_android_export_temp()
	var seq := export_token if export_token > 0 else next_android_export_token()
	var temp_dir := ProjectSettings.globalize_path("user://cache/transfer/android_export_%d_%d" % [Time.get_ticks_usec(), seq])
	DirAccess.make_dir_recursive_absolute(temp_dir)
	var safe_name := default_name.replace("\\", "/").get_file()
	if safe_name.is_empty() or safe_name == "." or safe_name == "..":
		safe_name = "lwsmf_saves.zip"
	var temp_path := temp_dir.path_join(safe_name)
	var export_ok := bool(Callable(h, "_execute_single_export").call(h._export_slot, format_id, temp_path, false)) \
		if h._export_scope == "single" \
		else bool(Callable(h, "_execute_all_export").call(format_id, temp_path, false))
	if not export_ok or not FileAccess.file_exists(temp_path):
		_SaveTransferArchive.remove_dir_recursive(temp_dir)
		if export_ok and h._transfer_status != null:
			h._transfer_status.text = "导出失败：未能生成待导出文件。"
		return ""
	h._android_export_temp_dir = temp_dir
	_SaveTransferArchive.register_active_transfer_path(temp_dir)
	return temp_path


func execute_android_sharesheet_export() -> void:
	var h := _host()
	if h == null or reject_if_android_export_busy():
		return
	var android_importer := get_android_importer()
	var use_tokenized := android_plugin_supports_tokenized_export(android_importer, "export_via_sharesheet_with_token")
	if not use_tokenized and not android_plugin_can_call(android_importer, "export_via_sharesheet"):
		if h._transfer_status != null:
			h._transfer_status.text = "当前未启用完整导出插件，请改用「保存到手机目录」或「局域网扫码传档」。"
		return
	connect_android_export_signals(android_importer)
	var default_name: String = h._pending_android_export_name
	var token := next_android_export_token() if use_tokenized else _LEGACY_TOKEN
	var temp_path := prepare_android_export_temp_file(h._export_format_id, default_name, token)
	if temp_path.is_empty():
		return
	_begin_android_export(android_importer, token, "save", h._android_export_temp_dir)
	var dispatched := bool(android_importer.call("export_via_sharesheet_with_token", temp_path, default_name, "分享存档：%s" % default_name, token)) \
		if use_tokenized \
		else bool(android_importer.call("export_via_sharesheet", temp_path, default_name, "分享存档：%s" % default_name))
	if dispatched:
		if h._transfer_status != null:
			h._transfer_status.text = "正在调起系统分享面板..."
	else:
		_finish_android_export(token)
		if h._transfer_status != null:
			h._transfer_status.text = "无法打开系统分享面板，请尝试「保存到手机目录」或「局域网扫码传档」。"


func has_native_file_dialog() -> bool:
	var h := _host()
	if h == null:
		return false
	if h._native_file_dialog_override >= 0:
		return h._native_file_dialog_override == 1
	if h._android_feature_override >= 0 and not OS.has_feature("android"):
		return false
	return DisplayServer.get_name() != "headless" and DisplayServer.has_feature(DisplayServer.FEATURE_NATIVE_DIALOG_FILE)


func execute_android_local_export() -> void:
	var h := _host()
	if h == null or reject_if_android_export_busy():
		return
	var default_name: String = h._pending_android_export_name
	var android_importer := get_android_importer()
	var use_tokenized := android_plugin_supports_tokenized_export(android_importer, "export_to_local_storage_with_token")
	if use_tokenized or android_plugin_can_call(android_importer, "export_to_local_storage"):
		connect_android_export_signals(android_importer)
		var token := next_android_export_token() if use_tokenized else _LEGACY_TOKEN
		var temp_path := prepare_android_export_temp_file(h._export_format_id, default_name, token)
		if temp_path.is_empty():
			return
		_begin_android_export(android_importer, token, "save", h._android_export_temp_dir)
		var dispatched := bool(android_importer.call("export_to_local_storage_with_token", temp_path, default_name, token)) \
			if use_tokenized \
			else bool(android_importer.call("export_to_local_storage", temp_path, default_name))
		if dispatched:
			if h._transfer_status != null:
				h._transfer_status.text = "请在系统文件管理器中选择保存目录..."
		else:
			_finish_android_export(token)
			if h._transfer_status != null:
				h._transfer_status.text = "无法调起系统目录保存，请尝试「局域网扫码传档」。"
		return
	if has_native_file_dialog():
		h._file_dialog_mode = "export_wizard_single" if h._export_scope == "single" else "export_wizard_all"
		var err := DisplayServer.file_dialog_show(
			"保存到手机目录", "", default_name, false, DisplayServer.FILE_DIALOG_MODE_SAVE_FILE, h._pending_android_export_filters,
			Callable(h, "_on_native_file_dialog_result")
		)
		if err == OK:
			if h._transfer_status != null:
				h._transfer_status.text = "请在系统文件选择器中选择保存位置..."
			return
	var exports_dir := ProjectSettings.globalize_path("user://exports")
	DirAccess.make_dir_recursive_absolute(exports_dir)
	var dest := exports_dir.path_join(default_name)
	if h._export_scope == "single":
		Callable(h, "_execute_single_export").call(h._export_slot, h._export_format_id, dest)
	else:
		Callable(h, "_execute_all_export").call(h._export_format_id, dest)


func share_exported_file(source_path: String, display_name: String, chooser_title: String = "导出诊断日志", export_kind: String = "diagnostics") -> bool:
	var h := _host()
	if h == null:
		return false
	h._share_export_mutex.lock()
	var ok := share_exported_file_locked(source_path, display_name, chooser_title, export_kind)
	h._share_export_mutex.unlock()
	return ok


func share_exported_file_locked(source_path: String, display_name: String, chooser_title: String, export_kind: String) -> bool:
	var h := _host()
	if h == null or source_path.is_empty() or not FileAccess.file_exists(source_path):
		return false
	if DisplayServer.get_name() == "headless" and h._android_importer_override == null and h._ios_picker == null:
		return false
	if h._is_android_platform():
		if reject_if_android_export_busy():
			return false
		var android_importer := get_android_importer()
		var use_tokenized := android_plugin_supports_tokenized_export(android_importer, "export_via_sharesheet_with_token")
		if not use_tokenized and not android_plugin_can_call(android_importer, "export_via_sharesheet"):
			return false
		connect_android_export_signals(android_importer)
		var token := next_android_export_token() if use_tokenized else _LEGACY_TOKEN
		_begin_android_export(android_importer, token, export_kind)
		var dispatched := bool(android_importer.call("export_via_sharesheet_with_token", source_path, display_name, chooser_title, token)) \
			if use_tokenized \
			else bool(android_importer.call("export_via_sharesheet", source_path, display_name, chooser_title))
		if dispatched:
			return true
		_finish_android_export(token)
		return false
	if h._is_ios_platform():
		if reject_if_ios_picker_busy():
			return false
		var picker := ensure_ios_picker()
		if picker == null or not picker.has_method("ExportFile"):
			return false
		if bool(picker.call("ExportFile", source_path, display_name)):
			h._ios_picker_mode = "export_" + export_kind
			return true
	return false


func _finish_android_export(callback_token: int) -> String:
	var h := _host()
	var snapshot := android_export_state_snapshot()
	if callback_token <= 0:
		var importer := get_android_importer()
		if importer == null:
			return ""
		var legacy := _take_legacy_export(importer)
		if legacy.is_empty():
			return ""
		_remove_android_export_dir(legacy["dir"])
		if not snapshot["in_flight"] or snapshot["token"] != _LEGACY_TOKEN:
			return ""
		if h._android_export_temp_dir == legacy["dir"]:
			h._android_export_temp_dir = ""
	elif callback_token != snapshot["token"]:
		_remove_android_export_dir(pop_retired_android_export_dir(callback_token))
		return ""
	else:
		cleanup_android_export_temp()
	set_android_export_state(false, "save", 0)
	return snapshot["kind"]


func handle_android_export_callback(succeeded: bool, message: String, callback_token: int) -> void:
	var h := _host()
	if h == null:
		return
	var kind := _finish_android_export(callback_token)
	if kind.is_empty():
		return
	if kind == "diagnostics":
		h.show_toast("诊断日志已调起系统分享" if succeeded else "诊断日志已复制到剪贴板")
		return
	if not h._transfer_open:
		return
	if succeeded:
		h._set_transfer_view("main")
		if h._transfer_status != null:
			var clean_detail := message.strip_edges()
			h._transfer_status.text = "导出成功：%s" % clean_detail if not clean_detail.is_empty() else "存档导出成功。"
		h.show_toast("存档导出成功")
	elif h._transfer_status != null:
		var clean_reason := message.strip_edges()
		h._transfer_status.text = "导出未完成：%s" % clean_reason if not clean_reason.is_empty() else "导出失败，请重试或使用「局域网扫码传档」。"

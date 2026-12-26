class_name PlayOverlaysMods
extends "res://presentation_gd/PlayOverlaysImportExport.gd"
## Mod Manager modal, Safe Boot recovery notice, and smart Mod .zip import routing.

const _AppPathsMods := preload("res://presentation_gd/AppPaths.gd")
const _ModVfsBridgeScript := preload("res://presentation/ModVfsBridge.cs")

var _mods_expanded_ids: Dictionary = {}
var _active_mod_job: Dictionary = {}
var _pending_mod_jobs: Array[Dictionary] = []


func is_mod_job_busy() -> bool:
	return not _active_mod_job.is_empty()


func _process(_delta: float) -> void:
	poll_async_mod_jobs()


func _has_async_mod_job_api(bridge: Object, start_method: String) -> bool:
	return bridge != null \
		and bridge.has_method(start_method) \
		and bridge.has_method("PollAsyncModJob") \
		and is_inside_tree()


func _start_or_queue_mod_job(job_spec: Dictionary) -> void:
	if _active_mod_job.is_empty():
		_launch_mod_job(job_spec)
	else:
		_pending_mod_jobs.append(job_spec)
		if _mods_status_label != null:
			_mods_status_label.text = "当前有 Mod 任务正在处理，已加入队列（待处理 %d 项）…" % _pending_mod_jobs.size()


func _launch_mod_job(job_spec: Dictionary) -> void:
	var bridge: Object = job_spec.get("bridge", null)
	var kind: String = str(job_spec.get("kind", ""))
	var job_id := -1
	if bridge != null:
		if kind == "extract_patch":
			job_id = int(bridge.call(
				"StartExtractNestedPatchZipAsync",
				str(job_spec.get("mods_dir", "")),
				str(job_spec.get("mod_id", "")),
				str(job_spec.get("patch_dir", ""))
			))
		elif kind == "import_zip":
			job_id = int(bridge.call(
				"StartImportModZipAsync",
				str(job_spec.get("mods_dir", "")),
				str(job_spec.get("zip_path", "")),
				str(job_spec.get("display_name", ""))
			))
	if job_id <= 0:
		var err_text := str(bridge.get("LastError")) if bridge != null else "Mod 引擎不可用"
		if err_text.is_empty():
			err_text = "无法启动后台 Mod 任务"
		_finish_mod_job(job_spec, {"ok": false, "error": err_text})
		_drain_next_mod_job()
		return
	var active := job_spec.duplicate()
	active["job_id"] = job_id
	_active_mod_job = active
	set_process(true)
	if _mods_status_label != null:
		if kind == "extract_patch":
			_mods_status_label.text = "正在从「%s」后台提取补丁层「%s」…" % [
				str(job_spec.get("mod_name", "")),
				str(job_spec.get("patch_dir", "")),
			]
		else:
			_mods_status_label.text = "正在后台导入 Mod「%s」…" % _SaveTransferArchive._truncate_ui_name(str(job_spec.get("display_name", "")))


func _drain_next_mod_job() -> void:
	if not _active_mod_job.is_empty():
		return
	if not _pending_mod_jobs.is_empty():
		var next_spec: Dictionary = _pending_mod_jobs.pop_front()
		_launch_mod_job(next_spec)
	else:
		set_process(false)


## Poll an active async Mod import/extraction job. Returns true when a job finished this call.
func poll_async_mod_jobs() -> bool:
	if _active_mod_job.is_empty():
		set_process(false)
		return false
	var bridge: Object = _active_mod_job.get("bridge", null)
	var job_id := int(_active_mod_job.get("job_id", -1))
	if bridge == null or job_id <= 0 or not bridge.has_method("PollAsyncModJob"):
		var lost := _active_mod_job
		_active_mod_job = {}
		_finish_mod_job(lost, {"ok": false, "error": "Mod 后台任务状态丢失"})
		_drain_next_mod_job()
		return true
	var poll_var: Variant = bridge.call("PollAsyncModJob", job_id)
	if not (poll_var is Dictionary):
		return false
	var poll: Dictionary = poll_var
	if not bool(poll.get("done", false)):
		return false
	var res_var: Variant = poll.get("result", {})
	var res: Dictionary = res_var if res_var is Dictionary else {}
	var completed := _active_mod_job
	_active_mod_job = {}
	_finish_mod_job(completed, res)
	_drain_next_mod_job()
	return true


func _cleanup_mod_job_temp(job_spec: Dictionary) -> void:
	if not bool(job_spec.get("delete_temp", false)):
		return
	var temp_path := str(job_spec.get("zip_path", ""))
	if temp_path.is_empty():
		return
	if bool(job_spec.get("use_transfer_cleanup", false)):
		_cleanup_temp_import_file(temp_path)
	elif FileAccess.file_exists(temp_path):
		DirAccess.remove_absolute(temp_path)


func _finish_mod_job(job_spec: Dictionary, res: Dictionary) -> void:
	_cleanup_mod_job_temp(job_spec)
	var kind := str(job_spec.get("kind", ""))
	if kind == "extract_patch":
		var mod_name := str(job_spec.get("mod_name", ""))
		var patch_dir := str(job_spec.get("patch_dir", ""))
		if bool(res.get("ok", false)):
			var patch_name := str(res.get("name", patch_dir))
			var entry_count := int(res.get("entry_count", 0))
			_mods_dirty = true
			_refresh_mod_list()
			if _mods_status_label != null:
				_mods_status_label.text = "已从「%s」提取叠加补丁层「%s」（%d 个文件）并置于主 Mod 之上，点击「重载生效」后生效。" % [
					mod_name, patch_name, entry_count
				]
			show_toast("已提取补丁层：%s" % patch_name, 3500)
		elif _mods_status_label != null:
			var bridge: Object = job_spec.get("bridge", null)
			var err_fallback := str(bridge.get("LastError")) if bridge != null else ""
			_mods_status_label.text = "提取补丁层失败：%s" % str(res.get("error", err_fallback))
		return

	var batch_state_var: Variant = job_spec.get("batch_state", null)
	if batch_state_var is Dictionary:
		var batch_state: Dictionary = batch_state_var
		var display_name := str(job_spec.get("display_name", ""))
		if bool(res.get("ok", false)):
			var mod_name := str(res.get("name", display_name))
			var has_scripts := bool(res.get("has_scripts", false))
			var ignore_scripts := bool(res.get("ignore_scripts", false))
			var nested_patches: Variant = res.get("nested_patch_dirs", [])
			var names: PackedStringArray = batch_state["imported_names"]
			names.append(mod_name)
			batch_state["imported_names"] = names
			batch_state["last_status"] = _format_mod_import_status(mod_name, has_scripts, ignore_scripts, nested_patches, false)
			mod_imported.emit(mod_name, has_scripts)
		else:
			batch_state["last_error"] = str(res.get("error", "所选文件不是有效的 Mod 压缩包（.zip）"))
		var rem := int(batch_state.get("remaining", 1)) - 1
		batch_state["remaining"] = rem
		if rem <= 0:
			var all_names: PackedStringArray = batch_state["imported_names"]
			if not all_names.is_empty():
				_mods_dirty = true
				_refresh_mod_list()
				if _mods_status_label != null:
					if all_names.size() == 1:
						_mods_status_label.text = str(batch_state.get("last_status", ""))
					else:
						_mods_status_label.text = "已导入 %d 个 Mod（%s），点击「重载生效」或重启生效。" % [
							all_names.size(), ", ".join(all_names)
						]
				show_toast("已导入 Mod：%s" % all_names[0])
			elif _mods_status_label != null:
				var last_err := str(batch_state.get("last_error", ""))
				_mods_status_label.text = "导入失败：%s" % (last_err if not last_err.is_empty() else "无效的 Mod 压缩包")
			var batch_id := str(batch_state.get("batch_id", ""))
			if not batch_id.is_empty():
				import_batch_acknowledged.emit(batch_id)
		return

	var disp := str(job_spec.get("display_name", ""))
	var is_lan := bool(job_spec.get("is_lan", false))
	if not bool(res.get("ok", false)):
		if _mods_status_label != null:
			var prefix := "安装 Mod 失败：%s" if is_lan else "导入失败：%s"
			var fallback := "未知错误" if is_lan else "无效的 Mod 压缩包"
			_mods_status_label.text = prefix % str(res.get("error", fallback))
		return
	var imported_name := str(res.get("name", disp))
	var imported_scripts := bool(res.get("has_scripts", false))
	var imported_ignore := bool(res.get("ignore_scripts", false))
	var imported_patches: Variant = res.get("nested_patch_dirs", [])
	_mods_dirty = true
	_refresh_mod_list()
	if _mods_status_label != null:
		_mods_status_label.text = _format_mod_import_status(
			imported_name, imported_scripts, imported_ignore, imported_patches, false
		)
	var has_patches := imported_patches is Array and not (imported_patches as Array).is_empty()
	show_toast("已导入 Mod：%s" % imported_name, 3500 if has_patches else 1500)
	mod_imported.emit(imported_name, imported_scripts)


func _ensure_mods_bridge() -> Object:
	if _mods_bridge == null and _ModVfsBridgeScript != null:
		_mods_bridge = _ModVfsBridgeScript.new()
	return _mods_bridge


func _effective_mods_dir() -> String:
	if not _mods_dir.is_empty():
		return _mods_dir
	return _AppPathsMods.mods_dir()


func _build_mod_manager() -> void:
	if _mods_root != null:
		return
	var shell := _create_modal_shell("ModManagerModal", 133, 0.72, Vector2(400.0, 258.0), true, [24, 18, 24, 18], 10)
	_mods_root = shell["root"]
	var col: VBoxContainer = shell["column"]
	var boxes := _modal_button_boxes()

	var title := Label.new()
	title.text = "Mod 管理（试验性）"
	title.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	title.add_theme_font_override("font", UiSkin.system_ui_bold_font())
	title.add_theme_font_size_override("font_size", 23)
	title.add_theme_color_override("font_color", Color(0.96, 0.97, 0.99, 1.0))
	col.add_child(title)

	_mods_summary_label = Label.new()
	_mods_summary_label.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	_mods_summary_label.add_theme_font_override("font", UiSkin.system_ui_font())
	_mods_summary_label.add_theme_font_size_override("font_size", 14)
	_mods_summary_label.add_theme_color_override("font_color", Color(0.80, 0.84, 0.90, 1.0))
	col.add_child(_mods_summary_label)

	var list_card := PanelContainer.new()
	var card_style := _make_modal_style(Color(0.075, 0.082, 0.106, 0.92), Color(0.32, 0.35, 0.42, 0.75))
	card_style.set_content_margin_all(8)
	list_card.add_theme_stylebox_override("panel", card_style)
	list_card.size_flags_vertical = Control.SIZE_EXPAND_FILL
	list_card.custom_minimum_size = Vector2(0, 210)
	col.add_child(list_card)

	_mods_scroll = ScrollContainer.new()
	_mods_scroll.horizontal_scroll_mode = ScrollContainer.SCROLL_MODE_DISABLED
	_mods_scroll.vertical_scroll_mode = ScrollContainer.SCROLL_MODE_AUTO
	_mods_scroll.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_mods_scroll.size_flags_vertical = Control.SIZE_EXPAND_FILL
	list_card.add_child(_mods_scroll)

	_mods_list_box = VBoxContainer.new()
	_mods_list_box.size_flags_horizontal = Control.SIZE_EXPAND_FILL
	_mods_list_box.add_theme_constant_override("separation", 6)
	_mods_scroll.add_child(_mods_list_box)

	var actions := HBoxContainer.new()
	actions.alignment = BoxContainer.ALIGNMENT_CENTER
	actions.add_theme_constant_override("separation", 10)
	col.add_child(actions)

	var import_btn := Button.new()
	import_btn.text = "导入 Mod (.zip)"
	_style_modal_button(import_btn, boxes, Vector2(160, 42), 15)
	import_btn.pressed.connect(_on_mod_import_pressed)
	actions.add_child(import_btn)

	var lan_btn := Button.new()
	lan_btn.text = "局域网扫码导入"
	_style_modal_button(lan_btn, boxes, Vector2(160, 42), 15)
	lan_btn.pressed.connect(_on_mod_lan_import_pressed)
	actions.add_child(lan_btn)

	var reload_btn := Button.new()
	reload_btn.text = "重载生效"
	_style_modal_button(reload_btn, boxes, Vector2(124, 42), 15)
	reload_btn.pressed.connect(_on_mod_reload_pressed)
	actions.add_child(reload_btn)

	_mods_close_btn = Button.new()
	_mods_close_btn.text = "关闭" if _touch_ui_enabled else "关闭（Esc）"
	_style_modal_button(_mods_close_btn, boxes, Vector2(132, 42), 15)
	_mods_close_btn.pressed.connect(close_mod_manager)
	actions.add_child(_mods_close_btn)

	_mods_status_label = Label.new()
	_mods_status_label.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	_mods_status_label.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	_mods_status_label.custom_minimum_size = Vector2(0, 34)
	_mods_status_label.add_theme_font_override("font", UiSkin.system_ui_font())
	_mods_status_label.add_theme_font_size_override("font_size", 14)
	_mods_status_label.add_theme_color_override("font_color", Color(0.84, 0.86, 0.90, 1.0))
	col.add_child(_mods_status_label)


func mod_manager_open() -> bool:
	return _mods_open


func _ensure_transfer_context() -> void:
	if _transfer_save_dir.strip_edges().is_empty():
		if _transfer_session != null:
			var sess_dir: Variant = _transfer_session.get("SaveDirectory")
			if sess_dir != null and not str(sess_dir).strip_edges().is_empty():
				_transfer_save_dir = str(sess_dir).strip_edges()


func _build_mods_confirm_modal() -> void:
	if _mods_confirm_root != null:
		return
	var shell := _create_modal_shell("ModsConfirmModal", 134, 0.78, Vector2(280.0, 120.0), true, [24, 18, 24, 18], 14)
	_mods_confirm_root = shell["root"]
	var col: VBoxContainer = shell["column"]
	var boxes := _modal_button_boxes()

	var title := Label.new()
	title.text = "请确认操作"
	title.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	title.add_theme_font_override("font", UiSkin.system_ui_bold_font())
	title.add_theme_font_size_override("font_size", 21)
	title.add_theme_color_override("font_color", Color(1.0, 0.88, 0.56, 1.0))
	col.add_child(title)

	_mods_confirm_body_label = Label.new()
	_mods_confirm_body_label.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	_mods_confirm_body_label.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	_mods_confirm_body_label.size_flags_vertical = Control.SIZE_EXPAND_FILL
	_mods_confirm_body_label.add_theme_font_override("font", UiSkin.system_ui_font())
	_mods_confirm_body_label.add_theme_font_size_override("font_size", 15)
	_mods_confirm_body_label.add_theme_color_override("font_color", Color(0.90, 0.92, 0.96, 1.0))
	col.add_child(_mods_confirm_body_label)

	var buttons := HBoxContainer.new()
	buttons.alignment = BoxContainer.ALIGNMENT_CENTER
	buttons.add_theme_constant_override("separation", 12)
	col.add_child(buttons)

	_mods_confirm_save_reload_btn = Button.new()
	_mods_confirm_save_reload_btn.text = "先存快档并重载"
	_style_modal_button(_mods_confirm_save_reload_btn, boxes, Vector2(156, 42), 14)
	_mods_confirm_save_reload_btn.pressed.connect(_on_mods_confirm_save_and_reload)
	buttons.add_child(_mods_confirm_save_reload_btn)

	_mods_confirm_ok_btn = Button.new()
	_mods_confirm_ok_btn.text = "确认"
	_style_modal_button(_mods_confirm_ok_btn, boxes, Vector2(126, 42), 15)
	_mods_confirm_ok_btn.pressed.connect(_on_mods_confirm_ok)
	buttons.add_child(_mods_confirm_ok_btn)

	_mods_confirm_cancel_btn = Button.new()
	_mods_confirm_cancel_btn.text = "取消"
	_style_modal_button(_mods_confirm_cancel_btn, boxes, Vector2(108, 42), 15)
	_mods_confirm_cancel_btn.pressed.connect(close_mods_confirm)
	buttons.add_child(_mods_confirm_cancel_btn)


func mods_confirm_open() -> bool:
	return _mods_confirm_open


func close_mods_confirm() -> void:
	_mods_confirm_open = false
	_mods_confirm_kind = ""
	_mods_confirm_mod_id = ""
	_mods_confirm_mod_name = ""
	if _mods_confirm_root != null:
		_mods_confirm_root.visible = false
	if not _touch_ui_enabled and _mods_open and _mods_close_btn != null and is_inside_tree():
		_mods_close_btn.grab_focus()


func _open_mods_confirm(kind: String, mod_id: String = "", mod_name: String = "") -> void:
	_build_mods_confirm_modal()
	_mods_confirm_kind = kind
	_mods_confirm_mod_id = mod_id
	_mods_confirm_mod_name = mod_name
	if kind == "delete":
		if _mods_confirm_body_label != null:
			_mods_confirm_body_label.text = "确定要永久删除 Mod「%s」吗？\n删除后将从本地移除该 Mod 文件，此操作不可撤销。" % _SaveTransferArchive._truncate_ui_name(mod_name)
		if _mods_confirm_save_reload_btn != null:
			_mods_confirm_save_reload_btn.visible = false
		if _mods_confirm_ok_btn != null:
			_mods_confirm_ok_btn.text = "确认删除"
	else:
		if _mods_confirm_body_label != null:
			_mods_confirm_body_label.text = "当前正处于游玩进度中，重载 Mod 将重新启动游戏，未保存的进度将会丢失。\n建议先保存快速存档后再重载。"
		if _mods_confirm_save_reload_btn != null:
			_mods_confirm_save_reload_btn.visible = true
		if _mods_confirm_ok_btn != null:
			_mods_confirm_ok_btn.text = "直接重载"
	if _mods_confirm_root != null:
		_mods_confirm_root.visible = true
	_mods_confirm_open = true
	if not _touch_ui_enabled and _mods_confirm_cancel_btn != null and is_inside_tree():
		_mods_confirm_cancel_btn.grab_focus()


func _on_mods_confirm_ok() -> void:
	var kind := _mods_confirm_kind
	var mod_id := _mods_confirm_mod_id
	var mod_name := _mods_confirm_mod_name
	close_mods_confirm()
	if kind == "delete":
		_execute_mod_delete(mod_id, mod_name)
	elif kind == "reload":
		close_mod_manager()
		mods_reload_requested.emit()


func _on_mods_confirm_save_and_reload() -> void:
	close_mods_confirm()
	close_mod_manager()
	mods_save_and_reload_requested.emit()


func open_mod_manager(
		mods_dir: String = "",
		bridge: Object = null,
		safe_boot_triggered: bool = false,
		manual_safe_boot: bool = false,
		save_dir: String = "",
		session_ctrl: Object = null,
		in_gameplay: bool = false
	) -> void:
	close_other_modals("mods")
	_build_mod_manager()
	_mods_dir = mods_dir if not mods_dir.is_empty() else _effective_mods_dir()
	if bridge != null:
		_mods_bridge = bridge
	set_transfer_context(save_dir, session_ctrl)
	_ensure_transfer_context()
	_mods_in_gameplay = in_gameplay
	_mods_safe_boot_triggered = safe_boot_triggered
	_mods_safe_boot_manual = manual_safe_boot
	_mods_dirty = false
	_mods_expanded_ids.clear()
	close_mods_confirm()
	_refresh_mod_list()
	if _mods_status_label != null:
		if _mods_safe_boot_triggered and _mods_safe_boot_manual:
			_mods_status_label.text = "提示：已通过安全模式启动（本次已跳过全部 Mod）。调整或删除异常 Mod 后点击「重载生效」。"
		elif _mods_safe_boot_triggered:
			_mods_status_label.text = "提示：上次启动触发了安全回退（已跳过全部 Mod）。请禁用或删除异常 Mod 后点击「重载生效」。"
		else:
			_mods_status_label.text = "列表越靠上优先级越高。纯图音/字体或忽略脚本的 Mod 沿用原版存档；脚本 Mod 自动使用独立存档 Profile。变更后请点击「重载生效」。"
	if _mods_root != null:
		_mods_root.visible = true
	_mods_open = true
	if not _touch_ui_enabled and _mods_close_btn != null and is_inside_tree():
		_mods_close_btn.grab_focus()


func close_mod_manager() -> void:
	if not _mods_open:
		return
	close_mods_confirm()
	_mods_open = false
	_mods_picker_active = false
	if _pending_picker_owner == "mods":
		_pending_picker_owner = ""
	if _ios_picker_mode == "import_mod":
		_ios_picker_mode = "abandoned"
	_reset_touch_scroll()
	if _mods_root != null:
		_mods_root.visible = false
	mod_manager_closed.emit()


func _refresh_mod_list() -> void:
	if _mods_list_box == null:
		return
	for child in _mods_list_box.get_children():
		child.queue_free()

	var bridge := _ensure_mods_bridge()
	var mods_dir := _effective_mods_dir()
	var items: Array = []
	if bridge != null and bridge.has_method("GetModList"):
		var raw: Variant = bridge.call("GetModList", mods_dir)
		if raw is Array:
			items = raw

	var enabled_count := 0
	for item in items:
		if item is Dictionary and bool(item.get("enabled", false)):
			enabled_count += 1

	if _mods_summary_label != null:
		var suffix := "（安全模式：本次已暂停挂载）" if _mods_safe_boot_triggered else ""
		var profile_hash := str(bridge.get("ScriptProfileHash")) if bridge != null else ""
		var profile_text := "原版默认" if profile_hash.is_empty() else ("独立 Profile (%s)" % profile_hash)
		_mods_summary_label.text = "目录：%s  |  已发现 %d 个（已启用 %d 个）  |  存档槽：%s%s" % [
			_display_safe_path(mods_dir), items.size(), enabled_count, profile_text, suffix
		]

	if items.is_empty():
		var empty_lbl := Label.new()
		empty_lbl.text = "尚未发现任何 Mod。桌面端可直接将文件夹或 .zip 放入上方目录，或点击下方「导入 Mod (.zip)」/「局域网扫码导入」。"
		empty_lbl.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
		empty_lbl.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
		empty_lbl.add_theme_font_override("font", UiSkin.system_ui_font())
		empty_lbl.add_theme_font_size_override("font_size", 15)
		empty_lbl.add_theme_color_override("font_color", Color(0.68, 0.72, 0.78, 1.0))
		_mods_list_box.add_child(empty_lbl)
		return

	var boxes := _modal_button_boxes()
	for idx in range(items.size()):
		if not (items[idx] is Dictionary):
			continue
		var entry: Dictionary = items[idx]
		var mod_id := str(entry.get("id", ""))
		var mod_name := str(entry.get("name", mod_id))
		var kind_tag := "ZIP" if str(entry.get("kind", "dir")) == "zip" else "目录"
		var is_enabled := bool(entry.get("enabled", false))
		var is_mounted := bool(entry.get("mounted", false))
		var winning_files := int(entry.get("winning_files", 0))
		var overridden_count := int(entry.get("overridden_count", 0))
		var has_scripts := bool(entry.get("has_scripts", false))
		var ignore_scripts := bool(entry.get("ignore_scripts", false))
		var effective_scripts := bool(entry.get("effective_scripts", false))
		var likely_lang := bool(entry.get("is_likely_language_pack", false))
		var nested_patches_raw: Variant = entry.get("nested_patch_dirs", [])
		var nested_patches: PackedStringArray = PackedStringArray()
		if nested_patches_raw is Array:
			for p in nested_patches_raw:
				var p_str := str(p).strip_edges()
				if not p_str.is_empty():
					nested_patches.append(p_str)
		var err_text := str(entry.get("error", ""))

		var row_panel := PanelContainer.new()
		var row_bg := Color(0.12, 0.14, 0.19, 0.92) if is_enabled else Color(0.09, 0.10, 0.13, 0.75)
		var row_border := Color(0.36, 0.46, 0.62, 0.85) if is_enabled else Color(0.24, 0.27, 0.33, 0.70)
		var row_style := _make_modal_style(row_bg, row_border)
		row_style.set_content_margin_all(6)
		row_panel.add_theme_stylebox_override("panel", row_style)
		_mods_list_box.add_child(row_panel)

		var row_col := VBoxContainer.new()
		row_col.size_flags_horizontal = Control.SIZE_EXPAND_FILL
		row_col.add_theme_constant_override("separation", 4)
		row_panel.add_child(row_col)

		var state_tag := "[启用]" if is_enabled else "[禁用]"
		var script_tag := ""
		if has_scripts:
			if ignore_scripts:
				script_tag = " [忽略脚本-仅图音/字体]"
			elif effective_scripts:
				script_tag = " [脚本生效-独立存档]"
			else:
				script_tag = " [含脚本]"
		var lang_tag := " [语言包]" if likely_lang else ""
		var err_tag := (" [异常: %s]" % err_text) if not err_text.is_empty() else ""
		var lbl := Label.new()
		lbl.text = "%d. %s %s (%s)%s%s%s" % [idx + 1, state_tag, mod_name, kind_tag, lang_tag, script_tag, err_tag]
		lbl.size_flags_horizontal = Control.SIZE_EXPAND_FILL
		lbl.autowrap_mode = TextServer.AUTOWRAP_ARBITRARY
		lbl.add_theme_font_override("font", UiSkin.system_ui_font())
		lbl.add_theme_font_size_override("font_size", 14)
		lbl.add_theme_color_override("font_color", Color(0.94, 0.96, 1.0, 1.0) if is_enabled else Color(0.65, 0.68, 0.74, 1.0))
		row_col.add_child(lbl)

		var meta_row := HBoxContainer.new()
		meta_row.size_flags_horizontal = Control.SIZE_EXPAND_FILL
		meta_row.add_theme_constant_override("separation", 6)
		row_col.add_child(meta_row)

		var badge_lbl := Label.new()
		badge_lbl.size_flags_horizontal = Control.SIZE_EXPAND_FILL
		badge_lbl.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
		badge_lbl.add_theme_font_override("font", UiSkin.system_ui_font())
		badge_lbl.add_theme_font_size_override("font_size", 12)
		if is_mounted and not _mods_dirty:
			badge_lbl.text = "生效 %d / 冲突 %d" % [winning_files, overridden_count]
			badge_lbl.add_theme_color_override(
				"font_color",
				Color(0.98, 0.78, 0.42, 1.0) if overridden_count > 0 else Color(0.62, 0.86, 0.70, 1.0)
			)
		elif is_mounted and _mods_dirty:
			badge_lbl.text = "当前挂载：生效 %d / 冲突 %d（待重载更新）" % [winning_files, overridden_count]
			badge_lbl.add_theme_color_override("font_color", Color(0.84, 0.80, 0.62, 1.0))
		else:
			badge_lbl.text = "未挂载（重载后更新冲突预览）"
			badge_lbl.add_theme_color_override("font_color", Color(0.56, 0.60, 0.68, 1.0))
		meta_row.add_child(badge_lbl)

		var is_expanded := is_mounted and bool(_mods_expanded_ids.get(mod_id, false))
		if is_mounted:
			var detail_btn := Button.new()
			detail_btn.text = "收起" if is_expanded else "详情"
			_style_modal_button(detail_btn, boxes, Vector2(54, 30), 12)
			detail_btn.pressed.connect(func() -> void: _on_mod_toggle_details(mod_id))
			meta_row.add_child(detail_btn)

		if has_scripts or ignore_scripts:
			var script_btn := Button.new()
			script_btn.text = "启用脚本" if ignore_scripts else "忽略脚本"
			_style_modal_button(script_btn, boxes, Vector2(82, 30), 13)
			script_btn.pressed.connect(func() -> void: _on_mod_toggle_ignore_scripts(mod_id, not ignore_scripts))
			meta_row.add_child(script_btn)

		var toggle_btn := Button.new()
		toggle_btn.text = "禁用" if is_enabled else "启用"
		_style_modal_button(toggle_btn, boxes, Vector2(58, 30), 13)
		toggle_btn.pressed.connect(func() -> void: _on_mod_toggle_enabled(mod_id, not is_enabled))
		meta_row.add_child(toggle_btn)

		var up_btn := Button.new()
		up_btn.text = "上移"
		up_btn.disabled = (idx == 0)
		_style_modal_button(up_btn, boxes, Vector2(54, 30), 13)
		up_btn.pressed.connect(func() -> void: _on_mod_move(mod_id, -1))
		meta_row.add_child(up_btn)

		var down_btn := Button.new()
		down_btn.text = "下移"
		down_btn.disabled = (idx == items.size() - 1)
		_style_modal_button(down_btn, boxes, Vector2(54, 30), 13)
		down_btn.pressed.connect(func() -> void: _on_mod_move(mod_id, 1))
		meta_row.add_child(down_btn)

		var del_btn := Button.new()
		del_btn.text = "删除"
		_style_modal_button(del_btn, boxes, Vector2(54, 30), 13)
		del_btn.pressed.connect(func() -> void: _on_mod_delete(mod_id, mod_name))
		meta_row.add_child(del_btn)

		if not nested_patches.is_empty():
			var patch_box := VBoxContainer.new()
			patch_box.size_flags_horizontal = Control.SIZE_EXPAND_FILL
			patch_box.add_theme_constant_override("separation", 4)
			row_col.add_child(patch_box)

			var patch_hint := Label.new()
			patch_hint.text = "检测到可选补丁子目录（%s）：若为 Steam/Kagura 底包或需应用热修，请提取为叠加补丁层并置于主 Mod 之上。" % ", ".join(nested_patches)
			patch_hint.size_flags_horizontal = Control.SIZE_EXPAND_FILL
			patch_hint.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
			patch_hint.add_theme_font_override("font", UiSkin.system_ui_font())
			patch_hint.add_theme_font_size_override("font_size", 12)
			patch_hint.add_theme_color_override("font_color", Color(1.0, 0.86, 0.48, 1.0))
			patch_box.add_child(patch_hint)

			var patch_btns := HFlowContainer.new()
			patch_btns.size_flags_horizontal = Control.SIZE_EXPAND_FILL
			patch_btns.add_theme_constant_override("h_separation", 6)
			patch_btns.add_theme_constant_override("v_separation", 4)
			patch_box.add_child(patch_btns)
			for patch_dir in nested_patches:
				var captured_dir := patch_dir
				var extract_btn := Button.new()
				extract_btn.text = "提取补丁层：%s" % captured_dir
				_style_modal_button(extract_btn, boxes, Vector2(180, 28), 12)
				extract_btn.pressed.connect(func() -> void: _on_mod_extract_patch(mod_id, mod_name, captured_dir))
				patch_btns.add_child(extract_btn)

		if is_mounted:
			if is_expanded and bridge != null and bridge.has_method("GetModDiagnostics"):
				var diag_var: Variant = bridge.call("GetModDiagnostics", mod_id)
				var diag: Dictionary = diag_var if diag_var is Dictionary else {}
				var detail_box := VBoxContainer.new()
				detail_box.size_flags_horizontal = Control.SIZE_EXPAND_FILL
				detail_box.add_theme_constant_override("separation", 2)
				row_col.add_child(detail_box)
				if not bool(diag.get("mounted", false)):
					var unmounted_lbl := Label.new()
					unmounted_lbl.text = "  当前未挂载（请点击「重载生效」后查看）。"
					unmounted_lbl.add_theme_font_override("font", UiSkin.system_ui_font())
					unmounted_lbl.add_theme_font_size_override("font_size", 12)
					unmounted_lbl.add_theme_color_override("font_color", Color(0.66, 0.70, 0.78, 1.0))
					detail_box.add_child(unmounted_lbl)
				else:
					var total_f := int(diag.get("total_files", 0))
					var win_f := int(diag.get("winning_files", 0))
					var ov_f := int(diag.get("overridden_count", 0))
					var ov_by_raw: Variant = diag.get("overridden_by", [])
					var ov_by: PackedStringArray = PackedStringArray()
					if ov_by_raw is Array:
						for n in ov_by_raw:
							ov_by.append(str(n))
					var samples_raw: Variant = diag.get("sample_conflicts", [])
					var samples: PackedStringArray = PackedStringArray()
					if samples_raw is Array:
						for s in samples_raw:
							samples.append(str(s))

					var stat_lbl := Label.new()
					if ov_f > 0:
						stat_lbl.text = "  共 %d 项资源：生效 %d / 被覆盖 %d（覆盖方：%s）" % [
							total_f, win_f, ov_f, ", ".join(ov_by)
						]
						stat_lbl.add_theme_color_override("font_color", Color(0.98, 0.84, 0.56, 1.0))
					else:
						stat_lbl.text = "  共 %d 项资源，无冲突（全部生效）。" % total_f
						stat_lbl.add_theme_color_override("font_color", Color(0.70, 0.88, 0.76, 1.0))
					stat_lbl.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
					stat_lbl.add_theme_font_override("font", UiSkin.system_ui_font())
					stat_lbl.add_theme_font_size_override("font_size", 12)
					detail_box.add_child(stat_lbl)

					if not samples.is_empty():
						var sample_lines := PackedStringArray()
						for sample_item in samples:
							sample_lines.append("    • " + sample_item)
						if ov_f > samples.size():
							sample_lines.append("    … 及另外 %d 项冲突" % (ov_f - samples.size()))
						var sample_lbl := Label.new()
						sample_lbl.text = "\n".join(sample_lines)
						sample_lbl.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
						sample_lbl.add_theme_font_override("font", UiSkin.system_ui_font())
						sample_lbl.add_theme_font_size_override("font_size", 12)
						sample_lbl.add_theme_color_override("font_color", Color(0.84, 0.86, 0.90, 1.0))
						detail_box.add_child(sample_lbl)


func _on_mod_toggle_details(mod_id: String) -> void:
	if bool(_mods_expanded_ids.get(mod_id, false)):
		_mods_expanded_ids.erase(mod_id)
	else:
		_mods_expanded_ids[mod_id] = true
	_refresh_mod_list()


func _on_mod_toggle_enabled(mod_id: String, next_enabled: bool) -> void:
	var bridge := _ensure_mods_bridge()
	if bridge == null or not bridge.has_method("SetModEnabled"):
		return
	if bool(bridge.call("SetModEnabled", _effective_mods_dir(), mod_id, next_enabled)):
		_mods_dirty = true
		_refresh_mod_list()
		if _mods_status_label != null:
			_mods_status_label.text = "已更新启用状态，点击「重载生效」或重启游戏后生效。"
	elif _mods_status_label != null:
		_mods_status_label.text = "更新状态失败：%s" % str(bridge.get("LastError"))


func _on_mod_toggle_ignore_scripts(mod_id: String, next_ignore: bool) -> void:
	var bridge := _ensure_mods_bridge()
	if bridge == null or not bridge.has_method("SetModIgnoreScripts"):
		return
	if bool(bridge.call("SetModIgnoreScripts", _effective_mods_dir(), mod_id, next_ignore)):
		_mods_dirty = true
		_refresh_mod_list()
		if _mods_status_label != null:
			_mods_status_label.text = (
				"已设为「忽略内嵌脚本」（仅加载图音/字体/文本），点击「重载生效」后生效。"
				if next_ignore else
				"已允许加载内嵌脚本（将使用独立存档 Profile），点击「重载生效」后生效。"
			)
	elif _mods_status_label != null:
		_mods_status_label.text = "切换脚本选项失败：%s" % str(bridge.get("LastError"))


func _on_mod_move(mod_id: String, delta: int) -> void:
	var bridge := _ensure_mods_bridge()
	if bridge == null or not bridge.has_method("MoveModOrder"):
		return
	if bool(bridge.call("MoveModOrder", _effective_mods_dir(), mod_id, delta)):
		_mods_dirty = true
		_refresh_mod_list()
		if _mods_status_label != null:
			_mods_status_label.text = "已调整优先级顺序，点击「重载生效」或重启游戏后生效。"


func _on_mod_delete(mod_id: String, mod_name: String) -> void:
	_open_mods_confirm("delete", mod_id, mod_name)


func _execute_mod_delete(mod_id: String, mod_name: String) -> void:
	var bridge := _ensure_mods_bridge()
	if bridge == null or not bridge.has_method("DeleteMod"):
		return
	if bool(bridge.call("DeleteMod", _effective_mods_dir(), mod_id)):
		_mods_dirty = true
		_refresh_mod_list()
		if _mods_status_label != null:
			_mods_status_label.text = "已删除 Mod「%s」，点击「重载生效」或重启游戏后生效。" % _SaveTransferArchive._truncate_ui_name(mod_name)
		show_toast("已删除 Mod")
	elif _mods_status_label != null:
		_mods_status_label.text = "删除失败：%s" % str(bridge.get("LastError"))


func _on_mod_extract_patch(mod_id: String, mod_name: String, patch_dir: String) -> void:
	var bridge := _ensure_mods_bridge()
	if bridge == null:
		return
	var job_spec := {
		"kind": "extract_patch",
		"bridge": bridge,
		"mods_dir": _effective_mods_dir(),
		"mod_id": mod_id,
		"mod_name": mod_name,
		"patch_dir": patch_dir,
	}
	if _has_async_mod_job_api(bridge, "StartExtractNestedPatchZipAsync"):
		_start_or_queue_mod_job(job_spec)
		return
	if not bridge.has_method("ExtractNestedPatchZip"):
		return
	var res_var: Variant = bridge.call("ExtractNestedPatchZip", _effective_mods_dir(), mod_id, patch_dir)
	var res: Dictionary = res_var if res_var is Dictionary else {}
	_finish_mod_job(job_spec, res)


static func _format_mod_import_status(
		mod_name: String,
		has_scripts: bool,
		ignore_scripts: bool,
		nested_patches_raw: Variant,
		in_transfer_modal: bool
	) -> String:
	var patches := PackedStringArray()
	if nested_patches_raw is Array:
		for p in nested_patches_raw:
			var s := str(p).strip_edges()
			if not s.is_empty():
				patches.append(s)
	if not patches.is_empty():
		var action_hint := "请打开「Mod 管理」点击「提取补丁层」（或将该补丁单独打包导入并置于主 Mod 之上）后再重载生效。" \
			if in_transfer_modal else \
			"请点击列表中「提取补丁层」（或将该补丁单独打包导入并置于主 Mod 之上），再点击「重载生效」。"
		return "已导入 Mod「%s」。该压缩包内还包含可选补丁子目录（%s），若为 Steam/Kagura 底包请勿遗漏：%s" % [
			mod_name, ", ".join(patches), action_hint
		]
	var tail := "请打开「Mod 管理」重载或重启生效。" if in_transfer_modal else "点击「重载生效」或重启生效。"
	if has_scripts:
		if ignore_scripts:
			return "已导入 Mod「%s」（已设为忽略脚本，仅生效图音与字体），%s" % [mod_name, tail]
		return "已导入脚本 Mod「%s」（将使用独立存档 Profile），%s" % [mod_name, tail]
	return "已导入纯资产 Mod「%s」（原版存档直接互通），%s" % [mod_name, tail]


func _on_mod_reload_pressed() -> void:
	if _mods_in_gameplay:
		_open_mods_confirm("reload")
		return
	close_mod_manager()
	mods_reload_requested.emit()


func _on_mod_lan_import_pressed() -> void:
	_ensure_transfer_context()
	if _reject_if_ios_picker_busy("mods"):
		return
	close_mod_manager()
	open_lan_qr_transfer("mod")


func _import_downloaded_mod_zip(zip_path: String, display_name: String) -> void:
	var bridge := _ensure_mods_bridge()
	if bridge == null or (not bridge.has_method("ImportModZip") and not bridge.has_method("StartImportModZipAsync")):
		if FileAccess.file_exists(zip_path):
			DirAccess.remove_absolute(zip_path)
		if _mods_status_label != null:
			_mods_status_label.text = "Mod 管理器不可用，无法安装拉取的 Mod。"
		return
	var job_spec := {
		"kind": "import_zip",
		"bridge": bridge,
		"mods_dir": _effective_mods_dir(),
		"zip_path": zip_path,
		"display_name": display_name,
		"delete_temp": true,
		"use_transfer_cleanup": false,
		"is_lan": true,
	}
	if _has_async_mod_job_api(bridge, "StartImportModZipAsync"):
		_start_or_queue_mod_job(job_spec)
		return
	var res_var: Variant = bridge.call("ImportModZip", _effective_mods_dir(), zip_path, display_name)
	var res: Dictionary = res_var if res_var is Dictionary else {}
	_finish_mod_job(job_spec, res)


func _on_mod_import_pressed() -> void:
	if is_mod_job_busy():
		if _mods_status_label != null:
			_mods_status_label.text = "当前有 Mod 导入/提取任务正在进行，请稍候…"
		return
	_mods_picker_active = false
	if _is_ios_platform():
		if _reject_if_ios_picker_busy("mods"):
			_mods_picker_active = false
			return
		var ios_picker := _ensure_ios_picker()
		var ios_launched := false
		if ios_picker != null:
			if ios_picker.has_method("PickModImportFile"):
				ios_launched = bool(ios_picker.call("PickModImportFile"))
			elif ios_picker.has_method("PickImportFile"):
				ios_launched = bool(ios_picker.call("PickImportFile"))
		if ios_launched:
			_mods_picker_active = true
			_ios_picker_mode = "import_mod"
			if _mods_status_label != null:
				_mods_status_label.text = "请在“文件”应用中选择要导入的 Mod (.zip，上限 512 MiB)..."
			return
		_mods_picker_active = false
		if _mods_status_label != null:
			_mods_status_label.text = "无法打开系统“文件”应用（%s），请尝试「局域网扫码导入」。" % _read_ios_picker_error(ios_picker, _ios_picker_last_error)
		return
	if _is_android_platform():
		var android_importer := _get_android_importer()
		if android_importer != null:
			_connect_android_export_signals(android_importer)
			var android_launched := false
			if _android_plugin_can_call(android_importer, "launch_mod_file_picker"):
				android_launched = bool(android_importer.call("launch_mod_file_picker"))
			if not android_launched and _android_plugin_can_call(android_importer, "launch_smart_file_picker"):
				android_launched = bool(android_importer.call("launch_smart_file_picker"))
			if android_launched:
				_mods_picker_active = true
				_pending_picker_owner = "mods"
				if _mods_status_label != null:
					_mods_status_label.text = "请在文件管理器中选择 Mod (.zip，上限 512 MiB) 文件..."
				return
		_mods_picker_active = false
		if _mods_status_label != null:
			_mods_status_label.text = "未检测到可用文件选择器，请使用「局域网扫码导入」。"
		return
	_mods_picker_active = true
	_open_file_dialog("import_mod_zip", PackedStringArray(["*.zip ; Mod 压缩包 (*.zip)"]))


## Handle an Android/staged file picker batch initiated from Mod Manager without opening Save Transfer.
func present_mod_import_batch(batch: Dictionary) -> void:
	_build_mod_manager()
	_mods_picker_active = false
	var batch_id := str(batch.get("batch_id", "")).strip_edges()
	var files_var: Variant = batch.get("files", [])
	var files: Array = files_var if files_var is Array else []
	if files.is_empty():
		var warn_text := ""
		var warnings_var: Variant = batch.get("warnings", [])
		if warnings_var is Array and not (warnings_var as Array).is_empty():
			warn_text = _CrashFlightRecorder.redact_text(str((warnings_var as Array)[0]).strip_edges())
		if _mods_status_label != null:
			_mods_status_label.text = ("导入 Mod 失败：%s" % warn_text) if not warn_text.is_empty() else "未选取任何可导入的 Mod 文件。"
		if not batch_id.is_empty():
			import_batch_acknowledged.emit(batch_id)
		return

	var bridge := _ensure_mods_bridge()
	if bridge == null or (not bridge.has_method("ImportModZip") and not bridge.has_method("StartImportModZipAsync")):
		if _mods_status_label != null:
			_mods_status_label.text = "Mod 引擎尚未就绪，无法导入。"
		if not batch_id.is_empty():
			import_batch_acknowledged.emit(batch_id)
		return

	var use_async := _has_async_mod_job_api(bridge, "StartImportModZipAsync")
	var valid_jobs: Array[Dictionary] = []
	var last_error := ""
	for raw_entry in files:
		if not (raw_entry is Dictionary):
			continue
		var entry: Dictionary = raw_entry
		var staged_path := str(entry.get("staging_path", ""))
		var orig_leaf := str(entry.get("display_name", "")).get_file()
		if staged_path.is_empty() or not FileAccess.file_exists(staged_path):
			last_error = "所选文件不存在：%s" % _SaveTransferArchive._truncate_ui_name(orig_leaf)
			continue
		valid_jobs.append({"zip_path": staged_path, "display_name": orig_leaf})

	if valid_jobs.is_empty():
		if _mods_status_label != null:
			_mods_status_label.text = "导入失败：%s" % (last_error if not last_error.is_empty() else "无效的 Mod 压缩包")
		if not batch_id.is_empty():
			import_batch_acknowledged.emit(batch_id)
		return

	var batch_state := {
		"batch_id": batch_id,
		"remaining": valid_jobs.size(),
		"imported_names": PackedStringArray(),
		"last_status": "",
		"last_error": last_error,
	}
	if use_async:
		for item in valid_jobs:
			_start_or_queue_mod_job({
				"kind": "import_zip",
				"bridge": bridge,
				"mods_dir": _effective_mods_dir(),
				"zip_path": str(item["zip_path"]),
				"display_name": str(item["display_name"]),
				"delete_temp": false,
				"batch_state": batch_state,
			})
		return

	for item in valid_jobs:
		var job_spec := {
			"kind": "import_zip",
			"bridge": bridge,
			"mods_dir": _effective_mods_dir(),
			"zip_path": str(item["zip_path"]),
			"display_name": str(item["display_name"]),
			"delete_temp": false,
			"batch_state": batch_state,
		}
		var res_var: Variant = bridge.call("ImportModZip", _effective_mods_dir(), str(item["zip_path"]), str(item["display_name"]))
		var res: Dictionary = res_var if res_var is Dictionary else {}
		_finish_mod_job(job_spec, res)


func _on_mod_zip_file_selected(path: String) -> void:
	_mods_picker_active = false
	if path.is_empty():
		return
	var resolved_path := path
	var is_temp := _is_ios_import_temp_path(path)
	if path.begins_with("content://") or path.begins_with("res://") or path.begins_with("user://"):
		var cache_dir := ProjectSettings.globalize_path("user://cache/transfer")
		resolved_path = _SaveTransferArchive.stage_uri_to_temp_file(path, cache_dir, _SaveTransferArchive.MOD_ARCHIVE_MAX_BYTES)
		if resolved_path.is_empty():
			if _mods_status_label != null:
				_mods_status_label.text = "读取所选 Mod 文件失败或超过 512 MiB 大小限制。"
			return
		is_temp = true

	var orig_leaf := path.get_file().uri_decode().get_file()
	var bridge := _ensure_mods_bridge()
	if bridge == null or (not bridge.has_method("ImportModZip") and not bridge.has_method("StartImportModZipAsync")):
		if is_temp:
			_cleanup_temp_import_file(resolved_path)
		return

	var job_spec := {
		"kind": "import_zip",
		"bridge": bridge,
		"mods_dir": _effective_mods_dir(),
		"zip_path": resolved_path,
		"display_name": orig_leaf,
		"delete_temp": is_temp,
		"use_transfer_cleanup": true,
		"is_lan": false,
	}
	if _has_async_mod_job_api(bridge, "StartImportModZipAsync"):
		_start_or_queue_mod_job(job_spec)
		return

	var res_var: Variant = bridge.call("ImportModZip", _effective_mods_dir(), resolved_path, orig_leaf)
	var res: Dictionary = res_var if res_var is Dictionary else {}
	_finish_mod_job(job_spec, res)


## Inspects a .zip file; if it matches a Mod archive (and has no save files), atomically installs
## it into mods_dir without extraction. Returns {handled, ok, name, has_scripts, ignore_scripts, nested_patch_dirs, error}.
func _try_import_as_mod_zip(zip_path: String, orig_leaf: String) -> Dictionary:
	if zip_path.is_empty() or not FileAccess.file_exists(zip_path):
		return {"handled": false}
	var bridge := _ensure_mods_bridge()
	if bridge == null or not bridge.has_method("InspectZipForMod") or not bridge.has_method("ImportModZip"):
		return {"handled": false}
	var inspect_var: Variant = bridge.call("InspectZipForMod", zip_path)
	if not (inspect_var is Dictionary):
		return {"handled": false}
	var inspect: Dictionary = inspect_var
	if not bool(inspect.get("ok", false)) or not bool(inspect.get("is_mod_zip", false)):
		return {"handled": false}

	var res_var: Variant = bridge.call("ImportModZip", _effective_mods_dir(), zip_path, orig_leaf)
	var res: Dictionary = res_var if res_var is Dictionary else {}
	if not bool(res.get("ok", false)):
		return {"handled": true, "ok": false, "error": str(res.get("error", "Mod 导入失败"))}
	var mod_name := str(res.get("name", orig_leaf))
	var has_scripts := bool(res.get("has_scripts", false))
	var ignore_scripts := bool(res.get("ignore_scripts", false))
	var nested_patches: Variant = res.get("nested_patch_dirs", [])
	mod_imported.emit(mod_name, has_scripts)
	return {
		"handled": true,
		"ok": true,
		"name": mod_name,
		"has_scripts": has_scripts,
		"ignore_scripts": ignore_scripts,
		"nested_patch_dirs": nested_patches,
		"status_text": _format_mod_import_status(mod_name, has_scripts, ignore_scripts, nested_patches, true),
		"error": "",
	}


# Safe Boot Recovery Notice.

func _build_safe_boot_notice() -> void:
	if _safe_boot_root != null:
		return
	var shell := _create_modal_shell("SafeBootNotice", 136, 0.74, Vector2(300.0, 130.0), true, [24, 20, 24, 20], 14)
	_safe_boot_root = shell["root"]
	var col: VBoxContainer = shell["column"]
	var boxes := _modal_button_boxes()

	var title := Label.new()
	title.text = "Mod 安全回退提示"
	title.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	title.add_theme_font_override("font", UiSkin.system_ui_bold_font())
	title.add_theme_font_size_override("font_size", 22)
	title.add_theme_color_override("font_color", Color(1.0, 0.88, 0.56, 1.0))
	col.add_child(title)

	var body := Label.new()
	_safe_boot_body_label = body
	body.text = "上次启用 Mod 启动异常，已临时禁用全部 Mod 并回退原版。你可以先以原版继续游戏，或立即打开「Mod 管理」禁用/删除异常 Mod。"
	body.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	body.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	body.size_flags_vertical = Control.SIZE_EXPAND_FILL
	body.add_theme_font_override("font", UiSkin.system_ui_font())
	body.add_theme_font_size_override("font_size", 16)
	body.add_theme_color_override("font_color", Color(0.88, 0.90, 0.95, 1.0))
	col.add_child(body)

	var buttons := HBoxContainer.new()
	buttons.alignment = BoxContainer.ALIGNMENT_CENTER
	buttons.add_theme_constant_override("separation", 16)
	col.add_child(buttons)

	var open_btn := Button.new()
	open_btn.text = "打开 Mod 管理"
	_style_modal_button(open_btn, boxes, Vector2(168, 44), 16)
	open_btn.pressed.connect(func() -> void:
		_ensure_transfer_context()
		close_safe_boot_notice()
		open_mod_manager(_effective_mods_dir(), _mods_bridge, true, _mods_safe_boot_manual, _transfer_save_dir, _transfer_session, false)
	)
	buttons.add_child(open_btn)

	var ok_btn := Button.new()
	_safe_boot_ok_btn = ok_btn
	ok_btn.text = "以原版继续"
	_style_modal_button(ok_btn, boxes, Vector2(148, 44), 16)
	ok_btn.pressed.connect(close_safe_boot_notice)
	buttons.add_child(ok_btn)


func safe_boot_notice_open() -> bool:
	return _safe_boot_open


func show_safe_boot_notice(
		mods_dir: String = "",
		bridge: Object = null,
		manual_trigger: bool = false,
		save_dir: String = "",
		session_ctrl: Object = null
	) -> void:
	close_other_modals("safe_boot")
	_build_safe_boot_notice()
	if not mods_dir.is_empty():
		_mods_dir = mods_dir
	if bridge != null:
		_mods_bridge = bridge
	set_transfer_context(save_dir, session_ctrl)
	_ensure_transfer_context()
	_mods_safe_boot_triggered = true
	_mods_safe_boot_manual = manual_trigger
	if _safe_boot_body_label != null:
		if manual_trigger:
			_safe_boot_body_label.text = "已按住 Shift 进入安全模式，本次已临时禁用全部 Mod 并回退原版。你可以先以原版继续游戏，或立即打开「Mod 管理」禁用/删除异常 Mod。"
		else:
			_safe_boot_body_label.text = "上次启用 Mod 启动异常，已临时禁用全部 Mod 并回退原版。你可以先以原版继续游戏，或立即打开「Mod 管理」禁用/删除异常 Mod。"
	if _safe_boot_root != null:
		_safe_boot_root.visible = true
	_safe_boot_open = true
	if not _touch_ui_enabled and _safe_boot_ok_btn != null and is_inside_tree():
		_safe_boot_ok_btn.grab_focus()


func close_safe_boot_notice() -> void:
	if not _safe_boot_open:
		return
	_safe_boot_open = false
	if _safe_boot_root != null:
		_safe_boot_root.visible = false

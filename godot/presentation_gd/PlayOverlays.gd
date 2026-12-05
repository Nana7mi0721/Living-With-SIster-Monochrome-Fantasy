class_name PlayOverlays
extends "res://presentation_gd/PlayOverlaysImportExport.gd"
## Front-end overlays attached to GameRoot: Toast, Fault Modal, F9 Backlog,
## F12 Return-to-Title Confirm, Save Overwrite Confirm, Quit Confirm, Save Transfer,
## Mobile Quick Drawer, and F2/F3 HUDs.

const _BaseScript := preload("res://presentation_gd/PlayOverlaysBase.gd")
const _TransferScript := preload("res://presentation_gd/PlayOverlaysTransfer.gd")
const _ImportExportScript := preload("res://presentation_gd/PlayOverlaysImportExport.gd")


static func _make_modal_style(bg: Color, border: Color, draw_bg: bool = true) -> StyleBoxFlat:
	return _BaseScript._make_modal_style(bg, border, draw_bg)


static func _make_modal_card_style() -> StyleBoxFlat:
	return _BaseScript._make_modal_card_style()


static func _modal_button_boxes() -> Dictionary:
	return _BaseScript._modal_button_boxes()


static func _style_modal_button(btn: Button, boxes: Dictionary, min_size: Vector2 = Vector2(148, 44), font_size: int = 18) -> void:
	_BaseScript._style_modal_button(btn, boxes, min_size, font_size)


static func _extract_url_host(url: String) -> String:
	return _TransferScript._extract_url_host(url)


static func _is_ios_import_temp_path(file_path: String) -> bool:
	return _TransferScript._is_ios_import_temp_path(file_path)


static func _cleanup_temp_import_file(file_path: String) -> void:
	_TransferScript._cleanup_temp_import_file(file_path)


static func _is_jni_singleton(obj: Object) -> bool:
	return _TransferScript._is_jni_singleton(obj)


static func _android_plugin_can_call(obj: Object, method_name: String) -> bool:
	return _TransferScript._android_plugin_can_call(obj, method_name)


static func _android_plugin_can_connect(obj: Object, signal_name: String) -> bool:
	return _TransferScript._android_plugin_can_connect(obj, signal_name)


static func _format_display_name(format_id: String) -> String:
	return _TransferScript._format_display_name(format_id)


static func _retail_system_target_name(file_name: String) -> String:
	return _ImportExportScript._retail_system_target_name(file_name)


static func is_valid_save_archive_entry(entry_name: String) -> bool:
	return _ImportExportScript.is_valid_save_archive_entry(entry_name)


static func _retail_sav_slot_from_name(file_name: String) -> int:
	return _ImportExportScript._retail_sav_slot_from_name(file_name)


static func _detect_import_kind(file_path: String) -> String:
	return _ImportExportScript._detect_import_kind(file_path)


static func is_valid_jpeg_bytes(data: PackedByteArray) -> bool:
	return _ImportExportScript.is_valid_jpeg_bytes(data)


static func thumbnail_slot_from_name(file_name: String) -> int:
	return _ImportExportScript.thumbnail_slot_from_name(file_name)


static func export_retail_sav_zip(dest_zip: String, session_ctrl: Object) -> Dictionary:
	return _ImportExportScript.export_retail_sav_zip(dest_zip, session_ctrl)


static func export_format_zip(format_id: String, dest_zip_path: String, session_ctrl: Object, include_thumbnails: bool = true) -> Dictionary:
	return _ImportExportScript.export_format_zip(format_id, dest_zip_path, session_ctrl, include_thumbnails)


static func _save_transfer_files(save_dir: String) -> PackedStringArray:
	return _ImportExportScript._save_transfer_files(save_dir)


static func _write_file_atomic(target_path: String, bytes: PackedByteArray) -> bool:
	return _ImportExportScript._write_file_atomic(target_path, bytes)


static func stage_uri_to_temp_file(src_path: String, temp_dir: String) -> String:
	return _ImportExportScript.stage_uri_to_temp_file(src_path, temp_dir)


static func commit_staged_file_to_uri(staged_abs: String, dest_uri: String) -> bool:
	return _ImportExportScript.commit_staged_file_to_uri(staged_abs, dest_uri)


static func export_saves_zip(save_dir: String, dest_zip: String) -> Dictionary:
	return _ImportExportScript.export_saves_zip(save_dir, dest_zip)


static func inspect_save_zip(zip_path: String, save_dir: String = "", session_ctrl: Object = null) -> Dictionary:
	return _ImportExportScript.inspect_save_zip(zip_path, save_dir, session_ctrl)


static func inspect_import_file(path: String, session_ctrl: Object = null, save_dir: String = "", orig_name: String = "") -> Dictionary:
	return _ImportExportScript.inspect_import_file(path, session_ctrl, save_dir, orig_name)


static func apply_save_zip(zip_path: String, save_dir: String, backup_dir: String, session_ctrl: Object = null) -> Dictionary:
	return _ImportExportScript.apply_save_zip(zip_path, save_dir, backup_dir, session_ctrl)


static func apply_single_import_to_slot(inspect_info: Dictionary, path: String, target_slot: int, save_dir: String, session_ctrl: Object = null) -> Dictionary:
	return _ImportExportScript.apply_single_import_to_slot(inspect_info, path, target_slot, save_dir, session_ctrl)


static func _resolve_suggested_import_slot(raw_suggested: int, existing_cache: Dictionary) -> Dictionary:
	return _ImportExportScript._resolve_suggested_import_slot(raw_suggested, existing_cache)


static func _format_batch_source_hint(source: String) -> String:
	return _ImportExportScript._format_batch_source_hint(source)

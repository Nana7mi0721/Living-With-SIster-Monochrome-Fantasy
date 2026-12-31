extends Node
## Regression & security suite covering V-01/V-02/V-04/V-07:
## ImportStagingQueue, LanSaveUploadServer, QrCodeGenerator, IosFilePickerBridge,
## PlayOverlays iOS no-FileDialog fallback, Android guidance, and SaveTransferArchive Zip Slip/Bomb.

const _ImportStagingQueue := preload("res://presentation/ImportStagingQueue.cs")
const _LanSaveUploadServer := preload("res://presentation/LanSaveUploadServer.cs")
const _LanPeerDiscovery := preload("res://presentation/LanPeerDiscovery.cs")
const _LanPeerClient := preload("res://presentation/LanPeerClient.cs")
const _MediaPakReader := preload("res://presentation/MediaPakReader.cs")
const _IosFilePickerBridge := preload("res://presentation/IosFilePickerBridge.cs")
const _PlayOverlays := preload("res://presentation_gd/PlayOverlays.gd")
const _GameRoot := preload("res://presentation_gd/GameRoot.gd")
const _QrCodeGenerator := preload("res://presentation_gd/QrCodeGenerator.gd")


class MockIncompleteAndroidImporter:
	extends Object


class MockPhaseSession:
	extends Object
	var Phase: String = "title"
	var SaveDirectory: String = ""


class MockSafeAreaHost:
	extends Node
	var apply_calls: int = 0

	func _apply_safe_area() -> void:
		apply_calls += 1


class MobileDisplayHost extends _GameRoot:
	var safe_area_calls := 0
	var tier_calls := 0

	func _ready() -> void:
		set_process(false)

	func _apply_safe_area() -> void:
		safe_area_calls += 1

	func _apply_performance_tier(_force_native_refresh_sync: bool = false) -> void:
		tier_calls += 1
		_prefs.update_refresh_rate_cache()


class AndroidRateProbe extends RefCounted:
	signal display_refresh_changed(active_hz: float)
	signal frame_rate_sync_completed(target_fps: int, applied: bool, active_hz: float)

	var calls := 0
	var rates := PackedFloat32Array([120.0, 60.0])
	var targets: Array[int] = []

	func getSupportedRefreshRates() -> PackedFloat32Array:
		calls += 1
		return rates

	func setTargetFrameRate(target_fps: int) -> bool:
		targets.append(target_fps)
		return true


class MockAndroidImporter:
	extends Object
	var next_picker_result: bool = false
	var picker_calls: int = 0
	var batches_json: String = "[]"
	var acked_ids: Array[String] = []
	var lan_monitor_starts: int = 0
	var lan_monitor_stops: int = 0
	var lan_ipv4_json: String = "[]"
	var next_share_result: bool = true
	var next_local_export_result: bool = true
	var share_calls: Array[Dictionary] = []
	var local_export_calls: Array[Dictionary] = []
	var mod_picker_calls: int = 0
	var next_mod_picker_result: bool = true
	signal import_batch_ready(batch_id: String)
	signal import_failed(reason: String)
	signal save_exported(detail: String)
	signal save_export_failed(reason: String)

	func launch_smart_file_picker() -> bool:
		picker_calls += 1
		return next_picker_result

	func launch_mod_file_picker() -> bool:
		mod_picker_calls += 1
		return next_mod_picker_result

	func poll_pending_batches() -> String:
		return batches_json

	func ack_batch(batch_id: String) -> bool:
		acked_ids.append(batch_id)
		return true

	func start_lan_ip_monitor() -> void:
		lan_monitor_starts += 1

	func stop_lan_ip_monitor() -> void:
		lan_monitor_stops += 1

	func get_lan_ipv4_list() -> String:
		return lan_ipv4_json

	func export_via_sharesheet(source_path: String, display_name: String, chooser_title: String) -> bool:
		share_calls.append({
			"source_path": source_path,
			"display_name": display_name,
			"chooser_title": chooser_title,
			"existed": FileAccess.file_exists(source_path),
		})
		return next_share_result

	func export_to_local_storage(source_path: String, display_name: String) -> bool:
		local_export_calls.append({
			"source_path": source_path,
			"display_name": display_name,
			"existed": FileAccess.file_exists(source_path),
		})
		return next_local_export_result


class MockTokenizedLocalImporter:
	extends MockAndroidImporter
	signal save_exported_with_token(detail: String, token: int)
	signal save_export_failed_with_token(reason: String, token: int)

	func export_to_local_storage_with_token(source_path: String, display_name: String, export_token: int) -> bool:
		local_export_calls.append({
			"source_path": source_path,
			"display_name": display_name,
			"token": export_token,
			"existed": FileAccess.file_exists(source_path),
		})
		return next_local_export_result


class MockTokenizedAndroidImporter:
	extends MockTokenizedLocalImporter

	func export_via_sharesheet_with_token(source_path: String, display_name: String, chooser_title: String, export_token: int) -> bool:
		share_calls.append({
			"source_path": source_path,
			"display_name": display_name,
			"chooser_title": chooser_title,
			"token": export_token,
			"existed": FileAccess.file_exists(source_path),
		})
		return next_share_result


class MockModsBridge:
	extends Object
	var import_calls: Array = []

	func ImportModZip(mods_dir: String, zip_path: String, display_name: String) -> Dictionary:
		import_calls.append({
			"mods_dir": mods_dir,
			"zip_path": zip_path,
			"display_name": display_name,
		})
		return {"ok": false, "error": "probe"}


class MockIosImportPicker extends RefCounted:
	var source: String
	var staging_dir: String

	func PollResult() -> Dictionary:
		DirAccess.make_dir_absolute(staging_dir)
		var path := staging_dir.path_join(source.get_file())
		DirAccess.copy_absolute(source, path)
		return {"status": 0, "path": path}


class MockIosLanBridge:
	extends Object
	var privacy_alert_calls: int = 0
	var classified_json: String = ""

	func TriggerLocalNetworkPrivacyAlert() -> bool:
		privacy_alert_calls += 1
		return true

	func GetClassifiedLanIpsJson() -> String:
		return classified_json


class MockLanServer:
	extends Object
	var last_external_candidates: String = ""
	var start_calls: int = 0
	var stop_calls: int = 0
	var allow_large_mod_uploads: bool = false
	var allow_large_calls: Array[bool] = []
	var next_start_result: Dictionary = {"ok": true, "has_lan_ip": true, "url": "http://192.168.1.20:18080/?token=1", "all_urls": ["http://192.168.1.20:18080/?token=1"], "error": "", "error_code": "", "lan_source": "native"}

	func SetStagingRoot(_path: String) -> void:
		pass

	func SetAllowLargeModUploads(allow: bool) -> void:
		allow_large_mod_uploads = allow
		allow_large_calls.append(allow)

	func SetExternalLanCandidatesJson(candidates_json: String) -> void:
		last_external_candidates = candidates_json

	func StartServer() -> Dictionary:
		start_calls += 1
		return next_start_result

	func StopServer() -> void:
		stop_calls += 1

	func PollLatestBatchJson() -> String:
		return ""

	func PollServerStatus() -> Dictionary:
		return {"running": true, "timed_out": false, "last_error": ""}


func _ready() -> void:
	if get_meta("_unified_runner", false):
		return
	var ok: bool = await run_suite()
	get_tree().quit(0 if ok else 1)


func run_suite() -> bool:
	print("IMPORT_PIPELINE_SECURITY_TEST_START")
	var failures: Array[String] = []
	var temp_root := ProjectSettings.globalize_path("user://import_pipeline_sec_test_%d" % Time.get_ticks_usec())
	_remove_tree(temp_root)
	DirAccess.make_dir_recursive_absolute(temp_root)

	_test_import_staging_queue(temp_root.path_join("staging"), failures)
	_test_symlink_and_alias_paths(temp_root.path_join("symtest"), failures)
	_test_lan_upload_server(temp_root.path_join("lan"), failures)
	_test_lan_save_batches_reject_mods(temp_root.path_join("lan_save_mods"), failures)
	_test_android_export_scene_exit(temp_root.path_join("android_exit"), failures)
	_test_legacy_android_export_ownership(temp_root.path_join("legacy_export"), failures)
	_test_desktop_zip_confirmation_uses_preview_snapshot(temp_root.path_join("desktop_zip"), failures)
	_test_desktop_mod_fallback_releases_snapshot(temp_root.path_join("desktop_mod"), failures)
	_test_single_zip_thumbnail_source_slot(temp_root.path_join("slot_thumbnails"), failures)
	_test_qr_code_generator(failures)
	_test_ios_and_overlays(temp_root.path_join("overlays"), failures)
	_test_zip_local_header_matches_central_directory(temp_root.path_join("zip_headers"), failures)
	_test_save_transfer_archive_zip_security(temp_root.path_join("zipsec"), failures)
	await _test_modal_touch_scroll_and_32_slot_limit(temp_root.path_join("bug2_4"), failures)
	await _test_track_b_lan_export_and_review_fixes(temp_root.path_join("track_b"), failures)
	await _test_mobile_display_refresh(failures)
	await _test_lan_peer_discovery_and_pull(temp_root.path_join("lan_peer"), failures)
	await _test_save_archive_hardening_and_mod_picker_routing(temp_root.path_join("archive_mod"), failures)
	await _test_lan_client_bounds_and_mediapak_hardening(temp_root.path_join("lan_hardening"), failures)
	await _test_b4_overlays_isolation_and_mutex(temp_root.path_join("b4_overlays"), failures)
	await _test_recovery_marker_and_overlay_context(temp_root.path_join("recovery_overlay"), failures)
	await _test_round4_save_archive_and_overlay_hardening(temp_root.path_join("round4_b3"), failures)
	_test_save_archive_precision_dedup_and_bounds(temp_root.path_join("zip_precision"), failures)
	await _test_mobile_pairing_input_mod_lan_and_error_surfacing(temp_root.path_join("mod_lan_ux"), failures)
	await _test_file_dialog_routing_and_ownership(temp_root.path_join("fallback_dialog"), failures)
	await _test_transfer_and_modal_hardening(temp_root.path_join("modal_hardening"), failures)
	_test_import_backup_and_export_failure_guards(temp_root.path_join("export_guards"), failures)

	_remove_tree(temp_root)

	print("IMPORT_PIPELINE_SECURITY_TEST_" + ("OK" if failures.is_empty() else "FAILED"))
	for msg in failures:
		print("FAIL: " + msg)
	return failures.is_empty()


func _test_import_staging_queue(staging_root: String, failures: Array[String]) -> void:
	var q: Object = _ImportStagingQueue.new()
	if q == null:
		failures.append("ImportStagingQueue.new() returned null")
		return
	q.call("SetStagingRoot", staging_root)
	if str(q.call("GetStagingRoot")).replace("\\", "/").rstrip("/") != staging_root.replace("\\", "/").rstrip("/"):
		failures.append("SetStagingRoot/GetStagingRoot mismatch")

	# 1. Stage multiple formats and verify magic detection + schema_version=1 + SHA-256.
	var wolf_sav := _make_synthetic_wolf_sav(64)
	var res_sav: Dictionary = q.call("StageBytes", "batch_magic_01", "lan_http_upload", "SaveData01.sav", wolf_sav, "application/octet-stream")
	if not bool(res_sav.get("ok", false)) or str(res_sav.get("detected_magic", "")) != "wolf_sav":
		failures.append("wolf_sav magic probing failed: %s" % str(res_sav))

	var rpg_bytes := "N4IgLgngDgpiBcIYA0ICCAaKBGAXBA".to_utf8_buffer()
	var res_rpg: Dictionary = q.call("StageBytes", "batch_magic_01", "lan_http_upload", "file1.rpgsave", rpg_bytes, "text/plain")
	if not bool(res_rpg.get("ok", false)) or str(res_rpg.get("detected_magic", "")) != "hbox_rpgsave":
		failures.append("hbox_rpgsave magic probing failed: %s" % str(res_rpg))

	var json_bytes := "{\"schema\":\"lwsmf.save\",\"schema_version\":2}".to_utf8_buffer()
	var res_json: Dictionary = q.call("StageBytes", "batch_magic_01", "lan_http_upload", "save_01.json", json_bytes, "application/json")
	if not bool(res_json.get("ok", false)) or str(res_json.get("detected_magic", "")) != "json_text":
		failures.append("json_text magic probing failed: %s" % str(res_json))

	var zip_bytes := _make_valid_zip_bytes(staging_root.path_join("_tmp_make.zip"), "save_01.json", json_bytes)
	var res_zip: Dictionary = q.call("StageBytes", "batch_magic_01", "lan_http_upload", "bundle.zip", zip_bytes, "application/zip")
	if not bool(res_zip.get("ok", false)) or str(res_zip.get("detected_magic", "")) != "zip":
		failures.append("zip magic probing failed: %s" % str(res_zip))

	var unk_bytes := PackedByteArray([0x01, 0x02, 0x03, 0x04, 0xFE, 0xED])
	var res_unk: Dictionary = q.call("StageBytes", "batch_magic_01", "lan_http_upload", "weird.bin", unk_bytes, "application/octet-stream")
	if not bool(res_unk.get("ok", false)) or str(res_unk.get("detected_magic", "")) != "unknown":
		failures.append("unknown magic probing failed: %s" % str(res_unk))
	if str(res_sav.get("sha256", "")).length() != 64:
		failures.append("StageBytes must compute 64-char sha256 hex")

	var pending_arr: Array = q.call("PollPendingBatches")
	if pending_arr.size() != 1:
		failures.append("expected 1 pending batch, got %d" % pending_arr.size())
	else:
		var b: Dictionary = pending_arr[0]
		if int(b.get("schema_version", 0)) != 1 or str(b.get("batch_id", "")) != "batch_magic_01":
			failures.append("pending batch schema/id mismatch: %s" % str(b))
		var files_list: Array = b.get("files", [])
		if files_list.size() != 5:
			failures.append("expected 5 staged files in batch_magic_01, got %d" % files_list.size())

	var pending_json_str := str(q.call("PollPendingBatchesJson"))
	var parsed_idx: Variant = JSON.parse_string(pending_json_str)
	if not (parsed_idx is Dictionary) or int(parsed_idx.get("schema_version", 0)) != 1:
		failures.append("PollPendingBatchesJson must return schema_version=1 envelope")

	# 2. Path traversal, reserved names, control chars, empty payload rejections.
	for bad_name in ["../evil.sav", "sub/evil.sav", "sub\\evil.sav", "..", ".", "CON.sav", "bad\u0001.sav", "trail."]:
		var bad_res: Dictionary = q.call("StageBytes", "batch_bad_names", "test", bad_name, wolf_sav, "application/octet-stream")
		if bool(bad_res.get("ok", true)):
			failures.append("StageBytes must reject malicious filename: %s" % bad_name)
	if DirAccess.dir_exists_absolute(staging_root.path_join("batch_bad_names")):
		failures.append("rejected bad filenames must not leave batch_bad_names dir behind")

	var empty_res: Dictionary = q.call("StageBytes", "batch_empty", "test", "empty.sav", PackedByteArray(), "application/octet-stream")
	if bool(empty_res.get("ok", true)) or DirAccess.dir_exists_absolute(staging_root.path_join("batch_empty")):
		failures.append("StageBytes must reject 0-byte payload and clean up dir")

	# 3. 32 MiB regular-file limit enforcement & partial cleanup.
	var oversized := PackedByteArray()
	oversized.resize(32 * 1024 * 1024 + 1)
	oversized[0] = 0x55
	var over_res: Dictionary = q.call("StageBytes", "batch_oversize", "test", "huge.sav", oversized, "application/octet-stream")
	if bool(over_res.get("ok", true)):
		failures.append("StageBytes must reject >32 MiB regular save file")
	if DirAccess.dir_exists_absolute(staging_root.path_join("batch_oversize")):
		failures.append("oversized regular file rejection must clean up partial dir")

	# Non-ZIP disguised with .zip extension must also hit 32 MiB limit (not 256 MiB).
	var fake_zip_res: Dictionary = q.call("StageBytes", "batch_fakezip", "test", "fake.zip", oversized, "application/zip")
	if bool(fake_zip_res.get("ok", true)):
		failures.append("StageBytes must reject >32 MiB non-PK payload disguised as .zip")

	# Truncated 2-byte PK without full 4-byte ZIP magic must stay capped at 32 MiB.
	var two_byte_pk := PackedByteArray()
	two_byte_pk.resize(33 * 1024 * 1024)
	two_byte_pk[0] = 0x50
	two_byte_pk[1] = 0x4B
	two_byte_pk[2] = 0x00
	two_byte_pk[3] = 0x00
	var pk2_res: Dictionary = q.call("StageBytes", "batch_pk2", "test", "truncated.zip", two_byte_pk, "application/zip")
	if bool(pk2_res.get("ok", true)):
		failures.append("StageBytes must reject >32 MiB payload lacking 4-byte ZIP magic")

	# Valid 4-byte ZIP magic without .zip extension must unlock 256 MiB limit across platforms.
	var no_ext_zip := PackedByteArray()
	no_ext_zip.resize(33 * 1024 * 1024)
	no_ext_zip[0] = 0x50
	no_ext_zip[1] = 0x4B
	no_ext_zip[2] = 0x03
	no_ext_zip[3] = 0x04
	var no_ext_res: Dictionary = q.call("StageBytes", "batch_noext_zip", "test", "no_ext_zip_archive", no_ext_zip, "application/octet-stream")
	if not bool(no_ext_res.get("ok", false)) or str(no_ext_res.get("detected_magic", "")) != "zip":
		failures.append("StageBytes must allow >32 MiB extensionless payload with valid 4-byte ZIP magic: %s" % str(no_ext_res))
	q.call("AckImportBatch", "batch_noext_zip")

	# 4. 20-file batch limit enforcement.
	for idx in range(20):
		var r20: Dictionary = q.call("StageBytes", "batch_cap20", "test", "slot_%02d.json" % idx, json_bytes, "application/json")
		if not bool(r20.get("ok", false)):
			failures.append("20-file batch failed early at item %d: %s" % [idx, str(r20)])
			break
	var r21: Dictionary = q.call("StageBytes", "batch_cap20", "test", "slot_20.json", json_bytes, "application/json")
	if bool(r21.get("ok", true)):
		failures.append("StageBytes must reject 21st file in a single batch")

	# 5. IngestExternalBatchJson security: reject outside staging_path and bad display_name; accept valid inside root.
	var valid_ext_dir := staging_root.path_join("ext_valid")
	DirAccess.make_dir_recursive_absolute(valid_ext_dir)
	var valid_ext_file := valid_ext_dir.path_join("SaveData02.sav")
	_write_bytes(valid_ext_file, wolf_sav)
	var valid_ext_json := JSON.stringify({
		"schema_version": 1,
		"batch_id": "ext_valid",
		"source": "lan_http_upload",
		"timestamp_utc_ms": 1700000000000,
		"files": [{
			"staging_path": valid_ext_file,
			"display_name": "SaveData02.sav",
			"declared_mime": "application/octet-stream",
			"detected_magic": "unknown",
			"size_bytes": wolf_sav.size(),
			"sha256": "",
		}],
		"warnings": [],
	})
	if not bool(q.call("IngestExternalBatchJson", valid_ext_json)):
		failures.append("IngestExternalBatchJson rejected valid batch: %s" % str(q.get("LastError")))

	var escape_json := JSON.stringify({
		"schema_version": 1,
		"batch_id": "ext_escape",
		"source": "lan_http_upload",
		"timestamp_utc_ms": 1700000000000,
		"files": [{
			"staging_path": staging_root.get_base_dir().path_join("outside.sav"),
			"display_name": "outside.sav",
			"declared_mime": "application/octet-stream",
			"detected_magic": "unknown",
			"size_bytes": 10,
			"sha256": "",
		}],
		"warnings": [],
	})
	if bool(q.call("IngestExternalBatchJson", escape_json)):
		failures.append("IngestExternalBatchJson must reject staging_path outside staging root")

	var bad_disp_json := JSON.stringify({
		"schema_version": 1,
		"batch_id": "ext_baddisp",
		"source": "lan_http_upload",
		"timestamp_utc_ms": 1700000000000,
		"files": [{
			"staging_path": valid_ext_file,
			"display_name": "../evil.sav",
			"declared_mime": "application/octet-stream",
			"detected_magic": "unknown",
			"size_bytes": wolf_sav.size(),
			"sha256": "",
		}],
		"warnings": [],
	})
	if bool(q.call("IngestExternalBatchJson", bad_disp_json)):
		failures.append("IngestExternalBatchJson must reject ../evil.sav display_name")

	# 6. Orphan cleanup preserves active batches and sweeps unindexed orphan dirs.
	var orphan_dir := staging_root.path_join("orphan_dir_999")
	DirAccess.make_dir_recursive_absolute(orphan_dir)
	_write_bytes(orphan_dir.path_join("junk.bin"), unk_bytes)
	var fresh_swept := int(q.call("CleanupOrphanStagingDirs", 24))
	if fresh_swept != 0 or not DirAccess.dir_exists_absolute(orphan_dir):
		failures.append("CleanupOrphanStagingDirs(24) must not delete brand-new orphan dirs before 24h")
	var age0_swept := int(q.call("CleanupOrphanStagingDirs", 0))
	if age0_swept < 1 or DirAccess.dir_exists_absolute(orphan_dir):
		failures.append("CleanupOrphanStagingDirs(0) must delete unindexed orphan_dir_999")
	if not DirAccess.dir_exists_absolute(staging_root.path_join("batch_magic_01")):
		failures.append("CleanupOrphanStagingDirs must preserve active indexed batch_magic_01")

	# 7. ACK removes batch directory and index entry, and rejects unsafe batch_id.
	if bool(q.call("AckImportBatch", "../bad")):
		failures.append("AckImportBatch must reject ../bad")
	if not bool(q.call("AckImportBatch", "batch_magic_01")):
		failures.append("AckImportBatch(batch_magic_01) failed")
	if DirAccess.dir_exists_absolute(staging_root.path_join("batch_magic_01")):
		failures.append("AckImportBatch must delete batch_magic_01 directory")
	q.call("AckImportBatch", "batch_cap20")
	q.call("AckImportBatch", "ext_valid")
	var after_ack: Array = q.call("PollPendingBatches")
	if not after_ack.is_empty():
		failures.append("all batches acked, expected 0 remaining, got %d" % after_ack.size())


func _test_symlink_and_alias_paths(sym_work: String, failures: Array[String]) -> void:
	DirAccess.make_dir_recursive_absolute(sym_work)
	var real_staging := sym_work.path_join("real_staging")
	var link_staging := sym_work.path_join("link_staging")
	var outside_dir := sym_work.path_join("outside_dir")
	DirAccess.make_dir_recursive_absolute(real_staging)
	DirAccess.make_dir_recursive_absolute(outside_dir)

	var wolf_sav := _make_synthetic_wolf_sav(64)
	var outside_file := outside_dir.path_join("secret.sav")
	_write_bytes(outside_file, wolf_sav)

	var linked_parent_ok := _create_dir_link(link_staging, real_staging)
	if not linked_parent_ok:
		failures.append("failed to create directory junction/symlink for staging parent test")
		return

	var sym_q: Object = _ImportStagingQueue.new()
	sym_q.call("SetStagingRoot", link_staging)

	var batch_dir := real_staging.path_join("sym_batch_ok")
	DirAccess.make_dir_recursive_absolute(batch_dir)
	var real_staged_file := batch_dir.path_join("SaveData03.sav")
	_write_bytes(real_staged_file, wolf_sav)

	# 1. Canonical path written by native realpath()/canonicalPath must be accepted even when staging root uses a symlinked parent.
	var canon_json := JSON.stringify({
		"schema_version": 1,
		"batch_id": "sym_batch_ok",
		"source": "ios_open_in_warm",
		"timestamp_utc_ms": 1700000000000,
		"files": [{
			"staging_path": real_staged_file,
			"display_name": "SaveData03.sav",
			"declared_mime": "application/octet-stream",
			"detected_magic": "unknown",
			"size_bytes": wolf_sav.size(),
			"sha256": "",
		}],
		"warnings": [],
	})
	if not bool(sym_q.call("IngestExternalBatchJson", canon_json)):
		failures.append("IngestExternalBatchJson must accept canonical path under symlinked staging parent: %s" % str(sym_q.get("LastError")))

	# 2. ResolveCanonicalPath must normalize symlinked parent directories cleanly.
	var resolved_from_link := str(sym_q.call("ResolveCanonicalPath", link_staging.path_join("sym_batch_ok/SaveData03.sav"))).replace("\\", "/")
	var expected_real := real_staged_file.replace("\\", "/")
	if OS.get_name() == "Windows":
		if resolved_from_link.to_lower() != expected_real.to_lower():
			failures.append("ResolveCanonicalPath mismatch: got %s want %s" % [resolved_from_link, expected_real])
	elif resolved_from_link != expected_real:
		failures.append("ResolveCanonicalPath mismatch: got %s want %s" % [resolved_from_link, expected_real])

	# 3. Directory symlink/junction INSIDE staging root pointing outside must be rejected.
	var evil_dir_link := real_staging.path_join("evil_dir_link")
	if _create_dir_link(evil_dir_link, outside_dir):
		var dir_escape_json := JSON.stringify({
			"schema_version": 1,
			"batch_id": "evil_dir_link",
			"source": "ios_open_in_warm",
			"timestamp_utc_ms": 1700000000000,
			"files": [{
				"staging_path": evil_dir_link.path_join("secret.sav"),
				"display_name": "secret.sav",
				"declared_mime": "application/octet-stream",
				"detected_magic": "unknown",
				"size_bytes": wolf_sav.size(),
				"sha256": "",
			}],
			"warnings": [],
		})
		if bool(sym_q.call("IngestExternalBatchJson", dir_escape_json)):
			failures.append("IngestExternalBatchJson must reject directory symlink inside staging root pointing outside")
		_remove_dir_link(evil_dir_link)

	# 4. File symlink pointing outside staging root must be strictly rejected via ReparsePoint check.
	var evil_file_link := batch_dir.path_join("evil_file_link.sav")
	if _create_file_link(evil_file_link, outside_file):
		var file_escape_json := JSON.stringify({
			"schema_version": 1,
			"batch_id": "sym_batch_ok",
			"source": "ios_open_in_warm",
			"timestamp_utc_ms": 1700000000000,
			"files": [{
				"staging_path": evil_file_link,
				"display_name": "evil_file_link.sav",
				"declared_mime": "application/octet-stream",
				"detected_magic": "unknown",
				"size_bytes": wolf_sav.size(),
				"sha256": "",
			}],
			"warnings": [],
		})
		if bool(sym_q.call("IngestExternalBatchJson", file_escape_json)):
			failures.append("IngestExternalBatchJson must reject file symlink pointing outside staging root")
		DirAccess.remove_absolute(evil_file_link)

	# 5. Platform canonical alias smoke check (no crash on any OS; exact dual-prefix check on POSIX).
	var ios_alias := str(sym_q.call("ResolveCanonicalPath", "/var/mobile/test_alias_probe.sav"))
	var android_alias := str(sym_q.call("ResolveCanonicalPath", "/data/data/com.lwsmf.remake/test_alias_probe.sav"))
	if ios_alias.is_empty() or android_alias.is_empty():
		failures.append("ResolveCanonicalPath must return non-empty path for platform alias probes")

	sym_q.call("AckImportBatch", "sym_batch_ok")
	_remove_dir_link(link_staging)


func _test_lan_upload_server(lan_staging_root: String, failures: Array[String]) -> void:
	var srv: Object = _LanSaveUploadServer.new()
	if srv == null:
		failures.append("LanSaveUploadServer.new() returned null")
		return
	srv.call("SetStagingRoot", lan_staging_root)
	var start_res: Dictionary = srv.call("StartServer")
	if not bool(start_res.get("ok", false)):
		failures.append("LanSaveUploadServer.StartServer failed: %s" % str(start_res))
		return

	var port := int(start_res.get("port", 0))
	var token := str(start_res.get("token", ""))
	if port <= 1024 or token.length() != 6 or not token.is_valid_int():
		failures.append("StartServer must bind port > 1024 and 6-digit token (port=%d token=%s)" % [port, token])
	if not bool(srv.call("IsRunning")) or int(srv.call("GetPort")) != port or str(srv.call("GetToken")) != token:
		failures.append("StartServer accessors mismatch")

	# 1. Wrong token GET -> 403.
	var bad_get := _http_exchange(port, "GET /?token=000000 HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n".to_utf8_buffer())
	if int(bad_get.get("status", 0)) != 403:
		failures.append("GET with wrong token must return 403, got %s" % str(bad_get))

	# 2. Valid token GET -> 200 HTML (including client-side size & ZIP magic preflight).
	var good_get := _http_exchange(port, ("GET /?token=%s HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n" % token).to_utf8_buffer())
	var html_body := str(good_get.get("body", ""))
	if int(good_get.get("status", 0)) != 200 or not html_body.contains("局域网存档上传") or not html_body.contains("超出单文件上限"):
		failures.append("GET with valid token must return 200 HTML upload page with size preflight (status=%s)" % str(good_get.get("status", 0)))
	if not html_body.contains(".status.warn") or not html_body.contains("slice(0, 4)") or not html_body.contains("arrayBuffer") or not html_body.contains("renderToken"):
		failures.append("Upload HTML must include async 4-byte ZIP magic preflight (.status.warn / slice(0, 4) / arrayBuffer / renderToken)")

	# 3. Wrong token POST /upload -> 403 JSON.
	var bad_post := _http_exchange(port, "POST /upload?token=000000 HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length: 0\r\nConnection: close\r\n\r\n".to_utf8_buffer())
	if int(bad_post.get("status", 0)) != 403:
		failures.append("POST /upload with wrong token must return 403, got %s" % str(bad_post))
	# 3b. Upload token in URL query only -> 403; POST /upload accepts the header only.
	var query_only_post := _http_exchange(port, ("POST /upload?token=%s HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length: 0\r\nConnection: close\r\n\r\n" % token).to_utf8_buffer())
	if int(query_only_post.get("status", 0)) != 403:
		failures.append("POST /upload with query token only must return 403, got %s" % str(query_only_post))

	# 4. Valid streaming multipart upload -> 200 + PollLatestBatchJson().
	var sav_bytes := _make_synthetic_wolf_sav(128)
	var boundary := "----LwsmfTestBoundary12345"
	var mp_req := _build_multipart_post(port, token, boundary, "SaveData01.sav", sav_bytes)
	var ok_post := _http_exchange(port, mp_req)
	if int(ok_post.get("status", 0)) != 200:
		failures.append("valid multipart upload failed: %s" % str(ok_post))
	else:
		var post_json: Variant = JSON.parse_string(str(ok_post.get("body", "")))
		if not (post_json is Dictionary) or not bool(post_json.get("ok", false)) or int(post_json.get("file_count", 0)) != 1:
			failures.append("upload response JSON mismatch: %s" % str(ok_post.get("body", "")))

	var batch_raw := str(srv.call("PollLatestBatchJson"))
	var batch_dict: Variant = JSON.parse_string(batch_raw)
	if not (batch_dict is Dictionary) or str(batch_dict.get("source", "")) != "lan_http_upload":
		failures.append("PollLatestBatchJson must return lan_http_upload batch (got %s)" % batch_raw)
	else:
		var files_arr: Array = batch_dict.get("files", [])
		if files_arr.size() != 1 or str(files_arr[0].get("detected_magic", "")) != "wolf_sav":
			failures.append("uploaded batch file magic/count mismatch: %s" % str(files_arr))

	# 5. Malicious filename ../evil.sav -> 400 + zero leftover batch.
	var evil_req := _build_multipart_post(port, token, boundary, "../evil.sav", sav_bytes)
	var evil_post := _http_exchange(port, evil_req)
	if int(evil_post.get("status", 0)) != 400:
		failures.append("multipart upload with ../evil.sav must return 400, got %s" % str(evil_post))
	if not str(srv.call("PollLatestBatchJson")).is_empty():
		failures.append("rejected ../evil.sav upload must not enqueue a batch")

	# 6. Oversized Content-Length header -> 413.
	var huge_hdr := (
		"POST /upload HTTP/1.1\r\n"
		+ "Host: 127.0.0.1\r\n"
		+ "X-Upload-Token: %s\r\n" % token
		+ "Content-Type: multipart/form-data; boundary=%s\r\n" % boundary
		+ "Content-Length: 600000000\r\n"
		+ "Connection: close\r\n\r\n"
	).to_utf8_buffer()
	var huge_res := _http_exchange(port, huge_hdr)
	if int(huge_res.get("status", 0)) != 413:
		failures.append("oversized Content-Length must return 413, got %s" % str(huge_res))

	# 7. Streaming >32 MiB .sav payload -> 413 + partial staging dir cleaned up.
	var stream_over_res := _http_stream_oversize_sav(port, token, boundary, 32 * 1024 * 1024 + 65536)
	if int(stream_over_res.get("status", 0)) != 413:
		failures.append("streaming >32 MiB .sav must return 413, got %s" % str(stream_over_res))
	if not str(srv.call("PollLatestBatchJson")).is_empty():
		failures.append("oversized streaming upload must not enqueue a batch")
	var dir := DirAccess.open(lan_staging_root)
	if dir != null:
		dir.list_dir_begin()
		var sub_dirs := 0
		var entry := dir.get_next()
		while entry != "":
			if entry != "." and entry != ".." and dir.current_is_dir():
				sub_dirs += 1
			entry = dir.get_next()
		dir.list_dir_end()
		if sub_dirs != 1:
			failures.append("rejected uploads left partial directories in staging root (dirs=%d, want 1)" % sub_dirs)

	# 7b. Quoted semicolon filename (save;bak.sav) must not be truncated at ';'.
	var semi_req := _build_multipart_post(port, token, boundary, "save;bak.sav", sav_bytes)
	var semi_post := _http_exchange(port, semi_req)
	if int(semi_post.get("status", 0)) != 200:
		failures.append("multipart upload with semicolon filename save;bak.sav failed: %s" % str(semi_post))
	else:
		var semi_batch_raw := str(srv.call("PollLatestBatchJson"))
		var semi_batch: Variant = JSON.parse_string(semi_batch_raw)
		if not (semi_batch is Dictionary) or (semi_batch.get("files", []) as Array).is_empty() \
				or str(semi_batch["files"][0].get("display_name", "")) != "save;bak.sav":
			failures.append("semicolon filename was truncated or rejected: %s" % semi_batch_raw)

	# 7c. Slow-Loris protection: 8 incomplete-header sockets time out and release _clientSlots.
	srv.call("SetHeaderReadTimeoutMs", 150)
	var loris_peers: Array[StreamPeerTCP] = []
	for _i in range(8):
		var lp := StreamPeerTCP.new()
		if lp.connect_to_host("127.0.0.1", port) == OK:
			loris_peers.append(lp)
	var conn_deadline := Time.get_ticks_msec() + 3000
	while Time.get_ticks_msec() < conn_deadline:
		var pending_conn := false
		for lp in loris_peers:
			lp.poll()
			if lp.get_status() == StreamPeerTCP.STATUS_CONNECTING:
				pending_conn = true
		if not pending_conn:
			break
		OS.delay_msec(5)
	for lp in loris_peers:
		if lp.get_status() == StreamPeerTCP.STATUS_CONNECTED:
			lp.put_data("GET / HTTP/1.1\r\n".to_utf8_buffer())

	var close_deadline := Time.get_ticks_msec() + 2500
	var loris_all_closed := false
	while Time.get_ticks_msec() < close_deadline:
		var any_alive := false
		for lp in loris_peers:
			lp.poll()
			if lp.get_status() == StreamPeerTCP.STATUS_CONNECTED:
				# Trigger a non-blocking 1-byte read/peek so Winsock surfaces peer FIN immediately.
				var avail := lp.get_available_bytes()
				if avail > 0:
					lp.get_partial_data(avail)
				lp.poll()
				if lp.get_status() == StreamPeerTCP.STATUS_CONNECTED:
					any_alive = true
		if not any_alive:
			loris_all_closed = true
			break
		OS.delay_msec(20)
	if not loris_all_closed:
		failures.append("Slow-Loris incomplete header sockets were not closed within 2500ms")
	for lp in loris_peers:
		lp.disconnect_from_host()
	OS.delay_msec(50)

	var post_loris_get := _http_exchange(port, ("GET /?token=%s HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n" % token).to_utf8_buffer())
	if int(post_loris_get.get("status", 0)) != 200:
		failures.append("server failed to recover _clientSlots after Slow-Loris header timeouts: %s" % str(post_loris_get))

	# 8. StopServer releases TCP port immediately.
	srv.call("StopServer")
	if bool(srv.call("IsRunning")) or int(srv.call("GetPort")) != 0:
		failures.append("StopServer must clear IsRunning and GetPort")
	var rebind := TCPServer.new()
	var bind_err := rebind.listen(port, "127.0.0.1")
	if bind_err != OK:
		failures.append("TCP port %d was not released after StopServer (listen err=%d)" % [port, bind_err])
	else:
		rebind.stop()


func _test_lan_save_batches_reject_mods(work_dir: String, failures: Array[String]) -> void:
	var mods_dir := work_dir.path_join("mods")
	var save_dir := work_dir.path_join("saves")
	DirAccess.make_dir_recursive_absolute(mods_dir)
	DirAccess.make_dir_recursive_absolute(save_dir)
	var zip_path := work_dir.path_join("sample.zip")
	_write_single_entry_zip(zip_path, "Data/Picture/sample.png", Image.create(2, 2, false, Image.FORMAT_RGB8).save_png_to_buffer())
	var overlays := _PlayOverlays.new()
	add_child(overlays)
	overlays._mods_dir = mods_dir
	overlays.open_save_transfer(save_dir)
	var acked: Array[String] = []
	var installed: Array[String] = []
	overlays.import_batch_acknowledged.connect(func(id: String) -> void: acked.append(id))
	overlays.mod_imported.connect(func(mod_name: String, _scripts: bool) -> void: installed.append(mod_name))
	var files := [{"staging_path": zip_path, "display_name": "sample.zip"}]
	for source: String in ["lan_upload", "lan_http_upload", "lan_peer_pull", ""]:
		acked.clear()
		var batch_id := source if not source.is_empty() else "lan_missing_source"
		if source.is_empty():
			overlays._set_transfer_view("lan_qr")
		overlays.present_import_batch({"batch_id": batch_id, "source": source, "files": files})
		if acked != [batch_id] or not overlays._pending_import_batch_id.is_empty():
			failures.append("%s must acknowledge a rejected Mod exactly once" % batch_id)
		if overlays.save_transfer_view() != "main" or not overlays._transfer_status.text.contains("Mod 管理 → 局域网导入 Mod"):
			failures.append("%s must direct Mod uploads to the Mod Manager" % batch_id)
		if not installed.is_empty() or not DirAccess.get_files_at(mods_dir).is_empty() or not DirAccess.get_directories_at(mods_dir).is_empty():
			failures.append("%s must not install or enable a Mod from a save transfer" % batch_id)
	acked.clear()
	overlays.present_import_batch({"batch_id": "open_in", "source": "ios_open_in_warm", "files": files})
	if installed.size() != 1 or acked != ["open_in"] or not FileAccess.file_exists(mods_dir.path_join("sample.zip")):
		failures.append("the same valid Mod ZIP must still import through system Open-In")
	overlays.free()


func _test_desktop_zip_confirmation_uses_preview_snapshot(work_dir: String, failures: Array[String]) -> void:
	var payload := '{"schema":"lwsmf.save","schema_version":3,"vars":[1]}'.to_utf8_buffer()
	var other_payload := '{"schema":"lwsmf.save","schema_version":3,"vars":[2]}'.to_utf8_buffer()
	var replacement := _build_stored_zip([{"name": "save_02.json", "data": other_payload}])
	var original := work_dir.path_join("selected.zip")
	var cache := ProjectSettings.globalize_path("user://cache/transfer")
	for batch: bool in [false, true]:
		var view := "import_batch_confirm" if batch else "import_slot_pick"
		var save_dir := work_dir.path_join(view)
		DirAccess.make_dir_recursive_absolute(save_dir)
		var entries: Array[Dictionary] = [{"name": "save_01.json", "data": payload}]
		if batch:
			entries.append({"name": "quicksave.json", "data": payload})
		var preview := _build_stored_zip(entries)
		_write_bytes(original, preview)
		var overlays := _PlayOverlays.new()
		add_child(overlays)
		overlays.open_save_transfer(save_dir)
		overlays._on_transfer_file_selected(original)
		var snapshot := overlays._pending_import_path
		if overlays.save_transfer_view() != view or overlays._pending_import_info.get("slots") != [1] \
				or overlays._pending_orig_leaf != original.get_file():
			failures.append("%s must preview the original name and only slot 1" % view)
		_write_bytes(original, replacement)
		SaveTransferArchive.cleanup_stale_transfer_caches()
		if not overlays._pending_import_is_temp or snapshot.get_base_dir() != cache \
				or not FileAccess.file_exists(snapshot) or FileAccess.get_file_as_bytes(snapshot) != preview:
			failures.append("%s must keep the preview bytes in private staging until confirmation" % view)
		if batch:
			overlays._confirm_batch_import()
		else:
			overlays._confirm_single_slot_import()
		var slot := save_dir.path_join("save_01.json")
		if not FileAccess.file_exists(slot) or FileAccess.get_file_as_bytes(slot) != payload \
				or FileAccess.file_exists(save_dir.path_join("save_02.json")):
			failures.append("%s must apply only the previewed slot after the selected ZIP changes" % view)
		if FileAccess.file_exists(save_dir.path_join("quicksave.json")) != batch:
			failures.append("%s must preserve the previewed quicksave selection" % view)
		if not FileAccess.file_exists(original) or FileAccess.get_file_as_bytes(original) != replacement:
			failures.append("%s must leave the replacement ZIP intact" % view)
		if FileAccess.file_exists(snapshot) or SaveTransferArchive._is_active_transfer_path(snapshot) \
				or not overlays._pending_import_path.is_empty() or overlays._pending_import_is_temp:
			failures.append("%s must release the pending snapshot on completion" % view)
		overlays.free()


func _test_desktop_mod_fallback_releases_snapshot(work_dir: String, failures: Array[String]) -> void:
	var overlays := _PlayOverlays.new()
	add_child(overlays)
	overlays._mods_dir = work_dir.path_join("mods")
	DirAccess.make_dir_recursive_absolute(overlays._mods_dir)
	overlays.open_save_transfer(work_dir)
	var cache := ProjectSettings.globalize_path("user://cache/transfer")
	var before := DirAccess.get_files_at(cache)
	var original := work_dir.path_join("sample.zip")
	_write_single_entry_zip(original, "Data/Picture/sample.png", Image.create(2, 2, false, Image.FORMAT_RGB8).save_png_to_buffer())
	overlays._on_transfer_file_selected(original)
	if not FileAccess.file_exists(overlays._mods_dir.path_join("sample.zip")) or not FileAccess.file_exists(original):
		failures.append("desktop Mod fallback must install under the original name and preserve the selected ZIP")
	_write_bytes(original, "invalid".to_utf8_buffer())
	overlays._on_transfer_file_selected(original)
	if not FileAccess.file_exists(original) or not overlays._pending_import_path.is_empty() or DirAccess.get_files_at(cache) != before:
		failures.append("Mod fallback and rejected files must release their private snapshots and preserve the originals")
	overlays.free()


func _test_single_zip_thumbnail_source_slot(work_dir: String, failures: Array[String]) -> void:
	var save_dir := work_dir.path_join("saves")
	DirAccess.make_dir_recursive_absolute(save_dir)
	var payload := '{"schema":"lwsmf.save","schema_version":3,"vars":[1]}'.to_utf8_buffer()
	var jpg := Image.create(2, 2, false, Image.FORMAT_RGB8).save_jpg_to_buffer()
	var target := save_dir.path_join("save2.jpg")
	for name: String in ["save02.jpg", "save2.jpg", "save01.jpg", "save1.jpg"]:
		var zip_path := work_dir.path_join(name + ".zip")
		_write_bytes(zip_path, _build_stored_zip([
			{"name": "save_01.json", "data": payload},
			{"name": name, "data": jpg},
		]))
		var info := SaveTransferArchive.inspect_import_file(zip_path, null, save_dir)
		if not info.get("ok", false) or info.get("mode") != "single" or info.get("suggested_slot") != 1:
			failures.append("%s must preserve the single save and its source slot" % name)
			continue
		var matches := name in ["save01.jpg", "save1.jpg"]
		if info["single_thumbnail_entry"] != (name if matches else "") or info["thumbnail_count"] != int(matches):
			failures.append("single-slot inspection must count only matching thumbnails for %s" % name)
		if not matches and not str(info["issues"]).contains("栏位不一致"):
			failures.append("single-slot inspection must explain why %s was skipped" % name)
		_write_bytes(save_dir.path_join("save_02.json"), '{"vars":[0]}'.to_utf8_buffer())
		_write_bytes(target, "stale".to_utf8_buffer())
		var result := SaveTransferArchive.apply_single_import_to_slot(info, zip_path, 2, save_dir)
		if not result.get("ok", false) or FileAccess.get_file_as_bytes(save_dir.path_join("save_02.json")) != payload:
			failures.append("the selected slot must receive the save regardless of %s" % name)
		if result.get("thumbnail_imported") != matches or FileAccess.file_exists(target) != matches:
			failures.append("the thumbnail must match the source slot even when %s matches the destination" % name)
		elif matches and FileAccess.get_file_as_bytes(target) != jpg:
			failures.append("%s must replace the stale thumbnail with the original JPEG bytes" % name)
		if not matches:
			info["single_thumbnail_entry"] = name
			info["suggested_slot"] = 2
			var rechecked := SaveTransferArchive.apply_single_import_to_slot(info, zip_path, 2, save_dir)
			if not rechecked.get("ok", false) or rechecked.get("thumbnail_imported", true) or FileAccess.file_exists(target):
				failures.append("apply must recheck %s against the save entry even with inconsistent inspection data" % name)


func _android_export_overlay(save_dir: String, importer: Object) -> PlayOverlays:
	var overlays := _PlayOverlays.new()
	add_child(overlays)
	overlays._android_feature_override = 1
	overlays._ios_feature_override = 0
	overlays._android_importer_override = importer
	overlays.open_save_transfer(save_dir)
	overlays._open_export_step2("single", 1)
	overlays._on_export_format_chosen("native.json")
	return overlays


func _test_android_export_scene_exit(save_dir: String, failures: Array[String]) -> void:
	DirAccess.make_dir_recursive_absolute(save_dir)
	var payload := '{"schema":"lwsmf.save","schema_version":3,"vars":[1]}'.to_utf8_buffer()
	_write_bytes(save_dir.path_join("save_01.json"), payload)
	var importer := MockTokenizedAndroidImporter.new()
	var overlays := _android_export_overlay(save_dir, importer)
	overlays._execute_android_local_export()
	overlays.close_save_transfer()
	overlays.close_non_fault_modals()
	overlays.open_save_transfer(save_dir)
	overlays._execute_android_local_export()
	overlays.free()
	SaveTransferArchive.cleanup_stale_transfer_caches()
	if importer.local_export_calls.size() != 2:
		failures.append("expected a retired and an active Android local export before scene exit")
		importer.free()
		return
	var first: Dictionary = importer.local_export_calls[0]
	var second: Dictionary = importer.local_export_calls[1]
	for request in importer.local_export_calls:
		var path: String = request["source_path"]
		if not SaveTransferArchive._is_active_transfer_path(path) or FileAccess.get_file_as_bytes(path) != payload:
			failures.append("scene exit and cache cleanup must preserve each in-flight Android source byte for byte")
	var next_scene := _android_export_overlay(save_dir, importer)
	next_scene._execute_android_local_export()
	var current_dir := next_scene._android_export_temp_dir
	var current_token := next_scene._android_export_token
	importer.save_exported_with_token.emit("done", second["token"])
	var completed_dir: String = second["source_path"].get_base_dir()
	if DirAccess.dir_exists_absolute(completed_dir) or SaveTransferArchive._is_active_transfer_path(completed_dir):
		failures.append("native success after scene exit must delete and unregister only the completed export")
	if not FileAccess.file_exists(first["source_path"]):
		failures.append("a later export finishing first must not remove the retired export")
	importer.save_export_failed_with_token.emit("cancelled", first["token"])
	var retired_dir: String = first["source_path"].get_base_dir()
	if DirAccess.dir_exists_absolute(retired_dir) or SaveTransferArchive._is_active_transfer_path(retired_dir):
		failures.append("native failure after scene exit must delete and unregister the retired export")
	if not next_scene._android_export_in_flight or not DirAccess.dir_exists_absolute(current_dir):
		failures.append("callbacks belonging to the previous scene must not complete the new scene's export")
	importer.save_exported_with_token.emit("done", current_token)
	var idle_path := next_scene._prepare_android_export_temp_file("native.json", "idle.json")
	next_scene.free()
	if idle_path.is_empty() or DirAccess.dir_exists_absolute(idle_path.get_base_dir()) or SaveTransferArchive._is_active_transfer_path(idle_path):
		failures.append("scene exit must delete and unregister an idle Android export directory")
	importer.free()

	var legacy := MockAndroidImporter.new()
	var old_scene := _android_export_overlay(save_dir, legacy)
	old_scene._execute_android_local_export()
	var legacy_dir := old_scene._android_export_temp_dir
	old_scene.close_save_transfer()
	old_scene.free()
	if not DirAccess.dir_exists_absolute(legacy_dir) or not SaveTransferArchive._is_active_transfer_path(legacy_dir):
		failures.append("a tokenless Android export must survive closing the transfer and freeing its scene")
	var replacement := _android_export_overlay(save_dir, legacy)
	if not replacement._reject_if_android_export_busy():
		failures.append("a replacement scene must wait for the outstanding tokenless callback")
	legacy.save_exported.emit("done")
	if replacement._reject_if_android_export_busy() or DirAccess.dir_exists_absolute(legacy_dir) or SaveTransferArchive._is_active_transfer_path(legacy_dir):
		failures.append("a tokenless completion after scene exit must release its source")
	replacement.free()
	legacy.free()


func _test_legacy_android_export_ownership(save_dir: String, failures: Array[String]) -> void:
	DirAccess.make_dir_recursive_absolute(save_dir)
	var source := save_dir.path_join("save_01.json")
	_write_bytes(source, '{"schema":"lwsmf.save","schema_version":3,"vars":[1]}'.to_utf8_buffer())
	var importer := MockTokenizedLocalImporter.new()
	var overlays := _android_export_overlay(save_dir, importer)
	overlays._execute_android_local_export()
	var token := overlays._android_export_token
	var token_dir := overlays._android_export_temp_dir
	importer.save_export_failed.emit("unmatched")
	if token <= 0 or not overlays._android_export_in_flight or not DirAccess.dir_exists_absolute(token_dir):
		failures.append("an unsolicited tokenless failure must leave the active tokenized export intact")
	overlays.close_save_transfer()
	overlays.open_save_transfer(save_dir)
	overlays._execute_android_sharesheet_export()
	var legacy_dir := overlays._android_export_temp_dir
	importer.save_exported.emit("done")
	if overlays._android_export_in_flight or DirAccess.dir_exists_absolute(legacy_dir) or not DirAccess.dir_exists_absolute(token_dir):
		failures.append("an active tokenless callback must release its own directory before an older tokenized export")
	overlays._execute_android_sharesheet_export()
	legacy_dir = overlays._android_export_temp_dir
	overlays.close_save_transfer()
	overlays.open_save_transfer(save_dir)
	overlays._execute_android_local_export()
	overlays._execute_android_sharesheet_export()
	if overlays.share_exported_file(source, "diag.txt") or importer.local_export_calls.size() != 1 or importer.share_calls.size() != 2:
		failures.append("an outstanding legacy callback must block local, share and diagnostic exports after reopening")
	if not DirAccess.dir_exists_absolute(legacy_dir) or not DirAccess.dir_exists_absolute(token_dir):
		failures.append("closing the panel must retain both native export sources")
	overlays._handle_android_export_callback(true, "done", 0)
	if overlays._reject_if_android_export_busy() or DirAccess.dir_exists_absolute(legacy_dir) or SaveTransferArchive._is_active_transfer_path(legacy_dir):
		failures.append("a zero-token completion must release the legacy operation and its directory")
	importer.save_exported.emit("duplicate")
	if not DirAccess.dir_exists_absolute(token_dir) or not SaveTransferArchive._is_active_transfer_path(token_dir):
		failures.append("tokenless callbacks must leave an older retired tokenized export intact")
	if not overlays.share_exported_file(source, "diag.txt"):
		failures.append("legacy diagnostics must be dispatchable after the previous operation completes")
	overlays.close_save_transfer()
	if not overlays._reject_if_android_export_busy():
		failures.append("a legacy diagnostic share must remain busy without a temporary directory")
	importer.save_export_failed.emit("cancelled")
	if overlays._reject_if_android_export_busy() or not FileAccess.file_exists(source) or not DirAccess.dir_exists_absolute(token_dir):
		failures.append("diagnostic cancellation must preserve both the caller's source and the retired export")
	overlays.open_save_transfer(save_dir)
	overlays._execute_android_sharesheet_export()
	legacy_dir = overlays._android_export_temp_dir
	overlays.free()
	var replacement := _android_export_overlay(save_dir, importer)
	if not replacement._reject_if_android_export_busy() or not DirAccess.dir_exists_absolute(legacy_dir):
		failures.append("detached legacy ownership must survive even when the importer also supports tokens")
	importer.save_export_failed.emit("cancelled")
	if replacement._reject_if_android_export_busy() or DirAccess.dir_exists_absolute(legacy_dir) or not DirAccess.dir_exists_absolute(token_dir):
		failures.append("detached tokenless failure must release only the legacy directory")
	importer.save_exported_with_token.emit("done", token)
	if DirAccess.dir_exists_absolute(token_dir) or SaveTransferArchive._is_active_transfer_path(token_dir):
		failures.append("the detached tokenized export must remain addressable by its original token")
	replacement.free()
	importer.free()


func _test_qr_code_generator(failures: Array[String]) -> void:
	var url := "http://192.168.1.42:54321/?token=123456"
	var mat: Dictionary = _QrCodeGenerator.encode_matrix(url)
	if not bool(mat.get("ok", false)):
		failures.append("QrCodeGenerator.encode_matrix failed: %s" % str(mat))
		return
	var n := int(mat.get("size", 0))
	var mods: PackedByteArray = mat.get("modules", PackedByteArray())
	if n < 21 or mods.size() != n * n:
		failures.append("QrCodeGenerator matrix size invalid: n=%d len=%d" % [n, mods.size()])
	if mods[3 * n + 3] != 1 or mods[0 * n + 7] != 0:
		failures.append("QrCodeGenerator finder pattern modules invalid")

	# Lock ISO/IEC 18004 reference vector for fixed LAN upload URL.
	var hash_ctx := HashingContext.new()
	hash_ctx.start(HashingContext.HASH_SHA256)
	hash_ctx.update(mods)
	var mat_sha := hash_ctx.finish().hex_encode()
	if int(mat.get("version", 0)) != 3 or int(mat.get("mask", -1)) != 2 or n != 29 \
			or str(mat.get("mode", "")) != "byte" \
			or mat_sha != "1d9960873e0281b15283393e85d459e736635740190a487cc82239e464a026b5":
		failures.append("QrCodeGenerator reference vector drift: ver=%s mask=%s size=%d mode=%s sha=%s" % [
			str(mat.get("version", 0)), str(mat.get("mask", -1)), n, str(mat.get("mode", "")), mat_sha
		])

	var tex: ImageTexture = _QrCodeGenerator.create_texture(url, 6, 4)
	if tex == null:
		failures.append("QrCodeGenerator.create_texture returned null")
	else:
		var expected_px := (n + 8) * 6
		if tex.get_width() != expected_px or tex.get_height() != expected_px:
			failures.append("QrCodeGenerator texture dimension mismatch: %dx%d vs %d" % [tex.get_width(), tex.get_height(), expected_px])

	var empty_mat: Dictionary = _QrCodeGenerator.encode_matrix("")
	if bool(empty_mat.get("ok", true)):
		failures.append("QrCodeGenerator must reject empty string")
	var huge_text := "A".repeat(2000)
	if _QrCodeGenerator.create_texture(huge_text, 4, 4) != null:
		failures.append("QrCodeGenerator must return null cleanly when exceeding Version 10 capacity")


func _test_ios_and_overlays(work_dir: String, failures: Array[String]) -> void:
	DirAccess.make_dir_recursive_absolute(work_dir)

	# 1. IosFilePickerBridge non-iOS safety & LastError contract.
	var bridge: Object = _IosFilePickerBridge.new()
	if bridge == null:
		failures.append("IosFilePickerBridge.new() returned null")
	else:
		if bool(bridge.call("IsAvailable")):
			failures.append("IosFilePickerBridge.IsAvailable() must be false on non-iOS")
		if bool(bridge.call("PickImportFile")):
			failures.append("IosFilePickerBridge.PickImportFile() must return false on non-iOS")
		if bool(bridge.call("ExportFile", work_dir.path_join("none.sav"), "none.sav")):
			failures.append("IosFilePickerBridge.ExportFile() must return false on non-iOS")
		var pr: Variant = bridge.call("PollResult")
		if not (pr is Dictionary) or not (pr as Dictionary).is_empty():
			failures.append("IosFilePickerBridge.PollResult() must return empty Dictionary")
		if not str(bridge.call("PollPendingBatchJson")).is_empty():
			failures.append("IosFilePickerBridge.PollPendingBatchJson() must return empty string on non-iOS")
		if bool(bridge.call("AckPendingBatch", "b1")):
			failures.append("IosFilePickerBridge.AckPendingBatch() must return false on non-iOS")
		if not (bridge.get("LastError") is String):
			failures.append("IosFilePickerBridge.LastError must be a String")

	# 2. PlayOverlays iOS override: never creates FileDialog on import or export failure.
	var overlays = _PlayOverlays.new()
	add_child(overlays)
	var save_dir := work_dir.path_join("saves")
	DirAccess.make_dir_recursive_absolute(save_dir)
	overlays._ios_feature_override = 1
	overlays.open_save_transfer(save_dir, null)
	overlays._open_file_dialog("import_any", PackedStringArray(["*.sav ; Save"]))
	if overlays._file_dialog != null:
		failures.append("iOS import must NEVER fall back to FileDialog")
	if overlays._transfer_status == null or not overlays._transfer_status.text.contains("无法打开系统“文件”应用进行导入"):
		failures.append("iOS failed import must surface LastError guidance (got %s)" % (overlays._transfer_status.text if overlays._transfer_status != null else "null"))

	overlays._open_file_dialog("export_wizard_all", PackedStringArray(["*.zip ; ZIP"]))
	if overlays._file_dialog != null:
		failures.append("iOS export dialog must NEVER fall back to FileDialog")
	overlays._on_export_format_chosen("native.json")
	if overlays._file_dialog != null:
		failures.append("iOS _on_export_format_chosen must NEVER fall back to FileDialog")
	if overlays._transfer_status == null or not overlays._transfer_status.text.contains("无法打开系统“文件”应用进行导出"):
		failures.append("iOS failed export must surface LastError guidance (got %s)" % (overlays._transfer_status.text if overlays._transfer_status != null else "null"))

	# 3. PlayOverlays Android override with failing picker guides to QR / Open-In instead of FileDialog.
	var mock_android := MockAndroidImporter.new()
	mock_android.next_picker_result = false
	overlays._ios_feature_override = 0
	overlays._android_feature_override = 1
	overlays._android_importer_override = mock_android
	overlays._open_file_dialog("import_any", PackedStringArray(["*.sav ; Save"]))
	if mock_android.picker_calls != 1 or overlays._file_dialog != null:
		failures.append("Android failing Anti-SAF picker must not fall back to FileDialog")
	if overlays._transfer_status == null or not overlays._transfer_status.text.contains("局域网扫码传档"):
		failures.append("Android failing picker must guide user to QR upload / Open-In")

	# 4. PlayOverlays LAN QR view + on_app_paused server shutdown.
	overlays._ios_feature_override = 0
	overlays._android_feature_override = 0
	overlays._lan_staging_root_override = work_dir.path_join("overlay_lan_staging")
	overlays.open_lan_qr_transfer()
	if not overlays.is_lan_upload_active():
		failures.append("open_lan_qr_transfer must start LanSaveUploadServer")
	overlays.on_app_paused()
	if overlays.is_lan_upload_active():
		failures.append("on_app_paused must stop LanSaveUploadServer immediately")

	# 5. Batch wizard requires player confirmation and emits import_batch_acknowledged on cancel.
	var acked := [""]
	overlays.import_batch_acknowledged.connect(func(bid: String) -> void: acked[0] = bid)
	var batch_file := work_dir.path_join("staged_save.json")
	_write_bytes(batch_file, "{\"schema\":\"lwsmf.save\",\"schema_version\":2}".to_utf8_buffer())
	overlays.open_save_transfer_for_batch({
		"schema_version": 1,
		"batch_id": "ui_batch_01",
		"source": "lan_http_upload",
		"timestamp_utc_ms": 1700000000000,
		"files": [{
			"staging_path": batch_file,
			"display_name": "save_01.json",
			"declared_mime": "application/json",
			"detected_magic": "json_text",
			"size_bytes": FileAccess.get_file_as_string(batch_file).length(),
			"sha256": "",
		}],
		"warnings": [],
	}, save_dir, null)
	if overlays.save_transfer_view() != "import_slot_pick":
		failures.append("single save batch must open import_slot_pick wizard (got %s)" % overlays.save_transfer_view())
	if FileAccess.file_exists(save_dir.path_join("save_01.json")):
		failures.append("opening batch wizard must NEVER overwrite save slots without user confirmation")
	overlays._cancel_pending_import()
	if acked[0] != "ui_batch_01":
		failures.append("cancelling pending import must emit import_batch_acknowledged('ui_batch_01'), got '%s'" % acked[0])

	overlays.close_save_transfer()
	overlays.queue_free()
	mock_android.free()


func _test_save_transfer_archive_zip_security(zip_dir: String, failures: Array[String]) -> void:
	DirAccess.make_dir_recursive_absolute(zip_dir)
	var save_dir := zip_dir.path_join("save_out")
	DirAccess.make_dir_recursive_absolute(save_dir)

	# 1. Real ZIP file containing Zip Slip path traversal entry.
	var slip_zip := zip_dir.path_join("zip_slip.zip")
	_write_single_entry_zip(slip_zip, "../evil.json", "{\"bad\":1}".to_utf8_buffer())
	var slip_res: Dictionary = SaveTransferArchive.inspect_save_zip(slip_zip, save_dir, null)
	if bool(slip_res.get("ok", true)):
		failures.append("SaveTransferArchive.inspect_save_zip must reject ../evil.json Zip Slip")
	if FileAccess.file_exists(zip_dir.path_join("evil.json")):
		failures.append("Zip Slip test wrote outside save_out")

	# 2. Zip Bomb: Central Directory claiming uncompressed entry > 32 MiB.
	var bomb_zip := zip_dir.path_join("zip_bomb.zip")
	var bomb_bytes := _build_crafted_cd_zip("save_01.json", 32, SaveTransferArchive.SAVE_ARCHIVE_MAX_ENTRY_BYTES + 4096)
	_write_bytes(bomb_zip, bomb_bytes)
	var bomb_res: Dictionary = SaveTransferArchive.inspect_save_zip(bomb_zip, save_dir, null)
	if bool(bomb_res.get("ok", true)):
		failures.append("SaveTransferArchive.inspect_save_zip must reject >32 MiB Zip Bomb entry")


func _test_zip_local_header_matches_central_directory(work_dir: String, failures: Array[String]) -> void:
	DirAccess.make_dir_recursive_absolute(work_dir)
	var path := work_dir.path_join("headers.zip")
	var name_bytes := "save_01.json".to_utf8_buffer()
	var valid := _build_stored_zip([{"name_bytes": name_bytes, "data": "{}".to_utf8_buffer()}])
	_write_bytes(path, valid)
	if not SaveTransferZipCodec.preflight_zip_central_directory(path).get("ok", false):
		failures.append("matching UTF-8 names and flags must pass ZIP preflight")
	var changed := valid.duplicate()
	changed[30] = "S".unicode_at(0)
	_write_bytes(path, changed)
	if SaveTransferZipCodec.preflight_zip_central_directory(path).get("ok", true):
		failures.append("ZIP preflight must compare raw local filename bytes even for case-only differences")
	for length: int in [name_bytes.size() - 1, 0xffff]:
		changed = valid.duplicate()
		changed.encode_u16(26, length)
		_write_bytes(path, changed)
		if SaveTransferZipCodec.preflight_zip_central_directory(path).get("ok", true):
			failures.append("ZIP preflight must reject inconsistent or out-of-bounds local name length %d" % length)
	var cd_offset := valid.decode_u32(valid.size() - 6)
	for flag: int in [0x0001, 0x0008, 0x0040, 0x0800, 0x2000]:
		for offset: int in [6, cd_offset + 8]:
			changed = valid.duplicate()
			changed.encode_u16(offset, 0x0800 ^ flag)
			_write_bytes(path, changed)
			if SaveTransferZipCodec.preflight_zip_central_directory(path).get("ok", true):
				failures.append("ZIP preflight must reject mismatched flag 0x%04x at offset %d" % [flag, offset])
		if flag in [0x0001, 0x0040, 0x2000]:
			changed = valid.duplicate()
			changed.encode_u16(6, 0x0800 | flag)
			changed.encode_u16(cd_offset + 8, 0x0800 | flag)
			_write_bytes(path, changed)
			if SaveTransferZipCodec.preflight_zip_central_directory(path).get("ok", true):
				failures.append("ZIP preflight must reject encryption flag 0x%04x even if both headers agree" % flag)


func _test_modal_touch_scroll_and_32_slot_limit(work_dir: String, failures: Array[String]) -> void:
	DirAccess.make_dir_recursive_absolute(work_dir)
	var save_dir := work_dir.path_join("saves")
	DirAccess.make_dir_recursive_absolute(save_dir)
	_write_bytes(save_dir.path_join("save_01.json"), "{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"vars\":[0]}".to_utf8_buffer())

	if _PlayOverlays.MAX_VISIBLE_SAVE_SLOTS != 32 or SaveTransferArchive.MAX_VISIBLE_SAVE_SLOTS != 32:
		failures.append("MAX_VISIBLE_SAVE_SLOTS must be 32 across PlayOverlays and SaveTransferArchive")

	# 1. PlayOverlays 32-slot pagination (4 pages x 8 slots) & >32 single-slot remapping.
	var overlays = _PlayOverlays.new()
	add_child(overlays)
	overlays.open_save_transfer(save_dir, null)
	overlays._open_import_slot_picker({"format_label": "Steam 版", "suggested_slot": 50})
	if overlays._transfer_selected_slot != 2:
		failures.append("single-file suggested_slot=50 with slot 01 occupied must remap to empty slot 2 (got %d)" % overlays._transfer_selected_slot)
	if overlays._transfer_slot_page_lbl == null or overlays._transfer_slot_page_lbl.text != "第 1 / 4 页（栏位 01 - 08）":
		failures.append("slot picker page 1 label mismatch: %s" % (overlays._transfer_slot_page_lbl.text if overlays._transfer_slot_page_lbl != null else "null"))
	overlays._set_import_slot_page(9)
	if overlays._transfer_slot_page != 3 or overlays._transfer_slot_page_lbl.text != "第 4 / 4 页（栏位 25 - 32）":
		failures.append("slot picker page must clamp to 0..3 with 25-32 on page 4 (page=%d lbl=%s)" % [
			overlays._transfer_slot_page, overlays._transfer_slot_page_lbl.text if overlays._transfer_slot_page_lbl != null else ""
		])
	if overlays._transfer_slot_next_btn == null or not overlays._transfer_slot_next_btn.disabled:
		failures.append("slot picker next button must be disabled on page 4")
	overlays._select_import_slot(50)
	if overlays._transfer_selected_slot != 32:
		failures.append("_select_import_slot(50) must clamp to 32 (got %d)" % overlays._transfer_selected_slot)

	# Full 1..32 occupied fallback still stays in 1..32.
	var full_cache: Dictionary = {}
	for s in range(1, 33):
		full_cache[s] = {"slot": s}
	var full_remap: Dictionary = _PlayOverlays._resolve_suggested_import_slot(50, full_cache)
	if int(full_remap.get("slot", 0)) < 1 or int(full_remap.get("slot", 0)) > 32:
		failures.append("full 1..32 fallback must stay in 1..32 (got %s)" % str(full_remap))

	# 2. Native touch drag scrolling in modal ScrollContainer without firing button release.
	overlays._set_import_slot_page(0)
	await get_tree().process_frame
	await get_tree().process_frame
	var slot_scroll: ScrollContainer = overlays._transfer_slot_scroll
	if slot_scroll == null or overlays._transfer_slot_list_box == null or overlays._transfer_slot_list_box.get_child_count() != 8:
		failures.append("slot picker must expose 8 buttons per page inside _transfer_slot_scroll")
	else:
		var scroll_rect: Rect2 = slot_scroll.get_global_rect()
		var touch_pos: Vector2 = scroll_rect.get_center()
		var initial_v: int = slot_scroll.scroll_vertical
		var selected_before: int = overlays._transfer_selected_slot
		var btn0 := overlays._transfer_slot_list_box.get_child(0) as Button
		if btn0 != null:
			btn0.grab_focus()

		var t_down := InputEventScreenTouch.new()
		t_down.index = 0
		t_down.pressed = true
		t_down.position = touch_pos
		overlays._input(t_down)

		var t_drag := InputEventScreenDrag.new()
		t_drag.index = 0
		t_drag.position = touch_pos + Vector2(0.0, -48.0)
		overlays._input(t_drag)

		if btn0 != null and btn0.has_focus():
			failures.append("drag scroll activation must clear child Button focus to prevent stuck highlight")
		if slot_scroll.scroll_vertical <= initial_v:
			failures.append("InputEventScreenDrag inside _transfer_slot_scroll must advance scroll_vertical (before=%d after=%d rect=%s)" % [
				initial_v, slot_scroll.scroll_vertical, str(scroll_rect)
			])

		var t_up := InputEventScreenTouch.new()
		t_up.index = 0
		t_up.pressed = false
		t_up.position = t_drag.position
		var release_consumed: bool = overlays._handle_modal_touch_scroll(t_up)
		if not release_consumed:
			failures.append("drag release must be consumed to prevent accidental Button.pressed")
		if overlays._transfer_selected_slot != selected_before:
			failures.append("touch drag must not change selected slot")

		# Light tap (<12 px) must NOT consume release, and slot button click still selects slot.
		var tap_down := InputEventScreenTouch.new()
		tap_down.index = 0
		tap_down.pressed = true
		tap_down.position = touch_pos
		overlays._input(tap_down)
		var tap_up := InputEventScreenTouch.new()
		tap_up.index = 0
		tap_up.pressed = false
		tap_up.position = touch_pos + Vector2(0.0, 4.0)
		if overlays._handle_modal_touch_scroll(tap_up):
			failures.append("light tap without drag must not consume release event")
		var btn3 := overlays._transfer_slot_list_box.get_child(2) as Button
		if btn3 != null:
			btn3.pressed.emit()
		if overlays._transfer_selected_slot != 3:
			failures.append("tapping slot 03 button must still select slot 3 (got %d)" % overlays._transfer_selected_slot)

	# 3. SaveTransferArchive rejects >32 target slot and skips >32 entries in batch ZIPs.
	var valid_single := work_dir.path_join("SaveData50.sav")
	_write_bytes(valid_single, _make_synthetic_wolf_sav(64))
	var rej_33: Dictionary = SaveTransferArchive.apply_single_import_to_slot({"source_kind": "file", "format_id": "steam.wolf"}, valid_single, 33, save_dir, null)
	if bool(rej_33.get("ok", true)) or not str(rej_33.get("error", "")).contains("1..32"):
		failures.append("apply_single_import_to_slot must reject target_slot > 32: %s" % str(rej_33))

	var mixed_zip := work_dir.path_join("mixed_over32.zip")
	var zp := ZIPPacker.new()
	if zp.open(mixed_zip) == OK:
		zp.start_file("save_02.json")
		zp.write_file("{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"vars\":[0]}".to_utf8_buffer())
		zp.close_file()
		zp.start_file("save_50.json")
		zp.write_file("{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"vars\":[0]}".to_utf8_buffer())
		zp.close_file()
		zp.start_file("save50.jpg")
		zp.write_file(PackedByteArray([0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0xFF, 0xD9]))
		zp.close_file()
		zp.close()
	var insp_mix: Dictionary = SaveTransferArchive.inspect_save_zip(mixed_zip, save_dir, null)
	var mix_issues: Array = insp_mix.get("issues", [])
	var mix_slots: Array = insp_mix.get("slots", [])
	if not bool(insp_mix.get("ok", false)) or mix_slots != [2]:
		failures.append("inspect_save_zip must keep 1..32 slots and skip >32 slots (got %s)" % str(insp_mix))
	var saw_skip_msg := false
	for msg in mix_issues:
		if str(msg).contains("已跳过超出 32 槽显示上限的存档 save_50"):
			saw_skip_msg = true
	if not saw_skip_msg:
		failures.append("inspect_save_zip must emit Chinese skip issue for save_50 (issues=%s)" % str(mix_issues))
	var apply_mix: Dictionary = SaveTransferArchive.apply_save_zip(mixed_zip, save_dir, work_dir.path_join("bak"), null)
	if not bool(apply_mix.get("ok", false)) or not FileAccess.file_exists(save_dir.path_join("save_02.json")) \
			or FileAccess.file_exists(save_dir.path_join("save_50.json")) or FileAccess.file_exists(save_dir.path_join("save50.jpg")):
		failures.append("apply_save_zip must write save_02.json and never write save_50.json/save50.jpg (res=%s)" % str(apply_mix))

	var only_50_zip := work_dir.path_join("only_50.zip")
	_write_single_entry_zip(only_50_zip, "save_50.json", "{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"vars\":[0]}".to_utf8_buffer())
	var only_50_res: Dictionary = SaveTransferArchive.inspect_save_zip(only_50_zip, save_dir, null)
	if bool(only_50_res.get("ok", true)) or not str(only_50_res.get("error", "")).contains("已跳过超出 32 槽显示上限的存档 save_50"):
		failures.append("inspect_save_zip on >32-only ZIP must fail cleanly with Chinese skip message (got %s)" % str(only_50_res))

	# 4. Multi-file batch skips >32 slots and preserves global.rpgsave sibling metadata.
	var batch_s03 := work_dir.path_join("save_03.json")
	var batch_s50 := work_dir.path_join("save_50.json")
	var batch_global := work_dir.path_join("global.rpgsave")
	_write_bytes(batch_s03, "{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"vars\":[0]}".to_utf8_buffer())
	_write_bytes(batch_s50, "{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"vars\":[0]}".to_utf8_buffer())
	_write_bytes(batch_global, "N4IgLgngDgpiBcIYA0ICCAaKBGAXBA".to_utf8_buffer())
	var multi_res: Dictionary = overlays._inspect_multi_batch_files([
		{"staging_path": batch_global, "display_name": "global.rpgsave"},
		{"staging_path": batch_s03, "display_name": "save_03.json"},
		{"staging_path": batch_s50, "display_name": "save_50.json"},
	], [])
	if not bool(multi_res.get("ok", false)) or (multi_res["info"].get("slots", []) as Array) != [3]:
		failures.append("_inspect_multi_batch_files must accept global.rpgsave + save_03 while skipping save_50 (got %s)" % str(multi_res))

	overlays.close_save_transfer()
	if overlays._touch_scroll_target != null or overlays._touch_scroll_finger != -1 or overlays._touch_scroll_dragging:
		failures.append("close_save_transfer must reset touch scroll state")
	overlays.queue_free()


func _test_track_b_lan_export_and_review_fixes(work_dir: String, failures: Array[String]) -> void:
	DirAccess.make_dir_recursive_absolute(work_dir)
	var save_dir := work_dir.path_join("saves")
	DirAccess.make_dir_recursive_absolute(save_dir)
	_write_bytes(save_dir.path_join("save_01.json"), "{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"vars\":[0]}".to_utf8_buffer())

	# 1. Batch import combines ALL >32 skip notices instead of stopping at the first.
	var multi_over_zip := work_dir.path_join("multi_over32.zip")
	var zp := ZIPPacker.new()
	if zp.open(multi_over_zip) == OK:
		zp.start_file("save_02.json")
		zp.write_file("{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"vars\":[0]}".to_utf8_buffer())
		zp.close_file()
		zp.start_file("save_03.json")
		zp.write_file("{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"vars\":[0]}".to_utf8_buffer())
		zp.close_file()
		zp.start_file("save_50.json")
		zp.write_file("{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"vars\":[0]}".to_utf8_buffer())
		zp.close_file()
		zp.start_file("save_60.json")
		zp.write_file("{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"vars\":[0]}".to_utf8_buffer())
		zp.close_file()
		zp.close()
	var overlays = _PlayOverlays.new()
	add_child(overlays)
	overlays.open_save_transfer(save_dir, null)
	overlays._on_transfer_file_selected(multi_over_zip)
	if overlays.save_transfer_view() != "import_batch_confirm":
		failures.append("multi_over32.zip must open import_batch_confirm")
	else:
		overlays._confirm_batch_import()
		var st_txt: String = overlays._transfer_status.text if overlays._transfer_status != null else ""
		if not st_txt.contains("save_50") or not st_txt.contains("save_60"):
			failures.append("batch import status must combine all skipped >32 notices (got: %s)" % st_txt)

	# 2. Android & iOS LAN QR external IP candidate injection, labels, monitor lifecycle, and EACCES.
	var mock_srv := MockLanServer.new()
	var mock_android := MockAndroidImporter.new()
	mock_android.lan_ipv4_json = "[\"192.168.50.8\"]"
	mock_srv.next_start_result = {
		"ok": true,
		"has_lan_ip": true,
		"url": "http://192.168.50.8:18080/?token=and1",
		"all_urls": ["http://192.168.50.8:18080/?token=and1"],
		"error": "",
		"error_code": "",
		"lan_source": "native",
	}
	overlays._lan_server = mock_srv
	overlays._ios_feature_override = 0
	overlays._android_feature_override = 1
	overlays._android_importer_override = mock_android
	overlays.open_lan_qr_transfer()
	if mock_android.lan_monitor_starts != 1:
		failures.append("Android LAN QR must call start_lan_ip_monitor() once (got %d)" % mock_android.lan_monitor_starts)
	if mock_srv.last_external_candidates != "[\"192.168.50.8\"]":
		failures.append("Android LAN QR must inject get_lan_ipv4_list() JSON (got %s)" % mock_srv.last_external_candidates)
	if overlays._lan_guide_label == null or not overlays._lan_guide_label.text.contains("系统相机") or not overlays._lan_guide_label.text.contains("VPN"):
		failures.append("LAN guide label must include system camera / Safari / VPN bypass guidance")
	overlays.on_app_paused()
	if mock_android.lan_monitor_stops < 1:
		failures.append("on_app_paused must call stop_lan_ip_monitor() on Android")

	# EACCES error code surfaces explicit INTERNET permission diagnostic and stops monitor.
	var stops_before_eacces := mock_android.lan_monitor_stops
	mock_srv.next_start_result = {
		"ok": false,
		"has_lan_ip": false,
		"url": "",
		"all_urls": [],
		"error": "SocketException EACCES",
		"error_code": "EACCES",
		"lan_source": "",
	}
	overlays._start_lan_qr_session()
	if overlays.is_lan_upload_active() or mock_android.lan_monitor_stops <= stops_before_eacces:
		failures.append("failed StartServer with EACCES must stop monitor and leave server inactive")
	if overlays._transfer_status == null or not overlays._transfer_status.text.contains("EACCES") or not overlays._transfer_status.text.contains("INTERNET"):
		failures.append("EACCES start failure must surface INTERNET permission diagnostic (got %s)" % (overlays._transfer_status.text if overlays._transfer_status != null else ""))

	# iOS TN3179 trigger + classified Wi-Fi / Hotspot labels.
	var mock_ios := MockIosLanBridge.new()
	mock_ios.classified_json = "{\"wifi\":\"192.168.1.88\",\"hotspot\":\"172.20.10.1\"}"
	mock_srv.next_start_result = {
		"ok": true,
		"has_lan_ip": true,
		"url": "http://192.168.1.88:18080/?token=ios1",
		"all_urls": [
			"http://192.168.1.88:18080/?token=ios1",
			"http://172.20.10.1:18080/?token=ios1",
		],
		"error": "",
		"error_code": "",
		"lan_source": "wifi",
	}
	overlays._android_feature_override = 0
	overlays._ios_feature_override = 1
	overlays._ios_lan_bridge_override = mock_ios
	overlays._start_lan_qr_session()
	if mock_ios.privacy_alert_calls != 1:
		failures.append("iOS LAN QR must call TriggerLocalNetworkPrivacyAlert() once (got %d)" % mock_ios.privacy_alert_calls)
	if mock_srv.last_external_candidates != mock_ios.classified_json:
		failures.append("iOS LAN QR must inject classified LAN IPs JSON (got %s)" % mock_srv.last_external_candidates)
	if overlays._lan_url_label == null or not overlays._lan_url_label.text.contains("（Wi-Fi）"):
		failures.append("iOS primary Wi-Fi URL must be labeled （Wi-Fi） (got %s)" % (overlays._lan_url_label.text if overlays._lan_url_label != null else ""))
	overlays._cycle_lan_url()
	if not overlays._lan_url_label.text.contains("（个人热点）"):
		failures.append("iOS secondary hotspot URL must be labeled （个人热点） (got %s)" % overlays._lan_url_label.text)
	overlays.stop_lan_upload_server()
	overlays._ios_lan_bridge_override = null

	# 3. Android Export Step 2 dual-track UI (plugin present vs plugin absent) + pre-warmed LAN monitor & re-entry guard.
	overlays._ios_feature_override = 0
	overlays._android_feature_override = 1
	overlays._android_importer_override = mock_android
	var prewarm_starts_before: int = mock_android.lan_monitor_starts
	var prewarm_stops_before: int = mock_android.lan_monitor_stops
	overlays.open_save_transfer(save_dir, null)
	if mock_android.lan_monitor_starts != prewarm_starts_before + 1:
		failures.append("open_save_transfer on Android must pre-start LAN IP monitor (before=%d after=%d)" % [prewarm_starts_before, mock_android.lan_monitor_starts])
	overlays.open_lan_qr_transfer()
	if mock_android.lan_monitor_starts != prewarm_starts_before + 1 or mock_android.lan_monitor_stops != prewarm_stops_before:
		failures.append("open_lan_qr_transfer after open_save_transfer must reuse pre-warmed LAN monitor without restarting it")
	overlays.close_save_transfer()
	if mock_android.lan_monitor_stops != prewarm_stops_before + 1:
		failures.append("close_save_transfer must stop pre-warmed Android LAN IP monitor")

	overlays.open_save_transfer(save_dir, null)
	overlays.on_app_paused()
	if mock_android.lan_monitor_stops != prewarm_stops_before + 2:
		failures.append("on_app_paused must stop pre-warmed Android LAN IP monitor even when LAN QR view is not active")
	overlays.close_save_transfer()

	overlays.open_save_transfer(save_dir, null)
	overlays._open_export_step2("single", 1)
	overlays._on_export_format_chosen("native.json")
	if overlays._transfer_android_export_box == null or not overlays._transfer_android_export_box.visible:
		failures.append("Android _on_export_format_chosen must show dual-track destination options")
	if overlays._transfer_android_share_btn == null or not overlays._transfer_android_share_btn.visible \
			or overlays._transfer_android_share_btn.text != "系统分享（微信 / QQ / 其他应用）":
		failures.append("Android share button must be visible with pure Chinese label")
	if overlays._transfer_android_local_btn == null or not overlays._transfer_android_local_btn.visible \
			or overlays._transfer_android_local_btn.text != "保存到手机目录":
		failures.append("Android local save button must be visible with pure Chinese label")

	overlays._execute_android_sharesheet_export()
	if mock_android.share_calls.size() != 1 or not bool(mock_android.share_calls[0].get("existed", false)):
		failures.append("Android sharesheet export must generate temp file and call export_via_sharesheet (got %s)" % str(mock_android.share_calls))
	var share_temp_dir := str(overlays._android_export_temp_dir)
	# Concurrent re-entry attempts while export is in flight must be rejected without deleting temp source.
	overlays._execute_android_sharesheet_export()
	overlays._execute_android_local_export()
	if mock_android.share_calls.size() != 1 or not mock_android.local_export_calls.is_empty():
		failures.append("in-flight Android export must block concurrent share/local clicks (share=%d local=%d)" % [mock_android.share_calls.size(), mock_android.local_export_calls.size()])
	if not DirAccess.dir_exists_absolute(share_temp_dir):
		failures.append("blocked concurrent export click must never delete active temp directory")
	if not str(overlays._transfer_status.text).contains("正在导出存档"):
		failures.append("blocked concurrent export click must surface busy status (got %s)" % str(overlays._transfer_status.text))

	mock_android.save_exported.emit("已分享")
	await get_tree().process_frame
	if not overlays._android_export_temp_dir.is_empty() or DirAccess.dir_exists_absolute(share_temp_dir):
		failures.append("save_exported signal must clean up temporary Android export directory")
	if overlays.save_transfer_view() != "main" or not overlays._transfer_status.text.contains("已分享"):
		failures.append("save_exported signal must return to main view and display detail")

	# Synchronous failure must clear in-flight guard so subsequent exports proceed.
	mock_android.next_share_result = false
	overlays._open_export_step2("single", 1)
	overlays._on_export_format_chosen("native.json")
	overlays._execute_android_sharesheet_export()
	if bool(overlays._android_export_in_flight):
		failures.append("failed export_via_sharesheet must reset _android_export_in_flight to false")
	mock_android.next_share_result = true

	overlays._open_export_step2("all", 1)
	overlays._on_export_format_chosen("native.json")
	overlays._execute_android_local_export()
	if mock_android.local_export_calls.size() != 1 or not bool(mock_android.local_export_calls[0].get("existed", false)):
		failures.append("Android local export must generate temp file and call export_to_local_storage")
	var local_temp_dir := str(overlays._android_export_temp_dir)
	mock_android.save_export_failed.emit("用户取消保存")
	await get_tree().process_frame
	if not overlays._android_export_temp_dir.is_empty() or DirAccess.dir_exists_absolute(local_temp_dir):
		failures.append("save_export_failed signal must clean up temporary Android export directory")
	if not overlays._transfer_status.text.contains("用户取消保存"):
		failures.append("save_export_failed signal must surface failure reason (got %s)" % overlays._transfer_status.text)

	# Closing modal mid-flight defers temp cleanup until async signal completes without reopening modal.
	overlays._open_export_step2("single", 1)
	overlays._on_export_format_chosen("native.json")
	overlays._execute_android_sharesheet_export()
	var midflight_dir := str(overlays._android_export_temp_dir)
	overlays.close_save_transfer()
	if bool(overlays._android_export_in_flight) or not DirAccess.dir_exists_absolute(midflight_dir):
		failures.append("closing modal mid-flight must reset busy flag and preserve temp dir until native copy finishes")
	mock_android.save_exported.emit("后台完成")
	await get_tree().process_frame
	if DirAccess.dir_exists_absolute(midflight_dir) or overlays.save_transfer_open():
		failures.append("late save_exported after modal close must clean retired temp dir without reopening modal")
	overlays.open_save_transfer(save_dir, null)

	# Plugin absent (zero-Gradle fast track): hides sharesheet button and falls back cleanly.
	overlays._android_importer_override = null
	overlays._native_file_dialog_override = 0
	overlays._open_export_step2("single", 1)
	overlays._on_export_format_chosen("native.json")
	if overlays._transfer_android_share_btn.visible:
		failures.append("when LwsmfAndroidImporter is absent, sharesheet button must be hidden")
	if overlays._transfer_android_fallback_hint == null or not overlays._transfer_android_fallback_hint.visible:
		failures.append("when LwsmfAndroidImporter is absent, fallback hint must be visible")
	var export_file_fallback: String = ProjectSettings.globalize_path("user://exports").path_join(overlays._pending_android_export_name)
	if FileAccess.file_exists(export_file_fallback):
		DirAccess.remove_absolute(export_file_fallback)
	overlays._execute_android_local_export()
	if not FileAccess.file_exists(export_file_fallback):
		failures.append("Android local export fallback without native dialog must write to user://exports cleanly")
	else:
		DirAccess.remove_absolute(export_file_fallback)
	overlays._native_file_dialog_override = -1

	overlays._lan_server = null
	overlays.close_save_transfer()
	overlays.queue_free()
	mock_srv.free()
	mock_ios.free()

	# 4. Android JNISingleton / plugin guard helpers on PlayOverlays & GameRoot.
	var incomplete_imp := MockIncompleteAndroidImporter.new()
	if _PlayOverlays._is_jni_singleton(null) or _PlayOverlays._is_jni_singleton(incomplete_imp):
		failures.append("PlayOverlays._is_jni_singleton must be false for null and plain Object")
	if _GameRoot._is_jni_singleton(null) or _GameRoot._is_jni_singleton(incomplete_imp):
		failures.append("GameRoot._is_jni_singleton must be false for null and plain Object")
	if _PlayOverlays._android_plugin_can_call(null, "launch_smart_file_picker") \
			or _PlayOverlays._android_plugin_can_call(incomplete_imp, "export_via_sharesheet") \
			or _PlayOverlays._android_plugin_can_connect(null, "save_exported") \
			or _PlayOverlays._android_plugin_can_connect(incomplete_imp, "save_exported"):
		failures.append("PlayOverlays Android plugin guards must reject null and incomplete mock objects")
	if _GameRoot._android_plugin_can_call(null, "poll_pending_batches") \
			or _GameRoot._android_plugin_can_call(incomplete_imp, "ack_batch") \
			or _GameRoot._android_plugin_can_connect(null, "import_batch_ready") \
			or _GameRoot._android_plugin_can_connect(incomplete_imp, "import_batch_ready"):
		failures.append("GameRoot Android plugin guards must reject null and incomplete mock objects")
	for m_name: String in ["launch_smart_file_picker", "start_lan_ip_monitor", "stop_lan_ip_monitor", "get_lan_ipv4_list", "export_via_sharesheet", "export_to_local_storage"]:
		if not _PlayOverlays._android_plugin_can_call(mock_android, m_name):
			failures.append("PlayOverlays._android_plugin_can_call must allow complete mock method %s" % m_name)
	for s_name: String in ["save_exported", "save_export_failed"]:
		if not _PlayOverlays._android_plugin_can_connect(mock_android, s_name):
			failures.append("PlayOverlays._android_plugin_can_connect must allow complete mock signal %s" % s_name)
	for gm_name: String in ["poll_pending_batches", "ack_batch"]:
		if not _GameRoot._android_plugin_can_call(mock_android, gm_name):
			failures.append("GameRoot._android_plugin_can_call must allow complete mock method %s" % gm_name)
	if not _GameRoot._android_plugin_can_connect(mock_android, "import_batch_ready"):
		failures.append("GameRoot._android_plugin_can_connect must allow complete mock signal import_batch_ready")
	incomplete_imp.free()

	# 5. Fault close button hidden on iOS, close_non_fault_modals emits save_transfer_closed & resets export state,
	# touch re-entry resets lost finger drag, file dialog callback ignores closed modal, and safe-area poll routes to host.
	var modal_ov = _PlayOverlays.new()
	add_child(modal_ov)
	modal_ov._ios_feature_override = 1
	modal_ov.show_fault_modal("ios test", false)
	if modal_ov._fault_close_button == null or modal_ov._fault_close_button.visible or not modal_ov._fault_close_button.disabled:
		failures.append("PlayOverlays iOS fault modal must hide and disable close button")
	modal_ov._fault_close_button.pressed.emit()
	if not modal_ov.fault_modal_visible():
		failures.append("iOS fault close button press must not hide fault modal")
	modal_ov._ios_feature_override = 0
	modal_ov.show_fault_modal("desktop test", false)
	if modal_ov._fault_close_button.visible == false or modal_ov._fault_close_button.disabled:
		failures.append("desktop fault modal must restore close button visibility")
	modal_ov.hide_fault_modal()

	# B7: FaultModal top z-index + forced close of non-fault modals + mutual-exclusion open_* + cancel dedup timestamp.
	var modal_ov2 = _PlayOverlays.new()
	add_child(modal_ov2)
	modal_ov2.open_backlog()
	modal_ov2.show_fault_modal("combo", true)
	if modal_ov2.backlog_open():
		failures.append("show_fault_modal must forcibly close non-fault modals")
	if modal_ov2._fault_root == null or modal_ov2._fault_root.z_index != 200 or not modal_ov2._fault_root.visible:
		failures.append("FaultModal must render at z_index 200 above every business modal")
	modal_ov2.hide_fault_modal()
	modal_ov2.open_backlog()
	modal_ov2.open_drawer()
	if modal_ov2.backlog_open() or not modal_ov2.drawer_open():
		failures.append("regular open_* modals must mutually close conflicting overlays")
	modal_ov2.close_drawer()
	var mock_router := InputRouter.new()
	mock_router.clock_msec_override = 4242
	add_child(mock_router)
	modal_ov2.open_backlog()
	var cancel_jb := InputEventJoypadButton.new()
	cancel_jb.device = 0
	cancel_jb.button_index = JOY_BUTTON_B
	cancel_jb.pressed = true
	modal_ov2._input(cancel_jb)
	if mock_router._last_joy_cancel_ms != 4242:
		failures.append("PlayOverlaysTransfer._input cancel must record joy cancel timestamp on host router (got %d)" % mock_router._last_joy_cancel_ms)
	if modal_ov2.backlog_open():
		failures.append("gamepad cancel consumed by modal must close the modal")
	remove_child(mock_router)
	mock_router.free()
	modal_ov2._ensure_transfer_context()
	modal_ov2._mods_open = true
	modal_ov2._ios_picker_mode = "import"
	modal_ov2._on_mod_lan_import_pressed()
	if not modal_ov2._mods_open or modal_ov2.save_transfer_open():
		failures.append("mod lane import must reject busy iOS picker before closing Mod Manager")
	modal_ov2._ios_picker_mode = ""
	modal_ov2.close_mod_manager()
	remove_child(modal_ov2)
	modal_ov2.free()

	# close_non_fault_modals emits save_transfer_closed when transfer was open and clears GameRoot _active_import_batch_id.
	var transfer_closed_cnt: Array[int] = [0]
	modal_ov.save_transfer_closed.connect(func() -> void: transfer_closed_cnt[0] += 1)
	modal_ov._android_feature_override = 1
	modal_ov._android_importer_override = mock_android
	modal_ov.open_save_transfer(save_dir, null)
	modal_ov._open_export_step2("single", 1)
	modal_ov._on_export_format_chosen("native.json")
	modal_ov._execute_android_sharesheet_export()
	var retired_check_dir := str(modal_ov._android_export_temp_dir)
	modal_ov.close_non_fault_modals()
	if transfer_closed_cnt[0] != 1 or modal_ov.save_transfer_open() or bool(modal_ov._android_export_in_flight):
		failures.append("close_non_fault_modals must close open transfer, emit save_transfer_closed once, and reset _android_export_in_flight")
	if not DirAccess.dir_exists_absolute(retired_check_dir):
		failures.append("close_non_fault_modals during in-flight export must retire rather than synchronously delete temp dir")
	modal_ov.close_non_fault_modals()
	if transfer_closed_cnt[0] != 1:
		failures.append("close_non_fault_modals when transfer is already closed must not re-emit save_transfer_closed")
	mock_android.save_exported.emit("cleaned")
	await get_tree().process_frame
	if DirAccess.dir_exists_absolute(retired_check_dir):
		failures.append("late save_exported after close_non_fault_modals must remove retired temp dir")

	# Stale native file dialog callback ignored when transfer modal is closed.
	modal_ov._pending_import_path = ""
	modal_ov._on_native_file_dialog_result(true, PackedStringArray([multi_over_zip]), 0)
	if not str(modal_ov._pending_import_path).is_empty() or modal_ov.save_transfer_view() != "main":
		failures.append("_on_native_file_dialog_result must ignore callbacks after modal closes")

	# Touch scroll re-entry self-healing when prior release event for same finger index was lost.
	modal_ov.open_save_transfer(save_dir, null)
	modal_ov._open_import_slot_picker({"format_label": "Steam 版", "suggested_slot": 1})
	await get_tree().process_frame
	await get_tree().process_frame
	var m_scroll: ScrollContainer = modal_ov._transfer_slot_scroll
	var m_pos: Vector2 = m_scroll.get_global_rect().get_center()
	var down1 := InputEventScreenTouch.new()
	down1.index = 0
	down1.pressed = true
	down1.position = m_pos
	modal_ov._input(down1)
	var drag1 := InputEventScreenDrag.new()
	drag1.index = 0
	drag1.position = m_pos + Vector2(0.0, -30.0)
	modal_ov._input(drag1)
	if not bool(modal_ov._touch_scroll_dragging):
		failures.append("touch scroll test setup must enter dragging state")
	var down2 := InputEventScreenTouch.new()
	down2.index = 0
	down2.pressed = true
	down2.position = m_pos
	modal_ov._input(down2)
	if bool(modal_ov._touch_scroll_dragging) or int(modal_ov._touch_scroll_finger) != 0:
		failures.append("re-entering touch press with same finger index must reset stale drag and recapture finger")
	modal_ov.close_save_transfer()
	modal_ov.queue_free()

	# Safe area poll routes to host._apply_safe_area() on non-headless (OpenGL3) frames.
	var prefs := DisplayAndHotkeyPrefs.new()
	if not DisplayAndHotkeyPrefs.is_headless():
		var sa_host := MockSafeAreaHost.new()
		add_child(sa_host)
		prefs.last_safe_area = Rect2i(-1, -1, 1, 1)
		prefs.poll_safe_area_and_title_fps(0.6, sa_host, null)
		if sa_host.apply_calls != 1:
			failures.append("poll_safe_area_and_title_fps must route safe-area changes to host._apply_safe_area()")
		sa_host.queue_free()

	mock_android.free()


func _test_mobile_display_refresh(failures: Array[String]) -> void:
	var host := MobileDisplayHost.new()
	add_child(host)
	var prefs := host._prefs
	var plugin := AndroidRateProbe.new()
	prefs.platform_kind_override = "android"
	prefs.android_plugin_override = plugin
	prefs.screen_refresh_rate_override_hz = 60.0
	prefs.update_refresh_rate_cache()
	prefs.update_refresh_rate_cache()
	if plugin.calls != 1 or prefs._last_refresh_hz != 120.0:
		failures.append("Android active-rate sampling must reuse the supported modes from startup")
	plugin.calls = 0
	plugin.rates = PackedFloat32Array([90.0, 60.0])
	prefs.screen_refresh_rate_override_hz = 90.0
	prefs.last_safe_area = Rect2i(-1, -1, 1, 1)
	for tick in 12:
		prefs.poll_safe_area_and_title_fps(1.0, host, null)
	if plugin.calls != 0 or host.safe_area_calls != 0 or host.tier_calls != 0 \
			or prefs._last_active_refresh_hz != 60.0 or prefs._last_screen_id != -1:
		failures.append("mobile polling must leave the screen, safe area and refresh rates untouched")
	host._on_window_size_changed()
	host.notification(NOTIFICATION_WM_SIZE_CHANGED)
	await get_tree().process_frame
	if host.safe_area_calls != 1 or host.tier_calls != 1 or plugin.calls != 1 \
			or prefs._last_active_refresh_hz != 90.0 or prefs._last_refresh_hz != 90.0:
		failures.append("paired mobile resize events must refresh safe area and display modes once")
	prefs.screen_refresh_rate_override_hz = 60.0
	host.notification(NOTIFICATION_WM_SIZE_CHANGED)
	await get_tree().process_frame
	if host.safe_area_calls != 2 or host.tier_calls != 2 or prefs._last_active_refresh_hz != 60.0:
		failures.append("a standalone mobile size notification must refresh safe area and pacing")

	var previous_cap := Engine.max_fps
	plugin.rates = PackedFloat32Array([120.0, 60.0])
	prefs.query_supported_refresh_rates()
	prefs.screen_refresh_rate_override_hz = 120.0
	prefs.set_preferred_target_fps(60)
	prefs.apply_performance_tier()
	prefs.apply_performance_tier()
	if plugin.targets != [60] or prefs._android_pending_fps != 60 or prefs._last_android_applied_fps != -1 \
			or Engine.max_fps != 60 or prefs.active_pacing_policy().engine_max_fps != 60:
		failures.append("a queued Android 60 fps request at 120 Hz must retain the cap and avoid duplicate requests")
	if plugin.display_refresh_changed.get_connections().size() != 1 or plugin.frame_rate_sync_completed.get_connections().size() != 1:
		failures.append("mobile startup, resize and repeated tier selection must bind each Android signal exactly once")
	plugin.frame_rate_sync_completed.emit(90, true, 60.0)
	if prefs._android_pending_fps != 60 or prefs._last_active_refresh_hz != 120.0 or Engine.max_fps != 60:
		failures.append("a completion for another target must leave the pending Android request intact")
	plugin.frame_rate_sync_completed.emit(60, true, 120.0)
	prefs.apply_performance_tier()
	if plugin.targets != [60] or prefs._android_pending_fps != -1 or Engine.max_fps != 60:
		failures.append("successful Android calls with an unchanged 120 Hz display must keep the 60 fps cap")
	prefs.apply_performance_tier(true, true)
	plugin.frame_rate_sync_completed.emit(60, true, 60.0)
	if prefs._last_android_applied_fps != 60 or prefs._last_active_refresh_hz != 60.0 \
			or Engine.max_fps != 0 or not prefs.uses_managed_frame_pacing():
		failures.append("confirmed 60 Hz must let VSync pace the Android 60 fps tier on its own")
	prefs.apply_performance_tier()
	if prefs.active_refresh_rate_hz() != 60.0 or Engine.max_fps != 0:
		failures.append("reapplying a tier must not replace a native 60 Hz observation with stale screen data")

	var mode_reads := plugin.calls
	prefs.screen_refresh_rate_override_hz = 60.0
	plugin.display_refresh_changed.emit(120.0)
	if prefs._last_active_refresh_hz != 120.0 or Engine.max_fps != 60 or prefs.uses_managed_frame_pacing():
		failures.append("LTPO returning to 120 Hz without a resize must restore the 60 fps cap")
	prefs.apply_performance_tier()
	if prefs.active_refresh_rate_hz() != 120.0 or Engine.max_fps != 60:
		failures.append("stale screen data must not undo an LTPO increase on a repeated tier application")
	plugin.display_refresh_changed.emit(60.0)
	for tick in 12:
		prefs.poll_safe_area_and_title_fps(1.0, host, null)
	if prefs._last_active_refresh_hz != 60.0 or Engine.max_fps != 0 or not prefs.uses_managed_frame_pacing() \
			or prefs.max_supported_refresh_rate_hz() != 120.0 or plugin.calls != mode_reads or plugin.targets != [60, 60] \
			or host.tier_calls != 2 or host.safe_area_calls != 2:
		failures.append("LTPO returning to 60 Hz must release the cap without polling modes, reapplying the tier or resizing")
	host._idle_throttle_active = true
	Engine.max_fps = 15
	plugin.display_refresh_changed.emit(120.0)
	if Engine.max_fps != 15 or prefs._last_active_refresh_hz != 120.0:
		failures.append("Android refresh events must respect idle throttling while tracking the current Hz")
	host._idle_throttle_active = false
	prefs.apply_performance_tier(true, true)
	plugin.frame_rate_sync_completed.emit(60, false, 120.0)
	if prefs._last_android_applied_fps != -1 or prefs._android_pending_fps != -1 or Engine.max_fps != 60:
		failures.append("an asynchronous Android failure must leave retry open and keep the cap")
	prefs.apply_performance_tier()
	if plugin.targets != [60, 60, 60, 60]:
		failures.append("the next explicit tier application must retry a failed Android sync")

	var report := host.build_diagnostics_report()
	if DisplayAndHotkeyPrefs.is_headless():
		if not report.contains("renderer=headless driver=headless"):
			failures.append("headless diagnostics must distinguish both runtime fields from configured renderer settings")
	else:
		var renderer := RenderingServer.get_current_rendering_method()
		var driver := RenderingServer.get_current_rendering_driver_name()
		if not report.contains("renderer=%s driver=%s " % [
				renderer if not renderer.is_empty() else "unavailable",
				driver if not driver.is_empty() else "unavailable"]):
			failures.append("diagnostics must identify the runtime rendering method and driver reported by RenderingServer")
	host.free()
	plugin.frame_rate_sync_completed.emit(60, true, 60.0)
	if Engine.max_fps != 60:
		failures.append("late Android completions must not change pacing after the host is freed")
	Engine.max_fps = previous_cap


func _make_synthetic_wolf_sav(size_bytes: int) -> PackedByteArray:
	var buf := PackedByteArray()
	buf.resize(maxi(size_bytes, 32))
	buf.fill(0)
	buf[0] = 0x11
	buf[3] = 0x22
	buf[9] = 0x33
	var start_byte := 0x19
	for seed_b: int in [int(buf[0]), int(buf[3]), int(buf[9])]:
		var state: int = (seed_b * 214013 + 2531011) & 0xFFFFFFFF
		var rnd: int = (state >> 16) & 0x7FFF
		start_byte ^= (rnd >> 12) & 0xFF
	buf[0x14] = start_byte
	return buf


func _make_valid_zip_bytes(tmp_path: String, entry_name: String, content: PackedByteArray) -> PackedByteArray:
	_write_single_entry_zip(tmp_path, entry_name, content)
	var f := FileAccess.open(tmp_path, FileAccess.READ)
	var out := f.get_buffer(f.get_length()) if f != null else PackedByteArray()
	if f != null:
		f.close()
	DirAccess.remove_absolute(tmp_path)
	return out


func _write_single_entry_zip(zip_path: String, entry_name: String, data: PackedByteArray) -> void:
	var packer := ZIPPacker.new()
	if packer.open(zip_path) == OK:
		if packer.start_file(entry_name) == OK:
			packer.write_file(data)
			packer.close_file()
		packer.close()


func _build_crafted_cd_zip(entry_name: String, comp_size: int, uncomp_size: int) -> PackedByteArray:
	var name_bytes := entry_name.to_utf8_buffer()
	var cd := PackedByteArray()
	cd.append_array(PackedByteArray([0x50, 0x4B, 0x01, 0x02]))
	cd.append_array(_u16le(20))
	cd.append_array(_u16le(20))
	cd.append_array(_u16le(0))
	cd.append_array(_u16le(8))
	cd.append_array(_u16le(0))
	cd.append_array(_u16le(0))
	cd.append_array(_u32le(0))
	cd.append_array(_u32le(comp_size))
	cd.append_array(_u32le(uncomp_size))
	cd.append_array(_u16le(name_bytes.size()))
	cd.append_array(_u16le(0))
	cd.append_array(_u16le(0))
	cd.append_array(_u16le(0))
	cd.append_array(_u16le(0))
	cd.append_array(_u32le(0))
	cd.append_array(_u32le(0))
	cd.append_array(name_bytes)

	var eocd := PackedByteArray()
	eocd.append_array(PackedByteArray([0x50, 0x4B, 0x05, 0x06]))
	eocd.append_array(_u16le(0))
	eocd.append_array(_u16le(0))
	eocd.append_array(_u16le(1))
	eocd.append_array(_u16le(1))
	eocd.append_array(_u32le(cd.size()))
	eocd.append_array(_u32le(0))
	eocd.append_array(_u16le(0))
	var out := PackedByteArray()
	out.append_array(cd)
	out.append_array(eocd)
	return out


func _crc32(data: PackedByteArray) -> int:
	var crc := 0xFFFFFFFF
	for b in data:
		crc ^= int(b)
		for _bit in range(8):
			if (crc & 1) != 0:
				crc = (crc >> 1) ^ 0xEDB88320
			else:
				crc >>= 1
	return (crc ^ 0xFFFFFFFF) & 0xFFFFFFFF


func _build_stored_zip(entries: Array[Dictionary], eocd_comment: PackedByteArray = PackedByteArray()) -> PackedByteArray:
	var body := PackedByteArray()
	var cd := PackedByteArray()
	for entry in entries:
		var name_bytes: PackedByteArray = entry.get("name_bytes", str(entry.get("name", "")).to_utf8_buffer())
		var payload: PackedByteArray = entry.get("data", PackedByteArray())
		var uncomp_size: int = int(entry.get("uncomp_size", payload.size()))
		var comp_size: int = int(entry.get("comp_size", payload.size()))
		var version_made_by: int = int(entry.get("version_made_by", 20))
		var ext_attr: int = int(entry.get("ext_attr", 0))
		var crc := _crc32(payload)
		var lfh_off := body.size()

		body.append_array(PackedByteArray([0x50, 0x4B, 0x03, 0x04]))
		body.append_array(_u16le(20))
		body.append_array(_u16le(0x0800))
		body.append_array(_u16le(0))
		body.append_array(_u16le(0))
		body.append_array(_u16le(0))
		body.append_array(_u32le(crc))
		body.append_array(_u32le(comp_size))
		body.append_array(_u32le(uncomp_size))
		body.append_array(_u16le(name_bytes.size()))
		body.append_array(_u16le(0))
		body.append_array(name_bytes)
		body.append_array(payload)

		cd.append_array(PackedByteArray([0x50, 0x4B, 0x01, 0x02]))
		cd.append_array(_u16le(version_made_by))
		cd.append_array(_u16le(20))
		cd.append_array(_u16le(0x0800))
		cd.append_array(_u16le(0))
		cd.append_array(_u16le(0))
		cd.append_array(_u16le(0))
		cd.append_array(_u32le(crc))
		cd.append_array(_u32le(comp_size))
		cd.append_array(_u32le(uncomp_size))
		cd.append_array(_u16le(name_bytes.size()))
		cd.append_array(_u16le(0))
		cd.append_array(_u16le(0))
		cd.append_array(_u16le(0))
		cd.append_array(_u16le(0))
		cd.append_array(_u32le(ext_attr))
		cd.append_array(_u32le(lfh_off))
		cd.append_array(name_bytes)

	var cd_offset := body.size()
	var eocd := PackedByteArray()
	eocd.append_array(PackedByteArray([0x50, 0x4B, 0x05, 0x06]))
	eocd.append_array(_u16le(0))
	eocd.append_array(_u16le(0))
	eocd.append_array(_u16le(entries.size()))
	eocd.append_array(_u16le(entries.size()))
	eocd.append_array(_u32le(cd.size()))
	eocd.append_array(_u32le(cd_offset))
	eocd.append_array(_u16le(eocd_comment.size()))
	eocd.append_array(eocd_comment)

	var out := PackedByteArray()
	out.append_array(body)
	out.append_array(cd)
	out.append_array(eocd)
	return out


func _u16le(v: int) -> PackedByteArray:
	return PackedByteArray([v & 0xFF, (v >> 8) & 0xFF])


func _u32le(v: int) -> PackedByteArray:
	return PackedByteArray([v & 0xFF, (v >> 8) & 0xFF, (v >> 16) & 0xFF, (v >> 24) & 0xFF])


func _build_multipart_post(port: int, token: String, boundary: String, filename: String, payload: PackedByteArray) -> PackedByteArray:
	var head := (
		"--%s\r\n" % boundary
		+ "Content-Disposition: form-data; name=\"files\"; filename=\"%s\"\r\n" % filename
		+ "Content-Type: application/octet-stream\r\n\r\n"
	).to_utf8_buffer()
	var tail := ("\r\n--%s--\r\n" % boundary).to_utf8_buffer()
	var total_len := head.size() + payload.size() + tail.size()
	var req_hdr := (
		"POST /upload HTTP/1.1\r\n"
		+ "Host: 127.0.0.1:%d\r\n" % port
		+ "X-Upload-Token: %s\r\n" % token
		+ "Content-Type: multipart/form-data; boundary=%s\r\n" % boundary
		+ "Content-Length: %d\r\n" % total_len
		+ "Connection: close\r\n\r\n"
	).to_utf8_buffer()
	var full := PackedByteArray()
	full.append_array(req_hdr)
	full.append_array(head)
	full.append_array(payload)
	full.append_array(tail)
	return full


func _http_exchange(port: int, req_bytes: PackedByteArray) -> Dictionary:
	var peer := StreamPeerTCP.new()
	if peer.connect_to_host("127.0.0.1", port) != OK:
		return {"status": 0, "body": "connect_failed"}
	var deadline := Time.get_ticks_msec() + 5000
	while Time.get_ticks_msec() < deadline:
		peer.poll()
		var st := peer.get_status()
		if st == StreamPeerTCP.STATUS_CONNECTED:
			break
		if st == StreamPeerTCP.STATUS_ERROR or st == StreamPeerTCP.STATUS_NONE:
			return {"status": 0, "body": "connect_error"}
		OS.delay_msec(5)
	if peer.get_status() != StreamPeerTCP.STATUS_CONNECTED:
		return {"status": 0, "body": "connect_timeout"}

	var put_err := peer.put_data(req_bytes)
	if put_err != OK:
		return {"status": 0, "body": "put_data_failed_%d" % put_err}
	return _read_http_response(peer, 5000)


func _http_stream_oversize_sav(port: int, token: String, boundary: String, body_bytes: int) -> Dictionary:
	var peer := StreamPeerTCP.new()
	if peer.connect_to_host("127.0.0.1", port) != OK:
		return {"status": 0, "body": "connect_failed"}
	var deadline := Time.get_ticks_msec() + 5000
	while Time.get_ticks_msec() < deadline:
		peer.poll()
		if peer.get_status() == StreamPeerTCP.STATUS_CONNECTED:
			break
		OS.delay_msec(5)
	if peer.get_status() != StreamPeerTCP.STATUS_CONNECTED:
		return {"status": 0, "body": "connect_timeout"}

	var part_head := (
		"--%s\r\n" % boundary
		+ "Content-Disposition: form-data; name=\"files\"; filename=\"huge_stream.sav\"\r\n"
		+ "Content-Type: application/octet-stream\r\n\r\n"
	).to_utf8_buffer()
	var part_tail := ("\r\n--%s--\r\n" % boundary).to_utf8_buffer()
	var total_len := part_head.size() + body_bytes + part_tail.size()
	var req_hdr := (
		"POST /upload HTTP/1.1\r\n"
		+ "Host: 127.0.0.1:%d\r\n" % port
		+ "X-Upload-Token: %s\r\n" % token
		+ "Content-Type: multipart/form-data; boundary=%s\r\n" % boundary
		+ "Content-Length: %d\r\n" % total_len
		+ "Connection: close\r\n\r\n"
	).to_utf8_buffer()
	peer.put_data(req_hdr)
	peer.put_data(part_head)

	var chunk := PackedByteArray()
	chunk.resize(65536)
	chunk.fill(0x41)
	var sent := 0
	while sent < body_bytes:
		peer.poll()
		if peer.get_available_bytes() > 0 or peer.get_status() != StreamPeerTCP.STATUS_CONNECTED:
			break
		var step := mini(chunk.size(), body_bytes - sent)
		var slice := chunk if step == chunk.size() else chunk.slice(0, step)
		var res := peer.put_partial_data(slice)
		if int(res[0]) != OK:
			break
		var written := int(res[1])
		if written == 0:
			OS.delay_msec(2)
		sent += written
	if sent >= body_bytes and peer.get_status() == StreamPeerTCP.STATUS_CONNECTED:
		peer.put_partial_data(part_tail)

	return _read_http_response(peer, 8000)


func _read_http_response(peer: StreamPeerTCP, timeout_ms: int) -> Dictionary:
	var raw := PackedByteArray()
	var deadline := Time.get_ticks_msec() + timeout_ms
	var expected_total := -1
	while Time.get_ticks_msec() < deadline:
		peer.poll()
		var st := peer.get_status()
		if st == StreamPeerTCP.STATUS_NONE or st == StreamPeerTCP.STATUS_ERROR:
			break
		var avail := peer.get_available_bytes()
		if avail > 0:
			var got := peer.get_data(avail)
			if int(got[0]) == OK:
				raw.append_array(got[1] as PackedByteArray)
				if expected_total < 0:
					var text_so_far := raw.get_string_from_utf8()
					var hdr_end := text_so_far.find("\r\n\r\n")
					if hdr_end >= 0:
						var hdr_block := text_so_far.substr(0, hdr_end)
						for line in hdr_block.split("\r\n"):
							if line.to_lower().begins_with("content-length:"):
								var cl := int(line.substr(15).strip_edges())
								expected_total = hdr_block.to_utf8_buffer().size() + 4 + cl
								break
				if expected_total > 0 and raw.size() >= expected_total:
					break
		elif peer.get_status() != StreamPeerTCP.STATUS_CONNECTED:
			break
		else:
			OS.delay_msec(5)
	peer.disconnect_from_host()

	var full_text := raw.get_string_from_utf8()
	var split_idx := full_text.find("\r\n\r\n")
	if split_idx < 0:
		return {"status": 0, "body": full_text}
	var hdrs := full_text.substr(0, split_idx)
	var body := full_text.substr(split_idx + 4)
	var first_line := hdrs.split("\r\n")[0]
	var parts := first_line.split(" ", false)
	var code := int(parts[1]) if parts.size() >= 2 else 0
	return {"status": code, "body": body}


func _write_bytes(path: String, data: PackedByteArray) -> void:
	var f := FileAccess.open(path, FileAccess.WRITE)
	if f != null:
		f.store_buffer(data)
		f.close()


func _test_lan_peer_discovery_and_pull(work_dir: String, failures: Array[String]) -> void:
	DirAccess.make_dir_recursive_absolute(work_dir)
	var peer_save_dir := work_dir.path_join("peer_saves")
	var staging_dir := work_dir.path_join("pull_staging")
	DirAccess.make_dir_recursive_absolute(peer_save_dir)
	DirAccess.make_dir_recursive_absolute(staging_dir)

	# Populate peer save dir with valid native saves + forbidden .tmp/.bak/bg_resume.json files.
	_write_bytes(peer_save_dir.path_join("save_01.json"), "{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"vars\":[1]}".to_utf8_buffer())
	_write_bytes(peer_save_dir.path_join("save_01.json.bak"), "{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"vars\":[0]}".to_utf8_buffer())
	_write_bytes(peer_save_dir.path_join("save_01.json.tmp"), "temp".to_utf8_buffer())
	_write_bytes(peer_save_dir.path_join("bg_resume.json"), "{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"vars\":[2]}".to_utf8_buffer())

	# 1. Start peer HTTP server with SetSaveDirectory + two UDP discovery instances on loopback.
	var srv: Object = _LanSaveUploadServer.new()
	srv.call("SetStagingRoot", staging_dir)
	srv.call("SetSaveDirectory", peer_save_dir)
	srv.call("SetDeviceIdentity", "PeerHostTest", "windows", "0.1.1")
	var start_res: Dictionary = srv.call("StartServer")
	if not bool(start_res.get("ok", false)):
		failures.append("LanSaveUploadServer failed to start for peer pull test: %s" % str(start_res))
		return
	var http_port := int(start_res.get("port", 0))
	var token := str(start_res.get("token", ""))

	var disc_a: Object = _LanPeerDiscovery.new()
	var disc_b: Object = _LanPeerDiscovery.new()
	disc_a.call("SetAllowLoopbackForTesting", true)
	disc_b.call("SetAllowLoopbackForTesting", true)
	var ok_a := bool(disc_a.call("Start", http_port, 1, "DeviceA", "windows", "0.1.1", "", 48731))
	var ok_b := bool(disc_b.call("Start", http_port, 2, "DeviceB", "ios", "0.1.1", "", 48732))
	if not ok_a or not ok_b:
		failures.append("LanPeerDiscovery failed to start loopback test sockets (a=%s b=%s)" % [str(ok_a), str(ok_b)])
	else:
		var port_a := int(disc_a.call("GetBoundUdpPort"))
		disc_b.call("SendUnicastProbe", "127.0.0.1", port_a)
		var deadline := Time.get_ticks_msec() + 2000
		var peers_a: Array = []
		var peers_b: Array = []
		while Time.get_ticks_msec() < deadline:
			peers_a = disc_a.call("GetPeers")
			peers_b = disc_b.call("GetPeers")
			if not peers_a.is_empty() and not peers_b.is_empty():
				break
			OS.delay_msec(25)
		if peers_a.is_empty() or peers_b.is_empty():
			failures.append("loopback unicast probe/reply must populate peers on both sides (a=%d b=%d)" % [peers_a.size(), peers_b.size()])
	disc_a.call("Stop")
	disc_b.call("Stop")
	if bool(disc_a.call("IsRunning")) or bool(disc_b.call("IsRunning")):
		failures.append("LanPeerDiscovery.Stop() must stop immediately")

	# 2. LanPeerClient: wrong pairing code rejected (403); valid code downloads filtered saves.zip.
	var client: Object = _LanPeerClient.new()
	client.call("SetAllowLoopbackForTesting", true)
	var wrong_code := "000000" if token != "000000" else "999999"
	client.call("StartPullFromPeer", "127.0.0.1", http_port, wrong_code, staging_dir)
	var bad_res: Dictionary = {}
	var bad_deadline := Time.get_ticks_msec() + 4000
	while Time.get_ticks_msec() < bad_deadline:
		var polled: Variant = client.call("PollPullResult")
		if polled is Dictionary and not (polled as Dictionary).is_empty():
			bad_res = polled
			break
		OS.delay_msec(20)
	if bad_res.is_empty() or bool(bad_res.get("ok", true)):
		failures.append("LanPeerClient with wrong 6-digit pairing code must fail cleanly: %s" % str(bad_res))

	client.call("StartPullFromPeer", "127.0.0.1", http_port, token, staging_dir)
	var good_res: Dictionary = {}
	var good_deadline := Time.get_ticks_msec() + 5000
	while Time.get_ticks_msec() < good_deadline:
		var polled2: Variant = client.call("PollPullResult")
		if polled2 is Dictionary and not (polled2 as Dictionary).is_empty():
			good_res = polled2
			break
		OS.delay_msec(20)
	if not bool(good_res.get("ok", false)):
		failures.append("LanPeerClient with valid 6-digit token must pull saves.zip: %s" % str(good_res))
	else:
		var batch_var: Variant = JSON.parse_string(str(good_res.get("batch_json", "")))
		var staged_zip := ""
		if batch_var is Dictionary:
			var files_arr: Variant = (batch_var as Dictionary).get("files", [])
			if files_arr is Array and not (files_arr as Array).is_empty() and files_arr[0] is Dictionary:
				staged_zip = str(files_arr[0].get("staging_path", ""))
		if staged_zip.is_empty() or not FileAccess.file_exists(staged_zip):
			failures.append("LanPeerClient must stage downloaded saves.zip into ImportStagingQueue")
		else:
			var zr := ZIPReader.new()
			if zr.open(staged_zip) != OK:
				failures.append("downloaded saves.zip must be a valid ZIP archive")
			else:
				var entries := zr.get_files()
				zr.close()
				if not entries.has("save_01.json"):
					failures.append("downloaded saves.zip missing save_01.json (entries=%s)" % str(entries))
				for forbidden in ["save_01.json.bak", "save_01.json.tmp", "bg_resume.json"]:
					if entries.has(forbidden):
						failures.append("downloaded saves.zip must exclude %s (entries=%s)" % [forbidden, str(entries)])
	srv.call("StopServer")

	# 3. PlayOverlays lifecycle: on_app_paused stops both LAN upload server and UDP peer discovery.
	var overlays = _PlayOverlays.new()
	add_child(overlays)
	overlays._lan_staging_root_override = staging_dir
	overlays.open_save_transfer(peer_save_dir, null)
	overlays.open_lan_qr_transfer()
	if not overlays.is_lan_upload_active():
		failures.append("open_lan_qr_transfer must activate LAN server")
	overlays.on_app_paused()
	if overlays.is_lan_upload_active() or overlays.is_lan_discovery_active():
		failures.append("on_app_paused must stop both LAN HTTP server and UDP peer discovery")
	overlays.close_save_transfer()
	overlays.queue_free()


func _test_save_archive_hardening_and_mod_picker_routing(root_dir: String, failures: Array[String]) -> void:
	DirAccess.make_dir_recursive_absolute(root_dir)
	var save_dir := root_dir.path_join("saves")
	DirAccess.make_dir_recursive_absolute(save_dir)

	# 1. Empty or relative save_dir must be rejected before any write or export.
	var sample_zip := root_dir.path_join("sample_slot.zip")
	_write_single_entry_zip(sample_zip, "save_01.json", "{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"vars\":[0]}".to_utf8_buffer())
	var empty_apply: Dictionary = SaveTransferArchive.apply_save_zip(sample_zip, "", root_dir.path_join("bak"), null)
	if bool(empty_apply.get("ok", true)):
		failures.append("apply_save_zip must reject empty save_dir")
	var rel_apply: Dictionary = SaveTransferArchive.apply_save_zip(sample_zip, "relative_dir", root_dir.path_join("bak"), null)
	if bool(rel_apply.get("ok", true)):
		failures.append("apply_save_zip must reject relative save_dir")
	var empty_exp: Dictionary = SaveTransferArchive.export_saves_zip("", root_dir.path_join("out.zip"))
	if bool(empty_exp.get("ok", true)):
		failures.append("export_saves_zip must reject empty save_dir")

	# 2. Dual-EOCD ZIP and leading/trailing whitespace entry paths must be rejected.
	var valid_bytes := FileAccess.get_file_as_bytes(sample_zip)
	var dual_eocd_bytes := PackedByteArray()
	dual_eocd_bytes.append_array(valid_bytes)
	dual_eocd_bytes.append_array(valid_bytes)
	var dual_eocd_zip := root_dir.path_join("dual_eocd.zip")
	_write_bytes(dual_eocd_zip, dual_eocd_bytes)
	var dual_res: Dictionary = SaveTransferArchive.inspect_save_zip(dual_eocd_zip, save_dir, null)
	if bool(dual_res.get("ok", true)):
		failures.append("inspect_save_zip must reject dual-EOCD ZIP archive")
	if SaveTransferArchive.is_safe_save_archive_path(" save_01.json") or SaveTransferArchive.is_safe_save_archive_path("save_01.json "):
		failures.append("is_safe_save_archive_path must reject leading or trailing whitespace")
	if SaveTransferArchive._truncate_ui_name("a".repeat(120)).length() > SaveTransferArchive.MAX_UI_ENTRY_NAME_LEN:
		failures.append("_truncate_ui_name must cap display names to MAX_UI_ENTRY_NAME_LEN")

	# 3. Backup quota pruning keeps at most MAX_BACKUP_ARCHIVES and sweeps stale rollback/stage dirs.
	var bak_dir := root_dir.path_join("backup_quota")
	DirAccess.make_dir_recursive_absolute(bak_dir)
	for idx in range(7):
		_write_bytes(bak_dir.path_join("pre_import_backup_170000000%d.zip" % idx), valid_bytes)
	var pruned: int = SaveTransferArchive.prune_backup_archives(bak_dir, SaveTransferArchive.MAX_BACKUP_ARCHIVES)
	if pruned != 2:
		failures.append("prune_backup_archives must prune 2 oldest archives out of 7 (got %d)" % pruned)
	var stale_stage := save_dir.path_join(".import_stage_old_123")
	DirAccess.make_dir_recursive_absolute(stale_stage)
	_write_bytes(stale_stage.path_join("tmp.txt"), "x".to_utf8_buffer())
	SaveTransferArchive.cleanup_stale_transfer_caches(save_dir)
	if DirAccess.dir_exists_absolute(stale_stage):
		failures.append("cleanup_stale_transfer_caches must remove stale .import_stage_* directories")

	# 4. Mod Manager confirmation modals (delete + gameplay reload), LAN context init, and picker owner routing.
	var overlays = _PlayOverlays.new()
	add_child(overlays)
	overlays._lan_staging_root_override = root_dir.path_join("lan_staging")
	var reload_count := [0]
	var save_reload_count := [0]
	overlays.mods_reload_requested.connect(func() -> void: reload_count[0] += 1)
	overlays.mods_save_and_reload_requested.connect(func() -> void: save_reload_count[0] += 1)

	overlays.open_mod_manager(root_dir.path_join("mods"), null, false, false, save_dir, null, true)
	if not overlays.is_blocking_modal_for_picker("transfer"):
		failures.append("open Mod Manager must still block transfer picker owner")
	if overlays.is_blocking_modal_for_picker("mods"):
		failures.append("open Mod Manager must NOT block its own mods picker owner")

	# Delete requires secondary confirmation; Esc closes confirmation without closing Mod Manager.
	overlays._on_mod_delete("fake_mod_id", "FakeMod")
	if not overlays._mods_confirm_open:
		failures.append("clicking delete mod must open secondary confirmation dialog")
	var esc_ev := InputEventKey.new()
	esc_ev.keycode = KEY_ESCAPE
	esc_ev.pressed = true
	overlays._input(esc_ev)
	if overlays._mods_confirm_open or not overlays.mod_manager_open():
		failures.append("Esc must dismiss mod confirmation dialog while keeping Mod Manager open")

	# Gameplay reload opens confirmation with save-and-reload vs direct reload.
	overlays._on_mod_reload_pressed()
	if not overlays._mods_confirm_open or reload_count[0] != 0:
		failures.append("reloading mods during gameplay must open confirmation dialog first")
	overlays._on_mods_confirm_save_and_reload()
	if save_reload_count[0] != 1 or overlays.mod_manager_open():
		failures.append("secondary confirm button must emit mods_save_and_reload_requested and close Mod Manager")

	# Title reload (in_gameplay=false) emits directly without confirmation.
	overlays.open_mod_manager(root_dir.path_join("mods"), null, false, false, save_dir, null, false)
	overlays._on_mod_reload_pressed()
	if reload_count[0] != 1 or overlays.mod_manager_open():
		failures.append("reloading mods on title screen must emit mods_reload_requested directly")

	# Opening LAN import directly from Mod Manager initializes transfer context with non-empty save_dir.
	overlays._transfer_save_dir = ""
	overlays.open_mod_manager(root_dir.path_join("mods"), null, false, false, save_dir, null, false)
	overlays._on_mod_lan_import_pressed()
	if overlays._transfer_save_dir.strip_edges().is_empty():
		failures.append("opening LAN import from Mod Manager must initialize _transfer_save_dir")
	overlays.close_save_transfer()
	overlays.queue_free()
	await get_tree().process_frame


func _test_lan_client_bounds_and_mediapak_hardening(work_dir: String, failures: Array[String]) -> void:
	DirAccess.make_dir_recursive_absolute(work_dir)

	# 1. Corrupt pending_imports.json backs up to .corrupt.* and tampered SHA-256 / forged magic is verified on disk.
	var q_root := work_dir.path_join("q_corrupt")
	DirAccess.make_dir_recursive_absolute(q_root)
	_write_bytes(q_root.path_join("pending_imports.json"), "{not-valid-json".to_utf8_buffer())
	var q: Object = _ImportStagingQueue.new()
	q.call("SetStagingRoot", q_root)
	var polled_corrupt: Array = q.call("PollPendingBatches")
	if not polled_corrupt.is_empty():
		failures.append("corrupt pending_imports.json must rebuild empty batch list")
	var found_corrupt_bak := false
	for fname in DirAccess.get_files_at(q_root):
		if str(fname).begins_with("pending_imports.json.corrupt."):
			found_corrupt_bak = true
			break
	if not found_corrupt_bak:
		failures.append("corrupt pending_imports.json must be backed up to pending_imports.json.corrupt.<ts>")

	var forged_dir := q_root.path_join("forged_batch")
	DirAccess.make_dir_recursive_absolute(forged_dir)
	var forged_file := forged_dir.path_join("plain.bin")
	_write_bytes(forged_file, "NOT_A_ZIP_PAYLOAD".to_utf8_buffer())
	var bad_sha_json := JSON.stringify({
		"schema_version": 1,
		"batch_id": "forged_batch",
		"source": "lan_http_upload",
		"timestamp_utc_ms": 1700000000000,
		"files": [{
			"staging_path": forged_file,
			"display_name": "plain.bin",
			"declared_mime": "application/octet-stream",
			"detected_magic": "zip",
			"size_bytes": 17,
			"sha256": "0000000000000000000000000000000000000000000000000000000000000000",
		}],
		"warnings": [],
	})
	if bool(q.call("IngestExternalBatchJson", bad_sha_json)):
		failures.append("IngestExternalBatchJson must reject mismatched external sha256")
	var forged_magic_json := JSON.stringify({
		"schema_version": 1,
		"batch_id": "forged_batch",
		"source": "lan_http_upload",
		"timestamp_utc_ms": 1700000000000,
		"files": [{
			"staging_path": forged_file,
			"display_name": "plain.bin",
			"declared_mime": "application/octet-stream",
			"detected_magic": "zip",
			"size_bytes": 17,
			"sha256": "",
		}],
		"warnings": [],
	})
	if not bool(q.call("IngestExternalBatchJson", forged_magic_json)):
		failures.append("IngestExternalBatchJson failed for valid plain file: %s" % str(q.get("LastError")))
	else:
		var batches_after: Array = q.call("PollPendingBatches")
		if batches_after.size() != 1 or str((batches_after[0]["files"] as Array)[0].get("detected_magic", "")) == "zip":
			failures.append("ValidateExternalBatch must re-probe magic from disk rather than trusting forged 'zip'")
		q.call("AckImportBatch", "forged_batch")

	# 2. LanSaveUploadServer: malformed %ZZ query token, >32 non-file multipart fields, and 512 MiB Mod HTML copy.
	var srv: Object = _LanSaveUploadServer.new()
	srv.call("SetStagingRoot", work_dir.path_join("srv_stage"))
	srv.call("SetAllowLargeModUploads", true)
	var start_res: Dictionary = srv.call("StartServer")
	if bool(start_res.get("ok", false)):
		var port := int(start_res.get("port", 0))
		var token := str(start_res.get("token", ""))
		var bad_esc := _http_exchange(port, "GET /?token=%ZZ HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n".to_utf8_buffer())
		if int(bad_esc.get("status", 0)) != 403:
			failures.append("malformed percent escape in query must return 403 cleanly, got %s" % str(bad_esc))
		var mod_html := _http_exchange(port, ("GET /?token=%s HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n" % token).to_utf8_buffer())
		var mod_body := str(mod_html.get("body", ""))
		if not mod_body.contains("上限（512 MiB）") or not mod_body.contains("适用 512 MiB 上限"):
			failures.append("Mod upload HTML must display dynamic 512 MiB cap in both preflight messages")

		var boundary := "----LwsmfFieldCap"
		var parts_str := ""
		for i in range(34):
			parts_str += "--%s\r\nContent-Disposition: form-data; name=\"f%d\"\r\n\r\nval\r\n" % [boundary, i]
		parts_str += "--%s--\r\n" % boundary
		var parts_bytes := parts_str.to_utf8_buffer()
		var hdr := (
			"POST /upload HTTP/1.1\r\n"
			+ "Host: 127.0.0.1:%d\r\n" % port
			+ "X-Upload-Token: %s\r\n" % token
			+ "Content-Type: multipart/form-data; boundary=%s\r\n" % boundary
			+ "Content-Length: %d\r\n" % parts_bytes.size()
			+ "Connection: close\r\n\r\n"
		).to_utf8_buffer()
		var full_req := PackedByteArray()
		full_req.append_array(hdr)
		full_req.append_array(parts_bytes)
		var cap_res := _http_exchange(port, full_req)
		if int(cap_res.get("status", 0)) != 400:
			failures.append(">32 non-file multipart fields must be rejected with 400, got %s" % str(cap_res))
		srv.call("StopServer")

	# 3. LanPeerClient: /api/meta > 64 KiB rejected; hanging /api/pull/saves.zip cancelled swiftly via CancelPull().
	var mock_tcp := TCPServer.new()
	if mock_tcp.listen(0, "127.0.0.1") == OK:
		var mock_port := mock_tcp.get_local_port()
		var client: Object = _LanPeerClient.new()
		client.call("SetAllowLoopbackForTesting", true)
		client.call("StartPullFromPeer", "127.0.0.1", mock_port, "123456", work_dir.path_join("pull_over_meta"))
		var accepted: StreamPeerTCP = null
		var wait_conn := Time.get_ticks_msec() + 2000
		while Time.get_ticks_msec() < wait_conn:
			if mock_tcp.is_connection_available():
				accepted = mock_tcp.take_connection()
				break
			OS.delay_msec(5)
		if accepted != null:
			var big_body := ("{\"ok\":true,\"device_name\":\"" + "A".repeat(70000) + "\"}").to_utf8_buffer()
			var meta_hdr := ("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: %d\r\nConnection: close\r\n\r\n" % big_body.size()).to_utf8_buffer()
			accepted.put_data(meta_hdr)
			accepted.put_data(big_body)
		var over_meta_res: Dictionary = {}
		var wait_res := Time.get_ticks_msec() + 3000
		while Time.get_ticks_msec() < wait_res:
			var polled: Variant = client.call("PollPullResult")
			if polled is Dictionary and not (polled as Dictionary).is_empty():
				over_meta_res = polled
				break
			OS.delay_msec(10)
		if accepted != null:
			accepted.disconnect_from_host()
		if over_meta_res.is_empty() or bool(over_meta_res.get("ok", true)):
			failures.append("LanPeerClient must reject /api/meta > 64 KiB: %s" % str(over_meta_res))

		# Hanging pull stream cancelled swiftly by CancelPull().
		client.call("StartPullFromPeer", "127.0.0.1", mock_port, "123456", work_dir.path_join("pull_cancel"))
		var meta_peer: StreamPeerTCP = null
		var pull_peer: StreamPeerTCP = null
		var c_deadline := Time.get_ticks_msec() + 3000
		while Time.get_ticks_msec() < c_deadline and pull_peer == null:
			if mock_tcp.is_connection_available():
				var p := mock_tcp.take_connection()
				if meta_peer == null:
					meta_peer = p
					var ok_meta := "{\"ok\":true,\"device_name\":\"SlowPeer\",\"save_count\":1}".to_utf8_buffer()
					meta_peer.put_data(("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: %d\r\nConnection: close\r\n\r\n" % ok_meta.size()).to_utf8_buffer())
					meta_peer.put_data(ok_meta)
				else:
					pull_peer = p
					# Send ZIP header start then stall indefinitely without closing.
					pull_peer.put_data("HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: 1048576\r\nConnection: close\r\n\r\n".to_utf8_buffer())
					pull_peer.put_data(PackedByteArray([0x50, 0x4B, 0x03, 0x04, 0x14, 0x00]))
			OS.delay_msec(5)
		OS.delay_msec(60)
		var cancel_start := Time.get_ticks_msec()
		client.call("CancelPull")
		var cancel_wait := Time.get_ticks_msec() + 2000
		while bool(client.call("IsPulling")) and Time.get_ticks_msec() < cancel_wait:
			OS.delay_msec(10)
		var cancel_elapsed := Time.get_ticks_msec() - cancel_start
		if bool(client.call("IsPulling")) or cancel_elapsed > 1800:
			failures.append("CancelPull() must abort hanging pull stream swiftly (pulling=%s elapsed=%dms)" % [str(client.call("IsPulling")), cancel_elapsed])
		if meta_peer != null:
			meta_peer.disconnect_from_host()
		if pull_peer != null:
			pull_peer.disconnect_from_host()
		mock_tcp.stop()

	# 4. MediaPakReader: failed Open() clears _dirs and HasDir() returns false.
	var bad_pak := work_dir.path_join("bad.pak")
	_write_bytes(bad_pak, "WOLFMPK1_TRUNCATED".to_utf8_buffer())
	var reader: Object = _MediaPakReader.new()
	if bool(reader.call("Open", bad_pak)):
		failures.append("MediaPakReader.Open must reject truncated pak")
	if bool(reader.call("HasDir", "Picture")) or bool(reader.call("HasDir", "Data")):
		failures.append("MediaPakReader.HasDir must return false after failed Open()")
	await get_tree().process_frame


func _test_b4_overlays_isolation_and_mutex(work_dir: String, failures: Array[String]) -> void:
	DirAccess.make_dir_recursive_absolute(work_dir)
	var ov := _PlayOverlays.new()
	add_child(ov)

	# 1. close_mod_manager() only abandons iOS picker when mode == "import_mod";
	#    close_save_transfer() only abandons transfer-owned modes ("import"/"export").
	ov._mods_open = true
	ov._ios_picker_mode = "import"
	ov.close_mod_manager()
	if ov._ios_picker_mode != "import":
		failures.append("close_mod_manager must not abandon transfer-owned iOS picker (got %s)" % ov._ios_picker_mode)

	ov._mods_open = true
	ov._ios_picker_mode = "import_mod"
	ov.close_mod_manager()
	if ov._ios_picker_mode != "abandoned":
		failures.append("close_mod_manager must abandon import_mod iOS picker (got %s)" % ov._ios_picker_mode)

	ov._transfer_open = true
	ov._ios_picker_mode = "import_mod"
	ov.close_save_transfer()
	if ov._ios_picker_mode != "import_mod":
		failures.append("close_save_transfer must not abandon Mod Manager import_mod iOS picker (got %s)" % ov._ios_picker_mode)

	ov._transfer_open = true
	ov._ios_picker_mode = "export_diagnostics"
	ov.close_save_transfer()
	if ov._ios_picker_mode != "export_diagnostics":
		failures.append("close_save_transfer must not abandon export_diagnostics iOS picker (got %s)" % ov._ios_picker_mode)

	ov._transfer_open = true
	ov._ios_picker_mode = "import"
	ov.close_save_transfer()
	if ov._ios_picker_mode != "abandoned":
		failures.append("close_save_transfer must abandon transfer-owned import iOS picker (got %s)" % ov._ios_picker_mode)
	ov._ios_picker_mode = ""

	# 2. _ensure_transfer_context() must never latch user:// root into _transfer_save_dir.
	ov._transfer_save_dir = ""
	ov._transfer_session = null
	ov._ensure_transfer_context()
	if not ov._transfer_save_dir.is_empty():
		failures.append("_ensure_transfer_context must never latch user:// root into _transfer_save_dir (got %s)" % ov._transfer_save_dir)

	# 3. Closing Mod LAN resets SetAllowLargeModUploads(false).
	var mock_srv := MockLanServer.new()
	ov._lan_server = mock_srv
	ov._on_mod_lan_import_pressed()
	if not mock_srv.allow_large_mod_uploads:
		failures.append("_on_mod_lan_import_pressed must enable SetAllowLargeModUploads(true)")
	ov.close_lan_qr_view()
	if mock_srv.allow_large_mod_uploads:
		failures.append("closing Mod LAN view must reset SetAllowLargeModUploads(false)")
	ov.close_save_transfer()

	# 4. share_exported_file() enforces concurrency mutex against active Android/iOS exports.
	var diag_file := work_dir.path_join("diag.txt")
	_write_bytes(diag_file, "diag\n".to_utf8_buffer())
	var mock_imp := MockAndroidImporter.new()
	ov._android_feature_override = 1
	ov._ios_feature_override = 0
	ov._android_importer_override = mock_imp
	ov._android_export_in_flight = true
	if ov.share_exported_file(diag_file, "diag.txt"):
		failures.append("share_exported_file must reject concurrent call while Android export is in flight")
	ov._android_export_in_flight = false
	if not ov.share_exported_file(diag_file, "diag.txt") or mock_imp.share_calls.size() != 1:
		failures.append("share_exported_file must succeed once idle and set _android_export_in_flight")
	if ov.share_exported_file(diag_file, "diag.txt"):
		failures.append("second concurrent share_exported_file must be blocked by in-flight mutex")
	mock_imp.save_exported.emit("done")

	ov.queue_free()
	await get_tree().process_frame
	mock_srv.free()
	mock_imp.free()


func _find_button_by_text(node: Node, target_text: String) -> Button:
	if node == null:
		return null
	if node is Button and (node as Button).text == target_text:
		return node as Button
	for child in node.get_children():
		var found := _find_button_by_text(child, target_text)
		if found != null:
			return found
	return null


func _test_recovery_marker_and_overlay_context(work_dir: String, failures: Array[String]) -> void:
	DirAccess.make_dir_recursive_absolute(work_dir)
	var save_dir := work_dir.path_join("saves")
	var mods_dir := work_dir.path_join("mods")
	DirAccess.make_dir_recursive_absolute(save_dir)
	DirAccess.make_dir_recursive_absolute(mods_dir)
	_write_bytes(save_dir.path_join("save_01.json"), "{\"slot\":1}".to_utf8_buffer())

	# 1. Failed rollback writes .keep_recovery and survives cleanup_stale_transfer_caches(),
	#    while ordinary stale rollback_* directories without .keep_recovery are cleaned.
	var snap: Dictionary = SaveTransferArchive._snapshot_save_dir(save_dir)
	if not bool(snap.get("ok", false)):
		failures.append("snapshot_save_dir failed on valid save_dir")
	var keep_dir := str(snap.get("dir", ""))
	var files_with_missing: PackedStringArray = snap.get("files", PackedStringArray())
	files_with_missing.append("missing_from_snap.json")
	snap["files"] = files_with_missing
	var rb_res: Dictionary = SaveTransferArchive._rollback_save_dir_detailed(save_dir, snap)
	if bool(rb_res.get("ok", true)):
		failures.append("_rollback_save_dir_detailed must fail when snapshot file is missing")
	if not FileAccess.file_exists(keep_dir.path_join(SaveTransferArchive.RECOVERY_KEEP_MARKER)):
		failures.append("failed rollback must write .keep_recovery marker inside rollback dir")

	var stale_rb_dir := ProjectSettings.globalize_path("user://cache/rollback_stale_test_%d" % Time.get_ticks_usec())
	DirAccess.make_dir_recursive_absolute(stale_rb_dir)
	_write_bytes(stale_rb_dir.path_join("save_01.json"), "{\"stale\":true}".to_utf8_buffer())

	SaveTransferArchive.cleanup_stale_transfer_caches(save_dir)
	if not DirAccess.dir_exists_absolute(keep_dir):
		failures.append("cleanup_stale_transfer_caches must preserve rollback_* marked with .keep_recovery")
	if DirAccess.dir_exists_absolute(stale_rb_dir):
		failures.append("cleanup_stale_transfer_caches must remove ordinary stale rollback_* without .keep_recovery")
	SaveTransferArchive.remove_dir_recursive(keep_dir)
	SaveTransferArchive.remove_dir_recursive(stale_rb_dir)

	# 2. Transfer hub -> Mod Manager during gameplay preserves _mods_in_gameplay == true.
	var overlays = _PlayOverlays.new()
	add_child(overlays)
	var sess_gp := MockPhaseSession.new()
	sess_gp.Phase = "bedroom"
	sess_gp.SaveDirectory = save_dir
	overlays.open_save_transfer(save_dir, sess_gp)
	var mods_hub_btn := _find_button_by_text(overlays._transfer_main_view, "Mod 管理")
	if mods_hub_btn == null:
		failures.append("Save Transfer main footer must contain 'Mod 管理' button")
	else:
		mods_hub_btn.pressed.emit()
		if not overlays.mod_manager_open() or not overlays._mods_in_gameplay:
			failures.append("Transfer -> Mod Manager during gameplay must preserve _mods_in_gameplay == true")
		overlays._on_mod_reload_pressed()
		if not overlays._mods_confirm_open:
			failures.append("reloading mods after Transfer -> Mod Manager in gameplay must open confirmation dialog")
		overlays.close_mod_manager()

	var sess_title := MockPhaseSession.new()
	sess_title.Phase = "title"
	sess_title.SaveDirectory = save_dir
	overlays.open_save_transfer(save_dir, sess_title)
	if mods_hub_btn != null:
		mods_hub_btn.pressed.emit()
		if not overlays.mod_manager_open() or overlays._mods_in_gameplay:
			failures.append("Transfer -> Mod Manager on title screen must set _mods_in_gameplay == false")
		overlays.close_mod_manager()
	overlays.queue_free()
	await get_tree().process_frame

	# 3. Safe-boot modal -> Mod Manager retains non-empty _transfer_save_dir & _transfer_session.
	var ov_sb = _PlayOverlays.new()
	add_child(ov_sb)
	ov_sb.set_transfer_context(save_dir, sess_gp)
	ov_sb.show_safe_boot_notice(mods_dir, null, false)
	var sb_open_btn := _find_button_by_text(ov_sb._safe_boot_root, "打开 Mod 管理")
	if sb_open_btn == null:
		failures.append("Safe-boot modal must contain '打开 Mod 管理' button")
	else:
		sb_open_btn.pressed.emit()
		if not ov_sb.mod_manager_open() or ov_sb._transfer_save_dir != save_dir or ov_sb._transfer_session != sess_gp:
			failures.append("Safe-boot -> Mod Manager must keep non-empty _transfer_save_dir and _transfer_session (got dir=%s)" % ov_sb._transfer_save_dir)
		ov_sb.close_mod_manager()
	ov_sb.queue_free()
	sess_gp.free()
	sess_title.free()
	await get_tree().process_frame


func _test_round4_save_archive_and_overlay_hardening(work_dir: String, failures: Array[String]) -> void:
	DirAccess.make_dir_recursive_absolute(work_dir)
	var save_dir := work_dir.path_join("saves")
	DirAccess.make_dir_recursive_absolute(save_dir)
	_write_bytes(save_dir.path_join("save_01.json"), "{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"vars\":[0]}".to_utf8_buffer())

	# 1. Non-sentinel 32-bit EOCD + hidden PK\x06\x07 Locator at eocd_pos - 20 must be rejected,
	#    and multiple PK\x06\x07 signatures in tail must also be rejected.
	var name_bytes := "save_01.json".to_utf8_buffer()
	var cd := PackedByteArray()
	cd.append_array(PackedByteArray([0x50, 0x4B, 0x01, 0x02]))
	cd.append_array(_u16le(20))
	cd.append_array(_u16le(20))
	cd.append_array(_u16le(0))
	cd.append_array(_u16le(8))
	cd.append_array(_u16le(0))
	cd.append_array(_u16le(0))
	cd.append_array(_u32le(0))
	cd.append_array(_u32le(32))
	cd.append_array(_u32le(32))
	cd.append_array(_u16le(name_bytes.size()))
	cd.append_array(_u16le(0))
	cd.append_array(_u16le(0))
	cd.append_array(_u16le(0))
	cd.append_array(_u16le(0))
	cd.append_array(_u32le(0))
	cd.append_array(_u32le(0))
	cd.append_array(name_bytes)

	var z64_off := cd.size()
	var z64_eocd := PackedByteArray()
	z64_eocd.append_array(PackedByteArray([0x50, 0x4B, 0x06, 0x06]))
	for _i in range(52):
		z64_eocd.append(0)
	var z64_loc := PackedByteArray()
	z64_loc.append_array(PackedByteArray([0x50, 0x4B, 0x06, 0x07]))
	z64_loc.append_array(_u32le(0))
	z64_loc.append_array(_u32le(z64_off))
	z64_loc.append_array(_u32le(0))
	z64_loc.append_array(_u32le(1))

	var eocd_nonsentinel := PackedByteArray()
	eocd_nonsentinel.append_array(PackedByteArray([0x50, 0x4B, 0x05, 0x06]))
	eocd_nonsentinel.append_array(_u16le(0))
	eocd_nonsentinel.append_array(_u16le(0))
	eocd_nonsentinel.append_array(_u16le(1))
	eocd_nonsentinel.append_array(_u16le(1))
	eocd_nonsentinel.append_array(_u32le(cd.size()))
	eocd_nonsentinel.append_array(_u32le(0))
	eocd_nonsentinel.append_array(_u16le(0))

	var hidden_loc_bytes := PackedByteArray()
	hidden_loc_bytes.append_array(cd)
	hidden_loc_bytes.append_array(z64_eocd)
	hidden_loc_bytes.append_array(z64_loc)
	hidden_loc_bytes.append_array(eocd_nonsentinel)
	var hidden_loc_zip := work_dir.path_join("hidden_z64_loc.zip")
	_write_bytes(hidden_loc_zip, hidden_loc_bytes)
	var hidden_res: Dictionary = SaveTransferArchive.inspect_save_zip(hidden_loc_zip, save_dir, null)
	if bool(hidden_res.get("ok", true)) or not str(hidden_res.get("error", "")).contains("ZIP64"):
		failures.append("inspect_save_zip must reject non-sentinel 32-bit EOCD with hidden PK\\x06\\x07 locator (got %s)" % str(hidden_res))

	# Valid small ZIP whose payload and comment contain PK\x06\x07 must be ACCEPTED
	# (only an actual ZIP64 Locator at eocd_pos - 20 on a non-sentinel EOCD is rejected).
	var thumb_with_z64_sig := PackedByteArray([0xFF, 0xD8, 0xFF, 0xFE, 0x00, 0x10])
	thumb_with_z64_sig.append_array(PackedByteArray([0x50, 0x4B, 0x06, 0x07, 0x50, 0x4B, 0x06, 0x07, 0x00, 0x00]))
	thumb_with_z64_sig.append_array(PackedByteArray([0xFF, 0xD9]))
	var small_z64_payload_bytes := _build_stored_zip([
		{"name": "save_01.json", "data": "{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"vars\":[0]}".to_utf8_buffer()},
		{"name": "save1.jpg", "data": thumb_with_z64_sig},
	], PackedByteArray([0x50, 0x4B, 0x06, 0x07, 0x50, 0x4B, 0x06, 0x07]))
	var small_z64_payload_zip := work_dir.path_join("valid_payload_pk0607.zip")
	_write_bytes(small_z64_payload_zip, small_z64_payload_bytes)
	var small_z64_res: Dictionary = SaveTransferArchive.inspect_save_zip(small_z64_payload_zip, save_dir, null)
	if not bool(small_z64_res.get("ok", false)):
		failures.append("inspect_save_zip must accept valid small ZIP containing PK\\x06\\x07 in payload/comment (got %s)" % str(small_z64_res))

	# 2. cd_size > 4 MiB (SAVE_ARCHIVE_MAX_CD_BYTES) and trailing CD bytes (pos != cd_buf.size()) must be rejected.
	if SaveTransferArchive.SAVE_ARCHIVE_MAX_CD_BYTES != 4 * 1024 * 1024:
		failures.append("SAVE_ARCHIVE_MAX_CD_BYTES must be 4 MiB (got %d)" % SaveTransferArchive.SAVE_ARCHIVE_MAX_CD_BYTES)
	var oversized_cd_size := SaveTransferArchive.SAVE_ARCHIVE_MAX_CD_BYTES + 64
	var big_cd := PackedByteArray()
	big_cd.resize(oversized_cd_size)
	big_cd[0] = 0x50
	big_cd[1] = 0x4B
	big_cd[2] = 0x01
	big_cd[3] = 0x02
	var eocd_big_cd := PackedByteArray()
	eocd_big_cd.append_array(PackedByteArray([0x50, 0x4B, 0x05, 0x06]))
	eocd_big_cd.append_array(_u16le(0))
	eocd_big_cd.append_array(_u16le(0))
	eocd_big_cd.append_array(_u16le(1))
	eocd_big_cd.append_array(_u16le(1))
	eocd_big_cd.append_array(_u32le(oversized_cd_size))
	eocd_big_cd.append_array(_u32le(0))
	eocd_big_cd.append_array(_u16le(0))
	var big_cd_bytes := PackedByteArray()
	big_cd_bytes.append_array(big_cd)
	big_cd_bytes.append_array(eocd_big_cd)
	var big_cd_zip := work_dir.path_join("oversized_cd.zip")
	_write_bytes(big_cd_zip, big_cd_bytes)
	var big_cd_res: Dictionary = SaveTransferArchive.inspect_save_zip(big_cd_zip, save_dir, null)
	if bool(big_cd_res.get("ok", true)):
		failures.append("inspect_save_zip must reject cd_size > 4 MiB (got %s)" % str(big_cd_res))

	var trailing_pad := PackedByteArray()
	trailing_pad.resize(16)
	var cd_with_pad := PackedByteArray()
	cd_with_pad.append_array(cd)
	cd_with_pad.append_array(trailing_pad)
	var eocd_pad := PackedByteArray()
	eocd_pad.append_array(PackedByteArray([0x50, 0x4B, 0x05, 0x06]))
	eocd_pad.append_array(_u16le(0))
	eocd_pad.append_array(_u16le(0))
	eocd_pad.append_array(_u16le(1))
	eocd_pad.append_array(_u16le(1))
	eocd_pad.append_array(_u32le(cd_with_pad.size()))
	eocd_pad.append_array(_u32le(0))
	eocd_pad.append_array(_u16le(0))
	var pad_zip_bytes := PackedByteArray()
	pad_zip_bytes.append_array(cd_with_pad)
	pad_zip_bytes.append_array(eocd_pad)
	var pad_zip := work_dir.path_join("trailing_cd_pad.zip")
	_write_bytes(pad_zip, pad_zip_bytes)
	var pad_res: Dictionary = SaveTransferArchive.inspect_save_zip(pad_zip, save_dir, null)
	if bool(pad_res.get("ok", true)) or not str(pad_res.get("error", "")).contains("尾随字节"):
		failures.append("inspect_save_zip must reject trailing bytes after cd_total entries (got %s)" % str(pad_res))

	# 3. cleanup_stale_transfer_caches cleans stale user://cache/transfer/ artifacts.
	var transfer_cache_dir := ProjectSettings.globalize_path("user://cache/transfer")
	DirAccess.make_dir_recursive_absolute(transfer_cache_dir)
	var stale_ios := transfer_cache_dir.path_join("ios_export_r4test_1")
	var stale_and := transfer_cache_dir.path_join("android_export_r4test_2")
	var stale_tr_dir := transfer_cache_dir.path_join("transfer_r4test_3")
	var stale_tr_file := transfer_cache_dir.path_join("transfer_r4test_4.zip")
	var unrelated_file := transfer_cache_dir.path_join("keep_r4test_unrelated.txt")
	DirAccess.make_dir_recursive_absolute(stale_ios)
	DirAccess.make_dir_recursive_absolute(stale_and)
	DirAccess.make_dir_recursive_absolute(stale_tr_dir)
	_write_bytes(stale_ios.path_join("save.zip"), "x".to_utf8_buffer())
	_write_bytes(stale_and.path_join("save.zip"), "y".to_utf8_buffer())
	_write_bytes(stale_tr_dir.path_join("tmp.txt"), "z".to_utf8_buffer())
	_write_bytes(stale_tr_file, "w".to_utf8_buffer())
	_write_bytes(unrelated_file, "keep".to_utf8_buffer())
	SaveTransferArchive.cleanup_stale_transfer_caches(save_dir)
	if DirAccess.dir_exists_absolute(stale_ios) or DirAccess.dir_exists_absolute(stale_and) \
			or DirAccess.dir_exists_absolute(stale_tr_dir) or FileAccess.file_exists(stale_tr_file):
		failures.append("cleanup_stale_transfer_caches must clean stale ios_export_*, android_export_*, transfer_* under user://cache/transfer/")
	if not FileAccess.file_exists(unrelated_file):
		failures.append("cleanup_stale_transfer_caches must preserve unrelated files in user://cache/transfer/")
	DirAccess.remove_absolute(unrelated_file)

	# 4. Unified _display_safe_path folds user:// paths and redacts external paths.
	var user_mods_abs := ProjectSettings.globalize_path("user://mods")
	var safe_mods := _PlayOverlays._display_safe_path(user_mods_abs)
	if safe_mods != "user://mods":
		failures.append("_display_safe_path must fold user://mods (got %s)" % safe_mods)
	if _PlayOverlays._display_safe_path("user://cache/backup") != "user://cache/backup":
		failures.append("_display_safe_path must preserve user://cache/backup")
	var win_ext := _PlayOverlays._display_safe_path("C:\\Users\\Alice\\Desktop\\save_01.zip")
	if win_ext.contains("Alice"):
		failures.append("_display_safe_path must redact Windows username (got %s)" % win_ext)
	var ios_ext := _PlayOverlays._display_safe_path("/var/mobile/Containers/Data/Application/12345678-1234-1234-1234-1234567890AB/Documents/save.zip")
	if ios_ext.contains("12345678-1234-1234-1234-1234567890AB"):
		failures.append("_display_safe_path must redact iOS container UUID (got %s)" % ios_ext)

	var ov := _PlayOverlays.new()
	add_child(ov)
	ov.open_save_transfer(ProjectSettings.globalize_path("user://saves_r4_display_test"), null)
	if ov._transfer_list == null or not ov._transfer_list.text.contains("user://saves_r4_display_test"):
		failures.append("_refresh_transfer_listing must display folded user:// path (got %s)" % (ov._transfer_list.text if ov._transfer_list != null else "null"))
	ov.close_save_transfer()
	ov.open_mod_manager(user_mods_abs, null, false, false, save_dir, null, false)
	if ov._mods_summary_label == null or not ov._mods_summary_label.text.contains("user://mods"):
		failures.append("Mod Manager summary must display folded user://mods (got %s)" % (ov._mods_summary_label.text if ov._mods_summary_label != null else "null"))
	ov.close_mod_manager()
	ov.queue_free()
	await get_tree().process_frame

	# 5. export_saves_zip writes valid zip when all packer steps succeed.
	var out_zip := work_dir.path_join("r4_export_ok.zip")
	var exp_res: Dictionary = SaveTransferArchive.export_saves_zip(save_dir, out_zip)
	if not bool(exp_res.get("ok", false)) or not FileAccess.file_exists(out_zip):
		failures.append("export_saves_zip must succeed on valid save_dir (got %s)" % str(exp_res))


func _test_save_archive_precision_dedup_and_bounds(work_dir: String, failures: Array[String]) -> void:
	DirAccess.make_dir_recursive_absolute(work_dir)
	var save_dir := work_dir.path_join("saves")
	DirAccess.make_dir_recursive_absolute(save_dir)
	var valid_save_json := "{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"vars\":[0]}".to_utf8_buffer()

	# 1. Valid ZIP64 using disk_entries == 0xFFFF sentinel (while cd_total != 0xFFFF) must be parsed as ZIP64.
	var name_bytes := "save_01.json".to_utf8_buffer()
	var body_bytes := PackedByteArray([0x50, 0x4B, 0x03, 0x04])
	body_bytes.append_array(_u16le(20))
	body_bytes.append_array(_u16le(0x0800))
	body_bytes.append_array(_u16le(0))
	body_bytes.append_array(_u16le(0))
	body_bytes.append_array(_u16le(0))
	body_bytes.append_array(_u32le(_crc32(valid_save_json)))
	body_bytes.append_array(_u32le(valid_save_json.size()))
	body_bytes.append_array(_u32le(valid_save_json.size()))
	body_bytes.append_array(_u16le(name_bytes.size()))
	body_bytes.append_array(_u16le(0))
	body_bytes.append_array(name_bytes)
	body_bytes.append_array(valid_save_json)

	var cd_offset := body_bytes.size()
	var cd := PackedByteArray([0x50, 0x4B, 0x01, 0x02])
	cd.append_array(_u16le(45))
	cd.append_array(_u16le(45))
	cd.append_array(_u16le(0x0800))
	cd.append_array(_u16le(0))
	cd.append_array(_u16le(0))
	cd.append_array(_u16le(0))
	cd.append_array(_u32le(_crc32(valid_save_json)))
	cd.append_array(_u32le(valid_save_json.size()))
	cd.append_array(_u32le(valid_save_json.size()))
	cd.append_array(_u16le(name_bytes.size()))
	cd.append_array(_u16le(0))
	cd.append_array(_u16le(0))
	cd.append_array(_u16le(0))
	cd.append_array(_u16le(0))
	cd.append_array(_u32le(0))
	cd.append_array(_u32le(0))
	cd.append_array(name_bytes)

	var z64_off := cd_offset + cd.size()
	var z64_eocd := PackedByteArray([0x50, 0x4B, 0x06, 0x06])
	z64_eocd.append_array(_u32le(44))
	z64_eocd.append_array(_u32le(0))
	z64_eocd.append_array(_u16le(45))
	z64_eocd.append_array(_u16le(45))
	z64_eocd.append_array(_u32le(0))
	z64_eocd.append_array(_u32le(0))
	z64_eocd.append_array(_u32le(1))
	z64_eocd.append_array(_u32le(0))
	z64_eocd.append_array(_u32le(1))
	z64_eocd.append_array(_u32le(0))
	z64_eocd.append_array(_u32le(cd.size()))
	z64_eocd.append_array(_u32le(0))
	z64_eocd.append_array(_u32le(cd_offset))
	z64_eocd.append_array(_u32le(0))

	var z64_loc := PackedByteArray([0x50, 0x4B, 0x06, 0x07])
	z64_loc.append_array(_u32le(0))
	z64_loc.append_array(_u32le(z64_off))
	z64_loc.append_array(_u32le(0))
	z64_loc.append_array(_u32le(1))

	var eocd_disk_entries_sentinel := PackedByteArray([0x50, 0x4B, 0x05, 0x06])
	eocd_disk_entries_sentinel.append_array(_u16le(0))
	eocd_disk_entries_sentinel.append_array(_u16le(0))
	eocd_disk_entries_sentinel.append_array(_u16le(0xFFFF))
	eocd_disk_entries_sentinel.append_array(_u16le(1))
	eocd_disk_entries_sentinel.append_array(_u32le(cd.size()))
	eocd_disk_entries_sentinel.append_array(_u32le(cd_offset))
	eocd_disk_entries_sentinel.append_array(_u16le(0))

	var z64_de_bytes := PackedByteArray()
	z64_de_bytes.append_array(body_bytes)
	z64_de_bytes.append_array(cd)
	z64_de_bytes.append_array(z64_eocd)
	z64_de_bytes.append_array(z64_loc)
	z64_de_bytes.append_array(eocd_disk_entries_sentinel)
	var z64_de_zip := work_dir.path_join("z64_disk_entries_sentinel.zip")
	_write_bytes(z64_de_zip, z64_de_bytes)
	var z64_de_res: Dictionary = SaveTransferArchive.inspect_save_zip(z64_de_zip, save_dir, null)
	if not bool(z64_de_res.get("ok", false)):
		failures.append("disk_entries == 0xFFFF sentinel with valid ZIP64 EOCD must be accepted (got %s)" % str(z64_de_res))

	# 2. Duplicate ZIP entry names must be rejected.
	var dup_entry_zip := work_dir.path_join("dup_entry.zip")
	_write_bytes(dup_entry_zip, _build_stored_zip([
		{"name": "save_01.json", "data": valid_save_json},
		{"name": "save_01.json", "data": valid_save_json},
	]))
	var dup_entry_res: Dictionary = SaveTransferArchive.inspect_save_zip(dup_entry_zip, save_dir, null)
	if bool(dup_entry_res.get("ok", true)):
		failures.append("inspect_save_zip must reject duplicate ZIP entry names (got %s)" % str(dup_entry_res))

	# 3. Target slot collisions across different archive paths/formats must be rejected.
	var slot_coll_zip := work_dir.path_join("slot_collision.zip")
	_write_bytes(slot_coll_zip, _build_stored_zip([
		{"name": "a/save_02.json", "data": valid_save_json},
		{"name": "b/save_02.json", "data": valid_save_json},
	]))
	var slot_coll_res: Dictionary = SaveTransferArchive.inspect_save_zip(slot_coll_zip, save_dir, null)
	if bool(slot_coll_res.get("ok", true)):
		failures.append("inspect_save_zip must reject target slot collision across paths (got %s)" % str(slot_coll_res))

	var cross_fmt_coll_zip := work_dir.path_join("cross_fmt_collision.zip")
	_write_bytes(cross_fmt_coll_zip, _build_stored_zip([
		{"name": "save_03.json", "data": valid_save_json},
		{"name": "SaveData03.sav", "data": _make_synthetic_wolf_sav(64)},
	]))
	var cross_fmt_res: Dictionary = SaveTransferArchive.inspect_save_zip(cross_fmt_coll_zip, save_dir, null)
	if bool(cross_fmt_res.get("ok", true)):
		failures.append("inspect_save_zip must reject cross-format target slot collision save_03.json vs SaveData03.sav (got %s)" % str(cross_fmt_res))

	# 4. Invalid UTF-8 entry filename must be rejected.
	var bad_utf8_name := PackedByteArray([0x73, 0x61, 0x76, 0x65, 0xFF, 0x5F, 0x30, 0x31, 0x2E, 0x6A, 0x73, 0x6F, 0x6E])
	var bad_utf8_zip := work_dir.path_join("bad_utf8_name.zip")
	_write_bytes(bad_utf8_zip, _build_stored_zip([
		{"name_bytes": bad_utf8_name, "data": valid_save_json},
	]))
	var bad_utf8_res: Dictionary = SaveTransferArchive.inspect_save_zip(bad_utf8_zip, save_dir, null)
	if bool(bad_utf8_res.get("ok", true)) or not str(bad_utf8_res.get("error", "")).contains("UTF-8"):
		failures.append("inspect_save_zip must reject invalid UTF-8 entry filename (got %s)" % str(bad_utf8_res))

	# 5. Unix S_IFLNK symlink entry must be rejected.
	var symlink_zip := work_dir.path_join("unix_symlink.zip")
	_write_bytes(symlink_zip, _build_stored_zip([
		{"name": "save_01.json", "data": "/etc/passwd".to_utf8_buffer(), "version_made_by": 0x031E, "ext_attr": 0xA1FF0000},
	]))
	var symlink_res: Dictionary = SaveTransferArchive.inspect_save_zip(symlink_zip, save_dir, null)
	if bool(symlink_res.get("ok", true)) or not str(symlink_res.get("error", "")).contains("符号链接"):
		failures.append("inspect_save_zip must reject Unix S_IFLNK symlink entry (got %s)" % str(symlink_res))

	# 6. config.rpgsave must be skipped BEFORE decompressing/reading its bytes.
	#    Craft an entry whose compression method is unsupported (99) so any read_file() call fails/errors,
	#    combined with valid save_01.json -> inspect & apply must both succeed and never create config.rpgsave.
	var cfg_name := "config.rpgsave".to_utf8_buffer()
	var s1_name := "save_04.json".to_utf8_buffer()
	var bad_cfg_payload := "CORRUPT_NOT_DECOMPRESSED".to_utf8_buffer()
	var cfg_body := PackedByteArray([0x50, 0x4B, 0x03, 0x04])
	cfg_body.append_array(_u16le(20))
	cfg_body.append_array(_u16le(0x0800))
	cfg_body.append_array(_u16le(99))
	cfg_body.append_array(_u16le(0))
	cfg_body.append_array(_u16le(0))
	cfg_body.append_array(_u32le(0))
	cfg_body.append_array(_u32le(bad_cfg_payload.size()))
	cfg_body.append_array(_u32le(64))
	cfg_body.append_array(_u16le(cfg_name.size()))
	cfg_body.append_array(_u16le(0))
	cfg_body.append_array(cfg_name)
	cfg_body.append_array(bad_cfg_payload)

	var s1_off := cfg_body.size()
	cfg_body.append_array(PackedByteArray([0x50, 0x4B, 0x03, 0x04]))
	cfg_body.append_array(_u16le(20))
	cfg_body.append_array(_u16le(0x0800))
	cfg_body.append_array(_u16le(0))
	cfg_body.append_array(_u16le(0))
	cfg_body.append_array(_u16le(0))
	cfg_body.append_array(_u32le(_crc32(valid_save_json)))
	cfg_body.append_array(_u32le(valid_save_json.size()))
	cfg_body.append_array(_u32le(valid_save_json.size()))
	cfg_body.append_array(_u16le(s1_name.size()))
	cfg_body.append_array(_u16le(0))
	cfg_body.append_array(s1_name)
	cfg_body.append_array(valid_save_json)

	var cfg_cd_off := cfg_body.size()
	var cfg_cd := PackedByteArray([0x50, 0x4B, 0x01, 0x02])
	cfg_cd.append_array(_u16le(20))
	cfg_cd.append_array(_u16le(20))
	cfg_cd.append_array(_u16le(0x0800))
	cfg_cd.append_array(_u16le(99))
	cfg_cd.append_array(_u16le(0))
	cfg_cd.append_array(_u16le(0))
	cfg_cd.append_array(_u32le(0))
	cfg_cd.append_array(_u32le(bad_cfg_payload.size()))
	cfg_cd.append_array(_u32le(64))
	cfg_cd.append_array(_u16le(cfg_name.size()))
	cfg_cd.append_array(_u16le(0))
	cfg_cd.append_array(_u16le(0))
	cfg_cd.append_array(_u16le(0))
	cfg_cd.append_array(_u16le(0))
	cfg_cd.append_array(_u32le(0))
	cfg_cd.append_array(_u32le(0))
	cfg_cd.append_array(cfg_name)

	cfg_cd.append_array(PackedByteArray([0x50, 0x4B, 0x01, 0x02]))
	cfg_cd.append_array(_u16le(20))
	cfg_cd.append_array(_u16le(20))
	cfg_cd.append_array(_u16le(0x0800))
	cfg_cd.append_array(_u16le(0))
	cfg_cd.append_array(_u16le(0))
	cfg_cd.append_array(_u16le(0))
	cfg_cd.append_array(_u32le(_crc32(valid_save_json)))
	cfg_cd.append_array(_u32le(valid_save_json.size()))
	cfg_cd.append_array(_u32le(valid_save_json.size()))
	cfg_cd.append_array(_u16le(s1_name.size()))
	cfg_cd.append_array(_u16le(0))
	cfg_cd.append_array(_u16le(0))
	cfg_cd.append_array(_u16le(0))
	cfg_cd.append_array(_u16le(0))
	cfg_cd.append_array(_u32le(0))
	cfg_cd.append_array(_u32le(s1_off))
	cfg_cd.append_array(s1_name)

	var cfg_eocd := PackedByteArray([0x50, 0x4B, 0x05, 0x06])
	cfg_eocd.append_array(_u16le(0))
	cfg_eocd.append_array(_u16le(0))
	cfg_eocd.append_array(_u16le(2))
	cfg_eocd.append_array(_u16le(2))
	cfg_eocd.append_array(_u32le(cfg_cd.size()))
	cfg_eocd.append_array(_u32le(cfg_cd_off))
	cfg_eocd.append_array(_u16le(0))

	var cfg_zip := work_dir.path_join("skip_config_rpgsave.zip")
	var cfg_bytes := PackedByteArray()
	cfg_bytes.append_array(cfg_body)
	cfg_bytes.append_array(cfg_cd)
	cfg_bytes.append_array(cfg_eocd)
	_write_bytes(cfg_zip, cfg_bytes)
	var cfg_insp: Dictionary = SaveTransferArchive.inspect_save_zip(cfg_zip, save_dir, null)
	if not bool(cfg_insp.get("ok", false)):
		failures.append("inspect_save_zip must skip config.rpgsave before decompressing (got %s)" % str(cfg_insp))
	var cfg_apply: Dictionary = SaveTransferArchive.apply_save_zip(cfg_zip, save_dir, work_dir.path_join("bak"), null)
	if not bool(cfg_apply.get("ok", false)) or not FileAccess.file_exists(save_dir.path_join("save_04.json")) or FileAccess.file_exists(save_dir.path_join("config.rpgsave")):
		failures.append("apply_save_zip must skip config.rpgsave and import save_04.json (got %s)" % str(cfg_apply))

	# 7. Cumulative > 256 MiB decompressed limit must be rejected, and empty/truncated errors distinguished from oversize.
	var cum_entries: Array[Dictionary] = []
	for idx in range(9):
		cum_entries.append({
			"name": "save_%02d.json" % (idx + 1),
			"data": valid_save_json,
			"comp_size": 32,
			"uncomp_size": 30 * 1024 * 1024,
		})
	var cum_zip := work_dir.path_join("cum_over_256m.zip")
	_write_bytes(cum_zip, _build_stored_zip(cum_entries))
	var cum_res: Dictionary = SaveTransferArchive.inspect_save_zip(cum_zip, save_dir, null)
	if bool(cum_res.get("ok", true)) or not str(cum_res.get("error", "")).contains("256 MiB"):
		failures.append("inspect_save_zip must reject cumulative >256 MiB uncompressed bytes (got %s)" % str(cum_res))
	var cum_apply: Dictionary = SaveTransferArchive.apply_save_zip(cum_zip, save_dir, work_dir.path_join("bak"), null)
	if bool(cum_apply.get("ok", true)) or not str(cum_apply.get("error", "")).contains("256 MiB"):
		failures.append("apply_save_zip must reject cumulative >256 MiB uncompressed bytes (got %s)" % str(cum_apply))

	var empty_zip := work_dir.path_join("empty.zip")
	_write_bytes(empty_zip, PackedByteArray())
	var empty_res: Dictionary = SaveTransferArchive.inspect_save_zip(empty_zip, save_dir, null)
	if bool(empty_res.get("ok", true)) or not str(empty_res.get("error", "")).contains("空"):
		failures.append("inspect_save_zip must report empty error for 0-byte zip (got %s)" % str(empty_res))

	var trunc_zip := work_dir.path_join("trunc.zip")
	_write_bytes(trunc_zip, PackedByteArray([0x50, 0x4B, 0x03, 0x04, 0x14, 0x00]))
	var trunc_res: Dictionary = SaveTransferArchive.inspect_save_zip(trunc_zip, save_dir, null)
	if bool(trunc_res.get("ok", true)) or not (str(trunc_res.get("error", "")).contains("截断") or str(trunc_res.get("error", "")).contains("不完整")):
		failures.append("inspect_save_zip must distinguish truncated zip from 256 MiB limit error (got %s)" % str(trunc_res))


func _test_mobile_pairing_input_mod_lan_and_error_surfacing(work_dir: String, failures: Array[String]) -> void:
	DirAccess.make_dir_recursive_absolute(work_dir)
	var save_dir := work_dir.path_join("saves")
	var mods_dir := work_dir.path_join("mods")
	var dl_dir := work_dir.path_join("downloads")
	DirAccess.make_dir_recursive_absolute(save_dir)
	DirAccess.make_dir_recursive_absolute(mods_dir)
	DirAccess.make_dir_recursive_absolute(dl_dir)

	# 1. Create a valid Mod .zip inside mods_dir for peer Mod listing & streaming pull tests.
	var mod_zip_path := mods_dir.path_join("SampleColorMod.zip")
	var mod_zip_bytes := _make_valid_zip_bytes(work_dir.path_join("_tmp_mod.zip"), "Data/Picture/cg/sample.png", PackedByteArray([0x89, 0x50, 0x4E, 0x47]))
	_write_bytes(mod_zip_path, mod_zip_bytes)
	var hidden_save_zip_path := mods_dir.path_join("HiddenSaveBackup.zip")
	var hidden_save_zip_bytes := _make_valid_zip_bytes(work_dir.path_join("_tmp_hidden_save.zip"), "save_01.json", "{\"slot\":1}".to_utf8_buffer())
	_write_bytes(hidden_save_zip_path, hidden_save_zip_bytes)

	# 2. LanSaveUploadServer mod mode HTML, /api/peer/mods auth & listing, path-traversal reject, and LanPeerClient streaming download.
	var srv: Object = _LanSaveUploadServer.new()
	srv.call("SetStagingRoot", work_dir.path_join("srv_stage"))
	srv.call("SetSaveDirectory", save_dir)
	srv.call("SetModsDirectory", mods_dir)
	srv.call("SetTransferMode", "mod")
	if int(srv.call("GetShareableModCount")) != 1:
		failures.append("GetShareableModCount must report 1 shareable .zip mod (got %d)" % int(srv.call("GetShareableModCount")))
	var start_res: Dictionary = srv.call("StartServer")
	if not bool(start_res.get("ok", false)):
		failures.append("LanSaveUploadServer failed to start for mod peer test: %s" % str(start_res))
		return
	var port := int(start_res.get("port", 0))
	var token := str(start_res.get("token", ""))

	var mod_page := _http_exchange(port, ("GET /?token=%s HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n" % token).to_utf8_buffer())
	var page_body := str(mod_page.get("body", ""))
	if int(mod_page.get("status", 0)) != 200 or not page_body.contains("局域网导入 Mod") or not page_body.contains("accept=\".zip\""):
		failures.append("Mod mode LAN upload page must render Mod title and .zip filter (status=%s)" % str(mod_page.get("status", 0)))

	# Unauthenticated / wrong PIN to /api/peer/mods must return 403.
	var unauth_mods := _http_exchange(port, "GET /api/peer/mods HTTP/1.1\r\nHost: 127.0.0.1\r\nX-Pairing-Pin: 000000\r\nConnection: close\r\n\r\n".to_utf8_buffer())
	if int(unauth_mods.get("status", 0)) != 403:
		failures.append("GET /api/peer/mods with invalid PIN must return 403 (got %s)" % str(unauth_mods))

	# Authenticated /api/peer/mods with X-Pairing-Pin returns sanitized mod list without host paths or save-backup zips.
	var auth_mods := _http_exchange(port, ("GET /api/peer/mods HTTP/1.1\r\nHost: 127.0.0.1\r\nX-Pairing-Pin: %s\r\nConnection: close\r\n\r\n" % token).to_utf8_buffer())
	var mods_body := str(auth_mods.get("body", ""))
	if int(auth_mods.get("status", 0)) != 200 or not mods_body.contains("SampleColorMod.zip") or mods_body.contains("HiddenSaveBackup.zip") or mods_body.contains(work_dir):
		failures.append("GET /api/peer/mods must list SampleColorMod.zip and omit HiddenSaveBackup.zip without leaking host paths (got %s)" % str(auth_mods))

	# Direct download of a save-backup .zip placed in mods/ must be rejected with 404 (matching /api/peer/mods filter).
	var hidden_dl := _http_exchange(port, ("GET /api/peer/mods/download?name=HiddenSaveBackup.zip HTTP/1.1\r\nHost: 127.0.0.1\r\nX-Pairing-Pin: %s\r\nConnection: close\r\n\r\n" % token).to_utf8_buffer())
	if int(hidden_dl.get("status", 0)) != 404:
		failures.append("GET /api/peer/mods/download for save-signature zip must return 404 (got %s)" % str(hidden_dl))

	# Path traversal on /api/peer/mods/download must return 400.
	var trav_res := _http_exchange(port, ("GET /api/peer/mods/download?name=..%%2Fsecret.zip HTTP/1.1\r\nHost: 127.0.0.1\r\nX-Pairing-Pin: %s\r\nConnection: close\r\n\r\n" % token).to_utf8_buffer())
	if int(trav_res.get("status", 0)) != 400:
		failures.append("GET /api/peer/mods/download with traversal name must return 400 (got %s)" % str(trav_res))

	# LanPeerClient fetches peer mod list and streams download.
	var client: Object = _LanPeerClient.new()
	client.call("SetAllowLoopbackForTesting", true)
	if not bool(client.call("StartFetchPeerModList", "127.0.0.1", port, token)):
		failures.append("LanPeerClient.StartFetchPeerModList failed to start")
	var list_res: Dictionary = {}
	for _i in range(60):
		await get_tree().process_frame
		list_res = client.call("PollPullResult")
		if not list_res.is_empty():
			break
	if not bool(list_res.get("ok", false)) or str(list_res.get("kind", "")) != "mod_list" or not str(list_res.get("mods_json", "")).contains("SampleColorMod.zip"):
		failures.append("LanPeerClient must fetch peer mod list cleanly (got %s)" % str(list_res))

	if not bool(client.call("StartDownloadPeerMod", "127.0.0.1", port, token, "SampleColorMod.zip", dl_dir)):
		failures.append("LanPeerClient.StartDownloadPeerMod failed to start")
	var dl_res: Dictionary = {}
	for _i in range(60):
		await get_tree().process_frame
		dl_res = client.call("PollPullResult")
		if not dl_res.is_empty():
			break
	var dl_path := str(dl_res.get("downloaded_path", ""))
	if not bool(dl_res.get("ok", false)) or str(dl_res.get("kind", "")) != "mod_download" or not FileAccess.file_exists(dl_path):
		failures.append("LanPeerClient must stream-download peer mod .zip (got %s)" % str(dl_res))
	srv.call("StopServer")

	# 3. Overlay checks: pairing code LineEdit mobile touch focus & digit filter, Mod LAN mode UI, and native error surfacing.
	var ov: PlayOverlays = PlayOverlays.new()
	add_child(ov)
	await get_tree().process_frame
	ov._lan_staging_root_override = work_dir.path_join("ov_stage")
	var mock_srv := MockLanServer.new()
	ov._lan_server = mock_srv
	ov._mods_dir = mods_dir
	ov.open_lan_qr_transfer("mod")
	await get_tree().process_frame
	if ov.lan_transfer_mode() != "mod" or ov._transfer_title == null or ov._transfer_title.text != "局域网导入 Mod":
		failures.append("open_lan_qr_transfer('mod') must set Mod mode title '局域网导入 Mod'")
	var le: LineEdit = ov._lan_peer_code_input
	if le == null or not le.virtual_keyboard_enabled or le.virtual_keyboard_type != LineEdit.KEYBOARD_TYPE_NUMBER \
			or le.focus_mode != Control.FOCUS_ALL or le.mouse_filter != Control.MOUSE_FILTER_STOP:
		failures.append("_lan_peer_code_input must enable numeric virtual keyboard, FOCUS_ALL, and MOUSE_FILTER_STOP")
	le.text = "12ab34"
	ov._on_lan_peer_code_changed(le.text)
	if le.text != "1234":
		failures.append("_lan_peer_code_input must filter non-digits (got '%s')" % le.text)
	le.text = "12345678"
	ov._on_lan_peer_code_changed(le.text)
	if le.text != "123456":
		failures.append("_lan_peer_code_input must cap at 6 digits (got '%s')" % le.text)
	var le_rect := le.get_global_rect()
	var touch_in := InputEventScreenTouch.new()
	touch_in.index = 0
	touch_in.pressed = true
	touch_in.position = le_rect.get_center()
	ov._input(touch_in)
	if not le.has_focus():
		failures.append("Screen touch inside _lan_peer_code_input must grab focus")
	var touch_out := InputEventScreenTouch.new()
	touch_out.index = 0
	touch_out.pressed = true
	touch_out.position = Vector2(4.0, 4.0)
	ov._input(touch_out)
	if le.has_focus():
		failures.append("Screen touch outside _lan_peer_code_input must release focus")
	ov.close_lan_qr_view()
	if not ov._mods_open:
		failures.append("Closing Mod LAN view must return directly to Mod Manager")

	# Android Mod picker prefers launch_mod_file_picker() and surfaces import_failed reason in _mods_status_label.
	var mock_android := MockAndroidImporter.new()
	ov._android_feature_override = 1
	ov._ios_feature_override = 0
	ov._android_importer_override = mock_android
	ov._on_mod_import_pressed()
	if mock_android.mod_picker_calls != 1 or mock_android.picker_calls != 0:
		failures.append("Android Mod import must prefer launch_mod_file_picker() over launch_smart_file_picker()")
	mock_android.import_failed.emit("文件超过 512 MiB 上限")
	if ov._mods_status_label == null or not ov._mods_status_label.text.contains("512 MiB"):
		failures.append("Android import_failed signal must surface failure reason in _mods_status_label (got %s)" % (ov._mods_status_label.text if ov._mods_status_label != null else "null"))

	# Mod import empty batch with warning surfaces redacted warning in _mods_status_label.
	ov.present_mod_import_batch({"batch_id": "err_batch_1", "files": [], "warnings": ["不是有效的 .zip 压缩包"]})
	if ov._mods_status_label == null or not ov._mods_status_label.text.contains("不是有效的 .zip"):
		failures.append("present_mod_import_batch must surface warning reason when files is empty")

	ov.close_mod_manager()
	remove_child(ov)
	ov.queue_free()
	await get_tree().process_frame
	mock_srv.free()
	mock_android.free()


## The fallback FileDialog routes by the recorded mode, mirroring the native dialog callback.
func _test_file_dialog_routing_and_ownership(work_dir: String, failures: Array[String]) -> void:
	var picker_dir := OS.get_temp_dir().path_join("lwsmf-picker-%d-%d" % [OS.get_process_id(), Time.get_ticks_usec()])
	if DirAccess.make_dir_absolute(picker_dir) != OK:
		failures.append("could not create the temporary picker directory")
		return
	var overlays = _PlayOverlays.new()
	add_child(overlays)
	var save_dir := work_dir.path_join("saves")
	DirAccess.make_dir_recursive_absolute(save_dir)
	var mod_dir := picker_dir.path_join("Lwsmf-import-original")
	DirAccess.make_dir_absolute(mod_dir)
	var zip_path := mod_dir.path_join("probe_mod.zip")
	_write_bytes(zip_path, "PK".to_utf8_buffer())

	var bridge := MockModsBridge.new()
	overlays._mods_bridge = bridge
	overlays.open_save_transfer(save_dir, null)

	var original := picker_dir.path_join("saves.zip")
	_write_single_entry_zip(original, "save_01.json", "{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"vars\":[0]}".to_utf8_buffer())
	if _PlayOverlays._is_ios_import_temp_path(original):
		failures.append("the OS temp directory alone must not identify an iOS picker copy")
	overlays._file_dialog_mode = "import_any"
	overlays._on_file_dialog_file_selected(original)
	var snapshot: String = overlays._pending_import_path
	if snapshot == original or not overlays._pending_import_is_temp or not FileAccess.file_exists(snapshot) \
			or FileAccess.get_file_as_bytes(snapshot) != FileAccess.get_file_as_bytes(original):
		failures.append("desktop FileDialog must own a separate copy of a save selected in the OS temp directory")
	overlays._cancel_pending_import()
	if FileAccess.file_exists(snapshot) or SaveTransferArchive._is_active_transfer_path(snapshot):
		failures.append("cancelling import must remove and unregister the desktop snapshot")
	if not FileAccess.file_exists(original):
		failures.append("cancelling import deleted the selected save archive")

	var picker := MockIosImportPicker.new()
	picker.source = original
	picker.staging_dir = picker_dir.path_join("Lwsmf-import-staged")
	overlays._ios_picker = picker
	overlays._ios_picker_mode = "import"
	overlays.poll_ios_file_picker()
	if not overlays._pending_import_is_temp or not FileAccess.file_exists(overlays._pending_import_path):
		failures.append("a staged archive must stay available until the pending import ends")
	overlays._on_native_file_dialog_result(true, PackedStringArray([original]), 0)
	snapshot = overlays._pending_import_path
	if DirAccess.dir_exists_absolute(picker.staging_dir) or not overlays._pending_import_is_temp \
			or snapshot == original or not FileAccess.file_exists(snapshot):
		failures.append("replacing a picker copy must release its directory and transfer ownership to the desktop snapshot")
	overlays._confirm_single_slot_import()
	if FileAccess.file_exists(snapshot) or SaveTransferArchive._is_active_transfer_path(snapshot):
		failures.append("confirming a desktop import must remove and unregister the replacement snapshot")
	if not FileAccess.file_exists(save_dir.path_join("save_01.json")) or not FileAccess.file_exists(original):
		failures.append("completing a desktop import must write the slot and preserve the original archive")

	overlays._ios_picker_mode = "import"
	overlays.poll_ios_file_picker()
	overlays._transfer_selected_slot = 2
	overlays._confirm_single_slot_import()
	if not FileAccess.file_exists(save_dir.path_join("save_02.json")) or DirAccess.dir_exists_absolute(picker.staging_dir):
		failures.append("confirming an iOS import must write the slot and release the picker directory")

	overlays._file_dialog_mode = "import_mod_zip"
	overlays._mods_open = true
	overlays._on_file_dialog_file_selected(zip_path)
	if bridge.import_calls.size() != 1:
		failures.append("fallback FileDialog import_mod_zip must route to the Mod ZIP importer (calls=%d)" % bridge.import_calls.size())
	elif str((bridge.import_calls[0] as Dictionary).get("zip_path", "")) != zip_path:
		failures.append("fallback FileDialog must forward the selected path to the Mod ZIP importer")
	if not FileAccess.file_exists(zip_path):
		failures.append("a desktop Mod ZIP must survive even in a directory named like an iOS import")

	picker.source = zip_path
	overlays._ios_picker_mode = "import_mod"
	overlays.poll_ios_file_picker()
	if bridge.import_calls.size() != 2 or DirAccess.dir_exists_absolute(picker.staging_dir):
		failures.append("finishing a Mod import must remove the iOS picker copy and its directory")

	bridge.import_calls.clear()
	overlays._file_dialog_mode = "import_any"
	overlays._mods_open = false
	overlays.close_save_transfer()
	overlays._on_file_dialog_file_selected(zip_path)
	if not bridge.import_calls.is_empty():
		failures.append("fallback FileDialog must route non-Mod modes away from the Mod ZIP importer")

	overlays.queue_free()
	await get_tree().process_frame
	bridge.free()
	_remove_tree(picker_dir)


func _test_transfer_and_modal_hardening(work_dir: String, failures: Array[String]) -> void:
	DirAccess.make_dir_recursive_absolute(work_dir)
	var save_dir := work_dir.path_join("saves")
	DirAccess.make_dir_recursive_absolute(save_dir)

	# Safe area calculation subtracts desktop window origin before computing insets.
	var offset_insets: Dictionary = _GameRoot.safe_area_insets(
		Vector2i(1280, 720), Rect2i(0, 40, 1920, 1040), Vector2i(1024, 576), false, Vector2i(0, 100)
	)
	if float(offset_insets.get("top", -1.0)) != 0.0:
		failures.append("safe_area_insets must subtract window position so top cutout above window yields 0 inset (got %s)" % str(offset_insets))

	# stage_uri_to_temp_file honors explicit max_bytes limit.
	var sample_file := work_dir.path_join("sample.zip")
	var sample_bytes := PackedByteArray()
	sample_bytes.resize(128)
	sample_bytes.fill(0x41)
	_write_bytes(sample_file, sample_bytes)
	var stage_dir := work_dir.path_join("stage")
	if not SaveTransferArchive.stage_uri_to_temp_file(sample_file, stage_dir, 64).is_empty():
		failures.append("stage_uri_to_temp_file must reject files exceeding custom max_bytes")
	var staged_ok := SaveTransferArchive.stage_uri_to_temp_file(sample_file, stage_dir, 256)
	if staged_ok.is_empty():
		failures.append("stage_uri_to_temp_file must accept files within custom max_bytes")
	elif FileAccess.file_exists(staged_ok):
		DirAccess.remove_absolute(staged_ok)

	# unique_backup_path produces distinct archive filenames back-to-back.
	var bak_a := SaveTransferArchive.unique_backup_path(work_dir)
	var bak_b := SaveTransferArchive.unique_backup_path(work_dir)
	if bak_a == bak_b:
		failures.append("unique_backup_path must generate unique names for consecutive calls")

	# cleanup_stale_transfer_caches cleans export prefixes while preserving active paths.
	var transfer_cache := ProjectSettings.globalize_path("user://cache/transfer")
	DirAccess.make_dir_recursive_absolute(transfer_cache)
	var stale_export := transfer_cache.path_join("export_stale_probe.zip")
	var stale_single := transfer_cache.path_join("single_export_stale_probe.sav")
	var stale_r24 := transfer_cache.path_join("r24_b1_export_stale_probe.txt")
	var active_export := transfer_cache.path_join("export_active_probe.zip")
	for p in [stale_export, stale_single, stale_r24, active_export]:
		_write_bytes(p, sample_bytes)
	SaveTransferArchive.register_active_transfer_path(active_export)
	SaveTransferArchive.cleanup_stale_transfer_caches(save_dir)
	SaveTransferArchive.unregister_active_transfer_path(active_export)
	if FileAccess.file_exists(stale_export) or FileAccess.file_exists(stale_single) or FileAccess.file_exists(stale_r24):
		failures.append("cleanup_stale_transfer_caches must clean export_*, single_export_*, and r24_b1_export_* files")
	if not FileAccess.file_exists(active_export):
		failures.append("cleanup_stale_transfer_caches must skip registered active task paths")
	else:
		DirAccess.remove_absolute(active_export)

	# ZIP preflight rejects mismatched local header uncompressed size.
	var valid_zip := work_dir.path_join("valid_hdr.zip")
	var packer := ZIPPacker.new()
	if packer.open(valid_zip) == OK:
		packer.start_file("save_01.json")
		packer.write_file("{\"ok\":1}".to_utf8_buffer())
		packer.close_file()
		packer.close()
	var zbytes := FileAccess.get_file_as_bytes(valid_zip)
	if zbytes.size() > 30 and zbytes[0] == 0x50 and zbytes[1] == 0x4B and zbytes[2] == 0x03 and zbytes[3] == 0x04:
		var flags := int(zbytes[6]) | (int(zbytes[7]) << 8)
		if (flags & 0x08) == 0:
			zbytes[22] = (zbytes[22] + 1) & 0xFF
			var bad_zip := work_dir.path_join("bad_lfh.zip")
			_write_bytes(bad_zip, zbytes)
			var bad_res := SaveTransferArchive.inspect_save_zip(bad_zip, save_dir, null)
			if bool(bad_res.get("ok", false)):
				failures.append("inspect_save_zip must reject local header vs central directory uncomp_size mismatch")

	# Deflate bomb with forged small uncomp_size (both normal LFH and data-descriptor flags & 0x08)
	# must be rejected via bounded streaming inflation without allocating the full expanded payload.
	var bomb_plain := PackedByteArray()
	bomb_plain.resize(40 * 1024 * 1024)
	var bomb_zlib := bomb_plain.compress(FileAccess.COMPRESSION_DEFLATE)
	var bomb_raw_deflate := bomb_zlib.slice(2, bomb_zlib.size() - 4)
	var bomb_forged_zip := work_dir.path_join("deflate_forged_bomb.zip")
	_write_bytes(bomb_forged_zip, _build_deflate_zip("save_01.json", bomb_raw_deflate, 128, _crc32(bomb_plain), false))
	var bomb_forged_res := SaveTransferArchive.inspect_save_zip(bomb_forged_zip, save_dir, null)
	if bool(bomb_forged_res.get("ok", false)):
		failures.append("inspect_save_zip must reject Deflate ZIP bomb with forged small uncomp_size")

	var bomb_dd_zip := work_dir.path_join("deflate_dd_bomb.zip")
	_write_bytes(bomb_dd_zip, _build_deflate_zip("save_01.json", bomb_raw_deflate, 128, _crc32(bomb_plain), true))
	var bomb_dd_res := SaveTransferArchive.inspect_save_zip(bomb_dd_zip, save_dir, null)
	if bool(bomb_dd_res.get("ok", false)):
		failures.append("inspect_save_zip must reject data-descriptor Deflate ZIP bomb with forged small uncomp_size")

	# Valid Deflate ZIP with data-descriptor (flags & 0x08) must still inspect cleanly.
	var legit_json := "{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"slot\":1,\"variables\":{},\"switches\":{}}".to_utf8_buffer()
	var legit_zlib := legit_json.compress(FileAccess.COMPRESSION_DEFLATE)
	var legit_raw_deflate := legit_zlib.slice(2, legit_zlib.size() - 4)
	var legit_dd_zip := work_dir.path_join("deflate_dd_valid.zip")
	_write_bytes(legit_dd_zip, _build_deflate_zip("save_01.json", legit_raw_deflate, legit_json.size(), _crc32(legit_json), true))
	var legit_dd_res := SaveTransferArchive.inspect_save_zip(legit_dd_zip, save_dir, null)
	if not bool(legit_dd_res.get("ok", false)):
		failures.append("inspect_save_zip must accept valid Deflate ZIP with data-descriptor (got %s)" % str(legit_dd_res))

	# Modals clamp within safe area, step back wizard views, and keep export tokens isolated.
	var overlays = _PlayOverlays.new()
	add_child(overlays)
	overlays._touch_ui_enabled = false
	overlays.open_save_transfer(save_dir, null)
	overlays.apply_safe_area({"left": 90.0, "top": 60.0, "right": 90.0, "bottom": 60.0})
	if overlays._transfer_root != null:
		var panel: Control = null
		for ch in overlays._transfer_root.get_children():
			if ch is PanelContainer:
				panel = ch as Control
				break
		if panel != null:
			var pr := Rect2(panel.position, panel.size)
			if pr.position.x < 89.9 or pr.position.y < 59.9 or pr.end.x > 1024.0 - 89.9 or pr.end.y > 576.0 - 59.9:
				failures.append("centered modal must clamp strictly inside safe area (got %s)" % str(pr))

	overlays._set_transfer_view("export_step2")
	overlays.close_topmost_modal()
	if overlays.save_transfer_view() != "export_step1":
		failures.append("close_topmost_modal on export_step2 must step back to export_step1 (got %s)" % overlays.save_transfer_view())
	overlays.close_topmost_modal()
	if overlays.save_transfer_view() != "main" or not overlays._transfer_open:
		failures.append("close_topmost_modal on export_step1 must step back to main without closing modal")

	# Stale token callback must not delete the newer active Android export temp dir.
	var old_dir := work_dir.path_join("android_export_old")
	var new_dir := work_dir.path_join("android_export_new")
	DirAccess.make_dir_recursive_absolute(old_dir)
	DirAccess.make_dir_recursive_absolute(new_dir)
	overlays._android_export_temp_dir = old_dir
	overlays._set_android_export_state(true, "save", 10)
	overlays._retire_active_android_export(10)
	overlays._android_export_temp_dir = new_dir
	overlays._set_android_export_state(true, "save", 11)
	overlays._on_android_save_exported_for_token(10, "stale")
	if DirAccess.dir_exists_absolute(old_dir):
		failures.append("stale Android export callback must clean its own retired dir")
	if not DirAccess.dir_exists_absolute(new_dir) or not bool(overlays._android_export_state_snapshot().get("in_flight", false)):
		failures.append("stale Android export callback must not disturb newer active export")
	overlays._on_android_save_exported_for_token(11, "ok")

	# Tokenized Android plugin signal wiring passes export_token and ignores stale callbacks over signals.
	var tok_imp := MockTokenizedAndroidImporter.new()
	overlays._android_feature_override = 1
	overlays._ios_feature_override = 0
	overlays._android_importer_override = tok_imp
	var save_src := save_dir.path_join("save_01.json")
	_write_bytes(save_src, "{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"slot\":1,\"variables\":{},\"switches\":{}}".to_utf8_buffer())
	overlays._open_export_step2("single", 1)
	overlays._on_export_format_chosen("native.json")
	overlays._execute_android_sharesheet_export()
	if tok_imp.share_calls.size() != 1 or int(tok_imp.share_calls[0].get("token", 0)) <= 0:
		failures.append("tokenized sharesheet export must pass positive export_token (calls=%s)" % str(tok_imp.share_calls))
	else:
		var tok1 := int(tok_imp.share_calls[0].get("token", 0))
		var dir1: String = overlays._android_export_temp_dir
		overlays._retire_active_android_export(tok1)
		overlays._execute_android_local_export()
		if tok_imp.local_export_calls.size() != 1 or int(tok_imp.local_export_calls[0].get("token", 0)) <= tok1:
			failures.append("tokenized local export must pass incremented export_token (calls=%s)" % str(tok_imp.local_export_calls))
		else:
			var tok2 := int(tok_imp.local_export_calls[0].get("token", 0))
			var dir2: String = overlays._android_export_temp_dir
			tok_imp.save_export_failed_with_token.emit("late failure", tok1)
			if DirAccess.dir_exists_absolute(dir1):
				failures.append("stale save_export_failed_with_token signal must clean retired export dir")
			if not DirAccess.dir_exists_absolute(dir2) or not bool(overlays._android_export_state_snapshot().get("in_flight", false)):
				failures.append("stale save_export_failed_with_token signal must not disturb active export")
			tok_imp.save_exported_with_token.emit("saved ok", tok2)
			if DirAccess.dir_exists_absolute(dir2) or bool(overlays._android_export_state_snapshot().get("in_flight", false)):
				failures.append("matching save_exported_with_token signal must complete and clean active export")
	overlays._disconnect_android_export_signals()
	overlays._android_importer_override = null
	overlays._android_feature_override = -1
	overlays._ios_feature_override = -1
	tok_imp.free()

	# _reject_if_ios_picker_busy reports to _mods_status_label when requested for mods.
	var mod_bridge := MockModsBridge.new()
	overlays.open_mod_manager(work_dir.path_join("mods"), mod_bridge, false, false, save_dir, null, false)
	overlays._ios_picker_mode = "import"
	if not overlays._reject_if_ios_picker_busy("mods"):
		failures.append("_reject_if_ios_picker_busy must return true while picker active")
	elif overlays._mods_status_label == null or not overlays._mods_status_label.text.contains("请先完成或取消"):
		failures.append("_reject_if_ios_picker_busy('mods') must report to _mods_status_label")
	overlays._ios_picker_mode = ""

	# _on_mod_import_pressed resets _mods_picker_active when launcher fails.
	overlays._android_feature_override = 1
	overlays._ios_feature_override = 0
	var bad_imp := MockAndroidImporter.new()
	bad_imp.next_mod_picker_result = false
	bad_imp.next_picker_result = false
	overlays._android_importer_override = bad_imp
	overlays._on_mod_import_pressed()
	if overlays._mods_picker_active:
		failures.append("_on_mod_import_pressed must reset _mods_picker_active=false on early return")
	overlays._android_importer_override = null
	overlays._android_feature_override = -1
	overlays._ios_feature_override = -1
	bad_imp.free()

	# Env var helper prefers uppercase LWSMF_* over legacy LWsmf_* (distinct names on case-insensitive Windows).
	OS.set_environment("LWSMF_HARDEN_UPPER_ONLY", "upper")
	if _GameRoot._env_value("LWSMF_HARDEN_UPPER_ONLY", "LWsmf_HARDEN_LEGACY_MISSING") != "upper":
		failures.append("_env_value must prefer uppercase LWSMF_* env var")
	OS.set_environment("LWsmf_HARDEN_LEGACY_ONLY", "legacy")
	if _GameRoot._env_value("LWSMF_HARDEN_UPPER_MISSING", "LWsmf_HARDEN_LEGACY_ONLY") != "legacy":
		failures.append("_env_value must fall back to legacy LWsmf_* env var")
	OS.set_environment("LWSMF_HARDEN_UPPER_ONLY", "")
	OS.set_environment("LWsmf_HARDEN_LEGACY_ONLY", "")

	# poll_lan_upload_server returns early outside the scene tree.
	overlays.close_mod_manager()
	overlays._mods_bridge = null
	mod_bridge.free()
	overlays.close_save_transfer()
	var detached_ov = _PlayOverlays.new()
	detached_ov._lan_server_active = true
	detached_ov.poll_lan_upload_server()
	detached_ov.free()

	overlays.queue_free()
	await get_tree().process_frame


func _remove_tree(dir_path: String) -> void:
	var dir := DirAccess.open(dir_path)
	if dir == null:
		return
	dir.include_hidden = true
	dir.list_dir_begin()
	var entry := dir.get_next()
	while entry != "":
		if entry != "." and entry != "..":
			var child := dir_path.path_join(entry)
			if dir.current_is_dir():
				_remove_tree(child)
			else:
				DirAccess.remove_absolute(child)
		entry = dir.get_next()
	dir.list_dir_end()
	DirAccess.remove_absolute(dir_path)


func _create_dir_link(link_path: String, target_path: String) -> bool:
	if OS.get_name() == "Windows":
		var link_win := link_path.replace("/", "\\")
		var target_win := target_path.replace("/", "\\")
		var out: Array = []
		var rc := OS.execute("cmd.exe", ["/c", "mklink", "/J", link_win, target_win], out, true)
		return rc == 0
	var posix_out: Array = []
	return OS.execute("ln", ["-s", target_path, link_path], posix_out, true) == 0


func _remove_dir_link(link_path: String) -> void:
	if OS.get_name() == "Windows":
		var out: Array = []
		OS.execute("cmd.exe", ["/c", "rmdir", link_path.replace("/", "\\")], out, true)
	else:
		DirAccess.remove_absolute(link_path)


func _create_file_link(link_path: String, target_path: String) -> bool:
	if OS.get_name() == "Windows":
		var link_win := link_path.replace("/", "\\")
		var target_win := target_path.replace("/", "\\")
		var out: Array = []
		var rc := OS.execute("cmd.exe", ["/c", "mklink", link_win, target_win], out, true)
		return rc == 0
	var posix_out: Array = []
	return OS.execute("ln", ["-s", target_path, link_path], posix_out, true) == 0


func _build_deflate_zip(entry_name: String, raw_deflate: PackedByteArray, declared_uncomp_size: int, crc: int, use_data_descriptor: bool) -> PackedByteArray:
	var name_bytes := entry_name.to_utf8_buffer()
	var flags := 0x0808 if use_data_descriptor else 0x0800
	var lfh_crc := 0 if use_data_descriptor else crc
	var lfh_comp := 0 if use_data_descriptor else raw_deflate.size()
	var lfh_uncomp := 0 if use_data_descriptor else declared_uncomp_size

	var body := PackedByteArray([0x50, 0x4B, 0x03, 0x04])
	body.append_array(_u16le(20))
	body.append_array(_u16le(flags))
	body.append_array(_u16le(8))
	body.append_array(_u16le(0))
	body.append_array(_u16le(0))
	body.append_array(_u32le(lfh_crc))
	body.append_array(_u32le(lfh_comp))
	body.append_array(_u32le(lfh_uncomp))
	body.append_array(_u16le(name_bytes.size()))
	body.append_array(_u16le(0))
	body.append_array(name_bytes)
	body.append_array(raw_deflate)
	if use_data_descriptor:
		body.append_array(PackedByteArray([0x50, 0x4B, 0x07, 0x08]))
		body.append_array(_u32le(crc))
		body.append_array(_u32le(raw_deflate.size()))
		body.append_array(_u32le(declared_uncomp_size))

	var cd_offset := body.size()
	var cd := PackedByteArray([0x50, 0x4B, 0x01, 0x02])
	cd.append_array(_u16le(20))
	cd.append_array(_u16le(20))
	cd.append_array(_u16le(flags))
	cd.append_array(_u16le(8))
	cd.append_array(_u16le(0))
	cd.append_array(_u16le(0))
	cd.append_array(_u32le(crc))
	cd.append_array(_u32le(raw_deflate.size()))
	cd.append_array(_u32le(declared_uncomp_size))
	cd.append_array(_u16le(name_bytes.size()))
	cd.append_array(_u16le(0))
	cd.append_array(_u16le(0))
	cd.append_array(_u16le(0))
	cd.append_array(_u16le(0))
	cd.append_array(_u32le(0))
	cd.append_array(_u32le(0))
	cd.append_array(name_bytes)

	var eocd := PackedByteArray([0x50, 0x4B, 0x05, 0x06])
	eocd.append_array(_u16le(0))
	eocd.append_array(_u16le(0))
	eocd.append_array(_u16le(1))
	eocd.append_array(_u16le(1))
	eocd.append_array(_u32le(cd.size()))
	eocd.append_array(_u32le(cd_offset))
	eocd.append_array(_u16le(0))

	var out := PackedByteArray()
	out.append_array(body)
	out.append_array(cd)
	out.append_array(eocd)
	return out


func _test_import_backup_and_export_failure_guards(temp_root: String, failures: Array[String]) -> void:
	DirAccess.make_dir_recursive_absolute(temp_root)

	var old_dir := temp_root.path_join("protected")
	var old_file := old_dir.path_join("System.json")
	var incoming := temp_root.path_join("incoming.json")
	var blocked := temp_root.path_join("blocked")
	SaveTransferArchive.write_text_atomic(old_file, '{"vars":[1]}')
	SaveTransferArchive.write_text_atomic(incoming, '{"vars":[2]}')
	SaveTransferArchive.write_text_atomic(blocked, "file")
	var guard := _PlayOverlays.new()
	guard._transfer_save_dir = old_dir
	var res_guard := guard._apply_multi_batch_items([{
		"kind": "system", "path": incoming, "leaf": "System.json",
		"info": {"format_id": "native.json"},
	}], blocked)
	guard.free()
	if res_guard.ok or res_guard.count != 0 or not str(res_guard.error).contains("自动备份失败") \
			or str(res_guard.error).contains(temp_root) or FileAccess.get_file_as_string(old_file) != '{"vars":[1]}':
		failures.append("failed auto-backup must abort overwrite and preserve existing saves")

	var pack_dir := temp_root.path_join("incomplete")
	var part := temp_root.path_join("partial.zip")
	SaveTransferArchive.write_text_atomic(pack_dir.path_join("save_01.json"), '{"vars":[1]}')
	var packed := SaveTransferZipCodec.pack_files_to_zip(
		pack_dir, PackedStringArray(["save_01.json", "save_02.json"]), part)
	if packed.ok or packed.count != 0 or str(packed.error).is_empty() or FileAccess.file_exists(part):
		failures.append("missing source file must fail ZIP packing and remove partial archive")

	var uri_dir := temp_root.path_join("uri_saves")
	var payload := '{"vars":[7]}'
	SaveTransferArchive.write_text_atomic(uri_dir.path_join("save_01.json"), payload)
	var failed := SaveTransferArchive.export_saves_zip(uri_dir, "content://invalid/private.zip")
	var copy := str(failed.get("recovery_path", ""))
	var reader := ZIPReader.new()
	SaveTransferArchive.cleanup_stale_transfer_caches()
	if failed.ok or not failed.get("recovery_kept", false) or not copy.begins_with("user://exports/recovery/") \
			or str(failed.error).contains("content://") or not str(failed.error).contains(copy) \
			or reader.open(copy) != OK:
		failures.append("failed URI export must keep readable recovery ZIP and show redacted path")
	else:
		if reader.read_file("save_01.json") != payload.to_utf8_buffer():
			failures.append("recovery ZIP must preserve original save bytes")
		reader.close()
		DirAccess.remove_absolute(ProjectSettings.globalize_path(copy))

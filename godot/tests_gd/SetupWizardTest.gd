extends Node
## M5 setup wizard unit test: validates Data-root checks without launching Python.

func _ready() -> void:
	if get_meta("_unified_runner", false):
		return
	var ok: bool = await run_suite()
	get_tree().quit(0 if ok else 1)


func run_suite() -> bool:
	print("SETUP_WIZARD_TEST_START")
	var failures: Array[String] = []
	var script = load("res://presentation_gd/SetupWizard.gd")
	if script == null:
		failures.append("SetupWizard.gd did not load")
	else:
		if script.data_dir().is_empty() or not script.data_dir().ends_with("game_data"):
			failures.append("data_dir must end with game_data (got %s)" % script.data_dir())
		if script.missing_data_files().size() != 0:
			failures.append("current checkout should have game_data, missing: %s" % str(script.missing_data_files()))
		var br_dir := ProjectSettings.globalize_path("user://setup_wizard_br_test")
		_remove_tree(br_dir)
		DirAccess.make_dir_recursive_absolute(br_dir)
		for f_name in ["manifest.json", "programs.json.br", "database.json.br", "map_tiles.json.br"]:
			var fh := FileAccess.open(br_dir.path_join(f_name), FileAccess.WRITE)
			if fh != null:
				fh.store_string("ok")
				fh.close()
		if not script.missing_data_files_in(br_dir).is_empty():
			failures.append("missing_data_files_in must accept .json.br payloads")
		var binary_path := br_dir.path_join("programs.lwsbin")
		DirAccess.remove_absolute(br_dir.path_join("programs.json.br"))
		var programs := _program_binary()
		if not _write_bytes(binary_path, programs):
			failures.append("binary readiness fixture write failed")
		if not script.missing_data_files_in(br_dir).is_empty():
			failures.append("programs.lwsbin alone must satisfy program readiness")
		var missing_programs := [br_dir.path_join("programs.json")]
		for length in [10, 59, 141, programs.size() - 1]:
			if not _write_bytes(binary_path, programs.slice(0, length)) \
					or script.missing_data_files_in(br_dir) != missing_programs:
				failures.append("program readiness accepted truncation at byte %d" % length)
		for offset in [0, 8, 12, 19, 23, 24, 28, 36, 44, 52, 60, 74, 83, 94, 102, 122, 130, 138]:
			var corrupt := programs.duplicate()
			corrupt[offset] ^= 0xff
			if not _write_bytes(binary_path, corrupt) or script.missing_data_files_in(br_dir) != missing_programs:
				failures.append("program readiness accepted corruption at byte %d" % offset)
		var non_utf8_payload := programs.duplicate()
		non_utf8_payload[64] ^= 0xff
		if not _write_bytes(binary_path, non_utf8_payload) or not script.missing_data_files_in(br_dir).is_empty():
			failures.append("cold-start program readiness must validate pool framing without scanning string payload UTF-8 bytes")
		programs.append(0)
		if not _write_bytes(binary_path, programs) or script.missing_data_files_in(br_dir) != missing_programs:
			failures.append("program readiness accepted trailing payload bytes")
		DirAccess.remove_absolute(binary_path)
		if script.missing_data_files_in(br_dir) != [br_dir.path_join("programs.json")]:
			failures.append("missing all program formats must report the canonical path once")
		_remove_tree(br_dir)
		var good_root := ProjectSettings.globalize_path("res://").path_join("../work/all").simplify_path()
		if not DirAccess.dir_exists_absolute(good_root):
			failures.append("work/all missing: %s" % good_root)
		else:
			if not script.check_retail_root(good_root).is_empty():
				failures.append("work/all should be a valid retail root: %s" % str(script.check_retail_root(good_root)))
		if script.check_retail_root("").is_empty():
			failures.append("empty root must be rejected")
		if not script.check_retail_root(ProjectSettings.globalize_path("res://")).size() > 0:
			failures.append("project dir without BasicData must be rejected")
		var cmd: String = script.build_convert_command("/tmp/Data")
		if not cmd.contains("converter all") or not cmd.contains("--root") or not cmd.contains("--out"):
			failures.append("conversion command is incomplete: %s" % cmd)
		var special_base := "D:/Games/妹!生活/100% & \"test\" (v1.4)"
		var special_root := special_base + "/Data"
		var py_args: PackedStringArray = script._build_python_args(
			special_base,
			special_root,
			"C:/tmp/out dir",
			"C:/tmp/reports",
			"C:/tmp/conv.log",
			"C:/tmp/status.txt"
		)
		if py_args.size() < 10 or py_args[2] != "-c" or py_args[4] != special_base or py_args[5] != special_root:
			failures.append("_build_python_args must pass special-char paths via argv without interpolation: %s" % str(py_args))
		if py_args[3].contains(special_base) or py_args[3].contains("妹!生活") or py_args[3].contains("pwned"):
			failures.append("_build_python_args inline runner must never interpolate filesystem paths into script source")
		if script.find_convert_launcher().is_empty() or script.find_convert_launcher().to_lower().ends_with(".bat"):
			failures.append("converter launcher must resolve Python entrypoint instead of .bat")
		var escaped_bb: String = script._escape_bbcode("D:/Games/[RPG]/Data [color=red]err[/color]")
		if escaped_bb != "D:/Games/[lb]RPG]/Data [lb]color=red]err[lb]/color]":
			failures.append("_escape_bbcode must escape '[' to '[lb]' (got %s)" % escaped_bb)
		var wizard = script.new()
		add_child(wizard)
		await get_tree().process_frame
		if wizard.theme == null or wizard.theme.default_font == null:
			failures.append("SetupWizard root must bind a CJK theme font")
		var panel = wizard.get_node_or_null("SetupCenter/SetupPanel")
		if panel == null:
			failures.append("SetupCenter/SetupPanel is missing")
		else:
			var rect: Rect2 = panel.get_global_rect()
			if rect.position.x < 0.0 or rect.position.y < 0.0 or rect.end.x > 1024.0 or rect.end.y > 576.0:
				failures.append("setup panel outside 1024x576 viewport: %s" % str(rect))
		# Cancel / _exit_tree cleans up temp status & log files reliably.
		var cancel_dir := ProjectSettings.globalize_path("user://setup_wizard_cancel_probe")
		_remove_tree(cancel_dir)
		DirAccess.make_dir_recursive_absolute(cancel_dir)
		wizard._status_file = cancel_dir.path_join("status.txt")
		wizard._log_file = cancel_dir.path_join("conv.log")
		_write_bytes(wizard._status_file, "0\n".to_utf8_buffer())
		_write_bytes(wizard._status_file + ".tmp", "0\n".to_utf8_buffer())
		_write_bytes(wizard._log_file, "log\n".to_utf8_buffer())
		wizard.cancel_conversion()
		if FileAccess.file_exists(wizard._status_file) or FileAccess.file_exists(wizard._status_file + ".tmp") or FileAccess.file_exists(wizard._log_file):
			failures.append("cancel_conversion must remove temp status, tmp, and log files")
		_remove_tree(cancel_dir)
		wizard.queue_free()
	await _test_mobile_bootstrap(failures)
	await _test_tail_qr_and_overlay_perf(failures)
	print("SETUP_WIZARD_TEST_" + ("OK" if failures.is_empty() else "FAILED"))
	for f in failures:
		print("FAIL: " + f)
	return failures.is_empty()


class _StubAsyncModBridge extends RefCounted:
	var LastError := ""
	var start_import_calls := 0
	var start_extract_calls := 0
	var poll_calls := 0
	var _jobs: Dictionary = {}
	var _next_id := 1

	func GetModList(_mods_dir: String) -> Array:
		return []

	func StartImportModZipAsync(_mods_dir: String, _zip_path: String, display_name: String) -> int:
		start_import_calls += 1
		var id := _next_id
		_next_id += 1
		_jobs[id] = {"polls": 0, "result": {"ok": true, "name": display_name, "has_scripts": false, "ignore_scripts": false, "nested_patch_dirs": []}}
		return id

	func StartExtractNestedPatchZipAsync(_mods_dir: String, _mod_id: String, patch_dir: String) -> int:
		start_extract_calls += 1
		var id := _next_id
		_next_id += 1
		_jobs[id] = {"polls": 0, "result": {"ok": true, "name": patch_dir, "entry_count": 3}}
		return id

	func PollAsyncModJob(job_id: int) -> Dictionary:
		poll_calls += 1
		if not _jobs.has(job_id):
			return {"done": true, "result": {"ok": false, "error": "missing job"}}
		var entry: Dictionary = _jobs[job_id]
		entry["polls"] = int(entry["polls"]) + 1
		if int(entry["polls"]) < 2:
			return {"done": false}
		var res: Dictionary = entry["result"]
		_jobs.erase(job_id)
		return {"done": true, "result": res}


func _test_tail_qr_and_overlay_perf(failures: Array[String]) -> void:
	# CrashFlightRecorder._read_log_tail (>8 KiB + split multi-byte UTF-8 boundary).
	var cfr := load("res://presentation_gd/CrashFlightRecorder.gd")
	var tail_path := ProjectSettings.globalize_path("user://utf8_tail_probe.log")
	var prefix_bytes := PackedByteArray()
	prefix_bytes.resize(1200)
	prefix_bytes.fill(0x41) # 'A'
	# Append 3-byte UTF-8 CJK characters ("中") so an 8192-byte seek lands mid-character.
	var cjk_unit := "中".to_utf8_buffer()
	var buf := prefix_bytes.duplicate()
	while buf.size() < 9000:
		buf.append_array(cjk_unit)
	buf.append_array("\nEND_MARKER\n".to_utf8_buffer())
	# Force exact alignment where (buf.size() - 8192) lands on a UTF-8 continuation byte.
	if (buf[buf.size() - 8192] & 0xC0) != 0x80:
		buf.insert(0, 0x41)
	if (buf[buf.size() - 8192] & 0xC0) != 0x80:
		buf.insert(0, 0x41)
	_write_bytes(tail_path, buf)
	var tail_text: String = cfr._read_log_tail(tail_path, 8192)
	if tail_text.is_empty() or not tail_text.ends_with("END_MARKER\n") or tail_text.contains(char(0xFFFD)):
		failures.append("_read_log_tail must align >8 KiB UTF-8 seek cleanly without replacement chars (len=%d)" % tail_text.length())
	DirAccess.remove_absolute(tail_path)

	# QrCodeGenerator RS polynomial cache & default 1px/module output.
	var qr := load("res://presentation_gd/QrCodeGenerator.gd")
	qr._rs_gen_cache.clear()
	var p1: PackedInt32Array = qr._rs_generator(16)
	if not qr._rs_gen_cache.has(16):
		failures.append("QrCodeGenerator must cache _rs_generator polynomial")
	var p2: PackedInt32Array = qr._rs_generator(16)
	if p1 != p2:
		failures.append("QrCodeGenerator cached RS polynomial must match")
	var qr_img: Image = qr.create_image("http://127.0.0.1:8080")
	var qr_mat: Dictionary = qr.encode_matrix("http://127.0.0.1:8080")
	var expected_dim := int(qr_mat["size"]) + 8
	if qr_img == null or qr_img.get_width() != expected_dim or qr_img.get_height() != expected_dim:
		failures.append("QrCodeGenerator.create_image default must output 1px/module (expected %d, got %s)" % [expected_dim, str(qr_img.get_size() if qr_img != null else Vector2i.ZERO)])

	# PlayOverlaysBase shared StyleBoxFlat reuse.
	var base_ov := PlayOverlays.new()
	add_child(base_ov)
	if base_ov._modal_button_boxes()["normal"] != base_ov._modal_button_boxes()["normal"]:
		failures.append("PlayOverlaysBase._modal_button_boxes must reuse shared StyleBoxFlat instances")
	if base_ov._make_modal_card_style() != base_ov._make_modal_card_style():
		failures.append("PlayOverlaysBase._make_modal_card_style must reuse shared StyleBoxFlat instance")

	# PlayOverlaysTransfer._refresh_lan_peers_ui includes device_name and discovery state in signature.
	base_ov._lan_peers_box = VBoxContainer.new()
	add_child(base_ov._lan_peers_box)
	base_ov._lan_discovery_active = true
	base_ov._refresh_lan_peers_ui([{"device_id": "d1", "device_name": "Alpha", "ip": "192.168.1.2", "http_port": 8080, "save_count": 1, "mod_count": 0}])
	var sig_a := base_ov._lan_last_peers_sig
	base_ov._refresh_lan_peers_ui([{"device_id": "d1", "device_name": "Beta", "ip": "192.168.1.2", "http_port": 8080, "save_count": 1, "mod_count": 0}])
	var sig_b := base_ov._lan_last_peers_sig
	if sig_a == sig_b:
		failures.append("_refresh_lan_peers_ui signature must include device_name")
	base_ov._refresh_lan_peers_ui([])
	var sig_empty_on := base_ov._lan_last_peers_sig
	base_ov._lan_discovery_active = false
	base_ov._refresh_lan_peers_ui([])
	if sig_empty_on == base_ov._lan_last_peers_sig:
		failures.append("_refresh_lan_peers_ui signature must include discovery active state")
	base_ov._lan_peers_box.queue_free()

	# PlayOverlaysMods async bridge wiring + temp cleanup after completion.
	var stub_bridge := _StubAsyncModBridge.new()
	base_ov._build_mod_manager()
	base_ov._mods_bridge = stub_bridge
	var temp_zip := ProjectSettings.globalize_path("user://async_mod_probe.zip")
	_write_bytes(temp_zip, "PK\u0003\u0004".to_utf8_buffer())
	base_ov._import_downloaded_mod_zip(temp_zip, "ProbeMod.zip")
	if stub_bridge.start_import_calls != 1 or not base_ov.is_mod_job_busy() or not FileAccess.file_exists(temp_zip):
		failures.append("PlayOverlaysMods must start async import and keep temp zip until job completes")
	base_ov.poll_async_mod_jobs()
	if not base_ov.is_mod_job_busy():
		failures.append("PlayOverlaysMods must stay busy while PollAsyncModJob returns done=false")
	base_ov.poll_async_mod_jobs()
	if base_ov.is_mod_job_busy() or FileAccess.file_exists(temp_zip):
		failures.append("PlayOverlaysMods must finish job and delete temp zip after done=true")
	base_ov._on_mod_extract_patch("m1", "MainMod", "PatchA")
	if stub_bridge.start_extract_calls != 1 or not base_ov.is_mod_job_busy():
		failures.append("PlayOverlaysMods must route ExtractNestedPatchZip through StartExtractNestedPatchZipAsync")
	base_ov.poll_async_mod_jobs()
	base_ov.poll_async_mod_jobs()
	if base_ov.is_mod_job_busy():
		failures.append("PlayOverlaysMods must clear busy state after async patch extraction completes")
	base_ov.queue_free()


func _test_mobile_bootstrap(failures: Array[String]) -> void:
	var bootstrap_script = load("res://presentation_gd/MobileDataBootstrap.gd")
	if bootstrap_script == null:
		failures.append("MobileDataBootstrap.gd did not load")
		return
	if not bootstrap_script._safe_relative("game_data/programs.json"):
		failures.append("bootstrap must accept a normalized relative path")
	if bootstrap_script._safe_relative("../escape.json"):
		failures.append("bootstrap must reject parent traversal")

	var test_root := "user://mobile_bootstrap_test"
	var source_root := test_root.path_join("src")
	var target_root := test_root.path_join("dst")
	_remove_tree(ProjectSettings.globalize_path(test_root))
	DirAccess.make_dir_recursive_absolute(
		ProjectSettings.globalize_path(source_root.path_join("game_data")))
	DirAccess.make_dir_recursive_absolute(
		ProjectSettings.globalize_path(source_root.path_join("work/all")))

	var programs := "{\"probe\":1}".to_utf8_buffer()
	var media := PackedByteArray([0x57, 0x4f, 0x4c, 0x46, 0x4d, 0x50, 0x4b, 0x31])
	var manifest := {
		"schema": "lwsmf.mobile_data",
		"schema_version": 1,
		"version": "test",
		"staging_version": "test+v1",
		"files": [
			{
				"logical": "game_data/programs.json",
				"staged": "game_data/programs.json.blob",
				"bytes": programs.size(),
			},
			{
				"logical": "work/all/media.pak",
				"staged": "work/all/media.pak.blob.cfb",
				"bytes": media.size(),
			},
		],
	}
	var manifest_bytes := JSON.stringify(manifest).to_utf8_buffer()
	if not _write_bytes(source_root.path_join("game_data/programs.json.blob"), programs):
		failures.append("bootstrap fixture programs write failed")
		return
	if not _write_bytes(source_root.path_join("work/all/media.pak.blob.cfb"), media):
		failures.append("bootstrap fixture media write failed")
		return
	if not _write_bytes(bootstrap_script.source_manifest_path(source_root), manifest_bytes):
		failures.append("bootstrap fixture manifest write failed")
		return

	var bootstrap = bootstrap_script.new()
	bootstrap.source_root = source_root
	bootstrap.target_root = target_root
	bootstrap.show_ui = false
	add_child(bootstrap)
	var completed_ok: bool = await bootstrap.completed
	if not completed_ok:
		failures.append("bootstrap fixture copy failed")
	else:
		if not FileAccess.file_exists(target_root.path_join("game_data/programs.json")):
			failures.append("bootstrap must materialize programs.json")
		if FileAccess.get_file_as_string(target_root.path_join("game_data/programs.json")) != "{\"probe\":1}":
			failures.append("bootstrap programs bytes differ")
		if not FileAccess.file_exists(target_root.path_join("work/all/media.pak")):
			failures.append("bootstrap must materialize media.pak")
		if not bootstrap_script.is_staged(source_root, target_root):
			failures.append("bootstrap marker should report complete staging")
		_write_bytes(target_root.path_join(bootstrap_script.MARKER_NAME), "other".to_utf8_buffer())
		if bootstrap_script.is_staged(source_root, target_root):
			failures.append("bootstrap marker mismatch must force restaging")
		# Missing or negative bytes field must fail staging verification.
		var bad_manifest_missing_bytes := {
			"schema": "lwsmf.mobile_data",
			"schema_version": 1,
			"staging_version": "test+v1",
			"files": [{"logical": "game_data/programs.json", "staged": "game_data/programs.json.blob"}],
		}
		_write_bytes(target_root.path_join(bootstrap_script.MARKER_NAME), "test+v1\n".to_utf8_buffer())
		_write_bytes(bootstrap_script.source_manifest_path(source_root), JSON.stringify(bad_manifest_missing_bytes).to_utf8_buffer())
		if bootstrap_script.is_staged(source_root, target_root):
			failures.append("is_staged must reject manifest entries missing bytes")
		var bad_manifest_neg_bytes := {
			"schema": "lwsmf.mobile_data",
			"schema_version": 1,
			"staging_version": "test+v1",
			"files": [{"logical": "game_data/programs.json", "staged": "game_data/programs.json.blob", "bytes": -1}],
		}
		_write_bytes(bootstrap_script.source_manifest_path(source_root), JSON.stringify(bad_manifest_neg_bytes).to_utf8_buffer())
		if bootstrap_script.is_staged(source_root, target_root):
			failures.append("is_staged must reject manifest entries with negative bytes")
		if FileAccess.file_exists(target_root.path_join(bootstrap_script.MARKER_NAME + ".part")) \
				or FileAccess.file_exists(bootstrap_script.target_manifest_path(target_root) + ".part"):
			failures.append("atomic write must not leave .part files behind")
	bootstrap.queue_free()

	var binary := _program_binary()
	manifest.staging_version = "binary"
	manifest.files[0] = {"logical": "game_data/programs.lwsbin", "staged": "game_data/programs.lwsbin.blob", "bytes": binary.size()}
	_write_bytes(source_root.path_join("game_data/programs.lwsbin.blob"), binary)
	_write_bytes(bootstrap_script.source_manifest_path(source_root), JSON.stringify(manifest).to_utf8_buffer())
	var binary_boot = bootstrap_script.new()
	binary_boot.source_root = source_root
	binary_boot.target_root = target_root
	binary_boot.show_ui = false
	add_child(binary_boot)
	var staged: bool = await binary_boot.completed
	if not staged or bootstrap_script.needs_bootstrap(true, source_root, target_root):
		failures.append("binary-only program manifest must stage and pass the next launch check")
	if FileAccess.file_exists(target_root.path_join("game_data/programs.json")) \
			or FileAccess.get_file_as_bytes(target_root.path_join("game_data/programs.lwsbin")) != binary:
		failures.append("binary staging must replace the old JSON payload and preserve all bytes")
	binary_boot.queue_free()

	# Missing manifest on Android triggers mobile bootstrap prompt instead of falling back to SetupWizard,
	# and retrying after restoring the manifest succeeds cleanly.
	var retry_root := test_root.path_join("retry")
	var retry_src := retry_root.path_join("src")
	var retry_dst := retry_root.path_join("dst")
	DirAccess.make_dir_recursive_absolute(ProjectSettings.globalize_path(retry_src.path_join("game_data")))
	if not bootstrap_script.needs_bootstrap(true, retry_src, retry_dst):
		failures.append("Android with missing manifest must trigger MobileDataBootstrap instead of SetupWizard")
	var retry_boot = bootstrap_script.new()
	retry_boot.source_root = retry_src
	retry_boot.target_root = retry_dst
	retry_boot.show_ui = true
	add_child(retry_boot)
	var first_ok: bool = await retry_boot.completed
	if first_ok:
		failures.append("bootstrap with missing manifest must fail")
	if retry_boot.theme == null or retry_boot.theme.default_font == null:
		failures.append("MobileDataBootstrap must bind a CJK fallback font theme")
	if retry_boot._running or retry_boot._retry == null or not retry_boot._retry.visible or retry_boot._status == null or not retry_boot._status.text.begins_with("准备失败："):
		failures.append("failed bootstrap before manifest copy must stop worker, show retry, and display error status")
	_write_bytes(retry_src.path_join("game_data/programs.json.blob"), programs)
	var retry_manifest := {
		"schema": "lwsmf.mobile_data",
		"schema_version": 1,
		"version": "test",
		"staging_version": "retry+v1",
		"files": [{"logical": "game_data/programs.json", "staged": "game_data/programs.json.blob", "bytes": programs.size()}],
	}
	_write_bytes(bootstrap_script.source_manifest_path(retry_src), JSON.stringify(retry_manifest).to_utf8_buffer())
	retry_boot._retry_copy()
	var retry_ok: bool = await retry_boot.completed
	if not retry_ok or not bootstrap_script.is_staged(retry_src, retry_dst):
		failures.append("retry after restoring manifest must complete staging")
	retry_boot.queue_free()

	# direct_res=true skips materializing media.pak into target_root while is_staged() passes,
	# and upgrade pruning removes obsolete staged files while preserving Save/ directories.
	var direct_root := test_root.path_join("direct_res")
	var direct_src := direct_root.path_join("src")
	var direct_dst := direct_root.path_join("dst")
	DirAccess.make_dir_recursive_absolute(ProjectSettings.globalize_path(direct_src.path_join("game_data")))
	DirAccess.make_dir_recursive_absolute(ProjectSettings.globalize_path(direct_src.path_join("work/all")))
	DirAccess.make_dir_recursive_absolute(ProjectSettings.globalize_path(direct_dst.path_join("game_data")))
	DirAccess.make_dir_recursive_absolute(ProjectSettings.globalize_path(direct_dst.path_join("work/all/Save")))
	DirAccess.make_dir_recursive_absolute(ProjectSettings.globalize_path(direct_dst.path_join("work/all/save")))
	DirAccess.make_dir_recursive_absolute(ProjectSettings.globalize_path(direct_dst.path_join("work/all/obsolete_dir")))
	DirAccess.make_dir_recursive_absolute(ProjectSettings.globalize_path(direct_dst.path_join("Save")))

	_write_bytes(direct_src.path_join("game_data/programs.json.blob"), programs)
	_write_bytes(direct_src.path_join("work/all/media.pak.blob.cfb"), media)
	# Seed stale artifacts from an older build alongside player save files.
	_write_bytes(direct_dst.path_join("work/all/media.pak"), media)
	_write_bytes(direct_dst.path_join("game_data/obsolete.json"), "{}".to_utf8_buffer())
	_write_bytes(direct_dst.path_join("work/all/obsolete_dir/old.bin"), PackedByteArray([1, 2, 3]))
	_write_bytes(direct_dst.path_join("work/all/Save/SaveData01.sav"), PackedByteArray([4, 5, 6]))
	_write_bytes(direct_dst.path_join("work/all/save/quicksave.json"), "{\"slot\":0}".to_utf8_buffer())
	_write_bytes(direct_dst.path_join("Save/SaveData02.sav"), PackedByteArray([7, 8, 9]))

	var direct_manifest := {
		"schema": "lwsmf.mobile_data",
		"schema_version": 1,
		"version": "test",
		"staging_version": "direct+v2",
		"files": [
			{
				"logical": "game_data/programs.json",
				"staged": "game_data/programs.json.blob",
				"bytes": programs.size(),
				"direct_res": false,
			},
			{
				"logical": "work/all/media.pak",
				"staged": "work/all/media.pak.blob.cfb",
				"bytes": media.size(),
				"direct_res": true,
			},
		],
	}
	_write_bytes(bootstrap_script.source_manifest_path(direct_src), JSON.stringify(direct_manifest).to_utf8_buffer())

	var direct_boot = bootstrap_script.new()
	direct_boot.source_root = direct_src
	direct_boot.target_root = direct_dst
	direct_boot.show_ui = false
	add_child(direct_boot)
	var direct_ok: bool = await direct_boot.completed
	if not direct_ok:
		failures.append("direct_res bootstrap must complete")
	else:
		if not FileAccess.file_exists(direct_dst.path_join("game_data/programs.json")):
			failures.append("direct_res bootstrap must still materialize non-direct files")
		if FileAccess.file_exists(direct_dst.path_join("work/all/media.pak")):
			failures.append("direct_res=true must skip copying media.pak and prune stale copy")
		if FileAccess.file_exists(direct_dst.path_join("game_data/obsolete.json")):
			failures.append("upgrade pruning must remove obsolete game_data files")
		if FileAccess.file_exists(direct_dst.path_join("work/all/obsolete_dir/old.bin")):
			failures.append("upgrade pruning must remove obsolete work/all subdirectories")
		if not FileAccess.file_exists(direct_dst.path_join("work/all/Save/SaveData01.sav")):
			failures.append("upgrade pruning must preserve work/all/Save/")
		if not FileAccess.file_exists(direct_dst.path_join("work/all/save/quicksave.json")):
			failures.append("upgrade pruning must preserve work/all/save/")
		if not FileAccess.file_exists(direct_dst.path_join("Save/SaveData02.sav")):
			failures.append("upgrade pruning must preserve root Save/")
		if not bootstrap_script.is_staged(direct_src, direct_dst):
			failures.append("is_staged must return true when direct_res source exists and copied files match")
		DirAccess.remove_absolute(ProjectSettings.globalize_path(direct_src.path_join("work/all/media.pak.blob.cfb")))
		if bootstrap_script.is_staged(direct_src, direct_dst):
			failures.append("is_staged must return false when direct_res source blob is missing")
	direct_boot.queue_free()

	# Atomic staging upgrade, manifest integrity verification, manifest-driven pruning, and rollback on failure.
	var upg_root := test_root.path_join("atomic_upgrade")
	var upg_src_v1 := upg_root.path_join("src_v1")
	var upg_src_v2 := upg_root.path_join("src_v2")
	var upg_src_bad := upg_root.path_join("src_bad")
	var upg_dst := upg_root.path_join("mobile_data")
	var upg_staging: String = str(bootstrap_script.staging_root_for(upg_dst))
	var upg_prev: String = str(bootstrap_script.prev_root_for(upg_dst))
	for sub_src in [upg_src_v1, upg_src_v2, upg_src_bad]:
		DirAccess.make_dir_recursive_absolute(ProjectSettings.globalize_path(sub_src.path_join("game_data")))
		DirAccess.make_dir_recursive_absolute(ProjectSettings.globalize_path(sub_src.path_join("extra_root")))

	var v1_prog := "{\"v\":1}".to_utf8_buffer()
	var v1_extra := "old_extra_payload".to_utf8_buffer()
	_write_bytes(upg_src_v1.path_join("game_data/programs.json.blob"), v1_prog)
	_write_bytes(upg_src_v1.path_join("extra_root/legacy.bin.blob"), v1_extra)
	var v1_manifest := {
		"schema": "lwsmf.mobile_data",
		"schema_version": 1,
		"version": "1.0.0",
		"staging_version": "1.0.0+v1",
		"payload_digest": "1111111111111111111111111111111111111111111111111111111111111111",
		"files": [
			{
				"logical": "game_data/programs.json",
				"staged": "game_data/programs.json.blob",
				"bytes": v1_prog.size(),
				"sha256": _sha256_hex(v1_prog),
			},
			{
				"logical": "extra_root/legacy.bin",
				"staged": "extra_root/legacy.bin.blob",
				"bytes": v1_extra.size(),
				"sha256": _sha256_hex(v1_extra),
			},
		],
	}
	_write_bytes(bootstrap_script.source_manifest_path(upg_src_v1), JSON.stringify(v1_manifest).to_utf8_buffer())

	var boot_v1 = bootstrap_script.new()
	boot_v1.source_root = upg_src_v1
	boot_v1.target_root = upg_dst
	boot_v1.show_ui = false
	add_child(boot_v1)
	var v1_ok: bool = await boot_v1.completed
	boot_v1.queue_free()
	if not v1_ok or not bootstrap_script.is_staged(upg_src_v1, upg_dst):
		failures.append("v1 atomic staging install must succeed and pass is_staged")

	# Seed player save + check is_staged() rejects corrupt/incomplete target manifest.
	DirAccess.make_dir_recursive_absolute(ProjectSettings.globalize_path(upg_dst.path_join("Save")))
	_write_bytes(upg_dst.path_join("Save/save_01.json"), "{\"slot\":1,\"v\":1}".to_utf8_buffer())

	var saved_dst_manifest := FileAccess.get_file_as_string(bootstrap_script.target_manifest_path(upg_dst))
	_write_bytes(bootstrap_script.target_manifest_path(upg_dst), "{corrupt_json".to_utf8_buffer())
	if bootstrap_script.is_staged(upg_src_v1, upg_dst):
		failures.append("is_staged must reject corrupt target mobile_data_manifest.json")
	var incomplete_dst_manifest := v1_manifest.duplicate(true)
	incomplete_dst_manifest["files"] = [v1_manifest["files"][0]]
	_write_bytes(bootstrap_script.target_manifest_path(upg_dst), JSON.stringify(incomplete_dst_manifest).to_utf8_buffer())
	if bootstrap_script.is_staged(upg_src_v1, upg_dst):
		failures.append("is_staged must reject incomplete target mobile_data_manifest.json")
	DirAccess.remove_absolute(ProjectSettings.globalize_path(bootstrap_script.target_manifest_path(upg_dst)))
	if bootstrap_script.is_staged(upg_src_v1, upg_dst):
		failures.append("is_staged must reject missing target mobile_data_manifest.json")
	_write_bytes(bootstrap_script.target_manifest_path(upg_dst), saved_dst_manifest.to_utf8_buffer())
	if not bootstrap_script.is_staged(upg_src_v1, upg_dst):
		failures.append("is_staged must succeed again after restoring valid target manifest")

	# Upgrade v1 -> v2 with new payload & manifest-driven pruning of extra_root/legacy.bin.
	var v2_prog := "{\"v\":2}".to_utf8_buffer()
	_write_bytes(upg_src_v2.path_join("game_data/programs.json.blob"), v2_prog)
	var v2_manifest := {
		"schema": "lwsmf.mobile_data",
		"schema_version": 1,
		"version": "2.0.0",
		"staging_version": "2.0.0+v2",
		"payload_digest": "2222222222222222222222222222222222222222222222222222222222222222",
		"files": [
			{
				"logical": "game_data/programs.json",
				"staged": "game_data/programs.json.blob",
				"bytes": v2_prog.size(),
				"sha256": _sha256_hex(v2_prog),
			},
		],
	}
	_write_bytes(bootstrap_script.source_manifest_path(upg_src_v2), JSON.stringify(v2_manifest).to_utf8_buffer())

	var boot_v2 = bootstrap_script.new()
	boot_v2.source_root = upg_src_v2
	boot_v2.target_root = upg_dst
	boot_v2.show_ui = false
	add_child(boot_v2)
	var v2_ok: bool = await boot_v2.completed
	boot_v2.queue_free()
	if not v2_ok or not bootstrap_script.is_staged(upg_src_v2, upg_dst):
		failures.append("v1 -> v2 atomic upgrade must succeed and pass is_staged")
	if FileAccess.get_file_as_string(upg_dst.path_join("game_data/programs.json")) != "{\"v\":2}":
		failures.append("v1 -> v2 atomic upgrade must materialize v2 programs.json")
	if FileAccess.file_exists(upg_dst.path_join("extra_root/legacy.bin")):
		failures.append("manifest-driven prune must remove obsolete extra_root/legacy.bin outside game_data/work")
	if FileAccess.get_file_as_string(upg_dst.path_join("Save/save_01.json")) != "{\"slot\":1,\"v\":1}":
		failures.append("atomic upgrade must preserve player Save/ directory contents")
	if DirAccess.dir_exists_absolute(upg_staging) or DirAccess.dir_exists_absolute(upg_prev):
		failures.append("successful atomic upgrade must clean up .staging and .prev directories")

	# Mid-upgrade extraction failure (manifest hash mismatch) must leave live v2 mobile_data intact.
	var v3_prog := "{\"v\":3}".to_utf8_buffer()
	_write_bytes(upg_src_bad.path_join("game_data/programs.json.blob"), v3_prog)
	var bad_hash_manifest := {
		"schema": "lwsmf.mobile_data",
		"schema_version": 1,
		"version": "3.0.0",
		"staging_version": "3.0.0+bad",
		"payload_digest": "3333333333333333333333333333333333333333333333333333333333333333",
		"files": [
			{
				"logical": "game_data/programs.json",
				"staged": "game_data/programs.json.blob",
				"bytes": v3_prog.size(),
				"sha256": "0000000000000000000000000000000000000000000000000000000000000000",
			},
		],
	}
	_write_bytes(bootstrap_script.source_manifest_path(upg_src_bad), JSON.stringify(bad_hash_manifest).to_utf8_buffer())
	var boot_bad_hash = bootstrap_script.new()
	boot_bad_hash.source_root = upg_src_bad
	boot_bad_hash.target_root = upg_dst
	boot_bad_hash.show_ui = false
	add_child(boot_bad_hash)
	var bad_hash_ok: bool = await boot_bad_hash.completed
	boot_bad_hash.queue_free()
	if bad_hash_ok:
		failures.append("upgrade with manifest sha256 mismatch must fail")
	if not bootstrap_script.is_staged(upg_src_v2, upg_dst) or FileAccess.get_file_as_string(upg_dst.path_join("game_data/programs.json")) != "{\"v\":2}":
		failures.append("failed manifest hash check must leave live v2 mobile_data intact")
	if DirAccess.dir_exists_absolute(upg_staging):
		failures.append("failed extraction must clean up .staging directory")

	# Simulated mid-upgrade swap failure must roll back .prev -> live mobile_data cleanly.
	var valid_v3_manifest := bad_hash_manifest.duplicate(true)
	valid_v3_manifest["files"][0]["sha256"] = _sha256_hex(v3_prog)
	_write_bytes(bootstrap_script.source_manifest_path(upg_src_bad), JSON.stringify(valid_v3_manifest).to_utf8_buffer())
	var boot_swap_fail = bootstrap_script.new()
	boot_swap_fail.source_root = upg_src_bad
	boot_swap_fail.target_root = upg_dst
	boot_swap_fail.show_ui = false
	boot_swap_fail.set_meta("_simulate_swap_failure", true)
	add_child(boot_swap_fail)
	var swap_fail_ok: bool = await boot_swap_fail.completed
	boot_swap_fail.queue_free()
	if swap_fail_ok:
		failures.append("simulated mid-upgrade swap failure must report completed(false)")
	if not bootstrap_script.is_staged(upg_src_v2, upg_dst) \
			or FileAccess.get_file_as_string(upg_dst.path_join("game_data/programs.json")) != "{\"v\":2}" \
			or FileAccess.get_file_as_string(upg_dst.path_join("Save/save_01.json")) != "{\"slot\":1,\"v\":1}":
		failures.append("mid-upgrade swap failure must roll back leaving live v2 mobile_data and Save/ intact")
	if DirAccess.dir_exists_absolute(upg_staging) or DirAccess.dir_exists_absolute(upg_prev):
		failures.append("rolled-back swap failure must clean up .staging and restore .prev")

	_remove_tree(ProjectSettings.globalize_path(test_root))
	if DirAccess.dir_exists_absolute(ProjectSettings.globalize_path(test_root)):
		failures.append("_remove_tree must delete hidden files like .staging_version")


static func _program_binary() -> PackedByteArray:
	# Pool at 60 (Map001.mps, Start, Map), event 9 at 90, map 1 at 126, records at 142 and 155.
	return (
		"4c575342494e30310100000000000000030000000100000001000000"
		+ "3c000000000000005a000000000000007e000000000000008e00000000000000"
		+ "0a0000004d61703030312e6d7073050000005374617274030000004d6170"
		+ "090000008e000000000000000d0000000000000000000000000000000000000001000000"
		+ "010000009b0000000000000005000000"
		+ "00ffffffff0fd8040100000000"
		+ "020a0c0000"
	).hex_decode()


static func _sha256_hex(bytes: PackedByteArray) -> String:
	var ctx := HashingContext.new()
	ctx.start(HashingContext.HASH_SHA256)
	ctx.update(bytes)
	return ctx.finish().hex_encode().to_lower()


static func _write_bytes(path: String, bytes: PackedByteArray) -> bool:
	var file := FileAccess.open(path, FileAccess.WRITE)
	if file == null:
		return false
	file.store_buffer(bytes)
	file.close()
	return true


static func _remove_tree(path: String) -> void:
	var dir := DirAccess.open(path)
	if dir == null:
		return
	dir.include_hidden = true
	dir.list_dir_begin()
	var entry := dir.get_next()
	var entry_guard := 0
	while entry != "" and entry_guard < 4096:
		entry_guard += 1
		if entry == "." or entry == "..":
			entry = dir.get_next()
			continue
		var child := path.path_join(entry)
		if dir.current_is_dir():
			_remove_tree(child)
		else:
			DirAccess.remove_absolute(child)
		entry = dir.get_next()
	dir.list_dir_end()
	DirAccess.remove_absolute(path)

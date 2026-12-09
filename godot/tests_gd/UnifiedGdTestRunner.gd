extends Node
## Unified in-process runner for stateless and user://-lane GDScript test suites.
##
## Select subset via LWSMF_GD_SUITE env var:
##   "pure"           - 8 pure/stateless suites (zero user:// mutation)
##   "user"           - 7 user://-lane suites (includes headless DialogDraw & PictureRoundtrip)
##   "user_no_render" - 5 user://-lane suites (when LWsmf_RENDER=1 runs DialogDraw/PictureRoundtrip windowed)
##   "all" (default)  - all 15 suites sequentially

const PURE_SUITES: Array[Dictionary] = [
	{"name": "InputRouterTest", "path": "res://tests_gd/InputRouterTest.gd"},
	{"name": "LayerOrderTest", "path": "res://tests_gd/LayerOrderTest.gd"},
	{"name": "MapLayerTest", "path": "res://tests_gd/MapLayerTest.gd"},
	{"name": "AudioManagerTest", "path": "res://tests_gd/AudioManagerTest.gd"},
	{"name": "SignalStressTest", "path": "res://tests_gd/SignalStressTest.gd"},
	{"name": "DayMenuTest", "path": "res://tests_gd/DayMenuTest.gd"},
	{"name": "WeekendMenuTest", "path": "res://tests_gd/WeekendMenuTest.gd"},
	{"name": "HSceneTest", "path": "res://tests_gd/HSceneTest.gd"},
]

const USER_CORE_SUITES: Array[Dictionary] = [
	{"name": "PictureStateTest", "path": "res://tests_gd/PictureStateTest.gd"},
	{"name": "AssetDBTest", "path": "res://tests_gd/AssetDBTest.gd"},
	{"name": "HDPackTest", "path": "res://tests_gd/HDPackTest.gd"},
	{"name": "SetupWizardTest", "path": "res://tests_gd/SetupWizardTest.gd"},
	{"name": "ImportPipelineSecurityTest", "path": "res://tests_gd/ImportPipelineSecurityTest.gd"},
]

const USER_RENDER_SUITES: Array[Dictionary] = [
	{"name": "DialogDrawTest", "path": "res://tests_gd/DialogDrawTest.gd"},
	{"name": "PictureRoundtripTest", "path": "res://tests_gd/PictureRoundtripTest.gd"},
]


func _select_suites(mode: String) -> Array[Dictionary]:
	var out: Array[Dictionary] = []
	match mode:
		"pure":
			out.append_array(PURE_SUITES)
		"user":
			out.append_array(USER_CORE_SUITES)
			out.append_array(USER_RENDER_SUITES)
		"user_no_render":
			out.append_array(USER_CORE_SUITES)
		_:
			out.append_array(PURE_SUITES)
			out.append_array(USER_CORE_SUITES)
			out.append_array(USER_RENDER_SUITES)
	return out


func _reset_shared_state() -> void:
	if AudioServer.get_bus_count() > 0:
		AudioServer.set_bus_mute(0, false)
	UiSkin.set_mod_vfs(null)
	AssetDB.release_shared_media_pak()


func _ready() -> void:
	var mode := OS.get_environment("LWSMF_GD_SUITE").strip_edges().to_lower()
	if mode.is_empty():
		mode = "all"
	var suites := _select_suites(mode)
	var total_t0 := Time.get_ticks_msec()
	var passed := 0
	print("[UnifiedGdTestRunner] START mode=%s suites=%d" % [mode, suites.size()])
	for entry in suites:
		var suite_name: String = str(entry["name"])
		var suite_path: String = str(entry["path"])
		var t0 := Time.get_ticks_msec()
		var script_res: Variant = load(suite_path)
		if script_res == null or not (script_res is Script):
			var fail_ms := Time.get_ticks_msec() - t0
			printerr("[UnifiedGdTestRunner] FAIL %s (%dms): failed to load script %s" % [suite_name, fail_ms, suite_path])
			printerr("UNIFIED_GD_TEST_RUNNER_FAILED suite=%s" % suite_name)
			get_tree().quit(1)
			return
		var inst: Node = (script_res as Script).new()
		if inst == null or not inst.has_method("run_suite"):
			var fail_ms := Time.get_ticks_msec() - t0
			if inst != null:
				inst.free()
			printerr("[UnifiedGdTestRunner] FAIL %s (%dms): missing run_suite() entrypoint" % [suite_name, fail_ms])
			printerr("UNIFIED_GD_TEST_RUNNER_FAILED suite=%s" % suite_name)
			get_tree().quit(1)
			return
		inst.set_meta("_unified_runner", true)
		add_child(inst)
		var ok: bool = bool(await inst.call("run_suite"))
		var elapsed_ms := Time.get_ticks_msec() - t0
		if is_instance_valid(inst):
			if inst.get_parent() != null:
				inst.get_parent().remove_child(inst)
			inst.queue_free()
		await get_tree().process_frame
		_reset_shared_state()
		if not ok:
			printerr("[UnifiedGdTestRunner] FAIL %s (%dms)" % [suite_name, elapsed_ms])
			printerr("UNIFIED_GD_TEST_RUNNER_FAILED suite=%s" % suite_name)
			get_tree().quit(1)
			return
		passed += 1
		print("[UnifiedGdTestRunner] PASS %s (%dms)" % [suite_name, elapsed_ms])
	var total_ms := Time.get_ticks_msec() - total_t0
	print("UNIFIED_GD_TEST_RUNNER_OK mode=%s passed=%d total_ms=%d" % [mode, passed, total_ms])
	get_tree().quit(0)

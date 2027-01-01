extends Node
## GameRoot.gd boots the core GameSession, drives title -> new game -> bedroom through the
## scripted clock, saves/loads the same slot, and keeps the D-13 fault modal. The nine-band
## stage and VmController wiring stay covered here.

const SIGNALS := ["SoundRequested", "MessageRequested", "MessageClosed",
	"ChoicesRequested", "TeleportRequested", "TransitionRequested", "EffectRequested"]
const _CrashFlightRecorder := preload("res://presentation_gd/CrashFlightRecorder.gd")
const _PresentationProbe := preload("res://tests/PresentationTest.cs")


class MockTransitionVmProbe:
	extends Object
	var running := true
	var foreground_busy := false

	func IsRunning() -> bool:
		return running

	func IsForegroundBusy() -> bool:
		return foreground_busy


class MockVmTrimProbe:
	extends Object
	var calls: Array[bool] = []

	func TrimManagedMemory(aggressive: bool) -> void:
		calls.append(aggressive)


class MockDrainOrderVfs:
	extends Object
	var assets_ref: AssetDB
	var closed := false
	var assets_vfs_was_null_on_close := false
	var pending_tasks_empty_on_close := false

	func HasTexture(_logical: String) -> bool:
		return false

	func HasAudio(_logical: String) -> bool:
		return false

	func Close() -> void:
		closed = true
		if assets_ref != null:
			assets_vfs_was_null_on_close = (assets_ref.mod_vfs == null)
			pending_tasks_empty_on_close = assets_ref._prefetch_task_ids.is_empty()


class MockKeyStateProvider:
	extends Object
	var calls := 0
	var fixed_code := 12

	func key_state(_mask: int, _auto_keys: int) -> int:
		calls += 1
		return fixed_code


func _ready() -> void:
	print("GAME_ROOT_TEST_START")
	var failures: Array[String] = []
	DirAccess.remove_absolute(ProjectSettings.globalize_path("user://save_01.json"))
	DirAccess.remove_absolute(ProjectSettings.globalize_path("user://save_01.json.bak"))
	var script = load("res://presentation_gd/GameRoot.gd")
	if script == null:
		failures.append("GameRoot.gd did not load")
	else:
		_test_lazy_title_helpers(script, failures)
		_test_map_picture_cancellation(script, failures)
		await _test_title_heap_compaction(script, failures)
		await _test_safe_boot_notice(script, failures)
		var root = script.new()
		add_child(root)
		if root.phase != "title":
			failures.append("GameRoot should boot into the title event (got %s)" % root.phase)
		if not root.integer_scale_fits(Vector2i(2048, 1152), Vector2i(1024, 576)):
			failures.append("integer scaling must accept an exact 2x window")
		if root.integer_scale_fits(Vector2i(1920, 1080), Vector2i(1024, 576)):
			failures.append("integer scaling must refuse a 1.875x window")
		if root.session == null or not root.session.Valid:
			failures.append("GameRoot must own a GameSessionController")
		if not root.vm.StrictMode:
			failures.append("production GameRoot must force StrictMode")
		if root.stage == null or root.stage.band_order().size() != 9:
			failures.append("GameRoot must own the nine-band stage")
		if root.map_view == null:
			failures.append("GameRoot must own a MapLayer for the bedroom")
		if not root.vm.QueuePictureSignals:
			failures.append("production GameRoot must queue picture commands")
		if root.vm.TrackPicturesOnly:
			failures.append("production GameRoot must render queued pictures")
		if root._consume_picture_queue("[{\"bad\":1}"):
			failures.append("a malformed picture batch must report failure")
		if not root._consume_picture_queue("[]"):
			failures.append("an empty picture batch must report success")
		if not root._consume_picture_queue("[123, {}]"):
			failures.append("malformed picture entries must be skipped safely without crashing")
		root.stage.clear_pictures()
		var scene_probe_img := Image.create(8, 8, false, Image.FORMAT_RGBA8)
		root.stage.draw_picture(12000, 0, "", "sys", [0, 1, 1, 1, 255, 0, 0, 100], 0, 2)
		root._clean_scene_image = scene_probe_img
		root._consume_picture_queue("[{\"number\":12000,\"action\":2,\"file\":\"\",\"text\":\"\",\"args\":[0],\"anchor\":0,\"kind\":2}]")
		if root._clean_scene_image != null:
			failures.append("_clean_scene_image must clear once system UI closes")
		# Transition timing runs exact _transition_frames ticks and clears dangling freeze overlays.
		root._transition_frames = 3
		root._transition_elapsed = 0
		root._transition_mode = 1
		root._transition_rect.visible = true
		root._tick_transition()
		root._tick_transition()
		if root._transition_frames != 3:
			failures.append("3-frame transition must stay active after 2 ticks")
		root._tick_transition()
		if root._transition_frames != 0:
			failures.append("3-frame transition must finish its frame count on tick 3 without 1-frame off-by-one")
		if root._transition_rect.color.a > 0.0:
			failures.append("the last transition tick must land the overlay on the target alpha")
		root._tick_transition()
		if root._transition_rect.visible:
			failures.append("the transition overlay must be cleared after the final sub-frame segment")
		# The final segment must still interpolate down to the target alpha instead
		# of dropping the overlay in a single frame on a high-refresh display.
		root._transition_frames = 2
		root._transition_elapsed = 0
		root._transition_mode = 1
		root._transition_rect.visible = true
		root._transition_rect.color.a = 1.0
		root._tick_transition()
		root._tick_transition()
		root._apply_transition_interpolation(0.5)
		if root._transition_rect.color.a >= 0.5:
			failures.append("the final transition segment must interpolate below the previous alpha (alpha=%.3f)" % root._transition_rect.color.a)
		root._tick_transition()
		if root._transition_rect.visible:
			failures.append("the transition overlay must be cleared once the final sub-frame segment finished")
		root._transition_freeze_active = true
		root._transition_freeze_rect.visible = true
		root._on_session_map(1005, 62, 35)
		if root._transition_freeze_active or root._transition_freeze_rect.visible:
			failures.append("map change must clear dangling op161 freeze overlay")
		root.vm.StopAll()
		root._transition_freeze_active = true
		root._transition_freeze_rect.visible = true
		root._tick_transition()
		if root._transition_freeze_active or root._transition_freeze_rect.visible:
			failures.append("idle VM must clear dangling op161 freeze overlay")
		root.stage.clear_pictures()
		for signal_name in SIGNALS:
			if root.vm.get_signal_connection_list(signal_name).is_empty():
				failures.append("VmController signal %s is not connected" % signal_name)
		if KEY_SPACE not in root.router.ACTION_KEYS or KEY_SPACE in root.router.CANCEL_KEYS:
			failures.append("space must confirm, not cancel")
		root.request_return_to_title()
		if root.title_confirm_open():
			failures.append("F12 must not offer abandon-game on the title screen")
		var thumb_name := "save99.jpg"
		var thumb_path: String = root.session.SaveDirectory.path_join(thumb_name)
		DirAccess.remove_absolute(thumb_path)
		var thumb_image := Image.create(1024, 576, false, Image.FORMAT_RGB8)
		thumb_image.fill(Color(0.2, 0.4, 0.6))
		root.stage.draw_picture(12000, 0, "", "", [0, 0, 0, 0, 255, 0, 0, 100], 0, 0)
		root._clean_scene_image = thumb_image
		root._on_pro_feature(0, 0, "Save/" + thumb_name)
		if not FileAccess.file_exists(thumb_path):
			failures.append("ProFeature kind 0 must write the save thumbnail")
		elif root.assets.resolve("Save/" + thumb_name, "texture").is_empty():
			failures.append("AssetDB must resolve a dynamic Save/ thumbnail")
		root._on_pro_feature(3, 0, "Save/" + thumb_name)
		if FileAccess.file_exists(thumb_path):
			failures.append("ProFeature kind 3 must delete the save thumbnail")
		_test_preview_deletion(root, "Save/" + thumb_name, failures)
		var mixed_thumb_lower: String = root.session.SaveDirectory.path_join("save98.jpg")
		DirAccess.remove_absolute(mixed_thumb_lower)
		root._on_pro_feature(0, 0, "Save/Save98.JPG")
		if not FileAccess.file_exists(mixed_thumb_lower):
			failures.append("ProFeature kind 0 must normalize written Save/ thumbnail filename to lowercase")
		elif root.assets.resolve("Save/Save98.JPG", "texture").is_empty():
			failures.append("AssetDB must resolve normalized lowercase Save/ thumbnail from mixed-case query")
		root._on_pro_feature(3, 0, "Save/Save98.JPG")
		if FileAccess.file_exists(mixed_thumb_lower):
			failures.append("ProFeature kind 3 must delete normalized lowercase Save/ thumbnail")
		root.stage.clear_pictures()
		if not root.assets.using_fallback:
			for tip_index in range(13):
				var tip_path := "cg/tips_%02d.png" % tip_index
				if root.assets.resolve(tip_path, "texture").is_empty():
					failures.append("retail media pack is missing %s" % tip_path)

		# M5-D: with no slot on disk, a fault must not offer save recovery.
		root.report_fault("no save probe")
		if root.fault_recover_available():
			failures.append("fault recovery must be unavailable without a save")
		if root.overlays.theme == null or root.overlays.theme.default_font == null:
			failures.append("PlayOverlays must bind UiSkin.font() theme")
		root.overlays.hide_fault_modal()
		if root.fault_modal_visible():
			failures.append("hide_fault_modal should hide the fault modal for inspection")
		if root.handle_back_request() != "fault_modal_reopened" or not root.fault_modal_visible():
			failures.append("handle_back_request while faulted must reopen a hidden FaultModal")
		root.overlays.hide_fault_modal()
		var reopen_esc := InputEventKey.new()
		reopen_esc.keycode = KEY_ESCAPE
		reopen_esc.pressed = true
		root._unhandled_input(reopen_esc)
		if not root.fault_modal_visible():
			failures.append("ESC while faulted must reopen a hidden FaultModal")
		if not root.restart_after_fault():
			failures.append("restart_after_fault should clear the no-save probe")

		# 124 must reach the production picture stage through VmController's provider; the
		# pointer also stays inert (-1,-1) until a real mouse event arrives (D-09).
		if root.router.mouse_seen:
			failures.append("GameRoot pointer must stay unseen before mouse input")
		root.stage.draw_picture(1200, 0, "SystemFile/WindowBase.png", "",
			[0, 1, 1, 1, 255, 512, 230, 100, 0], 1, 0)
		root.vm.SetPointer(512, 230)
		root.vm.BeginFrameInput()
		if root.vm.PictureStateBridge(1200, 8) != 1:
			failures.append("GameRoot provider must answer 124 hover through PictureStage")

		# Host callbacks still drive the GDScript windows directly.
		root._on_message("Hello", 1)
		if not root.message.is_open():
			failures.append("MessageRequested path did not open the window")
		root.message.confirm()
		root._on_message("Plain", -1)
		if not root.message.is_open():
			failures.append("a plain message (face=-1) must still open the window")
		root.message.confirm()
		root.message.close()
		root._on_choices(["A", "B"])
		if not root.choice.is_open:
			failures.append("ChoicesRequested path did not open the choice window")
		root.vm.ShowChoices(PackedStringArray(["Locked"]), false)
		if root.choice.allow_cancel:
			failures.append("102 bit4 must disable choice cancellation in the window")
		root.choice.cancel()
		if not root.choice.is_open:
			failures.append("a non-cancellable choice must ignore cancel")
		root.session.CancelChoice()
		root._on_choices(["A", "B"])
		# 126 state 2 must also stop the wheel from moving the choice cursor.
		root.vm.ApplyInputPermission(0x210)
		var wheel_before: int = root.choice.selected
		root._on_wheel(-1)
		if root.choice.selected != wheel_before:
			failures.append("126 state 2 must block the wheel cursor")
		root.vm.ApplyInputPermission(0x010)
		root._on_wheel(1)
		if root.choice.selected == wheel_before:
			failures.append("the wheel must still move when the direction is allowed")
		root.choice.cancel()
		if root.choice.is_open:
			failures.append("choice cancel should close the window")

		# A keyboard decide that commits a choice must stay masked until release, otherwise
		# the next 123 poll in the same event consumes it and closes the Tips tutorial.
		var held_phase: String = root.phase
		root.phase = "bedroom"
		root.router.clear_pointer_latches()
		root.router.scripted_key_mask = InputRouter.MASK_OK
		root.router.last_input_source = "keyboard"
		root.choice.open(PackedStringArray(["Tips"]), Vector2(260, 220))
		root._on_choice_chosen(0)
		if not root.router.action_entry_suppressed():
			failures.append("a keyboard choice commit must suppress the held decide key")
		if (root.router.held_mask() & InputRouter.MASK_OK) != 0 or root.router.left_frame_pressed():
			failures.append("the held decide key must not reach the next 123/124 poll")
		root.router.scripted_key_mask = 0
		var choice_key_up := InputEventKey.new()
		choice_key_up.keycode = KEY_Z
		choice_key_up.pressed = false
		root.router.handle_event(choice_key_up)
		if root.router.action_entry_suppressed():
			failures.append("releasing the choice decide key must restore input")
		root.router.scripted_key_mask = -1
		root.phase = held_phase

		# Pointer hover moves the choice cursor and a click commits that row. Use a
		# standalone widget: the live title event must not receive a synthetic pick before the
		# scripted replay starts (it would leave the VM waiting on a decision).
		var probe := ChoiceWindow.new(root.assets)
		root.add_child(probe)
		probe.open(PackedStringArray(["Alpha", "Beta", "Gamma"]), Vector2(260, 220))
		var rows: Array = probe.row_rects()
		if rows.size() != 3:
			failures.append("expected three choice rows, got %d" % rows.size())
		else:
			var target: Rect2 = rows[1]
			var hovered := probe.hover_at(target.position + target.size * 0.5)
			if hovered != 1 or probe.hovered_index() != 1:
				failures.append("hover should land on row 1 (got %d)" % probe.hovered_index())
			if probe.selected != 1:
				failures.append("hover must move the cursor to row 1 (got %d)" % probe.selected)
			var picked := [-1]
			probe.chosen.connect(func(index: int) -> void: picked[0] = index)
			probe.confirm()
			if picked[0] != 1:
				failures.append("confirm must commit the hovered row (got %d)" % picked[0])
		probe.queue_free()

		# The session replays the retail chain under scripted input. 418 frames is
		# the frozen core checkpoint (oracle/fixtures/session_core_save_state.json).
		root.session.SetScriptedInput(true)
		var guard := 0
		while root.phase != "bedroom" and guard < 900:
			root.advance_frame()
			guard += 1
		if root.phase != "bedroom":
			failures.append("scripted session never reached the bedroom (got %s)" % root.phase)
		else:
			if root.frames != 418:
				failures.append("scripted session should stop at frame 418 (got %d)" % root.frames)
			if root.session.MapId != 1005:
				failures.append("scripted session should land on SampleMapA 1005 (got %d)" % root.session.MapId)
			if root.session.LeaderX != 62 or root.session.LeaderY != 35:
				failures.append("leader should stand at 62,35 (got %d,%d)" % [root.session.LeaderX, root.session.LeaderY])
			if not root.map_view.visible:
				failures.append("the bedroom map layer should be visible")
			# A paired 101→102 prompt and its rows must share the frame; picking one
			# closes both the choice window and the held prompt.
			root.vm.ShowMessageForChoice("Paired prompt", -1)
			root.vm.ShowChoices(PackedStringArray(["A", "B"]), true)
			if not root.message.is_open() or not root.message.choice_attached() or not root.choice.is_open:
				failures.append("a paired prompt must keep the message and choice windows open together")
			root.choice.confirm()
			if root.message.is_open() or root.choice.is_open:
				failures.append("selecting a paired choice must close both windows")

		# 126 state 2 on OK must block the map action key, and state 1 on Up
		# must stop both walking and turning. Apply raw 126 args through the VM bridge.
		if root.phase == "bedroom":
			root.vm.ApplyInputPermission(0x201)
			root._on_action()
			root.advance_frame()
			if root.vm.ActionKeyRequested:
				failures.append("126 state 2 must block the bedroom action key")
			root.vm.ApplyInputPermission(0x001)
			var y0: int = root.session.LeaderY
			var facing0: int = root.session.Facing
			root.vm.ApplyInputPermission(0x110)
			root._on_move(0, -1)
			if root.session.LeaderY != y0 or root.session.Facing != facing0:
				failures.append("126 movement ban must not move or turn the leader")
			root.vm.ApplyInputPermission(0x000)
			var move_x: int = root.session.LeaderX
			var move_y: int = root.session.LeaderY
			root._on_move(1, 0)
			if root.session.LeaderX != move_x or root.session.LeaderY != move_y:
				failures.append("bedroom WASD/arrows must not move the hidden leader")
			root.vm.ApplyInputPermission(0x010)

		# Load must reset screen_tint, message.position_mode, and nameplate.
		if root.phase == "bedroom":
			var pre_save_lx: int = root.session.LeaderX
			var pre_save_ly: int = root.session.LeaderY
			if root.session.SaveGame():
				root.stage.set_screen_tint(0x001E1E32, 0)
				root._on_message_options_changed(0, WolfConst.MSG_POS_CENTER, 0, "妹妹", "")
				root._on_message("居中对白", -1)
				if root.message.position_mode != WolfConst.MSG_POS_CENTER:
					failures.append("test setup must enter center message mode before load")
				if not root.session.LoadGame():
					failures.append("LoadGame must succeed for tint/mode reset check")
				if not root.stage.screen_tint_multiplier().is_equal_approx(Color.WHITE):
					failures.append("LoadGame must reset screen_tint to neutral white (got %s)" % str(root.stage.screen_tint_multiplier()))
				if root.message.position_mode != WolfConst.MSG_POS_BOTTOM:
					failures.append("LoadGame must reset message.position_mode to MSG_POS_BOTTOM (got %d)" % root.message.position_mode)
				if root.nameplate != null and root.nameplate.is_visible:
					failures.append("LoadGame must hide lingering nameplate")
			if root.session.LeaderX != pre_save_lx or root.session.LeaderY != pre_save_ly:
				failures.append("load reset probe should preserve saved coordinates")

		# F6/F7: save the bedroom, walk a frame, then reload the same slot.
		if root.phase == "bedroom":
			# W4 Day1-2: two live tracks must survive the save/load round trip. This scene
			# runs against the retail asset root, so use a track that root really ships.
			var track := "SystemFile/[SE]Cursor.ogg"
			root.audio.play(AudioManager.CHANNEL_BGM, track, 70, 120, 100, 0)
			root.audio.play(AudioManager.CHANNEL_BGS, track, 30, 60, 100, 0)
			var live_before: int = root.audio.track_count()
			if not root.session.SaveGame():
				failures.append("SaveGame should succeed in the bedroom")
			var save_path: String = root.session.SavePath
			if not FileAccess.file_exists(save_path):
				failures.append("save slot was not written to %s" % save_path)
			var saved_frames: int = root.frames
			root.audio.reset()
			root.advance_frame()
			root.advance_frame()
			if root.frames <= saved_frames:
				failures.append("the clock should keep advancing after a save")
			if not root.session.LoadGame():
				failures.append("LoadGame should restore the slot")
			if root.session.Frames != saved_frames:
				failures.append("load must restore the saved frame count (got %d, want %d)" % [root.session.Frames, saved_frames])
			if root.session.MapId != 1005 or root.session.LeaderX != 62 or root.session.LeaderY != 35:
				failures.append("load must restore the saved map and leader position")
			if root.audio.track_count() != live_before:
				failures.append("load must restore %d audio tracks (got %d)" % [live_before, root.audio.track_count()])
			if not root.audio.current_file(AudioManager.CHANNEL_BGM).ends_with("[SE]Cursor.ogg"):
				failures.append("the restored BGM track lost its file")
			var restored_bgs: Dictionary = root.audio.current_track(AudioManager.CHANNEL_BGS)
			if int(restored_bgs.get("loop_point", -1)) != 60 or int(restored_bgs.get("volume", -1)) != 30:
				failures.append("the restored BGS track lost loop point/volume")
			# M5-D: a corrupt main slot must fall back to .bak, and the session must say so.
			if not root.session.SaveGame():
				failures.append("second SaveGame should succeed before the backup test")
			var bak_path: String = save_path + ".bak"
			if not FileAccess.file_exists(bak_path):
				failures.append("a second save must rotate a .bak slot")
			var corrupt_main := FileAccess.open(save_path, FileAccess.WRITE)
			if corrupt_main == null:
				failures.append("could not open the main slot to corrupt it")
			else:
				corrupt_main.store_string("{ broken")
				corrupt_main.close()
			if not root.session.LoadGame():
				failures.append("LoadGame must recover from .bak when the main slot is corrupt")
			if not root.session.LoadedFromBackup:
				failures.append("LoadGame must expose the backup source (got %s)" % root.session.LoadedFrom)
			if root.session.Phase != "bedroom" or root.session.MapId != 1005:
				failures.append("the backup load must leave a playable bedroom")
			var backup_diag: String = root.dump_diagnostic_snapshot(false)
			if not backup_diag.contains("[SaveAudit] source=NativeBackupFallback"):
				failures.append("diagnostic snapshot [SaveAudit] must report NativeBackupFallback after backup load")
			if not root.session.SaveGame():
				failures.append("rewriting a clean main slot after the backup test should succeed")
			root.session.SetScriptedInput(false)

			# Save/load confirm modal executes deterministic SlotSave / SlotLoad without click injection.
			var slot3_path: String = root.session.SlotSavePath(3)
			var thumb3_path: String = root.session.SaveDirectory.path_join("save3.jpg")
			DirAccess.remove_absolute(slot3_path)
			DirAccess.remove_absolute(slot3_path + ".bak")
			DirAccess.remove_absolute(thumb3_path)
			root._modal_release_guard = false
			root.overlays.open_save_confirm(3, Vector2(200, 200), true, false, false)
			if not root.overlays.confirm_save_overwrite():
				failures.append("confirm_save_overwrite must emit and close modal")
			if not root.session.SlotExists(3) or not FileAccess.file_exists(slot3_path):
				failures.append("confirm_save_overwrite must write slot 3 directly to %s" % slot3_path)
			var slot3_frames: int = root.frames
			root._modal_release_guard = false
			root.advance_frame()
			root.advance_frame()
			if root.frames <= slot3_frames:
				failures.append("clock must advance after confirm_save_overwrite")
			root.overlays.open_save_confirm(3, Vector2(200, 200), true, true, true)
			if not root.overlays.confirm_save_load():
				failures.append("confirm_save_load must emit and close modal")
			if root.frames != slot3_frames or root.phase != "bedroom" or root.session.MapId != 1005:
				failures.append("confirm_save_load must restore slot 3 state (frames=%d want=%d phase=%s)" % [root.frames, slot3_frames, root.phase])
			root._modal_release_guard = false
			DirAccess.remove_absolute(slot3_path)
			DirAccess.remove_absolute(slot3_path + ".bak")
			DirAccess.remove_absolute(thumb3_path)

		# D-13: a core fault must latch the modal, stop the clock and lock save slots.
		var before_frames: int = root.frames
		var generation_before: int = root.session.Generation
		root.report_fault("unhandled opcode 999 at event 1 pc 0")
		if not root.faulted:
			failures.append("report_fault must latch the fault state")
		if root.phase != "faulted":
			failures.append("a fault must move the phase to faulted (got %s)" % root.phase)
		if not root.fault_modal_visible():
			failures.append("a fault must show the modal")
		if root.can_save():
			failures.append("save slots must stay locked while faulted")
		root.advance_frame()
		if root.frames != before_frames:
			failures.append("the deterministic clock must stop once faulted")
		var diagnostics: String = root.export_diagnostics()
		if diagnostics.is_empty() or not FileAccess.file_exists(diagnostics):
			failures.append("diagnostics export must write a file")
		else:
			DirAccess.remove_absolute(ProjectSettings.globalize_path(diagnostics))
		# R7-NEW-04: a rebuilt session must not inherit the previous run's vars or input policy.
		root.vm.SetVar(123, 456)
		root.vm.ApplyInputPermission(0x0102)
		if root.vm.BasicMoveDeny == 0:
			failures.append("test setup must deny movement input before the restart")
		# Fault restart must also reset screen_tint, message.position_mode, and nameplate.
		root.stage.set_screen_tint(0x00141428, 0)
		root._on_message_options_changed(0, WolfConst.MSG_POS_CENTER, 0, "妹妹", "")
		root._sync_active_nameplate()
		# D-13 recovery: a held click latched at fault time must not survive into the title.
		root.router.pointer_pressed = true
		root.router._click_latch = true
		# D-13 recovery: title restart must release the latch, hide the modal and reset the clock.
		if not root.restart_after_fault():
			failures.append("restart_after_fault must succeed while faulted")
		if not root.stage.screen_tint_multiplier().is_equal_approx(Color.WHITE):
			failures.append("restart_after_fault must reset screen_tint to white")
		if root.message.position_mode != WolfConst.MSG_POS_BOTTOM:
			failures.append("restart_after_fault must reset message.position_mode to MSG_POS_BOTTOM")
		if root.nameplate != null and root.nameplate.is_visible:
			failures.append("restart_after_fault must hide the nameplate")
		if root.faulted:
			failures.append("restart_after_fault must clear the fault latch")
		if root.phase != "title":
			failures.append("restart_after_fault must return to title (got %s)" % root.phase)
		if root.fault_modal_visible():
			failures.append("restart_after_fault must hide the fault modal")
		if root.frames != 0:
			failures.append("restart_after_fault must reset the frame clock")
		if root.session.Phase != "title":
			failures.append("restart_after_fault must restart the title event")
		if root.router.pointer_pressed or root.router._click_latch:
			failures.append("restart_after_fault must clear router click latches")
		# R7-NEW-04 / D-33: the restart must construct a fresh session, not reuse the old
		# AutoEvents latch. Replaying the retail title -> new-game chain must re-arm event 38.
		if root.session.Generation != generation_before + 1:
			failures.append("restart_after_fault must rebuild the GameSession (generation %d)" % root.session.Generation)
		if root.vm.GetVar(123) != 0:
			failures.append("restart_after_fault must clear session variables")
		if root.vm.BasicMoveDeny != 0 or root.vm.BasicAllDeny != 0 or root.vm.DeviceDeny:
			failures.append("restart_after_fault must reset the 126 input policy")
		root.session.SetScriptedInput(true)
		var replay_guard := 0
		while root.phase != "bedroom" and replay_guard < 900:
			root.advance_frame()
			replay_guard += 1
		if root.phase != "bedroom":
			failures.append("rebuilt session never reached the bedroom (got %s)" % root.phase)
		elif root.session.AutoEventStarts(38) < 1:
			failures.append("rebuilt session must re-arm one-shot auto event 38 (starts %d)" % root.session.AutoEventStarts(38))

		# M5-D: a fault can return to the newest save without rewriting the slot.
		if root.phase == "bedroom":
			if not root.session.SaveGame():
				failures.append("SaveGame before the fault-recovery test should succeed")
			var save_text_before := FileAccess.get_file_as_string(root.session.SavePath)
			root.report_fault("unhandled opcode 999 at event 1 pc 0")
			if not root.fault_recover_available():
				failures.append("fault recovery must be available when a save exists")
			if not root.recover_to_last_save():
				failures.append("recover_to_last_save must succeed from a fault")
			if root.faulted:
				failures.append("recover_to_last_save must clear the fault latch")
			if root.phase != "bedroom":
				failures.append("recover_to_last_save must land in the bedroom (got %s)" % root.phase)
			if root.fault_modal_visible():
				failures.append("recover_to_last_save must hide the fault modal")
			if root.session.MapId != 1005:
				failures.append("recover_to_last_save must load the saved map")
			var status: Array[String] = root.status_lines()
			if status.is_empty() or not status[-1].contains("fault recovery: loaded last save"):
				failures.append("recover_to_last_save must report a recovery status line")
			if FileAccess.get_file_as_string(root.session.SavePath) != save_text_before:
				failures.append("fault recovery must not rewrite the save slot")

		# F11 must toggle the display mode and restore the previous state.
		var fullscreen_before: bool = root.is_fullscreen()
		root.toggle_fullscreen()
		if root.is_fullscreen() == fullscreen_before:
			failures.append("F11 must toggle fullscreen")
		root.toggle_fullscreen()
		if root.is_fullscreen() != fullscreen_before:
			failures.append("a second F11 must restore the original window mode")

		# F4 cycles the same fullscreen latch in the headless harness.
		root.cycle_window_size()
		if root.is_fullscreen() == fullscreen_before:
			failures.append("F4 must cycle the window/fullscreen state")
		root.cycle_window_size()
		if root.is_fullscreen() != fullscreen_before:
			failures.append("a second F4 must return to the original window state")

		# F9 backlog: messages are remembered in memory and the overlay pauses the clock.
		root._on_message("Backlog probe", -1)
		if root.backlog_size() < 1:
			failures.append("messages must enter the backlog ring")
		root.message.revealed = 0.0
		root.message.finished = false
		root._on_cancel()
		if not root.message.is_open() or root.message.finished:
			failures.append("cancel during dialogue must not skip the unread line")
		root._on_wheel(1)
		if not root.message.is_open() or root.message.finished:
			failures.append("wheel down during dialogue must not confirm the line")
		root.message.close()
		root.open_backlog()
		if not root.backlog_open():
			failures.append("F9 backlog action must open the backlog overlay")
		root.close_backlog()
		if root.backlog_open():
			failures.append("closing the backlog must hide it")
		if not root.modal_release_guard():
			failures.append("closing a modal must arm the release guard")
		# Wait for physical release state to clear the guard before testing message click guard.
		root._release_modal_guard_if_free()

		# MessageWindow click guard: first click finishes typewriter reveal without arming
		# modal_release_guard (clearing pointer latches for the frame); second click closes
		# and arms modal_release_guard, blocking map clicks and masking mouse OK/Cancel.
		root.router.last_input_source = "mouse"
		root.router.pointer_pressed = true
		root.router._click_latch = true
		root._on_message("Typewriter guard test", -1)
		root.message.revealed = 0.0
		root.message.finished = false
		root._on_action()
		if not root.message.finished or not root.message.is_open():
			failures.append("first click on revealing message must finish reveal without closing")
		if root.modal_release_guard():
			failures.append("finishing reveal must not arm modal_release_guard")
		if root.router.pointer_pressed or root.router._click_latch:
			failures.append("finishing reveal via mouse must clear same-frame click latches")
		root.router.pointer_pressed = true
		root.router._click_latch = true
		root._on_action()
		if root.message.is_open() or not root.modal_release_guard():
			failures.append("confirming finished message via mouse must close and arm modal_release_guard")
		root.router.right_pressed = true
		root.router._right_click_latch = true
		if (root.router.held_mask(not root._modal_release_guard) & (InputRouter.MASK_OK | InputRouter.MASK_CANCEL)) != 0:
			failures.append("_key_state mask must suppress mouse OK/Cancel while modal_release_guard is active")
		var prev_scripted_mask: int = root.router.scripted_key_mask
		root.router.scripted_key_mask = InputRouter.MASK_OK | InputRouter.MASK_CANCEL
		if (root.router.held_mask(not root._modal_release_guard) & (InputRouter.MASK_OK | InputRouter.MASK_CANCEL)) != 0:
			failures.append("held_mask(false) must strip keyboard MASK_OK and MASK_CANCEL while modal_release_guard is active")
		root.router.scripted_key_mask = prev_scripted_mask
		var lx_guard: int = root.session.LeaderX
		var ly_guard: int = root.session.LeaderY
		root._on_map_cell_clicked(Vector2i(lx_guard + 1, ly_guard))
		if root.session.LeaderX != lx_guard or root.session.LeaderY != ly_guard:
			failures.append("_on_map_cell_clicked must ignore clicks while modal_release_guard is active")
		root.router.suppress_action_until_release()
		root._action_input_pending = true
		root._notification(Node.NOTIFICATION_APPLICATION_FOCUS_OUT)
		if root.modal_release_guard() or root.router.right_pressed:
			failures.append("FOCUS_OUT must clear modal_release_guard and router button state")
		if root.router.action_entry_suppressed() or root._action_input_pending:
			failures.append("FOCUS_OUT must clear action entry suppression and pending input flag")
		if root.map_view.cell_clicked.is_connected(root._on_map_cell_clicked):
			failures.append("bedroom map_view.cell_clicked must stay disconnected")
		root._on_map_cell_clicked(Vector2i(lx_guard + 1, ly_guard))
		if root.session.LeaderX != lx_guard or root.session.LeaderY != ly_guard:
			failures.append("bedroom map clicks must never move the hidden leader")

		# F9/F12 mutual exclusion: neither modal may open on top of the other.
		root.open_backlog()
		root.request_return_to_title()
		if root.title_confirm_open():
			failures.append("F12 title confirm must not open while F9 backlog is open")
		root.close_backlog()
		root._release_modal_guard_if_free()
		root.request_return_to_title()
		root.open_backlog()
		if root.backlog_open():
			failures.append("F9 backlog must not open while F12 title confirm is open")
		root.cancel_return_to_title()
		root._release_modal_guard_if_free()

		# Shift+F4 scaling mode cycling + window helpers + F2 stats + F3 debug overlays.
		var scale0: String = root.scaling_mode_name()
		var scale1: String = root.cycle_scaling_mode()
		var scale2: String = root.cycle_scaling_mode()
		var scale3: String = root.cycle_scaling_mode()
		if scale1 == scale0 or scale2 == scale1 or scale3 != scale0:
			failures.append("Shift+F4 must cycle through all three scaling modes (%s -> %s -> %s -> %s)" % [scale0, scale1, scale2, scale3])
		var clamped_win: Vector2i = root.clamp_window_size(Vector2i(4000, 3000), Rect2i(0, 0, 1920, 1080))
		if clamped_win != Vector2i(1920, 1080):
			failures.append("clamp_window_size must clamp oversized windows to usable rect (got %s)" % str(clamped_win))
		if root.window_growth_target(Vector2i(1024, 576), Rect2i(0, 0, 1920, 1040)) != Vector2i.ZERO:
			failures.append("F4 must enter fullscreen when 2x does not fit the usable rect")
		if root.window_growth_target(Vector2i(1024, 576), Rect2i(0, 0, 3840, 2160)) != Vector2i(2048, 1152):
			failures.append("F4 must double a 1024x576 window when 2x fits the usable rect")
		if root.window_growth_target(Vector2i(2048, 1152), Rect2i(0, 0, 3840, 2160)) != Vector2i.ZERO:
			failures.append("F4 must enter fullscreen when the next double no longer fits")
		root.vm.SetVar(160, 7)
		var v160_before: int = root.vm.GetVar(160)
		root.overlays.toggle_stats(root.vm)
		if not root.stats_open() or root.vm.GetVar(160) != v160_before:
			failures.append("F2 stats overlay must open read-only without mutating VM state")
		root.overlays.toggle_stats(root.vm)
		root.overlays.toggle_debug()
		if not root.debug_open():
			failures.append("F3 debug overlay must toggle open")
		root.overlays.toggle_debug()

		# Return-to-title confirmation: cancel keeps the run, confirm rebuilds, clears backlog, and re-enters title.
		var title_generation_before: int = root.session.Generation
		root.request_return_to_title()
		if not root.title_confirm_open():
			failures.append("return-to-title must ask for confirmation")
		root.cancel_return_to_title()
		if root.title_confirm_open():
			failures.append("cancelling return-to-title must close the modal")
		root.request_return_to_title()
		if not root.confirm_return_to_title():
			failures.append("confirming return-to-title must rebuild the session")
		if root.backlog_size() != 0:
			failures.append("returning to title must clear the backlog")
		if root.phase != "title":
			failures.append("return-to-title must land on the title (got %s)" % root.phase)
		if root.session.Generation <= title_generation_before:
			failures.append("return-to-title must rebuild GameSession")
		if root.mouse_filter != Control.MOUSE_FILTER_IGNORE:
			failures.append("GameRoot must ignore mouse_filter so InputRouter receives viewport mouse events")

		# Quick save/load API smoke when exposed on GameSessionController.
		if root.session.has_method("SaveQuick") and root.session.has_method("LoadQuick"):
			root.session.SetScriptedInput(true)
			var qg := 0
			while root.phase != "bedroom" and qg < 900:
				root.advance_frame()
				qg += 1
			if root.phase == "bedroom":
				if not root.session.SaveQuick():
					failures.append("SaveQuick should succeed in bedroom")
				elif not root.session.LoadQuick():
					failures.append("LoadQuick should succeed after SaveQuick")
			root.session.SetScriptedInput(false)

		# InputRouter letterbox bounds: hover clamps to [0,1024]x[0,576], clicks outside are ignored.
		var oob_motion := InputEventMouseMotion.new()
		oob_motion.position = Vector2(-50, 700)
		root.router.handle_event(oob_motion)
		if root.router.hover_position != Vector2(0, 576):
			failures.append("InputRouter must clamp hover_position to [0,1024]x[0,576] (got %s)" % str(root.router.hover_position))
		var oob_click := InputEventMouseButton.new()
		oob_click.button_index = MOUSE_BUTTON_LEFT
		oob_click.pressed = true
		oob_click.position = Vector2(-10, 288)
		if root.router.handle_event(oob_click):
			failures.append("InputRouter must ignore clicks outside 1024x576 logical bounds")
		root.phase = "failed"
		root._process(root.STEP)
		if not root.faulted or not root.fault_modal_visible():
			failures.append("phase=failed must surface a visible fault modal instead of a silent freeze")
		remove_child(root)
		root.queue_free()

		# Regression: GameRoot.tscn must not swallow real Viewport mouse input (MOTION / LMB / RMB / WHEEL)
		# via Control.MOUSE_FILTER_STOP, and single-frame press+release clicks must reach both
		# InputRouter latches and opcode 124 (EngineState 7/8).
		var packed_scene := load("res://scenes/GameRoot.tscn") as PackedScene
		if packed_scene == null:
			failures.append("GameRoot.tscn did not load")
		else:
			var scene_root := packed_scene.instantiate() as Control
			add_child(scene_root)
			if scene_root.mouse_filter != Control.MOUSE_FILTER_IGNORE:
				failures.append("GameRoot.tscn must set mouse_filter=MOUSE_FILTER_IGNORE")
			var win_center := get_viewport().get_screen_transform().affine_inverse() * Vector2(512, 288)
			var motion := InputEventMouseMotion.new()
			motion.position = win_center
			get_viewport().push_input(motion)
			if not scene_root.router.mouse_seen or scene_root.router.hover_updates < 1:
				failures.append("Viewport mouse motion did not reach InputRouter (mouse_seen=%s updates=%d)" % [str(scene_root.router.mouse_seen), scene_root.router.hover_updates])
			for btn in [MOUSE_BUTTON_LEFT, MOUSE_BUTTON_RIGHT]:
				var down := InputEventMouseButton.new()
				down.button_index = btn
				down.pressed = true
				down.position = win_center
				get_viewport().push_input(down)
				var up := InputEventMouseButton.new()
				up.button_index = btn
				up.pressed = false
				up.position = win_center
				get_viewport().push_input(up)
			var wheel := InputEventMouseButton.new()
			wheel.button_index = MOUSE_BUTTON_WHEEL_DOWN
			wheel.pressed = true
			wheel.position = win_center
			get_viewport().push_input(wheel)
			if not scene_root.router.left_frame_pressed() or not scene_root.router.right_frame_pressed():
				failures.append("single-frame LMB/RMB clicks did not reach InputRouter latches")
			if scene_root.router.wheel_notch() != -1:
				failures.append("Viewport wheel down did not reach InputRouter (got %d)" % scene_root.router.wheel_notch())
			scene_root.advance_frame()
			if scene_root.vm.EngineStateBridge(7) != 2 or scene_root.vm.EngineStateBridge(8) != 2:
				failures.append("single-frame LMB/RMB did not latch opcode 124 EngineState(7/8) (got %d/%d)" % [scene_root.vm.EngineStateBridge(7), scene_root.vm.EngineStateBridge(8)])
			scene_root.advance_frame()
			if scene_root.vm.EngineStateBridge(7) != 0 or scene_root.vm.EngineStateBridge(8) != 0:
				failures.append("one-frame LMB/RMB latches did not clear on the next frame (got %d/%d)" % [scene_root.vm.EngineStateBridge(7), scene_root.vm.EngineStateBridge(8)])
			scene_root.queue_free()

	# Strict glyph mode check: when Data/Lolita.ttf is present, strict mode drops OS fallback.
	UiSkin.set_strict_font_mode(false)
	var f_normal: Font = UiSkin.font()
	UiSkin.set_strict_font_mode(true)
	var f_strict: Font = UiSkin.font()
	if f_normal is FontFile and f_strict is FontFile:
		if (f_strict as FontFile).fallbacks.size() != 0 or (f_strict as FontFile).allow_system_fallback:
			failures.append("UiSkin strict font mode must drop system fallback on Data/Lolita.ttf")
	UiSkin.clear_strict_font_mode_override()

	# Title Continue -> Save/Load wheel must not switch title menu -> cancel returns to live title.
	var title_root = load("res://presentation_gd/GameRoot.gd").new()
	add_child(title_root)
	for i in range(900):
		title_root._process(title_root.STEP)
		if title_root.choice.is_open:
			break
		if i > 5 and i % 5 == 0:
			var l_down := InputEventMouseButton.new()
			l_down.button_index = MOUSE_BUTTON_LEFT
			l_down.pressed = true
			l_down.position = Vector2(512, 520)
			title_root.router.handle_event(l_down)
			title_root._process(title_root.STEP)
			var l_up := InputEventMouseButton.new()
			l_up.button_index = MOUSE_BUTTON_LEFT
			l_up.pressed = false
			l_up.position = Vector2(512, 520)
			title_root.router.handle_event(l_up)
	for _i in range(4):
		title_root._process(title_root.STEP)
	if not title_root.choice.is_open:
		failures.append("title_root failed to reach title choice menu (phase=%s frames=%d msg=%s waiting=%s running=%s inst=%s)" % [
			title_root.phase, title_root.frames, str(title_root.message.is_open()),
			str(title_root.vm.IsWaitingForMessage()), str(title_root.vm.IsRunning()),
			title_root.session.DescribeInstances()])
	else:
		title_root.choice.selected = 1
		title_root.choice.confirm()
		for _i in range(20):
			title_root._process(title_root.STEP)
		if title_root.choice.is_open:
			failures.append("title choice window must stay closed inside CE131 Save/Load screen")
		var ce131_mode: int = title_root.session.GetCommonEventSelf(131, 0)
		var ce131_slot_mode: int = title_root.session.GetSaveSlotMode()
		var ce131_row: int = title_root.session.GetCommonEventSelf(131, 10)
		var ce131_page: int = title_root.session.GetCommonEventSelf(131, 11)
		if ce131_mode != 1 or ce131_slot_mode != 1:
			failures.append("CE131 load screen must expose cself[0]=1 via GetCommonEventSelf/GetSaveSlotMode (got %d/%d)" % [ce131_mode, ce131_slot_mode])
		if ce131_row < 0 or ce131_page < 0:
			failures.append("CE131 cursor/page cself[10/11] must be non-negative (got row=%d page=%d)" % [ce131_row, ce131_page])
		if title_root._import_save.thumbnail_page != ce131_page:
			failures.append("opening the load screen must prefetch its current thumbnail page")
		var bar_rect: Rect2 = title_root.overlays.save_page_bar_rect()
		if bar_rect.size.x <= 0.0 or bar_rect.position.y < 300.0 or bar_rect.end.y > 402.0 or bar_rect.end.x >= 976.0:
			failures.append("SavePageBar must sit between notice box (y<=300) and shifted preview (y>=402) clear of arrow 12005: %s" % str(bar_rect))
		if title_root.overlays._save_bar_quicksave_btn == null or title_root.overlays._save_bar_quickload_btn == null:
			failures.append("SavePageBar must build quick-save and quick-load buttons")
		elif not title_root.overlays._save_bar_quicksave_btn.disabled or title_root.overlays._save_bar_quickload_btn.disabled:
			failures.append("On title save screen, SavePageBar quick-save must be disabled and quick-load enabled")
		var _click_save_pos := func(pos: Vector2) -> void:
			var l_dn := InputEventMouseButton.new()
			l_dn.button_index = MOUSE_BUTTON_LEFT
			l_dn.pressed = true
			l_dn.position = pos
			title_root.router.handle_event(l_dn)
			title_root._process(title_root.STEP)
			var l_up := InputEventMouseButton.new()
			l_up.button_index = MOUSE_BUTTON_LEFT
			l_up.pressed = false
			l_up.position = pos
			title_root.router.handle_event(l_up)
			for _k in range(15):
				title_root._process(title_root.STEP)
		var prev_guard := 0
		while int(title_root.session.GetCommonEventSelf(131, 11)) > 0 and title_root.stage.is_picture_visible(12004) and prev_guard < 16:
			_click_save_pos.call(title_root.stage.picture_rect(12004).get_center())
			prev_guard += 1
		if int(title_root.session.GetCommonEventSelf(131, 11)) != 0:
			failures.append("expected Save/Load UI to reach page 0 (got %d)" % int(title_root.session.GetCommonEventSelf(131, 11)))
		if title_root.stage.is_picture_visible(12004) or not title_root.stage.is_picture_visible(12005):
			failures.append("on save page 0, 12004 must be hidden and 12005 must be visible")
		var pic_12005: Control = title_root.stage._pictures.get(12005, null)
		if pic_12005 == null or pic_12005.material != null:
			failures.append("save page arrow 12005 must render with normal alpha blend (material == null)")
		_click_save_pos.call(title_root.stage.picture_rect(12005).get_center())
		if int(title_root.session.GetCommonEventSelf(131, 11)) != 1 or title_root.overlays.save_confirm_open():
			failures.append("clicking right arrow 12005 must advance to page 1 without opening save confirm (page=%d)" % int(title_root.session.GetCommonEventSelf(131, 11)))
		if title_root._import_save.thumbnail_page != 1 or not title_root._import_save._thumbnail_keys.has("tex:save/save5.jpg") \
				or title_root._import_save._thumbnail_keys.has("tex:save/save1.jpg"):
			failures.append("page turns must replace the previous thumbnail selection")
		if not title_root.stage.is_picture_visible(12004) or not title_root.stage.is_picture_visible(12005):
			failures.append("on save page 1, both 12004 and 12005 arrows must be visible")
		_click_save_pos.call(title_root.stage.picture_rect(12004).get_center())
		if int(title_root.session.GetCommonEventSelf(131, 11)) != 0 or title_root.stage.is_picture_visible(12004):
			failures.append("clicking left arrow 12004 must return to page 0 and hide 12004 (page=%d)" % int(title_root.session.GetCommonEventSelf(131, 11)))
		# Touch tap on expanded 44x64 hitbox corner of 12005 must flip page in touch mode too.
		var touch_arrow_pt: Vector2 = title_root.stage.picture_rect(12005).end - Vector2(3.0, 3.0)
		var t_dn := InputEventScreenTouch.new()
		t_dn.index = 0
		t_dn.pressed = true
		t_dn.position = touch_arrow_pt
		title_root.router.handle_event(t_dn)
		title_root._process(title_root.STEP)
		var t_up := InputEventScreenTouch.new()
		t_up.index = 0
		t_up.pressed = false
		t_up.position = touch_arrow_pt
		title_root.router.handle_event(t_up)
		for _k in range(15):
			title_root._process(title_root.STEP)
		if int(title_root.session.GetCommonEventSelf(131, 11)) != 1 or not title_root._save_load_ui_active():
			failures.append("touch tapping expanded arrow 12005 hitbox must flip to page 1 without exiting save UI (page=%d)" % int(title_root.session.GetCommonEventSelf(131, 11)))
		# Advance to last page and verify right arrow hides cleanly, then step back one page.
		var guard_hops := 0
		while title_root.stage.is_picture_visible(12005) and guard_hops < 10:
			_click_save_pos.call(title_root.stage.picture_rect(12005).get_center())
			guard_hops += 1
		var last_page: int = int(title_root.session.GetCommonEventSelf(131, 11))
		if last_page < 1 or title_root.stage.is_picture_visible(12005) or not title_root.stage.is_picture_visible(12004):
			failures.append("reaching last save page must hide 12005 and keep 12004 visible (page=%d)" % last_page)
		_click_save_pos.call(title_root.stage.picture_rect(12004).get_center())
		if int(title_root.session.GetCommonEventSelf(131, 11)) != last_page - 1 or not title_root.stage.is_picture_visible(12005):
			failures.append("clicking 12004 from last page must step back and restore 12005")
		var before_f3 := str(title_root.stage._cmds.get(3, {}).get("file", ""))
		var w_down := InputEventMouseButton.new()
		w_down.button_index = MOUSE_BUTTON_WHEEL_DOWN
		w_down.pressed = true
		w_down.position = Vector2(512, 288)
		title_root.router.handle_event(w_down)
		for _i in range(5):
			title_root._process(title_root.STEP)
		if str(title_root.stage._cmds.get(3, {}).get("file", "")) != before_f3 or title_root.choice.is_open:
			failures.append("mouse wheel inside Save/Load UI must not switch title menu options")
		var cancel_guard := 0
		while title_root._save_load_ui_active() and cancel_guard < 8:
			var r_down := InputEventMouseButton.new()
			r_down.button_index = MOUSE_BUTTON_RIGHT
			r_down.pressed = true
			r_down.position = Vector2(512, 288)
			title_root.router.handle_event(r_down)
			for _i in range(4):
				title_root._process(title_root.STEP)
			var r_up := InputEventMouseButton.new()
			r_up.button_index = MOUSE_BUTTON_RIGHT
			r_up.pressed = false
			r_up.position = Vector2(512, 288)
			title_root.router.handle_event(r_up)
			for _i in range(12):
				title_root._process(title_root.STEP)
			cancel_guard += 1
		for _i in range(120):
			title_root._process(title_root.STEP)
			if title_root.choice.is_open and title_root.stage.picture_rect(12000).size.x <= 0.0:
				break
		if not title_root.choice.is_open or title_root.stage.picture_rect(12000).size.x > 0.0:
			failures.append("canceling Save/Load UI must return to an interactive title menu (choice_open=%s slot12000=%s)" % [str(title_root.choice.is_open), str(title_root.stage.picture_rect(12000))])
	title_root.queue_free()

	var item_root = load("res://presentation_gd/GameRoot.gd").new()
	add_child(item_root)
	item_root.vm.StopAll()
	item_root.stage.clear_pictures()
	var item_entries: Array[int] = []
	var item_entry_roots: Array[bool] = []
	item_root.vm.connect("ForegroundEventEntered",
		func(event_id: int, is_root: bool) -> void:
			item_entries.append(event_id)
			item_entry_roots.append(is_root))
	var item_down := InputEventMouseButton.new()
	item_down.button_index = MOUSE_BUTTON_LEFT
	item_down.pressed = true
	item_down.position = Vector2(512, 288)
	item_root.router.handle_event(item_down)
	if not item_root._action_input_pending or not item_root.router.action_input_held():
		failures.append("test setup must leave the CE235 opening action pending")
	item_root.vm.StartEventAt(14, 16)
	item_root._process(item_root.STEP)
	if not item_entries.has(128):
		failures.append("CE14 must reach CE128's foreground entry")
	var ce128_entry := item_entries.find(128)
	if not item_entry_roots.has(true) or ce128_entry < 0 or item_entry_roots[ce128_entry]:
		failures.append("CE128 entry must report itself as a child event")
	if not item_root.router.action_entry_suppressed():
		failures.append("the CE128 entry must suppress the opening click until release")
	for _i in range(40):
		item_root._process(item_root.STEP)
	if not _item_rows_visible(item_root):
		failures.append("the opening click must not close the CE128 item panel")
	var item_up := InputEventMouseButton.new()
	item_up.button_index = MOUSE_BUTTON_LEFT
	item_up.pressed = false
	item_up.position = Vector2(512, 288)
	item_root.router.handle_event(item_up)
	if item_root.router.action_entry_suppressed():
		failures.append("releasing the opening click must end the CE128 entry guard")
	var item_close := InputEventMouseButton.new()
	item_close.button_index = MOUSE_BUTTON_RIGHT
	item_close.pressed = true
	item_close.position = Vector2(512, 288)
	item_root.router.handle_event(item_close)
	for _i in range(1):
		item_root._process(item_root.STEP)
	item_up = InputEventMouseButton.new()
	item_up.button_index = MOUSE_BUTTON_RIGHT
	item_up.pressed = false
	item_up.position = Vector2(512, 288)
	item_root.router.handle_event(item_up)
	for _i in range(24):
		item_root._process(item_root.STEP)
	if _item_rows_visible(item_root):
		failures.append("closing CE128 must fade every item-list row, not leave text residue")
	# Held LMB on a root foreground event must also suppress until release, and EngineState(7) must not wipe _click_latch.
	var click_check_up := InputEventMouseButton.new()
	click_check_up.button_index = MOUSE_BUTTON_LEFT
	click_check_up.pressed = false
	click_check_up.position = Vector2(512, 288)
	item_root.router.handle_event(click_check_up)
	item_root.router.clear_frame_latches()
	item_root.router.clear_suppression()
	var click_probe := InputEventMouseButton.new()
	click_probe.button_index = MOUSE_BUTTON_LEFT
	click_probe.pressed = true
	click_probe.position = Vector2(512, 288)
	item_root.router.handle_event(click_probe)
	item_root.vm.SetPointerPressed(true)
	item_root.vm.BeginFrameInput()
	var _es7: int = item_root.vm.EngineStateBridge(7)
	if not item_root.router.click_latched():
		failures.append("polling EngineState(7) must not steal _click_latch from opcode 123")
	item_root._on_event_entered(128, true)
	if not item_root.router.action_entry_suppressed():
		failures.append("root foreground event entry while action held must suppress until release")
	item_root.router.handle_event(click_check_up)
	# Transient reset clears tint, speaker, 2005 center message mode, and suppression; modal pauses message typewriter.
	item_root.stage.set_screen_tint(0x323250, 0)
	item_root._on_message_options_changed(0, 2005, 0, "妹妹", "")
	item_root.message.open("night narration")
	item_root.open_backlog()
	item_root._process(item_root.STEP)
	if not item_root.message.paused:
		failures.append("opening backlog modal must pause message typewriter")
	item_root._reset_presentation_transient_state()
	if item_root.message.paused or item_root._active_msg_pos_mode != item_root._WolfConst.MSG_POS_BOTTOM or item_root.stage.screen_tint_multiplier() != Color.WHITE:
		failures.append("transient reset must restore bottom message mode, clear tint, and clear modal pause")
	var diag: String = item_root.dump_diagnostic_snapshot(false)
	for section in ["[Font]", "[Assets]", "[AssetDB]", "[SaveAudit]", "[VM]", "[Input]", "[PictureDump]", "[RecentLogs]"]:
		if not diag.contains(section):
			failures.append("diagnostic snapshot missing %s section" % section)
	for field in ["used_bytes=", "budget_bytes=", "evictions=", "background_trims="]:
		if not diag.contains(field):
			failures.append("diagnostic snapshot [AssetDB] missing %s" % field)
	item_root.queue_free()

	_test_ux_and_multiplatform(script, failures)
	_test_mobile_4issues_regression(script, failures)
	_test_ci_and_ux_fixes_regression(script, failures)
	_test_ios_background_picker_and_hbox_regression(script, failures)
	_test_ios_plat_ux_p2_regression(script, failures)
	_test_deep_review_gd_p0_p1_p2(script, failures)
	_test_round4_runtime_and_input_regression(script, failures)
	_test_full_chain_redaction_and_diagnostics_regression(failures)
	_test_opcode123_mouse_device_routing_and_guards(script, failures)
	_test_folded_opcode123_eval_and_resync(script, failures)
	_test_mobile_modal_slider_and_cancel_gestures(failures)
	_test_display_fps_tiers_pacing_and_low_power_prefs(failures)
	_test_mobile_viewport_coordinates(script, failures)
	_test_device_poll_intervals(script, failures)
	_test_packed_step_parity(script, failures)
	_test_overlay_dirty_state(script, failures)
	_test_bedroom_status_prefetch(script, failures)
	_test_mobile_title_save_prefetch(script, failures)
	_test_save_thumbnail_lazy_capture_and_async_serialization(script, failures)
	_test_subframe_visual_interpolation_and_hitboxes(failures)
	_test_low_power_idle_toggle_and_drawer_behavior(script, failures)
	_test_save_page_quick_buttons_and_quickload_status(script, failures)
	_test_load_curtain_and_visible_scene_detection(script, failures)
	_test_curtain_modal_restore_guard_and_prefetch_queue(script, failures)
	_test_accumulator_flight_folding_and_android_memory_diagnostics(script, failures)
	_test_mobile_ux_settings_double_tap_and_title_save_delete(script, failures)
	_test_r24_save_transfer_and_golden_slot_loads(script, failures)

	if failures.is_empty():
		print("GAME_ROOT_TEST_OK")
		get_tree().quit(0)
	else:
		for failure in failures:
			print("GAME_ROOT_TEST_FAILED: ", failure)
		get_tree().quit(1)


func _item_rows_visible(root) -> bool:
	for slot in root.stage._cmds.keys():
		if int(slot) >= 15000 and int(slot) < 15010:
			var state: Dictionary = root.stage._states.get(int(slot), {}).get("current", {})
			if root.stage.picture_rect(int(slot)).size.x > 0.0 and int(state.get("opacity", 0)) > 0:
				return true
	return false


func _test_ux_and_multiplatform(script, failures: Array[String]) -> void:
	# 1. Hotkeys parser: overrides valid entries, clears conflicting defaults, and round-trips version=2.
	var hotkeys: Dictionary = script.parse_hotkeys_text("backlog=F9\nframe_rate = F1\nwindow_size=F2\nbad_line\nquick_save=NotAKey\nunknown=F4\n")
	if int(hotkeys.get("backlog", KEY_NONE)) != KEY_F9 or int(hotkeys.get("frame_rate", KEY_NONE)) != KEY_F1 or int(hotkeys.get("window_size", KEY_NONE)) != KEY_F2:
		failures.append("parse_hotkeys_text must apply valid hotkey overrides")
	if int(hotkeys.get("stats", KEY_NONE)) != KEY_NONE:
		failures.append("parse_hotkeys_text must clear conflicting untouched default when another action binds its key")
	if int(hotkeys.get("quick_save", KEY_NONE)) != KEY_F6:
		failures.append("parse_hotkeys_text must keep default when key string is invalid")
	var legacy_hotkeys: Dictionary = script.parse_hotkeys_text("backlog=F4\nquick_save=F5\n")
	if int(legacy_hotkeys.get("backlog", KEY_NONE)) != KEY_F4 or int(legacy_hotkeys.get("quick_save", KEY_NONE)) != KEY_F5 \
			or int(legacy_hotkeys.get("window_size", KEY_NONE)) != KEY_NONE or int(legacy_hotkeys.get("frame_rate", KEY_NONE)) != KEY_NONE:
		failures.append("legacy hotkeys F4/F5 overrides must clear conflicting defaults (got %s)" % str(legacy_hotkeys))
	var formatted_hk: String = script.format_hotkeys_text(legacy_hotkeys)
	if not formatted_hk.begins_with("version=2\n") or script.parse_hotkeys_text(formatted_hk) != legacy_hotkeys:
		failures.append("format_hotkeys_text must emit version=2 and round-trip cleanly")

	var root = script.new()
	add_child(root)

	# 2. Performance tier cycling: 60 -> 30 -> 15 -> 60.
	if root.target_fps() != 60 or root.cycle_performance_tier() != 30 or root.cycle_performance_tier() != 15 or root.cycle_performance_tier() != 60:
		failures.append("cycle_performance_tier must cycle 60 -> 30 -> 15 -> 60")

	# 3. iOS compliance hides Quit option (slot 5 / choice index 2) and blocks endgame quit.
	root.set_ios_override(1)
	root.stage.draw_picture(3, 0, "Picture/menu1_b.png", "", [0, 1, 1, 1, 255, 10, 400, 100], 0, 0)
	root.stage.draw_picture(4, 0, "Picture/menu2_b.png", "", [0, 1, 1, 1, 255, 10, 450, 100], 0, 0)
	root.stage.draw_picture(5, 0, "Picture/menu3_b.png", "", [0, 1, 1, 1, 255, 10, 500, 100], 0, 0)
	root.phase = "title"
	root._on_choices(["开始", "读取", "退出"], 2)
	if root.choice.override_rects.size() != 2 or root.choice.selected > 1:
		failures.append("iOS title menu must hide Quit option and clamp override_rects to 2")
	if root.stage._cmds.has(5):
		failures.append("iOS title menu must hide picture slot 5")
	root.choice.close()
	root.set_ios_override(0)

	# 4. 7-level back-key routing and pause/focus-in lifecycle.
	var prev_phase: String = root.phase
	root.phase = "bootstrap"
	if root.handle_back_request() != "bootstrap_ignored":
		failures.append("back request during bootstrap must be ignored")
	root.phase = "setup"
	if root.handle_back_request() != "setup_ignored":
		failures.append("back request during setup must be ignored")
	root.phase = "title"
	if root.handle_back_request() != "title_quit_confirm" or not root.overlays.quit_confirm_open():
		failures.append("back request on top-level title must open QuitConfirm")
	if root.handle_back_request() != "modal_closed" or root.overlays.quit_confirm_open():
		failures.append("back request with modal open must close QuitConfirm")
	root.phase = "bedroom"
	root.vm.ApplyInputPermission(0x202)
	root.choice.open(PackedStringArray(["A", "B"]), Vector2(-1, -1), true, 0)
	if root.handle_back_request() != "choice_cancel_blocked":
		failures.append("back request with open choice submenu must respect BasicAllDeny bit 2")
	root.vm.ApplyInputPermission(0x002)
	if root.handle_back_request() != "submenu_cancel":
		failures.append("back request with open choice submenu must inject submenu_cancel")
	root.choice.close()
	root.vm.StartEvent(131)
	root.stage.draw_picture(12050, 0, "SystemFile/WindowBase.png", "", [0, 1, 1, 1, 255, 512, 230, 100, 0], 1, 0)
	root.vm.ApplyInputPermission(0x202)
	if root.handle_back_request() != "save_ui_cancel_blocked":
		failures.append("back request inside Save UI must respect BasicAllDeny bit 2")
	root.vm.ApplyInputPermission(0x002)
	if root.handle_back_request() != "submenu_cancel":
		failures.append("back request inside Save UI must inject submenu_cancel when allowed")
	root.vm.StopAll()
	root.stage.clear_pictures()
	root._transition_frames = 5
	if root.can_open_quick_ui():
		failures.append("can_open_quick_ui must block quick UI during active transitions")
	root._transition_frames = 0
	root.router.touch_sidebar_swipe.emit(true)
	if not root.overlays.drawer_open():
		failures.append("touch_sidebar_swipe(true) must open mobile quick drawer")
	if root.handle_back_request() != "drawer_closed" or root.overlays.drawer_open():
		failures.append("back request with drawer open must close drawer")
	if root.handle_back_request() != "in_game_title_confirm" or not root.title_confirm_open():
		failures.append("in-game back request must open return-to-title confirmation")
	root.cancel_return_to_title()
	root.phase = prev_phase

	# Window clamping and aspect="keep" safe-area letterbox subtraction.
	if script.fit_window_size(Vector2i(2048, 1152), Rect2i(0, 0, 1920, 1040)) != Vector2i(1848, 1040):
		failures.append("fit_window_size must shrink 2048x1152 proportionally inside 1920x1040")
	if script.fit_window_size(Vector2i(1024, 576), Rect2i(0, 0, 1920, 1040)) != Vector2i(1024, 576):
		failures.append("fit_window_size must not enlarge windows already inside usable rect")
	var insets_bar_only: Dictionary = script.safe_area_insets(Vector2i(2400, 1080), Rect2i(120, 0, 2280, 1080), Vector2i(1024, 576), false)
	if absf(float(insets_bar_only.get("left", -1.0))) > 0.01:
		failures.append("cutout inside 240px left letterbox bar must yield 0 design inset, got %s" % str(insets_bar_only))
	var insets_overlap: Dictionary = script.safe_area_insets(Vector2i(2400, 1080), Rect2i(270, 0, 2130, 1080), Vector2i(1024, 576), false)
	if absf(float(insets_overlap.get("left", -1.0)) - 16.0) > 0.01:
		failures.append("30px overlap past 240px letterbox bar at 1.875x must yield 16 design px, got %s" % str(insets_overlap))

	root._notification(Node.NOTIFICATION_APPLICATION_FOCUS_IN)
	if not root.modal_release_guard() or not root._window_focused:
		failures.append("FOCUS_IN must arm _modal_release_guard to block click-through")
	root._notification(Node.NOTIFICATION_APPLICATION_FOCUS_OUT)
	if root._window_focused:
		failures.append("FOCUS_OUT must mark _window_focused=false")
	root._notification(Node.NOTIFICATION_APPLICATION_RESUMED)
	if not root._window_focused or root._app_paused or not root.modal_release_guard():
		failures.append("APPLICATION_RESUMED must clear _app_paused, restore _window_focused, and arm modal_release_guard")
	root._notification(Node.NOTIFICATION_APPLICATION_PAUSED)
	if root.modal_release_guard() or root._window_focused or not root._app_paused:
		failures.append("APPLICATION_PAUSED must set _app_paused and clear held latches cleanly")
	var paused_frames_before: int = root.frames
	var paused_acc_before: float = root._accumulator
	root._process(root.STEP * 2.0)
	if root.frames != paused_frames_before or root._accumulator != paused_acc_before:
		failures.append("APPLICATION_PAUSED must freeze VM step and _accumulator during _process")
	root._notification(Node.NOTIFICATION_APPLICATION_RESUMED)
	root._modal_release_guard = false

	# Lifecycle notifications drive AssetDB background trim and OS memory-warning eviction.
	var prev_policy: AssetDB.MemoryPolicy = root.assets.memory_policy
	var prev_bg_trims: int = root.assets.background_trims
	root.assets.clear()
	root.assets.set_memory_policy(AssetDB.MemoryPolicy.new("android", 8192, 0.25, false))
	var held_tex := ImageTexture.create_from_image(Image.create(16, 16, false, Image.FORMAT_RGBA8))
	var extra_tex := ImageTexture.create_from_image(Image.create(16, 16, false, Image.FORMAT_RGBA8))
	root.assets._store("tex:lifecycle_a.png", held_tex, 2048)
	root.assets._store("tex:lifecycle_b.png", extra_tex, 2048)
	root._notification(Node.NOTIFICATION_APPLICATION_PAUSED)
	if root.assets.used_bytes > 2048 or root.assets.background_trims != prev_bg_trims + 1:
		failures.append("APPLICATION_PAUSED must trim AssetDB to mobile background watermark (used=%d trims=%d)" % [root.assets.used_bytes, root.assets.background_trims])
	root._notification(Node.NOTIFICATION_OS_MEMORY_WARNING)
	if root.assets.used_bytes != 0:
		failures.append("NOTIFICATION_OS_MEMORY_WARNING must trim AssetDB cache to 0 bytes (got %d)" % root.assets.used_bytes)
	if not is_instance_valid(held_tex) or held_tex.get_width() != 16:
		failures.append("NOTIFICATION_OS_MEMORY_WARNING must keep externally referenced textures valid")
	var lifecycle_diag: String = root.dump_diagnostic_snapshot(false)
	if not lifecycle_diag.contains("[AssetDB] used_bytes=0 budget_bytes=8192") or not lifecycle_diag.contains("background_trims=%d" % root.assets.background_trims):
		failures.append("diagnostic snapshot [AssetDB] must report live memory_stats after lifecycle trims")
	root.assets.set_memory_policy(prev_policy)
	root._notification(Node.NOTIFICATION_APPLICATION_RESUMED)
	root._modal_release_guard = false

	# R-P1-1: failed SaveGameToSlot must not overwrite existing slot thumbnail.
	var fail_thumb_path: String = root.session.SaveDirectory.path_join("save98.jpg")
	DirAccess.make_dir_recursive_absolute(root.session.SaveDirectory)
	var sentinel_f := FileAccess.open(fail_thumb_path, FileAccess.WRITE)
	if sentinel_f != null:
		sentinel_f.store_buffer("SENTINEL_THUMB".to_utf8_buffer())
		sentinel_f.close()
	root.stage.draw_picture(12000, 0, "", "", [0, 0, 0, 0, 255, 0, 0, 100], 0, 0)
	root._clean_scene_image = Image.create(32, 32, false, Image.FORMAT_RGB8)
	root._on_save_slot_save_requested(98, Vector2.ZERO, false)
	var sentinel_after := FileAccess.get_file_as_bytes(fail_thumb_path)
	if sentinel_after.get_string_from_utf8() != "SENTINEL_THUMB":
		failures.append("_on_save_slot_save_requested must not overwrite existing thumbnail when save fails")
	DirAccess.remove_absolute(fail_thumb_path)
	root.stage.clear_pictures()
	root._clean_scene_image = null

	# 5. Save/load confirm modal 4-quadrant matrix + RMB/Esc _input close + _modal_release_guard.
	root.overlays.open_save_confirm(5, Vector2(120, 200), true, false, true)
	var st_empty_load: Dictionary = root.overlays.save_confirm_mode_state()
	if bool(st_empty_load.get("open", true)):
		failures.append("load mode on empty slot must not open modal")
	root.overlays.open_save_confirm(5, Vector2(120, 200), true, true, true)
	var st_data_load: Dictionary = root.overlays.save_confirm_mode_state()
	if not bool(st_data_load.get("open", false)) or bool(st_data_load.get("can_save", true)) or not bool(st_data_load.get("can_load", false)) or not bool(st_data_load.get("can_cancel", false)):
		failures.append("load mode on existing slot must show Load + Cancel only: %s" % str(st_data_load))
	var rmb_modal := InputEventMouseButton.new()
	rmb_modal.button_index = MOUSE_BUTTON_RIGHT
	rmb_modal.pressed = true
	root.overlays._input(rmb_modal)
	if root.overlays.save_confirm_open() or not root.modal_release_guard():
		failures.append("RMB in PlayOverlays._input must close topmost modal and arm _modal_release_guard")
	root._modal_release_guard = false

	root.overlays.open_save_confirm(6, Vector2(120, 200), true, false, false)
	var st_empty_save: Dictionary = root.overlays.save_confirm_mode_state()
	if not bool(st_empty_save.get("open", false)) or not bool(st_empty_save.get("can_save", false)) or bool(st_empty_save.get("can_load", true)) or not bool(st_empty_save.get("can_cancel", false)):
		failures.append("save mode on empty slot must show Save + Cancel only: %s" % str(st_empty_save))
	var esc_modal := InputEventKey.new()
	esc_modal.keycode = KEY_ESCAPE
	esc_modal.pressed = true
	esc_modal.echo = false
	root.overlays._input(esc_modal)
	if root.overlays.save_confirm_open() or not root.modal_release_guard():
		failures.append("Esc in PlayOverlays._input must close topmost modal and arm _modal_release_guard")
	root._modal_release_guard = false

	root.overlays.open_save_confirm(6, Vector2(120, 200), true, true, false)
	var st_data_save: Dictionary = root.overlays.save_confirm_mode_state()
	if not bool(st_data_save.get("open", false)) or not bool(st_data_save.get("can_save", false)) or not bool(st_data_save.get("can_load", false)) or not bool(st_data_save.get("can_cancel", false)):
		failures.append("save mode on existing slot must show Save + Load + Cancel: %s" % str(st_data_save))
	if str(st_data_save.get("title", "")) != "存档槽 6" or str(st_data_save.get("body", "")) != "该槽位已有存档。":
		failures.append("save confirm modal title/body mismatch: %s" % str(st_data_save))
	root.overlays.cancel_save_overwrite()
	if root.overlays.save_confirm_open() or not root.modal_release_guard():
		failures.append("cancelling save overwrite must arm _modal_release_guard")
	root._modal_release_guard = false

	# 6. Cross-platform SaveTransfer ZIP validation, traversal guard, backup, and URI staging.
	var transfer_dir := ProjectSettings.globalize_path("user://ux_transfer_test")
	_remove_test_tree(transfer_dir)
	var save_dir := transfer_dir.path_join("saves")
	var backup_dir := transfer_dir.path_join("backups")
	DirAccess.make_dir_recursive_absolute(save_dir)
	DirAccess.make_dir_recursive_absolute(backup_dir)
	if PlayOverlays.is_valid_save_archive_entry("../evil.json") or PlayOverlays.is_valid_save_archive_entry("malware.exe"):
		failures.append("is_valid_save_archive_entry must reject path traversal and unsupported filenames")
	if not PlayOverlays.is_valid_save_archive_entry("save_01.json") or not PlayOverlays.is_valid_save_archive_entry("System.json"):
		failures.append("is_valid_save_archive_entry must accept valid save_NN.json and System.json")
	if not PlayOverlays.is_valid_save_archive_entry("SaveData01.sav") or not PlayOverlays.is_valid_save_archive_entry("System.sav") or not PlayOverlays.is_valid_save_archive_entry("Save/system2.sav") or not PlayOverlays.is_valid_save_archive_entry("system2.json"):
		failures.append("is_valid_save_archive_entry must accept retail SaveDataNN.sav, System.sav, system2.sav and system2.json")
	if PlayOverlays._retail_sav_slot_from_name("SaveData00.sav") != -1 \
			or PlayOverlays._retail_sav_slot_from_name("SaveData100.sav") != -1 \
			or PlayOverlays._retail_sav_slot_from_name("SaveData99.sav") != 99:
		failures.append("retail_sav_slot_from_name must reject 00/100 and accept 1..99")
	if PlayOverlays.is_valid_save_archive_entry("SaveData00.sav") \
			or PlayOverlays.is_valid_save_archive_entry("SaveData100.sav") \
			or PlayOverlays.is_valid_save_archive_entry("save_00.json") \
			or PlayOverlays.is_valid_save_archive_entry("save_100.json") \
			or PlayOverlays.is_valid_save_archive_entry("file0.rpgsave"):
		failures.append("is_valid_save_archive_entry must reject out-of-range slot 00 and 100")
	if not PlayOverlays.is_valid_save_archive_entry("file1.rpgsave") \
			or not PlayOverlays.is_valid_save_archive_entry("global.rpgsave") \
			or not PlayOverlays.is_valid_save_archive_entry("common.rpgsave") \
			or not PlayOverlays.is_valid_save_archive_entry("config.rpgsave") \
			or not PlayOverlays.is_valid_save_archive_entry("hbox_localstorage.json") \
			or not PlayOverlays.is_valid_save_archive_entry("system.sav"):
		failures.append("is_valid_save_archive_entry must accept HBOX .rpgsave/localStorage entries and lowercase system.sav")
	if not PlayOverlays.is_valid_jpeg_bytes(PackedByteArray([0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0xFF, 0xD9])) \
			or PlayOverlays.is_valid_jpeg_bytes("NOT_A_JPEG".to_utf8_buffer()):
		failures.append("is_valid_jpeg_bytes must accept valid JPEG signatures and reject fake bytes")
	if PlayOverlays.thumbnail_slot_from_name("save5.jpg") != 5 \
			or PlayOverlays.thumbnail_slot_from_name("save00.jpg") != -1 \
			or PlayOverlays.thumbnail_slot_from_name("save100.jpg") != -1:
		failures.append("thumbnail_slot_from_name must parse 1..99 and reject 0/100")
	var splash_script := load("res://presentation_gd/BootSplashOverlay.gd")
	if splash_script == null:
		failures.append("BootSplashOverlay.gd did not load")
	else:
		var splash_node: Control = splash_script.new()
		add_child(splash_node)
		if splash_node.z_index != 190:
			failures.append("BootSplashOverlay must use z_index=190 (got %d)" % splash_node.z_index)
		splash_node.size = Vector2(1024.0, 576.0)
		splash_node.call("set_progress", 0.5, true)
		if absf(float(splash_node.call("get_reveal_width")) - 512.0) > 1.0:
			failures.append("BootSplashOverlay set_progress(0.5) must reveal half width 512px (got %s)" % str(splash_node.call("get_reveal_width")))
		splash_node.call("set_progress", 1.0, false)
		splash_node._process(0.5)
		if not bool(splash_node.call("is_reveal_complete")):
			failures.append("BootSplashOverlay must complete horizontal reveal after advancing toward 1.0")
		var jpg_probe := Image.create(8, 8, false, Image.FORMAT_RGB8)
		jpg_probe.fill(Color(0.2, 0.3, 0.4))
		var jpg_tex: Texture2D = splash_script.decode_image_texture(jpg_probe.save_jpg_to_buffer())
		if jpg_tex == null or jpg_tex.get_width() != 8:
			failures.append("BootSplashOverlay.decode_image_texture must decode JPEG bytes via magic sniffing")

		# Missing logo.* with present logo2.* must clear progress layer when falling back to static splash.
		var orphan_dir := transfer_dir.path_join("splash_orphan")
		DirAccess.make_dir_recursive_absolute(orphan_dir.path_join("SystemFile"))
		var orphan_f := FileAccess.open(orphan_dir.path_join("SystemFile/logo2.jpg"), FileAccess.WRITE)
		if orphan_f != null:
			orphan_f.store_buffer(jpg_probe.save_jpg_to_buffer())
			orphan_f.close()
		var orphan_pair: Dictionary = splash_script.load_logo_pair(null, orphan_dir)
		if orphan_pair.get("progress", null) != null or not bool(orphan_pair.get("is_static_fallback", false)):
			failures.append("BootSplashOverlay must clear progress layer when falling back to static splash (got %s)" % str(orphan_pair))

		# Loose loader must resolve png/webp extensions and mixed-case SystemFile entries.
		var ext_dir := transfer_dir.path_join("splash_ext")
		DirAccess.make_dir_recursive_absolute(ext_dir.path_join("systemfile"))
		var png_f := FileAccess.open(ext_dir.path_join("systemfile/LOGO.PNG"), FileAccess.WRITE)
		if png_f != null:
			png_f.store_buffer(jpg_probe.save_png_to_buffer())
			png_f.close()
		var webp_f := FileAccess.open(ext_dir.path_join("systemfile/Logo2.WEBP"), FileAccess.WRITE)
		if webp_f != null:
			webp_f.store_buffer(jpg_probe.save_webp_to_buffer())
			webp_f.close()
		var ext_pair: Dictionary = splash_script.load_logo_pair(null, ext_dir)
		if ext_pair.get("base", null) == null or ext_pair.get("progress", null) == null or bool(ext_pair.get("is_static_fallback", true)):
			failures.append("BootSplashOverlay must resolve mixed-case png/webp logos (got %s)" % str(ext_pair))

		# Skip second decode via AssetDB when retail logos are already loaded.
		splash_node._base_rect.texture = jpg_tex
		splash_node._progress_rect.texture = jpg_tex
		splash_node._reveal_clip.visible = true
		splash_node._has_retail_textures = true
		var probe_db := AssetDB.new(orphan_dir)
		splash_node.call("load_retail_textures", probe_db)
		if probe_db.hits != 0 or probe_db.misses != 0:
			failures.append("BootSplashOverlay.load_retail_textures must skip AssetDB decode when retail textures are already loaded (hits=%d misses=%d)" % [probe_db.hits, probe_db.misses])

		# Active boot splash must pause advance_frame() after frame 1 and block keyboard/touch/back input until reveal completes.
		var prev_splash: Control = root._boot_splash
		var prev_phase_sp: String = root.phase
		root.phase = "title"
		root.frames = 0
		splash_node.call("set_progress", 0.1, true)
		root._boot_splash = splash_node
		root._process(0.05)
		if root.frames != 1:
			failures.append("GameRoot must allow one frame under boot splash to render the base scene (got frames=%d)" % root.frames)
		root._process(0.05)
		root._process(0.05)
		if root.frames != 1 or not root.router.input_blocked:
			failures.append("GameRoot must pause advance_frame and block InputRouter while boot splash is revealing (frames=%d blocked=%s)" % [root.frames, str(root.router.input_blocked)])
		var splash_actions := [0]
		var splash_action_cb := func() -> void: splash_actions[0] = int(splash_actions[0]) + 1
		root.router.action_pressed.connect(splash_action_cb)
		var sp_touch := InputEventScreenTouch.new()
		sp_touch.index = 0
		sp_touch.position = Vector2(512, 288)
		sp_touch.pressed = true
		var sp_consumed: bool = root.router.handle_event(sp_touch)
		var sp_key := InputEventKey.new()
		sp_key.keycode = KEY_F12
		sp_key.pressed = true
		root._unhandled_input(sp_key)
		var sp_back: String = root.handle_back_request()
		root.router.action_pressed.disconnect(splash_action_cb)
		if not sp_consumed or int(splash_actions[0]) != 0 or root.router.has_active_touches() or root.title_confirm_open() or root.overlays.quit_confirm_open() or sp_back != "boot_splash_ignored":
			failures.append("boot splash must intercept touch, hotkeys, and back requests (consumed=%s actions=%d touches=%s back=%s)" % [str(sp_consumed), int(splash_actions[0]), str(root.router.has_active_touches()), sp_back])
		splash_node.call("set_progress", 1.0, true)
		root._process(0.05)
		if root._boot_splash != null or root.router.input_blocked or root.frames <= 1:
			failures.append("GameRoot must dismiss boot splash, unblock input, and resume frames after reveal completes (splash=%s blocked=%s frames=%d)" % [str(root._boot_splash), str(root.router.input_blocked), root.frames])
		root._modal_release_guard = false
		root.router.input_blocked = false
		root._boot_splash = prev_splash
		root.phase = prev_phase_sp
		if is_instance_valid(splash_node):
			splash_node.queue_free()

	# Verify legacy F4=backlog override works via _unhandled_input instead of being swallowed by F4=window_size.
	var prev_hk: Dictionary = root._hotkeys.duplicate()
	root._hotkeys = script.parse_hotkeys_text("backlog=F4\n")
	var f4_ev := InputEventKey.new()
	f4_ev.keycode = KEY_F4
	f4_ev.pressed = true
	root._unhandled_input(f4_ev)
	if not root.backlog_open():
		failures.append("legacy backlog=F4 override must open backlog instead of being shadowed by window_size")
	root.close_backlog()
	root._modal_release_guard = false
	root._hotkeys = prev_hk

	var export_src_dir := transfer_dir.path_join("export_src")
	DirAccess.make_dir_recursive_absolute(export_src_dir)
	var sample_save := FileAccess.open(export_src_dir.path_join("save_01.json"), FileAccess.WRITE)
	if sample_save != null:
		sample_save.store_string("{\"schema\":\"lwsmf.save\",\"schema_version\":1,\"vars\":[0,1]}")
		sample_save.close()
	var exported_zip := transfer_dir.path_join("export.zip")
	var exp_res: Dictionary = PlayOverlays.export_saves_zip(export_src_dir, exported_zip)
	if not bool(exp_res.get("ok", false)) or not FileAccess.file_exists(exported_zip):
		failures.append("export_saves_zip must create a valid archive: %s" % str(exp_res))
	else:
		var insp: Dictionary = PlayOverlays.inspect_save_zip(exported_zip, save_dir, root.session)
		if not bool(insp.get("ok", false)):
			failures.append("inspect_save_zip must accept valid exported saves: %s" % str(insp))
		var staged_zip := PlayOverlays.stage_uri_to_temp_file(exported_zip, transfer_dir.path_join("cache"))
		if staged_zip.is_empty() or not FileAccess.file_exists(staged_zip):
			failures.append("stage_uri_to_temp_file must copy valid archive")
		else:
			DirAccess.remove_absolute(staged_zip)
		var apply_res: Dictionary = PlayOverlays.apply_save_zip(exported_zip, save_dir, backup_dir, root.session)
		if not bool(apply_res.get("ok", false)) or int(apply_res.get("imported", 0)) < 1:
			failures.append("apply_save_zip must import validated save entries")

	# Reject non-ZIP magic and traversal entry ZIP.
	var bad_magic := transfer_dir.path_join("not_a_zip.zip")
	var bm := FileAccess.open(bad_magic, FileAccess.WRITE)
	if bm != null:
		bm.store_buffer("NOTZIP!!".to_utf8_buffer())
		bm.close()
	if bool(PlayOverlays.inspect_save_zip(bad_magic, save_dir, root.session).get("ok", false)):
		failures.append("inspect_save_zip must reject bad ZIP magic")

	var bad_zip := transfer_dir.path_join("bad_entry.zip")
	var zp := ZIPPacker.new()
	if zp.open(bad_zip) == OK:
		zp.start_file("../escape.json")
		zp.write_file("{}".to_utf8_buffer())
		zp.close_file()
		zp.close()
	if bool(PlayOverlays.inspect_save_zip(bad_zip, save_dir, root.session).get("ok", false)):
		failures.append("inspect_save_zip must reject path traversal entry")

	# Reject save JSON without lwsmf.save schema.
	var invalid_json_zip := transfer_dir.path_join("bad_json.zip")
	var zp2 := ZIPPacker.new()
	if zp2.open(invalid_json_zip) == OK:
		zp2.start_file("save_02.json")
		zp2.write_file("{\"schema\":\"wrong\"}".to_utf8_buffer())
		zp2.close_file()
		zp2.close()
	if bool(PlayOverlays.inspect_save_zip(invalid_json_zip, save_dir, root.session).get("ok", false)):
		failures.append("inspect_save_zip must reject malformed save JSON")

	# Steam Save.zip sidecar files (steam_autocloud.vdf, OS metadata, __MACOSX) must be skipped safely.
	var steam_sidecar_zip := transfer_dir.path_join("steam_save.zip")
	var zp3 := ZIPPacker.new()
	if zp3.open(steam_sidecar_zip) == OK:
		zp3.start_file("Save/steam_autocloud.vdf")
		zp3.write_file("\"steam_autocloud\"\n{\n}\n".to_utf8_buffer())
		zp3.close_file()
		zp3.start_file("Save/Thumbs.db")
		zp3.write_file("junk".to_utf8_buffer())
		zp3.close_file()
		zp3.start_file("__MACOSX/Save/._save_01.json")
		zp3.write_file("appledouble".to_utf8_buffer())
		zp3.close_file()
		zp3.start_file("Save/save_01.json")
		zp3.write_file("{\"schema\":\"lwsmf.save\",\"schema_version\":2,\"vars\":[0,1]}".to_utf8_buffer())
		zp3.close_file()
		zp3.start_file("Save/system2.json")
		zp3.write_file("{\"schema\":\"lwsmf.save\",\"schema_version\":2,\"vars\":[0,1]}".to_utf8_buffer())
		zp3.close_file()
		zp3.close()
	var steam_insp: Dictionary = PlayOverlays.inspect_save_zip(steam_sidecar_zip, save_dir, root.session)
	if not bool(steam_insp.get("ok", false)) or steam_insp.get("files", PackedStringArray()).size() != 2:
		failures.append("inspect_save_zip must allow Steam Save.zip with system2.json and steam_autocloud.vdf/OS sidecars: %s" % str(steam_insp))
	var steam_apply: Dictionary = PlayOverlays.apply_save_zip(steam_sidecar_zip, save_dir, backup_dir, root.session)
	if not bool(steam_apply.get("ok", false)) or int(steam_apply.get("imported", 0)) != 2 or FileAccess.file_exists(save_dir.path_join("steam_autocloud.vdf")) or not FileAccess.file_exists(save_dir.path_join("system2.json")):
		failures.append("apply_save_zip must import save_01.json + system2.json and skip steam_autocloud.vdf: %s" % str(steam_apply))

	# Case-insensitive ZIP system JSON names must normalize to canonical System.json / system2.json.
	var case_save_dir := transfer_dir.path_join("case_saves")
	DirAccess.make_dir_recursive_absolute(case_save_dir)
	var case_zip := transfer_dir.path_join("case_sys.zip")
	var zp_case := ZIPPacker.new()
	if zp_case.open(case_zip) == OK:
		zp_case.start_file("Save/system.json")
		zp_case.write_file("{\"schema\":\"lwsmf.save\",\"schema_version\":2,\"vars\":[0,1]}".to_utf8_buffer())
		zp_case.close_file()
		zp_case.start_file("Save/System2.json")
		zp_case.write_file("{\"schema\":\"lwsmf.save\",\"schema_version\":2,\"vars\":[0,1]}".to_utf8_buffer())
		zp_case.close_file()
		zp_case.close()
	var case_apply: Dictionary = PlayOverlays.apply_save_zip(case_zip, case_save_dir, backup_dir, root.session)
	var case_files := DirAccess.get_files_at(case_save_dir)
	if not bool(case_apply.get("ok", false)) or int(case_apply.get("imported", 0)) != 2 \
			or not case_files.has("System.json") or not case_files.has("system2.json"):
		failures.append("apply_save_zip must normalize system.json/System2.json to System.json/system2.json (res=%s files=%s)" % [str(case_apply), str(case_files)])

	var traversal_sidecar_zip := transfer_dir.path_join("traversal_sidecar.zip")
	var zp4 := ZIPPacker.new()
	if zp4.open(traversal_sidecar_zip) == OK:
		zp4.start_file("../steam_autocloud.vdf")
		zp4.write_file("{}".to_utf8_buffer())
		zp4.close_file()
		zp4.close()
	if bool(PlayOverlays.inspect_save_zip(traversal_sidecar_zip, save_dir, root.session).get("ok", false)):
		failures.append("inspect_save_zip must still reject path-traversal sidecar entries")

	var only_sidecar_zip := transfer_dir.path_join("only_sidecar.zip")
	var zp5 := ZIPPacker.new()
	if zp5.open(only_sidecar_zip) == OK:
		zp5.start_file("Save/steam_autocloud.vdf")
		zp5.write_file("{}".to_utf8_buffer())
		zp5.close_file()
		zp5.close()
	if bool(PlayOverlays.inspect_save_zip(only_sidecar_zip, save_dir, root.session).get("ok", false)):
		failures.append("inspect_save_zip must reject archives with only metadata sidecars and no save files")

	# Content-first detect_import_kind must not misclassify RPG Maker MV Base64 text as WOLF .sav.
	var rpg_sample := transfer_dir.path_join("file1.rpgsave")
	var rpg_f := FileAccess.open(rpg_sample, FileAccess.WRITE)
	if rpg_f != null:
		rpg_f.store_string("N4IgxgTg9gJgZgQwJYBsCmAnA9gMwA5oB2AxgMYDGAJgM4CGAZgBYBOAtgJYDWAxgDYB2A")
		rpg_f.close()
	var rpg_kind := PlayOverlays._detect_import_kind(rpg_sample)
	if rpg_kind == "sav":
		failures.append("detect_import_kind must not classify .rpgsave Base64 text as WOLF sav (got %s)" % rpg_kind)
	var staged_rpg := PlayOverlays.stage_uri_to_temp_file(rpg_sample, transfer_dir.path_join("cache"))
	if not staged_rpg.ends_with(".rpgsave"):
		failures.append("stage_uri_to_temp_file must preserve .rpgsave extension (got %s)" % staged_rpg)
	elif FileAccess.file_exists(staged_rpg):
		DirAccess.remove_absolute(staged_rpg)

	# Single-save + valid JPEG thumbnail ZIP must inspect as single mode and rename thumbnail to target slot.
	var single_thumb_dir := transfer_dir.path_join("single_thumb_target")
	DirAccess.make_dir_recursive_absolute(single_thumb_dir)
	var single_thumb_zip := transfer_dir.path_join("single_with_thumb.zip")
	var valid_jpg := PackedByteArray([0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0xFF, 0xD9])
	var zp_st := ZIPPacker.new()
	if zp_st.open(single_thumb_zip) == OK:
		zp_st.start_file("save_02.json")
		zp_st.write_file("{\"schema\":\"lwsmf.save\",\"schema_version\":2,\"vars\":[0,77]}".to_utf8_buffer())
		zp_st.close_file()
		zp_st.start_file("save2.jpg")
		zp_st.write_file(valid_jpg)
		zp_st.close_file()
		zp_st.close()
	var st_info := PlayOverlays.inspect_import_file(single_thumb_zip, root.session, single_thumb_dir)
	if not bool(st_info.get("ok", false)) or str(st_info.get("mode", "")) != "single" or int(st_info.get("thumbnail_count", 0)) != 1:
		failures.append("inspect_import_file must detect single save + thumbnail ZIP as single mode (got %s)" % str(st_info))
	else:
		var st_apply := PlayOverlays.apply_single_import_to_slot(st_info, single_thumb_zip, 17, single_thumb_dir, root.session)
		if not bool(st_apply.get("ok", false)) or not bool(st_apply.get("thumbnail_imported", false)) \
				or not FileAccess.file_exists(single_thumb_dir.path_join("save_17.json")) \
				or not FileAccess.file_exists(single_thumb_dir.path_join("save17.jpg")):
			failures.append("apply_single_import_to_slot must import save_17.json and rename thumbnail to save17.jpg (res=%s)" % str(st_apply))

	# Transactional apply_save_zip must roll back touched slots on mid-batch failure and keep backup_path.
	var rb_dir := transfer_dir.path_join("rollback_saves")
	DirAccess.make_dir_recursive_absolute(rb_dir)
	var rb_orig := FileAccess.open(rb_dir.path_join("save_01.json"), FileAccess.WRITE)
	if rb_orig != null:
		rb_orig.store_string("{\"schema\":\"lwsmf.save\",\"schema_version\":2,\"vars\":[0,111]}")
		rb_orig.close()
	var rb_zip := transfer_dir.path_join("mid_batch_fail.zip")
	var zp_rb := ZIPPacker.new()
	if zp_rb.open(rb_zip) == OK:
		zp_rb.start_file("save_01.json")
		zp_rb.write_file("{\"schema\":\"lwsmf.save\",\"schema_version\":2,\"vars\":[0,222]}".to_utf8_buffer())
		zp_rb.close_file()
		zp_rb.start_file("save_02.json")
		zp_rb.write_file("{\"schema\":\"lwsmf.save\",\"schema_version\":2,\"vars\":[0,333]}".to_utf8_buffer())
		zp_rb.close_file()
		var dummy_sav := PackedByteArray()
		dummy_sav.resize(32)
		zp_rb.start_file("SaveData03.sav")
		zp_rb.write_file(dummy_sav)
		zp_rb.close_file()
		zp_rb.close()
	var rb_res := PlayOverlays.apply_save_zip(rb_zip, rb_dir, backup_dir, null)
	var rb_slot1_after := FileAccess.get_file_as_string(rb_dir.path_join("save_01.json"))
	var rb_backup := str(rb_res.get("backup_path", ""))
	if bool(rb_res.get("ok", true)) or not bool(rb_res.get("rolled_back", false)) \
			or rb_backup.is_empty() or not FileAccess.file_exists(rb_backup) \
			or FileAccess.file_exists(rb_dir.path_join("save_02.json")) \
			or not rb_slot1_after.contains("111"):
		failures.append("apply_save_zip must roll back on mid-batch failure with intact backup_path (res=%s slot1=%s)" % [str(rb_res), rb_slot1_after])

	# Two-button SaveTransfer Wizard modal transitions and visual card parity.
	root.overlays.open_save_transfer(save_dir, root.session)
	if not root.overlays.save_transfer_open() or root.overlays.save_transfer_view() != "main":
		failures.append("open_save_transfer must open SaveTransferModal in main view")
	if root.overlays._transfer_import_btn == null or root.overlays._transfer_import_btn.text != "导入存档" \
			or root.overlays._transfer_export_btn == null or root.overlays._transfer_export_btn.text != "导出存档":
		failures.append("SaveTransferModal must expose two primary buttons: 导入存档 / 导出存档")
	var transfer_panel := root.overlays._transfer_root.get_child(1) as PanelContainer
	var title_panel := root.overlays._title_confirm_root.get_child(1) as PanelContainer
	if transfer_panel == null or title_panel == null:
		failures.append("TitleConfirm and SaveTransfer modals must expose PanelContainer cards")
	else:
		var t_sb := transfer_panel.get_theme_stylebox("panel") as StyleBoxFlat
		var c_sb := title_panel.get_theme_stylebox("panel") as StyleBoxFlat
		if t_sb == null or c_sb == null or not t_sb.bg_color.is_equal_approx(Color(0.106, 0.114, 0.145, 0.96)) or not c_sb.bg_color.is_equal_approx(Color(0.106, 0.114, 0.145, 0.96)):
			failures.append("TitleConfirm and SaveTransfer cards must share save confirm dark-slate style")
	root.overlays._open_export_step1()
	if root.overlays.save_transfer_view() != "export_step1":
		failures.append("export button must transition SaveTransferModal to export_step1")
	root.overlays._open_export_step2("all", 1)
	if root.overlays.save_transfer_view() != "export_step2" \
			or root.overlays._transfer_fmt_steam_btn == null \
			or root.overlays._transfer_fmt_dlsite_btn == null \
			or root.overlays._transfer_fmt_hbox_btn == null:
		failures.append("export_step2 must display Steam / DLsite / HBOX target format choices")
	root.overlays._file_dialog_mode = "import_any"
	root.overlays._on_transfer_file_selected(single_thumb_zip)
	if root.overlays.save_transfer_view() != "import_slot_pick":
		failures.append("selecting a single-save ZIP must open import_slot_pick view (got %s)" % root.overlays.save_transfer_view())
	root.overlays._select_import_slot(17)
	if root.overlays._transfer_slot_confirm_btn == null or root.overlays._transfer_slot_confirm_btn.text != "确认导入到栏位 17":
		failures.append("selecting slot 17 must update import slot confirm button text")
	root.overlays._file_dialog_mode = "import_any"
	root.overlays._on_transfer_file_selected(steam_sidecar_zip)
	if root.overlays.save_transfer_view() != "import_batch_confirm" \
			or root.overlays._transfer_batch_warn == null \
			or not root.overlays._transfer_batch_warn.text.contains("覆盖当前已有存档"):
		failures.append("selecting a multi-item/system ZIP must open import_batch_confirm with overwrite warning")
	root.overlays.close_save_transfer()
	if root.overlays.save_transfer_open() or root.overlays.save_transfer_view() != "main":
		failures.append("close_save_transfer must close modal and reset view to main")

	# inspect_save_zip must report conflicts for hbox_localstorage.json slots & System.json,
	# and _confirm_batch_import hbox_bundle must reject mismatched session SaveDirectory.
	var hbox_conflict_dir := transfer_dir.path_join("hbox_conflict_saves")
	DirAccess.make_dir_recursive_absolute(hbox_conflict_dir)
	var hc_slot := FileAccess.open(hbox_conflict_dir.path_join("save_01.json"), FileAccess.WRITE)
	if hc_slot != null:
		hc_slot.store_string("{}")
		hc_slot.close()
	var hc_sys := FileAccess.open(hbox_conflict_dir.path_join("System.json"), FileAccess.WRITE)
	if hc_sys != null:
		hc_sys.store_string("{}")
		hc_sys.close()
	var hbox_zip := transfer_dir.path_join("hbox_bundle.zip")
	var zp_hb := ZIPPacker.new()
	if zp_hb.open(hbox_zip) == OK:
		zp_hb.start_file("hbox_localstorage.json")
		zp_hb.write_file("{\"RPG File1\":\"stub\",\"RPG Common\":\"stub\"}".to_utf8_buffer())
		zp_hb.close_file()
		zp_hb.close()
	var hb_insp: Dictionary = PlayOverlays.inspect_save_zip(hbox_zip, hbox_conflict_dir, null)
	var hb_conflicts: PackedStringArray = hb_insp.get("conflicts", PackedStringArray())
	if not bool(hb_insp.get("ok", false)) or not hb_conflicts.has("save_01.json") or not hb_conflicts.has("System.json"):
		failures.append("inspect_save_zip must report conflicts for hbox_localstorage.json slots and System.json (got %s)" % str(hb_insp))
	var hbox_raw_file := transfer_dir.path_join("hbox_localstorage.json")
	var hbf := FileAccess.open(hbox_raw_file, FileAccess.WRITE)
	if hbf != null:
		hbf.store_string("{\"RPG File1\":\"stub\"}")
		hbf.close()
	root.overlays.open_save_transfer(hbox_conflict_dir, root.session)
	root.overlays._pending_import_path = hbox_raw_file
	root.overlays._pending_import_is_temp = false
	root.overlays._pending_import_info = {"source_kind": "hbox_bundle", "mode": "batch"}
	root.overlays._confirm_batch_import()
	if root.overlays._transfer_status == null or not root.overlays._transfer_status.text.contains("当前会话不支持 HBOX 存档包导入"):
		failures.append("hbox_bundle batch import must guard against mismatched session SaveDirectory (status=%s)" % (
			root.overlays._transfer_status.text if root.overlays._transfer_status != null else ""))
	root.overlays.close_save_transfer()

	# _save_mobile_hints writes atomically without leaving a .part file behind.
	var hints_probe_path := transfer_dir.path_join("mobile_hints_atomic.cfg")
	var prev_hints_path: String = str(root.overlays._mobile_hints_path)
	root.overlays.set_mobile_hints_path(hints_probe_path)
	root.overlays.set_gesture_guide_dismissed(true, true)
	if not FileAccess.file_exists(hints_probe_path) or FileAccess.file_exists(hints_probe_path + ".part"):
		failures.append("_save_mobile_hints must write atomically without leftover .part file")
	root.overlays.set_mobile_hints_path(hints_probe_path)
	if not root.overlays._drawer_gesture_dismissed:
		failures.append("reloading atomically saved mobile hints must preserve drawer_gesture_dismissed")
	root.overlays.set_mobile_hints_path(prev_hints_path)

	root._modal_release_guard = false
	_remove_test_tree(transfer_dir)

	# 7. Touch drawer tab visibility/position across title, map, and save UI.
	root.vm.StopAll()
	root.vm.ApplyInputPermission(0x0ff)
	root.stage.clear_pictures()
	root.overlays.set_touch_ui_enabled(true)
	root.phase = "title"
	root.choice.open(PackedStringArray(["Start", "Continue"]), Vector2(260, 220), false, 0)
	root._sync_mobile_and_overlay_state(0.0)
	if not root.overlays._drawer_tab.visible or root.overlays._drawer_tab.position.y < 36.0:
		failures.append("touch drawer tab must be visible at y >= 36 on title to clear header bar (vis=%s y=%s)" % [str(root.overlays._drawer_tab.visible), str(root.overlays._drawer_tab.position.y)])
	if not root.overlays.consumes_touch_point(root.overlays._drawer_tab.position + Vector2(10, 10)):
		failures.append("PlayOverlays.consumes_touch_point must intercept taps on drawer tab")
	# When drawer is open, swipe-left close gesture must stay reachable while taps must not bleed into game.
	root.overlays.open_drawer()
	root._sync_mobile_and_overlay_state(0.0)
	var drawer_bleed_actions := [0]
	var drawer_bleed_cb := func() -> void: drawer_bleed_actions[0] = int(drawer_bleed_actions[0]) + 1
	root.router.action_pressed.connect(drawer_bleed_cb)
	var dt_down := InputEventScreenTouch.new()
	dt_down.index = 0
	dt_down.position = Vector2(180.0, 200.0)
	dt_down.pressed = true
	root.router.handle_event(dt_down)
	var dt_up := InputEventScreenTouch.new()
	dt_up.index = 0
	dt_up.position = Vector2(180.0, 200.0)
	dt_up.pressed = false
	root.router.handle_event(dt_up)
	if int(drawer_bleed_actions[0]) != 0:
		failures.append("tapping while drawer is open must not bleed action_pressed into game")
	var ds_down := InputEventScreenTouch.new()
	ds_down.index = 0
	ds_down.position = Vector2(200.0, 200.0)
	ds_down.pressed = true
	root.router.handle_event(ds_down)
	var ds_drag := InputEventScreenDrag.new()
	ds_drag.index = 0
	ds_drag.position = Vector2(110.0, 200.0)
	root.router.handle_event(ds_drag)
	var ds_up := InputEventScreenTouch.new()
	ds_up.index = 0
	ds_up.position = Vector2(110.0, 200.0)
	ds_up.pressed = false
	root.router.handle_event(ds_up)
	root.router.action_pressed.disconnect(drawer_bleed_cb)
	if root.overlays.drawer_open():
		failures.append("single-finger swipe left must close open mobile quick drawer")
	root._modal_release_guard = false
	root.choice.close()
	root._sync_mobile_and_overlay_state(0.0)
	if root.overlays._drawer_tab.visible:
		failures.append("touch drawer tab must hide during title cutscene when choice is closed")
	root.phase = "map"
	root._sync_mobile_and_overlay_state(0.0)
	if root.overlays._drawer_tab.visible:
		failures.append("touch drawer tab must hide on normal map outside save UI")
	# Save UI takes priority even when phase == "title" (entering Continue from title).
	root.phase = "title"
	root.vm.StartEvent(131)
	root.stage.draw_picture(12050, 0, "SystemFile/WindowBase.png", "", [0, 1, 1, 1, 255, 512, 230, 100, 0], 1, 0)
	root._sync_mobile_and_overlay_state(0.0)
	if not root.overlays._drawer_tab.visible or root.overlays._drawer_tab.position.y < 16.0 or root.overlays._drawer_tab.position.y > 20.0:
		failures.append("touch drawer tab must be visible at y in 16..20 in save UI (vis=%s y=%s)" % [str(root.overlays._drawer_tab.visible), str(root.overlays._drawer_tab.position.y)])
	root.vm.StopAll()
	root.stage.clear_pictures()
	root.overlays.set_touch_ui_enabled(false)

	# 8. Mobile blank-space predicate guards choices, messages, save UI, op124 hits, BasicAllDeny, and modals.
	root.phase = "map"
	root.vm.ApplyInputPermission(0x0ff)
	if not root.router.blank_space_predicate.is_valid():
		failures.append("GameRoot must bind router.blank_space_predicate")
	var blank_pt := Vector2(10.0, 560.0)
	root.choice.open(PackedStringArray(["Opt1", "Opt2"]), Vector2(260, 220), true, 0)
	var choice_rect: Rect2 = root.choice.window_rect()
	if root.is_touch_blank_space(choice_rect.get_center()):
		failures.append("is_touch_blank_space must return false inside open choice window")
	if not root.is_touch_blank_space(blank_pt):
		failures.append("is_touch_blank_space must return true outside cancelable choice window")
	root.vm.ApplyInputPermission(0x202)
	if root.is_touch_blank_space(blank_pt):
		failures.append("is_touch_blank_space must return false outside choice when BasicAllDeny bit 2 is set")
	root.vm.ApplyInputPermission(0x002)
	root.choice.open(PackedStringArray(["Opt1", "Opt2"]), Vector2(260, 220), false, 0)
	if root.is_touch_blank_space(blank_pt):
		failures.append("is_touch_blank_space must return false when choice.allow_cancel is false")
	root.choice.open(PackedStringArray(["Hidden1", "Hidden2"]), Vector2(-500, -500), true, 0)
	if root.is_touch_blank_space(Vector2(512, 230)):
		failures.append("is_touch_blank_space must return false for offscreen-parked choice without override_rects")
	root.choice.close()

	root.message.open("hello")
	if root.is_touch_blank_space(blank_pt):
		failures.append("is_touch_blank_space must return false while message window is open")
	root.message.close()

	root.vm.StartEvent(131)
	root.stage.draw_picture(12050, 0, "SystemFile/WindowBase.png", "", [0, 1, 1, 1, 255, 512, 230, 100, 0], 1, 0)
	var slot_rect: Rect2 = root.stage.picture_rect(12050)
	if root.is_touch_blank_space(slot_rect.get_center()):
		failures.append("is_touch_blank_space must return false inside save slot rect")
	if not root.is_touch_blank_space(blank_pt):
		failures.append("is_touch_blank_space must return true in blank save UI space")
	root.vm.StopAll()
	root.stage.clear_pictures()

	# Picture menus with idle op124 polls elsewhere plus post-click or coordinate buttons:
	# single tap must NEVER be swallowed, and rapid re-taps on responsive buttons must never cancel.
	var tap_counts := {"actions": 0, "cancels": 0}
	root.router.action_pressed.connect(func() -> void: tap_counts["actions"] = int(tap_counts["actions"]) + 1)
	root.router.cancel_pressed.connect(func() -> void: tap_counts["cancels"] = int(tap_counts["cancels"]) + 1)
	root.router.mobile_double_tap_cancel_enabled = true
	root.router.reset_double_tap_state()
	root.stage.draw_picture(1200, 0, "SystemFile/WindowBase.png", "", [0, 1, 1, 1, 255, 100, 100, 100, 0], 1, 0)
	root.stage.draw_picture(1201, 0, "SystemFile/WindowBase.png", "", [0, 1, 1, 1, 255, 512, 230, 100, 0], 1, 0)
	root.vm.SetPointer(100, 100)
	root.vm.BeginFrameInput()
	if root.vm.PictureStateBridge(1200, 8) != 1:
		failures.append("idle poll setup on picture 1200 must register hit at (100,100)")
	if root.is_touch_blank_space(Vector2(512, 230)) or root.is_touch_blank_space(blank_pt):
		failures.append("is_touch_blank_space must return false for picture menus so click-after-hit buttons work")

	var touch_down := func(pos: Vector2) -> void:
		var ev := InputEventScreenTouch.new()
		ev.index = 0
		ev.position = pos
		ev.pressed = true
		root.router.handle_event(ev)
	var touch_up := func(pos: Vector2) -> void:
		var ev := InputEventScreenTouch.new()
		ev.index = 0
		ev.position = pos
		ev.pressed = false
		root.router.handle_event(ev)

	# Post-click op124(field=8) button at (512, 230): tap 1 acts immediately; post-click hit prevents cancel on tap 2.
	root.router.clock_msec_override = 1000
	touch_down.call(Vector2(512, 230))
	touch_up.call(Vector2(512, 230))
	if int(tap_counts["actions"]) != 1 or int(tap_counts["cancels"]) != 0 or not root.router.click_latched():
		failures.append("post-click op124(8) button must confirm immediately on first single tap")
	root.advance_frame()
	root.vm.SetPointer(512, 230)
	root.vm.BeginFrameInput()
	if root.vm.PictureStateBridge(1201, 8) != 1:
		failures.append("post-click PictureStateBridge(1201, 8) setup must register hit at (512,230)")
	root.advance_frame()
	root.router.clock_msec_override = 1120
	touch_down.call(Vector2(512, 230))
	touch_up.call(Vector2(512, 230))
	if int(tap_counts["actions"]) != 2 or int(tap_counts["cancels"]) != 0:
		failures.append("second tap on responsive post-click op124(8) button must act again instead of cancelling")

	# Non-op124 button (EngineState coordinate button playing SFX / adding picture): tap 2 must not cancel.
	root.router.reset_double_tap_state()
	root.advance_frame()
	root.router.clock_msec_override = 2000
	touch_down.call(Vector2(300, 300))
	touch_up.call(Vector2(300, 300))
	if int(tap_counts["actions"]) != 3 or int(tap_counts["cancels"]) != 0:
		failures.append("coordinate picture button must respond immediately on first tap")
	root.stage.draw_picture(1202, 0, "SystemFile/WindowBase.png", "", [0, 1, 1, 1, 255, 300, 300, 100, 0], 1, 0)
	root.advance_frame()
	root.router.clock_msec_override = 2120
	touch_down.call(Vector2(300, 300))
	touch_up.call(Vector2(300, 300))
	if int(tap_counts["actions"]) != 4 or int(tap_counts["cancels"]) != 0:
		failures.append("coordinate button that updated picture slots must not cancel on second tap")

	# True blank-space double-tap in picture menu: tap 1 acts cleanly (no swallow), frame has no response, tap 2 cancels.
	root.router.reset_double_tap_state()
	root.advance_frame()
	root.router.clock_msec_override = 3000
	touch_down.call(blank_pt)
	touch_up.call(blank_pt)
	if int(tap_counts["actions"]) != 5 or int(tap_counts["cancels"]) != 0:
		failures.append("first blank tap in picture menu must still dispatch cleanly")
	root.advance_frame()
	root.router.clock_msec_override = 3150
	touch_down.call(blank_pt + Vector2(4, -2))
	touch_up.call(blank_pt + Vector2(4, -2))
	if int(tap_counts["cancels"]) != 1 or int(tap_counts["actions"]) != 5 or (root.router.held_mask() & InputRouter.MASK_CANCEL) == 0 or (root.router.held_mask() & InputRouter.MASK_OK) != 0:
		failures.append("second blank tap after confirmed no-op frame must trigger cancel without action")

	# Moving off a hovered picture-menu button (e.g. CE245 erasing hover preview 1220 on tap 1)
	# must still allow empirical blank-space double-tap cancel.
	root.router.reset_double_tap_state()
	root.stage.draw_picture(1220, 0, "SystemFile/WindowBase.png", "", [0, 1, 1, 1, 255, 760, 260, 100, 0], 1, 0)
	root.stage.picture_state(1200, 8, Vector2(512, 260)) # previous-frame button hover hit
	root.advance_frame()
	root.router.clock_msec_override = 3500
	touch_down.call(blank_pt)
	touch_up.call(blank_pt)
	# Simulate CE245 polling button 1200 (miss at blank_pt) and erasing hover preview 1220.
	root.stage.picture_state(1200, 8, blank_pt)
	root.stage.draw_picture(1220, 2, "", "", [0], 1, 0)
	root.advance_frame()
	root.stage.picture_state(1200, 8, blank_pt)
	root.router.clock_msec_override = 3650
	touch_down.call(blank_pt + Vector2(3, 2))
	touch_up.call(blank_pt + Vector2(3, 2))
	if int(tap_counts["cancels"]) != 2:
		failures.append("blank double-tap after clearing picture-menu hover preview must trigger cancel (cancels=%d)" % int(tap_counts["cancels"]))
	tap_counts["cancels"] = 1
	tap_counts["actions"] = 5

	# Hold-to-confirm live integration: holding Enter / 1-finger touch fast-forwards MessageWindow
	# lines, disables low-processor sleep while holding, and halts cleanly on ChoiceWindow.
	root.router.clear_pointer_latches()
	root.router.clear_frame_latches()
	root._modal_release_guard = false
	root.auto_advance = false
	root.session.SetScriptedInput(false)
	root._on_message("Hold fast-forward line 1", -1)
	root.message.revealed = 0.0
	root.message.finished = false
	var hold_touch_down := InputEventScreenTouch.new()
	hold_touch_down.index = 0
	hold_touch_down.position = Vector2(420, 320)
	hold_touch_down.pressed = true
	root.router.handle_event(hold_touch_down)
	if not root.router.is_confirm_hold_candidate():
		failures.append("steady 1-finger touch must report is_confirm_hold_candidate=true")
	var hold_steps := 0
	while root.message.is_open() and hold_steps < 40:
		root.advance_frame()
		hold_steps += 1
	if root.message.is_open():
		failures.append("holding 1-finger touch must reveal and dismiss open MessageWindow within 40 frames")
	if not root.modal_release_guard():
		failures.append("dismissing MessageWindow via touch hold must keep modal_release_guard armed until finger lifts")
	root._on_choices(["A", "B"], 0)
	for _cf in range(10):
		root.advance_frame()
	if not root.choice.is_open:
		failures.append("holding touch across MessageWindow -> ChoiceWindow must stop without selecting a choice")
	var hold_touch_up := InputEventScreenTouch.new()
	hold_touch_up.index = 0
	hold_touch_up.position = Vector2(420, 320)
	hold_touch_up.pressed = false
	root.router.handle_event(hold_touch_up)
	if not root.choice.is_open:
		failures.append("lifting finger after touch hold must not confirm or cancel newly opened ChoiceWindow")
	root.choice.close()
	root._modal_release_guard = false
	root.router.clear_pointer_latches()
	root.router.clear_frame_latches()

	# BasicAllDeny bit 2 must prevent blank double-tap cancel.
	root.vm.ApplyInputPermission(0x202)
	root.router.clock_msec_override = 4000
	touch_down.call(blank_pt)
	touch_up.call(blank_pt)
	root.advance_frame()
	root.router.clock_msec_override = 4120
	touch_down.call(blank_pt)
	touch_up.call(blank_pt)
	if int(tap_counts["cancels"]) != 1 or int(tap_counts["actions"]) != 7:
		failures.append("BasicAllDeny bit 2 must block empirical blank double-tap cancel")
	root.vm.ApplyInputPermission(0x002)
	root.router.clock_msec_override = -1
	root.router.mobile_double_tap_cancel_enabled = root.router._default_mobile_double_tap_enabled()
	root.router.reset_double_tap_state()
	root.overlays.open_backlog()
	if root.is_touch_blank_space(blank_pt):
		failures.append("is_touch_blank_space must return false while modal window is open")
	root.overlays.close_backlog()
	root.stage.clear_pictures()
	root._modal_release_guard = false

	# Verify BootSplashOverlay resolves MediaPakReader.Read cleanly instead of non-existent ReadBytes.
	var pak_reader_script := load("res://presentation/MediaPakReader.cs")
	var pak_reader = pak_reader_script.new()
	if not pak_reader.has_method("Read"):
		failures.append("MediaPakReader must expose Read(name) for BootSplashOverlay")
	var splash := BootSplashOverlay.new()
	var logo_pair: Dictionary = BootSplashOverlay.load_logo_pair(null)
	if not logo_pair.has("base") or not logo_pair.has("progress"):
		failures.append("BootSplashOverlay.load_logo_pair must return base and progress keys")
	if BootSplashOverlay.decode_image_texture(PackedByteArray(), "png") != null:
		failures.append("BootSplashOverlay.decode_image_texture must return null for empty bytes")
	splash.free()

	root.queue_free()


func _test_mobile_4issues_regression(script, failures: Array[String]) -> void:
	var mob = script.new()
	add_child(mob)
	mob.session.SetScriptedInput(true)
	var boot_guard := 0
	while (mob.phase != "bedroom" or not mob.session.GetForegroundStackSignature().is_empty()) and boot_guard < 1200:
		mob.advance_frame()
		boot_guard += 1
	if mob.phase != "bedroom" or not mob.session.GetForegroundStackSignature().is_empty():
		failures.append("MOB regression setup failed to settle bedroom (phase=%s inst=%s)" % [mob.phase, mob.session.DescribeInstances()])
		mob.queue_free()
		return
	mob.session.SetScriptedInput(false)
	mob.router.mobile_double_tap_cancel_enabled = true

	# MOB-01: Long press outside dialogue/choice/modal sustains MASK_OK and EngineState(7)==1 without release tap.
	var mob01_actions := [0]
	var mob01_cb := func() -> void: mob01_actions[0] = int(mob01_actions[0]) + 1
	mob.router.action_pressed.connect(mob01_cb)
	var hold_pos := Vector2(720, 260)
	var h_down := InputEventScreenTouch.new()
	h_down.index = 0
	h_down.position = hold_pos
	h_down.pressed = true
	mob.router.handle_event(h_down)
	for _f in range(InputRouter.TOUCH_POINTER_HOLD_DELAY_FRAMES):
		mob.advance_frame()
	if not mob.router.is_touch_pointer_held() or (mob.router.held_mask() & InputRouter.MASK_OK) == 0:
		failures.append("MOB-01: steady in-game touch hold must activate touch_pointer_held and MASK_OK (held=%s phase=%d touches=%d msg=%s choice=%s modal=%s saveui=%s)" % [str(mob.router.is_touch_pointer_held()), mob.router.touch_phase(), mob.router.active_touch_count(), str(mob.message.is_open()), str(mob.choice.is_open), str(mob._modal_window_open()), str(mob._save_load_ui_active())])
	mob.advance_frame()
	if not mob.router.is_touch_pointer_held() or (mob.router.held_mask() & InputRouter.MASK_OK) == 0:
		failures.append("MOB-01: ConsumeOkObserved on frame 2 must not clear sustained touch_pointer_held")
	var h_up := InputEventScreenTouch.new()
	h_up.index = 0
	h_up.position = hold_pos
	h_up.pressed = false
	mob.router.handle_event(h_up)
	mob.advance_frame()
	mob.router.action_pressed.disconnect(mob01_cb)
	if mob.router.is_touch_pointer_held() or int(mob01_actions[0]) != 0:
		failures.append("MOB-01: releasing long press must clear held state without firing extra tap (actions=%d)" % int(mob01_actions[0]))

	# MOB-02 + MOB-03 + MOB-04: Night bedroom -> sister pic120 -> CE245 -> sleep -> ChoiceWindow
	# -> double-tap cancel -> message dismiss -> no modal_release_guard lock, no pic120 A->none->B flash,
	# and standard ChoiceWindow vertically centered at y=288.
	mob.vm.SetVar(69, 1)
	mob.vm.SetVar(4, 19)
	mob.vm.SetVar(5, 30)
	mob.vm.SetVar(20, 100)
	mob.vm.SetVar(160, 2)
	mob.vm.SetVar(295, 0)
	mob.vm.SetVar(298, 0)
	mob.vm.SetVar(9, 0)
	mob.vm.SetVar(68, 0)
	mob.vm.SetVar(25, 0)
	mob.vm.SetVar(26, 0)
	mob.vm.SetVar(302, 0)
	mob.vm.SetVar(167, 0)
	mob.vm.SetVar(439, 0)
	mob.vm.SetVar(464, 0)
	mob.vm.SetVar(62, 0)
	mob.vm.StartEvent(325)
	for _i in range(30):
		mob.advance_frame()
	if not mob.stage.is_picture_visible(120):
		failures.append("MOB-02/03 setup: CE325 must draw sister pic120 in night bedroom")
		mob.queue_free()
		return

	var tap_at := func(pos: Vector2, ms: int) -> void:
		mob.router.clock_msec_override = ms
		var td := InputEventScreenTouch.new()
		td.index = 0
		td.position = pos
		td.pressed = true
		mob.router.handle_event(td)
		mob.advance_frame()
		var tu := InputEventScreenTouch.new()
		tu.index = 0
		tu.position = pos
		tu.pressed = false
		mob.router.handle_event(tu)
		mob.advance_frame()

	# Repeat twice to verify repeated sleep-cancel never soft-locks sister interaction.
	var clk := 10000
	for attempt in range(2):
		var sis_pt: Vector2 = mob.stage.picture_rect(120).get_center()
		clk += 500
		tap_at.call(sis_pt, clk)
		var g := 0
		while not mob.stage.is_picture_visible(1212) and g < 300:
			if mob.message.is_open():
				clk += 100
				tap_at.call(Vector2(512, 480), clk)
			else:
				mob.advance_frame()
			g += 1
		if not mob.stage.is_picture_visible(1212):
			failures.append("MOB-02 attempt %d: tapping sister pic120 did not open CE245 night menu (rect120=%s inst=%s msg=%s v68=%d v20=%d v160=%d)" % [attempt, str(mob.stage.picture_rect(120)), mob.session.DescribeInstances(), mob.message.full_text, mob.vm.GetVar(68), mob.vm.GetVar(20), mob.vm.GetVar(160)])
			break
		clk += 500
		tap_at.call(mob.stage.picture_rect(1212).get_center(), clk)
		g = 0
		while not mob.choice.is_open and g < 120:
			if mob.message.is_open():
				clk += 100
				tap_at.call(Vector2(512, 480), clk)
			else:
				mob.advance_frame()
			g += 1
		if not mob.choice.is_open:
			failures.append("MOB-02 attempt %d: tapping sleep button did not open confirmation ChoiceWindow" % attempt)
			break
		if not is_equal_approx(mob.choice.window_rect().get_center().y, 288.0):
			failures.append("MOB-04: sleep confirmation ChoiceWindow must center at y=288 (got %s)" % str(mob.choice.window_rect()))

		# Double-tap blank space outside ChoiceWindow to cancel sleep.
		var blank_cancel_pt := Vector2(20, 550)
		clk += 500
		tap_at.call(blank_cancel_pt, clk)
		clk += 120
		tap_at.call(blank_cancel_pt + Vector2(3, 2), clk)
		if mob.choice.is_open:
			failures.append("MOB-02 attempt %d: blank double-tap must cancel sleep ChoiceWindow" % attempt)
			break

		# Advance through CE328 cancel message & return to bedroom; watch pic120 visibility/position transitions.
		var pic120_events: Array[String] = []
		var prev_sig := ""
		g = 0
		while (mob.session.HasEvent(245) or mob.session.HasEvent(327) or mob.session.HasEvent(328) or mob.session.HasEvent(325) or mob.vm.GetVar(68) != 0) and g < 180:
			if mob.message.is_open():
				clk += 400
				tap_at.call(Vector2(512, 480), clk)
			else:
				mob.advance_frame()
			var vis: bool = mob.stage.is_picture_visible(120)
			var cmd: Dictionary = mob.stage._cmds.get(120, {})
			var sig: String = "%s:%s:%s" % [str(vis), str(cmd.get("file", "")), str(mob.stage.picture_rect(120).position)] if vis else "hidden"
			if sig != prev_sig:
				if not (prev_sig == "" and sig == "hidden"):
					pic120_events.append(sig)
				prev_sig = sig
			g += 1

		# Expect pic120 to transition at most once into visible state (never A -> hidden -> B).
		var visible_segments := 0
		for ev_sig in pic120_events:
			if ev_sig != "hidden":
				visible_segments += 1
		if visible_segments != 1 or not mob.stage.is_picture_visible(120):
			failures.append("MOB-03 attempt %d: cancelling sleep must draw pic120 once without A->hidden->B flicker (transitions=%s)" % [attempt, str(pic120_events)])

		mob.advance_frame()
		if mob.modal_release_guard():
			failures.append("MOB-02 attempt %d: _modal_release_guard must release in touch mode once fingers lift" % attempt)
		if mob.vm.GetVar(68) != 0 or mob.vm.GetVar(9) != 0:
			failures.append("MOB-02 attempt %d: var68/var9 must reset to 0 after sleep cancel (v68=%d v9=%d)" % [attempt, mob.vm.GetVar(68), mob.vm.GetVar(9)])

	# Final verification: tapping sister pic120 after repeated sleep cancels still opens CE245.
	if mob.stage.is_picture_visible(120):
		clk += 500
		tap_at.call(mob.stage.picture_rect(120).get_center(), clk)
		var g2 := 0
		while not mob.stage.is_picture_visible(1212) and g2 < 120:
			if mob.message.is_open():
				clk += 100
				tap_at.call(Vector2(512, 480), clk)
			else:
				mob.advance_frame()
			g2 += 1
		if not mob.stage.is_picture_visible(1212):
			failures.append("MOB-02: clicking sister pic120 after sleep double-tap cancel failed to reopen CE245")

	mob.router.clock_msec_override = -1
	mob.router.mobile_double_tap_cancel_enabled = mob.router._default_mobile_double_tap_enabled()
	mob.queue_free()


func _test_ci_and_ux_fixes_regression(script, failures: Array[String]) -> void:
	var root = script.new()
	add_child(root)
	root.session.SetScriptedInput(false)
	# 1. op160 TransitionPhase == 0 must be a hard no-op even for kind >= 0.
	if root.vm.TransitionPhase != 0:
		failures.append("fresh VM TransitionPhase must be 0 (got %d)" % root.vm.TransitionPhase)
	root._transition_frames = 0
	if root._transition_rect != null:
		root._transition_rect.visible = false
	root._on_transition(1, 0)
	if root._transition_frames != 0 or (root._transition_rect != null and root._transition_rect.visible):
		failures.append("op160 TransitionPhase == 0 must not activate fullscreen transition overlay (frames=%d)" % root._transition_frames)

	# 2. Battle two-step touch gate: character portrait tap moves hover only without firing click;
	#    subsequent skill or defense button tap confirms normally.
	var battle_tap := func(pos: Vector2) -> void:
		var down := InputEventScreenTouch.new()
		down.index = 0
		down.position = pos
		down.pressed = true
		root.router.handle_event(down)
		var up := InputEventScreenTouch.new()
		up.index = 0
		up.position = pos
		up.pressed = false
		root.router.handle_event(up)

	root.vm.SetVar(340, 1)
	root.stage.draw_picture(3010, 0, "", "", [0, 200, 250, 1, 255, 395, 360, 100, 0, 0, 0, 0, 100, 100, 100], 1, 3)
	root.stage.draw_picture(3020, 0, "", "", [0, 200, 250, 1, 255, 200, 305, 100, 0, 0, 0, 0, 100, 100, 100], 1, 3)
	root.stage.draw_picture(3090, 0, "", "", [0, 78, 68, 1, 255, 450, 150, 100, 0, 0, 0, 0, 100, 100, 100], 1, 3)

	root.router.clear_pointer_latches()
	root.router.clear_frame_latches()
	battle_tap.call(Vector2(395, 360))
	if not root.router.touch_mode or not root.router.hover_position.is_equal_approx(Vector2(395, 360)):
		failures.append("battle character tap must move touch hover_position")
	if root.router.click_latched() or (root.router.held_mask() & InputRouter.MASK_OK) != 0:
		failures.append("battle character tap before skill icons must not confirm on same tap")

	# Reveal skill button 3200 inside portrait 3010; tapping 3200 must now confirm.
	root.stage.draw_picture(3200, 0, "", "", [0, 138, 68, 1, 255, 380, 320, 100, 0, 0, 0, 0, 100, 100, 100], 1, 3)
	root.router.clear_frame_latches()
	battle_tap.call(Vector2(380, 320))
	if not root.router.click_latched() or (root.router.held_mask() & InputRouter.MASK_OK) == 0:
		failures.append("tapping revealed battle skill slot 3200 must confirm normally")

	# Tapping a different character card outside 3200/3090 switches hover without misfiring.
	root.router.consume_touch_ok()
	root.router.clear_frame_latches()
	battle_tap.call(Vector2(200, 305))
	if root.router.click_latched() or (root.router.held_mask() & InputRouter.MASK_OK) != 0:
		failures.append("tapping another battle character must not confirm active character skill")

	# Tapping visible defense slot 3090 confirms immediately.
	battle_tap.call(Vector2(450, 150))
	if not root.router.click_latched() or (root.router.held_mask() & InputRouter.MASK_OK) == 0:
		failures.append("tapping battle defense slot 3090 must confirm normally")

	# Dialogue during battle must bypass hover-only gating.
	root.router.consume_touch_ok()
	root.clear_frame_latches() if root.has_method("clear_frame_latches") else root.router.clear_frame_latches()
	var msg_actions := [0]
	var msg_cb := func() -> void: msg_actions[0] = int(msg_actions[0]) + 1
	root.router.action_pressed.connect(msg_cb)
	root.message.open("battle dialogue")
	battle_tap.call(Vector2(512, 480))
	root.router.action_pressed.disconnect(msg_cb)
	if int(msg_actions[0]) != 1:
		failures.append("dialogue advance during battle must remain single-tap (actions=%d)" % int(msg_actions[0]))
	root.message.close()

	# Battle execution / cutscene phase: action buttons hidden and Var350 != 0 must allow single-tap and rapid taps without blank-cancel.
	for slot in root.BATTLE_TOUCH_ACTION_SLOTS:
		root.stage.draw_picture(slot, 2, "", "", [0], 0, 0)
	root.vm.SetVar(340, 1)
	root.vm.SetVar(350, 1)
	if root.is_battle_touch_hover_only(Vector2(512, 300)):
		failures.append("battle execution phase with hidden action buttons must not block single taps")
	if root._empirical_screen_supports_blank_cancel():
		failures.append("battle execution phase must disable empirical blank double-tap cancel")
	var exec_cancels := [0]
	var exec_cancel_cb := func() -> void: exec_cancels[0] = int(exec_cancels[0]) + 1
	root.router.cancel_pressed.connect(exec_cancel_cb)
	root.router.consume_touch_ok()
	root.router.clear_pointer_latches()
	root.router.clear_frame_latches()
	battle_tap.call(Vector2(512, 300))
	if not root.router.click_latched() or (root.router.held_mask() & InputRouter.MASK_OK) == 0:
		failures.append("first battle execution tap must latch click / MASK_OK")
	root.router.consume_touch_ok()
	root.router.clear_frame_latches()
	battle_tap.call(Vector2(512, 300))
	if not root.router.click_latched() or (root.router.held_mask() & InputRouter.MASK_OK) == 0:
		failures.append("rapid second battle execution tap must latch click / MASK_OK")
	root.router.cancel_pressed.disconnect(exec_cancel_cb)
	if int(exec_cancels[0]) != 0:
		failures.append("rapid battle execution taps must not fire cancel_pressed (got %d)" % int(exec_cancels[0]))

	# Faded-out / lingering action slot 3090 (opacity=0, still drawn) with Var350 != 0 must still allow taps & hold fast-forward.
	var prev_phase := str(root.phase)
	root.phase = "playing"
	root.stage.draw_picture(3090, 0, "", "", [0, 128, 64, 1, 255, 450, 150, 100, 0, 0, 0, 0, 0, 100, 100], 1, 3)
	root.vm.SetVar(350, 2)
	if not root._battle_action_buttons_visible():
		failures.append("fixture expected drawn opacity-0 defense slot 3090 to keep _battle_action_buttons_visible() true")
	if root.is_battle_touch_hover_only(Vector2(512, 300)):
		failures.append("Var350 != 0 must bypass battle hover-only gate even when faded action buttons remain drawn")
	if not root._is_event_battle_confirm_hold_eligible():
		failures.append("Var350 != 0 must enable battle hold fast-forward even when faded action buttons remain drawn")
	if root._empirical_screen_supports_blank_cancel():
		failures.append("Var350 != 0 must disable blank double-tap cancel even when faded action buttons remain drawn")
	root.router.consume_touch_ok()
	root.router.clear_frame_latches()
	battle_tap.call(Vector2(512, 300))
	if not root.router.click_latched() or (root.router.held_mask() & InputRouter.MASK_OK) == 0:
		failures.append("battle execution tap with lingering opacity-0 buttons must latch click / MASK_OK")
	root.stage.draw_picture(3090, 2, "", "", [0], 0, 0)
	root.vm.SetVar(350, 0)
	root.phase = prev_phase

	root.vm.SetVar(340, 0)
	if root.is_battle_touch_hover_only(Vector2(200, 305)):
		failures.append("non-battle state must never activate battle hover-only gate")

	# 3. Hotkeys version upgrade: legacy hotkeys.cfg lacking version=2 falls back to DEFAULT_HOTKEYS and upgrades.
	var hk_meta: Dictionary = {}
	script.parse_hotkeys_text("version=2\nbacklog=F9\n", script.DEFAULT_HOTKEYS, hk_meta)
	if int(hk_meta.get("version", 0)) != 2:
		failures.append("parse_hotkeys_text must extract version into out_meta")
	var test_hk_path := "user://test_legacy_hotkeys_upgrade.cfg"
	var hk_f := FileAccess.open(test_hk_path, FileAccess.WRITE)
	if hk_f != null:
		hk_f.store_string("backlog=F4\nquick_save=F5\n")
		hk_f.close()
	root._prefs.load_hotkeys(test_hk_path)
	if int(root._hotkeys.get("backlog", KEY_NONE)) != KEY_F9 or int(root._hotkeys.get("window_size", KEY_NONE)) != KEY_F4:
		failures.append("legacy user hotkeys without version=2 must fall back to DEFAULT_HOTKEYS (got %s)" % str(root._hotkeys))
	var upgraded_hk := FileAccess.get_file_as_string(test_hk_path)
	if not upgraded_hk.begins_with("version=2\n"):
		failures.append("legacy user hotkeys must be overwritten with version=2")
	DirAccess.remove_absolute(ProjectSettings.globalize_path(test_hk_path))

	# 4. PlayOverlays safe-area layout for backlog/F2/F3 HUD + closed-transfer guard.
	root.overlays.open_backlog()
	root.overlays.toggle_stats(root.vm)
	root.overlays.toggle_debug()
	root.overlays.apply_safe_area({"left": 24.0, "top": 20.0, "right": 16.0, "bottom": 12.0})
	if root.overlays._backlog_panel == null or absf(root.overlays._backlog_panel.offset_left - 84.0) > 0.1 or absf(root.overlays._backlog_panel.offset_top - 60.0) > 0.1:
		failures.append("apply_safe_area must inset _backlog_panel")
	if root.overlays._stats_root.position.x < 39.9 or root.overlays._debug_root.position.y < 35.9:
		failures.append("apply_safe_area must inset F2/F3 HUD overlays")
	root.overlays.close_backlog()
	root.overlays.close_stats()
	root.overlays.close_debug()
	root._modal_release_guard = false
	root.overlays._file_dialog_mode = "export_zip"
	root.overlays._transfer_open = false
	root.overlays._on_transfer_file_selected("user://should_not_run.zip")
	if FileAccess.file_exists("user://should_not_run.zip"):
		DirAccess.remove_absolute(ProjectSettings.globalize_path("user://should_not_run.zip"))
		failures.append("_on_transfer_file_selected must ignore callbacks when _transfer_open is false")

	# 5. 15 FPS tier must catch up 4 steps per 15fps delta (60Hz logic parity, no 0.5x slow-motion).
	root.phase = "bedroom"
	root.faulted = false
	root._app_paused = false
	root._accumulator = 0.0
	while root.target_fps() != 15:
		root.cycle_performance_tier()
	var fps15_frames_before: int = root.frames
	root._process(root.STEP * 4.0)
	if root.frames - fps15_frames_before != 4:
		failures.append("15 FPS tier must run 4 VM steps per 15fps delta for 60Hz parity (ran %d)" % [root.frames - fps15_frames_before])
	while root.target_fps() != 60:
		root.cycle_performance_tier()

	# 6. Battle Skill 1 auto-hover nudge (Brother 3200 & Kana 3202) and mobile battle playback confirm-hold.
	root.choice.close()
	root.message.close()
	root.phase = "bedroom"
	root.faulted = false
	root._app_paused = false
	root.router.touch_mode = true
	root.vm.SetVar(340, 1)
	root.vm.SetVar(350, 0)
	root.vm.SetVar(495, 0)
	root.vm.SetVar(598, 0)
	root.vm.SetVar(345, 1)
	root.vm.SetVar(346, 1)
	for s in range(3200, 3207):
		root.stage.draw_picture(s, 2, "", "", [0], 0, 0)
	root.stage.draw_picture(3090, 2, "", "", [0], 0, 0)
	root._battle_skill1_prev_visible = {3200: false, 3202: false}
	root.router.hover_position = Vector2(395, 360)

	# Reveal Brother Skill 1 (3200) while finger is still down: nudge must defer until finger lifts.
	var hold_down := InputEventScreenTouch.new()
	hold_down.index = 0
	hold_down.position = Vector2(395, 360)
	hold_down.pressed = true
	root.router.handle_event(hold_down)
	root.stage.draw_picture(3200, 0, "", "", [0, 138, 68, 1, 255, 380, 320, 100, 0, 0, 0, 0, 100, 100, 100], 1, 3)
	root._step_battle_skill1_meter_hover_nudge()
	if not root.router.hover_position.is_equal_approx(Vector2(395, 360)):
		failures.append("battle Skill 1 nudge must defer while finger is pressed")
	var hold_up := InputEventScreenTouch.new()
	hold_up.index = 0
	hold_up.position = Vector2(395, 360)
	hold_up.pressed = false
	root.router.handle_event(hold_up)
	root.router.clear_frame_latches()
	root._step_battle_skill1_meter_hover_nudge()
	var center_3200: Vector2 = root.stage.picture_rect(3200).get_center()
	if not root.router.hover_position.is_equal_approx(center_3200):
		failures.append("Brother Skill 1 reveal must nudge hover_position to 3200 center (got %s vs %s)" % [str(root.router.hover_position), str(center_3200)])
	if root.router.click_latched():
		failures.append("battle Skill 1 auto-hover nudge must not emit a click pulse")

	# Moving hover to Skill 2 on next frame must NOT be stolen back by 3200.
	root.router.hover_position = Vector2(380, 390)
	root._step_battle_skill1_meter_hover_nudge()
	if not root.router.hover_position.is_equal_approx(Vector2(380, 390)):
		failures.append("battle Skill 1 nudge must fire only on reveal edge and never steal hover from Skill 2")

	# Reveal Kana Skill 1 (3202): must nudge hover_position to 3202 center.
	root.stage.draw_picture(3200, 2, "", "", [0], 0, 0)
	root._step_battle_skill1_meter_hover_nudge()
	root.stage.draw_picture(3202, 0, "", "", [0, 138, 68, 1, 255, 210, 290, 100, 0, 0, 0, 0, 100, 100, 100], 1, 3)
	root._step_battle_skill1_meter_hover_nudge()
	var center_3202: Vector2 = root.stage.picture_rect(3202).get_center()
	if not root.router.hover_position.is_equal_approx(center_3202):
		failures.append("Kana Skill 1 reveal must nudge hover_position to 3202 center (got %s vs %s)" % [str(root.router.hover_position), str(center_3202)])

	# Battle playback long-press eligibility: blocked when 3202 is visible, eligible when action slots hidden & v350 == 1.
	if not root._battle_action_buttons_visible():
		failures.append("_battle_action_buttons_visible must be true while slot 3202 is visible")
	if root._is_event_battle_confirm_hold_eligible():
		failures.append("battle confirm-hold must be ineligible while skill action buttons are visible")
	for s in range(3200, 3207):
		root.stage.draw_picture(s, 2, "", "", [0], 0, 0)
	root.stage.draw_picture(3090, 2, "", "", [0], 0, 0)
	root.vm.SetVar(350, 1)
	if not root._is_event_battle_confirm_hold_eligible():
		failures.append("battle playback (v340=1, v350=1, no action buttons) must be confirm-hold eligible on touch")
	root.vm.SetVar(340, 0)
	root.vm.SetVar(350, 0)

	# 7. End-to-end C# <-> GDScript multi-version save probe/export/import (Steam 140, DLsite 142, HBOX MV).
	var mv_dir := "user://test_multiver_e2e"
	var mv_abs := ProjectSettings.globalize_path(mv_dir)
	_remove_test_tree(mv_abs)
	DirAccess.make_dir_recursive_absolute(mv_abs)
	var seed_path := mv_abs.path_join("seed_slot15.json")
	var seed_vars: Array[int] = []
	seed_vars.resize(800)
	seed_vars.fill(0)
	seed_vars[4] = 18
	seed_vars[5] = 30
	seed_vars[7] = 4321
	seed_vars[13] = 60
	seed_vars[14] = 60
	seed_vars[160] = 12
	seed_vars[519] = 77
	var seed_save := {
		"schema": "lwsmf.save",
		"schema_version": 3,
		"saved_at": "2026-11-29T12:00:00Z",
		"play_frames": 3600,
		"map_id": 1005,
		"map_file": "SampleMapA.mps",
		"leader_x": 0,
		"leader_y": 0,
		"facing": 2,
		"vars": seed_vars,
		"str_vars": [],
		"sys_vars": [],
		"sys_str_vars": [],
		"self_vars": [],
		"common_self": [],
		"rng_state": 1,
		"rng_event_state": 1,
		"rng_event_seed": 1,
		"rng_draws": 0,
		"map_events": [],
		"instances": [],
		"pictures": [],
		"audio": [],
		"dialogue": null,
		"db_overlays": null
	}
	var seed_f := FileAccess.open(seed_path, FileAccess.WRITE)
	if seed_f != null:
		seed_f.store_string(JSON.stringify(seed_save))
		seed_f.close()
	if not root.session.ImportSaveFileToSlot(seed_path, 15):
		failures.append("e2e multiver: ImportSaveFileToSlot(seed -> 15) failed: %s" % root.session.LastError)
	else:
		var slots_json: String = root.session.GetExistingSlotsJson()
		var slots_parsed: Variant = JSON.parse_string(slots_json)
		if typeof(slots_parsed) != TYPE_ARRAY or (slots_parsed as Array).is_empty():
			failures.append("GetExistingSlotsJson must list saved slot 15 (got %s)" % slots_json)

		var dlsite_path := mv_abs.path_join("SaveData15_dlsite.sav")
		if not root.session.ExportSlotToFormat(15, "dlsite.wolf", dlsite_path):
			failures.append("ExportSlotToFormat(dlsite.wolf) failed: %s" % root.session.LastError)
		else:
			var dlsite_inspect: Dictionary = PlayOverlays.inspect_import_file(dlsite_path, root.session)
			if not bool(dlsite_inspect.get("ok", false)) or str(dlsite_inspect.get("format_id", "")) != "dlsite.wolf" or int(dlsite_inspect.get("source_version", 0)) != 142 or str(dlsite_inspect.get("mode", "")) != "single":
				failures.append("inspect_import_file(dlsite 142) mismatch: %s" % str(dlsite_inspect))
			if not root.session.ImportSaveFileToSlot(dlsite_path, 16):
				failures.append("ImportSaveFileToSlot(dlsite 142 -> 16) failed: %s" % root.session.LastError)

		var hbox_path := mv_abs.path_join("file15.rpgsave")
		if not root.session.ExportSlotToFormat(15, "hbox.rmmv", hbox_path):
			failures.append("ExportSlotToFormat(hbox.rmmv) failed: %s" % root.session.LastError)
		else:
			var hbox_inspect: Dictionary = PlayOverlays.inspect_import_file(hbox_path, root.session)
			if not bool(hbox_inspect.get("ok", false)) or str(hbox_inspect.get("format_id", "")) != "hbox.rmmv" or str(hbox_inspect.get("mode", "")) != "single":
				failures.append("inspect_import_file(hbox.rmmv) mismatch: %s" % str(hbox_inspect))
			if not root.session.ImportSaveFileToSlot(hbox_path, 18):
				failures.append("ImportSaveFileToSlot(hbox.rmmv -> 18) failed: %s" % root.session.LastError)

		var dlsite_zip := mv_abs.path_join("export_dlsite.zip")
		var zip_res: Dictionary = PlayOverlays.export_format_zip("dlsite.wolf", dlsite_zip, root.session, false)
		if not bool(zip_res.get("ok", false)) or not FileAccess.file_exists(dlsite_zip):
			failures.append("export_format_zip(dlsite.wolf) failed: %s" % str(zip_res))

		var hbox_zip := mv_abs.path_join("export_hbox.zip")
		var hbox_zip_res: Dictionary = PlayOverlays.export_format_zip("hbox.rmmv", hbox_zip, root.session, false)
		if not bool(hbox_zip_res.get("ok", false)) or not FileAccess.file_exists(hbox_zip):
			failures.append("export_format_zip(hbox.rmmv) failed: %s" % str(hbox_zip_res))

		for s_clean in [15, 16, 18]:
			var sp: String = root.session.SlotSavePath(s_clean)
			if FileAccess.file_exists(sp):
				DirAccess.remove_absolute(sp)
		root.session.InvalidateSaveCache()

	_remove_test_tree(mv_abs)
	DirAccess.remove_absolute(mv_abs)

	root.queue_free()


class _TestStubIosPicker extends RefCounted:
	var next_result: Dictionary = {}
	var poll_calls := 0

	func PollResult() -> Dictionary:
		poll_calls += 1
		var res := next_result
		next_result = {}
		return res


class _TestStubEventSource extends RefCounted:
	var active_events: Array[int] = []

	func HasCommonEvent(event_id: int) -> bool:
		return event_id in active_events


class _TestStubHboxSession extends RefCounted:
	var SaveDirectory := ""
	var LastError := ""
	var LastImportNotice := ""
	var return_count := 0
	var write_file_name := ""
	var write_file_content := ""

	func GetExistingSlotsJson() -> String:
		return "[]"

	func InvalidateSaveCache() -> void:
		pass

	func ImportHboxBundleToSaveDir(_path: String) -> int:
		if not write_file_name.is_empty():
			var f := FileAccess.open(SaveDirectory.path_join(write_file_name), FileAccess.WRITE)
			if f != null:
				f.store_string(write_file_content)
				f.close()
		return return_count


func _test_ios_background_picker_and_hbox_regression(script, failures: Array[String]) -> void:
	var root = script.new()
	add_child(root)

	if root.process_mode != Node.PROCESS_MODE_ALWAYS:
		failures.append("GameRoot must set process_mode=PROCESS_MODE_ALWAYS to receive resume while tree is paused")

	# RESUMED and FOCUS_IN must clear SceneTree.paused set on mobile backgrounding.
	get_tree().paused = true
	root._notification(Node.NOTIFICATION_APPLICATION_RESUMED)
	if get_tree().paused:
		failures.append("NOTIFICATION_APPLICATION_RESUMED must clear get_tree().paused")
	get_tree().paused = true
	root._notification(Node.NOTIFICATION_APPLICATION_FOCUS_IN)
	if get_tree().paused:
		failures.append("NOTIFICATION_APPLICATION_FOCUS_IN must clear get_tree().paused")
	get_tree().paused = false

	# Opening backlog alone must not enable InputRouter single-finger touch scroll.
	if root.choice != null:
		root.choice.close()
	root.open_backlog()
	root._sync_mobile_and_overlay_state(0.016)
	if root.router.touch_scroll_enabled:
		failures.append("_sync_mobile_and_overlay_state must not enable touch_scroll_enabled merely for backlog")
	root.close_backlog()
	root._release_modal_guard_if_free()

	# Choice wheel direction: touch inverts wheel direction (swipe up -> choice up), mouse keeps normal direction.
	if root.choice != null:
		root.choice.open(PackedStringArray(["A", "B", "C"]), Vector2(260, 220), false, 1)
		root.router.last_input_source = "touch"
		root._on_wheel(1)
		if root.choice.selected != 0:
			failures.append("touch _on_wheel(+1, finger up) on open choice must move selection up to 0 (got %d)" % root.choice.selected)
		root._on_wheel(-1)
		if root.choice.selected != 1:
			failures.append("touch _on_wheel(-1, finger down) on open choice must move selection down to 1 (got %d)" % root.choice.selected)
		root.router.last_input_source = "mouse"
		root._on_wheel(1)
		if root.choice.selected != 2:
			failures.append("mouse _on_wheel(+1) on open choice must keep moving selection down to 2 (got %d)" % root.choice.selected)
		root._on_wheel(-1)
		if root.choice.selected != 1:
			failures.append("mouse _on_wheel(-1) on open choice must keep moving selection up to 1 (got %d)" % root.choice.selected)
		root.choice.close()

	var test_abs := ProjectSettings.globalize_path("user://test_ios_picker_hbox")
	_remove_test_tree(test_abs)
	DirAccess.make_dir_recursive_absolute(test_abs)

	var save_dir := test_abs.path_join("saves")
	DirAccess.make_dir_recursive_absolute(save_dir)
	var stub_picker := _TestStubIosPicker.new()
	root.overlays.open_save_transfer(save_dir, null)
	root.overlays._ios_picker = stub_picker

	# Rejecting an invalid file inside Lwsmf-import-* must remove the file and parent dir immediately.
	var bad_import_dir := test_abs.path_join("Lwsmf-import-invalid")
	DirAccess.make_dir_recursive_absolute(bad_import_dir)
	var bad_import_file := bad_import_dir.path_join("corrupt.sav")
	var bad_f := FileAccess.open(bad_import_file, FileAccess.WRITE)
	if bad_f != null:
		bad_f.store_string("not-a-valid-save")
		bad_f.close()
	root.overlays._ios_picker_mode = "import"
	stub_picker.next_result = {"status": 0, "path": bad_import_file}
	root.overlays.poll_ios_file_picker()
	if DirAccess.dir_exists_absolute(bad_import_dir):
		failures.append("invalid iOS import must delete parent Lwsmf-import-* directory")

	# Cancelling a valid pending import inside Lwsmf-import-* must clean up the parent dir.
	var valid_import_dir := test_abs.path_join("Lwsmf-import-valid")
	DirAccess.make_dir_recursive_absolute(valid_import_dir)
	var valid_import_file := valid_import_dir.path_join("save_01.json")
	var valid_payload := {"schema": "lwsmf.save", "schema_version": 3, "vars": [0], "map_id": 1005}
	var valid_f := FileAccess.open(valid_import_file, FileAccess.WRITE)
	if valid_f != null:
		valid_f.store_string(JSON.stringify(valid_payload))
		valid_f.close()
	root.overlays._ios_picker_mode = "import"
	stub_picker.next_result = {"status": 0, "path": valid_import_file}
	root.overlays.poll_ios_file_picker()
	if not root.overlays._pending_import_is_temp or root.overlays.save_transfer_view() != "import_slot_pick":
		failures.append("valid iOS import must stage temp flag and enter import_slot_pick")
	root.overlays._cancel_pending_import()
	if DirAccess.dir_exists_absolute(valid_import_dir):
		failures.append("_cancel_pending_import must remove parent Lwsmf-import-* directory")

	# Export completion and cancellation must remove the staged iOS export directory.
	for export_status in [0, 1]:
		var exp_dir := test_abs.path_join("ios_export_%d" % export_status)
		DirAccess.make_dir_recursive_absolute(exp_dir)
		var exp_f := FileAccess.open(exp_dir.path_join("save_01.json"), FileAccess.WRITE)
		if exp_f != null:
			exp_f.store_string("{}")
			exp_f.close()
		root.overlays._ios_picker_mode = "export"
		root.overlays._ios_export_temp_dir = exp_dir
		stub_picker.next_result = {"status": export_status, "path": ""}
		root.overlays.poll_ios_file_picker()
		if DirAccess.dir_exists_absolute(exp_dir) or not root.overlays._ios_export_temp_dir.is_empty():
			failures.append("poll_ios_file_picker export status %d must clean up _ios_export_temp_dir" % export_status)

	# Late import result arriving after save transfer closes must still clean up Lwsmf-import-*.
	root.overlays.close_save_transfer()
	var late_import_dir := test_abs.path_join("Lwsmf-import-late")
	DirAccess.make_dir_recursive_absolute(late_import_dir)
	var late_import_file := late_import_dir.path_join("save_01.json")
	var late_f := FileAccess.open(late_import_file, FileAccess.WRITE)
	if late_f != null:
		late_f.store_string("{}")
		late_f.close()
	root.overlays._ios_picker_mode = "import"
	stub_picker.next_result = {"status": 0, "path": late_import_file}
	root.overlays.poll_ios_file_picker()
	if DirAccess.dir_exists_absolute(late_import_dir):
		failures.append("late iOS import while transfer modal is closed must delete Lwsmf-import-* dir")
	root.overlays._ios_picker = null
	root.overlays._ios_picker_mode = ""

	# HBOX batch import: count == 0 must fail and roll back any files written into save_dir.
	var orig_save := save_dir.path_join("save_01.json")
	var orig_f := FileAccess.open(orig_save, FileAccess.WRITE)
	if orig_f != null:
		orig_f.store_string("original_save_data")
		orig_f.close()
	var hbox_bundle_path := test_abs.path_join("hbox_localstorage.json")
	var hb_f := FileAccess.open(hbox_bundle_path, FileAccess.WRITE)
	if hb_f != null:
		hb_f.store_string("{\"RPG Common\":\"x\"}")
		hb_f.close()

	var stub_hbox := _TestStubHboxSession.new()
	stub_hbox.SaveDirectory = save_dir
	root.overlays.open_save_transfer(save_dir, stub_hbox)
	root.overlays._pending_import_path = hbox_bundle_path
	root.overlays._pending_import_is_temp = false
	root.overlays._pending_import_info = {"ok": true, "mode": "batch", "source_kind": "hbox_bundle"}
	stub_hbox.return_count = 0
	stub_hbox.write_file_name = "save_02.json"
	stub_hbox.write_file_content = "partial_slot"
	root.overlays._confirm_batch_import()
	if FileAccess.file_exists(save_dir.path_join("save_02.json")):
		failures.append("HBOX batch import with count == 0 must fail and roll back newly written files")
	if not root.overlays._transfer_status.text.begins_with("导入失败："):
		failures.append("HBOX batch import with count == 0 must report failure status (got %s)" % root.overlays._transfer_status.text)

	root.overlays._pending_import_path = hbox_bundle_path
	root.overlays._pending_import_info = {"ok": true, "mode": "batch", "source_kind": "hbox_bundle"}
	stub_hbox.return_count = -1
	stub_hbox.LastError = "simulated hbox failure"
	stub_hbox.write_file_name = "save_01.json"
	stub_hbox.write_file_content = "corrupted_save_data"
	root.overlays._confirm_batch_import()
	if FileAccess.get_file_as_string(orig_save) != "original_save_data":
		failures.append("failed HBOX batch import must roll back overwritten files in save_dir")

	root.overlays.close_save_transfer()
	_remove_test_tree(test_abs)
	remove_child(root)
	root.queue_free()


func _test_ios_plat_ux_p2_regression(script, failures: Array[String]) -> void:
	# 1. PlayOverlays.SAVE_ARCHIVE_MAX_BYTES must match SaveTransferArchive.SAVE_ARCHIVE_MAX_BYTES (256 MiB).
	if PlayOverlays.SAVE_ARCHIVE_MAX_BYTES != 256 * 1024 * 1024 \
			or PlayOverlays.SAVE_ARCHIVE_MAX_BYTES != SaveTransferArchive.SAVE_ARCHIVE_MAX_BYTES:
		failures.append("PlayOverlays.SAVE_ARCHIVE_MAX_BYTES must equal 256 MiB and match SaveTransferArchive")

	# 2. IosFilePickerBridge GDScript instantiation & instance IsAvailable/PollResult contract.
	var picker_script := preload("res://presentation/IosFilePickerBridge.cs")
	var bridge: Object = picker_script.new()
	if bridge == null:
		failures.append("IosFilePickerBridge.new() must return a valid instance")
	else:
		if not bridge.has_method("IsAvailable"):
			failures.append("IosFilePickerBridge must expose instance IsAvailable()")
		else:
			var avail := bool(bridge.call("IsAvailable"))
			if not OS.has_feature("ios") and avail:
				failures.append("IosFilePickerBridge.IsAvailable() must return false on non-iOS")
		if not bridge.has_method("PollResult"):
			failures.append("IosFilePickerBridge must expose instance PollResult()")
		else:
			var polled: Variant = bridge.call("PollResult")
			if not (polled is Dictionary):
				failures.append("IosFilePickerBridge.PollResult() must return Dictionary")

	var root = script.new()
	add_child(root)

	if not OS.has_feature("ios") and root.overlays._ensure_ios_picker() != null:
		failures.append("PlayOverlays._ensure_ios_picker() must return null safely on non-iOS")

	# 3. poll_ios_file_picker() with empty _ios_picker_mode must not call PollResult(); RESUMED must poll it when active.
	var stub_picker := _TestStubIosPicker.new()
	root.overlays._ios_picker = stub_picker
	root.overlays._ios_picker_mode = ""
	root.overlays.poll_ios_file_picker()
	if stub_picker.poll_calls != 0:
		failures.append("poll_ios_file_picker() must skip PollResult() when _ios_picker_mode is empty (calls=%d)" % stub_picker.poll_calls)

	root.overlays._ios_picker_mode = "export"
	stub_picker.next_result = {"status": 1, "path": ""}
	root._notification(Node.NOTIFICATION_APPLICATION_RESUMED)
	if stub_picker.poll_calls != 1 or not root.overlays._ios_picker_mode.is_empty():
		failures.append("NOTIFICATION_APPLICATION_RESUMED must poll overlays.poll_ios_file_picker() (calls=%d mode=%s)" % [stub_picker.poll_calls, root.overlays._ios_picker_mode])

	# Busy guard rejects concurrent iOS picker requests cleanly.
	root.overlays.open_save_transfer(ProjectSettings.globalize_path("user://test_busy_guard_tmp"), null)
	root.overlays._ios_picker_mode = "import"
	if not root.overlays.is_ios_picker_active() or not root.overlays._reject_if_ios_picker_busy():
		failures.append("PlayOverlays busy guard must reject concurrent picker start while _ios_picker_mode is active")
	elif root.overlays._transfer_status == null or not root.overlays._transfer_status.text.contains("请先完成或取消"):
		failures.append("PlayOverlays busy guard must report active picker prompt")
	root.overlays._ios_picker_mode = ""
	root.overlays.close_save_transfer()
	root.overlays._ios_picker = null

	# 4. Collapsible gesture guide visibility & dismissal persistence inside SystemSettingsModal Controls tab.
	var test_hints_path := "user://test_mobile_hints_regression.cfg"
	var test_hints_abs := ProjectSettings.globalize_path(test_hints_path)
	if FileAccess.file_exists(test_hints_abs):
		DirAccess.remove_absolute(test_hints_abs)
	root.overlays.set_mobile_hints_path(test_hints_path)
	root.overlays.set_touch_ui_enabled(true)
	root.open_settings("controls")
	if root.overlays._drawer_gesture_card == null or not root.overlays.gesture_guide_visible():
		failures.append("SystemSettingsModal controls tab must show gesture guide card by default when not dismissed")
	root.overlays.hide_gesture_guide_card()
	if root.overlays.gesture_guide_visible():
		failures.append("hide_gesture_guide_card() must collapse gesture guide card immediately")
	var verify_overlays := PlayOverlays.new()
	verify_overlays.set_mobile_hints_path(test_hints_path)
	verify_overlays.set_touch_ui_enabled(true)
	verify_overlays.open_settings("controls")
	if verify_overlays.gesture_guide_visible():
		failures.append("Dismissed gesture guide card state must persist across PlayOverlays instances")
	verify_overlays.close_settings()
	verify_overlays.free()
	root.close_settings()
	if FileAccess.file_exists(test_hints_abs):
		DirAccess.remove_absolute(test_hints_abs)

	# 5. Choice bottom limit respects bottom safe inset when message is closed.
	root.message.close()
	root._bottom_safe_inset = 0.0
	root.overlays.apply_safe_area({"bottom": 24.0})
	if absf(root._choice_bottom_limit_y() - (576.0 - 24.0 - 8.0)) > 0.1:
		failures.append("_choice_bottom_limit_y must avoid bottom safe inset when message is closed (got %s)" % str(root._choice_bottom_limit_y()))
	root.overlays.apply_safe_area({})
	root._bottom_safe_inset = 0.0

	# 6. _can_use_low_processor_mode() covers static menus/choices/finished messages and blocks active animations/typewriter/ios_picker.
	var prev_low_power_6: bool = bool(root._prefs.low_power_idle_throttle)
	root._prefs.low_power_idle_throttle = true
	if DisplayServer.get_name() == "headless" and root._can_use_low_processor_mode():
		failures.append("_can_use_low_processor_mode() must remain false in headless mode")
	root._window_focused = true
	root.faulted = false
	root.auto_advance = false
	root._transition_frames = 0
	root._transition_freeze_active = false
	root.overlays._ios_picker_mode = ""
	root.overlays.close_non_fault_modals()
	root.message.close()
	root.choice.close()
	root.phase = "title"
	if not root._can_use_low_processor_mode(true):
		failures.append("_can_use_low_processor_mode(true) must allow idle title phase")
	root.choice.open(PackedStringArray(["Start", "Load"]), Vector2(300, 220), false, 0)
	if not root._can_use_low_processor_mode(true):
		failures.append("_can_use_low_processor_mode(true) must allow static open ChoiceWindow")
	root.choice.close()
	root.phase = "bedroom"
	if not root._can_use_low_processor_mode(true):
		failures.append("_can_use_low_processor_mode(true) must allow idle bedroom phase")
	root.stage.draw_picture(121, 0, "<SQUARE>", "", [0, 18, 18, 1, 255, 20, 20, 100, 0], 0, 3)
	root.stage.effect(3, 30, [3, 30, 121, 121, 0, 1, 100000])
	if not root._can_use_low_processor_mode(true) or root._can_idle_throttle(true):
		failures.append("discrete shake must allow on-demand rendering while retaining the full logic rate")
	root.stage.draw_picture(121, 1, "", "", [4, 1, 1, 1, 100, 45, 10, 100, 0])
	if root._can_use_low_processor_mode(true) or root._can_idle_throttle(true):
		failures.append("a simultaneous move must keep continuous rendering and full-rate logic")
	root.stage.draw_picture(121, 2, "", "", [0])
	root.message.open("typewriter active test")
	if root._can_use_low_processor_mode(true):
		failures.append("_can_use_low_processor_mode(true) must block while message typewriter is still revealing")
	root.message.confirm()
	if not root.message.finished or not root._can_use_low_processor_mode(true):
		failures.append("_can_use_low_processor_mode(true) must allow finished static message")
	root.message.close()
	root._transition_frames = 2
	if root._can_use_low_processor_mode(true):
		failures.append("_can_use_low_processor_mode(true) must block during active transition frames")
	root._transition_frames = 0
	root.overlays._ios_picker_mode = "import"
	if root._can_use_low_processor_mode(true):
		failures.append("_can_use_low_processor_mode(true) must block while iOS picker is active")
	root.overlays._ios_picker_mode = ""
	var fading_ctrl := Control.new()
	root._boot_splash_fading = fading_ctrl
	if root._can_use_low_processor_mode(true):
		failures.append("_can_use_low_processor_mode(true) must block while _boot_splash_fading is valid")
	fading_ctrl.free()
	if not root._can_use_low_processor_mode(true) or root._boot_splash_fading != null:
		failures.append("_can_use_low_processor_mode(true) must clear freed _boot_splash_fading to null")
	root._prefs.low_power_idle_throttle = prev_low_power_6

	# 7. _step_mobile_hover_toast() fires once per category (shop CE 35/84 and status CE 234) on touch UI.
	var stub_ev := _TestStubEventSource.new()
	root.phase = "bedroom"
	root.faulted = false
	root.router.touch_mode = true
	root._mobile_hover_toast_shown = {"shop": false, "status": false}
	root.overlays._toast_until = 0
	root.overlays._toast_label.text = ""
	stub_ev.active_events = [35]
	root._step_mobile_hover_toast(stub_ev)
	if not bool(root._mobile_hover_toast_shown["shop"]) or root.overlays._toast_label.text != "长按拖动可查看说明，短按确认":
		failures.append("_step_mobile_hover_toast must show toast on first touch shop entry (CE 35)")
	root.overlays._toast_label.text = ""
	root._step_mobile_hover_toast(stub_ev)
	if not root.overlays._toast_label.text.is_empty():
		failures.append("_step_mobile_hover_toast must not repeat shop toast on subsequent frames")
	stub_ev.active_events = [234]
	root._step_mobile_hover_toast(stub_ev)
	if not bool(root._mobile_hover_toast_shown["status"]) or root.overlays._toast_label.text != "长按拖动可查看说明，短按确认":
		failures.append("_step_mobile_hover_toast must show toast on first touch stats/skill entry (CE 234)")
	root.overlays._toast_label.text = ""
	root._step_mobile_hover_toast(stub_ev)
	if not root.overlays._toast_label.text.is_empty():
		failures.append("_step_mobile_hover_toast must not repeat status toast on subsequent frames")

	remove_child(root)
	root.queue_free()


static func _remove_test_tree(path: String) -> void:
	var dir := DirAccess.open(path)
	if dir == null:
		return
	dir.include_hidden = true
	dir.list_dir_begin()
	var entry := dir.get_next()
	var entry_guard := 0
	while entry != "" and entry_guard < 4096:
		entry_guard += 1
		if entry != "." and entry != "..":
			var child := path.path_join(entry)
			if dir.current_is_dir():
				_remove_test_tree(child)
			else:
				DirAccess.remove_absolute(child)
		entry = dir.get_next()
	dir.list_dir_end()
	DirAccess.remove_absolute(path)


static func _write_u16le(buf: PackedByteArray, off: int, val: int) -> void:
	buf[off] = val & 0xFF
	buf[off + 1] = (val >> 8) & 0xFF


static func _write_u32le(buf: PackedByteArray, off: int, val: int) -> void:
	buf[off] = val & 0xFF
	buf[off + 1] = (val >> 8) & 0xFF
	buf[off + 2] = (val >> 16) & 0xFF
	buf[off + 3] = (val >> 24) & 0xFF


static func _write_u64le(buf: PackedByteArray, off: int, val: int) -> void:
	for i in range(8):
		buf[off + i] = (val >> (i * 8)) & 0xFF


static func _build_crafted_zip64(z64_off_override: int, cd_total: int, cd_size: int, cd_offset: int, pre_pad: int = 128) -> PackedByteArray:
	var out := PackedByteArray()
	if pre_pad < 0:
		# Compact ZIP64 layout with eocd_pos < 76 (only 20 B Locator + 22 B EOCD).
		out.resize(42)
		out[0] = 0x50; out[1] = 0x4B; out[2] = 0x06; out[3] = 0x07
		out[20] = 0x50; out[21] = 0x4B; out[22] = 0x05; out[23] = 0x06
		_write_u16le(out, 28, 0xFFFF)
		_write_u16le(out, 30, 0xFFFF)
		_write_u32le(out, 32, 0xFFFFFFFF)
		_write_u32le(out, 36, 0xFFFFFFFF)
		return out
	out.resize(pre_pad + 56 + 20 + 22)
	if pre_pad >= 4:
		out[0] = 0x50; out[1] = 0x4B; out[2] = 0x03; out[3] = 0x04
	var z64_pos := pre_pad
	out[z64_pos] = 0x50; out[z64_pos + 1] = 0x4B; out[z64_pos + 2] = 0x06; out[z64_pos + 3] = 0x06
	_write_u64le(out, z64_pos + 4, 44)
	_write_u32le(out, z64_pos + 16, 0)
	_write_u32le(out, z64_pos + 20, 0)
	_write_u64le(out, z64_pos + 24, cd_total)
	_write_u64le(out, z64_pos + 32, cd_total)
	_write_u64le(out, z64_pos + 40, cd_size)
	_write_u64le(out, z64_pos + 48, cd_offset)
	var loc_pos := pre_pad + 56
	out[loc_pos] = 0x50; out[loc_pos + 1] = 0x4B; out[loc_pos + 2] = 0x06; out[loc_pos + 3] = 0x07
	_write_u32le(out, loc_pos + 4, 0)
	_write_u64le(out, loc_pos + 8, z64_pos if z64_off_override < 0 else z64_off_override)
	_write_u32le(out, loc_pos + 16, 1)
	var eocd_pos := pre_pad + 76
	out[eocd_pos] = 0x50; out[eocd_pos + 1] = 0x4B; out[eocd_pos + 2] = 0x05; out[eocd_pos + 3] = 0x06
	_write_u16le(out, eocd_pos + 8, 0xFFFF)
	_write_u16le(out, eocd_pos + 10, 0xFFFF)
	_write_u32le(out, eocd_pos + 12, 0xFFFFFFFF)
	_write_u32le(out, eocd_pos + 16, 0xFFFFFFFF)
	return out


static func _build_crafted_cd_zip(entries: Array) -> PackedByteArray:
	var cd := PackedByteArray()
	for item in entries:
		var name_bytes: PackedByteArray = str(item["name"]).to_utf8_buffer()
		var rec := PackedByteArray()
		rec.resize(46 + name_bytes.size())
		rec[0] = 0x50; rec[1] = 0x4B; rec[2] = 0x01; rec[3] = 0x02
		_write_u32le(rec, 20, int(item.get("comp", 16)))
		_write_u32le(rec, 24, int(item.get("uncomp", 16)))
		_write_u16le(rec, 28, name_bytes.size())
		for i in range(name_bytes.size()):
			rec[46 + i] = name_bytes[i]
		cd.append_array(rec)
	var eocd := PackedByteArray()
	eocd.resize(22)
	eocd[0] = 0x50; eocd[1] = 0x4B; eocd[2] = 0x05; eocd[3] = 0x06
	_write_u16le(eocd, 8, entries.size())
	_write_u16le(eocd, 10, entries.size())
	_write_u32le(eocd, 12, cd.size())
	_write_u32le(eocd, 16, 0)
	var out := PackedByteArray()
	out.append_array(cd)
	out.append_array(eocd)
	return out


class _TestStubSystemSession extends RefCounted:
	var SaveDirectory := ""
	var LastError := ""
	var LastImportNotice := ""
	var import_ok := false
	var corrupt_file := ""

	func ImportSystemSaveFile(_path: String, _target_name: String) -> bool:
		if not corrupt_file.is_empty():
			var f := FileAccess.open(SaveDirectory.path_join(corrupt_file), FileAccess.WRITE)
			if f != null:
				f.store_string("corrupted_system")
				f.close()
		return import_ok

	func ImportSaveFileToSlot(_path: String, _slot: int) -> bool:
		return import_ok

	func ExportSlotToFormat(_slot: int, _format_id: String, dest_path: String) -> bool:
		var f := FileAccess.open(dest_path, FileAccess.WRITE)
		if f == null:
			return false
		f.store_string("{\"schema\":\"lwsmf.save\",\"vars\":[1]}")
		f.close()
		return true


func _test_deep_review_gd_p0_p1_p2(script, failures: Array[String]) -> void:
	var root = script.new()
	add_child(root)

	var test_dir := "user://test_deep_review_gd"
	var test_abs := ProjectSettings.globalize_path(test_dir)
	_remove_test_tree(test_abs)
	DirAccess.make_dir_recursive_absolute(test_abs)

	# 1. SaveTransferArchive.commit_staged_file_to_uri streams staged file to destination URI.
	var staged_src := test_abs.path_join("staged_export.json")
	var staged_payload := "{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"vars\":[1,2,3]}".to_utf8_buffer()
	if not SaveTransferArchive.write_bytes_atomic(staged_src, staged_payload):
		failures.append("write_bytes_atomic must succeed writing staged file")
	var uri_dest := "user://test_deep_review_gd/uri_committed.json"
	if not SaveTransferArchive.commit_staged_file_to_uri(staged_src, uri_dest):
		failures.append("commit_staged_file_to_uri must write staged file to virtual URI")
	elif FileAccess.get_file_as_bytes(ProjectSettings.globalize_path(uri_dest)) != staged_payload:
		failures.append("commit_staged_file_to_uri output bytes must match source exactly")
	if SaveTransferArchive.commit_staged_file_to_uri(test_abs.path_join("missing.bin"), uri_dest):
		failures.append("commit_staged_file_to_uri must return false for missing staged file")

	# 2. write_bytes_atomic / write_text_atomic and swap fallback preserve pre-existing .bak files.
	var atomic_target := test_abs.path_join("atomic_overwrite.txt")
	if not SaveTransferArchive.write_text_atomic(atomic_target, "first") \
			or not SaveTransferArchive.write_text_atomic(atomic_target, "second") \
			or FileAccess.get_file_as_string(atomic_target) != "second" \
			or FileAccess.file_exists(atomic_target + ".bak") \
			or FileAccess.file_exists(atomic_target + ".part"):
		failures.append("write_text_atomic overwrite must atomically replace target without leaving .bak/.part")
	var bak_dir := test_abs.path_join("bak_preserve")
	DirAccess.make_dir_recursive_absolute(bak_dir)
	var bak_target := bak_dir.path_join("save_01.json")
	var bak_file := bak_target + ".bak"
	SaveTransferArchive.write_text_atomic(bak_target, "{\"v\":1}")
	SaveTransferArchive.write_text_atomic(bak_file, "{\"backup\":\"keep\"}")
	if not SaveTransferArchive.write_text_atomic(bak_target, "{\"v\":2}") \
			or FileAccess.get_file_as_string(bak_target) != "{\"v\":2}" \
			or not FileAccess.file_exists(bak_file) \
			or FileAccess.get_file_as_string(bak_file) != "{\"backup\":\"keep\"}":
		failures.append("write_text_atomic must preserve an existing .bak file")
	var swap_part := bak_target + ".part"
	var sp_f := FileAccess.open(swap_part, FileAccess.WRITE)
	if sp_f != null:
		sp_f.store_string("{\"v\":3}")
		sp_f.close()
	if not SaveTransferArchive._swap_commit_part_file(swap_part, bak_target) \
			or FileAccess.get_file_as_string(bak_target) != "{\"v\":3}" \
			or not FileAccess.file_exists(bak_file) \
			or FileAccess.get_file_as_string(bak_file) != "{\"backup\":\"keep\"}" \
			or FileAccess.file_exists(swap_part):
		failures.append("_swap_commit_part_file must replace target while keeping existing .bak intact")
	for rem in DirAccess.get_files_at(bak_dir):
		if str(rem).contains(".swap."):
			failures.append("_swap_commit_part_file left stale swap temp file: %s" % str(rem))

	# 3. ZIP Central Directory preflight blocks Zip Bombs, ZIP64 int64 overflow, Locator overlap, and empty archives.
	var bomb_entry_zip := test_abs.path_join("bomb_entry.zip")
	SaveTransferArchive.write_bytes_atomic(bomb_entry_zip, _build_crafted_cd_zip([
		{"name": "save_01.json", "comp": 16, "uncomp": SaveTransferArchive.SAVE_ARCHIVE_MAX_ENTRY_BYTES + 1},
	]))
	var bomb_entry_res := SaveTransferArchive.inspect_save_zip(bomb_entry_zip, "", root.session)
	if bool(bomb_entry_res.get("ok", true)) or not str(bomb_entry_res.get("error", "")).contains("32 MiB"):
		failures.append("inspect_save_zip CD preflight must reject >32 MiB entry before decompression (got %s)" % str(bomb_entry_res))

	var bomb_total_entries: Array = []
	for i in range(9):
		bomb_total_entries.append({
			"name": "save_%02d.json" % (i + 1),
			"comp": 16,
			"uncomp": 30 * 1024 * 1024, # 9 * 30 MiB = 270 MiB > 256 MiB
		})
	var bomb_total_zip := test_abs.path_join("bomb_total.zip")
	SaveTransferArchive.write_bytes_atomic(bomb_total_zip, _build_crafted_cd_zip(bomb_total_entries))
	var bomb_total_res := SaveTransferArchive.inspect_save_zip(bomb_total_zip, "", root.session)
	if bool(bomb_total_res.get("ok", true)) or not str(bomb_total_res.get("error", "")).contains("256 MiB"):
		failures.append("inspect_save_zip CD preflight must reject >256 MiB total uncompressed size (got %s)" % str(bomb_total_res))

	var z64_overflow_zip := test_abs.path_join("z64_off_overflow.zip")
	SaveTransferArchive.write_bytes_atomic(z64_overflow_zip, _build_crafted_zip64(0x7FFFFFFFFFFFFFFF, 1, 64, 0))
	var z64_overflow_res := SaveTransferArchive.inspect_save_zip(z64_overflow_zip, "", root.session)
	if bool(z64_overflow_res.get("ok", true)) or not str(z64_overflow_res.get("error", "")).contains("ZIP64"):
		failures.append("ZIP64 preflight must reject z64_off near INT64_MAX without overflow (got %s)" % str(z64_overflow_res))

	var z64_overlap_zip := test_abs.path_join("z64_locator_overlap.zip")
	# eocd_pos = 128 + 76 = 204; eocd_pos - 60 = 144 overlaps the 20-byte Locator at [184, 204).
	SaveTransferArchive.write_bytes_atomic(z64_overlap_zip, _build_crafted_zip64(144, 1, 64, 0, 128))
	var z64_overlap_res := SaveTransferArchive.inspect_save_zip(z64_overlap_zip, "", root.session)
	if bool(z64_overlap_res.get("ok", true)) or not str(z64_overlap_res.get("error", "")).contains("ZIP64"):
		failures.append("ZIP64 preflight must reject z64_off overlapping the 20-byte Locator (got %s)" % str(z64_overlap_res))

	var z64_short_zip := test_abs.path_join("z64_short.zip")
	SaveTransferArchive.write_bytes_atomic(z64_short_zip, _build_crafted_zip64(-1, 1, 64, 0, -1))
	var z64_short_res := SaveTransferArchive.inspect_save_zip(z64_short_zip, "", root.session)
	if bool(z64_short_res.get("ok", true)) or not str(z64_short_res.get("error", "")).contains("ZIP64"):
		failures.append("ZIP64 preflight must reject eocd_pos < 76 (got %s)" % str(z64_short_res))

	var z64_cd_off_ovf_zip := test_abs.path_join("z64_cd_off_overflow.zip")
	SaveTransferArchive.write_bytes_atomic(z64_cd_off_ovf_zip, _build_crafted_zip64(-1, 1, 64, 0x7FFFFFFFFFFFFFE0))
	var z64_cd_off_ovf_res := SaveTransferArchive.inspect_save_zip(z64_cd_off_ovf_zip, "", root.session)
	if bool(z64_cd_off_ovf_res.get("ok", true)) or not str(z64_cd_off_ovf_res.get("error", "")).contains("边界无效"):
		failures.append("ZIP64 preflight must reject cd_offset+cd_size int64 overflow (got %s)" % str(z64_cd_off_ovf_res))

	var z64_cd_size_ovf_zip := test_abs.path_join("z64_cd_size_overflow.zip")
	SaveTransferArchive.write_bytes_atomic(z64_cd_size_ovf_zip, _build_crafted_zip64(-1, 1, 0x7FFFFFFFFFFFFFF8, 16))
	var z64_cd_size_ovf_res := SaveTransferArchive.inspect_save_zip(z64_cd_size_ovf_zip, "", root.session)
	if bool(z64_cd_size_ovf_res.get("ok", true)) or not str(z64_cd_size_ovf_res.get("error", "")).contains("边界无效"):
		failures.append("ZIP64 preflight must reject huge cd_size overflow (got %s)" % str(z64_cd_size_ovf_res))

	var empty_zip := test_abs.path_join("empty_archive.zip")
	SaveTransferArchive.write_bytes_atomic(empty_zip, _build_crafted_cd_zip([]))
	var empty_zip_res := SaveTransferArchive.inspect_save_zip(empty_zip, "", root.session)
	var empty_zip_err := str(empty_zip_res.get("error", ""))
	if bool(empty_zip_res.get("ok", true)) or not empty_zip_err.contains("为空") or empty_zip_err.contains("256"):
		failures.append("empty ZIP must report empty-archive error distinct from >256 entries (got %s)" % str(empty_zip_res))

	var too_many_zip := test_abs.path_join("too_many_entries.zip")
	SaveTransferArchive.write_bytes_atomic(too_many_zip, _build_crafted_zip64(-1, SaveTransferArchive.SAVE_ARCHIVE_MAX_ENTRIES + 1, 64, 0))
	var too_many_res := SaveTransferArchive.inspect_save_zip(too_many_zip, "", root.session)
	var too_many_err := str(too_many_res.get("error", ""))
	if bool(too_many_res.get("ok", true)) or not too_many_err.contains("256") or too_many_err == empty_zip_err:
		failures.append("ZIP with >256 entries must report entry-limit error distinct from empty ZIP (got %s)" % str(too_many_res))

	# Non-ZIP 0-byte and oversized files rejected before read.
	var empty_file := test_abs.path_join("empty.json")
	var ef := FileAccess.open(empty_file, FileAccess.WRITE)
	if ef != null:
		ef.close()
	if bool(SaveTransferArchive.inspect_import_file(empty_file).get("ok", true)):
		failures.append("inspect_import_file must reject 0-byte non-ZIP file")
	if bool(SaveTransferArchive.apply_single_import_to_slot({"source_kind": "file"}, empty_file, 1, test_abs).get("ok", true)):
		failures.append("apply_single_import_to_slot must reject 0-byte non-ZIP file")
	if bool(SaveTransferArchive.apply_system_import(empty_file, "System.json", test_abs).get("ok", true)):
		failures.append("apply_system_import must reject 0-byte non-ZIP file")

	# 4. Native slot JSON case normalization & apply_system_import rollback & _session_matches_save_dir guard.
	var norm_dir := test_abs.path_join("norm_saves")
	DirAccess.make_dir_recursive_absolute(norm_dir)
	var norm_zip := test_abs.path_join("norm_case.zip")
	var zp_norm := ZIPPacker.new()
	if zp_norm.open(norm_zip) == OK:
		zp_norm.start_file("Save/Save_03.JSON")
		zp_norm.write_file("{\"schema\":\"lwsmf.save\",\"schema_version\":2,\"vars\":[0,9]}".to_utf8_buffer())
		zp_norm.close_file()
		zp_norm.close()
	var norm_res := SaveTransferArchive.apply_save_zip(norm_zip, norm_dir, "", null)
	var norm_files := DirAccess.get_files_at(norm_dir)
	if not bool(norm_res.get("ok", false)) or not norm_files.has("save_03.json"):
		failures.append("apply_save_zip must normalize native slot JSON filenames to lowercase (res=%s files=%s)" % [str(norm_res), str(norm_files)])

	var sys_dir := test_abs.path_join("sys_rb")
	DirAccess.make_dir_recursive_absolute(sys_dir)
	var orig_sys_path := sys_dir.path_join("System.json")
	SaveTransferArchive.write_text_atomic(orig_sys_path, "{\"schema\":\"lwsmf.save\",\"vars\":[42]}")
	var bad_sys_src := test_abs.path_join("System_in.json")
	SaveTransferArchive.write_text_atomic(bad_sys_src, "{\"schema\":\"lwsmf.save\",\"vars\":[99]}")
	var stub_sys_sess := _TestStubSystemSession.new()
	stub_sys_sess.SaveDirectory = sys_dir
	stub_sys_sess.import_ok = false
	stub_sys_sess.LastError = "simulated system failure"
	stub_sys_sess.corrupt_file = "System.json"
	var sys_rb_res := SaveTransferArchive.apply_system_import(bad_sys_src, "System.json", sys_dir, stub_sys_sess, {"source_kind": "file", "format_id": "native.json"})
	if bool(sys_rb_res.get("ok", true)) or FileAccess.get_file_as_string(orig_sys_path) != "{\"schema\":\"lwsmf.save\",\"vars\":[42]}":
		failures.append("apply_system_import must roll back System.json on session failure (res=%s)" % str(sys_rb_res))

	var mismatch_dir := test_abs.path_join("mismatch_dir")
	DirAccess.make_dir_recursive_absolute(mismatch_dir)
	var dummy_sav := test_abs.path_join("SaveData01.sav")
	var ds_bytes := PackedByteArray()
	ds_bytes.resize(32)
	SaveTransferArchive.write_bytes_atomic(dummy_sav, ds_bytes)
	stub_sys_sess.import_ok = true
	var mm_res := SaveTransferArchive.apply_single_import_to_slot({"source_kind": "file", "format_id": "steam.wolf"}, dummy_sav, 1, mismatch_dir, stub_sys_sess)
	if bool(mm_res.get("ok", true)):
		failures.append("apply_single_import_to_slot must ignore mismatched session SaveDirectory")

	# 5. Closing save transfer while iOS picker is active transitions to "abandoned", defers temp cleanup,
	# and _reject_if_ios_picker_busy() drains a completed abandoned result immediately on retry.
	var stub_picker := _TestStubIosPicker.new()
	var abandon_exp_dir := test_abs.path_join("abandoned_export")
	DirAccess.make_dir_recursive_absolute(abandon_exp_dir)
	SaveTransferArchive.write_text_atomic(abandon_exp_dir.path_join("save_01.json"), "{}")
	root.overlays.open_save_transfer(sys_dir, null)
	root.overlays._ios_picker = stub_picker
	root.overlays._ios_picker_mode = "export"
	root.overlays._ios_export_temp_dir = abandon_exp_dir
	root.overlays.close_save_transfer()
	if root.overlays._ios_picker_mode != "abandoned" or not DirAccess.dir_exists_absolute(abandon_exp_dir):
		failures.append("close_save_transfer with active iOS picker must mark mode=abandoned and defer staging cleanup")
	stub_picker.next_result = {}
	if not root.overlays._reject_if_ios_picker_busy() or root.overlays._ios_picker_mode != "abandoned":
		failures.append("_reject_if_ios_picker_busy must reject while abandoned picker has no result yet")
	stub_picker.next_result = {"status": 0, "path": ""}
	if root.overlays._reject_if_ios_picker_busy() or not root.overlays._ios_picker_mode.is_empty() or DirAccess.dir_exists_absolute(abandon_exp_dir):
		failures.append("_reject_if_ios_picker_busy must drain completed abandoned result, clean temp dir, and allow retry")
	root.overlays._ios_picker = null

	# Single-slot export URI write failure must overwrite stale session LastError.
	stub_sys_sess.LastError = "stale_previous_error"
	root.overlays.open_save_transfer(sys_dir, stub_sys_sess)
	var stale_uri_ok: bool = root.overlays._execute_single_export(1, "native.json", "content://invalid/lwsmf_test.json", true)
	var stale_status: String = root.overlays._transfer_status.text if root.overlays._transfer_status != null else ""
	if stale_uri_ok or not stale_status.contains("无法写入目标导出路径") or stale_status.contains("stale_previous_error"):
		failures.append("_execute_single_export URI write failure must overwrite stale LastError (ok=%s status=%s)" % [str(stale_uri_ok), stale_status])
	root.overlays.close_save_transfer()

	# 6. Battle mode POINTER_HOLD gate blocks non-button hover areas and allows active skill slots.
	root.session.SetScriptedInput(true)
	var boot_guard := 0
	while (root.phase != "bedroom" or not root.session.GetForegroundStackSignature().is_empty()) and boot_guard < 1200:
		root.advance_frame()
		boot_guard += 1
	root.session.SetScriptedInput(false)
	if root.phase != "bedroom":
		failures.append("deep review setup failed to reach bedroom phase (got %s)" % root.phase)
	root.faulted = false
	root._app_paused = false
	root.choice.close()
	root.message.close()
	root.router.clear_pointer_latches()
	root.router.clear_frame_latches()
	root.router.touch_mode = true
	root.vm.SetVar(340, 1)
	for s in range(3200, 3207):
		root.stage.draw_picture(s, 2, "", "", [0], 0, 0)
	root.stage.draw_picture(3090, 2, "", "", [0], 0, 0)
	root.stage.draw_picture(3200, 0, "", "", [0, 138, 68, 1, 255, 380, 320, 100, 0, 0, 0, 0, 100, 100, 100], 1, 3)
	var btn_center: Vector2 = root.stage.picture_rect(3200).get_center()
	var blank_pos := Vector2(40, 40)
	var touch_blank := InputEventScreenTouch.new()
	touch_blank.index = 0
	touch_blank.position = blank_pos
	touch_blank.pressed = true
	root.router.handle_event(touch_blank)
	if root._is_pointer_hold_eligible(root._is_event_battle_confirm_hold_eligible()):
		failures.append("_is_pointer_hold_eligible must return false on non-button battle hover area")
	for _f in range(InputRouter.TOUCH_POINTER_HOLD_DELAY_FRAMES + 2):
		root.advance_frame()
	if root.router.is_touch_pointer_held():
		failures.append("battle touch hold on non-button area must be blocked by is_battle_touch_hover_only")
	var touch_blank_up := InputEventScreenTouch.new()
	touch_blank_up.index = 0
	touch_blank_up.position = blank_pos
	touch_blank_up.pressed = false
	root.router.handle_event(touch_blank_up)
	root.router.clear_frame_latches()

	root.phase = "bedroom"
	root.choice.close()
	root.message.close()
	root.vm.SetVar(340, 1)
	var touch_btn := InputEventScreenTouch.new()
	touch_btn.index = 0
	touch_btn.position = btn_center
	touch_btn.pressed = true
	root.router.handle_event(touch_btn)
	root.stage.draw_picture(3200, 0, "", "", [0, 138, 68, 1, 255, 380, 320, 100, 0, 0, 0, 0, 100, 100, 100], 1, 3)
	for _f in range(InputRouter.TOUCH_POINTER_HOLD_DELAY_FRAMES):
		root.router.step_touch_pointer_hold(root._is_pointer_hold_eligible(root._is_event_battle_confirm_hold_eligible()))
	if not root.router.is_touch_pointer_held():
		failures.append("battle touch hold directly on active skill slot 3200 must engage POINTER_HOLD")
	var touch_btn_up := InputEventScreenTouch.new()
	touch_btn_up.index = 0
	touch_btn_up.position = btn_center
	touch_btn_up.pressed = false
	root.router.handle_event(touch_btn_up)
	root.router.clear_pointer_latches()
	root.router.clear_frame_latches()

	# 7. Simultaneous 3200 (unmet) + 3202 (met) reveal still nudges hover to 3202.
	for s in range(3200, 3207):
		root.stage.draw_picture(s, 2, "", "", [0], 0, 0)
	root.vm.SetVar(350, 0)
	root.vm.SetVar(495, 0)
	root.vm.SetVar(598, 0)
	root.vm.SetVar(345, 0)
	root.vm.SetVar(346, 1)
	root._battle_skill1_prev_visible = {3200: false, 3202: false}
	root.router.hover_position = Vector2(50, 50)
	root.stage.draw_picture(3200, 0, "", "", [0, 138, 68, 1, 255, 380, 320, 100, 0, 0, 0, 0, 100, 100, 100], 1, 3)
	root.stage.draw_picture(3202, 0, "", "", [0, 138, 68, 1, 255, 210, 290, 100, 0, 0, 0, 0, 100, 100, 100], 1, 3)
	root._step_battle_skill1_meter_hover_nudge()
	if not root.router.hover_position.is_equal_approx(root.stage.picture_rect(3202).get_center()):
		failures.append("unmet 3200 condition must not swallow simultaneous 3202 hover nudge")
	for s in range(3200, 3207):
		root.stage.draw_picture(s, 2, "", "", [0], 0, 0)
	root.vm.SetVar(340, 0)

	# 8. _on_wheel in touch mode clears wheel latches after consuming choice swipe.
	root.choice.open(PackedStringArray(["A", "B", "C"]), Vector2(260, 220), false, 1)
	root.router.touch_scroll_enabled = true
	var sw_down := InputEventScreenTouch.new()
	sw_down.index = 0
	sw_down.position = Vector2(300, 300)
	sw_down.pressed = true
	root.router.handle_event(sw_down)
	var sw_drag := InputEventScreenDrag.new()
	sw_drag.index = 0
	sw_drag.position = Vector2(300, 300 - InputRouter.TOUCH_WHEEL_STEP_PX - 4.0)
	root.router.handle_event(sw_drag)
	root._on_wheel(1)
	if root.router.wheel_notch() != 0 or (root.router.held_mask() & (InputRouter.MASK_UP | InputRouter.MASK_DOWN)) != 0:
		failures.append("_on_wheel on open choice in touch mode must clear wheel latches for the frame")
	var sw_up := InputEventScreenTouch.new()
	sw_up.index = 0
	sw_up.position = Vector2(300, 240)
	sw_up.pressed = false
	root.router.handle_event(sw_up)
	root.router.touch_scroll_enabled = false
	root.choice.close()
	root.router.clear_pointer_latches()
	root.router.clear_frame_latches()

	# 9. _can_use_low_processor_mode blocks active Toast and pending delayed SE.
	var prev_low_power_9: bool = bool(root._prefs.low_power_idle_throttle)
	root._prefs.low_power_idle_throttle = true
	root._window_focused = true
	root.faulted = false
	root.auto_advance = false
	root._transition_frames = 0
	root._transition_freeze_active = false
	root.overlays.close_non_fault_modals()
	root.message.close()
	root.choice.close()
	root.phase = "bedroom"
	root.overlays.show_toast("toast busy check")
	if root._can_use_low_processor_mode(true):
		failures.append("_can_use_low_processor_mode(true) must block while Toast is active")
	root.overlays._toast_label.visible = false
	root.audio._se_pending[0] = true
	if root._can_use_low_processor_mode(true):
		failures.append("_can_use_low_processor_mode(true) must block while delayed SE is pending")
	root.audio._se_pending[0] = false
	root._prefs.low_power_idle_throttle = prev_low_power_9

	# 10. MobileDataBootstrap completion while backgrounded defers reload until RESUMED.
	root._app_paused = true
	root._pending_bootstrap_reload = false
	root._on_mobile_data_bootstrap_completed(true)
	if not root._pending_bootstrap_reload:
		failures.append("_on_mobile_data_bootstrap_completed(true) while paused must defer reload")
	root._pending_bootstrap_reload = false
	root._app_paused = false

	# 11. MessageWindow bottom safe inset bubble_rect clampf never inverts min/max; multi-frame cursor ticks at 8 Hz.
	root.message.set_bottom_safe_inset(64.0)
	var long_lines: Array[String] = []
	for _l in range(25):
		long_lines.append("测试长对话自动换高一行内容")
	root.message.open("\n".join(long_lines))
	var tall_rect: Rect2 = root.message.bubble_rect()
	if tall_rect.position.y < 45.9 or tall_rect.end.y > MessageWindow.BUBBLE_BOTTOM - 64.0 + 0.1:
		failures.append("MessageWindow bubble_rect under bottom safe inset must stay within [46, bottom] (got %s)" % str(tall_rect))
	root.message.close()
	root.message.set_bottom_safe_inset(0.0)

	var mf_assets := AssetDB.new(AssetDB.fallback_root())
	var mf_img := Image.create(16, 96, false, Image.FORMAT_RGBA8) # 6 frames -> cursor_frame_count == 6
	var mf_tex := ImageTexture.create_from_image(mf_img)
	mf_assets._cache[mf_assets._tex_cache_key(MessageWindow.CURSOR_TEXTURE)] = mf_tex
	var mf_msg := MessageWindow.new(mf_assets)
	add_child(mf_msg)
	mf_msg.open("cursor hz")
	mf_msg.confirm()
	mf_msg._cursor_time = 0.0
	mf_msg._last_blink_phase = 0
	var phase_changes := 0
	for _s in range(8):
		mf_msg._process(0.0625) # 8 * 0.0625 = 0.5s; at 8 Hz -> phases 1,2,3,4
		if mf_msg._last_blink_phase == phase_changes + 1:
			phase_changes += 1
	if phase_changes != 4:
		failures.append("multi-frame MessageWindow cursor must advance at 8 Hz (got %d phases in 0.5s)" % phase_changes)
	mf_msg.close()
	remove_child(mf_msg)
	mf_msg.queue_free()

	# 12. PictureStage.clear_sysgraphic_cache empties PictureShapes cache.
	var spec := PictureShapes.parse_sysgraphic("<SQUARE>")
	var sq_tex: Texture2D = root.stage._shapes.sysgraphic_texture(spec, 32, 32)
	if sq_tex == null or root.stage._shapes._sysgraphic_cache.is_empty():
		failures.append("sysgraphic_texture must populate _sysgraphic_cache")
	root.stage.clear_sysgraphic_cache()
	if not root.stage._shapes._sysgraphic_cache.is_empty() or not root.stage._shapes._sysgraphic_lru.is_empty():
		failures.append("clear_sysgraphic_cache must empty _sysgraphic_cache and _sysgraphic_lru")

	# 13. ReseedRngOnLoad stays false in headless mode, and SetReseedRngOnLoad(true) survives Rebuild().
	if DisplayServer.get_name() == "headless":
		if bool(root.session.ReseedRngOnLoad):
			failures.append("headless mode must keep session.ReseedRngOnLoad=false")
	root.session.SetReseedRngOnLoad(true)
	if not bool(root.session.ReseedRngOnLoad):
		failures.append("SetReseedRngOnLoad(true) must enable ReseedRngOnLoad on active session")
	if not root.session.Rebuild():
		failures.append("session.Rebuild() must succeed during ReseedRngOnLoad persistence test")
	elif not bool(root.session.ReseedRngOnLoad):
		failures.append("ReseedRngOnLoad=true must persist across session.Rebuild()")
	root.session.SetReseedRngOnLoad(false)
	if bool(root.session.ReseedRngOnLoad):
		failures.append("SetReseedRngOnLoad(false) must restore ReseedRngOnLoad=false")

	# 14. Transition freeze guard: parallel-only IsForegroundBusy()==false clears immediately,
	# and foreground-busy unpaired op161 clears once MAX_TRANSITION_FREEZE_FRAMES elapses.
	var probe_vm := MockTransitionVmProbe.new()
	probe_vm.running = true
	probe_vm.foreground_busy = false
	root._vm_transition_probe_override = probe_vm
	root._transition_frames = 0
	root._transition_freeze_frames = 0
	root._transition_freeze_active = true
	root._transition_freeze_rect.visible = true
	root._tick_transition()
	if root._transition_freeze_active or root._transition_freeze_rect.visible:
		failures.append("parallel-only VM (IsRunning=true, IsForegroundBusy=false) must clear freeze overlay")

	probe_vm.foreground_busy = true
	root._transition_frames = 0
	root._transition_freeze_frames = 0
	root._transition_freeze_active = true
	root._transition_freeze_rect.visible = true
	for _tf in range(root.MAX_TRANSITION_FREEZE_FRAMES - 1):
		root._tick_transition()
	if not root._transition_freeze_active:
		failures.append("foreground-busy freeze overlay must stay active before MAX_TRANSITION_FREEZE_FRAMES")
	root._tick_transition()
	if root._transition_freeze_active or root._transition_freeze_rect.visible or root._transition_freeze_frames != 0:
		failures.append("reaching MAX_TRANSITION_FREEZE_FRAMES must force clear freeze overlay")
	root._vm_transition_probe_override = null
	probe_vm.free()

	# 15. iOS fault modal hides close button and keeps modal un-hidable on fault_modal_closed.
	root.set_ios_override(1)
	root.report_fault("ios_fault_guard_test")
	if root.overlays == null or not root.overlays.fault_modal_visible():
		failures.append("iOS fault modal must be visible after report_fault")
	elif root.overlays._fault_close_button == null or root.overlays._fault_close_button.visible or not root.overlays._fault_close_button.disabled:
		failures.append("iOS fault modal must hide and disable close/hide button")
	if root.overlays != null:
		root.overlays.fault_modal_closed.emit()
		if not root.overlays.fault_modal_visible():
			failures.append("iOS fault modal must remain visible if fault_modal_closed fires while faulted")
	root.restart_after_fault()
	root.set_ios_override(0)

	# 15b. close_non_fault_modals while transfer is open clears _active_import_batch_id via save_transfer_closed.
	if root.overlays != null:
		root._active_import_batch_id = "batch_stuck_test"
		root.overlays.open_save_transfer(root.session.SaveDirectory, root.session)
		root.overlays.close_non_fault_modals()
		if not root._active_import_batch_id.is_empty():
			failures.append("close_non_fault_modals must clear GameRoot._active_import_batch_id via save_transfer_closed")

	# 16. AudioManager OS interruption before pause_for_background preserves resumable BGM/BGS state.
	var bg_mixer := AudioManager.new(mf_assets)
	add_child(bg_mixer)
	if not bg_mixer.play(AudioManager.CHANNEL_BGM, "Sound/stub.wav", 80, 0, 100, 0):
		failures.append("AudioManager must start stub BGM before OS interruption check")
	var bgm_p := bg_mixer.player_for(AudioManager.CHANNEL_BGM)
	bgm_p.stop() # Simulate OS audio session interruption prior to APPLICATION_PAUSED.
	bg_mixer.pause_for_background()
	if not bg_mixer._paused_playing[AudioManager.CHANNEL_BGM]:
		failures.append("pause_for_background must keep active track resumable when OS stopped player before pause")
	bg_mixer.resume_from_background()
	if not bgm_p.playing or bgm_p.stream_paused:
		failures.append("resume_from_background must restart BGM stopped by OS audio interruption")
	bg_mixer.stop(AudioManager.CHANNEL_BGM, 0)
	bg_mixer.pause_for_background()
	if bg_mixer._paused_playing[AudioManager.CHANNEL_BGM]:
		failures.append("explicitly stopped BGM must remain stopped across pause_for_background")
	bg_mixer.resume_from_background()
	if bgm_p.playing:
		failures.append("explicitly stopped BGM must not resume on foreground")
	remove_child(bg_mixer)
	bg_mixer.queue_free()

	# 17. Real VmController exposes IsForegroundBusy/TrimManagedMemory, and background pause / OS memory warning route through _trim_managed_memory.
	if root.vm == null or not root.vm.has_method("IsForegroundBusy") or not root.vm.has_method("TrimManagedMemory"):
		failures.append("real root.vm must expose both IsForegroundBusy() and TrimManagedMemory()")
	var trim_probe := MockVmTrimProbe.new()
	root._vm_trim_probe_override = trim_probe
	root._notification(Node.NOTIFICATION_APPLICATION_PAUSED)
	root._notification(Node.NOTIFICATION_OS_MEMORY_WARNING)
	root._vm_trim_probe_override = null
	root._notification(Node.NOTIFICATION_APPLICATION_RESUMED)
	if trim_probe.calls != [false, true]:
		failures.append("APPLICATION_PAUSED / OS_MEMORY_WARNING must invoke TrimManagedMemory(false) then TrimManagedMemory(true) (got %s)" % str(trim_probe.calls))
	# 17b. iOS APPLICATION_PAUSED triggers aggressive GC trim (true).
	trim_probe.calls.clear()
	root._vm_trim_probe_override = trim_probe
	root.set_ios_override(1)
	root._notification(Node.NOTIFICATION_APPLICATION_PAUSED)
	root._vm_trim_probe_override = null
	root._notification(Node.NOTIFICATION_APPLICATION_RESUMED)
	root.set_ios_override(0)
	if trim_probe.calls != [true]:
		failures.append("iOS APPLICATION_PAUSED must invoke TrimManagedMemory(true) (got %s)" % str(trim_probe.calls))
	trim_probe.free()

	# 18. Background survival snapshot (bg_resume.json), SaveTransferArchive exclusion, title banner, and idle FPS throttle.
	var bg_path: String = str(root.session.BgResumePath())
	var quick_path: String = str(root.session.QuickSavePath())
	if FileAccess.file_exists(quick_path):
		DirAccess.remove_absolute(quick_path)
	root.session.ClearBgResume()
	if root.session.HasBgResume():
		failures.append("ClearBgResume must remove existing bg_resume.json")
	# While on title screen, APPLICATION_PAUSED must not write bg_resume.json.
	root._notification(Node.NOTIFICATION_APPLICATION_PAUSED)
	root._notification(Node.NOTIFICATION_APPLICATION_RESUMED)
	if root.session.HasBgResume():
		failures.append("APPLICATION_PAUSED on title screen must not create bg_resume.json")
	# Enter gameplay (map 1 bedroom), then pause to create bg_resume.json without polluting quicksave.json.
	root.session.QueueTeleport(0, 1, 5, 5, 0)
	for _bg_step in 6:
		root.advance_frame()
	if root.phase == "title":
		failures.append("QueueTeleport to map 1 must leave title phase for bg_resume test")
	else:
		root._notification(Node.NOTIFICATION_APPLICATION_PAUSED)
		root._notification(Node.NOTIFICATION_APPLICATION_RESUMED)
		if not root.session.HasBgResume() or not FileAccess.file_exists(bg_path):
			failures.append("APPLICATION_PAUSED during gameplay must write bg_resume.json")
		if FileAccess.file_exists(quick_path):
			failures.append("SaveBgResume must not pollute quicksave.json")
		if not root.session.HasNewerBgResume():
			failures.append("fresh bg_resume.json must report HasNewerBgResume() == true")
		var transfer_files := SaveTransferArchive.save_transfer_files(root.session.SaveDirectory)
		if transfer_files.has("bg_resume.json") or SaveTransferArchive.is_valid_save_archive_entry("bg_resume.json"):
			failures.append("SaveTransferArchive must exclude bg_resume.json from manual save export/validation")
		if not SaveTransferArchive.is_ignorable_save_archive_entry("bg_resume.json"):
			failures.append("SaveTransferArchive must ignore bg_resume.json inside manually zipped save directories")
		var single_bg_check := SaveTransferArchive.inspect_import_file(bg_path, root.session, "bg_resume.json")
		if bool(single_bg_check.get("ok", true)):
			failures.append("inspect_import_file must reject standalone bg_resume.json")
		# Simulate cold restart back to title screen while preserving bg_resume.json.
		root.phase = "title"
		root._refresh_bg_resume_banner_on_title()
		if root.overlays == null or not root.overlays.bg_resume_banner_visible():
			failures.append("title screen must display bg_resume banner when HasNewerBgResume() is true")
		else:
			var brect: Rect2 = root.overlays.bg_resume_banner_rect()
			if not root.overlays.consumes_touch_point(brect.get_center()):
				failures.append("PlayOverlays.consumes_touch_point must include bg_resume banner rect")
		root._on_bg_resume_continue_requested()
		if root.phase == "title":
			failures.append("clicking continue on bg_resume banner must load gameplay session")
		root.session.ClearBgResume()
		if root.session.HasBgResume() or FileAccess.file_exists(bg_path) or FileAccess.file_exists(bg_path + ".bak"):
			failures.append("ClearBgResume must remove both bg_resume.json and bg_resume.json.bak")

	# 19. Idle FPS throttle engages after 0.5s in static wait (dialogue/choice) and wakes immediately on input.
	var prev_low_power_19: bool = bool(root._prefs.low_power_idle_throttle)
	root._prefs.low_power_idle_throttle = true
	root.restart_title()
	root.vm.StopAll()
	root.stage.clear_pictures()
	root._window_focused = true
	root._app_paused = false
	root._idle_throttle_sec = 0.0
	root._idle_throttle_active = false
	if root.overlays != null:
		root.overlays.hide_bg_resume_banner()
		root.overlays._toast_label.visible = false
	# While typewriter is still revealing text, idle throttle must stay off.
	root.message.open("正在打字显示的对话内容", 0)
	if not root.message.finished:
		if root._step_idle_throttle(1.0, true):
			failures.append("idle throttle must not engage while message typewriter is still active")
		root.message.confirm()
	# Once dialogue text finished revealing, idle throttle engages after >0.5s.
	if root._step_idle_throttle(0.3, true):
		failures.append("idle throttle must not engage before 0.5s")
	if not root._step_idle_throttle(0.3, true) or not root.is_idle_throttled():
		failures.append("idle throttle must engage once continuous static idle exceeds 0.5s (can=%s low=%s)" % [
			str(root._can_idle_throttle(true)),
			str(root._can_use_low_processor_mode(true)),
		])
	var wake_ev := InputEventKey.new()
	wake_ev.keycode = KEY_DOWN
	wake_ev.pressed = true
	root._input(wake_ev)
	if root.is_idle_throttled() or root._idle_throttle_sec != 0.0:
		failures.append("any input event must immediately wake GameRoot from idle FPS throttle")
	root.message.close()
	root._prefs.low_power_idle_throttle = prev_low_power_19

	# 20. Redacted diagnostics export (Shift+F12, drawer action, path redaction, 5-file retention) and .bak/.tmp transfer exclusion.
	var win_sample := "C:" + "\\Users\\" + "player_win\\AppData\\Roaming\\save.json"
	var msys_sample := "/c/" + "Users/" + "player_msys/file.txt"
	var mac_sample := "/" + "Users/" + "player_mac/Library/Application Support/x"
	var lin_sample := "/" + "home/" + "player_lin/.local/share/x"
	var and_sample := "/data/user/0/com.lwsmf.remake/files/save_01.json"
	var ios_sample := "/var/mobile/Containers/Data/Application/12345678-ABCD-1234-ABCD-1234567890AB/Documents/save.json"
	var redacted: String = root.redact_diagnostic_text("\n".join([win_sample, msys_sample, mac_sample, lin_sample, and_sample, ios_sample]))
	for secret in ["player_win", "player_msys", "player_mac", "player_lin", "com.lwsmf.remake", "12345678-ABCD-1234-ABCD-1234567890AB"]:
		if redacted.contains(secret):
			failures.append("redact_diagnostic_text leaked sensitive token: %s" % secret)
	if not redacted.contains("<USER_DIR>/"):
		failures.append("redact_diagnostic_text must replace user paths with <USER_DIR>/")
	var diag_dir_abs := ProjectSettings.globalize_path("user://diagnostics")
	_remove_test_tree(diag_dir_abs)
	var shift_f12 := InputEventKey.new()
	shift_f12.keycode = KEY_F12
	shift_f12.shift_pressed = true
	shift_f12.pressed = true
	root._unhandled_input(shift_f12)
	if root.title_confirm_open():
		failures.append("Shift+F12 must export diagnostics without opening return-to-title confirm")
	var first_diag_path: String = str(root.diagnostics_path())
	if first_diag_path.is_empty() or not FileAccess.file_exists(first_diag_path):
		failures.append("Shift+F12 must write a diagnostic log under user://diagnostics/")
	else:
		var diag_body := FileAccess.get_file_as_string(first_diag_path)
		if not diag_body.contains("=== LWSMF Diagnostic Report ===") or not diag_body.contains("assetdb="):
			failures.append("exported diagnostic log missing expected structured fields")
	for _diag_i in range(6):
		root.export_diagnostics(false)
	var diag_dir := DirAccess.open(diag_dir_abs)
	var diag_files := 0
	if diag_dir != null:
		diag_dir.list_dir_begin()
		var d_entry := diag_dir.get_next()
		while d_entry != "":
			if not diag_dir.current_is_dir() and d_entry.begins_with("diag_") and d_entry.ends_with(".txt"):
				diag_files += 1
			d_entry = diag_dir.get_next()
		diag_dir.list_dir_end()
	if diag_files > 5 or diag_files < 1:
		failures.append("user://diagnostics/ retention must cap logs at 5 files (got %d)" % diag_files)
	root._on_drawer_action("export_diagnostics")
	if not SaveTransferArchive.is_ignorable_save_archive_entry("save_01.json.bak") or not SaveTransferArchive.is_ignorable_save_archive_entry("save_01.json.tmp"):
		failures.append("SaveTransferArchive must ignore .bak and .tmp files on archive inspection")
	if SaveTransferArchive.is_valid_save_archive_entry("save_01.json.bak") or SaveTransferArchive.is_valid_save_archive_entry("save_01.json.tmp"):
		failures.append("SaveTransferArchive must exclude .bak and .tmp from export allowlist")
	_remove_test_tree(diag_dir_abs)

	# 21. CG UI hide gesture: eligibility gate, visual-only hide (Bands 20..50 + HUD slot),
	# tail drag/release swallow, first tap/key restore without advancing dialogue, pause auto-restore.
	root.phase = "title"
	if root.set_ui_hidden_for_cg(true):
		failures.append("title phase must reject CG UI hide")
	root.phase = "map"
	root.vm.SetVar(340, 1)
	root.vm.SetVar(350, 0)
	if root.set_ui_hidden_for_cg(true):
		failures.append("battle command phase (V340=1, V350=0) must reject CG UI hide")
	root.vm.SetVar(340, 0)
	root.message.open("CG 场景测试台词", false)
	root.message.confirm()
	root.stage.draw_picture(6200, 0, "", "8:30", [0, 1, 1, 1, 255, 10, 10, 100], 0, 2)
	if not root.set_ui_hidden_for_cg(true):
		failures.append("in-game dialogue must allow CG UI hide")
	var msg_band: Control = root.stage.layer(PictureStage.LAYER_MESSAGE_FRAME)
	var hud_node: Control = root.stage.picture_node(6200)
	if not root.is_ui_hidden_for_cg() or not root.message.is_open() \
			or (msg_band != null and msg_band.visible) \
			or (hud_node != null and hud_node.visible):
		failures.append("CG UI hide must hide Bands 20..50 and HUD slot visually without closing MessageWindow")
	# Tail drag and finger release from the pinch must NOT restore UI.
	var tail_drag := InputEventScreenDrag.new()
	tail_drag.index = 0
	tail_drag.position = Vector2(420, 300)
	root._input(tail_drag)
	var tail_up := InputEventScreenTouch.new()
	tail_up.index = 0
	tail_up.position = Vector2(420, 300)
	tail_up.pressed = false
	root._input(tail_up)
	if not root.is_ui_hidden_for_cg():
		failures.append("tail ScreenDrag and ScreenTouch(pressed=false) must not prematurely restore CG UI")
	# Fresh tap restores UI immediately and arms guard without advancing/closing the dialogue.
	var restore_tap := InputEventScreenTouch.new()
	restore_tap.index = 0
	restore_tap.position = Vector2(512, 288)
	restore_tap.pressed = true
	root._input(restore_tap)
	if root.is_ui_hidden_for_cg() or not root.message.is_open() \
			or (msg_band != null and not msg_band.visible) \
			or (hud_node != null and not hud_node.visible) \
			or not root.modal_release_guard():
		failures.append("first fresh tap must restore CG UI cleanly and arm release guard without advancing dialogue")
	# Keyboard restore records wait key so held_mask stays masked until release.
	root.set_ui_hidden_for_cg(true)
	var key_restore := InputEventKey.new()
	key_restore.keycode = KEY_UP
	key_restore.pressed = true
	root._input(key_restore)
	if root.is_ui_hidden_for_cg() or root._cg_restore_wait_key != KEY_UP:
		failures.append("keyboard press must restore CG UI and record _cg_restore_wait_key")
	var key_rel := InputEventKey.new()
	key_rel.keycode = KEY_UP
	key_rel.pressed = false
	root._input(key_rel)
	if root._cg_restore_wait_key != KEY_NONE:
		failures.append("releasing restore key must clear _cg_restore_wait_key")
	# Back request restores CG UI before opening modals.
	root.set_ui_hidden_for_cg(true)
	if root.handle_back_request() != "cg_ui_restored" or root.is_ui_hidden_for_cg():
		failures.append("handle_back_request while CG UI hidden must restore UI first")
	root.stage.draw_picture(6200, 2, "", "", [0], 0, 0)
	root.message.close()

	# 22. Anti-lockout Mod escape hatches (mobile title drawer tab, PC script Mod startup toast,
	# cold-start Shift SafeBoot, VmController.FileExists game_data mapping, and long-name Mod row layout).
	var esc_mods_dir := test_abs.path_join("esc_mods")
	DirAccess.make_dir_recursive_absolute(esc_mods_dir)
	var esc_zip := esc_mods_dir.path_join("Long_Mod_Name_1_7_1_With_Hotfix_Pack.zip")
	var zp_esc := ZIPPacker.new()
	if zp_esc.open(esc_zip) == OK:
		zp_esc.start_file("LongMod/Data/BasicData/Game.dat")
		zp_esc.write_file(PackedByteArray([0, 1, 2, 3]))
		zp_esc.close_file()
		zp_esc.start_file("LongMod/Data/MapData/Map998.mps")
		zp_esc.write_file(PackedByteArray([0, 1, 2, 3]))
		zp_esc.close_file()
		zp_esc.close()

	# Vanilla (no mounted mods): title screen without open choice hides mobile drawer tab.
	root.phase = "title"
	root.choice.close()
	root.mod_vfs = null
	if root._compute_drawer_tab_context(false) != "hidden":
		failures.append("vanilla title without choice must keep drawer_tab_ctx='hidden'")

	# Mounted Mod during title dialog (choice closed): mobile drawer tab must stay 'title'.
	var esc_bridge = ModVfsBridge.new()
	if esc_bridge.MountFromModsDir(esc_mods_dir, false) and esc_bridge.MountedModCount == 1:
		root.mod_vfs = esc_bridge
		if root._compute_drawer_tab_context(false) != "title":
			failures.append("mounted Mod on title dialog (choice closed) must keep drawer_tab_ctx='title'")
		_test_transfer_mod_manager(root, esc_mods_dir, failures)
		# PC script Mod startup toast surfaces Shift+F8 hint without blocking.
		root._script_mod_hint_toast_shown = false
		root._safe_boot_triggered = false
		root._maybe_show_script_mod_hint_toast()
		if not root.overlays.is_toast_active() or not root.overlays._toast_label.text.contains("Shift+"):
			failures.append("script Mod title startup must display Shift+F8 management toast (active=%s text=%s)" % [
				str(root.overlays.is_toast_active()),
				root.overlays._toast_label.text if root.overlays._toast_label != null else "",
			])
		# Mod Manager card with long underscore name keeps delete button visible inside the list card.
		root.overlays.open_mod_manager(esc_mods_dir, esc_bridge, false)
		if not root.overlays.mod_manager_open():
			failures.append("open_mod_manager must open during title escape check")
		root.overlays.close_mod_manager()
		esc_bridge.Close()
		root.mod_vfs = null
	else:
		failures.append("failed to mount escape-hatch test Mod")

	# Cold-start forced SafeBoot (Shift override) skips mounting enabled Mods cleanly.
	var prev_mods_env := OS.get_environment("LWSMF_MODS_DIR")
	OS.set_environment("LWSMF_MODS_DIR", esc_mods_dir)
	root._force_safe_boot_override = 1
	root._init_mod_vfs()
	if root.mod_vfs != null or not root._safe_boot_triggered or not root._safe_boot_manual:
		failures.append("forced SafeBoot (Shift) must skip mounting Mods and latch _safe_boot_triggered/_safe_boot_manual")
	root._force_safe_boot_override = -1
	OS.set_environment("LWSMF_MODS_DIR", prev_mods_env)

	# VmController.FileExists resolves loaded game_data/*.json logical vanilla paths without false positives.
	if not root.vm.FileExists("Data/BasicData/Game.dat") \
			or not root.vm.FileExists("Data/BasicData/CommonEvent.dat") \
			or not root.vm.FileExists("Data/BasicData/DataBase.dat") \
			or not root.vm.FileExists("Data/MapData/TitleMap.mps"):
		failures.append("VmController.FileExists must return true for loaded game_data vanilla paths")
	if root.vm.FileExists("Data/MapData/DefinitelyAbsentMap999.mps") \
			or root.vm.FileExists("Data/Kitsune/DefinitelyAbsentMarker.png"):
		failures.append("VmController.FileExists must return false for absent map/marker paths")

	# 23. A2 (lazy-only foreground resume), A3 (CrashFlightRecorder ring buffer, unclean exit snapshot,
	#     path redaction & Shift+F12 diagnostics merge), and A5 (speaker icon zero-fallthrough click,
	#     3-track 0..10 mixer persistence, read-only retail 7-level display, and Esc release guard).
	# 23a. P2-1: NOTIFICATION_APPLICATION_RESUMED / FOCUS_IN must NOT eagerly restore trimmed hidden textures.
	root.phase = "bedroom"
	root.stage.clear_pictures()
	root.stage.draw_picture(550, 0, "Picture/speaker.png", "", [0, 1, 1, 1, 0, 100, 100, 100], 0, 0)
	var trimmed_before_resume: int = root.stage.trim_hidden_textures_for_background()
	if trimmed_before_resume < 1:
		failures.append("setup: hidden raster slot 550 must trim before resume test")
	else:
		root._notification(Node.NOTIFICATION_APPLICATION_RESUMED)
		root._notification(Node.NOTIFICATION_APPLICATION_FOCUS_IN)
		if root.stage.trimmed_texture_count() < 1:
			failures.append("APPLICATION_RESUMED / FOCUS_IN must keep hidden trimmed textures lazy until rendered visible")
	root.stage.draw_picture(550, 2, "", "", [0], 0, 0)

	# 23b. A3: CrashFlightRecorder unclean-exit detection, 32-entry ring cap, <=8 KiB size cap, redaction & diagnostics.
	var flight_dir := test_abs.path_join("flight_test")
	DirAccess.make_dir_recursive_absolute(flight_dir)
	var f_log := flight_dir.path_join("flight_recorder.log")
	var f_crash := flight_dir.path_join("last_crash_flight.log")
	var rec_prev := _CrashFlightRecorder.new(f_log, f_crash)
	rec_prev.begin_session(true)
	rec_prev.record("BOOT_COMPLETE", "C:\\Users\\secret_user\\game\\boot", root.assets, true)
	rec_prev.record("MAP_CHANGE", "map=1005 pos=6,0", root.assets, true)
	# Intentionally omit record_clean_exit() to simulate abrupt crash / OOM kill.
	var rec_next := _CrashFlightRecorder.new(f_log, f_crash)
	var detected_unclean := rec_next.begin_session(true)
	if not detected_unclean or not rec_next.had_unclean_last_exit or not FileAccess.file_exists(f_crash):
		failures.append("CrashFlightRecorder must detect missing CLEAN_EXIT and snapshot last_crash_flight.log")
	if rec_next.last_unclean_exit_log().contains("secret_user") or not rec_next.last_unclean_exit_log().contains("<USER_DIR>/"):
		failures.append("CrashFlightRecorder must redact host user paths before persisting")
	for fi in range(40):
		rec_next.record("MAP_CHANGE", "step=%d detail=%s" % [fi, "x".repeat(120)], root.assets, fi == 39)
	if rec_next.entry_count() != _CrashFlightRecorder.MAX_ENTRIES:
		failures.append("CrashFlightRecorder ring buffer must stay capped at %d entries (got %d)" % [_CrashFlightRecorder.MAX_ENTRIES, rec_next.entry_count()])
	var f_bytes := FileAccess.get_file_as_bytes(f_log)
	if f_bytes.is_empty() or f_bytes.size() > _CrashFlightRecorder.MAX_FILE_BYTES:
		failures.append("flight_recorder.log must be non-empty and <= 8192 bytes (got %d)" % f_bytes.size())
	var prev_recorder: _CrashFlightRecorder = root.flight_recorder
	root.flight_recorder = rec_next
	var diag_with_flight: String = str(root.build_diagnostics_report())
	if not diag_with_flight.contains("[FlightRecorder]") or not diag_with_flight.contains("[LastUncleanExit]") or diag_with_flight.contains("secret_user"):
		failures.append("build_diagnostics_report must include redacted [FlightRecorder] and [LastUncleanExit] sections")
	if not diag_with_flight.contains("max_supported_hz=") or not diag_with_flight.contains("screen_hz=") or not diag_with_flight.contains("supported_hz=["):
		failures.append("build_diagnostics_report must include max_supported_hz, screen_hz, and supported_hz refresh diagnostics")
	rec_next.record_clean_exit(root.assets)
	var rec_clean := _CrashFlightRecorder.new(f_log, f_crash)
	if rec_clean.begin_session(true):
		failures.append("CrashFlightRecorder must not flag had_unclean_last_exit after CLEAN_EXIT")
	root.flight_recorder = prev_recorder

	# 23c. A5: Speaker icon click interception (slot 118), zero fall-through, 0..10 mixer + persistence + VM isolation.
	root.phase = "bedroom"
	root.set_ui_hidden_for_cg(false)
	root._modal_release_guard = false
	root.stage.clear_pictures()
	root.stage.draw_picture(118, 0, "Picture/speaker.png", "", [0, 1, 1, 1, 255, 4, 53, 100], 0, 0)
	root.stage.draw_picture(119, 0, "", "\\f[8]■\n■\n■", [0, 1, 1, 1, 255, 30, 53, 100], 0, 2)
	var sp_rect: Rect2 = root.speaker_icon_hit_rect()
	if sp_rect.size.x <= 0.0 or sp_rect.size.y <= 0.0 or sp_rect.end.x > 40.0:
		failures.append("speaker_icon_hit_rect must cover visible slot 118 and stay left of policy.png x=40 (got %s)" % str(sp_rect))
	var sys100_before: int = root.vm.GetSys(100)
	var v357_before: int = root.vm.GetVar(357)
	var sp_click := InputEventMouseButton.new()
	sp_click.button_index = MOUSE_BUTTON_LEFT
	sp_click.pressed = true
	sp_click.position = sp_rect.get_center()
	root._input(sp_click)
	if not root.audio_settings_open() or not root.overlays.is_modal_open() or not root.modal_release_guard():
		failures.append("clicking speaker icon must open Audio Settings modal and arm modal_release_guard")
	if root.router.pointer_pressed or root.router.click_latched():
		failures.append("clicking speaker icon must not leak pointer_pressed or click_latch to underlying VM")
	root.overlays.set_audio_track_level(0, 6)
	root.overlays.set_audio_track_level(1, 4)
	root.overlays.set_audio_track_level(2, 8)
	root.overlays.toggle_audio_mute()
	var live_mix: Dictionary = root.audio.user_mix()
	if int(live_mix.get("bgm", -1)) != 6 or int(live_mix.get("bgs", -1)) != 4 or int(live_mix.get("se", -1)) != 8 or not bool(live_mix.get("muted", false)):
		failures.append("Audio Settings modal changes must propagate immediately to AudioManager.user_mix() (got %s)" % str(live_mix))
	if root.vm.GetSys(100) != sys100_before or root.vm.GetVar(357) != v357_before:
		failures.append("3-track user mixer must never mutate retail Sys[100] or Var[357]")
	# Interactive 7-level master volume control updates Sys[100..102], Var[357], audio output, and speaker meter slot 119.
	root.overlays.set_audio_master_step(2)
	if root.vm.GetSys(100) != 40 or root.vm.GetSys(101) != 40 or root.vm.GetSys(102) != 40 or root.vm.GetVar(357) != 40:
		failures.append("setting master volume step 2 must sync Sys[100..102] and Var[357] to 40 (got sys100=%d v357=%d)" % [root.vm.GetSys(100), root.vm.GetVar(357)])
	if not root.stage.picture_text(119).contains("□\n■"):
		failures.append("setting master volume step 2 (40%) must update slot 119 meter squares (got %s)" % root.stage.picture_text(119))
	root.overlays.set_audio_master_step(0)
	if root.vm.GetSys(100) != 1 or root.vm.GetVar(357) != 1:
		failures.append("setting master volume step 0 must sync Sys[100] and Var[357] to 1 (mute)")
	if root.stage.picture_text(119).contains("■") or root.stage.picture_text(119).contains("□"):
		failures.append("setting master volume step 0 must clear slot 119 meter squares")
	root.overlays.set_audio_master_step(5)
	if root.vm.GetSys(100) != 100 or root.vm.GetVar(357) != 100 or not root.stage.picture_text(119).contains("■\n■\n■"):
		failures.append("setting master volume step 5 must restore 100% and 3 solid squares on slot 119")
	# Config persistence round-trip in isolated temp cfg.
	var audio_cfg_path := test_abs.path_join("display_audio_test.cfg")
	root._prefs.save_display_settings(root.assets, audio_cfg_path, true)
	var prefs_reload := DisplayAndHotkeyPrefs.new()
	var probe_audio := AudioManager.new(mf_assets)
	prefs_reload.load_display_settings(root, root.assets, probe_audio, audio_cfg_path, true)
	var reloaded_mix := probe_audio.user_mix()
	if int(reloaded_mix.get("bgm", -1)) != 6 or int(reloaded_mix.get("bgs", -1)) != 4 or int(reloaded_mix.get("se", -1)) != 8 or not bool(reloaded_mix.get("muted", false)):
		failures.append("DisplayAndHotkeyPrefs must persist and restore audio_*_level and audio_muted across restart (got %s)" % str(reloaded_mix))
	probe_audio.free()
	root.overlays.reset_audio_mix_defaults()
	var reset_mix: Dictionary = root.audio.user_mix()
	if int(reset_mix.get("bgm", -1)) != 10 or int(reset_mix.get("bgs", -1)) != 10 or int(reset_mix.get("se", -1)) != 10 or bool(reset_mix.get("muted", true)):
		failures.append("reset_audio_mix_defaults must restore [10,10,10] and muted=false")
	# Esc closes Audio Settings and keeps modal_release_guard armed.
	var esc_audio := InputEventKey.new()
	esc_audio.keycode = KEY_ESCAPE
	esc_audio.pressed = true
	root._unhandled_input(esc_audio)
	if root.audio_settings_open() or not root.modal_release_guard():
		failures.append("Esc must close Audio Settings modal and arm modal_release_guard")
	root.stage.clear_pictures()

	# 24. B2 (Player Auto-Read: dynamic 3-speed pause formula, typewriter protection, AUTO pill badge,
	#     Shift+A hotkey, speed persistence, and auto-stop on choice / screen click / cancel / app pause)
	#     and B3 (Joypad Y/X/Start/Back/B modal integration & CG hide restore).
	root.phase = "bedroom"
	root._modal_release_guard = false
	root.auto_advance = false
	root.set_ui_hidden_for_cg(false)
	if not is_equal_approx(root.auto_read_pause_seconds(20, 0), 1.15) \
			or not is_equal_approx(root.auto_read_pause_seconds(200, 0), 2.6) \
			or not is_equal_approx(root.auto_read_pause_seconds(20, 1), 0.75) \
			or not is_equal_approx(root.auto_read_pause_seconds(200, 1), 1.8) \
			or not is_equal_approx(root.auto_read_pause_seconds(20, 2), 0.42) \
			or not is_equal_approx(root.auto_read_pause_seconds(200, 2), 1.1):
		failures.append("auto_read_pause_seconds must match Slow/Med/Fast formulas and caps")

	# Shift+A enables user_auto_read_enabled without mutating test auto_advance, and shows AUTO badge.
	var shift_a_ev := InputEventKey.new()
	shift_a_ev.keycode = KEY_A
	shift_a_ev.shift_pressed = true
	shift_a_ev.pressed = true
	root._unhandled_input(shift_a_ev)
	if not root.user_auto_read_enabled or root.auto_advance or not root.overlays.auto_read_badge_visible():
		failures.append("Shift+A must enable user_auto_read_enabled, keep auto_advance=false, and show AUTO badge")

	# Auto-Read must NOT skip typewriter while message.finished == false.
	root.auto_read_speed = 2 # Fast: 0.18 + 0.012 * 10 = 0.30s
	root._on_message("0123456789", -1)
	root.message.revealed = 3.0
	root.message.finished = false
	if root.step_user_auto_read(2.0) or not root.message.is_open():
		failures.append("Auto-Read must never skip typewriter reveal before message.finished")

	# Once finished, Auto-Read waits for the dynamic pause duration and then confirms cleanly.
	root.message.revealed = 10.0
	root.message.finished = true
	if root.step_user_auto_read(0.20) or not root.message.is_open():
		failures.append("Auto-Read must wait full dynamic pause (0.30s) before advancing")
	if not root.step_user_auto_read(0.15) or root.message.is_open():
		failures.append("Auto-Read must confirm and close finished message once dynamic pause elapses")

	# CG UI hide must sync-hide AUTO badge and pause auto-read until restored.
	root._on_message("Hello", -1)
	root.message.finished = true
	root.set_ui_hidden_for_cg(true)
	if root.overlays.auto_read_badge_visible() or root.step_user_auto_read(5.0) or not root.message.is_open():
		failures.append("CG UI hide must hide AUTO badge and pause Auto-Read timer")
	root.set_ui_hidden_for_cg(false)
	if not root.overlays.auto_read_badge_visible():
		failures.append("Restoring CG UI must restore AUTO badge while Auto-Read is active")

	# Choice arrival pauses Auto-Read without disabling it so it resumes after returning to dialogue.
	root._on_choices(["Option 1", "Option 2"], 0)
	if not root.user_auto_read_enabled or root.step_user_auto_read(5.0):
		failures.append("Opening choices must keep Auto-Read enabled while pausing auto-advance")
	root.choice.close()
	root.message.close()

	# Manual screen click / dialogue advance keeps Auto-Read enabled and resets current line timer.
	root._on_message("0123456789", -1)
	root.message.finished = true
	root.step_user_auto_read(0.15)
	var click_keep := InputEventMouseButton.new()
	click_keep.button_index = MOUSE_BUTTON_LEFT
	click_keep.pressed = true
	click_keep.position = Vector2(512, 300)
	root._input(click_keep)
	if not root.user_auto_read_enabled or not root.overlays.auto_read_badge_visible():
		failures.append("Manual screen click must keep Auto-Read enabled and AUTO badge visible")
	root._on_action()
	if not root.user_auto_read_enabled or root._auto_read_timer != 0.0:
		failures.append("Manual dialogue advance must preserve Auto-Read and reset _auto_read_timer")
	root.message.close()

	# Shift+S cycles Auto-Read speed anytime; left-clicking/tapping AUTO badge cycles speed without fall-through; right-click disables Auto.
	root.auto_read_speed = 1
	var shift_s_ev := InputEventKey.new()
	shift_s_ev.keycode = KEY_S
	shift_s_ev.shift_pressed = true
	shift_s_ev.pressed = true
	root._unhandled_input(shift_s_ev)
	if root.auto_read_speed != 2 or not root.overlays.auto_read_badge_text().contains("快"):
		failures.append("Shift+S must cycle auto_read_speed (1 -> 2) and refresh AUTO badge (got speed=%d text=%s)" % [root.auto_read_speed, root.overlays.auto_read_badge_text()])
	var badge_rect: Rect2 = root.overlays.auto_read_badge_rect()
	if badge_rect.size.x <= 0.0 or not root.overlays.consumes_touch_point(badge_rect.get_center()):
		failures.append("AUTO badge must have valid rect and be registered in consumes_touch_point")
	var badge_tap := InputEventScreenTouch.new()
	badge_tap.index = 0
	badge_tap.pressed = true
	badge_tap.position = badge_rect.get_center()
	root.overlays._input(badge_tap)
	if root.auto_read_speed != 0 or not root.overlays.auto_read_badge_text().contains("慢"):
		failures.append("Tapping AUTO badge must cycle speed (2 -> 0) and refresh badge text")
	var badge_rclick := InputEventMouseButton.new()
	badge_rclick.button_index = MOUSE_BUTTON_RIGHT
	badge_rclick.pressed = true
	badge_rclick.position = badge_rect.get_center()
	root.overlays._input(badge_rclick)
	if root.user_auto_read_enabled or root.overlays.auto_read_badge_visible():
		failures.append("Right-clicking AUTO badge must disable Auto-Read and hide badge")

	# PC shortcuts: Shift+H and middle-click hide UI for CG; Ctrl+M toggles mute; drawer includes hide-UI and experimental gamepad labels.
	root._modal_release_guard = false
	var shift_h := InputEventKey.new()
	shift_h.keycode = KEY_H
	shift_h.shift_pressed = true
	shift_h.pressed = true
	root._unhandled_input(shift_h)
	if not root.is_ui_hidden_for_cg():
		failures.append("Shift+H must toggle clean CG UI hide")
	root.set_ui_hidden_for_cg(false)
	var mid_click := InputEventMouseButton.new()
	mid_click.button_index = MOUSE_BUTTON_MIDDLE
	mid_click.pressed = true
	mid_click.position = Vector2(512, 288)
	root._input(mid_click)
	if not root.is_ui_hidden_for_cg():
		failures.append("Middle mouse click must toggle clean CG UI hide")
	root.set_ui_hidden_for_cg(false)
	root._on_drawer_action("hide_ui_cg")
	if not root.is_ui_hidden_for_cg():
		failures.append("Drawer hide_ui_cg action must hide UI for CG")
	root.set_ui_hidden_for_cg(false)
	var was_muted: bool = bool(root._prefs.audio_muted)
	var ctrl_m := InputEventKey.new()
	ctrl_m.keycode = KEY_M
	ctrl_m.ctrl_pressed = true
	ctrl_m.pressed = true
	root._unhandled_input(ctrl_m)
	if bool(root._prefs.audio_muted) == was_muted:
		failures.append("Ctrl+M must toggle user audio mute")
	root._unhandled_input(ctrl_m)
	root.open_settings("controls")
	if root.overlays._settings_gamepad_toggle_btn == null or not root.overlays._settings_gamepad_toggle_btn.text.contains("试验性"):
		failures.append("SystemSettingsModal controls tab gamepad section must be labeled as experimental (试验性)")
	root.close_settings()

	# Auto-read speed persistence via DisplayAndHotkeyPrefs.
	root.auto_read_speed = 0
	var ar_cfg_path := test_abs.path_join("display_autoread_test.cfg")
	root._prefs.save_display_settings(root.assets, ar_cfg_path, true)
	var ar_prefs := DisplayAndHotkeyPrefs.new()
	ar_prefs.load_display_settings(root, root.assets, null, ar_cfg_path, true)
	if ar_prefs.auto_read_speed != 0:
		failures.append("DisplayAndHotkeyPrefs must persist and restore auto_read_speed (got %d)" % ar_prefs.auto_read_speed)
	root.auto_read_speed = 1

	# B3 Joypad integration in GameRoot: Y/Start/Back/X/B modal isolation and CG restore.
	root._modal_release_guard = false
	root.router.modal_open_hint = false
	var jb_y := InputEventJoypadButton.new()
	jb_y.button_index = JOY_BUTTON_Y
	jb_y.pressed = true
	root.router.handle_event(jb_y)
	if not root.backlog_open():
		failures.append("JOY_BUTTON_Y must open Backlog modal")
	root.router.modal_open_hint = root._modal_window_open()
	var jb_b := InputEventJoypadButton.new()
	jb_b.button_index = JOY_BUTTON_B
	jb_b.pressed = true
	root.router.handle_event(jb_b)
	if root.backlog_open() or not root.modal_release_guard():
		failures.append("JOY_BUTTON_B must close open Backlog modal and arm modal_release_guard")
	root._modal_release_guard = false
	root.router.modal_open_hint = false
	var jb_start := InputEventJoypadButton.new()
	jb_start.button_index = JOY_BUTTON_START
	jb_start.pressed = true
	root.router.handle_event(jb_start)
	if not root.overlays.drawer_open():
		failures.append("JOY_BUTTON_START must open Quick Drawer")
	root.router.handle_event(jb_start)
	if root.overlays.drawer_open():
		failures.append("JOY_BUTTON_START again must close Quick Drawer")
	root._modal_release_guard = false
	var jb_back := InputEventJoypadButton.new()
	jb_back.button_index = JOY_BUTTON_BACK
	jb_back.pressed = true
	root.router.handle_event(jb_back)
	if not root.audio_settings_open():
		failures.append("JOY_BUTTON_BACK must open Audio Settings modal")
	root.router.handle_event(jb_back)
	if root.audio_settings_open():
		failures.append("JOY_BUTTON_BACK again must close Audio Settings modal")
	root._modal_release_guard = false
	var jb_x := InputEventJoypadButton.new()
	jb_x.button_index = JOY_BUTTON_X
	jb_x.pressed = true
	root.router.handle_event(jb_x)
	if not root.is_ui_hidden_for_cg():
		failures.append("JOY_BUTTON_X must hide UI for CG viewing")
	var jb_a := InputEventJoypadButton.new()
	jb_a.button_index = JOY_BUTTON_A
	jb_a.pressed = true
	root._input(jb_a)
	if root.is_ui_hidden_for_cg() or not root.modal_release_guard():
		failures.append("Pressing any joypad button while CG UI hidden must restore UI and arm release guard")
	jb_a.pressed = false
	root._input(jb_a)
	root._modal_release_guard = false

	# 25. Gamepad Deep Upgrade (G1–G6): Android Go-Back 100ms dedup, modal DEVICE_ID_EMULATION cursor zero-loop,
	#     [gamepad] prefs persistence, L3 mute, mobile 1.5s disconnect touch grace, and 2.2s non-intrusive Toast.
	# 25a. Physical joypad cancel + NOTIFICATION_WM_GO_BACK_REQUEST within 100ms deduplicates cleanly.
	root.phase = "bedroom"
	root._modal_release_guard = false
	root.set_ui_hidden_for_cg(false)
	root.set_gamepad_swap_confirm_cancel(false, false)
	root.open_backlog()
	root.router.modal_open_hint = root._modal_window_open()
	root.router.clock_msec_override = 5000
	var dedup_b := InputEventJoypadButton.new()
	dedup_b.device = 0
	dedup_b.button_index = JOY_BUTTON_B
	dedup_b.pressed = true
	root._input(dedup_b)
	root.router.handle_event(dedup_b)
	if root.backlog_open():
		failures.append("JOY_BUTTON_B must close open Backlog modal before Go-Back dedup check")
	root.router.modal_open_hint = root._modal_window_open()
	root.router.clock_msec_override = 5050  # 50ms < 100ms window
	root._notification(Node.NOTIFICATION_WM_GO_BACK_REQUEST)
	if root.title_confirm_open() or root.handle_back_request() != "joy_cancel_dedup":
		failures.append("NOTIFICATION_WM_GO_BACK_REQUEST within 100ms of joypad cancel must be deduplicated without double-back")
	root.router.clock_msec_override = 5110  # 110ms >= 100ms window
	root._notification(Node.NOTIFICATION_WM_GO_BACK_REQUEST)
	if not root.title_confirm_open():
		failures.append("NOTIFICATION_WM_GO_BACK_REQUEST after >=100ms must resume normal back routing")
	root.cancel_return_to_title()
	root._modal_release_guard = false
	# Verify swap=true uses JOY_BUTTON_A for 100ms Go-Back dedup too.
	root.set_gamepad_swap_confirm_cancel(true, false)
	root.router.clock_msec_override = 6000
	var dedup_a := InputEventJoypadButton.new()
	dedup_a.device = 0
	dedup_a.button_index = JOY_BUTTON_A
	dedup_a.pressed = true
	root._input(dedup_a)
	root.router.clock_msec_override = 6040
	if root.handle_back_request() != "joy_cancel_dedup":
		failures.append("with gamepad_swap_confirm_cancel=true, JOY_BUTTON_A must arm the 100ms Go-Back dedup window")
	root.set_gamepad_swap_confirm_cancel(false, false)
	root.router.clock_msec_override = -1
	root.router._last_joy_cancel_ms = -1

	# 25b. Modal right-stick virtual cursor dispatches DEVICE_ID_EMULATION without real-mouse self-excitation loop.
	root.overlays.open_drawer()
	root.router.modal_open_hint = root._modal_window_open()
	root.router.clear_joypad_state()
	root.router.hover_position = Vector2(120.0, 48.0)  # Inside drawer panel header (non-closing area)
	root.router.mouse_seen = true
	root.router.virtual_cursor_emulated_dispatches = 0
	var emu_events: Array = []
	var emu_cb := func(ev: InputEvent) -> void: emu_events.append(ev)
	root.router.virtual_cursor_emulated_event.connect(emu_cb)
	var rs_modal := InputEventJoypadMotion.new()
	rs_modal.device = 0
	rs_modal.axis = JOY_AXIS_RIGHT_X
	rs_modal.axis_value = 0.85
	root.router.handle_event(rs_modal)
	root.router.step_virtual_cursor(0.10)
	if not root.router.virtual_cursor_visible or root.router.last_input_source != "joypad":
		failures.append("modal right-stick must wake virtual cursor under joypad source")
	if root.gamepad_cursor == null or not root.gamepad_cursor.cursor_visible() \
			or root.gamepad_cursor.reticle_control().mouse_filter != Control.MOUSE_FILTER_IGNORE \
			or root.gamepad_cursor.reticle_control().focus_mode != Control.FOCUS_NONE:
		failures.append("GamepadCursorOverlay must track virtual cursor visibly with MOUSE_FILTER_IGNORE and FOCUS_NONE")
	# Feed emulated motion back into router.handle_event to prove zero self-excitation / takeover loop.
	var loopback_mm := InputEventMouseMotion.new()
	loopback_mm.device = InputEvent.DEVICE_ID_EMULATION
	loopback_mm.position = Vector2(100, 100)
	loopback_mm.relative = Vector2(50, 0)
	if root.router.handle_event(loopback_mm) or not root.router.virtual_cursor_visible or root.router.last_input_source != "joypad":
		failures.append("DEVICE_ID_EMULATION mouse event must never hide virtual cursor or flip last_input_source to mouse")
	var rt_modal_down := InputEventJoypadMotion.new()
	rt_modal_down.device = 0
	rt_modal_down.axis = JOY_AXIS_TRIGGER_RIGHT
	rt_modal_down.axis_value = 0.90
	root.router.handle_event(rt_modal_down)
	var rt_modal_up := InputEventJoypadMotion.new()
	rt_modal_up.device = 0
	rt_modal_up.axis = JOY_AXIS_TRIGGER_RIGHT
	rt_modal_up.axis_value = 0.0
	root.router.handle_event(rt_modal_up)
	root.router.virtual_cursor_emulated_event.disconnect(emu_cb)
	if root.router.virtual_cursor_emulated_dispatches < 3 or emu_events.size() < 3:
		failures.append("modal right-stick + RT must dispatch DEVICE_ID_EMULATION events (got %d)" % root.router.virtual_cursor_emulated_dispatches)
	else:
		for ev in emu_events:
			if ev.device != InputEvent.DEVICE_ID_EMULATION:
				failures.append("every modal virtual cursor synthetic event must carry DEVICE_ID_EMULATION")
	root.overlays.close_drawer()
	root.router.modal_open_hint = false
	root.router.clear_joypad_state()
	root._modal_release_guard = false

	# 25c. [gamepad] prefs persistence round-trip + L3 mute toggle + mobile 1.5s touch grace + 2.2s Toast debounce.
	root.set_gamepad_swap_confirm_cancel(true, false)
	root.set_gamepad_cursor_sensitivity(1.5, false)
	var gp_cfg_path := test_abs.path_join("display_gamepad_test.cfg")
	root._prefs.save_display_settings(root.assets, gp_cfg_path, true)
	var gp_prefs := DisplayAndHotkeyPrefs.new()
	gp_prefs.load_display_settings(root, root.assets, null, gp_cfg_path, true)
	if not gp_prefs.gamepad_swap_confirm_cancel or not is_equal_approx(gp_prefs.gamepad_cursor_sensitivity, 1.5):
		failures.append("DisplayAndHotkeyPrefs must persist and restore [gamepad] swap_confirm_cancel and cursor_sensitivity (swap=%s sens=%s)" % [str(gp_prefs.gamepad_swap_confirm_cancel), str(gp_prefs.gamepad_cursor_sensitivity)])
	root.set_gamepad_swap_confirm_cancel(false, false)
	root.set_gamepad_cursor_sensitivity(1.0, false)

	# L3 mute toggle propagates directly to DisplayAndHotkeyPrefs & AudioManager.
	var muted_before := bool(root.audio.user_mix().get("muted", false))
	var l3_ev := InputEventJoypadButton.new()
	l3_ev.device = 0
	l3_ev.button_index = JOY_BUTTON_LEFT_STICK
	l3_ev.pressed = true
	root.router.handle_event(l3_ev)
	if bool(root.audio.user_mix().get("muted", muted_before)) == muted_before or root._prefs.audio_muted == muted_before:
		failures.append("JOY_BUTTON_LEFT_STICK (L3) must toggle AudioManager and prefs audio_muted")
	root.router.handle_event(l3_ev)

	# Mobile 1.5s disconnect grace prevents HUD flicker on brief drop, restores after 1.5s once connected count hits 0.
	root.router.handle_joy_connection_changed(0, false)  # Clear synthetic device 0 from earlier sub-tests.
	root._mobile_platform_override = 1
	root.router.set_touch_mode_from_host(true)
	root.router.handle_joy_connection_changed(4, true, "Xbox Wireless")
	var pad_tap := InputEventJoypadButton.new()
	pad_tap.device = 4
	pad_tap.button_index = JOY_BUTTON_DPAD_UP
	pad_tap.pressed = true
	root.router.handle_event(pad_tap)
	if root.router.touch_mode or not root._gamepad_screen_keep_on:
		failures.append("mobile joypad input must hide touch HUD and enable screen keep-on")
	root.router.handle_joy_connection_changed(4, false)
	if root.router.touch_mode or root._gamepad_screen_keep_on:
		failures.append("immediate disconnect must start 1.5s touch grace (not flash HUD immediately) and drop keep-on")
	root.step_joypad_touch_grace(1.0)
	if root.router.touch_mode:
		failures.append("touch HUD must still remain hidden at 1.0s (<1.5s grace)")
	root.step_joypad_touch_grace(0.6)
	if not root.router.touch_mode:
		failures.append("touch HUD must restore cleanly after 1.5s disconnect grace expires")
	# Brief reconnect within 1.5s grace cancels touch HUD restore cleanly.
	root.router.handle_joy_connection_changed(4, true, "Xbox Wireless")
	root.router.handle_event(pad_tap)
	root.router.handle_joy_connection_changed(4, false)
	root.step_joypad_touch_grace(0.8)
	root.router.handle_joy_connection_changed(4, true, "Xbox Wireless")
	root.step_joypad_touch_grace(1.0)
	if root.router.touch_mode:
		failures.append("reconnecting joypad during 1.5s grace must cancel touch HUD restore")
	root.router.handle_joy_connection_changed(4, false)
	root._joy_touch_restore_grace_sec = -1.0
	# Desktop touchscreen (Windows touch laptop / Steam Deck, non-mobile): touch -> joypad -> disconnect restores touch_mode,
	# while keyboard/mouse exiting touch mode after joypad does NOT falsely arm _touch_mode_before_joypad.
	root._mobile_platform_override = 0
	root._touch_mode_before_joypad = false
	root.router.set_touch_mode_from_host(true)
	root.router.last_input_source = "touch"
	root.router.handle_joy_connection_changed(5, true, "Steam Deck Controller")
	var deck_btn := InputEventJoypadButton.new()
	deck_btn.device = 5
	deck_btn.button_index = JOY_BUTTON_DPAD_RIGHT
	deck_btn.pressed = true
	root.router.handle_event(deck_btn)
	if root.router.touch_mode or not root._touch_mode_before_joypad:
		failures.append("desktop touchscreen switching to joypad must record _touch_mode_before_joypad=true synchronously")
	root.router.handle_joy_connection_changed(5, false)
	root.step_joypad_touch_grace(1.6)
	if not root.router.touch_mode:
		failures.append("desktop touchscreen must restore touch_mode after joypad disconnect 1.5s grace")
	var kb_exit := InputEventKey.new()
	kb_exit.keycode = KEY_RIGHT
	kb_exit.pressed = true
	root.router.handle_event(kb_exit)
	if root.router.touch_mode or root._touch_mode_before_joypad:
		failures.append("keyboard exiting restored touch_mode must NOT arm _touch_mode_before_joypad despite prior joypad source")
	# Non-intrusive joypad Toast (2.2s duration, 1.5s same-device jitter merge, IGNORE/NONE).
	root.overlays._joy_toast_show_count = 0
	root.overlays._joy_toast_last_device = ""
	root.overlays._joy_toast_last_ms = -1
	root.overlays.show_joypad_toast(true, "Switch Pro", 10000)
	var jt_node: Control = root.overlays.joypad_toast_node()
	if not root.overlays.joypad_toast_visible() or jt_node == null \
			or jt_node.mouse_filter != Control.MOUSE_FILTER_IGNORE \
			or jt_node.focus_mode != Control.FOCUS_NONE:
		failures.append("joypad Toast must be visible and non-intrusive (MOUSE_FILTER_IGNORE, FOCUS_NONE)")
	root.overlays.show_joypad_toast(false, "Switch Pro", 10800)  # within 1.5s -> merge overwrite
	if root.overlays.joypad_toast_show_count() != 1 or not root.overlays.joypad_toast_text().contains("已断开"):
		failures.append("same-device jitter within 1.5s must merge/overwrite in place without stacking")
	root.overlays.tick_toast(12900)  # 2.1s after 10800 -> still visible
	if not root.overlays.joypad_toast_visible():
		failures.append("joypad Toast must stay visible until 2.2s expires")
	root.overlays.tick_toast(13050)  # 2.25s after 10800 -> hidden
	if root.overlays.joypad_toast_visible():
		failures.append("joypad Toast must auto-hide after 2.2s")
	root._mobile_platform_override = -1
	root.router.set_touch_mode_from_host(false)
	root.router.clear_joypad_state()

	# 26. Android picker owner routing keeps Mod Manager open without bouncing into Save Transfer.
	var picker_phase_prev: String = root.phase
	root.phase = "title"
	root.overlays.open_mod_manager(test_abs.path_join("mods"), null, false, false, test_abs, root.session, false)
	root.overlays._pending_picker_owner = "mods"
	root.overlays._mods_picker_active = true
	if not root._can_present_pending_import_batch():
		failures.append("_can_present_pending_import_batch must allow picker callback when initiating Mod Manager is open")
	var picker_queue: Object = root._ensure_import_staging_queue()
	var picker_stage: Dictionary = picker_queue.call("StageBytes", "picker_mod_batch_01", "android_picker",
		"not_a_real_mod.zip", PackedByteArray([0x50, 0x4B, 0x05, 0x06]), "application/zip")
	if not picker_stage.get("ok", false):
		failures.append("Mod picker test batch must enter the staging queue")
	root._pending_import_batches.assign(picker_queue.call("PollPendingBatches"))
	root._try_present_pending_import_batch()
	if root.overlays._mods_picker_active or not root.overlays.pending_picker_owner().is_empty():
		failures.append("verified batch must reach the Mod picker")
	if root.overlays.save_transfer_open():
		failures.append("mods picker owner batch must route directly to Mod Manager without opening Save Transfer modal")
	if not root.overlays.mod_manager_open():
		failures.append("mods picker owner batch must keep Mod Manager open to show import result")
	root._pending_import_batches.clear()
	root._active_import_batch_id = ""
	root.overlays.close_mod_manager()
	root.phase = picker_phase_prev

	# 27. AudioManager mute immediately silences fading tracks & caches play() while _app_paused.
	var audio_db := AssetDB.new()
	var am := AudioManager.new(audio_db)
	add_child(am)
	var synth_wav := AudioStreamWAV.new()
	synth_wav.format = AudioStreamWAV.FORMAT_16_BITS
	synth_wav.mix_rate = 22050
	var pcm := PackedByteArray()
	pcm.resize(44100)
	synth_wav.data = pcm
	audio_db._store("aud:test_bgm.ogg", synth_wav, pcm.size())
	am.play(AudioManager.CHANNEL_BGM, "test_bgm.ogg", 100, 0, 100, 0)
	am.stop(AudioManager.CHANNEL_BGM, 120)
	am.set_user_mix(10, 10, 10, true)
	if am._players[AudioManager.CHANNEL_BGM].volume_db > -59.9 or am._players[AudioManager.CHANNEL_BGM].playing:
		failures.append("muting AudioManager must immediately silence and stop a fading-out BGM track")
	am.set_user_mix(10, 10, 10, false)
	am.pause_for_background(false)
	var cached_play := am.play(AudioManager.CHANNEL_BGM, "test_bgm.ogg", 90, 0, 100, 0)
	if cached_play or not am._deferred_plays.has(AudioManager.CHANNEL_BGM):
		failures.append("AudioManager.play during _app_paused must defer and cache BGM request")
	am.resume_from_background()
	if am._deferred_plays.has(AudioManager.CHANNEL_BGM) or str(am._tracks[AudioManager.CHANNEL_BGM].get("file", "")) != "test_bgm.ogg":
		failures.append("AudioManager.resume_from_background must flush cached deferred BGM playback")
	am.reset()
	remove_child(am)
	am.queue_free()

	# 28. CrashFlightRecorder redacts spaced usernames, UNC, Android/iOS paths & keeps UTF-8 intact when capping.
	var spaced_win := CrashFlightRecorder.redact_text("err at C:\\Users\\John Doe\\AppData\\Roaming\\save.json")
	if spaced_win.contains("John Doe") or not spaced_win.contains("<USER_DIR>/AppData"):
		failures.append("CrashFlightRecorder.redact_text must redact Windows usernames with spaces (got: %s)" % spaced_win)
	var unc_txt := CrashFlightRecorder.redact_text("open \\\\MyNas\\PrivateShare\\docs\\a.txt")
	if unc_txt.contains("MyNas") or not unc_txt.contains("<UNC_PATH>/"):
		failures.append("CrashFlightRecorder.redact_text must redact UNC paths (got: %s)" % unc_txt)
	var mob_txt := CrashFlightRecorder.redact_text("/data/data/com.lwsmf.remake/files/x and /private/var/mobile/Containers/Data/Application/12AB-34CD/Documents/y")
	if mob_txt.contains("com.lwsmf.remake") or mob_txt.contains("12AB-34CD"):
		failures.append("CrashFlightRecorder.redact_text must redact Android /data/data and iOS /private/var sandbox paths (got: %s)" % mob_txt)
	var capped_utf8 := CrashFlightRecorder._cap_lines_to_bytes(["妹妹日记测试日志条目内容超长截断检查一二三四五六七八九十"], 25)
	if capped_utf8.to_utf8_buffer().size() > 25 or capped_utf8.contains("\uFFFD"):
		failures.append("_cap_lines_to_bytes must truncate on valid UTF-8 char boundaries without replacement chars (got bytes=%d)" % capped_utf8.to_utf8_buffer().size())

	# 28b. B4.4 (P1-22 remaining): un-slashed spaced Windows paths, /root/, /mnt/[a-z]/Users/, literal env, token/pin/Auth.
	var unslashed_win := CrashFlightRecorder.redact_text("err at C:\\Users\\John Doe")
	if unslashed_win.contains("John Doe") or unslashed_win != "err at <USER_DIR>":
		failures.append("CrashFlightRecorder.redact_text must redact un-slashed Windows paths with spaces (got: %s)" % unslashed_win)
	var root_txt := CrashFlightRecorder.redact_text("cfg=/root/.config/lwsmf/save.json dir=/root")
	if root_txt.contains("/root") or not root_txt.contains("<USER_DIR>/.config"):
		failures.append("CrashFlightRecorder.redact_text must redact /root/ paths (got: %s)" % root_txt)
	var wsl_txt := CrashFlightRecorder.redact_text("wsl=/mnt/c/Users/Alice Smith/data.txt and /mnt/d/Users/Bob Smith")
	if wsl_txt.contains("Alice Smith") or wsl_txt.contains("Bob Smith") or not wsl_txt.contains("<USER_DIR>/data.txt"):
		failures.append("CrashFlightRecorder.redact_text must redact /mnt/[a-z]/Users/ paths (got: %s)" % wsl_txt)
	var cred_txt := CrashFlightRecorder.redact_text("http://192.168.1.2:8080/?token=998877&pin=123456 Authorization: Bearer secret_jwt_val")
	if cred_txt.contains("998877") or cred_txt.contains("123456") or cred_txt.contains("secret_jwt_val"):
		failures.append("CrashFlightRecorder.redact_text must redact token=, pin=, and Authorization: (got: %s)" % cred_txt)
	var prev_up := OS.get_environment("USERPROFILE")
	OS.set_environment("USERPROFILE", "D:\\Custom Home\\Player One")
	var lit_env := CrashFlightRecorder.redact_text("open D:\\Custom Home\\Player One\\save.json and D:\\Custom Home\\Player One")
	OS.set_environment("USERPROFILE", prev_up)
	if lit_env.contains("Player One"):
		failures.append("CrashFlightRecorder.redact_text must literally replace USERPROFILE first (got: %s)" % lit_env)

	# 28c. B4.4 / B4.2: Op1000 whitelist (.png/.jpg/.bmp only), _display_settings_loaded gate, mod reload drain order.
	var sentinel_json: String = root.session.SaveDirectory.path_join("save_01.json")
	var sentinel_bak: String = root.session.SaveDirectory.path_join("save_01.json.bak")
	var jf := FileAccess.open(sentinel_json, FileAccess.WRITE)
	if jf != null:
		jf.store_string("{\"keep\":true}")
		jf.close()
	var bf := FileAccess.open(sentinel_bak, FileAccess.WRITE)
	if bf != null:
		bf.store_string("{\"bak\":true}")
		bf.close()
	var img_guard := Image.create(64, 64, false, Image.FORMAT_RGB8)
	root._clean_scene_image = img_guard
	root._on_pro_feature(0, 0, "Save/save_01.json")
	root._on_pro_feature(3, 0, "Save/save_01.json")
	root._on_pro_feature(3, 0, "Save/save_01.json.bak")
	root._on_pro_feature(3, 0, "Save/../save_01.json")
	if FileAccess.get_file_as_string(sentinel_json) != "{\"keep\":true}" or not FileAccess.file_exists(sentinel_bak):
		failures.append("Op1000 must whitelist .png/.jpg/.bmp only and never touch .json or .bak files")
	DirAccess.remove_absolute(sentinel_json)
	DirAccess.remove_absolute(sentinel_bak)
	root._clean_scene_image = null

	var ds_abs := ProjectSettings.globalize_path(DisplayAndHotkeyPrefs.DISPLAY_SETTINGS_PATH)
	var had_ds := FileAccess.file_exists(ds_abs)
	var prev_ds := FileAccess.get_file_as_string(ds_abs) if had_ds else ""
	DirAccess.remove_absolute(ds_abs)
	root._display_settings_loaded = false
	root._save_display_settings()
	if FileAccess.file_exists(ds_abs):
		failures.append("_save_display_settings must be gated by _display_settings_loaded")
	if had_ds:
		var restore_ds := FileAccess.open(ds_abs, FileAccess.WRITE)
		if restore_ds != null:
			restore_ds.store_string(prev_ds)
			restore_ds.close()
	root._display_settings_loaded = true

	var reload_probe = script.new()
	var probe_assets := AssetDB.new(test_abs.path_join("reload_assets"))
	var drain_vfs := MockDrainOrderVfs.new()
	drain_vfs.assets_ref = probe_assets
	probe_assets.set_mod_vfs(drain_vfs)
	reload_probe.assets = probe_assets
	reload_probe.mod_vfs = drain_vfs
	reload_probe.phase = "bedroom"
	reload_probe.session = GameSessionController.new()
	reload_probe.add_child(reload_probe.session)
	reload_probe.overlays = root.overlays
	reload_probe._on_mods_save_and_reload_requested()
	if reload_probe.session.LastError.is_empty() or drain_vfs.closed or probe_assets.mod_vfs != drain_vfs:
		failures.append("failed SaveQuick must leave the mounted mods and scene intact")
	if not root.overlays._toast_label.text.contains("保存失败"):
		failures.append("failed SaveQuick must explain why mod reload was cancelled")
	reload_probe._on_mods_reload_requested()
	if not drain_vfs.closed or not drain_vfs.assets_vfs_was_null_on_close or not drain_vfs.pending_tasks_empty_on_close:
		failures.append("_on_mods_reload_requested must clear AssetDB mod_vfs and drain prefetch tasks before closing mod_vfs")
	reload_probe.free()
	drain_vfs.free()

	# 29. Non-16:9 viewport image cropping removes black letterbox/pillarbox bars; setup phase blocks F5/F4/F11.
	var wide_img := Image.create(2400, 1080, false, Image.FORMAT_RGB8)
	var cropped: Image = script.crop_image_to_content_rect(wide_img)
	if cropped.get_width() != 1920 or cropped.get_height() != 1080:
		failures.append("crop_image_to_content_rect(2400x1080) must crop pillarbox bars to 1920x1080 (got %dx%d)" % [cropped.get_width(), cropped.get_height()])
	var saved_phase: String = root.phase
	var fps_before_setup: int = root.target_fps()
	root.phase = "setup"
	var f5_ev := InputEventKey.new()
	f5_ev.keycode = KEY_F5
	f5_ev.pressed = true
	root._unhandled_input(f5_ev)
	if root.target_fps() != fps_before_setup:
		failures.append("F5 performance-tier hotkey must be blocked during setup phase")
	root.phase = saved_phase

	# 30. Overlay transfer context initialized on boot, quicksave & status log redaction.
	if root.overlays == null or root.overlays._transfer_save_dir.strip_edges().is_empty() or root.overlays._transfer_session != root.session:
		failures.append("GameRoot._ready must initialize overlays transfer context before safe-boot notice")
	root.status("probe host path C:\\Users\\AuditSecretUser\\AppData\\save.json")
	var status_redacted: Array = root.status_lines()
	if status_redacted.is_empty() or status_redacted[-1].contains("AuditSecretUser") or not status_redacted[-1].contains("<USER_DIR>"):
		failures.append("GameRoot.status must redact host user paths")
	var qs_path: String = str(root.session.QuickSavePath())
	var had_qs := FileAccess.file_exists(qs_path)
	var prev_qs := FileAccess.get_file_as_bytes(qs_path) if had_qs else PackedByteArray()
	var prev_phase_30: String = root.phase
	root.session.QueueTeleport(0, 1, 5, 5, 0)
	for _qs_step in 6:
		root.advance_frame()
	if root.phase == "title":
		failures.append("QueueTeleport to map 1 must leave title phase for quicksave logging check")
	else:
		root._trigger_quick_save()
		var qs_lines: Array = root.status_lines()
		if qs_lines.is_empty() or qs_lines[-1] != "saved quicksave.json (quick)":
			failures.append("_trigger_quick_save must log basename only (got %s)" % str(qs_lines[-1] if not qs_lines.is_empty() else ""))
		root._trigger_quick_load()
		var ql_lines: Array = root.status_lines()
		if ql_lines.is_empty() or ql_lines[-1] != "loaded quicksave.json (quick)":
			failures.append("_trigger_quick_load must log basename only (got %s)" % str(ql_lines[-1] if not ql_lines.is_empty() else ""))
		for log_line in root._recent_logs:
			if str(log_line).contains(str(root.session.SaveDirectory)):
				failures.append("GameRoot._recent_logs must not leak SaveDirectory")
	if had_qs:
		var rqs := FileAccess.open(qs_path, FileAccess.WRITE)
		if rqs != null:
			rqs.store_buffer(prev_qs)
			rqs.close()
	elif FileAccess.file_exists(qs_path):
		DirAccess.remove_absolute(qs_path)
	root.phase = prev_phase_30

	_remove_test_tree(test_abs)
	remove_child(root)
	root.queue_free()


func _test_round4_runtime_and_input_regression(script, failures: Array[String]) -> void:
	# parse_hotkeys_text must reject core reserved keys and pure modifiers, preserving defaults.
	var blocked_hk: Dictionary = script.parse_hotkeys_text(
		"quick_save=Space\nstats=Shift\nbacklog=Enter\ndebug=Escape\nfullscreen=W\nquick_load=Ctrl\n"
	)
	if int(blocked_hk.get("quick_save", KEY_NONE)) != KEY_F6:
		failures.append("quick_save=Space must be rejected and keep KEY_F6 (got %d)" % int(blocked_hk.get("quick_save", KEY_NONE)))
	if int(blocked_hk.get("stats", KEY_NONE)) != KEY_F2:
		failures.append("stats=Shift must be rejected and keep KEY_F2 (got %d)" % int(blocked_hk.get("stats", KEY_NONE)))
	if int(blocked_hk.get("backlog", KEY_NONE)) != KEY_F9 or int(blocked_hk.get("debug", KEY_NONE)) != KEY_F3 \
			or int(blocked_hk.get("fullscreen", KEY_NONE)) != KEY_F11 or int(blocked_hk.get("quick_load", KEY_NONE)) != KEY_F7:
		failures.append("reserved/modifier hotkeys must fall back to defaults (got %s)" % str(blocked_hk))

	var root = script.new()
	add_child(root)
	root._modal_release_guard = false
	root._boot_splash = null
	root.session.QueueTeleport(0, 1, 5, 5, 0)
	for _r4_step in 6:
		root.advance_frame()
	if root.phase == "title":
		failures.append("regression setup: QueueTeleport to map 1 must enter bedroom phase")

	# CG-hidden state intercepts JoypadMotion & MouseMotion and guards _process / action callbacks.
	root.message.open("CG 隐藏台词", false)
	root.message.confirm()
	root.choice.open(PackedStringArray(["选项一", "选项二"]), Vector2(512.0, 420.0), true)
	if not root.set_ui_hidden_for_cg(true):
		failures.append("CG-hidden setup: set_ui_hidden_for_cg(true) must succeed in bedroom")
	var hover_before: int = root.router.hover_updates
	var mouse_seen_before: bool = root.router.mouse_seen
	var jm_cg := InputEventJoypadMotion.new()
	jm_cg.device = 0
	jm_cg.axis = JOY_AXIS_RIGHT_X
	jm_cg.axis_value = 0.95
	get_viewport().push_input(jm_cg)
	var mm_cg := InputEventMouseMotion.new()
	mm_cg.position = Vector2(640.0, 360.0)
	mm_cg.relative = Vector2(120.0, 40.0)
	get_viewport().push_input(mm_cg)
	if not root.is_ui_hidden_for_cg() or root.router.virtual_cursor_visible \
			or root.router.hover_updates != hover_before or root.router.mouse_seen != mouse_seen_before:
		failures.append("CG-hidden _input must swallow JoypadMotion & MouseMotion without waking cursor or hover")
	root.router._joy_right_axis = Vector2(1.0, 0.0)
	root.router._joy_cursor_velocity = Vector2(500.0, 0.0)
	var vpos_before: Vector2 = root.router.virtual_cursor_position
	root._process(0.01)
	if root.router.virtual_cursor_visible or root.router.virtual_cursor_position != vpos_before:
		failures.append("CG-hidden _process must not step virtual cursor")
	root._on_move(0, 1)
	root._on_hover(Vector2(512.0, 420.0))
	root._on_cancel()
	root._on_action()
	if not root.choice.is_open or root.choice.selected != 0 or not root.message.is_open():
		failures.append("CG-hidden state must guard _on_action/_on_cancel/_on_move/_on_hover")
	root.set_ui_hidden_for_cg(false)
	root.choice.close()
	root.message.close()
	root.router.clear_joypad_state()

	# Quick-load / bg-resume preserves restored backlog and LastLoadWarning 4500ms toast.
	var qs_r4: String = str(root.session.QuickSavePath())
	var bg_r4: String = str(root.session.BgResumePath())
	var s4_r4: String = str(root.session.SlotSavePath(4))
	var inject_degraded_save := func(save_path: String) -> void:
		var raw_txt := FileAccess.get_file_as_string(save_path)
		var inst_json := "{\"id\":9999,\"event_id\":999999,\"pc\":0,\"kind\":\"ce\"}"
		var re_empty_inst := RegEx.new()
		re_empty_inst.compile("\"instances\"\\s*:\\s*\\[\\s*\\]")
		var patched := re_empty_inst.sub(raw_txt, "\"instances\": [" + inst_json + "]")
		if patched == raw_txt:
			var re_nonempty_inst := RegEx.new()
			re_nonempty_inst.compile("\"instances\"\\s*:\\s*\\[")
			patched = re_nonempty_inst.sub(raw_txt, "\"instances\": [" + inst_json + ", ")
		var re_null_dlg := RegEx.new()
		re_null_dlg.compile("\"dialogue\"\\s*:\\s*null")
		var patched_dlg := re_null_dlg.sub(patched, "\"dialogue\": {\"message\": \"读档恢复的当前台词\", \"choices\": [], \"allow_cancel\": true}")
		if patched_dlg == patched:
			var re_msg := RegEx.new()
			re_msg.compile("(\"dialogue\"\\s*:\\s*\\{[^\\}]*\"message\"\\s*:\\s*)(null|\"[^\"]*\")")
			patched_dlg = re_msg.sub(patched, "$1\"读档恢复的当前台词\"")
		var wf := FileAccess.open(save_path, FileAccess.WRITE)
		if wf != null:
			wf.store_string(patched_dlg)
			wf.close()

	if not root.session.SaveQuick():
		failures.append("degraded quick-load setup: SaveQuick failed")
	else:
		inject_degraded_save.call(qs_r4)
		var t_before_ql := Time.get_ticks_msec()
		root._trigger_quick_load()
		var expected_warn: String = str(root.session.LastLoadWarning)
		if expected_warn.is_empty():
			failures.append("degraded quick save must populate LastLoadWarning")
		if root.backlog_size() < 1:
			failures.append("_trigger_quick_load must not wipe restored backlog (got %d)" % root.backlog_size())
		if root.overlays._toast_label.text != expected_warn or root.overlays._toast_until < t_before_ql + 3500:
			failures.append("_trigger_quick_load must preserve 4500ms LastLoadWarning toast (got %s vs %s)" % [root.overlays._toast_label.text, expected_warn])

	if not root.session.SaveBgResume():
		failures.append("degraded bg-resume setup: SaveBgResume failed")
	else:
		inject_degraded_save.call(bg_r4)
		var t_before_bg := Time.get_ticks_msec()
		root._on_bg_resume_continue_requested()
		var bg_warn: String = str(root.session.LastLoadWarning)
		if root.backlog_size() < 1:
			failures.append("_on_bg_resume_continue_requested must not wipe restored backlog (got %d)" % root.backlog_size())
		if bg_warn.is_empty() or root.overlays._toast_label.text != bg_warn or root.overlays._toast_until < t_before_bg + 3500:
			failures.append("_on_bg_resume_continue_requested must preserve 4500ms LastLoadWarning toast (got %s)" % root.overlays._toast_label.text)

	if not root.session.SaveGameToSlot(4, false):
		failures.append("degraded slot-load setup: SaveGameToSlot(4) failed")
	else:
		inject_degraded_save.call(s4_r4)
		var t_before_slot := Time.get_ticks_msec()
		root._on_save_slot_load_requested(4)
		var slot_warn: String = str(root.session.LastLoadWarning)
		if slot_warn.is_empty() or root.overlays._toast_label.text != slot_warn or root.overlays._toast_until < t_before_slot + 3500:
			failures.append("_on_save_slot_load_requested must preserve 4500ms LastLoadWarning toast (got %s)" % root.overlays._toast_label.text)

		# Also verify LoadedFromBackup + LastLoadWarning combines both notices at 4500ms.
		var bak_bytes := FileAccess.get_file_as_bytes(s4_r4)
		var bf_w := FileAccess.open(s4_r4 + ".bak", FileAccess.WRITE)
		if bf_w != null:
			bf_w.store_buffer(bak_bytes)
			bf_w.close()
		var mf_w := FileAccess.open(s4_r4, FileAccess.WRITE)
		if mf_w != null:
			mf_w.store_string("{ broken")
			mf_w.close()
		var t_before_combo := Time.get_ticks_msec()
		root._on_save_slot_load_requested(4)
		var combo_warn: String = str(root.session.LastLoadWarning)
		var combo_text: String = root.overlays._toast_label.text
		if not combo_text.contains("主存档已损坏，已自动从上一代备份恢复") or combo_warn.is_empty() \
				or not combo_text.contains(combo_warn) or root.overlays._toast_until < t_before_combo + 3500:
			failures.append("LoadedFromBackup + LastLoadWarning must combine both notices at 4500ms (got %s)" % combo_text)

	for cleanup_p in [qs_r4, qs_r4 + ".bak", bg_r4, bg_r4 + ".bak", s4_r4, s4_r4 + ".bak"]:
		if FileAccess.file_exists(cleanup_p):
			DirAccess.remove_absolute(cleanup_p)

	# report_fault redacts sensitive host paths across modal, flight recorder, and status log.
	root.report_fault("IO error at C:\\Users\\SecretAuditUser\\AppData\\save_01.json")
	var modal_reason: String = root.overlays._fault_reason.text if root.overlays._fault_reason != null else ""
	var fault_status: String = root.status_lines()[-1] if not root.status_lines().is_empty() else ""
	if modal_reason.contains("SecretAuditUser") or not modal_reason.contains("<USER_DIR>") \
			or fault_status.contains("SecretAuditUser") or not fault_status.contains("<USER_DIR>"):
		failures.append("report_fault must redact host paths in modal and status (modal=%s status=%s)" % [modal_reason, fault_status])

	remove_child(root)
	root.queue_free()


func _test_full_chain_redaction_and_diagnostics_regression(failures: Array[String]) -> void:
	# Non-home absolute paths: Windows drive, macOS /Volumes, Android /sdcard and /storage/<UUID>.
	var non_home := CrashFlightRecorder.redact_text(
		"open D:\\Secret\\Project\\save.json and {\"p\":\"E:\\\\Study\\\\repo\\\\a.txt\"} "
		+ "vol=/Volumes/Macintosh HD/data.txt sd=/sdcard/Download/a.zip ext=/storage/1234-ABCD/LWSMF/save.json"
	)
	for leaked in ["Secret", "Project", "Study", "Macintosh HD", "1234-ABCD"]:
		if non_home.contains(leaked):
			failures.append("redact_text must redact non-home absolute paths (leaked %s in %s)" % [leaked, non_home])
	if not non_home.contains("<HOST_PATH>/save.json") or not non_home.contains("<HOST_PATH>/a.txt") or not non_home.contains("<USER_DIR>/Download/a.zip"):
		failures.append("redact_text missing expected placeholders for non-home paths (got: %s)" % non_home)

	# iOS Bundle/AppGroup, Android /data/user_de/, extended UNC & forward-slash UNC (while preserving scheme://).
	var mob_unc := CrashFlightRecorder.redact_text(
		"/private/var/containers/Bundle/Application/12AB-34CD/MyApp.app/x "
		+ "/var/mobile/Containers/Shared/AppGroup/56EF-7890/db.sqlite "
		+ "/data/user_de/0/com.lwsmf.remake/files/y "
		+ "\\\\?\\UNC\\MyNas\\Share\\save.sav //posixas/ShareDir/a.txt "
		+ "https://example.com/ok user://diagnostics/diag.txt"
	)
	for leaked in ["12AB-34CD", "56EF-7890", "com.lwsmf.remake", "MyNas", "posixas", "ShareDir"]:
		if mob_unc.contains(leaked):
			failures.append("redact_text must redact mobile sandbox and UNC variants (leaked %s in %s)" % [leaked, mob_unc])
	if not mob_unc.contains("https://example.com/ok") or not mob_unc.contains("user://diagnostics/diag.txt"):
		failures.append("redact_text must preserve https:// and user:// schemes (got: %s)" % mob_unc)

	# Multi-path per line must not greedily swallow intervening text.
	var multi_unix := CrashFlightRecorder.redact_text("copy /" + "Users/Alice and /" + "Users/Bob/save.json")
	if multi_unix != "copy <USER_DIR> and <USER_DIR>/save.json":
		failures.append("redact_text must not swallow text between Unix paths (got: %s)" % multi_unix)
	var multi_win := CrashFlightRecorder.redact_text("open C:\\Users\\Alice and C:\\Users\\Bob\\save.json")
	if multi_win != "open <USER_DIR> and <USER_DIR>/save.json":
		failures.append("redact_text must not swallow text between Windows paths (got: %s)" % multi_win)
	var multi_mixed := CrashFlightRecorder.redact_text("move D:\\Secret\\a.txt to /Volumes/ExtDrive/b.txt")
	if multi_mixed != "move <HOST_PATH>/a.txt to <HOST_PATH>/b.txt":
		failures.append("redact_text must not swallow text between mixed drive/volume paths (got: %s)" % multi_mixed)

	# Standalone USERNAME/USER key-value & env leaks, JSON/Chinese PINs, and RFC1918 private IPv4s.
	var prev_username := OS.get_environment("USERNAME")
	OS.set_environment("USERNAME", "LiveAuditUser99")
	var secrets_txt := CrashFlightRecorder.redact_text(
		"USERNAME=WinSecretUser USER=nix_user {\"username\":\"JsonUser\",\"user\":\"j_u\"} "
		+ "session for LiveAuditUser99 failed user://keep/this.txt "
		+ "{\"pin\": \"654321\", \"pairing_pin\": 987654} 配对码：246810 PIN: 135790 "
		+ "lan=10.0.0.5 gw=172.16.4.8 edge=172.31.255.1 lan2=192.168.1.99:8080 "
		+ "pub=8.8.8.8 out=172.32.0.1 ver=0.1.1"
	)
	OS.set_environment("USERNAME", prev_username)
	for leaked in ["WinSecretUser", "nix_user", "JsonUser", "j_u", "LiveAuditUser99", "654321", "987654", "246810", "135790", "10.0.0.5", "172.16.4.8", "172.31.255.1", "192.168.1.99"]:
		if secrets_txt.contains(leaked):
			failures.append("redact_text leaked secret %s (got: %s)" % [leaked, secrets_txt])
	if not secrets_txt.contains("user://keep/this.txt") or not secrets_txt.contains("pub=8.8.8.8") or not secrets_txt.contains("out=172.32.0.1") or not secrets_txt.contains("ver=0.1.1"):
		failures.append("redact_text must preserve user://, public IPs, and version strings (got: %s)" % secrets_txt)

	# PlayOverlaysBase.export_diagnostics must redact every written line and write atomically without leaving .tmp files.
	var diag_dir_abs := ProjectSettings.globalize_path("user://diagnostics")
	_remove_test_tree(diag_dir_abs)
	var ov := PlayOverlaysBase.new()
	add_child(ov)
	var exported_path := ov.export_diagnostics(PackedStringArray([
		"fault at C:\\Users\\DirectOverlayUser\\AppData\\save.json",
		"extra D:\\PrivateVault\\secret.txt",
		"配对码：445566 192.168.88.12 USERNAME=OverlayLeakUser",
	]), 5)
	if exported_path.is_empty() or not FileAccess.file_exists(exported_path):
		failures.append("PlayOverlaysBase.export_diagnostics must write diagnostic file atomically")
	else:
		var exported_body := FileAccess.get_file_as_string(exported_path)
		for leaked in ["DirectOverlayUser", "PrivateVault", "445566", "192.168.88.12", "OverlayLeakUser"]:
			if exported_body.contains(leaked):
				failures.append("PlayOverlaysBase.export_diagnostics must redact %s (got: %s)" % [leaked, exported_body])
		if not exported_body.contains("<USER_DIR>/AppData") or not exported_body.contains("<HOST_PATH>/secret.txt") or not exported_body.contains("<PRIVATE_IP>"):
			failures.append("PlayOverlaysBase.export_diagnostics missing expected redaction placeholders (got: %s)" % exported_body)
	var d_check := DirAccess.open(diag_dir_abs)
	if d_check != null:
		d_check.list_dir_begin()
		var entry := d_check.get_next()
		while entry != "":
			if entry.ends_with(".tmp"):
				failures.append("PlayOverlaysBase.export_diagnostics left behind temp file: %s" % entry)
			entry = d_check.get_next()
		d_check.list_dir_end()
	remove_child(ov)
	ov.queue_free()
	_remove_test_tree(diag_dir_abs)


func _test_opcode123_mouse_device_routing_and_guards(script: GDScript, failures: Array[String]) -> void:
	var root = script.new()
	add_child(root)
	if bool(root.session.ScriptedInput):
		failures.append("fresh GameRoot session must start with ScriptedInput=false")
	root._modal_release_guard = false
	root._ui_hidden_for_cg = false
	root._cg_restore_wait_key = KEY_NONE
	root._cg_restore_wait_joy_button = -1

	# Mouse device click poll (784 = 0x310) returns 20 and marks OK consumed for touch pulse dedup.
	root.vm.BeginFrameInputPacked(512.0, 250.0, true, false, false, 0, -1)
	if int(root._key_state(784, 0)) != 20:
		failures.append("GameRoot._key_state(784) must return 20 when left pointer is pressed")
	var click_code: int = int(root.vm.KeyCodeAuto(784, 0))
	if click_code != 20 or not bool(root.vm.ConsumeOkObserved()):
		failures.append("VmController.KeyCodeAuto(784) must return 20 and consume OK observation (code=%d)" % click_code)

	# Mouse coordinate poll (769 = 0x301) returning 10 or 20 must not falsely mark OK consumed.
	root.vm.BeginFrameInputPacked(10.0, 20.0, false, false, false, 0, -1)
	var coord_x: int = int(root.vm.KeyCodeAuto(769, 0))
	if coord_x != 10 or bool(root.vm.ConsumeOkObserved()):
		failures.append("VmController.KeyCodeAuto(769) at x=10 must not mark OK consumed (x=%d)" % coord_x)
	var coord_y: int = int(root.vm.KeyCodeAuto(770, 0))
	if coord_y != 20 or bool(root.vm.ConsumeOkObserved()):
		failures.append("VmController.KeyCodeAuto(770) at y=20 must not mark OK consumed (y=%d)" % coord_y)

	# CG hide and modal release guard must block mouse click device polls even if pointer state was armed.
	root.vm.BeginFrameInputPacked(512.0, 250.0, true, false, false, 0, -1)
	root._ui_hidden_for_cg = true
	if int(root._key_state(784, 0)) != 0:
		failures.append("GameRoot._key_state(784) must return 0 while _ui_hidden_for_cg is active")
	root._ui_hidden_for_cg = false
	root._modal_release_guard = true
	if int(root._key_state(784, 0)) != 0:
		failures.append("GameRoot._key_state(784) must return 0 while _modal_release_guard is active")
	root._modal_release_guard = false

	remove_child(root)
	root.queue_free()


func _test_folded_opcode123_eval_and_resync(script: GDScript, failures: Array[String]) -> void:
	var root = script.new()
	add_child(root)
	root._modal_release_guard = false
	root._ui_hidden_for_cg = false
	root._cg_restore_wait_key = KEY_NONE
	root._cg_restore_wait_joy_button = -1
	root.router.clear_suppression()
	root.router.scripted_key_mask = 0

	# Folded C# evaluation reads pushed heldMask directly without invoking GDScript _key_state.
	root.vm.BeginFrameInputWithKeyStatePacked(512.0, 250.0, true, false, false, 0, -1, InputRouter.MASK_OK, false, false, false)
	if int(root.vm.KeyCodeAuto(0, 0)) != 10 or not bool(root.vm.ConsumeOkObserved()):
		failures.append("folded KeyCodeAuto(0) must return 10 and consume OK when pushed heldMask has MASK_OK")
	if int(root.vm.KeyCodeAuto(784, 0)) != 20 or not bool(root.vm.ConsumeOkObserved()):
		failures.append("folded KeyCodeAuto(784) must return 20 and consume OK when left pointer is pressed")

	# scriptedInput overrides held/cg/modal guards with ScriptedKeyCode (10).
	root.vm.BeginFrameInputWithKeyStatePacked(512.0, 250.0, false, false, false, 0, -1, 0, true, true, true)
	if int(root.vm.KeyCodeAuto(0, 0)) != 10 or int(root.vm.KeyCodeAuto(784, 0)) != 10:
		failures.append("folded scriptedInput must return ScriptedKeyCode (10) across basic and device polls")
	root.vm.ConsumeOkObserved()

	# cgInputBlocked blocks device != 0 (mouse/wheel) and strips heldMask for device == 0 while keeping autoKeys.
	root.vm.BeginFrameInputWithKeyStatePacked(512.0, 250.0, true, true, true, 2, -1, InputRouter.MASK_OK | InputRouter.MASK_UP, true, false, false)
	if int(root.vm.KeyCodeAuto(0, 0)) != 0:
		failures.append("folded cgInputBlocked must strip heldMask for basic poll")
	if int(root.vm.KeyCodeAuto(0, 0x02)) != 11 or not bool(root.vm.ConsumeCancelObserved()):
		failures.append("folded cgInputBlocked must still evaluate autoKeys on device 0")
	if int(root.vm.KeyCodeAuto(784, 0)) != 0 or int(root.vm.KeyCodeAuto(769, 0)) != 0 or int(root.vm.KeyCodeAuto(771, 0)) != 0:
		failures.append("folded cgInputBlocked must block device 3 mouse click, coords, and wheel")
	if bool(root.vm.ConsumeWheelObserved()):
		failures.append("folded cgInputBlocked must not mark wheel consumed")

	# modalReleaseGuard blocks device 3 button mask (low nibble 0) while allowing device 3 coords/wheel and device 0 directions.
	root.vm.BeginFrameInputWithKeyStatePacked(512.0, 250.0, true, true, true, -1, -1, InputRouter.MASK_UP, false, true, false)
	if int(root.vm.KeyCodeAuto(784, 0)) != 0 or int(root.vm.KeyCodeAuto(800, 0)) != 0 or int(root.vm.KeyCodeAuto(832, 0)) != 0:
		failures.append("folded modalReleaseGuard must block device 3 click polls")
	if int(root.vm.KeyCodeAuto(769, 0)) != 512 or int(root.vm.KeyCodeAuto(770, 0)) != 250:
		failures.append("folded modalReleaseGuard must preserve device 3 pointer coordinate polls")
	if int(root.vm.KeyCodeAuto(771, 0)) != -1 or not bool(root.vm.ConsumeWheelObserved()):
		failures.append("folded modalReleaseGuard must preserve device 3 wheel poll and observation")
	if int(root.vm.KeyCodeAuto(0, 0)) != 8:
		failures.append("folded modalReleaseGuard must keep non-suppressed heldMask bits on device 0")

	# Unguarded device 3 right/middle clicks evaluate to 21/22 and right click marks cancel observed.
	root.vm.BeginFrameInputWithKeyStatePacked(512.0, 250.0, true, true, true, 0, -1, 0, false, false, false)
	if int(root.vm.KeyCodeAuto(784, 0)) != 20 or not bool(root.vm.ConsumeOkObserved()):
		failures.append("folded unguarded 784 must return 20 and consume OK")
	if int(root.vm.KeyCodeAuto(800, 0)) != 21 or not bool(root.vm.ConsumeCancelObserved()):
		failures.append("folded unguarded 800 must return 21 and consume Cancel")
	if int(root.vm.KeyCodeAuto(832, 0)) != 22:
		failures.append("folded unguarded 832 must return 22")

	# Intra-frame ForegroundEventEntered suppression immediately re-pushes heldMask and pointer state to C#.
	root.phase = "bedroom"
	root.router.pointer_pressed = true
	root.router.scripted_key_mask = InputRouter.MASK_OK | InputRouter.MASK_UP
	var held_before_entry: int = root.router.held_mask(true)
	root.vm.BeginFrameInputWithKeyStatePacked(512.0, 250.0, true, false, false, 0, -1, held_before_entry, false, false, false)
	if int(root.vm.KeyCodeAuto(0, 0)) != 10 or int(root.vm.KeyCodeAuto(784, 0)) != 20:
		failures.append("intra-frame suppression setup must observe held OK and LMB before event entry")
	root.vm.ConsumeOkObserved()
	root.vm.EventEntered(128, true)
	if not root.router.action_entry_suppressed():
		failures.append("ForegroundEventEntered must arm action suppression when action input is held")
	if int(root.vm.KeyCodeAuto(0, 0)) != 8:
		failures.append("intra-frame ForegroundEventEntered re-sync must strip MASK_OK while preserving MASK_UP in same frame")
	if int(root.vm.KeyCodeAuto(784, 0)) != 0:
		failures.append("intra-frame ForegroundEventEntered re-sync must drop left pointer held in same frame")

	# _arm_modal_release_guard and set_ui_hidden_for_cg immediately re-sync cached C# state.
	root.router.pointer_pressed = false
	root.router.clear_suppression()
	root.router.scripted_key_mask = InputRouter.MASK_UP
	root.vm.BeginFrameInputWithKeyStatePacked(512.0, 250.0, true, false, false, 2, -1, InputRouter.MASK_UP, false, false, false)
	root._arm_modal_release_guard()
	if int(root.vm.KeyCodeAuto(784, 0)) != 0 or int(root.vm.KeyCodeAuto(0, 0)) != 8:
		failures.append("_arm_modal_release_guard must immediately re-sync modalReleaseGuard to C#")
	root._modal_release_guard = false
	root._sync_packed_key_state()
	if not root.set_ui_hidden_for_cg(true):
		failures.append("set_ui_hidden_for_cg(true) setup failed in bedroom phase")
	if int(root.vm.KeyCodeAuto(0, 0)) != 0 or int(root.vm.KeyCodeAuto(771, 0)) != 0:
		failures.append("set_ui_hidden_for_cg(true) must immediately re-sync cgInputBlocked to C#")
	root.set_ui_hidden_for_cg(false)

	# Custom SetKeyStateProvider and legacy 7-arg BeginFrameInputPacked fall back to GDScript callback.
	var custom_provider := MockKeyStateProvider.new()
	root.vm.SetKeyStateProvider(custom_provider, "key_state")
	root.vm.BeginFrameInputWithKeyStatePacked(512.0, 250.0, true, false, false, 0, -1, InputRouter.MASK_OK, false, false, false)
	if int(root.vm.KeyCodeAuto(0, 0)) != 12 or custom_provider.calls != 1:
		failures.append("custom SetKeyStateProvider must bypass folded eval and invoke custom callback")
	custom_provider.free()
	root.vm.SetKeyStateProvider(root, "_key_state")
	root.vm.SetPackedInputEvalEnabled(true)
	root.router.scripted_key_mask = 0
	root.vm.BeginFrameInputWithKeyStatePacked(512.0, 250.0, false, false, false, 0, -1, InputRouter.MASK_UP, false, false, false)
	if int(root.vm.KeyCodeAuto(0, 0)) != 8:
		failures.append("re-enabling SetPackedInputEvalEnabled must resume folded C# evaluation")
	root.vm.BeginFrameInputPacked(512.0, 250.0, false, false, false, 0, -1)
	if int(root.vm.KeyCodeAuto(0, 0)) != 0:
		failures.append("legacy 7-arg BeginFrameInputPacked must fall back to _key_state")

	root.router.scripted_key_mask = -1
	root.router.pointer_pressed = false
	root.router.clear_suppression()
	root._modal_release_guard = false
	remove_child(root)
	root.queue_free()


func _test_mobile_modal_slider_and_cancel_gestures(failures: Array[String]) -> void:
	var ov := PlayOverlays.new()
	add_child(ov)
	ov.set_touch_ui_enabled(true)
	ov.open_audio_settings(100, {"bgm": 5, "bgs": 5, "se": 5, "muted": false})
	if ov._audio_close_btn != null and ov._audio_close_btn.has_focus():
		failures.append("touch UI open_audio_settings must not auto-focus close button")

	# Touch press/drag/release updates HSlider under emulate_mouse_from_touch=false.
	var master_slider: HSlider = ov._audio_master_slider
	master_slider.size = Vector2(200.0, 32.0)
	master_slider.position = Vector2(200.0, 200.0)
	var m_rect := master_slider.get_global_rect()
	var s_down := InputEventScreenTouch.new()
	s_down.index = 0
	s_down.pressed = true
	s_down.position = Vector2(m_rect.position.x + m_rect.size.x * 0.5, m_rect.get_center().y)
	ov._input(s_down)
	if not is_equal_approx(master_slider.value, 3.0):
		failures.append("slider touch press at 50%% must set master slider to 3 (got %.2f)" % master_slider.value)
	var s_drag := InputEventScreenDrag.new()
	s_drag.index = 0
	s_drag.position = Vector2(m_rect.end.x, m_rect.get_center().y)
	ov._input(s_drag)
	if not is_equal_approx(master_slider.value, 6.0):
		failures.append("slider touch drag to end must set master slider to 6 (got %.2f)" % master_slider.value)
	var s_up := InputEventScreenTouch.new()
	s_up.index = 0
	s_up.pressed = false
	s_up.position = s_drag.position
	ov._input(s_up)

	# Two-finger tap closes topmost modal.
	var f0_dn := InputEventScreenTouch.new()
	f0_dn.index = 0
	f0_dn.pressed = true
	f0_dn.position = Vector2(20.0, 20.0)
	var f1_dn := InputEventScreenTouch.new()
	f1_dn.index = 1
	f1_dn.pressed = true
	f1_dn.position = Vector2(80.0, 20.0)
	var f0_up := InputEventScreenTouch.new()
	f0_up.index = 0
	f0_up.pressed = false
	f0_up.position = Vector2(24.0, 20.0)
	var f1_up := InputEventScreenTouch.new()
	f1_up.index = 1
	f1_up.pressed = false
	f1_up.position = Vector2(84.0, 20.0)
	ov._input(f0_dn)
	ov._input(f1_dn)
	ov._input(f0_up)
	ov._input(f1_up)
	if ov._audio_open:
		failures.append("two-finger tap must close audio settings modal")

	# Blank-area double-tap closes modal.
	ov.open_audio_settings(100, {"bgm": 5, "bgs": 5, "se": 5, "muted": false})
	var b1_dn := InputEventScreenTouch.new()
	b1_dn.index = 0
	b1_dn.pressed = true
	b1_dn.position = Vector2(12.0, 12.0)
	var b1_up := InputEventScreenTouch.new()
	b1_up.index = 0
	b1_up.pressed = false
	b1_up.position = Vector2(12.0, 12.0)
	ov._input(b1_dn)
	ov._input(b1_up)
	if not ov._audio_open:
		failures.append("single blank tap must not close modal")
	ov._input(b1_dn)
	ov._input(b1_up)
	if ov._audio_open:
		failures.append("blank-area double-tap must close modal")

	# PC right-click closes modal.
	ov.set_touch_ui_enabled(false)
	ov.open_audio_settings(100, {"bgm": 5, "bgs": 5, "se": 5, "muted": false})
	var rmb := InputEventMouseButton.new()
	rmb.button_index = MOUSE_BUTTON_RIGHT
	rmb.pressed = true
	ov._input(rmb)
	if ov._audio_open:
		failures.append("PC right-click must close audio settings modal")

	remove_child(ov)
	ov.queue_free()


func _test_display_fps_tiers_pacing_and_low_power_prefs(failures: Array[String]) -> void:
	var tier_cases: Array = [
		[60.0, [60, 30, 15]],
		[75.0, [60, 30, 15]],
		[88.4, [60, 30, 15]],
		[88.5, [90, 60, 30, 15]],
		[90.0, [90, 60, 30, 15]],
		[100.0, [90, 60, 30, 15]],
		[118.4, [90, 60, 30, 15]],
		[118.5, [120, 90, 60, 30, 15]],
		[119.88, [120, 90, 60, 30, 15]],
		[144.0, [120, 90, 60, 30, 15]],
		[240.0, [120, 90, 60, 30, 15]],
		[-1.0, [60, 30, 15]],
		[0.0, [60, 30, 15]],
		[NAN, [60, 30, 15]],
	]
	for entry in tier_cases:
		var hz := float(entry[0])
		var expected: Array = entry[1]
		var got := DisplayAndHotkeyPrefs.available_fps_tiers(hz)
		if got != expected:
			failures.append("available_fps_tiers(%s) expected %s got %s" % [str(hz), str(expected), str(got)])

	var tmp_dir := OS.get_user_data_dir().path_join("fps_prefs_test")
	DirAccess.make_dir_recursive_absolute(tmp_dir)
	var legacy_path := tmp_dir.path_join("legacy_display.cfg")
	for pair in [[0, 60], [1, 30], [2, 15]]:
		var f := FileAccess.open(legacy_path, FileAccess.WRITE)
		f.store_string("[display]\nperf_tier=%d\n" % int(pair[0]))
		f.close()
		var p := DisplayAndHotkeyPrefs.new()
		p.load_display_settings(null, null, null, legacy_path, true)
		if p.preferred_target_fps != int(pair[1]) or p.target_fps() != int(pair[1]):
			failures.append("legacy perf_tier=%d must migrate to %d fps (got pref=%d eff=%d)" % [
				int(pair[0]), int(pair[1]), p.preferred_target_fps, p.target_fps()
			])

	var clamp_prefs := DisplayAndHotkeyPrefs.new()
	clamp_prefs.refresh_rate_override_hz = 144.0
	clamp_prefs.set_preferred_target_fps(120)
	if clamp_prefs.effective_target_fps() != 120:
		failures.append("144 Hz must allow 120 fps (got %d)" % clamp_prefs.effective_target_fps())
	clamp_prefs.refresh_rate_override_hz = 100.0
	if clamp_prefs.effective_target_fps() != 90 or clamp_prefs.preferred_target_fps != 120:
		failures.append("moving to 100 Hz must clamp 120 -> 90 while keeping preferred=120 (got eff=%d pref=%d)" % [
			clamp_prefs.effective_target_fps(), clamp_prefs.preferred_target_fps
		])
	clamp_prefs.refresh_rate_override_hz = 60.0
	if clamp_prefs.effective_target_fps() != 60:
		failures.append("moving to 60 Hz must clamp 120 -> 60 (got %d)" % clamp_prefs.effective_target_fps())
	clamp_prefs.refresh_rate_override_hz = 144.0
	if clamp_prefs.effective_target_fps() != 120:
		failures.append("moving back to 144 Hz must restore 120 fps (got %d)" % clamp_prefs.effective_target_fps())

	# Per-frame target/label lookups must resolve from the cached refresh rate, not query the OS each frame.
	var cache_prefs := DisplayAndHotkeyPrefs.new()
	cache_prefs._last_refresh_hz = 144.0
	cache_prefs.set_preferred_target_fps(120)
	if cache_prefs.current_refresh_rate_hz() != 144.0 or cache_prefs.target_fps() != 120:
		failures.append("cached 144 Hz must resolve 120 fps without a display query (hz=%s fps=%d)" % [
			str(cache_prefs.current_refresh_rate_hz()), cache_prefs.target_fps()
		])
	if cache_prefs.perf_label() != "极高 (120 fps)":
		failures.append("cached 144 Hz must drive perf_label (got %s)" % cache_prefs.perf_label())
	cache_prefs._last_refresh_hz = 60.0
	if cache_prefs.target_fps() != 60 or cache_prefs.perf_label() != "高 (60 fps)":
		failures.append("refreshed 60 Hz cache must clamp 120 -> 60 (fps=%d label=%s)" % [
			cache_prefs.target_fps(), cache_prefs.perf_label()
		])
	cache_prefs.refresh_rate_override_hz = 90.0
	if cache_prefs.current_refresh_rate_hz() != 90.0 or cache_prefs.target_fps() != 90:
		failures.append("refresh_rate_override_hz must win over the cached rate (hz=%s fps=%d)" % [
			str(cache_prefs.current_refresh_rate_hz()), cache_prefs.target_fps()
		])
	cache_prefs.refresh_rate_override_hz = -1.0
	cache_prefs._last_refresh_hz = 144.0
	if cache_prefs.update_refresh_rate_cache() != 60.0 or cache_prefs._last_refresh_hz != 60.0:
		failures.append("update_refresh_rate_cache() must resample the headless 60 Hz fallback into the cache")

	# The tier and label lookups are cached per frame, so a cached read has to
	# return the same value and every tier or refresh rate change has to drop it.
	var tier_cache := DisplayAndHotkeyPrefs.new()
	tier_cache.refresh_rate_override_hz = 144.0
	tier_cache.set_preferred_target_fps(120)
	var cached_label := str(DisplayAndHotkeyPrefs.FPS_TIER_LABELS[120])
	if tier_cache.effective_target_fps() != 120 or tier_cache.perf_label() != cached_label:
		failures.append("cached 144 Hz tier must resolve 120 fps (fps=%d label=%s)" % [
			tier_cache.effective_target_fps(), tier_cache.perf_label()
		])
	if tier_cache.effective_target_fps() != 120 or tier_cache.perf_label() != cached_label:
		failures.append("repeated cached tier reads must stay stable")
	tier_cache.set_preferred_target_fps(60)
	if tier_cache.effective_target_fps() != 60 or tier_cache.perf_label() != str(DisplayAndHotkeyPrefs.FPS_TIER_LABELS[60]):
		failures.append("changing the preferred tier must invalidate the cached tier and label (fps=%d label=%s)" % [
			tier_cache.effective_target_fps(), tier_cache.perf_label()
		])
	tier_cache.refresh_rate_override_hz = 60.0
	tier_cache.set_preferred_target_fps(120)
	if tier_cache.effective_target_fps() != 60:
		failures.append("a 60 Hz refresh must clamp the cached tier to 60 fps (got %d)" % tier_cache.effective_target_fps())
	tier_cache.gamepad_cursor_sensitivity = 1.25
	if tier_cache.gamepad_sensitivity_label() != "1.25x":
		failures.append("gamepad sensitivity label must format 1.25 as 1.25x (got %s)" % tier_cache.gamepad_sensitivity_label())
	tier_cache.gamepad_cursor_sensitivity = 1.0
	if tier_cache.gamepad_sensitivity_label() != "1.0x":
		failures.append("gamepad sensitivity label must be invalidated on change (got %s)" % tier_cache.gamepad_sensitivity_label())

	# Cycle order on 100 Hz excludes 120; 240 Hz includes both 120 and 90.
	clamp_prefs.refresh_rate_override_hz = 100.0
	clamp_prefs.set_preferred_target_fps(60)
	var seq_100: Array[int] = [
		clamp_prefs.cycle_target_fps(),
		clamp_prefs.cycle_target_fps(),
		clamp_prefs.cycle_target_fps(),
		clamp_prefs.cycle_target_fps(),
	]
	if seq_100 != [30, 15, 90, 60]:
		failures.append("100 Hz FPS cycle must exclude 120 (got %s)" % str(seq_100))
	clamp_prefs.refresh_rate_override_hz = 240.0
	clamp_prefs.set_preferred_target_fps(60)
	var seq_240: Array[int] = [
		clamp_prefs.cycle_target_fps(),
		clamp_prefs.cycle_target_fps(),
		clamp_prefs.cycle_target_fps(),
		clamp_prefs.cycle_target_fps(),
		clamp_prefs.cycle_target_fps(),
	]
	if seq_240 != [30, 15, 120, 90, 60]:
		failures.append("240 Hz FPS cycle must include 120 and 90 (got %s)" % str(seq_240))

	# Frame pacing policy matrix.
	var pol_match := DisplayAndHotkeyPrefs.compute_frame_pacing_policy(60, 60.0, true, true, false)
	if int(pol_match["vsync_mode"]) != DisplayServer.VSYNC_DISABLED or int(pol_match["engine_max_fps"]) != 0 or not bool(pol_match["use_win_pacer"]):
		failures.append("60 Hz Windows windowed @ 60 fps must use DWM VSYNC_DISABLED + WindowsFramePacing (got %s)" % str(pol_match))
	var pol_60_excl := DisplayAndHotkeyPrefs.compute_frame_pacing_policy(60, 60.0, true, true, true)
	if int(pol_60_excl["vsync_mode"]) != DisplayServer.VSYNC_ENABLED or int(pol_60_excl["engine_max_fps"]) != 0 or bool(pol_60_excl["use_win_pacer"]):
		failures.append("60 Hz exclusive fullscreen @ 60 fps must hand pacing to hardware VSync with max_fps=0 (got %s)" % str(pol_60_excl))
	var pol_60_nonwin := DisplayAndHotkeyPrefs.compute_frame_pacing_policy(60, 60.0, false, true, false)
	if int(pol_60_nonwin["vsync_mode"]) != DisplayServer.VSYNC_ENABLED or int(pol_60_nonwin["engine_max_fps"]) != 0 or bool(pol_60_nonwin["use_win_pacer"]):
		failures.append("60 Hz non-Windows desktop @ 60 fps must keep hardware VSync with max_fps=0 (got %s)" % str(pol_60_nonwin))
	var pol_240_win := DisplayAndHotkeyPrefs.compute_frame_pacing_policy(60, 240.0, true, true, false)
	if int(pol_240_win["vsync_mode"]) != DisplayServer.VSYNC_DISABLED or int(pol_240_win["engine_max_fps"]) != 0 or not bool(pol_240_win["use_win_pacer"]):
		failures.append("240 Hz Windows windowed @ 60 fps must use DWM VSYNC_DISABLED + WindowsFramePacing (got %s)" % str(pol_240_win))
	var pol_240_excl := DisplayAndHotkeyPrefs.compute_frame_pacing_policy(60, 240.0, true, true, true)
	if int(pol_240_excl["vsync_mode"]) != DisplayServer.VSYNC_ENABLED or int(pol_240_excl["engine_max_fps"]) != 60 or bool(pol_240_excl["use_win_pacer"]):
		failures.append("exclusive fullscreen must keep safe VSYNC_ENABLED (got %s)" % str(pol_240_excl))
	var pol_30 := DisplayAndHotkeyPrefs.compute_frame_pacing_policy(30, 240.0, true, true, false)
	if int(pol_30["vsync_mode"]) != DisplayServer.VSYNC_ENABLED or int(pol_30["engine_max_fps"]) != 30 or bool(pol_30["use_win_pacer"]):
		failures.append("30 fps power-saving tier must keep VSYNC_ENABLED + max_fps=30 (got %s)" % str(pol_30))
	var pol_mob := DisplayAndHotkeyPrefs.compute_frame_pacing_policy(120, 120.0, false, false, false)
	if int(pol_mob["vsync_mode"]) != DisplayServer.VSYNC_ENABLED or int(pol_mob["engine_max_fps"]) != 0 or bool(pol_mob["use_win_pacer"]):
		failures.append("mobile platform with matching refresh rate must keep VSYNC_ENABLED + max_fps=0 (got %s)" % str(pol_mob))
	var pol_mob_high_hz := DisplayAndHotkeyPrefs.compute_frame_pacing_policy(60, 120.0, false, false, false)
	if int(pol_mob_high_hz["vsync_mode"]) != DisplayServer.VSYNC_ENABLED or int(pol_mob_high_hz["engine_max_fps"]) != 60 or bool(pol_mob_high_hz["use_win_pacer"]):
		failures.append("mobile platform with higher refresh rate must keep VSYNC_ENABLED + max_fps=target (got %s)" % str(pol_mob_high_hz))

	# Platform defaults and persistence roundtrip for target_fps & low_power_idle_throttle.
	var desktop_prefs := DisplayAndHotkeyPrefs.new()
	desktop_prefs.platform_mobile_override = 0
	var missing_path := tmp_dir.path_join("does_not_exist.cfg")
	DirAccess.remove_absolute(missing_path)
	desktop_prefs.load_display_settings(null, null, null, missing_path, true)
	if desktop_prefs.low_power_idle_throttle:
		failures.append("desktop default low_power_idle_throttle must be false")
	var mobile_prefs := DisplayAndHotkeyPrefs.new()
	mobile_prefs.platform_mobile_override = 1
	mobile_prefs.load_display_settings(null, null, null, missing_path, true)
	if not mobile_prefs.low_power_idle_throttle:
		failures.append("mobile default low_power_idle_throttle must be true")

	var rt_path := tmp_dir.path_join("roundtrip_display.cfg")
	desktop_prefs.set_preferred_target_fps(120)
	desktop_prefs.low_power_idle_throttle = true
	desktop_prefs.save_display_settings(null, rt_path, true)
	var reloaded := DisplayAndHotkeyPrefs.new()
	reloaded.platform_mobile_override = 0
	reloaded.refresh_rate_override_hz = 240.0
	reloaded.load_display_settings(null, null, null, rt_path, true)
	if reloaded.preferred_target_fps != 120 or reloaded.target_fps() != 120 or not reloaded.low_power_idle_throttle:
		failures.append("target_fps=120 and low_power_idle_throttle=true must persist across reload (fps=%d low=%s)" % [
			reloaded.target_fps(), str(reloaded.low_power_idle_throttle)
		])
	DirAccess.remove_absolute(legacy_path)
	DirAccess.remove_absolute(rt_path)
	DirAccess.remove_absolute(tmp_dir)

	# WindowsFramePacing Acquire/Release/ResetSchedule must be idempotent and leak-free.
	var pacer_script := load("res://presentation/WindowsFramePacing.cs")
	if pacer_script != null:
		var pacer: RefCounted = pacer_script.new()
		var acquired := bool(pacer.call("Acquire"))
		if DisplayAndHotkeyPrefs.is_windows_platform() and not acquired:
			failures.append("WindowsFramePacing.Acquire() must succeed on Windows")
		pacer.call("ResetSchedule")
		pacer.call("Release")
		pacer.call("Release")
		if bool(pacer.get("IsActive")):
			failures.append("WindowsFramePacing.Release() must deactivate timer period")

	# Platform-specific FPS tiers: iOS ProMotion (120/80, no 90) and Android native mode lists.
	if DisplayAndHotkeyPrefs.available_fps_tiers(120.0, "ios") != [120, 80, 60, 30, 15]:
		failures.append("iOS 120 Hz must expose [120, 80, 60, 30, 15], got %s" % str(DisplayAndHotkeyPrefs.available_fps_tiers(120.0, "ios")))
	if DisplayAndHotkeyPrefs.available_fps_tiers(60.0, "ios") != [60, 30, 15]:
		failures.append("iOS 60 Hz must expose [60, 30, 15], got %s" % str(DisplayAndHotkeyPrefs.available_fps_tiers(60.0, "ios")))
	if DisplayAndHotkeyPrefs.clamp_target_fps_to_refresh(90, 120.0, "ios") != 80:
		failures.append("iOS ProMotion must clamp legacy 90 fps down to 80 fps")
	if DisplayAndHotkeyPrefs.clamp_target_fps_to_refresh(90, 60.0, "ios") != 60:
		failures.append("iOS 60 Hz must clamp legacy 90 fps down to 60 fps")
	if str(DisplayAndHotkeyPrefs.FPS_TIER_LABELS.get(80, "")) != "高刷 (80 fps)":
		failures.append("80 fps tier label must be '高刷 (80 fps)'")

	var ios_bridge_stub_script := GDScript.new()
	ios_bridge_stub_script.source_code = "extends RefCounted\nvar max_hz := 120\nfunc GetMaxSupportedRefreshRateHz() -> int:\n\treturn max_hz\n"
	ios_bridge_stub_script.reload()
	var ios_prefs := DisplayAndHotkeyPrefs.new()
	ios_prefs.platform_kind_override = "ios"
	ios_prefs.screen_refresh_rate_override_hz = 60.0
	ios_prefs.ios_refresh_bridge_override = ios_bridge_stub_script.new()
	ios_prefs.update_refresh_rate_cache()
	if ios_prefs.available_tiers_for_current_screen() != [120, 80, 60, 30, 15]:
		failures.append("iOS bridge 120 Hz fallback must unlock [120, 80, 60, 30, 15], got %s" % str(ios_prefs.available_tiers_for_current_screen()))
	ios_prefs.set_preferred_target_fps(80)
	if ios_prefs.effective_target_fps() != 80 or ios_prefs.perf_label() != "高刷 (80 fps)":
		failures.append("iOS ProMotion must select 80 fps tier cleanly (fps=%d label=%s)" % [ios_prefs.effective_target_fps(), ios_prefs.perf_label()])

	var android_stub_script := GDScript.new()
	android_stub_script.source_code = (
		"extends RefCounted\n"
		+ "var rates := PackedFloat32Array([120.0, 60.0])\n"
		+ "var applied_targets: Array[int] = []\n"
		+ "func getSupportedRefreshRates() -> PackedFloat32Array:\n\treturn rates\n"
		+ "func setTargetFrameRate(target_fps: int) -> bool:\n\tapplied_targets.append(target_fps)\n\treturn true\n"
	)
	android_stub_script.reload()

	# Android 60/120 panel must expose [120, 60, 30, 15] without 90.
	var android_60_120 := DisplayAndHotkeyPrefs.new()
	android_60_120.platform_kind_override = "android"
	android_60_120.screen_refresh_rate_override_hz = 60.0
	var stub_60_120: RefCounted = android_stub_script.new()
	stub_60_120.rates = PackedFloat32Array([120.0, 60.0])
	android_60_120.android_plugin_override = stub_60_120
	android_60_120.update_refresh_rate_cache()
	if android_60_120.available_tiers_for_current_screen() != [120, 60, 30, 15]:
		failures.append("Android 60/120 panel must exclude 90 tier, got %s" % str(android_60_120.available_tiers_for_current_screen()))
	android_60_120.set_preferred_target_fps(90)
	if android_60_120.effective_target_fps() != 60:
		failures.append("Android 60/120 panel must clamp 90 -> 60 (got %d)" % android_60_120.effective_target_fps())

	# Android 60/90/120 LTPO panel: instantaneous drop to 60/10 Hz must not snap active 120 fps back to 60.
	var android_ltpo := DisplayAndHotkeyPrefs.new()
	android_ltpo.platform_kind_override = "android"
	android_ltpo.screen_refresh_rate_override_hz = 60.0
	var stub_ltpo: RefCounted = android_stub_script.new()
	stub_ltpo.rates = PackedFloat32Array([120.0, 90.0, 60.0])
	android_ltpo.android_plugin_override = stub_ltpo
	android_ltpo.update_refresh_rate_cache()
	if android_ltpo.available_tiers_for_current_screen() != [120, 90, 60, 30, 15]:
		failures.append("Android 60/90/120 panel must expose [120, 90, 60, 30, 15], got %s" % str(android_ltpo.available_tiers_for_current_screen()))
	android_ltpo.set_preferred_target_fps(120)
	android_ltpo.apply_performance_tier()
	if stub_ltpo.applied_targets != [120]:
		failures.append("Android apply_performance_tier must call setTargetFrameRate(120), got %s" % str(stub_ltpo.applied_targets))
	# Repeated apply without change skips redundant JNI call; forced focus/resume sync re-applies.
	android_ltpo.apply_performance_tier(true, false)
	if stub_ltpo.applied_targets != [120]:
		failures.append("Android repeated apply with same target should not spam setTargetFrameRate, got %s" % str(stub_ltpo.applied_targets))
	android_ltpo.apply_performance_tier(true, true)
	if stub_ltpo.applied_targets != [120, 120]:
		failures.append("Android forced resume/focus sync must re-call setTargetFrameRate(120), got %s" % str(stub_ltpo.applied_targets))
	# LTPO drops instantaneous screen refresh rate to 10 Hz: hardware mode ceiling keeps 120 fps intact.
	android_ltpo.screen_refresh_rate_override_hz = 10.0
	var resampled_hz := android_ltpo.update_refresh_rate_cache()
	if resampled_hz < 119.5 or android_ltpo.effective_target_fps() != 120:
		failures.append("Android LTPO drop to 10 Hz must not clamp active 120 fps (hz=%s fps=%d)" % [str(resampled_hz), android_ltpo.effective_target_fps()])
	# Idle throttle lowers native rate temporarily without mutating preferred_target_fps, then wake restores 120.
	android_ltpo.sync_android_target_frame_rate(15)
	if android_ltpo.preferred_target_fps != 120:
		failures.append("idle native frame rate sync must not overwrite preferred_target_fps")
	android_ltpo.apply_performance_tier()
	if stub_ltpo.applied_targets != [120, 120, 15, 120]:
		failures.append("idle throttle -> wake must sync 15 then restore 120, got %s" % str(stub_ltpo.applied_targets))

	# Android without plugin safely falls back to instantaneous screen refresh rate.
	var android_no_plugin := DisplayAndHotkeyPrefs.new()
	android_no_plugin.platform_kind_override = "android"
	android_no_plugin.refresh_rate_override_hz = 120.0
	if android_no_plugin.available_tiers_for_current_screen() != [120, 90, 60, 30, 15]:
		failures.append("Android fallback without plugin must use refresh_hz tiers, got %s" % str(android_no_plugin.available_tiers_for_current_screen()))

	# Android setTargetFrameRate failure must not cache _last_android_applied_fps and must retry.
	var fail_once_script := GDScript.new()
	fail_once_script.source_code = (
		"extends RefCounted\n"
		+ "var rates := PackedFloat32Array([120.0, 60.0])\n"
		+ "var next_result := false\n"
		+ "var calls: Array[int] = []\n"
		+ "func getSupportedRefreshRates() -> PackedFloat32Array:\n\treturn rates\n"
		+ "func setTargetFrameRate(target_fps: int) -> bool:\n\tcalls.append(target_fps)\n\treturn next_result\n"
	)
	fail_once_script.reload()
	var android_retry := DisplayAndHotkeyPrefs.new()
	android_retry.platform_kind_override = "android"
	android_retry.screen_refresh_rate_override_hz = 60.0
	var retry_stub: RefCounted = fail_once_script.new()
	android_retry.android_plugin_override = retry_stub
	android_retry.update_refresh_rate_cache()
	android_retry.set_preferred_target_fps(120)
	android_retry.apply_performance_tier()
	if retry_stub.calls != [120] or android_retry._last_android_applied_fps != -1:
		failures.append("failed Android setTargetFrameRate must keep _last_android_applied_fps=-1 for retry (calls=%s cached=%d)" % [str(retry_stub.calls), android_retry._last_android_applied_fps])
	retry_stub.next_result = true
	android_retry.apply_performance_tier()
	if retry_stub.calls != [120, 120] or android_retry._last_android_applied_fps != 120:
		failures.append("subsequent Android apply_performance_tier must retry and cache 120 on success (calls=%s cached=%d)" % [str(retry_stub.calls), android_retry._last_android_applied_fps])

	var previous_cap := Engine.max_fps
	android_retry.set_preferred_target_fps(60)
	retry_stub.rates = PackedFloat32Array([60.0, 120.0])
	for sample in [[60.0, true, 0], [120.0, true, 0], [120.0, false, 60], [60.0, false, 0]]:
		android_retry.screen_refresh_rate_override_hz = sample[0]
		retry_stub.next_result = sample[1]
		var policy := android_retry.apply_performance_tier(true, true)
		if android_retry.max_supported_refresh_rate_hz() != 120.0 or android_retry.active_refresh_rate_hz() != sample[0] \
				or retry_stub.calls.back() != 60 or policy.vsync_mode != DisplayServer.VSYNC_ENABLED \
				or policy.engine_max_fps != sample[2] or Engine.max_fps != sample[2]:
			failures.append("Android active Hz, native lock and FPS cap %s produced %s" % [sample, policy])
	for target in [15, 30]:
		var policy := DisplayAndHotkeyPrefs.compute_frame_pacing_policy(target, 120.0, false, false, false, true)
		if policy.engine_max_fps != target:
			failures.append("Android native rate reset must retain the %d fps engine cap" % target)
	Engine.max_fps = previous_cap


func _test_mobile_viewport_coordinates(script: GDScript, failures: Array[String]) -> void:
	var prefs := DisplayAndHotkeyPrefs.new()
	var win := Window.new()
	win.size = Vector2i(3168, 1440)
	win.content_scale_mode = Window.CONTENT_SCALE_MODE_CANVAS_ITEMS
	win.content_scale_aspect = Window.CONTENT_SCALE_ASPECT_EXPAND
	win.content_scale_stretch = Window.CONTENT_SCALE_STRETCH_FRACTIONAL
	win.content_scale_size = Vector2i(2048, 1152)
	win.content_scale_factor = 2.0
	prefs.platform_kind_override = "desktop"
	prefs.apply_mobile_viewport_scaling(win)
	if win.content_scale_mode != Window.CONTENT_SCALE_MODE_CANVAS_ITEMS or win.content_scale_factor != 2.0 \
			or win.content_scale_aspect != Window.CONTENT_SCALE_ASPECT_EXPAND or win.content_scale_size != Vector2i(2048, 1152):
		failures.append("desktop scaling must preserve the window's canvas, aspect, resolution and scale")
	prefs.platform_kind_override = "android"
	win.content_scale_mode = Window.CONTENT_SCALE_MODE_VIEWPORT
	prefs.apply_mobile_viewport_scaling(win)
	add_child(win)
	var base := Vector2i(1024, 576)
	if win.content_scale_mode != Window.CONTENT_SCALE_MODE_CANVAS_ITEMS or win.content_scale_factor != 1.0 \
			or win.content_scale_aspect != Window.CONTENT_SCALE_ASPECT_KEEP or win.content_scale_size != base \
			or win.get_visible_rect().size != Vector2(base):
		failures.append("mobile text and input must use the 1024x576 design rect")
	var transform := win.get_final_transform()
	if not (transform * Vector2.ZERO).is_equal_approx(Vector2(304, 0)) \
			or not (transform * Vector2(base)).is_equal_approx(Vector2(2864, 1440)):
		failures.append("mobile aspect fit must preserve the centered 2560x1440 screen region")
	var insets := DisplayAndHotkeyPrefs.safe_area_insets(win.size, Rect2i(254, 25, 2560, 1365), base)
	if insets != {"left": 0.0, "top": 10.0, "right": 20.0, "bottom": 20.0}:
		failures.append("display cutouts must first exclude pillarboxes, then scale to design units: %s" % insets)
	for size in [base, Vector2i(2560, 1440)]:
		var capture := Image.create(size.x, size.y, false, Image.FORMAT_RGBA8)
		if script.crop_image_to_content_rect(capture, transform) != capture:
			failures.append("a viewport capture must not crop out the screen bars a second time")
	var router := InputRouter.new()
	win.add_child(router)
	var touch := InputEventScreenTouch.new()
	touch.pressed = true
	touch.position = Vector2(2700, 1290)
	win.push_input(touch, false)
	if not router.hover_position.is_equal_approx(Vector2(958.4, 516)):
		failures.append("physical status tap must reach the logical button without extra scaling")
	touch.pressed = false
	win.push_input(touch, false)
	var stage := PictureStage.new()
	win.add_child(stage)
	prefs.setup_mobile_scene(stage)
	var surface := prefs._mobile_scene_surface
	if surface.texture_filter != CanvasItem.TEXTURE_FILTER_LINEAR:
		failures.append("Fit-Linear must smooth the mobile scene at setup")
	prefs.scale_mode_idx = 1
	prefs.apply_scaling_mode(stage)
	if surface.texture_filter != CanvasItem.TEXTURE_FILTER_NEAREST:
		failures.append("switching to Fit-Nearest must update the existing mobile surface")
	prefs.scale_mode_idx = 2
	prefs.apply_scaling_mode(stage)
	if surface.texture_filter != CanvasItem.TEXTURE_FILTER_LINEAR:
		failures.append("switching back to Fit-Linear must restore mobile smoothing")
	var scene := stage.layer(PictureStage.LAYER_MAP).get_viewport() as SubViewport
	if scene == null or scene.size != base or not scene.gui_disable_input:
		failures.append("mobile map and scene must use a 1024x576 render target without input")
	stage.set_defer_render(true)
	for slot in [6200, 150, 318, 90]:
		stage.draw_picture(slot, 0, "<SQUARE>", "", [0, 20, 20, 1, 255, 0, 0, 100, 0], 0, 3)
	stage.set_defer_render(false)
	if stage.picture_node(150).get_viewport() != scene or stage.picture_node(90).get_index() >= stage.picture_node(150).get_index() \
			or stage.picture_node(318).get_viewport() != win or stage.picture_node(6200).get_viewport() != win \
			or stage.picture_node(318).get_index() >= stage.picture_node(6200).get_index():
		failures.append("scene art and native HUD must preserve slot order on both sides of the split")
	for row in 4:
		var center := Vector2(512, 110 + 108 * row)
		stage.draw_picture(12050 + 20 * row, 0, "<SQUARE>", "", [0, 520, 80, 1, 255, center.x, center.y, 100, 0], 1, 3)
		touch.position = transform * center
		touch.pressed = true
		win.push_input(touch, false)
		if GameSaveUiHitHelper.save_load_hit_slot(stage, router.hover_position) != row:
			failures.append("physical touch missed logical save row %d" % row)
		touch.pressed = false
		win.push_input(touch, false)

	var nearest_stage := PictureStage.new()
	win.add_child(nearest_stage)
	prefs.scale_mode_idx = 1
	prefs.setup_mobile_scene(nearest_stage)
	surface = prefs._mobile_scene_surface
	if surface.texture_filter != CanvasItem.TEXTURE_FILTER_NEAREST:
		failures.append("Fit-Nearest must use nearest sampling at mobile scene setup")
	prefs.scale_mode_idx = 0
	var nearest_scene := prefs._mobile_scene_viewport
	nearest_scene.render_target_update_mode = SubViewport.UPDATE_DISABLED
	win.size = base
	prefs.apply_scaling_mode(nearest_stage)
	if nearest_scene.render_target_update_mode != SubViewport.UPDATE_ONCE:
		failures.append("resizing below integer fit must refresh the mobile scene")
	if surface.texture_filter != CanvasItem.TEXTURE_FILTER_LINEAR:
		failures.append("Integer must use linear filtering below a 2x fit")
	nearest_scene.render_target_update_mode = SubViewport.UPDATE_DISABLED
	win.size = base * 2
	prefs.apply_scaling_mode(nearest_stage)
	if nearest_scene.render_target_update_mode != SubViewport.UPDATE_ONCE:
		failures.append("resizing to integer fit must refresh the mobile scene")
	if surface.texture_filter != CanvasItem.TEXTURE_FILTER_NEAREST:
		failures.append("Integer must restore nearest filtering when 2x fits")
	win.free()


func _test_transfer_mod_manager(root: Variant, mods_dir: String, failures: Array[String]) -> void:
	var previous := OS.get_environment("LWSMF_MODS_DIR")
	OS.set_environment("LWSMF_MODS_DIR", mods_dir)
	var bridge: Object = root.mod_vfs
	var profile: String = bridge.ScriptProfileHash
	if root.overlays._mods_bridge != null or profile.is_empty():
		failures.append("first transfer visit must start with a mounted script profile and an unopened Mod Manager")
	root.open_save_transfer()
	var button: Button
	for child in root.overlays._transfer_main_view.find_children("*", "Button", true, false):
		if child.text == "Mod 管理":
			button = child
			break
	if button == null or not root.overlays.save_transfer_open():
		failures.append("Save Transfer must offer the Mod Manager button")
	else:
		button.pressed.emit()
		if root.overlays.save_transfer_open() or not root.overlays.mod_manager_open():
			failures.append("the Mod Manager button must switch away from Save Transfer")
		if root.overlays._mods_bridge != bridge or bridge.MountedModCount != 1 \
				or not root.overlays._mods_summary_label.text.contains(profile):
			failures.append("the first Mod Manager visit from Save Transfer must show the live mounted profile")
	root.overlays.close_non_fault_modals()
	OS.set_environment("LWSMF_MODS_DIR", previous)


func _test_preview_deletion(root: Variant, path: String, failures: Array[String]) -> void:
	root._on_pro_feature(0, 0, path)
	if root.assets.texture(path) == null:
		failures.append("the preview must finish decoding before the deletion probe")
	root.stage.draw_picture(12502, 0, path, "", [0, 1, 1, 1, 255, 855, 430, 25], 1, 0)
	var pointer := Vector2(855, 474)
	root.stage.begin_picture_state_snapshot(root.vm, pointer)
	root.vm.SetPointer(pointer.x, pointer.y)
	var probe := _PresentationProbe.new()
	var answers: PackedInt32Array = probe.ProbeThumbnailDeletion(root.vm, path)
	probe.free()
	if answers != PackedInt32Array([1, 256, 144, 0, 0, 0, 1]) or root.stage.picture_rect(12502).has_area():
		failures.append("thumbnail deletion must clear the same-step hit and dimensions but retain slot 12502 (got %s)" % str(answers))
	if FileAccess.file_exists(root.session.SaveDirectory.path_join(path.get_file())):
		failures.append("opcode 1000 must delete the probed preview file")
	root.stage.draw_picture(12502, 2, "", "", [0])


func _test_map_picture_cancellation(script: GDScript, failures: Array[String]) -> void:
	var root = script.new()
	add_child(root)
	var probe := _PresentationProbe.new()
	probe.QueueHudDraw(root.vm)
	probe.QueueHudErase(root.vm)
	root._flush_pending_pictures()
	if root.stage._pending_pictures.size() != 1 or root.stage.picture_text(6000) != "HUD":
		failures.append("the HUD and its delayed erase must both reach the stage before teleport")
	root.session.QueueTeleport(0, 1, 5, 5, 0)
	root.advance_frame()
	if root.session.MapId != 1005 or not root.stage._pending_pictures.is_empty() or root.stage.picture_text(6000) != "HUD":
		failures.append("an ordinary map change must cancel the erase and retain the HUD")
	probe.QueueHudDraw(root.vm)
	if not root.vm.HasQueuedPictureForSlot(6000):
		failures.append("the first post-teleport HUD draw must reach the stage")
	root._flush_pending_pictures()
	for tick in 3:
		root.advance_frame()
	probe.QueueHudDraw(root.vm)
	if root.vm.HasQueuedPictureForSlot(6000) or root.stage.picture_text(6000) != "HUD":
		failures.append("deduplicated HUD draws must stay visible beyond the cancelled erase deadline")
	root.router.mouse_seen = true
	root.router.hover_position = Vector2(0.5, 4.5)
	probe.QueueHudHitPoll(root.vm)
	root.advance_frame()
	if not root.vm.SnapshotHitMatched() or root.vm.HasSnapshotPolledHits() \
			or not root.stage._polled_hit_slots.has(6000) or not root.stage.had_hit_match_this_frame():
		failures.append("advance_frame must merge the VM snapshot hit into the stage in the same frame")
	probe.free()
	root.free()


func _static_script_dependencies(script: Script, seen: Dictionary) -> void:
	if seen.has(script.resource_path):
		return
	seen[script.resource_path] = true
	if script.get_base_script() != null:
		_static_script_dependencies(script.get_base_script(), seen)
	for value in script.get_script_constant_map().values():
		if value is Script:
			_static_script_dependencies(value, seen)


func _test_lazy_title_helpers(script: GDScript, failures: Array[String]) -> void:
	var dependencies := {}
	_static_script_dependencies(script, dependencies)
	var deferred := preload("res://presentation_gd/DeferredScripts.gd")
	if not dependencies.has(deferred.resource_path):
		failures.append("GameRoot must reference the deferred script registry")
	if deferred.source_code.contains("preload("):
		failures.append("the deferred script registry must not preload feature scripts")
	for feature in ["SetupWizard", "MobileDataBootstrap", "PlayOverlays", "CrashFlightRecorder",
			"GamepadCursorOverlay", "GameSafeBootAndModHelper", "GameSaveUiHitHelper",
			"GameDiagnosticsHelper", "GameImportAndSaveFlowHelper", "SaveTransferArchive",
			"LanTransferPanelHelper", "NativeFilePickerHelper", "QrCodeGenerator"]:
		var path := "res://presentation_gd/%s.gd" % feature
		if not deferred.source_code.contains(path) or dependencies.has(path):
			failures.append("%s must load through DeferredScripts outside the static GameRoot graph" % feature)
	for feature in ["WindowIcons", "WindowsFramePacing", "ImportStagingQueue", "IosFilePickerBridge",
			"ModVfsBridge", "LanSaveUploadServer", "LanPeerDiscovery", "LanPeerClient"]:
		var path := "res://presentation/%s.cs" % feature
		if not deferred.source_code.contains(path) or dependencies.has(path):
			failures.append("%s must stay outside the static GameRoot bridge graph" % feature)
	var root = script.new()
	if root._safe_boot_instance != null or root._import_save_instance != null:
		failures.append("constructing a root must leave boot and import helpers uninitialized")
	add_child(root)
	root.overlays.poll_lan_upload_server()
	root.overlays.poll_ios_file_picker()
	if root.overlays._lan_transfer_helper != null or root.overlays._native_file_picker_helper != null:
		failures.append("idle title polling must not initialize transfer helpers")
	root._on_virtual_cursor_updated(Vector2.ZERO, false, 0.0, false)
	if root._joy_connected_snapshot.is_empty() and root.gamepad_cursor != null:
		failures.append("a hidden cursor update must not create a gamepad overlay")
	root.router.joy_connection_notice.emit(true, "test")
	var cursor: CanvasLayer = root.gamepad_cursor
	root.router.joy_activity.emit(0)
	if cursor == null or root.gamepad_cursor != cursor:
		failures.append("gamepad connection and activity must share a single cursor")
	root.free()


class HeapCompactionProbe extends RefCounted:
	var calls := 0

	func CompactManagedHeap() -> void:
		calls += 1


class TitleWarmupProbe extends GameSettingsAndUxHelper:
	var canvas_calls := 0
	var leave_on_warmup := false

	func _warm_up_title_canvas(host: Node) -> void:
		canvas_calls += 1
		if leave_on_warmup:
			host.phase = "bedroom"


class TitleHost extends Node:
	var _boot_splash: Node
	var _boot_splash_fading: Node
	var _title_menu_cursor := -1
	var _prefs := DisplayAndHotkeyPrefs.new()
	var session := HeapCompactionProbe.new()
	var phase := "title"
	var frames := 90
	var faulted := false
	var helper := TitleWarmupProbe.new()

	func _init() -> void:
		_prefs.platform_kind_override = "android"


func _test_title_heap_compaction(script: GDScript, failures: Array[String]) -> void:
	var root = script.new()
	add_child(root)
	root._prefs.platform_kind_override = "desktop"
	root._on_title_first_frame_idle()
	if root._settings_ux._boot_heap_compacted:
		failures.append("desktop startup must not compact the Android heap")
	if not root._settings_ux._title_canvas_warmup_scheduled:
		failures.append("desktop title must schedule canvas warmup without a splash")
	if DisplayServer.get_name() == "headless" and BootSplashOverlay.warm_up_canvas(root):
		failures.append("headless startup must skip the canvas viewport")
	var desktop = root
	desktop.set_process(false)
	for tick in 90:
		desktop.advance_frame()
	root = script.new()
	add_child(root)
	root._prefs.platform_kind_override = "android"
	var splash := Control.new()
	root.add_child(splash)
	root._boot_splash = splash
	var logo := ImageTexture.create_from_image(Image.create(8, 8, false, Image.FORMAT_RGBA8))
	root.assets._store(AssetDB._tex_cache_key("SystemFile/logo.jpg"), logo, 256)
	root._on_title_first_frame_idle()
	root._boot_splash = null
	root._boot_splash_fading = splash
	if root._settings_ux._boot_heap_compacted:
		failures.append("title heap compaction must wait for the splash to leave the tree")
	if root._settings_ux._title_canvas_warmup_scheduled:
		failures.append("the canvas warmup delay must start after the splash exits")
	if not root.assets.has_cached("SystemFile/logo.jpg", "texture"):
		failures.append("the fading splash keeps its cached logo until exit")
	splash.free()
	if root.assets.has_cached("SystemFile/logo.jpg", "texture") or logo.get_size() != Vector2(8, 8):
		failures.append("splash exit releases the startup cache without invalidating live references")
	if root._settings_ux._boot_heap_compacted:
		failures.append("splash exit must not compact during the title logo fade")
	if not root._settings_ux._title_canvas_warmup_scheduled:
		failures.append("the title must schedule canvas warmup when the splash exits")
	# Keep the real-time timers within the headless runner's frame budget.
	var original_fps := Engine.max_fps
	Engine.max_fps = 60
	root.set_process(false)
	for tick in range(90):
		root.advance_frame()
	var active := TitleHost.new()
	var slow := TitleHost.new()
	var left := TitleHost.new()
	var detached := TitleHost.new()
	var fault := TitleHost.new()
	var skipped := TitleHost.new()
	var interrupted := TitleHost.new()
	var deleted := TitleHost.new()
	var hosts := [active, slow, left, detached, fault, skipped, interrupted, deleted]
	var fading := Control.new()
	add_child(fading)
	for host in hosts:
		add_child(host)
		host._boot_splash_fading = fading
		host.helper.schedule_title_canvas_warmup(host)
	fading.free()
	active.helper.schedule_title_canvas_warmup(active)
	slow.frames = 51
	left.phase = "newgame"
	remove_child(detached)
	fault.faulted = true
	skipped._title_menu_cursor = 0
	interrupted.helper.leave_on_warmup = true
	var deleted_helper := deleted.helper
	var deleted_session := deleted.session
	hosts.erase(deleted)
	deleted.queue_free()
	if active.helper.canvas_calls != 0 or active.session.calls != 0:
		failures.append("splash exit must only schedule title work")
	await get_tree().create_timer(1.0).timeout
	if active.helper.canvas_calls != 0 or active.session.calls != 0:
		failures.append("canvas and heap must stay idle throughout the title fade")
	await get_tree().create_timer(0.7).timeout
	if active.helper.canvas_calls != 1 or active.session.calls != 0:
		failures.append("the visible logo hold must warm the canvas before heap compaction")
	if slow.helper.canvas_calls != 0 or slow.session.calls != 0:
		failures.append("wall time alone cannot end a delayed title fade")
	slow.frames = 52
	await get_tree().create_timer(0.8).timeout
	for host in [active, slow]:
		if host.helper.canvas_calls != 1 or host.session.calls != 1:
			failures.append("the stable title must warm the canvas and compact exactly once")
	for host in [left, detached, fault, skipped]:
		if host.helper.canvas_calls != 0 or host.session.calls != 0:
			failures.append("abandoned title work must skip both deferred steps")
	if deleted_helper.canvas_calls != 0 or deleted_session.calls != 0:
		failures.append("deleting the host must cancel both deferred steps")
	if interrupted.helper.canvas_calls != 1 or interrupted.session.calls != 0:
		failures.append("leaving title between steps must cancel compaction")
	for host in hosts:
		host.free()
	Engine.max_fps = original_fps
	if desktop.phase != "title" or desktop._title_menu_cursor >= 0 or desktop._settings_ux._boot_heap_compacted:
		failures.append("desktop must stay on the title intro without compacting after both timers expire")
	desktop.free()
	if not root._settings_ux._boot_heap_compacted:
		failures.append("title heap compaction must run after the splash and logo fades")
	var probe := HeapCompactionProbe.new()
	root._settings_ux.compact_title_heap(probe, "title")
	if probe.calls != 0:
		failures.append("re-entering title must not rearm post-boot compaction")
	var helper := GameSettingsAndUxHelper.new()
	for phase in ["boot", "bedroom", "failed"]:
		helper.compact_title_heap(probe, phase)
	if probe.calls != 0:
		failures.append("compaction must not run before title or during gameplay")
	helper.compact_title_heap(probe, "title")
	helper.compact_title_heap(probe, "title")
	if probe.calls != 1:
		failures.append("the first stable title must compact exactly once")
	root.free()


class WindowedSafeBootRoot extends "res://presentation_gd/GameRoot.gd":
	func _should_use_boot_splash() -> bool:
		return true

	func _try_show_safe_boot_notice(_headless: bool) -> void:
		super._try_show_safe_boot_notice(false)


func _test_safe_boot_notice(script: GDScript, failures: Array[String]) -> void:
	var mods_dir := ProjectSettings.globalize_path("user://safe_boot_notice_mods")
	var previous := OS.get_environment("LWSMF_MODS_DIR")
	OS.set_environment("LWSMF_MODS_DIR", mods_dir)
	await _test_windowed_safe_boot_notice(true, failures)
	var bridge := ModVfsBridge.new()
	bridge.WriteSafeBootMarker(mods_dir)
	await _test_windowed_safe_boot_notice(false, failures)
	if bridge.HasSafeBootMarker(mods_dir):
		failures.append("safe boot must clear the previous startup marker")
	if DisplayServer.get_name() == "headless":
		var headless = script.new()
		headless._force_safe_boot_override = 1
		add_child(headless)
		if not headless.overlays.is_toast_active() or headless._modal_window_open():
			failures.append("headless safe boot must immediately show a toast without blocking")
		headless._process(headless.STEP)
		if headless.frames < 1 or headless.overlays.safe_boot_notice_open():
			failures.append("headless safe boot must keep advancing without a deferred modal")
		headless.free()
	OS.set_environment("LWSMF_MODS_DIR", previous)
	_remove_test_tree(mods_dir)


func _test_windowed_safe_boot_notice(manual: bool, failures: Array[String]) -> void:
	var trigger := "Shift" if manual else "stale Mod marker"
	var root := WindowedSafeBootRoot.new()
	root._force_safe_boot_override = int(manual)
	add_child(root)
	root.set_process(false)
	for tick in 4:
		if root.phase != "boot":
			break
		await get_tree().process_frame
	var splash := root._boot_splash
	if root.phase != "title" or not is_instance_valid(splash) or not root._safe_boot_triggered or root._safe_boot_manual != manual:
		failures.append("%s startup must reach title with the boot splash active" % trigger)
		root.free()
		return
	if root.frames != 0 or not root._is_boot_splash_blocking() or root._modal_window_open() or root._safe_boot_notice_shown:
		failures.append("safe boot must leave the first title tick unblocked")
	root._process(root.STEP)
	if root.frames != 1 or root._boot_splash != null or root.router.input_blocked or root._boot_splash_fading != splash:
		failures.append("safe boot must advance frame one, release input and start dismissing the splash")
		root.free()
		return
	if root.overlays.safe_boot_notice_open() or root._safe_boot_notice_shown:
		failures.append("the notice must wait for the splash fade to finish")
	await splash.tree_exited
	await get_tree().process_frame
	if not manual:
		root.open_backlog()
		root._process(root.STEP)
		if not root.backlog_open() or root._safe_boot_notice_shown:
			failures.append("a busy overlay must leave the safe-boot notice pending")
		root.close_backlog()
	root._process(root.STEP)
	if not root.overlays.safe_boot_notice_open() or not root._modal_window_open() or root.overlays._mods_safe_boot_manual != manual:
		failures.append("the %s safe-boot notice must open after the splash exits" % trigger)
	var paused_at := root.frames
	root._process(root.STEP)
	if root.frames != paused_at:
		failures.append("the visible safe-boot notice must pause the title")
	for pressed in [true, false]:
		var confirm := InputEventKey.new()
		confirm.keycode = KEY_ENTER
		confirm.pressed = pressed
		get_viewport().push_input(confirm)
	root._process(root.STEP)
	root._process(root.STEP)
	if root._modal_window_open() or not root._safe_boot_notice_shown or root.frames <= paused_at:
		failures.append("Enter must dismiss the notice once and let the title continue")
	root.free()


func _test_device_poll_intervals(script: GDScript, failures: Array[String]) -> void:
	var root = script.new()
	add_child(root)
	root._prefs.low_power_idle_throttle = false
	for platform in ["desktop", "android", "ios"]:
		root._prefs.platform_kind_override = platform
		for seconds in [1.0, 5.0]:
			root._audio_reconcile_timer = seconds - 0.125
			root._joy_heartbeat_timer = seconds - 0.125
			root._process(0.125)
			var expected: float = 0.0 if platform == "desktop" or seconds == 5.0 else seconds
			if root._audio_reconcile_timer != expected or (not root._is_headless() and root._joy_heartbeat_timer != expected):
				failures.append("%s device polls fired at the wrong interval after %s seconds" % [platform, seconds])
	root.free()


func _test_packed_step_parity(script: GDScript, failures: Array[String]) -> void:
	var fast = script.new()
	var split = script.new()
	add_child(fast)
	add_child(split)
	fast._profile_enabled = false
	split._profile_enabled = true
	if not fast._use_packed_vm_bridge or not fast._use_packed_key_eval:
		failures.append("the production frame loop must enable packed key evaluation")
	for frame in 32:
		for root in [fast, split]:
			root.router.hover_position = Vector2(200 + frame, 220)
			root.router.mouse_seen = true
			if frame == 10:
				root.router.trigger_action_pulse()
			root.advance_frame()
		if fast.frames != frame + 1 or fast.frames != split.frames or fast.phase != split.phase \
				or fast.faulted or split.faulted or fast.router.held_mask(true) != split.router.held_mask(true) \
				or fast.stage.picture_snapshots() != split.stage.picture_snapshots() \
				or fast.stage._states != split.stage._states or fast.stage._defer_render_depth != 0:
			failures.append("combined and profiled frame presentation diverged at frame %d" % frame)
			break
	if not fast.PROF.is_empty() or not split.PROF.has("stage_tick"):
		failures.append("profiling must retain separate VM, picture and stage timings")
	for root in [fast, split]:
		root.vm.StopAll()
		root.vm.SetSys(100, 31)
		root.vm.SetSys(101, 42)
		root.vm.SetSys(102, 53)
		root.vm.SetVar(357, 64)
		root.vm.StartEvent(131)
	for mask in [0, InputRouter.MASK_OK, InputRouter.MASK_CANCEL]:
		var packed: PackedInt32Array = fast.session.StepFramePacked(512, 230, true, false, false, -1, -1, mask, false, false, false)
		split.vm.BeginFrameInputWithKeyStatePacked(512, 230, true, false, false, -1, -1, mask, false, false, false)
		split.session.AdvanceFrame()
		var query: PackedInt32Array = split.vm.EndFrameQueryPacked()
		var summary: PackedInt32Array = split.session.EndFrameSessionPacked()
		if packed.size() != 16 or packed.slice(0, 10) != query or packed.slice(10, 14) != summary \
				or packed[14] != 0 or packed[15] != 0 or packed[10] != fast.session.Frames:
			failures.append("packed input observations, audio, save UI, deny mask and session must match both legacy queries")
		if fast.vm.ConsumeOkObserved() or fast.vm.ConsumeCancelObserved() or fast.vm.ConsumeWheelObserved():
			failures.append("packed observations must be consumed exactly once")
	fast.free()
	split.free()


class OverlaySyncProbe extends PlayOverlays:
	var updates := Vector3i.ZERO

	func update_save_page_bar(visible_flag: bool, in_title: bool, can_quick: bool = false) -> void:
		updates.x += 1
		super.update_save_page_bar(visible_flag, in_title, can_quick)

	func update_drawer_state(in_title: bool, can_quick: bool, perf_label: String, scale_label: String,
			tab_context: Variant = "hidden", auto_read_enabled: bool = false, auto_speed_label: String = "中",
			gamepad_swap: bool = false, gamepad_sens_label: String = "1.0x", low_power_label: String = "关") -> void:
		updates.y += 1
		super.update_drawer_state(in_title, can_quick, perf_label, scale_label, tab_context, auto_read_enabled,
			auto_speed_label, gamepad_swap, gamepad_sens_label, low_power_label)

	func sync_bg_resume_banner_visibility(allow_visible: bool) -> void:
		updates.z += 1
		super.sync_bg_resume_banner_visibility(allow_visible)


func _test_overlay_dirty_state(script: GDScript, failures: Array[String]) -> void:
	var root = script.new()
	add_child(root)
	var original: PlayOverlays = root.overlays
	var probe := OverlaySyncProbe.new()
	root.add_child(probe)
	root.overlays = probe
	probe.set_touch_ui_enabled(true)
	probe.show_bg_resume_banner()
	root._sync_mobile_and_overlay_state(0.0)
	for i in 30:
		root._sync_mobile_and_overlay_state(root.STEP)
	root._sync_mobile_and_overlay_state(0.0)
	if probe.updates != Vector3i.ONE or not probe.bg_resume_banner_visible():
		failures.append("static frames must skip all three overlay updates")
	probe.open_drawer()
	root._sync_mobile_and_overlay_state(0.0)
	if not root.router.sidebar_open_hint or not root.router.modal_open_hint or probe.bg_resume_banner_visible():
		failures.append("opening the drawer must immediately update router hints and hide resume")
	probe.close_drawer()
	root._sync_mobile_and_overlay_state(0.0)
	if not probe.bg_resume_banner_visible() or root.router.modal_open_hint:
		failures.append("closing the drawer must restore title resume immediately")
	root.phase = "bedroom"
	root._sync_mobile_and_overlay_state(0.0)
	if probe.bg_resume_banner_visible() or probe._drawer_quicksave_btn.disabled:
		failures.append("entering gameplay must hide resume and enable quick save")
	root.user_auto_read_enabled = true
	root._sync_mobile_and_overlay_state(0.0)
	if not probe._drawer_view._last_auto_read_enabled:
		failures.append("auto read must invalidate the drawer even if the phase is unchanged")
	var prefs: DisplayAndHotkeyPrefs = root._prefs
	for key in ["auto_read_speed", "scale_mode_idx", "preferred_target_fps", "gamepad_swap_confirm_cancel",
			"gamepad_cursor_sensitivity", "low_power_idle_throttle"]:
		var before := probe.updates
		match key:
			"auto_read_speed", "scale_mode_idx": prefs.set(key, (int(prefs.get(key)) + 1) % 3)
			"preferred_target_fps": prefs.set(key, 30 if prefs.effective_target_fps() != 30 else 60)
			"gamepad_cursor_sensitivity": prefs.set(key, 1.5 if prefs.gamepad_cursor_sensitivity != 1.5 else 1.0)
			_: prefs.set(key, not prefs.get(key))
		root._sync_mobile_and_overlay_state(0.0)
		root._sync_mobile_and_overlay_state(0.0)
		if probe.updates != before + Vector3i.ONE:
			failures.append("preference %s must refresh the overlay exactly once" % key)
	if probe._drawer_view._last_perf_label != prefs.perf_label() or probe._drawer_view._last_scale_label != prefs.scaling_mode_name() \
			or probe._drawer_view._last_gamepad_sens_label != prefs.gamepad_sensitivity_label() \
			or probe._drawer_view._last_auto_speed_label != prefs.auto_read_speed_label() \
			or probe._drawer_view._last_low_power_label != prefs.low_power_idle_label():
		failures.append("drawer labels must reflect current preferences")
	root.vm.StartEvent(131)
	root.stage.draw_picture(12050, 0, "<SQUARE>", "", [0, 200, 80, 1, 255, 512, 230, 100, 0], 1, 3)
	root._sync_mobile_and_overlay_state(0.0)
	if not root.router.touch_scroll_enabled or not probe._save_bar_root.visible or probe._drawer_view._last_tab_context != "save":
		failures.append("entering the save grid must expose the page bar and save tab")
	root._transition_frames = 1
	root._sync_mobile_and_overlay_state(0.0)
	if not probe._save_bar_quicksave_btn.disabled:
		failures.append("a transition must disable quick actions without a phase change")
	root._transition_frames = 0
	root.faulted = true
	root._sync_mobile_and_overlay_state(0.0)
	root.faulted = false
	root._sync_mobile_and_overlay_state(0.0)
	if probe._save_bar_quicksave_btn.disabled:
		failures.append("clearing a fault must restore quick actions on the next sync")
	root.overlays = original
	root.free()


class BedroomPrefetchProbe extends AssetDB:
	var requested: Array[String] = []
	var cached: Array[String] = []
	var missing := ""
	var capacity := 0
	var uploads := Vector2i.ZERO
	var upload_calls := 0
	var audio_requests := 0

	func has_cached(logical: String, _kind: String = "any") -> bool:
		return cached.has(logical)

	func has_texture_candidate(logical: String) -> bool:
		return logical != missing

	func prefetch_texture_async(logical: String) -> void:
		requested.append(logical)

	func prefetch_audio_async(_logical: String) -> void:
		audio_requests += 1

	func can_accept_prefetch() -> bool:
		return requested.size() < capacity

	func has_ready_prefetches() -> bool:
		return true

	func commit_ready_prefetches_budgeted(max_items: int = 4, budget_usec: int = 0, _texture_keys: Dictionary = {}) -> int:
		uploads = Vector2i(max_items, budget_usec)
		upload_calls += 1
		return 0


func _next_idle_prefetch_frame(root) -> void:
	# These synchronous tests model renderer frames without advancing the live session.
	root._import_save._upload_frame = -1
	root._import_save.map_ready_frame = 0
	root._pump_idle_asset_prefetches()


func _test_bedroom_status_prefetch(script: GDScript, failures: Array[String]) -> void:
	var root = script.new()
	add_child(root)
	var original: AssetDB = root.assets
	var probe := BedroomPrefetchProbe.new(AssetDB.fallback_root())
	root.assets = probe
	root.phase = "bedroom"
	root.vm.SetVar(44, 6)
	root.vm.SetVar(4, 12)
	root._prefs.platform_kind_override = "desktop"
	var hidden: Control = root.stage.draw_picture(125, 0, "SystemFile/WindowBase.png", "", [0, 1, 1, 1, 0, 5, 5, 100, 0])
	var rect := hidden.get_meta("texture_rect") as TextureRect
	root._prefetch_map_scene_textures(1005)
	root._pump_idle_asset_prefetches()
	root._prefetch_map_scene_textures(1005)
	root._pump_idle_asset_prefetches()
	if not root._idle_prefetch_queue.is_empty() or not probe.requested.is_empty() or probe.audio_requests or probe.upload_calls:
		failures.append("desktop map and load callbacks must leave the first presentation frame free of prefetch work")
	if rect.texture == null:
		failures.append("the restore frame must defer hidden-slot trimming")
	var expected: Array[String] = ["Picture/status_02.png"]
	var skills := {"a": range(1, 16), "b": range(1, 6), "c": [1, 2, 3, 4, 6],
		"d": [1, 4, 5, 6, 7, 8, 10, 12, 14, 19, 20], "e": [1]}
	for group in skills:
		for number in skills[group]:
			expected.append("Picture/skill_%s_%02d.png" % [group, number])
	var night_textures := GameImportAndSaveFlowHelper.NIGHT_UI_PREFETCH_CANDIDATES
	var first_frame := ["hscene/h_bg_002.png", "hscene/h_frame.png", "hscene/h_bg_001.jpg", "hscene/h_s04_pose01.png"]
	if night_textures.slice(0, first_frame.size()) != first_frame:
		failures.append("the first night batch must prioritize the background, frame and initial pose")
	probe.cached.assign(GameImportAndSaveFlowHelper.MAP_SCENE_PREFETCH_CANDIDATES)
	_next_idle_prefetch_frame(root)
	if rect.texture != null:
		failures.append("the first stable bedroom frame must release hidden texture references")
	root.stage.restore_trimmed_textures()
	root._pump_idle_asset_prefetches()
	if rect.texture == null:
		failures.append("normal idle pumps must not rescan hidden slots")
	if root._idle_prefetch_queue != expected or expected.size() != 38 or probe.audio_requests != 1 or probe.upload_calls != 1:
		failures.append("repeated bedroom callbacks must dispatch one desktop status set and one shared upload slice")
	var battle := GameImportAndSaveFlowHelper.BATTLE_ENTRY_PREFETCH_CANDIDATES
	root._on_event_entered(239, false)
	root._on_event_entered(239, false)
	if battle.size() != 5 or root._idle_prefetch_queue != battle + expected:
		failures.append("desktop battle entry must prioritize exactly five unique textures")
	probe.requested.clear()
	for hour in 24:
		root.vm.SetVar(4, hour)
		root._idle_prefetch_queue.clear()
		root._prefetch_map_scene_textures(1005)
		_next_idle_prefetch_frame(root)
		var night: bool = int(hour) >= 22 or int(hour) < 6
		if root._idle_prefetch_queue != (night_textures + expected if night else expected):
			failures.append("desktop must include status at every hour and night textures only at night (hour %d)" % hour)
	probe.capacity = 4
	root.vm.SetVar(4, 22)
	root._prefetch_map_scene_textures(1005)
	_next_idle_prefetch_frame(root)
	if probe.requested != first_frame or root._idle_prefetch_queue != night_textures.slice(4) + expected:
		failures.append("stable desktop night entry must dispatch the first pose batch before status")
	root._prefs.platform_kind_override = "android"
	probe.requested.clear()
	probe.uploads = Vector2i.ZERO
	root._app_paused = true
	root._prefetch_map_scene_textures(1005)
	root._pump_idle_asset_prefetches()
	if not root._idle_prefetch_queue.is_empty() or not probe.requested.is_empty() or probe.uploads != Vector2i.ZERO:
		failures.append("blocked mobile bedroom entry must defer both dispatch and upload")
	root._app_paused = false
	probe.budget_bytes = AssetDB.ANDROID_BUDGET_BYTES
	probe.used_bytes = 21 * 1024 * 1024
	probe.capacity = 0
	for progress in [0, 6]:
		root.vm.SetVar(44, progress)
		expected[0] = "Picture/status_01.png" if progress == 0 else "Picture/status_02.png"
		for hour in 24:
			root.vm.SetVar(4, hour)
			root._prefetch_map_scene_textures(1005)
			root._prefetch_map_scene_textures(1005)
			_next_idle_prefetch_frame(root)
			var queued: Array = root._idle_prefetch_queue
			var night: bool = int(hour) >= 22 or int(hour) < 6
			var want: Array = night_textures + expected if night else expected
			if queued != want:
				failures.append("mobile bedroom with budget headroom must match expected queue at hour %d" % hour)
	if not probe.requested.is_empty() or probe.uploads != Vector2i(2, 2000):
		failures.append("a full worker pool must allow bounded uploads without starting new decodes")
	root._on_event_entered(239, false)
	root._on_event_entered(239, false)
	if root._idle_prefetch_queue != battle + night_textures + expected or battle.size() > 8 or battle.front() != "cg/battle_bg1.png":
		failures.append("battle entry must prioritize one bounded batch before the battle flag changes")
	root._prefetch_map_scene_textures(1006)
	if root.stage._node_pool.warming:
		failures.append("leaving the bedroom must stop node prebuilding")
	if not root._idle_prefetch_queue.is_empty():
		failures.append("leaving the bedroom must discard unneeded status work")
	probe.capacity = 4
	for hour in [5, 12, 22]:
		root.vm.SetVar(4, hour)
		probe.requested.clear()
		probe.uploads = Vector2i.ZERO
		root._prefetch_map_scene_textures(1005)
		root._pump_idle_asset_prefetches()
		if not probe.requested.is_empty() or probe.uploads != Vector2i.ZERO:
			failures.append("mobile first frame must leave decode and upload capacity to the restore")
		_next_idle_prefetch_frame(root)
		var night: bool = int(hour) >= 22 or int(hour) < 6
		var expected_dispatch: Array = first_frame if night else expected.slice(0, 4)
		var expected_rest: Array = night_textures.slice(4) + expected if night else expected.slice(4)
		if probe.requested.slice(0, 4) != expected_dispatch or root._idle_prefetch_queue != expected_rest \
				or probe.uploads != Vector2i(2, 2000):
			failures.append("stable mobile map must pump four prioritized textures at hour %d" % hour)
	probe.capacity = 0
	root.vm.SetVar(4, 22)
	probe.used_bytes = int(probe.budget_bytes * 0.70)
	root._prefetch_map_scene_textures(1005)
	_next_idle_prefetch_frame(root)
	if root._idle_prefetch_queue != expected or root._idle_prefetch_queue.size() != 38 \
			or root._idle_prefetch_queue.has("hscene/h_frame.png"):
		failures.append("mobile night UI prefetch must skip when used_bytes reaches 70% budget")
	probe.used_bytes = 0
	probe.on_low_memory()
	root._prefetch_map_scene_textures(1005)
	_next_idle_prefetch_frame(root)
	if root._idle_prefetch_queue != expected or root._idle_prefetch_queue.size() != 38 \
			or root._idle_prefetch_queue.has("hscene/h_frame.png"):
		failures.append("mobile night UI prefetch must skip while preload is suspended")
	probe._preload_suspended_until_msec = 0
	probe.used_bytes = 0
	probe.budget_bytes = AssetDB.DEFAULT_BUDGET_BYTES
	probe.capacity = 0
	root.vm.SetVar(4, 17)
	root.vm.SetVar(44, 0)
	probe.cached.append("Picture/skill_a_01.png")
	probe.missing = "Picture/skill_d_20.png"
	root._prefetch_map_scene_textures(1005)
	probe.requested.clear()
	_next_idle_prefetch_frame(root)
	if root._idle_prefetch_queue.front() != "Picture/status_01.png" or root._idle_prefetch_queue.size() != 36 \
			or root._idle_prefetch_queue.has("Picture/skill_a_01.png") or root._idle_prefetch_queue.has(probe.missing):
		failures.append("the alternate status panel must skip cached and missing skills")
	root._pump_idle_asset_prefetches()
	if not probe.requested.is_empty() or root._idle_prefetch_queue.size() != 36:
		failures.append("a full worker pool must preserve queued status textures")
	probe.capacity = 100
	root._app_paused = true
	root._pump_idle_asset_prefetches()
	root._app_paused = false
	root._transition_frames = 1
	root._pump_idle_asset_prefetches()
	root._transition_frames = 0
	if not probe.requested.is_empty():
		failures.append("paused and transitioning frames must not dispatch speculative decodes")
	root._pump_idle_asset_prefetches()
	if probe.requested.size() != 4 or root._idle_prefetch_queue.size() != 32 or probe.uploads != Vector2i(2, 2000):
		failures.append("idle status work must retain the worker and frame upload budgets")
	root._idle_prefetch_queue.clear()
	probe.uploads = Vector2i.ZERO
	root._import_save._upload_frame = -1
	root.open_backlog()
	root._pump_idle_asset_prefetches()
	root.close_backlog()
	root.overlays.open_save_confirm(1, Vector2.ZERO, false, true, true)
	root._pump_save_slot_prefetch()
	root.overlays.close_non_fault_modals()
	root.stage.draw_picture(12000, 0, "<SQUARE>", "", [0, 100, 80, 1, 255, 0, 0, 100, 0], 0, 3)
	root._pump_idle_asset_prefetches()
	root.stage.clear_pictures()
	for panel in ["Picture/status_01.png", "Picture/status_02.png"]:
		root.stage.draw_picture(150, 0, panel, "", [0, 1, 1, 1, 255, 0, 0, 100, 0], 0, 0)
		root._pump_idle_asset_prefetches()
	if probe.uploads != Vector2i.ZERO:
		failures.append("modal, system and status UI must pause worker uploads after the queue drains")
	root.stage.clear_pictures()
	root._pump_idle_asset_prefetches()
	if probe.uploads != Vector2i(2, 2000):
		failures.append("pending worker uploads must resume on the next idle frame without new requests")
	root.assets = original
	root.free()


class SlotMapProbe extends RefCounted:
	var requested: Array[int] = []

	func WarmMapTilesAsync(_path: String) -> void:
		pass

	func GetCachedSlotPrefetchAssets(slot: int) -> Dictionary:
		return {} if slot == 1 else {"map_id": [0, 0, -1, 0, 1005, 3][slot]}

	func WarmMapProgramAsync(map_id: int) -> void:
		requested.append(map_id)


class SavePreviewProbe extends AssetDB:
	var cancellations := 0
	var upload_budget := Vector2i.ZERO
	var uploads := 0

	func cancel_texture_prefetches(keys: Dictionary) -> void:
		cancellations += 1
		super.cancel_texture_prefetches(keys)

	func commit_ready_prefetches_budgeted(max_items: int = 4, budget_usec: int = 0, texture_keys: Dictionary = {}) -> int:
		upload_budget = Vector2i(max_items, budget_usec)
		uploads += 1
		return super.commit_ready_prefetches_budgeted(max_items, budget_usec, texture_keys)


func _test_mobile_title_save_prefetch(script: GDScript, failures: Array[String]) -> void:
	var root = script.new()
	add_child(root)
	root._prefs.platform_kind_override = "android"
	var original: AssetDB = root.assets
	var probe := SlotMapProbe.new()
	for slot in range(1, 6):
		root._import_save.prefetch_save_slot_assets(slot, original, probe, root.overlays)
	if probe.requested != [1005, 3]:
		failures.append("slot previews must forward only positive cached map IDs to the program warmer")
	var base := ProjectSettings.globalize_path("user://title_prefetch")
	DirAccess.make_dir_recursive_absolute(base.path_join("Picture"))
	var image := Image.create(8, 8, false, Image.FORMAT_RGBA8)
	for slot in [26, 27]:
		var pictures := []
		for i in 13:
			var path := "Picture/preview%d_%d.png" % [slot, i]
			image.save_png(base.path_join(path))
			pictures.append({"number": i + 1, "kind": 0, "file": path, "args": [0, 1, 1, 1, 255, 0, 0, 100, 0]})
		var save := FileAccess.open(root.session.SlotSavePath(slot), FileAccess.WRITE)
		save.store_string(JSON.stringify({"schema": "lwsmf.save", "schema_version": 3, "map_id": 1005,
			"map_file": "SampleMapA.mps", "vars": [], "str_vars": [], "sys_vars": [], "sys_str_vars": [], "pictures": pictures}))
		save.close()
	root.session.InvalidateSaveCache()
	var db := SavePreviewProbe.new(base)
	root.assets = db
	for cycle in 3:
		root._prefs.platform_kind_override = "desktop" if cycle == 2 else "android"
		root.overlays.open_save_confirm(26, Vector2.ZERO, false, true, true, true)
		if cycle == 0:
			var loader := _PresentationProbe.new()
			if not loader.VerifyColdMapWarmup(1005, Callable(root, "_prefetch_save_slot_assets"), 26):
				failures.append("a real slot preview must warm only its cold map through GameSessionController")
			loader.free()
		else:
			root._prefetch_save_slot_assets(26)
		db.drain_prefetch_tasks()
		if cycle == 0 and db.pending_prefetch_count() != 4:
			failures.append("title preview must stage the first four images")
		if cycle == 0:
			root.overlays.cancel_save_overwrite()
			if db.pending_prefetch_count() != 0 or not root._save_slot_prefetch_queue.is_empty():
				failures.append("explicit cancel must retire ready preview images before the next pump")
		else:
			root._import_save._upload_frame = -1
			var prior_uploads := db.uploads
			root._pump_save_slot_prefetch()
			db.drain_prefetch_tasks()
			root._pump_save_slot_prefetch()
			root._pump_idle_asset_prefetches()
			if db.upload_budget != Vector2i(2, 2000) or db.uploads != prior_uploads + 1:
				failures.append("desktop and mobile confirmation must share one two-texture, 2000 us slice")
			root.overlays.close_non_fault_modals()
		root._pump_save_slot_prefetch()
		db.drain_prefetch_tasks()
		if db.pending_prefetch_count() != 0 or db._pending_prefetch_bytes() != 0 or not root._save_slot_prefetch_queue.is_empty():
			failures.append("cancel must retire ready and in-flight preview images on cycle %d" % cycle)

	# Saturate the shared queue with unrelated work while title idle uploads are blocked.
	root._prefs.platform_kind_override = "android"
	db = SavePreviewProbe.new(base)
	root.assets = db
	for i in range(5, 13):
		db.prefetch_texture_async("Picture/preview26_%d.png" % i)
		db.drain_prefetch_tasks()
	if db.pending_prefetch_count() != AssetDB.MAX_PREFETCH_PENDING or root.phase != "title":
		failures.append("title preview regression requires a saturated pending queue")
	root.overlays.open_save_confirm(27, Vector2.ZERO, false, true, true, true)
	root._prefetch_save_slot_assets(27)
	for frame in 20:
		db.drain_prefetch_tasks()
		root._import_save._upload_frame = -1
		var hits := db.prefetch_hits
		root._pump_save_slot_prefetch()
		root._pump_idle_asset_prefetches()
		if db.prefetch_hits - hits > 2:
			failures.append("mobile save preview exceeded the per-frame upload limit")
	for i in 13:
		if not db.has_cached("Picture/preview27_%d.png" % i, "texture"):
			failures.append("title preview failed to warm texture %d beyond the pending cap" % i)
	for i in range(5, 13):
		if db.has_cached("Picture/preview26_%d.png" % i, "texture"):
			failures.append("mobile preview must not upload unrelated idle textures")
	root.overlays.close_non_fault_modals()
	root._pump_save_slot_prefetch()

	db = SavePreviewProbe.new(base)
	root.assets = db
	root.overlays.open_save_confirm(26, Vector2.ZERO, false, true, true, true)
	root._prefetch_save_slot_assets(26)
	db.drain_prefetch_tasks()
	for i in range(4, 8):
		db.prefetch_texture_async("Picture/preview26_%d.png" % i)
	root.overlays.close_non_fault_modals()
	var before_confirm := db.uploads
	root._import_save.prepare_confirmed_save_load(db)
	root._pump_save_slot_prefetch()
	if db.uploads != before_confirm or db.prefetch_hits != 0:
		failures.append("Confirm Load must preserve decoded images without another upload batch")
	root._reset_presentation_transient_state()
	root._pump_save_slot_prefetch()
	db.drain_prefetch_tasks()
	if db.cancellations != 0 or db.pending_prefetch_count() != 8 or not root._save_slot_prefetch_queue.is_empty() \
			or not root._import_save._save_slot_texture_keys.is_empty():
		failures.append("confirmed load must release preview bookkeeping while preserving outstanding decodes")
	for i in 8:
		db.texture("Picture/preview26_%d.png" % i)
	if db.prefetch_hits != 8 or db.misses != 0:
		failures.append("the first post-load frame must hit all ready and newly completed preview images")

	db = SavePreviewProbe.new(base)
	root.assets = db
	root.stage.assets = db
	root.overlays.open_save_confirm(26, Vector2.ZERO, false, true, true, true)
	root._prefetch_save_slot_assets(26)
	root.overlays.open_save_confirm(27, Vector2.ZERO, false, true, true, true)
	root._prefetch_save_slot_assets(27)
	db.drain_prefetch_tasks()
	if db.cancellations != 1 or db.has_pending_prefetch("Picture/preview26_0.png"):
		failures.append("switching slots must retire the previous preview")
	root._pump_save_slot_prefetch()
	db.drain_prefetch_tasks()
	before_confirm = db.uploads
	if not root.overlays.confirm_save_load() or root.phase != "bedroom" or db.cancellations != 1 \
			or db.prefetch_hits < 4 or db.hits < 4 or not root._save_slot_prefetch_queue.is_empty():
		failures.append("Confirm Load must hand preview textures to the restored scene without cancellation")
	if db.uploads != before_confirm or root._import_save.pending_map_id != 1005 or not root._idle_prefetch_queue.is_empty():
		failures.append("map entry and load completion must agree on one deferred map without uploading during confirmation")
	db.drain_prefetch_tasks()
	DirAccess.remove_absolute(root.session.SlotSavePath(26))
	root.session.InvalidateSaveCache()
	root._on_save_slot_load_requested(26)
	if root._import_save._preserving_save_load_prefetch:
		failures.append("a failed load without a completion callback must release the preview guard")
	root.stage.assets = original
	root.assets = original
	for slot in [26, 27]:
		DirAccess.remove_absolute(root.session.SlotSavePath(slot))
	root.session.InvalidateSaveCache()
	_remove_test_tree(base)
	root.free()


func _test_save_thumbnail_lazy_capture_and_async_serialization(script: GDScript, failures: Array[String]) -> void:
	var root := Control.new()
	root.set_script(script)
	add_child(root)

	# Opening, updating (page flip), and closing system UI must never trigger _grab_viewport_image().
	root.stage.clear_pictures()
	root._viewport_grab_count = 0
	var open_batch := JSON.stringify([{"number": 12000, "action": 0, "file": "", "text": "save_bg", "args": [0, 1, 1, 1, 255, 0, 0, 100], "anchor": 0, "kind": 2}])
	var flip_batch := JSON.stringify([{"number": 12010, "action": 0, "file": "", "text": "page2", "args": [0, 1, 1, 1, 255, 10, 10, 100], "anchor": 0, "kind": 2}])
	var close_batch := JSON.stringify([
		{"number": 12000, "action": 2, "file": "", "text": "", "args": [0], "anchor": 0, "kind": 2},
		{"number": 12010, "action": 2, "file": "", "text": "", "args": [0], "anchor": 0, "kind": 2},
	])
	root._consume_picture_queue(open_batch)
	root._consume_picture_queue(flip_batch)
	root._consume_picture_queue(close_batch)
	if root._viewport_grab_count != 0:
		failures.append("opening/flipping/closing system UI must not invoke _grab_viewport_image (count=%d)" % root._viewport_grab_count)

	# System UI temporary capture hiding must toggle visibility without mutating logical state.
	root.stage.draw_picture(12000, 0, "", "sys_overlay", [0, 1, 1, 1, 255, 0, 0, 100], 0, 2)
	root.stage.draw_picture(100, 0, "", "scene_layer", [0, 1, 1, 1, 255, 0, 0, 100], 0, 2)
	var sys_node: Control = root.stage.picture_node(12000)
	var scene_node: Control = root.stage.picture_node(100)
	root.stage.set_system_ui_capture_hidden(true)
	if sys_node == null or sys_node.visible:
		failures.append("set_system_ui_capture_hidden(true) must hide 12000..12599 node")
	if scene_node == null or not scene_node.visible:
		failures.append("set_system_ui_capture_hidden(true) must keep non-system scene nodes visible")
	if not root.stage.has_visible_system_ui():
		failures.append("set_system_ui_capture_hidden(true) must not mutate logical has_visible_system_ui()")
	root.stage.set_system_ui_capture_hidden(false)
	if not sys_node.visible:
		failures.append("set_system_ui_capture_hidden(false) must restore system UI node visibility")

	# Async WorkerThreadPool thumbnail resize + atomic write, overwrite ordering, and delete race guard.
	var slot_name := "save97.jpg"
	var slot_path: String = root.session.SaveDirectory.path_join(slot_name)
	DirAccess.remove_absolute(slot_path)
	root._force_async_thumbnails = true
	var img_red := Image.create(320, 180, false, Image.FORMAT_RGB8)
	img_red.fill(Color(0.9, 0.1, 0.1))
	var img_blue := Image.create(320, 180, false, Image.FORMAT_RGB8)
	img_blue.fill(Color(0.1, 0.2, 0.9))

	root._clean_scene_image = img_red
	root._on_pro_feature(0, 0, "Save/" + slot_name)
	root._clean_scene_image = img_blue
	root._on_pro_feature(0, 0, "Save/" + slot_name)
	root.flush_pending_thumbnail_tasks()
	if not FileAccess.file_exists(slot_path):
		failures.append("async thumbnail write must produce save97.jpg on disk")
	else:
		var loaded := Image.load_from_file(slot_path)
		if loaded == null or loaded.get_width() != 1024 or loaded.get_height() != 576:
			failures.append("async thumbnail must resize output JPEG to 1024x576")
		else:
			var center_px := loaded.get_pixel(512, 288)
			if center_px.b <= center_px.r:
				failures.append("second overwrite must win over superseded first async thumbnail (px=%s)" % str(center_px))

	# Delete immediately after enqueueing an async write must leave no stale file behind.
	root._clean_scene_image = img_red
	root._on_pro_feature(0, 0, "Save/" + slot_name)
	root._on_pro_feature(3, 0, "Save/" + slot_name)
	root.flush_pending_thumbnail_tasks()
	if FileAccess.file_exists(slot_path):
		failures.append("ProFeature kind 3 after async write must leave no stale thumbnail file")

	root._force_async_thumbnails = false
	root._clean_scene_image = null
	remove_child(root)
	root.queue_free()


func _test_subframe_visual_interpolation_and_hitboxes(failures: Array[String]) -> void:
	var st := PictureStage.new()
	add_child(st)

	# 60 FPS tier: interpolation disabled by default -> apply_visual_interpolation is a no-op.
	if st.is_visual_interpolation_enabled():
		failures.append("PictureStage visual interpolation must default to disabled for <= 60 FPS")
	st.draw_picture(1, 0, "", "move_probe", [0, 1, 1, 1, 255, 100, 100, 100], 0, 2)
	st.draw_picture(1, 1, "", "", [10, 1, 1, 1, 55, 200, 100, 100], 0, 2)
	st.tick()
	var node_60 := st.picture_node(1)
	var pos_before_60 := node_60.position
	st.apply_visual_interpolation(0.5)
	if not node_60.position.is_equal_approx(pos_before_60):
		failures.append("disabled interpolation must not alter node position")

	# 120 FPS tier: moving + fading picture interpolates midpoint at alpha=0.5 while Opcode 124 hitbox stays logical.
	st.clear_pictures()
	st.set_visual_interpolation_enabled(true)
	st.draw_picture(2, 0, "", "interp_probe", [0, 1, 1, 1, 200, 100, 50, 100], 0, 2)
	var node := st.picture_node(2)
	var start_x := node.position.x
	var start_a := node.modulate.a
	st.draw_picture(2, 1, "", "", [2, 1, 1, 1, 100, 200, 50, 100], 0, 2)
	st.tick()  # Tick 1 of 2: logical x = 150, opacity = 150
	var logical_x_before := int(st.picture_state(2, 0))
	var logical_rect_before := st.picture_rect(2)
	st.apply_visual_interpolation(0.5)
	var expected_mid_x := lerpf(start_x, start_x + 50.0, 0.5)
	var expected_mid_a := lerpf(start_a, 150.0 / 255.0, 0.5)
	if absf(node.position.x - expected_mid_x) > 0.5:
		failures.append("120 FPS interpolation at alpha=0.5 expected x=%.2f got %.2f" % [expected_mid_x, node.position.x])
	if absf(node.modulate.a - expected_mid_a) > 0.02:
		failures.append("120 FPS interpolation at alpha=0.5 expected alpha=%.3f got %.3f" % [expected_mid_a, node.modulate.a])
	if int(st.picture_state(2, 0)) != logical_x_before or st.picture_rect(2) != logical_rect_before:
		failures.append("sub-frame interpolation must never mutate Opcode 124 logical pose or hitbox")

	# Instant teleport (duration=0) and new picture must snap without mid-air interpolation.
	st.draw_picture(2, 1, "", "", [0, 1, 1, 1, 255, 500, 50, 100], 0, 2)
	st.apply_visual_interpolation(0.5)
	if absf(node.position.x - 500.0) > 0.5:
		failures.append("instant duration=0 move must snap without interpolating from old position (got %.2f)" % node.position.x)

	# Screen tint fade interpolates smoothly while screen_tint_multiplier() stays on logical tick.
	st.reset_screen_tint()
	st.begin_visual_step()
	st.set_screen_tint(0x000000, 2)
	st.tick_screen_tint()
	st.apply_visual_interpolation(0.5)
	var overlay_r := st.screen_tint_overlay().color.r
	if absf(overlay_r - 0.75) > 0.03:
		failures.append("screen tint visual interpolation at alpha=0.5 expected r~0.75 got %.3f" % overlay_r)
	if absf(st.screen_tint_multiplier().r - 0.5) > 0.02:
		failures.append("screen_tint_multiplier() must stay on logical tick value (got %.3f)" % st.screen_tint_multiplier().r)

	# Disabling interpolation snaps nodes back to exact logical pose.
	st.set_visual_interpolation_enabled(false)
	if absf(st.screen_tint_overlay().color.r - 0.5) > 0.02:
		failures.append("disabling visual interpolation must snap screen tint overlay to logical color")

	remove_child(st)
	st.queue_free()


func _test_low_power_idle_toggle_and_drawer_behavior(script: GDScript, failures: Array[String]) -> void:
	var root := Control.new()
	root.set_script(script)
	add_child(root)

	# On desktop defaults, low_power_idle_throttle is off so a static title never throttles or enters low_processor_usage_mode.
	if DisplayAndHotkeyPrefs.is_desktop_platform():
		if root.low_power_idle_throttle_enabled():
			failures.append("desktop GameRoot must default low_power_idle_throttle to false")
		root.phase = "title"
		root._window_focused = true
		root._app_paused = false
		root.faulted = false
		if root._can_use_low_processor_mode(true):
			failures.append("_can_use_low_processor_mode(true) must return false when low_power_idle_throttle is off")
		if root._step_idle_throttle(2.0, true) or root.is_idle_throttled():
			failures.append("idle throttle must not engage on static title screen when low_power_idle_throttle is off")

	# Settings Display tab toggles low_power_idle_throttle and immediately updates toggle label.
	root.overlays.set_touch_ui_enabled(true)
	root.open_settings("display")
	var before: bool = bool(root.low_power_idle_throttle_enabled())
	root.overlays._settings_low_power_btn.pressed.emit()
	if not root.settings_open():
		failures.append("toggling low_power_idle in SystemSettingsModal must keep settings modal open")
	if root.low_power_idle_throttle_enabled() == before:
		failures.append("settings low_power_idle toggle must update low_power_idle_throttle")
	var expected_lp_txt := "已开启" if not before else "已关闭"
	if root.overlays._settings_low_power_btn == null or root.overlays._settings_low_power_btn.text != expected_lp_txt:
		failures.append("settings low_power_idle button label mismatch (expected %s)" % expected_lp_txt)
	root.close_settings()

	# Drawer auto-read speed button stays open and updates label immediately.
	root.phase = "bedroom"
	root.overlays.open_drawer()
	root._sync_mobile_and_overlay_state(0.016)
	var speed_before: int = int(root._prefs.auto_read_speed)
	root.overlays._drawer_auto_speed_btn.pressed.emit()
	if not root.overlays.drawer_open():
		failures.append("clicking auto_read_speed in MobileQuickDrawer must keep drawer open")
	if int(root._prefs.auto_read_speed) == speed_before:
		failures.append("clicking auto_read_speed in MobileQuickDrawer must cycle auto_read_speed")
	var expected_speed_txt := "速度: %s" % root.auto_read_speed_label()
	if root.overlays._drawer_auto_speed_btn.text != expected_speed_txt:
		failures.append("drawer auto speed label mismatch (expected %s got %s)" % [expected_speed_txt, root.overlays._drawer_auto_speed_btn.text])
	root.overlays.close_drawer()

	# Enabling allows idle throttle; disabling immediately wakes out of idle throttle.
	root.set_low_power_idle_throttle(true, false)
	root.vm.StopAll()
	root.stage.clear_pictures()
	root.overlays.close_non_fault_modals()
	root.overlays._toast_label.visible = false
	root.message.close()
	root.choice.close()
	root.phase = "title"
	root._window_focused = true
	root._app_paused = false
	root.faulted = false
	if not root._step_idle_throttle(1.0, true) or not root.is_idle_throttled():
		failures.append("enabling low_power_idle_throttle must allow idle throttle to engage")
	root.set_low_power_idle_throttle(false, false)
	if root.is_idle_throttled() or root._can_use_low_processor_mode(true):
		failures.append("disabling low_power_idle_throttle must immediately wake from idle throttle")

	remove_child(root)
	root.queue_free()


func _test_save_page_quick_buttons_and_quickload_status(script: GDScript, failures: Array[String]) -> void:
	var root := Control.new()
	root.set_script(script)
	add_child(root)
	root._modal_release_guard = false
	root._boot_splash = null

	# 1. SavePageBar quick-save / quick-load disabled states stay in sync with drawer rules.
	root.overlays.set_touch_ui_enabled(true)
	root.overlays.update_save_page_bar(true, true, true)
	root.overlays.update_drawer_state(true, true, "60 fps", "适应", "save")
	if root.overlays._save_bar_button == null or root.overlays._save_bar_button.text != "导入 / 导出存档":
		failures.append("SavePageBar row-1 button must show '导入 / 导出存档' in title phase")
	if root.overlays._save_bar_quicksave_btn == null or root.overlays._save_bar_quickload_btn == null:
		failures.append("SavePageBar must create quick-save and quick-load buttons")
	else:
		if root.overlays._save_bar_quicksave_btn.disabled != root.overlays._drawer_quicksave_btn.disabled \
				or root.overlays._save_bar_quickload_btn.disabled != root.overlays._drawer_quickload_btn.disabled:
			failures.append("SavePageBar quick buttons must match drawer disabled state on title screen")
		if not root.overlays._save_bar_quicksave_btn.disabled or root.overlays._save_bar_quickload_btn.disabled:
			failures.append("Title SavePageBar must disable quick-save and enable quick-load when can_quick=true")

		root.overlays.update_save_page_bar(true, false, true)
		root.overlays.update_drawer_state(false, true, "60 fps", "适应", "save")
		if root.overlays._save_bar_button.text != "回到标题":
			failures.append("SavePageBar row-1 button must show '回到标题' in gameplay phase")
		if root.overlays._save_bar_quicksave_btn.disabled or root.overlays._save_bar_quickload_btn.disabled:
			failures.append("Gameplay SavePageBar must enable both quick-save and quick-load when can_quick=true")

		root.overlays.update_save_page_bar(true, false, false)
		root.overlays.update_drawer_state(false, false, "60 fps", "适应", "save")
		if not root.overlays._save_bar_quicksave_btn.disabled or not root.overlays._save_bar_quickload_btn.disabled:
			failures.append("SavePageBar must disable both quick buttons when can_quick=false")
		if root.overlays._save_bar_quicksave_btn.disabled != root.overlays._drawer_quicksave_btn.disabled \
				or root.overlays._save_bar_quickload_btn.disabled != root.overlays._drawer_quickload_btn.disabled:
			failures.append("SavePageBar quick buttons must match drawer disabled state when can_quick=false")

	# 2. Missing quicksave reports '暂无快速存档' and logs 'no quicksave'; corrupt quicksave preserves C# detail.
	var qs_path: String = str(root.session.QuickSavePath())
	var had_qs := FileAccess.file_exists(qs_path)
	var prev_qs := FileAccess.get_file_as_bytes(qs_path) if had_qs else PackedByteArray()
	var had_bak := FileAccess.file_exists(qs_path + ".bak")
	var prev_bak := FileAccess.get_file_as_bytes(qs_path + ".bak") if had_bak else PackedByteArray()
	if FileAccess.file_exists(qs_path):
		DirAccess.remove_absolute(qs_path)
	if FileAccess.file_exists(qs_path + ".bak"):
		DirAccess.remove_absolute(qs_path + ".bak")
	root.session.InvalidateSaveCache()

	root._trigger_quick_load()
	var lines_missing: Array = root.status_lines()
	if lines_missing.is_empty() or lines_missing[-1] != "no quicksave":
		failures.append("Missing quicksave must log 'no quicksave' (got %s)" % str(lines_missing))
	if root.overlays._toast_label == null or root.overlays._toast_label.text != "暂无快速存档":
		failures.append("Missing quicksave must show toast '暂无快速存档' (got %s)" % str(root.overlays._toast_label.text if root.overlays._toast_label != null else ""))

	var wf := FileAccess.open(qs_path, FileAccess.WRITE)
	if wf != null:
		wf.store_string("{corrupt")
		wf.close()
	root.session.InvalidateSaveCache()
	root._trigger_quick_load()
	var lines_corrupt: Array = root.status_lines()
	if root.overlays._toast_label == null or root.overlays._toast_label.text != "读档失败":
		failures.append("Corrupt quicksave must show toast '读档失败'")
	if lines_corrupt.is_empty() or not lines_corrupt[-1].contains("corrupt or invalid"):
		failures.append("Corrupt quicksave must preserve C# diagnostic status (got %s)" % str(lines_corrupt))

	# 3. F6/F7 hotkeys respect can_open_quick_ui() during transition freeze.
	if FileAccess.file_exists(qs_path):
		DirAccess.remove_absolute(qs_path)
	root.session.InvalidateSaveCache()
	root.session.QueueTeleport(0, 1, 5, 5, 0)
	for _step_idx in 6:
		root.advance_frame()
	root._transition_frames = 3
	var f6_ev := InputEventKey.new()
	f6_ev.keycode = KEY_F6
	f6_ev.pressed = true
	f6_ev.echo = false
	root._unhandled_input(f6_ev)
	if FileAccess.file_exists(qs_path):
		failures.append("F6 quick_save hotkey must be blocked while transition freeze is active")
	var seq_before_f7: int = root._status_seq
	var f7_ev := InputEventKey.new()
	f7_ev.keycode = KEY_F7
	f7_ev.pressed = true
	f7_ev.echo = false
	root._unhandled_input(f7_ev)
	if root._status_seq != seq_before_f7:
		failures.append("F7 quick_load hotkey must be blocked while transition freeze is active")
	root._transition_frames = 0

	# Restore pre-existing quicksave files.
	if had_qs:
		var rq := FileAccess.open(qs_path, FileAccess.WRITE)
		if rq != null:
			rq.store_buffer(prev_qs)
			rq.close()
	elif FileAccess.file_exists(qs_path):
		DirAccess.remove_absolute(qs_path)
	if had_bak:
		var rb := FileAccess.open(qs_path + ".bak", FileAccess.WRITE)
		if rb != null:
			rb.store_buffer(prev_bak)
			rb.close()
	elif FileAccess.file_exists(qs_path + ".bak"):
		DirAccess.remove_absolute(qs_path + ".bak")
	root.session.InvalidateSaveCache()

	remove_child(root)
	root.queue_free()


func _test_load_curtain_and_visible_scene_detection(script: GDScript, failures: Array[String]) -> void:
	var root := Control.new()
	root.set_script(script)
	add_child(root)
	root._modal_release_guard = false
	root._boot_splash = null
	root.phase = "bedroom"

	# 1. PictureStage.has_visible_scene_picture ignores transient overlays and zero-opacity scene slots.
	root.stage.clear_pictures()
	if root.stage.has_visible_scene_picture():
		failures.append("empty stage must report no visible scene picture")
	root.stage.draw_picture(12050, 0, "SystemFile/WindowBase.png", "", [0, 1, 1, 1, 255, 512, 288, 100, 0], 1, 0)
	root.stage.draw_picture(15010, 0, "SystemFile/WindowBase.png", "", [0, 1, 1, 1, 255, 512, 288, 100, 0], 1, 0)
	root.stage.draw_picture(16010, 0, "SystemFile/WindowBase.png", "", [0, 1, 1, 1, 255, 512, 288, 100, 0], 1, 0)
	root.stage.draw_picture(10000, 0, "<SQUARE>", "", [0, 800, 400, 1, 0, 512, 290, 100, 0], 0, 3)
	if root.stage.has_visible_scene_picture():
		failures.append("transient UI overlays and zero-opacity scene pictures must not count as a visible scene")

	# 2. Load curtain stays unarmed when var[302] != 2, arms when empty + var[302] == 2,
	#    blocks quick UI while active, and clears once a visible scene picture renders.
	root.vm.SetVar(302, 0)
	root._on_load_completed()
	if root.is_load_curtain_visible():
		failures.append("load curtain must not arm when var[302] != 2")

	root.vm.SetVar(302, 2)
	root._on_load_completed()
	if not root.is_load_curtain_visible():
		failures.append("load curtain must arm on empty scene load with var[302] == 2")
	if root.can_open_quick_ui():
		failures.append("quick UI must stay gated while load curtain is active")
	root._tick_load_curtain()
	if not root.is_load_curtain_visible():
		failures.append("load curtain must remain visible while stage still lacks a visible scene picture")

	root.stage.draw_picture(-7, 0, "SystemFile/WindowBase.png", "", [0, 1, 1, 1, 255, 0, 0, 100, 0], 0, 0)
	if not root.stage.has_visible_scene_picture():
		failures.append("visible non-transient picture must satisfy has_visible_scene_picture")
	root._tick_load_curtain()
	if root.is_load_curtain_visible():
		failures.append("headless load curtain must clear once a visible scene picture arrives")
	if not root.can_open_quick_ui():
		failures.append("quick UI must reopen once load curtain clears")

	# 3. Load curtain does not arm when the loaded save already restored a visible scene picture.
	root.vm.SetVar(302, 2)
	root._on_load_completed()
	if root.is_load_curtain_visible():
		failures.append("load curtain must stay hidden when a visible scene picture is already present")

	# 4. Load curtain enforces MAX_LOAD_CURTAIN_FRAMES safety timeout even without scene pictures.
	root.stage.clear_pictures()
	root.vm.SetVar(302, 2)
	root._on_load_completed()
	if not root.is_load_curtain_visible():
		failures.append("load curtain must re-arm for safety-cap check")
	for _tick in range(root.MAX_LOAD_CURTAIN_FRAMES):
		root._tick_load_curtain()
	if root.is_load_curtain_visible():
		failures.append("load curtain must clear once MAX_LOAD_CURTAIN_FRAMES elapses")

	# 5. PictureStage.picture_snapshots must normalize opcode-150 blend sentinel 15 while keeping valid blends.
	root.stage.clear_pictures()
	root.stage.draw_picture(1605, 0, "", "\\f[14]6", [0, 1, 1, 1, 255, 278, 114, 100, 0], 1, 2, [], {"blend": 15})
	root.stage.draw_picture(80000, 0, "SystemFile/WindowBase.png", "", [0, 1, 1, 1, 255, 512, 288, 100, 0], 1, 0, [], {"blend": 1})
	var snaps: Array = root.stage.picture_snapshots()
	var saw_1605 := false
	var saw_80000 := false
	for snap in snaps:
		if not snap is Dictionary:
			continue
		var sdict := snap as Dictionary
		var snum := int(sdict.get("number", 0))
		if snum == 1605:
			saw_1605 = true
			var f1605: Variant = sdict.get("flags", null)
			if f1605 is Dictionary and (f1605 as Dictionary).has("blend"):
				failures.append("snapshot must strip opcode-150 blend sentinel 15 (got %s)" % str(f1605))
		elif snum == 80000:
			saw_80000 = true
			var f80000: Variant = sdict.get("flags", null)
			if not (f80000 is Dictionary and int((f80000 as Dictionary).get("blend", 0)) == 1):
				failures.append("snapshot must preserve additive blend=1 (got %s)" % str(f80000))
	if not saw_1605 or not saw_80000:
		failures.append("picture_snapshots missing expected blend test slots")

	remove_child(root)
	root.queue_free()


func _test_curtain_modal_restore_guard_and_prefetch_queue(script: GDScript, failures: Array[String]) -> void:
	var root := Control.new()
	root.set_script(script)
	add_child(root)
	root._modal_release_guard = false
	root._boot_splash = null
	root.phase = "bedroom"

	# 1. Load curtain keeps advancing during modal open (F8/F9) and clears instead of freezing.
	root.stage.clear_pictures()
	root.vm.SetVar(302, 2)
	root._on_load_completed()
	if not root.is_load_curtain_visible():
		failures.append("curtain modal test setup: load curtain must arm")
	root.open_backlog()
	if not root._modal_window_open():
		failures.append("curtain modal test setup: backlog modal must open")
	for _tick in range(root.MAX_LOAD_CURTAIN_FRAMES + root.LOAD_CURTAIN_FADE_FRAMES + 2):
		root.advance_frame()
	if root.is_load_curtain_visible():
		failures.append("load curtain must still clear while a modal window (backlog/transfer) is open")
	root.close_backlog()

	# 2. PictureStage.restore_pictures tolerates malformed args and unwinds deferral guards.
	root.stage.restore_pictures([
		{"number": 70, "file": "", "text": "bad_args", "args": 12345, "anchor": 0, "kind": 2},
		{"number": 71, "file": "", "text": "null_args", "args": null, "anchor": 0, "kind": 2},
		{"number": 72, "file": "", "text": "packed_args", "args": PackedInt32Array([0, 1, 1, 1, 255, 10, 20, 100, 0]), "anchor": 0, "kind": 2},
	])
	if root.stage._restoring_snapshot or root.stage._defer_band_sort or root.stage._defer_render_depth != 0:
		failures.append("restore_pictures must unwind _restoring_snapshot/_defer_band_sort/_defer_render_depth on malformed args")
	root.stage.draw_picture(73, 0, "", "after_malformed", [0, 1, 1, 1, 255, 30, 40, 100, 0], 0, 2)
	if not root.stage.is_picture_visible(73):
		failures.append("PictureStage must continue rendering normally after malformed restore_pictures input")

	# 3. Save slot prefetch queue respects 4-per-pump cap, budget cap, modal close, and transient reset.
	var stub_assets_script := GDScript.new()
	stub_assets_script.source_code = (
		"extends \"res://presentation_gd/AssetDB.gd\"\n"
		+ "var stub_cached: Dictionary = {}\n"
		+ "var prefetched: Array[String] = []\n"
		+ "var commit_calls := 0\n"
		+ "var accept_limit := 100\n"
		+ "func has_cached(path: String, _kind: String = \"texture\") -> bool:\n\treturn stub_cached.has(path)\n"
		+ "func can_accept_prefetch() -> bool:\n\treturn prefetched.size() < accept_limit\n"
		+ "func has_ready_prefetches() -> bool:\n\treturn true\n"
		+ "func commit_ready_prefetches_budgeted(items: int = 4, usec: int = 0, _keys: Dictionary = {}) -> int:\n"
		+ "\tif items == 2 and usec == 2000:\n\t\tcommit_calls += 1\n\treturn 0\n"
		+ "func prefetch_texture_async(path: String) -> void:\n\tprefetched.append(path)\n"
	)
	stub_assets_script.reload()

	var slot_path: String = str(root.session.SlotSavePath(29))
	var save_payload := JSON.stringify({
		"schema": "lwsmf.save",
		"schema_version": 3,
		"map_id": 1005,
		"map_file": "SampleMapA.mps",
		"vars": [],
		"str_vars": [],
		"sys_vars": [],
		"sys_str_vars": [],
		"pictures": [
			{"number": 10, "kind": 0, "file": "cg/already_cached.jpg", "args": [0, 1, 1, 1, 255, 0, 0, 100, 0]},
			{"number": 11, "kind": 0, "file": "cg/p1.jpg", "args": [0, 1, 1, 1, 255, 0, 0, 100, 0]},
			{"number": 12, "kind": 0, "file": "cg/p2.jpg", "args": [0, 1, 1, 1, 255, 0, 0, 100, 0]},
			{"number": 13, "kind": 0, "file": "cg/p3.jpg", "args": [0, 1, 1, 1, 255, 0, 0, 100, 0]},
			{"number": 14, "kind": 0, "file": "cg/p4.jpg", "args": [0, 1, 1, 1, 255, 0, 0, 100, 0]},
			{"number": 15, "kind": 0, "file": "cg/p5.jpg", "args": [0, 1, 1, 1, 255, 0, 0, 100, 0]},
			{"number": 16, "kind": 0, "file": "cg/p6.jpg", "args": [0, 1, 1, 1, 255, 0, 0, 100, 0]},
			{"number": 12005, "kind": 0, "file": "Picture/transient_ui.png", "args": [0, 1, 1, 1, 255, 0, 0, 100, 0]},
		],
	})
	var sf := FileAccess.open(slot_path, FileAccess.WRITE)
	if sf != null:
		sf.store_string(save_payload)
		sf.close()
	root.session.InvalidateSaveCache()

	var orig_assets: AssetDB = root.assets
	var stub_assets: AssetDB = stub_assets_script.new(AssetDB.fallback_root())
	stub_assets.set("stub_cached", {"cg/already_cached.jpg": true})
	root.assets = stub_assets
	root.overlays.open_save_confirm(29, Vector2.ZERO, false, true, true)
	root._prefetch_save_slot_assets(29)
	var prefetched_arr: Array = stub_assets.get("prefetched")
	if prefetched_arr.size() != 4 or prefetched_arr.has("cg/already_cached.jpg") or prefetched_arr.has("Picture/transient_ui.png"):
		failures.append("initial prefetch pump must skip cached/transient entries and dispatch at most 4 items (got %s)" % str(prefetched_arr))
	if root._save_slot_prefetch_queue.size() != 2:
		failures.append("remaining prefetch queue after first pump expected 2 (got %d)" % root._save_slot_prefetch_queue.size())

	# Budget cap prevents popping entries prematurely; lifting cap resumes draining.
	stub_assets.set("accept_limit", 4)
	root._pump_save_slot_prefetch()
	if int(stub_assets.get("commit_calls")) != 1:
		failures.append("repeated pumps in a single frame must not double the upload budget")
	if prefetched_arr.size() != 4 or root._save_slot_prefetch_queue.size() != 2:
		failures.append("prefetch pump must pause without dropping queue items when can_accept_prefetch() is false")
	stub_assets.set("accept_limit", 10)
	root._import_save._upload_frame = -1
	root._pump_save_slot_prefetch()
	if prefetched_arr.size() != 6 or not root._save_slot_prefetch_queue.is_empty():
		failures.append("prefetch pump must resume draining remaining items once budget reopens")
	if int(stub_assets.get("commit_calls")) < 2:
		failures.append("each new confirmation frame must receive a bounded upload slice")

	# Closing save confirm modal clears any remaining queue on next pump.
	root._save_slot_prefetch_queue.assign(["cg/extra1.jpg", "cg/extra2.jpg"])
	root.overlays.close_non_fault_modals()
	root._pump_save_slot_prefetch()
	if not root._save_slot_prefetch_queue.is_empty():
		failures.append("closing save confirm modal must discard remaining prefetch queue")

	# Transient reset clears queued prefetches.
	root._save_slot_prefetch_queue.assign(["cg/extra3.jpg"])
	root.assets = orig_assets
	root._reset_presentation_transient_state()
	if not root._save_slot_prefetch_queue.is_empty():
		failures.append("_reset_presentation_transient_state must clear _save_slot_prefetch_queue")

	if FileAccess.file_exists(slot_path):
		DirAccess.remove_absolute(slot_path)
	root.session.InvalidateSaveCache()

	# AssetDB.has_pending_prefetches starts false on clean AssetDB.
	if root.assets.has_pending_prefetches():
		failures.append("clean AssetDB must report has_pending_prefetches() == false")

	remove_child(root)
	root.queue_free()


func _test_accumulator_flight_folding_and_android_memory_diagnostics(script: GDScript, failures: Array[String]) -> void:
	# 1. Fixed 60 Hz accumulator exact 1/N snap (1/60, 1/90, 1/120) accumulates zero drift over long runs.
	for case_cfg in [
		{"name": "60Hz", "dt": 1.0 / 60.0, "ticks": 6000, "expected_steps": 6000},
		{"name": "90Hz", "dt": 1.0 / 90.0, "ticks": 9000, "expected_steps": 6000},
		{"name": "120Hz", "dt": 1.0 / 120.0, "ticks": 12000, "expected_steps": 6000},
	]:
		var acc := 0.0
		var total_steps := 0
		var total_dropped := 0
		var dt := float(case_cfg["dt"])
		for _i in range(int(case_cfg["ticks"])):
			var res: Dictionary = script.step_fixed_accumulator(acc, dt, 4)
			acc = float(res["accumulator"])
			total_steps += int(res["steps"])
			total_dropped += int(res["dropped"])
		if total_steps != int(case_cfg["expected_steps"]) or total_dropped != 0 or acc > 1e-11:
			failures.append("60Hz accumulator %s drifted: steps=%d expected=%d dropped=%d rem=%.15f" % [
				str(case_cfg["name"]), total_steps, int(case_cfg["expected_steps"]), total_dropped, acc
			])

	# Anti-spiral cap maxSteps=4 clamps large stalls and reports DroppedSteps accurately.
	var stall_res: Dictionary = script.step_fixed_accumulator(0.0, 0.5, 4)
	if int(stall_res["steps"]) != 4 or int(stall_res["dropped"]) != 26:
		failures.append("60Hz accumulator 0.5s stall expected steps=4 dropped=26 (got %s)" % str(stall_res))

	# 60 Hz non-interpolated cadence lock suppresses 0/2-step beating under small jitter.
	var lock_acc := 0.0
	for jitter_dt in [0.0161, 0.0172, 0.0163, 0.0170, 0.0165, 0.0168]:
		var lock_res: Dictionary = script.step_fixed_accumulator(lock_acc, jitter_dt, 4, true)
		lock_acc = float(lock_res["accumulator"])
		if int(lock_res["steps"]) != 1 or lock_acc != 0.0 or int(lock_res["dropped"]) != 0:
			failures.append("60Hz single-step lock must absorb +/-2ms jitter (dt=%.4f got %s)" % [jitter_dt, str(lock_res)])
	var lock_catchup: Dictionary = script.step_fixed_accumulator(0.0, 0.035, 4, true)
	if int(lock_catchup["steps"]) != 2:
		failures.append("60Hz single-step lock must still catch up 2 steps on a 35ms hitch (got %s)" % str(lock_catchup))

	# Truncated WAV buffer sanitization clamps RIFF and data chunk sizes without losing valid audio.
	var wav_valid := PackedByteArray()
	wav_valid.resize(48)
	wav_valid[0] = 0x52; wav_valid[1] = 0x49; wav_valid[2] = 0x46; wav_valid[3] = 0x46
	wav_valid.encode_u32(4, 40)
	wav_valid[8] = 0x57; wav_valid[9] = 0x41; wav_valid[10] = 0x56; wav_valid[11] = 0x45
	wav_valid[12] = 0x66; wav_valid[13] = 0x6D; wav_valid[14] = 0x74; wav_valid[15] = 0x20
	wav_valid.encode_u32(16, 16)
	wav_valid.encode_u16(20, 1); wav_valid.encode_u16(22, 1)
	wav_valid.encode_u32(24, 22050); wav_valid.encode_u32(28, 44100)
	wav_valid.encode_u16(32, 2); wav_valid.encode_u16(34, 16)
	wav_valid[36] = 0x64; wav_valid[37] = 0x61; wav_valid[38] = 0x74; wav_valid[39] = 0x61
	wav_valid.encode_u32(40, 4)
	var wav_trunc := wav_valid.duplicate()
	wav_trunc.encode_u32(4, 43)
	wav_trunc.encode_u32(40, 7)
	var sanitized_wav := AssetDB.MediaSniffer.sanitize_wav_bytes(wav_trunc)
	if sanitized_wav.decode_u32(4) != 40 or sanitized_wav.decode_u32(40) != 4:
		failures.append("truncated WAV sanitizer must clamp RIFF/data sizes to buffer length (got riff=%d data=%d)" % [
			sanitized_wav.decode_u32(4), sanitized_wav.decode_u32(40)
		])
	var decoded_wav := AssetDB.MediaSniffer.audio_from_bytes(wav_trunc, "wav")
	if not (decoded_wav is AudioStreamWAV):
		failures.append("sanitized truncated WAV must decode to AudioStreamWAV")

	# 2. CrashFlightRecorder folds consecutive identical entries while preserving redaction and ring cap.
	var fold_dir := ProjectSettings.globalize_path("user://flight_fold_test")
	DirAccess.make_dir_recursive_absolute(fold_dir)
	var fold_log := fold_dir.path_join("flight_recorder.log")
	var fold_crash := fold_dir.path_join("last_crash_flight.log")
	var rec := _CrashFlightRecorder.new(fold_log, fold_crash)
	rec.begin_session(false)
	rec.record("WARN_SPAM", "failed open C:\\Users\\secret_user\\save.json", null, false)
	rec.record("WARN_SPAM", "failed open C:\\Users\\secret_user\\save.json", null, false)
	rec.record("WARN_SPAM", "failed open C:\\Users\\secret_user\\save.json", null, false)
	if rec.entry_count() != 1:
		failures.append("consecutive identical flight logs must fold into 1 entry (got %d)" % rec.entry_count())
	var folded_entries := rec.entries()
	if folded_entries.is_empty() or not folded_entries[0].contains("同上再重复 2 次") or folded_entries[0].contains("secret_user"):
		failures.append("folded flight entry must contain repeat count and redact paths (got %s)" % str(folded_entries))
	rec.record("OTHER_EVENT", "distinct", null, false)
	rec.record("WARN_SPAM", "failed open C:\\Users\\secret_user\\save.json", null, false)
	if rec.entry_count() != 3:
		failures.append("non-consecutive identical flight log must start a new entry (got %d)" % rec.entry_count())
	rec.flush_to_disk()
	var disk_txt := FileAccess.get_file_as_string(fold_log)
	if not disk_txt.contains("同上再重复 2 次") or disk_txt.contains("secret_user"):
		failures.append("flushed flight log must keep folded repeat suffix and redaction")

	# 2b. Async heartbeat flush persists latest payload and cannot race past synchronous CLEAN_EXIT.
	var async_dir := ProjectSettings.globalize_path("user://flight_async_test")
	DirAccess.make_dir_recursive_absolute(async_dir)
	var async_log := async_dir.path_join("flight_recorder.log")
	var async_crash := async_dir.path_join("last_crash_flight.log")
	var async_rec := _CrashFlightRecorder.new(async_log, async_crash)
	async_rec.begin_session(false)
	async_rec.record("HEARTBEAT", "seq=1", null, false)
	async_rec.flush_to_disk_async()
	async_rec.record("HEARTBEAT", "seq=2", null, false)
	async_rec.flush_to_disk_async()
	async_rec.wait_for_async_flush()
	var async_disk := FileAccess.get_file_as_string(async_log)
	if async_rec.flush_count() < 1 or not async_disk.contains("seq=2"):
		failures.append("async flight flush must persist the latest heartbeat payload (count=%d)" % async_rec.flush_count())
	for seq in range(3, 8):
		async_rec.record("HEARTBEAT", "seq=%d" % seq, null, false)
		async_rec.flush_to_disk_async()
	async_rec.record_clean_exit(null)
	var exit_disk := FileAccess.get_file_as_string(async_log)
	if not exit_disk.strip_edges().ends_with("[CLEAN_EXIT] graceful"):
		failures.append("synchronous CLEAN_EXIT must not be overwritten by async heartbeat flush")
	var verify_clean := _CrashFlightRecorder.new(async_log, async_crash)
	if verify_clean.begin_session(false):
		failures.append("begin_session must treat async heartbeat + CLEAN_EXIT log as clean")
	if FileAccess.file_exists(async_log):
		DirAccess.remove_absolute(async_log)
	if FileAccess.file_exists(async_crash):
		DirAccess.remove_absolute(async_crash)
	DirAccess.remove_absolute(async_dir)

	# 3. Android on-demand getMemoryInfo, mobile heartbeat, low_memory_count, and dropped_steps diagnostics.
	var root := Control.new()
	root.set_script(script)
	add_child(root)
	var mem_stub_script := GDScript.new()
	mem_stub_script.source_code = (
		"extends RefCounted\n"
		+ "func getSupportedRefreshRates() -> PackedFloat32Array:\n\treturn PackedFloat32Array([120.0, 60.0])\n"
		+ "func setTargetFrameRate(_fps: int) -> bool:\n\treturn true\n"
		+ "func getMemoryInfo() -> String:\n\treturn \"{\\\"availMem\\\":2147483648,\\\"totalMem\\\":12884901888,\\\"threshold\\\":268435456,\\\"lowMemory\\\":false}\"\n"
	)
	mem_stub_script.reload()
	root._prefs.platform_kind_override = "android"
	root._prefs.android_plugin_override = mem_stub_script.new()
	root.dropped_steps = 7
	root.assets.on_low_memory()
	var hb_line: String = str(root._record_mobile_heartbeat())
	if not hb_line.contains("[HEARTBEAT]") or not hb_line.contains("low_mem=1") or not hb_line.contains("dropped_steps=7") or not hb_line.contains("android_mem=2048/12288MiB"):
		failures.append("mobile heartbeat must record low_mem, dropped_steps, and Android memory info (got %s)" % hb_line)
	var diag: String = str(root.build_diagnostics_report())
	if not diag.contains("dropped_steps=7") or not diag.contains("low_memory_count:1") or not diag.contains("android_memory=avail:2147483648"):
		failures.append("build_diagnostics_report must include dropped_steps, low_memory_count, and android_memory")
	if root.flight_recorder != null:
		root.flight_recorder.wait_for_async_flush()
	remove_child(root)
	root.queue_free()


func _test_mobile_ux_settings_double_tap_and_title_save_delete(script: GDScript, failures: Array[String]) -> void:
	var root := Control.new()
	root.set_script(script)
	add_child(root)
	root._modal_release_guard = false
	root._boot_splash = null

	# 1. MobileQuickDrawer 2-tier layout & DrawerTab geometric preservation.
	root.overlays.set_touch_ui_enabled(true)
	root.phase = "bedroom"
	root.overlays.update_drawer_state(false, true, "60 fps", "平滑", "save", false, "中", false, "1.0x", "关")
	if root.overlays._drawer_tab == null or root.overlays._drawer_tab.z_index != 96 \
			or root.overlays._drawer_tab.size != Vector2(64.0, 34.0):
		failures.append("DrawerTab must stay 64x34 at z_index=96")
	root.overlays.open_drawer()
	if root.overlays._drawer_root.z_index != 125 or not is_equal_approx(root.overlays._drawer_panel.size.x, 252.0):
		failures.append("MobileQuickDrawer must be 252px wide at z_index=125 (got w=%.1f z=%d)" % [
			root.overlays._drawer_panel.size.x, root.overlays._drawer_root.z_index
		])
	if not root.overlays._drawer_gameplay_box.visible or not root.overlays._drawer_title_btn.visible \
			or root.overlays._drawer_mods_btn.visible or not root.overlays._drawer_settings_btn.visible:
		failures.append("Gameplay drawer must show thumb grid, auto-read row, transfer, settings, return_title and hide Mod Manager")
	if root.overlays._drawer_close_btn == null or root.overlays._drawer_scroll.is_ancestor_of(root.overlays._drawer_close_btn):
		failures.append("Drawer close footer button must stay pinned outside the scroll container")

	# Title mode hides gameplay sections and return_title, showing Transfer / Mod Manager / Settings / Close.
	root.overlays.update_drawer_state(true, true, "60 fps", "平滑", "title", false, "中", false, "1.0x", "关")
	if root.overlays._drawer_gameplay_box.visible or root.overlays._drawer_title_btn.visible \
			or not root.overlays._drawer_mods_btn.visible or not root.overlays._drawer_transfer_btn.visible \
			or not root.overlays._drawer_settings_btn.visible:
		failures.append("Title drawer must hide gameplay grid/auto-read/return_title and show Transfer, Mod Manager, Settings")
	root.overlays.close_drawer()

	# 2. SystemSettingsModal 4 tabs, safe-area clamp, open_audio_settings routing, direct setters, and per-tab reset.
	root.open_audio_settings()
	if not root.settings_open() or not root.audio_settings_open() \
			or root.overlays.settings_active_tab() != "audio" \
			or root.overlays._settings_root.z_index != 132:
		failures.append("open_audio_settings must open SystemSettingsModal on audio tab at z_index=132")
	if root.overlays._settings_panel.size != Vector2(720.0, 476.0):
		failures.append("SystemSettingsModal default size must be 720x476 (got %s)" % str(root.overlays._settings_panel.size))
	root.overlays.apply_safe_area({"left": 64.0, "right": 64.0, "top": 56.0, "bottom": 56.0})
	if root.overlays._settings_panel.size.y > (576.0 - 112.0 - 24.0) + 0.1:
		failures.append("SystemSettingsModal must clamp within safe area minus 24px (got %s)" % str(root.overlays._settings_panel.size))
	root.overlays.apply_safe_area({})

	# Display tab direct controls + per-tab reset isolation.
	root.overlays.select_settings_tab("display")
	root.set_target_fps(30, false)
	root.set_scaling_mode(0, false)
	root.set_low_power_idle_throttle(true, false)
	root.set_touch_choice_double_tap(true, false)
	if not root.touch_choice_double_tap_enabled():
		failures.append("set_touch_choice_double_tap(true) must update preference")
	root.overlays.reset_current_settings_tab()
	if root.target_fps() != 60 or root._prefs.scale_mode_idx != 2 or not root.touch_choice_double_tap_enabled():
		failures.append("resetting Display tab must restore Display defaults without touching Controls tab")

	# Controls tab: gamepad auto-expands when connected, and resetting Controls restores touch_choice_double_tap=false.
	root.router.handle_joy_connection_changed(0, true, "TestPad")
	root.open_settings("controls")
	if not root.overlays._settings_gamepad_expanded:
		failures.append("SystemSettingsModal controls tab must auto-expand gamepad section when a gamepad is connected")
	root.overlays.reset_current_settings_tab()
	if root.touch_choice_double_tap_enabled() or root._prefs.auto_read_speed != 1:
		failures.append("resetting Controls tab must restore touch_choice_double_tap=false and auto_read_speed=1")
	root.router.handle_joy_connection_changed(0, false, "TestPad")

	# Tools tab shows read-only runtime status and disables reset button.
	root.overlays.select_settings_tab("tools")
	var tools_txt: String = root.overlays._settings_status_label.text
	if not root.overlays._settings_reset_btn.disabled or not tools_txt.contains("帧率档位") or not tools_txt.contains("丢步计数"):
		failures.append("SystemSettingsModal tools tab must disable reset button and render runtime status card")
	root.close_settings()

	# 3. touch_choice_double_tap defaults to false, persists in config, and gates touch-only ChoiceWindow taps.
	var fresh_prefs := DisplayAndHotkeyPrefs.new()
	if fresh_prefs.touch_choice_double_tap:
		failures.append("touch_choice_double_tap must default to false")
	var dt_cfg := ProjectSettings.globalize_path("user://touch_double_tap_test.cfg")
	fresh_prefs.touch_choice_double_tap = true
	fresh_prefs.save_display_settings(null, dt_cfg, true)
	var reload_prefs := DisplayAndHotkeyPrefs.new()
	reload_prefs.load_display_settings(null, null, null, dt_cfg, true)
	if not reload_prefs.touch_choice_double_tap:
		failures.append("touch_choice_double_tap must persist across save/load display settings")
	if FileAccess.file_exists(dt_cfg):
		DirAccess.remove_absolute(dt_cfg)

	# State machine verification: default OFF confirms on single tap; ON enforces 80ms blind zone + 2000ms window.
	root.phase = "bedroom"
	root._modal_release_guard = false
	root.choice.set_touch_mode(true)
	var picked := [-99]
	var pick_cb := func(idx: int) -> void: picked[0] = idx
	root.choice.chosen.connect(pick_cb)

	# Default OFF: single touch tap commits immediately.
	root.set_touch_choice_double_tap(false, false)
	root.choice.open(PackedStringArray(["选项A", "选项B"]), Vector2(512.0, 288.0), true, 0)
	var rows_off: Array = root.choice.row_rects()
	var row0_center: Vector2 = (rows_off[0] as Rect2).get_center()
	var row1_center: Vector2 = (rows_off[1] as Rect2).get_center()
	root.router.last_input_source = "touch"
	root.router.hover_position = row1_center
	root.router.mouse_seen = true
	root._on_action()
	if picked[0] != 1:
		failures.append("touch_choice_double_tap=false must confirm choice on first touch tap (got %d)" % picked[0])

	# Enabled ON: first tap highlights & arms without confirming; <80ms ignored; 80..2000ms confirms; >2000ms re-arms; different row switches.
	picked[0] = -99
	root.set_touch_choice_double_tap(true, false)
	root.choice.open(PackedStringArray(["选项A", "选项B"]), Vector2(512.0, 288.0), true, 0)
	root.choice.clock_msec_override = 1000
	root._modal_release_guard = false
	root.router.last_input_source = "touch"
	root.router.hover_position = row0_center
	root._on_action()
	if picked[0] != -99 or not root.choice.is_open or root.choice.touch_armed_index() != 0:
		failures.append("first touch tap with double-tap enabled must arm row 0 without confirming")
	# Bounce inside 80ms blind zone is ignored.
	root.choice.clock_msec_override = 1040
	root._on_action()
	if picked[0] != -99 or root.choice.touch_armed_index() != 0:
		failures.append("touch bounce within 80ms blind zone must not confirm")
	# Tap on another row switches highlight and resets timer without confirming.
	root.choice.clock_msec_override = 1300
	root.router.hover_position = row1_center
	root._on_action()
	if picked[0] != -99 or root.choice.selected != 1 or root.choice.touch_armed_index() != 1:
		failures.append("tapping a different row must switch armed highlight to row 1 without confirming")
	# Tap after 2000ms window re-arms instead of confirming.
	root.choice.clock_msec_override = 3400
	root._on_action()
	if picked[0] != -99 or root.choice.touch_armed_index() != 1:
		failures.append("touch tap after 2000ms timeout must re-arm without confirming")
	# Second tap within [80ms, 2000ms] confirms row 1.
	root.choice.clock_msec_override = 3650
	root._on_action()
	if picked[0] != 1 or root.choice.is_open:
		failures.append("second touch tap within 80..2000ms on armed row must confirm row 1 (got %d)" % picked[0])

	# Armed override_rects hit-testing outside _draw() must stay pure and confirm cleanly on second tap.
	picked[0] = -99
	root._modal_release_guard = false
	root.choice.open(PackedStringArray(["标题项A", "标题项B"]), Vector2(512.0, 288.0), true, 0)
	var override_boxes := [Rect2(120.0, 120.0, 220.0, 44.0), Rect2(120.0, 180.0, 220.0, 44.0)]
	root.choice.set_override_rects(override_boxes)
	root.choice.clock_msec_override = 4000
	root.router.last_input_source = "touch"
	root.router.hover_position = (override_boxes[0] as Rect2).get_center()
	root._on_action()
	if picked[0] != -99 or not root.choice.is_touch_armed(4050) or root.choice.touch_armed_index() != 0:
		failures.append("override_rects first touch tap with double-tap enabled must arm row 0 without confirming")
	var armed_override_rects: Array = root.choice.row_rects()
	if armed_override_rects.size() != 2 or not root.choice.hits_any_row((override_boxes[0] as Rect2).get_center()):
		failures.append("armed override_rects hit-testing must return override rects cleanly outside _draw()")
	root.choice.clock_msec_override = 4200
	root._on_action()
	if picked[0] != 0 or root.choice.is_open:
		failures.append("override_rects second touch tap within confirm window must confirm row 0 (got %d)" % picked[0])

	# Mouse click confirms immediately on first click even when touch_choice_double_tap=true.
	picked[0] = -99
	root._modal_release_guard = false
	root.choice.open(PackedStringArray(["选项A", "选项B"]), Vector2(512.0, 288.0), true, 0)
	root.router.last_input_source = "mouse"
	root.router.hover_position = row0_center
	root._on_action()
	if picked[0] != 0 or root.choice.is_open:
		failures.append("mouse click must still confirm choice immediately when touch_choice_double_tap=true")
	root.choice.chosen.disconnect(pick_cb)
	root.choice.clock_msec_override = -1
	root.set_touch_choice_double_tap(false, false)

	# 4. Title-only save deletion inside open_save_confirm + secondary confirm focus on Cancel + page preservation.
	var del_slot := 28
	var del_path: String = str(root.session.SlotSavePath(del_slot))
	var del_bak := del_path + ".bak"
	var del_thumb: String = str(root.session.SaveDirectory).path_join("save%d.jpg" % del_slot)
	var sample_save := FileAccess.open(del_path, FileAccess.WRITE)
	if sample_save != null:
		sample_save.store_string("{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"map_id\":1005,\"map_file\":\"SampleMapA.mps\"}")
		sample_save.close()
	var sample_bak := FileAccess.open(del_bak, FileAccess.WRITE)
	if sample_bak != null:
		sample_bak.store_string("{\"schema\":\"lwsmf.save\",\"schema_version\":3,\"map_id\":1005,\"map_file\":\"SampleMapA.mps\"}")
		sample_bak.close()
	var sample_thumb := FileAccess.open(del_thumb, FileAccess.WRITE)
	if sample_thumb != null:
		sample_thumb.store_buffer(PackedByteArray([0xFF, 0xD8, 0xFF, 0xD9]))
		sample_thumb.close()
	root.session.InvalidateSaveCache()

	# Gameplay mode must NEVER show delete button.
	root.overlays.set_touch_ui_enabled(false)
	root.overlays.open_save_confirm(del_slot, Vector2.ZERO, false, true, true, false)
	if bool(root.overlays.save_confirm_mode_state().get("can_delete", true)):
		failures.append("in-game open_save_confirm must strictly hide delete button")
	root.overlays.cancel_save_overwrite()

	# Title save mode (not load mode) and slot 0 (autosave) must NEVER show delete button.
	root.overlays.open_save_confirm(del_slot, Vector2.ZERO, false, true, false, true)
	if bool(root.overlays.save_confirm_mode_state().get("can_delete", true)):
		failures.append("non-load open_save_confirm must hide delete button")
	root.overlays.cancel_save_overwrite()
	root.overlays.open_save_confirm(0, Vector2.ZERO, false, true, true, true)
	if bool(root.overlays.save_confirm_mode_state().get("can_delete", true)):
		failures.append("slot 0 autosave must never show delete button")
	root.overlays.cancel_save_overwrite()

	# Title load confirm on non-empty manual slot shows delete button without initial focus.
	root.phase = "title"
	root.vm.StartEvent(131)
	root.overlays.open_save_confirm(del_slot, Vector2.ZERO, false, true, true, true)
	var st_title_del: Dictionary = root.overlays.save_confirm_mode_state()
	if not bool(st_title_del.get("can_delete", false)):
		failures.append("title load confirm on non-empty manual slot must show delete button")
	if root.overlays._save_confirm_delete_btn.has_focus():
		failures.append("delete button must never be initial focus in open_save_confirm")

	# Clicking delete opens secondary confirm with slot number and initial focus forced on Cancel.
	if not root.overlays.open_save_delete_confirm() or not root.overlays.save_delete_confirm_open():
		failures.append("open_save_delete_confirm must open secondary delete confirmation modal")
	if not root.overlays._save_delete_confirm_label.text.contains("28"):
		failures.append("secondary delete confirmation must name slot 28 (got %s)" % root.overlays._save_delete_confirm_label.text)
	if not root.overlays._save_delete_confirm_cancel_btn.has_focus():
		failures.append("secondary delete confirmation must force initial focus onto Cancel button")
	# Cancelling secondary confirm leaves save intact and primary confirm open.
	root.overlays.cancel_save_delete_confirm()
	if root.overlays.save_delete_confirm_open() or not root.overlays.save_confirm_open() or not FileAccess.file_exists(del_path):
		failures.append("cancelling secondary delete confirm must preserve save file and primary modal")

	# Confirming deletion removes main + bak + thumb, invalidates cache, closes both modals, and preserves page index.
	root.overlays.open_save_delete_confirm()
	if not root.overlays.confirm_save_delete():
		failures.append("confirm_save_delete must return true when confirmed")
	if root.overlays.save_delete_confirm_open() or root.overlays.save_confirm_open():
		failures.append("confirm_save_delete must close both confirmation modals")
	if FileAccess.file_exists(del_path) or FileAccess.file_exists(del_bak) or FileAccess.file_exists(del_thumb) or root.session.SlotExists(del_slot):
		failures.append("confirm_save_delete must atomically delete save file, backup, thumbnail, and invalidate cache")
	var expected_page := int((del_slot - 1) / 4)
	if int(root.session.GetCommonEventSelf(131, 11)) != expected_page:
		failures.append("title save delete refresh must preserve current page %d (got %d)" % [expected_page, int(root.session.GetCommonEventSelf(131, 11))])

	root.vm.StopAll()
	remove_child(root)
	root.queue_free()


func _test_r24_save_transfer_and_golden_slot_loads(script, failures: Array[String]) -> void:
	var root = script.new()
	add_child(root)
	root.overlays.open_save_transfer(root.session.SaveDirectory, root.session)

	# 1. Transfer modal stays strictly file-based with zero clipboard save-code UI.
	var clipboard_hits: Array[String] = []
	var queue: Array[Node] = [root.overlays._transfer_root]
	while not queue.is_empty():
		var node: Node = queue.pop_front()
		if node is TextEdit:
			clipboard_hits.append("unexpected TextEdit in SaveTransferModal: %s" % node.name)
		elif node is LineEdit and not root.overlays._transfer_lan_qr_view.is_ancestor_of(node):
			clipboard_hits.append("unexpected non-LAN LineEdit in SaveTransferModal: %s" % node.name)
		elif node is Button:
			var label_txt: String = (node as Button).text
			for banned in ["剪贴板", "粘贴存档", "复制存档", "存档码"]:
				if label_txt.contains(banned):
					clipboard_hits.append("unexpected clipboard save button: %s" % label_txt)
		for child in node.get_children():
			queue.append(child)
	for hit in clipboard_hits:
		failures.append(hit)

	# Export Step 2 exposes .wsv + Z1 for single-slot scope and B1 for all-slot scope.
	root.overlays._open_export_step2("single", 1)
	if not root.overlays._transfer_fmt_r24_wsv_btn.visible \
			or not root.overlays._transfer_fmt_r24_z1_btn.visible \
			or root.overlays._transfer_fmt_r24_b1_btn.visible:
		failures.append("Export Step 2 single scope must show r24.wsv/r24.z1 and hide r24.b1")
	root.overlays._open_export_step2("all", 1)
	if root.overlays._transfer_fmt_r24_wsv_btn.visible \
			or root.overlays._transfer_fmt_r24_z1_btn.visible \
			or not root.overlays._transfer_fmt_r24_b1_btn.visible:
		failures.append("Export Step 2 all scope must show r24.b1 and hide r24.wsv/r24.z1")
	root.overlays._set_transfer_view("main")

	# 2. Inspect and import the golden Unity R24 WOLFSAVE-B1 bundle through the file-import UI path.
	var golden_path := ProjectSettings.globalize_path("res://core_cs.Tests/Fixtures/WolfSave_all_20261224_1710.txt")
	if not FileAccess.file_exists(golden_path):
		failures.append("missing golden R24 fixture at %s" % golden_path)
	else:
		var inspect_b1: Dictionary = PlayOverlays.inspect_import_file(
			golden_path, root.session, root.session.SaveDirectory, "WolfSave_all_20261224_1710.txt"
		)
		if not bool(inspect_b1.get("ok", false)) \
				or str(inspect_b1.get("mode", "")) != "batch" \
				or str(inspect_b1.get("source_kind", "")) != "r24_bundle" \
				or str(inspect_b1.get("format_id", "")) != "r24.wsv" \
				or int(inspect_b1.get("slot_count", 0)) != 3:
			failures.append("inspect_import_file on golden R24 B1 bundle failed: %s" % str(inspect_b1))

		root.overlays._on_transfer_file_selected(golden_path)
		if root.overlays.save_transfer_view() != "import_batch_confirm":
			failures.append("selecting R24 B1 bundle must open import_batch_confirm view (got %s)" % root.overlays.save_transfer_view())
		root.overlays._confirm_batch_import()
		root.overlays.close_save_transfer()
		for slot_id in [1, 2, 3]:
			if not root.session.SlotExists(slot_id):
				failures.append("R24 B1 bundle import must materialize slot %d" % slot_id)

		# 3. Load all three golden slots into live GameRoot and step frames without VM faults.
		var slot_checks: Array[Dictionary] = [
			{"slot": 1, "v4": 20, "v62": 0, "v64": 0, "v7": 2446, "bgm_tail": "yuuyake.mp3"},
			{"slot": 2, "v4": 23, "v62": 0, "v64": 1, "v7": 8886, "bgm_tail": "nc51105.ogg"},
			{"slot": 3, "v4": 23, "v62": 5, "v64": 1, "v7": 8886, "bgm_tail": "se_akimusi2.ogg"},
		]
		for sc in slot_checks:
			var slot_num := int(sc["slot"])
			if not root.session.LoadGameFromSlot(slot_num):
				failures.append("GameRoot failed to load imported R24 golden slot %d: %s" % [slot_num, root.session.LastError])
				continue
			for _step in range(10):
				root.advance_frame()
			if root.vm.Faulted:
				failures.append("R24 golden slot %d faulted the VM during live playback" % slot_num)
			if root.session.Phase != "bedroom" or root.session.MapId != 1005:
				failures.append("R24 golden slot %d must enter playable SampleMapA bedroom (phase=%s map=%d)" % [slot_num, root.session.Phase, root.session.MapId])
			if root.vm.GetVar(4) != int(sc["v4"]) or root.vm.GetVar(62) != int(sc["v62"]) or root.vm.GetVar(64) != int(sc["v64"]):
				failures.append("R24 golden slot %d state vars mismatch (v4=%d v62=%d v64=%d)" % [slot_num, root.vm.GetVar(4), root.vm.GetVar(62), root.vm.GetVar(64)])
			if root.vm.GetVar(7) != int(sc["v7"]):
				failures.append("R24 golden slot %d money var7 mismatch (got %d, want %d)" % [slot_num, root.vm.GetVar(7), int(sc["v7"])])
			var bgm_file: String = root.audio.current_file(AudioManager.CHANNEL_BGM)
			if not bgm_file.to_lower().ends_with(str(sc["bgm_tail"])):
				failures.append("R24 golden slot %d BGM mismatch (got %s, want *%s)" % [slot_num, bgm_file, str(sc["bgm_tail"])])

		# 4. Export .wsv, WOLFSAVE-Z1 .txt, and WOLFSAVE-B1 .txt via PlayOverlays and round-trip inspect/import.
		root.overlays.open_save_transfer(root.session.SaveDirectory, root.session)
		var r24_dir := ProjectSettings.globalize_path("user://test_r24_transfer_e2e")
		_remove_test_tree(r24_dir)
		DirAccess.make_dir_recursive_absolute(r24_dir)
		var out_wsv := r24_dir.path_join("slot3.wsv")
		var out_z1 := r24_dir.path_join("WolfSave_slot03.txt")
		var out_b1 := r24_dir.path_join("WolfSave_all.txt")

		if not root.overlays._execute_single_export(3, "r24.wsv", out_wsv, false) or not FileAccess.file_exists(out_wsv):
			failures.append("PlayOverlays single export r24.wsv failed")
		else:
			var wsv_info: Dictionary = PlayOverlays.inspect_import_file(out_wsv, root.session)
			if not bool(wsv_info.get("ok", false)) or str(wsv_info.get("format_id", "")) != "r24.wsv" or str(wsv_info.get("mode", "")) != "single":
				failures.append("re-inspect exported r24.wsv failed: %s" % str(wsv_info))
			var wsv_imp: Dictionary = PlayOverlays.apply_single_import_to_slot(wsv_info, out_wsv, 19, root.session.SaveDirectory, root.session)
			if not bool(wsv_imp.get("ok", false)) or not root.session.LoadGameFromSlot(19) or root.vm.GetVar(62) != 5:
				failures.append("re-importing exported r24.wsv into slot 19 failed: %s" % str(wsv_imp))

		if not root.overlays._execute_single_export(3, "r24.z1", out_z1, false) or not FileAccess.file_exists(out_z1):
			failures.append("PlayOverlays single export r24.z1 failed")
		else:
			var z1_info: Dictionary = PlayOverlays.inspect_import_file(out_z1, root.session)
			if not bool(z1_info.get("ok", false)) or str(z1_info.get("format_id", "")) != "r24.wsv" or int(z1_info.get("suggested_slot", -1)) != 3:
				failures.append("re-inspect exported r24.z1 failed: %s" % str(z1_info))
			var z1_imp: Dictionary = PlayOverlays.apply_single_import_to_slot(z1_info, out_z1, 20, root.session.SaveDirectory, root.session)
			if not bool(z1_imp.get("ok", false)) or not root.session.LoadGameFromSlot(20) or root.vm.GetVar(64) != 1:
				failures.append("re-importing exported r24.z1 into slot 20 failed: %s" % str(z1_imp))

		if not root.overlays._execute_all_export("r24.b1", out_b1, false) or not FileAccess.file_exists(out_b1):
			failures.append("PlayOverlays all export r24.b1 failed")
		else:
			var b1_info: Dictionary = PlayOverlays.inspect_import_file(out_b1, root.session)
			if not bool(b1_info.get("ok", false)) or str(b1_info.get("source_kind", "")) != "r24_bundle" or int(b1_info.get("slot_count", 0)) < 3:
				failures.append("re-inspect exported r24.b1 failed: %s" % str(b1_info))

		_remove_test_tree(r24_dir)
		DirAccess.remove_absolute(r24_dir)

	root.overlays.close_save_transfer()
	for clean_slot in [1, 2, 3, 19, 20]:
		var sp: String = root.session.SlotSavePath(clean_slot)
		if FileAccess.file_exists(sp):
			DirAccess.remove_absolute(sp)
		if FileAccess.file_exists(sp + ".bak"):
			DirAccess.remove_absolute(sp + ".bak")
	root.session.InvalidateSaveCache()

	root.vm.StopAll()
	remove_child(root)
	root.free()

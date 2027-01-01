extends Node
## W4 daytime menus: opcode 124 answers from the real picture stage, and opcode 150 text
## pictures render their HUD text instead of a placeholder. No assets are invented here:
## CE217/CE251 literals are drawn through the same path the VM uses.

var checks := 0
var failures := 0


class ExternalPathAssetDB:
	extends AssetDB

	func resolve(_logical: String, _media_kind: String = "any", _skip_mod: bool = false) -> String:
		return "C:\\Users\\AuditSecretUser\\mods\\override\\Picture\\hero.png"

	func hd_scale(_logical: String) -> float:
		return 1.0


func check(ok: bool, what: String) -> void:
	checks += 1
	if not ok:
		failures += 1
		printerr("FAIL ", what)


func _ready() -> void:
	if get_meta("_unified_runner", false):
		return
	var ok: bool = await run_suite()
	get_tree().quit(0 if ok else 1)


func run_suite() -> bool:
	checks = 0
	failures = 0
	var assets := AssetDB.new()
	var stage := PictureStage.new(assets)
	add_child(stage)

	# CE251 weekday rows: a button under a text label at (512,230).
	var button := stage.draw_picture(1200, 0, "SystemFile/WindowBase.png", "",
		[0, 1, 1, 1, 255, 512, 230, 100, 0], 1, 0)
	check(button != null, "CE251 button 1200 draws")
	var button_texture := assets.texture("SystemFile/WindowBase.png")
	check(button_texture != null, "base button texture exists")
	if button_texture != null:
		var half := button_texture.get_size() * 0.5
		check(stage.picture_state(1200, 8, Vector2(512, 230)) == 1, "button centre is hovered")
		check(stage.picture_state(1200, 8, Vector2(512 - half.x - 1.0, 230)) == 0, "left of button is not hovered")

	# A text picture is anchored but its hit box stays the 1x1 window box (Rust contract).
	stage.draw_picture(1201, 0, "", "\\f[20]给店里帮忙",
		[0, 1, 1, 1, 255, 512, 230, 100, 0], 1, 2)
	check(stage.picture_state(1201, 8, Vector2(512, 230)) == 1, "CE251 text row is hoverable")
	check(stage.picture_state(1201, 10) == 1, "text picture reports field 10 = 1")
	check(stage.picture_state(1201, 9) == 1, "existing picture reports field 9 = 1")
	check(stage.picture_state(9999, 8) == -1, "missing picture reports hover -1")
	check(stage.picture_state(9999, 9) == 0, "missing picture reports existence 0")
	check(stage.picture_state(1201, 0) == 512, "field 0 returns x")
	check(stage.picture_state(1201, 1) == 230, "field 1 returns y")
	check(stage.picture_state(1201, 5) == 0, "field 5 returns 0")

	# CE217 HUD clock: 6200 is top-right anchored text, and its label must show the time.
	stage.draw_picture(6200, 0, "", "\\f[24]8:30",
		[0, 1, 1, 1, 255, 140, 7, 100, 0], 3, 2)
	check(stage.picture_state(6200, 8, Vector2(139.5, 7.5)) == 1, "top-right text hits inside its right edge")
	check(stage.picture_state(6200, 8, Vector2(140.0, 7.0)) == 0, "top-right text excludes the edge")
	var holder: Control = stage._pictures.get(6200)
	check(holder != null and holder.get_child_count() == 1, "HUD text has one child")
	if holder != null and holder.get_child_count() == 1:
		var child := holder.get_child(0)
		var label := child as PictureTextLayout.PictureTextLabel
		check(label != null and not (child is Label), "HUD text child is a lightweight PictureTextLabel Control")
		if label != null:
			print("[PictureStateTest] HUD label='%s'" % label.text)
			check(label.text == "8:30", "formatting tokens are stripped from the HUD label")
			check(label.font_size == 24, "HUD label records parsed font_size")
			check(label.size.x > 0.0 and label.size.y > 0.0, "HUD label measured positive size")

	# The VM bridge must answer 124 through the same stage, and report the WOLF mouse
	# tri-state: 2 on the rising edge, 1 while held, 0 after release.
	var vm := VmController.new()
	add_child(vm)
	check(vm.LoadPrograms(""), "programs load")
	vm.SetPictureStateProvider(stage, "picture_state")
	vm.SetPointer(512, 230)
	vm.BeginFrameInput()
	check(vm.PictureStateBridge(1200, 8) == 1, "VmController bridges hover to the stage")
	check(vm.PictureStateBridge(9999, 8) == -1, "VmController preserves missing-picture -1")
	check(vm.PictureStateBridge(9999, 9) == 0, "VmController preserves missing-picture 0")
	check(vm.EngineStateBridge(7) == 0, "no press means EngineState(7) = 0")
	vm.SetPointerPressed(true)
	vm.BeginFrameInput()
	check(vm.EngineStateBridge(7) == 2, "left press edge reports 2")
	vm.BeginFrameInput()
	check(vm.EngineStateBridge(7) == 1, "held left press reports 1")
	vm.SetPointerPressed(false)
	vm.BeginFrameInput()
	check(vm.EngineStateBridge(7) == 0, "release does not create a press")
	vm.ResetPointer()
	vm.SetPointerPressed(true)
	vm.BeginFrameInput()
	vm.BeginFrameInput()
	check(vm.EngineStateBridge(7) == 2, "an unread press survives a short wait")
	vm.BeginFrameInput()
	check(vm.EngineStateBridge(7) == 1, "a consumed press edge clears on the next frame")
	vm.SetPointerPressed(false)
	vm.SetPointer(512, 230)
	vm.BeginFrameInput()

	# Right and middle buttons share the same tri-state contract (fields 8 and 9).
	vm.SetPointerRightPressed(true)
	vm.BeginFrameInput()
	check(vm.EngineStateBridge(8) == 2, "right press edge reports 2")
	vm.BeginFrameInput()
	check(vm.EngineStateBridge(8) == 1, "held right press reports 1")
	check(vm.EngineStateBridge(7) == 0, "right press does not leak into the left field")
	vm.SetPointerRightPressed(false)
	vm.BeginFrameInput()
	check(vm.EngineStateBridge(8) == 0, "right release clears field 8")

	vm.SetPointerMiddlePressed(true)
	vm.BeginFrameInput()
	check(vm.EngineStateBridge(9) == 2, "middle press edge reports 2")
	vm.BeginFrameInput()
	check(vm.EngineStateBridge(9) == 1, "held middle press reports 1")
	vm.SetPointerMiddlePressed(false)
	vm.BeginFrameInput()
	check(vm.EngineStateBridge(9) == 0, "middle release clears field 9")

	# 124 field 10 is the wheel notch for this frame only; 11/12 are pointer motion,
	# 20/21 the raw logical position (crates/wolf-game/src/game.rs engine_state).
	vm.SetFrameWheel(3)
	check(vm.EngineStateBridge(10) == 3, "wheel notch is visible before the step")
	vm.SetPointer(100, 100)
	vm.BeginFrameInput()
	check(vm.EngineStateBridge(10) == 3, "BeginFrameInput does not consume the wheel")
	check(vm.EngineStateBridge(11) == -412, "field 11 reports pointer dx")
	check(vm.EngineStateBridge(12) == -130, "field 12 reports pointer dy")
	check(vm.EngineStateBridge(20) == 100, "field 20 reports pointer x")
	check(vm.EngineStateBridge(21) == 100, "field 21 reports pointer y")
	vm.StepFrame()
	check(vm.EngineStateBridge(10) == 0, "the wheel notch is one-frame only")

	# 124 0x1000 target -2 is the party leader (not the mouse): tile, precise x2,
	# facing and pixel centre/feet (game.rs character_state / tilemap.rs helpers).
	vm.LeaderX = 10
	vm.LeaderY = 20
	vm.LeaderFacing = 1
	check(vm.CharacterStateBridge(-2, 0) == 10, "leader tile x")
	check(vm.CharacterStateBridge(-2, 1) == 20, "leader tile y")
	check(vm.CharacterStateBridge(-2, 2) == 20, "leader precise x is tile*2")
	check(vm.CharacterStateBridge(-2, 3) == 40, "leader precise y is tile*2")
	check(vm.CharacterStateBridge(-2, 5) == 1, "leader facing")
	check(vm.CharacterStateBridge(-2, 6) == 168, "leader centre px")
	check(vm.CharacterStateBridge(-2, 8) == 168, "leader field 8 mirrors centre px")
	check(vm.CharacterStateBridge(-2, 7) == 336, "leader feet px")
	check(vm.CharacterStateBridge(-2, 10) == -1, "leader is not a map event")
	check(vm.CharacterStateBridge(-3, 0) == -2147483647 - 1, "party member 1 is unanswered")

	# Run the real CE217 clock event and assert the live HUD text picture arrives.
	vm.SetVar(4, 8)
	vm.SetVar(5, 30)
	vm.StartEvent(217)
	for _i in 12:
		vm.StepFrame()
	var clock: Control = stage._pictures.get(6200)
	check(clock != null, "CE217 draws the 6200 clock picture")
	var clock_text := ""
	if clock != null and clock.get_child_count() > 0 and clock.get_child(0) is PictureTextLayout.PictureTextLabel:
		clock_text = (clock.get_child(0) as PictureTextLayout.PictureTextLabel).text
	check(clock_text.contains("8:"), "CE217 clock text carries the hour (got '%s')" % clock_text)
	check(vm.GetVar(4) == 8, "CE217 leaves the hour at 8")
	check(vm.GetVar(5) == 30, "CE217 leaves the minute at 30")

	# 150 fade: draw from alpha 0 and ramp to the command opacity (picture.rs alpha ramp).
	stage.draw_picture(1300, 0, "", "fade probe", [100, 1, 1, 1, 255, 100, 100, 100, 0], 0, 2)
	var fade_holder: Control = stage._pictures.get(1300)
	check(fade_holder != null and fade_holder.modulate.a < 0.01, "fade draw starts transparent")
	stage.tick()
	for _i in 49:
		stage.tick()
	check(absf(fade_holder.modulate.a - 0.5) < 0.02, "fade reaches half alpha halfway (got %.3f)" % fade_holder.modulate.a)
	for _i in 51:
		stage.tick()
	check(absf(fade_holder.modulate.a - 1.0) < 0.01, "fade ends at the target opacity")

	# 150 Process Time slides from the old pose to the target.
	stage.draw_picture(1301, 0, "", "slide probe", [0, 1, 1, 1, 255, 100, 100, 100, 0], 0, 2)
	stage.draw_picture(1301, 0, "", "slide probe", [10, 1, 1, 1, 255, 200, 100, 100, 0], 0, 2)
	check(stage.picture_state(1301, 0) == 100, "slide starts from the previous x")
	for _i in 5:
		stage.tick()
	var slide_x: int = stage.picture_state(1301, 0)
	check(absf(slide_x - 150) <= 1, "slide is halfway after five of ten frames (got %d)" % slide_x)
	for _i in 5:
		stage.tick()
	check(stage.picture_state(1301, 0) == 200, "slide lands on the target x")

	# Quest card fly-in and horizontal flip (CE258/259): args[0] drives redraw slide,
	# Move scaleX squash (100 -> 0), and texture-swap Draw expand (0 -> 100).
	stage.draw_picture(1385, 0, "", "card back", [0, 1, 1, 1, 255, 1280, 300, 100, 0], 1, 2)
	stage.draw_picture(1385, 0, "", "card back", [18, 1, 1, 1, 255, 512, 300, 100, 0], 1, 2)
	check(stage.picture_state(1385, 0) == 1280, "card fly-in starts at off-screen right x=1280")
	for _i in 9:
		stage.tick()
	var fly_mid_x: int = stage.picture_state(1385, 0)
	check(absi(fly_mid_x - 896) <= 2, "card fly-in reaches midpoint after 9/18 frames (got %d)" % fly_mid_x)
	for _i in 9:
		stage.tick()
	check(stage.picture_state(1385, 0) == 512, "card fly-in lands at center x=512")

	stage.draw_picture(1385, 1, "", "", [5, 0, 0, 1, 255, 0, 0, 0, 0, 0, 33554432, 0, 0, 100, 100, 100, 100], 0, 0, [0], {"relative": true, "scale_mode": 3})
	check(int(stage._states[1385]["current"]["scale"]) == 100, "card flip half-1 starts at scaleX=100")
	for _i in 2:
		stage.tick()
	check(int(stage._states[1385]["current"]["scale"]) == 60 and int(stage._states[1385]["current"]["scale_y"]) == 100,
		"card flip half-1 squashes scaleX to 60 keeping scaleY=100 (got sx=%d sy=%d)" % [
			int(stage._states[1385]["current"]["scale"]), int(stage._states[1385]["current"]["scale_y"])])
	for _i in 3:
		stage.tick()
	check(int(stage._states[1385]["current"]["scale"]) == 0 and not (stage._pictures[1385] as Control).visible,
		"card flip half-1 reaches scaleX=0 edge-on after 5 frames")

	stage.draw_picture(1385, 0, "", "card front", [5, 1, 1, 1, 255, 0, 0, 100, 0, 0, 33554432, 0, 0, 100, 100, 100, 100], 1, 2, [0], {"relative": true, "scale_mode": 3})
	check(int(stage._states[1385]["current"]["scale"]) == 0 and int(stage._states[1385]["current"]["opacity"]) == 0,
		"card flip half-2 texture swap starts at scaleX=0 and transparent")
	for _i in 3:
		stage.tick()
	check(int(stage._states[1385]["current"]["scale"]) == 60 and int(stage._states[1385]["current"]["scale_y"]) == 100,
		"card flip half-2 expands scaleX to 60 keeping scaleY=100 (got sx=%d sy=%d)" % [
			int(stage._states[1385]["current"]["scale"]), int(stage._states[1385]["current"]["scale_y"])])
	for _i in 2:
		stage.tick()
	check(int(stage._states[1385]["current"]["scale"]) == 100 \
			and int(stage._states[1385]["current"]["opacity"]) == 255 \
			and (stage._pictures[1385] as Control).visible,
		"card flip half-2 finishes at full scaleX=100 and opacity")

	# 290: inclusive target range, shift/zoom/flash state, and no-op outside the range.
	stage.draw_picture(1302, 0, "", "effect probe", [0, 1, 1, 1, 255, 300, 200, 100, 0], 0, 2)
	check(stage.effect(2, 0, [0, 0, 1302, 1302, 10, 20, 0]), "290 shift accepts a live target")
	check(stage._states[1302]["shift"] == [10, 20], "290 shift records its offset")
	check(stage.effect(4, 10, [0, 10, 1302, 1302, 512, 288, 150]), "290 zoom accepts a live target")
	check(stage._states[1302]["zoom"] != null, "290 zoom records its state")
	check(stage.effect(0, 5, [0, 5, 1302, 1302, 100, 100, 100]), "290 flash accepts a live target")
	check(not stage.effect(0, 5, [0, 5, 1999, 1999, 100, 100, 100]), "290 flash without a target is a no-op")
	check(not stage.effect(6, 5, [0, 5, 1302, 1302, 0, 0, 0]), "290 rejects unsupported kind 6")
	var effect_holder: Control = stage._pictures.get(1302)
	stage.tick()
	check(effect_holder.modulate.r > 0.9 and effect_holder.modulate.g > 0.9, "290 flash brightens the picture")
	check(stage._states[1302]["zoom"]["elapsed"] >= 1, "290 zoom advances each tick")
	check(stage.effect(1, 0, [0, 1, 1302, 1302, 50, 0, 0]), "290 color correction accepts a live target")
	check(effect_holder.modulate.r > 1.0, "positive color correction must brighten above 1.0")

	# 150 erase range: the far endpoint rides in the long form's ERASE_SPAN argument.
	for slot in [1310, 1311, 1312, 1313]:
		stage.draw_picture(slot, 0, "", "erase probe", [0, 1, 1, 1, 255, 100, 100, 100, 0], 0, 2)
	stage.draw_picture(1310, 2, "", "", [10, 0, 0, 1313], 0, 2, [], {"has_span": true})
	for slot in [1310, 1311, 1312, 1313]:
		check(stage._states.has(slot) and bool(stage._states[slot].get("erase_after", false)),
			"150 erase span marks slot %d for removal" % slot)
	for _i in 10:
		stage.tick()
	for slot in [1310, 1311, 1312, 1313]:
		check(not stage._cmds.has(slot), "150 erase span removes slot %d" % slot)

	# 150 action 3 is Delay Reset: it cancels pending range actions and leaves every
	# visible slot in the range exactly where it is.
	for slot in [1320, 1321, 1322]:
		stage.draw_picture(slot, 0, "", "delay probe", [0, 1, 1, 1, 255, 100, 100, 100, 0], 0, 2)
	var delayed_move_args := [5, 1, 1, 1, 255, 400, 100, 100, 0, 0, 0x01000000, 4]
	stage.draw_picture(1320, 1, "", "", delayed_move_args, 0, 2)
	stage.draw_picture(1321, 1, "", "", delayed_move_args, 0, 2)
	check(stage._pending_pictures.size() == 2, "150 delay queues pending Move commands")
	stage.draw_picture(1320, 3, "", "", [1322], 0, 2, [], {"has_span": true})
	check(stage._pending_pictures.is_empty(), "150 Delay Reset span cancels pending commands")
	for slot in [1320, 1321, 1322]:
		check(stage._cmds.has(slot) and stage.picture_state(slot, 0) == 100,
			"150 Delay Reset leaves visible slot %d untouched" % slot)
	for _i in 10:
		stage.tick()
	for slot in [1320, 1321, 1322]:
		check(stage._cmds.has(slot) and stage.picture_state(slot, 0) == 100,
			"cancelled delayed Move never moves slot %d" % slot)

	# Delay waits before the Process Time transition starts. A delayed Move keeps the
	# old pose for both delay frames, then interpolates over args[0] rather than delay.
	stage.draw_picture(1323, 0, "", "delay move", [0, 1, 1, 1, 255, 100, 100, 100, 0], 0, 2)
	stage.draw_picture(1323, 1, "", "", [5, 1, 1, 1, 255, 300, 100, 100, 0, 0, 0x01000000, 2], 0, 2)
	check(stage.picture_state(1323, 0) == 100, "delayed Move does not jump on its command frame")
	for _i in 2:
		stage.tick()
	check(stage.picture_state(1323, 0) == 100, "delayed Move waits for both Delay frames")
	stage.tick()
	var delay_mid_x: int = stage.picture_state(1323, 0)
	check(delay_mid_x > 100 and delay_mid_x < 300,
		"delayed Move begins a Process Time tween after Delay (got %d)" % delay_mid_x)
	for _i in 4:
		stage.tick()
	check(stage.picture_state(1323, 0) == 300, "delayed Move lands after Process Time frames")

	# Erase uses the short-form args[1] delay and args[0] fade duration.
	stage.draw_picture(1325, 0, "", "delayed erase", [0, 1, 1, 1, 255, 100, 100, 100, 0], 0, 2)
	stage.draw_picture(1325, 2, "", "", [4, 2])
	check(stage._cmds.has(1325) and stage._pending_pictures.size() == 1,
		"delayed Erase waits instead of removing its slot immediately")
	for _i in 2:
		stage.tick()
	check(stage._cmds.has(1325) and not bool(stage._states[1325].get("erase_after", false)),
		"delayed Erase keeps the picture through its Delay frames")
	stage.tick()
	check(bool(stage._states[1325].get("erase_after", false)),
		"delayed Erase starts its fade after Delay")
	for _i in 4:
		stage.tick()
	check(not stage._cmds.has(1325), "delayed Erase removes the slot after its fade")

	# A delayed range Erase queues one action per ID; both slots keep their image
	# through the Delay and then fade independently.
	for slot in [1334, 1335]:
		stage.draw_picture(slot, 0, "", "delayed range erase", [0, 1, 1, 1, 255, 100, 100, 100, 0], 0, 2)
	stage.draw_picture(1334, 2, "", "", [4, 2, 0, 1335], 0, 2, [], {"has_span": true})
	check(stage._pending_pictures.size() == 2,
		"delayed range Erase queues one pending action per picture ID")
	for _i in 2:
		stage.tick()
	check(stage._cmds.has(1334) and stage._cmds.has(1335)
			and not bool(stage._states[1334].get("erase_after", false))
			and not bool(stage._states[1335].get("erase_after", false)),
		"delayed range Erase keeps both pictures through their Delay")
	stage.tick()
	check(bool(stage._states[1334].get("erase_after", false))
			and bool(stage._states[1335].get("erase_after", false)),
		"delayed range Erase starts both fades when it activates")
	for _i in 5:
		stage.tick()
	check(not stage._cmds.has(1334) and not stage._cmds.has(1335),
		"delayed range Erase releases both slots after the fade")

	# Wide-span (>256) delayed Erase and DelayReset must include slots queued in _pending_pictures.
	stage.draw_picture(500, 0, "", "wide pending show", [0, 1, 1, 1, 255, 100, 100, 100, 0, 0, 0, 5], 0, 2)
	stage.draw_picture(1, 2, "", "", [0, 10, 0, 1000], 0, 2, [], {"has_span": true})
	for _i in 6:
		stage.tick()
	check(stage._cmds.has(500), "slot 500 delayed Show activates before wide-span delayed Erase")
	for _i in 5:
		stage.tick()
	check(not stage._cmds.has(500), "wide-span delayed Erase 1..1000 must erase pending slot 500")
	stage.draw_picture(501, 0, "", "wide pending cancel", [0, 1, 1, 1, 255, 100, 100, 100, 0, 0, 0, 5], 0, 2)
	stage.draw_picture(1, 3, "", "", [1000], 0, 2, [], {"has_span": true})
	var has_501_pending := false
	for p_entry in stage._pending_pictures:
		if int(p_entry.get("number", 0)) == 501:
			has_501_pending = true
	check(not has_501_pending, "wide-span DelayReset 1..1000 must cancel pending slot 501")
	for _i in 10:
		stage.tick()
	check(not stage._cmds.has(501), "cancelled wide-span pending slot 501 must never appear")

	# A single-slot Delay Reset cancels only the matching slot's queued action.
	stage.draw_picture(1326, 0, "", "single reset", [0, 1, 1, 1, 255, 100, 100, 100, 0], 0, 2)
	stage.draw_picture(1327, 0, "", "single reset neighbour", [0, 1, 1, 1, 255, 100, 100, 100, 0], 0, 2)
	stage.draw_picture(1326, 1, "", "", [5, 1, 1, 1, 255, 300, 100, 100, 0, 0, 0x01000000, 3], 0, 2)
	stage.draw_picture(1327, 1, "", "", [5, 1, 1, 1, 255, 300, 100, 100, 0, 0, 0x01000000, 3], 0, 2)
	stage.draw_picture(1326, 3, "", "", [])
	check(stage._pending_pictures.size() == 1 and int(stage._pending_pictures[0]["number"]) == 1327,
		"single-slot Delay Reset cancels only its own pending action")
	for _i in 10:
		stage.tick()
	check(stage.picture_state(1326, 0) == 100 and stage.picture_state(1327, 0) == 300,
		"single-slot Delay Reset leaves the cancelled slot put and lets its neighbour run")

	# A delayed range Move is queued per picture ID. Resetting the middle ID must not
	# cancel the two neighbours, matching the manual's "picture number" scope.
	for slot in [1329, 1330, 1331]:
		stage.draw_picture(slot, 0, "", "range delay reset", [0, 1, 1, 1, 255, 100, 100, 100, 0], 0, 2)
	stage.draw_picture(1329, 1, "", "", [5, 0, 0, 1, 255, 300, 100, 100, 0, 0, 0x01000000, 4, 1331],
		0, 2, [], {"has_span": true})
	check(stage._pending_pictures.size() == 3,
		"delayed range Move queues one pending action per picture ID")
	stage.draw_picture(1330, 3, "", "", [])
	check(stage._pending_pictures.size() == 2,
		"single-slot reset during a delayed range Move cancels only the matching ID")
	for _i in 10:
		stage.tick()
	check(stage.picture_state(1329, 0) == 300 and stage.picture_state(1331, 0) == 300,
		"the unaffected range-Move neighbours still reach their target")
	check(stage.picture_state(1330, 0) == 100,
		"the reset range-Move target stays at its old position")

	# The WOLF tips page documents that Erase with Delay=0 clears every delayed
	# command previously queued for that picture ID, even when Process Time > 0.
	stage.draw_picture(1332, 0, "", "erase resets delay queue", [0, 1, 1, 1, 255, 100, 100, 100, 0], 0, 2)
	stage.draw_picture(1332, 1, "", "", [5, 0, 0, 1, 255, 300, 100, 100, 0, 0, 0x01000000, 5],
		0, 2)
	check(stage._pending_pictures.size() == 1, "delayed Move is pending before the Erase")
	stage.draw_picture(1332, 2, "", "", [4, 0])
	check(stage._pending_pictures.is_empty(),
		"zero-delay Erase clears the slot's pending delayed commands")
	for _i in 6:
		stage.tick()
	check(not stage._cmds.has(1332), "zero-delay Erase still fades and releases the slot")

	# Delay Reset does not rewind a Process Time transition that already started.
	stage.draw_picture(1328, 0, "", "started delay", [0, 1, 1, 1, 255, 100, 100, 100, 0], 0, 2)
	stage.draw_picture(1328, 1, "", "", [6, 1, 1, 1, 255, 500, 100, 100, 0, 0, 0x01000000, 2], 0, 2)
	for _i in 3:
		stage.tick()
	var started_x: int = stage.picture_state(1328, 0)
	check(started_x > 100 and started_x < 500, "delayed Move has started its Process Time tween")
	stage.draw_picture(1328, 3, "", "", [])
	for _i in 6:
		stage.tick()
	check(stage.picture_state(1328, 0) == 500,
		"Delay Reset leaves an already-started Process Time tween running")

	# Without head bit 0x0100_0000 an erase argument is not a range endpoint.
	stage.draw_picture(1314, 0, "", "no span probe", [0, 1, 1, 1, 255, 100, 100, 100, 0], 0, 2)
	stage.draw_picture(1315, 0, "", "no span neighbour", [0, 1, 1, 1, 255, 100, 100, 100, 0], 0, 2)
	stage.draw_picture(1314, 2, "", "", [0, 0, 0, 1315])
	check(not stage._cmds.has(1314), "erase without HasSpan removes only its slot")
	check(stage._cmds.has(1315), "erase without HasSpan leaves the neighbour alone")

	# A Show on an occupied slot is Move semantics: the image may change, but the slot's
	# live pose and persistent 290 effects stay attached.
	stage.track_picture(1380, 0, "", "track a", [0, 1, 1, 1, 255, 100, 100, 100, 0], 0, 2)
	stage.effect(0, 5, [0, 5, 1380, 1380, 100, 100, 100])
	stage.track_picture(1380, 0, "", "track a", [10, 1, 1, 1, 255, 100, 100, 100, 0], 0, 2)
	check((stage._states[1380]["effects"] as Array).size() == 1,
		"track mode keeps persistent effects on a same-graphic Show")
	check(float(stage._states[1380]["current"]["opacity"]) == 255.0,
		"a visible same-graphic Show with Process Time preserves live opacity")

	# 150 move honours the UNCHANGED sentinel: x/y stay, only scale and opacity change.
	stage.draw_picture(1330, 0, "", "unchanged probe", [0, 1, 1, 1, 255, 100, 120, 200, 0], 0, 2)
	stage.draw_picture(1330, 1, "", "", [0, 1, 1, 1, 128, -1000000, -1000000, 150], 0, 2)
	var moved_state: Dictionary = stage._states[1330]["current"]
	check(int(moved_state["x"]) == UiSkin.unit(100) and int(moved_state["y"]) == UiSkin.unit(120),
		"150 move UNCHANGED keeps x/y")
	check(int(moved_state["scale"]) == 150 and int(moved_state["opacity"]) == 128,
		"150 move still applies supplied scale/opacity")

	# Opcode 124 fields 2/3 return rendered pixel dimensions (unscaled base size when
	# scale == 0 for preload measurement in CE63/CE90/CE94/CE178, scaled px otherwise).
	var base1201: Vector2 = stage._base_sizes[1201]
	check(stage.picture_state(1201, 2) == int(round(base1201.x)) and stage.picture_state(1201, 3) == int(round(base1201.y)),
		"fields 2/3 return rendered pixel dimensions")
	stage.draw_picture(1375, 0, "", "zero scale", [0, 1, 1, 1, 255, 100, 120, 0, 0], 0, 2)
	var base1375: Vector2 = stage._base_sizes[1375]
	check(stage.picture_state(1375, 2) == int(round(base1375.x)) and stage.picture_state(1375, 3) == int(round(base1375.y)),
		"scale=0 still reports unscaled base dimensions for preload sizing")
	check(not (stage._pictures[1375] as Control).visible, "scale 0 keeps the node hidden")
	stage.draw_picture(1376, 0, "", "axis scales",
		[0, 1, 1, 1, 255, 100, 120, 150, 0, 0, 0, 0, 0, 100, 100, 100, 60],
		0, 2, [], {"scale_mode": 3})
	var base1376: Vector2 = stage._base_sizes[1376]
	check(stage.picture_state(1376, 2) == int(round(base1376.x * 1.5)) and stage.picture_state(1376, 3) == int(round(base1376.y * 0.6)),
		"field 2/3 reflect axis-specific draw scales in pixels")

	# 150 head flags: keep_shift preserves the running 290 shift across a redraw.
	stage.draw_picture(1370, 0, "", "flag base", [0, 1, 1, 1, 255, 100, 120, 100, 0], 0, 2)
	stage.effect(2, 10, [0, 10, 1370, 1370, 10, 20, 0])
	stage.draw_picture(1370, 0, "", "flag base", [0, 1, 1, 1, 255, 100, 120, 100, 0], 0, 2, [], {"keep_shift": true})
	check(stage._states[1370]["shift"] == [10, 20], "keep_shift carries the 290 shift")
	stage.draw_picture(1370, 0, "", "flag base", [0, 1, 1, 1, 255, 100, 120, 100, 0], 0, 2)
	check(stage._states[1370]["shift"] == [0, 0], "a draw without keep_shift drops the shift")

	# Show to an occupied slot is Move, including persistent effects and live opacity.
	stage.draw_picture(1387, 0, "SystemFile/WindowBase.png", "",
		[0, 1, 1, 1, 128, 100, 100, 100, 0], 0, 0)
	stage.effect(1, 0, [0, 0, 1387, 1387, 10, 20, 30])
	stage.draw_picture(1387, 0, "SystemFile/WindowBase.png", "",
		[5, 1, 1, 1, PictureStage.UNCHANGED, 200, 100, 100, 0], 0, 0)
	var swapped_state: Dictionary = stage._states[1387]
	check(swapped_state["color_corr"] == [10, 20, 30],
		"Show on an occupied slot keeps 290 colour correction")
	check(int(swapped_state["current"]["opacity"]) == 128,
		"Show on an occupied visible slot preserves live opacity")
	check(int(swapped_state["current"]["x"]) == UiSkin.unit(100) and swapped_state["transition"] != null,
		"Show on an occupied slot slides from the live pose")
	for _i in 5:
		stage.tick()
	check(stage.picture_state(1387, 0) == UiSkin.unit(200),
		"Show on an occupied slot lands on its Process Time target")
	check(int(stage._states[1387]["current"]["opacity"]) == 128,
		"Show on an occupied slot fades to its requested opacity")

	# Angle is encoded in 0.1-degree units and transitions with Process Time.
	var angle_holder: Control = stage.draw_picture(1303, 0, "", "angle probe",
		[0, 1, 1, 1, 255, 100, 100, 100, 1250], 0, 2)
	check(angle_holder != null and is_equal_approx(angle_holder.rotation, deg_to_rad(125.0)),
		"150 Angle=1250 rotates the picture by 125 degrees")
	check(angle_holder != null and angle_holder.pivot_offset.is_equal_approx(angle_holder.size * 0.5),
		"picture rotation pivots around the image centre")
	stage.draw_picture(1303, 1, "", "", [10, 1, 1, 1, 255, 100, 100, 100, 0], 0, 2)
	for _i in 5:
		stage.tick()
	check(angle_holder != null and absf(rad_to_deg(angle_holder.rotation) - 62.5) <= 0.2,
		"150 Process Time interpolates Angle halfway (got %.2f degrees)" % rad_to_deg(angle_holder.rotation))
	for _i in 5:
		stage.tick()
	check(angle_holder != null and absf(angle_holder.rotation) < 0.001,
		"150 Process Time lands on the target angle")

	# relative X/Y are offsets from the slot's current screen pose.
	stage.draw_picture(1371, 0, "", "relative base", [0, 1, 1, 1, 255, 100, 100, 100, 0], 0, 2)
	stage.draw_picture(1371, 0, "", "relative next", [0, 1, 1, 1, 255, 50, 20, 100, 0], 0, 2, [], {"relative": true})
	var relative_target: Dictionary = stage._states[1371]["target"]
	check(relative_target["x"] == UiSkin.unit(100) + UiSkin.unit(50), "relative draw adds the raw x offset")
	check(relative_target["y"] == UiSkin.unit(100) + UiSkin.unit(20), "relative draw adds the raw y offset")

	# scale_mode 3 reads SCALE_Y (args[16]); every other mode copies SCALE into it.
	var scale_args := [0, 1, 1, 1, 255, 100, 100, 200, 0, 0, 0, 0, 0, 100, 100, 100, 50]
	stage.draw_picture(1372, 0, "", "scale mode 3", scale_args, 0, 2, [], {"scale_mode": 3})
	check(int(stage._states[1372]["target"]["scale_y"]) == 50, "scale_mode 3 keeps scale_y independent")
	stage.draw_picture(1373, 0, "", "scale mode 0", scale_args, 0, 2)
	check(int(stage._states[1373]["target"]["scale_y"]) == 200, "default mode copies scale into scale_y")
	var mirror_args := [0, 1, 1, 1, 255, 100, 100, 100, 0, 0, 0, 0, 0, 100, 100, 100, -50]
	stage.draw_picture(1374, 0, "", "vertical mirror", mirror_args, 0, 2, [], {"scale_mode": 3})
	check((stage._pictures[1374] as Control).scale.y < 0.0, "negative scale_y mirrors vertically")

	# Tone defaults to the WOLF neutral 100, not 255 (picture.rs TONE_NEUTRAL).
	stage.draw_picture(1340, 0, "", "tone probe", [0, 1, 1, 1, 255, 100, 100, 100, 0], 0, 2)
	check(stage._states[1340]["tone"] == [100, 100, 100], "unmarked tone defaults to 100")

	# A different graphic in the same slot is a fresh picture: the old flash must not
	# bleed into it (picture.rs 1369-1371 compares kind/file/text).
	stage.draw_picture(1341, 0, "", "inherit a", [0, 1, 1, 1, 255, 100, 100, 100, 0], 0, 2)
	stage.effect(0, 5, [0, 5, 1341, 1341, 100, 100, 100])
	stage.draw_picture(1341, 0, "", "inherit b", [0, 1, 1, 1, 255, 100, 100, 100, 0], 0, 2)
	check((stage._states[1341]["effects"] as Array).is_empty(), "different text does not inherit effects")
	check(int(stage._states[1341]["current"]["opacity"]) == 255, "fresh graphic starts fully opaque")

	# Hidden slots never hover, even under the pointer.
	stage.draw_picture(1320, 2, "", "", [0])
	check(stage.picture_state(1320, 8, Vector2(UiSkin.unit(100), UiSkin.unit(100))) == -1,
		"erased picture does not hover")

	# 290 shift moves the reported origin and the hit box.
	var shifted_x := int(stage._states[1302]["current"]["x"]) + 10
	check(stage.picture_state(1302, 0) == shifted_x, "field 0 includes the 290 shift")

	# A split sheet draws one cell and reports/renders that cell's extent.
	var sheet: Texture2D = assets.texture("SystemFile/WindowBase.png")
	if sheet != null:
		stage.draw_picture(1360, 0, "SystemFile/WindowBase.png", "",
			[0, 2, 1, 2, 255, 100, 100, 100, 0], 0, 0)
		var tex_cell_w: float = floor(sheet.get_size().x / 2.0)
		var art_scale: float = assets.hd_scale("SystemFile/WindowBase.png") if assets != null else 1.0
		var cell_w: float = tex_cell_w / maxf(art_scale, 1.0)
		check(absf(stage._base_sizes[1360].x - cell_w) < 0.01, "split sheet uses one logical cell width")
		var sheet_holder: Control = stage._pictures.get(1360)
		var rect: TextureRect = (sheet_holder.get_child(0) as TextureRect) if sheet_holder != null else null
		check(rect != null and rect.texture is AtlasTexture and (rect.texture as AtlasTexture).region.position.x == tex_cell_w,
			"split sheet is cropped to the second cell in texture pixels")
		check(stage.effect(8, 2, [0, 2, 1360, 1360, 1, 2, 0]), "290 pattern accepts a split picture")
		check(int(stage._states[1360]["pattern"]["cell"]) == 1, "pattern starts at its first cell")
		stage.tick()
		stage.tick()
		check(int(stage._states[1360]["pattern"]["cell"]) == 2, "pattern advances one held cell")
		check((rect.texture as AtlasTexture).region.position.x == tex_cell_w, "pattern renders its second cell in texture pixels")

	# Multiply blend keeps slot opacity so alpha fades work.
	stage.draw_picture(1361, 0, "", "mul probe", [0, 1, 1, 1, 128, 100, 100, 100, 0], 0, 2, [], {"blend": 3})
	var mul_holder: Control = stage._pictures.get(1361)
	check(mul_holder != null and absf(mul_holder.modulate.a - 128.0 / 255.0) < 0.01,
		"multiply blend preserves the slot opacity")
	var mul_shader: ShaderMaterial = null
	if mul_holder != null:
		mul_shader = mul_holder.material as ShaderMaterial
	check(mul_shader != null and mul_shader.shader != null and mul_shader.shader.code.contains("blend_mul"),
		"multiply blend uses an alpha-aware multiply shader")
	# Same-position redraws keep 290 color_corr and one-shot FLASH clamps cleanly at duration.
	stage.draw_picture(1362, 0, "", "flash probe", [0, 1, 1, 1, 255, 100, 100, 100, 0], 0, 2)
	stage.effect(1, 0, [0, 0, 1362, 1362, 20, 20, 20])
	stage.effect(0, 4, [0, 4, 1362, 1362, 40, 40, 40])
	stage.draw_picture(1362, 0, "", "flash probe", [0, 1, 1, 1, 255, 100, 100, 100, 0], 0, 2)
	var st1362: Dictionary = stage._states.get(1362, {})
	check(st1362.get("color_corr", []) == [20, 20, 20] and (st1362.get("effects", []) as Array).size() == 1,
		"same-position redraw preserves active color_corr and effects")
	var fx_done := {"effects": [{"kind": 0, "age": 4, "duration": 4, "target": [80, 80, 80]}], "tone": [100, 100, 100], "color_corr": [0, 0, 0]}
	var pic_effects := PictureEffects.new()
	var col_done: Color = pic_effects.tone_color(fx_done)
	check(absf(col_done.r - 1.0) < 0.02, "one-shot FLASH clamps cleanly at age==duration instead of wrapping")
	# Missing save/*.jpg thumbnails render transparent with zero placeholder boxes, and dump_pictures formats slots.
	stage.draw_picture(12104, 0, "save/SaveData99.jpg", "", [0, 1, 1, 1, 255, 100, 100, 100, 0], 0, 0)
	check(stage.picture_rect(12104).size == Vector2.ZERO, "missing save/*.jpg thumbnail must render transparent with zero size")
	var missing_save_holder: Control = stage._pictures.get(12104, null)
	check(missing_save_holder != null and missing_save_holder.get_child_count() == 0,
		"missing save/*.jpg thumbnail must not emit opaque placeholder rects")
	var dump_text: String = stage.dump_pictures(false)
	check(dump_text.contains("12104 | save/SaveData99.jpg") and dump_text.contains("1362 |") and dump_text.contains("100,100,100 | 20,20,20"),
		"dump_pictures formats active slots cleanly with real tone and color_corr")

	# Redrawing with UNCHANGED (-1000000) preserves negative horizontal scale, and Move updates pattern_index.
	stage.draw_picture(406, 0, "Picture/stand_yui_eye.png", "", [0, 3, 1, 1, 255, 260, 300, -100, 0, 0, 0, 0, 0, 100, 100, 100, 100], 1, 0, [], {"scale_mode": 3})
	stage.draw_picture(406, 0, "Picture/stand_yui_eye.png", "", [0, 3, 1, 1, 255, 0, 0, PictureStage.UNCHANGED, 0], 1, 0, [], {"relative": true, "keep_shift": true})
	var flip_state: Dictionary = stage._states.get(406, {})
	check(int(flip_state.get("current", {}).get("scale", 0)) == -100,
		"redraw with UNCHANGED scale must preserve -100 horizontal flip")
	stage.draw_picture(406, 1, "", "", [0, 0, 0, 2, 255, 0, 0, PictureStage.UNCHANGED, 0], 1, 0, [], {"relative": true})
	var moved_blink_state: Dictionary = stage._states.get(406, {})
	check(int(moved_blink_state.get("pattern_index", 0)) == 2 and int(moved_blink_state.get("current", {}).get("scale", 0)) == -100,
		"move blink must update pattern_index while preserving -100 horizontal flip")

	# Breath uses symmetric sine ramp and keeps the sprite center stationary regardless of anchor.
	var breath_mid := PictureEffects.breath_growth({"amp": [20, 20], "period": 10, "rest": 4, "elapsed": 5})
	var breath_end := PictureEffects.breath_growth({"amp": [20, 20], "period": 10, "rest": 4, "elapsed": 9})
	check(is_equal_approx(breath_mid.x, 20.0) and breath_end.x < 7.5 and breath_end.x > 0.0,
		"breath curve must peak smoothly at mid-period and taper back down before rest")
	stage.draw_picture(339, 0, "SystemFile/WindowBase.png", "", [0, 1, 1, 1, 255, 100, 200, 100, 0], 0, 0)
	var rest_rect := stage.picture_rect(339)
	stage.effect(7, 10, [0, 10, 339, 339, 50, 50, 0])
	for _b in 5:
		stage.tick()
	var peak_rect := stage.picture_rect(339)
	check(peak_rect.size.x > rest_rect.size.x + 1.0 and peak_rect.get_center().distance_to(rest_rect.get_center()) < 0.1,
		"breath expansion must keep sprite center stationary")

	# scale_mode 3 redraw with UNCHANGED scale_x must not clobber explicit scale_y.
	stage.draw_picture(1381, 0, "", "scale_mode3", [0, 1, 1, 1, 255, 100, 100, 150, 0, 0, 0, 0, 0, 100, 100, 100, 80], 0, 2, [], {"scale_mode": 3})
	stage.draw_picture(1381, 0, "", "scale_mode3", [0, 1, 1, 1, 255, 100, 100, PictureStage.UNCHANGED, 0, 0, 0, 0, 0, 100, 100, 100, 50], 0, 2, [], {"scale_mode": 3})
	check(int(stage._states[1381]["current"]["scale"]) == 150 and int(stage._states[1381]["current"]["scale_y"]) == 50,
		"scale_mode 3 redraw keeping scale_x UNCHANGED must apply explicit new scale_y")

	# Snapshot & restore preserve Move-mutated tone and persistent 290 effects while skipping fade-in replay.
	stage.draw_picture(1382, 0, "", "snap_fx", [30, 1, 1, 1, 255, 100, 100, 100, 0], 1, 2, [], {"blend": 3})
	for _f in 30:
		stage.tick()
	stage.draw_picture(1382, 1, "", "", [0, 1, 1, 1, 255, 120, 120, 100, 0, 0, WolfConst.PIC_FLAG_TONE_MASK, 0, 0, 140, 90, 60], 1, 2)
	stage.effect(2, 0, [0, 0, 1382, 1382, 15, -10, 0])
	stage.effect(1, 0, [0, 0, 1382, 1382, 25, 0, 0])
	var dump_fx := stage.dump_pictures(false)
	check(dump_fx.contains("1382 | <text:snap_fx> | 2 | 1 | 3 | 140,90,60 | 25,0,0 |"),
		"dump_pictures must read anchor and blend from current pose")
	var snap_fx := stage.picture_snapshots()
	stage.clear_pictures()
	stage.restore_pictures(snap_fx)
	var restored1382: Control = stage._pictures.get(1382, null)
	check(restored1382 != null and restored1382.modulate.a > 0.99,
		"restore_pictures must zero args[0] fade frames instead of replaying fade-in")
	check(stage._states.get(1382, {}).get("tone", []) == [140, 90, 60],
		"restore_pictures must preserve Move-mutated tone")
	check(stage._states.get(1382, {}).get("shift", []) == [15, -10] and stage._states.get(1382, {}).get("color_corr", []) == [25, 0, 0],
		"restore_pictures must preserve persistent 290 effects")

	# Finite FLASH on zero_tone_hidden slot restores hidden=true on expiry, and negative Breath clamps size >= 0.
	stage.draw_picture(1383, 0, "SystemFile/WindowBase.png", "",
		[0, 120, 40, 0, 255, 100, 100, 100, 0, 0, WolfConst.PIC_FLAG_TONE_MASK, 0, 0, 0, 0, 0], 0, 3)
	check(bool(stage._states[1383].get("hidden", false)), "zero_tone raster window starts hidden")
	stage.effect(0, 3, [0, 3, 1383, 1383, 80, 80, 80])
	check(not bool(stage._states[1383].get("hidden", true)), "FLASH reveals zero_tone_hidden slot")
	for _t in 3:
		stage.tick()
	check(bool(stage._states[1383].get("hidden", false)), "expired FLASH must restore hidden=true on zero_tone_hidden slot")

	# Zero COLOR_CORRECT during active BLINK keeps zero_tone_hidden slot visible, and snapshot/restore preserves visibility.
	stage.effect(5, 8, [0, 8, 1383, 1383, 80, 80, 80])
	check(not bool(stage._states[1383].get("hidden", true)), "BLINK reveals zero_tone_hidden slot")
	stage.effect(1, 0, [0, 0, 1383, 1383, 0, 0, 0])
	check(not bool(stage._states[1383].get("hidden", true)),
		"COLOR_CORRECT(0,0,0) must not hide zero_tone_hidden slot while BLINK is active")
	var snap_blink := stage.picture_snapshots()
	stage.clear_pictures()
	stage.restore_pictures(snap_blink)
	check(stage._states.has(1383) and not bool(stage._states[1383].get("hidden", true)),
		"restore_pictures must keep zero_tone_hidden slot visible when active BLINK is restored")
	stage.effect(5, 0, [0, 0, 1383, 1383, 0, 0, 0])
	check(bool(stage._states[1383].get("hidden", false)),
		"stopping restored BLINK must restore hidden=true on zero_tone_hidden slot")

	stage.draw_picture(1384, 0, "SystemFile/WindowBase.png", "", [0, 100, 50, 0, 255, 100, 100, 100, 0], 0, 3)
	stage.effect(7, 10, [0, 10, 1384, 1384, -200, -200, 0])
	for _nb in 5:
		stage.tick()
	var neg_breath_rect := stage.picture_rect(1384)
	check(neg_breath_rect.size.x >= 0.0 and neg_breath_rect.size.y >= 0.0,
		"negative Breath amplitude must clamp Rect2 dimensions >= 0")

	# Gauge glyphs (square/diamond/circle pairs) must measure identical per-cell widths,
	# and square cells (■/□) must step by exact float(px) regardless of font metrics.
	var gauge_filled: Dictionary = stage._measure_text("\\f[20]■■■■■")
	var gauge_empty: Dictionary = stage._measure_text("\\f[20]□□□□□")
	check(is_equal_approx((gauge_filled["size"] as Vector2).x, (gauge_empty["size"] as Vector2).x),
		"filled and empty square gauge runs must measure equal width")
	check(is_equal_approx((gauge_filled["size"] as Vector2).x, 102.0) and is_equal_approx((gauge_empty["size"] as Vector2).x, 102.0),
		"5-cell square gauge at px=20 must step by exact 20px per cell (total 100 + 2 padding)")
	var gauge_small: Dictionary = stage._measure_text("\\f[12]■■■■■")
	check(is_equal_approx((gauge_small["size"] as Vector2).x, 62.0),
		"5-cell square gauge at px=12 must step by exact 12px per cell (total 60 + 2 padding)")
	var circle_filled: Dictionary = stage._measure_text("\\f[20]●●●")
	var circle_empty: Dictionary = stage._measure_text("\\f[20]○○○")
	check(is_equal_approx((circle_filled["size"] as Vector2).x, (circle_empty["size"] as Vector2).x),
		"filled and empty circle gauge runs must measure equal width")
	var star_empty: Dictionary = stage._measure_text("\\f[16]☆☆☆☆☆☆☆☆☆")
	var star_filled: Dictionary = stage._measure_text("\\f[16]★★★★★★★★★")
	check(is_equal_approx((star_empty["size"] as Vector2).x, 146.0) and is_equal_approx((star_filled["size"] as Vector2).x, 146.0),
		"9-star battle AP gauge at px=16 must step by exact 16px per cell (total 144 + 2 padding)")

	# <GRADX/GRADY-RGB1-RGB2> SysGraphics must paint opaque 3-digit 0..9 RGB gradients (not white alpha ramps).
	var shapes := PictureShapes.new()
	var grad_good_tex := shapes.sysgraphic_texture(PictureShapes.parse_sysgraphic("<GRADX-444-000>"), 215, 4)
	check(grad_good_tex != null, "<GRADX-444-000> generates a texture")
	if grad_good_tex != null:
		var gi := grad_good_tex.get_image()
		var p_left := gi.get_pixel(0, 0)
		var p_right := gi.get_pixel(gi.get_width() - 1, 0)
		check(absi(p_left.r8 - 113) <= 1 and absi(p_left.g8 - 113) <= 1 and absi(p_left.b8 - 113) <= 1 and p_left.a8 == 255,
			"<GRADX-444-000> left edge is opaque RGB(113,113,113) (got %d,%d,%d,%d)" % [p_left.r8, p_left.g8, p_left.b8, p_left.a8])
		check(p_right.r8 == 0 and p_right.g8 == 0 and p_right.b8 == 0 and p_right.a8 == 255,
			"<GRADX-444-000> right edge is opaque black (got %d,%d,%d,%d)" % [p_right.r8, p_right.g8, p_right.b8, p_right.a8])
	var grad_bad_tex := shapes.sysgraphic_texture(PictureShapes.parse_sysgraphic("<GRADX-000-444>"), 215, 4)
	if grad_bad_tex != null:
		var bi := grad_bad_tex.get_image()
		var b_left := bi.get_pixel(0, 0)
		var b_right := bi.get_pixel(bi.get_width() - 1, 0)
		check(b_left.r8 == 0 and b_left.g8 == 0 and b_left.b8 == 0 and b_left.a8 == 255 \
				and absi(b_right.r8 - 113) <= 1 and b_right.a8 == 255,
			"<GRADX-000-444> ramps opaque black to RGB(113,113,113)")
	var grad_hp_tex := shapes.sysgraphic_texture(PictureShapes.parse_sysgraphic("<GRADX-999-274>"), 64, 4)
	if grad_hp_tex != null:
		var hi := grad_hp_tex.get_image()
		var h_left := hi.get_pixel(0, 0)
		var h_right := hi.get_pixel(hi.get_width() - 1, 0)
		check(h_left.r8 == 255 and h_left.g8 == 255 and h_left.b8 == 255 and h_left.a8 == 255 \
				and absi(h_right.r8 - 57) <= 1 and absi(h_right.g8 - 198) <= 1 and absi(h_right.b8 - 113) <= 1 and h_right.a8 == 255,
			"<GRADX-999-274> ramps opaque white to green (57,198,113)")
	var grad_bg_tex := shapes.sysgraphic_texture(PictureShapes.parse_sysgraphic("<GRADY-779-111>"), 16, 32)
	if grad_bg_tex != null:
		var yi := grad_bg_tex.get_image()
		var y_top := yi.get_pixel(0, 0)
		var y_bot := yi.get_pixel(0, yi.get_height() - 1)
		check(absi(y_top.r8 - 198) <= 1 and absi(y_top.g8 - 198) <= 1 and y_top.b8 == 255 and y_top.a8 == 255 \
				and absi(y_bot.r8 - 28) <= 1 and absi(y_bot.g8 - 28) <= 1 and absi(y_bot.b8 - 28) <= 1 and y_bot.a8 == 255,
			"<GRADY-779-111> ramps opaque pale blue (198,198,255) to dark gray (28,28,28)")
	var grad_bare_tex := shapes.sysgraphic_texture(PictureShapes.parse_sysgraphic("<GRADX>"), 16, 4)
	if grad_bare_tex != null:
		var bare_img := grad_bare_tex.get_image()
		var bare_l := bare_img.get_pixel(0, 0)
		var bare_r := bare_img.get_pixel(bare_img.get_width() - 1, 0)
		check(bare_l.r8 == 255 and bare_l.a8 == 255 and bare_r.r8 == 0 and bare_r.a8 == 255,
			"bare <GRADX> defaults to opaque white -> black")

	# Text pictures share TextStyleEngine alignment/outline rules without altering block_w or 1x1 hit boxes.
	var ref_wide: Dictionary = stage._measure_text("WWWWWWWWWW")
	var block_w: float = (ref_wide["size"] as Vector2).x - 2.0
	var centered_pic: Dictionary = stage._measure_text("WWWWWWWWWW\n<C>ab")
	var centered_runs: Array = centered_pic["runs"]
	var ab_w := UiSkin.font().get_string_size("ab", HORIZONTAL_ALIGNMENT_LEFT, -1, 20).x
	check(is_equal_approx((centered_pic["size"] as Vector2).x, (ref_wide["size"] as Vector2).x),
		"<C> centering must not alter measured block width")
	check(centered_runs.size() == 2 and absf((centered_runs[1]["pos"] as Vector2).x - (block_w - ab_w) * 0.5) < 0.5,
		"PictureStage must center <C> lines within block_w")
	var reset_pic: Dictionary = stage._measure_text("WWWWWWWWWW\n<C>Mid<L>\nLeftNext")
	var reset_runs: Array = reset_pic["runs"]
	check(reset_runs.size() == 3 and (reset_runs[1]["pos"] as Vector2).x > 10.0 and is_equal_approx((reset_runs[2]["pos"] as Vector2).x, 0.0),
		"PictureStage <C>Mid<L>\\nLeftNext must center Mid and reset LeftNext to left")
	var split_pic: Dictionary = stage._measure_text("WWWWWWWWWW\nLeft<R>Right")
	var split_runs: Array = split_pic["runs"]
	var right_w := UiSkin.font().get_string_size("Right", HORIZONTAL_ALIGNMENT_LEFT, -1, 20).x
	check(split_runs.size() == 3 and is_equal_approx((split_runs[1]["pos"] as Vector2).x, 0.0) \
			and absf((split_runs[2]["pos"] as Vector2).x + right_w - block_w) < 0.5,
		"PictureStage Left<R>Right must keep Left at 0 and flush Right to block_w")
	var center_split_pic: Dictionary = stage._measure_text("WWWWWWWWWW\n<C>Left<R>Right")
	var center_split_runs: Array = center_split_pic["runs"]
	check(center_split_runs.size() == 3 and is_equal_approx((center_split_runs[1]["pos"] as Vector2).x, 0.0) \
			and absf((center_split_runs[2]["pos"] as Vector2).x + right_w - block_w) < 0.5,
		"PictureStage inline <R> split must disable <C> offset for that line")
	var outline_pic: Dictionary = stage._measure_text("plain\\Eon\\Noff")
	var outline_runs: Array = outline_pic["runs"]
	check(outline_runs.size() == 3 and not bool(outline_runs[0]["outline"]) \
			and bool(outline_runs[1]["outline"]) and not bool(outline_runs[2]["outline"]),
		"PictureStage text must default outline off and honor \\E/\\N toggles")
	stage.draw_picture(1386, 0, "", "WWWWWWWWWW\n<C>ab", [0, 1, 1, 1, 255, 512, 230, 100, 0], 1, 2)
	check(stage.picture_state(1386, 8, Vector2(512, 230)) == 1 and stage.picture_state(1386, 8, Vector2(514, 230)) == 0,
		"<C> text picture must keep its 1x1 hit box")

	stage.clear_pictures()
	stage.reset_screen_tint()
	check(not stage.has_active_animations(), "empty stage must report no active animations")
	stage.draw_picture(1385, 0, "SystemFile/WindowBase.png", "", [3, 1, 1, 1, 255, 100, 100, 100], 0, 0)
	check(stage.has_active_animations(), "fading picture must report active animation")
	for _fade_tick in 3:
		stage.tick()
	check(not stage.has_active_animations(), "completed fade must clear active animation state")
	stage.clear_pictures()

	# Hit-poll tracking (op124 field 8): survives 1 frame rotation, clears on 2nd rotation / erase / clear_pictures.
	stage.draw_picture(1400, 0, "SystemFile/WindowBase.png", "", [0, 1, 1, 1, 255, 300, 200, 100, 0], 1, 0)
	check(not stage.has_interactive_hit(Vector2(300, 200)), "unpolled slot does not register interactive hit")
	check(stage.picture_state(1400, 8, Vector2(0, 0)) == 0, "polling slot 1400 outside rect still records slot")
	check(stage.has_interactive_hit(Vector2(300, 200)), "polled slot registers interactive hit inside _hit_rect")
	check(not stage.has_interactive_hit(Vector2(0, 0)), "polled slot rejects point outside _hit_rect")
	stage.rotate_hit_polls()
	check(stage.has_interactive_hit(Vector2(300, 200)), "polled slot survives 1 frame rotation")
	stage.rotate_hit_polls()
	check(not stage.has_interactive_hit(Vector2(300, 200)), "polled slot expires after second rotation without re-poll")
	stage.picture_state(1400, 8, Vector2(300, 200))
	stage.draw_picture(1400, 2, "", "", [])
	check(not stage.has_interactive_hit(Vector2(300, 200)), "erased slot clears interactive hit")
	stage.draw_picture(1401, 0, "SystemFile/WindowBase.png", "", [0, 1, 1, 1, 255, 400, 200, 100, 0], 1, 0)
	stage.picture_state(1401, 8, Vector2(400, 200))
	check(stage.has_interactive_hit(Vector2(400, 200)), "polled slot 1401 registers hit before erase")
	stage.draw_picture(1401, 2, "", "", [])
	check(not stage.has_interactive_hit(Vector2(400, 200)), "erased slot clears interactive hit")
	stage.draw_picture(1402, 0, "SystemFile/WindowBase.png", "", [0, 1, 1, 1, 255, 450, 200, 100, 0], 1, 0)
	stage.picture_state(1402, 8, Vector2(450, 200))
	stage.clear_pictures()
	check(not stage.has_interactive_hit(Vector2(450, 200)), "clear_pictures resets polled hit slots")

	# _apply_picture_geometry / draw_picture initial build: scale_mode != 3 keeps uniform holder.size; scale_mode == 3 uses args[16].
	var geom_args := [0, 1, 1, 1, 255, 100, 100, 200, 0, 0, 0, 0, 0, 100, 100, 100, 50]
	var uni_holder: Control = stage.draw_picture(1410, 0, "SystemFile/WindowBase.png", "", geom_args, 0, 0)
	var uni_base: Vector2 = stage._base_sizes.get(1410, Vector2.ZERO)
	check(uni_holder != null and uni_holder.size.is_equal_approx(uni_base * 2.0),
		"scale_mode != 3 initial draw_picture keeps holder.size uniform")
	var nonuni_holder: Control = stage.draw_picture(1411, 0, "SystemFile/WindowBase.png", "", geom_args, 0, 0, [], {"scale_mode": 3})
	check(nonuni_holder != null and nonuni_holder.size.is_equal_approx(Vector2(uni_base.x * 2.0, uni_base.y * 0.5)),
		"scale_mode == 3 initial draw_picture keeps non-uniform args[16]")
	var built_uni: Control = stage._build_picture(1412, "SystemFile/WindowBase.png", "", geom_args, 0, 0)
	check(built_uni != null and built_uni.size.is_equal_approx(uni_base * 2.0),
		"_build_picture scale_mode != 3 keeps holder.size uniform")
	if built_uni != null:
		built_uni.free()
	var built_nonuni: Control = stage._build_picture(1413, "SystemFile/WindowBase.png", "", geom_args, 0, 0, {"scale_mode": 3})
	check(built_nonuni != null and built_nonuni.size.is_equal_approx(Vector2(uni_base.x * 2.0, uni_base.y * 0.5)),
		"_build_picture scale_mode == 3 keeps non-uniform args[16]")
	if built_nonuni != null:
		built_nonuni.free()
	var unchanged_geom_args := [0, 1, 1, 1, 255, PictureStage.UNCHANGED, PictureStage.UNCHANGED, PictureStage.UNCHANGED, 0, 0, 0, 0, 0, 100, 100, 100, PictureStage.UNCHANGED]
	var built_unchanged: Control = stage._build_picture(1414, "SystemFile/WindowBase.png", "", unchanged_geom_args, 0, 0)
	check(built_unchanged != null and built_unchanged.size.is_equal_approx(uni_base),
		"_build_picture treats UNCHANGED scale safely as 100%")
	if built_unchanged != null:
		built_unchanged.free()

	# Extended dump_pictures(false) diagnostic columns.
	stage.clear_pictures()
	stage.draw_picture(1420, 0, "SystemFile/WindowBase.png", "", [0, 2, 1, 1, 255, 100, 100, 150, 0, 0, 0, 0, 0, 100, 100, 100, 75], 0, 0, [], {"scale_mode": 3})
	stage.draw_picture(1421, 0, "Picture/does_not_exist_probe.png", "", [0, 1, 1, 1, 255, 100, 100, 100], 0, 0)
	var ext_dump: String = stage.dump_pictures(false)
	check(ext_dump.contains("resolved | tex_size | hd_scale | split | base_size | scale"),
		"dump_pictures header includes extended diagnostic columns")
	var expected_tex_size := "-"
	if button_texture != null:
		var bts := button_texture.get_size()
		expected_tex_size = "%dx%d" % [int(round(bts.x)), int(round(bts.y))]
	var expected_hd := "%.2f" % assets.hd_scale("SystemFile/WindowBase.png")
	check(ext_dump.contains("1420 | SystemFile/WindowBase.png") and ext_dump.contains("| %s | %s | 2x1 |" % [expected_tex_size, expected_hd]) and ext_dump.contains("| 150,75"),
		"dump_pictures row reports resolved tex_size, hd_scale, split, and scale")
	check(ext_dump.contains("1421 | Picture/does_not_exist_probe.png") and ext_dump.contains("| MISSING | - | 1.00 | 1x1 |"),
		"dump_pictures row reports MISSING for unresolved assets")
	stage.clear_pictures()

	_test_assetdb_dir_priority_and_tiebreak()
	_test_draw_opacity_and_inplace_text_update()
	_test_audit_remediation_regressions(stage)
	_test_text_outline_and_vertical_layout(stage)
	_test_ce94_save_sd_swap_rebase(stage)
	_test_save1_autosave_label_offset(stage)
	_test_background_hidden_texture_trim_and_defer_batching(stage)
	_test_packed_picture_commands(stage)
	_test_packed_static_redraws(stage)
	_test_picture_state_snapshot(stage)
	_test_deferred_band_sorting()
	await _test_mobile_scene_redraws(assets)
	await _test_bedroom_picture_pool(assets)
	_test_picture_dump_redaction()
	_test_malformed_effect_arrays_guarded(stage)

	await get_tree().process_frame
	await get_tree().process_frame
	await _check_multiply_alpha_fade()

	if failures == 0:
		print("PICTURE_STATE_TEST_OK checks=%d" % checks)
		return true
	print("PICTURE_STATE_TEST_FAIL %d/%d" % [checks - failures, checks])
	return false


func _test_picture_state_snapshot(stage: PictureStage) -> void:
	stage.clear_pictures()
	var vm := VmController.new()
	var pointer := Vector2(139.5, 7.5)
	stage.set_defer_render(true)
	stage.draw_picture(6200, 0, "", "clock", [0, 1, 1, 1, 255, 140, 7, 100], 3, 2)
	stage.track_picture(6201, 0, "", "", [0, 1, 1, 1, 255, 160, 7, 100], 3, 2)
	stage.track_picture(6202, 0, "", "", [0, 1, 1, 1, 255, 140, 7, 100, 0, 0, 0x02000000, 0, 0, 0, 0, 0], 3, 3)
	stage.track_picture(6203, 0, "SystemFile/WindowBase.png", "", [0, 1, 1, 1, 255, 140, 7, 100], 3, 0)
	stage.begin_picture_state_snapshot(vm, pointer)
	var pairs: PackedInt32Array = stage._slot_trim._snapshot_pairs
	var snapshot := {}
	for i in range(0, pairs.size(), 2):
		snapshot[pairs[i]] = pairs[i + 1]
	check(snapshot == {6200: 2, 6201: 1, 6202: 0, 6203: 2}, "Snapshot includes every slot even before deferred rendering")
	check(not stage.has_active_hit_polls() and not stage.had_hit_match(), "Building the snapshot does not poll")
	for slot in [6200, 6201, 6202]:
		var expected := int(snapshot[slot] == 2) if snapshot.has(slot) else -1
		check(stage.picture_state(slot, 8, pointer) == expected, "Snapshot matches live hit for %d" % slot)
		check(stage.picture_state(slot, 9, pointer) == int(snapshot.has(slot)), "Snapshot matches live existence for %d" % slot)
	var live_polls := stage._polled_hit_slots.duplicate()
	check(live_polls == {6200: true, 6201: true}, "Hidden and absent slots never poll")
	stage.rotate_hit_polls()
	stage.rotate_hit_polls()
	stage.picture_state(6201, 8, pointer)
	stage.merge_picture_state_polls([6200], true)
	check(stage._polled_hit_slots == live_polls and stage.has_active_hit_polls(), "Snapshot and live polls merge")
	check(stage.had_hit_match() and stage.had_hit_match_this_frame(), "Snapshot hit counts this frame")
	stage.merge_picture_state_polls([6201], false)
	check(stage.had_hit_match_this_frame(), "A miss cannot clear an earlier match")
	stage.rotate_hit_polls()
	check(stage._last_polled_hit_slots == live_polls and stage.has_active_hit_polls(), "Polls survive one rotation")
	check(stage.had_hit_match() and not stage.had_hit_match_this_frame(), "Previous match lasts one more frame")
	stage.rotate_hit_polls()
	check(not stage.has_active_hit_polls() and not stage.had_hit_match(), "Polls expire on the next rotation")
	stage.draw_picture(6200, 1, "", "", [0, 1, 1, 1, 255, 160, 7, 100], 3, 2)
	stage.track_picture(6203, 1, "", "", [0, 1, 1, 1, 255, 160, 7, 100], 3, 0)
	stage.begin_picture_state_snapshot(vm, Vector2(140, 7))
	check(stage._slot_trim._snapshot_changes[0] == Vector2i(6200, 1)
		and stage._slot_trim._snapshot_changes[1] == Vector2i(6203, 1),
		"Snapshot reuse records independent deltas for multiple mutated slots")
	check(stage._slot_trim._snapshot_pairs[1] == 1 and stage._slot_trim._snapshot_pairs[7] == 1,
		"Snapshot reuse updates each mutated slot")
	stage.set_defer_render(false)
	stage.clear_pictures()
	stage.begin_picture_state_snapshot(vm, pointer)
	check(stage._slot_trim._snapshot_pairs.is_empty(), "An empty stage drops every previous pair")
	vm.free()


func _test_bedroom_picture_pool(assets: AssetDB) -> void:
	var stage := PictureStage.new(assets)
	add_child(stage)
	var scene := SubViewport.new()
	stage.add_child(scene)
	stage.setup_scene_pictures(scene)
	scene.render_target_update_mode = SubViewport.UPDATE_DISABLED
	var pool := stage._node_pool
	stage.trim_for_stable_bedroom()
	check(pool.warming and pool.raster.is_empty() and pool.text.is_empty(), "arming the bedroom pool allocates no nodes")
	for step in range(1, 13):
		await get_tree().process_frame
		stage.tick()
		stage.tick()
		check(pool.raster.size() == step * 4 and pool.text.size() == step * 4, "one bounded warm step per frame")
		check(not stage.has_active_animations() and not stage.needs_continuous_visual_redraw()
			and scene.render_target_update_mode == SubViewport.UPDATE_DISABLED, "warming leaves the scene asleep")
	check(not pool.warming and stage.picture_count() == 0, "warm holders stay off both picture bands")
	var ids := {}
	for holder in pool.raster + pool.text:
		ids[holder.get_instance_id()] = holder.get_child(0).get_instance_id()
	var args := [0, 2, 1, 2, 153, 200, 110, -150, 450, 0, 0x02000000, 0, 0, 80, 120, 100, 50]
	var flags := {"scale_mode": 3, "blend": 1}
	var file := "SystemFile/WindowBase.png"
	stage.set_defer_render(true)
	for i in range(39, -1, -1):
		var number := 280 + i
		var node := stage.draw_picture(number, 0, file, "", args, 1, 0, [], flags)
		check(ids.get(node.get_instance_id()) == node.get_child(0).get_instance_id(), "raster reuses both nodes")
	for i in range(11, -1, -1):
		var node := stage.draw_picture(6100 + i, 0, "", "label %d" % i, args, 1, 2, [], flags)
		check(ids.get(node.get_instance_id()) == node.get_child(0).get_instance_id(), "text reuses both nodes")
	stage.set_defer_render(false)
	check(pool.raster.size() == 8 and pool.text.size() == 36 and not pool.warming, "display consumes the warm reserve")
	var overlay := stage.layer(PictureStage.LAYER_SCENE_PICTURE)
	for i in 52:
		var number := 280 + i if i < 40 else 6100 + i - 40
		var node := stage.picture_node(number)
		var band := stage.scene_pictures if i < 20 else overlay
		check(band.get_child(i if i < 20 else i - 20) == node, "slot order across scene and overlay bands")
		var expected: Vector2 = node.get_meta("base_size") * Vector2(1.5, 0.5)
		check(node.size == expected and node.position == Vector2(200, 110) - expected * 0.5
			and node.pivot_offset == expected * 0.5 and node.scale == Vector2(-1, 1)
			and is_equal_approx(node.rotation, PI / 4), "pooled slot uses the requested pose")
		check(node.modulate.is_equal_approx(Color(0.8, 1.2, 1, 0.6)) and node.get_child(0).use_parent_material
			and node.material.blend_mode == CanvasItemMaterial.BLEND_MODE_ADD
			and node.z_index == (3 if i >= 40 else 0), "tone, opacity, additive material and HUD depth")
		if i < 40:
			check(stage.picture_rect(number) == Rect2(node.position, node.size)
				and node.get_child(0).size == expected and node.has_meta("pattern_atlas"), "split texture and hit geometry")
	var erased := stage.picture_node(280)
	stage.draw_picture(280, 2, "", "", [2])
	stage.tick()
	check(stage.picture_node(280) == erased and erased.get_parent() == stage.scene_pictures, "fade keeps its holder")
	stage.tick()
	check(stage.picture_node(280) == null and pool.raster.back() == erased, "fade completion returns the holder")
	var plain := stage.draw_picture(1, 0, file, "", [0, 1, 1, 1, 255, 0, 0, 100, 0], 0, 0)
	check(plain == erased and not plain.has_meta("pattern_atlas") and plain.material == null
		and plain.get_child(0).texture == assets.texture(file) and plain.get_child(0).size == plain.size,
		"plain raster replaces erased atlas without inheriting blend or split geometry")
	plain.self_modulate = Color.BLUE
	plain.set_meta("save_page_arrow", true)
	stage.clear_pictures()
	check(pool.raster.size() == 48 and pool.text.size() == 48, "clear returns every pooled slot")
	for holder in pool.raster + pool.text:
		check(holder.get_parent() == null and holder.visible and holder.material == null
			and holder.modulate == Color.WHITE and holder.self_modulate == Color.WHITE and holder.z_index == 0
			and holder.size == Vector2.ZERO and holder.position == Vector2.ZERO and holder.pivot_offset == Vector2.ZERO
			and holder.rotation == 0 and holder.scale == Vector2.ONE, "clear resets detached holder state")
		var child := holder.get_child(0)
		if child is TextureRect:
			check(child.texture == null and holder.get_meta_list() == [&"texture_rect"], "only the raster child binding survives")
		else:
			check(child.text.is_empty() and child.runs.is_empty() and holder.get_meta_list().is_empty(),
				"text reset releases content and metadata")
	var label := stage.draw_picture(8, 0, "", "label 0", [0, 1, 1, 1, 255, 0, 0, 100], 0, 2)
	check(not label.get_child(0).runs.is_empty() and label.material == null, "reusing a label preserves cached layout runs")
	stage.clear_pictures()
	var hidden: Control = pool.raster.back()
	assets.invalidate_path(file)
	stage.restore_pictures([{"number": 27, "file": file, "text": "", "kind": 0, "anchor": 0,
		"args": [0, 1, 1, 1, 0, 10, 20, 100]}])
	check(stage.picture_node(27) == hidden and hidden.get_child_count() == 1 and hidden.get_child(0).texture == null
		and stage.trimmed_texture_count() == 1, "deferred restore borrows one empty raster pair")
	stage.draw_picture(27, 1, "", "", [0, 1, 1, 1, 255, 10, 20, 100])
	check(hidden.get_child(0).texture == assets.texture(file) and stage.trimmed_texture_count() == 0,
		"unhiding restores the pooled raster in place")
	stage.clear_pictures()
	for i in pool.RASTER_CAP + 1:
		stage.draw_picture(300 + i, 0, file, "", [0, 1, 1, 1, 255, 0, 0, 100], 0, 0)
	for i in pool.TEXT_CAP + 1:
		stage.draw_picture(400 + i, 0, "", "text", [0, 1, 1, 1, 255, 0, 0, 100], 0, 2)
	var overflow := [
		stage.picture_node(300 + pool.RASTER_CAP).get_instance_id(),
		stage.picture_node(400 + pool.TEXT_CAP).get_instance_id(),
	]
	stage.clear_pictures()
	await get_tree().process_frame
	check(pool.raster.size() == pool.RASTER_CAP and pool.text.size() == pool.TEXT_CAP
		and not is_instance_id_valid(overflow[0]) and not is_instance_id_valid(overflow[1]), "excess holders are freed")
	# Window holders (NinePatchRect and SysGraphic TextureRect) recycle and reuse cleanly.
	var win_nine := stage.draw_picture(500, 0, "", "", [0, 200, 80, 0, 255, 10, 10, 100], 0, 3)
	var win_rect := stage.draw_picture(501, 0, "<SQUARE>", "", [0, 160, 40, 0, 255, 10, 100, 100], 0, 3)
	var win_nine_id := win_nine.get_instance_id()
	var win_nine_child_id := win_nine.get_child(0).get_instance_id()
	var win_rect_id := win_rect.get_instance_id()
	var win_rect_child_id := win_rect.get_child(0).get_instance_id()
	stage.clear_pictures()
	check(pool.window_nine.size() == 1 and pool.window_rect.size() == 1
		and win_nine.get_child(0).texture == null and win_rect.get_child(0).texture == null
		and win_nine.get_meta_list().is_empty() and win_rect.get_meta_list().is_empty(),
		"window nine-patch and sysgraphic rect holders return reset to pool")
	var win_nine_reused := stage.draw_picture(502, 0, "", "", [0, 120, 60, 0, 255, 20, 20, 100], 0, 3)
	var win_rect_reused := stage.draw_picture(503, 0, "<SQUARE>", "", [0, 90, 24, 0, 255, 20, 120, 100], 0, 3)
	check(win_nine_reused.get_instance_id() == win_nine_id
		and win_nine_reused.get_child(0).get_instance_id() == win_nine_child_id
		and win_nine_reused.size == Vector2(120, 60),
		"nine-patch window reuses pooled holder and child with updated size")
	check(win_rect_reused.get_instance_id() == win_rect_id
		and win_rect_reused.get_child(0).get_instance_id() == win_rect_child_id
		and win_rect_reused.size == Vector2(90, 24),
		"sysgraphic rect window reuses pooled holder and child with updated size")
	stage.clear_pictures()
	stage.free()
	check(not is_instance_id_valid(win_nine_id) and not is_instance_id_valid(win_rect_id),
		"stage destruction frees pooled window holders")
	for id in ids:
		check(not is_instance_id_valid(id) and not is_instance_id_valid(ids[id]), "stage destruction frees both pooled nodes")
	var detached := PictureStage.new(assets)
	detached.trim_for_stable_bedroom()
	detached.tick()
	var detached_id: int = detached._node_pool.text.back().get_instance_id()
	detached.free()
	check(not is_instance_id_valid(detached_id), "predelete frees holders even if the stage never entered the tree")


func _packed_batch(commands: Array) -> Dictionary:
	var meta := PackedInt32Array()
	var files := PackedStringArray()
	var texts := PackedStringArray()
	var args_offsets := PackedInt32Array([0])
	var args_flat := PackedInt32Array()
	var anim_offsets := PackedInt32Array([0])
	var anim_flat := PackedInt32Array()
	for cmd in commands:
		meta.append_array(PackedInt32Array(cmd[0]))
		files.append(cmd[1])
		texts.append(cmd[2])
		args_flat.append_array(PackedInt32Array(cmd[3]))
		args_offsets.append(args_flat.size())
		anim_flat.append_array(PackedInt32Array(cmd[4]))
		anim_offsets.append(anim_flat.size())
	return {
		"count": commands.size(), "meta": meta, "files": files, "texts": texts,
		"args_offsets": args_offsets, "args_flat": args_flat,
		"anim_offsets": anim_offsets, "anim_flat": anim_flat,
	}


func _test_packed_picture_commands(stage: PictureStage) -> void:
	stage.clear_pictures()
	check(stage.consume_packed_pictures({}) and stage.consume_packed_pictures({"count": 0}),
		"empty packed batches need no buffers")
	var square := [0, 20, 10, 1, 255, 30, 40, 100, 0]
	var move := [2, 0, 0, 0, 155, 20, -10, 150, 450, 0, 0, 0, 0, 100, 100, 100, 50]
	var delayed := [0, 8, 9, 1, 128, 55, 66, 125, 0, 0, 0, 1, 6103]
	var batch := _packed_batch([
		[[6100, 0, 1, 3, 0, 2, 1], "<SQUARE>", "", square, [8, 9]],
		[[6101, 0, 0, 3, 0, 0, 0], "<SQUARE>", "", square, []],
		[[6101, 1, 3, 0, 3, 1, 2], "", "", move, [4]],
		[[6102, 0, 2, 3, 0, 2, 5], "<SQUARE>", "", delayed, [3, 2, 1]],
		[[5, 0, 0, -1, 0, 0, 0], "", "quit", square, []],
		[[6104, 0, 0, 3, 0, 0, 0], "<SQUARE>", "", square, [7]],
		[[6104, 2, 0, 0, 0, 0, 0], "", "", [0], []],
	])
	check(stage.consume_packed_pictures(batch), "packed Draw, Move, delayed range and Erase succeed")
	var first: Dictionary = stage._cmds[6100]
	var flags := {"scale_mode": 0, "keep_shift": true, "relative": false, "has_span": false, "blend": 2}
	check(first["args"] == square and first["animate"] == [8, 9] and first["flags"] == flags,
		"Draw snapshot owns its arguments, animation and flags after shorter commands")
	check(stage.picture_file(6101) == "<SQUARE>" and stage._cmds[6101]["animate"] == [4]
			and stage._cmds[6101]["args"].slice(1, 9) == [20, 10, 1, 155, 50, 30, 150, 450],
		"relative Move stores resolved geometry, reusing the original graphic and dimensions")
	check(stage.picture_text(5) == "quit" and stage._cmds[5]["kind"] == 2 and stage._cmds[5]["animate"].is_empty(),
		"unsuppressed slot 5 infers text kind and clears the previous animation")
	check(not stage._cmds.has(6104) and stage.picture_node(6104) == null, "packed Erase removes the drawn slot")
	check(stage._pending_pictures.size() == 2 and not stage._cmds.has(6102),
		"packed span queues a separate delayed draw per slot")
	var suppress := _packed_batch([
		[[5, 1, 0, 0, 3, 2, 7], "", "", delayed, [1]],
		[[6, 0, 0, 3, 0, 0, 0], "<SQUARE>", "", square, []],
		[[5, 0, 0, 3, 0, 0, 0], "<SQUARE>", "", delayed, []],
	])
	stage.consume_packed_pictures(suppress, false, true)
	check(not stage._cmds.has(5) and stage.picture_node(6) != null and stage._pending_pictures.size() == 2,
		"iOS title rewrites delayed slot 5 Move and Draw to immediate single-slot erases")
	for entry in stage._pending_pictures:
		check(entry["args"] == delayed and entry["animate"] == [3, 2, 1] and entry["flags"] == flags,
			"delay queue keeps independent buffers with the range flag cleared")
	stage.tick()
	var midpoint := {"x": 40, "y": 35, "scale": 125, "scale_y": 75, "angle": 225, "opacity": 205, "blend": 1, "anchor": 3}
	check(stage._states[6101]["current"] == midpoint and not stage._cmds.has(6102),
		"Move interpolates six fields and adopts target blend and anchor while the delay counts down")
	stage.tick()
	for slot in [6102, 6103]:
		check(stage.picture_node(slot) != null and stage._cmds[slot]["args"] == delayed
				and stage._cmds[slot]["animate"] == [3, 2, 1] and stage._cmds[slot]["flags"] == flags,
			"delayed slot %d activates with its own original command" % slot)

	stage.clear_pictures()
	stage.consume_packed_pictures(batch, true)
	stage.consume_packed_pictures(suppress, true, true)
	stage.tick()
	stage.tick()
	check(stage._pictures.is_empty() and stage.picture_state(6101, 0) == 50 and stage.picture_state(6101, 1) == 30,
		"track-only packed Move resolves without creating nodes")
	check(stage._cmds[6100] == first and stage._cmds[6103]["args"] == delayed
			and stage._cmds[6103]["animate"] == [3, 2, 1] and stage._cmds[6103]["flags"] == flags,
		"track-only delayed activation preserves original buffers across batches")
	check(not stage._cmds.has(5) and not stage._cmds.has(6104) and stage._cmds.has(6),
		"track-only packed Erase and iOS suppression preserve unrelated slots")
	stage.clear_pictures()


func _test_packed_static_redraws(stage: PictureStage) -> void:
	var commands := []
	for i in 40:
		var args := [0, 12, 12, 1, 255, 10 + i, 20, 100, 0, 0, WolfConst.PIC_FLAG_TONE_MASK, 0, 0, 90, 110, 100]
		commands.append([[6200 + i, 0, 0, 3, 0, 0, i % 2], "<SQUARE>", "", args, [i]])
	var batch := _packed_batch(commands)
	stage.consume_packed_pictures(batch)
	var first: Dictionary = stage._cmds[6200]
	var args_buffer := stage._slot_trim._packed_args
	var anim_buffer := stage._slot_trim._packed_anim
	var flags_buffer := stage._slot_trim._packed_flags
	var profile := stage._profile_enabled
	stage._profile_enabled = true
	var before := stage._profile_render_now_count
	stage.consume_packed_pictures(batch)
	check(stage._profile_render_now_count == before and is_same(first, stage._cmds[6200]),
		"forty identical packed HUD redraws skip rendering and snapshot replacement")
	check(is_same(args_buffer, stage._slot_trim._packed_args) and is_same(anim_buffer, stage._slot_trim._packed_anim)
			and is_same(flags_buffer, stage._slot_trim._packed_flags), "packed batches reuse all three scratch containers")
	check(not is_same(first["args"], args_buffer) and not is_same(first["animate"], anim_buffer)
			and not is_same(first["flags"], flags_buffer), "stored command owns no scratch containers")
	var save_ui := _packed_batch([
		[[12051, 0, 0, 2, 0, 0, 0], "", "save1自动存档", [0, 1, 1, 1, 255, 48, 86, 100, 0], []],
		[[12502, 0, 1, 0, 0, 0, 0], "SystemFile/WindowBase.png", "", [0, 1, 1, 1, 255, 855, 430, 25, 0], []],
	])
	stage.consume_packed_pictures(save_ui)
	before = stage._profile_render_now_count
	stage.consume_packed_pictures(save_ui)
	check(stage._profile_render_now_count == before and stage.picture_state(12051, 1) == 105
			and stage.picture_state(12502, 1) == 474 and save_ui["args_flat"][6] == 86 and save_ui["args_flat"][15] == 430,
		"packed save UI normalizes each origin once without editing input or redrawing")
	stage._profile_enabled = profile
	stage.clear_pictures()


func _band_numbers(band: Control) -> Array[int]:
	var numbers: Array[int] = []
	for node in band.get_children():
		numbers.append(PictureStage.picture_number(node))
	return numbers


func _test_deferred_band_sorting() -> void:
	var stage := PictureStage.new()
	add_child(stage)
	var scene := SubViewport.new()
	stage.add_child(scene)
	stage.setup_scene_pictures(scene)
	var overlay := stage.layer(PictureStage.LAYER_SCENE_PICTURE)
	var square := [0, 12, 12, 1, 255, 30, 40, 100, 0]
	stage.set_defer_render(true)
	for slot in [10, 299]:
		stage.draw_picture(slot, 0, "<SQUARE>", "", square, 0, 3)
	check(PictureSlotTrimHelper.band_is_sorted(stage.scene_pictures), "ascending deferred insertions need no sort")
	stage.set_defer_render(false)
	_check_scene_frame(scene, "initial scene rendered")
	stage._sort_band_by_number(stage.scene_pictures)
	_check_scene_frame(scene, "already sorted scene causes no redraw", false)

	# An out-of-order sibling band makes any unwanted sort observable.
	stage.scene_pictures.move_child(stage.picture_node(299), 0)
	_check_scene_frame(scene, "manual scene reorder requests one frame")
	stage.set_defer_render(true)
	for slot in [6200, 300, 500]:
		stage.draw_picture(slot, 0, "<SQUARE>", "", square, 0, 3)
	check(stage._dirty_overlay_band_sort and not stage._dirty_scene_band_sort,
		"deferred slots at and above 300 only dirty the overlay")
	check(not PictureSlotTrimHelper.band_is_sorted(overlay), "out-of-order overlay needs a sort")
	stage.set_defer_render(false)
	check(_band_numbers(overlay) == [300, 500, 6200] and _band_numbers(stage.scene_pictures) == [299, 10],
		"overlay flush orders only overlay slots")
	_check_scene_frame(scene, "overlay flush leaves even an unsorted scene idle", false)

	overlay.move_child(stage.picture_node(6200), 0)
	stage.set_defer_render(true)
	for slot in [250, 5]:
		stage.draw_picture(slot, 0, "<SQUARE>", "", square, 0, 3)
	check(stage._dirty_scene_band_sort and not stage._dirty_overlay_band_sort,
		"deferred slots below 300 only dirty the scene")
	stage.set_defer_render(false)
	check(_band_numbers(stage.scene_pictures) == [5, 10, 250, 299] and _band_numbers(overlay) == [6200, 300, 500],
		"scene flush orders only scene slots")
	_check_scene_frame(scene, "scene sort and render request one frame")
	stage.flush_renders()
	check(not stage._dirty_scene_band_sort and not stage._dirty_overlay_band_sort
			and _band_numbers(overlay) == [6200, 300, 500], "empty flush consumes no stale sort requests")
	_check_scene_frame(scene, "empty flush leaves scene idle", false)
	stage.free()


func _check_scene_frame(scene: SubViewport, label: String, dirty: bool = true) -> void:
	var expected := SubViewport.UPDATE_ONCE if dirty else SubViewport.UPDATE_DISABLED
	check(scene.render_target_update_mode == expected, label)
	# Simulate the renderer consuming the request, including under the headless driver.
	scene.render_target_update_mode = SubViewport.UPDATE_DISABLED
	var stage := scene.get_parent() as PictureStage
	if stage != null:
		stage._slot_trim._last_redraw_frame = -1


func _check_scene_ticks(stage: PictureStage, scene: SubViewport, frames: int, label: String, interval: int = 1) -> void:
	_check_scene_frame(scene, label + " starts")
	for frame in frames:
		stage.tick()
		_check_scene_frame(scene, "%s tick %d" % [label, frame + 1], (frame + 1) % interval == 0)
	stage.tick()
	_check_scene_frame(scene, label + " settles while HUD animation continues", false)


func _test_mobile_scene_redraws(assets: AssetDB) -> void:
	var prefs := DisplayAndHotkeyPrefs.new()
	prefs.platform_kind_override = "android"
	var stage := PictureStage.new(assets)
	add_child(stage)
	prefs.setup_mobile_scene(stage)
	var scene := stage.scene_pictures.get_viewport() as SubViewport
	_check_scene_frame(scene, "mobile setup requests one scene frame")
	scene.size = Vector2i(512, 288)
	_check_scene_frame(scene, "render target resize refreshes scene")
	scene.size = Vector2i(1024, 576)
	_check_scene_frame(scene, "restoring render target size refreshes scene")
	prefs.refresh_mobile_scene()
	_check_scene_frame(scene, "resume refreshes scene")
	prefs.scale_mode_idx = 1
	prefs.apply_scaling_mode(stage)
	_check_scene_frame(scene, "scale mode switch refreshes scene")
	prefs.apply_scaling_mode(stage)
	_check_scene_frame(scene, "resize with unchanged filtering refreshes scene")

	var map := MapLayer.new()
	stage.layer(PictureStage.LAYER_MAP).add_child(map)
	var path := ProjectSettings.globalize_path("res://../game_data/map_tiles.json")
	check(map.load_from_file(path, 1005), "mobile scene loads bedroom tiles")
	_check_scene_frame(scene, "map load refreshes scene")
	map.set_debug_visuals(not map._debug_visuals)
	_check_scene_frame(scene, "debug tile rebuild refreshes scene")
	map.set_leader_cell(Vector2i(3, 4))
	_check_scene_frame(scene, "leader movement refreshes scene")
	map.set_leader_cell(Vector2i(3, 4))
	_check_scene_frame(scene, "repeated HUD coordinates leave scene idle", false)
	map.hide()
	_check_scene_frame(scene, "map hide refreshes scene")
	map.show()
	_check_scene_frame(scene, "map show refreshes scene")
	map.set_map_modulate(Color.GRAY)
	_check_scene_frame(scene, "map modulation refreshes scene")
	map.set_map_modulate(Color.GRAY)
	_check_scene_frame(scene, "unchanged modulation leaves scene idle", false)
	map.clear()
	_check_scene_frame(scene, "clearing map refreshes scene")

	var square := [0, 20, 20, 1, 255, 0, 0, 100, 0]
	stage.draw_picture(300, 0, "<SQUARE>", "", square, 0, 3)
	stage.effect(7, 4, [7, 4, 300, 300, 10, 5, 0])
	stage.tick()
	_check_scene_frame(scene, "HUD draw and animation leave scene idle", false)
	stage.draw_picture(299, 0, "<SQUARE>", "", square, 0, 3)
	_check_scene_frame(scene, "last scene slot draws")
	stage.draw_picture(299, 0, "<SQUARE>", "", square, 0, 3)
	_check_scene_frame(scene, "identical static redraw leaves scene idle", false)
	stage.draw_picture(299, 1, "", "", [0, 1, 1, 1, 255, 45, 10, 100, 0])
	_check_scene_frame(scene, "instant move refreshes scene")
	stage.set_defer_render(true)
	stage.draw_picture(6200, 0, "", "8:30", square, 0, 2)
	stage.set_defer_render(false)
	_check_scene_frame(scene, "deferred HUD sort leaves existing scene idle", false)
	stage.set_defer_render(true)
	stage.draw_picture(100, 0, "", "A", square, 0, 2)
	_check_scene_frame(scene, "deferred insertion requests a frame")
	stage.set_defer_render(false)
	_check_scene_frame(scene, "deferred scene flush requests a frame")
	stage.draw_picture(100, 0, "", "B", square, 0, 2)
	_check_scene_frame(scene, "in-place text update refreshes scene")
	stage.scene_pictures.move_child(stage.picture_node(299), 0)
	_check_scene_frame(scene, "scene paint order change requests a frame")
	stage._sort_picture_bands()
	_check_scene_frame(scene, "restoring scene paint order requests a frame")
	var snapshot := stage.picture_snapshots()
	stage.draw_picture(100, 2, "", "", [0])
	_check_scene_frame(scene, "instant erase refreshes scene")
	stage.clear_pictures()
	_check_scene_frame(scene, "clear removes last scene picture")
	stage.restore_pictures(snapshot)
	_check_scene_frame(scene, "snapshot restore refreshes scene")
	stage.effect(7, 4, [7, 4, 300, 300, 10, 5, 0])
	stage.draw_picture(101, 0, "<SQUARE>", "", [3, 20, 20, 1, 255, 0, 0, 100, 0], 0, 3)
	_check_scene_ticks(stage, scene, 3, "fade in")
	stage.draw_picture(101, 1, "", "", [4, 1, 1, 1, 96, 20, 30, 125, 450])
	_check_scene_ticks(stage, scene, 4, "opacity, position, scale and rotation")
	stage.effect(2, 0, [2, 0, 101, 101, 6, 7, 0])
	_check_scene_frame(scene, "instant shift refreshes scene")
	stage.effect(3, 2, [3, 2, 101, 101, 5, 2, 3])
	_check_scene_ticks(stage, scene, 6, "finite shake", 2)
	stage.effect(7, 4, [7, 4, 101, 101, 10, 5, 0])
	_check_scene_frame(scene, "breathing starts")
	for frame in 5:
		stage.tick()
		_check_scene_frame(scene, "breathing tick %d" % frame)
	stage.effect(7, 0, [7, 0, 101, 101, 0, 0, 0])
	_check_scene_frame(scene, "breathing stops")
	stage.draw_picture(101, 2, "", "", [3, 1])
	stage.tick()
	_check_scene_frame(scene, "queued erase waits for its delay", false)
	for frame in 3:
		stage.set_defer_render(true)
		stage.tick()
		stage.set_defer_render(false)
		_check_scene_frame(scene, "delayed erase tick %d" % frame)
	stage.tick()
	_check_scene_frame(scene, "erased scene slot stops requesting frames", false)
	check(stage.picture_node(101) == null and stage.has_active_animations(), "only HUD remains animated")

	stage.draw_picture(102, 0, "SystemFile/WindowBase.png", "", [0, 2, 1, 1, 255, 0, 0, 100, 0], 0, 0)
	_check_scene_frame(scene, "split texture draws")
	stage.effect(8, 2, [8, 2, 102, 102, 1, 2, 0])
	_check_scene_ticks(stage, scene, 4, "pattern animation", 2)
	stage.draw_picture(102, 1, "", "", [0, 2, 1, 1, 0, 0, 0, 100, 0])
	_check_scene_frame(scene, "transparent move refreshes scene")
	check(stage.trim_hidden_textures_for_background() == 1, "hidden scene texture trimmed")
	_check_scene_frame(scene, "trim refreshes scene")
	check(stage.restore_trimmed_textures() == 1, "hidden scene texture restored")
	_check_scene_frame(scene, "texture restoration refreshes scene")

	stage.set_visual_interpolation_enabled(true)
	stage.begin_visual_step()
	stage.draw_picture(299, 1, "", "", [2, 1, 1, 1, 255, 90, 10, 100, 0])
	stage.tick()
	_check_scene_frame(scene, "interpolated move starts")
	stage.apply_visual_interpolation(0.5)
	_check_scene_frame(scene, "between-tick interpolation refreshes scene")
	stage.begin_visual_step()
	_check_scene_frame(scene, "visual snapshot application refreshes scene")
	stage.tick()
	stage.apply_visual_interpolation(0.5)
	_check_scene_frame(scene, "final interpolated movement refreshes scene")
	stage.set_visual_interpolation_enabled(false)
	_check_scene_frame(scene, "disabling interpolation settles scene")
	stage.tick()
	_check_scene_frame(scene, "settled scene with breathing HUD stays idle", false)
	stage.clear_pictures()
	_check_scene_frame(scene, "mixed scene and HUD clear refreshes scene")
	stage.draw_picture(300, 0, "<SQUARE>", "", square, 0, 3)
	stage.draw_picture(300, 2, "", "", [0])
	stage.draw_picture(12000, 0, "<SQUARE>", "", square, 0, 3)
	stage.clear_pictures()
	_check_scene_frame(scene, "HUD-only erase and clear leave scene idle", false)
	_test_discrete_scene_ticks(stage, scene, square)
	var redraw_source := FileAccess.get_file_as_string("res://presentation_gd/PictureSlotTrimHelper.gd")
	var redraw_start := redraw_source.find("func _request_scene_redraw() -> void:")
	var redraw_end := redraw_source.find("\n\nfunc mark_scene_dirty", redraw_start)
	var redraw_func := redraw_source.substr(redraw_start, redraw_end - redraw_start)
	check(not redraw_func.contains("render_target_update_mode =="),
		"scene redraw never short-circuits while UPDATE_ONCE is already armed")
	var previous_low_processor_usage_mode := OS.low_processor_usage_mode
	OS.low_processor_usage_mode = true
	scene.render_target_update_mode = SubViewport.UPDATE_ONCE
	stage._slot_trim.mark_scene_dirty(10)
	check(scene.render_target_update_mode == SubViewport.UPDATE_ONCE,
		"low-power scene slot redraw runs while the viewport is already armed")
	OS.low_processor_usage_mode = previous_low_processor_usage_mode
	_check_scene_frame(scene, "low-power scene slot redraw requests a frame")
	await get_tree().process_frame
	var f1 := Engine.get_process_frames()
	scene.render_target_update_mode = SubViewport.UPDATE_DISABLED
	stage._slot_trim._last_redraw_frame = -1
	stage._slot_trim.mark_scene_dirty(10)
	check(scene.render_target_update_mode == SubViewport.UPDATE_ONCE and stage._slot_trim._last_redraw_frame == f1,
		"first scene redraw request on a frame arms UPDATE_ONCE")
	scene.render_target_update_mode = SubViewport.UPDATE_DISABLED
	stage._slot_trim.mark_scene_dirty(11)
	stage.scene_pictures.emit_signal("child_order_changed")
	check(scene.render_target_update_mode == SubViewport.UPDATE_DISABLED,
		"repeated scene redraw requests on the same frame are deduplicated")
	scene.size = Vector2i(512, 288)
	check(scene.render_target_update_mode == SubViewport.UPDATE_ONCE,
		"scene resize resets same-frame dedup and re-arms UPDATE_ONCE")
	scene.render_target_update_mode = SubViewport.UPDATE_DISABLED
	stage._slot_trim.clear()
	stage._slot_trim.mark_scene_dirty(10)
	check(scene.render_target_update_mode == SubViewport.UPDATE_ONCE,
		"slot trim clear resets same-frame dedup and re-arms UPDATE_ONCE")
	await get_tree().process_frame
	var f2 := Engine.get_process_frames()
	check(f2 > f1, "process_frame advances frame counter")
	scene.render_target_update_mode = SubViewport.UPDATE_ONCE
	stage._slot_trim.mark_scene_dirty(10)
	check(stage._slot_trim._last_redraw_frame == f2 and scene.render_target_update_mode == SubViewport.UPDATE_ONCE,
		"next frame re-arms redraw even when UPDATE_ONCE remains set")
	stage.free()


func _test_discrete_scene_ticks(stage: PictureStage, scene: SubViewport, square: Array) -> void:
	for slot in [121, 122]:
		stage.draw_picture(slot, 0, "<SQUARE>", "", square, 0, 3)
	stage.effect(3, 30, [3, 30, 121, 122, 0, 1, 3])
	_check_scene_frame(scene, "shake applies the first offset immediately")
	check(stage.has_active_animations() and not stage.needs_continuous_visual_redraw(), "slow shake keeps the VM awake")
	var initial := stage.picture_rect(121)
	for frame in range(1, 91):
		stage.set_defer_render(true)
		stage.tick()
		var dirty := frame % 30 == 0
		check(stage._hit_rect_cache.has(121) != dirty, "shake hit cache at tick %d" % frame)
		stage.set_defer_render(false)
		_check_scene_frame(scene, "shake redraw at tick %d" % frame, dirty)
		var shift := -1 if frame == 90 else (-2 if frame >= 30 and frame < 60 else 0)
		check(stage.picture_rect(121).position.y == initial.position.y + shift, "shake hit position at tick %d" % frame)
		check(stage.picture_node(122).position.y == initial.position.y + shift, "shake node position at tick %d" % frame)
		if frame == 29:
			var snap: Dictionary = stage.picture_snapshots()[0]
			check(snap.effects_290.shake.elapsed == 29, "skipped redraws still advance saved shake time")
	check(not stage.has_active_animations(), "finite shake ends on its last step")
	stage.effect(7, 3, [7, 3, 121, 121, 5, 10, 3])
	_check_scene_frame(scene, "breath starts")
	for frame in range(1, 8):
		stage.tick()
		_check_scene_frame(scene, "breath with rest at tick %d" % frame, frame <= 3 or frame == 7)
		if frame == 4:
			check(not stage.needs_continuous_visual_redraw(), "resting breath permits redraw on demand")
	stage.effect(7, 0, [7, 0, 121, 121, 0, 0, 0])
	stage.effect(8, 2, [8, 2, 121, 121, 1, 1, 0])
	_check_scene_ticks(stage, scene, 2, "same-cell pattern completion", 2)
	stage.effect(3, 30, [3, 30, 121, 121, 0, 1, 100000])
	stage.draw_picture(121, 1, "", "", [4, 1, 1, 1, 64, 50, 10, 100, 0])
	check(stage.needs_continuous_visual_redraw(), "moving and fading override the shake interval")
	_check_scene_ticks(stage, scene, 4, "continuous move and fade with shake")
	check(not stage.needs_continuous_visual_redraw(), "only the discrete shake remains")


func _check_multiply_alpha_fade() -> void:
	if DisplayServer.get_name() == "headless":
		return
	var viewport := SubViewport.new()
	viewport.size = Vector2i(8, 8)
	viewport.render_target_update_mode = SubViewport.UPDATE_ALWAYS
	add_child(viewport)
	var background := ColorRect.new()
	background.color = Color.WHITE
	background.size = Vector2(8, 8)
	viewport.add_child(background)
	var multiply := ColorRect.new()
	multiply.color = Color.BLACK
	multiply.size = Vector2(8, 8)
	multiply.z_index = 1
	viewport.add_child(multiply)
	var effects := PictureEffects.new()
	effects.apply_blend(multiply, 3)

	multiply.modulate.a = 0.0
	await _render_viewport(viewport)
	var clear := _viewport_pixel(viewport)
	multiply.modulate.a = 0.5
	await _render_viewport(viewport)
	var half := _viewport_pixel(viewport)
	multiply.modulate.a = 1.0
	await _render_viewport(viewport)
	var opaque := _viewport_pixel(viewport)

	check(half.r < clear.r - 0.05 and half.r > opaque.r + 0.05,
		"multiply opacity 0.5 fades between clear and opaque")
	check(clear.r > opaque.r + 0.25, "multiply opacity 0 and 1 differ")
	viewport.queue_free()


func _render_viewport(viewport: SubViewport) -> void:
	await get_tree().process_frame
	await RenderingServer.frame_post_draw


func _viewport_pixel(viewport: SubViewport) -> Color:
	var image := viewport.get_texture().get_image()
	return image.get_pixel(4, 4)


func _test_draw_opacity_and_inplace_text_update() -> void:
	var probe_assets := AssetDB.new()
	var probe := PictureStage.new(probe_assets)
	add_child(probe)

	# 1. Fresh empty slot with positive fade starts transparent (opacity=0 -> fade in).
	probe.draw_picture(1501, 0, "SystemFile/WindowBase.png", "",
		[10, 1, 1, 1, 255, 200, 200, 100, 0], 1, 0)
	var s1501: Dictionary = probe._states.get(1501, {})
	check(int(s1501.get("current", {}).get("opacity", -1)) == 0,
		"new slot draw with duration=10 must start at opacity=0")

	# 2. Already visible slot redrawn with positive duration preserves opacity=255 (no flash/dip).
	probe.draw_picture(1502, 0, "SystemFile/WindowBase.png", "",
		[0, 1, 1, 1, 255, 200, 200, 100, 0], 1, 0)
	probe.draw_picture(1502, 0, "SystemFile/WindowBase.png", "",
		[10, 1, 1, 1, 255, 200, 200, 100, 0], 1, 0)
	var s1502: Dictionary = probe._states.get(1502, {})
	check(int(s1502.get("current", {}).get("opacity", -1)) == 255,
		"already-visible slot redraw with duration=10 must preserve opacity=255")

	# 3. Text HUD update reuses existing node in place without opacity dip.
	var text_node_1 := probe.draw_picture(6235, 0, "", "\\f[12] 5/10",
		[0, 1, 1, 1, 255, 100, 40, 100, 0], 0, 2)
	var rect_before := probe.picture_rect(6235)
	var text_node_2 := probe.draw_picture(6235, 0, "", "\\f[12] 10/10",
		[5, 1, 1, 1, 255, 100, 40, 100, 0], 0, 2)
	var s6235: Dictionary = probe._states.get(6235, {})
	check(text_node_1 != null and text_node_1 == text_node_2,
		"kind=2 HUD text change must reuse existing Control node in place")
	check(int(s6235.get("current", {}).get("opacity", -1)) == 255,
		"kind=2 HUD text update with duration=5 must keep opacity=255")
	if text_node_2 != null and text_node_2.get_child_count() == 1:
		var lbl := text_node_2.get_child(0) as PictureTextLayout.PictureTextLabel
		check(lbl != null and lbl.text == " 10/10" and lbl.font_size == 12,
			"in-place HUD text update must refresh label text")
	var rect_after := probe.picture_rect(6235)
	check(rect_after.size.x >= rect_before.size.x,
		"in-place HUD text update must recompute base_size for wider text")

	probe.queue_free()


func _test_assetdb_dir_priority_and_tiebreak() -> void:
	check(AssetDB.DIR_PRIORITY.slice(0, 4) == ["systemgraphic", "hword", "systemfile", "picture"],
		"AssetDB.DIR_PRIORITY preserves core priority prefix")
	for required_dir in ["dlc_data", "cg", "hscene", "cutin", "1.4.0", "kagura", "charachip", "ficon", "battleeffect", "enemygraphic", "mapchip"]:
		check(AssetDB.DIR_PRIORITY.has(required_dir), "AssetDB.DIR_PRIORITY includes %s" % required_dir)

	var tmp_root := ProjectSettings.globalize_path("user://assetdb_priority_probe")
	_remove_dir_recursive(tmp_root)
	var files_to_touch := [
		"z_alpha/dup_tex.png",
		"a_beta/dup_tex.png",
		"z_snd/dup_aud.ogg",
		"a_snd/dup_aud.ogg",
		"mapchip/prio_art.png",
		"hscene/prio_art.png",
		"cg/prio_art.png",
		"dlc_data/mid_art.png",
		"picture/mid_art.png",
		"cg/dlc_art.png",
		"dlc_data/dlc_art.png",
		"mapchip/hs_art.png",
		"hscene/hs_art.png",
	]
	for rel in files_to_touch:
		var abs_path := tmp_root.path_join(rel)
		DirAccess.make_dir_recursive_absolute(abs_path.get_base_dir())
		var f := FileAccess.open(abs_path, FileAccess.WRITE)
		if f != null:
			f.store_8(0)
			f.close()

	var db := AssetDB.new(tmp_root)
	check(db.resolve("dup_tex.png", "texture").replace("\\", "/").ends_with("/a_beta/dup_tex.png"),
		"equal-rank texture basename tie-breaks deterministically to smaller lower_rel")
	check(db.resolve("dup_aud.ogg", "audio").replace("\\", "/").ends_with("/a_snd/dup_aud.ogg"),
		"equal-rank audio basename tie-breaks deterministically to smaller lower_rel")
	check(db.resolve("prio_art.png", "texture").replace("\\", "/").ends_with("/cg/prio_art.png"),
		"cg wins over hscene and mapchip in DIR_PRIORITY")
	check(db.resolve("mid_art.png", "texture").replace("\\", "/").ends_with("/picture/mid_art.png"),
		"picture wins over dlc_data in DIR_PRIORITY")
	check(db.resolve("dlc_art.png", "texture").replace("\\", "/").ends_with("/dlc_data/dlc_art.png"),
		"dlc_data wins over cg in DIR_PRIORITY")
	check(db.resolve("hs_art.png", "texture").replace("\\", "/").ends_with("/hscene/hs_art.png"),
		"hscene wins over mapchip in DIR_PRIORITY")

	_remove_dir_recursive(tmp_root)


func _test_audit_remediation_regressions(stage: PictureStage) -> void:
	# 1. was_visible checks prev_scale_y != 0 so scale_mode=3, scale_y=0 slots fade in on expand.
	stage.clear_pictures()
	stage.draw_picture(1601, 0, "", "collapsed y",
		[0, 1, 1, 1, 255, 100, 100, 100, 0, 0, 0, 0, 0, 100, 100, 100, 0], 0, 2, [], {"scale_mode": 3})
	stage.draw_picture(1601, 0, "", "collapsed y",
		[10, 1, 1, 1, 255, 100, 100, 100, 0, 0, 0, 0, 0, 100, 100, 100, 100], 0, 2, [], {"scale_mode": 3})
	check(int(stage._states.get(1601, {}).get("current", {}).get("opacity", -1)) == 0,
		"expanding a scale_y=0 slot with duration>0 must fade in from opacity=0")

	# 2. foreground_slot_signature excludes HUD tint-exempt slots (6000, 6100..6299, 10000..10199)
	#    while keeping 6800..9999 scene/CG slots visible to blank-tap comparison.
	stage.clear_pictures()
	stage.draw_picture(6000, 0, "", "hud", [0, 1, 1, 1, 255, 10, 10, 100], 0, 2)
	stage.draw_picture(6150, 0, "", "hud2", [0, 1, 1, 1, 255, 10, 20, 100], 0, 2)
	stage.draw_picture(10003, 0, "", "sd", [0, 1, 1, 1, 255, 10, 30, 100], 0, 2)
	stage.draw_picture(7500, 0, "", "scene cg", [0, 1, 1, 1, 255, 10, 40, 100], 0, 2)
	var fg := stage.foreground_slot_signature()
	check(Array(fg) == [7500], "foreground_slot_signature must include 6800..9999 and exclude HUD slots (got %s)" % str(fg))

	# 3. O(1) has_visible_system_ui() tracks 12000..12599 slots with positive width.
	check(not stage.has_visible_system_ui(), "has_visible_system_ui false when no 12000..12599 slot is active")
	stage.draw_picture(12104, 0, "save/SaveData99.jpg", "", [0, 1, 1, 1, 255, 100, 100, 100], 0, 0)
	check(not stage.has_visible_system_ui(), "missing 0-size save thumbnail must not trigger has_visible_system_ui")
	stage.draw_picture(12000, 0, "", "sys", [0, 1, 1, 1, 255, 100, 100, 100], 0, 2)
	check(stage.has_visible_system_ui(), "has_visible_system_ui true when 12000 is visible")
	stage.draw_picture(12000, 2, "", "", [0])
	check(not stage.has_visible_system_ui(), "has_visible_system_ui returns false after erase")

	# 4. PictureTextLayout public gauge helpers & bounded 256-entry LRU cache.
	check(PictureTextLayout.contains_gauge_glyph("HP ■□"), "PictureTextLayout.contains_gauge_glyph detects gauge glyphs")
	check(is_equal_approx(PictureTextLayout.gauge_cell_step(UiSkin.font(), "■", 20), 20.0),
		"PictureTextLayout.gauge_cell_step steps square gauge by exact px")
	var layout_probe := PictureTextLayout.new()
	for idx in 260:
		layout_probe.measure_text("cache_item_%d" % idx)
	check(layout_probe._measure_cache.size() <= PictureTextLayout.MEASURE_CACHE_MAX,
		"PictureTextLayout measure cache stays bounded at %d" % PictureTextLayout.MEASURE_CACHE_MAX)

	# 5. PictureShapes builds SQUARE_FRAME as a vector Control (not TextureRect),
	#    and checks pixel budget after folding SQUARE/GRADX/GRADY cache dimensions.
	var shapes := PictureShapes.new()
	var frame_node := shapes.build_window_node(PictureShapes.parse_sysgraphic("<SQUARE><FRAME>"), null, [0, 320, 180], null)
	check(frame_node != null and not (frame_node is TextureRect) and frame_node.size == Vector2(320, 180),
		"SQUARE_FRAME builds a vector Control at requested size")
	if frame_node != null:
		frame_node.free()
	var big_sq := shapes.sysgraphic_texture(PictureShapes.parse_sysgraphic("<SQUARE>"), 2048, 2048)
	var big_gx := shapes.sysgraphic_texture(PictureShapes.parse_sysgraphic("<GRADX-999-000>"), 2048, 2048)
	var big_gy := shapes.sysgraphic_texture(PictureShapes.parse_sysgraphic("<GRADY-999-000>"), 2048, 2048)
	var big_circle := shapes.sysgraphic_texture(PictureShapes.parse_sysgraphic("<CIRCLE>"), 2048, 2048)
	check(big_sq != null and big_sq.get_size() == Vector2(1, 1),
		"<SQUARE> 2048x2048 folds to 1x1 before SYSGRAPHIC_MAX_PIXELS check")
	check(big_gx != null and big_gx.get_size() == Vector2(2048, 1),
		"<GRADX> 2048x2048 folds to 2048x1 before SYSGRAPHIC_MAX_PIXELS check")
	check(big_gy != null and big_gy.get_size() == Vector2(1, 2048),
		"<GRADY> 2048x2048 folds to 1x2048 before SYSGRAPHIC_MAX_PIXELS check")
	check(big_circle == null,
		"<CIRCLE> 2048x2048 still exceeds SYSGRAPHIC_MAX_PIXELS and returns null")

	# 6. Empty line height fallback uses start_font_px instead of trailing font_px.
	var empty_line_meas: Dictionary = layout_probe.measure_text("\\f[32]A\n\n\\f[12]B")
	var expected_empty_h := ceilf(32.0 * PictureTextLayout.LINE_PITCH_RATIO) * 2.0 + 12.0
	check(is_equal_approx((empty_line_meas["size"] as Vector2).y, expected_empty_h),
		"empty line must use line start_font_px (32) rather than trailing font_px (12) (got %.1f want %.1f)" % [
			(empty_line_meas["size"] as Vector2).y, expected_empty_h])
	stage.clear_pictures()


func _test_text_outline_and_vertical_layout(stage: PictureStage) -> void:
	var f := UiSkin.font()
	var metric_parts: PackedStringArray = []
	for px in [16, 18, 20, 22, 24]:
		metric_parts.append("px=%d(asc=%.2f,desc=%.2f,h=%.2f,base=%.2f)" % [
			px, f.get_ascent(px), f.get_descent(px), f.get_height(px), PictureTextLayout.baseline_ascent(f, px)
		])
	print("[PictureStateTest] font_metrics %s" % " ".join(metric_parts))

	# Adaptive outline thickness stays in 3..5 across typical font sizes and never alters block_w.
	check(PictureTextLayout.outline_size_for_px(14) == 3, "outline_size_for_px(14) must be 3")
	check(PictureTextLayout.outline_size_for_px(18) == 4, "outline_size_for_px(18) must be 4")
	check(PictureTextLayout.outline_size_for_px(22) == 4, "outline_size_for_px(22) must be 4")
	check(PictureTextLayout.outline_size_for_px(28) == 5, "outline_size_for_px(28) must be 5")
	for px in [12, 14, 16, 18, 20, 22, 24, 28]:
		var ow := PictureTextLayout.outline_size_for_px(px)
		check(ow >= 3 and ow <= 5, "outline_size_for_px(%d) stays in 3..5 (got %d)" % [px, ow])
	var plain_status: Dictionary = stage._measure_text("\\f[16]状态完美")
	var outlined_status: Dictionary = stage._measure_text("\\E\\f[16]状态完美")
	check(is_equal_approx((plain_status["size"] as Vector2).x, (outlined_status["size"] as Vector2).x),
		"\\E outline must not alter measured block width")

	# 5-line text height tightens via LINE_PITCH_RATIO without trailing phantom slack.
	for px in [16, 18]:
		var five_line: Dictionary = stage._measure_text("\\f[%d]第一行\n第二行\n第三行\n第四行\n第五行" % px)
		var five_size: Vector2 = five_line["size"]
		var five_runs: Array = five_line["runs"]
		var legacy_h := 5.0 * ceilf(float(px) * 1.3)
		var expected_step := ceilf(float(px) * PictureTextLayout.LINE_PITCH_RATIO)
		var expected_h := 4.0 * expected_step + float(px)
		check(five_size.y < legacy_h - 10.0 and is_equal_approx(five_size.y, expected_h),
			"5-line px=%d height tightens to %.1f (< %.1f, got %.1f)" % [px, expected_h, legacy_h, five_size.y])
		check(five_runs.size() == 5 and is_equal_approx((five_runs[1]["pos"] as Vector2).y - (five_runs[0]["pos"] as Vector2).y, expected_step),
			"5-line px=%d baseline step matches LINE_PITCH_RATIO (%.1f)" % [px, expected_step])

	# Single-line text omits 0.3*px trailing slack and clamps excessive TTF ascent to WOLF top-origin baseline.
	for sample in [[12, "\\f[12]100/120"], [16, "\\f[16]★★★☆☆☆"], [18, "\\f[18]548"], [20, "\\E\\f[20]1988"]]:
		var px: int = sample[0]
		var measured: Dictionary = stage._measure_text(sample[1])
		var sz: Vector2 = measured["size"]
		var runs: Array = measured["runs"]
		var baseline_y: float = (runs[0]["pos"] as Vector2).y if not runs.is_empty() else 0.0
		var raw_ascent := f.get_ascent(px)
		var clamped_ascent := PictureTextLayout.baseline_ascent(f, px)
		check(is_equal_approx(sz.y, float(px)) and sz.y < ceilf(float(px) * 1.3),
			"single-line px=%d height equals em height %.1f without trailing slack (got %.1f)" % [px, float(px), sz.y])
		check(is_equal_approx(baseline_y, clamped_ascent) and baseline_y <= float(px) * PictureTextLayout.BASELINE_ASCENT_RATIO + 0.01,
			"single-line px=%d baseline stays clamped at <= %.2f (got %.2f)" % [px, float(px) * PictureTextLayout.BASELINE_ASCENT_RATIO, baseline_y])
		if raw_ascent > float(px) * PictureTextLayout.BASELINE_ASCENT_RATIO + 0.5:
			check(baseline_y < raw_ascent - 0.5,
				"single-line px=%d lifts baseline above raw TTF ascent %.2f (got %.2f)" % [px, raw_ascent, baseline_y])


func _test_ce94_save_sd_swap_rebase(stage: PictureStage) -> void:
	# CE94 swaps DLC_data/save_SD_* onto a slot whose 115px fit scale was measured from an earlier portrait.
	stage.clear_pictures()
	var slot := 12054
	stage.draw_picture(slot, 0, "CharaChip/[Chara]Hero3_USM.png", "",
		[0, 1, 1, 1, 0, 288, 136, 0, 0], 0, 1)
	var measured_w := int(stage.picture_state(slot, 2))
	var measured_h := int(stage.picture_state(slot, 3))
	check(measured_w == 84 and measured_h == 76,
		"probe chara portrait reports 84x76 base size (got %dx%d)" % [measured_w, measured_h])

	stage.draw_picture(slot, 0, "CharaChip/[Chara]Hero3_USM.png", "",
		[0, 1, 1, 1, 0, 288, 136, 136, 0, 0, 0, 0, 0, 100, 100, 100, 151],
		0, 1, [], {"scale_mode": 3})
	stage.draw_picture(slot, 0, "DLC_data/save_SD_start.png", "",
		[0, 1, 1, 1, 0, 288, 136, 136, 0, 0, 0, 0, 0, 100, 100, 100, 151],
		0, 0, [], {"scale_mode": 3})
	stage.draw_picture(slot, 1, "", "",
		[0, PictureStage.UNCHANGED, PictureStage.UNCHANGED, PictureStage.UNCHANGED, 255,
			PictureStage.UNCHANGED, PictureStage.UNCHANGED, PictureStage.UNCHANGED, 0],
		0, 0, [], {"scale_mode": 4})

	var sd_rect := stage.picture_rect(slot)
	var sd_state: Dictionary = stage._states.get(slot, {}).get("current", {})
	check(int(sd_state.get("scale", -1)) == 57 and int(sd_state.get("scale_y", -1)) == 57,
		"save_SD swap rebases scale from 136,151 (84x76) to 57,57 (200x200) (got %s,%s)" % [
			str(sd_state.get("scale", -1)), str(sd_state.get("scale_y", -1))])
	check(sd_rect.size.is_equal_approx(Vector2(114.0, 114.0)),
		"save_SD slot renders at 114x114 instead of 272x302 (got %s)" % str(sd_rect.size))
	var dump_text := stage.dump_pictures(false)
	check(dump_text.contains("DLC_data/save_SD_start.png | 200x200 | 1.00 | 1x1 | 200x200 | 57,57"),
		"dump_pictures reports 200x200 base and 57,57 scale after save_SD swap")

	# Headless track_picture path matches draw_picture normalization.
	stage.clear_pictures()
	stage.track_picture(slot, 0, "CharaChip/[Chara]Hero3_USM.png", "",
		[0, 1, 1, 1, 0, 288, 136, 136, 0, 0, 0, 0, 0, 100, 100, 100, 151],
		0, 1, [], {"scale_mode": 3})
	stage.track_picture(slot, 0, "DLC_data/save_SD_start.png", "",
		[0, 1, 1, 1, 0, 288, 136, 136, 0, 0, 0, 0, 0, 100, 100, 100, 151],
		0, 0, [], {"scale_mode": 3})
	var tracked_state: Dictionary = stage._states.get(slot, {}).get("current", {})
	check(int(tracked_state.get("scale", -1)) == 57 and int(tracked_state.get("scale_y", -1)) == 57,
		"track_picture rebases save_SD swap to 57,57 (got %s,%s)" % [
			str(tracked_state.get("scale", -1)), str(tracked_state.get("scale_y", -1))])

	# Guards: same-size swap keeps 57,57; fresh slot and save_SD->save_SD preserve explicit scale.
	stage.clear_pictures()
	stage.draw_picture(12074, 0, "SystemFile/charicon.png", "",
		[0, 1, 1, 1, 255, 288, 251, 57, 0, 0, 0, 0, 0, 100, 100, 100, 57],
		0, 1, [], {"scale_mode": 3})
	stage.draw_picture(12074, 0, "DLC_data/save_SD_start.png", "",
		[0, 1, 1, 1, 255, 288, 251, 57, 0, 0, 0, 0, 0, 100, 100, 100, 57],
		0, 0, [], {"scale_mode": 3})
	var same_size_state: Dictionary = stage._states.get(12074, {}).get("current", {})
	check(int(same_size_state.get("scale", -1)) == 57 and int(same_size_state.get("scale_y", -1)) == 57,
		"200x200 charicon -> save_SD swap preserves 57,57")

	stage.draw_picture(12114, 0, "DLC_data/save_SD_start.png", "",
		[0, 1, 1, 1, 255, 288, 481, 120, 0, 0, 0, 0, 0, 100, 100, 100, 120],
		0, 0, [], {"scale_mode": 3})
	var direct_state: Dictionary = stage._states.get(12114, {}).get("current", {})
	check(int(direct_state.get("scale", -1)) == 120 and int(direct_state.get("scale_y", -1)) == 120,
		"direct save_SD draw onto empty slot preserves explicit 120,120 scale")
	stage.draw_picture(12114, 0, "DLC_data/save_SD_start.png", "",
		[0, 1, 1, 1, 255, 288, 481, 120, 0, 0, 0, 0, 0, 100, 100, 100, 120],
		0, 0, [], {"scale_mode": 3})
	var sd_to_sd_state: Dictionary = stage._states.get(12114, {}).get("current", {})
	check(int(sd_to_sd_state.get("scale", -1)) == 120 and int(sd_to_sd_state.get("scale_y", -1)) == 120,
		"save_SD -> save_SD redraw preserves explicit 120,120 scale")


func _test_save1_autosave_label_offset(stage: PictureStage) -> void:
	# Only the exact retail save1 origin (48,86) aligns to the save2..save4 inset (70,105).
	stage.clear_pictures()
	var caller_args := [0, 1, 1, 1, 255, 48, 86, 100, 0]
	stage.draw_picture(12051, 0, "", "\\E\\f[22]save1自动存档", caller_args, 0, 2)
	check(caller_args[5] == 48 and caller_args[6] == 86,
		"save1 autosave nudge must not mutate caller args array in place")
	check(int(stage.picture_state(12051, 0)) == 70 and int(stage.picture_state(12051, 1)) == 105,
		"save1自动存档 exact origin aligns to (70,105) (got %s,%s)" % [
			str(stage.picture_state(12051, 0)), str(stage.picture_state(12051, 1))])

	# Same-slot reuse and full-rebuild redraws must keep (70,105).
	stage.draw_picture(12051, 0, "", "\\E\\f[22]save1自动存档", caller_args, 0, 2)
	check(int(stage.picture_state(12051, 0)) == 70 and int(stage.picture_state(12051, 1)) == 105,
		"reusing save1自动存档 slot must not double-apply the inset")
	stage.draw_picture(12051, 0, "", "\\E\\f[18]save1自动存档", caller_args, 0, 2)
	check(int(stage.picture_state(12051, 0)) == 70 and int(stage.picture_state(12051, 1)) == 105,
		"rebuilding save1自动存档 slot must not double-apply the inset")

	# Snapshot round-trip must also preserve (70,105) without stacking.
	var snap := stage.picture_snapshots()
	stage.restore_pictures(snap)
	check(int(stage.picture_state(12051, 0)) == 70 and int(stage.picture_state(12051, 1)) == 105,
		"restore_pictures must preserve save1自动存档 at (70,105) without double offset")

	# Headless track_picture matches draw_picture alignment.
	stage.track_picture(12052, 0, "", "\\f[20]save1自动存档", caller_args, 0, 2)
	check(int(stage.picture_state(12052, 0)) == 70 and int(stage.picture_state(12052, 1)) == 105,
		"track_picture must apply the same (70,105) alignment for save1自动存档")

	# Relative Move must not bypass the alignment; zero base makes the expected target absolute.
	stage.clear_pictures()
	var zero_args := [0, 1, 1, 1, 255, 0, 0, 100, 0]
	stage.draw_picture(12052, 0, "", "\\f[20]save1自动存档", zero_args, 0, 2)
	stage.draw_picture(12052, 1, "", "", caller_args, 0, 2, [], {"relative": true})
	check(int(stage.picture_state(12052, 0)) == 70 and int(stage.picture_state(12052, 1)) == 105,
		"relative Move must align save1自动存档 before applying the zero-based offset")

	# Non-save1 save slots and out-of-range HUD slots stay untouched.
	stage.draw_picture(12071, 0, "", "\\E\\f[20]save2 05/01 12:00", caller_args, 0, 2)
	check(int(stage.picture_state(12071, 0)) == 48 and int(stage.picture_state(12071, 1)) == 86,
		"save2 label inside 12000..12599 must stay at original (48, 86)")
	stage.draw_picture(6100, 0, "", "\\f[20]save1自动存档", caller_args, 0, 2)
	stage.draw_picture(12600, 0, "", "\\f[20]save1自动存档", caller_args, 0, 2)
	check(int(stage.picture_state(6100, 0)) == 48 and int(stage.picture_state(6100, 1)) == 86,
		"slot below 12000 must stay at (48, 86)")
	check(int(stage.picture_state(12600, 0)) == 48 and int(stage.picture_state(12600, 1)) == 86,
		"slot above 12599 must stay at (48, 86)")

	# Save hover preview card (#12502) shifts exact retail origin (855,430) down to (855,474) idempotently.
	stage.clear_pictures()
	var preview_args := [0, 1, 1, 1, 255, 855, 430, 25, 0]
	stage.draw_picture(12502, 0, "SystemFile/WindowBase.png", "", preview_args, 1, 0)
	check(preview_args[5] == 855 and preview_args[6] == 430,
		"save preview card shift must not mutate caller args array")
	check(int(stage.picture_state(12502, 0)) == 855 and int(stage.picture_state(12502, 1)) == 474,
		"save preview card #12502 must shift (855,430) to (855,474) (got %s,%s)" % [
			str(stage.picture_state(12502, 0)), str(stage.picture_state(12502, 1))])
	var prev_snap := stage.picture_snapshots()
	stage.restore_pictures(prev_snap)
	check(int(stage.picture_state(12502, 0)) == 855 and int(stage.picture_state(12502, 1)) == 474,
		"restore_pictures must preserve #12502 at (855,474) without double-shifting")
	stage.clear_pictures()
	stage.track_picture(12502, 0, "SystemFile/WindowBase.png", "", preview_args, 1, 1)
	check(int(stage.picture_state(12502, 0)) == 855 and int(stage.picture_state(12502, 1)) == 474,
		"track_picture must apply the same (855,474) shift for #12502")
	stage.draw_picture(12503, 0, "SystemFile/WindowBase.png", "", preview_args, 1, 0)
	check(int(stage.picture_state(12503, 0)) == 855 and int(stage.picture_state(12503, 1)) == 430,
		"non-12502 slots must stay at original (855,430)")


func _test_background_hidden_texture_trim_and_defer_batching(stage: PictureStage) -> void:
	stage.clear_pictures()
	# Visible slot 2100, opacity-0 slot 2101, and opacity-0 split-atlas slot 2102.
	var vis_node := stage.draw_picture(2100, 0, "SystemFile/WindowBase.png", "",
		[0, 1, 1, 1, 255, 100, 100, 100, 0], 0, 0)
	var hid_node := stage.draw_picture(2101, 0, "SystemFile/WindowBase.png", "",
		[0, 1, 1, 1, 0, 200, 100, 100, 0], 0, 0)
	var atlas_node := stage.draw_picture(2102, 0, "SystemFile/WindowBase.png", "",
		[0, 2, 1, 1, 0, 300, 100, 100, 0], 0, 0)
	var trimmed := stage.trim_hidden_textures_for_background()
	check(trimmed == 2 and stage.trimmed_texture_count() == 2,
		"trim_hidden_textures_for_background drops exactly the 2 hidden raster slots (got %d)" % trimmed)
	var vis_rect := vis_node.get_meta("texture_rect") as TextureRect
	var hid_rect := hid_node.get_meta("texture_rect") as TextureRect
	var atlas_rect := atlas_node.get_meta("texture_rect") as TextureRect
	var pat_atlas := atlas_node.get_meta("pattern_atlas") as AtlasTexture
	check(vis_rect != null and vis_rect.texture != null,
		"visible slot keeps its texture across background trim")
	check(hid_rect != null and hid_rect.texture == null,
		"hidden opacity=0 slot releases TextureRect.texture on background trim")
	check(atlas_rect != null and atlas_rect.texture == null and pat_atlas != null and pat_atlas.atlas == null,
		"hidden split-atlas slot releases both TextureRect.texture and AtlasTexture.atlas")
	check(stage._cmds.has(2101) and stage._cmds.has(2102),
		"background texture trim preserves _cmds state dictionaries")

	# Moving slot 2102 to opacity=255 lazily restores its AtlasTexture without crashing _apply_pattern_cell.
	stage.draw_picture(2102, 1, "", "", [0, 1, 1, 1, 255, 320, 120, 100, 0], 0, 0)
	check(atlas_rect.texture != null and pat_atlas.atlas != null and stage.trimmed_texture_count() == 1,
		"making trimmed split-atlas slot visible lazily restores atlas and texture")
	var restored := stage.restore_trimmed_textures()
	check(restored == 1 and hid_rect.texture != null and stage.trimmed_texture_count() == 0,
		"restore_trimmed_textures reloads remaining hidden slots on foreground resume")
	var fading := stage.draw_picture(2103, 0, "SystemFile/WindowBase.png", "", [5, 1, 1, 1, 255, 120, 100, 100, 0])
	var hidden_hit := stage.picture_rect(2101)
	var before_trim := stage.picture_snapshots()
	check(stage.trim_for_stable_bedroom() == 1 and hid_rect.texture == null, "stable trim releases zero-alpha textures")
	check((fading.get_meta("texture_rect") as TextureRect).texture != null and vis_rect.texture != null,
		"stable trim leaves visible and fading textures intact")
	check(stage.picture_snapshots() == before_trim and stage.picture_rect(2101) == hidden_hit,
		"stable trim preserves logical slots, snapshots and hit boxes")
	stage.draw_picture(2101, 1, "", "", [2, 1, 1, 1, 255, 200, 100, 100, 0])
	check(hid_rect.texture == null, "trimmed slot remains deferred at the start of a fade")
	stage.tick()
	check(hid_rect.texture != null and stage.trimmed_texture_count() == 0, "first visible fade tick recovers the texture")

	# Nested set_defer_render batches same-frame updates & band sorting while queries stay current.
	stage.clear_pictures()
	stage.set_defer_render(true)
	stage.set_defer_render(true)
	stage.draw_picture(2205, 0, "SystemFile/WindowBase.png", "", [0, 1, 1, 1, 255, 100, 100, 100, 0], 0, 0)
	stage.draw_picture(2201, 0, "SystemFile/WindowBase.png", "", [0, 1, 1, 1, 255, 120, 120, 100, 0], 0, 0)
	stage.draw_picture(2205, 1, "", "", [0, 1, 1, 1, 180, 444, 222, 150, 0], 0, 0)
	check(stage.is_deferring_render(), "nested set_defer_render stays active")
	check(stage.picture_state(2205, 0) == 444 and stage.picture_state(2205, 1) == 222,
		"mid-frame picture_state reflects latest merged pose before flush_renders")
	check(stage.is_picture_visible(2205) and stage.picture_rect(2205).size.x > 0.0,
		"mid-frame is_picture_visible and picture_rect stay accurate during deferred render")
	stage.set_defer_render(false)
	check(stage.is_deferring_render(), "inner set_defer_render(false) keeps outer defer active")
	stage.set_defer_render(false)
	check(not stage.is_deferring_render(), "outer set_defer_render(false) flushes and clears defer")
	var band := stage.layer(PictureStage.LAYER_SCENE_PICTURE)
	var first_pic: Node = band.get_child(0)
	var second_pic: Node = band.get_child(1)
	check(PictureStage.picture_number(first_pic) == 2201 and PictureStage.picture_number(second_pic) == 2205,
		"deferred band sort orders Pic2201 before Pic2205 on flush_renders")
	var node_2205: Control = stage._pictures[2205]
	check(is_equal_approx(node_2205.position.x, 444.0) and is_equal_approx(node_2205.position.y, 222.0),
		"flushed node position matches final coalesced Move pose")
	stage.clear_pictures()


func _test_picture_dump_redaction() -> void:
	var ext_assets := ExternalPathAssetDB.new()
	ext_assets.root_dir = "C:/SafeAssetsRoot/data"
	var ext_stage := PictureStage.new(ext_assets)
	add_child(ext_stage)
	ext_stage.draw_picture(1501, 0, "Picture/hero.png", "", [0, 1, 1, 1, 255, 100, 100, 100, 0], 0, 0)
	var dump_abs := ProjectSettings.globalize_path("user://picture_dump.txt")
	var had_dump := FileAccess.file_exists(dump_abs)
	var prev_dump := FileAccess.get_file_as_string(dump_abs) if had_dump else ""
	var dump_text := ext_stage.dump_pictures(true)
	var file_text := FileAccess.get_file_as_string(dump_abs)
	check(not dump_text.contains("AuditSecretUser") and dump_text.contains("<USER_DIR>"),
		"PictureStage.dump_pictures must redact host user path outside root_dir")
	check(not file_text.contains("AuditSecretUser") and file_text.contains("<USER_DIR>"),
		"user://picture_dump.txt must redact host user path outside root_dir")
	if had_dump:
		var restore_f := FileAccess.open(dump_abs, FileAccess.WRITE)
		if restore_f != null:
			restore_f.store_string(prev_dump)
			restore_f.close()
	elif FileAccess.file_exists(dump_abs):
		DirAccess.remove_absolute(dump_abs)
	remove_child(ext_stage)
	ext_stage.free()


func _test_malformed_effect_arrays_guarded(stage: PictureStage) -> void:
	var fx := PictureEffects.new()
	var short_state := {
		"tone": [80],
		"color_corr": [10],
		"shift": [5],
		"zero_tone_hidden": true,
		"effects": [{"kind": 5, "duration": 4, "age": 2, "target": [20]}],
		"shake": {"period": 2, "elapsed": 0, "offset": [3]},
	}
	var col := fx.tone_color(short_state)
	check(col.r >= 0.0 and col.g >= 0.0 and col.b >= 0.0, "tone_color handles short tone/corr/target arrays safely")
	PictureEffects.sync_zero_tone_visibility({"zero_tone_hidden": true, "color_corr": "bad", "effects": []})
	var off := PictureEffects.effect_offset(short_state)
	check(is_equal_approx(off.x, 8.0) and is_equal_approx(off.y, 0.0), "effect_offset guards short shift and shake offset arrays")
	var bg := PictureEffects.breath_growth({"amp": [12], "period": 4, "rest": 0, "elapsed": 2})
	check(bg.x > 0.0 and is_equal_approx(bg.y, 0.0), "breath_growth guards short amp array")
	stage.clear_pictures()
	stage.restore_pictures([
		{
			"number": 1601,
			"file": "",
			"text": "guard",
			"args": [0, 1, 1, 1, 255, 100, 100, 100, 0],
			"anchor": 0,
			"kind": 2,
			"effects_290": {"color_corr": [10, 20], "shift": [5]},
		}
	])
	check(stage._states.has(1601) and stage._states[1601].get("color_corr", []) == [0, 0, 0] and stage._states[1601].get("shift", []) == [0, 0],
		"restore_pictures rejects undersized color_corr and shift arrays")
	stage.clear_pictures()

	_run_picture_delay_queue_tests()
	_test_noop_redraw_hit_cache_and_deferred_hidden_restore(stage)


func _test_noop_redraw_hit_cache_and_deferred_hidden_restore(stage: PictureStage) -> void:
	stage.clear_pictures()
	# Blank empty-file/empty-text slot produces zero size cleanly without placeholder fallback.
	var blank_node: Control = stage.draw_picture(100000, 0, "", "", [0, 1, 1, 1, 0, 0, 0, 100, 0], 0, 0)
	check(blank_node != null and blank_node.get_child_count() == 0 and stage.picture_rect(100000).size == Vector2.ZERO,
		"empty-file/empty-text slot renders transparently with zero size")

	# Identical static redraws short-circuit without re-running _render_picture_now.
	var prev_prof: bool = stage._profile_enabled
	stage._profile_enabled = true
	var args_static := [0, 1, 1, 1, 255, 120, 80, 100, 0]
	var first_node: Control = stage.draw_picture(1701, 0, "", "static hud", args_static, 0, 2)
	var renders_after_first: int = stage._profile_render_now_count
	var second_node: Control = stage.draw_picture(1701, 0, "", "static hud", args_static, 0, 2)
	check(second_node == first_node and stage._profile_render_now_count == renders_after_first,
		"identical static ShowPicture redraw short-circuits without dirtying CanvasItem")

	# _hit_rect cache returns exact geometry and invalidates on Move, Effect, and Erase.
	var rect_before: Rect2 = stage.picture_rect(1701)
	check(is_equal_approx(rect_before.position.x, 120.0) and is_equal_approx(rect_before.position.y, 80.0),
		"cached hit_rect reflects initial ShowPicture position")
	stage.draw_picture(1701, 1, "", "", [0, 1, 1, 1, 255, 240, 160, 100, 0], 0, 2)
	var rect_moved: Rect2 = stage.picture_rect(1701)
	check(is_equal_approx(rect_moved.position.x, 240.0) and is_equal_approx(rect_moved.position.y, 160.0),
		"hit_rect cache invalidates on Move")
	stage.effect(2, 0, [0, 0, 1701, 1701, 15, -10, 0])
	var rect_shifted: Rect2 = stage.picture_rect(1701)
	check(is_equal_approx(rect_shifted.position.x, 255.0) and is_equal_approx(rect_shifted.position.y, 150.0),
		"hit_rect cache invalidates on 290 shift effect")
	stage.draw_picture(1701, 2, "", "", [0])
	check(stage.picture_rect(1701) == Rect2(), "hit_rect cache invalidates on Erase")
	stage._profile_enabled = prev_prof

	# Restoring an uncached opacity=0 raster slot defers texture decode until opacity > 0.
	if stage.assets != null and stage.assets.has_texture_candidate("SystemFile/WindowBase.png"):
		stage.assets.invalidate("SystemFile/WindowBase.png")
		stage.restore_pictures([
			{
				"number": 1702,
				"file": "SystemFile/WindowBase.png",
				"text": "",
				"args": [0, 1, 1, 1, 0, 100, 100, 100, 0],
				"anchor": 0,
				"kind": 0,
			}
		])
		var hidden_misses := stage.assets.misses
		var hidden_vm := VmController.new()
		stage.begin_picture_state_snapshot(hidden_vm, Vector2(100, 100))
		check(stage.picture_rect(1702) == Rect2() and stage.picture_state(1702, 2) == 0
			and stage.picture_state(1702, 3) == 0 and stage._slot_trim._snapshot_pairs[1] == 1
			and stage.assets.misses == hidden_misses,
			"deferred opacity=0 raster geometry stays zero and snapshot-safe without pixel decode")
		hidden_vm.free()
		check(stage.trimmed_texture_count() == 1 and not stage.assets.has_cached("SystemFile/WindowBase.png", "texture"),
			"restore_pictures defers uncached opacity=0 raster texture decode")
		stage.draw_picture(1702, 1, "", "", [0, 1, 1, 1, 255, 100, 100, 100, 0], 0, 0)
		var restored_rect: Rect2 = stage.picture_rect(1702)
		check(stage.trimmed_texture_count() == 0 and restored_rect.size.x > 0.0 and restored_rect.size.y > 0.0,
			"deferred hidden restored picture loads real texture and base_size once opacity becomes non-zero")
	var save_probe_dir := ProjectSettings.globalize_path("user://picture_save_thumbnail_probe")
	_remove_dir_recursive(save_probe_dir)
	DirAccess.make_dir_recursive_absolute(save_probe_dir)
	var save_probe_db := AssetDB.new(save_probe_dir)
	save_probe_db.set_save_dir(save_probe_dir)
	var save_probe_stage := PictureStage.new(save_probe_db)
	add_child(save_probe_stage)
	var missing_preview := save_probe_stage.draw_picture(12502, 0, "../save/missing.jpg", "",
		[0, 1, 1, 1, 255, 855, 430, 25], 1, 0)
	check(missing_preview != null and missing_preview.has_meta("texture_rect")
		and missing_preview.size == Vector2.ZERO and save_probe_stage.picture_rect(12502).size == Vector2.ZERO,
		"normalized missing save preview keeps a raster holder and zero geometry")
	var replacement := Image.create(32, 16, false, Image.FORMAT_RGB8)
	replacement.fill(Color.GREEN)
	replacement.save_jpg(save_probe_dir.path_join("missing.jpg"))
	save_probe_db.invalidate_path("../save/missing.jpg")
	save_probe_db.prefetch_texture_async("../save/missing.jpg")
	save_probe_db.drain_prefetch_tasks()
	save_probe_db.commit_ready_prefetches(2)
	check(missing_preview.get_meta("texture_rect").texture != null
		and missing_preview.get_meta("texture_rect").texture == save_probe_db.texture("Save/missing.jpg")
		and save_probe_stage.picture_rect(12502).size == Vector2(8, 4),
		"thumbnail_changed refreshes a normalized missing save preview in place")
	save_probe_stage.free()
	_remove_dir_recursive(save_probe_dir)
	stage.clear_pictures()


func _run_picture_delay_queue_tests() -> void:
	var dq := PictureDelayQueue.new()
	check(dq.is_empty() and dq.size() == 0, "PictureDelayQueue starts empty")

	# delay_frames reads args[11] for Show/Move, args[1] for Erase, clamps negative to 0.
	var show_args: Array = [9, 0, 0, 0, 255, 0, 0, 100, 0, 0, 0, 4, 12]
	check(PictureDelayQueue.delay_frames(0, show_args) == 4, "delay_frames reads Show delay from args[11]")
	check(PictureDelayQueue.delay_frames(1, show_args) == 4, "delay_frames reads Move delay from args[11]")
	check(PictureDelayQueue.delay_frames(2, [9, 3, 0, 15]) == 3, "delay_frames reads Erase delay from args[1]")
	check(PictureDelayQueue.delay_frames(0, [9, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, -5]) == 0, "delay_frames clamps negative Show delay")
	check(PictureDelayQueue.delay_frames(2, [9, -2]) == 0, "delay_frames clamps negative Erase delay")
	check(PictureDelayQueue.delay_frames(0, []) == 0 and PictureDelayQueue.delay_frames(2, []) == 0, "delay_frames handles short args")
	check(PictureDelayQueue.delay_frames(3, show_args) == 0, "delay_frames returns 0 for DelayReset")

	# endpoint honours has_span flag and reads args[12] (Show/Move) or args[3] (Erase).
	check(PictureDelayQueue.endpoint(10, 0, show_args, {}) == 10, "endpoint ignores span when has_span is false")
	check(PictureDelayQueue.endpoint(10, 0, show_args, {"has_span": true}) == 12, "endpoint reads Show span from args[12]")
	check(PictureDelayQueue.endpoint(10, 2, [0, 0, 0, 15], {"has_span": true}) == 15, "endpoint reads Erase span from args[3]")
	check(PictureDelayQueue.endpoint(10, 2, [0, 0], {"has_span": true}) == 10, "endpoint falls back when Erase args short")

	# enqueue clones mutable containers, clears has_span, and assigns per-slot entries.
	var args_src: Array = [0, 0, 0, 0, 255, 10, 20, 100, 0, 0, 0, 0]
	var anim_src: Array = [1, 2]
	var flags_src: Dictionary = {"has_span": true, "tag": "orig"}
	var slots_a: Array[int] = [10, 11]
	dq.enqueue(slots_a, 0, "a.png", "", args_src, 0, 0, anim_src, flags_src, false, 0)
	var slots_b: Array[int] = [12]
	dq.enqueue(slots_b, 1, "b.png", "", args_src, 0, 0, anim_src, flags_src, true, 2)
	args_src[5] = 999
	anim_src.append(3)
	flags_src["tag"] = "mutated"
	check(not dq.is_empty() and dq.size() == 3, "enqueue stores one entry per slot")
	check(dq.entries[0]["args"][5] == 10 and dq.entries[0]["animate"].size() == 2, "enqueue isolates args and animate copies")
	check(dq.entries[0]["flags"].get("has_span", true) == false and dq.entries[0]["flags"].get("tag", "") == "orig",
		"enqueue clears has_span and isolates flags copy")

	# collect_slots_in_range deduplicates across seen and queued entries.
	var seen: Dictionary = {11: true}
	var collected: Array[int] = []
	dq.collect_slots_in_range(10, 12, seen, collected)
	check(collected == [10, 12], "collect_slots_in_range skips seen slots and preserves order")

	# reset_range cancels only the targeted slot range without touching neighbours.
	dq.reset_range(10, 10)
	check(dq.size() == 2, "reset_range cancels only slot 10")
	check(int(dq.entries[0]["number"]) == 11 and int(dq.entries[1]["number"]) == 12, "reset_range preserves neighbouring slots")

	# Ordering & stepping: delay=0 fires on 1st pop_due, delay=2 fires on 3rd pop_due.
	var slots_c: Array[int] = [20]
	dq.enqueue(slots_c, 2, "", "late", [], 0, 0, [], {}, false, 0)
	var tick1: Array = dq.pop_due()
	check(tick1.size() == 2 and int(tick1[0]["number"]) == 11 and int(tick1[1]["number"]) == 20,
		"pop_due fires delay=0 entries on first tick in FIFO order")
	var tick2: Array = dq.pop_due()
	check(tick2.is_empty() and dq.size() == 1, "delay=2 entry waits during second tick")
	var tick3: Array = dq.pop_due()
	check(tick3.size() == 1 and int(tick3[0]["number"]) == 12 and bool(tick3[0]["track"]) == true,
		"delay=2 entry fires on third tick preserving track mode")
	check(dq.is_empty(), "queue is empty after all entries fire")

	# clear discards pending entries.
	var slots_d: Array[int] = [30, 31]
	dq.enqueue(slots_d, 0, "c.png", "", [], 0, 0, [], {}, false, 5)
	dq.clear()
	check(dq.is_empty() and dq.size() == 0 and dq.pop_due().is_empty(), "clear removes all pending entries")
	var stage := PictureStage.new()
	stage.draw_picture(2200, 0, "", "delayed", [0, 1, 1, 1, 255, 0, 0, 100, 0, 0, 0, 3], 0, 2)
	check(stage._delay_queue.size() == 1, "PictureStage stores delayed picture commands")
	stage.clear_delayed_pictures()
	check(stage._delay_queue.is_empty(), "clear_delayed_pictures removes every queued command")
	stage.free()


func _remove_dir_recursive(path: String) -> void:
	if path.is_empty() or not DirAccess.dir_exists_absolute(path):
		return
	var dir := DirAccess.open(path)
	if dir == null:
		return
	dir.list_dir_begin()
	var item := dir.get_next()
	var entry_guard := 0
	while not item.is_empty() and entry_guard < 4096:
		entry_guard += 1
		if item != "." and item != "..":
			var child := path.path_join(item)
			if dir.current_is_dir():
				_remove_dir_recursive(child)
			else:
				DirAccess.remove_absolute(child)
		item = dir.get_next()
	dir.list_dir_end()
	DirAccess.remove_absolute(path)

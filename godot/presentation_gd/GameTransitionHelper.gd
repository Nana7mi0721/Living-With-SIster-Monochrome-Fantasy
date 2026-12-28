class_name GameTransitionHelper
extends RefCounted
## Full-screen 161/162 transition fade, frozen crossfade texture, load curtain,
## and viewport content-rect crop helper owned by GameRoot.

const MAX_TRANSITION_FREEZE_FRAMES := 180
const MAX_LOAD_CURTAIN_FRAMES := 30
const LOAD_CURTAIN_FADE_FRAMES := 1
const BASE_WINDOW_SIZE := Vector2i(1024, 576)

var transition_rect: ColorRect = null
var transition_freeze_rect: TextureRect = null
var transition_freeze_active := false
var transition_freeze_frames := 0
var vm_transition_probe_override: Object = null
var transition_mode := 0
var transition_frames := 0
var transition_elapsed := 0
var prev_transition_alpha := 0.0
var curr_transition_alpha := 0.0
var transition_finalize_pending := false
var load_curtain_rect: ColorRect = null
var load_curtain_active := false
var load_curtain_frames := 0
var load_curtain_fade_frames := 0


func setup_overlays(host: Node) -> void:
	transition_rect = ColorRect.new()
	# Above PictureStage (0..50), below front-end overlays (90+).
	transition_rect.z_index = 60
	transition_rect.color = Color(0, 0, 0, 0)
	transition_rect.mouse_filter = Control.MOUSE_FILTER_IGNORE
	transition_rect.set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
	transition_rect.visible = false
	host.add_child(transition_rect)

	transition_freeze_rect = TextureRect.new()
	transition_freeze_rect.z_index = 60
	transition_freeze_rect.expand_mode = TextureRect.EXPAND_IGNORE_SIZE
	transition_freeze_rect.stretch_mode = TextureRect.STRETCH_SCALE
	transition_freeze_rect.mouse_filter = Control.MOUSE_FILTER_IGNORE
	transition_freeze_rect.set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
	transition_freeze_rect.visible = false
	host.add_child(transition_freeze_rect)

	load_curtain_rect = ColorRect.new()
	load_curtain_rect.name = "LoadCurtain"
	load_curtain_rect.z_index = 61
	load_curtain_rect.color = Color(0, 0, 0, 1)
	load_curtain_rect.mouse_filter = Control.MOUSE_FILTER_IGNORE
	load_curtain_rect.set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
	load_curtain_rect.visible = false
	host.add_child(load_curtain_rect)


## Drop references to scene-owned overlay nodes and probe overrides on shutdown.
func clear_refs() -> void:
	transition_rect = null
	transition_freeze_rect = null
	load_curtain_rect = null
	vm_transition_probe_override = null


func is_active() -> bool:
	return transition_frames > 0 or transition_freeze_active or load_curtain_active or load_curtain_fade_frames > 0


func clear_transition_overlays() -> void:
	transition_frames = 0
	transition_elapsed = 0
	transition_mode = 0
	transition_finalize_pending = false
	transition_freeze_active = false
	transition_freeze_frames = 0
	prev_transition_alpha = 0.0
	curr_transition_alpha = 0.0
	if transition_rect != null:
		transition_rect.color.a = 0.0
		transition_rect.visible = false
	if transition_freeze_rect != null:
		transition_freeze_rect.modulate.a = 0.0
		transition_freeze_rect.visible = false
		transition_freeze_rect.texture = null


func is_load_curtain_visible() -> bool:
	return load_curtain_rect != null and load_curtain_rect.visible


func clear_load_curtain() -> void:
	load_curtain_active = false
	load_curtain_frames = 0
	load_curtain_fade_frames = 0
	if load_curtain_rect != null:
		load_curtain_rect.color.a = 0.0
		load_curtain_rect.visible = false


func maybe_arm_load_curtain(stage: PictureStage, vm: VmController) -> void:
	if load_curtain_rect == null or stage == null or vm == null:
		return
	if stage.has_visible_scene_picture():
		return
	if vm.GetVar(302) != 2:
		return
	load_curtain_active = true
	load_curtain_frames = 0
	load_curtain_fade_frames = 0
	load_curtain_rect.color = Color(0, 0, 0, 1.0)
	load_curtain_rect.visible = true


func tick_load_curtain(stage: PictureStage, is_headless: bool) -> void:
	if load_curtain_active:
		load_curtain_frames += 1
		var scene_ready := stage != null and stage.has_visible_scene_picture()
		if scene_ready or load_curtain_frames >= MAX_LOAD_CURTAIN_FRAMES:
			load_curtain_active = false
			if load_curtain_rect == null or is_headless or LOAD_CURTAIN_FADE_FRAMES <= 0:
				clear_load_curtain()
			else:
				load_curtain_fade_frames = LOAD_CURTAIN_FADE_FRAMES
		return
	if load_curtain_fade_frames > 0:
		load_curtain_fade_frames -= 1
		if load_curtain_fade_frames <= 0:
			clear_load_curtain()
		elif load_curtain_rect != null:
			load_curtain_rect.color.a = float(load_curtain_fade_frames) / float(LOAD_CURTAIN_FADE_FRAMES)


func handle_transition(
		kind: int,
		flags: int,
		vm: VmController,
		grab_viewport_cb: Callable,
		status_cb: Callable
	) -> void:
	var phase_mode: int = vm.TransitionPhase if vm != null else 0
	if phase_mode == 0:
		status_cb.call("transition kind=%d flags=%d (phase 0 no-op)" % [kind, flags])
		return
	if phase_mode == 1:
		# 161 PrepareTransition: freeze current scene so 162 can crossfade without dipping to black.
		clear_transition_overlays()
		var img: Image = grab_viewport_cb.call() if grab_viewport_cb.is_valid() else null
		if img != null and img.get_width() > 0 and img.get_height() > 0 and transition_freeze_rect != null:
			transition_freeze_rect.texture = ImageTexture.create_from_image(img)
			transition_freeze_rect.modulate = Color.WHITE
			transition_freeze_rect.visible = true
			transition_freeze_active = true
		status_cb.call("transition prepare kind=%d flags=%d" % [kind, flags])
		return
	if kind < 0:
		clear_transition_overlays()
		status_cb.call("transition kind=%d flags=%d (hard cut)" % [kind, flags])
		return
	transition_frames = maxi(1, flags & 0xFF)
	transition_elapsed = 0
	transition_finalize_pending = false
	if phase_mode == 2:
		transition_mode = 1
		prev_transition_alpha = 1.0
		curr_transition_alpha = 1.0
		if transition_freeze_active and transition_freeze_rect != null and transition_freeze_rect.texture != null:
			transition_freeze_rect.visible = true
			transition_freeze_rect.modulate.a = 1.0
			if transition_rect != null:
				transition_rect.visible = false
		elif transition_rect != null:
			transition_rect.visible = true
			transition_rect.color.a = 1.0
	else:
		transition_freeze_active = false
		if transition_freeze_rect != null:
			transition_freeze_rect.visible = false
			transition_freeze_rect.texture = null
		transition_mode = 0
		prev_transition_alpha = 0.0
		curr_transition_alpha = 0.0
		if transition_rect != null:
			transition_rect.visible = true
			transition_rect.color.a = 0.0
	status_cb.call("transition kind=%d flags=%d (fade %d frames)" % [kind, flags, transition_frames])


func apply_transition_interpolation(alpha: float) -> void:
	if transition_frames <= 0 and not transition_finalize_pending:
		return
	var interp_alpha := lerpf(prev_transition_alpha, curr_transition_alpha, clampf(alpha, 0.0, 1.0))
	apply_transition_overlay_alpha(interp_alpha)


func apply_transition_overlay_alpha(alpha: float) -> void:
	if transition_mode == 1:
		if transition_freeze_active and transition_freeze_rect != null:
			transition_freeze_rect.modulate.a = alpha
		elif transition_rect != null:
			transition_rect.color.a = alpha
	elif transition_rect != null:
		transition_rect.color.a = alpha


## Mode 0: black triangle wave 0 -> 1 -> 0; Mode 1: crossfade/fadeout 1 -> 0.
func tick_transition(vm: VmController) -> void:
	if transition_frames <= 0:
		if transition_finalize_pending:
			# The final sub-frame segment already reached the target alpha, so the
			# overlays can go without leaving a half-faded frame behind.
			clear_transition_overlays()
		if transition_freeze_active:
			transition_freeze_frames += 1
			var vm_probe: Object = vm_transition_probe_override if vm_transition_probe_override != null else vm
			var idle := vm_probe == null or not bool(vm_probe.call("IsRunning"))
			if not idle and vm_probe.has_method("IsForegroundBusy") and not bool(vm_probe.call("IsForegroundBusy")):
				idle = true
			if idle or transition_freeze_frames >= MAX_TRANSITION_FREEZE_FRAMES:
				clear_transition_overlays()
		return
	prev_transition_alpha = curr_transition_alpha
	transition_elapsed += 1
	if transition_elapsed >= transition_frames:
		# Land on the target alpha and keep the overlay alive for the last
		# sub-frame segment; clearing it right here would drop the overlay in a
		# single frame on high-refresh displays.
		curr_transition_alpha = transition_target_alpha()
		apply_transition_overlay_alpha(curr_transition_alpha)
		transition_frames = 0
		transition_elapsed = 0
		transition_finalize_pending = true
		return
	var t := clampf(float(transition_elapsed) / float(transition_frames), 0.0, 1.0)
	if transition_mode == 1:
		var alpha := 1.0 - t
		curr_transition_alpha = alpha
		apply_transition_overlay_alpha(alpha)
	else:
		var tri := 1.0 - absf(2.0 * t - 1.0)
		curr_transition_alpha = tri
		apply_transition_overlay_alpha(tri)


## Opacity the transition converges to once every frame of the fade has elapsed.
func transition_target_alpha() -> float:
	var t := 1.0
	if transition_mode == 1:
		return 1.0 - t
	return 1.0 - absf(2.0 * t - 1.0)


static func crop_image_to_content_rect(
		image: Image,
		vp_transform: Transform2D = Transform2D(),
		design_size: Vector2i = BASE_WINDOW_SIZE
	) -> Image:
	if image == null or image.is_empty():
		return image
	var img_w := image.get_width()
	var img_h := image.get_height()
	if img_w <= 0 or img_h <= 0:
		return image
	var content_rect := Rect2i()
	if vp_transform != Transform2D() and design_size.x > 0 and design_size.y > 0:
		var p0 := vp_transform * Vector2.ZERO
		var p1 := vp_transform * Vector2(design_size)
		# Godot adds the screen margins after capturing the render target.
		if image.get_size() == design_size or (p1 - p0).is_equal_approx(Vector2(image.get_size())):
			return image
		var rx := clampi(int(round(minf(p0.x, p1.x))), 0, img_w)
		var ry := clampi(int(round(minf(p0.y, p1.y))), 0, img_h)
		var rx2 := clampi(int(round(maxf(p0.x, p1.x))), 0, img_w)
		var ry2 := clampi(int(round(maxf(p0.y, p1.y))), 0, img_h)
		if rx2 > rx and ry2 > ry:
			content_rect = Rect2i(rx, ry, rx2 - rx, ry2 - ry)
	if content_rect.size.x <= 0 or content_rect.size.y <= 0:
		var scale := minf(float(img_w) / float(design_size.x), float(img_h) / float(design_size.y))
		var cw := clampi(int(round(float(design_size.x) * scale)), 1, img_w)
		var ch := clampi(int(round(float(design_size.y) * scale)), 1, img_h)
		content_rect = Rect2i((img_w - cw) / 2, (img_h - ch) / 2, cw, ch)
	if content_rect.position == Vector2i.ZERO and content_rect.size == Vector2i(img_w, img_h):
		return image
	return image.get_region(content_rect)

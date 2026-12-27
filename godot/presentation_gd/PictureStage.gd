class_name PictureStage
extends Control
## Nine-band render stack plus screen tint: Map 0 < ScenePicture 10 < SceneText 11
## < ScreenTint 12 < MessageFrame 20 < MessageText 25 < Nameplate 30 < ChoicePanel 40
## < ChoiceText 41 < Cursor 50. HUD/system pictures use z 13 to stay above screen tint.
## Pictures are keyed by WOLF slot: Draw replaces, Move updates, Erase frees;
## action 3 resets delayed actions without touching the visible slot.

const _WolfConst := preload("res://presentation_gd/WolfConst.gd")
const _PictureShapes := preload("res://presentation_gd/PictureShapes.gd")
const _PictureEffects := preload("res://presentation_gd/PictureEffects.gd")
const _PictureTextLayout := preload("res://presentation_gd/PictureTextLayout.gd")
const _PictureDelayQueue := preload("res://presentation_gd/PictureDelayQueue.gd")
const _TextTokenizer := preload("res://presentation_gd/TextTokenizer.gd")
const _CrashFlightRecorder := preload("res://presentation_gd/CrashFlightRecorder.gd")

const LAYER_MAP := 0
const LAYER_SCENE_PICTURE := 10
const LAYER_SCENE_TEXT := 11
const LAYER_SCREEN_TINT := 12
const LAYER_MESSAGE_FRAME := 20
const LAYER_MESSAGE_TEXT := 25
const LAYER_NAMEPLATE := 30
const LAYER_CHOICE_PANEL := 40
const LAYER_CHOICE_TEXT := 41
const LAYER_CURSOR := 50
const SCREEN_TINT_UI_PICTURE_Z := 3
const HUD_TOP_SLOT_MIN := 6000

const BAND_ORDER: Array[int] = [
	LAYER_MAP,
	LAYER_SCENE_PICTURE,
	LAYER_SCENE_TEXT,
	LAYER_MESSAGE_FRAME,
	LAYER_MESSAGE_TEXT,
	LAYER_NAMEPLATE,
	LAYER_CHOICE_PANEL,
	LAYER_CHOICE_TEXT,
	LAYER_CURSOR,
]

const SCREEN_SIZE := Vector2(1024, 576)
const UNCHANGED := -1000000
const FADE_MAX := 600
const SAVE_ARROW_SLOTS: Array[int] = [12004, 12005]
const SAVE_ARROW_FILES: Array[String] = ["<TRI-LEFT>", "<TRI-RIGHT>"]

var assets: AssetDB
var layers: Dictionary = {}
var _screen_tint_overlay: ColorRect
var _text_layout := _PictureTextLayout.new()
var _delay_queue := _PictureDelayQueue.new()
var _pending_pictures: Array:
	get:
		return _delay_queue.entries

var _pictures: Dictionary = {}     # number -> Control
var _cmds: Dictionary = {}         # number -> draw command snapshot
var _base_sizes: Dictionary = {}   # number -> unscaled hit-box source size
var _states: Dictionary = {}       # number -> animation/effect state (fade, slide, 290)
var _animating_slots: Dictionary = {}        # number -> true while _state_animating is true
var _animating_scratch: Array[int] = []       # reusable copy of the animating slot set
var _visible_system_ui_slots: Dictionary = {} # 12000..12599 slot -> true when rect.size.x > 0
var _polled_hit_slots: Dictionary = {}
var _last_polled_hit_slots: Dictionary = {}
var _hit_match_this_frame := false
var _last_frame_hit_match := false
var _save_arrow_hover_slot := 0
var _defer_band_sort := false
var _dirty_band_sort := false
var _defer_render := false
var _defer_render_depth := 0
var _restoring_snapshot := false
var _dirty_render_slots: Dictionary = {}
var _hit_rect_cache: Dictionary = {}         # number -> cached Rect2 (invalidated on slot mutation)
var _trimmed_texture_slots: Dictionary = {}  # number -> resolved_file
var _cg_ui_hidden := false
var _system_ui_capture_hidden := false
var _visual_interp_enabled := false
var _visual_step_prepared := false
var _prev_visual: Dictionary = {}            # number -> visual snapshot dict
var _curr_visual: Dictionary = {}            # number -> visual snapshot dict
var _interp_slots: Dictionary = {}           # number -> true while prev != curr
var _snap_visual_slots: Dictionary = {}      # number -> true when next render must snap
var _prev_screen_tint := Color(1, 1, 1)
var _curr_screen_tint := Color(1, 1, 1)
var _screen_tint_interp_active := false
var _render_alpha := 1.0
var _shapes := _PictureShapes.new()
var _effects := _PictureEffects.new()


func _init(p_assets: AssetDB = null) -> void:
	assets = p_assets


func _ready() -> void:
	if layers.is_empty():
		_build_layers()


func _build_layers() -> void:
	if not layers.is_empty():
		return
	mouse_filter = Control.MOUSE_FILTER_IGNORE
	set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
	for band in BAND_ORDER:
		var control := Control.new()
		control.name = "Band%d" % band
		control.z_index = band
		control.z_as_relative = false
		control.mouse_filter = Control.MOUSE_FILTER_IGNORE
		control.set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
		if _cg_ui_hidden and band >= LAYER_MESSAGE_FRAME:
			control.visible = false
		add_child(control)
		layers[band] = control
	_screen_tint_overlay = ColorRect.new()
	_screen_tint_overlay.name = "ScreenTint"
	_screen_tint_overlay.z_index = LAYER_SCREEN_TINT
	_screen_tint_overlay.z_as_relative = false
	_screen_tint_overlay.mouse_filter = Control.MOUSE_FILTER_IGNORE
	_screen_tint_overlay.set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
	_screen_tint_overlay.color = Color.WHITE
	_screen_tint_overlay.visible = false
	var material := CanvasItemMaterial.new()
	material.blend_mode = CanvasItemMaterial.BLEND_MODE_MUL
	_screen_tint_overlay.material = material
	add_child(_screen_tint_overlay)


func layer(z_index: int) -> Control:
	if layers.is_empty():
		_build_layers()
	return layers.get(z_index)


func band_order() -> Array:
	return BAND_ORDER.duplicate()


func screen_tint_overlay() -> ColorRect:
	if _screen_tint_overlay == null:
		_build_layers()
	return _screen_tint_overlay


func cg_ui_hidden() -> bool:
	return _cg_ui_hidden


## Visual-only CG hide: toggle Control.visible without mutating _states or _cmds.
func set_cg_ui_hidden(hidden: bool) -> void:
	if _cg_ui_hidden == hidden:
		return
	_cg_ui_hidden = hidden
	for band in [
		LAYER_MESSAGE_FRAME,
		LAYER_MESSAGE_TEXT,
		LAYER_NAMEPLATE,
		LAYER_CHOICE_PANEL,
		LAYER_CHOICE_TEXT,
		LAYER_CURSOR,
	]:
		var ctrl: Control = layers.get(band, null)
		if ctrl != null and is_instance_valid(ctrl):
			ctrl.visible = not hidden
	for slot_key in _pictures.keys():
		var num := int(slot_key)
		if _is_screen_tint_ui(num):
			_render_picture_now(num)


## Visual-only temporary hide for slots 12000..12599 during on-demand save thumbnail capture.
func set_system_ui_capture_hidden(hidden: bool) -> void:
	if _system_ui_capture_hidden == hidden:
		return
	_system_ui_capture_hidden = hidden
	for slot_key in _pictures.keys():
		var num := int(slot_key)
		if num >= 12000 and num <= 12599:
			if hidden:
				var node: Control = _pictures[slot_key]
				if node != null and is_instance_valid(node):
					node.visible = false
			else:
				_render_picture_now(num)


func is_visual_interpolation_enabled() -> bool:
	return _visual_interp_enabled


func set_visual_interpolation_enabled(enabled: bool) -> void:
	if _visual_interp_enabled == enabled:
		return
	_visual_interp_enabled = enabled
	_visual_step_prepared = false
	_render_alpha = 1.0
	if not enabled:
		for raw_slot in _interp_slots.keys():
			var slot := int(raw_slot)
			var curr: Variant = _curr_visual.get(slot, null)
			if curr is Dictionary:
				_apply_visual_snapshot(slot, curr as Dictionary)
		if _screen_tint_interp_active:
			_apply_screen_tint_visual(_curr_screen_tint)
		_prev_visual.clear()
		_curr_visual.clear()
		_interp_slots.clear()
		_snap_visual_slots.clear()
		_screen_tint_interp_active = false
		return
	_prev_visual.clear()
	_curr_visual.clear()
	_interp_slots.clear()
	_snap_visual_slots.clear()
	for raw_slot in _pictures.keys():
		var slot := int(raw_slot)
		var node: Control = _pictures[raw_slot]
		if node == null or not is_instance_valid(node) or not node.visible:
			continue
		var snap := _capture_node_visual(node)
		_prev_visual[slot] = snap
		_curr_visual[slot] = snap
	_prev_screen_tint = screen_tint
	_curr_screen_tint = screen_tint
	_screen_tint_interp_active = false


func begin_visual_step() -> void:
	if not _visual_interp_enabled:
		return
	_visual_step_prepared = true
	if not _interp_slots.is_empty():
		for raw_slot in _interp_slots.keys():
			var slot := int(raw_slot)
			var curr: Variant = _curr_visual.get(slot, null)
			if curr is Dictionary:
				_prev_visual[slot] = curr
				_apply_visual_snapshot(slot, curr as Dictionary)
		_interp_slots.clear()
	if _screen_tint_interp_active:
		_prev_screen_tint = _curr_screen_tint
		_apply_screen_tint_visual(_curr_screen_tint)
		_screen_tint_interp_active = false


func apply_visual_interpolation(alpha: float) -> void:
	if not _visual_interp_enabled:
		return
	var a := clampf(alpha, 0.0, 1.0)
	_render_alpha = a
	for raw_slot in _interp_slots:
		var slot := int(raw_slot)
		var node: Control = _pictures.get(slot, null)
		if node == null or not is_instance_valid(node) or not node.visible:
			continue
		var p: Dictionary = _prev_visual.get(slot, {})
		var c: Dictionary = _curr_visual.get(slot, {})
		if p.is_empty() or c.is_empty():
			continue
		var sz: Vector2 = (p["size"] as Vector2).lerp(c["size"] as Vector2, a)
		node.size = sz
		node.position = (p["pos"] as Vector2).lerp(c["pos"] as Vector2, a)
		node.pivot_offset = sz * 0.5
		var p_scale: Vector2 = p["scale"]
		var c_scale: Vector2 = c["scale"]
		var sx := c_scale.x if (p_scale.x * c_scale.x < 0.0) else lerpf(p_scale.x, c_scale.x, a)
		var sy := c_scale.y if (p_scale.y * c_scale.y < 0.0) else lerpf(p_scale.y, c_scale.y, a)
		node.scale = Vector2(sx, sy)
		node.rotation = lerpf(float(p["rot"]), float(c["rot"]), a)
		node.modulate = (p["mod"] as Color).lerp(c["mod"] as Color, a)
	if _screen_tint_interp_active:
		_apply_screen_tint_visual(_prev_screen_tint.lerp(_curr_screen_tint, a))


static func _capture_node_visual(node: Control) -> Dictionary:
	return {
		"pos": node.position,
		"size": node.size,
		"scale": node.scale,
		"rot": node.rotation,
		"mod": node.modulate,
	}


static func _visual_snapshots_differ(a: Dictionary, b: Dictionary) -> bool:
	if not (a["pos"] as Vector2).is_equal_approx(b["pos"] as Vector2):
		return true
	if not (a["size"] as Vector2).is_equal_approx(b["size"] as Vector2):
		return true
	if not (a["scale"] as Vector2).is_equal_approx(b["scale"] as Vector2):
		return true
	if not is_equal_approx(float(a["rot"]), float(b["rot"])):
		return true
	return not (a["mod"] as Color).is_equal_approx(b["mod"] as Color)


func _apply_visual_snapshot(slot: int, snap: Dictionary) -> void:
	var node: Control = _pictures.get(slot, null)
	if node == null or not is_instance_valid(node):
		return
	var sz: Vector2 = snap["size"]
	node.size = sz
	node.position = snap["pos"]
	node.pivot_offset = sz * 0.5
	node.scale = snap["scale"]
	node.rotation = float(snap["rot"])
	node.modulate = snap["mod"]


func _record_rendered_visual(number: int, node: Control) -> void:
	if not _visual_interp_enabled:
		return
	var snap := _capture_node_visual(node)
	var must_snap := _snap_visual_slots.has(number) or not _curr_visual.has(number)
	if must_snap:
		_snap_visual_slots.erase(number)
		_prev_visual[number] = snap
		_curr_visual[number] = snap
		_interp_slots.erase(number)
		return
	if not _prev_visual.has(number):
		_prev_visual[number] = _curr_visual[number]
	_curr_visual[number] = snap
	if _visual_snapshots_differ(_prev_visual[number], snap):
		_interp_slots[number] = true
	else:
		_interp_slots.erase(number)


func _clear_visual_slot(number: int) -> void:
	_prev_visual.erase(number)
	_curr_visual.erase(number)
	_interp_slots.erase(number)
	_snap_visual_slots.erase(number)


# Packs R/G/B multipliers in bits 16/8/0 as percentages (100 = neutral); bit 24 is the
# flash flag (triangle ramp back to origin). The overlay multiplies the map and scene
# pictures; top HUD/system pictures are lifted above it so menus stay readable.
var screen_tint := Color(1, 1, 1)
var _tint_from := Color(1, 1, 1)
var _tint_to := Color(1, 1, 1)
var _tint_elapsed := 0
var _tint_duration := 0
var _tint_flash := false


func set_screen_tint(packed: int, frames: int) -> void:
	_tint_from = _tint_now()
	_tint_to = packed_multiplier(packed)
	_tint_flash = (packed & _WolfConst.PIC_FLAG_TINT_FLASH) != 0
	_tint_duration = maxi(frames, 0)
	_tint_elapsed = 0
	_apply_screen_tint(_tint_duration == 0)


func tick_screen_tint() -> void:
	if _tint_elapsed >= _tint_duration:
		return
	_tint_elapsed += 1
	_apply_screen_tint(false)


func reset_screen_tint() -> void:
	_tint_from = Color(1, 1, 1)
	_tint_to = Color(1, 1, 1)
	_tint_elapsed = 0
	_tint_duration = 0
	_tint_flash = false
	_apply_screen_tint(true)


func screen_tint_multiplier() -> Color:
	return _tint_now()


func _tint_now() -> Color:
	if _tint_duration == 0 or _tint_elapsed >= _tint_duration:
		return _tint_from if _tint_flash else _tint_to
	var t := float(_tint_elapsed) / float(_tint_duration)
	var f := t if not _tint_flash else (t * 2.0 if t < 0.5 else (1.0 - t) * 2.0)
	return _tint_from.lerp(_tint_to, clampf(f, 0.0, 1.0))


static func packed_multiplier(packed: int) -> Color:
	return Color(
		float((packed >> 16) & 0xFF) / 100.0,
		float((packed >> 8) & 0xFF) / 100.0,
		float(packed & 0xFF) / 100.0)


func _apply_screen_tint_visual(tint_color: Color) -> void:
	if _screen_tint_overlay == null:
		_build_layers()
	var next_color := Color(tint_color.r, tint_color.g, tint_color.b, 1.0)
	var next_visible := not next_color.is_equal_approx(Color.WHITE)
	if _screen_tint_overlay.color != next_color or _screen_tint_overlay.visible != next_visible:
		_screen_tint_overlay.color = next_color
		_screen_tint_overlay.visible = next_visible


func _apply_screen_tint(snap_visual: bool = false) -> void:
	var next_tint := _tint_now()
	if _screen_tint_overlay == null:
		_build_layers()
	var next_color := Color(next_tint.r, next_tint.g, next_tint.b, 1.0)
	var next_visible := not next_color.is_equal_approx(Color.WHITE)
	if not screen_tint.is_equal_approx(next_tint) \
			or _screen_tint_overlay.color != next_color \
			or _screen_tint_overlay.visible != next_visible:
		screen_tint = next_tint
		_screen_tint_overlay.color = next_color
		_screen_tint_overlay.visible = next_visible
	if _visual_interp_enabled:
		if snap_visual:
			_prev_screen_tint = next_tint
			_curr_screen_tint = next_tint
			_screen_tint_interp_active = false
		else:
			_curr_screen_tint = next_tint
			_screen_tint_interp_active = not _prev_screen_tint.is_equal_approx(_curr_screen_tint)


func is_deferring_render() -> bool:
	return _defer_render


func set_defer_render(defer: bool) -> void:
	if defer:
		_defer_render_depth += 1
		_defer_render = true
		return
	_defer_render_depth = maxi(0, _defer_render_depth - 1)
	if _defer_render_depth == 0:
		_defer_render = false
		flush_renders()


func flush_renders() -> void:
	if _dirty_band_sort and not _defer_band_sort:
		_dirty_band_sort = false
		var band := layer(LAYER_SCENE_PICTURE)
		if band != null and is_instance_valid(band):
			_sort_band_by_number(band)
	if _dirty_render_slots.is_empty():
		return
	var slots := _dirty_render_slots.keys()
	_dirty_render_slots.clear()
	for slot in slots:
		_render_picture_now(int(slot))


func has_visible_system_ui() -> bool:
	return not _visible_system_ui_slots.is_empty()


func _sync_system_ui_slot(number: int) -> void:
	if number < 12000 or number >= 12600:
		return
	if _cmds.has(number) and _hit_rect(number).size.x > 0.0:
		_visible_system_ui_slots[number] = true
	else:
		_visible_system_ui_slots.erase(number)


func _sync_animating_slot(number: int) -> void:
	var state: Variant = _states.get(number, null)
	if state is Dictionary and _state_animating(state as Dictionary):
		_animating_slots[number] = true
	else:
		_animating_slots.erase(number)


static func picture_number(node: Node) -> int:
	if node.has_meta("slot_id"):
		return int(node.get_meta("slot_id"))
	var label := str(node.name)
	if label.begins_with("Pic"):
		return label.substr(3).to_int()
	return 0


func _dispatch_picture_command(number: int, action: int, file: String, text: String, args: Array, anchor: int, kind: int, animate: Array, flags: Dictionary, defer_delay: bool, track_mode: bool) -> Dictionary:
	if action == 3:
		_reset_delayed_pictures(number, args, flags)
		return {"handled": true, "node": null}
	if defer_delay:
		var delay := _picture_delay(action, args)
		if delay > 0:
			_queue_delayed_picture(number, action, file, text, args, anchor, kind, animate, flags, track_mode, delay)
			return {"handled": true, "node": null}
	if action == 2:
		# A zero-delay erase drops queued actions for that slot; a delayed Erase is queued
		# itself and must not cancel actions queued behind it.
		if _picture_delay(action, args) == 0:
			_reset_pending_for_picture_range(number, _picture_endpoint(number, action, args, flags))
		_start_erase(number, args, flags)
		return {"handled": true, "node": null}
	var norm_kind := kind
	if norm_kind < 0:
		norm_kind = 2 if file.is_empty() and not text.is_empty() else 0
	if action == 1:
		var first_node: Control = null
		for slot in _move_slots(number, args, flags):
			if track_mode:
				if not _cmds.has(slot):
					continue
			elif not _pictures.has(slot):
				continue
			var prev_slot_cmd: Dictionary = _cmds.get(slot, {})
			var move_anchor := anchor
			if move_anchor == 0 and not prev_slot_cmd.is_empty():
				move_anchor = int(prev_slot_cmd.get("anchor", 0))
			var moved := _merged_move(slot, file, text, args, move_anchor, norm_kind, flags)
			var moved_args := _normalize_save1_autosave_label_args(slot, int(moved["kind"]), str(moved["text"]), moved["args"], flags)
			moved_args = _normalize_save_preview_card_args(slot, int(moved["kind"]), moved_args)
			_begin_move(slot, str(moved["file"]), str(moved["text"]), moved_args, int(moved["anchor"]), int(moved["kind"]), animate, flags)
			var cmd_args := _resolved_move_args(slot, moved_args)
			_store_cmd(slot, 0, str(moved["file"]), str(moved["text"]), cmd_args, int(moved["anchor"]), int(moved["kind"]), animate, moved["flags"])
			if track_mode and not _base_sizes.has(slot):
				_base_sizes[slot] = Vector2(420, 140)
			_sync_system_ui_slot(slot)
			if not track_mode and first_node == null:
				first_node = _pictures[slot]
		return {"handled": true, "node": first_node}
	return {"handled": false, "kind": norm_kind}


func draw_picture(number: int, action: int, file: String, text: String, args: Array, anchor: int = 0, kind: int = -1, animate: Array = [], flags: Dictionary = {}, defer_delay: bool = true) -> Control:
	var dispatch := _dispatch_picture_command(number, action, file, text, args, anchor, kind, animate, flags, defer_delay, false)
	if bool(dispatch["handled"]):
		return dispatch["node"]
	kind = int(dispatch["kind"])
	args = _normalize_save1_autosave_label_args(number, kind, text, args, flags)
	args = _normalize_save_preview_card_args(number, kind, args)

	var prev_cmd: Dictionary = _cmds.get(number, {})
	# Only identical kind/file/text redraws directly; kind=2 text changes update in place when reusable.
	var same_asset := not prev_cmd.is_empty() \
		and int(prev_cmd.get("kind", -1)) == kind \
		and str(prev_cmd.get("file", "")) == file
	var redraws := same_asset and str(prev_cmd.get("text", "")) == text
	var text_update := same_asset \
		and kind == 2 \
		and not text.is_empty() \
		and str(prev_cmd.get("text", "")) != text
	if (redraws or text_update) and _can_reuse_picture(number, prev_cmd, args, kind):
		var existing: Control = _pictures[number]
		if existing != null and is_instance_valid(existing):
			if redraws and _is_noop_static_redraw(number, prev_cmd, args, anchor, animate, flags):
				return existing
			if not text_update or _update_text_picture(existing, text):
				var prev_state_reuse: Dictionary = _states.get(number, {}).duplicate()
				if _trimmed_texture_slots.has(number):
					_restore_trimmed_slot(number)
				_base_sizes[number] = existing.get_meta("base_size", existing.size)
				_states[number] = prev_state_reuse
				_begin_draw(number, file, text, args, anchor, kind, animate, flags, prev_state_reuse)
				_store_cmd(number, 0, file, text, _resolved_move_args(number, args), anchor, kind, animate, flags)
				_sync_system_ui_slot(number)
				return existing

	var prev_state: Dictionary = _states.get(number, {}).duplicate()
	var prev_base: Vector2 = _base_sizes.get(number, prev_state.get("base_size", Vector2.ZERO))

	if not _restoring_snapshot and not prev_cmd.is_empty():
		args = _normalize_save_sd_swap_args(file, kind, args, flags, prev_cmd, prev_base, _preview_picture_base_size(file, kind, args))
	_free_picture(number)
	var node := _build_picture(number, file, text, args, anchor, kind, flags)
	if node == null:
		push_warning("draw_picture %d produced no node kind=%d action=%d" % [number, kind, action])
		return null
	var band := layer(LAYER_SCENE_PICTURE)
	if band == null or not is_instance_valid(band):
		push_warning("draw_picture %d band missing (layers=%d)" % [number, layers.size()])
		return null
	if _defer_band_sort:
		band.add_child(node)
	elif _defer_render:
		band.add_child(node)
		_dirty_band_sort = true
	else:
		_insert_picture_sorted(band, node, number)
	_pictures[number] = node
	_base_sizes[number] = node.get_meta("base_size", node.size)
	if redraws and not prev_state.is_empty():
		_states[number] = prev_state
	_begin_draw(number, file, text, args, anchor, kind, animate, flags, prev_state)
	_store_cmd(number, 0, file, text, _resolved_move_args(number, args), anchor, kind, animate, flags)
	_sync_system_ui_slot(number)
	if not _restoring_snapshot and not file.is_empty():
		_prefetch_adjacent_scene_textures(file)
	return node


func _is_noop_static_redraw(number: int, prev_cmd: Dictionary, args: Array, anchor: int, animate: Array, flags: Dictionary) -> bool:
	if _trimmed_texture_slots.has(number) or _animating_slots.has(number) or _dirty_render_slots.has(number):
		return false
	if bool(flags.get("relative", false)) or _transition_duration(args) != 0:
		return false
	if int(prev_cmd.get("anchor", 0)) != anchor:
		return false
	if prev_cmd.get("args", []) != args:
		return false
	if prev_cmd.get("flags", {}) != flags:
		return false
	if prev_cmd.get("animate", []) != animate:
		return false
	var st: Dictionary = _states.get(number, {})
	if st.is_empty() or bool(st.get("erase_after", false)) or bool(st.get("hidden", false)):
		return false
	if int(st.get("pattern_index", 1)) != maxi(1, _arg(args, 3, 1)):
		return false
	if not bool(flags.get("keep_shift", false)):
		var sh: Variant = st.get("shift", null)
		if sh is Array and (sh as Array).size() >= 2 and (int(sh[0]) != 0 or int(sh[1]) != 0):
			return false
	if (_arg(args, 10, 0) & _WolfConst.PIC_FLAG_TONE_MASK) != 0:
		if st.get("tone", [100, 100, 100]) != _tone_from_args(args):
			return false
	var cur: Variant = st.get("current", null)
	var tgt: Variant = st.get("target", null)
	if not (cur is Dictionary) or not (tgt is Dictionary) or cur != tgt:
		return false
	return true


func _can_reuse_picture(number: int, prev_cmd: Dictionary, args: Array, kind: int) -> bool:
	if not _pictures.has(number):
		return false
	var node: Control = _pictures[number]
	if node == null or not is_instance_valid(node) or node.get_parent() == null:
		return false
	var prev_args: Array = prev_cmd.get("args", [])
	if kind == 3 or kind == 4:
		var w_prev := _arg(prev_args, 1, 18)
		var h_prev := _arg(prev_args, 2, 18)
		var w_new := _arg(args, 1, 18)
		var h_new := _arg(args, 2, 18)
		return w_prev == w_new and h_prev == h_new
	var cols_prev := maxi(1, _arg(prev_args, 1, 1))
	var rows_prev := maxi(1, _arg(prev_args, 2, 1))
	var cols_new := maxi(1, _arg(args, 1, 1))
	var rows_new := maxi(1, _arg(args, 2, 1))
	return cols_prev == cols_new and rows_prev == rows_new


## Merge Move with the existing draw identity, preserving UNCHANGED args and prior flags.
func _merged_move(number: int, file: String, text: String, args: Array, anchor: int, kind: int, flags: Dictionary = {}) -> Dictionary:
	var prev: Dictionary = _cmds.get(number, {})
	var prev_args: Array = prev.get("args", [])
	var merged_file := file if not file.is_empty() else str(prev.get("file", ""))
	var merged_text := text if not text.is_empty() else str(prev.get("text", ""))
	var merged_args: Array = args.duplicate() if not args.is_empty() else prev_args.duplicate()
	if prev_args.size() > 1:
		while merged_args.size() <= 1:
			merged_args.append(0)
		merged_args[1] = prev_args[1]
	if prev_args.size() > 2:
		while merged_args.size() <= 2:
			merged_args.append(0)
		merged_args[2] = prev_args[2]
	if prev_args.size() > 3 and (merged_args.size() <= 3 or int(merged_args[3]) == 0 or int(merged_args[3]) == UNCHANGED):
		while merged_args.size() <= 3:
			merged_args.append(0)
		merged_args[3] = prev_args[3]
	var merged_kind := int(prev.get("kind", -1))
	if merged_kind < 0:
		merged_kind = kind if kind >= 0 else (2 if merged_file.is_empty() and not merged_text.is_empty() else 0)
	var merged_flags: Dictionary = (prev.get("flags", {}) as Dictionary).duplicate()
	for k in flags.keys():
		if k == "relative":
			continue
		if k == "blend":
			var b := int(flags["blend"])
			if b >= 0 and b != 15:
				merged_flags["blend"] = b & 0xF
		else:
			merged_flags[k] = flags[k]
	return {
		"file": merged_file,
		"text": merged_text,
		"args": merged_args,
		"anchor": anchor,
		"kind": merged_kind,
		"flags": merged_flags,
	}


## Patch stored args with the resolved pose so restore replays geometry, not UNCHANGED sentinels.
func _resolved_move_args(slot: int, base_args: Array) -> Array:
	var out: Array = base_args.duplicate()
	var state: Dictionary = _states.get(slot, {})
	var target: Dictionary = state.get("target", {})
	if target.is_empty():
		return out
	while out.size() < 8:
		out.append(0)
	out[4] = int(target.get("opacity", out[4]))
	out[5] = int(target.get("x", out[5]))
	out[6] = int(target.get("y", out[6]))
	out[7] = int(target.get("scale", out[7]))
	while out.size() < 9:
		out.append(0)
	out[8] = int(target.get("angle", out[8]))
	var sy := int(target.get("scale_y", out[7]))
	if out.size() > 16 or sy != int(out[7]):
		while out.size() <= 16:
			out.append(100)
		out[16] = sy
	return out


func _store_cmd(number: int, action: int, file: String, text: String, args: Array, anchor: int, kind: int, animate: Array = [], flags: Dictionary = {}) -> void:
	_cmds[number] = {
		"kind": kind,
		"action": action,
		"file": file,
		"text": text,
		"args": args.duplicate(),
		"anchor": anchor,
		"animate": animate.duplicate(),
		"flags": flags.duplicate(),
	}


func _free_picture(number: int) -> void:
	_base_sizes.erase(number)
	_states.erase(number)
	_animating_slots.erase(number)
	_visible_system_ui_slots.erase(number)
	_dirty_render_slots.erase(number)
	_hit_rect_cache.erase(number)
	_trimmed_texture_slots.erase(number)
	_clear_visual_slot(number)
	if _pictures.has(number):
		var node: Control = _pictures[number]
		_pictures.erase(number)
		if is_instance_valid(node):
			var parent := node.get_parent()
			if parent != null:
				parent.remove_child(node)
			node.queue_free()


func _measure_text(source: String) -> Dictionary:
	return _text_layout.measure_text(source)


## Opcode 124: fields 8/9 answer -1/0 for missing slots, others null; text hit boxes stay 1x1
## so row text does not steal clicks aimed at buttons underneath.
func picture_state(number: int, field: int, pointer: Vector2 = Vector2.ZERO) -> Variant:
	var exists := _cmds.has(number)
	if field == 8:
		if not exists:
			return -1
		var state: Dictionary = _states.get(number, {})
		if bool(state.get("hidden", false)):
			return 0
		_polled_hit_slots[number] = true
		if _hit_rect(number).has_point(pointer):
			_hit_match_this_frame = true
			return 1
		return 0
	if field == 9:
		return 1 if exists else 0
	if not exists:
		return null
	var cmd: Dictionary = _cmds[number]
	var args: Array = cmd.get("args", [])
	var kind: int = int(cmd.get("kind", 0))
	var state: Dictionary = _states.get(number, {})
	var pose: Dictionary = state.get("current", {})
	match field:
		0:
			return int(pose.get("x", UiSkin.unit(_arg(args, 5, 0)))) + int(_PictureEffects.effect_offset(state).x)
		1:
			return int(pose.get("y", UiSkin.unit(_arg(args, 6, 0)))) + int(_PictureEffects.effect_offset(state).y)
		2, 3:
			var base: Vector2 = _base_sizes.get(number, state.get("base_size", Vector2.ZERO))
			if field == 3:
				var sy := int(pose.get("scale_y", _arg(args, 16, 100)))
				return int(round(base.y)) if sy == 0 else int(round(base.y * absf(float(sy)) / 100.0))
			var sx := int(pose.get("scale", UiSkin.unit(_arg(args, 7, 100))))
			return int(round(base.x)) if sx == 0 else int(round(base.x * absf(float(sx)) / 100.0))
		4:
			return _arg(args, 9, 0)
		5:
			return 0
		10:
			return 1 if kind == 2 or kind == 4 else -1
	return null


func rotate_hit_polls() -> void:
	_last_polled_hit_slots = _polled_hit_slots.duplicate()
	_polled_hit_slots.clear()
	_last_frame_hit_match = _hit_match_this_frame
	_hit_match_this_frame = false


func had_hit_match() -> bool:
	return _hit_match_this_frame or _last_frame_hit_match


func had_hit_match_this_frame() -> bool:
	return _hit_match_this_frame


func visible_slot_signature() -> PackedInt32Array:
	var slots: PackedInt32Array = []
	var keys: Array = _cmds.keys()
	keys.sort()
	for number in keys:
		var st: Dictionary = _states.get(number, {})
		if bool(st.get("hidden", false)) or bool(st.get("erase_after", false)):
			continue
		slots.append(int(number))
	return slots


func foreground_slot_signature() -> PackedInt32Array:
	var slots: PackedInt32Array = []
	var keys: Array = _cmds.keys()
	keys.sort()
	for raw_num in keys:
		var number := int(raw_num)
		if _is_hud_tint_ui_slot(number):
			continue
		var st: Dictionary = _states.get(number, {})
		if bool(st.get("hidden", false)) or bool(st.get("erase_after", false)):
			continue
		slots.append(number)
	return slots


func has_active_hit_polls() -> bool:
	for dict in [_polled_hit_slots, _last_polled_hit_slots]:
		for slot_key in dict.keys():
			var slot := int(slot_key)
			if not _cmds.has(slot):
				continue
			var st: Dictionary = _states.get(slot, {})
			if not bool(st.get("hidden", false)):
				return true
	return false


func has_interactive_hit(point: Vector2) -> bool:
	for dict in [_polled_hit_slots, _last_polled_hit_slots]:
		for slot_key in dict.keys():
			var slot := int(slot_key)
			if not _cmds.has(slot):
				continue
			var st: Dictionary = _states.get(slot, {})
			if bool(st.get("hidden", false)):
				continue
			if _hit_rect(slot).has_point(point):
				return true
	return false


func _insert_picture_sorted(band: Control, node: Control, number: int) -> void:
	# WOLF paints slots in ascending slot-number order, independent of draw call order.
	var target_index := band.get_child_count()
	var children := band.get_children()
	for i in children.size():
		var child := children[i]
		if not child.has_meta("slot_id") and not String(child.name).begins_with("Pic"):
			continue
		if picture_number(child) > number:
			target_index = i
			break
	band.add_child(node)
	if target_index < band.get_child_count() - 1:
		band.move_child(node, target_index)


func _sort_band_by_number(band: Control) -> void:
	var keys: Array[int] = []
	var by_key: Dictionary = {}
	for child in band.get_children():
		if not child.has_meta("slot_id") and not String(child.name).begins_with("Pic"):
			continue
		var slot := picture_number(child)
		keys.append(slot)
		by_key[slot] = child
	keys.sort()
	var index := 0
	for key in keys:
		band.move_child(by_key[key], index)
		index += 1


func _base_size_for(number: int, cmd: Dictionary = {}) -> Vector2:
	if cmd.is_empty():
		cmd = _cmds.get(number, {})
	if cmd.is_empty():
		return Vector2.ZERO
	var args: Array = cmd.get("args", [])
	var kind: int = int(cmd.get("kind", 0))
	if kind == 2 or kind == 4:
		var bw := maxi(0, _arg(args, 1, 0))
		var bh := maxi(0, _arg(args, 2, 0))
		var sys_kind := _PictureShapes.parse_sysgraphic(str(cmd.get("file", "")))
		if not sys_kind.is_empty() and str(sys_kind.get("shape", "")) == "LINE" and bw > 0 and bh == 0:
			bh = 1
		return Vector2(bw, bh)
	if kind == 3 and _arg(args, 1, 0) > 0 and _arg(args, 2, 0) > 0:
		return Vector2(_arg(args, 1, 0), _arg(args, 2, 0))
	var holder: Control = _pictures.get(number)
	if holder != null:
		var holder_base: Vector2 = holder.get_meta("base_size", holder.size)
		if holder_base != Vector2.ZERO or not _trimmed_texture_slots.has(number):
			return holder_base
	var remembered: Vector2 = _base_sizes.get(number, Vector2.ZERO)
	if remembered != Vector2.ZERO:
		return remembered
	var file := str(cmd.get("file", ""))
	if not file.is_empty() and assets != null:
		var tex := assets.texture(file)
		if tex != null:
			return _texture_cell_size(tex, _arg(args, 1, 1), _arg(args, 2, 1), assets.hd_scale(file))
	var text := str(cmd.get("text", ""))
	if not text.is_empty():
		return _measure_text(text)["size"]
	return Vector2(420, 140)


func _texture_cell_size(texture: Texture2D, columns: int, rows: int, scale: float = 1.0) -> Vector2:
	return _texture_cell_size_from(texture.get_size(), columns, rows) / maxf(scale, 1.0)


func _cell_region(full: Vector2, columns: int, rows: int, pattern_cell: int) -> Rect2:
	var cell := _texture_cell_size_from(full, columns, rows)
	var index := maxi(1, pattern_cell) - 1
	var column := index % maxi(1, columns)
	var row := index / maxi(1, columns)
	if row >= maxi(1, rows):
		column = 0
		row = 0
	return Rect2(column * cell.x, row * cell.y, cell.x, cell.y)


func _texture_cell_size_from(full: Vector2, columns: int, rows: int) -> Vector2:
	if columns <= 1 and rows <= 1:
		return full
	var cell := Vector2(floor(full.x / maxi(1, columns)), floor(full.y / maxi(1, rows)))
	if cell.x < 1.0 or cell.y < 1.0:
		return full
	return cell


static func _is_save_sd_portrait_path(file: String) -> bool:
	var norm := file.strip_edges().replace("\\", "/").to_lower()
	while norm.begins_with("./") or norm.begins_with("../"):
		norm = norm.substr(2) if norm.begins_with("./") else norm.substr(3)
	return norm.begins_with("dlc_data/save_sd_")


func _preview_picture_base_size(file: String, kind: int, args: Array) -> Vector2:
	if (kind != 0 and kind != 1) or file.is_empty() or assets == null or not _is_save_sd_portrait_path(file):
		return Vector2.ZERO
	var tex := assets.texture(file)
	if tex == null:
		return Vector2.ZERO
	return _texture_cell_size(tex, maxi(1, _arg(args, 1, 1)), maxi(1, _arg(args, 2, 1)), assets.hd_scale(file))


## CE94 precomputes 115px fit percentages for hero 0 (84x76), then swaps in a 200x200 SD
## portrait; rebase percentages to preserve the measured target box.
func _normalize_save_sd_swap_args(
		file: String,
		kind: int,
		args: Array,
		flags: Dictionary,
		prev_cmd: Dictionary,
		prev_base: Vector2,
		new_base: Vector2
	) -> Array:
	if (kind != 0 and kind != 1) or args.size() <= 7 or prev_cmd.is_empty():
		return args
	var prev_kind := int(prev_cmd.get("kind", -1))
	if (prev_kind != 0 and prev_kind != 1) or not _is_save_sd_portrait_path(file):
		return args
	var prev_file := str(prev_cmd.get("file", ""))
	if prev_file.is_empty() or prev_file == file or _is_save_sd_portrait_path(prev_file):
		return args
	if prev_base.x <= 0.0 or prev_base.y <= 0.0 or new_base.x <= 0.0 or new_base.y <= 0.0:
		return args
	if absf(prev_base.x - new_base.x) <= 1.0 and absf(prev_base.y - new_base.y) <= 1.0:
		return args
	var raw_sx := int(args[7])
	if raw_sx == UNCHANGED or raw_sx == 0:
		return args
	var sx := UiSkin.unit(raw_sx)
	if sx == 0:
		return args
	var out := args.duplicate()
	var rebased_sx := maxi(1, int(round(absf(float(sx)) * prev_base.x / new_base.x)))
	out[7] = -rebased_sx if sx < 0 else rebased_sx
	if int(flags.get("scale_mode", 0)) == 3 and out.size() > 16:
		var raw_sy := int(out[16])
		if raw_sy != UNCHANGED and raw_sy != 0:
			var rebased_sy := maxi(1, int(round(absf(float(raw_sy)) * prev_base.y / new_base.y)))
			out[16] = -rebased_sy if raw_sy < 0 else rebased_sy
	return out


func _normalize_save1_autosave_label_args(number: int, kind: int, text: String, args: Array, _flags: Dictionary) -> Array:
	# Retail CE94 uses (48,86) for save1 and (70,105) for save2..save4;
	# align only the exact save1 origin so relative/move replays remain idempotent.
	if _restoring_snapshot or number < 12000 or number > 12599:
		return args
	if (kind != 2 and kind != 4) or text.is_empty() or args.size() <= 6:
		return args
	if not text.contains("自动存档"):
		return args
	var plain := ""
	for token in _TextTokenizer.tokenize(text):
		if token.kind == _TextTokenizer.Kind.TEXT:
			plain += token.text
	if not plain.contains("save1自动存档"):
		return args
	var out := args.duplicate()
	var raw_x := int(out[5])
	var raw_y := int(out[6])
	if raw_x == UNCHANGED or raw_y == UNCHANGED:
		return args
	if roundi(UiSkin.unit(raw_x)) != 48 or roundi(UiSkin.unit(raw_y)) != 86:
		return args
	out[5] = 70
	out[6] = 105
	return out


func _normalize_save_preview_card_args(number: int, kind: int, args: Array) -> Array:
	# Retail CE131 centers the 256x144 save hover preview (#12502) at (855,430) -> y=358..502.
	# Shift only that exact origin down to y=474 (y=402..546) so the two-row SavePageBar
	# (y=307..393) clears both CE94's autosave notice (y=100..300) and the preview thumbnail.
	if _restoring_snapshot or number != 12502 or (kind != 0 and kind != 1) or args.size() <= 6:
		return args
	var raw_x := int(args[5])
	var raw_y := int(args[6])
	if raw_x == UNCHANGED or raw_y == UNCHANGED:
		return args
	if roundi(UiSkin.unit(raw_x)) != 855 or roundi(UiSkin.unit(raw_y)) != 430:
		return args
	var out := args.duplicate()
	out[6] = 474
	return out


func picture_rect(number: int) -> Rect2:
	if not _cmds.has(number):
		return Rect2()
	return _hit_rect(number)


func picture_node(number: int) -> Control:
	return _pictures.get(number, null)


func is_picture_visible(number: int) -> bool:
	if not _cmds.has(number):
		return false
	var st: Dictionary = _states.get(number, {})
	if bool(st.get("hidden", false)) or bool(st.get("erase_after", false)):
		return false
	var rect := _hit_rect(number)
	return rect.size.x > 0.0 and rect.size.y > 0.0


## True when at least one non-transient scene picture has non-zero opacity and visible area.
func has_visible_scene_picture() -> bool:
	for raw_num in _cmds.keys():
		var number := int(raw_num)
		if (number >= 12000 and number <= 12599) \
				or (number >= 15000 and number <= 15999) \
				or (number >= 16000 and number <= 16999):
			continue
		var st: Dictionary = _states.get(number, {})
		if bool(st.get("hidden", false)) or bool(st.get("erase_after", false)):
			continue
		var cur: Variant = st.get("current", null)
		if cur is Dictionary and int((cur as Dictionary).get("opacity", 255)) <= 0:
			continue
		var rect := _hit_rect(number)
		if rect.size.x > 0.0 and rect.size.y > 0.0:
			return true
	return false


func set_save_arrow_hover(slot: int) -> void:
	var normalized := slot if (slot == 12004 or slot == 12005) else 0
	if _save_arrow_hover_slot == normalized:
		return
	_save_arrow_hover_slot = normalized
	for arrow_slot in SAVE_ARROW_SLOTS:
		if _pictures.has(arrow_slot):
			# The hover pose is rendered outside the visual step, so the snapshot pair
			# has to be snapped; otherwise a high-refresh display interpolates the
			# arrow from its previous pose.
			if _visual_interp_enabled:
				_snap_visual_slots[arrow_slot] = true
			_render_picture(arrow_slot)


func _arg(args: Array, index: int, fallback: int) -> int:
	return int(args[index]) if index < args.size() else fallback


func _slots_in_span(lo: int, hi: int) -> Array[int]:
	var slots: Array[int] = []
	if hi - lo <= 256:
		for s in range(lo, hi + 1):
			slots.append(s)
		return slots
	var seen: Dictionary = {}
	for dict in [_cmds, _pictures, _states]:
		for k in dict.keys():
			var s := int(k)
			if s >= lo and s <= hi and not seen.has(s):
				seen[s] = true
				slots.append(s)
	_delay_queue.collect_slots_in_range(lo, hi, seen, slots)
	slots.sort()
	return slots


func _move_slots(number: int, args: Array, flags: Dictionary) -> Array[int]:
	var span := int(args[12]) if bool(flags.get("has_span", false)) and args.size() > 12 else number
	return _slots_in_span(mini(number, span), maxi(number, span))


static func _anchored_position(anchor: int, x: int, y: int, final_size: Vector2, scale_x_pct: int, scale_y_pct: int) -> Vector2:
	var pos := UiSkin.anchor_position(anchor, x, y, final_size)
	if scale_x_pct < 0:
		if anchor == 0 or anchor == 2:
			pos.x -= final_size.x
		elif anchor == 3 or anchor == 4:
			pos.x += final_size.x
	if scale_y_pct < 0:
		if anchor == 0 or anchor == 3 or anchor == 5:
			pos.y -= final_size.y
		elif anchor == 2 or anchor == 4 or anchor == 6:
			pos.y += final_size.y
	return pos


func _hit_rect(number: int) -> Rect2:
	if _hit_rect_cache.has(number):
		return _hit_rect_cache[number]
	var cmd: Dictionary = _cmds.get(number, {})
	if cmd.is_empty():
		return Rect2()
	var args: Array = cmd.get("args", [])
	var anchor: int = int(cmd.get("anchor", 0))
	var base := _base_size_for(number, cmd)
	if base == Vector2.ZERO:
		return Rect2()
	var state: Dictionary = _states.get(number, {})
	var pose: Dictionary = state.get("current", {})
	var scale_percent: int = int(pose.get("scale", UiSkin.unit(_arg(args, 7, 100))))
	var scale_y_percent: int = int(pose.get("scale_y", _arg(args, 16, 100)))
	var scale_factor := 0.0 if scale_percent == 0 else absf(scale_percent) / 100.0
	var scale_y_factor := 0.0 if scale_y_percent == 0 else absf(scale_y_percent) / 100.0
	var size := base * Vector2(scale_factor, scale_y_factor)
	var x: int = int(pose.get("x", UiSkin.unit(_arg(args, 5, 0))))
	var y: int = int(pose.get("y", UiSkin.unit(_arg(args, 6, 0))))
	var position := _anchored_position(anchor, x, y, size, scale_percent, scale_y_percent)
	var zoom: Variant = state.get("zoom", null)
	if zoom != null:
		var k := maxf(0.0, _PictureEffects.zoom_percent(zoom) / 100.0)
		var centre_raw: Array = zoom.get("centre", [0, 0])
		var centre := Vector2(float(centre_raw[0]), float(centre_raw[1]))
		position = centre + (position - centre) * k
		size *= k
	var breath: Variant = state.get("breath", null)
	if breath != null:
		var growth := _PictureEffects.breath_growth(breath)
		var next_size := size * Vector2(maxf(0.0, 1.0 + growth.x / 100.0), maxf(0.0, 1.0 + growth.y / 100.0))
		position -= (next_size - size) * 0.5
		size = next_size
	position += _PictureEffects.effect_offset(state)
	var rect := Rect2(position, size)
	# Widen save/load page arrows symmetrically around their center for comfortable touch/pointer hits.
	if (number == 12004 or number == 12005) and (rect.size.x > 0.0 or rect.size.y > 0.0):
		var target_w := maxf(rect.size.x, 44.0)
		var target_h := maxf(rect.size.y, 64.0)
		var delta := Vector2(target_w - rect.size.x, target_h - rect.size.y)
		rect.position -= delta * 0.5
		rect.size = Vector2(target_w, target_h)
	_hit_rect_cache[number] = rect
	return rect


func track_picture(number: int, action: int, file: String, text: String, args: Array, anchor: int, kind: int, animate: Array = [], flags: Dictionary = {}, defer_delay: bool = true) -> void:
	var dispatch := _dispatch_picture_command(number, action, file, text, args, anchor, kind, animate, flags, defer_delay, true)
	if bool(dispatch["handled"]):
		return
	kind = int(dispatch["kind"])
	args = _normalize_save1_autosave_label_args(number, kind, text, args, flags)
	args = _normalize_save_preview_card_args(number, kind, args)
	var prev_state: Dictionary = _states.get(number, {}).duplicate()
	var prev_cmd: Dictionary = _cmds.get(number, {})
	var prev_base: Vector2 = _base_sizes.get(number, prev_state.get("base_size", Vector2.ZERO))
	var base := Vector2.ZERO
	var sys_track := _PictureShapes.parse_sysgraphic(file) if (kind == 3 or kind == 4) else {}
	if kind == 3 or kind == 4:
		var tw := maxi(0, _arg(args, 1, 18))
		var th := maxi(0, _arg(args, 2, 18))
		if not sys_track.is_empty() and str(sys_track.get("shape", "")) == "LINE" and tw > 0 and th == 0:
			th = 1
		base = Vector2(tw, th)
	elif not file.is_empty() and assets != null and assets.texture(file) != null:
		base = _texture_cell_size(assets.texture(file), _arg(args, 1, 1), _arg(args, 2, 1), assets.hd_scale(file))
	elif not text.is_empty():
		base = _measure_text(text)["size"]
	else:
		base = Vector2(420, 140)
	args = _normalize_save_sd_swap_args(file, kind, args, flags, prev_cmd, prev_base, base)
	_base_sizes[number] = base
	_begin_draw(number, file, text, args, anchor, kind, animate, flags, prev_state)
	_store_cmd(number, 0, file, text, _resolved_move_args(number, args), anchor, kind, animate, flags)
	_sync_system_ui_slot(number)


func _build_picture(number: int, file: String, text: String, args: Array, anchor: int, kind: int, flags: Dictionary = {}) -> Control:
	var holder := Control.new()
	holder.name = "Pic%d" % number
	holder.set_meta("slot_id", number)
	holder.mouse_filter = Control.MOUSE_FILTER_IGNORE

	var is_window := kind == 3 or kind == 4
	var sys_spec := _PictureShapes.parse_sysgraphic(file) if is_window else {}
	var texture: Texture2D = null
	var resolved_file := file
	var defer_hidden_restore := _restoring_snapshot \
		and not is_window \
		and sys_spec.is_empty() \
		and not file.is_empty() \
		and not file.strip_edges().begins_with("<") \
		and _arg(args, 4, 255) == 0 \
		and assets != null \
		and not assets.has_cached(file, "texture") \
		and assets.has_texture_candidate(file)
	if not defer_hidden_restore and sys_spec.is_empty() and not file.is_empty() and assets != null:
		texture = assets.texture(file)
		# Fall back to the SystemGraphic banner when Picture/title* is absent in unpacked trees.
		if texture == null and not is_window \
				and (number == _WolfConst.PIC_SLOT_TITLE_BG or file.begins_with("Picture/title") or file.begins_with("SystemGraphic/Title")):
			texture = assets.texture("SystemGraphic/TitleGraphic.png")
			if texture != null:
				resolved_file = "SystemGraphic/TitleGraphic.png"

	var size: Vector2
	if is_window:
		if (number == 12004 or number == 12005) and str(sys_spec.get("shape", "")) == "TRI":
			holder.set_meta("save_page_arrow", true)
		var win_child := _shapes.build_window_node(sys_spec, texture, args, assets, resolved_file)
		size = win_child.get_meta("window_size", win_child.size)
		holder.add_child(win_child)
		win_child.set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
	elif defer_hidden_restore:
		# Defer decoding opacity=0 restored pictures until they become visible so save loads
		# avoid synchronous image decodes and GPU uploads for off-screen/hidden UI slots.
		var columns := maxi(1, _arg(args, 1, 1))
		var rows := maxi(1, _arg(args, 2, 1))
		size = Vector2.ZERO
		holder.set_meta("split_columns", columns)
		holder.set_meta("split_rows", rows)
		holder.set_meta("resolved_file", resolved_file)
		var rect := TextureRect.new()
		rect.texture = null
		rect.expand_mode = TextureRect.EXPAND_IGNORE_SIZE
		rect.stretch_mode = TextureRect.STRETCH_SCALE
		rect.mouse_filter = Control.MOUSE_FILTER_IGNORE
		rect.use_parent_material = true
		holder.add_child(rect)
		rect.set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
		holder.set_meta("texture_rect", rect)
		_trimmed_texture_slots[number] = resolved_file
	elif texture != null:
		var columns := maxi(1, _arg(args, 1, 1))
		var rows := maxi(1, _arg(args, 2, 1))
		var art_scale := assets.hd_scale(resolved_file) if assets != null else 1.0
		size = _texture_cell_size(texture, columns, rows, art_scale)
		var shown := texture
		if columns > 1 or rows > 1:
			var atlas := AtlasTexture.new()
			atlas.atlas = texture
			atlas.region = _cell_region(texture.get_size(), columns, rows, maxi(1, _arg(args, 3, 1)))
			shown = atlas
			holder.set_meta("pattern_atlas", atlas)
		holder.set_meta("split_columns", columns)
		holder.set_meta("split_rows", rows)
		holder.set_meta("resolved_file", resolved_file)
		var rect := TextureRect.new()
		rect.texture = shown
		rect.expand_mode = TextureRect.EXPAND_IGNORE_SIZE
		rect.stretch_mode = TextureRect.STRETCH_SCALE
		rect.mouse_filter = Control.MOUSE_FILTER_IGNORE
		rect.use_parent_material = true
		holder.add_child(rect)
		rect.set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
		holder.set_meta("texture_rect", rect)
	elif not text.is_empty():
		var layout := _measure_text(text)
		size = layout["size"]
		var label := _PictureTextLayout.PictureTextLabel.new()
		label.runs = layout["runs"]
		label.position = Vector2.ZERO
		label.size = size
		label.mouse_filter = Control.MOUSE_FILTER_IGNORE
		label.use_parent_material = true
		label.autowrap_mode = TextServer.AUTOWRAP_OFF
		label.add_theme_font_override("font", UiSkin.font())
		label.add_theme_font_size_override("font_size", int(layout["font_size"]))
		label.add_theme_constant_override("outline_size", 0)
		label.add_theme_color_override("font_color", Color(0, 0, 0, 0))
		label.text = layout["text"]
		holder.add_child(label)
	elif file.is_empty() and text.is_empty() and (_arg(args, 4, 255) == 0 or kind == 2):
		size = Vector2.ZERO
	elif file.replace("\\", "/").to_lower().begins_with("save/"):
		# Save-slot thumbnails absent for empty slots must stay transparent under blend=3.
		size = Vector2.ZERO
	else:
		size = Vector2(420, 140)
		if OS.is_debug_build():
			var box := ColorRect.new()
			box.color = UiSkin.placeholder_color(number, file)
			box.size = size
			box.mouse_filter = Control.MOUSE_FILTER_IGNORE
			box.use_parent_material = true
			holder.add_child(box)
			var label := Label.new()
			label.text = "picture %d (text)" % number if file.is_empty() else "%s\n(missing asset)" % file
			label.position = Vector2(10, 10)
			label.size = size - Vector2(20, 20)
			label.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
			label.use_parent_material = true
			label.add_theme_font_size_override("font_size", 13)
			holder.add_child(label)
		elif not file.is_empty():
			push_warning("missing picture asset: %s (slot %d) left blank" % [file, number])

	holder.set_meta("base_size", size)
	if not _defer_render:
		_apply_picture_geometry(holder, number, file, args, anchor, size, flags)
	return holder


func _apply_picture_geometry(holder: Control, number: int, _file: String, args: Array, anchor: int, known_size: Vector2 = Vector2.ZERO, flags: Dictionary = {}) -> void:
	var eff_flags: Dictionary = flags if not flags.is_empty() else (_cmds.get(number, {}).get("flags", {}) as Dictionary)
	var raw_opacity := _arg(args, 4, 255)
	var opacity := 255 if raw_opacity == UNCHANGED else raw_opacity
	var raw_x := _arg(args, 5, 512)
	var x := 512 if raw_x == UNCHANGED else UiSkin.unit(raw_x)
	var raw_y := _arg(args, 6, 288)
	var y := 288 if raw_y == UNCHANGED else UiSkin.unit(raw_y)
	var raw_scale := _arg(args, 7, 100)
	var scale_percent := 100 if raw_scale == UNCHANGED else UiSkin.unit(raw_scale)
	var raw_scale_y := _arg(args, 16, 100)
	var scale_y_percent := 100 if raw_scale_y == UNCHANGED else raw_scale_y
	var raw_angle := _arg(args, 8, 0)
	var angle_tenths := 0 if raw_angle == UNCHANGED else raw_angle
	if int(eff_flags.get("scale_mode", 0)) != 3:
		scale_y_percent = scale_percent
	var base_size := known_size
	if base_size == Vector2.ZERO:
		base_size = holder.get_meta("base_size", holder.size)
	var scale := 0.0 if scale_percent == 0 else absf(scale_percent) / 100.0
	var scale_y := 0.0 if scale_y_percent == 0 else absf(scale_y_percent) / 100.0
	var final_size := base_size * Vector2(scale, scale_y)
	var xform := _compute_slot_transform(
		_anchored_position(anchor, x, y, final_size, scale_percent, scale_y_percent),
		final_size,
		scale_percent,
		scale_y_percent,
		angle_tenths
	)
	holder.size = xform["size"]
	holder.position = xform["position"]
	holder.modulate = Color(1, 1, 1, clampf(opacity, 0, 255) / 255.0)
	holder.pivot_offset = xform["pivot_offset"]
	holder.scale = xform["scale"]
	holder.rotation = float(xform["rotation"])


static func _compute_slot_transform(pos: Vector2, size: Vector2, scale_x_pct: int, scale_y_pct: int, angle_tenths: int) -> Dictionary:
	return {
		"size": size,
		"position": pos,
		"pivot_offset": size * 0.5,
		"scale": Vector2(-1.0 if scale_x_pct < 0 else 1.0, -1.0 if scale_y_pct < 0 else 1.0),
		"rotation": deg_to_rad(float(angle_tenths) / 10.0),
	}


func _pose_from_args(args: Array, anchor: int, flags: Dictionary = {}) -> Dictionary:
	var opacity := _arg(args, 4, 255)
	if opacity == UNCHANGED:
		opacity = 255
	var x := _arg(args, 5, 512)
	if x == UNCHANGED:
		x = 512
	var y := _arg(args, 6, 288)
	if y == UNCHANGED:
		y = 288
	var scale := _arg(args, 7, 100)
	if scale == UNCHANGED:
		scale = 100
	var scale_y := _arg(args, 16, 100)
	if scale_y == UNCHANGED:
		scale_y = 100
	var angle := _arg(args, 8, 0)
	if angle == UNCHANGED:
		angle = 0
	# Blend comes from opcode-150 head bits 17..19 via flags["blend"], never from args[8] (rotation).
	var raw_blend := int(flags.get("blend", -1))
	var blend := 0 if (raw_blend < 0 or raw_blend == 15) else (raw_blend & 0xF)
	var pose := {
		"opacity": clampi(opacity, 0, 255),
		"x": UiSkin.unit(x),
		"y": UiSkin.unit(y),
		"scale": scale,
		"scale_y": scale_y,
		"angle": angle,
		"blend": blend,
		"anchor": anchor,
	}
	_apply_scale_mode(pose, args, flags)
	return pose


## SCALE copies into SCALE_Y unless head bits 20..23 select scale_mode 3.
func _apply_scale_mode(target: Dictionary, args: Array, flags: Dictionary) -> void:
	if int(flags.get("scale_mode", 0)) == 3:
		return
	if args.size() > 7 and int(args[7]) == UNCHANGED:
		return
	target["scale_y"] = int(target.get("scale", 100))


## Relative X/Y are offsets from the slot's current screen pose.
func _apply_relative_pose(target: Dictionary, base: Dictionary, args: Array) -> void:
	if args.size() > 5 and int(args[5]) != UNCHANGED:
		target["x"] = int(base.get("x", 0)) + UiSkin.unit(int(args[5]))
	if args.size() > 6 and int(args[6]) != UNCHANGED:
		target["y"] = int(base.get("y", 0)) + UiSkin.unit(int(args[6]))


func _merge_unchanged(target: Dictionary, current: Dictionary, args: Array, flags: Dictionary = {}) -> void:
	for entry in [[4, "opacity"], [5, "x"], [6, "y"], [7, "scale"], [8, "angle"], [16, "scale_y"]]:
		var index: int = entry[0]
		var key: String = entry[1]
		if index >= args.size() or int(args[index]) == UNCHANGED:
			target[key] = current.get(key, target[key])
	var raw_blend := int(flags.get("blend", -1))
	if raw_blend < 0 or raw_blend == 15:
		target["blend"] = int(current.get("blend", 0))
	else:
		target["blend"] = raw_blend & 0xF


## WOLF tones are percentages with 100 as neutral; args[13..15] apply only when args[10]
## carries PIC_FLAG_TONE_MASK.
func _tone_from_args(args: Array) -> Array:
	var tone: Array = [100, 100, 100]
	var format_flag := _arg(args, 10, 0)
	if (format_flag & _WolfConst.PIC_FLAG_TONE_MASK) != 0:
		tone = [
			clampi(_arg(args, 13, 100), 0, 200),
			clampi(_arg(args, 14, 100), 0, 200),
			clampi(_arg(args, 15, 100), 0, 200),
		]
	return tone


static func _clone_effects(raw: Variant) -> Array:
	if not (raw is Array) or (raw as Array).is_empty():
		return []
	var out: Array = []
	for eff in raw:
		if eff is Dictionary:
			var d: Dictionary = (eff as Dictionary).duplicate()
			if d.get("target", null) is Array:
				d["target"] = (d["target"] as Array).duplicate()
			out.append(d)
	return out


func _new_state(args: Array, anchor: int, base: Vector2, flags: Dictionary = {}, raster_window: bool = false) -> Dictionary:
	var pose := _pose_from_args(args, anchor, flags)
	var tone := _tone_from_args(args)
	var is_zero_tone := int(tone[0]) == 0 and int(tone[1]) == 0 and int(tone[2]) == 0
	# Under blend=0 (MIX), tone=[0,0,0] would draw a solid black rect; hide it until a 290
	# effect raises brightness. Under blend=1 (ADD), tone=[0,0,0] renders transparently.
	var zero_tone_hidden := raster_window and (int(pose.get("blend", 0)) & 0xF) == 0 and is_zero_tone
	if zero_tone_hidden:
		tone = [100, 100, 100]
	return {
		"age": 0,
		"fade": 0,
		"fade_from": 255,
		"fade_start": 0,
		"target": pose,
		"current": pose.duplicate(),
		"transition": null,
		"tone_transition": null,
		"erase_after": false,
		"effects": [],
		"color_corr": [0, 0, 0],
		"shift": [0, 0],
		"shake": null,
		"zoom": null,
		"breath": null,
		"pattern": null,
		"pattern_index": maxi(1, _arg(args, 3, 1)),
		"split": [maxi(1, _arg(args, 1, 1)), maxi(1, _arg(args, 2, 1))],
		"tone": tone,
		"hidden": zero_tone_hidden,
		"zero_tone_hidden": zero_tone_hidden,
		"base_size": base,
	}


## Show fades in on a free slot; on an occupied slot it is Move, preserving visible opacity
## and persistent effects only for the same graphic.
func _begin_draw(number: int, file: String, text: String, args: Array, anchor: int, kind: int, animate: Array, flags: Dictionary = {}, previous: Dictionary = {}) -> void:
	var prev: Dictionary = previous if not previous.is_empty() else _states.get(number, {})
	var prev_cmd: Dictionary = _cmds.get(number, {})
	var base: Vector2 = _base_sizes.get(number, Vector2.ZERO)
	var raster_window := (kind == 3 or kind == 4) and not file.strip_edges().begins_with("<")
	var state := _new_state(args, anchor, base, flags, raster_window)
	var duration := _transition_duration(args)
	if prev.is_empty():
		if duration > 0:
			state["fade"] = duration
			state["fade_from"] = 0
			state["fade_start"] = 0
			state["current"]["opacity"] = 0
		_states[number] = state
		_sync_animating_slot(number)
		_render_picture(number)
		return

	var prev_cur: Dictionary = prev.get("current", {})
	var independent_scale := int(flags.get("scale_mode", 0)) == 3
	for entry in [[4, "opacity"], [5, "x"], [6, "y"], [7, "scale"], [8, "angle"], [16, "scale_y"]]:
		var index: int = entry[0]
		var key: String = entry[1]
		var is_unchanged := index < args.size() and int(args[index]) == UNCHANGED
		var inherit_scale_y := index == 16 and not independent_scale and args.size() > 7 and int(args[7]) == UNCHANGED
		if is_unchanged or inherit_scale_y:
			state["target"][key] = prev_cur.get(key, state["target"][key])
	if bool(flags.get("relative", false)):
		_apply_relative_pose(state["target"], prev_cur, args)
	_apply_scale_mode(state["target"], args, flags)
	var raw_blend := int(flags.get("blend", -1))
	if raw_blend < 0 or raw_blend == 15:
		state["target"]["blend"] = int(prev_cur.get("blend", 0))
	if bool(flags.get("keep_shift", false)):
		state["shift"] = (prev.get("shift", [0, 0]) as Array).duplicate()

	# A Show is Move semantics only while it addresses the same graphic. Replacing the
	# image is a fresh picture, so another asset must not inherit flash/shake state.
	var same_graphic := not prev_cmd.is_empty() \
		and int(prev_cmd.get("kind", -1)) == kind \
		and str(prev_cmd.get("file", "")) == file \
		and str(prev_cmd.get("text", "")) == text
	if same_graphic:
		state["color_corr"] = prev.get("color_corr", [0, 0, 0]).duplicate()
		state["effects"] = _clone_effects(prev.get("effects", []))
		state["shake"] = null if prev.get("shake", null) == null else prev["shake"].duplicate()
		state["zoom"] = null if prev.get("zoom", null) == null else prev["zoom"].duplicate()
		state["breath"] = null if prev.get("breath", null) == null else prev["breath"].duplicate()
		state["pattern"] = null if prev.get("pattern", null) == null else prev["pattern"].duplicate()
		if (_arg(args, 10, 0) & _WolfConst.PIC_FLAG_TONE_MASK) == 0:
			state["tone"] = (prev.get("tone", [100, 100, 100]) as Array).duplicate()
	state["fade"] = 0
	var has_opacity := args.size() > 4 and int(args[4]) != UNCHANGED
	if not has_opacity:
		state["target"]["opacity"] = int(prev_cur.get("opacity", 255))
	var prev_scale_x := int(prev_cur.get("scale", 100))
	var prev_scale_y := int(prev_cur.get("scale_y", prev_scale_x))
	var was_visible := not prev.is_empty() \
		and not bool(prev.get("hidden", false)) \
		and int(prev_cur.get("opacity", 0)) > 0 \
		and prev_scale_x != 0 \
		and prev_scale_y != 0
	var show_from: Dictionary = prev_cur.duplicate()
	if duration > 0 and not was_visible:
		show_from["opacity"] = 0
	state["current"] = show_from
	if duration > 0 and _pose_differs(show_from, state["target"]):
		state["transition"] = {
			"from": show_from.duplicate(),
			"to": state["target"].duplicate(),
			"duration": duration,
			"age": 0,
		}
	else:
		state["current"] = state["target"].duplicate()
		if _visual_interp_enabled and duration == 0:
			_snap_visual_slots[number] = true
	_states[number] = state
	_sync_animating_slot(number)
	_render_picture(number)


func _begin_move(number: int, _file: String, _text: String, args: Array, anchor: int, _kind: int, animate: Array, flags: Dictionary = {}) -> void:
	var state: Dictionary = _states.get(number, {})
	if state.is_empty():
		var cmd: Dictionary = _cmds.get(number, {})
		state = _new_state(cmd.get("args", []), int(cmd.get("anchor", anchor)), _base_sizes.get(number, Vector2.ZERO))
	var target := _pose_from_args(args, anchor, flags)
	_merge_unchanged(target, state["current"], args, flags)
	if bool(flags.get("relative", false)):
		_apply_relative_pose(target, state.get("current", {}), args)
	_apply_scale_mode(target, args, flags)
	if args.size() > 3 and int(args[3]) > 0 and int(args[3]) != UNCHANGED:
		state["pattern_index"] = int(args[3])
	state["target"] = target
	var duration := _transition_duration(args)
	var format_flag := _arg(args, 10, 0)
	if (format_flag & _WolfConst.PIC_FLAG_TONE_MASK) != 0 and not bool(state.get("zero_tone_hidden", false)):
		var target_tone := _tone_from_args(args)
		var cur_tone: Array = (state.get("tone", [100, 100, 100]) as Array).duplicate()
		if duration > 0 and cur_tone != target_tone:
			state["tone_transition"] = {
				"from": cur_tone,
				"to": target_tone.duplicate(),
				"duration": duration,
				"age": 0,
			}
		else:
			state["tone_transition"] = null
			state["tone"] = target_tone
	if duration > 0 and _pose_differs(state["current"], target):
		state["fade"] = 0
		state["transition"] = {
			"from": state["current"].duplicate(),
			"to": target.duplicate(),
			"duration": duration,
			"age": 0,
		}
	else:
		state["fade"] = 0
		state["transition"] = null
		state["current"] = target.duplicate()
		if _visual_interp_enabled and duration == 0:
			_snap_visual_slots[number] = true
	_states[number] = state
	_sync_animating_slot(number)
	_render_picture(number)


func _start_erase(number: int, args: Array, flags: Dictionary = {}) -> void:
	var span := _arg(args, 3, number) if bool(flags.get("has_span", false)) and args.size() > 3 else number
	for slot in _slots_in_span(mini(number, span), maxi(number, span)):
		_start_erase_one(slot, args)


func _start_erase_one(number: int, args: Array) -> void:
	if not _cmds.has(number) and not _states.has(number):
		_free_picture(number)
		_cmds.erase(number)
		_sync_system_ui_slot(number)
		return
	var state: Dictionary = _states.get(number, {})
	if bool(state.get("hidden", false)):
		_free_picture(number)
		_cmds.erase(number)
		_sync_system_ui_slot(number)
		return
	var fade := clampi(_arg(args, 0, 0), 0, FADE_MAX)
	if fade <= 0:
		_free_picture(number)
		_cmds.erase(number)
		_sync_system_ui_slot(number)
		return
	if state.is_empty():
		var cmd: Dictionary = _cmds.get(number, {})
		state = _new_state(cmd.get("args", []), int(cmd.get("anchor", 0)), _base_sizes.get(number, Vector2.ZERO))
	var target: Dictionary = state["current"].duplicate()
	target["opacity"] = 0
	state["target"] = target
	state["erase_after"] = true
	state["fade"] = 0
	state["transition"] = {
		"from": state["current"].duplicate(),
		"to": target.duplicate(),
		"duration": maxi(1, fade),
		"age": 0,
	}
	_states[number] = state
	_sync_animating_slot(number)
	_render_picture(number)


## Delay is the tail field at args[11] for Show/Move and args[1] for Erase. It is
## separate from Process Time at args[0]; conflating them shifts every scripted beat.
func _picture_delay(action: int, args: Array) -> int:
	return _PictureDelayQueue.delay_frames(action, args)


func _picture_endpoint(number: int, action: int, args: Array, flags: Dictionary = {}) -> int:
	return _PictureDelayQueue.endpoint(number, action, args, flags)


func _queue_delayed_picture(number: int, action: int, file: String, text: String, args: Array, anchor: int, kind: int, animate: Array, flags: Dictionary, track_mode: bool, delay: int) -> void:
	var endpoint := _picture_endpoint(number, action, args, flags)
	var slots := _slots_in_span(mini(number, endpoint), maxi(number, endpoint))
	_delay_queue.enqueue(slots, action, file, text, args, anchor, kind, animate, flags, track_mode, delay)
	if action == 0 and not track_mode and assets != null and not file.is_empty():
		var trimmed := file.strip_edges()
		if not trimmed.begins_with("<"):
			assets.prefetch_texture_async(trimmed)


## Non-blocking lookahead for adjacent CG/portrait sequences, bounded by AssetDB's 85% budget.
func _prefetch_adjacent_scene_textures(file: String) -> void:
	if assets == null or file.is_empty():
		return
	var trimmed := file.strip_edges()
	if trimmed.begins_with("<"):
		return
	var norm := trimmed.replace("\\", "/")
	var lower := norm.to_lower()
	var is_dense_scene := lower.begins_with("cg/") \
		or lower.begins_with("hscene/") \
		or lower.begins_with("dlc_data/") \
		or lower.begins_with("cutin/") \
		or lower.begins_with("1.4.0/") \
		or lower.begins_with("picture/stand_") \
		or lower.begins_with("picture/battle_")
	if not is_dense_scene:
		return
	var ext := norm.get_extension()
	if ext.is_empty():
		return
	var base := norm.left(norm.length() - ext.length() - 1)
	if lower.begins_with("picture/stand_") and not lower.ends_with("_eye." + ext.to_lower()) \
			and not lower.ends_with("_kuchi." + ext.to_lower()) and not lower.ends_with("_mayu." + ext.to_lower()):
		for suffix in ["_eye", "_kuchi"]:
			var overlay_path := "%s%s.%s" % [base, suffix, ext]
			if not assets.has_cached(overlay_path, "texture") and assets.has_texture_candidate(overlay_path):
				assets.prefetch_texture_async(overlay_path)
	var digit_start := base.length()
	while digit_start > 0:
		var ch := base.unicode_at(digit_start - 1)
		if ch >= 48 and ch <= 57:
			digit_start -= 1
		else:
			break
	if digit_start < base.length():
		var digits := base.substr(digit_start)
		var next_val := digits.to_int() + 1
		var fmt := "%%0%dd" % digits.length()
		var next_path := "%s%s.%s" % [base.left(digit_start), fmt % next_val, ext]
		if not assets.has_cached(next_path, "texture") and assets.has_texture_candidate(next_path):
			assets.prefetch_texture_async(next_path)


## WOLF action 3 cancels not-yet-started queued actions but never mutates the visible picture.
func _reset_delayed_pictures(number: int, args: Array, flags: Dictionary = {}) -> void:
	var endpoint := _arg(args, 0, number) if bool(flags.get("has_span", false)) and not args.is_empty() else number
	_reset_pending_for_picture_range(number, endpoint)


func _reset_pending_for_picture_range(number: int, endpoint: int) -> void:
	_delay_queue.reset_range(mini(number, endpoint), maxi(number, endpoint))


func _activate_delayed_pictures() -> void:
	var due := _delay_queue.pop_due()
	for entry in due:
		var action := int(entry.get("action", 0))
		var number := int(entry.get("number", 0))
		var file := str(entry.get("file", ""))
		var text := str(entry.get("text", ""))
		var args: Array = entry.get("args", [])
		var anchor := int(entry.get("anchor", 0))
		var kind := int(entry.get("kind", -1))
		var animate: Array = entry.get("animate", [])
		var flags: Dictionary = entry.get("flags", {})
		if bool(entry.get("track", false)):
			track_picture(number, action, file, text, args, anchor, kind, animate, flags, false)
		else:
			draw_picture(number, action, file, text, args, anchor, kind, animate, flags, false)


## WOLF Process Time is the only transition duration. animate[0] is the Delay field,
## so it must never be used as a fallback duration.
func _transition_duration(args: Array) -> int:
	return clampi(_arg(args, 0, 0), 0, FADE_MAX)


static func _pose_geometry_differs(a: Dictionary, b: Dictionary) -> bool:
	for key in ["x", "y", "scale", "scale_y", "angle"]:
		if int(a.get(key, 0)) != int(b.get(key, 0)):
			return true
	return false


static func _pose_differs(a: Dictionary, b: Dictionary) -> bool:
	if _pose_geometry_differs(a, b):
		return true
	return int(a.get("opacity", 255)) != int(b.get("opacity", 255))


func tick() -> void:
	if _visual_interp_enabled and not _visual_step_prepared:
		begin_visual_step()
	_visual_step_prepared = false
	_activate_delayed_pictures()
	if _animating_slots.is_empty():
		return
	# Finished slots are removed while iterating, so the slot set is copied into a
# reusable buffer instead of allocating a key array every frame.
	_animating_scratch.clear()
	for raw_number in _animating_slots:
		_animating_scratch.append(int(raw_number))
	for number in _animating_scratch:
		if not _states.has(number):
			_animating_slots.erase(number)
			continue
		var state: Dictionary = _states[number]
		if _state_animating(state):
			_advance_picture(number)
		else:
			_animating_slots.erase(number)


func has_active_animations() -> bool:
	if _tint_elapsed < _tint_duration:
		return true
	if not _delay_queue.is_empty():
		return true
	return not _animating_slots.is_empty()


func _state_animating(state: Dictionary) -> bool:
	if state.is_empty():
		return false
	if bool(state.get("hidden", false)):
		return bool(state.get("erase_after", false)) and state.get("transition", null) != null
	if int(state.get("fade", 0)) > 0:
		return true
	for key in ["transition", "tone_transition", "shake", "breath"]:
		if state.get(key, null) != null:
			return true
	var zoom: Variant = state.get("zoom", null)
	if zoom is Dictionary and int((zoom as Dictionary).get("elapsed", 0)) < int((zoom as Dictionary).get("duration", 0)):
		return true
	var pattern: Variant = state.get("pattern", null)
	if pattern is Dictionary and not bool((pattern as Dictionary).get("done", false)):
		return true
	return not (state.get("effects", []) as Array).is_empty()


func _advance_picture(number: int) -> void:
	var state: Dictionary = _states[number]
	state["age"] = int(state["age"]) + 1
	var tr: Variant = state.get("transition", null)
	if tr != null:
		var transition: Dictionary = tr
		transition["age"] = int(transition["age"]) + 1
		var duration := maxi(1, int(transition["duration"]))
		if int(transition["age"]) >= duration:
			state["current"] = transition["to"].duplicate()
			state["transition"] = null
			if bool(state.get("erase_after", false)):
				_free_picture(number)
				_cmds.erase(number)
				return
		else:
			state["current"] = _lerp_pose(transition["from"], transition["to"], int(transition["age"]), duration)
	var tone_tr: Variant = state.get("tone_transition", null)
	if tone_tr != null:
		var tt: Dictionary = tone_tr
		tt["age"] = int(tt["age"]) + 1
		var t_dur := maxi(1, int(tt["duration"]))
		if int(tt["age"]) >= t_dur:
			state["tone"] = (tt["to"] as Array).duplicate()
			state["tone_transition"] = null
		else:
			var frac := float(tt["age"]) / float(t_dur)
			var t_from: Array = tt["from"]
			var t_to: Array = tt["to"]
			state["tone"] = [
				int(round(lerpf(float(t_from[0]), float(t_to[0]), frac))),
				int(round(lerpf(float(t_from[1]), float(t_to[1]), frac))),
				int(round(lerpf(float(t_from[2]), float(t_to[2]), frac))),
			]
	var fade := int(state.get("fade", 0))
	if fade > 0:
		var elapsed := int(state["age"]) - int(state.get("fade_start", 0))
		var from_alpha := int(state.get("fade_from", 255))
		var to_alpha := int(state["target"].get("opacity", 255))
		var t := clampf(float(elapsed) / float(fade), 0.0, 1.0)
		state["current"]["opacity"] = int(round(lerpf(from_alpha, to_alpha, t)))
		if elapsed >= fade:
			state["fade"] = 0
	_effects.tick_effects(state)
	_states[number] = state
	_sync_animating_slot(number)
	_sync_system_ui_slot(number)
	_render_picture(number)


func _lerp_pose(from: Dictionary, to: Dictionary, age: int, duration: int) -> Dictionary:
	var out: Dictionary = {}
	for key in to.keys():
		if key in ["x", "y", "scale", "scale_y", "angle", "opacity"]:
			out[key] = int(round(lerpf(float(from.get(key, to[key])), float(to[key]), float(age) / float(duration))))
		else:
			out[key] = to[key]
	return out


func _render_picture(number: int) -> void:
	_hit_rect_cache.erase(number)
	if _defer_render:
		_dirty_render_slots[number] = true
		return
	_render_picture_now(number)


var _profile_enabled := OS.get_environment("LWSMF_PROFILE") == "1" or OS.get_environment("LWsmf_PROFILE") == "1"
var _profile_render_now_count := 0

func _render_picture_now(number: int) -> void:
	if _profile_enabled:
		_profile_render_now_count += 1
	var node: Control = _pictures.get(number, null)
	var state: Dictionary = _states.get(number, {})
	if node == null or not is_instance_valid(node) or state.is_empty():
		return
	node.z_index = SCREEN_TINT_UI_PICTURE_Z if _is_screen_tint_ui(number) else 0
	if bool(state.get("hidden", false)):
		node.visible = false
		_clear_visual_slot(number)
		return
	var pose: Dictionary = state["current"]
	var scale_x_pct := int(pose.get("scale", 100))
	var scale_y_pct := int(pose.get("scale_y", 100))
	if scale_x_pct == 0 or scale_y_pct == 0:
		node.visible = false
		_clear_visual_slot(number)
		return
	if int(pose.get("opacity", 255)) > 0 and _trimmed_texture_slots.has(number):
		_restore_trimmed_slot(number)
	node.visible = not (_cg_ui_hidden and _is_screen_tint_ui(number)) \
		and not (_system_ui_capture_hidden and number >= 12000 and number <= 12599)
	var base: Vector2 = _base_sizes.get(number, state.get("base_size", Vector2.ZERO))
	var scale_x := absf(float(scale_x_pct)) / 100.0
	var scale_y := absf(float(scale_y_pct)) / 100.0
	var size := base * Vector2(scale_x, scale_y)
	var position := _anchored_position(int(pose.get("anchor", 0)), int(pose["x"]), int(pose["y"]),
		size, scale_x_pct, scale_y_pct)
	var zoom: Variant = state.get("zoom", null)
	if zoom != null:
		var z: Dictionary = zoom
		var k := maxf(0.0, _PictureEffects.zoom_percent(z) / 100.0)
		var centre := Vector2(float(z.get("centre", [0, 0])[0]), float(z.get("centre", [0, 0])[1]))
		position = centre + (position - centre) * k
		size *= k
	var breath: Variant = state.get("breath", null)
	if breath != null:
		var growth := _PictureEffects.breath_growth(breath)
		var next_size := size * Vector2(maxf(0.0, 1.0 + growth.x / 100.0), maxf(0.0, 1.0 + growth.y / 100.0))
		position -= (next_size - size) * 0.5
		size = next_size
	position += _PictureEffects.effect_offset(state)
	var xform := _compute_slot_transform(position, size, scale_x_pct, scale_y_pct, int(pose.get("angle", 0)))
	node.size = xform["size"]
	node.position = xform["position"]
	node.pivot_offset = xform["pivot_offset"]
	node.scale = xform["scale"]
	node.rotation = float(xform["rotation"])
	var is_save_arrow := bool(node.get_meta("save_page_arrow", false))
	if not is_save_arrow and (number == 12004 or number == 12005):
		is_save_arrow = _is_save_page_arrow_file(number)
	# Save-page arrows draw under ADD blend over light backgrounds and wash out; force normal alpha mix.
	var blend := 0 if is_save_arrow else int(pose.get("blend", 0))
	var tint := _effects.tone_color(state)
	if is_save_arrow and _save_arrow_hover_slot == number:
		node.scale *= 1.15
		tint.r = minf(1.0, tint.r * 1.22)
		tint.g = minf(1.0, tint.g * 1.22)
		tint.b = minf(1.0, tint.b * 1.22)
	tint.a = clampf(float(pose.get("opacity", 255)) / 255.0, 0.0, 1.0)
	node.modulate = tint
	_apply_pattern_cell(node, state)
	_effects.apply_blend(node, blend)
	if node.visible:
		_record_rendered_visual(number, node)
	else:
		_clear_visual_slot(number)


## Save-page arrows are drawn as system graphics; only those slots need the file
## name check, so the command table is only consulted for them.
func _is_save_page_arrow_file(number: int) -> bool:
	var cmd: Dictionary = _cmds.get(number, {})
	if cmd.is_empty():
		return false
	return str(cmd.get("file", "")).strip_edges().to_upper() in SAVE_ARROW_FILES


func _update_text_picture(holder: Control, text: String) -> bool:
	if holder.get_child_count() != 1:
		return false
	var child := holder.get_child(0)
	if not (child is _PictureTextLayout.PictureTextLabel):
		return false
	var label := child as _PictureTextLayout.PictureTextLabel
	var layout := _measure_text(text)
	var size: Vector2 = layout["size"]
	label.text = layout["text"]
	label.runs = layout["runs"]
	label.position = Vector2.ZERO
	label.size = size
	label.add_theme_font_size_override("font_size", int(layout["font_size"]))
	label.queue_redraw()
	holder.set_meta("base_size", size)
	holder.size = size
	return true


func has_visible_hit_in_slots(slots: Array[int], point: Vector2) -> bool:
	for slot in slots:
		if not _cmds.has(slot) or not is_picture_visible(slot):
			continue
		var rect := _hit_rect(slot)
		if rect.size.x > 0.0 and rect.size.y > 0.0 and rect.has_point(point):
			return true
	return false


static func _is_hud_tint_ui_slot(number: int) -> bool:
	return number == HUD_TOP_SLOT_MIN \
		or (number >= 6100 and number <= 6299) \
		or (number >= 10000 and number <= 10199)


static func _is_screen_tint_ui(number: int) -> bool:
	return _is_hud_tint_ui_slot(number) or number >= 12000


func _apply_pattern_cell(node: Control, state: Dictionary) -> void:
	var atlas: Variant = node.get_meta("pattern_atlas", null) if node.has_meta("pattern_atlas") else null
	if atlas == null or not (atlas is AtlasTexture):
		return
	var atlas_tex := atlas as AtlasTexture
	if atlas_tex.atlas == null:
		return
	var columns := maxi(1, int(node.get_meta("split_columns", 1)))
	var rows := maxi(1, int(node.get_meta("split_rows", 1)))
	var pattern: Variant = state.get("pattern", null)
	var cell := int(state.get("pattern_index", 1))
	if pattern != null:
		cell = int(pattern.get("cell", cell))
	var region := _cell_region(atlas_tex.atlas.get_size(), columns, rows, cell)
	if atlas_tex.region != region:
		atlas_tex.region = region


## Opcode 290. Args: [head, duration, lo, hi, v1, v2, v3]; inclusive range.
func effect(kind: int, duration: int, args: Array) -> bool:
	if kind < 0 or kind > 10 or kind == 6 or args.size() < 4:
		return false
	var lo := mini(int(args[2]), int(args[3]))
	var hi := maxi(int(args[2]), int(args[3]))
	var targets: Array = []
	for number in _cmds.keys():
		if int(number) >= lo and int(number) <= hi:
			targets.append(int(number))
	if targets.is_empty():
		return false
	for number in targets:
		var state: Dictionary = _states.get(number, {})
		if state.is_empty():
			var cmd: Dictionary = _cmds[number]
			state = _new_state(cmd.get("args", []), int(cmd.get("anchor", 0)), _base_sizes.get(number, Vector2.ZERO), cmd.get("flags", {}))
		_effects.apply_effect(state, kind, duration, args)
		_states[number] = state
		_sync_animating_slot(number)
		_sync_system_ui_slot(number)
		_render_picture(number)
	return true


func picture_count() -> int:
	return _pictures.size()


func dump_pictures(write_file: bool = true) -> String:
	flush_renders()
	if _visual_interp_enabled:
		apply_visual_interpolation(1.0)
	var numbers: Array = _cmds.keys()
	numbers.sort()
	var lines := PackedStringArray(["number | file | kind | anchor | blend | tone | corr | opacity | rect | resolved | tex_size | hd_scale | split | base_size | scale"])
	for number in numbers:
		var cmd: Dictionary = _cmds[number]
		var st: Dictionary = _states.get(number, {})
		if bool(st.get("hidden", false)):
			continue
		var raw_file := str(cmd.get("file", ""))
		var file_label := raw_file
		if file_label.is_empty():
			var text_preview := str(cmd.get("text", "")).replace("\n", " ")
			file_label = "<text:%s>" % (text_preview.left(24) + ("..." if text_preview.length() > 24 else ""))
		var kind := int(cmd.get("kind", -1))
		var args: Array = cmd.get("args", [])
		var cur: Dictionary = st.get("current", {}) if st.get("current", null) is Dictionary else {}
		var anchor := int(cur.get("anchor", cmd.get("anchor", 0)))
		var blend := int(cur.get("blend", 0))
		var tone_arr: Array = st.get("tone", [100, 100, 100]) if st.get("tone", null) is Array else [100, 100, 100]
		var corr_arr: Array = st.get("color_corr", [0, 0, 0]) if st.get("color_corr", null) is Array else [0, 0, 0]
		var tone_s := "%d,%d,%d" % [
			int(tone_arr[0]) if tone_arr.size() > 0 else 100,
			int(tone_arr[1]) if tone_arr.size() > 1 else 100,
			int(tone_arr[2]) if tone_arr.size() > 2 else 100,
		]
		var corr_s := "%d,%d,%d" % [
			int(corr_arr[0]) if corr_arr.size() > 0 else 0,
			int(corr_arr[1]) if corr_arr.size() > 1 else 0,
			int(corr_arr[2]) if corr_arr.size() > 2 else 0,
		]
		var opacity := int(cur.get("opacity", st.get("opacity", 255)))
		var rect := Rect2()
		var node: Variant = _pictures.get(number, null)
		if node is Control and is_instance_valid(node):
			var ctrl := node as Control
			rect = Rect2(ctrl.position, ctrl.size)
		var resolved_str := "-"
		var tex_size_str := "-"
		var hd_scale_str := "1.00"
		if not raw_file.is_empty() and not raw_file.strip_edges().begins_with("<"):
			if assets == null:
				resolved_str = "MISSING"
			else:
				var res_path := assets.resolve(raw_file, "texture")
				if res_path.is_empty():
					resolved_str = "MISSING"
				else:
					var root := assets.root_dir.replace("\\", "/").rstrip("/")
					var norm_res := res_path.replace("\\", "/")
					if not root.is_empty() and norm_res.begins_with(root + "/"):
						resolved_str = norm_res.substr(root.length() + 1)
					else:
						resolved_str = _CrashFlightRecorder.redact_text(res_path)
				if _trimmed_texture_slots.has(number):
					tex_size_str = "trimmed"
				elif node != null and is_instance_valid(node) and node.has_meta("texture_rect"):
					var tr_var: Variant = node.get_meta("texture_rect", null)
					if tr_var is TextureRect and is_instance_valid(tr_var) and (tr_var as TextureRect).texture != null:
						var cur_tex: Texture2D = (tr_var as TextureRect).texture
						if cur_tex is AtlasTexture and (cur_tex as AtlasTexture).atlas != null:
							cur_tex = (cur_tex as AtlasTexture).atlas
						var ts := cur_tex.get_size()
						tex_size_str = "%dx%d" % [int(round(ts.x)), int(round(ts.y))]
				hd_scale_str = "%.2f" % assets.hd_scale(raw_file)
		var split_str := "%dx%d" % [maxi(1, _arg(args, 1, 1)), maxi(1, _arg(args, 2, 1))]
		var base: Vector2 = _base_sizes.get(number, st.get("base_size", Vector2.ZERO))
		var base_size_str := "%dx%d" % [int(round(base.x)), int(round(base.y))]
		var scale_str := "%d,%d" % [int(cur.get("scale", 100)), int(cur.get("scale_y", 100))]
		lines.append("%d | %s | %d | %d | %d | %s | %s | %d | %s | %s | %s | %s | %s | %s | %s" % [
			int(number), file_label, kind, anchor, blend, tone_s, corr_s, opacity, str(rect),
			resolved_str, tex_size_str, hd_scale_str, split_str, base_size_str, scale_str
		])
	var text := _CrashFlightRecorder.redact_text("\n".join(lines))
	print("[PictureDump]\n%s" % text)
	if write_file:
		var f := FileAccess.open("user://picture_dump.txt", FileAccess.WRITE)
		if f != null:
			f.store_string(text + "\n")
			f.close()
	return text


func clear_sysgraphic_cache() -> void:
	if _shapes != null:
		_shapes.clear_cache()


func _is_slot_hidden_for_trim(number: int, node: Control) -> bool:
	var state: Dictionary = _states.get(number, {})
	if state.is_empty():
		return not node.visible
	if bool(state.get("hidden", false)):
		return true
	var pose: Dictionary = state.get("current", {}) if state.get("current", null) is Dictionary else {}
	if int(pose.get("opacity", 255)) <= 0:
		return true
	if int(pose.get("scale", 100)) == 0 or int(pose.get("scale_y", 100)) == 0:
		return true
	return not node.visible


## Drop hidden raster textures while preserving _cmds/_states so AssetDB can reclaim GPU/RAM.
func trim_hidden_textures_for_background() -> int:
	var trimmed := 0
	for raw_num in _pictures.keys():
		var number := int(raw_num)
		if _trimmed_texture_slots.has(number):
			continue
		var node: Control = _pictures[number]
		if node == null or not is_instance_valid(node):
			continue
		if not node.has_meta("texture_rect") or not node.has_meta("resolved_file"):
			continue
		if not _is_slot_hidden_for_trim(number, node):
			continue
		var resolved_file := str(node.get_meta("resolved_file", ""))
		var rect_var: Variant = node.get_meta("texture_rect", null)
		if resolved_file.is_empty() or not (rect_var is TextureRect) or not is_instance_valid(rect_var):
			continue
		var rect := rect_var as TextureRect
		rect.texture = null
		if node.has_meta("pattern_atlas"):
			var atlas_var: Variant = node.get_meta("pattern_atlas", null)
			if atlas_var is AtlasTexture:
				(atlas_var as AtlasTexture).atlas = null
		_trimmed_texture_slots[number] = resolved_file
		trimmed += 1
	return trimmed


func _restore_trimmed_slot(number: int) -> bool:
	if not _trimmed_texture_slots.has(number):
		return false
	var resolved_file := str(_trimmed_texture_slots[number])
	var node: Control = _pictures.get(number, null)
	if node == null or not is_instance_valid(node):
		_trimmed_texture_slots.erase(number)
		return false
	var rect_var: Variant = node.get_meta("texture_rect", null) if node.has_meta("texture_rect") else null
	if not (rect_var is TextureRect) or not is_instance_valid(rect_var):
		_trimmed_texture_slots.erase(number)
		return false
	if assets == null or resolved_file.is_empty():
		return false
	var tex := assets.texture(resolved_file)
	if tex == null:
		return false
	var rect := rect_var as TextureRect
	var columns := maxi(1, int(node.get_meta("split_columns", 1)))
	var rows := maxi(1, int(node.get_meta("split_rows", 1)))
	var art_scale := assets.hd_scale(resolved_file) if assets != null else 1.0
	var restored_base := _texture_cell_size(tex, columns, rows, art_scale)
	node.set_meta("base_size", restored_base)
	_base_sizes[number] = restored_base
	if _states.has(number):
		_states[number]["base_size"] = restored_base
	_hit_rect_cache.erase(number)
	if columns > 1 or rows > 1:
		var atlas: AtlasTexture = null
		if node.has_meta("pattern_atlas") and node.get_meta("pattern_atlas") is AtlasTexture:
			atlas = node.get_meta("pattern_atlas") as AtlasTexture
		else:
			atlas = AtlasTexture.new()
			node.set_meta("pattern_atlas", atlas)
		atlas.atlas = tex
		rect.texture = atlas
		var state: Dictionary = _states.get(number, {})
		if not state.is_empty():
			_apply_pattern_cell(node, state)
		else:
			atlas.region = _cell_region(tex.get_size(), columns, rows, 1)
	else:
		rect.texture = tex
	_trimmed_texture_slots.erase(number)
	return true


func restore_trimmed_textures() -> int:
	if _trimmed_texture_slots.is_empty():
		return 0
	var slots := _trimmed_texture_slots.keys()
	var restored := 0
	for raw_num in slots:
		if _restore_trimmed_slot(int(raw_num)):
			restored += 1
	return restored


func trimmed_texture_count() -> int:
	return _trimmed_texture_slots.size()


func clear_pictures() -> void:
	for number in _pictures.keys():
		var node: Control = _pictures[number]
		if is_instance_valid(node):
			var parent := node.get_parent()
			if parent != null:
				parent.remove_child(node)
			node.queue_free()
	_pictures.clear()
	_cmds.clear()
	_base_sizes.clear()
	_states.clear()
	_animating_slots.clear()
	_visible_system_ui_slots.clear()
	_dirty_render_slots.clear()
	_hit_rect_cache.clear()
	_trimmed_texture_slots.clear()
	_prev_visual.clear()
	_curr_visual.clear()
	_interp_slots.clear()
	_snap_visual_slots.clear()
	_visual_step_prepared = false
	_system_ui_capture_hidden = false
	_dirty_band_sort = false
	_delay_queue.clear()
	_polled_hit_slots.clear()
	_last_polled_hit_slots.clear()
	_hit_match_this_frame = false
	_last_frame_hit_match = false
	_save_arrow_hover_slot = 0


func picture_text(number: int) -> String:
	if not _cmds.has(number):
		return ""
	return str(_cmds[number].get("text", ""))


func picture_file(number: int) -> String:
	if not _cmds.has(number):
		return ""
	return str(_cmds[number].get("file", ""))


## Snapshot of live picture slots in ascending slot-number order for SaveState serialization.
func picture_snapshots() -> Array:
	var out: Array = []
	var numbers: Array = _cmds.keys()
	numbers.sort()
	for number in numbers:
		var st: Dictionary = _states.get(number, {})
		if bool(st.get("erase_after", false)) or bool(st.get("hidden", false)):
			continue
		var cmd: Dictionary = _cmds[number].duplicate(true)
		cmd["number"] = number
		# Replace raw opcode-150 sentinel blend (15 = keep previous) with resolved blend (0..3).
		var snap_flags: Variant = cmd.get("flags", null)
		if snap_flags is Dictionary:
			var fdict := (snap_flags as Dictionary).duplicate()
			var cur_pose: Variant = st.get("current", null)
			var resolved_blend := int((cur_pose as Dictionary).get("blend", 0)) if cur_pose is Dictionary else int(fdict.get("blend", 0))
			if resolved_blend >= 1 and resolved_blend <= 3:
				fdict["blend"] = resolved_blend
			else:
				fdict.erase("blend")
			if fdict.is_empty():
				cmd.erase("flags")
			else:
				cmd["flags"] = fdict
		if not st.is_empty():
			var tone: Array = (st.get("tone", [100, 100, 100]) as Array).duplicate()
			cmd["tone"] = tone
			if not bool(st.get("zero_tone_hidden", false)):
				var args: Array = cmd.get("args", [])
				var has_tone_flag := (_arg(args, 10, 0) & _WolfConst.PIC_FLAG_TONE_MASK) != 0
				if has_tone_flag or tone != [100, 100, 100]:
					while args.size() <= 15:
						args.append(100 if args.size() >= 13 else 0)
					args[10] = int(args[10]) | _WolfConst.PIC_FLAG_TONE_MASK
					args[13] = int(tone[0]) if tone.size() > 0 else 100
					args[14] = int(tone[1]) if tone.size() > 1 else 100
					args[15] = int(tone[2]) if tone.size() > 2 else 100
					cmd["args"] = args
			var fx_state := {}
			var raw_corr: Variant = st.get("color_corr", [0, 0, 0])
			if raw_corr is Array and (raw_corr as Array).size() >= 3:
				var corr_arr: Array = raw_corr
				var norm_corr := [int(corr_arr[0]), int(corr_arr[1]), int(corr_arr[2])]
				if norm_corr != [0, 0, 0]:
					fx_state["color_corr"] = norm_corr
			var raw_shift: Variant = st.get("shift", [0, 0])
			if raw_shift is Array and (raw_shift as Array).size() >= 2:
				var shift_arr: Array = raw_shift
				var norm_shift := [int(shift_arr[0]), int(shift_arr[1])]
				if norm_shift != [0, 0]:
					fx_state["shift"] = norm_shift
			for fx_key in ["shake", "zoom", "breath", "pattern"]:
				if st.get(fx_key, null) is Dictionary:
					fx_state[fx_key] = (st[fx_key] as Dictionary).duplicate(true)
			var persistent_effects: Array = []
			for eff in st.get("effects", []):
				if eff is Dictionary and int(eff.get("kind", 0)) == 5:
					persistent_effects.append((eff as Dictionary).duplicate(true))
			if not persistent_effects.is_empty():
				fx_state["effects"] = persistent_effects
			if not fx_state.is_empty():
				cmd["effects_290"] = fx_state
		out.append(cmd)
	return out


func restore_pictures(entries: Array) -> void:
	var t0 := Time.get_ticks_usec() if _profile_enabled else 0
	var render_before := _profile_render_now_count
	clear_pictures()
	var t1 := Time.get_ticks_usec() if _profile_enabled else 0
	_defer_band_sort = true
	_restoring_snapshot = true
	set_defer_render(true)
	# Isolate per-entry replay in a helper so any malformed entry error still unwinds the
	# render/sort deferral flags cleanly instead of wedging future draws.
	var stats: Variant = _restore_pictures_inner(entries)
	var t2 := Time.get_ticks_usec() if _profile_enabled else 0
	_restoring_snapshot = false
	_defer_band_sort = false
	var band := layer(LAYER_SCENE_PICTURE)
	if band != null and is_instance_valid(band) and not entries.is_empty():
		_sort_band_by_number(band)
	var t3 := Time.get_ticks_usec() if _profile_enabled else 0
	set_defer_render(false)
	var t4 := Time.get_ticks_usec() if _profile_enabled else 0
	if _visual_interp_enabled:
		for raw_slot in _curr_visual.keys():
			_prev_visual[raw_slot] = _curr_visual[raw_slot]
		_interp_slots.clear()
		_snap_visual_slots.clear()
	if _profile_enabled:
		var tex_hits := int((stats as Dictionary).get("tex_hits", 0)) if stats is Dictionary else 0
		var tex_misses := int((stats as Dictionary).get("tex_misses", 0)) if stats is Dictionary else 0
		print("[LOAD_PROFILE_STAGE] entries=%d render_now=%d tex_hits=%d tex_misses=%d T5_clear_ms=%.3f T5_draw_ms=%.3f T5_sort_ms=%.3f T5_flush_ms=%.3f T5_total_ms=%.3f" % [
			entries.size(),
			_profile_render_now_count - render_before,
			tex_hits,
			tex_misses,
			float(t1 - t0) / 1000.0,
			float(t2 - t1) / 1000.0,
			float(t3 - t2) / 1000.0,
			float(t4 - t3) / 1000.0,
			float(t4 - t0) / 1000.0,
		])


func _restore_pictures_inner(entries: Array) -> Dictionary:
	var tex_misses := 0
	var tex_hits := 0
	for entry in entries:
		if not entry is Dictionary:
			continue
		var cmd: Dictionary = entry
		var number := int(cmd.get("number", 0))
		var file_str := str(cmd.get("file", ""))
		if _profile_enabled and not file_str.is_empty() and not file_str.begins_with("<") and assets != null:
			if assets.has_cached(file_str, "texture"):
				tex_hits += 1
			else:
				tex_misses += 1
		var raw_args: Variant = cmd.get("args", null)
		var restored_args: Array = []
		if raw_args is Array:
			restored_args = (raw_args as Array).duplicate()
		elif raw_args is PackedInt32Array:
			restored_args = Array(raw_args as PackedInt32Array)
		if restored_args.size() > 0:
			restored_args[0] = 0
		var raw_flags: Variant = cmd.get("flags", null)
		var restored_flags: Dictionary = raw_flags if raw_flags is Dictionary else {}
		var raw_animate: Variant = cmd.get("animate", null)
		var restored_animate: Array = []
		if raw_animate is Array:
			restored_animate = raw_animate as Array
		elif raw_animate is PackedInt32Array:
			restored_animate = Array(raw_animate as PackedInt32Array)
		draw_picture(number, 0, file_str,
			str(cmd.get("text", "")), restored_args, int(cmd.get("anchor", 0)), int(cmd.get("kind", -1)),
			restored_animate, restored_flags, false)
		if _states.has(number):
			var st: Dictionary = _states[number]
			var changed := false
			var snap_tone = cmd.get("tone", null)
			if snap_tone is Array and (snap_tone as Array).size() >= 3 and not bool(st.get("zero_tone_hidden", false)):
				st["tone"] = [int(snap_tone[0]), int(snap_tone[1]), int(snap_tone[2])]
				changed = true
			var fx_state = cmd.get("effects_290", null)
			if fx_state is Dictionary:
				var fxd: Dictionary = fx_state
				var raw_corr: Variant = fxd.get("color_corr", null)
				if raw_corr is Array and (raw_corr as Array).size() >= 3:
					var corr_arr: Array = raw_corr
					st["color_corr"] = [int(corr_arr[0]), int(corr_arr[1]), int(corr_arr[2])]
					changed = true
				var raw_shift: Variant = fxd.get("shift", null)
				if raw_shift is Array and (raw_shift as Array).size() >= 2:
					var shift_arr: Array = raw_shift
					st["shift"] = [int(shift_arr[0]), int(shift_arr[1])]
					changed = true
				for fx_key in ["shake", "zoom", "breath", "pattern"]:
					if fxd.get(fx_key, null) is Dictionary:
						st[fx_key] = (fxd[fx_key] as Dictionary).duplicate(true)
						changed = true
				if fxd.get("effects", null) is Array:
					st["effects"] = (fxd["effects"] as Array).duplicate(true)
					changed = true
				if changed:
					_PictureEffects.sync_zero_tone_visibility(st)
			if changed:
				_states[number] = st
				_sync_animating_slot(number)
				_sync_system_ui_slot(number)
				_hit_rect_cache.erase(number)
				_dirty_render_slots[number] = true
	return {"tex_hits": tex_hits, "tex_misses": tex_misses}

extends RefCounted

const _Layout := preload("res://presentation_gd/PictureTextLayout.gd")
const RASTER_TARGET := 48
const TEXT_TARGET := 48
const RASTER_CAP := 96
const TEXT_CAP := 96
const WINDOW_CAP := 64
const SLOT_META := [&"resolved_file", &"split_columns", &"split_rows", &"pattern_atlas",
	&"base_size", &"save_page_arrow", &"slot_id"]

var raster: Array[Control] = []
var text: Array[Control] = []
var window_nine: Array[Control] = []
var window_rect: Array[Control] = []
var warming := false
var _last_frame := -1


var _raster_target := RASTER_TARGET
var _trim_suppressed := false


func set_mobile_low_memory(low_mem: bool) -> void:
	_raster_target = 24 if low_mem else RASTER_TARGET
	_trim_suppressed = low_mem


func arm(allow: bool = true) -> void:
	if not allow or _trim_suppressed:
		warming = false
		return
	warming = raster.size() < _raster_target or text.size() < TEXT_TARGET


func warm_step() -> void:
	# Multiple simulation ticks can share a presentation frame.
	var frame := Engine.get_process_frames()
	if frame == _last_frame:
		return
	_last_frame = frame
	for i in mini(4, _raster_target - raster.size()):
		raster.append(_new_raster())
	for i in mini(4, TEXT_TARGET - text.size()):
		text.append(_new_text())
	arm()


static func _new_holder() -> Control:
	var holder := Control.new()
	holder.mouse_filter = Control.MOUSE_FILTER_IGNORE
	return holder


static func _new_raster() -> Control:
	var holder := _new_holder()
	var rect := TextureRect.new()
	rect.expand_mode = TextureRect.EXPAND_IGNORE_SIZE
	rect.stretch_mode = TextureRect.STRETCH_SCALE
	rect.mouse_filter = Control.MOUSE_FILTER_IGNORE
	rect.use_parent_material = true
	holder.add_child(rect)
	rect.set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
	holder.set_meta(&"texture_rect", rect)
	return holder


static func _new_text() -> Control:
	var holder := _new_holder()
	var label := _Layout.PictureTextLabel.new()
	label.mouse_filter = Control.MOUSE_FILTER_IGNORE
	label.use_parent_material = true
	holder.add_child(label)
	return holder


static func _new_window_rect() -> Control:
	var holder := _new_holder()
	var rect := TextureRect.new()
	rect.expand_mode = TextureRect.EXPAND_IGNORE_SIZE
	rect.stretch_mode = TextureRect.STRETCH_SCALE
	rect.mouse_filter = Control.MOUSE_FILTER_IGNORE
	rect.use_parent_material = true
	holder.add_child(rect)
	rect.set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
	return holder


static func _new_window_nine() -> Control:
	var holder := _new_holder()
	var nine := NinePatchRect.new()
	nine.draw_center = true
	nine.axis_stretch_horizontal = NinePatchRect.AXIS_STRETCH_MODE_STRETCH
	nine.axis_stretch_vertical = NinePatchRect.AXIS_STRETCH_MODE_STRETCH
	nine.mouse_filter = Control.MOUSE_FILTER_IGNORE
	nine.use_parent_material = true
	var corner := UiSkin.WINDOW_CORNER
	nine.patch_margin_left = corner
	nine.patch_margin_top = corner
	nine.patch_margin_right = corner
	nine.patch_margin_bottom = corner
	holder.add_child(nine)
	nine.set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
	return holder


func acquire(number: int, is_raster: bool, is_text: bool) -> Control:
	var holder: Control
	if is_raster:
		holder = _new_raster() if raster.is_empty() else raster.pop_back()
	elif is_text:
		holder = _new_text() if text.is_empty() else text.pop_back()
	else:
		holder = _new_holder()
	holder.name = "Pic%d" % number
	holder.set_meta(&"slot_id", number)
	return holder


func acquire_window(number: int, shapes: PictureShapes, sys_spec: Dictionary, texture: Texture2D,
		args: Array, assets: AssetDB, resolved_file: String) -> Control:
	var holder: Control
	if not sys_spec.is_empty():
		var shape := str(sys_spec.get("shape", ""))
		if shape != "CIRCLE" and shape != "TRI" and shape != "SQUARE_FRAME":
			var sw := maxi(0, int(args[1]) if args.size() > 1 else 0)
			var sh := maxi(0, int(args[2]) if args.size() > 2 else 0)
			if shape == "LINE" and sw > 0 and sh == 0:
				sh = 1
			var size := Vector2(maxi(1, sw), maxi(1, sh))
			holder = _new_window_rect() if window_rect.is_empty() else window_rect.pop_back()
			var rect := holder.get_child(0) as TextureRect
			rect.texture = shapes.sysgraphic_texture(sys_spec, int(size.x), int(size.y))
			rect.set_meta(&"window_size", size)
		else:
			holder = _new_holder()
			if (number == 12004 or number == 12005) and shape == "TRI":
				holder.set_meta(&"save_page_arrow", true)
			var win_child := shapes.build_window_node(sys_spec, texture, args, assets, resolved_file)
			holder.add_child(win_child)
			win_child.set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
	else:
		var sw := maxi(0, int(args[1]) if args.size() > 1 else 18)
		var sh := maxi(0, int(args[2]) if args.size() > 2 else 18)
		var win_size := Vector2(maxi(1, sw), maxi(1, sh))
		var win_tex := texture
		var skin_key := resolved_file if texture != null and not resolved_file.is_empty() else UiSkin.WINDOW_BASE
		if win_tex == null and assets != null:
			win_tex = assets.texture(UiSkin.WINDOW_BASE)
			skin_key = UiSkin.WINDOW_BASE
		var art_scale := assets.hd_scale(skin_key) if assets != null and win_tex != null else 1.0
		if art_scale <= 1.01:
			holder = _new_window_nine() if window_nine.is_empty() else window_nine.pop_back()
			var nine := holder.get_child(0) as NinePatchRect
			nine.texture = win_tex
			nine.set_meta(&"window_size", win_size)
		else:
			holder = _new_holder()
			var win_child := shapes.build_window_node(sys_spec, texture, args, assets, resolved_file)
			holder.add_child(win_child)
			win_child.set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
	holder.name = "Pic%d" % number
	holder.set_meta(&"slot_id", number)
	return holder


static func _reset(node: Control) -> void:
	node.material = null
	node.modulate = Color.WHITE
	node.self_modulate = Color.WHITE
	node.visible = true
	if node is TextureRect or node is NinePatchRect:
		node.set_offsets_preset(Control.PRESET_FULL_RECT)
	else:
		node.position = Vector2.ZERO
		node.size = Vector2.ZERO
	node.scale = Vector2.ONE
	node.rotation = 0.0
	node.pivot_offset = Vector2.ZERO
	node.z_index = 0


func recycle(holder: Control) -> void:
	var parent := holder.get_parent()
	if parent != null:
		parent.remove_child(holder)
	var child := holder.get_child(0) if holder.get_child_count() == 1 else null
	if holder.has_meta(&"texture_rect") and raster.size() < RASTER_CAP:
		(child as TextureRect).texture = null
		raster.append(holder)
	elif child is _Layout.PictureTextLabel and text.size() < TEXT_CAP:
		# Layouts own the shared runs array, including after a slot is erased.
		child.runs = []
		child.text = ""
		child.font_size = 20
		text.append(holder)
	elif child is NinePatchRect and window_nine.size() < WINDOW_CAP:
		(child as NinePatchRect).texture = null
		child.remove_meta(&"window_size")
		window_nine.append(holder)
	elif child is TextureRect and not holder.has_meta(&"texture_rect") and window_rect.size() < WINDOW_CAP:
		(child as TextureRect).texture = null
		child.remove_meta(&"window_size")
		window_rect.append(holder)
	else:
		holder.queue_free()
		return
	for key in SLOT_META:
		holder.remove_meta(key)
	_reset(holder)
	_reset(child)


func clear() -> void:
	warming = false
	for holder in raster:
		holder.free()
	for holder in text:
		holder.free()
	for holder in window_nine:
		holder.free()
	for holder in window_rect:
		holder.free()
	raster.clear()
	text.clear()
	window_nine.clear()
	window_rect.clear()

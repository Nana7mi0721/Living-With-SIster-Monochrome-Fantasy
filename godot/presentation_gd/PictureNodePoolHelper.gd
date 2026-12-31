extends RefCounted

const _Layout := preload("res://presentation_gd/PictureTextLayout.gd")
const RASTER_TARGET := 48
const TEXT_TARGET := 48
const RASTER_CAP := 64
const TEXT_CAP := 64
const SLOT_META := [&"resolved_file", &"split_columns", &"split_rows", &"pattern_atlas",
	&"base_size", &"save_page_arrow", &"slot_id"]

var raster: Array[Control] = []
var text: Array[Control] = []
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
	label.autowrap_mode = TextServer.AUTOWRAP_OFF
	label.add_theme_font_override(&"font", UiSkin.font())
	label.add_theme_constant_override(&"outline_size", 0)
	label.add_theme_color_override(&"font_color", Color(0, 0, 0, 0))
	holder.add_child(label)
	return holder


func acquire(number: int, is_raster: bool, is_text: bool) -> Control:
	var holder: Control
	if is_raster:
		holder = _new_raster() if raster.is_empty() else raster.pop_back()
	elif is_text:
		holder = _new_text() if text.is_empty() else text.pop_back()
		var label := holder.get_child(0) as _Layout.PictureTextLabel
		if label.get_theme_font(&"font") != UiSkin.font():
			label.add_theme_font_override(&"font", UiSkin.font())
	else:
		holder = _new_holder()
	holder.name = "Pic%d" % number
	holder.set_meta(&"slot_id", number)
	return holder


static func _reset(node: Control) -> void:
	node.material = null
	node.modulate = Color.WHITE
	node.self_modulate = Color.WHITE
	node.visible = true
	if node is TextureRect:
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
		child.remove_theme_font_size_override(&"font_size")
		child.add_theme_constant_override(&"outline_size", 0)
		child.add_theme_color_override(&"font_color", Color(0, 0, 0, 0))
		text.append(holder)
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
	raster.clear()
	text.clear()

class_name PictureSlotTrimHelper
extends RefCounted
## Packed commands, save-UI argument normalization, and texture trim/restore for PictureStage.

const _TextTokenizer := preload("res://presentation_gd/TextTokenizer.gd")

const STATUS_TEXT_SLOT_MIN := 300
const HUD_TOP_SLOT_MIN := 6000
const SYSTEM_UI_SLOT_MIN := 12000
const SYSTEM_UI_SLOT_MAX := 12599
const SAVE_PREVIEW_CARD_SLOT := 12502
const SAVE_ARROW_SLOTS: Array[int] = [12004, 12005]
const SAVE_ARROW_FILES: Array[String] = ["<TRI-LEFT>", "<TRI-RIGHT>"]
const UNCHANGED := -1000000

var _scene_viewport: SubViewport
var _last_redraw_frame: int = -1
var visible_system_ui_slots: Dictionary = {}  # 12000..12599 slot -> true when rect.size.x > 0
var trimmed_slots: Dictionary = {}            # number -> resolved_file
var _packed_args: Array = []
var _packed_anim: Array = []
var _packed_flags: Dictionary = {}
var _snapshot_pairs := PackedInt32Array()
var _snapshot_changes: Array[Vector2i]
var _snapshot_vm_id := 0
var _autosave_label := ""
var _align_autosave_label := false


func begin_picture_state_snapshot(stage: PictureStage, vm: VmController, pointer: Vector2) -> void:
	var size := stage._cmds.size() * 2
	var rebuild := _snapshot_pairs.size() != size or _snapshot_vm_id != vm.get_instance_id()
	if rebuild:
		_snapshot_pairs.resize(size)
	var i := 0
	var changes := 0
	for slot: int in stage._cmds:
		var state: Dictionary = stage._states.get(slot, PictureStage.EMPTY_DICT)
		var status := 0
		if not state.get("hidden", false):
			status = 2 if stage._hit_rect(slot).has_point(pointer) else 1
		if _snapshot_pairs[i] != slot:
			_snapshot_pairs[i] = slot
			rebuild = true
		if _snapshot_pairs[i + 1] != status:
			_snapshot_pairs[i + 1] = status
			if not rebuild:
				_snapshot_changes[changes] = Vector2i(slot, status)
				changes += 1
		i += 2
	if rebuild:
		vm.BeginFramePictureStateSnapshot(_snapshot_pairs, pointer.x, pointer.y)
		_snapshot_changes = vm.PictureStateSnapshotChanges()
		_snapshot_vm_id = vm.get_instance_id()
	else:
		vm.ReuseFramePictureStateSnapshot(changes, pointer.x, pointer.y)


static func merge_picture_state_polls(stage: PictureStage, slots: Array[int], matched: bool) -> void:
	for slot in slots:
		stage._polled_hit_slots[slot] = true
	stage._hit_match_this_frame = stage._hit_match_this_frame or matched


static func _copy_packed_range(out: Array, flat: PackedInt32Array, offsets: PackedInt32Array, index: int) -> void:
	var start := offsets[index]
	out.resize(maxi(0, offsets[index + 1] - start))
	for k in out.size():
		out[k] = flat[start + k]


func consume_packed_pictures(stage: PictureStage, packed: Dictionary, track_only: bool, suppress_ios_title_quit: bool) -> bool:
	var count := int(packed.get("count", 0))
	if count <= 0:
		return true
	var meta: PackedInt32Array = packed["meta"]
	var files: PackedStringArray = packed["files"]
	var texts: PackedStringArray = packed["texts"]
	var args_offsets: PackedInt32Array = packed["args_offsets"]
	var args_flat: PackedInt32Array = packed.get("args_flat", PackedInt32Array())
	var anim_offsets: PackedInt32Array = packed["anim_offsets"]
	var anim_flat: PackedInt32Array = packed.get("anim_flat", PackedInt32Array())
	# Commands borrow these buffers until dispatch returns. Only the queue and slot snapshots keep copies.
	for i in count:
		var m := i * 7
		var number := meta[m]
		var action := meta[m + 1]
		var anchor := meta[m + 2]
		var kind := meta[m + 3]
		var bits := meta[m + 6]
		_packed_flags["scale_mode"] = meta[m + 4]
		_packed_flags["keep_shift"] = (bits & 1) != 0
		_packed_flags["relative"] = (bits & 2) != 0
		_packed_flags["has_span"] = (bits & 4) != 0
		_packed_flags["blend"] = meta[m + 5]
		if suppress_ios_title_quit and number == 5 and (action == 0 or action == 1):
			action = 2
			_packed_args.resize(1)
			_packed_args[0] = 0
		else:
			_copy_packed_range(_packed_args, args_flat, args_offsets, i)
		_copy_packed_range(_packed_anim, anim_flat, anim_offsets, i)
		if track_only:
			stage.track_picture(number, action, files[i], texts[i], _packed_args, anchor, kind, _packed_anim, _packed_flags)
		else:
			stage.draw_picture(number, action, files[i], texts[i], _packed_args, anchor, kind, _packed_anim, _packed_flags)
	return true


static func band_is_sorted(band: Control) -> bool:
	var previous := 0
	var seen_other := false
	for i in band.get_child_count():
		var child := band.get_child(i)
		if not child.has_meta("slot_id") and not String(child.name).begins_with("Pic"):
			seen_other = true
			continue
		var slot := PictureStage.picture_number(child)
		if seen_other or (i > 0 and slot < previous):
			return false
		previous = slot
	return true


static func apply_slot_transform(node: Control, pos: Vector2, size: Vector2, scale_x_pct: int, scale_y_pct: int, angle_tenths: int) -> void:
	node.size = size
	node.position = pos
	node.pivot_offset = size * 0.5
	node.scale = Vector2(-1.0 if scale_x_pct < 0 else 1.0, -1.0 if scale_y_pct < 0 else 1.0)
	node.rotation = deg_to_rad(float(angle_tenths) / 10.0)


func setup_scene_pictures(scene: SubViewport, band_z: int) -> Control:
	_scene_viewport = scene
	_last_redraw_frame = -1
	var band := Control.new()
	band.z_index = band_z
	scene.add_child(band)
	band.set_anchors_and_offsets_preset(Control.PRESET_FULL_RECT)
	# Insertions, removals (including clear and final erase), and paint order changes.
	band.child_order_changed.connect(_request_scene_redraw)
	scene.size_changed.connect(_on_scene_size_changed)
	return band


func _on_scene_size_changed() -> void:
	_last_redraw_frame = -1
	_request_scene_redraw()


func _request_scene_redraw() -> void:
	if not is_instance_valid(_scene_viewport):
		return
	var frame := Engine.get_process_frames()
	if frame == _last_redraw_frame:
		return
	_last_redraw_frame = frame
	_scene_viewport.render_target_update_mode = SubViewport.UPDATE_ONCE
	if OS.low_processor_usage_mode:
		var canvas := _scene_viewport.get_parent() as CanvasItem
		if canvas != null:
			canvas.queue_redraw()


func mark_scene_dirty(number: int) -> void:
	if number < STATUS_TEXT_SLOT_MIN and _scene_viewport != null:
		_request_scene_redraw()


func clear() -> void:
	visible_system_ui_slots.clear()
	trimmed_slots.clear()
	_last_redraw_frame = -1


func erase_slot(number: int) -> void:
	visible_system_ui_slots.erase(number)
	trimmed_slots.erase(number)


func has_visible_system_ui() -> bool:
	return not visible_system_ui_slots.is_empty()


func sync_system_ui_slot(number: int, has_cmd: bool, hit_width: float) -> void:
	if not is_system_ui_slot(number):
		return
	if has_cmd and hit_width > 0.0:
		visible_system_ui_slots[number] = true
	else:
		visible_system_ui_slots.erase(number)


func trimmed_count() -> int:
	return trimmed_slots.size()


static func _arg(args: Array, index: int, fallback: int) -> int:
	return int(args[index]) if index < args.size() else fallback


static func texture_cell_size_from(full: Vector2, columns: int, rows: int) -> Vector2:
	if columns <= 1 and rows <= 1:
		return full
	var cell := Vector2(floor(full.x / maxi(1, columns)), floor(full.y / maxi(1, rows)))
	if cell.x < 1.0 or cell.y < 1.0:
		return full
	return cell


static func texture_cell_size(texture: Texture2D, columns: int, rows: int, scale: float = 1.0) -> Vector2:
	return texture_cell_size_from(texture.get_size(), columns, rows) / maxf(scale, 1.0)


static func cell_region(full: Vector2, columns: int, rows: int, pattern_cell: int) -> Rect2:
	var cell := texture_cell_size_from(full, columns, rows)
	var index := maxi(1, pattern_cell) - 1
	var column := index % maxi(1, columns)
	var row := index / maxi(1, columns)
	if row >= maxi(1, rows):
		column = 0
		row = 0
	return Rect2(column * cell.x, row * cell.y, cell.x, cell.y)


static func is_system_ui_slot(number: int) -> bool:
	return number >= SYSTEM_UI_SLOT_MIN and number <= SYSTEM_UI_SLOT_MAX


static func is_hud_tint_ui_slot(number: int) -> bool:
	return number == HUD_TOP_SLOT_MIN \
		or (number >= 6100 and number <= 6299) \
		or (number >= 10000 and number <= 10199)


static func is_screen_tint_ui(number: int) -> bool:
	return is_hud_tint_ui_slot(number) or number >= SYSTEM_UI_SLOT_MIN


static func is_transient_scene_excluded_slot(number: int) -> bool:
	return (number >= SYSTEM_UI_SLOT_MIN and number <= SYSTEM_UI_SLOT_MAX) \
		or (number >= 15000 and number <= 15999) \
		or (number >= 16000 and number <= 16999)


static func is_save_page_arrow_slot(number: int) -> bool:
	return number == 12004 or number == 12005


static func is_save_page_arrow_file(cmd: Dictionary) -> bool:
	if cmd.is_empty():
		return false
	return str(cmd.get("file", "")).strip_edges().to_upper() in SAVE_ARROW_FILES


static func widen_save_arrow_hit_rect(number: int, rect: Rect2) -> Rect2:
	# Widen save/load page arrows symmetrically around their center for comfortable touch/pointer hits.
	if is_save_page_arrow_slot(number) and (rect.size.x > 0.0 or rect.size.y > 0.0):
		var target_w := maxf(rect.size.x, 44.0)
		var target_h := maxf(rect.size.y, 64.0)
		var delta := Vector2(target_w - rect.size.x, target_h - rect.size.y)
		rect.position -= delta * 0.5
		rect.size = Vector2(target_w, target_h)
	return rect


static func is_save_sd_portrait_path(file: String) -> bool:
	var norm := file.strip_edges().replace("\\", "/").to_lower()
	while norm.begins_with("./") or norm.begins_with("../"):
		norm = norm.substr(2) if norm.begins_with("./") else norm.substr(3)
	return norm.begins_with("dlc_data/save_sd_")


static func is_save_preview_path(file: String) -> bool:
	var norm := file.strip_edges().replace("\\", "/").to_lower()
	while norm.begins_with("./") or norm.begins_with("../"):
		norm = norm.substr(2) if norm.begins_with("./") else norm.substr(3)
	return norm.begins_with("save/")


static func preview_picture_base_size(file: String, kind: int, args: Array, assets: AssetDB) -> Vector2:
	if (kind != 0 and kind != 1) or file.is_empty() or assets == null or not is_save_sd_portrait_path(file):
		return Vector2.ZERO
	var tex := assets.texture(file)
	if tex == null:
		return Vector2.ZERO
	return texture_cell_size(tex, maxi(1, _arg(args, 1, 1)), maxi(1, _arg(args, 2, 1)), assets.hd_scale(file))


## CE94 precomputes 115px fit percentages for hero 0 (84x76), then swaps in a 200x200 SD
## portrait; rebase percentages to preserve the measured target box.
static func normalize_save_sd_swap_args(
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
	if (prev_kind != 0 and prev_kind != 1) or not is_save_sd_portrait_path(file):
		return args
	var prev_file := str(prev_cmd.get("file", ""))
	if prev_file.is_empty() or prev_file == file or is_save_sd_portrait_path(prev_file):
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


func normalize_save1_autosave_label_args(number: int, kind: int, text: String, args: Array, restoring_snapshot: bool) -> Array:
	# Retail CE94 uses (48,86) for save1 and (70,105) for save2..save4;
	# align only the exact save1 origin so relative/move replays remain idempotent.
	if restoring_snapshot or not is_system_ui_slot(number):
		return args
	if (kind != 2 and kind != 4) or text.is_empty() or args.size() <= 6:
		return args
	if not text.contains("自动存档"):
		return args
	var raw_x := int(args[5])
	var raw_y := int(args[6])
	if raw_x == UNCHANGED or raw_y == UNCHANGED:
		return args
	if roundi(UiSkin.unit(raw_x)) != 48 or roundi(UiSkin.unit(raw_y)) != 86:
		return args
	if text != _autosave_label:
		var plain := ""
		for token in _TextTokenizer.tokenize(text):
			if token.kind == _TextTokenizer.Kind.TEXT:
				plain += token.text
		_autosave_label = text
		_align_autosave_label = plain.contains("save1自动存档")
	if not _align_autosave_label:
		return args
	# Only the packed decoder owns a writable argument buffer.
	var out := args if is_same(args, _packed_args) else args.duplicate()
	out[5] = 70
	out[6] = 105
	return out


func normalize_save_preview_card_args(number: int, kind: int, args: Array, restoring_snapshot: bool) -> Array:
	# Retail CE131 centers the 256x144 save hover preview (#12502) at (855,430) -> y=358..502.
	# Shift only that exact origin down to y=474 (y=402..546) so the two-row SavePageBar
	# (y=307..393) clears both CE94's autosave notice (y=100..300) and the preview thumbnail.
	if restoring_snapshot or number != SAVE_PREVIEW_CARD_SLOT or (kind != 0 and kind != 1) or args.size() <= 6:
		return args
	var raw_x := int(args[5])
	var raw_y := int(args[6])
	if raw_x == UNCHANGED or raw_y == UNCHANGED:
		return args
	if roundi(UiSkin.unit(raw_x)) != 855 or roundi(UiSkin.unit(raw_y)) != 430:
		return args
	var out := args if is_same(args, _packed_args) else args.duplicate()
	out[6] = 474
	return out


static func should_defer_hidden_restore(
		restoring_snapshot: bool,
		is_window: bool,
		sys_spec: Dictionary,
		file: String,
		opacity: int,
		assets: AssetDB
	) -> bool:
	return restoring_snapshot \
		and not is_window \
		and sys_spec.is_empty() \
		and not file.is_empty() \
		and not file.strip_edges().begins_with("<") \
		and opacity == 0 \
		and assets != null \
		and not assets.has_cached(file, "texture") \
		and assets.has_texture_candidate(file)


func setup_deferred_hidden_holder(holder: Control, number: int, resolved_file: String, columns: int, rows: int) -> void:
	# Defer decoding opacity=0 restored pictures until they become visible so save loads
	# avoid synchronous image decodes and GPU uploads for off-screen/hidden UI slots.
	holder.set_meta("split_columns", columns)
	holder.set_meta("split_rows", rows)
	holder.set_meta("resolved_file", resolved_file)
	trimmed_slots[number] = resolved_file


static func can_look_ahead(node: Control, state: Dictionary) -> bool:
	if not node.visible or state.hidden or state.erase_after or state.current.opacity <= 0 \
			or state.current.scale == 0 or state.current.scale_y == 0 or not node.has_meta("texture_rect"):
		return false
	var texture: Texture2D = (node.get_meta("texture_rect") as TextureRect).texture
	if texture is AtlasTexture:
		texture = (texture as AtlasTexture).atlas
	return texture != null and texture.get_width() * texture.get_height() * 4 <= AssetDB.LARGE_TEXTURE_SIGNAL_BYTES


static func is_slot_hidden_for_trim(node: Control, state: Dictionary) -> bool:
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


func is_unresolved_save_preview(number: int, node: Control) -> bool:
	return number == SAVE_PREVIEW_CARD_SLOT and node != null \
		and node.has_meta("texture_rect") and node.get_meta("base_size", Vector2.ZERO) == Vector2.ZERO


## Drop hidden raster textures while preserving _cmds/_states so AssetDB can reclaim GPU/RAM.
func trim_hidden_textures(pictures: Dictionary, states: Dictionary, stable_only: bool = false) -> int:
	var trimmed := 0
	for raw_num in pictures.keys():
		var number := int(raw_num)
		if trimmed_slots.has(number):
			continue
		var node: Control = pictures[number]
		if node == null or not is_instance_valid(node):
			continue
		if not node.has_meta("texture_rect") or not node.has_meta("resolved_file"):
			continue
		var state: Dictionary = states.get(number, {})
		if stable_only:
			if state.is_empty() or state.current.opacity != 0 or state.fade > 0 or state.transition != null \
					or state.tone_transition != null or node.modulate.a > 0.0:
				continue
		elif not is_slot_hidden_for_trim(node, state):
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
		trimmed_slots[number] = resolved_file
		if not stable_only:
			mark_scene_dirty(number)
		trimmed += 1
	return trimmed


func restore_trimmed_slot(
		number: int,
		pictures: Dictionary,
		base_sizes: Dictionary,
		states: Dictionary,
		hit_rect_cache: Dictionary,
		assets: AssetDB
	) -> bool:
	if not trimmed_slots.has(number):
		return false
	var resolved_file := str(trimmed_slots[number])
	var node: Control = pictures.get(number, null)
	if node == null or not is_instance_valid(node):
		trimmed_slots.erase(number)
		return false
	var rect_var: Variant = node.get_meta("texture_rect", null) if node.has_meta("texture_rect") else null
	if not (rect_var is TextureRect) or not is_instance_valid(rect_var):
		trimmed_slots.erase(number)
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
	var restored_base := texture_cell_size(tex, columns, rows, art_scale)
	node.set_meta("base_size", restored_base)
	base_sizes[number] = restored_base
	if states.has(number):
		states[number]["base_size"] = restored_base
	hit_rect_cache.erase(number)
	if columns > 1 or rows > 1:
		var atlas: AtlasTexture = null
		if node.has_meta("pattern_atlas") and node.get_meta("pattern_atlas") is AtlasTexture:
			atlas = node.get_meta("pattern_atlas") as AtlasTexture
		else:
			atlas = AtlasTexture.new()
			node.set_meta("pattern_atlas", atlas)
		atlas.atlas = tex
		rect.texture = atlas
		var state: Dictionary = states.get(number, {})
		var cell := 1
		if not state.is_empty():
			var pattern: Variant = state.get("pattern", null)
			cell = int(state.get("pattern_index", 1))
			if pattern != null:
				cell = int(pattern.get("cell", cell))
		var region := cell_region(tex.get_size(), columns, rows, cell)
		if atlas.region != region:
			atlas.region = region
	else:
		rect.texture = tex
	trimmed_slots.erase(number)
	mark_scene_dirty(number)
	return true


func restore_all_trimmed(
		pictures: Dictionary,
		base_sizes: Dictionary,
		states: Dictionary,
		hit_rect_cache: Dictionary,
		assets: AssetDB
	) -> int:
	if trimmed_slots.is_empty():
		return 0
	var slots := trimmed_slots.keys()
	var restored := 0
	for raw_num in slots:
		if restore_trimmed_slot(int(raw_num), pictures, base_sizes, states, hit_rect_cache, assets):
			restored += 1
	return restored

class_name ChoiceWindow
extends Control
## Opcode-102 choice window, drawn directly onto the canvas.
##
## Standard choice windows lock center.y = 288.0 (preserving Sys3 X) with LINE_HEIGHT (27.0)
## on desktop or TOUCH_LINE_HEIGHT (36.0) in touch mode. Hit testing runs directly against
## drawn row rectangles so no Button nodes steal focus from VM keys.

signal chosen(index: int)

const _TextStyleEngine := preload("res://presentation_gd/TextStyleEngine.gd")

const FONT_SIZE := 20
const LINE_HEIGHT := 27.0
const TOUCH_LINE_HEIGHT := 36.0
const PADDING_X := 10.0
const PADDING_Y := 6.0
const MIN_WIDTH := 240.0
const MAX_WIDTH := 976.0
const MAX_HEIGHT := 488.0
const SELECTED_COLOR := Color.WHITE
const DEFAULT_POSITION_SENTINEL := -1.0
const CURSOR_TEXTURE := "SystemFile/CursorBase.png"
const TOUCH_CONFIRM_DEBOUNCE_MSEC := 80
const TOUCH_CONFIRM_WINDOW_MSEC := 2000

var assets: AssetDB
var options: PackedStringArray = PackedStringArray()
var selected := 0
var is_open := false
var position_hint := Vector2(260, 220)
## When true the last option may be cancelled with the cancel key (arg bit 4 clear).
var allow_cancel := true
var touch_mode := false
var touch_double_tap_enabled := false
var clock_msec_override := -1
var _has_pending_touch_mode := false
var _pending_touch_mode := false
var _touch_armed_index := -1
var _touch_armed_ms := -1

var _hover := -1
var _show_selection_cursor := true
var _scroll_offset := 0
var _last_unexpanded_tokens: Array[String] = []
var _cached_options: PackedStringArray = PackedStringArray()
var _cached_touch_mode := false
var _cached_has_override := false
var _cached_font: Font = null
var _cached_option_data: Array = []  # [{plain: String, runs: Array, width: float}]
var _cached_visible_indices: Array[int] = []
var _cached_win_size := Vector2(MIN_WIDTH, LINE_HEIGHT + PADDING_Y * 2.0)

## Rects supplied by the owner when rows are drawn as pictures (e.g. title menu slots 3/4/5).
var override_rects: Array = []
## Optional lower Y ceiling in design pixels (e.g. above an open bottom MessageWindow); <= 0 disables.
var bottom_limit_y := -1.0
## Optional provider returning the current lower Y ceiling (<= 0 disables).
var bottom_limit_provider: Callable = Callable()


func _init(p_assets: AssetDB = null) -> void:
	assets = p_assets
	mouse_filter = Control.MOUSE_FILTER_IGNORE
	clip_contents = true
	size = Vector2(1024, 576)


func line_height() -> float:
	return TOUCH_LINE_HEIGHT if touch_mode else LINE_HEIGHT


func set_touch_mode(active: bool) -> void:
	# Defer height changes while open so keyboard/touch transitions do not shift rows mid-choice.
	if is_open:
		_pending_touch_mode = active
		_has_pending_touch_mode = true
		return
	_has_pending_touch_mode = false
	if touch_mode != active:
		touch_mode = active


func _now_msec() -> int:
	return clock_msec_override if clock_msec_override >= 0 else Time.get_ticks_msec()


func set_touch_double_tap_enabled(enabled: bool) -> void:
	if touch_double_tap_enabled == enabled:
		return
	touch_double_tap_enabled = enabled
	if not enabled:
		clear_touch_confirm_arm()


func clear_touch_confirm_arm() -> void:
	if _touch_armed_index != -1 or _touch_armed_ms != -1:
		_touch_armed_index = -1
		_touch_armed_ms = -1
		if is_open:
			queue_redraw()


func touch_armed_index() -> int:
	return _touch_armed_index


func is_touch_armed(now_ms: int = -1) -> bool:
	if not is_open or not touch_double_tap_enabled or _touch_armed_index < 0 or _touch_armed_ms < 0:
		return false
	var now := now_ms if now_ms >= 0 else _now_msec()
	var elapsed := now - _touch_armed_ms
	return elapsed >= 0 and elapsed <= TOUCH_CONFIRM_WINDOW_MSEC


func tick_touch_confirm(now_ms: int = -1) -> bool:
	if _touch_armed_index < 0 or _touch_armed_ms < 0:
		return false
	var now := now_ms if now_ms >= 0 else _now_msec()
	var elapsed := now - _touch_armed_ms
	if elapsed < 0 or elapsed > TOUCH_CONFIRM_WINDOW_MSEC:
		clear_touch_confirm_arm()
		return true
	return false


## Touch-only two-step confirmation guard for ChoiceWindow rows.
## Returns true when the tap should commit selection, false when absorbed to highlight/arm or inside the 80ms blind zone.
func handle_touch_tap(point: Vector2, now_ms: int = -1) -> bool:
	if not is_open:
		clear_touch_confirm_arm()
		return false
	var idx := hover_at(point)
	if idx < 0:
		clear_touch_confirm_arm()
		return false
	if not touch_double_tap_enabled:
		clear_touch_confirm_arm()
		return true
	var now := now_ms if now_ms >= 0 else _now_msec()
	if _touch_armed_index == idx and _touch_armed_ms >= 0:
		var elapsed := now - _touch_armed_ms
		if elapsed >= 0 and elapsed < TOUCH_CONFIRM_DEBOUNCE_MSEC:
			return false
		if elapsed >= TOUCH_CONFIRM_DEBOUNCE_MSEC and elapsed <= TOUCH_CONFIRM_WINDOW_MSEC:
			clear_touch_confirm_arm()
			return true
	_touch_armed_index = idx
	_touch_armed_ms = now
	selected = idx
	_show_selection_cursor = true
	queue_redraw()
	return false


func hits_any_row(point: Vector2) -> bool:
	if not is_open:
		return false
	for rect in row_rects():
		if rect is Rect2 and rect.has_point(point):
			return true
	return false


func is_offscreen_parked() -> bool:
	return position_hint.y >= 1000.0 or position_hint.y < -100.0 or position_hint.x >= 1200.0 or position_hint.x < -100.0


func _effective_bottom_limit_y() -> float:
	if bottom_limit_provider.is_valid():
		return float(bottom_limit_provider.call())
	return bottom_limit_y


func window_rect() -> Rect2:
	var win_size := window_size()
	if is_offscreen_parked():
		return Rect2(position_hint, win_size)
	var center := position_hint
	if is_equal_approx(center.x, DEFAULT_POSITION_SENTINEL):
		center.x = 512.0
	if override_rects.is_empty():
		# Align standard choice windows vertically with the 1024x576 horizontal midline (y = 288).
		center.y = 288.0
	elif is_equal_approx(center.y, DEFAULT_POSITION_SENTINEL):
		center.y = 288.0
	var max_x := maxf(24.0, 1000.0 - win_size.x)
	var bottom_bound := 536.0
	var dynamic_limit := _effective_bottom_limit_y()
	if dynamic_limit > 0.0:
		bottom_bound = minf(bottom_bound, dynamic_limit)
		var max_avail_h := maxf(line_height() + PADDING_Y * 2.0, bottom_bound - 48.0)
		win_size.y = minf(win_size.y, max_avail_h)
	var top_left := center - win_size * 0.5
	var max_y := maxf(48.0, bottom_bound - win_size.y)
	return Rect2(Vector2(clampf(top_left.x, 24.0, max_x), clampf(top_left.y, 48.0, max_y)), win_size)


func _visible_capacity(rect: Rect2) -> int:
	var lh := line_height()
	if lh <= 0.0:
		return 1
	var inner_h := maxf(lh, rect.size.y - PADDING_Y * 2.0)
	return maxi(1, int(floorf((inner_h + 0.01) / lh)))


func _sync_scroll_to_selection() -> void:
	if not override_rects.is_empty():
		_scroll_offset = 0
		return
	var visible := _visible_indices()
	if visible.is_empty():
		_scroll_offset = 0
		return
	var cap := _visible_capacity(window_rect())
	var max_scroll := maxi(0, visible.size() - cap)
	var pos := visible.find(selected)
	if pos >= 0:
		if pos < _scroll_offset:
			_scroll_offset = pos
		elif pos >= _scroll_offset + cap:
			_scroll_offset = pos - cap + 1
	_scroll_offset = clampi(_scroll_offset, 0, max_scroll)


func _rebuild_option_cache() -> void:
	var bold := UiSkin.bold_font()
	_cached_options = options.duplicate()
	_cached_touch_mode = touch_mode
	_cached_has_override = not override_rects.is_empty()
	_cached_font = bold
	_cached_option_data.clear()
	_cached_visible_indices.clear()
	var width := MIN_WIDTH
	for i in options.size():
		var runs := _label_runs(options[i])
		var plain := ""
		var label_w := 0.0
		for run in runs:
			var text: String = run["text"]
			plain += text
			label_w += bold.get_string_size(text, HORIZONTAL_ALIGNMENT_LEFT, -1, int(run["size"])).x
		_cached_option_data.append({"plain": plain, "runs": runs, "width": label_w})
		if _cached_has_override or not plain.is_empty():
			_cached_visible_indices.append(i)
			width = maxf(width, label_w + PADDING_X * 2.0)
	var height := minf(MAX_HEIGHT, maxi(_cached_visible_indices.size(), 1) * line_height() + PADDING_Y * 2.0)
	_cached_win_size = Vector2(ceilf(minf(width, MAX_WIDTH)), ceilf(height))


func _ensure_option_cache() -> void:
	if _cached_options != options \
			or _cached_touch_mode != touch_mode \
			or _cached_has_override != (not override_rects.is_empty()) \
			or _cached_font != UiSkin.bold_font() \
			or _cached_option_data.size() != options.size():
		_rebuild_option_cache()


func _visible_indices() -> Array[int]:
	_ensure_option_cache()
	return _cached_visible_indices


func open(p_options: PackedStringArray, p_position: Vector2, p_allow_cancel: bool = true, p_selected: int = 0) -> void:
	if _has_pending_touch_mode:
		touch_mode = _pending_touch_mode
		_has_pending_touch_mode = false
	options = p_options
	position_hint = p_position
	allow_cancel = p_allow_cancel
	override_rects = []
	_hover = -1
	_scroll_offset = 0
	_touch_armed_index = -1
	_touch_armed_ms = -1
	_rebuild_option_cache()
	selected = clampi(p_selected, 0, maxi(options.size() - 1, 0))
	var visible := _visible_indices()
	if not visible.is_empty() and not (selected in visible):
		selected = visible[0]
	_sync_scroll_to_selection()
	_show_selection_cursor = not touch_mode
	is_open = true
	queue_redraw()


func close() -> void:
	is_open = false
	if _has_pending_touch_mode:
		touch_mode = _pending_touch_mode
		_has_pending_touch_mode = false
	options = PackedStringArray()
	override_rects = []
	_hover = -1
	_scroll_offset = 0
	_touch_armed_index = -1
	_touch_armed_ms = -1
	_rebuild_option_cache()
	queue_redraw()


## Owner-drawn rows: hit testing uses these rectangles and _draw() draws nothing.
func set_override_rects(rects: Array) -> void:
	override_rects = rects
	_scroll_offset = 0
	_touch_armed_index = -1
	_touch_armed_ms = -1
	_rebuild_option_cache()
	queue_redraw()


func count() -> int:
	return _visible_indices().size()


func move(delta: int) -> void:
	if not is_open or options.is_empty():
		return
	var visible := _visible_indices()
	if visible.is_empty():
		return
	var pos := visible.find(selected)
	if pos < 0:
		selected = visible[0]
	else:
		selected = visible[clampi(pos + delta, 0, visible.size() - 1)]
	_touch_armed_index = -1
	_touch_armed_ms = -1
	_sync_scroll_to_selection()
	_show_selection_cursor = true
	queue_redraw()


func scroll(delta_rows: int) -> bool:
	if not is_open or not override_rects.is_empty() or delta_rows == 0:
		return false
	var visible := _visible_indices()
	var cap := _visible_capacity(window_rect())
	var max_scroll := maxi(0, visible.size() - cap)
	if max_scroll <= 0:
		return false
	var next_offset := clampi(_scroll_offset + delta_rows, 0, max_scroll)
	if next_offset == _scroll_offset:
		return false
	_scroll_offset = next_offset
	queue_redraw()
	return true


func scroll_page(delta_pages: int) -> bool:
	if delta_pages == 0:
		return false
	var cap := _visible_capacity(window_rect())
	return scroll(delta_pages * maxi(1, cap - 1))


func confirm() -> void:
	if not is_open or options.is_empty():
		return
	var visible := _visible_indices()
	if visible.is_empty():
		return
	if not (selected in visible):
		selected = visible[0]
	var index := selected
	chosen.emit(index)


func cancel() -> void:
	if not is_open or not allow_cancel:
		return
	chosen.emit(-1)


## Rows in screen space for hit testing and layout assertions (clipped strictly within rect.end.y).
func row_rects() -> Array:
	if not override_rects.is_empty():
		if is_touch_armed() and _touch_armed_index < override_rects.size() and override_rects[_touch_armed_index] is Rect2:
			var armed_rect: Rect2 = override_rects[_touch_armed_index]
			draw_rect(armed_rect, Color(1.0, 0.94, 0.72, 0.16))
			draw_rect(armed_rect, Color(1.0, 0.92, 0.64, 0.92), false, 2.0)
			var hint_font := UiSkin.system_ui_bold_font()
			var hint_text := "再点确认"
			var hint_w := hint_font.get_string_size(hint_text, HORIZONTAL_ALIGNMENT_LEFT, -1, 13).x
			var badge := Rect2(armed_rect.end.x - hint_w - 14.0, armed_rect.position.y + maxf(2.0, (armed_rect.size.y - 20.0) * 0.5), hint_w + 10.0, 20.0)
			draw_rect(badge, Color(0.08, 0.10, 0.14, 0.88))
			draw_string(hint_font, Vector2(badge.position.x + 5.0, badge.position.y + 15.0), hint_text, HORIZONTAL_ALIGNMENT_LEFT, -1, 13, Color(1.0, 0.92, 0.64, 1.0))
		return override_rects
	var rects: Array = []
	var visible := _visible_indices()
	if visible.is_empty():
		return rects
	var rect := window_rect()
	var lh := line_height()
	var top := rect.position.y + PADDING_Y
	var width := rect.size.x - PADDING_X * 2.0
	var cap := _visible_capacity(rect)
	var max_scroll := maxi(0, visible.size() - cap)
	var start_idx := clampi(_scroll_offset, 0, max_scroll)
	var end_idx := mini(visible.size(), start_idx + cap)
	for slot_idx in range(end_idx - start_idx):
		var row_y := top + slot_idx * lh
		if row_y + lh > rect.end.y + 0.01:
			break
		rects.append(Rect2(rect.position.x + PADDING_X, row_y, width, lh))
	return rects


func window_size() -> Vector2:
	_ensure_option_cache()
	return _cached_win_size


## Strip WOLF escape codes so option labels paint plain text only.
func display_text(raw: String) -> String:
	var out := ""
	for run in _label_runs(raw):
		out += run["text"]
	return out


func label_width(raw: String) -> float:
	var width := 0.0
	var font := UiSkin.bold_font()
	for run in _label_runs(raw):
		width += font.get_string_size(run["text"], HORIZONTAL_ALIGNMENT_LEFT, -1, run["size"]).x
	return width


## Split an option into drawable runs while honouring inline \f[n] / \f+[n] / \f-[n].
func _label_runs(raw: String) -> Array:
	var parsed := _TextStyleEngine.parse_lines(raw, {
		"default_font_px": FONT_SIZE,
		"min_font_px": 8,
		"max_font_px": FONT_SIZE,
		"default_outline": true,
		"flatten_newlines": true,
	})
	_last_unexpanded_tokens = parsed["unexpanded_tokens"]
	_TextStyleEngine.warn_unexpanded("ChoiceWindow", raw, _last_unexpanded_tokens)
	var lines: Array = parsed["lines"]
	if lines.is_empty():
		return []
	var runs: Array = []
	for chunk in lines[0]["chunks"]:
		_append_run(runs, String(chunk["text"]), int(chunk["size"]), chunk["color"], bool(chunk.get("outline", true)))
	return runs


func last_unexpanded_tokens() -> Array[String]:
	return _last_unexpanded_tokens.duplicate()


func _append_run(runs: Array, text: String, size: int, color: Color, outline: bool = true) -> void:
	if text.is_empty():
		return
	if not runs.is_empty():
		var last: Dictionary = runs[-1]
		if last["size"] == size and last["color"] == color and bool(last.get("outline", true)) == outline:
			last["text"] = String(last["text"]) + text
			return
	runs.append({"text": text, "size": size, "color": color, "outline": outline})


## Move the cursor onto the row under [param point] so a mouse click confirms that row.
func hover_at(point: Vector2) -> int:
	if not is_open:
		if _hover != -1:
			_hover = -1
			queue_redraw()
		return -1
	var visible := _visible_indices()
	var rects := row_rects()
	var max_scroll := maxi(0, visible.size() - _visible_capacity(window_rect()))
	var start_idx := clampi(_scroll_offset, 0, max_scroll)
	var visible_count := mini(visible.size() - start_idx, rects.size())
	for row_idx in visible_count:
		if rects[row_idx].has_point(point):
			var option_idx := visible[start_idx + row_idx]
			if _hover != option_idx or selected != option_idx:
				_hover = option_idx
				selected = option_idx
				queue_redraw()
			return option_idx
	if _hover != -1:
		_hover = -1
		queue_redraw()
	return -1


func hovered_index() -> int:
	return _hover


func _draw() -> void:
	if not is_open or options.is_empty() or is_offscreen_parked():
		return
	if not override_rects.is_empty():
		if is_touch_armed() and _touch_armed_index < override_rects.size() and override_rects[_touch_armed_index] is Rect2:
			var armed_rect: Rect2 = override_rects[_touch_armed_index]
			draw_rect(armed_rect, Color(1.0, 0.94, 0.72, 0.16))
			draw_rect(armed_rect, Color(1.0, 0.92, 0.64, 0.92), false, 2.0)
			var hint_font := UiSkin.system_ui_bold_font()
			var hint_text := "再点确认"
			var hint_w := hint_font.get_string_size(hint_text, HORIZONTAL_ALIGNMENT_LEFT, -1, 13).x
			var badge := Rect2(armed_rect.end.x - hint_w - 14.0, armed_rect.position.y + maxf(2.0, (armed_rect.size.y - 20.0) * 0.5), hint_w + 10.0, 20.0)
			draw_rect(badge, Color(0.08, 0.10, 0.14, 0.88))
			draw_string(hint_font, Vector2(badge.position.x + 5.0, badge.position.y + 15.0), hint_text, HORIZONTAL_ALIGNMENT_LEFT, -1, 13, Color(1.0, 0.92, 0.64, 1.0))
		return
	var visible := _visible_indices()
	if visible.is_empty():
		return
	var rect := window_rect()
	var texture: Texture2D = assets.texture(UiSkin.WINDOW_BASE) if assets != null else null
	if texture != null:
		UiSkin.nine_patch(self, texture, rect, UiSkin.WINDOW_CORNER, assets.hd_scale(UiSkin.WINDOW_BASE))
	else:
		draw_rect(rect, Color(0.10, 0.11, 0.12, 0.92))
		draw_rect(rect, Color(0.90, 0.90, 0.90, 0.85), false, 1.0)
	var cursor_tex: Texture2D = assets.texture(CURSOR_TEXTURE) if assets != null else null
	var font := UiSkin.bold_font()
	var rects := row_rects()
	var start_idx := clampi(_scroll_offset, 0, maxi(0, visible.size() - _visible_capacity(rect)))
	var draw_count := mini(visible.size() - start_idx, rects.size())
	var outline_col := Color(0.0, 0.0, 0.0, 1.0)
	for row_idx in draw_count:
		var i := visible[start_idx + row_idx]
		var row: Rect2 = rects[row_idx]
		if row.end.y > rect.end.y + 0.01:
			break
		var box := Rect2(rect.position.x + 5.0, row.position.y, rect.size.x - 10.0, row.size.y)
		if i == selected and _show_selection_cursor:
			if cursor_tex != null:
				UiSkin.nine_patch(self, cursor_tex, box, UiSkin.WINDOW_CORNER, assets.hd_scale(CURSOR_TEXTURE))
			else:
				draw_rect(box, Color(1.0, 1.0, 1.0, 0.22))
				draw_rect(box, Color(1.0, 1.0, 1.0, 0.85), false, 1.0)
		elif i == _hover:
			draw_rect(box, Color(1.0, 1.0, 1.0, 0.10))
		var runs: Array = _cached_option_data[i]["runs"]
		var row_size := FONT_SIZE
		for run in runs:
			row_size = maxi(row_size, int(run["size"]))
		var text_height := font.get_ascent(row_size) + font.get_descent(row_size)
		var baseline := Vector2(
			row.position.x,
			row.position.y + (row.size.y - text_height) * 0.5 + font.get_ascent(row_size)
		)
		var row_right := rect.end.x - PADDING_X
		for run in runs:
			if baseline.x >= row_right:
				break
			var avail_w := maxf(8.0, row_right - baseline.x)
			var color: Color = SELECTED_COLOR
			if i != selected or not _show_selection_cursor:
				color = run["color"]
			var run_size: int = run["size"]
			var label: String = run["text"]
			if bool(run.get("outline", true)):
				draw_string_outline(font, baseline, label, HORIZONTAL_ALIGNMENT_LEFT, avail_w, run_size, UiSkin.TEXT_OUTLINE_SIZE, outline_col)
			draw_string(font, baseline, label, HORIZONTAL_ALIGNMENT_LEFT, avail_w, run_size, color)
			baseline.x += font.get_string_size(label, HORIZONTAL_ALIGNMENT_LEFT, -1, run_size).x
		if is_touch_armed() and i == _touch_armed_index:
			var confirm_font := UiSkin.system_ui_bold_font()
			var confirm_text := "再点确认"
			var confirm_w := confirm_font.get_string_size(confirm_text, HORIZONTAL_ALIGNMENT_LEFT, -1, 13).x
			var badge_w := confirm_w + 10.0
			var badge_h := minf(20.0, maxf(16.0, row.size.y - 4.0))
			var badge_x := rect.end.x - PADDING_X - badge_w - 2.0
			var badge_y := row.position.y + (row.size.y - badge_h) * 0.5
			draw_rect(Rect2(badge_x, badge_y, badge_w, badge_h), Color(0.10, 0.12, 0.18, 0.88))
			draw_rect(Rect2(badge_x, badge_y, badge_w, badge_h), Color(1.0, 0.88, 0.55, 0.85), false, 1.0)
			draw_string(confirm_font, Vector2(badge_x + 5.0, badge_y + badge_h - 5.0), confirm_text, HORIZONTAL_ALIGNMENT_LEFT, -1, 13, Color(1.0, 0.92, 0.64, 1.0))
	if visible.size() > rects.size() and rects.size() > 0:
		var track_top := rect.position.y + PADDING_Y
		var track_h := maxf(8.0, rect.size.y - PADDING_Y * 2.0)
		var track_x := rect.end.x - 5.0
		draw_rect(Rect2(track_x, track_top, 3.0, track_h), Color(1.0, 1.0, 1.0, 0.14))
		var thumb_h := maxf(12.0, track_h * (float(rects.size()) / float(visible.size())))
		var max_scroll := maxi(1, visible.size() - rects.size())
		var frac := clampf(float(start_idx) / float(max_scroll), 0.0, 1.0)
		var thumb_y := track_top + (track_h - thumb_h) * frac
		draw_rect(Rect2(track_x, thumb_y, 3.0, thumb_h), Color(1.0, 1.0, 1.0, 0.55))

class_name GamepadCursorOverlay
extends CanvasLayer
## High-priority virtual cursor overlay for right-stick pointer escape hatch (1024x576).
## Strictly non-interactive (MOUSE_FILTER_IGNORE, FOCUS_NONE) and never calls Input.warp_mouse().


class _CursorReticle extends Control:
	var pressed := false

	func _init() -> void:
		name = "GamepadCursorReticle"
		mouse_filter = Control.MOUSE_FILTER_IGNORE
		focus_mode = Control.FOCUS_NONE
		size = Vector2(36.0, 36.0)
		pivot_offset = Vector2(18.0, 18.0)

	func _draw() -> void:
		var center := Vector2(18.0, 18.0)
		var ring_radius := 8.5 if pressed else 10.5
		var accent := Color(0.55, 0.88, 1.0, 0.96) if pressed else Color(0.96, 0.98, 1.0, 0.96)
		var outline := Color(0.05, 0.06, 0.09, 0.88)
		# Subtle dark outer halo + crisp light reticle ring so cursor stays readable on light and dark CGs.
		draw_arc(center, ring_radius + 1.5, 0.0, TAU, 24, outline, 2.5, true)
		draw_arc(center, ring_radius, 0.0, TAU, 24, accent, 1.8, true)
		# Pointer arrow anchored at center (exact hot spot).
		var tip := center
		var poly := PackedVector2Array([
			tip,
			tip + Vector2(0.0, 13.0),
			tip + Vector2(3.8, 9.6),
			tip + Vector2(9.8, 9.6),
		])
		var shadow_poly := PackedVector2Array([
			tip + Vector2(-1.0, -1.0),
			tip + Vector2(-1.0, 14.5),
			tip + Vector2(4.2, 10.8),
			tip + Vector2(11.4, 10.8),
		])
		draw_colored_polygon(shadow_poly, outline)
		draw_colored_polygon(poly, accent)
		draw_circle(tip, 2.0, outline)
		draw_circle(tip, 1.2, accent)


var _reticle: _CursorReticle
var _cursor_pos := Vector2(512.0, 288.0)
var _cursor_visible := false
var _cursor_alpha := 0.0


func _init() -> void:
	name = "GamepadCursorOverlay"
	layer = 140
	visible = false
	_reticle = _CursorReticle.new()
	_reticle.visible = false
	add_child(_reticle)


func update_cursor(pos: Vector2, visible_flag: bool, alpha: float, pressed: bool = false) -> void:
	_cursor_pos = pos
	_cursor_alpha = clampf(alpha, 0.0, 1.0)
	_cursor_visible = visible_flag and _cursor_alpha > 0.001
	visible = _cursor_visible
	if _reticle == null:
		return
	_reticle.visible = _cursor_visible
	_reticle.position = _cursor_pos - Vector2(18.0, 18.0)
	_reticle.modulate = Color(1.0, 1.0, 1.0, _cursor_alpha)
	if _reticle.pressed != pressed:
		_reticle.pressed = pressed
		_reticle.queue_redraw()


func cursor_visible() -> bool:
	return _cursor_visible


func cursor_position() -> Vector2:
	return _cursor_pos


func cursor_alpha() -> float:
	return _cursor_alpha


func reticle_control() -> Control:
	return _reticle

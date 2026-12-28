class_name SaveDeleteConfirmModal
extends RefCounted
## Title-screen four-gate save deletion confirm modal (z_index=138, focus strictly on Cancel).

var _host_ref: WeakRef
var _ok_btn: Button


func _init(host: Control) -> void:
	_host_ref = weakref(host)


func _host() -> Control:
	if _host_ref == null:
		return null
	return _host_ref.get_ref() as Control


func build() -> void:
	var h := _host()
	if h == null or h._save_delete_confirm_root != null:
		return
	var shell: Dictionary = h._create_modal_shell("SaveDeleteConfirm", 138, 0.76, Vector2(260.0, 118.0), true, [26, 22, 26, 22], 14)
	h._save_delete_confirm_root = shell["root"]
	var column: VBoxContainer = shell["column"]

	var title := Label.new()
	title.text = "确认删除存档？"
	title.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	title.add_theme_font_override("font", UiSkin.system_ui_bold_font())
	title.add_theme_font_size_override("font_size", 24)
	title.add_theme_color_override("font_color", Color(1.0, 0.80, 0.80, 1.0))
	column.add_child(title)

	h._save_delete_confirm_label = Label.new()
	h._save_delete_confirm_label.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	h._save_delete_confirm_label.vertical_alignment = VERTICAL_ALIGNMENT_CENTER
	h._save_delete_confirm_label.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	h._save_delete_confirm_label.size_flags_vertical = Control.SIZE_EXPAND_FILL
	h._save_delete_confirm_label.add_theme_font_override("font", UiSkin.system_ui_font())
	h._save_delete_confirm_label.add_theme_font_size_override("font_size", 17)
	h._save_delete_confirm_label.add_theme_color_override("font_color", Color(0.90, 0.92, 0.96, 1.0))
	column.add_child(h._save_delete_confirm_label)

	var buttons := HBoxContainer.new()
	buttons.add_theme_constant_override("separation", 18)
	buttons.alignment = BoxContainer.ALIGNMENT_CENTER
	column.add_child(buttons)

	h._save_delete_confirm_cancel_btn = Button.new()
	h._save_delete_confirm_cancel_btn.name = "SaveDeleteCancelButton"
	h._save_delete_confirm_cancel_btn.text = "取消"
	h._style_modal_button(h._save_delete_confirm_cancel_btn, h._modal_button_boxes(), Vector2(140, 42), 17)
	h._save_delete_confirm_cancel_btn.pressed.connect(cancel)
	buttons.add_child(h._save_delete_confirm_cancel_btn)

	_ok_btn = Button.new()
	_ok_btn.name = "SaveDeleteConfirmButton"
	_ok_btn.text = "确认删除"
	h._style_modal_button(_ok_btn, h._modal_danger_button_boxes(), Vector2(140, 42), 17)
	_ok_btn.add_theme_color_override("font_color", Color(1.0, 0.82, 0.82, 1.0))
	_ok_btn.pressed.connect(confirm)
	buttons.add_child(_ok_btn)


func is_open() -> bool:
	var h := _host()
	return h != null and bool(h._save_delete_confirm_open)


func open() -> bool:
	var h := _host()
	if h == null:
		return false
	if not h._save_confirm_open or not h._save_confirm_in_title or not h._save_confirm_is_load_mode \
			or not h._save_confirm_slot_exists or h._save_confirm_slot <= 0:
		return false
	if h._save_confirm_delete_btn == null or not h._save_confirm_delete_btn.visible:
		return false
	build()
	if h._save_delete_confirm_label != null:
		h._save_delete_confirm_label.text = "确认删除槽位 %02d？此操作不可撤销" % h._save_confirm_slot
	if h._save_delete_confirm_root != null:
		h._save_delete_confirm_root.visible = true
	h._save_delete_confirm_open = true
	if h._save_delete_confirm_cancel_btn != null and h.is_inside_tree():
		h._save_delete_confirm_cancel_btn.grab_focus()
	return true


func cancel() -> void:
	var h := _host()
	if h == null or not h._save_delete_confirm_open:
		return
	h._save_delete_confirm_open = false
	if h._save_delete_confirm_root != null:
		h._save_delete_confirm_root.visible = false
	if not h._touch_ui_enabled and h._save_confirm_open and h._save_confirm_cancel != null and h.is_inside_tree():
		h._save_confirm_cancel.grab_focus()


func confirm() -> bool:
	var h := _host()
	if h == null:
		return false
	if not h._save_delete_confirm_open or not h._save_confirm_open or not h._save_confirm_in_title \
			or not h._save_confirm_is_load_mode or not h._save_confirm_slot_exists or h._save_confirm_slot <= 0:
		return false
	if h._save_confirm_delete_btn == null or not h._save_confirm_delete_btn.visible:
		return false
	var target_slot: int = h._save_confirm_slot
	h._save_delete_confirm_open = false
	if h._save_delete_confirm_root != null:
		h._save_delete_confirm_root.visible = false
	h._save_confirm_open = false
	if h._save_confirm_root != null:
		h._save_confirm_root.visible = false
	h.save_delete_confirmed.emit(target_slot)
	return true

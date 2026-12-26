extends Node
## Opcode-101 text lays out inside the 960x168 window with no
## clipped or overlapping glyphs, the tokenizer round-trips the retail corpus, and the
## 102 choice rows never collide. Renders one frame off-screen and saves it for review.

const _TextStyleEngine := preload("res://presentation_gd/TextStyleEngine.gd")

const SAMPLE := "\\E\\c[1]Sister\\c[0]: \\f[14]\\v[3]Good morning!\\>\\." \
	+ "This line is deliberately long so the renderer has to wrap it at least once " \
	+ "inside the fixed 960 pixel window, and <C>then<L> it keeps going for one more row.\\^"
const TORTURE := "unclosed [ bracket and a lone \\ backslash, \\cdb[21:3:4], \\sp[8], <C>, <L>, \\E3000G"


func _ready() -> void:
	if get_meta("_unified_runner", false):
		return
	var ok: bool = await run_suite()
	get_tree().quit(0 if ok else 1)


func run_suite() -> bool:
	print("DIALOG_DRAW_TEST_START")
	var failures: Array[String] = []
	var assets := AssetDB.new()

	# 1. Round-trip: tokenize -> to_source must reproduce the input byte for byte.
	for source in [SAMPLE, TORTURE, "", "plain text only", "\\E", "\\c[", "\\c[1", "\\",
			"\\-[1]", "\\+[2]", "\\-[-2]-"]:
		var tokens := TextTokenizer.tokenize(source)
		if TextTokenizer.to_source(tokens) != source:
			failures.append("round trip failed for %s" % source)
	# 2. The code table the corpus actually uses maps to the right token kinds.
	var kinds := {}
	for token in TextTokenizer.tokenize(SAMPLE):
		kinds[token.kind] = true
	var size_token := TextTokenizer.tokenize("\\f[14]")
	if size_token.size() != 1 or size_token[0].kind != TextTokenizer.Kind.FONT_SIZE or size_token[0].number != 14:
		failures.append("\\\\f[14] should be a FONT_SIZE token with 14 (got %s)" % str(size_token))
	var rel := TextTokenizer.tokenize("\\f+[8]")
	if rel.size() != 1 or rel[0].kind != TextTokenizer.Kind.FONT_SIZE_RELATIVE or rel[0].number != 8:
		failures.append("\\\\f+[8] should be a relative +8 size step (got %s)" % str(rel))
	if TextTokenizer.to_source(rel) != "\\f+[8]":
		failures.append("\\\\f+[8] must round-trip")
	var rel_neg := TextTokenizer.tokenize("\\f-[4]")
	if rel_neg.size() != 1 or rel_neg[0].kind != TextTokenizer.Kind.FONT_SIZE_RELATIVE or rel_neg[0].number != -4:
		failures.append("\\\\f-[4] should be a relative -4 size step (got %s)" % str(rel_neg))
	var non_f_rel := TextTokenizer.tokenize("\\x+[8]")
	if non_f_rel.is_empty() or non_f_rel[0].kind == TextTokenizer.Kind.FONT_SIZE_RELATIVE or TextTokenizer.to_source(non_f_rel) != "\\x+[8]":
		failures.append("non-f escape before +[n] must not parse as FONT_SIZE_RELATIVE (got %s)" % str(non_f_rel))
	var spacing := TextTokenizer.tokenize("\\-[1]x\\+[2]y")
	if TextTokenizer.plain_text(spacing) != "xy":
		failures.append("letter-spacing codes must not leak glyphs (got %s)" % TextTokenizer.plain_text(spacing))
	if spacing.size() != 4 or spacing[0].kind != TextTokenizer.Kind.LETTER_SPACING or spacing[0].number != 1:
		failures.append("\\\\-[1] should be a LETTER_SPACING token with 1 (got %s)" % str(spacing))
	if spacing[2].kind != TextTokenizer.Kind.LETTER_SPACING or spacing[2].number != 2:
		failures.append("\\\\+[2] should be a LETTER_SPACING token with 2 (got %s)" % str(spacing))
	if TextTokenizer.to_source(spacing) != "\\-[1]x\\+[2]y":
		failures.append("letter-spacing tokens must round-trip")
	var bare_spacing := TextTokenizer.tokenize("\\-")
	if bare_spacing.size() != 1 or bare_spacing[0].kind != TextTokenizer.Kind.LETTER_SPACING:
		failures.append("a bare \\\\- must be consumed as letter spacing")
	for tag_case in [["<L>", TextTokenizer.Kind.ALIGN_LEFT], ["<C>", TextTokenizer.Kind.ALIGN_CENTER], ["<R>", TextTokenizer.Kind.ALIGN_RIGHT]]:
		var tag_tokens := TextTokenizer.tokenize(tag_case[0])
		if tag_tokens.size() != 1 or tag_tokens[0].kind != tag_case[1]:
			failures.append("%s should be an alignment token" % tag_case[0])
	var normal_tag := TextTokenizer.tokenize("<状態A>")
	if normal_tag.size() != 1 or normal_tag[0].kind != TextTokenizer.Kind.TEXT:
		failures.append("non-control angle text must stay literal")
	var outline_num := TextTokenizer.tokenize("\\f[14]\\E10回合内未分出胜负时")
	if TextTokenizer.plain_text(outline_num) != "10回合内未分出胜负时":
		failures.append("\\\\E before digits must stay OUTLINE_ON and not leak literal \\\\E (got %s)" % TextTokenizer.plain_text(outline_num))
	if TextTokenizer.to_source(outline_num) != "\\f[14]\\E10回合内未分出胜负时":
		failures.append("\\\\f[14]\\\\E10... must round-trip losslessly")
	if TextTokenizer.plain_text(TextTokenizer.tokenize("\\E3000G")) != "3000G":
		failures.append("\\\\E3000G must paint 3000G without literal \\\\E")
	for word_case in [["\\f[12]\\EHP回复6", "HP回复6"], ["\\ENOW LOADING...", "NOW LOADING..."], ["<C>\\EBADEND", "BADEND"]]:
		var wt := TextTokenizer.tokenize(word_case[0])
		if TextTokenizer.plain_text(wt) != word_case[1]:
			failures.append("%s must not swallow ASCII word after \\\\E (got %s)" % [word_case[0], TextTokenizer.plain_text(wt)])
		if TextTokenizer.to_source(wt) != word_case[0]:
			failures.append("%s must round-trip losslessly" % word_case[0])
	for expected in [TextTokenizer.Kind.OUTLINE_ON, TextTokenizer.Kind.COLOR, TextTokenizer.Kind.FONT_SIZE,
			TextTokenizer.Kind.VARIABLE, TextTokenizer.Kind.PAUSE,
			TextTokenizer.Kind.INSTANT, TextTokenizer.Kind.ALIGN_CENTER, TextTokenizer.Kind.ALIGN_LEFT]:
		if not kinds.has(expected):
			failures.append("token kind %d missing from the sample" % expected)

	# 3. Layout stays inside the window rect and never stacks two glyphs on one cell.
	var window := MessageWindow.new(assets)
	add_child(window)
	window.open(SAMPLE)
	window.revealed = 1e9
	window.finished = true
	var rect := Rect2(MessageWindow.WINDOW_POS, MessageWindow.WINDOW_SIZE)
	var bubble := window.bubble_rect()
	if not is_equal_approx(bubble.position.x, MessageWindow.BUBBLE_X) or not is_equal_approx(bubble.size.x, MessageWindow.BUBBLE_WIDTH):
		failures.append("bottom bubble should be centered at x=%.1f w=%.1f (got %s)" % [MessageWindow.BUBBLE_X, MessageWindow.BUBBLE_WIDTH, str(bubble)])
	if bubble.end.y > MessageWindow.BUBBLE_BOTTOM + 6.0:
		failures.append("bottom bubble escaped bottom bound (got %s)" % str(bubble))
	if not is_equal_approx(MessageWindow.BUBBLE_X, 156.0) or not is_equal_approx(MessageWindow.BUBBLE_WIDTH, 712.0):
		failures.append("bottom bubble must use the retail 156/712 x geometry")
	if window._bubble_material == null or window._bubble_rect_node == null or not window._bubble_rect_node.visible:
		failures.append("dialog bubble must use the SDF shader ColorRect without hard borders")
	var single := MessageWindow.new(assets)
	add_child(single)
	single.open("一行")
	var single_bubble := single.bubble_rect()
	if not is_equal_approx(single_bubble.size.y, MessageWindow.BUBBLE_MIN_HEIGHT) or not is_equal_approx(single_bubble.end.y, 562.0):
		failures.append("single-line bubble should be 56px tall and end at y=562 (got %s)" % str(single_bubble))
	var painted := window.laid_out_characters()
	if painted <= 0:
		failures.append("sample produced no characters")
	var previous := Rect2()
	for i in painted:
		var cell := window.character_rect(i)
		if not rect.encloses(cell) or not bubble.encloses(cell):
			failures.append("character %d escapes the window/bubble: %s (bubble=%s)" % [i, str(cell), str(bubble)])
			break
		if i > 0 and previous.intersects(cell):
			failures.append("characters %d and %d overlap" % [i - 1, i])
			break
		previous = cell
	# 3b. \f[n] is a glyph size, not a face id (docs/TEXT_SPEC.md §9.1), and it really
	# re-measures the glyphs after it.
	var sized := 0
	for i in painted:
		if window.character_size(i) == 14:
			sized += 1
		elif i > 0 and window.character_size(i) != 20:
			failures.append("unexpected glyph size %d at %d" % [window.character_size(i), i])
			break
	if sized < 5:
		failures.append("\\f[14] should shrink the run after it (got %d small glyphs)" % sized)
	if window.face_number != 0:
		failures.append("a plain message must not invent a face (got %d)" % window.face_number)
	var face := window.face_rect()
	if not is_equal_approx(face.position.x + face.size.x, 1024.0) or not is_equal_approx(face.position.y + face.size.y, 576.0):
		failures.append("face should hug the bottom-right corner (got %s)" % str(face))
	var at_prefixed := MessageWindow.new(assets)
	add_child(at_prefixed)
	at_prefixed.open("@3hello")
	if at_prefixed.face_number != 3:
		failures.append("a leading @3 should select face 3 (got %d)" % at_prefixed.face_number)
	if TextTokenizer.plain_text(TextTokenizer.tokenize(at_prefixed.full_text)) != "hello":
		failures.append("the @3 prefix must not be painted (got %s)" % at_prefixed.full_text)
	# Sys0 rules the face: 1 means frame-only, >= 2 picks SysDB24, and the text prefix wins.
	at_prefixed.open("hello", 2)
	if at_prefixed.face_number != 2:
		failures.append("Sys0 = 2 should select face 2 (got %d)" % at_prefixed.face_number)
	at_prefixed.open("hello", 1)
	if at_prefixed.face_number != 0:
		failures.append("Sys0 = 1 shows the frame without a bust (got %d)" % at_prefixed.face_number)
	at_prefixed.open("@3hello", 2)
	if at_prefixed.face_number != 3:
		failures.append("the @3 prefix should outrank Sys0 = 2 (got %d)" % at_prefixed.face_number)

	if window.line_count() < 2:
		failures.append("the long sample should wrap onto at least two rows (got %d)" % window.line_count())
	var aligned := MessageWindow.new(assets)
	add_child(aligned)
	aligned.open("wwwwwwwwww\n<C>ab\n<R>c")
	aligned.revealed = 1e9
	aligned.finished = true
	var left_x := aligned.character_rect(0).position.x
	var center_x := aligned.character_rect(10).position.x
	var right_x := aligned.character_rect(12).position.x
	if not (center_x > left_x and right_x > left_x):
		failures.append("align tags should shift lines (left=%s center=%s right=%s)" % [left_x, center_x, right_x])

	# Trailing <L> after characters on a <C> line must not overwrite that line's <C> alignment.
	var trailing_align := MessageWindow.new(assets)
	add_child(trailing_align)
	trailing_align.open("<C>Mid<L>\nLeftNext")
	trailing_align.revealed = 1e9
	trailing_align.finished = true
	var mid_x := trailing_align.character_rect(0).position.x
	var next_x := trailing_align.character_rect(3).position.x
	if not (mid_x > next_x + 20.0):
		failures.append("trailing <L> must not overwrite <C> on the same line (mid=%.1f next=%.1f)" % [mid_x, next_x])

	# Chinese punctuation may hang into the right padding, but a wrap must never put it
	# at the start of the next line.
	var cjk_wrap := MessageWindow.new(assets)
	add_child(cjk_wrap)
	var glyph_w := UiSkin.bold_font().get_string_size("中", HORIZONTAL_ALIGNMENT_LEFT, -1, MessageWindow.FONT_SIZE).x
	var inner_w := MessageWindow.BUBBLE_WIDTH - MessageWindow.BUBBLE_PADDING_X * 2.0
	var capacity := maxi(1, int(floor(inner_w / maxf(glyph_w, 1.0))))
	cjk_wrap.open("中".repeat(capacity) + "。下")
	if cjk_wrap.character_line(capacity) != cjk_wrap.character_line(0):
		failures.append("a closing punctuation glyph must not be pushed to a new line")
	var previous_line := -1
	for i in cjk_wrap.laid_out_characters():
		var line := cjk_wrap.character_line(i)
		if line != previous_line:
			if MessageWindow.LINE_START_FORBIDDEN.contains(cjk_wrap.character_text(i)):
				failures.append("line %d starts with forbidden punctuation '%s'" % [line, cjk_wrap.character_text(i)])
				break
			previous_line = line

	# Four/five-line dialogue keeps enough pitch for a 1px outline instead of collapsing
	# rows onto each other.
	var tight := MessageWindow.new(assets)
	add_child(tight)
	tight.open("一\n二\n三\n四\n五")
	if tight.line_count() != 5:
		failures.append("five-line dialogue should report five rows (got %d)" % tight.line_count())
	var row_step := tight.character_rect(1).position.y - tight.character_rect(0).position.y
	if row_step < MessageWindow.FONT_SIZE + UiSkin.TEXT_OUTLINE_SIZE * 2.0:
		failures.append("five-line row pitch crowds the outline (got %.1f)" % row_step)

	# Typewriter defaults, beats, waits and speed changes.
	if not is_equal_approx(MessageWindow.TEXT_SPEED, 40.0) or not is_equal_approx(MessageWindow.CENTER_TEXT_SPEED, 35.0):
		failures.append("typewriter defaults should be 40 cps / 35 cps centered")
	var typing := MessageWindow.new(assets)
	add_child(typing)
	typing.open("abcd")
	typing._process(0.03)
	if int(typing.revealed) != 1:
		failures.append("40 cps typewriter should reveal one glyph in 0.03s (got %.2f)" % typing.revealed)
	typing._process(1.0)
	if not typing.finished or not typing.waiting_for_confirm:
		failures.append("typewriter should finish and wait for confirmation")
	var paused := MessageWindow.new(assets)
	add_child(paused)
	paused.open("a\\.b")
	paused._process(0.03)
	if int(paused.revealed) != 1 or paused._pause_timer <= 0.0:
		failures.append("\\\\. must pause after the preceding glyph (revealed=%d pause=%.2f)" % [int(paused.revealed), paused._pause_timer])
	paused._process(0.05)
	if int(paused.revealed) != 1 or paused._pause_timer <= 0.0:
		failures.append("\\\\. pause tick must hold revealed count without advancing")
	if not paused.has_method("draw_face_on"):
		failures.append("MessageWindow.draw_face_on must be public")
	if paused._draw_batches.size() != 1 or paused._draw_batches[0]["text"] != "ab":
		failures.append("MessageWindow must batch contiguous same-style chars per line")
	var waited := MessageWindow.new(assets)
	add_child(waited)
	waited.open("a\\|b")
	waited._process(1.0)
	if not waited.waiting_for_continue or int(waited.revealed) != 1:
		failures.append("\\\\| must stop the typewriter before the next glyph")
	waited.confirm()
	waited._process(1.0)
	if not waited.finished:
		failures.append("confirming a mid-message WAIT should resume the typewriter")
	var sped := MessageWindow.new(assets)
	add_child(sped)
	sped.open("a\\sp[8]b")
	if not is_equal_approx(sped.character_speed(0), MessageWindow.TEXT_SPEED) or not is_equal_approx(sped.character_speed(1), 8.0):
		failures.append("\\\\sp[8] should change the speed from that glyph onward")
	var attached := MessageWindow.new(assets)
	add_child(attached)
	attached.open("Prompt shown with a choice")
	attached.attach_choice_window()
	if not attached.choice_attached() or not attached.finished or not attached.waiting_for_confirm:
		failures.append("a paired choice prompt must finish immediately and stay open")
	if int(attached.revealed) != attached.laid_out_characters():
		failures.append("a paired choice prompt must reveal every glyph")
	attached.close()
	if attached.choice_attached():
		failures.append("closing a message must clear its paired-choice state")
	# UiSkin.TEXT_COLORS covers all 30 SystemDB Type 12 entries (0..29).
	if UiSkin.TEXT_COLORS.size() != 30 or UiSkin.color_for_index(29) != Color8(0, 0, 0):
		failures.append("UiSkin.TEXT_COLORS must contain all 30 entries (0..29)")

	# 3c. \cdb[21:a:b] keeps all three fields, and a negative colour index must wrap
	# instead of indexing out of bounds.
	var cdb := TextTokenizer.tokenize("\\cdb[21:78:0]x")
	if cdb.size() != 2 or cdb[0].kind != TextTokenizer.Kind.CDB or cdb[0].number != 21 or cdb[0].text != "21:78:0":
		failures.append("\\cdb[21:78:0] should keep its three fields (got %s)" % str(cdb))
	var negative := TextTokenizer.tokenize("\\c[-1]x")
	if negative.size() != 2 or negative[0].kind != TextTokenizer.Kind.COLOR or negative[0].number != -1:
		failures.append("\\c[-1] should keep the negative colour index (got %s)" % str(negative))
	var wrap := MessageWindow.new(assets)
	add_child(wrap)
	wrap.open("\\c[-1]wrapped")
	wrap.revealed = 1e9
	wrap.finished = true
	if wrap.laid_out_characters() != 7:
		failures.append("a negative colour must not drop glyphs (got %d)" % wrap.laid_out_characters())
	var db_window := MessageWindow.new(assets)
	add_child(db_window)
	db_window.open("\\cdb[21:78:0]cdbtest")
	db_window.revealed = 1e9
	db_window.finished = true
	if db_window.laid_out_characters() != 7:
		failures.append("a database colour must not drop glyphs (got %d)" % db_window.laid_out_characters())

	# 3e. Nested brackets: \udb[28:\v[160]:0] must not be cut at the inner ']'.
	var nested_raw := "\\udb[28:\\v[160]:0]x"
	var nested := TextTokenizer.tokenize(nested_raw)
	if TextTokenizer.to_source(nested) != nested_raw:
		failures.append("nested brackets must round-trip (got %s)" % TextTokenizer.to_source(nested))
	if TextTokenizer.plain_text(nested) != "x":
		failures.append("a nested database escape must leave no ':0]' behind (got %s)" % TextTokenizer.plain_text(nested))

	# 3f. Centered mode (position_mode == 2005): 600px container clamped in y=42..540,
	# default LEFT-aligned paragraph text while honoring \f[n], \c[n], <C>, and <R>.
	var center_win := MessageWindow.new(assets)
	add_child(center_win)
	center_win.set_position_mode(2005)
	var log_lines := PackedStringArray([
		"\\c[1]Update Log\\c[0]",
		"Line 2 left paragraph",
		"Line 3 \\f[14]small\\f[0] text",
		"Line 4",
		"Line 5",
		"Line 6",
		"Line 7",
		"Line 8",
		"Line 9",
		"Line 10",
		"Line 11",
		"<C>Centered",
		"<R>Right",
	])
	center_win.open("\n".join(log_lines))
	center_win.revealed = 1e9
	center_win.finished = true
	var center_box := center_win.bubble_rect()
	if not is_equal_approx(center_box.size.x, 600.0) or not is_equal_approx(center_box.position.x, 212.0):
		failures.append("2005 box must be 600px centered at x=212 (got %s)" % str(center_box))
	if MessageWindow.CENTER_FONT_SIZE != 20 or not is_equal_approx(MessageWindow.CENTER_LINE_HEIGHT, 26.0):
		failures.append("2005 typography must be 20px / 26px")
	if center_win.character_size(0) != 20:
		failures.append("2005 body text must render at 20px (got %d)" % center_win.character_size(0))
	if center_box.position.y < 42.0 or center_box.end.y > 540.0:
		failures.append("2005 box must stay inside y=42..540 (got %s)" % str(center_box))
	var center_prev := Rect2()
	for i in center_win.laid_out_characters():
		var cell := center_win.character_rect(i)
		if not center_box.encloses(cell):
			failures.append("2005 char %d escapes container: %s (box=%s)" % [i, str(cell), str(center_box)])
			break
		if i > 0 and center_prev.intersects(cell):
			failures.append("2005 chars %d and %d overlap" % [i - 1, i])
			break
		center_prev = cell
	var left_start_x := center_win.character_rect(0).position.x
	if absf(left_start_x - (center_box.position.x + MessageWindow.CENTER_PADDING_X)) > 1.0:
		failures.append("2005 default text must be left-aligned at padding_x (got x=%.1f)" % left_start_x)
	var centered_line_x := center_win.character_rect(center_win.laid_out_characters() - 13).position.x
	var right_line_x := center_win.character_rect(center_win.laid_out_characters() - 5).position.x
	if not (centered_line_x > left_start_x and right_line_x > centered_line_x):
		failures.append("2005 must still honor <C> and <R> (left=%.1f center=%.1f right=%.1f)" % [left_start_x, centered_line_x, right_line_x])
	var pause_tex := assets.texture(MessageWindow.CURSOR_FALLBACK_TEXTURE)
	if not assets.using_fallback and pause_tex != null and (pause_tex.get_width() != 17 or pause_tex.get_height() != 90):
		failures.append("SystemFile/Text_Pause.png should be 17x90 (got %dx%d)" % [pause_tex.get_width(), pause_tex.get_height()])

	# 3g. Nameplate: 28px tall capsule pill with 18px pure white text, charcoal ring, and flat grey fill.
	var plate := Nameplate.new(assets)
	add_child(plate)
	plate.show_speaker("妹妹", Vector2(188, 464))
	var plate_r := plate.plate_rect()
	if not plate.is_visible or not is_equal_approx(plate_r.size.y, 28.0) or plate_r.size.x < Nameplate.MIN_WIDTH:
		failures.append("nameplate pill rect mismatch (got %s)" % str(plate_r))
	if plate._style.bg_color != Nameplate.BACKGROUND or plate._style.corner_radius_top_left != 14 or plate._inner_style.bg_color != Nameplate.INNER_COLOR or plate._inner_style.border_width_top != 0:
		failures.append("nameplate must use the dark charcoal outer band, 14px capsule radius, and flat grey fill")

	# 4. The choice window stacks rows without overlap and stays anchored on Sys3/Sys4.
	var choice := ChoiceWindow.new(assets)
	add_child(choice)
	# Opcode-102 labels keep their WOLF escapes after variable expansion; the window paints
	# the plain text only, never \c[..] or <C> (report §4.1).
	if choice.display_text("\\c[1]继续\\c[0]") != "继续":
		failures.append("choice labels must paint without colour codes (got %s)" % choice.display_text("\\c[1]继续\\c[0]"))
	choice.open(PackedStringArray(["New game", "Load", "Quit"]), Vector2(260, 220), true, 0)
	var rows := choice.row_rects()
	if rows.size() != 3:
		failures.append("choice rows should be 3 (got %d)" % rows.size())
	for i in rows.size():
		if i > 0 and rows[i - 1].intersects(rows[i]):
			failures.append("choice rows %d and %d overlap" % [i - 1, i])
		if rows[i].size.y < ChoiceWindow.FONT_SIZE:
			failures.append("row %d is shorter than the font" % i)
	var expected_pitch := choice.line_height()
	if not is_equal_approx(expected_pitch, 27.0):
		failures.append("choice line height should be 27.0 (got %.1f)" % expected_pitch)
	if rows.size() > 1 and not is_equal_approx(rows[1].position.y - rows[0].position.y, expected_pitch):
		failures.append("row pitch should be %.1f" % expected_pitch)
	choice.open(PackedStringArray(["A", "B"]), Vector2(512, 220), true, 0)
	var explicit_choice := choice.window_rect()
	if not explicit_choice.get_center().is_equal_approx(Vector2(512.0, 288.0)):
		failures.append("standard choice window must align vertically with screen midline y=288 (got %s)" % str(explicit_choice))
	choice.open(PackedStringArray(["A", "B"]), Vector2(260, 220), true, 0)
	var left_choice := choice.window_rect()
	if not left_choice.get_center().is_equal_approx(Vector2(260.0, 288.0)):
		failures.append("standard choice window must preserve Sys3 X while centering Y at 288 (got %s)" % str(left_choice))
	choice.open(PackedStringArray(["A", "B"]), Vector2(-1, -1), true, 0)
	var centered_choice := choice.window_rect()
	if not is_equal_approx(centered_choice.position.x, 512.0 - centered_choice.size.x * 0.5) \
			or not is_equal_approx(centered_choice.position.y, 288.0 - centered_choice.size.y * 0.5):
		failures.append("the -1 sentinel must center the choice window (got %s)" % str(centered_choice))
	if not is_equal_approx(ChoiceWindow.FONT_SIZE, 20.0) or not is_equal_approx(ChoiceWindow.MIN_WIDTH, 240.0):
		failures.append("choice typography must be 20px with a 240px minimum width")
	choice.open(PackedStringArray(["是", "否"]), Vector2(260, 220), true, 0)
	if choice.window_size().x < 240.0:
		failures.append("short yes/no choice window width must be at least 240px (got %.1f)" % choice.window_size().x)
	if ChoiceWindow.SELECTED_COLOR != Color.WHITE:
		failures.append("selected choice text must be pure white")
	var full_width := choice.label_width("Adventure")
	var inline_width := choice.label_width("\\f[12]Adventure")
	if choice.display_text("\\f[12]Adventure") != "Adventure" or inline_width >= full_width:
		failures.append("inline choice font sizes must shrink runs without leaking tags (full=%.1f inline=%.1f)" % [full_width, inline_width])
	choice.open(PackedStringArray(["A", "B"]), Vector2(10, 10), true, 0)
	var clamped_choice := choice.window_rect()
	if clamped_choice.position.x < 24.0 or clamped_choice.position.y < 48.0:
		failures.append("choice window must clamp into safe area (got %s)" % str(clamped_choice))
	choice.open(PackedStringArray(["A", "B"]), Vector2(512, 1000), true, 0)
	if choice.window_rect().position.y < 1000.0:
		failures.append("off-screen parked choice window must remain off-screen (got %s)" % str(choice.window_rect()))

	# 4b. Empty trailing/middle choice options are skipped in layout/movement while keeping
	# their original VM indices on hit test/confirm.
	choice.open(PackedStringArray(["First", "", "Third"]), Vector2(260, 220), true, 0)
	if choice.count() != 2 or choice.row_rects().size() != 2:
		failures.append("empty choice options should be omitted from visible count/rows")
	choice.move(1)
	if choice.selected != 2:
		failures.append("moving down past an empty option should land on original index 2 (got %d)" % choice.selected)

	# 4c. Touch mode hides default pre-selection cursor on open and restores it on keyboard/gamepad move.
	choice.set_touch_mode(true)
	choice.open(PackedStringArray(["Yes", "No"]), Vector2(260, 220), true, 0)
	if choice._show_selection_cursor:
		failures.append("touch_mode open() must hide default selection cursor")
	choice.move(1)
	if not choice._show_selection_cursor:
		failures.append("move() must restore selection cursor after touch_mode open()")
	choice.set_touch_mode(false)
	choice.open(PackedStringArray(["Yes", "No"]), Vector2(260, 220), true, 0)
	if not choice._show_selection_cursor:
		failures.append("desktop open() must keep selection cursor visible")
	choice.open(PackedStringArray(["First", "Second", ""]), Vector2(260, 220), true, 0)
	var hidden_hit := choice.hover_at(choice.row_rects()[1].get_center())
	if hidden_hit != 1:
		failures.append("hover on second visible row should return original index 1 (got %d)" % hidden_hit)
	if choice.hover_at(choice.row_rects()[1].get_center()) != 1:
		failures.append("repeated hover_at on same row must remain idempotent")
	if choice._cached_option_data.size() != 3 or choice._cached_option_data[0]["plain"] != "First":
		failures.append("ChoiceWindow.open must cache parsed option runs and plain text")
	choice.open(PackedStringArray(["", "VisibleFirst", "VisibleSecond"]), Vector2(260, 220), true, 0)
	if choice.selected != 1:
		failures.append("ChoiceWindow.open must snap selected to first visible option when index 0 is empty (got %d)" % choice.selected)

	# Touch row height widens to 36px while desktop stays 27px, and hits_any_row matches row_rects.
	choice.set_touch_mode(true)
	choice.open(PackedStringArray(["Tap A", "Tap B"]), Vector2(260, 220), true, 0)
	if not is_equal_approx(choice.line_height(), ChoiceWindow.TOUCH_LINE_HEIGHT):
		failures.append("touch mode choice line height should be %.1f (got %.1f)" % [ChoiceWindow.TOUCH_LINE_HEIGHT, choice.line_height()])
	var touch_rows := choice.row_rects()
	if touch_rows.is_empty() or not choice.hits_any_row(touch_rows[0].get_center()) or choice.hits_any_row(Vector2(10, 10)):
		failures.append("hits_any_row must match visible row_rects")

	# Tall touch-mode choices stay centered at y=288 without a bottom MessageWindow, and tighten
	# above bubble_rect().position.y - 8.0 when a bottom MessageWindow is open.
	var tall_opts := PackedStringArray(["1", "2", "3", "4", "5", "6", "7", "8"])
	choice.open(tall_opts, Vector2(512, 220), true, 0)
	if not is_equal_approx(choice.window_rect().get_center().y, 288.0):
		failures.append("tall touch choice without bottom MessageWindow must stay centered at y=288 (got %s)" % str(choice.window_rect()))
	var bottom_prompt := MessageWindow.new(assets)
	add_child(bottom_prompt)
	bottom_prompt.open("第一行\n第二行\n第三行\n第四行")
	choice.bottom_limit_provider = func() -> float:
		if bottom_prompt.is_open() and bottom_prompt.position_mode == WolfConst.MSG_POS_BOTTOM:
			return bottom_prompt.bubble_rect().position.y - 8.0
		return -1.0
	var avoided_rect := choice.window_rect()
	var prompt_rect := bottom_prompt.bubble_rect()
	if avoided_rect.intersects(prompt_rect) or avoided_rect.end.y > prompt_rect.position.y - 8.0 + 0.1 or avoided_rect.position.y < 48.0:
		failures.append("tall touch choice must stay above open bottom MessageWindow (choice=%s msg=%s)" % [str(avoided_rect), str(prompt_rect)])
	bottom_prompt.set_bottom_safe_inset(24.0)
	var lifted_prompt_rect := bottom_prompt.bubble_rect()
	var lifted_choice_rect := choice.window_rect()
	if not is_equal_approx(lifted_prompt_rect.end.y, MessageWindow.BUBBLE_BOTTOM - 24.0):
		failures.append("bottom_safe_inset(24) must lift bubble bottom by 24px (got %.1f)" % lifted_prompt_rect.end.y)
	if lifted_choice_rect.intersects(lifted_prompt_rect) or lifted_choice_rect.end.y > lifted_prompt_rect.position.y - 8.0 + 0.1:
		failures.append("choice bottom_limit_provider must clear lifted MessageWindow (choice=%s msg=%s)" % [str(lifted_choice_rect), str(lifted_prompt_rect)])
	bottom_prompt.set_bottom_safe_inset(100.0)
	if not is_equal_approx(bottom_prompt.bubble_rect().end.y, MessageWindow.BUBBLE_BOTTOM - 64.0):
		failures.append("bottom_safe_inset must clamp at 64px (got %.1f)" % bottom_prompt.bubble_rect().end.y)
	bottom_prompt.set_bottom_safe_inset(0.0)
	if not is_equal_approx(bottom_prompt.bubble_rect().end.y, MessageWindow.BUBBLE_BOTTOM):
		failures.append("bottom_safe_inset(0) must restore BUBBLE_BOTTOM (got %.1f)" % bottom_prompt.bubble_rect().end.y)
	choice.open(PackedStringArray(["是", "否"]), Vector2(512, 220), true, 0)
	if not is_equal_approx(choice.window_rect().get_center().y, 288.0):
		failures.append("short choice with open bottom MessageWindow must keep center y=288 (got %s)" % str(choice.window_rect()))
	bottom_prompt.set_position_mode(WolfConst.MSG_POS_CENTER)
	choice.open(tall_opts, Vector2(512, 220), true, 0)
	if not is_equal_approx(choice.window_rect().get_center().y, 288.0):
		failures.append("tall choice with centered MessageWindow must keep center y=288 (got %s)" % str(choice.window_rect()))
	choice.bottom_limit_provider = Callable()
	bottom_prompt.close()
	choice.close()
	choice.set_touch_mode(false)

	# Changing touch_mode while ChoiceWindow is open is deferred until the next open().
	choice.open(PackedStringArray(["Opt A", "Opt B"]), Vector2(260, 220), true, 0)
	var desktop_lh := choice.line_height()
	var desktop_rect := choice.window_rect()
	choice.set_touch_mode(true)
	if not is_equal_approx(choice.line_height(), desktop_lh) or not choice.window_rect().is_equal_approx(desktop_rect):
		failures.append("set_touch_mode while open must not shift line_height or window_rect mid-choice (lh=%.1f rect=%s)" % [choice.line_height(), str(choice.window_rect())])
	choice.open(PackedStringArray(["Opt A", "Opt B"]), Vector2(260, 220), true, 0)
	if not is_equal_approx(choice.line_height(), ChoiceWindow.TOUCH_LINE_HEIGHT) or choice.window_rect().size.y <= desktop_rect.size.y:
		failures.append("deferred touch_mode must apply on next ChoiceWindow.open() (lh=%.1f rect=%s)" % [choice.line_height(), str(choice.window_rect())])
	choice.close()
	choice.set_touch_mode(false)

	# Large \f[32] glyphs expand bubble height without clipping, and confirm fast-forward stops at next \! wait.
	var big_msg := MessageWindow.new(assets)
	add_child(big_msg)
	big_msg.open("\\f[32]大字\n第二行")
	var big_bubble := big_msg.bubble_rect()
	for idx in big_msg.laid_out_characters():
		if not big_bubble.encloses(big_msg.character_rect(idx)):
			failures.append("\\f[32] glyph %d escaped bubble %s" % [idx, str(big_bubble)])
			break
	var wait_ff := MessageWindow.new(assets)
	add_child(wait_ff)
	wait_ff.open("abc\\!def")
	wait_ff.confirm()
	if not wait_ff.waiting_for_continue or int(wait_ff.revealed) != 3 or wait_ff.finished:
		failures.append("fast-forward confirm must stop at mid-message \\! wait (revealed=%d wait=%s fin=%s)" % [int(wait_ff.revealed), str(wait_ff.waiting_for_continue), str(wait_ff.finished)])
	wait_ff.confirm()
	wait_ff.confirm()
	if not wait_ff.finished:
		failures.append("subsequent confirm after \\! wait must finish remaining text")

	# Relayout while open must not replay already-passed pauses/waits or clear active waits,
	# while fresh open() still fires index-0 boundary events.
	var lead_pause := MessageWindow.new(assets)
	add_child(lead_pause)
	lead_pause.open("\\.ab")
	if lead_pause._pause_timer <= 0.0:
		failures.append("fresh open() must dispatch index-0 \\. pause immediately")
	lead_pause.set_bottom_safe_inset(16.0)
	lead_pause._process(0.30)
	lead_pause._process(0.03)
	if int(lead_pause.revealed) != 1 or lead_pause._pause_timer > 0.0:
		failures.append("relayout during index-0 pause must not replay index-0 pause (revealed=%d pause=%.2f)" % [
			int(lead_pause.revealed), lead_pause._pause_timer])

	var relayout_win := MessageWindow.new(assets)
	add_child(relayout_win)
	relayout_win.open("a\\.b\\!c")
	relayout_win._process(0.03)
	if int(relayout_win.revealed) != 1 or relayout_win._pause_timer <= 0.0:
		failures.append("relayout probe must hit initial \\. pause")
	relayout_win._process(0.30)
	relayout_win.set_bottom_safe_inset(24.0)
	relayout_win._process(0.03)
	if int(relayout_win.revealed) != 2 or relayout_win._pause_timer > 0.0 or not relayout_win.waiting_for_continue:
		failures.append("set_bottom_safe_inset must not replay passed \\. pause (revealed=%d pause=%.2f wait=%s)" % [
			int(relayout_win.revealed), relayout_win._pause_timer, str(relayout_win.waiting_for_continue)])
	relayout_win.set_position_mode(WolfConst.MSG_POS_CENTER)
	if not relayout_win.waiting_for_continue:
		failures.append("set_position_mode must preserve active \\! waiting_for_continue state")
	relayout_win.confirm()
	relayout_win._process(0.03)
	if not relayout_win.finished or relayout_win._pause_timer > 0.0:
		failures.append("confirming after relayout must finish without replaying \\. or \\! (fin=%s pause=%.2f)" % [
			str(relayout_win.finished), relayout_win._pause_timer])

	# Per-char instant reveal honors \< (instant off) and stops on \. / \! events inside \> blocks.
	var inst_off := MessageWindow.new(assets)
	add_child(inst_off)
	inst_off.open("ab\\>cde\\<fg")
	inst_off._process(0.03)
	if int(inst_off.revealed) != 1:
		failures.append("chars before \\> must still typewrite normally (got %d)" % int(inst_off.revealed))
	inst_off._process(0.025)
	if int(inst_off.revealed) != 5 or inst_off.finished:
		failures.append("\\> must reveal cde in one frame and \\< must stop before fg (revealed=%d fin=%s)" % [
			int(inst_off.revealed), str(inst_off.finished)])
	inst_off._process(0.03)
	if int(inst_off.revealed) != 6 or inst_off.finished:
		failures.append("chars after \\< must resume normal typewriter pacing (revealed=%d fin=%s)" % [
			int(inst_off.revealed), str(inst_off.finished)])

	var inst_events := MessageWindow.new(assets)
	add_child(inst_events)
	inst_events.open("\\>ab\\.cd\\!ef\\<gh")
	inst_events._process(0.016)
	if int(inst_events.revealed) != 2 or inst_events._pause_timer <= 0.0:
		failures.append("\\> block must stop at mid-block \\. pause (revealed=%d pause=%.2f)" % [
			int(inst_events.revealed), inst_events._pause_timer])
	inst_events._process(0.30)
	inst_events._process(0.016)
	if int(inst_events.revealed) != 4 or not inst_events.waiting_for_continue:
		failures.append("\\> block must resume after \\. and stop at \\! wait (revealed=%d wait=%s)" % [
			int(inst_events.revealed), str(inst_events.waiting_for_continue)])
	inst_events.confirm()
	inst_events._process(0.016)
	if int(inst_events.revealed) != 6 or inst_events.finished:
		failures.append("after \\! confirm, remaining \\> chars must reveal instantly and stop at \\< (revealed=%d fin=%s)" % [
			int(inst_events.revealed), str(inst_events.finished)])
	inst_events._process(1.0)
	if not inst_events.finished:
		failures.append("remaining chars after \\< must finish when time advances")

	# 4c. Backlog uses the isolated system UI font, supports key echo scrolling, and yields to title confirm.
	var overlays := PlayOverlays.new()
	add_child(overlays)
	for idx in range(40):
		overlays.push_backlog("backlog font probe %d" % idx)
	overlays.open_backlog()
	if overlays._backlog_label.get_theme_font("font") != UiSkin.system_ui_font():
		failures.append("backlog text must use UiSkin.system_ui_font()")
	if overlays._backlog_header == null or not overlays._backlog_header.text.contains("W/S"):
		failures.append("backlog header should document Up/Down or W/S scrolling")
	overlays._backlog_scroll.scroll_vertical = 100
	var echo_up := InputEventKey.new()
	echo_up.keycode = KEY_UP
	echo_up.pressed = true
	echo_up.echo = true
	overlays._input(echo_up)
	if overlays._backlog_scroll.scroll_vertical >= 100:
		failures.append("backlog must scroll continuously on directional key echo (got %d)" % overlays._backlog_scroll.scroll_vertical)
	overlays.close_backlog()
	overlays.open_title_confirm()
	overlays.open_backlog()
	if overlays.backlog_open():
		failures.append("open_backlog must stay blocked while title_confirm is open")
	overlays.cancel_title_confirm()
	overlays._build_save_transfer()
	if overlays._transfer_close_btn == null or overlays._transfer_close_btn.text != "关闭（Esc）":
		failures.append("desktop save transfer close button should show Esc hint")
	overlays.set_touch_ui_enabled(true)
	if overlays._transfer_close_btn.text != "关闭":
		failures.append("touch mode save transfer close button must hide Esc suffix (got %s)" % overlays._transfer_close_btn.text)
	overlays.set_touch_ui_enabled(false)
	var prefs_probe := DisplayAndHotkeyPrefs.new()
	var safe_insets: Dictionary = prefs_probe.apply_safe_area(self, overlays)
	if DisplayServer.get_name() == "headless" and not safe_insets.is_empty():
		failures.append("apply_safe_area must return empty Dictionary in headless mode (got %s)" % str(safe_insets))

	# 4d. TextStyleEngine core rules, MessageWindow \N/\E outline state, and ChoiceWindow unexpanded tokens.
	var engine_align := _TextStyleEngine.parse_lines("<C>Mid<L>\nLeftNext", {
		"default_font_px": 20,
		"default_outline": true,
	})
	var engine_lines: Array = engine_align["lines"]
	if engine_lines.size() != 2 \
			or int(engine_lines[0]["align"]) != HORIZONTAL_ALIGNMENT_CENTER \
			or int(engine_lines[1]["align"]) != HORIZONTAL_ALIGNMENT_LEFT:
		failures.append("TextStyleEngine must apply trailing <L> only to subsequent lines (got %s)" % str(engine_lines))
	var engine_split := _TextStyleEngine.parse_lines("<C>Left<R>Right", {
		"default_font_px": 20,
		"allow_right_tail_split": true,
	})
	var split_line: Dictionary = engine_split["lines"][0]
	var split_chunks: Array = split_line["chunks"]
	if int(split_line["tail_from"]) != 1 or split_chunks.size() != 2 \
			or String(split_chunks[0]["text"]) != "Left" or String(split_chunks[1]["text"]) != "Right":
		failures.append("TextStyleEngine must split inline <R> tail into a separate chunk (got %s)" % str(split_line))
	var engine_flat := _TextStyleEngine.parse_lines("One\nTwo", {
		"default_font_px": 20,
		"flatten_newlines": true,
	})
	if String(engine_flat["plain"]) != "One Two" or (engine_flat["lines"] as Array).size() != 1:
		failures.append("TextStyleEngine flatten_newlines must fold newlines into spaces (got '%s')" % String(engine_flat["plain"]))
	var engine_unexp := _TextStyleEngine.parse_lines("\\v[12]Hi\\cdb[21:7:0]", {"default_font_px": 20})
	if String(engine_unexp["plain"]) != "Hi" or engine_unexp["unexpanded_tokens"] != ["\\v[12]", "\\cdb[21:7:0]"]:
		failures.append("TextStyleEngine must capture unexpanded tokens without painting them (got %s)" % str(engine_unexp))

	var outline_win := MessageWindow.new(assets)
	add_child(outline_win)
	outline_win.open("Plain")
	if not outline_win.character_outline(0) or not outline_win.character_outline(4):
		failures.append("MessageWindow must keep default outline enabled for plain dialogue")
	outline_win.open("A\\NB\\EC")
	if not outline_win.character_outline(0) or outline_win.character_outline(1) or not outline_win.character_outline(2):
		failures.append("MessageWindow \\N must disable outline and \\E must re-enable it (got %s/%s/%s)" % [
			str(outline_win.character_outline(0)),
			str(outline_win.character_outline(1)),
			str(outline_win.character_outline(2)),
		])

	var unexp_label := choice.display_text("\\v[42]选项\\cdb[21:2:0]")
	if unexp_label != "选项" or choice.last_unexpanded_tokens() != ["\\v[42]", "\\cdb[21:2:0]"]:
		failures.append("ChoiceWindow must hide unexpanded tokens while recording them (label='%s' tokens=%s)" % [
			unexp_label,
			str(choice.last_unexpanded_tokens()),
		])
	var plain_runs: Array = choice._label_runs("Plain")
	if plain_runs.size() != 1 or not bool(plain_runs[0].get("outline", false)):
		failures.append("ChoiceWindow plain runs must keep default outline enabled (got %s)" % str(plain_runs))
	var toggle_runs: Array = choice._label_runs("A\\NB\\EC")
	if toggle_runs.size() != 3 \
			or not bool(toggle_runs[0].get("outline", false)) \
			or bool(toggle_runs[1].get("outline", true)) \
			or not bool(toggle_runs[2].get("outline", false)):
		failures.append("ChoiceWindow must honor \\N and \\E outline toggles on runs (got %s)" % str(toggle_runs))

	# 4e. B4.4: TextTokenizer repeated unclosed \c[ runs in linear time & ChoiceWindow clips oversized lists + scrolls.
	var unclosed_spam := "\\c[".repeat(5000)
	var tok_t0 := Time.get_ticks_msec()
	var spam_tokens := TextTokenizer.tokenize(unclosed_spam)
	var tok_elapsed := Time.get_ticks_msec() - tok_t0
	if TextTokenizer.to_source(spam_tokens) != unclosed_spam or tok_elapsed > 500:
		failures.append("TextTokenizer must tokenize 5000x unclosed \\c[ in linear time and round-trip (elapsed=%dms)" % tok_elapsed)
	var unclosed_with_tail := "\\c[".repeat(3000) + "]"
	var tail_t0 := Time.get_ticks_msec()
	var tail_tokens := TextTokenizer.tokenize(unclosed_with_tail)
	var tail_elapsed := Time.get_ticks_msec() - tail_t0
	if TextTokenizer.to_source(tail_tokens) != unclosed_with_tail or tail_elapsed > 500:
		failures.append("TextTokenizer must stay linear even with a trailing ']' (elapsed=%dms)" % tail_elapsed)

	var oversized_opts := PackedStringArray()
	for idx in range(30):
		oversized_opts.append("Option %02d" % idx)
	choice.set_touch_mode(false)
	choice.open(oversized_opts, Vector2(512, 288), true, 0)
	var big_rect := choice.window_rect()
	var clipped_rows := choice.row_rects()
	if clipped_rows.is_empty() or clipped_rows.size() >= 30:
		failures.append("ChoiceWindow must clip row_rects() for 30-item list (got %d rows)" % clipped_rows.size())
	for r_idx in range(clipped_rows.size()):
		var r: Rect2 = clipped_rows[r_idx]
		if not big_rect.encloses(r) or r.end.y > big_rect.end.y + 0.01:
			failures.append("ChoiceWindow row %d (%s) escapes window_rect (%s)" % [r_idx, str(r), str(big_rect)])
			break
	var below_pt := Vector2(big_rect.get_center().x, big_rect.end.y + 18.0)
	if choice.hits_any_row(below_pt) or choice.hover_at(below_pt) != -1:
		failures.append("ChoiceWindow must not expose ghost hitboxes below window_rect.end.y")
	choice.move(25)
	var scrolled_rows := choice.row_rects()
	var last_hover := choice.hover_at(scrolled_rows[-1].get_center())
	if choice.selected != 25 or last_hover < 17:
		failures.append("ChoiceWindow.move(25) must scroll window and hover_at must map to scrolled index (sel=%d hover=%d)" % [choice.selected, last_hover])
	choice.close()

	# 4f. Static MessageWindow must not redraw its main Control while the pause cursor blinks.
	var blink_win := MessageWindow.new(assets)
	add_child(blink_win)
	var main_draw_count := [0]
	var cursor_draw_count := [0]
	blink_win.draw.connect(func() -> void: main_draw_count[0] += 1)
	if blink_win._cursor_node == null:
		failures.append("MessageWindow must create a dedicated _cursor_node child for pause cursor blinking")
	else:
		blink_win._cursor_node.draw.connect(func() -> void: cursor_draw_count[0] += 1)
	blink_win.open("Hello")
	blink_win._process(1.0)
	await get_tree().process_frame
	await get_tree().process_frame
	if not blink_win.finished or not blink_win.waiting_for_confirm:
		failures.append("blink probe MessageWindow should be finished and waiting for confirm")
	main_draw_count[0] = 0
	cursor_draw_count[0] = 0
	for _i in range(6):
		blink_win._process(0.30)
		await get_tree().process_frame
	if main_draw_count[0] != 0:
		failures.append("static waiting MessageWindow must not trigger main _draw() on pause-cursor blink frames (got %d)" % main_draw_count[0])
	if blink_win._cursor_node != null and not blink_win._cursor_node.visible:
		failures.append("pause cursor child node must stay visible while waiting for confirm")
	if DisplayServer.get_name() != "headless" and cursor_draw_count[0] <= 0:
		failures.append("pause cursor child node should redraw during blink frames")
	blink_win.queue_free()

	# 5. Off-screen render: the window rect must actually contain lit pixels. The dummy
	# renderer that --headless selects has no textures at all, so the pixel assertion only
	# runs when a real renderer is present (windowed run, or the gate's LWsmf_RENDER=1).
	if DisplayServer.get_name() == "headless" and OS.get_environment("LWsmf_RENDER") != "1":
		print("DIALOG_DRAW_RENDER_SKIPPED headless dummy renderer")
		if failures.is_empty():
			print("DIALOG_DRAW_TEST_OK")
			return true
		for failure in failures:
			print("DIALOG_DRAW_TEST_FAILED: ", failure)
		return false
	var viewport := SubViewport.new()
	viewport.size = Vector2i(1024, 576)
	viewport.transparent_bg = false
	viewport.render_target_update_mode = SubViewport.UPDATE_ONCE
	add_child(viewport)
	var stage := PictureStage.new(assets)
	viewport.add_child(stage)
	var drawn := MessageWindow.new(assets)
	stage.layer(PictureStage.LAYER_MESSAGE_FRAME).add_child(drawn)
	drawn.open(SAMPLE)
	drawn.revealed = 1e9
	drawn.finished = true
	drawn.waiting_for_confirm = true
	var drawn_plate := Nameplate.new(assets)
	stage.layer(PictureStage.LAYER_NAMEPLATE).add_child(drawn_plate)
	var db := drawn.bubble_rect()
	drawn_plate.show_speaker("妹妹", Vector2(db.position.x + 14.0, db.position.y - 28.0))
	var drawn_choice := ChoiceWindow.new(assets)
	stage.layer(PictureStage.LAYER_CHOICE_PANEL).add_child(drawn_choice)
	drawn_choice.open(PackedStringArray(["New game", "Load", "Quit"]), Vector2(-1, -1), true, 0)
	await get_tree().process_frame
	await get_tree().process_frame
	var image := viewport.get_texture().get_image()
	if image == null:
		failures.append("viewport produced no image")
	else:
		var lit := _lit_pixels(image, Rect2i(64, 408, 960, 168))
		if lit < 5000:
			failures.append("message window drew only %d lit pixels" % lit)
		var dir := DirAccess.open("user://")
		if dir != null and not dir.dir_exists("screens"):
			dir.make_dir("screens")
		image.save_png(ProjectSettings.globalize_path("user://screens/dialog_draw.png"))
		print("DIALOG_DRAW_SCREENSHOT ", ProjectSettings.globalize_path("user://screens/dialog_draw.png"))

	# Also verify position_mode == 2005 container rendering.
	drawn_plate.hide_speaker()
	drawn_choice.close()
	drawn.set_position_mode(2005)
	drawn.open("\n".join(log_lines))
	drawn.revealed = 1e9
	drawn.finished = true
	drawn.waiting_for_confirm = true
	viewport.render_target_update_mode = SubViewport.UPDATE_ONCE
	await get_tree().process_frame
	await get_tree().process_frame
	var center_image := viewport.get_texture().get_image()
	if center_image == null:
		failures.append("2005 viewport produced no image")
	else:
		var cb := drawn.bubble_rect()
		var center_lit := _lit_pixels(center_image, Rect2i(int(cb.position.x), int(cb.position.y), int(cb.size.x), int(cb.size.y)))
		if center_lit < 5000:
			failures.append("2005 container drew only %d lit pixels" % center_lit)

	if failures.is_empty():
		print("DIALOG_DRAW_TEST_OK")
		return true
	for failure in failures:
		print("DIALOG_DRAW_TEST_FAILED: ", failure)
	return false


static func _lit_pixels(image: Image, rect: Rect2i) -> int:
	var count := 0
	for y in range(rect.position.y, min(rect.position.y + rect.size.y, image.get_height())):
		for x in range(rect.position.x, min(rect.position.x + rect.size.x, image.get_width())):
			var c := image.get_pixel(x, y)
			if c.r + c.g + c.b > 0.12:
				count += 1
	return count

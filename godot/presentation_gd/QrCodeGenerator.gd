class_name QrCodeGenerator
extends RefCounted
## Pure GDScript ISO/IEC 18004 QR code encoder (Versions 1..10, Error Correction M)
## producing crisp Image and ImageTexture outputs with quiet zones.

const ALPHANUMERIC_CHARS := "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ $%*+-./:"
const FORMAT_MASK := 0x5412
const FORMAT_POLY := 0x537
const VERSION_POLY := 0x1F25

# Version 1..10 EC Level M block specifications:
# [total_data_bytes, ec_bytes_per_block, g1_blocks, g1_data_bytes, g2_blocks, g2_data_bytes]
const VERSION_SPEC_M: Array = [
	[],
	[16, 10, 1, 16, 0, 0],   # V1 (21x21)
	[28, 16, 1, 28, 0, 0],   # V2 (25x25)
	[44, 26, 1, 44, 0, 0],   # V3 (29x29)
	[64, 18, 2, 32, 0, 0],   # V4 (33x33)
	[86, 24, 2, 43, 0, 0],   # V5 (37x37)
	[108, 16, 4, 27, 0, 0],  # V6 (41x41)
	[124, 18, 4, 31, 0, 0],  # V7 (45x45)
	[154, 22, 2, 38, 2, 39], # V8 (49x49)
	[182, 22, 3, 36, 2, 37], # V9 (53x53)
	[216, 26, 4, 43, 1, 44], # V10 (57x57)
]

const ALIGNMENT_COORDS: Array = [
	[],
	[],
	[6, 18],
	[6, 22],
	[6, 26],
	[6, 30],
	[6, 34],
	[6, 22, 38],
	[6, 24, 42],
	[6, 26, 46],
	[6, 28, 50],
]

static var _gf_exp: PackedInt32Array = PackedInt32Array()
static var _gf_log: PackedInt32Array = PackedInt32Array()
static var _rs_gen_cache: Dictionary = {}


static func _ensure_gf_tables() -> void:
	if not _gf_exp.is_empty():
		return
	_gf_exp.resize(512)
	_gf_log.resize(256)
	var x := 1
	for i in range(255):
		_gf_exp[i] = x
		_gf_log[x] = i
		x <<= 1
		if (x & 0x100) != 0:
			x ^= 0x11D
	for i in range(255, 512):
		_gf_exp[i] = _gf_exp[i - 255]


static func _gf_mul(a: int, b: int) -> int:
	if a == 0 or b == 0:
		return 0
	return _gf_exp[_gf_log[a] + _gf_log[b]]


static func _rs_generator(ec_len: int) -> PackedInt32Array:
	if _rs_gen_cache.has(ec_len):
		return _rs_gen_cache[ec_len]
	_ensure_gf_tables()
	var poly := PackedInt32Array([1])
	for i in range(ec_len):
		var next := PackedInt32Array()
		next.resize(poly.size() + 1)
		next.fill(0)
		var root := _gf_exp[i]
		for j in range(poly.size()):
			next[j] ^= poly[j]
			next[j + 1] ^= _gf_mul(poly[j], root)
		poly = next
	_rs_gen_cache[ec_len] = poly
	return poly


static func _rs_compute_ec(data: PackedByteArray, ec_len: int) -> PackedByteArray:
	var gen := _rs_generator(ec_len)
	var rem := PackedInt32Array()
	rem.resize(ec_len)
	rem.fill(0)
	for byte_val in data:
		var factor := int(byte_val) ^ rem[0]
		for j in range(ec_len - 1):
			rem[j] = rem[j + 1]
		rem[ec_len - 1] = 0
		if factor != 0:
			for j in range(ec_len):
				rem[j] ^= _gf_mul(gen[j + 1], factor)
	var out := PackedByteArray()
	out.resize(ec_len)
	for j in range(ec_len):
		out[j] = rem[j] & 0xFF
	return out


static func _is_alphanumeric(text: String) -> bool:
	for i in range(text.length()):
		if ALPHANUMERIC_CHARS.find(text[i]) < 0:
			return false
	return true


static func _append_bits(bits: Array[int], value: int, count: int) -> void:
	for i in range(count - 1, -1, -1):
		bits.append((value >> i) & 1)


static func _build_data_codewords(text: String) -> Dictionary:
	var use_alnum := _is_alphanumeric(text)
	var payload_bytes := text.to_utf8_buffer()
	var item_count := text.length() if use_alnum else payload_bytes.size()

	var chosen_ver := -1
	for ver in range(1, VERSION_SPEC_M.size()):
		var spec: Array = VERSION_SPEC_M[ver]
		var total_bits := int(spec[0]) * 8
		var cc_bits := (9 if ver <= 9 else 11) if use_alnum else (8 if ver <= 9 else 16)
		var data_bits := 0
		if use_alnum:
			@warning_ignore("integer_division")
			var pairs := item_count / 2
			data_bits = pairs * 11 + (6 if (item_count % 2) == 1 else 0)
		else:
			data_bits = item_count * 8
		if 4 + cc_bits + data_bits <= total_bits:
			chosen_ver = ver
			break

	if chosen_ver < 0:
		return {"ok": false, "error": "URL 长度超出 QR 码最大容量"}

	var spec: Array = VERSION_SPEC_M[chosen_ver]
	var total_data_bytes := int(spec[0])
	var total_data_bits := total_data_bytes * 8
	var bits: Array[int] = []

	if use_alnum:
		_append_bits(bits, 0x2, 4)
		_append_bits(bits, item_count, 9 if chosen_ver <= 9 else 11)
		var idx := 0
		while idx + 1 < text.length():
			var c1 := ALPHANUMERIC_CHARS.find(text[idx])
			var c2 := ALPHANUMERIC_CHARS.find(text[idx + 1])
			_append_bits(bits, c1 * 45 + c2, 11)
			idx += 2
		if idx < text.length():
			_append_bits(bits, ALPHANUMERIC_CHARS.find(text[idx]), 6)
	else:
		_append_bits(bits, 0x4, 4)
		_append_bits(bits, item_count, 8 if chosen_ver <= 9 else 16)
		for b in payload_bytes:
			_append_bits(bits, int(b), 8)

	var term_len := mini(4, total_data_bits - bits.size())
	for _i in range(term_len):
		bits.append(0)
	while (bits.size() % 8) != 0:
		bits.append(0)

	var codewords := PackedByteArray()
	var pos := 0
	while pos + 8 <= bits.size():
		var val := 0
		for b in range(8):
			val = (val << 1) | bits[pos + b]
		codewords.append(val)
		pos += 8

	var pad_toggle := true
	while codewords.size() < total_data_bytes:
		codewords.append(0xEC if pad_toggle else 0x11)
		pad_toggle = not pad_toggle

	return {
		"ok": true,
		"version": chosen_ver,
		"codewords": codewords,
		"mode": "alphanumeric" if use_alnum else "byte",
	}


static func _interleave_blocks(version: int, data_cw: PackedByteArray) -> PackedByteArray:
	var spec: Array = VERSION_SPEC_M[version]
	var ec_len := int(spec[1])
	var g1_cnt := int(spec[2])
	var g1_len := int(spec[3])
	var g2_cnt := int(spec[4])
	var g2_len := int(spec[5])

	var data_blocks: Array[PackedByteArray] = []
	var ec_blocks: Array[PackedByteArray] = []
	var offset := 0
	for _i in range(g1_cnt):
		var blk := data_cw.slice(offset, offset + g1_len)
		data_blocks.append(blk)
		ec_blocks.append(_rs_compute_ec(blk, ec_len))
		offset += g1_len
	for _i in range(g2_cnt):
		var blk2 := data_cw.slice(offset, offset + g2_len)
		data_blocks.append(blk2)
		ec_blocks.append(_rs_compute_ec(blk2, ec_len))
		offset += g2_len

	var max_data_len := maxi(g1_len, g2_len)
	var out := PackedByteArray()
	for col in range(max_data_len):
		for blk in data_blocks:
			if col < blk.size():
				out.append(blk[col])
	for col in range(ec_len):
		for ec in ec_blocks:
			out.append(ec[col])
	return out


static func _bch_format(ec_bits: int, mask_id: int) -> int:
	var data := ((ec_bits & 0x3) << 3) | (mask_id & 0x7)
	var rem := data << 10
	for bit in range(14, 9, -1):
		if ((rem >> bit) & 1) != 0:
			rem ^= FORMAT_POLY << (bit - 10)
	return ((data << 10) | rem) ^ FORMAT_MASK


static func _bch_version(version: int) -> int:
	var rem := version << 12
	for bit in range(17, 11, -1):
		if ((rem >> bit) & 1) != 0:
			rem ^= VERSION_POLY << (bit - 12)
	return (version << 12) | rem


static func _set_fn(modules: PackedByteArray, fn_mask: PackedByteArray, n: int, x: int, y: int, dark: int) -> void:
	if x < 0 or x >= n or y < 0 or y >= n:
		return
	var idx := y * n + x
	modules[idx] = dark & 1
	fn_mask[idx] = 1


static func _draw_finder(modules: PackedByteArray, fn_mask: PackedByteArray, n: int, ox: int, oy: int) -> void:
	for dy in range(-1, 8):
		for dx in range(-1, 8):
			var xx := ox + dx
			var yy := oy + dy
			if xx < 0 or xx >= n or yy < 0 or yy >= n:
				continue
			var is_sep := dx == -1 or dx == 7 or dy == -1 or dy == 7
			var dark := 0
			if not is_sep:
				if dx == 0 or dx == 6 or dy == 0 or dy == 6:
					dark = 1
				elif dx >= 2 and dx <= 4 and dy >= 2 and dy <= 4:
					dark = 1
			_set_fn(modules, fn_mask, n, xx, yy, dark)


static func _draw_alignment(modules: PackedByteArray, fn_mask: PackedByteArray, n: int, cx: int, cy: int) -> void:
	for dy in range(-2, 3):
		for dx in range(-2, 3):
			var dark := 1 if (absi(dx) == 2 or absi(dy) == 2 or (dx == 0 and dy == 0)) else 0
			_set_fn(modules, fn_mask, n, cx + dx, cy + dy, dark)


static func _build_base_matrix(version: int) -> Dictionary:
	var n := 17 + 4 * version
	var modules := PackedByteArray()
	var fn_mask := PackedByteArray()
	modules.resize(n * n)
	fn_mask.resize(n * n)
	modules.fill(0)
	fn_mask.fill(0)

	_draw_finder(modules, fn_mask, n, 0, 0)
	_draw_finder(modules, fn_mask, n, n - 7, 0)
	_draw_finder(modules, fn_mask, n, 0, n - 7)

	for i in range(8, n - 8):
		var bit := 1 if (i % 2) == 0 else 0
		if fn_mask[6 * n + i] == 0:
			_set_fn(modules, fn_mask, n, i, 6, bit)
		if fn_mask[i * n + 6] == 0:
			_set_fn(modules, fn_mask, n, 6, i, bit)

	var coords: Array = ALIGNMENT_COORDS[version]
	for cy_val in coords:
		for cx_val in coords:
			var cx := int(cx_val)
			var cy := int(cy_val)
			if (cx <= 8 and cy <= 8) or (cx >= n - 9 and cy <= 8) or (cx <= 8 and cy >= n - 9):
				continue
			_draw_alignment(modules, fn_mask, n, cx, cy)

	# Reserve format info strips & dark module before placing data bits.
	for i in range(9):
		if i != 6:
			_set_fn(modules, fn_mask, n, i, 8, 0)
			_set_fn(modules, fn_mask, n, 8, i, 0)
	for i in range(8):
		_set_fn(modules, fn_mask, n, n - 1 - i, 8, 0)
	for i in range(7):
		_set_fn(modules, fn_mask, n, 8, n - 1 - i, 0)
	_set_fn(modules, fn_mask, n, 8, 4 * version + 9, 1)

	if version >= 7:
		var ver_bits := _bch_version(version)
		for i in range(18):
			var b := (ver_bits >> i) & 1
			@warning_ignore("integer_division")
			var a := i / 3
			var c := i % 3
			_set_fn(modules, fn_mask, n, a, n - 11 + c, b)
			_set_fn(modules, fn_mask, n, n - 11 + c, a, b)

	return {"size": n, "modules": modules, "fn_mask": fn_mask}


static func _place_data_bits(modules: PackedByteArray, fn_mask: PackedByteArray, n: int, stream: PackedByteArray) -> void:
	var bit_idx := 0
	var total_bits := stream.size() * 8
	var x := n - 1
	var upward := true
	while x >= 0:
		if x == 6:
			x -= 1
		for step in range(n):
			var y := (n - 1 - step) if upward else step
			for dx in range(2):
				var cx := x - dx
				if cx < 0:
					continue
				var idx := y * n + cx
				if fn_mask[idx] != 0:
					continue
				var bit := 0
				if bit_idx < total_bits:
					@warning_ignore("integer_division")
					var bpos := bit_idx / 8
					var shift := 7 - (bit_idx % 8)
					bit = (int(stream[bpos]) >> shift) & 1
					bit_idx += 1
				modules[idx] = bit
		x -= 2
		upward = not upward


static func _mask_condition(mask_id: int, x: int, y: int) -> bool:
	match mask_id:
		0:
			return ((y + x) % 2) == 0
		1:
			return (y % 2) == 0
		2:
			return (x % 3) == 0
		3:
			return ((y + x) % 3) == 0
		4:
			@warning_ignore("integer_division")
			var sy := y / 2
			@warning_ignore("integer_division")
			var sx := x / 3
			return ((sy + sx) % 2) == 0
		5:
			return (((y * x) % 2) + ((y * x) % 3)) == 0
		6:
			return ((((y * x) % 2) + ((y * x) % 3)) % 2) == 0
		_:
			return ((((y + x) % 2) + ((y * x) % 3)) % 2) == 0


static func _apply_format_bits(modules: PackedByteArray, n: int, mask_id: int) -> void:
	# EC Level M indicator = 0b00
	var fmt := _bch_format(0, mask_id)
	for i in range(15):
		var bit := (fmt >> i) & 1
		# Top-left vertical (bits 0..5 -> y=0..5, bit 6 -> y=7, bit 7 -> y=8)
		if i < 6:
			modules[i * n + 8] = bit
		elif i < 8:
			modules[(i + 1) * n + 8] = bit
		else:
			# Top-left horizontal (bits 8..14 -> x=7, 5..0)
			var hx := 14 - i
			if hx >= 6:
				hx += 1
			modules[8 * n + hx] = bit

		# Mirror copy: bits 0..7 top-right (y=8, x=n-1..n-8), bits 8..14 bottom-left (x=8, y=n-7..n-1)
		if i < 8:
			modules[8 * n + (n - 1 - i)] = bit
		else:
			modules[(n - 15 + i) * n + 8] = bit


static func _penalty_score(modules: PackedByteArray, n: int) -> int:
	var penalty := 0
	# N1: runs of 5+ same-color modules in rows and columns.
	for y in range(n):
		var run_color := int(modules[y * n])
		var run_len := 1
		for x in range(1, n):
			var c := int(modules[y * n + x])
			if c == run_color:
				run_len += 1
			else:
				if run_len >= 5:
					penalty += 3 + (run_len - 5)
				run_color = c
				run_len = 1
		if run_len >= 5:
			penalty += 3 + (run_len - 5)

	for x in range(n):
		var run_color := int(modules[x])
		var run_len := 1
		for y in range(1, n):
			var c := int(modules[y * n + x])
			if c == run_color:
				run_len += 1
			else:
				if run_len >= 5:
					penalty += 3 + (run_len - 5)
				run_color = c
				run_len = 1
		if run_len >= 5:
			penalty += 3 + (run_len - 5)

	# N2: 2x2 blocks of identical color.
	for y in range(n - 1):
		for x in range(n - 1):
			var c := int(modules[y * n + x])
			if c == int(modules[y * n + x + 1]) and c == int(modules[(y + 1) * n + x]) and c == int(modules[(y + 1) * n + x + 1]):
				penalty += 3

	# N3: finder-like 1:1:3:1:1 patterns flanked by 4 light modules.
	for y in range(n):
		for x in range(n - 10):
			if _matches_n3_row(modules, n, x, y):
				penalty += 40
	for x in range(n):
		for y in range(n - 10):
			if _matches_n3_col(modules, n, x, y):
				penalty += 40

	# N4: dark module ratio deviation from 50%.
	var dark_count := 0
	for val in modules:
		dark_count += int(val)
	var total := n * n
	var pct_diff := absi(dark_count * 100 - total * 50)
	@warning_ignore("integer_division")
	var k := pct_diff / (5 * total)
	penalty += k * 10
	return penalty


static func _matches_n3_row(m: PackedByteArray, n: int, x: int, y: int) -> bool:
	var row := y * n + x
	if m[row] == 1 and m[row + 1] == 0 and m[row + 2] == 1 and m[row + 3] == 1 and m[row + 4] == 1 \
			and m[row + 5] == 0 and m[row + 6] == 1 and m[row + 7] == 0 and m[row + 8] == 0 and m[row + 9] == 0 and m[row + 10] == 0:
		return true
	return m[row] == 0 and m[row + 1] == 0 and m[row + 2] == 0 and m[row + 3] == 0 and m[row + 4] == 1 \
		and m[row + 5] == 0 and m[row + 6] == 1 and m[row + 7] == 1 and m[row + 8] == 1 and m[row + 9] == 0 and m[row + 10] == 1


static func _matches_n3_col(m: PackedByteArray, n: int, x: int, y: int) -> bool:
	if m[y * n + x] == 1 and m[(y + 1) * n + x] == 0 and m[(y + 2) * n + x] == 1 and m[(y + 3) * n + x] == 1 and m[(y + 4) * n + x] == 1 \
			and m[(y + 5) * n + x] == 0 and m[(y + 6) * n + x] == 1 and m[(y + 7) * n + x] == 0 and m[(y + 8) * n + x] == 0 and m[(y + 9) * n + x] == 0 and m[(y + 10) * n + x] == 0:
		return true
	return m[y * n + x] == 0 and m[(y + 1) * n + x] == 0 and m[(y + 2) * n + x] == 0 and m[(y + 3) * n + x] == 0 and m[(y + 4) * n + x] == 1 \
		and m[(y + 5) * n + x] == 0 and m[(y + 6) * n + x] == 1 and m[(y + 7) * n + x] == 1 and m[(y + 8) * n + x] == 1 and m[(y + 9) * n + x] == 0 and m[(y + 10) * n + x] == 1


## Encodes [param text] into a QR matrix dictionary {ok, version, size, modules, mode}.
static func encode_matrix(text: String) -> Dictionary:
	if text.is_empty():
		return {"ok": false, "error": "输入文本为空"}
	var built := _build_data_codewords(text)
	if not bool(built.get("ok", false)):
		return built
	var version := int(built["version"])
	var stream := _interleave_blocks(version, built["codewords"] as PackedByteArray)
	var base := _build_base_matrix(version)
	var n := int(base["size"])
	var base_mod: PackedByteArray = base["modules"]
	var fn_mask: PackedByteArray = base["fn_mask"]
	_place_data_bits(base_mod, fn_mask, n, stream)

	var best_mask := 0
	var best_score := 0x7FFFFFFF
	var best_modules := PackedByteArray()
	for mask_id in range(8):
		var cand := base_mod.duplicate()
		for y in range(n):
			for x in range(n):
				var idx := y * n + x
				if fn_mask[idx] == 0 and _mask_condition(mask_id, x, y):
					cand[idx] ^= 1
		_apply_format_bits(cand, n, mask_id)
		var score := _penalty_score(cand, n)
		if score < best_score:
			best_score = score
			best_mask = mask_id
			best_modules = cand

	return {
		"ok": true,
		"version": version,
		"size": n,
		"mask": best_mask,
		"mode": str(built["mode"]),
		"modules": best_modules,
	}


## Renders [param text] into a sharp RGBA8 Image with a light quiet zone.
## Defaults to 1px per module; display with TEXTURE_FILTER_NEAREST scaling.
static func create_image(
		text: String,
		module_px: int = 1,
		quiet_zone: int = 4,
		dark_color: Color = Color.BLACK,
		light_color: Color = Color.WHITE
	) -> Image:
	var res := encode_matrix(text)
	if not bool(res.get("ok", false)):
		return null
	var n := int(res["size"])
	var mods: PackedByteArray = res["modules"]
	var qz := maxi(4, quiet_zone)
	var px := maxi(1, module_px)
	var img_dim := (n + qz * 2) * px
	var img := Image.create(img_dim, img_dim, false, Image.FORMAT_RGBA8)
	img.fill(light_color)
	for y in range(n):
		for x in range(n):
			if mods[y * n + x] != 0:
				img.fill_rect(Rect2i((x + qz) * px, (y + qz) * px, px, px), dark_color)
	return img


## Creates an ImageTexture suitable for TextureRect display with TEXTURE_FILTER_NEAREST.
static func create_texture(
		text: String,
		module_px: int = 1,
		quiet_zone: int = 4,
		dark_color: Color = Color.BLACK,
		light_color: Color = Color.WHITE
	) -> ImageTexture:
	var img := create_image(text, module_px, quiet_zone, dark_color, light_color)
	if img == null:
		return null
	return ImageTexture.create_from_image(img)

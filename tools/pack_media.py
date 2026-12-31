#!/usr/bin/env python3
"""Pure-Python builder for WOLFMPK1 media packs (`media.pak`).

Byte-exact wire format matching `godot/presentation/MediaPakReader.cs`:
- 32-byte header: magic `WOLFMPK1`, uint16 version=1, uint16 flags=0,
  uint32 count, uint64 indexOffset (16-byte aligned), uint64 indexSize.
- 16-byte-aligned file bodies XORed with the splitmix64 offset keystream and
  tagged with standard zlib CRC-32 of the plaintext bytes.
- Trailing encrypted index: (uint16 pathLen, uint64 offset, uint64 size,
  uint32 crc32, utf8 path) per entry, XORed from indexOffset.

Supports both a loose retail asset directory (`--root`) and repacking an
existing `media.pak` (`--from-pak`), with optional `--lossless` pixel-exact
WebP repacking and `--delta` (`WOLFDLT2` Modes 1-3) inter-frame delta compression.
`--android-astc` takes precedence over both for eligible textures. Existing
delta chains and their CRC-bound bases are always preserved byte-for-byte.
"""
from __future__ import annotations

import argparse
import concurrent.futures
import io
import json
import os
import re
import shutil
import struct
import subprocess
import sys
import tempfile
import zlib
from collections import defaultdict
from dataclasses import dataclass
from pathlib import Path, PurePosixPath

try:
    import numpy as _np
except ImportError:
    _np = None  # type: ignore[assignment]

MAGIC = b"WOLFMPK1"
VERSION = 1
HEADER_SIZE = 32
DATA_ALIGNMENT = 16
STREAM_BLOCK_SIZE = 64
GOLDEN = 0x9E3779B97F4A7C15
MASK64 = 0xFFFFFFFFFFFFFFFF

SEED = bytes(
    [
        0x9F, 0x2E, 0x4B, 0xD7, 0x18, 0x63, 0xA5, 0x0C,
        0xE4, 0x71, 0x35, 0x8A, 0xC2, 0x5D, 0x90, 0x26,
        0x6B, 0xF3, 0x04, 0xBE, 0x57, 0xA1, 0xD8, 0x39,
        0x82, 0x4C, 0xEF, 0x16, 0x75, 0xB0, 0x2D, 0x9A,
    ]
)
SEED_WORDS = struct.unpack("<4Q", SEED)
_NP_SEED_WORDS = tuple(_np.uint64(w) for w in SEED_WORDS) if _np is not None else ()

DELTA_MAGIC = b"WOLFDLT2"
DELTA_MODE_RECT_PATCH = 1
DELTA_MODE_MASKED_PATCH = 2
DELTA_MODE_RESIDUAL_PATCH = 3
DELTA_VALID_MODES = (DELTA_MODE_RECT_PATCH, DELTA_MODE_MASKED_PATCH, DELTA_MODE_RESIDUAL_PATCH)
DELTA_MAX_DEPTH = 3
DELTA_DEFAULT_JPG_TOLERANCE = 0
DELTA_HEADER_SIZE = 28
DELTA_MAX_SIDE = 2048
DELTA_MAX_PIXELS = 2_500_000
DELTA_EXCLUDED_PREFIXES = ("battleeffect/", "systemfile/", "mapchip/")
DELTA_MIN_SAVING_BYTES = 256
DELTA_MIN_SAVING_RATIO = 0.05
DELTA_MAX_PATCH_AREA_RATIO = 0.85
DELTA_THUMB_SIZE = (32, 32)
DELTA_TOP_K_CANDIDATES = 12
DELTA_MAX_ENCODE_PER_TARGET = 3

ASTC_MAGIC = b"WOLFASTC"
ASTC_HEADER = struct.Struct("<8sBBBBII")
ASTC_HEADER_SIZE = ASTC_HEADER.size
ASTC_MIN_SIDE = 64
ASTC_MAX_SIDE = 8192
ASTCENC_REQUIRED = ("--android-astc requires astcenc. Pass --astcenc PATH, set LWSMF_ASTCENC "
                    "or install astcenc on PATH.")
ASTC_FINE_PREFIXES = ("systemgraphic/", "ficon/", "battleeffect/", "picture/status_", "picture/ui",
                      "word/", "hword/", "balloonbase")
ASTC_ART_PREFIXES = ("cg/", "fog_background/", "picture/", "scene/", "hscene/", "cutin/", "kagura/")

MEDIA_EXTENSIONS = {
    ".png",
    ".jpg",
    ".jpeg",
    ".bmp",
    ".webp",
    ".ogg",
    ".mp3",
    ".wav",
    ".ico",
    ".ttf",
    ".otf",
}

TEXTURE_EXTENSIONS = (".png", ".jpg", ".jpeg", ".bmp", ".webp")
AUDIO_EXTENSIONS = (".ogg", ".mp3", ".wav")
REF_MEDIA_EXTENSIONS = set(TEXTURE_EXTENSIONS) | set(AUDIO_EXTENSIONS)
WOLF_CTRL_RE = re.compile(
    r"\\(?:cself|self|cdb|udb|sdb|sys|font|space|sp|ax|ay|mx|my|at|[vscfmi-])\[",
    re.I,
)


def _norm_asset_key(raw: str) -> str:
    key = raw.strip().replace("\\", "/").lower()
    while key.startswith("./") or key.startswith("../"):
        key = key[2:] if key.startswith("./") else key[3:]
    return key.lstrip("/")


def _load_game_data_json(path: Path) -> object:
    br_path = Path(str(path) + ".br")
    chosen = path if path.is_file() else (br_path if br_path.is_file() else None)
    if chosen is None:
        raise FileNotFoundError(f"missing game_data artifact: {path} (or {br_path})")
    if chosen.suffix.lower() == ".br":
        tools_dir = Path(__file__).resolve().parent
        if str(tools_dir) not in sys.path:
            sys.path.insert(0, str(tools_dir))
        import brotli_json

        return json.loads(brotli_json.decompress_bytes(chosen.read_bytes()).decode("utf-8"))
    return json.loads(chosen.read_text(encoding="utf-8"))


def _extract_media_refs(node: object, sink: set[str]) -> None:
    if isinstance(node, dict):
        for value in node.values():
            _extract_media_refs(value, sink)
    elif isinstance(node, list):
        for item in node:
            _extract_media_refs(item, sink)
    elif isinstance(node, str):
        raw = node.strip()
        norm = _norm_asset_key(raw)
        if not norm or norm.startswith("<") or norm.startswith("save/") or "%" in raw or WOLF_CTRL_RE.search(raw):
            return
        if PurePosixPath(norm).suffix in REF_MEDIA_EXTENSIONS:
            sink.add(raw.replace("\\", "/"))


def _resolve_live_key(key: str, available: set[str]) -> str | None:
    if key in available:
        return key
    pp = PurePosixPath(key)
    suffix = pp.suffix
    stem = pp.with_suffix("").as_posix()
    exts = TEXTURE_EXTENSIONS if suffix in TEXTURE_EXTENSIONS else AUDIO_EXTENSIONS if suffix in AUDIO_EXTENSIONS else ()
    for ext in exts:
        cand = stem + ext
        if cand in available:
            return cand
    if suffix in TEXTURE_EXTENSIONS and key.startswith("picture/word_effect"):
        alias = "hword/" + pp.name
        if alias in available:
            return alias
        alias_stem = PurePosixPath(alias).with_suffix("").as_posix()
        for ext in TEXTURE_EXTENSIONS:
            cand = alias_stem + ext
            if cand in available:
                return cand
    return None


def collect_live_asset_keys(game_data_dir: Path, available_keys: set[str]) -> set[str]:
    """Compute the live media whitelist from game_data JSONs plus SystemFile/*."""
    refs: set[str] = set()
    for fname in ("programs.json", "database.json", "map_tiles.json"):
        _extract_media_refs(_load_game_data_json(game_data_dir / fname), refs)
    manifest_path = game_data_dir / "manifest.json"
    if manifest_path.is_file():
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
        for item in manifest.get("assets") or []:
            if isinstance(item, dict):
                logical = item.get("logical") or item.get("path") or item.get("source") or ""
                if isinstance(logical, str) and logical.strip():
                    refs.add(logical)

    live: set[str] = {k for k in available_keys if k.startswith("systemfile/")}
    for ref in refs:
        hit = _resolve_live_key(_norm_asset_key(ref), available_keys)
        if hit is not None:
            live.add(hit)
    return live


def _stream_block(block: int) -> bytes:
    state = (block * GOLDEN) & MASK64
    for seed_word in SEED_WORDS:
        state = (((state + seed_word) & MASK64) * GOLDEN) & MASK64
        state ^= state >> 29
    out = bytearray(STREAM_BLOCK_SIZE)
    for offset in range(0, STREAM_BLOCK_SIZE, 8):
        state = (state + GOLDEN) & MASK64
        val = state
        val = (((val ^ (val >> 30)) & MASK64) * 0xBF58476D1CE4E5B9) & MASK64
        val = (((val ^ (val >> 27)) & MASK64) * 0x94D049BB133111EB) & MASK64
        val ^= val >> 31
        struct.pack_into("<Q", out, offset, val)
    return bytes(out)


def xor_bytes(data: bytes | bytearray, offset: int) -> bytes:
    """Apply the WOLFMPK1 offset-indexed splitmix64 XOR stream."""
    n = len(data)
    if n == 0:
        return b""
    first_block = offset // STREAM_BLOCK_SIZE
    last_block = (offset + n - 1) // STREAM_BLOCK_SIZE
    pad_front = offset % STREAM_BLOCK_SIZE
    if _np is not None and n >= 1024:
        golden = _np.uint64(GOLDEN)
        c1 = _np.uint64(0xBF58476D1CE4E5B9)
        c2 = _np.uint64(0x94D049BB133111EB)
        blocks = _np.arange(first_block, last_block + 1, dtype=_np.uint64)
        with _np.errstate(over="ignore"):
            state = blocks * golden
            for sw in _NP_SEED_WORDS:
                state = (state + sw) * golden
                state ^= state >> _np.uint64(29)
            words = _np.empty((len(blocks), 8), dtype="<u8")
            for idx in range(8):
                state = state + golden
                v = state.copy()
                v = (v ^ (v >> _np.uint64(30))) * c1
                v = (v ^ (v >> _np.uint64(27))) * c2
                v ^= v >> _np.uint64(31)
                words[:, idx] = v
        key = words.tobytes()[pad_front : pad_front + n]
        src = _np.frombuffer(data, dtype=_np.uint8)
        k = _np.frombuffer(key, dtype=_np.uint8)
        return _np.bitwise_xor(src, k).tobytes()

    out = bytearray(data)
    # Concatenate enough keystream blocks, then XOR in uint64 chunks via int.from_bytes
    stream = b"".join(_stream_block(b) for b in range(first_block, last_block + 1))
    key = stream[pad_front : pad_front + n]
    val = int.from_bytes(out, "little") ^ int.from_bytes(key, "little")
    return val.to_bytes(n, "little")


def _read_pak_toc_entries(f: object, pak_path: Path) -> tuple[int, list[tuple[str, int, int, int]]]:
    """Parse and bounds-check the WOLFMPK1 header and encrypted TOC from an open binary file."""
    f.seek(0, os.SEEK_END)  # type: ignore[attr-defined]
    file_size = f.tell()  # type: ignore[attr-defined]
    if file_size < HEADER_SIZE:
        raise ValueError(f"{pak_path} is not a valid WOLFMPK1 pack")
    f.seek(0)  # type: ignore[attr-defined]
    header = f.read(HEADER_SIZE)  # type: ignore[attr-defined]
    if len(header) < HEADER_SIZE or header[:8] != MAGIC:
        raise ValueError(f"{pak_path} is not a valid WOLFMPK1 pack")
    ver, flags, count, index_offset, index_size = struct.unpack("<HHIQQ", header[8:])
    if ver != VERSION or flags != 0:
        raise ValueError(f"unsupported header version={ver} flags={flags}")
    if index_offset < HEADER_SIZE or index_offset > file_size:
        raise ValueError(f"invalid WOLFMPK1 index offset={index_offset} for file size={file_size}")
    if index_size > file_size - index_offset:
        raise ValueError(f"truncated WOLFMPK1 index: offset={index_offset} size={index_size} file_size={file_size}")
    f.seek(index_offset)  # type: ignore[attr-defined]
    enc_idx = f.read(index_size)  # type: ignore[attr-defined]
    if len(enc_idx) != index_size:
        raise ValueError(f"truncated WOLFMPK1 index in {pak_path}")
    idx = xor_bytes(enc_idx, index_offset)

    entries: list[tuple[str, int, int, int]] = []
    pos = 0
    for _ in range(count):
        if pos + 22 > len(idx):
            raise ValueError(f"truncated WOLFMPK1 TOC entry in {pak_path}")
        plen, off, sz, crc = struct.unpack_from("<HQQI", idx, pos)
        pos += 22
        if pos + plen > len(idx):
            raise ValueError(f"truncated WOLFMPK1 TOC path in {pak_path}")
        if off < HEADER_SIZE or off > index_offset or sz > index_offset - off:
            raise ValueError(
                f"WOLFMPK1 entry out of bounds in {pak_path}: offset={off} size={sz} index_offset={index_offset}"
            )
        rel = idx[pos : pos + plen].decode("utf-8")
        pos += plen
        entries.append((rel, off, sz, crc))
    if pos != len(idx):
        raise ValueError(f"trailing bytes in WOLFMPK1 index: parsed={pos} index_size={len(idx)}")
    return index_offset, entries


def read_pak_index(pak_path: Path) -> set[str]:
    """Read only the lowercase logical path TOC from an existing WOLFMPK1 file."""
    with pak_path.open("rb") as f:
        _index_offset, entries = _read_pak_toc_entries(f, pak_path)
        return {rel.replace("\\", "/").lower() for rel, _off, _sz, _crc in entries}


def read_pak_entries(pak_path: Path) -> list[tuple[str, bytes]]:
    """Read and verify all decrypted entries from an existing WOLFMPK1 file."""
    with pak_path.open("rb") as f:
        _index_offset, toc = _read_pak_toc_entries(f, pak_path)
        items: list[tuple[str, bytes]] = []
        for rel, off, sz, crc in toc:
            f.seek(off)
            enc = f.read(sz)
            if len(enc) != sz:
                raise ValueError(f"truncated WOLFMPK1 entry {rel}: expected {sz} bytes, got {len(enc)}")
            plain = xor_bytes(enc, off)
            actual = zlib.crc32(plain) & 0xFFFFFFFF
            if actual != crc:
                raise ValueError(f"CRC mismatch on {rel}: expected {crc:08X}, got {actual:08X}")
            items.append((rel, plain))
        return items


def collect_loose_entries(root: Path) -> list[tuple[str, Path]]:
    """Collect media assets from an unpacked retail Data directory."""
    if not root.is_dir():
        raise FileNotFoundError(f"asset root not found: {root}")
    root_resolved = root.resolve()
    items: list[tuple[str, Path]] = []
    for dirpath, dirnames, filenames in os.walk(root):
        dirnames[:] = [d for d in dirnames if d.lower() != "save"]
        for name in filenames:
            full = Path(dirpath) / name
            if full.is_symlink():
                continue
            try:
                resolved = full.resolve()
            except OSError:
                continue
            if not resolved.is_relative_to(root_resolved):
                continue
            rel = full.relative_to(root).as_posix()
            # Skip BasicData/* except icon/image assets inside BasicData only when requested;
            # CDataBase/DataBase/SysDatabase *.dat/*.project stay outside media.pak.
            if rel.lower().startswith("basicdata/"):
                continue
            if full.suffix.lower() not in MEDIA_EXTENSIONS:
                continue
            items.append((rel, full))
    items.sort(key=lambda kv: kv[0].lower())
    return items


@dataclass(frozen=True)
class AstcHeader:
    width: int
    height: int
    block_size: int
    has_alpha: bool
    srgb: bool


def _astc_payload_bytes(width: int, height: int, block_size: int) -> int:
    if block_size not in (4, 6) or not (1 <= width <= ASTC_MAX_SIDE and 1 <= height <= ASTC_MAX_SIDE):
        return 0
    return ((width + block_size - 1) // block_size) * ((height + block_size - 1) // block_size) * 16


def pack_astc_blob(width: int, height: int, block_size: int, blocks: bytes, *,
                   has_alpha: bool = False, srgb: bool = True) -> bytes:
    """Wrap raw 2D LDR blocks, with no .astc file header or mipmaps."""
    expected = _astc_payload_bytes(width, height, block_size)
    if not expected or len(blocks) != expected:
        raise ValueError("invalid WOLFASTC dimensions, block size or payload length")
    flags = (1 if has_alpha else 0) | (2 if srgb else 0)
    return ASTC_HEADER.pack(ASTC_MAGIC, 1, block_size, flags, 0, width, height) + blocks


def parse_astc_header(raw: bytes) -> AstcHeader | None:
    """Validate the entire WOLFASTC entry including the exact block count."""
    if len(raw) < ASTC_HEADER_SIZE:
        return None
    magic, version, block_size, flags, reserved, width, height = ASTC_HEADER.unpack_from(raw)
    if magic != ASTC_MAGIC or version != 1 or flags > 3 or reserved:
        return None
    expected = _astc_payload_bytes(width, height, block_size)
    if not expected or len(raw) != ASTC_HEADER_SIZE + expected:
        return None
    return AstcHeader(width, height, block_size, bool(flags & 1), bool(flags & 2))


def _astc_eligible_size(width: int, height: int) -> bool:
    return ASTC_MIN_SIDE <= width <= ASTC_MAX_SIDE and ASTC_MIN_SIDE <= height <= ASTC_MAX_SIDE


def select_astc_block_size(rel: str, width: int = ASTC_MIN_SIDE, height: int = ASTC_MIN_SIDE) -> int | None:
    """Return the preferred block footprint for an eligible texture."""
    key = _norm_asset_key(rel)
    if not key.endswith(TEXTURE_EXTENSIONS) or key.startswith("systemfile/") or not _astc_eligible_size(width, height):
        return None
    if key.startswith(ASTC_FINE_PREFIXES) or key.rsplit("/", 1)[-1].startswith("balloonbase"):
        return 4
    if key.startswith(ASTC_ART_PREFIXES):
        return 6
    return None


def find_astcenc(explicit: str | None = None) -> str | None:
    configured = explicit or os.environ.get("LWSMF_ASTCENC")
    if configured:
        return shutil.which(configured)
    for name in ("astcenc", "astcenc-avx2", "astcenc-sse4.1"):
        found = shutil.which(name)
        if found:
            return found
    return None


def _read_astc_file(path: Path, width: int, height: int, block_size: int, has_alpha: bool) -> bytes:
    # The .astc header uses three little-endian 24-bit dimensions, including depth.
    expected_header = struct.pack("<IBBB", 0x5CA1AB13, block_size, block_size, 1)
    expected_header += b"".join(side.to_bytes(3, "little") for side in (width, height, 1))
    with path.open("rb") as stream:
        if stream.read(16) != expected_header:
            raise ValueError("astcenc returned an invalid .astc header or mismatched geometry")
        blocks = stream.read(_astc_payload_bytes(width, height, block_size) + 1)
    return pack_astc_blob(width, height, block_size, blocks, has_alpha=has_alpha)


def _encode_astc_entry(rel: str, raw: bytes, encoder: str) -> bytes | None:
    from PIL import Image

    block_size = select_astc_block_size(rel)
    if block_size is None:
        return None
    with Image.open(io.BytesIO(raw)) as image:
        width, height = image.size
        if not _astc_eligible_size(width, height) or getattr(image, "n_frames", 1) != 1:
            return None
        # Godot 4.7.2 Image supports LDR 4x4 and 8x8. Only 4x4 is in both format sets.
        if block_size == 6:
            block_size = 4
        has_alpha = "A" in image.getbands() or "transparency" in image.info
        with tempfile.TemporaryDirectory(prefix="lwsmf-astc-") as folder:
            source = Path(folder) / "input.png"
            output = Path(folder) / "output.astc"
            with image.convert("RGBA" if has_alpha else "RGB") as pixels:
                pixels.save(source, compress_level=0)
            subprocess.run(
                [encoder, "-cs", str(source), str(output), f"{block_size}x{block_size}", "-medium", "-j", "1", "-silent"],
                check=True, capture_output=True,
            )
            return _read_astc_file(output, width, height, block_size, has_alpha)


def _lossless_entry(rel: str, raw: bytes) -> tuple[str, bytes, str]:
    """Repack PNG/BMP to pixel-exact lossless WebP when it is smaller."""
    if raw.startswith(DELTA_MAGIC):
        return rel, raw, "kept"
    ext = os.path.splitext(rel.lower())[1]
    if ext not in (".png", ".bmp"):
        return rel, raw, "kept"
    # Skip redundant re-encoding when repacking an existing lossless media.pak.
    if len(raw) >= 12 and raw[:4] == b"RIFF" and raw[8:12] == b"WEBP":
        return rel, raw, "kept"
    try:
        from PIL import Image
    except ImportError as exc:
        raise RuntimeError("Pillow is required for --lossless mode (pip install pillow)") from exc

    try:
        with Image.open(io.BytesIO(raw)) as img:
            if getattr(img, "n_frames", 1) != 1 or img.mode in ("I", "I;16", "I;16B", "I;16L", "F"):
                return rel, raw, "kept"
            has_alpha = "A" in img.getbands() or "transparency" in img.info
            mode = "RGBA" if has_alpha else "RGB"
            source = img.convert(mode)
            expected_pixels = source.tobytes()
            out = io.BytesIO()
            save_args = {
                "format": "WEBP",
                "lossless": True,
                "quality": 100,
                "method": 6,
                "exact": True,
            }
            icc_profile = img.info.get("icc_profile")
            if icc_profile:
                save_args["icc_profile"] = icc_profile
            source.save(out, **save_args)
            source.close()
            candidate = out.getvalue()
            out.close()
            if len(candidate) >= len(raw):
                return rel, raw, "kept"
        with Image.open(io.BytesIO(candidate)) as check:
            with check.convert(mode) as verified:
                if verified.tobytes() != expected_pixels:
                    return rel, raw, "kept"
        return rel, candidate, "webp_lossless"
    except Exception as exc:
        print(f"PACK_MEDIA_WARN lossless repack skipped for {rel}: {type(exc).__name__}", file=sys.stderr)
        return rel, raw, "kept"


def _strip_jpeg_metadata(raw: bytes) -> bytes:
    """Losslessly drop non-pixel JPEG metadata segments (EXIF/XMP/Photoshop/COM) while preserving ICC."""
    if len(raw) < 4 or raw[:2] != b"\xff\xd8":
        return raw
    out = bytearray(b"\xff\xd8")
    pos = 2
    n = len(raw)
    saw_sos = False
    while pos + 2 <= n:
        if raw[pos] != 0xFF:
            return raw
        mstart = pos
        while pos < n and raw[pos] == 0xFF:
            pos += 1
        if pos >= n:
            return raw
        marker = raw[pos]
        pos += 1
        if marker == 0xDA:
            out.extend(raw[mstart:])
            saw_sos = True
            break
        if marker in (0xD8, 0xD9, 0x01) or (0xD0 <= marker <= 0xD7):
            out.extend(raw[mstart:pos])
            continue
        if pos + 2 > n:
            return raw
        seg_len = struct.unpack_from(">H", raw, pos)[0]
        if seg_len < 2 or pos + seg_len > n:
            return raw
        if marker not in (0xE1, 0xED, 0xEB, 0xEC, 0xFE):
            out.extend(raw[mstart : pos + seg_len])
        pos += seg_len
    if not saw_sos or len(out) >= len(raw):
        return raw
    return bytes(out)


def _lossless_jpg_entry(rel: str, raw: bytes, method: int = 6) -> tuple[str, bytes, str]:
    """Repack JPEG to pixel-exact lossless WebP (or metadata-stripped JPEG) when smaller."""
    if raw.startswith(DELTA_MAGIC):
        return rel, raw, "kept"
    ext = os.path.splitext(rel.lower())[1]
    if ext not in (".jpg", ".jpeg"):
        return rel, raw, "kept"
    if len(raw) >= 12 and raw[:4] == b"RIFF" and raw[8:12] == b"WEBP":
        return rel, raw, "kept"
    try:
        from PIL import Image
    except ImportError as exc:
        raise RuntimeError("Pillow is required for --lossless mode (pip install pillow)") from exc

    try:
        with Image.open(io.BytesIO(raw)) as img:
            if getattr(img, "n_frames", 1) != 1 or img.mode in ("I", "I;16", "I;16B", "I;16L", "F"):
                return rel, raw, "kept"
            source = img.convert("RGB")
            expected_pixels = source.tobytes()
            icc_profile = img.info.get("icc_profile")

        best_bytes = raw
        best_kind = "kept"

        stripped = _strip_jpeg_metadata(raw)
        if len(stripped) < len(best_bytes):
            with Image.open(io.BytesIO(stripped)) as chk_s:
                if chk_s.convert("RGB").tobytes() == expected_pixels:
                    best_bytes = stripped

        out = io.BytesIO()
        save_args: dict[str, object] = {
            "format": "WEBP",
            "lossless": True,
            "quality": 100,
            "method": method,
            "exact": True,
        }
        if icc_profile:
            save_args["icc_profile"] = icc_profile
        source.save(out, **save_args)
        cand = out.getvalue()
        if len(cand) < len(best_bytes):
            with Image.open(io.BytesIO(cand)) as chk_w:
                if chk_w.convert("RGB").tobytes() == expected_pixels:
                    best_bytes = cand
                    best_kind = "webp_lossless"
        return rel, best_bytes, best_kind
    except Exception:
        return rel, raw, "kept"


def _polish_webp_lossless_m6(raw: bytes) -> bytes:
    """Re-encode a non-delta WebP/JPEG payload at method=6 lossless WebP if strictly smaller."""
    if raw.startswith(DELTA_MAGIC):
        return raw
    try:
        from PIL import Image

        with Image.open(io.BytesIO(raw)) as img:
            if getattr(img, "n_frames", 1) != 1 or img.mode in ("I", "I;16", "I;16B", "I;16L", "F"):
                return raw
            source = img.convert("RGB")
            expected = source.tobytes()
            save_args: dict[str, object] = {
                "format": "WEBP",
                "lossless": True,
                "quality": 100,
                "method": 6,
                "exact": True,
            }
            icc_profile = img.info.get("icc_profile")
            if icc_profile:
                save_args["icc_profile"] = icc_profile
            out = io.BytesIO()
            source.save(out, **save_args)
            cand = out.getvalue()
            if len(cand) >= len(raw):
                return raw
        with Image.open(io.BytesIO(cand)) as chk:
            if chk.convert("RGB").tobytes() == expected:
                return cand
    except Exception:
        pass
    return raw


def _is_valid_delta_base_path(path: str) -> bool:
    if not path or len(path.encode("utf-8")) > 0xFFFF:
        return False
    if "\x00" in path or "\\" in path or ":" in path or path.startswith("/"):
        return False
    for seg in path.split("/"):
        if not seg or seg in (".", ".."):
            return False
    return True


def parse_delta_header_full(raw: bytes) -> tuple[int, int, str, int, int, int, int, int, int, int, int] | None:
    """Parse and validate a 28-byte WOLFDLT2 header (Modes 1-3), returning (mode, flags, ...)."""
    if len(raw) < DELTA_HEADER_SIZE or not raw.startswith(DELTA_MAGIC):
        return None
    mode, flags, base_path_len, canvas_w, canvas_h, x, y, w, h, base_crc32 = struct.unpack_from(
        "<BBHHHHHHHI", raw, 8
    )
    if mode not in DELTA_VALID_MODES or flags != 0:
        return None
    if base_path_len == 0 or DELTA_HEADER_SIZE + base_path_len > len(raw):
        return None
    if canvas_w == 0 or canvas_h == 0 or w == 0 or h == 0:
        return None
    if x + w > canvas_w or y + h > canvas_h:
        return None
    try:
        base_path = raw[DELTA_HEADER_SIZE : DELTA_HEADER_SIZE + base_path_len].decode("utf-8")
    except UnicodeDecodeError:
        return None
    if not _is_valid_delta_base_path(base_path):
        return None
    patch_offset = DELTA_HEADER_SIZE + base_path_len
    if patch_offset >= len(raw) or raw[patch_offset : patch_offset + len(DELTA_MAGIC)] == DELTA_MAGIC:
        return None
    return mode, flags, base_path, canvas_w, canvas_h, x, y, w, h, base_crc32, patch_offset


def parse_delta_header(raw: bytes) -> tuple[str, int, int, int, int, int, int, int, int] | None:
    """Parse and validate a 28-byte WOLFDLT2 header, or return None if not a valid delta."""
    full = parse_delta_header_full(raw)
    if full is None:
        return None
    return full[2:]


@dataclass
class _DeltaCandidate:
    idx: int
    rel: str
    low: str
    dir_key: str
    raw: bytes
    is_lossless_src: bool
    width: int = 0
    height: int = 0
    has_alpha: bool = False
    icc_profile: bytes = b""
    eligible: bool = False
    thumb: object = None


def _encode_delta_webp(img: object, method: int = 6, exact: bool = True) -> bytes:
    out = io.BytesIO()
    img.save(  # type: ignore[attr-defined]
        out,
        format="WEBP",
        lossless=True,
        quality=100,
        method=method,
        exact=exact,
    )
    return out.getvalue()


def _pack_delta_blob(
    mode: int,
    base_rel: str,
    base_bytes: bytes,
    canvas_w: int,
    canvas_h: int,
    x: int,
    y: int,
    w: int,
    h: int,
    patch_bytes: bytes,
) -> bytes:
    base_path_bytes = base_rel.encode("utf-8")
    base_crc32 = zlib.crc32(base_bytes) & 0xFFFFFFFF
    header = struct.pack(
        "<8sBBHHHHHHHI",
        DELTA_MAGIC,
        mode,
        0,
        len(base_path_bytes),
        canvas_w,
        canvas_h,
        x,
        y,
        w,
        h,
        base_crc32,
    )
    return header + base_path_bytes + patch_bytes


def _common_prefix_len(a: str, b: str) -> int:
    n = min(len(a), len(b))
    for i in range(n):
        if a[i] != b[i]:
            return i
    return n


def _prepare_delta_candidate(idx: int, rel: str, raw: bytes) -> _DeltaCandidate:
    from PIL import Image

    low = rel.replace("\\", "/").lstrip("/").lower()
    ext = os.path.splitext(low)[1]
    dir_key = low.split("/", 1)[0] if "/" in low else ""
    is_lossless_src = ext in (".png", ".bmp")
    cand = _DeltaCandidate(
        idx=idx,
        rel=rel,
        low=low,
        dir_key=dir_key,
        raw=raw,
        is_lossless_src=is_lossless_src,
    )
    if raw.startswith((DELTA_MAGIC, ASTC_MAGIC)):
        return cand
    if ext not in (".png", ".bmp", ".jpg", ".jpeg"):
        return cand
    if any(low.startswith(prefix) for prefix in DELTA_EXCLUDED_PREFIXES):
        return cand
    try:
        with Image.open(io.BytesIO(raw)) as img:
            w, h = img.size
            n_frames = getattr(img, "n_frames", 1)
            if (
                n_frames != 1
                or img.mode in ("I", "I;16", "I;16B", "I;16L", "F")
                or w <= 0
                or h <= 0
                or w > DELTA_MAX_SIDE
                or h > DELTA_MAX_SIDE
                or (w * h) > DELTA_MAX_PIXELS
            ):
                return cand
            has_alpha = "A" in img.getbands() or "transparency" in img.info
            mode = "RGBA" if has_alpha else "RGB"
            small = img.convert(mode).resize(DELTA_THUMB_SIZE, Image.Resampling.BILINEAR)
            if mode == "RGB":
                arr = _np.asarray(small, dtype=_np.int16)
                alpha_col = _np.full((DELTA_THUMB_SIZE[1], DELTA_THUMB_SIZE[0], 1), 255, dtype=_np.int16)
                thumb = _np.concatenate([arr, alpha_col], axis=2)
            else:
                thumb = _np.asarray(small, dtype=_np.int16)
            cand.width = w
            cand.height = h
            cand.has_alpha = has_alpha
            cand.icc_profile = img.info.get("icc_profile") or b""
            cand.eligible = True
            cand.thumb = thumb
            return cand
    except Exception:
        return cand


def _decode_rgba_u8(raw: bytes) -> object:
    from PIL import Image

    with Image.open(io.BytesIO(raw)) as img:
        return _np.ascontiguousarray(_np.asarray(img.convert("RGBA"), dtype=_np.uint8))


def _compute_diff_mask_and_bbox(
    base_rgba: object,
    target_rgba: object,
    base_u32: object | None,
    target_u32: object | None,
    thresh: int,
) -> tuple[object, tuple[int, int, int, int], int]:
    if thresh <= 0 and base_u32 is not None and target_u32 is not None:
        mask = target_u32 != base_u32  # type: ignore[operator]
    else:
        diff = _np.maximum(target_rgba, base_rgba) - _np.minimum(target_rgba, base_rgba)
        mask = _np.any(diff > thresh, axis=2)
    row_hits = _np.flatnonzero(mask.any(axis=1))
    if len(row_hits) == 0:
        return mask, (0, 0, 1, 1), 0
    col_hits = _np.flatnonzero(mask.any(axis=0))
    x0 = int(col_hits[0])
    y0 = int(row_hits[0])
    pw = int(col_hits[-1]) + 1 - x0
    ph = int(row_hits[-1]) + 1 - y0
    return mask, (x0, y0, pw, ph), int(mask.sum())


def _build_delta_from_arrays(
    mode: int,
    base_rel: str,
    base_bytes: bytes,
    base_rgba: object,
    target_cand: _DeltaCandidate,
    x: int,
    y: int,
    w: int,
    h: int,
    target_rgba: object,
    diff_mask: object | None,
    method: int,
) -> bytes:
    from PIL import Image

    patch_arr = target_rgba[y : y + h, x : x + w]  # type: ignore[index]
    if mode == DELTA_MODE_RECT_PATCH:
        if target_cand.has_alpha:
            patch_img = Image.fromarray(patch_arr, mode="RGBA")
        else:
            patch_img = Image.fromarray(patch_arr[:, :, :3], mode="RGB")
        patch_bytes = _encode_delta_webp(patch_img, method=method, exact=True)
    elif mode == DELTA_MODE_MASKED_PATCH:
        sub_mask = diff_mask[y : y + h, x : x + w]  # type: ignore[index]
        rgba = _np.zeros((h, w, 4), dtype=_np.uint8)
        rgba[sub_mask, :3] = patch_arr[sub_mask, :3]
        rgba[sub_mask, 3] = 255
        # Masked mode ignores alpha=0 pixels on decode, so exact=False yields smaller VP8L without error.
        patch_bytes = _encode_delta_webp(Image.fromarray(rgba, mode="RGBA"), method=method, exact=False)
    elif mode == DELTA_MODE_RESIDUAL_PATCH:
        base_crop = base_rgba[y : y + h, x : x + w]  # type: ignore[index]
        diff_s8 = (patch_arr.astype(_np.int16) - base_crop.astype(_np.int16)).astype(_np.int8).astype(_np.int16)
        zz = _np.where(diff_s8 >= 0, diff_s8 * 2, (-diff_s8) * 2 - 1).astype(_np.uint8)
        # Must use exact=True because alpha=0 carries zero alpha residual for changed-RGB pixels.
        patch_bytes = _encode_delta_webp(Image.fromarray(zz, mode="RGBA"), method=method, exact=True)
    else:
        raise ValueError(f"unsupported delta mode: {mode}")

    return _pack_delta_blob(
        mode,
        base_rel,
        base_bytes,
        target_cand.width,
        target_cand.height,
        x,
        y,
        w,
        h,
        patch_bytes,
    )


def _reconstruct_delta_rgba(
    base_rgba: object,
    mode: int,
    x: int,
    y: int,
    w: int,
    h: int,
    patch_rgba: object,
) -> object:
    recon = base_rgba.copy()  # type: ignore[union-attr]
    if mode == DELTA_MODE_RECT_PATCH:
        recon[y : y + h, x : x + w] = patch_rgba
    elif mode == DELTA_MODE_MASKED_PATCH:
        sub = recon[y : y + h, x : x + w]
        m = patch_rgba[:, :, 3] != 0  # type: ignore[index]
        sub[m] = patch_rgba[m]  # type: ignore[index]
    elif mode == DELTA_MODE_RESIDUAL_PATCH:
        z = patch_rgba.astype(_np.int16)  # type: ignore[union-attr]
        d = (z >> 1) ^ -(z & 1)
        recon[y : y + h, x : x + w] = (recon[y : y + h, x : x + w].astype(_np.int16) + d).astype(_np.uint8)
    else:
        raise ValueError(f"unsupported delta mode: {mode}")
    return recon


def _best_delta_candidate_for_pair(
    base_rel: str,
    base_bytes: bytes,
    base_rgba: object,
    target_cand: _DeltaCandidate,
    target_rgba: object,
    target_has_transparency: bool,
    thresh: int,
    method: int,
    base_u32: object | None = None,
    target_u32: object | None = None,
    fast_screen: bool = False,
) -> tuple[int, tuple[int, int, int, int], bytes] | None:
    mask, bbox, _changed = _compute_diff_mask_and_bbox(base_rgba, target_rgba, base_u32, target_u32, thresh)
    x0, y0, pw, ph = bbox
    patch_px = pw * ph
    area_ratio = patch_px / (target_cand.width * target_cand.height)
    eff_method = 6 if (not fast_screen and method >= 4 and patch_px <= 100_000) else method
    best_mode = -1
    best_payload: bytes | None = None

    if not target_has_transparency:
        modes_to_try = [DELTA_MODE_MASKED_PATCH]
        if not fast_screen and area_ratio <= 0.35:
            modes_to_try.append(DELTA_MODE_RECT_PATCH)
    else:
        modes_to_try = [DELTA_MODE_RESIDUAL_PATCH]
        if (not fast_screen or area_ratio <= 0.30) and area_ratio <= DELTA_MAX_PATCH_AREA_RATIO:
            modes_to_try.append(DELTA_MODE_RECT_PATCH)

    for m in modes_to_try:
        payload = _build_delta_from_arrays(
            m,
            base_rel,
            base_bytes,
            base_rgba,
            target_cand,
            x0,
            y0,
            pw,
            ph,
            target_rgba,
            mask if m == DELTA_MODE_MASKED_PATCH else None,
            method=eff_method,
        )
        if best_payload is None or len(payload) < len(best_payload):
            best_mode = m
            best_payload = payload

    if best_payload is None:
        return None
    return best_mode, bbox, best_payload


def _solve_delta_bucket(
    sub: list[_DeltaCandidate],
    delta_mode: str,
    jpg_tolerance: int,
    jobs: int,
    webp_method: int = 4,
) -> dict[int, bytes]:
    n = len(sub)
    if n < 2:
        return {}

    pixels = [_decode_rgba_u8(c.raw) for c in sub]
    pixels_u32 = [p.view(_np.uint32).reshape(p.shape[0], p.shape[1]) for p in pixels]  # type: ignore[union-attr]
    has_transparency = [bool(c.has_alpha and (p[:, :, 3] < 255).any()) for c, p in zip(sub, pixels)]  # type: ignore[index]
    thumbs = _np.stack([c.thumb for c in sub], axis=0)
    w, h = sub[0].width, sub[0].height
    total_px = w * h

    def _screen_target(j: int) -> list[tuple[int, int]]:
        tj = sub[j]
        if delta_mode == "png-only" and not tj.is_lossless_src:
            return []
        thresh = 0 if tj.is_lossless_src else jpg_tolerance
        diffs = _np.mean(_np.abs(thumbs - thumbs[j : j + 1]), axis=(1, 2, 3))
        scored: list[tuple[float, int, int, str, int]] = []
        stem_j = os.path.splitext(os.path.basename(tj.low))[0]
        for i in range(n):
            if i == j:
                continue
            bi = sub[i]
            if tj.is_lossless_src and not bi.is_lossless_src:
                continue
            if bi.icc_profile != tj.icc_profile:
                continue
            stem_i = os.path.splitext(os.path.basename(bi.low))[0]
            lcp = _common_prefix_len(stem_i, stem_j)
            same_dir_pen = 0 if bi.dir_key == tj.dir_key else 1
            scored.append((float(diffs[i]), same_dir_pen, -lcp, bi.low, i))
        scored.sort()

        px_cands: list[tuple[int, int, int]] = []
        pj_u32 = pixels_u32[j]
        pj_rgba = pixels[j]
        for score, _dir_pen, neg_lcp, _name, i in scored[:DELTA_TOP_K_CANDIDATES]:
            if score > 60.0:
                continue
            if thresh <= 0:
                changed = int(_np.count_nonzero(pj_u32 != pixels_u32[i]))
            else:
                diff_u8 = _np.maximum(pj_rgba, pixels[i]) - _np.minimum(pj_rgba, pixels[i])
                changed = int(_np.count_nonzero(_np.any(diff_u8 > thresh, axis=2)))
            if changed / total_px <= 0.65:
                px_cands.append((changed, neg_lcp, i))
        px_cands.sort()
        return [(i, j) for _changed, _neg_lcp, i in px_cands[:DELTA_MAX_ENCODE_PER_TARGET]]

    encode_jobs: list[tuple[int, int]] = []
    if jobs > 1 and n >= 16:
        with concurrent.futures.ThreadPoolExecutor(max_workers=jobs) as pool:
            for pairs in pool.map(_screen_target, range(n)):
                encode_jobs.extend(pairs)
    else:
        for j in range(n):
            encode_jobs.extend(_screen_target(j))

    if not encode_jobs:
        return {}

    def _run_encode(job: tuple[int, int]) -> tuple[int, int, int, tuple[int, int, int, int], int] | None:
        i, j = job
        tj = sub[j]
        thresh = 0 if tj.is_lossless_src else jpg_tolerance
        res = _best_delta_candidate_for_pair(
            sub[i].rel,
            sub[i].raw,
            pixels[i],
            tj,
            pixels[j],
            has_transparency[j],
            thresh,
            method=1,
            base_u32=pixels_u32[i],
            target_u32=pixels_u32[j],
            fast_screen=True,
        )
        if res is None:
            return None
        mode, bbox, payload = res
        return i, j, mode, bbox, len(payload)

    if jobs > 1 and len(encode_jobs) >= 8:
        with concurrent.futures.ThreadPoolExecutor(max_workers=jobs) as pool:
            encoded = [r for r in pool.map(_run_encode, encode_jobs) if r is not None]
    else:
        encoded = [r for r in (_run_encode(job) for job in encode_jobs) if r is not None]

    in_edges: dict[int, dict[int, int]] = {}
    all_edges: list[tuple[int, int, int, int]] = []
    for i, j, _mode, _bbox, pay_len in encoded:
        base_len = len(sub[j].raw)
        saving = base_len - pay_len
        if saving >= DELTA_MIN_SAVING_BYTES and saving >= int(base_len * DELTA_MIN_SAVING_RATIO):
            in_edges.setdefault(j, {})[i] = saving
            stem_i = os.path.splitext(os.path.basename(sub[i].low))[0]
            stem_j = os.path.splitext(os.path.basename(sub[j].low))[0]
            all_edges.append((saving, _common_prefix_len(stem_i, stem_j), i, j))

    if not all_edges:
        return {}

    # Solve bounded-depth directed forest (max depth DELTA_MAX_DEPTH, strictly acyclic).
    parent = [-1] * n
    children: list[list[int]] = [[] for _ in range(n)]

    def _depth_and_ancestors(u: int, forbidden: int) -> int:
        d = 0
        cur = u
        while cur != -1:
            if cur == forbidden:
                return -1
            cur = parent[cur]
            if cur != -1:
                d += 1
        return d

    def _subtree_height(u: int) -> int:
        best = 0
        for ch in children[u]:
            best = max(best, 1 + _subtree_height(ch))
        return best

    all_edges.sort(key=lambda e: (-e[0], -e[1], e[2], e[3]))
    for _saving, _lcp, i, j in all_edges:
        if parent[j] != -1:
            continue
        di = _depth_and_ancestors(i, j)
        if di < 0:
            continue
        if di + 1 + _subtree_height(j) > DELTA_MAX_DEPTH:
            continue
        parent[j] = i
        children[i].append(j)

    # Local 1-node re-parenting refinement preserving acyclicity and max depth.
    for _ in range(2):
        improved = False
        for j, cand_map in in_edges.items():
            old_p = parent[j]
            old_sav = cand_map.get(old_p, 0) if old_p != -1 else 0
            best_p = old_p
            best_sav = old_sav
            hj = _subtree_height(j)
            for cand_i, cand_sav in cand_map.items():
                if cand_i == old_p or cand_sav <= best_sav:
                    continue
                di = _depth_and_ancestors(cand_i, j)
                if di >= 0 and di + 1 + hj <= DELTA_MAX_DEPTH:
                    best_p = cand_i
                    best_sav = cand_sav
            if best_p != old_p:
                if old_p != -1:
                    children[old_p].remove(j)
                parent[j] = best_p
                if best_p != -1:
                    children[best_p].append(j)
                improved = True
        if not improved:
            break

    # Topological level-by-level finalization so child deltas encode against actual
    # reconstructed parent pixels (zero error accumulation) and exact finalized base CRC-32.
    levels = [0] * n
    for j in range(n):
        d = 0
        cur = parent[j]
        while cur != -1:
            d += 1
            cur = parent[cur]
        levels[j] = d

    final_bytes = [c.raw for c in sub]
    recon_pixels = [p for p in pixels]
    recon_u32 = [p for p in pixels_u32]
    out: dict[int, bytes] = {}

    # Optionally polish surviving root/unmatched JPG entries at method=6 when requested.
    if delta_mode == "exact" and webp_method >= 6:
        root_jpgs = [j for j in range(n) if levels[j] == 0 and not sub[j].is_lossless_src]
        if root_jpgs:
            def _polish_root(j: int) -> tuple[int, bytes]:
                return j, _polish_webp_lossless_m6(final_bytes[j])

            if jobs > 1 and len(root_jpgs) >= 8:
                with concurrent.futures.ThreadPoolExecutor(max_workers=jobs) as pool:
                    root_res = list(pool.map(_polish_root, root_jpgs))
            else:
                root_res = [_polish_root(j) for j in root_jpgs]
            for j, polished in root_res:
                if len(polished) < len(final_bytes[j]):
                    final_bytes[j] = polished
                    out[sub[j].idx] = polished

    for lv in range(1, DELTA_MAX_DEPTH + 1):
        lv_nodes = [j for j in range(n) if levels[j] == lv]
        if not lv_nodes:
            continue

        def _polish_node(j: int) -> tuple[int, bytes | None, object | None]:
            p = parent[j]
            tj = sub[j]
            thresh = 0 if tj.is_lossless_src else jpg_tolerance
            res = _best_delta_candidate_for_pair(
                sub[p].rel,
                final_bytes[p],
                recon_pixels[p],
                tj,
                pixels[j],
                has_transparency[j],
                thresh,
                method=webp_method,
                base_u32=recon_u32[p],
                target_u32=pixels_u32[j],
            )
            if res is None:
                return j, None, None
            mode, (x0, y0, pw, ph), payload = res
            base_len = len(tj.raw)
            saving = base_len - len(payload)
            if saving < DELTA_MIN_SAVING_BYTES or saving < int(base_len * DELTA_MIN_SAVING_RATIO):
                return j, None, None
            parsed = parse_delta_header_full(payload)
            if parsed is None:
                return j, None, None
            patch_offset = parsed[10]
            patch_arr = _decode_rgba_u8(payload[patch_offset:])
            if patch_arr.shape[0] != ph or patch_arr.shape[1] != pw:  # type: ignore[attr-defined]
                return j, None, None
            recon_j = _reconstruct_delta_rgba(recon_pixels[p], mode, x0, y0, pw, ph, patch_arr)
            if thresh == 0:
                if not _np.array_equal(recon_j, pixels[j]):
                    return j, None, None
            else:
                max_diff = int(_np.max(_np.abs(recon_j.astype(_np.int16) - pixels[j].astype(_np.int16))))  # type: ignore[union-attr]
                if max_diff > thresh:
                    return j, None, None
            return j, payload, recon_j

        if jobs > 1 and len(lv_nodes) >= 8:
            with concurrent.futures.ThreadPoolExecutor(max_workers=jobs) as pool:
                lv_results = list(pool.map(_polish_node, lv_nodes))
        else:
            lv_results = [_polish_node(j) for j in lv_nodes]

        for j, payload, recon_j in lv_results:
            if payload is not None and recon_j is not None:
                final_bytes[j] = payload
                recon_pixels[j] = recon_j
                recon_u32[j] = recon_j.view(_np.uint32).reshape(recon_j.shape[0], recon_j.shape[1])  # type: ignore[union-attr]
                out[sub[j].idx] = payload

    return out


def _collect_existing_delta_protection(
    items: list[tuple[str, bytes]],
) -> tuple[dict[int, bytes], set[int]]:
    """Validate existing WOLFDLT2 chains and return (preserved_deltas, protected_base_indices)."""
    by_low = {rel.replace("\\", "/").lstrip("/").lower(): (idx, rel, raw) for idx, (rel, raw) in enumerate(items)}
    preserved_deltas: dict[int, bytes] = {}
    protected_bases: set[int] = set()
    for idx, (rel, raw) in enumerate(items):
        if not raw.startswith(DELTA_MAGIC):
            continue
        parsed = parse_delta_header_full(raw)
        if parsed is None:
            raise ValueError(f"invalid existing WOLFDLT2 payload in {rel}")
        cur_low = rel.replace("\\", "/").lstrip("/").lower()
        visited = {cur_low}
        cur_parsed = parsed
        depth = 0
        while True:
            depth += 1
            if depth > DELTA_MAX_DEPTH:
                raise ValueError(f"existing WOLFDLT2 entry {rel} exceeds max depth {DELTA_MAX_DEPTH}")
            base_path = cur_parsed[2]
            base_crc32 = cur_parsed[9]
            base_low = base_path.lower()
            if base_low in visited:
                raise ValueError(f"existing WOLFDLT2 entry {rel} has a cycle through {base_path}")
            visited.add(base_low)
            base_hit = by_low.get(base_low)
            if base_hit is None:
                raise ValueError(f"existing WOLFDLT2 entry {rel} references missing base {base_path}")
            bidx, _brel, base_raw = base_hit
            protected_bases.add(bidx)
            actual_crc = zlib.crc32(base_raw) & 0xFFFFFFFF
            if actual_crc != base_crc32:
                raise ValueError(
                    f"existing WOLFDLT2 entry {rel} base CRC mismatch: expected {base_crc32:08X}, got {actual_crc:08X}"
                )
            if not base_raw.startswith(DELTA_MAGIC):
                break
            next_parsed = parse_delta_header_full(base_raw)
            if next_parsed is None:
                raise ValueError(f"invalid chained WOLFDLT2 payload in {base_path}")
            cur_parsed = next_parsed
        preserved_deltas[idx] = raw
    return preserved_deltas, protected_bases


def _apply_delta_packing(
    items: list[tuple[str, bytes]],
    delta_mode: str,
    jobs: int,
    jpg_tolerance: int = DELTA_DEFAULT_JPG_TOLERANCE,
    webp_method: int = 4,
    min_side: int = 1,
    protection: tuple[set[int], set[int]] | None = None,
) -> tuple[list[tuple[str, bytes]], int]:
    """Encode eligible repeated frames as bounded-depth WOLFDLT2 (Modes 1-3) deltas."""
    if _np is None:
        raise RuntimeError("NumPy is required for --delta mode (pip install numpy)")

    preserved_deltas, protected_bases = (
        protection if protection is not None else _collect_existing_delta_protection(items)
    )

    if jobs > 1:
        with concurrent.futures.ThreadPoolExecutor(max_workers=jobs) as pool:
            cands = list(pool.map(lambda kv: _prepare_delta_candidate(kv[0], kv[1][0], kv[1][1]), enumerate(items)))
    else:
        cands = [_prepare_delta_candidate(idx, rel, raw) for idx, (rel, raw) in enumerate(items)]

    # Cross-directory same-dimension bucketing captures shared CG/UI frames across cg/, DLC_data/, 1.4.0/, Picture/.
    buckets: dict[tuple[int, int], list[_DeltaCandidate]] = {}
    for c in cands:
        if c.eligible and min(c.width, c.height) >= min_side and c.idx not in preserved_deltas and c.idx not in protected_bases:
            buckets.setdefault((c.width, c.height), []).append(c)

    work_buckets = sorted([group for group in buckets.values() if len(group) >= 2], key=lambda g: -len(g))
    new_deltas: dict[int, bytes] = {}
    for group in work_buckets:
        if len(group) >= 16:
            new_deltas.update(_solve_delta_bucket(group, delta_mode, jpg_tolerance, jobs=jobs, webp_method=webp_method))
    small_buckets = [group for group in work_buckets if len(group) < 16]
    if jobs > 1 and small_buckets:
        with concurrent.futures.ThreadPoolExecutor(max_workers=jobs) as pool:
            for res in pool.map(
                lambda g: _solve_delta_bucket(g, delta_mode, jpg_tolerance, jobs=1, webp_method=webp_method),
                small_buckets,
            ):
                new_deltas.update(res)
    else:
        for group in small_buckets:
            new_deltas.update(_solve_delta_bucket(group, delta_mode, jpg_tolerance, jobs=1, webp_method=webp_method))

    final_items: list[tuple[str, bytes]] = []
    for idx, (rel, raw) in enumerate(items):
        if idx in preserved_deltas:
            final_items.append((rel, preserved_deltas[idx]))
        elif idx in new_deltas:
            final_items.append((rel, new_deltas[idx]))
        else:
            final_items.append((rel, raw))
    delta_total = sum(1 for _, raw in final_items if raw.startswith(DELTA_MAGIC))
    return final_items, delta_total


def write_pak(entries: list[tuple[str, bytes]], out_path: Path) -> tuple[int, int]:
    """Write entries into a valid WOLFMPK1 archive atomically via a temp sibling."""
    out_path.parent.mkdir(parents=True, exist_ok=True)
    fd, tmp_name = tempfile.mkstemp(
        prefix=f".{out_path.name}.",
        suffix=".tmp",
        dir=str(out_path.parent),
    )
    tmp_path = Path(tmp_name)

    # Sort deterministically, deduplicating case-insensitively.
    seen: set[str] = set()
    ordered: list[tuple[str, bytes]] = []
    for rel, raw in sorted(entries, key=lambda kv: kv[0].lower()):
        norm = rel.replace("\\", "/").lstrip("/")
        if len(norm) >= 2 and norm[1] == ":" and norm[0].isalpha():
            raise ValueError(f"Refusing drive-prefixed path in pak: {rel!r}")
        parts = norm.split("/")
        if any(seg in ("", ".", "..") for seg in parts):
            raise ValueError(f"Refusing unsafe path segment in pak: {rel!r}")
        low = norm.lower()
        if low in seen:
            continue
        seen.add(low)
        ordered.append((norm, raw))

    total_raw = 0
    toc_parts: list[bytes] = []

    try:
        with os.fdopen(fd, "wb") as f:
            f.write(b"\x00" * HEADER_SIZE)
            cursor = HEADER_SIZE

            for rel, raw in ordered:
                pad = (-cursor) & (DATA_ALIGNMENT - 1)
                if pad:
                    f.write(b"\x00" * pad)
                    cursor += pad
                crc = zlib.crc32(raw) & 0xFFFFFFFF
                enc = xor_bytes(raw, cursor)
                f.write(enc)
                path_bytes = rel.encode("utf-8")
                if len(path_bytes) > 0xFFFF:
                    raise ValueError(
                        f"media.pak entry path exceeds 65535 UTF-8 bytes ({len(path_bytes)} bytes): {rel[:80]!r}"
                    )
                toc_parts.append(struct.pack("<HQQI", len(path_bytes), cursor, len(raw), crc) + path_bytes)
                cursor += len(raw)
                total_raw += len(raw)

            pad = (-cursor) & (DATA_ALIGNMENT - 1)
            if pad:
                f.write(b"\x00" * pad)
                cursor += pad

            index_offset = cursor
            index_plain = b"".join(toc_parts)
            index_enc = xor_bytes(index_plain, index_offset)
            f.write(index_enc)

            f.seek(0)
            header = struct.pack(
                "<8sHHIQQ",
                MAGIC,
                VERSION,
                0,
                len(ordered),
                index_offset,
                len(index_plain),
            )
            f.write(header)
            f.flush()
            os.fsync(f.fileno())

        os.replace(tmp_path, out_path)
    except BaseException:
        tmp_path.unlink(missing_ok=True)
        raise
    return len(ordered), total_raw


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Build WOLFMPK1 media.pak with optional lossless and WOLFDLT2 delta repacking")
    src = parser.add_mutually_exclusive_group(required=True)
    src.add_argument("--root", type=Path, help="Loose asset root directory")
    src.add_argument("--from-pak", type=Path, help="Existing WOLFMPK1 pack to repack")
    parser.add_argument("--out", type=Path, required=True, help="Output media.pak path")
    parser.add_argument(
        "--extra-root",
        type=Path,
        default=None,
        help="Overlay missing media files from a loose directory; existing base paths take precedence",
    )
    parser.add_argument(
        "--prune-game-data",
        type=Path,
        default=None,
        help="Prune unreferenced dead assets using game_data/{programs,database,map_tiles,manifest}.json (keeps SystemFile/*)",
    )
    parser.add_argument(
        "--lossless",
        action="store_true",
        help="Pixel-exact lossless WebP repack for PNG/BMP; JPG/audio stay byte-identical & skip MapChip",
    )
    parser.add_argument("--keep-mapchip", action="store_true", help="Retain MapChip/ entries under --lossless")
    parser.add_argument(
        "--delta",
        action="store_true",
        help="Enable WOLFDLT2 Modes 1-3 lossless WebP delta compression (requires --lossless)",
    )
    parser.add_argument("--delta-mode", choices=["exact", "png-only"], default="exact", help="Delta target scope under --delta (default: exact)")
    parser.add_argument(
        "--delta-jpg-tolerance",
        type=int,
        default=DELTA_DEFAULT_JPG_TOLERANCE,
        help="Max per-channel ringing tolerance for JPG-sourced delta targets under exact mode (0..2, default: 0)",
    )
    parser.add_argument(
        "--delta-webp-method",
        type=int,
        default=4,
        choices=[4, 5, 6],
        help="WebP lossless effort for large patches/roots under --delta (compact <=100k px patches always use 6; default: 4)",
    )
    parser.add_argument("--android-astc", action="store_true",
                        help="Encode eligible textures with astcenc before --lossless/--delta, preserving existing chains. "
                             "Godot 4.7.2 uses 4x4 for both UI and large art.")
    parser.add_argument("--astcenc", help="Path to astcenc (default: LWSMF_ASTCENC or PATH)")
    parser.add_argument("--jobs", type=int, default=max(1, min(8, os.cpu_count() or 4)), help="Parallel media encoding workers")
    args = parser.parse_args(argv)

    if args.delta and not args.lossless:
        print("PACK_MEDIA_ERROR --delta requires --lossless", file=sys.stderr)
        return 2
    if args.delta_jpg_tolerance < 0 or args.delta_jpg_tolerance > 2:
        print("PACK_MEDIA_ERROR --delta-jpg-tolerance must be in [0, 2]", file=sys.stderr)
        return 2
    if args.astcenc and not args.android_astc:
        print("PACK_MEDIA_ERROR --astcenc requires --android-astc", file=sys.stderr)
        return 2
    encoder = find_astcenc(args.astcenc) if args.android_astc else None
    if args.android_astc and not encoder:
        print(f"PACK_MEDIA_ERROR {ASTCENC_REQUIRED}", file=sys.stderr)
        return 2

    if args.from_pak:
        raw_items = read_pak_entries(args.from_pak)
    else:
        raw_items = [(rel, path.read_bytes()) for rel, path in collect_loose_entries(args.root)]

    extra_added = 0
    if args.extra_root:
        existing = {rel.lower() for rel, _ in raw_items}
        for rel, path in collect_loose_entries(args.extra_root):
            low = rel.lower()
            if low in existing:
                continue
            raw_items.append((rel, path.read_bytes()))
            existing.add(low)
            extra_added += 1

    _existing_deltas, protected_base_indices = _collect_existing_delta_protection(raw_items)
    protected_base_keys = {_norm_asset_key(raw_items[idx][0]) for idx in protected_base_indices}

    pruned_count = 0
    if args.prune_game_data:
        available = {_norm_asset_key(rel) for rel, _ in raw_items}
        live_keys = collect_live_asset_keys(args.prune_game_data, available)
        keep_keys = live_keys | protected_base_keys
        before_count = len(raw_items)
        raw_items = [
            (rel, data)
            for rel, data in raw_items
            if _norm_asset_key(rel) in keep_keys
        ]
        pruned_count = before_count - len(raw_items)

    if args.lossless and not args.keep_mapchip:
        raw_items = [
            (rel, data)
            for rel, data in raw_items
            if not rel.lower().startswith("mapchip/") or _norm_asset_key(rel) in protected_base_keys
        ]

    orig_total = sum(len(d) for _, d in raw_items)
    stats = {"webp_lossless": 0, "kept": 0, "delta": 0, "astc": 0}

    if args.lossless or args.android_astc:
        try:
            import PIL.Image  # noqa: F401
        except ImportError:
            print("PACK_MEDIA_ERROR image repacking requires Pillow (pip install pillow)", file=sys.stderr)
            return 2
    if args.delta and _np is None:
        print("PACK_MEDIA_ERROR --delta requires NumPy (pip install numpy)", file=sys.stderr)
        return 2

    if args.lossless or args.android_astc:
        repack_jpg_lossless = bool(args.delta and args.delta_mode == "exact")
        _existing_deltas, protected_base_indices = _collect_existing_delta_protection(raw_items)

        def _pack_worker(indexed_item: tuple[int, tuple[str, bytes]]) -> tuple[str, bytes, str]:
            idx, (rel, raw) = indexed_item
            if idx in protected_base_indices or raw.startswith(DELTA_MAGIC):
                return rel, raw, "kept"
            if raw.startswith(ASTC_MAGIC):
                header = parse_astc_header(raw)
                if header is None:
                    raise ValueError("invalid existing WOLFASTC entry")
                if encoder and header.block_size == 6:
                    raise ValueError("Godot Image cannot import existing ASTC 6x6. Repack from the original images.")
                return rel, raw, "astc"
            if encoder:
                encoded = _encode_astc_entry(rel, raw, encoder)
                if encoded is not None:
                    return rel, encoded, "astc"
            if not args.lossless:
                return rel, raw, "kept"
            if repack_jpg_lossless and os.path.splitext(rel.lower())[1] in (".jpg", ".jpeg"):
                return _lossless_jpg_entry(rel, raw, method=4)
            return _lossless_entry(rel, raw)

        indexed_items = list(enumerate(raw_items))
        del raw_items
        try:
            if args.jobs > 1:
                with concurrent.futures.ThreadPoolExecutor(max_workers=args.jobs) as pool:
                    results = list(pool.map(_pack_worker, indexed_items))
            else:
                results = [_pack_worker(item) for item in indexed_items]
        except subprocess.CalledProcessError as exc:
            print(f"PACK_MEDIA_ERROR astcenc exited with code {exc.returncode}", file=sys.stderr)
            return 2
        except OSError as exc:
            print(f"PACK_MEDIA_ERROR media encoding I/O failure ({type(exc).__name__})", file=sys.stderr)
            return 2
        except ValueError as exc:
            print(f"PACK_MEDIA_ERROR {exc}", file=sys.stderr)
            return 2
        del indexed_items
        final_items: list[tuple[str, bytes]] = []
        for rel, data, kind in results:
            final_items.append((rel, data))
            stats[kind] += 1
        del results
        if args.delta:
            final_items, delta_count = _apply_delta_packing(
                final_items,
                args.delta_mode,
                args.jobs,
                jpg_tolerance=args.delta_jpg_tolerance,
                webp_method=args.delta_webp_method,
                min_side=ASTC_MIN_SIDE if args.android_astc else 1,
                protection=(_existing_deltas, protected_base_indices),
            )
            stats["delta"] = delta_count
    else:
        final_items = raw_items
        del raw_items
        stats["kept"] = len(final_items)

    count, packed_raw = write_pak(final_items, args.out)
    pak_size = args.out.stat().st_size
    pack_mode = "lossless-delta" if args.delta else ("lossless" if args.lossless else "copy")
    if args.android_astc:
        pack_mode = "android-astc"
    print(
        f"PACK_MEDIA_OK entries={count} mode={pack_mode} lossless={args.lossless} "
        f"delta={args.delta} delta_mode={args.delta_mode if args.delta else 'none'} "
        f"extra={extra_added} pruned={pruned_count} "
        f"orig_bytes={orig_total} packed_bytes={packed_raw} pak_bytes={pak_size} "
        f"webp_lossless={stats['webp_lossless']} kept={stats['kept']} deltas={stats['delta']}"
        + (f" astc={stats['astc']} footprint=4x4" if args.android_astc else "")
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())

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
existing `media.pak` (`--from-pak`), with optional `--slim` mixed-fidelity
WebP/OGG conversion or `--lossless` pixel-exact WebP repacking.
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
DELTA_HEADER_SIZE = 28
DELTA_MAX_SIDE = 2048
DELTA_MAX_PIXELS = 2_500_000
DELTA_EXCLUDED_PREFIXES = ("battleeffect/", "systemfile/", "mapchip/")
DELTA_MIN_SAVING_BYTES = 256
DELTA_MIN_SAVING_RATIO = 0.05
DELTA_MAX_PATCH_AREA_RATIO = 0.78
DELTA_THUMB_SIZE = (32, 32)
DELTA_TOP_K_CANDIDATES = 8
DELTA_MAX_ENCODE_PER_TARGET = 2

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


def read_pak_index(pak_path: Path) -> set[str]:
    """Read only the lowercase logical path TOC from an existing WOLFMPK1 file."""
    with pak_path.open("rb") as f:
        header = f.read(HEADER_SIZE)
        if len(header) < HEADER_SIZE or header[:8] != MAGIC:
            raise ValueError(f"{pak_path} is not a valid WOLFMPK1 pack")
        ver, flags, count, index_offset, index_size = struct.unpack("<HHIQQ", header[8:])
        if ver != VERSION or flags != 0:
            raise ValueError(f"unsupported header version={ver} flags={flags}")
        f.seek(index_offset)
        idx = xor_bytes(f.read(index_size), index_offset)
        names: set[str] = set()
        pos = 0
        for _ in range(count):
            plen, _off, _sz, _crc = struct.unpack_from("<HQQI", idx, pos)
            pos += 22
            rel = idx[pos : pos + plen].decode("utf-8").replace("\\", "/").lower()
            pos += plen
            names.add(rel)
        return names


def read_pak_entries(pak_path: Path) -> list[tuple[str, bytes]]:
    """Read and verify all decrypted entries from an existing WOLFMPK1 file."""
    with pak_path.open("rb") as f:
        header = f.read(HEADER_SIZE)
        if len(header) < HEADER_SIZE or header[:8] != MAGIC:
            raise ValueError(f"{pak_path} is not a valid WOLFMPK1 pack")
        ver, flags, count, index_offset, index_size = struct.unpack("<HHIQQ", header[8:])
        if ver != VERSION or flags != 0:
            raise ValueError(f"unsupported header version={ver} flags={flags}")
        f.seek(index_offset)
        idx = xor_bytes(f.read(index_size), index_offset)

        items: list[tuple[str, bytes]] = []
        pos = 0
        for _ in range(count):
            plen, off, sz, crc = struct.unpack_from("<HQQI", idx, pos)
            pos += 22
            rel = idx[pos : pos + plen].decode("utf-8")
            pos += plen
            f.seek(off)
            plain = xor_bytes(f.read(sz), off)
            actual = zlib.crc32(plain) & 0xFFFFFFFF
            if actual != crc:
                raise ValueError(f"CRC mismatch on {rel}: expected {crc:08X}, got {actual:08X}")
            items.append((rel, plain))
        return items


def collect_loose_entries(root: Path) -> list[tuple[str, Path]]:
    """Collect media assets from an unpacked retail Data directory."""
    if not root.is_dir():
        raise FileNotFoundError(f"asset root not found: {root}")
    items: list[tuple[str, Path]] = []
    for dirpath, dirnames, filenames in os.walk(root):
        dirnames[:] = [d for d in dirnames if d.lower() != "save"]
        for name in filenames:
            full = Path(dirpath) / name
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


def _slim_entry(rel: str, raw: bytes, quality_effects: int, ffmpeg_bin: str | None) -> tuple[str, bytes, str]:
    """Transcode one entry if slimming saves >= 5% while keeping format fidelity."""
    if raw.startswith(DELTA_MAGIC):
        return rel, raw, "kept"
    low = rel.lower()
    ext = os.path.splitext(low)[1]

    if ext in (".png", ".jpg", ".jpeg", ".bmp"):
        try:
            from PIL import Image
        except ImportError:
            return rel, raw, "kept"

        try:
            with Image.open(io.BytesIO(raw)) as img:
                out = io.BytesIO()
                if ext == ".png" and low.startswith("battleeffect/"):
                    img.save(out, format="WEBP", quality=quality_effects, method=4)
                elif ext == ".png":
                    img.save(out, format="WEBP", lossless=True, method=4)
                else:
                    if img.mode not in ("RGB", "RGBA"):
                        img = img.convert("RGB")
                    img.save(out, format="WEBP", quality=88, method=4)
                cand = out.getvalue()
                if len(cand) <= int(len(raw) * 0.95):
                    return rel, cand, "webp"
        except Exception:
            return rel, raw, "kept"

    elif ext == ".wav" and ffmpeg_bin and b"smpl" not in raw and b"cue " not in raw:
        with tempfile.TemporaryDirectory() as tmp:
            src = Path(tmp) / "in.wav"
            dst = Path(tmp) / "out.ogg"
            src.write_bytes(raw)
            proc = subprocess.run(
                [ffmpeg_bin, "-y", "-v", "error", "-i", str(src), "-c:a", "libvorbis", "-q:a", "5", str(dst)],
                capture_output=True,
                check=False,
            )
            if proc.returncode == 0 and dst.is_file():
                cand = dst.read_bytes()
                if len(cand) <= int(len(raw) * 0.95):
                    return rel, cand, "ogg"

    return rel, raw, "kept"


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
            candidate = out.getvalue()
            if len(candidate) >= len(raw):
                return rel, raw, "kept"
        with Image.open(io.BytesIO(candidate)) as check:
            if check.convert(mode).tobytes() != expected_pixels:
                return rel, raw, "kept"
        return rel, candidate, "webp_lossless"
    except Exception:
        return rel, raw, "kept"


def _is_valid_delta_base_path(path: str) -> bool:
    if not path or len(path) > 0xFFFF:
        return False
    if "\x00" in path or "\\" in path or ":" in path or path.startswith("/"):
        return False
    for seg in path.split("/"):
        if not seg or seg in (".", ".."):
            return False
    return True


def parse_delta_header(raw: bytes) -> tuple[str, int, int, int, int, int, int, int, int] | None:
    """Parse and validate a 28-byte WOLFDLT2 header, or return None if not a valid delta."""
    if len(raw) < DELTA_HEADER_SIZE or not raw.startswith(DELTA_MAGIC):
        return None
    mode, flags, base_path_len, canvas_w, canvas_h, x, y, w, h, base_crc32 = struct.unpack_from(
        "<BBHHHHHHHI", raw, 8
    )
    if mode != DELTA_MODE_RECT_PATCH or flags != 0:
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
    return base_path, canvas_w, canvas_h, x, y, w, h, base_crc32, patch_offset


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


def _encode_delta_webp(img: object, method: int = 6) -> bytes:
    out = io.BytesIO()
    img.save(  # type: ignore[attr-defined]
        out,
        format="WEBP",
        lossless=True,
        quality=100,
        method=method,
        exact=True,
    )
    return out.getvalue()


def _pack_delta_blob(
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
        DELTA_MODE_RECT_PATCH,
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
    if raw.startswith(DELTA_MAGIC):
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


def _build_delta_from_arrays(
    base_cand: _DeltaCandidate,
    target_cand: _DeltaCandidate,
    x: int,
    y: int,
    w: int,
    h: int,
    target_rgba: object,
    method: int,
) -> bytes:
    from PIL import Image

    patch_arr = target_rgba[y : y + h, x : x + w]  # type: ignore[index]
    if target_cand.has_alpha:
        patch_img = Image.fromarray(patch_arr, mode="RGBA")
    else:
        patch_img = Image.fromarray(patch_arr[:, :, :3], mode="RGB")
    patch_bytes = _encode_delta_webp(patch_img, method=method)
    return _pack_delta_blob(
        base_cand.rel,
        base_cand.raw,
        target_cand.width,
        target_cand.height,
        x,
        y,
        w,
        h,
        patch_bytes,
    )


def _solve_delta_bucket(
    sub: list[_DeltaCandidate],
    delta_mode: str,
    jobs: int,
) -> dict[int, bytes]:
    n = len(sub)
    if n < 2:
        return {}

    pixels = [_decode_rgba_u8(c.raw) for c in sub]
    pixels_u32 = [p.view(_np.uint32).reshape(p.shape[0], p.shape[1]) for p in pixels]  # type: ignore[union-attr]
    thumbs = _np.stack([c.thumb for c in sub], axis=0)
    w, h = sub[0].width, sub[0].height
    total_px = w * h

    encode_jobs: list[tuple[int, int, tuple[int, int, int, int]]] = []
    for j in range(n):
        tj = sub[j]
        if delta_mode == "png-only" and not tj.is_lossless_src:
            continue
        diffs = _np.mean(_np.abs(thumbs - thumbs[j : j + 1]), axis=(1, 2, 3))
        scored: list[tuple[float, int, str, int]] = []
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
            scored.append((float(diffs[i]), -lcp, bi.low, i))
        scored.sort()

        bbox_cands: list[tuple[int, int, int, tuple[int, int, int, int]]] = []
        pj = pixels_u32[j]
        for score, neg_lcp, _name, i in scored[:DELTA_TOP_K_CANDIDATES]:
            if score > 55.0:
                continue
            diff_mask = pj != pixels_u32[i]
            row_hits = _np.flatnonzero(diff_mask.any(axis=1))
            if len(row_hits) == 0:
                x0, y0, pw, ph = 0, 0, 1, 1
            else:
                col_hits = _np.flatnonzero(diff_mask.any(axis=0))
                x0 = int(col_hits[0])
                y0 = int(row_hits[0])
                pw = int(col_hits[-1]) + 1 - x0
                ph = int(row_hits[-1]) + 1 - y0
            area = pw * ph
            if area / total_px <= DELTA_MAX_PATCH_AREA_RATIO:
                bbox_cands.append((area, neg_lcp, i, (x0, y0, pw, ph)))
        bbox_cands.sort()
        for _area, _neg_lcp, i, bbox in bbox_cands[:DELTA_MAX_ENCODE_PER_TARGET]:
            encode_jobs.append((i, j, bbox))

    if not encode_jobs:
        return {}

    def _run_encode(job: tuple[int, int, tuple[int, int, int, int]]) -> tuple[int, int, tuple[int, int, int, int], bytes]:
        i, j, (x0, y0, pw, ph) = job
        return i, j, (x0, y0, pw, ph), _build_delta_from_arrays(sub[i], sub[j], x0, y0, pw, ph, pixels[j], method=1)

    if jobs > 1 and len(encode_jobs) >= 8:
        with concurrent.futures.ThreadPoolExecutor(max_workers=jobs) as pool:
            encoded = list(pool.map(_run_encode, encode_jobs))
    else:
        encoded = [_run_encode(job) for job in encode_jobs]

    in_edges: dict[int, dict[int, tuple[int, bytes, tuple[int, int, int, int]]]] = {}
    out_edges: dict[int, dict[int, int]] = {}
    for i, j, bbox, payload in encoded:
        base_len = len(sub[j].raw)
        saving = base_len - len(payload)
        if saving >= DELTA_MIN_SAVING_BYTES and saving >= int(base_len * DELTA_MIN_SAVING_RATIO):
            in_edges.setdefault(j, {})[i] = (saving, payload, bbox)
            out_edges.setdefault(i, {})[j] = saving

    if not in_edges:
        return {}

    is_root = [idx not in in_edges for idx in range(n)]
    decided = list(is_root)
    undecided = [idx for idx in range(n) if not decided[idx]]

    while undecided:
        best_u = -1
        best_score = -10**18
        for u in undecided:
            out_sum = sum(s for v, s in out_edges.get(u, {}).items() if not is_root[v])
            best_in = max((s for b, (s, _, _) in in_edges.get(u, {}).items() if is_root[b]), default=0)
            score = out_sum - best_in
            if score > best_score:
                best_score = score
                best_u = u
        if best_u < 0:
            break
        best_root_in = max((s for b, (s, _, _) in in_edges.get(best_u, {}).items() if is_root[b]), default=0)
        if best_score <= 0 and best_root_in > 0:
            is_root[best_u] = False
            decided[best_u] = True
        else:
            is_root[best_u] = True
            decided[best_u] = True
            for v in out_edges.get(best_u, {}):
                if not decided[v] and not out_edges.get(v):
                    is_root[v] = False
                    decided[v] = True
        undecided = [idx for idx in range(n) if not decided[idx]]

    def total_saving(roots: list[bool]) -> int:
        total = 0
        for j_idx in range(n):
            if roots[j_idx]:
                continue
            total += max((s for b, (s, _, _) in in_edges.get(j_idx, {}).items() if roots[b]), default=0)
        return total

    cur_saving = total_saving(is_root)
    for _ in range(4):
        improved = False
        for u in range(n):
            if u not in in_edges:
                continue
            is_root[u] = not is_root[u]
            cand = total_saving(is_root)
            if cand > cur_saving:
                cur_saving = cand
                improved = True
            else:
                is_root[u] = not is_root[u]
        if not improved:
            break

    selected: list[tuple[int, int, tuple[int, int, int, int], bytes]] = []
    for j in range(n):
        if is_root[j]:
            continue
        best_b = -1
        best_tup: tuple[int, bytes, tuple[int, int, int, int]] | None = None
        for b, tup in in_edges.get(j, {}).items():
            if is_root[b] and (best_tup is None or tup[0] > best_tup[0]):
                best_b = b
                best_tup = tup
        if best_b >= 0 and best_tup is not None:
            selected.append((j, best_b, best_tup[2], best_tup[1]))

    def _polish_and_verify(item: tuple[int, int, tuple[int, int, int, int], bytes]) -> tuple[int, bytes | None]:
        j, b, (x0, y0, pw, ph), fast_payload = item
        refined = _build_delta_from_arrays(sub[b], sub[j], x0, y0, pw, ph, pixels[j], method=6)
        chosen_payload = refined if len(refined) < len(fast_payload) else fast_payload
        if len(chosen_payload) >= len(sub[j].raw):
            return j, None
        parsed = parse_delta_header(chosen_payload)
        if parsed is None:
            return j, None
        patch_offset = parsed[8]
        patch_arr = _decode_rgba_u8(chosen_payload[patch_offset:])
        if patch_arr.shape[0] != ph or patch_arr.shape[1] != pw:  # type: ignore[attr-defined]
            return j, None
        if sub[j].is_lossless_src:
            recon = pixels[b].copy()  # type: ignore[attr-defined]
            recon[y0 : y0 + ph, x0 : x0 + pw] = patch_arr
            if not _np.array_equal(recon, pixels[j]):
                return j, None
        return j, chosen_payload

    out: dict[int, bytes] = {}
    if jobs > 1 and len(selected) >= 8:
        with concurrent.futures.ThreadPoolExecutor(max_workers=jobs) as pool:
            for j, payload in pool.map(_polish_and_verify, selected):
                if payload is not None:
                    out[sub[j].idx] = payload
    else:
        for item in selected:
            j, payload = _polish_and_verify(item)
            if payload is not None:
                out[sub[j].idx] = payload
    return out


def _apply_delta_packing(
    items: list[tuple[str, bytes]],
    delta_mode: str,
    jobs: int,
) -> tuple[list[tuple[str, bytes]], int]:
    """Encode eligible repeated frames as depth-1 WOLFDLT2 Mode 1 deltas."""
    if _np is None:
        raise RuntimeError("NumPy is required for --delta mode (pip install numpy)")

    by_low = {rel.replace("\\", "/").lstrip("/").lower(): (idx, rel, raw) for idx, (rel, raw) in enumerate(items)}
    preserved_deltas: dict[int, bytes] = {}
    for idx, (rel, raw) in enumerate(items):
        if raw.startswith(DELTA_MAGIC):
            parsed = parse_delta_header(raw)
            if parsed is None:
                raise ValueError(f"invalid existing WOLFDLT2 payload in {rel}")
            base_path, _cw, _ch, _x, _y, _pw, _ph, base_crc32, _poff = parsed
            base_hit = by_low.get(base_path.lower())
            if base_hit is None:
                raise ValueError(f"existing WOLFDLT2 entry {rel} references missing base {base_path}")
            _bidx, _brel, base_raw = base_hit
            if base_raw.startswith(DELTA_MAGIC):
                raise ValueError(f"existing WOLFDLT2 entry {rel} references nested delta {base_path}")
            actual_crc = zlib.crc32(base_raw) & 0xFFFFFFFF
            if actual_crc != base_crc32:
                raise ValueError(
                    f"existing WOLFDLT2 entry {rel} base CRC mismatch: expected {base_crc32:08X}, got {actual_crc:08X}"
                )
            preserved_deltas[idx] = raw

    if jobs > 1:
        with concurrent.futures.ThreadPoolExecutor(max_workers=jobs) as pool:
            cands = list(pool.map(lambda kv: _prepare_delta_candidate(kv[0], kv[1][0], kv[1][1]), enumerate(items)))
    else:
        cands = [_prepare_delta_candidate(idx, rel, raw) for idx, (rel, raw) in enumerate(items)]

    buckets: dict[tuple[str, int, int], list[_DeltaCandidate]] = {}
    for c in cands:
        if c.eligible and c.idx not in preserved_deltas:
            buckets.setdefault((c.dir_key, c.width, c.height), []).append(c)

    work_buckets = sorted([group for group in buckets.values() if len(group) >= 2], key=lambda g: -len(g))
    new_deltas: dict[int, bytes] = {}
    for group in work_buckets:
        if len(group) >= 16:
            new_deltas.update(_solve_delta_bucket(group, delta_mode, jobs=jobs))
    small_buckets = [group for group in work_buckets if len(group) < 16]
    if jobs > 1 and small_buckets:
        with concurrent.futures.ThreadPoolExecutor(max_workers=jobs) as pool:
            for res in pool.map(lambda g: _solve_delta_bucket(g, delta_mode, jobs=1), small_buckets):
                new_deltas.update(res)
    else:
        for group in small_buckets:
            new_deltas.update(_solve_delta_bucket(group, delta_mode, jobs=1))

    final_items: list[tuple[str, bytes]] = []
    for idx, (rel, raw) in enumerate(items):
        if idx in preserved_deltas:
            final_items.append((rel, preserved_deltas[idx]))
        elif idx in new_deltas:
            final_items.append((rel, new_deltas[idx]))
        else:
            final_items.append((rel, raw))
    return final_items, len(preserved_deltas) + len(new_deltas)


def write_pak(entries: list[tuple[str, bytes]], out_path: Path) -> tuple[int, int]:
    """Write entries into a valid WOLFMPK1 archive atomically via a temp sibling."""
    out_path.parent.mkdir(parents=True, exist_ok=True)
    tmp_path = out_path.with_suffix(out_path.suffix + ".tmp")

    # Sort deterministically, deduplicating case-insensitively.
    seen: set[str] = set()
    ordered: list[tuple[str, bytes]] = []
    for rel, raw in sorted(entries, key=lambda kv: kv[0].lower()):
        norm = rel.replace("\\", "/").lstrip("/")
        low = norm.lower()
        if low in seen:
            continue
        seen.add(low)
        ordered.append((norm, raw))

    total_raw = 0
    toc_parts: list[bytes] = []

    with tmp_path.open("wb") as f:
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
    return len(ordered), total_raw


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Build WOLFMPK1 media.pak with optional slim or lossless image repacking")
    src = parser.add_mutually_exclusive_group(required=True)
    src.add_argument("--root", type=Path, help="Loose asset root directory")
    src.add_argument("--from-pak", type=Path, help="Existing WOLFMPK1 pack to repack")
    src.add_argument("--hd-root", type=Path, help="2x art root (hd_manifest.json + images) for a standalone HD pack")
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
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--slim", action="store_true", help="Mixed-fidelity WebP/OGG slimming & skip MapChip")
    mode.add_argument(
        "--lossless",
        action="store_true",
        help="Pixel-exact lossless WebP repack for PNG/BMP; JPG/audio stay byte-identical & skip MapChip",
    )
    parser.add_argument("--keep-mapchip", action="store_true", help="Retain MapChip/ entries under --slim or --lossless")
    parser.add_argument("--delta", action="store_true", help="Enable WOLFDLT2 Mode 1 lossless WebP rect-patch delta compression (requires --lossless)")
    parser.add_argument("--delta-mode", choices=["exact", "png-only"], default="exact", help="Delta target scope under --delta (default: exact)")
    parser.add_argument("--effects-quality", type=int, default=90, help="WebP quality for BattleEffect/* under --slim")
    parser.add_argument("--jobs", type=int, default=max(1, min(8, os.cpu_count() or 4)), help="Worker threads for --slim/--lossless/--delta")
    args = parser.parse_args(argv)

    if args.delta and not args.lossless:
        print("PACK_MEDIA_ERROR --delta requires --lossless", file=sys.stderr)
        return 2

    if args.hd_root and (args.slim or args.lossless or args.delta or args.extra_root or args.prune_game_data):
        print("PACK_MEDIA_ERROR --slim/--lossless/--delta/--extra-root/--prune-game-data cannot be combined with --hd-root", file=sys.stderr)
        return 2

    if args.hd_root:
        manifest = args.hd_root / "hd_manifest.json"
        if not manifest.is_file():
            print(f"PACK_MEDIA_ERROR missing {manifest}", file=sys.stderr)
            return 2
        items: list[tuple[str, bytes]] = [("hd_manifest.json", manifest.read_bytes())]
        for rel, path in collect_loose_entries(args.hd_root):
            if rel != "hd_manifest.json":
                items.append((rel, path.read_bytes()))
        raw_items = items
    elif args.from_pak:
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

    pruned_count = 0
    if args.prune_game_data:
        available = {rel.replace("\\", "/").lstrip("/").lower() for rel, _ in raw_items}
        live_keys = collect_live_asset_keys(args.prune_game_data, available)
        before_count = len(raw_items)
        raw_items = [
            (rel, data)
            for rel, data in raw_items
            if rel.replace("\\", "/").lstrip("/").lower() in live_keys
        ]
        pruned_count = before_count - len(raw_items)

    if (args.slim or args.lossless) and not args.keep_mapchip:
        raw_items = [(rel, data) for rel, data in raw_items if not rel.lower().startswith("mapchip/")]

    orig_total = sum(len(d) for _, d in raw_items)
    stats = {"webp": 0, "webp_lossless": 0, "ogg": 0, "kept": 0, "delta": 0}

    if args.lossless:
        try:
            import PIL.Image  # noqa: F401
        except ImportError:
            print("PACK_MEDIA_ERROR --lossless requires Pillow (pip install pillow)", file=sys.stderr)
            return 2
    if args.delta and _np is None:
        print("PACK_MEDIA_ERROR --delta requires NumPy (pip install numpy)", file=sys.stderr)
        return 2

    if args.slim or args.lossless:
        ffmpeg_bin = shutil.which("ffmpeg")
        worker = (
            (lambda item: _slim_entry(item[0], item[1], args.effects_quality, ffmpeg_bin))
            if args.slim
            else (lambda item: _lossless_entry(item[0], item[1]))
        )
        if args.jobs > 1:
            with concurrent.futures.ThreadPoolExecutor(max_workers=args.jobs) as pool:
                results = list(pool.map(worker, raw_items))
        else:
            results = [worker(item) for item in raw_items]
        final_items: list[tuple[str, bytes]] = []
        for rel, data, kind in results:
            final_items.append((rel, data))
            stats[kind] += 1
        if args.delta:
            final_items, delta_count = _apply_delta_packing(final_items, args.delta_mode, args.jobs)
            stats["delta"] = delta_count
    else:
        final_items = raw_items
        stats["kept"] = len(final_items)

    count, packed_raw = write_pak(final_items, args.out)
    pak_size = args.out.stat().st_size
    pack_mode = "lossless-delta" if args.delta else ("lossless" if args.lossless else ("slim" if args.slim else "copy"))
    print(
        f"PACK_MEDIA_OK entries={count} mode={pack_mode} slim={args.slim} lossless={args.lossless} "
        f"delta={args.delta} delta_mode={args.delta_mode if args.delta else 'none'} "
        f"extra={extra_added} pruned={pruned_count} "
        f"orig_bytes={orig_total} packed_bytes={packed_raw} pak_bytes={pak_size} "
        f"webp={stats['webp']} webp_lossless={stats['webp_lossless']} "
        f"ogg={stats['ogg']} kept={stats['kept']} deltas={stats['delta']}"
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())

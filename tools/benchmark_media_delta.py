#!/usr/bin/env python3
"""Read-only Stage 1 benchmark for WOLFDLT2 Mode 1 media delta compression.

Evaluates `exact` (PNG+JPG -> lossless WebP patches) vs `png-only` (PNG/BMP only;
JPG stays byte-identical) against the `--lossless` baseline on live assets.
Does not modify any asset files or media.pak.
"""
from __future__ import annotations

import argparse
import concurrent.futures
import io
import os
import struct
import sys
import time
import zlib
from collections import defaultdict
from dataclasses import dataclass
from pathlib import Path

import numpy as np
from PIL import Image

TOOLS_DIR = Path(__file__).resolve().parent
if str(TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIR))

import pack_media  # noqa: E402

DELTA_MAGIC = b"WOLFDLT2"
DELTA_MODE_RECT_PATCH = 1
DELTA_HEADER_SIZE = 28
MAX_DELTA_SIDE = 2048
MAX_DELTA_PIXELS = 2_500_000
EXCLUDED_DELTA_PREFIXES = ("battleeffect/", "systemfile/", "mapchip/")
MIN_SAVING_BYTES = 256
MIN_SAVING_RATIO = 0.05
MAX_PATCH_AREA_RATIO = 0.78
THUMB_SIZE = (32, 32)
TOP_K_CANDIDATES = 8
MAX_ENCODE_PER_TARGET = 2


@dataclass
class AssetItem:
    rel: str
    low: str
    dir_key: str
    ext: str
    is_image: bool
    is_lossless_src: bool
    orig_bytes: bytes
    lossless_bytes: bytes
    width: int = 0
    height: int = 0
    has_alpha: bool = False
    eligible: bool = False
    thumb: np.ndarray | None = None
    pixels: np.ndarray | None = None


def _encode_webp_lossless(img: Image.Image, method: int = 6, icc_profile: bytes | None = None) -> bytes:
    out = io.BytesIO()
    kwargs: dict[str, object] = {
        "format": "WEBP",
        "lossless": True,
        "quality": 100,
        "method": method,
        "exact": True,
    }
    if icc_profile:
        kwargs["icc_profile"] = icc_profile
    img.save(out, **kwargs)
    return out.getvalue()


def _prepare_item(rel: str, raw_bytes: bytes, skip_lossless_repack: bool = False) -> AssetItem:
    low = rel.replace("\\", "/").lstrip("/").lower()
    ext = os.path.splitext(low)[1]
    dir_key = low.split("/", 1)[0] if "/" in low else ""
    is_image = ext in (".png", ".jpg", ".jpeg", ".bmp", ".webp")
    is_lossless_src = ext in (".png", ".bmp")

    if not is_image:
        return AssetItem(
            rel=rel,
            low=low,
            dir_key=dir_key,
            ext=ext,
            is_image=False,
            is_lossless_src=False,
            orig_bytes=raw_bytes,
            lossless_bytes=raw_bytes,
        )

    if skip_lossless_repack:
        lossless_bytes = raw_bytes
    else:
        _, lossless_bytes, _ = pack_media._lossless_entry(rel, raw_bytes)
    try:
        with Image.open(io.BytesIO(lossless_bytes)) as img:
            w, h = img.size
            n_frames = getattr(img, "n_frames", 1)
            bad_mode = img.mode in ("I", "I;16", "I;16B", "I;16L", "F")
            has_alpha = "A" in img.getbands() or "transparency" in img.info
            eligible = (
                n_frames == 1
                and not bad_mode
                and w > 0
                and h > 0
                and w <= MAX_DELTA_SIDE
                and h <= MAX_DELTA_SIDE
                and (w * h) <= MAX_DELTA_PIXELS
                and not any(low.startswith(p) for p in EXCLUDED_DELTA_PREFIXES)
                and ext in (".png", ".bmp", ".jpg", ".jpeg")
            )
            thumb = None
            if eligible:
                mode = "RGBA" if has_alpha else "RGB"
                conv = img.convert(mode)
                small = conv.resize(THUMB_SIZE, Image.Resampling.BILINEAR)
                if mode == "RGB":
                    arr = np.asarray(small, dtype=np.int16)
                    alpha_col = np.full((THUMB_SIZE[1], THUMB_SIZE[0], 1), 255, dtype=np.int16)
                    thumb = np.concatenate([arr, alpha_col], axis=2)
                else:
                    thumb = np.asarray(small, dtype=np.int16)
            return AssetItem(
                rel=rel,
                low=low,
                dir_key=dir_key,
                ext=ext,
                is_image=True,
                is_lossless_src=is_lossless_src,
                orig_bytes=raw_bytes,
                lossless_bytes=lossless_bytes,
                width=w,
                height=h,
                has_alpha=has_alpha,
                eligible=eligible,
                thumb=thumb,
            )
    except Exception:
        return AssetItem(
            rel=rel,
            low=low,
            dir_key=dir_key,
            ext=ext,
            is_image=True,
            is_lossless_src=is_lossless_src,
            orig_bytes=raw_bytes,
            lossless_bytes=lossless_bytes,
        )


def _decode_rgba(raw: bytes) -> np.ndarray:
    with Image.open(io.BytesIO(raw)) as img:
        return np.asarray(img.convert("RGBA"), dtype=np.uint8)


def _build_delta_payload(
    base_item: AssetItem,
    target_item: AssetItem,
    x: int,
    y: int,
    w: int,
    h: int,
    target_rgba: np.ndarray,
    method: int = 6,
) -> bytes:
    patch_arr = target_rgba[y : y + h, x : x + w]
    if target_item.has_alpha:
        patch_img = Image.fromarray(patch_arr, mode="RGBA")
    else:
        patch_img = Image.fromarray(patch_arr[:, :, :3], mode="RGB")
    patch_bytes = _encode_webp_lossless(patch_img, method=method)
    base_path_bytes = base_item.rel.encode("utf-8")
    base_crc = zlib.crc32(base_item.lossless_bytes) & 0xFFFFFFFF
    header = struct.pack(
        "<8sBBHHHHHHHI",
        DELTA_MAGIC,
        DELTA_MODE_RECT_PATCH,
        0,
        len(base_path_bytes),
        target_item.width,
        target_item.height,
        x,
        y,
        w,
        h,
        base_crc,
    )
    return header + base_path_bytes + patch_bytes


def _common_prefix_len(a: str, b: str) -> int:
    n = min(len(a), len(b))
    for i in range(n):
        if a[i] != b[i]:
            return i
    return n


def _eval_bucket(
    items: list[AssetItem],
    mode: str,
    jobs: int = 1,
) -> dict[int, tuple[int, bytes, tuple[int, int, int, int]]]:
    """Return target_idx -> (base_idx, delta_payload, bbox) for one (dir, w, h) bucket."""
    n = len(items)
    if n < 2:
        return {}

    # Decode RGBA uint8 arrays once per bucket and view as contiguous (H, W) uint32 for 4x faster diff.
    pixels: list[np.ndarray] = [np.ascontiguousarray(_decode_rgba(it.lossless_bytes)) for it in items]
    pixels_u32: list[np.ndarray] = [p.view(np.uint32).reshape(p.shape[0], p.shape[1]) for p in pixels]
    thumbs = np.stack([it.thumb for it in items], axis=0)  # (N, 32, 32, 4)

    # Candidate pairs (base_i -> target_j) screened by thumbnail L1 and exact bbox area.
    w, h = items[0].width, items[0].height
    total_px = w * h
    encode_jobs: list[tuple[int, int, tuple[int, int, int, int]]] = []

    for j in range(n):
        tj = items[j]
        if mode == "png-only" and not tj.is_lossless_src:
            continue
        diffs = np.mean(np.abs(thumbs - thumbs[j : j + 1]), axis=(1, 2, 3))
        scored: list[tuple[float, int, str, int]] = []
        stem_j = os.path.splitext(os.path.basename(tj.low))[0]
        for i in range(n):
            if i == j:
                continue
            bi = items[i]
            # PNG targets strictly require lossless bases to preserve 0 pixel error.
            if tj.is_lossless_src and not bi.is_lossless_src:
                continue
            stem_i = os.path.splitext(os.path.basename(bi.low))[0]
            lcp = _common_prefix_len(stem_i, stem_j)
            scored.append((float(diffs[i]), -lcp, bi.low, i))
        scored.sort()

        bbox_cands: list[tuple[int, int, int, tuple[int, int, int, int]]] = []
        pj = pixels_u32[j]
        for score, neg_lcp, _name, i in scored[:TOP_K_CANDIDATES]:
            if score > 55.0:
                continue
            # Per-channel max-diff > 0 (exact T=0 across R,G,B,A without Pillow Alpha masking).
            diff_mask = pj != pixels_u32[i]
            row_hits = np.flatnonzero(diff_mask.any(axis=1))
            if len(row_hits) == 0:
                x0, y0, pw, ph = 0, 0, 1, 1
            else:
                col_hits = np.flatnonzero(diff_mask.any(axis=0))
                x0 = int(col_hits[0])
                y0 = int(row_hits[0])
                pw = int(col_hits[-1]) + 1 - x0
                ph = int(row_hits[-1]) + 1 - y0
            area = pw * ph
            if area / total_px <= MAX_PATCH_AREA_RATIO:
                bbox_cands.append((area, neg_lcp, i, (x0, y0, pw, ph)))
        bbox_cands.sort()
        for _area, _neg_lcp, i, bbox in bbox_cands[:MAX_ENCODE_PER_TARGET]:
            encode_jobs.append((i, j, bbox))

    if not encode_jobs:
        return {}

    def _encode_job(job: tuple[int, int, tuple[int, int, int, int]]) -> tuple[int, int, tuple[int, int, int, int], bytes]:
        i, j, bbox = job
        x0, y0, pw, ph = bbox
        payload = _build_delta_payload(items[i], items[j], x0, y0, pw, ph, pixels[j], method=1)
        return i, j, bbox, payload

    if jobs > 1 and len(encode_jobs) >= 8:
        with concurrent.futures.ThreadPoolExecutor(max_workers=jobs) as pool:
            encoded = list(pool.map(_encode_job, encode_jobs))
    else:
        encoded = [_encode_job(job) for job in encode_jobs]

    # edges[j][i] = (saving, payload, bbox)
    in_edges: dict[int, dict[int, tuple[int, bytes, tuple[int, int, int, int]]]] = defaultdict(dict)
    out_edges: dict[int, dict[int, int]] = defaultdict(dict)

    for i, j, bbox, payload in encoded:
        base_len = len(items[j].lossless_bytes)
        saving = base_len - len(payload)
        if saving >= MIN_SAVING_BYTES and saving >= int(base_len * MIN_SAVING_RATIO):
            in_edges[j][i] = (saving, payload, bbox)
            out_edges[i][j] = saving

    if not in_edges:
        return {}

    # Solve depth-1 star assignment: each node is either a root (full) or a leaf (delta -> root).
    # Forced roots: nodes with no incoming delta edges.
    is_root = [len(in_edges[idx]) == 0 for idx in range(n)]
    decided = list(is_root)

    # Sort undecided nodes by net star usefulness descending.
    undecided = [idx for idx in range(n) if not decided[idx]]
    while undecided:
        # Pick node with highest sum of outgoing savings to undecided nodes minus its own best incoming saving.
        best_u = -1
        best_score = -10**18
        for u in undecided:
            out_sum = sum(s for v, s in out_edges[u].items() if not is_root[v])
            best_in = max((s for b, (s, _, _) in in_edges[u].items() if is_root[b]), default=0)
            score = out_sum - best_in
            if score > best_score:
                best_score = score
                best_u = u
        if best_u < 0:
            break
        # Check if best_u is already covered by an existing root without losing out_sum.
        best_root_in = max((s for b, (s, _, _) in in_edges[best_u].items() if is_root[b]), default=0)
        if best_score <= 0 and best_root_in > 0:
            is_root[best_u] = False
            decided[best_u] = True
        else:
            is_root[best_u] = True
            decided[best_u] = True
            # Mark nodes that best_u covers well unless they themselves have outgoing gains.
            for v in list(out_edges[best_u].keys()):
                if not decided[v] and len(out_edges[v]) == 0:
                    is_root[v] = False
                    decided[v] = True
        undecided = [idx for idx in range(n) if not decided[idx]]

    def total_saving(roots: list[bool]) -> int:
        total = 0
        for j in range(n):
            if roots[j]:
                continue
            best = max((s for b, (s, _, _) in in_edges[j].items() if roots[b]), default=0)
            total += best
        return total

    # Local 1-flip search to polish root selection.
    cur_saving = total_saving(is_root)
    for _ in range(4):
        improved = False
        for u in range(n):
            if len(in_edges[u]) == 0:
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

    chosen: dict[int, tuple[int, bytes, tuple[int, int, int, int]]] = {}
    selected: list[tuple[int, int, tuple[int, int, int, int], bytes]] = []
    for j in range(n):
        if is_root[j]:
            continue
        best_b = -1
        best_tup: tuple[int, bytes, tuple[int, int, int, int]] | None = None
        for b, tup in in_edges[j].items():
            if is_root[b] and (best_tup is None or tup[0] > best_tup[0]):
                best_b = b
                best_tup = tup
        if best_b >= 0 and best_tup is not None:
            selected.append((j, best_b, best_tup[2], best_tup[1]))

    # Re-encode winning patches with method=6 for final lossless WebP density.
    def _polish(item: tuple[int, int, tuple[int, int, int, int], bytes]) -> tuple[int, int, bytes, tuple[int, int, int, int]]:
        j, b, bbox, old_payload = item
        x0, y0, pw, ph = bbox
        refined = _build_delta_payload(items[b], items[j], x0, y0, pw, ph, pixels[j], method=6)
        return j, b, refined if len(refined) < len(old_payload) else old_payload, bbox

    if jobs > 1 and len(selected) >= 8:
        with concurrent.futures.ThreadPoolExecutor(max_workers=jobs) as pool:
            for j, b, payload, bbox in pool.map(_polish, selected):
                chosen[j] = (b, payload, bbox)
    else:
        for item in selected:
            j, b, payload, bbox = _polish(item)
            chosen[j] = (b, payload, bbox)
    return chosen


def run_benchmark(
    items: list[AssetItem],
    mode: str,
    jobs: int,
) -> dict[str, object]:
    t0 = time.perf_counter()
    buckets: dict[tuple[str, int, int], list[int]] = defaultdict(list)
    for idx, it in enumerate(items):
        if it.eligible:
            buckets[(it.dir_key, it.width, it.height)].append(idx)

    work_buckets = sorted([idxs for idxs in buckets.values() if len(idxs) >= 2], key=lambda x: -len(x))
    chosen_global: dict[int, tuple[int, bytes, tuple[int, int, int, int]]] = {}

    print(f"[{mode}] evaluating {len(work_buckets)} buckets...", flush=True)
    # Large buckets parallelize internally across threads; small buckets run across buckets.
    for idxs in work_buckets:
        if len(idxs) >= 16:
            sub = [items[k] for k in idxs]
            local = _eval_bucket(sub, mode, jobs=jobs)
            for j, (b, payload, bbox) in local.items():
                chosen_global[idxs[j]] = (idxs[b], payload, bbox)
            print(f"[{mode}] bucket {items[idxs[0]].dir_key} {items[idxs[0]].width}x{items[idxs[0]].height} ({len(idxs)} files) -> {len(local)} patches", flush=True)

    small_buckets = [idxs for idxs in work_buckets if len(idxs) < 16]
    def _run_small(idxs: list[int]) -> dict[int, tuple[int, bytes, tuple[int, int, int, int]]]:
        sub = [items[k] for k in idxs]
        local = _eval_bucket(sub, mode, jobs=1)
        return {idxs[j]: (idxs[b], payload, bbox) for j, (b, payload, bbox) in local.items()}

    if jobs > 1 and small_buckets:
        with concurrent.futures.ThreadPoolExecutor(max_workers=jobs) as pool:
            for res in pool.map(_run_small, small_buckets):
                chosen_global.update(res)
    else:
        for idxs in small_buckets:
            chosen_global.update(_run_small(idxs))

    elapsed = time.perf_counter() - t0

    # Verify depth == 1 and check reconstructed Pillow pixel diffs in parallel.
    for j, (b, _payload, _bbox) in chosen_global.items():
        assert b not in chosen_global, f"depth > 1 detected: {items[j].rel} -> {items[b].rel}"

    def _verify_one(kv: tuple[int, tuple[int, bytes, tuple[int, int, int, int]]]) -> tuple[bool, int]:
        j, (b, payload, bbox) = kv
        x, y, pw, ph = bbox
        patch_bytes = payload[DELTA_HEADER_SIZE + len(items[b].rel.encode("utf-8")) :]
        base_arr = _decode_rgba(items[b].lossless_bytes).astype(np.int16)
        patch_arr = _decode_rgba(patch_bytes).astype(np.int16)
        recon = base_arr.copy()
        recon[y : y + ph, x : x + pw] = patch_arr
        target_arr = _decode_rgba(items[j].lossless_bytes).astype(np.int16)
        d = int(np.max(np.abs(recon - target_arr)))
        return items[j].is_lossless_src, d

    max_png_diff = 0
    max_jpg_diff = 0
    if jobs > 1 and len(chosen_global) >= 8:
        with concurrent.futures.ThreadPoolExecutor(max_workers=jobs) as pool:
            for is_png, d in pool.map(_verify_one, chosen_global.items()):
                if is_png:
                    max_png_diff = max(max_png_diff, d)
                else:
                    max_jpg_diff = max(max_jpg_diff, d)
    else:
        for kv in chosen_global.items():
            is_png, d = _verify_one(kv)
            if is_png:
                max_png_diff = max(max_png_diff, d)
            else:
                max_jpg_diff = max(max_jpg_diff, d)

    # Aggregate stats
    baseline_total = sum(len(it.lossless_bytes) for it in items)
    baseline_img_total = sum(len(it.lossless_bytes) for it in items if it.is_image)
    delta_total = 0
    delta_img_total = 0
    dir_stats: dict[str, dict[str, int]] = defaultdict(lambda: {"files": 0, "patches": 0, "base": 0, "delta": 0})

    for idx, it in enumerate(items):
        b_len = len(it.lossless_bytes)
        d_len = len(chosen_global[idx][1]) if idx in chosen_global else b_len
        delta_total += d_len
        if it.is_image:
            delta_img_total += d_len
        ds = dir_stats[it.dir_key or "(root)"]
        ds["files"] += 1
        ds["base"] += b_len
        ds["delta"] += d_len
        if idx in chosen_global:
            ds["patches"] += 1

    return {
        "mode": mode,
        "elapsed_s": elapsed,
        "total_files": len(items),
        "patch_count": len(chosen_global),
        "baseline_total": baseline_total,
        "delta_total": delta_total,
        "saved_bytes": baseline_total - delta_total,
        "baseline_img_total": baseline_img_total,
        "delta_img_total": delta_img_total,
        "saved_img_bytes": baseline_img_total - delta_img_total,
        "max_png_diff_pillow": max_png_diff,
        "max_jpg_diff_pillow": max_jpg_diff,
        "dir_stats": dict(dir_stats),
    }


def _fmt_mb(n: int) -> str:
    return f"{n / (1024 * 1024):.2f} MiB"


def _print_report(res: dict[str, object]) -> None:
    base = int(res["baseline_total"])
    delta = int(res["delta_total"])
    saved = int(res["saved_bytes"])
    img_base = int(res["baseline_img_total"])
    img_saved = int(res["saved_img_bytes"])
    print(f"\n=== Mode: {res['mode']} (elapsed {res['elapsed_s']:.2f}s) ===")
    print(
        f"Total live: {_fmt_mb(base)} -> {_fmt_mb(delta)} | "
        f"Saved: {_fmt_mb(saved)} ({saved * 100.0 / base:.2f}%) | "
        f"Patches: {res['patch_count']} / {res['total_files']}"
    )
    print(
        f"Images only: {_fmt_mb(img_base)} -> {_fmt_mb(int(res['delta_img_total']))} | "
        f"Image Saved: {_fmt_mb(img_saved)} ({img_saved * 100.0 / img_base:.2f}%)"
    )
    print(
        f"Pillow recon max channel diff: PNG={res['max_png_diff_pillow']}, JPG={res['max_jpg_diff_pillow']}"
    )
    print("Per-directory breakdown (sorted by saved bytes):")
    dir_stats: dict[str, dict[str, int]] = res["dir_stats"]  # type: ignore[assignment]
    for d, st in sorted(dir_stats.items(), key=lambda kv: -(kv[1]["base"] - kv[1]["delta"])):
        sv = st["base"] - st["delta"]
        pct = (sv * 100.0 / st["base"]) if st["base"] else 0.0
        print(
            f"  {d:22s} files={st['files']:4d} patches={st['patches']:4d} "
            f"base={_fmt_mb(st['base']):>10s} delta={_fmt_mb(st['delta']):>10s} "
            f"saved={_fmt_mb(sv):>9s} ({pct:5.2f}%)"
        )


def _xor_bytes_fast(data: bytes | bytearray, offset: int) -> bytes:
    n = len(data)
    if n == 0:
        return b""
    golden = np.uint64(pack_media.GOLDEN)
    c1 = np.uint64(0xBF58476D1CE4E5B9)
    c2 = np.uint64(0x94D049BB133111EB)
    first_block = offset // pack_media.STREAM_BLOCK_SIZE
    last_block = (offset + n - 1) // pack_media.STREAM_BLOCK_SIZE
    pad_front = offset % pack_media.STREAM_BLOCK_SIZE
    blocks = np.arange(first_block, last_block + 1, dtype=np.uint64)
    with np.errstate(over="ignore"):
        state = blocks * golden
        for sw in pack_media.SEED_WORDS:
            state = (state + np.uint64(sw)) * golden
            state ^= state >> np.uint64(29)
        words = np.empty((len(blocks), 8), dtype="<u8")
        for idx in range(8):
            state = state + golden
            v = state.copy()
            v = (v ^ (v >> np.uint64(30))) * c1
            v = (v ^ (v >> np.uint64(27))) * c2
            v ^= v >> np.uint64(31)
            words[:, idx] = v
    key = words.tobytes()[pad_front : pad_front + n]
    return np.bitwise_xor(np.frombuffer(data, dtype=np.uint8), np.frombuffer(key, dtype=np.uint8)).tobytes()


def _read_pak_entries_fast(pak_path: Path) -> list[tuple[str, bytes]]:
    with pak_path.open("rb") as f:
        header = f.read(pack_media.HEADER_SIZE)
        if len(header) < pack_media.HEADER_SIZE or header[:8] != pack_media.MAGIC:
            raise ValueError(f"{pak_path} is not a valid WOLFMPK1 pack")
        ver, flags, count, index_offset, index_size = struct.unpack("<HHIQQ", header[8:])
        if ver != pack_media.VERSION or flags != 0:
            raise ValueError(f"unsupported header version={ver} flags={flags}")
        f.seek(index_offset)
        idx = _xor_bytes_fast(f.read(index_size), index_offset)
        items: list[tuple[str, bytes]] = []
        pos = 0
        for _ in range(count):
            plen, off, sz, crc = struct.unpack_from("<HQQI", idx, pos)
            pos += 22
            rel = idx[pos : pos + plen].decode("utf-8")
            pos += plen
            f.seek(off)
            plain = _xor_bytes_fast(f.read(sz), off)
            actual = zlib.crc32(plain) & 0xFFFFFFFF
            if actual != crc:
                raise ValueError(f"CRC mismatch on {rel}: expected {crc:08X}, got {actual:08X}")
            items.append((rel, plain))
        return items


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Benchmark WOLFDLT2 media delta savings on live assets")
    parser.add_argument("--root", type=Path, default=Path("work/all"), help="Loose retail asset root")
    parser.add_argument("--from-pak", type=Path, default=Path("work/all/media.pak"), help="Existing --lossless media.pak baseline")
    parser.add_argument("--recompute-lossless", action="store_true", help="Recompute --lossless from loose --root instead of reading --from-pak")
    parser.add_argument("--game-data", type=Path, default=Path("game_data"), help="game_data directory for live pruning")
    parser.add_argument("--jobs", type=int, default=max(1, min(8, os.cpu_count() or 4)), help="Worker threads")
    parser.add_argument("--modes", nargs="+", default=["exact", "png-only"], choices=["exact", "png-only"])
    args = parser.parse_args(argv)

    t_load = time.perf_counter()
    if not args.recompute_lossless and args.from_pak.is_file():
        pak_pairs = _read_pak_entries_fast(args.from_pak)
        live_pairs = [(rel, data) for rel, data in pak_pairs if not rel.lower().startswith("mapchip/")]
        skip_repack = True
        print(f"Loaded {len(live_pairs)} entries from {args.from_pak} in {time.perf_counter() - t_load:.2f}s; preparing thumbnails...", flush=True)
    else:
        loose = pack_media.collect_loose_entries(args.root)
        available = {rel.replace("\\", "/").lstrip("/").lower(): (rel, p) for rel, p in loose}
        live_keys = pack_media.collect_live_asset_keys(args.game_data, set(available.keys()))
        live_pairs = [
            (available[k][0], available[k][1].read_bytes())
            for k in sorted(live_keys)
            if not k.startswith("mapchip/")
        ]
        skip_repack = False
        print(f"Loaded {len(live_pairs)} live assets (no MapChip/) from {args.root}; computing --lossless baseline...", flush=True)

    if args.jobs > 1:
        with concurrent.futures.ThreadPoolExecutor(max_workers=args.jobs) as pool:
            items = list(pool.map(lambda kv: _prepare_item(kv[0], kv[1], skip_repack), live_pairs))
    else:
        items = [_prepare_item(rel, raw, skip_repack) for rel, raw in live_pairs]

    orig_total = sum(len(it.orig_bytes) for it in items)
    lossless_total = sum(len(it.lossless_bytes) for it in items)
    print(
        f"Baseline ready in {time.perf_counter() - t_load:.2f}s: "
        f"orig={_fmt_mb(orig_total)} -> --lossless={_fmt_mb(lossless_total)} "
        f"(eligible_for_delta={sum(1 for it in items if it.eligible)})",
        flush=True,
    )

    for mode in args.modes:
        res = run_benchmark(items, mode, args.jobs)
        _print_report(res)
        sys.stdout.flush()
    return 0


if __name__ == "__main__":
    sys.exit(main())

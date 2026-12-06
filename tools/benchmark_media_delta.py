#!/usr/bin/env python3
"""Read-only benchmark for WOLFDLT2 (Modes 1-3, depth<=3) media delta compression.

Evaluates `exact` (JPG->VP8L + Modes 1-3 + cross-dir + depth<=3 + optional JPG ringing
tolerance) vs `png-only` (PNG/BMP only; JPG stays byte-identical) against the `--lossless`
baseline on live assets without modifying any files or media.pak.
"""
from __future__ import annotations

import argparse
import concurrent.futures
import os
import sys
import time
from collections import Counter, defaultdict
from pathlib import Path

import numpy as np

TOOLS_DIR = Path(__file__).resolve().parent
if str(TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIR))

import pack_media  # noqa: E402


def _fmt_mb(n: int) -> str:
    return f"{n / (1024 * 1024):.2f} MiB"


def _decode_with_chain(
    key: str,
    by_low: dict[str, bytes],
    memo: dict[str, np.ndarray],
    depth: int = 0,
) -> np.ndarray:
    hit = memo.get(key)
    if hit is not None:
        return hit
    raw = by_low[key]
    if not raw.startswith(pack_media.DELTA_MAGIC):
        arr = pack_media._decode_rgba_u8(raw)
        memo[key] = arr  # type: ignore[assignment]
        return arr  # type: ignore[return-value]
    if depth >= pack_media.DELTA_MAX_DEPTH:
        raise ValueError(f"delta depth > {pack_media.DELTA_MAX_DEPTH} at {key}")
    parsed = pack_media.parse_delta_header_full(raw)
    if parsed is None:
        raise ValueError(f"invalid WOLFDLT2 header at {key}")
    mode, _flags, base_path, _cw, _ch, x, y, w, h, _crc, poff = parsed
    base_arr = _decode_with_chain(base_path.lower(), by_low, memo, depth + 1)
    patch_arr = pack_media._decode_rgba_u8(raw[poff:])
    recon = pack_media._reconstruct_delta_rgba(base_arr, mode, x, y, w, h, patch_arr)
    memo[key] = recon  # type: ignore[assignment]
    return recon  # type: ignore[return-value]


def run_benchmark(
    baseline_pairs: list[tuple[str, bytes]],
    mode: str,
    jpg_tolerance: int,
    jobs: int,
) -> dict[str, object]:
    t0 = time.perf_counter()
    if mode == "exact":
        def _prep_jpg(item: tuple[str, bytes]) -> tuple[str, bytes]:
            rel, raw = item
            if os.path.splitext(rel.lower())[1] in (".jpg", ".jpeg"):
                _, out_bytes, _ = pack_media._lossless_jpg_entry(rel, raw)
                return rel, out_bytes
            return rel, raw

        if jobs > 1:
            with concurrent.futures.ThreadPoolExecutor(max_workers=jobs) as pool:
                pre_delta = list(pool.map(_prep_jpg, baseline_pairs))
        else:
            pre_delta = [_prep_jpg(kv) for kv in baseline_pairs]
    else:
        pre_delta = list(baseline_pairs)

    pre_delta_total = sum(len(d) for _, d in pre_delta)
    final_pairs, delta_count = pack_media._apply_delta_packing(
        pre_delta,
        delta_mode=mode,
        jobs=jobs,
        jpg_tolerance=jpg_tolerance,
    )
    elapsed = time.perf_counter() - t0

    # Verify Pillow reconstruction max channel diffs and collect mode/depth histogram.
    by_low_final = {rel.replace("\\", "/").lstrip("/").lower(): raw for rel, raw in final_pairs}
    memo: dict[str, np.ndarray] = {}
    mode_counts: Counter[int] = Counter()
    depth_counts: Counter[int] = Counter()
    max_png_diff = 0
    max_jpg_diff = 0

    for (rel, base_raw), (_, final_raw) in zip(baseline_pairs, final_pairs):
        low = rel.replace("\\", "/").lstrip("/").lower()
        ext = os.path.splitext(low)[1]
        if final_raw.startswith(pack_media.DELTA_MAGIC):
            parsed = pack_media.parse_delta_header_full(final_raw)
            assert parsed is not None
            mode_counts[parsed[0]] += 1
            d = 0
            cur = parsed
            while True:
                d += 1
                b_raw = by_low_final[cur[2].lower()]
                if not b_raw.startswith(pack_media.DELTA_MAGIC):
                    break
                cur = pack_media.parse_delta_header_full(b_raw)
                assert cur is not None
            depth_counts[d] += 1
            recon = _decode_with_chain(low, by_low_final, memo)
            orig = pack_media._decode_rgba_u8(base_raw)
            diff = int(np.max(np.abs(recon.astype(np.int16) - orig.astype(np.int16))))  # type: ignore[union-attr]
            if ext in (".png", ".bmp"):
                max_png_diff = max(max_png_diff, diff)
            else:
                max_jpg_diff = max(max_jpg_diff, diff)

    baseline_total = sum(len(d) for _, d in baseline_pairs)
    delta_total = sum(len(d) for _, d in final_pairs)
    baseline_img_total = sum(
        len(d) for rel, d in baseline_pairs if os.path.splitext(rel.lower())[1] in pack_media.TEXTURE_EXTENSIONS
    )
    delta_img_total = sum(
        len(d) for rel, d in final_pairs if os.path.splitext(rel.lower())[1] in pack_media.TEXTURE_EXTENSIONS
    )

    dir_stats: dict[str, dict[str, int]] = defaultdict(lambda: {"files": 0, "patches": 0, "base": 0, "delta": 0})
    for (rel, base_raw), (_, final_raw) in zip(baseline_pairs, final_pairs):
        dir_key = rel.replace("\\", "/").lstrip("/").lower().split("/", 1)[0] if "/" in rel else "(root)"
        ds = dir_stats[dir_key]
        ds["files"] += 1
        ds["base"] += len(base_raw)
        ds["delta"] += len(final_raw)
        if final_raw.startswith(pack_media.DELTA_MAGIC):
            ds["patches"] += 1

    return {
        "mode": mode,
        "jpg_tolerance": jpg_tolerance,
        "elapsed_s": elapsed,
        "total_files": len(baseline_pairs),
        "patch_count": delta_count,
        "baseline_total": baseline_total,
        "pre_delta_total": pre_delta_total,
        "delta_total": delta_total,
        "saved_bytes": baseline_total - delta_total,
        "baseline_img_total": baseline_img_total,
        "delta_img_total": delta_img_total,
        "saved_img_bytes": baseline_img_total - delta_img_total,
        "max_png_diff_pillow": max_png_diff,
        "max_jpg_diff_pillow": max_jpg_diff,
        "mode_counts": dict(sorted(mode_counts.items())),
        "depth_counts": dict(sorted(depth_counts.items())),
        "dir_stats": dict(dir_stats),
    }


def _print_report(res: dict[str, object]) -> None:
    base = int(res["baseline_total"])
    pre = int(res["pre_delta_total"])
    delta = int(res["delta_total"])
    saved = int(res["saved_bytes"])
    img_base = int(res["baseline_img_total"])
    img_saved = int(res["saved_img_bytes"])
    print(f"\n=== Mode: {res['mode']} (jpg_tol={res['jpg_tolerance']}, elapsed {res['elapsed_s']:.2f}s) ===")
    print(
        f"Total live: {_fmt_mb(base)} -> pre-delta {_fmt_mb(pre)} -> {_fmt_mb(delta)} | "
        f"Saved: {_fmt_mb(saved)} ({saved * 100.0 / base:.2f}%) | "
        f"Patches: {res['patch_count']} / {res['total_files']}"
    )
    print(
        f"Images only: {_fmt_mb(img_base)} -> {_fmt_mb(int(res['delta_img_total']))} | "
        f"Image Saved: {_fmt_mb(img_saved)} ({img_saved * 100.0 / img_base:.2f}%)"
    )
    print(
        f"Modes: {res['mode_counts']} | Depths: {res['depth_counts']} | "
        f"Pillow max diff: PNG={res['max_png_diff_pillow']}, JPG={res['max_jpg_diff_pillow']}"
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


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Benchmark WOLFDLT2 media delta savings on live assets")
    parser.add_argument("--root", type=Path, default=Path("work/all"), help="Loose retail asset root")
    parser.add_argument("--from-pak", type=Path, default=Path("work/all/media.pak"), help="Existing --lossless media.pak baseline")
    parser.add_argument("--recompute-lossless", action="store_true", help="Recompute --lossless from loose --root instead of reading --from-pak")
    parser.add_argument("--game-data", type=Path, default=Path("game_data"), help="game_data directory for live pruning")
    parser.add_argument("--jobs", type=int, default=max(1, min(8, os.cpu_count() or 4)), help="Worker threads")
    parser.add_argument("--modes", nargs="+", default=["exact", "png-only"], choices=["exact", "png-only"])
    parser.add_argument("--jpg-tolerance", type=int, default=pack_media.DELTA_DEFAULT_JPG_TOLERANCE)
    args = parser.parse_args(argv)

    t_load = time.perf_counter()
    if not args.recompute_lossless and args.from_pak.is_file():
        pak_pairs = pack_media.read_pak_entries(args.from_pak)
        baseline_pairs = [(rel, data) for rel, data in pak_pairs if not rel.lower().startswith("mapchip/")]
        print(
            f"Loaded {len(baseline_pairs)} entries ({_fmt_mb(sum(len(d) for _, d in baseline_pairs))}) "
            f"from {args.from_pak} in {time.perf_counter() - t_load:.2f}s",
            flush=True,
        )
    else:
        loose = pack_media.collect_loose_entries(args.root)
        available = {rel.replace("\\", "/").lstrip("/").lower(): (rel, p) for rel, p in loose}
        live_keys = pack_media.collect_live_asset_keys(args.game_data, set(available.keys()))
        raw_pairs = [
            (available[k][0], available[k][1].read_bytes())
            for k in sorted(live_keys)
            if not k.startswith("mapchip/")
        ]
        if args.jobs > 1:
            with concurrent.futures.ThreadPoolExecutor(max_workers=args.jobs) as pool:
                baseline_pairs = [(r, d) for r, d, _ in pool.map(lambda kv: pack_media._lossless_entry(kv[0], kv[1]), raw_pairs)]
        else:
            baseline_pairs = [(r, d) for r, d, _ in (pack_media._lossless_entry(r, raw) for r, raw in raw_pairs)]
        print(
            f"Computed --lossless baseline for {len(baseline_pairs)} live assets "
            f"({_fmt_mb(sum(len(d) for _, d in baseline_pairs))}) in {time.perf_counter() - t_load:.2f}s",
            flush=True,
        )

    for mode in args.modes:
        res = run_benchmark(baseline_pairs, mode, args.jpg_tolerance, args.jobs)
        _print_report(res)
        sys.stdout.flush()
    return 0


if __name__ == "__main__":
    sys.exit(main())

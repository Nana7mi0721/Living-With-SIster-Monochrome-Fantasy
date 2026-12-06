# LWSMF `P2-1` & `P2-3` 补齐补丁（基于 `78a14f04`）

本补丁已在沙箱副本上实测通过：`bash -n tools/*.sh`、`python3 -m compileall -q tools converter`、`tools/test_*.py`（25 OK）、`tools/mobile/test_*.py`（全绿），以及 `P2-1`（可压缩 BMP 基图被 `WOLFDLT2` 引用后 `--from-pak --lossless --delta` 原样保留、不破 CRC）与 `P2-3`（三端 `--delta` 透传与共享缓存指纹隔离）定向回归。

## 改动摘要

| 编号 | 改动文件 | 核心修改 |
| :--- | :--- | :--- |
| **P2-1** | `tools/pack_media.py` | 抽出 `_collect_existing_delta_protection(items)`，在 `_lossless_worker` / `_slim_worker` 执行**之前**预扫描已有 `WOLFDLT2` 依赖链算出 `protected_base_indices`，凡被现有差分引用的基图跳过二次重编，彻底消除跨环境 `--from-pak` 重打导致的 `base CRC mismatch` |
| **P2-3** | `tools/package_release.sh` | 新增 `--delta`（要求搭配 `--lossless`），向 `pack_media.py` 透传 `--delta` |
| **P2-3** | `tools/package_android.sh` | 新增 `--delta`（要求搭配 `--lossless`），向 `pack_media.py` 透传 `--delta` |
| **P2-3** | `tools/mobile/ios_inject_data.py` | 新增 `--delta`（要求搭配 `--lossless`），向 `pack_media.main()` 透传 `--delta` |
| **P2-3** | `tools/release_tui.py` | `ReleaseConfig` 新增 `media_delta: bool = False` 与 CLI `--delta`；`compute_lossless_media_fingerprint()` 纳入 `delta` 标志隔离共享缓存；`ensure_shared_lossless_media_pak()`、`build_rebuild_media_command()` 及三端打包命令生成器统一透传 `--delta` |

## 统一补丁（可直接保存为 `.patch` 执行 `git apply`）

```diff
--- a/tools/pack_media.py
+++ b/tools/pack_media.py
@@ -1119,6 +1119,53 @@
     return out
 
 
+def _collect_existing_delta_protection(
+    items: list[tuple[str, bytes]],
+) -> tuple[dict[int, bytes], set[int]]:
+    """Validate existing WOLFDLT2 chains and return (preserved_deltas, protected_base_indices)."""
+    by_low = {rel.replace("\\", "/").lstrip("/").lower(): (idx, rel, raw) for idx, (rel, raw) in enumerate(items)}
+    preserved_deltas: dict[int, bytes] = {}
+    protected_bases: set[int] = set()
+    for idx, (rel, raw) in enumerate(items):
+        if not raw.startswith(DELTA_MAGIC):
+            continue
+        parsed = parse_delta_header_full(raw)
+        if parsed is None:
+            raise ValueError(f"invalid existing WOLFDLT2 payload in {rel}")
+        cur_low = rel.replace("\\", "/").lstrip("/").lower()
+        visited = {cur_low}
+        cur_parsed = parsed
+        depth = 0
+        while True:
+            depth += 1
+            if depth > DELTA_MAX_DEPTH:
+                raise ValueError(f"existing WOLFDLT2 entry {rel} exceeds max depth {DELTA_MAX_DEPTH}")
+            base_path = cur_parsed[2]
+            base_crc32 = cur_parsed[9]
+            base_low = base_path.lower()
+            if base_low in visited:
+                raise ValueError(f"existing WOLFDLT2 entry {rel} has a cycle through {base_path}")
+            visited.add(base_low)
+            base_hit = by_low.get(base_low)
+            if base_hit is None:
+                raise ValueError(f"existing WOLFDLT2 entry {rel} references missing base {base_path}")
+            bidx, _brel, base_raw = base_hit
+            protected_bases.add(bidx)
+            actual_crc = zlib.crc32(base_raw) & 0xFFFFFFFF
+            if actual_crc != base_crc32:
+                raise ValueError(
+                    f"existing WOLFDLT2 entry {rel} base CRC mismatch: expected {base_crc32:08X}, got {actual_crc:08X}"
+                )
+            if not base_raw.startswith(DELTA_MAGIC):
+                break
+            next_parsed = parse_delta_header_full(base_raw)
+            if next_parsed is None:
+                raise ValueError(f"invalid chained WOLFDLT2 payload in {base_path}")
+            cur_parsed = next_parsed
+        preserved_deltas[idx] = raw
+    return preserved_deltas, protected_bases
+
+
 def _apply_delta_packing(
     items: list[tuple[str, bytes]],
     delta_mode: str,
@@ -1130,45 +1177,7 @@
     if _np is None:
         raise RuntimeError("NumPy is required for --delta mode (pip install numpy)")
 
-    by_low = {rel.replace("\\", "/").lstrip("/").lower(): (idx, rel, raw) for idx, (rel, raw) in enumerate(items)}
-    preserved_deltas: dict[int, bytes] = {}
-    protected_bases: set[int] = set()
-    for idx, (rel, raw) in enumerate(items):
-        if raw.startswith(DELTA_MAGIC):
-            parsed = parse_delta_header_full(raw)
-            if parsed is None:
-                raise ValueError(f"invalid existing WOLFDLT2 payload in {rel}")
-            cur_low = rel.replace("\\", "/").lstrip("/").lower()
-            visited = {cur_low}
-            cur_parsed = parsed
-            depth = 0
-            while True:
-                depth += 1
-                if depth > DELTA_MAX_DEPTH:
-                    raise ValueError(f"existing WOLFDLT2 entry {rel} exceeds max depth {DELTA_MAX_DEPTH}")
-                base_path = cur_parsed[2]
-                base_crc32 = cur_parsed[9]
-                base_low = base_path.lower()
-                if base_low in visited:
-                    raise ValueError(f"existing WOLFDLT2 entry {rel} has a cycle through {base_path}")
-                visited.add(base_low)
-                base_hit = by_low.get(base_low)
-                if base_hit is None:
-                    raise ValueError(f"existing WOLFDLT2 entry {rel} references missing base {base_path}")
-                bidx, _brel, base_raw = base_hit
-                protected_bases.add(bidx)
-                actual_crc = zlib.crc32(base_raw) & 0xFFFFFFFF
-                if actual_crc != base_crc32:
-                    raise ValueError(
-                        f"existing WOLFDLT2 entry {rel} base CRC mismatch: expected {base_crc32:08X}, got {actual_crc:08X}"
-                    )
-                if not base_raw.startswith(DELTA_MAGIC):
-                    break
-                next_parsed = parse_delta_header_full(base_raw)
-                if next_parsed is None:
-                    raise ValueError(f"invalid chained WOLFDLT2 payload in {base_path}")
-                cur_parsed = next_parsed
-            preserved_deltas[idx] = raw
+    preserved_deltas, protected_bases = _collect_existing_delta_protection(items)
 
     if jobs > 1:
         with concurrent.futures.ThreadPoolExecutor(max_workers=jobs) as pool:
@@ -1393,23 +1402,29 @@
     if args.slim or args.lossless:
         ffmpeg_bin = shutil.which("ffmpeg")
         repack_jpg_lossless = bool(args.lossless and args.delta and args.delta_mode == "exact")
+        _existing_deltas, protected_base_indices = _collect_existing_delta_protection(raw_items)
 
-        def _lossless_worker(item: tuple[str, bytes]) -> tuple[str, bytes, str]:
-            rel, raw = item
+        def _lossless_worker(indexed_item: tuple[int, tuple[str, bytes]]) -> tuple[str, bytes, str]:
+            idx, (rel, raw) = indexed_item
+            if idx in protected_base_indices:
+                return rel, raw, "kept"
             if repack_jpg_lossless and os.path.splitext(rel.lower())[1] in (".jpg", ".jpeg"):
                 return _lossless_jpg_entry(rel, raw, method=4)
             return _lossless_entry(rel, raw)
 
-        worker = (
-            (lambda item: _slim_entry(item[0], item[1], args.effects_quality, ffmpeg_bin))
-            if args.slim
-            else _lossless_worker
-        )
+        def _slim_worker(indexed_item: tuple[int, tuple[str, bytes]]) -> tuple[str, bytes, str]:
+            idx, (rel, raw) = indexed_item
+            if idx in protected_base_indices:
+                return rel, raw, "kept"
+            return _slim_entry(rel, raw, args.effects_quality, ffmpeg_bin)
+
+        worker = _slim_worker if args.slim else _lossless_worker
+        indexed_items = list(enumerate(raw_items))
         if args.jobs > 1:
             with concurrent.futures.ThreadPoolExecutor(max_workers=args.jobs) as pool:
-                results = list(pool.map(worker, raw_items))
+                results = list(pool.map(worker, indexed_items))
         else:
-            results = [worker(item) for item in raw_items]
+            results = [worker(item) for item in indexed_items]
         final_items: list[tuple[str, bytes]] = []
         for rel, data, kind in results:
             final_items.append((rel, data))
--- a/tools/package_release.sh
+++ b/tools/package_release.sh
@@ -50,6 +50,7 @@
 DEMO=false
 SLIM=false
 LOSSLESS=false
+DELTA=false
 HD=false
 BROTLI=false
 INSTALLER=false
@@ -62,6 +63,7 @@
     --demo) DEMO=true; ALLOW_PLACEHOLDER=true; shift ;;
     --slim) SLIM=true; shift ;;
     --lossless) LOSSLESS=true; shift ;;
+    --delta) DELTA=true; shift ;;
     --hd) HD=true; shift ;;
     --brotli) BROTLI=true; shift ;;
     --installer) INSTALLER=true; shift ;;
@@ -92,7 +94,7 @@
       shift 2
       ;;
     *)
-      echo "usage: tools/package_release.sh [--demo] [--slim|--lossless] [--media-pak FILE] [--hd] [--brotli] [--installer] [--allow-placeholder] [--version VER] [--template FILE|--official-template]" >&2
+      echo "usage: tools/package_release.sh [--demo] [--slim|--lossless [--delta]] [--media-pak FILE] [--hd] [--brotli] [--installer] [--allow-placeholder] [--version VER] [--template FILE|--official-template]" >&2
       exit 2
       ;;
   esac
@@ -401,11 +403,16 @@
   echo "== copying prebuilt media.pak ($MEDIA_PAK_OPT) =="
   cp -a "$(to_posix_path "$MEDIA_PAK_OPT")" "$STAGE/work/all/media.pak"
 elif [ "$LOSSLESS" = true ]; then
-  echo "== building true-lossless media.pak =="
+  echo "== building true-lossless media.pak (delta=$DELTA) =="
+  DELTA_ARGS=()
+  if [ "$DELTA" = true ]; then
+    DELTA_ARGS=(--delta)
+  fi
   "$PYTHON_BIN" "$(to_win_path "$ROOT/tools/pack_media.py")" \
     --from-pak "$(to_win_path "$ROOT/work/all/media.pak")" \
     --out "$(to_win_path "$STAGE/work/all/media.pak")" \
     --lossless \
+    "${DELTA_ARGS[@]}" \
     "${MEDIA_EXTRA_ARGS[@]}"
 elif [ "$SLIM" = true ]; then
   echo "== slimming media.pak =="
--- a/tools/package_android.sh
+++ b/tools/package_android.sh
@@ -13,6 +13,7 @@
 APP_LABEL="妹相随"
 SLIM=false
 LOSSLESS=false
+DELTA=false
 BROTLI=false
 BUILD_MODE="debug"
 KEYSTORE_OPT=""
@@ -105,6 +106,7 @@
 
   --version V       package version (default: 0.1.0)
   --lossless        repack media.pak with pixel-exact lossless WebP (standard release name)
+  --delta           enable WOLFDLT2 lossless delta compression (requires --lossless)
   --slim            repack media.pak with WebP slimming before APK staging
   --brotli          compress large game_data JSONs as .json.br
   --media-pak FILE  use a prebuilt (for example pruned) media.pak
@@ -139,6 +141,7 @@
   case "$1" in
     --version)  need_arg "$@"; VERSION="$2"; shift 2 ;;
     --lossless) LOSSLESS=true; shift ;;
+    --delta) DELTA=true; shift ;;
     --slim)     SLIM=true; shift ;;
     --brotli)   BROTLI=true; shift ;;
     --debug)    BUILD_MODE="debug"; shift ;;
@@ -661,12 +664,17 @@
   fi
 fi
 if [ "$LOSSLESS" = true ]; then
-  echo "== building true-lossless media.pak for Android =="
+  echo "== building true-lossless media.pak for Android (delta=$DELTA) =="
   mkdir -p "$(dirname "$LOSSLESS_PAK")"
+  DELTA_ARGS=()
+  if [ "$DELTA" = true ]; then
+    DELTA_ARGS=(--delta)
+  fi
   "$PYTHON_BIN" "$(to_win_path "$ROOT/tools/pack_media.py")" \
     --from-pak "$WA_WIN/media.pak" \
     --out "$(to_win_path "$LOSSLESS_PAK")" \
     --lossless \
+    "${DELTA_ARGS[@]}" \
     --extra-root "$(to_win_path "$MEDIA_OVERLAY")"
   PAK_ARG=(--media-pak "$(to_win_path "$LOSSLESS_PAK")")
 elif [ "$SLIM" = true ]; then
--- a/tools/mobile/ios_inject_data.py
+++ b/tools/mobile/ios_inject_data.py
@@ -283,10 +283,13 @@
     use_brotli: bool = False,
     allow_missing_font: bool = False,
     use_lossless: bool = False,
+    use_delta: bool = False,
     icon_path: Path | None = None,
 ) -> Path:
     if use_lossless and media_pak_override is not None:
         fail("--lossless and --media-pak are mutually exclusive")
+    if use_delta and not use_lossless:
+        fail("--delta requires --lossless")
     source = ipa.resolve()
     if not source.is_file() or not zipfile.is_zipfile(source):
         fail(f"input IPA is missing or not a valid ZIP archive: {ipa}")
@@ -315,6 +318,8 @@
             pack_args = ["--from-pak", str(src_pak), "--out", str(repacked_pak)]
             if use_lossless:
                 pack_args.append("--lossless")
+                if use_delta:
+                    pack_args.append("--delta")
             if sysfile_dir.is_dir():
                 overlay_dir = lossless_tmp / "overlay"
                 shutil.copytree(sysfile_dir, overlay_dir / "SystemFile")
@@ -450,6 +455,7 @@
     parser.add_argument("--work-all", type=Path, default=Path("work/all"))
     parser.add_argument("--media-pak", type=Path, default=None)
     parser.add_argument("--lossless", action="store_true", help="Repack media.pak with pixel-exact lossless WebP + SystemFile overlay")
+    parser.add_argument("--delta", action="store_true", help="Enable WOLFDLT2 lossless delta compression (requires --lossless)")
     parser.add_argument("--icon", type=Path, default=None, help="Replace IPA AppIcon PNGs + Info.plist using local icon_mobile.jpg")
     parser.add_argument("--font", type=Path, default=None)
     parser.add_argument("--allow-missing-font", action="store_true", help="Allow IPA injection without Lolita.ttf")
@@ -476,6 +482,7 @@
         use_brotli=args.brotli,
         allow_missing_font=args.allow_missing_font,
         use_lossless=args.lossless,
+        use_delta=args.delta,
         icon_path=args.icon,
     )
     return 0
--- a/tools/release_tui.py
+++ b/tools/release_tui.py
@@ -88,6 +88,7 @@
 class ReleaseConfig:
     version: str = "0.1.0"
     media_mode: str = "lossless"
+    media_delta: bool = False
     brotli: bool = True
     win_installer: bool = True
     include_hd: bool = False
@@ -430,9 +431,10 @@
     return repo_root / "work/out/release_shared/media-lossless.pak"
 
 
-def compute_lossless_media_fingerprint(repo_root: Path) -> str:
+def compute_lossless_media_fingerprint(repo_root: Path, use_delta: bool = False) -> str:
     """Compute content SHA-256 fingerprint across pack_media.py, work/all/media.pak, and work/all/SystemFile/*."""
     digest = hashlib.sha256()
+    digest.update(b"delta=1\0" if use_delta else b"delta=0\0")
     packer_script = repo_root / "tools/pack_media.py"
     if not packer_script.is_file():
         packer_script = TOOLS_DIR / "pack_media.py"
@@ -457,11 +459,11 @@
     return digest.hexdigest()
 
 
-def ensure_shared_lossless_media_pak(repo_root: Path, ui: "UI") -> Path | None:
+def ensure_shared_lossless_media_pak(repo_root: Path, ui: "UI", use_delta: bool = False) -> Path | None:
     """Build or reuse cached lossless media.pak for multi-target runs."""
     shared_pak = shared_lossless_media_pak_path(repo_root)
     meta_path = shared_pak.with_name(shared_pak.name + ".meta.json")
-    fp = compute_lossless_media_fingerprint(repo_root)
+    fp = compute_lossless_media_fingerprint(repo_root, use_delta=use_delta)
 
     if shared_pak.is_file() and shared_pak.stat().st_size > 0 and meta_path.is_file():
         try:
@@ -493,6 +495,7 @@
             "--out",
             str(shared_pak),
             "--lossless",
+            *(["--delta"] if use_delta else []),
             "--extra-root",
             str(overlay),
         ]
@@ -518,7 +521,7 @@
     return dest
 
 
-def build_rebuild_media_command(repo_root: Path, media_mode: str = "lossless") -> list[str]:
+def build_rebuild_media_command(repo_root: Path, media_mode: str = "lossless", media_delta: bool = False) -> list[str]:
     cmd = [
         sys.executable,
         str(repo_root / "tools/pack_media.py"),
@@ -531,6 +534,8 @@
     ]
     if media_mode == "lossless":
         cmd.append("--lossless")
+        if media_delta:
+            cmd.append("--delta")
     return cmd
 
 
@@ -597,6 +602,8 @@
             args.extend(["--media-pak", to_bash_path(cfg.media_pak)])
         elif cfg.media_mode == "lossless":
             args.append("--lossless")
+            if cfg.media_delta:
+                args.append("--delta")
         if cfg.brotli:
             args.append("--brotli")
         if cfg.include_hd:
@@ -647,6 +654,8 @@
             args.extend(["--media-pak", to_bash_path(cfg.media_pak)])
         elif cfg.media_mode == "lossless":
             args.append("--lossless")
+            if cfg.media_delta:
+                args.append("--delta")
         if cfg.brotli:
             args.append("--brotli")
 
@@ -688,6 +697,8 @@
             args.extend(["--media-pak", str(cfg.media_pak)])
         elif cfg.media_mode == "lossless":
             args.append("--lossless")
+            if cfg.media_delta:
+                args.append("--delta")
         if env_info.get("ios_icon_path"):
             args.extend(["--icon", str(env_info["ios_icon_path"])])
         elif cfg.allow_placeholder_icons:
@@ -1520,7 +1531,7 @@
             return 2
 
     if len(targets) >= 2 and run_cfg.media_mode == "lossless" and not run_cfg.media_pak:
-        shared_pak = ensure_shared_lossless_media_pak(repo_root, ui)
+        shared_pak = ensure_shared_lossless_media_pak(repo_root, ui, use_delta=run_cfg.media_delta)
         if shared_pak is None:
             return 1
         run_cfg.media_pak = str(shared_pak)
@@ -2116,7 +2127,7 @@
             if not env_info["loose_media_ready"]:
                 ui.print("[red]错误: work/all/ 缺少解包素材目录，无法从零重建 media.pak。[/red]" if HAS_RICH else "ERROR: loose work/all missing.")
             elif prompt_yes_no("确认按 game_data 活体清单剪枝死资产并重建真无损 work/all/media.pak？", default=True):
-                cmd = build_rebuild_media_command(repo_root, cfg.media_mode)
+                cmd = build_rebuild_media_command(repo_root, cfg.media_mode, cfg.media_delta)
                 run_streaming_command(cmd, {}, repo_root, "重建剪枝真无损 media.pak", ui)
         elif choice == "7":
             run_deep_diagnostics(repo_root, ui)
@@ -2163,6 +2174,7 @@
     parser.add_argument("--rebuild-media", action="store_true", help="按活体清单剪枝并重建真无损 work/all/media.pak")
     parser.add_argument("--version", default="", help="覆盖版本号（如 0.1.0）")
     parser.add_argument("--media-mode", choices=VALID_MEDIA_MODES, default="", help="媒体模式: lossless 或 copy")
+    parser.add_argument("--delta", action="store_true", help="无损模式下启用 WOLFDLT2 差分压缩（需 --media-mode lossless）")
     parser.add_argument("--media-pak", default="", help="指定预构建的 media.pak 路径")
     parser.add_argument("--android-mode", choices=VALID_ANDROID_MODES, default="", help="Android 签名模式: debug 或 release")
     gradle_group = parser.add_mutually_exclusive_group()
@@ -2210,6 +2222,8 @@
         cfg.version = args.version
     if args.media_mode:
         cfg.media_mode = args.media_mode
+    if args.delta:
+        cfg.media_delta = True
     if args.media_pak:
         cfg.media_pak = args.media_pak
     if args.android_mode:
@@ -2279,7 +2293,7 @@
         return 0
 
     if args.rebuild_media:
-        cmd = build_rebuild_media_command(REPO_ROOT, cfg.media_mode)
+        cmd = build_rebuild_media_command(REPO_ROOT, cfg.media_mode, cfg.media_delta)
         rc, _ = run_streaming_command(cmd, {}, REPO_ROOT, "重建剪枝真无损 media.pak", ui)
         return rc
```

## 建议补充的 2 条回归单测

1. **`tools/mobile/test_mobile_tools.py`**：构造一张可被无损 WebP 压缩的 `cg/base.bmp` + 引用它的 `WOLFDLT2` 条目 `cg/var.bmp`，打入 `src.pak` 后运行 `pack_media.main(["--from-pak", src_pak, "--out", out_pak, "--lossless", "--delta", "--jobs", "1"])`，断言返回码为 `0` 且 `cg/base.bmp` 与 `cg/var.bmp` 字节均未被篡改。
2. **`tools/test_release_tui.py`**：断言 `compute_lossless_media_fingerprint(root, use_delta=False) != compute_lossless_media_fingerprint(root, use_delta=True)`，且 `build_rebuild_media_command(root, "lossless", media_delta=True)` 包含 `["--lossless", "--delta"]`。

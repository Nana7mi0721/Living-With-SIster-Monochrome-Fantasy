#!/usr/bin/env python3
"""Package LWSMF (Godot 4.7.2 .NET) as a self-contained Windows x64 release ZIP and optional Inno Setup installer."""
from __future__ import annotations

import argparse
import os
import shutil
import sys
import tempfile
import time
import zipfile
from pathlib import Path
from typing import Sequence

TOOLS_DIR = Path(__file__).resolve().parent.parent
if str(TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIR))

from release.common import (  # noqa: E402
    REPO_ROOT,
    WINDOWS_APP_NAME,
    backup_files,
    build_media_overlay,
    check_godot_export_log_fatal,
    find_inno_setup,
    make_dotnet_env,
    move_dir_with_retry,
    normalize_cli_path,
    normalize_ntfs_integrity,
    pak_contains_font,
    patch_export_preset,
    patch_project_godot_icon,
    resolve_custom_template,
    resolve_dotnet_bin,
    resolve_font_path,
    resolve_godot_bin,
    run_step,
    sha256_file,
    temp_solution,
    to_godot_path,
    validate_semver_version,
    win_four_part_version,
    write_sha256_file,
    write_text_atomic,
)


def parse_args(argv: Sequence[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        prog="python -m release.win_packager",
        description="Package LWSMF as a self-contained Windows x64 release ZIP (+ optional Inno Setup installer).",
    )
    parser.add_argument("--demo", action="store_true", help="Export only and stop before staging.")
    parser.add_argument("--lossless", action="store_true", default=None, help="Repack media.pak with lossless WebP (default).")
    parser.add_argument("--delta", action="store_true", default=None, help="Enable WOLFDLT2 delta compression (default).")
    parser.add_argument("--brotli", action="store_true", default=None, help="Compress large game_data JSONs as .json.br (default).")
    parser.add_argument("--installer", action="store_true", help="Build Windows Inno Setup LZMA2 installer.")
    parser.add_argument("--allow-placeholder", action="store_true", help="Allow placeholder icons when _publish artwork is absent.")
    parser.add_argument("--version", default="0.1.2", help="Strict SemVer package version (default: 0.1.2).")
    parser.add_argument("--template", default="", help="Custom Windows release template path (auto-detected if omitted).")
    parser.add_argument("--media-pak", default="", help="Prebuilt media.pak path (mutually exclusive with explicit --lossless).")
    return parser.parse_args(argv)


def _validate_iss_token_value(key: str, value: str) -> str:
    if any(ch in value for ch in ("\r", "\n", "\x00")):
        raise ValueError(f"invalid control character in Inno Setup field {key}")
    return value


def _escape_iss_value(value: str) -> str:
    """Escape double quotes for Inno Setup directive strings."""
    return value.replace('"', '""')


def _escape_iss_pascal(value: str) -> str:
    """Escape single quotes for Inno Setup [Code] Pascal string literals."""
    return value.replace("'", "''")


def render_iss_template(template: str, replacements: dict[str, str], *, extra_langs: str) -> str:
    """Render an Inno Setup template while escaping quotes for directives and [Code] strings."""
    validated = {k: _validate_iss_token_value(k, v) for k, v in replacements.items()}
    _validate_iss_token_value("EXTRA_LANGUAGES", extra_langs)
    marker = "\n[Code]"
    if marker in template:
        head, code = template.split(marker, 1)
        code = marker + code
    else:
        head, code = template, ""
    for key, val in validated.items():
        head = head.replace(key, _escape_iss_value(val))
        code = code.replace(key, _escape_iss_pascal(val))
    head = head.replace("\n@EXTRA_LANGUAGES@\n", f"\n{extra_langs}\n").replace("@EXTRA_LANGUAGES@", extra_langs)
    return head + code


def _create_zip_and_ledger(out_dir: Path, zip_path: Path) -> None:
    zip_path.parent.mkdir(parents=True, exist_ok=True)
    fd, tmp_name = tempfile.mkstemp(prefix=f".{zip_path.name}.", suffix=".tmp", dir=str(zip_path.parent))
    os.close(fd)
    tmp_zip = Path(tmp_name)
    try:
        with zipfile.ZipFile(tmp_zip, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as zf:
            for p in sorted(out_dir.rglob("*")):
                if p.is_file():
                    zf.write(p, f"{out_dir.name}/{p.relative_to(out_dir).as_posix()}")
        os.replace(tmp_zip, zip_path)
    finally:
        tmp_zip.unlink(missing_ok=True)

    sha_entries: list[tuple[Path, str]] = [(zip_path, zip_path.name)]
    exe = out_dir / "game/Lwsmf.exe"
    pak = out_dir / "work/all/media.pak"
    for item in (exe, pak):
        if item.is_file():
            sha_entries.append((item, f"{out_dir.name}/{item.relative_to(out_dir).as_posix()}"))
    write_sha256_file(zip_path.with_name(f"{zip_path.name}.sha256"), sha_entries)

    pck = out_dir / "game/Lwsmf.pck"
    data_dir = out_dir / "game/data_Lwsmf_windows_x86_64"
    gd_dir = out_dir / "game_data"
    wa_dir = out_dir / "work/all"
    buckets = {
        "game/Lwsmf.exe": exe.stat().st_size if exe.is_file() else 0,
        "game/Lwsmf.pck": pck.stat().st_size if pck.is_file() else 0,
        "game/data_Lwsmf_windows_x86_64": sum(p.stat().st_size for p in data_dir.rglob("*") if p.is_file()) if data_dir.is_dir() else 0,
        "game_data": sum(p.stat().st_size for p in gd_dir.rglob("*") if p.is_file()) if gd_dir.is_dir() else 0,
        "work/all/media.pak": pak.stat().st_size if pak.is_file() else 0,
        "work/all/other": sum(p.stat().st_size for p in wa_dir.rglob("*") if p.is_file() and p != pak) if wa_dir.is_dir() else 0,
    }
    total = sum(buckets.values())
    print("=== SIZE LEDGER ===", flush=True)
    for k, v in buckets.items():
        print(f"  {k:34s}: {v / 1024 / 1024:8.2f} MB", flush=True)
    print(f"  {'TOTAL UNCOMPRESSED':34s}: {total / 1024 / 1024:8.2f} MB", flush=True)
    print(f"  {'ZIP ARCHIVE':34s}: {zip_path.stat().st_size / 1024 / 1024:8.2f} MB", flush=True)


def _find_chinese_isl(iscc_path: Path, repo_root: Path) -> Path | None:
    env_isl = os.environ.get("LWSMF_INNO_CHINESE_ISL", "").strip()
    candidates: list[Path] = []
    if env_isl:
        candidates.append(normalize_cli_path(env_isl, repo_root))
    candidates.extend(
        [
            iscc_path.parent / "Languages/ChineseSimplified.isl",
            iscc_path.parent / "ChineseSimplified.isl",
            repo_root / "work/out/inno/ChineseSimplified.isl",
        ]
    )
    for cand in candidates:
        if cand.is_file():
            return cand
    return None


def _build_inno_installer(
    repo_root: Path,
    version: str,
    pkg_name: str,
    out_dir: Path,
    icon_out: Path,
    log_dir: Path,
) -> None:
    print("== building Windows Inno Setup LZMA2 installer ==", flush=True)
    iscc_path, found_isl = find_inno_setup(repo_root)
    if iscc_path is None:
        raise SystemExit("ERROR: ISCC.exe not found; install Inno Setup 6.4+ or set ISCC_BIN=/path/to/ISCC.exe")
    chinese_isl = found_isl or _find_chinese_isl(iscc_path, repo_root)
    if chinese_isl is None:
        raise SystemExit(
            "ERROR: ChineseSimplified.isl not found; place it in work/out/inno/ChineseSimplified.isl or set LWSMF_INNO_CHINESE_ISL."
        )

    installer_dir = icon_out / "installer"
    setup_icon = installer_dir / "setup_icon.ico"
    setup_welcome = installer_dir / "setup_welcome.png"
    setup_finish = installer_dir / "setup_finish.png"
    setup_small = installer_dir / "setup_small.png"
    for asset in (setup_icon, setup_welcome, setup_finish, setup_small):
        if not asset.is_file():
            print(f"ERROR: installer artwork missing: {asset}", file=sys.stderr, flush=True)
            raise SystemExit(3)

    from PIL import Image

    with Image.open(setup_welcome) as welcome_img:
        welcome_w, welcome_h = welcome_img.size
    with Image.open(setup_finish) as finish_img:
        finish_w, finish_h = finish_img.size

    setup_base = f"{pkg_name}-setup"
    isl_win = _escape_iss_value(_validate_iss_token_value("CHINESE_ISL", str(chinese_isl.resolve()).replace("/", "\\")))
    extra_langs = f'Name: "chinesesimplified"; MessagesFile: "{isl_win}"'
    tmpl = (repo_root / "tools/installer/lwsmf.iss.tmpl").read_text(encoding="utf-8")
    rendered = render_iss_template(
        tmpl,
        {
            "@APP_NAME@": WINDOWS_APP_NAME,
            "@APP_VERSION@": version,
            "@STAGE_DIR@": str(out_dir.resolve()).replace("/", "\\"),
            "@OUTPUT_DIR@": str((repo_root / "dist").resolve()).replace("/", "\\"),
            "@OUTPUT_BASE_FILENAME@": setup_base,
            "@SETUP_ICON@": str(setup_icon.resolve()).replace("/", "\\"),
            "@SETUP_WELCOME@": str(setup_welcome.resolve()).replace("/", "\\"),
            "@SETUP_FINISH@": str(setup_finish.resolve()).replace("/", "\\"),
            "@SETUP_SMALL@": str(setup_small.resolve()).replace("/", "\\"),
            "@WELCOME_POSTER_WIDTH@": str(welcome_w),
            "@WELCOME_POSTER_HEIGHT@": str(welcome_h),
            "@FINISH_POSTER_WIDTH@": str(finish_w),
            "@FINISH_POSTER_HEIGHT@": str(finish_h),
        },
        extra_langs=extra_langs,
    )
    iss_path = log_dir / f"lwsmf-{pkg_name}.iss"
    write_text_atomic(iss_path, rendered)

    try:
        if iscc_path.resolve().is_relative_to((repo_root / "work/out").resolve()):
            normalize_ntfs_integrity(iscc_path.parent)
    except ValueError:
        pass

    run_step([str(iscc_path), str(iss_path)], cwd=repo_root, timeout=900)
    setup_exe = repo_root / "dist" / f"{setup_base}.exe"
    print(f"INSTALLER_OK exe={setup_exe}", flush=True)
    if setup_exe.is_file():
        write_sha256_file(setup_exe.with_name(f"{setup_exe.name}.sha256"), [(setup_exe, setup_exe.name)])


def package_windows(args: argparse.Namespace, repo_root: Path = REPO_ROOT) -> int:
    try:
        validate_semver_version(args.version)
    except ValueError as exc:
        print(f"ERROR: {exc}", file=sys.stderr, flush=True)
        return 2

    media_pak_path = normalize_cli_path(args.media_pak, repo_root) if args.media_pak.strip() else None
    lossless = True if args.lossless is None else bool(args.lossless)
    delta = True if args.delta is None else bool(args.delta)
    brotli = True if args.brotli is None else bool(args.brotli)
    if media_pak_path is not None:
        if args.lossless is True:
            print("ERROR: --media-pak cannot be combined with --lossless", file=sys.stderr, flush=True)
            return 2
        if args.delta is True:
            print("ERROR: --delta requires --lossless", file=sys.stderr, flush=True)
            return 2
        lossless = False
        delta = False

    if delta and not lossless:
        print("ERROR: --delta requires --lossless", file=sys.stderr, flush=True)
        return 2

    allow_placeholder = bool(args.demo or args.allow_placeholder or os.environ.get("LWSMF_ALLOW_PLACEHOLDER_ICONS") == "1")

    template_path = resolve_custom_template(repo_root, "windows", args.template)
    if template_path is None:
        print(
            "ERROR: custom Windows 2D Mono template is required; use --template FILE or place it under work/out/templates/windows/",
            file=sys.stderr,
            flush=True,
        )
        return 2
    if not args.template.strip():
        print(f"== auto-detected custom Windows template: {template_path} ==", flush=True)
    if not template_path.is_file():
        print(f"ERROR: custom release template not found: {template_path}", file=sys.stderr, flush=True)
        return 2

    if media_pak_path is not None and not media_pak_path.is_file():
        print(f"ERROR: media.pak not found: {args.media_pak}", file=sys.stderr, flush=True)
        return 2

    # Toolchain preflight runs after argument validation.
    godot_bin = resolve_godot_bin(repo_root)
    if not godot_bin:
        print("ERROR: Godot 4.7.2 Mono console executable not found. Set GODOT_BIN=/path/to/Godot_console.exe", file=sys.stderr, flush=True)
        return 2
    dotnet_bin = resolve_dotnet_bin(repo_root)
    if not dotnet_bin:
        print("ERROR: dotnet executable not found. Set DOTNET_BIN=/path/to/dotnet or add it to PATH", file=sys.stderr, flush=True)
        return 2

    if not args.demo:
        for req in ("game_data", "work/all"):
            if not (repo_root / req).is_dir():
                print(f"ERROR: {req}/ not found; release package must be self-contained.", file=sys.stderr, flush=True)
                return 2
        if media_pak_path is None and not (repo_root / "work/all/media.pak").is_file():
            print("ERROR: work/all/media.pak not found.", file=sys.stderr, flush=True)
            return 2

    env = make_dotnet_env(dotnet_bin)
    pkg_name = f"LWSMF-{args.version}-windows-x64"
    out_dir = repo_root / "dist" / pkg_name
    zip_out = repo_root / "dist" / f"{pkg_name}.zip"
    (repo_root / "dist").mkdir(parents=True, exist_ok=True)
    stage_dir = Path(tempfile.mkdtemp(prefix=f".{pkg_name}.staging.", dir=str(repo_root / "dist")))
    export_dir = repo_root / "godot/build/release"
    log_dir = repo_root / "work/out"
    export_log = log_dir / "package_release_export.log"
    build_log = log_dir / "package_release_build.log"
    import_log = log_dir / "package_release_import.log"
    preset_file = repo_root / "godot/export_presets.cfg"
    project_file = repo_root / "godot/project.godot"
    log_dir.mkdir(parents=True, exist_ok=True)
    icon_out = Path(tempfile.mkdtemp(prefix="release_icons.win.", dir=str(log_dir)))
    icon_stage = repo_root / "godot/assets/boot/generated"
    icon_stage_created = not icon_stage.is_dir()
    media_overlay = Path(tempfile.mkdtemp(prefix="media_overlay.win.", dir=str(log_dir)))
    (stage_dir / "game").mkdir(parents=True, exist_ok=True)
    stage_active = True

    try:
        with temp_solution(repo_root, dotnet_bin, env=env), backup_files((preset_file, project_file)):
            print("== dotnet build (-c ExportRelease) ==", flush=True)
            run_step(
                [dotnet_bin, "build", str(repo_root / "godot/Lwsmf.csproj"), "-c", "ExportRelease", "-v:minimal"],
                cwd=repo_root,
                env=env,
                log_path=build_log,
            )
            print("== building C# core library (-c Debug) for headless import ==", flush=True)
            run_step(
                [dotnet_bin, "build", str(repo_root / "godot/Lwsmf.csproj"), "-c", "Debug", "-v:minimal"],
                cwd=repo_root,
                env=env,
                log_path=build_log,
                append_log=True,
            )

            win_version = win_four_part_version(args.version)
            print("== preparing Windows icons and installer artwork ==", flush=True)
            publish_dir = normalize_cli_path(os.environ.get("LWSMF_PUBLISH_DIR", "work/all/_publish"), repo_root)
            icon_cmd = [
                sys.executable,
                str(repo_root / "tools/sync_release_icons.py"),
                "--platform",
                "windows",
                "--source-dir",
                str(publish_dir),
                "--out-dir",
                str(icon_out),
                "--stage-res",
                str(icon_stage),
            ]
            if allow_placeholder:
                icon_cmd.append("--allow-placeholder")
            run_step(icon_cmd, cwd=repo_root, env=env)

            patch_project_godot_icon(project_file, "res://assets/boot/generated/icon_pc_taskbar.png")
            patch_export_preset(
                preset_file,
                "Windows Desktop",
                [
                    ("application/file_version", win_version),
                    ("application/product_version", win_version),
                    ("application/company_name", "Inusuku"),
                    ("application/product_name", WINDOWS_APP_NAME),
                    ("application/file_description", WINDOWS_APP_NAME),
                    ("application/copyright", "Copyright (C) 2026 Inusuku. All rights reserved."),
                    ("custom_template/release", to_godot_path(template_path)),
                ],
                repo_root=repo_root,
            )

            print("== Godot release export ==", flush=True)
            run_step(
                [
                    sys.executable,
                    str(repo_root / "tools/run_godot_headless.py"),
                    "--godot",
                    godot_bin,
                    "--dotnet",
                    dotnet_bin,
                    "--project",
                    str(repo_root / "godot"),
                    "--mode",
                    "import",
                    "--timeout",
                    "60",
                    "--log",
                    str(import_log),
                    "--quiet",
                ],
                cwd=repo_root,
                env=env,
            )

            if export_dir.exists():
                shutil.rmtree(export_dir)
            export_dir.mkdir(parents=True, exist_ok=True)
            run_step(
                [
                    sys.executable,
                    str(repo_root / "tools/run_godot_headless.py"),
                    "--godot",
                    godot_bin,
                    "--dotnet",
                    dotnet_bin,
                    "--project",
                    str(repo_root / "godot"),
                    "--mode",
                    "export",
                    "--timeout",
                    "300",
                    "--preserve-templates",
                    "--expect-file",
                    str(export_dir / "Lwsmf.exe"),
                    "--log",
                    str(export_log),
                    "--",
                    "--export-release",
                    "Windows Desktop",
                ],
                cwd=repo_root,
                env=env,
            )
            exe_out = export_dir / "Lwsmf.exe"
            if not exe_out.is_file():
                raise RuntimeError(f"export did not produce {exe_out}")
            check_godot_export_log_fatal(export_log, "Windows export")
            print(f"EXPORT_PRESET_OK preset=Windows Desktop export_path={exe_out}", flush=True)

            if args.demo:
                print("DEMO: export succeeded; stopping before staging.", flush=True)
                return 0

            print("== staging game binaries ==", flush=True)
            for item in export_dir.iterdir():
                dst = stage_dir / "game" / item.name
                if item.is_dir():
                    shutil.copytree(item, dst, dirs_exist_ok=True)
                else:
                    shutil.copy2(item, dst)
            for pdb in (stage_dir / "game").rglob("*.pdb"):
                pdb.unlink(missing_ok=True)

            print("== localizing Lwsmf.exe Windows version resource (0x0804) ==", flush=True)
            run_step([sys.executable, str(repo_root / "tools/mobile/windows_pe.py"), str(stage_dir / "game/Lwsmf.exe")], cwd=repo_root, env=env)

            print(f"== staging compact game_data (brotli={'true' if brotli else 'false'}) ==", flush=True)
            gd_dst = stage_dir / "game_data"
            gd_dst.mkdir(parents=True, exist_ok=True)
            gd_cmd = [sys.executable, str(repo_root / "tools/brotli_json.py"), "--src", str(repo_root / "game_data"), "--dst", str(gd_dst)]
            if brotli:
                gd_cmd.append("--brotli")
            run_step(gd_cmd, cwd=repo_root, env=env)

            print("== staging minimal runtime assets ==", flush=True)
            basic_dst = stage_dir / "work/all/BasicData"
            basic_dst.mkdir(parents=True, exist_ok=True)
            for proj in (repo_root / "work/all/BasicData").glob("*.project"):
                shutil.copy2(proj, basic_dst / proj.name)

            font_path = resolve_font_path(repo_root, include_retail_pairing=True)
            if font_path is not None:
                shutil.copy2(font_path, stage_dir / "work/all/Lolita.ttf")
            else:
                pak_check = media_pak_path if media_pak_path is not None else repo_root / "work/all/media.pak"
                if not pak_contains_font(pak_check) and os.environ.get("LWSMF_ALLOW_MISSING_FONT") != "1":
                    print(
                        "ERROR: Lolita.ttf not found in work/all, Data, retail_pairing, or media.pak. "
                        "Set LWSMF_FONT_PATH=/path/to/Lolita.ttf (or LWSMF_ALLOW_MISSING_FONT=1).",
                        file=sys.stderr,
                        flush=True,
                    )
                    return 3

            build_media_overlay(repo_root, media_overlay)
            if media_pak_path is not None:
                print(f"== copying prebuilt media.pak ({media_pak_path}) ==", flush=True)
                shutil.copy2(media_pak_path, stage_dir / "work/all/media.pak")
            else:
                print("== building true-lossless media.pak (delta=true) ==", flush=True)
                run_step(
                    [
                        sys.executable,
                        str(repo_root / "tools/pack_media.py"),
                        "--from-pak",
                        str(repo_root / "work/all/media.pak"),
                        "--out",
                        str(stage_dir / "work/all/media.pak"),
                        "--lossless",
                        "--delta",
                        "--extra-root",
                        str(media_overlay),
                    ],
                    cwd=repo_root,
                    env=env,
                )

            print("== pre-swap release audit ==", flush=True)
            run_step([sys.executable, str(repo_root / "tools/release_audit.py"), "--dist", str(stage_dir)], cwd=repo_root, env=env)

            print("== swapping package into dist ==", flush=True)
            backup_dir: Path | None = None
            if out_dir.exists():
                backup_dir = log_dir / f"dist-backup-{time.strftime('%Y%m%d-%H%M%S')}-{os.getpid()}"
                move_dir_with_retry(out_dir, backup_dir)
                print(f"existing dist moved to: {backup_dir}", flush=True)
            try:
                move_dir_with_retry(stage_dir, out_dir)
            except OSError:
                if backup_dir is not None and backup_dir.exists() and not out_dir.exists():
                    try:
                        move_dir_with_retry(backup_dir, out_dir)
                    except OSError as rollback_exc:
                        print(f"ERROR: failed to restore previous dist from {backup_dir}: {rollback_exc}", file=sys.stderr, flush=True)
                raise
            stage_active = False

            print("== creating zip archive & SHA256SUMS ==", flush=True)
            _create_zip_and_ledger(out_dir, zip_out)

            if args.installer:
                _build_inno_installer(repo_root, args.version, pkg_name, out_dir, icon_out, log_dir)

            print("== normalizing NTFS integrity level ==", flush=True)
            normalize_ntfs_integrity(repo_root / "dist")
            print(f"RELEASE_PACKAGE_OK dist={out_dir} zip={zip_out}", flush=True)
            return 0
    except (RuntimeError, OSError) as exc:
        print(f"ERROR: {exc}", file=sys.stderr, flush=True)
        return 1
    finally:
        if stage_active and stage_dir.exists():
            shutil.rmtree(stage_dir, ignore_errors=True)
        if icon_stage_created and icon_stage.exists():
            shutil.rmtree(icon_stage, ignore_errors=True)
        shutil.rmtree(icon_out, ignore_errors=True)
        shutil.rmtree(media_overlay, ignore_errors=True)


def main(argv: Sequence[str] | None = None) -> int:
    return package_windows(parse_args(argv), REPO_ROOT)


if __name__ == "__main__":
    raise SystemExit(main())

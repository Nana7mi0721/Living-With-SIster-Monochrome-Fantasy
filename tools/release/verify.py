"""Unified post-build verification helpers for Windows, Android, and iOS artifacts."""
from __future__ import annotations

import io
import os
import plistlib
import re
import shutil
import subprocess
import sys
import time
import zipfile
from pathlib import Path
from typing import Any, Callable

TOOLS_DIR = Path(__file__).resolve().parent.parent
MOBILE_DIR = TOOLS_DIR / "mobile"
for _p in (str(TOOLS_DIR), str(MOBILE_DIR)):
    if _p not in sys.path:
        sys.path.insert(0, _p)

import brotli_json  # noqa: E402
import env_check  # noqa: E402
import generate_release_checksums  # noqa: E402
import ios_inject_data  # noqa: E402
from release.common import sha256_file, write_text_atomic  # noqa: E402


def fmt_mb(num_bytes: int) -> str:
    return f"{num_bytes / (1024 * 1024):.2f} MiB"


def _find_android_build_tool(tool_name: str) -> str | None:
    sdk = env_check.find_android_sdk()
    exe_name = f"{tool_name}.exe" if os.name == "nt" else tool_name
    if sdk:
        build_tools = Path(sdk) / "build-tools"
        if build_tools.is_dir():
            candidates = [p / exe_name for p in build_tools.iterdir() if (p / exe_name).is_file()]
            candidates.sort(
                key=lambda p: tuple(int(part) if part.isdigit() else 0 for part in re.split(r"[.-]", p.parent.name)),
                reverse=True,
            )
            if candidates:
                return str(candidates[0])
    return shutil.which(tool_name)


def _find_aapt2() -> str | None:
    return _find_android_build_tool("aapt2")


def _find_zipalign() -> str | None:
    return _find_android_build_tool("zipalign")


def _resolve_android_mipmap_paths(apk_path: Path) -> dict[str, str]:
    aapt2 = _find_aapt2()
    if not aapt2:
        return {}
    try:
        proc = subprocess.run(
            [aapt2, "dump", "resources", str(apk_path)],
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=60,
            check=False,
        )
    except (OSError, subprocess.SubprocessError):
        return {}
    if proc.returncode != 0:
        return {}

    wanted = {"mipmap/icon_foreground", "mipmap/icon_background"}
    current = ""
    resolved: dict[str, str] = {}
    defaults: dict[str, str] = {}
    for line in proc.stdout.splitlines():
        match = re.match(r"\s*resource\s+0x[0-9a-fA-F]+\s+(\S+)", line)
        if match:
            current = match.group(1)
            continue
        if current not in wanted:
            continue
        file_match = re.search(r"\b(res/\S+)", line)
        if not file_match:
            continue
        if "(xxxhdpi)" in line:
            resolved[current] = file_match.group(1)
        elif re.match(r"\s*\(\)\s+\(file\)", line):
            defaults[current] = file_match.group(1)
    for resource in wanted:
        if resource not in resolved and resource in defaults:
            resolved[resource] = defaults[resource]
    return resolved


_ANDROID_ENGINE = "lib/arm64-v8a/libgodot_android.so"
_PHYSICS_3D = (b"GodotPhysicsServer3D", b"JoltPhysicsServer3D")
_UNPRUNED_RENDERERS = (
    b"SwappyVk_queuePresent",
    b"RenderingDeviceDriverVulkan",
    b"vkQueuePresentKHR",
    b"OpenXRInterface",
    b"RenderForwardClustered",
    b"RenderForwardMobile",
    b"RendererSceneRenderRD",
)


def _android_engine_issue(apk_path: Path) -> str | None:
    try:
        with zipfile.ZipFile(apk_path) as apk:
            if apk.namelist().count(_ANDROID_ENGINE) != 1:
                return f"Expected exactly one {_ANDROID_ENGINE}"
            with apk.open(_ANDROID_ENGINE) as engine:
                header = engine.read(20)
                if (
                    len(header) != 20
                    or header[:4] != b"\x7fELF"
                    or header[4:6] not in (b"\x02\x01", b"\x00\x00")
                    or header[16:18] not in (b"\x03\x00", b"\x00\x00")
                    or header[18:20] != b"\xb7\x00"
                ):
                    return "Android libgodot_android.so not ELF EM_AARCH64"
                # Older custom GLES3 builds still include both 3D physics servers.
                has_gles3 = has_physics_3d = False
                overlap = max(map(len, _UNPRUNED_RENDERERS + _PHYSICS_3D)) - 1
                tail = header
                for chunk in iter(lambda: engine.read(1 << 20), b""):
                    block = tail + chunk
                    for marker in _UNPRUNED_RENDERERS:
                        if marker in block:
                            return f"Android template contains {marker.decode('ascii')}"
                    has_gles3 = has_gles3 or b"GLES3" in block
                    if not has_gles3 and not has_physics_3d:
                        has_physics_3d = any(marker in block for marker in _PHYSICS_3D)
                    tail = block[-overlap:]
                if has_physics_3d and not has_gles3:
                    return "Android template contains 3D physics without GLES3"
    except (OSError, RuntimeError, zipfile.BadZipFile) as exc:
        return f"Cannot verify Android engine ({type(exc).__name__})"
    return None


def verify_android_apk_icons(apk_path: Path) -> tuple[list[str], dict[str, Any]]:
    """Verify Android adaptive icon bounds/background and inspect template/Brotli metadata."""
    issues: list[str] = []
    meta: dict[str, Any] = {
        "libgodot_bytes": 0,
        "brotli_json": False,
        "fg_bbox": None,
        "bg_hex": "",
    }
    if not apk_path.is_file():
        return [f"APK not found: {apk_path}"], meta

    with zipfile.ZipFile(apk_path, "r") as zf:
        names = set(zf.namelist())
        if _ANDROID_ENGINE in names:
            meta["libgodot_bytes"] = zf.getinfo(_ANDROID_ENGINE).file_size
        meta["brotli_json"] = any(n.endswith(".json.br.blob") for n in names)

        fg_name = next(
            (
                cand
                for cand in (
                    "res/mipmap-xxxhdpi-v4/icon_foreground.webp",
                    "res/mipmap-xxxhdpi-v4/icon_foreground.png",
                )
                if cand in names
            ),
            None,
        )
        bg_name = next(
            (
                cand
                for cand in (
                    "res/mipmap-xxxhdpi-v4/icon_background.webp",
                    "res/mipmap-xxxhdpi-v4/icon_background.png",
                )
                if cand in names
            ),
            None,
        )
        if fg_name is None or bg_name is None:
            resolved = _resolve_android_mipmap_paths(apk_path)
            if fg_name is None and resolved.get("mipmap/icon_foreground") in names:
                fg_name = resolved["mipmap/icon_foreground"]
            if bg_name is None and resolved.get("mipmap/icon_background") in names:
                bg_name = resolved["mipmap/icon_background"]
        if fg_name is None or bg_name is None:
            issues.append(
                "missing xxxhdpi adaptive icon resources in APK "
                "(mipmap/icon_foreground and mipmap/icon_background)"
            )
            return issues, meta

        try:
            from PIL import Image
        except ImportError:
            issues.append("Pillow unavailable; skipped Android adaptive icon pixel check")
            return issues, meta

        with Image.open(io.BytesIO(zf.read(fg_name))) as fg:
            bbox = fg.convert("RGBA").getchannel("A").getbbox()
            meta["fg_bbox"] = bbox
            if bbox is None:
                issues.append(f"Android {Path(fg_name).name} is fully transparent")
            elif bbox[0] > 72 or bbox[1] > 72 or bbox[2] < 360 or bbox[3] < 360:
                issues.append(f"Android icon_foreground opaque bbox {bbox} does not cover safe visible zone")

        with Image.open(io.BytesIO(zf.read(bg_name))) as bg:
            r, g, b = bg.convert("RGB").getpixel((0, 0))
            meta["bg_hex"] = f"#{r:02X}{g:02X}{b:02X}"
            if min(r, g, b) < 220:
                issues.append(f"Android icon_background too dark: {meta['bg_hex']} (< 220)")

    return issues, meta


def verify_ios_ipa_icons(ipa_path: Path) -> tuple[list[str], dict[str, Any]]:
    """Verify injected loose AppIcon PNGs and Info.plist CFBundleIcons inside an iOS IPA."""
    issues: list[str] = ios_inject_data.validate_custom_engine_ipa(ipa_path)
    meta: dict[str, Any] = {
        "app_prefix": "",
        "icon_count": 0,
        "has_icon_name": False,
        "brotli_json": False,
    }
    if not ipa_path.is_file():
        return [f"IPA not found: {ipa_path}"], meta

    with zipfile.ZipFile(ipa_path, "r") as zf:
        names = zf.namelist()
        apps = sorted(
            {
                n.split("/")[1]
                for n in names
                if n.startswith("Payload/") and len(n.split("/")) >= 2 and n.split("/")[1].endswith(".app")
            }
        )
        if not apps:
            return ["IPA missing Payload/*.app bundle"], meta
        app_prefix = f"Payload/{apps[0]}"
        meta["app_prefix"] = app_prefix
        meta["brotli_json"] = f"{app_prefix}/game_data/programs.json.br" in names
        issue = brotli_json.program_binary_archive_issue(zf, f"{app_prefix}/game_data")
        if issue:
            issues.append(issue)

        plist_arc = f"{app_prefix}/Info.plist"
        if plist_arc not in names:
            issues.append(f"IPA missing {plist_arc}")
        else:
            plist_data = plistlib.loads(zf.read(plist_arc))
            for key, req_base in (("CFBundleIcons", "AppIcon60x60"), ("CFBundleIcons~ipad", "AppIcon76x76")):
                primary = (plist_data.get(key) or {}).get("CFBundlePrimaryIcon") or {}
                if "CFBundleIconName" in primary:
                    meta["has_icon_name"] = True
                    issues.append(f"Info.plist {key} still sets CFBundleIconName (iOS would load placeholder from Assets.car)")
                if req_base not in (primary.get("CFBundleIconFiles") or []):
                    issues.append(f"Info.plist {key}.CFBundleIconFiles missing {req_base}")

        required_icons = {
            "AppIcon60x60@2x.png": (120, 120),
            "AppIcon60x60@3x.png": (180, 180),
            "AppIcon76x76@2x~ipad.png": (152, 152),
            "AppIcon1024x1024.png": (1024, 1024),
        }
        icon_entries = [n for n in names if n.startswith(f"{app_prefix}/AppIcon") and n.lower().endswith(".png")]
        meta["icon_count"] = len(icon_entries)
        try:
            from PIL import Image
        except ImportError:
            Image = None  # type: ignore[assignment]
        for fname, exp_size in required_icons.items():
            arc = f"{app_prefix}/{fname}"
            if arc not in names:
                issues.append(f"IPA missing formal icon PNG: {fname}")
                continue
            if Image is not None:
                with Image.open(io.BytesIO(zf.read(arc))) as im:
                    if im.size != exp_size:
                        issues.append(f"iOS icon {fname} size {im.size} != {exp_size}")
                    if im.mode != "RGB":
                        issues.append(f"iOS icon {fname} mode {im.mode} != RGB (Apple forbids alpha)")
    return issues, meta


def verify_sha256_manifest(manifest_path: Path, base_dir: Path) -> list[str]:
    """Verify every `<sha256>  <relpath>` line in a .sha256 or SHA256SUMS.txt file."""
    if not manifest_path.is_file():
        return [f"missing hash manifest: {manifest_path}"]
    return generate_release_checksums.verify_checksums(manifest_path, base_dir)


def windows_dist_paths(repo_root: Path, version: str) -> tuple[Path, Path]:
    pkg_name = f"LWSMF-{version}-windows-x64"
    dist_root = repo_root / "dist"
    return dist_root / pkg_name, dist_root / f"{pkg_name}-setup.exe"


def run_windows_setup_smoke(
    setup_exe: Path,
    expected_pak: Path,
    repo_root: Path,
    ui: Any,
    run_cmd: Callable[..., tuple[int, list[str]]],
    *,
    has_rich: bool = False,
) -> int:
    """Silently install Setup into a temporary directory under work/out, verify files, and uninstall."""
    if os.name != "nt":
        ui.print("Windows Setup 静默烟测仅适用于 Windows。")
        return 0
    smoke_dir = repo_root / "work/out/setup_smoke_verify"
    if smoke_dir.exists():
        shutil.rmtree(smoke_dir, ignore_errors=True)
    smoke_dir.parent.mkdir(parents=True, exist_ok=True)
    try:
        rc, _ = run_cmd(
            [
                str(setup_exe),
                "/VERYSILENT",
                "/SUPPRESSMSGBOXES",
                "/NORESTART",
                "/CURRENTUSER",
                f"/DIR={smoke_dir}",
            ],
            {},
            repo_root,
            "Windows Setup 静默安装烟测",
            ui,
        )
        if rc != 0:
            return rc

        required = [
            smoke_dir / "game/Lwsmf.exe",
            smoke_dir / "game_data/manifest.json",
            smoke_dir / "work/all/media.pak",
        ]
        missing = [str(p.relative_to(smoke_dir)) for p in required if not p.is_file() or p.stat().st_size <= 0]
        if missing:
            ui.print(f"[bold red]✗ Setup 烟测缺失文件: {', '.join(missing)}[/bold red]" if has_rich else f"FAIL missing: {missing}")
            return 1

        if expected_pak.is_file():
            got_sha = sha256_file(smoke_dir / "work/all/media.pak")
            exp_sha = sha256_file(expected_pak)
            if got_sha != exp_sha:
                ui.print(
                    f"[bold red]✗ Setup 落盘 media.pak SHA-256 不一致: {got_sha} != {exp_sha}[/bold red]"
                    if has_rich
                    else "FAIL media.pak sha mismatch"
                )
                return 1
            ui.print(
                f"[green]✓ Setup 静默安装校验通过，media.pak SHA-256 一致 ({got_sha[:16]}...)[/green]"
                if has_rich
                else f"OK setup install media.pak={got_sha}"
            )

        unins = smoke_dir / "unins000.exe"
        if unins.is_file():
            rc_un, _ = run_cmd(
                [str(unins), "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART"],
                {},
                repo_root,
                "Windows Setup 静默卸载烟测",
                ui,
            )
            if rc_un != 0:
                return rc_un
        return 0
    finally:
        if smoke_dir.exists():
            shutil.rmtree(smoke_dir, ignore_errors=True)


def verify_dist_artifacts(
    repo_root: Path,
    version: str,
    ui: Any,
    run_cmd: Callable[..., tuple[int, list[str]]],
    *,
    smoke_setup: bool = False,
    has_rich: bool = False,
) -> int:
    """Run unified post-build verification across existing dist/ artifacts and write summary."""
    rc_all = 0
    checked_any = False
    summary_lines: list[str] = [
        f"LWSMF Release Verification Summary (version={version})",
        f"timestamp={time.strftime('%Y-%m-%d %H:%M:%S')}",
        "media_mode=lossless delta=True brotli=True",
        "",
    ]

    win_dir, win_setup = windows_dist_paths(repo_root, version)
    win_zip = win_dir.with_name(f"{win_dir.name}.zip")
    if win_dir.is_dir() or win_zip.is_file() or win_setup.is_file():
        checked_any = True
        win_ok = True
        if win_dir.is_dir():
            rc1, _ = run_cmd(
                [sys.executable, str(repo_root / "tools/release_audit.py"), "--dist", str(win_dir)],
                {},
                repo_root,
                "Windows 发布包审计 (release_audit --dist)",
                ui,
            )
            if rc1 != 0:
                rc_all = 1
                win_ok = False
            win_exe = win_dir / "game/Lwsmf.exe"
            if win_exe.is_file():
                rc2, _ = run_cmd(
                    [sys.executable, str(repo_root / "tools/mobile/windows_pe.py"), "--check", str(win_exe)],
                    {},
                    repo_root,
                    "Windows PE 版本语言与校验和验真 (windows_pe --check)",
                    ui,
                )
                if rc2 != 0:
                    rc_all = 1
                    win_ok = False
                tpl_tag = "定制 2D Mono 模板" if win_exe.stat().st_size < 70 * 1024 * 1024 else "官方 Mono 模板"
                ui.print(f"  Windows Lwsmf.exe: {fmt_mb(win_exe.stat().st_size)} ({tpl_tag})")
                summary_lines.append(f"[windows.exe] path={win_exe} bytes={win_exe.stat().st_size} template={tpl_tag}")
                if tpl_tag != "定制 2D Mono 模板":
                    rc_all = 1
                    win_ok = False
        if win_zip.is_file():
            with zipfile.ZipFile(win_zip, "r") as zf:
                bad_zip = zf.testzip()
                issue = brotli_json.program_binary_archive_issue(zf, f"{win_dir.name}/game_data")
            if issue:
                rc_all = 1
                win_ok = False
                ui.print(f"FAIL Windows ZIP: {issue}")
            if bad_zip is not None:
                rc_all = 1
                win_ok = False
                ui.print(f"[bold red]✗ Windows ZIP CRC 校验失败: {bad_zip}[/bold red]" if has_rich else f"FAIL ZIP CRC: {bad_zip}")
            else:
                ui.print(f"[green]✓ Windows ZIP CRC 校验通过: {win_zip.name}[/green]" if has_rich else f"OK ZIP CRC: {win_zip.name}")
            zip_sha_file = win_zip.with_name(f"{win_zip.name}.sha256")
            if zip_sha_file.is_file():
                hash_issues = verify_sha256_manifest(zip_sha_file, win_zip.parent)
                if hash_issues:
                    rc_all = 1
                    win_ok = False
                    for issue in hash_issues:
                        ui.print(f"[bold red]✗ {issue}[/bold red]" if has_rich else f"FAIL: {issue}")
                else:
                    ui.print(
                        f"[green]✓ Windows ZIP SHA-256 清单核验通过 ({zip_sha_file.name})[/green]"
                        if has_rich
                        else f"OK: {zip_sha_file.name}"
                    )
            summary_lines.append(f"[windows.zip] path={win_zip} bytes={win_zip.stat().st_size} sha256={sha256_file(win_zip)}")
        if win_setup.is_file():
            setup_sha_file = win_setup.with_name(f"{win_setup.name}.sha256")
            if setup_sha_file.is_file():
                hash_issues = verify_sha256_manifest(setup_sha_file, win_setup.parent)
                if hash_issues:
                    rc_all = 1
                    win_ok = False
                    for issue in hash_issues:
                        ui.print(f"[bold red]✗ {issue}[/bold red]" if has_rich else f"FAIL: {issue}")
                else:
                    ui.print(
                        f"[green]✓ Windows Setup SHA-256 清单核验通过 ({setup_sha_file.name})[/green]"
                        if has_rich
                        else f"OK: {setup_sha_file.name}"
                    )
            summary_lines.append(f"[windows.setup] path={win_setup} bytes={win_setup.stat().st_size} sha256={sha256_file(win_setup)}")
        if smoke_setup and win_setup.is_file():
            rc_s = run_windows_setup_smoke(win_setup, win_dir / "work/all/media.pak", repo_root, ui, run_cmd, has_rich=has_rich)
            if rc_s != 0:
                rc_all = 1
                win_ok = False
        summary_lines.append(f"[windows.status] {'PASS' if win_ok else 'FAIL'}")

    apk_path = repo_root / "dist/android" / version / f"LWSMF-{version}-android-arm64.apk"
    if apk_path.is_file():
        checked_any = True
        and_ok = True
        rc3, _ = run_cmd(
            [sys.executable, str(repo_root / "tools/mobile/android_data.py"), "verify-apk", str(apk_path)],
            {},
            repo_root,
            "Android APK 结构验真 (verify-apk)",
            ui,
        )
        if rc3 != 0:
            rc_all = 1
            and_ok = False
        zipalign = _find_zipalign()
        if zipalign:
            rc_align, _ = run_cmd(
                [zipalign, "-c", "-P", "16", "4", str(apk_path)],
                {},
                repo_root,
                "Android APK 16KB 页对齐验真 (zipalign -c -P 16 4)",
                ui,
            )
            if rc_align != 0:
                rc_all = 1
                and_ok = False
        else:
            ui.print(
                "[yellow]⊘ 跳过 Android 16KB 页对齐验真：未找到 zipalign[/yellow]"
                if has_rich
                else "SKIP: Android 16KB alignment check (zipalign not found)"
            )
        icon_issues, meta = verify_android_apk_icons(apk_path)
        engine_issue = _android_engine_issue(apk_path)
        so_tag = "模板验真失败" if engine_issue else "定制 2D Mono 模板"
        ui.print(
            f"  Android APK 详情: libgodot_android.so={fmt_mb(meta['libgodot_bytes'])} ({so_tag}) | "
            f"Brotli={'开启' if meta['brotli_json'] else '未开启'} | "
            f"图标前景={meta['fg_bbox']} 背景={meta['bg_hex']}"
        )
        if engine_issue:
            rc_all = 1
            and_ok = False
            ui.print(f"[bold red]✗ {engine_issue}[/bold red]" if has_rich else f"FAIL: {engine_issue}")
        if icon_issues:
            rc_all = 1
            and_ok = False
            for issue in icon_issues:
                ui.print(f"[bold red]✗ Android 图标验真失败: {issue}[/bold red]" if has_rich else f"FAIL: {issue}")
        else:
            ui.print("[bold green]✓ Android 自适应图标验真通过（无启动器黑边）[/bold green]" if has_rich else "OK: Android adaptive icon verified")
        and_sums = apk_path.parent / "SHA256SUMS.txt"
        if and_sums.is_file():
            hash_issues = verify_sha256_manifest(and_sums, apk_path.parent)
            if hash_issues:
                rc_all = 1
                and_ok = False
                for issue in hash_issues:
                    ui.print(f"[bold red]✗ {issue}[/bold red]" if has_rich else f"FAIL: {issue}")
            else:
                ui.print("[green]✓ Android SHA256SUMS.txt 核验通过[/green]" if has_rich else "OK: Android SHA256SUMS.txt")
        summary_lines.append(
            f"[android.apk] path={apk_path} bytes={apk_path.stat().st_size} "
            f"sha256={sha256_file(apk_path)} status={'PASS' if and_ok else 'FAIL'}"
        )

    ios_ipa = repo_root / "dist/ios" / version / f"LWSMF-{version}-ios-arm64-full.ipa"
    if ios_ipa.is_file():
        checked_any = True
        ios_ok = True
        with zipfile.ZipFile(ios_ipa, "r") as zf:
            bad = zf.testzip()
            names = zf.namelist()
            pak_matches = [n for n in names if n.startswith("Payload/") and n.count("/") == 4 and n.split("/")[1].endswith(".app") and n.endswith("/work/all/media.pak")]
            has_pak = len(pak_matches) == 1 and zf.getinfo(pak_matches[0]).compress_type == zipfile.ZIP_STORED
        ios_icon_issues, ios_meta = verify_ios_ipa_icons(ios_ipa)
        if bad is not None or not has_pak:
            rc_all = 1
            ios_ok = False
            ui.print(f"[bold red]✗ iOS IPA 校验失败: bad={bad} has_pak={has_pak}[/bold red]" if has_rich else f"FAIL iOS IPA: bad={bad}")
        else:
            ui.print(
                f"  iOS IPA 详情: {fmt_mb(ios_ipa.stat().st_size)} | "
                f"Brotli={'开启' if ios_meta['brotli_json'] else '未开启'} | "
                f"正式 AppIcon PNG={ios_meta['icon_count']} 个"
            )
            if ios_icon_issues:
                rc_all = 1
                ios_ok = False
                for issue in ios_icon_issues:
                    ui.print(f"[bold red]✗ iOS IPA 验真失败: {issue}[/bold red]" if has_rich else f"FAIL iOS IPA: {issue}")
            else:
                ui.print("[bold green]✓ iOS IPA ZIP CRC、媒体包与正式 AppIcon 验真通过[/bold green]" if has_rich else "OK: iOS IPA verified")
        ios_sums = ios_ipa.parent / "SHA256SUMS.txt"
        if ios_sums.is_file():
            hash_issues = verify_sha256_manifest(ios_sums, ios_ipa.parent)
            if hash_issues:
                rc_all = 1
                ios_ok = False
                for issue in hash_issues:
                    ui.print(f"[bold red]✗ {issue}[/bold red]" if has_rich else f"FAIL: {issue}")
            else:
                ui.print("[green]✓ iOS SHA256SUMS.txt 核验通过[/green]" if has_rich else "OK: iOS SHA256SUMS.txt")
        summary_lines.append(
            f"[ios.ipa] path={ios_ipa} bytes={ios_ipa.stat().st_size} "
            f"sha256={sha256_file(ios_ipa)} status={'PASS' if ios_ok else 'FAIL'}"
        )

    if not checked_any:
        ui.print("[yellow]未在 dist/ 中找到当前版本号的导出产物。[/yellow]" if has_rich else "No dist artifacts found for current version.")
        return rc_all

    summary_lines.extend(["", f"OVERALL={'PASS' if rc_all == 0 else 'FAIL'}"])
    summary_path = repo_root / "dist" / f"RELEASE_SUMMARY_{version}.txt"
    write_text_atomic(summary_path, "\n".join(summary_lines) + "\n")
    ui.print(
        f"[cyan]已生成发包验真摘要: {summary_path}[/cyan]"
        if has_rich
        else f"Wrote release summary: {summary_path}"
    )
    return rc_all

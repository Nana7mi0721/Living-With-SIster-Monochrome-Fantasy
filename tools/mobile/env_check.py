#!/usr/bin/env python3
"""Preflight environment checker for LWSMF Android and iOS packaging.

Usage:
  python tools/mobile/env_check.py --target all
  python tools/mobile/env_check.py --target android --setup-debug-keystore
  python tools/mobile/env_check.py --target android --strict
"""
from __future__ import annotations

import argparse
import os
import platform
import re
import shutil
import subprocess
import sys
from pathlib import Path

TOOLS_DIR = Path(__file__).resolve().parents[1]
if str(TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIR))

import toolchain_env  # noqa: E402
from mobile import android_data  # noqa: E402

REQUIRED_MONO_TEMPLATES = toolchain_env.REQUIRED_MONO_TEMPLATES
REQUIRED_GAME_DATA = ("manifest.json", "programs.json", "database.json", "map_tiles.json")
REQUIRED_PROJECTS = ("CDataBase.project", "DataBase.project", "SysDatabase.project")


def find_repo_root() -> Path:
    return Path(__file__).resolve().parents[2]


def android_game_data_ready(repo_root: Path) -> bool:
    try:
        android_data.game_data_sources(repo_root / "game_data")
    except (OSError, ValueError):
        return False
    return True


def find_godot_bin() -> str | None:
    return toolchain_env.find_godot_bin(find_repo_root())


def find_dotnet_bin() -> str | None:
    return toolchain_env.find_dotnet_bin(find_repo_root())


def godot_templates_dir(repo_root: Path | None = None) -> Path | None:
    return toolchain_env.godot_templates_dir(find_repo_root() if repo_root is None else repo_root)


def dotnet_workloads(dotnet_bin: str | None) -> tuple[set[str], str]:
    if not dotnet_bin:
        return set(), "dotnet not found"
    env = toolchain_env.dotnet_subprocess_env(dotnet_bin)
    try:
        proc = subprocess.run(
            [dotnet_bin, "workload", "list"],
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=15,
            env=env,
            check=False,
        )
    except Exception as exc:  # noqa: BLE001
        return set(), str(exc)
    if proc.returncode != 0:
        err = (proc.stderr or proc.stdout or "").strip()
        return set(), err or f"dotnet workload list exited with {proc.returncode}"
    out = proc.stdout + "\n" + proc.stderr
    found: set[str] = set()
    for line in out.splitlines():
        token = line.strip().split(" ")[0].lower() if line.strip() else ""
        if token in ("android", "ios", "maccatalyst", "maui-android", "maui-ios"):
            found.add(token)
    return found, ""


def dotnet_sdk_versions(dotnet_bin: str | None) -> tuple[list[str], str]:
    return toolchain_env.dotnet_sdk_versions(dotnet_bin, runner=subprocess.run)


def godot_editor_settings_files() -> list[Path]:
    system = platform.system()
    roots: list[Path] = []
    if system == "Windows":
        appdata = os.environ.get("APPDATA", "").strip()
        if appdata:
            roots.append(Path(appdata) / "Godot")
        roots.append(Path.home() / "AppData/Roaming/Godot")
    elif system == "Darwin":
        roots.append(Path.home() / "Library/Application Support/Godot")
    else:
        xdg_config = os.environ.get("XDG_CONFIG_HOME", str(Path.home() / ".config"))
        roots.append(Path(xdg_config) / "godot")
    files: dict[Path, None] = {}
    for root in roots:
        if root.is_dir():
            for path in root.glob("editor_settings-*.tres"):
                files[path.resolve()] = None
    return sorted(files, key=lambda path: path.stat().st_mtime, reverse=True)


def godot_editor_setting(key: str) -> str | None:
    prefix = key + " = "
    for path in godot_editor_settings_files():
        try:
            lines = path.read_text(encoding="utf-8", errors="replace").splitlines()
        except OSError:
            continue
        for line in lines:
            stripped = line.strip()
            if stripped.startswith(prefix):
                return stripped[len(prefix):].strip().strip('"')
    return None


def is_valid_android_sdk(sdk_dir: Path) -> bool:
    if not sdk_dir.is_dir():
        return False
    if not (sdk_dir / "platform-tools").is_dir():
        return False
    build_tools = sdk_dir / "build-tools"
    if not build_tools.is_dir():
        return False
    return any(p.is_dir() for p in build_tools.iterdir())


def find_android_sdk(repo_root: Path | None = None) -> str | None:
    candidates: list[Path] = []
    root = find_repo_root() if repo_root is None else repo_root
    local_env = toolchain_env.parse_local_env_sh(root)
    for var in ("ANDROID_HOME", "ANDROID_SDK_ROOT"):
        for raw in (os.environ.get(var, "").strip(), local_env.get(var, "").strip()):
            val = toolchain_env.msys_to_native_path(raw)
            if val:
                candidates.append(Path(val))
    candidates.extend([
        Path.home() / "AppData/Local/Android/Sdk",
        Path.home() / "Library/Android/sdk",
        Path.home() / "Android/Sdk",
    ])
    configured = toolchain_env.msys_to_native_path((godot_editor_setting("export/android/android_sdk_path") or "").strip())
    if configured:
        candidates.append(Path(configured))
    for cand in candidates:
        if is_valid_android_sdk(cand):
            return str(cand)
    return None


def _jdk_scan_roots() -> list[Path]:
    scan_roots: list[Path] = []
    if os.name == "nt":
        pf_roots: list[str] = []
        for pf_env in ("ProgramFiles", "ProgramW6432"):
            pf = os.environ.get(pf_env, "").strip()
            if pf and pf not in pf_roots:
                pf_roots.append(pf)
        if not pf_roots:
            pf_roots.append("C:/Program Files")
        for pf in pf_roots:
            for vendor in ("Java", "Eclipse Adoptium", "Microsoft", "Zulu", "Amazon Corretto"):
                scan_roots.append(Path(pf) / vendor)
        for pf in pf_roots:
            scan_roots.append(Path(pf) / "Android/Android Studio/jbr")
        local_appdata = os.environ.get("LOCALAPPDATA", "").strip()
        if local_appdata:
            scan_roots.append(Path(local_appdata) / "Programs/Android Studio/jbr")
    else:
        scan_roots.extend((Path("/usr/lib/jvm"), Path("/Library/Java/JavaVirtualMachines")))
    return scan_roots


def jdk_home_candidates(repo_root: Path | None = None) -> list[Path]:
    root = find_repo_root() if repo_root is None else repo_root
    local_env = toolchain_env.parse_local_env_sh(root)
    candidates: list[Path] = []
    for env_name in ("GRADLE_JAVA_HOME", "JAVA_HOME"):
        for raw in (os.environ.get(env_name, "").strip(), local_env.get(env_name, "").strip()):
            if raw:
                candidates.append(Path(toolchain_env.msys_to_native_path(raw)))
    configured = (godot_editor_setting("export/android/java_sdk_path") or "").strip()
    if configured:
        candidates.append(Path(toolchain_env.msys_to_native_path(configured)))

    for scan_root in _jdk_scan_roots():
        if not scan_root.is_dir():
            continue
        try:
            children = sorted(scan_root.iterdir(), reverse=True)
        except OSError:
            continue
        if (scan_root / "bin").is_dir():
            candidates.append(scan_root)
        for child in children:
            candidates.append(child / "Contents/Home" if (child / "Contents/Home").is_dir() else child)
    return candidates


def find_jdk_tool(name: str, repo_root: Path | None = None) -> str | None:
    root = find_repo_root() if repo_root is None else repo_root
    ext = ".exe" if os.name == "nt" else ""
    for java_home in jdk_home_candidates(root):
        cand = java_home / "bin" / (name + ext)
        if cand.is_file():
            return str(cand)
    for suffix in (name + ext,):
        found = shutil.which(suffix)
        if found:
            return found
    return None


def parse_export_presets(cfg_path: Path) -> dict[str, dict[str, str]]:
    """Parse godot/export_presets.cfg sections keyed by preset name."""
    if not cfg_path.is_file():
        return {}
    sections: dict[str, dict[str, str]] = {}
    current = ""
    raw_sections: dict[str, dict[str, str]] = {}
    for line in cfg_path.read_text(encoding="utf-8").splitlines():
        stripped = line.strip()
        if stripped.startswith("[") and stripped.endswith("]"):
            current = stripped[1:-1]
            raw_sections.setdefault(current, {})
            continue
        if current and "=" in stripped and not stripped.startswith(";"):
            k, v = stripped.split("=", 1)
            raw_sections[current][k.strip()] = v.strip().strip('"')
    for header, kv in raw_sections.items():
        if header.startswith("preset.") and not header.endswith(".options"):
            name = kv.get("name", header)
            opts = raw_sections.get(f"{header}.options", {})
            merged = dict(kv)
            merged.update(opts)
            sections[name] = merged
    return sections


def setup_debug_keystore(repo_root: Path) -> tuple[bool, str]:
    ks_path = repo_root / "work/out/android/debug.keystore"
    if ks_path.is_file() and ks_path.stat().st_size > 0:
        return True, f"already present: {ks_path}"
    keytool = find_jdk_tool("keytool", repo_root)
    if not keytool:
        return False, "keytool not found (install JDK 17+ / Android Studio JDK)"
    ks_path.parent.mkdir(parents=True, exist_ok=True)
    env = dict(os.environ)
    env["LWSMF_DEBUG_KS_PASS"] = "android"
    proc = subprocess.run(
        [
            keytool,
            "-genkeypair",
            "-v",
            "-keystore",
            str(ks_path),
            "-storepass:env",
            "LWSMF_DEBUG_KS_PASS",
            "-alias",
            "androiddebugkey",
            "-keypass:env",
            "LWSMF_DEBUG_KS_PASS",
            "-keyalg",
            "RSA",
            "-keysize",
            "2048",
            "-validity",
            "10000",
            "-dname",
            "CN=Android Debug,O=Android,C=US",
        ],
        env=env,
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
        check=False,
    )
    if proc.returncode != 0 or not ks_path.is_file():
        return False, f"keytool failed: {(proc.stderr or proc.stdout).strip()}"
    return True, f"generated: {ks_path}"


def check_environment(
    repo_root: Path,
    target: str = "all",
    do_setup_keystore: bool = False,
) -> tuple[list[tuple[str, str, str]], int]:
    """Return list of (status, label, detail) and count of missing required items."""
    rows: list[tuple[str, str, str]] = []
    blockers = 0
    host_os = platform.system()

    def add(status: str, label: str, detail: str, blocker: bool = False) -> None:
        nonlocal blockers
        rows.append((status, label, detail))
        if blocker and status == "MISSING":
            blockers += 1

    # 1. Core project & presets
    presets = parse_export_presets(repo_root / "godot/export_presets.cfg")
    win_preset = presets.get("Windows Desktop", {})
    if "mobile_data/*" in win_preset.get("exclude_filter", ""):
        add("OK", "preset:Windows Desktop", "excludes mobile_data/*")
    else:
        add("MISSING", "preset:Windows Desktop", "missing mobile_data/* in exclude_filter", blocker=True)

    if target in ("all", "android"):
        if "Android" in presets and presets["Android"].get("platform") == "Android":
            add("OK", "preset:Android", f"arm64-v8a={presets['Android'].get('architectures/arm64-v8a')}")
        else:
            add("MISSING", "preset:Android", "missing [preset.1] Android in godot/export_presets.cfg", blocker=True)

    if target in ("all", "ios"):
        if "iOS" in presets and presets["iOS"].get("platform") == "iOS":
            add("OK", "preset:iOS", f"export_project_only={presets['iOS'].get('application/export_project_only')}")
        else:
            add("MISSING", "preset:iOS", "missing [preset.2] iOS in godot/export_presets.cfg", blocker=True)

    # 2. Godot, custom export templates, and Android Gradle source support
    godot_bin = find_godot_bin()
    add("OK" if godot_bin else "MISSING", "godot", godot_bin or "not on PATH (set GODOT_BIN=...)", blocker=not godot_bin)

    custom_templates = toolchain_env.find_custom_templates(repo_root)
    custom_targets = ["windows"] if target == "all" else []
    if target in ("all", "android"):
        custom_targets.append("android")
    if target in ("all", "ios"):
        custom_targets.append("ios")
    for platform_name in custom_targets:
        custom_path = custom_templates.get(platform_name)
        add(
            "OK" if custom_path else "MISSING",
            f"custom_template:{platform_name}",
            str(custom_path) if custom_path else "custom 2D Mono release template not found",
            blocker=not custom_path,
        )

    tpl_dir = godot_templates_dir(repo_root)
    custom_android_src = next(
        (
            cand
            for cand in (
                repo_root / "work/out/templates/android/android_source.zip",
                repo_root / "dist/templates/android/android_source.zip",
            )
            if cand.is_file() and cand.stat().st_size > 0
        ),
        None,
    )
    if target in ("all", "android"):
        if custom_android_src is not None:
            add("OK", "templates:android-source", f"custom android_source.zip present ({custom_android_src})")
            if tpl_dir:
                add("INFO", "templates_dir", f"{tpl_dir} (optional; custom android_source.zip present)")
        elif tpl_dir:
            is_mono = "mono" in tpl_dir.name
            add(
                "OK" if is_mono else "MISSING",
                "templates_dir",
                str(tpl_dir) if is_mono else f"{tpl_dir} (non-Mono template; 4.7.2.stable.mono required)",
                blocker=not is_mono,
            )
            if is_mono and (tpl_dir / "android_source.zip").is_file():
                add("OK", "templates:android-source", "android_source.zip present")
            else:
                add("MISSING", "templates:android-source", "android_source.zip missing", blocker=True)
        else:
            add("MISSING", "templates_dir", "4.7.2.stable.mono export templates not found", blocker=True)
    elif tpl_dir:
        is_mono = "mono" in tpl_dir.name
        add(
            "INFO" if is_mono else "WARN",
            "templates_dir",
            str(tpl_dir) if is_mono else f"{tpl_dir} (non-Mono template; optional for custom iOS releases)",
        )

    # 3. .NET SDK & workloads
    local_env = toolchain_env.parse_local_env_sh(repo_root)
    android_dotnet_bin: str | None = None
    android_dotnet_vers: list[str] = []
    if target in ("all", "android"):
        android_dotnet_bin, android_dotnet_vers = toolchain_env.find_dotnet_by_major(
            local_env,
            min_major=9,
            versions_fn=dotnet_sdk_versions,
        )

    dotnet_bin = android_dotnet_bin if (target == "android" and android_dotnet_bin) else find_dotnet_bin()
    if dotnet_bin:
        add("OK", "dotnet", dotnet_bin)
        sdk_versions, serr = dotnet_sdk_versions(dotnet_bin)
        if sdk_versions:
            add("OK", "dotnet_sdks", ", ".join(sdk_versions))
        else:
            add("WARN", "dotnet_sdks", f"query failed: {serr or 'no SDK found'}")
        workloads, werr = dotnet_workloads(dotnet_bin)
        if werr:
            add("WARN", "dotnet_workloads", f"query failed: {werr}")
        if target in ("all", "android"):
            check_versions = android_dotnet_vers or sdk_versions
            if check_versions:
                major = max(int(version.split(".", 1)[0]) for version in check_versions)
                detail = (
                    f"{android_dotnet_bin} ({', '.join(android_dotnet_vers)})"
                    if android_dotnet_bin
                    else "9.0+ required by the Godot 4.7.2 Mono Android template"
                )
                add("OK" if major >= 9 else "MISSING", "dotnet_sdk:android", detail, blocker=major < 9)
            else:
                add("MISSING", "dotnet_sdk:android", "unable to query installed SDK versions", blocker=True)
            add("OK" if "android" in workloads else "INFO",
                "workload:android",
                "installed" if "android" in workloads else "not required; Mono runtime packs restore via NuGet")
        if target in ("all", "ios"):
            if "ios" in workloads:
                add("OK", "workload:ios", "installed")
            else:
                # On Windows, iOS export is driven via macOS CI workflow; mark MISSING if targeting ios strictly.
                add("MISSING" if target == "ios" and host_os == "Darwin" else "INFO",
                    "workload:ios",
                    "not installed locally (macOS/CI installs via: dotnet workload install ios)",
                    blocker=(target == "ios" and host_os == "Darwin"))
    else:
        add("MISSING", "dotnet", "dotnet SDK not found (set DOTNET_BIN/DOTNET_ROOT)", blocker=True)

    # 4. Android SDK / JDK
    if target in ("all", "android"):
        java_bin = find_jdk_tool("java", repo_root)
        keytool_bin = find_jdk_tool("keytool", repo_root)
        add("OK" if java_bin else "MISSING", "jdk:java", java_bin or "not found", blocker=True)
        add("OK" if keytool_bin else "MISSING", "jdk:keytool", keytool_bin or "not found", blocker=True)
        sdk = find_android_sdk(repo_root)
        if sdk:
            add("OK", "android_sdk", sdk)
            sdk_path = Path(sdk)
            has_plat36 = (sdk_path / "platforms/android-36").is_dir()
            has_bt36 = (sdk_path / "build-tools/36.1.0").is_dir()
            if has_plat36 and has_bt36:
                add("OK", "android_sdk:plugin", "platforms/android-36 & build-tools/36.1.0 ready for Gradle plugin")
            else:
                missing_parts = []
                if not has_plat36:
                    missing_parts.append("platforms/android-36")
                if not has_bt36:
                    missing_parts.append("build-tools/36.1.0")
                add(
                    "WARN",
                    "android_sdk:plugin",
                    f"missing {', '.join(missing_parts)} (needed for Gradle plugin build)",
                )
        else:
            add("MISSING", "android_sdk", "not found (set ANDROID_HOME or install Android SDK platform-tools/build-tools)", blocker=True)
        if do_setup_keystore:
            ok_ks, msg_ks = setup_debug_keystore(repo_root)
            add("OK" if ok_ks else "MISSING", "debug_keystore", msg_ks, blocker=not ok_ks)
        else:
            ks_path = repo_root / "work/out/android/debug.keystore"
            add("OK" if ks_path.is_file() else "INFO",
                "debug_keystore",
                str(ks_path) if ks_path.is_file() else "not generated yet (run with --setup-debug-keystore)")

    # 5. iOS Xcode / Injector
    if target in ("all", "ios"):
        if host_os == "Darwin":
            xcb = shutil.which("xcodebuild")
            add("OK" if xcb else "MISSING", "ios:xcodebuild", xcb or "Xcode command line tools missing", blocker=True)
        else:
            add("INFO", "ios:host_note", f"host is {host_os}; engine IPA builds on macOS/CI (.github/workflows/ios-unsigned.yml), inject data locally with tools/inject_ios_data.sh")

    # 6. Game payload readiness
    if target in ("all", "android"):
        if not (repo_root / "game_data").is_dir():
            add("WARN", "payload:game_data", "game_data missing")
        elif android_game_data_ready(repo_root):
            add("OK", "payload:game_data", "Android game_data ready")
        else:
            add("MISSING", "payload:game_data", "Android game_data incomplete or invalid", blocker=True)
    else:
        gd_ok = all((repo_root / "game_data" / f).is_file() for f in REQUIRED_GAME_DATA)
        add("OK" if gd_ok else "WARN", "payload:game_data", "4/4 JSON present" if gd_ok else "game_data/*.json incomplete")
    pak_ok = (repo_root / "work/all/media.pak").is_file()
    proj_ok = all((repo_root / "work/all/BasicData" / f).is_file() for f in REQUIRED_PROJECTS)
    add("OK" if pak_ok else "WARN", "payload:media.pak", "present" if pak_ok else "work/all/media.pak missing")
    add("OK" if proj_ok else "WARN", "payload:projects", "3/3 *.project present" if proj_ok else "BasicData/*.project incomplete")
    try:
        import PIL  # noqa: F401
        add("OK", "python:Pillow", "available (required for lossless WebP & release icons)")
    except ImportError:
        add(
            "MISSING",
            "python:Pillow",
            "not installed (required for lossless WebP & release icons; pip install pillow)",
            blocker=True,
        )

    return rows, blockers


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Check Android/iOS build & packaging environment for LWSMF")
    parser.add_argument("--target", choices=("all", "android", "ios"), default="all")
    parser.add_argument("--setup-debug-keystore", action="store_true", help="Generate work/out/android/debug.keystore if missing")
    parser.add_argument("--strict", action="store_true", help="Exit 1 if any target blocker is missing")
    args = parser.parse_args(argv)

    repo_root = find_repo_root()
    rows, blockers = check_environment(repo_root, target=args.target, do_setup_keystore=args.setup_debug_keystore)
    print(f"=== LWSMF MOBILE ENV CHECK (target={args.target}) ===")
    for status, label, detail in rows:
        print(f"  [{status:<7s}] {label:<22s} {detail}")
    print(f"MOBILE_ENV_CHECK blockers={blockers} strict={args.strict}")
    if args.strict and blockers > 0:
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())

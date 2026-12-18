#!/usr/bin/env python3
"""Shared local toolchain, template, and publish-asset discovery for LWSMF packagers."""
from __future__ import annotations

import os
import platform
import re
import shutil
import subprocess
from pathlib import Path
from typing import Any, Callable

TOOLS_DIR = Path(__file__).resolve().parent
REPO_ROOT = TOOLS_DIR.parent

PUBLISH_FILES: tuple[str, ...] = (
    "icon_mobile.jpg",
    "icon_pc.png",
    "icon_pc_dock.png",
    "icon_pc_corner.png",
    "setup_welcome.png",
    "setup_finish.png",
)

PLATFORM_PUBLISH_FILES: dict[str, tuple[str, ...]] = {
    "all": PUBLISH_FILES,
    "windows": (
        "icon_pc.png",
        "icon_pc_dock.png",
        "icon_pc_corner.png",
        "setup_welcome.png",
        "setup_finish.png",
    ),
    "android": ("icon_mobile.jpg",),
    "ios": ("icon_mobile.jpg",),
}

REQUIRED_MONO_TEMPLATES: dict[str, tuple[str, ...]] = {
    "android": ("android_debug.apk", "android_release.apk", "android_source.zip"),
    "ios": ("ios.zip",),
}

_WSL_BASH_MARKER = re.compile(r"[/\\](?:system32|sysnative|windowsapps)[/\\]bash\.exe$", re.I)


def msys_to_native_path(value: str) -> str:
    """Convert an MSYS drive path (/c/...) to a native Windows drive path (C:/...)."""
    if os.name == "nt":
        match = re.match(r"^/([a-zA-Z])/(.*)$", value)
        if match:
            return f"{match.group(1).upper()}:/{match.group(2)}"
    return value


def to_bash_path(path: Path | str) -> str:
    """Convert a native Windows drive path to an MSYS/Git-Bash POSIX path."""
    raw = str(path).replace("\\", "/")
    if os.name == "nt":
        match = re.match(r"^([a-zA-Z]):/(.*)$", raw)
        if match:
            return f"/{match.group(1).lower()}/{match.group(2)}"
    return raw


def to_win_path(path: Path | str, repo_root: Path | None = None) -> str:
    """Convert an MSYS or relative path to a native slash-normalized Windows path."""
    raw = str(path).strip()
    if not raw:
        return ""
    if repo_root is not None and not raw.startswith("/") and not re.match(r"^[A-Za-z]:[/\\]", raw):
        raw = str((repo_root / raw).resolve())
    return msys_to_native_path(raw).replace("\\", "/")


def parse_local_env_sh(repo_root: Path = REPO_ROOT) -> dict[str, str]:
    """Read untracked tools/local.env.sh exports (GODOT, DOTNET, etc.)."""
    env_file = repo_root / "tools/local.env.sh"
    if not env_file.is_file():
        return {}
    result: dict[str, str] = {}
    pat = re.compile(r"^\s*(?:export\s+)?([A-Za-z_][A-Za-z0-9_]*)\s*=\s*(.+?)\s*$")
    for line in env_file.read_text(encoding="utf-8", errors="replace").splitlines():
        if not line.strip() or line.lstrip().startswith("#"):
            continue
        match = pat.match(line)
        if not match:
            continue
        key, val = match.group(1), match.group(2).strip().strip('"').strip("'")
        result[key] = msys_to_native_path(val)
    return result


def _is_wsl_bash_shim(path_str: str) -> bool:
    return os.name == "nt" and bool(_WSL_BASH_MARKER.search(path_str.strip()))


def find_bash_bin() -> str | None:
    """Locate Git Bash / MSYS2 bash, strictly excluding the WSL System32 bash shim."""
    env_bash = os.environ.get("BASH_BIN", "").strip()
    if env_bash:
        native = msys_to_native_path(env_bash)
        if os.path.isfile(native) and not _is_wsl_bash_shim(native):
            return native

    if os.name == "nt":
        candidates: list[str] = []
        prog_files = os.environ.get("PROGRAMFILES", r"C:\Program Files").strip()
        if prog_files:
            candidates.append(os.path.join(prog_files, "Git", "bin", "bash.exe"))
        prog_files_x86 = os.environ.get("PROGRAMFILES(X86)", r"C:\Program Files (x86)").strip()
        if prog_files_x86:
            candidates.append(os.path.join(prog_files_x86, "Git", "bin", "bash.exe"))
        local_app = os.environ.get("LOCALAPPDATA", "").strip()
        if local_app:
            candidates.append(os.path.join(local_app, "Programs", "Git", "bin", "bash.exe"))
        user_profile = os.environ.get("USERPROFILE", "").strip()
        if user_profile:
            candidates.append(os.path.join(user_profile, "scoop", "apps", "git", "current", "bin", "bash.exe"))
        msys_root = os.environ.get("MSYS2_ROOT", "").strip()
        if msys_root:
            candidates.append(os.path.join(msys_root, "usr", "bin", "bash.exe"))
        candidates.extend([
            r"C:\msys64\usr\bin\bash.exe",
            r"C:\msys32\usr\bin\bash.exe",
        ])
        for cand in candidates:
            if os.path.isfile(cand) and not _is_wsl_bash_shim(cand):
                return cand
        found = shutil.which("bash")
        if found and not _is_wsl_bash_shim(found):
            return found
        return None
    return shutil.which("bash")


def find_godot_bin(repo_root: Path = REPO_ROOT, local_env: dict[str, str] | None = None) -> str | None:
    """Locate Godot 4.7.2 Mono console executable from env, local.env.sh, or PATH."""
    for var in ("GODOT_BIN", "GODOT"):
        val = msys_to_native_path(os.environ.get(var, "").strip())
        if val and Path(val).is_file():
            return val
    env_map = local_env if local_env is not None else parse_local_env_sh(repo_root)
    for var in ("GODOT_BIN", "GODOT"):
        val = env_map.get(var, "").strip()
        if val and Path(val).is_file():
            return val
    for name in (
        "godot",
        "Godot",
        "Godot_v4.7.2-stable_mono_win64_console.exe",
        "Godot_v4.7.2-stable_mono_win64.exe",
    ):
        found = shutil.which(name)
        if found:
            return found
    return None


def godot_templates_dir(repo_root: Path = REPO_ROOT) -> Path | None:
    """Return the Godot 4.7.2 export templates directory if installed."""
    local_env = parse_local_env_sh(repo_root)
    for raw in (
        os.environ.get("GODOT_TEMPLATES_DIR", "").strip(),
        local_env.get("GODOT_TEMPLATES_DIR", "").strip(),
    ):
        override = msys_to_native_path(raw)
        if override and Path(override).is_dir():
            return Path(override)
    system = platform.system()
    candidates: list[Path] = []
    if system == "Windows":
        appdata = os.environ.get("APPDATA", "")
        if appdata:
            candidates.append(Path(appdata) / "Godot/export_templates")
        candidates.append(Path.home() / "AppData/Roaming/Godot/export_templates")
    elif system == "Darwin":
        candidates.append(Path.home() / "Library/Application Support/Godot/export_templates")
    else:
        xdg = os.environ.get("XDG_DATA_HOME", str(Path.home() / ".local/share"))
        candidates.append(Path(xdg) / "godot/export_templates")

    for base in candidates:
        mono = base / "4.7.2.stable.mono"
        if mono.is_dir():
            return mono
        stable = base / "4.7.2.stable"
        if stable.is_dir():
            return stable
    return None


def dotnet_subprocess_env(dotnet_bin: str) -> dict[str, str]:
    """Build subprocess environment pinned to the probed dotnet executable's own DOTNET_ROOT."""
    env = os.environ.copy()
    env.setdefault("DOTNET_CLI_TELEMETRY_OPTOUT", "1")
    env.setdefault("DOTNET_NOLOGO", "1")
    dotnet_root = str(Path(dotnet_bin).resolve().parent)
    env["DOTNET_ROOT"] = dotnet_root
    path_val = env.get("PATH", "")
    env["PATH"] = dotnet_root + (os.pathsep + path_val if path_val else "")
    return env


def dotnet_sdk_versions(
    dotnet_bin: str | None,
    *,
    runner: Callable[..., Any] = subprocess.run,
) -> tuple[list[str], str]:
    """Query installed .NET SDK version strings for a dotnet binary."""
    if not dotnet_bin:
        return [], "dotnet not found"
    env = dotnet_subprocess_env(dotnet_bin)
    try:
        proc = runner(
            [dotnet_bin, "--list-sdks"],
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=15,
            env=env,
            check=False,
        )
    except Exception as exc:  # noqa: BLE001
        return [], str(exc)
    if proc.returncode != 0:
        err = (proc.stderr or proc.stdout or "").strip()
        return [], err or f"dotnet --list-sdks exited with {proc.returncode}"
    versions: list[str] = []
    for line in (proc.stdout or "").splitlines():
        token = line.strip().split(" ", 1)[0]
        if re.fullmatch(r"\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?", token):
            versions.append(token)
    return versions, ""


def find_dotnet_bin(repo_root: Path = REPO_ROOT, local_env: dict[str, str] | None = None) -> str | None:
    """Locate a general dotnet CLI binary from env, DOTNET_ROOT, local.env.sh, or PATH."""
    for var in ("DOTNET_BIN", "DOTNET"):
        val = msys_to_native_path(os.environ.get(var, "").strip())
        if val and Path(val).is_file():
            return val
    root = msys_to_native_path(os.environ.get("DOTNET_ROOT", "").strip())
    if root:
        for exe in ("dotnet.exe", "dotnet"):
            cand = Path(root) / exe
            if cand.is_file():
                return str(cand)
    env_map = local_env if local_env is not None else parse_local_env_sh(repo_root)
    for var in ("DOTNET_BIN", "DOTNET"):
        val = env_map.get(var, "").strip()
        if val and Path(val).is_file():
            return val
    return shutil.which("dotnet")


def find_dotnet_by_major(
    local_env: dict[str, str],
    min_major: int,
    exact_major: int | None = None,
    *,
    versions_fn: Callable[[str | None], tuple[list[str], str]] = dotnet_sdk_versions,
) -> tuple[str | None, list[str]]:
    """Locate a dotnet binary matching the requested SDK major version."""
    candidates: list[str] = []
    env_keys = ("ANDROID_DOTNET", "DOTNET_BIN", "DOTNET") if min_major >= 9 else ("DOTNET_BIN", "DOTNET", "ANDROID_DOTNET")
    for key in env_keys:
        val = msys_to_native_path(os.environ.get(key, "").strip())
        if val:
            candidates.append(val)
    which_dn = shutil.which("dotnet")
    if which_dn:
        candidates.append(which_dn)
    if local_env.get("DOTNET"):
        candidates.append(local_env["DOTNET"])
        # Probe sibling dotnet8/dotnet9 directories beside local.env.sh DOTNET for multi-SDK setups.
        parent_parent = Path(local_env["DOTNET"]).resolve().parent.parent
        siblings = ("dotnet9", "dotnet8", "dotnet10", "dotnet11") if min_major >= 9 else ("dotnet8", "dotnet9", "dotnet10", "dotnet11")
        for sibling in siblings:
            for exe in ("dotnet.exe", "dotnet"):
                cand = parent_parent / sibling / exe
                if cand.is_file():
                    candidates.append(str(cand))

    seen: set[str] = set()
    best: tuple[str, list[str]] | None = None
    for raw in candidates:
        p = Path(raw)
        if not p.is_file() and os.name == "nt" and not raw.lower().endswith(".exe"):
            p = Path(raw + ".exe")
        if not p.is_file():
            continue
        key = str(p.resolve()).lower()
        if key in seen:
            continue
        seen.add(key)
        versions, _ = versions_fn(str(p))
        if not versions:
            continue
        majors = [int(v.split(".", 1)[0]) for v in versions]
        if exact_major is not None and exact_major in majors:
            return str(p), versions
        if any(m >= min_major for m in majors):
            if best is None:
                best = (str(p), versions)
    if best is not None:
        return best
    return None, []


def find_inno_setup(repo_root: Path = REPO_ROOT) -> tuple[Path | None, Path | None]:
    """Return (ISCC.exe, ChineseSimplified.isl) if installed or staged locally."""
    iscc: Path | None = None
    env_iscc = msys_to_native_path(os.environ.get("ISCC_BIN", "").strip())
    if env_iscc and Path(env_iscc).is_file():
        iscc = Path(env_iscc)

    if iscc is None:
        inno_root = repo_root / "work/out/inno"
        if inno_root.is_dir():
            for cand in sorted(inno_root.glob("tool-*/ISCC.exe"), reverse=True):
                if cand.is_file():
                    iscc = cand
                    break

    if iscc is None:
        which_iscc = shutil.which("ISCC.exe") or shutil.which("iscc")
        if which_iscc:
            iscc = Path(which_iscc)

    if iscc is None and os.name == "nt":
        local_app = os.environ.get("LOCALAPPDATA", "")
        for cand in (
            Path(local_app) / "Programs/Inno Setup 6/ISCC.exe" if local_app else None,
            Path(local_app) / "InnoSetup6/ISCC.exe" if local_app else None,
            Path(r"C:\Program Files (x86)\Inno Setup 6\ISCC.exe"),
            Path(r"C:\Program Files\Inno Setup 6\ISCC.exe"),
            Path(r"C:\Program Files (x86)\Inno Setup 7\ISCC.exe"),
            Path(r"C:\Program Files\Inno Setup 7\ISCC.exe"),
        ):
            if cand and cand.is_file():
                iscc = cand
                break

    isl: Path | None = None
    isl_candidates: list[Path] = []
    env_isl = msys_to_native_path(os.environ.get("LWSMF_INNO_CHINESE_ISL", "").strip())
    if env_isl:
        isl_candidates.append(Path(env_isl))
    if iscc is not None:
        isl_candidates.extend([
            iscc.parent / "Languages/ChineseSimplified.isl",
            iscc.parent / "ChineseSimplified.isl",
        ])
    isl_candidates.append(repo_root / "work/out/inno/ChineseSimplified.isl")
    for cand in isl_candidates:
        if cand.is_file():
            isl = cand
            break
    return iscc, isl


def find_custom_templates(repo_root: Path = REPO_ROOT) -> dict[str, Path | None]:
    """Locate built custom 2D/GLES3+Mono release templates for Windows, Android, and iOS."""
    win_candidates = [
        repo_root / "work/out/templates/windows/windows_release_x86_64.exe",
        repo_root / "dist/templates/windows/windows_release_x86_64.exe",
    ]
    android_candidates = [
        repo_root / "work/out/templates/android/android_release.apk",
        repo_root / "work/out/android-mono-template/android_monoRelease.apk",
        repo_root / "dist/templates/android/android_release.apk",
    ]
    ios_candidates = [
        repo_root / "work/out/templates/ios/ios.zip",
        repo_root / "dist/templates/ios/ios.zip",
    ]

    def first_existing(paths: list[Path]) -> Path | None:
        for p in paths:
            if p.is_file() and p.stat().st_size > 0:
                return p
        return None

    return {
        "windows": first_existing(win_candidates),
        "android": first_existing(android_candidates),
        "ios": first_existing(ios_candidates),
    }


def required_publish_files_for_targets(targets: list[str] | tuple[str, ...]) -> tuple[str, ...]:
    """Return ordered unique _publish source filenames required by the given target list."""
    seen: set[str] = set()
    ordered: list[str] = []
    for t in targets:
        for name in PLATFORM_PUBLISH_FILES.get(t, PUBLISH_FILES):
            if name not in seen:
                seen.add(name)
                ordered.append(name)
    return tuple(ordered)


def _resolve_publish_dir(repo_root: Path) -> Path:
    env_dir = os.environ.get("LWSMF_PUBLISH_DIR", "").strip()
    if env_dir:
        return Path(msys_to_native_path(env_dir))
    return repo_root / "work/all/_publish"


def inspect_publish_dir(
    repo_root: Path = REPO_ROOT,
    platform_name: str = "all",
) -> tuple[Path, list[str], list[str]]:
    """Return (publish_dir, present_files, missing_files) for the given platform scope."""
    if platform_name not in PLATFORM_PUBLISH_FILES:
        raise ValueError(f"unsupported publish platform: {platform_name}")
    publish_dir = _resolve_publish_dir(repo_root)
    required = PLATFORM_PUBLISH_FILES[platform_name]
    present = [name for name in required if (publish_dir / name).is_file()]
    missing = [name for name in required if not (publish_dir / name).is_file()]
    return publish_dir, present, missing


def inspect_publish_for_targets(
    repo_root: Path,
    targets: list[str] | tuple[str, ...],
) -> tuple[Path, list[str], list[str]]:
    """Return (publish_dir, present_files, missing_files) across all requested targets."""
    publish_dir = _resolve_publish_dir(repo_root)
    required = required_publish_files_for_targets(targets)
    present = [name for name in required if (publish_dir / name).is_file()]
    missing = [name for name in required if not (publish_dir / name).is_file()]
    return publish_dir, present, missing

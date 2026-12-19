"""Shared helpers for LWSMF Windows, Android, and iOS Python packagers."""
from __future__ import annotations

import hashlib
import os
import re
import shutil
import subprocess
import sys
import time
from contextlib import contextmanager
from pathlib import Path
from typing import Iterator, Sequence

TOOLS_DIR = Path(__file__).resolve().parent.parent
REPO_ROOT = TOOLS_DIR.parent
MOBILE_DIR = TOOLS_DIR / "mobile"
for _p in (str(TOOLS_DIR), str(MOBILE_DIR)):
    if _p not in sys.path:
        sys.path.insert(0, _p)

import env_check  # noqa: E402
import toolchain_env  # noqa: E402

SEMVER_RE = re.compile(
    r"^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)"
    r"(-(0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*)(\.(0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*))*)?$"
)

GODOT_EXPORT_FATAL_RE = re.compile(
    r"SCRIPT ERROR:|Parse Error:|no solution file was found|Sdk not found|"
    r"Export \.NET Project: Failed|Cannot export|ERROR: Failed to export|"
    r"ERROR: Project export for preset|ERROR: 导出:|BUILD FAILED"
)

WINDOWS_APP_NAME = "妹相随～黑白世界的缤纷冒险～"
APP_LABEL_DEFAULT = "妹相随"


def validate_semver_version(version: str) -> None:
    if not SEMVER_RE.match(version):
        raise ValueError(f"invalid --version '{version}' (expected strict SemVer X.Y.Z[-prerelease])")


def win_four_part_version(version: str) -> str:
    match = re.match(r"^(\d+)\.(\d+)\.(\d+)(?:\.(\d+))?", version)
    return ".".join(match.groups(default="0")) if match else "0.0.0.0"


def normalize_cli_path(raw: str, repo_root: Path = REPO_ROOT) -> Path:
    """Convert MSYS/Git-Bash paths (e.g. /e/foo) or relative paths to a native Path."""
    text = raw.strip()
    if os.name == "nt":
        match = re.match(r"^/([a-zA-Z])/(.*)$", text)
        if match:
            text = f"{match.group(1).upper()}:/{match.group(2)}"
    p = Path(text)
    if not p.is_absolute():
        p = repo_root / p
    return p


def to_godot_path(path: Path) -> str:
    return str(path.resolve()).replace("\\", "/")


def write_text_atomic(path: Path, text: str) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_name(f".{path.name}.{os.getpid()}.tmp")
    tmp.write_text(text, encoding="utf-8", newline="\n")
    os.replace(tmp, path)


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def write_sha256_file(out_path: Path, entries: Sequence[tuple[Path, str]]) -> Path:
    lines = [f"{sha256_file(file_path)}  {display_name}" for file_path, display_name in entries]
    write_text_atomic(out_path, "\n".join(lines) + "\n")
    return out_path


def find_executable_candidates(candidates: Sequence[str | Path | None]) -> str | None:
    for item in candidates:
        if not item:
            continue
        raw = str(item).strip()
        if not raw:
            continue
        p = normalize_cli_path(raw) if raw.startswith("/") and os.name == "nt" else Path(raw)
        if p.is_file():
            return str(p)
        which = shutil.which(raw)
        if which:
            return which
    return None


def load_local_env(repo_root: Path = REPO_ROOT) -> dict[str, str]:
    return toolchain_env.parse_local_env_sh(repo_root)


def resolve_godot_bin(repo_root: Path = REPO_ROOT) -> str | None:
    local_env = load_local_env(repo_root)
    return find_executable_candidates(
        [
            os.environ.get("GODOT_BIN"),
            os.environ.get("GODOT"),
            local_env.get("GODOT"),
            env_check.find_godot_bin(),
            "godot",
            "Godot_v4.7.2-stable_mono_win64_console.exe",
        ]
    )


def resolve_dotnet_bin(repo_root: Path = REPO_ROOT, *, min_major: int = 8, exact_major: int | None = None) -> str | None:
    local_env = load_local_env(repo_root)
    explicit = os.environ.get("DOTNET_BIN") or os.environ.get("ANDROID_DOTNET")
    if explicit:
        found = find_executable_candidates([explicit])
        if found:
            return found
    target_exact = exact_major if exact_major is not None else min_major
    found, _ = toolchain_env.find_dotnet_by_major(
        local_env,
        min_major,
        target_exact,
        versions_fn=env_check.dotnet_sdk_versions,
    )
    if found:
        return found
    found, _ = toolchain_env.find_dotnet_by_major(
        local_env,
        min_major,
        None,
        versions_fn=env_check.dotnet_sdk_versions,
    )
    if found:
        return found
    return find_executable_candidates(
        [
            os.environ.get("DOTNET"),
            local_env.get("DOTNET"),
            "dotnet",
        ]
    )


def resolve_custom_template(repo_root: Path, platform_name: str, explicit: str = "") -> Path | None:
    if explicit.strip():
        p = normalize_cli_path(explicit, repo_root)
        return p if p.is_file() else p
    candidates_map = {
        "windows": (
            repo_root / "work/out/templates/windows/windows_release_x86_64.exe",
            repo_root / "dist/templates/windows/windows_release_x86_64.exe",
        ),
        "android": (
            repo_root / "work/out/templates/android/android_release.apk",
            repo_root / "work/out/android-mono-template/android_monoRelease.apk",
            repo_root / "dist/templates/android/android_release.apk",
        ),
        "ios": (
            repo_root / "work/out/templates/ios/ios.zip",
            repo_root / "dist/templates/ios/ios.zip",
        ),
    }
    for cand in candidates_map.get(platform_name, ()):
        if cand.is_file() and cand.stat().st_size > 0:
            return cand
    return None


def resolve_android_source_zip(repo_root: Path = REPO_ROOT) -> Path | None:
    for cand in (
        repo_root / "work/out/templates/android/android_source.zip",
        repo_root / "dist/templates/android/android_source.zip",
    ):
        if cand.is_file() and cand.stat().st_size > 0:
            return cand
    tpl_dir = env_check.find_godot_export_templates_dir()
    if tpl_dir and (tpl_dir / "android_source.zip").is_file():
        return tpl_dir / "android_source.zip"
    return None


def resolve_font_path(repo_root: Path, explicit: str = "", *, include_retail_pairing: bool = False) -> Path | None:
    if explicit.strip():
        p = normalize_cli_path(explicit, repo_root)
        return p if p.is_file() else None
    env_font = os.environ.get("LWSMF_FONT_PATH", "").strip()
    if env_font:
        p = normalize_cli_path(env_font, repo_root)
        if p.is_file():
            return p
    dirs = [repo_root / "work/all", repo_root / "work/all/Data"]
    if include_retail_pairing:
        dirs.append(repo_root / "work/out/retail_pairing/game")
    for directory in dirs:
        for name in ("Lolita.ttf", "LOLITA.TTF", "lolita.ttf"):
            cand = directory / name
            if cand.is_file():
                return cand
    return None


def pak_contains_font(pak_path: Path, font_suffix: str = "lolita.ttf") -> bool:
    if not pak_path.is_file():
        return False
    from pack_media import read_pak_index

    names = read_pak_index(pak_path)
    return any(n.endswith(font_suffix) for n in names)


def make_dotnet_env(dotnet_bin: str, base_env: dict[str, str] | None = None) -> dict[str, str]:
    env = dict(base_env if base_env is not None else os.environ)
    dotnet_path = Path(dotnet_bin).resolve()
    dotnet_dir = str(dotnet_path.parent)
    env["DOTNET"] = str(dotnet_path)
    env["DOTNET_ROOT"] = dotnet_dir
    env["PATH"] = dotnet_dir + os.pathsep + env.get("PATH", "")
    env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
    env["DOTNET_NOLOGO"] = "1"
    env["UseSharedCompilation"] = "false"
    env["MSBUILDDISABLENODEREUSE"] = "1"
    return env


def run_step(
    cmd: Sequence[str],
    *,
    cwd: Path | None = None,
    env: dict[str, str] | None = None,
    log_path: Path | None = None,
    append_log: bool = False,
    check: bool = True,
) -> int:
    """Run a command streaming output directly to stdout and optionally mirroring to a log file."""
    if log_path is None:
        proc = subprocess.run(list(cmd), cwd=str(cwd) if cwd else None, env=env, check=False)
        if check and proc.returncode != 0:
            raise RuntimeError(f"command failed (exit={proc.returncode}): {' '.join(cmd)}")
        return proc.returncode

    log_path.parent.mkdir(parents=True, exist_ok=True)
    mode = "a" if append_log else "w"
    with log_path.open(mode, encoding="utf-8", errors="replace") as log_file:
        proc = subprocess.Popen(
            list(cmd),
            cwd=str(cwd) if cwd else None,
            env=env,
            stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT,
            text=True,
            encoding="utf-8",
            errors="replace",
            bufsize=1,
        )
        assert proc.stdout is not None
        for line in proc.stdout:
            sys.stdout.write(line)
            sys.stdout.flush()
            log_file.write(line)
        rc = proc.wait()
    if check and rc != 0:
        raise RuntimeError(f"command failed (exit={rc}): {' '.join(cmd)}")
    return rc


def check_godot_export_log_fatal(log_file: Path, label: str = "export") -> None:
    if not log_file.is_file():
        return
    content = log_file.read_text(encoding="utf-8", errors="replace")
    if GODOT_EXPORT_FATAL_RE.search(content):
        raise RuntimeError(f"{label} log reports script/build errors (see {log_file})")


def patch_export_preset(
    preset_file: Path,
    preset_name: str,
    settings: Sequence[tuple[str, str]],
    *,
    env_settings: Sequence[tuple[str, str]] = (),
    python_bin: str = sys.executable,
    repo_root: Path = REPO_ROOT,
) -> None:
    cmd = [
        python_bin,
        str(repo_root / "tools/mobile/export_preset_template.py"),
        "--preset-file",
        str(preset_file),
        "--preset",
        preset_name,
    ]
    for key, value in settings:
        cmd.extend(["--set", f"{key}={value}"])
    for key, env_name in env_settings:
        cmd.extend(["--set-from-env", f"{key}={env_name}"])
    run_step(cmd, cwd=repo_root)


def patch_project_godot_icon(project_file: Path, icon_res_path: str) -> None:
    text = project_file.read_text(encoding="utf-8")
    text = re.sub(r"(?m)^config/icon=.*\r?\n", "", text)
    if "[application]\n" not in text:
        raise RuntimeError(f"{project_file} is missing [application]")
    line = f'config/icon="{icon_res_path}"\n'
    text = text.replace("[application]\n", "[application]\n\n" + line, 1)
    project_file.write_text(text, encoding="utf-8", newline="\n")


def normalize_ntfs_integrity(target: Path) -> None:
    if os.name != "nt" or not target.exists():
        return
    icacls = shutil.which("icacls.exe") or shutil.which("icacls")
    if not icacls:
        return
    env = os.environ.copy()
    env["MSYS2_ARG_CONV_EXCL"] = "*"
    win_target = str(target)
    for _ in range(3):
        proc = subprocess.run(
            [icacls, win_target, "/setintegritylevel", "M", "/T"],
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            env=env,
            check=False,
        )
        if proc.returncode == 0:
            print(f"INTEGRITY_OK {target}", flush=True)
            return
        time.sleep(1.0)
    user = os.environ.get("USERNAME") or os.environ.get("USER") or ""
    if user:
        subprocess.run(
            [icacls, win_target, "/grant", f"{user}:(OI)(CI)F"],
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            env=env,
            check=False,
        )
    for _ in range(3):
        proc = subprocess.run(
            [icacls, win_target, "/setintegritylevel", "M", "/T"],
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            env=env,
            check=False,
        )
        if proc.returncode == 0:
            print(f"INTEGRITY_OK {target}", flush=True)
            return
        time.sleep(1.0)
    print(f"WARN: unable to normalize NTFS integrity level for {target}", file=sys.stderr, flush=True)


@contextmanager
def temp_solution(repo_root: Path, dotnet_bin: str, env: dict[str, str] | None = None) -> Iterator[Path]:
    godot_dir = repo_root / "godot"
    sln = godot_dir / "Lwsmf.sln"
    slnx = godot_dir / "Lwsmf.slnx"
    created = False
    if not sln.is_file():
        print("== creating temporary solution for Godot .NET export ==", flush=True)
        rc = subprocess.run(
            [dotnet_bin, "new", "sln", "--format", "sln", "--name", "Lwsmf", "--output", str(godot_dir)],
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            env=env,
            check=False,
        ).returncode
        if rc != 0:
            run_step(
                [dotnet_bin, "new", "sln", "--name", "Lwsmf", "--output", str(godot_dir)],
                env=env,
            )
        created = True
        run_step([dotnet_bin, "sln", str(sln), "add", str(godot_dir / "Lwsmf.csproj")], env=env)
    try:
        yield sln
    finally:
        if created:
            sln.unlink(missing_ok=True)
            slnx.unlink(missing_ok=True)


@contextmanager
def backup_files(paths: Sequence[Path]) -> Iterator[None]:
    """Snapshot existing files in memory and restore them verbatim on exit."""
    snapshots: list[tuple[Path, bytes | None]] = []
    for p in paths:
        snapshots.append((p, p.read_bytes() if p.is_file() else None))
    try:
        yield
    finally:
        for p, data in snapshots:
            try:
                if data is None:
                    p.unlink(missing_ok=True)
                else:
                    p.write_bytes(data)
            except OSError:
                pass


def build_media_overlay(repo_root: Path, overlay_dir: Path) -> Path:
    if overlay_dir.exists():
        shutil.rmtree(overlay_dir, ignore_errors=True)
    sf_dst = overlay_dir / "SystemFile"
    sf_dst.mkdir(parents=True, exist_ok=True)
    sf_src = repo_root / "work/all/SystemFile"
    if sf_src.is_dir():
        shutil.copytree(sf_src, sf_dst, dirs_exist_ok=True)
    return overlay_dir


def find_inno_setup(repo_root: Path = REPO_ROOT) -> tuple[Path | None, Path | None]:
    return toolchain_env.find_inno_setup(repo_root)

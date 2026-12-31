"""Shared helpers for LWSMF Windows, Android, and iOS Python packagers."""
from __future__ import annotations

import hashlib
import os
import queue
import re
import shutil
import signal
import subprocess
import sys
import tempfile
import threading
import time
from contextlib import contextmanager
from pathlib import Path
from typing import Any, Callable, Iterator, Sequence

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

_JVM_SECRET_RE = re.compile(
    r"(?i)(-D[^\s=]*(?:password|pass|proxyuser)[^\s=]*=)(?:\"[^\"]*\"|'[^']*'|[^\s]+)"
)
_LONG_PASS_OPTION_RE = re.compile(r"(?i)(--(?:ks-pass|key-pass)(?:=|\s+))(?:pass:)?[^\s]+")
_PASS_VALUE_RE = re.compile(r"(?i)\bpass:[^\s]+")
_URL_USERINFO_RE = re.compile(r"(?i)\b([a-z][a-z0-9+.-]*://)[^/@\s]+:[^/@\s]*@")

WINDOWS_APP_NAME = "妹相随～黑白世界的缤纷冒险～"
APP_LABEL_DEFAULT = "妹相随"


def move_dir_with_retry(src: Path, dst: Path, *, attempts: int = 8, delay: float = 0.25) -> None:
    """Move/replace a directory, retrying transient Windows share locks (winerror 5/32)."""
    for attempt in range(max(1, attempts)):
        try:
            os.replace(src, dst)
            return
        except PermissionError as exc:
            if os.name != "nt" or getattr(exc, "winerror", None) not in (5, 32) or attempt + 1 >= max(1, attempts):
                raise
            time.sleep(delay)


def redact_sensitive_text(value: str) -> str:
    """Redact credentials that can appear in command lines or tool output."""
    redacted = _JVM_SECRET_RE.sub(r"\1***", value)
    redacted = _LONG_PASS_OPTION_RE.sub(r"\1***", redacted)
    redacted = _PASS_VALUE_RE.sub("pass:***", redacted)
    return _URL_USERINFO_RE.sub(r"\1***:***@", redacted)


def redact_command(cmd: Sequence[str]) -> str:
    parts: list[str] = []
    redact_next = False
    for raw in cmd:
        arg = str(raw)
        if redact_next:
            parts.append("***")
            redact_next = False
            continue
        if arg.lower() in ("--ks-pass", "--key-pass"):
            parts.append(arg)
            redact_next = True
            continue
        parts.append(redact_sensitive_text(arg))
    return " ".join(parts)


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


def write_bytes_atomic(path: Path, data: bytes) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp_path: Path | None = None
    try:
        with tempfile.NamedTemporaryFile(
            mode="wb",
            dir=path.parent,
            prefix=f".{path.name}.",
            suffix=".tmp",
            delete=False,
        ) as handle:
            tmp_path = Path(handle.name)
            handle.write(data)
            handle.flush()
            os.fsync(handle.fileno())
        os.replace(tmp_path, path)
        tmp_path = None
    finally:
        if tmp_path is not None:
            tmp_path.unlink(missing_ok=True)


def write_text_atomic(path: Path, text: str) -> None:
    write_bytes_atomic(path, text.replace("\r\n", "\n").encode("utf-8"))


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
    tpl_dir = env_check.godot_templates_dir(repo_root)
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


def kill_process_tree(proc: subprocess.Popen[str]) -> None:
    """Terminate a process and all descendants, tolerating already-exited processes."""
    if proc.poll() is not None:
        return
    if os.name == "nt":
        try:
            subprocess.run(
                ["taskkill", "/F", "/T", "/PID", str(proc.pid)],
                stdin=subprocess.DEVNULL,
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
                timeout=10,
                check=False,
            )
        except (OSError, subprocess.SubprocessError):
            try:
                proc.kill()
            except OSError:
                pass
    else:
        try:
            os.killpg(proc.pid, signal.SIGKILL)
        except (ProcessLookupError, PermissionError, OSError):
            try:
                proc.kill()
            except ProcessLookupError:
                pass
    try:
        proc.wait(timeout=3.0)
    except subprocess.TimeoutExpired:
        proc.kill()
        try:
            proc.wait(timeout=2.0)
        except subprocess.TimeoutExpired:
            pass


def run_streaming_popen(
    cmd: Sequence[str],
    *,
    cwd: Path | None = None,
    env: dict[str, str] | None = None,
    timeout: float | None = None,
    on_line: Callable[[str], None] | None = None,
    on_interrupt: Callable[[], None] | None = None,
    interrupt_grace: float = 5.0,
    popen_fn: Callable[..., subprocess.Popen[str]] | None = None,
    kill_fn: Callable[[subprocess.Popen[str]], None] | None = None,
    queue_cls: type[queue.Queue[str | None]] | None = None,
) -> tuple[int, bool, bool]:
    """Run a subprocess with streaming line callback, timeout, and guaranteed tree cleanup.

    Returns ``(returncode, interrupted, timed_out)``.
    """
    popen_kwargs: dict[str, Any] = {}
    if os.name == "nt":
        popen_kwargs["creationflags"] = getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0)
    else:
        popen_kwargs["start_new_session"] = True

    active_popen = subprocess.Popen if popen_fn is None else popen_fn
    active_kill = kill_process_tree if kill_fn is None else kill_fn
    active_queue_cls = queue.Queue if queue_cls is None else queue_cls

    proc = active_popen(
        list(cmd),
        cwd=str(cwd) if cwd else None,
        env=env,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
        encoding="utf-8",
        errors="replace",
        bufsize=1,
        **popen_kwargs,
    )
    assert proc.stdout is not None
    line_q: queue.Queue[str | None] = active_queue_cls()

    def _reader() -> None:
        assert proc.stdout is not None
        try:
            for raw in proc.stdout:
                line_q.put(raw.rstrip("\r\n"))
        finally:
            line_q.put(None)

    thread = threading.Thread(target=_reader, daemon=True)
    thread.start()

    interrupted = False
    timed_out = False
    killed = False
    deadline = (time.monotonic() + timeout) if (timeout is not None and timeout > 0) else None
    try:
        eof = False
        while not eof:
            if deadline is not None and time.monotonic() >= deadline:
                timed_out = True
                active_kill(proc)
                killed = True
                break
            try:
                item = line_q.get(timeout=0.1)
            except queue.Empty:
                if proc.poll() is not None and not thread.is_alive():
                    eof = True
                continue
            if item is None:
                eof = True
                break
            if on_line is not None:
                on_line(item)
    except KeyboardInterrupt:
        interrupted = True
        if on_interrupt is not None:
            on_interrupt()
        if os.name != "nt" and proc.poll() is None:
            try:
                os.killpg(proc.pid, signal.SIGINT)
            except (ProcessLookupError, PermissionError, OSError):
                pass
        try:
            proc.wait(timeout=interrupt_grace)
        except subprocess.TimeoutExpired:
            active_kill(proc)
            killed = True
    finally:
        if not killed and proc.poll() is None:
            active_kill(proc)
        thread.join(timeout=1.5)
        if proc.stdout is not None:
            proc.stdout.close()

    while not interrupted and not timed_out:
        try:
            extra = line_q.get_nowait()
        except queue.Empty:
            break
        if extra is not None and on_line is not None:
            on_line(extra)

    if interrupted:
        return 130, True, False
    if timed_out:
        return 124, False, True
    try:
        rc = proc.wait(timeout=5.0)
    except subprocess.TimeoutExpired:
        active_kill(proc)
        rc = proc.wait(timeout=2.0)
    return rc, False, False


def run_step(
    cmd: Sequence[str],
    *,
    cwd: Path | None = None,
    env: dict[str, str] | None = None,
    log_path: Path | None = None,
    append_log: bool = False,
    check: bool = True,
    timeout: float | None = None,
) -> int:
    """Run a command streaming output directly to stdout and optionally mirroring to a log file."""
    if log_path is None:
        try:
            proc = subprocess.run(
                list(cmd),
                cwd=str(cwd) if cwd else None,
                env=env,
                timeout=timeout,
                check=False,
            )
            rc = proc.returncode
        except subprocess.TimeoutExpired as exc:
            if check:
                raise RuntimeError(f"command timed out after {exc.timeout}s: {redact_command(cmd)}") from exc
            return 124
        if check and rc != 0:
            raise RuntimeError(f"command failed (exit={rc}): {redact_command(cmd)}")
        return rc

    log_path.parent.mkdir(parents=True, exist_ok=True)
    mode = "a" if append_log else "w"
    with log_path.open(mode, encoding="utf-8", errors="replace") as log_file:
        def _emit(line: str) -> None:
            safe_line = redact_sensitive_text(line)
            sys.stdout.write(safe_line + "\n")
            sys.stdout.flush()
            log_file.write(safe_line + "\n")

        rc, _interrupted, timed_out = run_streaming_popen(
            cmd,
            cwd=cwd,
            env=env,
            timeout=timeout,
            on_line=_emit,
        )
    if check and timed_out:
        raise RuntimeError(f"command timed out after {timeout}s: {redact_command(cmd)}")
    if check and rc != 0:
        raise RuntimeError(f"command failed (exit={rc}): {redact_command(cmd)}")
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
    write_text_atomic(project_file, text)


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
        try:
            proc = subprocess.run(
                [icacls, win_target, "/setintegritylevel", "M", "/T"],
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
                env=env,
                timeout=30,
                check=False,
            )
            if proc.returncode == 0:
                print(f"INTEGRITY_OK {target}", flush=True)
                return
        except (OSError, subprocess.SubprocessError):
            pass
        time.sleep(1.0)
    user = os.environ.get("USERNAME") or os.environ.get("USER") or ""
    if user:
        try:
            subprocess.run(
                [icacls, win_target, "/grant", f"{user}:(OI)(CI)F"],
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
                env=env,
                timeout=30,
                check=False,
            )
        except (OSError, subprocess.SubprocessError):
            pass
    for _ in range(3):
        try:
            proc = subprocess.run(
                [icacls, win_target, "/setintegritylevel", "M", "/T"],
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
                env=env,
                timeout=30,
                check=False,
            )
            if proc.returncode == 0:
                print(f"INTEGRITY_OK {target}", flush=True)
                return
        except (OSError, subprocess.SubprocessError):
            pass
        time.sleep(1.0)
    print(f"WARN: unable to normalize NTFS integrity level for {target}", file=sys.stderr, flush=True)


@contextmanager
def temp_solution(repo_root: Path, dotnet_bin: str, env: dict[str, str] | None = None) -> Iterator[Path]:
    godot_dir = repo_root / "godot"
    sln = godot_dir / "Lwsmf.sln"
    slnx = godot_dir / "Lwsmf.slnx"
    if sln.is_file():
        yield sln
        return

    cleanup = [path for path in (sln, slnx) if not path.exists()]
    try:
        print("== creating temporary solution for Godot .NET export ==", flush=True)
        rc = subprocess.run(
            [dotnet_bin, "new", "sln", "--format", "sln", "--name", "Lwsmf", "--output", str(godot_dir)],
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            env=env,
            timeout=60,
            check=False,
        ).returncode
        if rc != 0:
            run_step(
                [dotnet_bin, "new", "sln", "--name", "Lwsmf", "--output", str(godot_dir)],
                env=env,
            )
        cleanup = [path for path in cleanup if path.is_file()]
        run_step([dotnet_bin, "sln", str(sln), "add", str(godot_dir / "Lwsmf.csproj")], env=env)
        yield sln
    finally:
        if sln in cleanup:
            sln.unlink(missing_ok=True)
        if slnx in cleanup:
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
        restore_errors: list[str] = []
        for p, data in snapshots:
            try:
                if data is None:
                    p.unlink(missing_ok=True)
                else:
                    write_bytes_atomic(p, data)
            except Exception as exc:  # noqa: BLE001 - restoration failure must be visible
                restore_errors.append(f"{p}: {exc}")
        if restore_errors:
            raise RuntimeError("failed to restore temporary files: " + "; ".join(restore_errors))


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

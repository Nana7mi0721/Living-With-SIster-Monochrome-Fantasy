#!/usr/bin/env python3
"""Fail-fast streaming Godot test runner with syntax pre-check and tree kill."""
from __future__ import annotations

import argparse
import os
import queue
import re
import shlex
import shutil
import signal
import subprocess
import sys
import tempfile
import threading
import time
from collections.abc import Callable
from pathlib import Path

TOOLS_DIR = Path(__file__).resolve().parent
if str(TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIR))

import toolchain_env  # noqa: E402

FATAL_LINE_PATTERNS = (
    re.compile(r"\bParse Error:"),
    re.compile(r"\bSCRIPT ERROR:"),
    re.compile(r"\bFailed to load script\b"),
    re.compile(r"\bCompile Error:"),
    re.compile(r"\bInvalid call\."),
    re.compile(r"\bASSERTION FAILED\b"),
    re.compile(r"\bUnhandled [Ee]xception\b"),
)

TSCN_GD_RE = re.compile(r'path="(res://[^"]+\.gd)"')
_JOB_EXIT_CODE = 124


def _repo_root() -> Path:
    return Path(__file__).resolve().parent.parent


def _normalize_tool_path(raw: str) -> str:
    val = raw.strip().strip('"').strip("'")
    if not val:
        return ""
    return toolchain_env.msys_to_native_path(val)


def _read_local_env(repo_root: Path) -> dict[str, str]:
    return toolchain_env.parse_local_env_sh(repo_root)


def _find_godot(repo_root: Path, explicit: str | None) -> str:
    if explicit:
        norm = _normalize_tool_path(explicit)
        if norm and Path(norm).exists():
            return norm
    found = toolchain_env.find_godot_bin(repo_root)
    if found:
        return found
    raise FileNotFoundError(
        "Godot binary not found; set GODOT env var or tools/local.env.sh"
    )


def prepare_isolated_user_env(
    temp_root: Path,
    base_env: dict[str, str],
    *,
    scrub_live_rng: bool = True,
) -> dict[str, str]:
    """Isolate Godot user://, config, and cache paths under temp_root."""
    env = dict(base_env)
    home_dir = temp_root / "home"
    app_dir = temp_root / "appdata"
    local_dir = temp_root / "localappdata"
    xdg_cfg = temp_root / "xdg_cfg"
    xdg_data = temp_root / "xdg_data"
    xdg_cache = temp_root / "xdg_cache"
    mac_godot = home_dir / "Library" / "Application Support" / "Godot"
    for d in (home_dir, app_dir, local_dir, xdg_cfg, xdg_data, xdg_cache, mac_godot):
        d.mkdir(parents=True, exist_ok=True)

    real_home_raw = (
        (base_env.get("USERPROFILE", "") if os.name == "nt" else "")
        or base_env.get("HOME", "")
        or str(Path.home())
    ).strip()
    real_home = Path(real_home_raw) if real_home_raw else Path.home()
    env.setdefault("NUGET_PACKAGES", str(real_home / ".nuget" / "packages"))
    env.setdefault("DOTNET_CLI_HOME", str(real_home))

    env["HOME"] = str(home_dir)
    env["USERPROFILE"] = str(home_dir)
    env["APPDATA"] = str(app_dir)
    env["LOCALAPPDATA"] = str(local_dir)
    env["XDG_CONFIG_HOME"] = str(xdg_cfg)
    env["XDG_DATA_HOME"] = str(xdg_data)
    env["XDG_CACHE_HOME"] = str(xdg_cache)
    if scrub_live_rng:
        env.pop("WOLF_LIVE_RNG", None)
    return env


def _child_env(repo_root: Path, *, temp_root: Path | None = None) -> dict[str, str]:
    local_env = toolchain_env.parse_local_env_sh(repo_root)
    dotnet = toolchain_env.find_dotnet_bin(repo_root, local_env=local_env)
    if dotnet and Path(dotnet).exists():
        env = toolchain_env.dotnet_subprocess_env(dotnet)
        env["DOTNET"] = dotnet
    else:
        env = os.environ.copy()
        env.setdefault("DOTNET_CLI_TELEMETRY_OPTOUT", "1")
        env.setdefault("DOTNET_NOLOGO", "1")
    # Prevent out-of-proc Roslyn compiler servers from holding inherited pipes open.
    env.setdefault("UseSharedCompilation", "false")
    env.setdefault("MSBUILDDISABLENODEREUSE", "1")
    env.setdefault("LWsmf_QUIET_HUD", "1")
    env.pop("WOLF_LIVE_RNG", None)
    if temp_root is not None:
        env = prepare_isolated_user_env(temp_root, env, scrub_live_rng=True)
    return env


def _discover_gd_scripts(project_dir: Path, targets: list[str], extra: list[str]) -> list[str]:
    scripts: list[str] = []
    seen: set[str] = set()
    tokens = targets + extra
    for idx, tok in enumerate(tokens):
        if tok == "--script" and idx + 1 < len(tokens):
            cand = tokens[idx + 1]
            if cand.endswith(".gd") and cand not in seen:
                seen.add(cand)
                scripts.append(cand)
        elif tok.endswith(".gd") and tok not in seen:
            seen.add(tok)
            scripts.append(tok)
        elif tok.endswith(".tscn"):
            rel = tok[len("res://") :] if tok.startswith("res://") else tok
            scene_path = (project_dir / rel).resolve()
            if scene_path.is_file():
                text = scene_path.read_text(encoding="utf-8", errors="replace")
                for match in TSCN_GD_RE.findall(text):
                    if match not in seen:
                        seen.add(match)
                        scripts.append(match)
    return scripts


if os.name == "nt":
    import ctypes
    from ctypes import wintypes as win

    _CREATE_SUSPENDED = 0x00000004
    _JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000
    _JOB_OBJECT_EXTENDED_LIMIT_INFORMATION = 9
    _TH32CS_SNAPTHREAD = 0x00000004
    _THREAD_SUSPEND_RESUME = 0x0002

    class _BasicLimits(ctypes.Structure):
        _fields_ = [
            ("PerProcessUserTimeLimit", win.LARGE_INTEGER),
            ("PerJobUserTimeLimit", win.LARGE_INTEGER),
            ("LimitFlags", win.DWORD),
            ("MinimumWorkingSetSize", ctypes.c_size_t),
            ("MaximumWorkingSetSize", ctypes.c_size_t),
            ("ActiveProcessLimit", win.DWORD),
            ("Affinity", ctypes.c_size_t),
            ("PriorityClass", win.DWORD),
            ("SchedulingClass", win.DWORD),
        ]

    class _ExtendedLimits(ctypes.Structure):
        _fields_ = [
            ("BasicLimitInformation", _BasicLimits),
            ("IoInfo", ctypes.c_ulonglong * 6),
            ("ProcessMemoryLimit", ctypes.c_size_t),
            ("JobMemoryLimit", ctypes.c_size_t),
            ("PeakProcessMemoryUsed", ctypes.c_size_t),
            ("PeakJobMemoryUsed", ctypes.c_size_t),
        ]

    class _ThreadEntry(ctypes.Structure):
        _fields_ = [
            ("dwSize", win.DWORD),
            ("cntUsage", win.DWORD),
            ("th32ThreadID", win.DWORD),
            ("th32OwnerProcessID", win.DWORD),
            ("tpBasePri", win.LONG),
            ("tpDeltaPri", win.LONG),
            ("dwFlags", win.DWORD),
        ]

    _kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    for _name, _result, _args in (
        ("CreateJobObjectW", win.HANDLE, [win.LPVOID, win.LPCWSTR]),
        ("SetInformationJobObject", win.BOOL, [win.HANDLE, ctypes.c_int, win.LPVOID, win.DWORD]),
        ("AssignProcessToJobObject", win.BOOL, [win.HANDLE, win.HANDLE]),
        ("TerminateJobObject", win.BOOL, [win.HANDLE, win.UINT]),
        ("CloseHandle", win.BOOL, [win.HANDLE]),
        ("CreateToolhelp32Snapshot", win.HANDLE, [win.DWORD, win.DWORD]),
        ("Thread32First", win.BOOL, [win.HANDLE, ctypes.POINTER(_ThreadEntry)]),
        ("Thread32Next", win.BOOL, [win.HANDLE, ctypes.POINTER(_ThreadEntry)]),
        ("OpenThread", win.HANDLE, [win.DWORD, win.BOOL, win.DWORD]),
        ("ResumeThread", win.DWORD, [win.HANDLE]),
    ):
        _fn = getattr(_kernel32, _name)
        _fn.restype, _fn.argtypes = _result, _args

    def _assign_windows_job(proc: subprocess.Popen[str]) -> int | None:
        job = _kernel32.CreateJobObjectW(None, None)
        if not job:
            return None
        limits = _ExtendedLimits()
        limits.BasicLimitInformation.LimitFlags = _JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        assigned = False
        try:
            if _kernel32.SetInformationJobObject(
                job, _JOB_OBJECT_EXTENDED_LIMIT_INFORMATION, ctypes.byref(limits), ctypes.sizeof(limits)
            ):
                assigned = _kernel32.AssignProcessToJobObject(job, proc._handle)
            return job if assigned else None
        finally:
            if not assigned:
                _kernel32.CloseHandle(job)

    def _resume_windows_child(proc: subprocess.Popen[str]) -> None:
        # Popen closes the primary thread handle. The suspended child cannot spawn before assignment.
        snapshot = _kernel32.CreateToolhelp32Snapshot(_TH32CS_SNAPTHREAD, 0)
        if snapshot == win.HANDLE(-1).value:
            raise ctypes.WinError(ctypes.get_last_error())
        try:
            entry = _ThreadEntry()
            entry.dwSize = ctypes.sizeof(entry)
            found = _kernel32.Thread32First(snapshot, ctypes.byref(entry))
            while found and entry.th32OwnerProcessID != proc.pid:
                found = _kernel32.Thread32Next(snapshot, ctypes.byref(entry))
            thread = _kernel32.OpenThread(_THREAD_SUSPEND_RESUME, False, entry.th32ThreadID) if found else None
            if not thread:
                if proc.poll() is not None:
                    return
                raise ctypes.WinError(ctypes.get_last_error())
            try:
                if _kernel32.ResumeThread(thread) == 0xFFFFFFFF:
                    raise ctypes.WinError(ctypes.get_last_error())
            finally:
                _kernel32.CloseHandle(thread)
        finally:
            _kernel32.CloseHandle(snapshot)


def _kill_process_tree(proc: subprocess.Popen[str], job: int | None = None) -> None:
    # A process group or job can outlive its leader, even after poll() has reaped it.
    if job is not None:
        try:
            _kernel32.TerminateJobObject(job, _JOB_EXIT_CODE)
        finally:
            _kernel32.CloseHandle(job)
    elif os.name == "nt":
        try:
            subprocess.run(
                ["taskkill", "/F", "/T", "/PID", str(proc.pid)],
                stdin=subprocess.DEVNULL,
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
                timeout=1.0,
                check=False,
            )
        except (OSError, subprocess.SubprocessError):
            pass
    else:
        try:
            os.killpg(proc.pid, signal.SIGTERM)
            time.sleep(0.1)
            os.killpg(proc.pid, signal.SIGKILL)
        except (ProcessLookupError, PermissionError):
            pass
    if proc.poll() is None:
        try:
            if job is None:
                proc.kill()
            proc.wait(timeout=0.5)
        except (OSError, subprocess.TimeoutExpired):
            try:
                proc.kill()
                proc.wait(timeout=0.2)
            except (OSError, subprocess.TimeoutExpired):
                pass


def match_fatal_line(line: str) -> str | None:
    """Return a formatted fatal reason when line matches FATAL_LINE_PATTERNS."""
    for pat in FATAL_LINE_PATTERNS:
        if pat.search(line):
            return f"fatal error matched ({pat.pattern}): {line}"
    return None


def _run_process(
    cmd: list[str],
    *,
    env: dict[str, str],
    timeout_sec: float,
    on_line: Callable[[str], float | None],
) -> tuple[int, list[str], str | None]:
    """Stream merged output. The first grace duration requested by on_line starts a second deadline."""
    popen_kwargs: dict[str, object] = {}
    if os.name == "nt":
        popen_kwargs["creationflags"] = subprocess.CREATE_NEW_PROCESS_GROUP | _CREATE_SUSPENDED
    else:
        popen_kwargs["start_new_session"] = True

    line_q: queue.Queue[str] = queue.Queue()
    stop_reading = threading.Event()
    lines: list[str] = []
    deadline = time.monotonic() + timeout_sec if timeout_sec > 0 else float("inf")
    grace_deadline = float("inf")
    stopped = None
    job = None
    thread = None
    proc = subprocess.Popen(
        cmd,
        stdin=subprocess.DEVNULL,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
        encoding="utf-8",
        errors="replace",
        bufsize=1,
        env=env,
        **popen_kwargs,
    )

    def _reader() -> None:
        # Only the reader may close this stream: close() can block on a pending buffered read.
        assert proc.stdout is not None
        with proc.stdout:
            for raw in proc.stdout:
                if stop_reading.is_set():
                    break
                line_q.put(raw.rstrip("\r\n"))

    try:
        if os.name == "nt" and isinstance(getattr(proc, "_handle", None), int):
            job = _assign_windows_job(proc)
            _resume_windows_child(proc)
        thread = threading.Thread(target=_reader, daemon=True)
        thread.start()
        # EOF and leader exit are independent when a descendant inherits the pipe.
        while proc.poll() is None:
            now = time.monotonic()
            remaining = min(deadline, grace_deadline) - now
            if remaining <= 0:
                stopped = "timeout" if deadline <= grace_deadline else "grace"
                break
            try:
                line = line_q.get(timeout=min(0.05, remaining))
            except queue.Empty:
                continue
            lines.append(line)
            grace = on_line(line)
            if grace is not None and grace_deadline == float("inf"):
                grace_deadline = time.monotonic() + grace
    finally:
        if job is None:
            _kill_process_tree(proc)
        else:
            _kill_process_tree(proc, job)
        if thread is not None and thread.ident is not None:
            thread.join(timeout=0.5)
            stop_reading.set()
        elif proc.stdout is not None:
            proc.stdout.close()

    while True:
        try:
            line = line_q.get_nowait()
        except queue.Empty:
            break
        lines.append(line)
        on_line(line)

    if proc.returncode is None or thread.is_alive():
        return 124, lines, "incomplete cleanup"
    if stopped is not None and proc.returncode != 0:
        # An independent failure can race the deadline or a SIGTERM handler.
        killed_codes = (_JOB_EXIT_CODE,) if os.name == "nt" else (-signal.SIGTERM, -signal.SIGKILL)
        if proc.returncode not in killed_codes:
            stopped = None
    return proc.returncode, lines, stopped


def _stream_run(
    cmd: list[str],
    *,
    env: dict[str, str],
    timeout_sec: float,
    error_grace_sec: float,
    detect_fatal: bool = True,
) -> tuple[int, list[str], str | None]:
    fatal_reason: str | None = None

    def on_line(line: str) -> float | None:
        nonlocal fatal_reason
        if detect_fatal and fatal_reason is None:
            fatal_reason = match_fatal_line(line)
            if fatal_reason is not None:
                return error_grace_sec
        return None

    rc, lines, stopped = _run_process(cmd, env=env, timeout_sec=timeout_sec, on_line=on_line)
    if stopped == "timeout":
        return 124, lines, f"timeout after {timeout_sec:.1f}s"
    if fatal_reason is not None:
        return 1, lines, fatal_reason
    return rc, lines, stopped


def _write_log(log_path: Path | None, lines: list[str]) -> None:
    if log_path is None:
        return
    log_path.parent.mkdir(parents=True, exist_ok=True)
    log_path.write_text("\n".join(lines) + ("\n" if lines else ""), encoding="utf-8")


def _print_tail(lines: list[str], tail_lines: int = 40) -> None:
    snippet = lines[-tail_lines:] if len(lines) > tail_lines else lines
    for line in snippet:
        print(line, flush=True)


def parse_args(argv: list[str]) -> tuple[argparse.Namespace, list[str]]:
    parser = argparse.ArgumentParser(
        description="Run a Godot scene/script fail-fast with streaming error detection.",
    )
    parser.add_argument("target", nargs="?", help="Scene or script path (e.g. res://tests_gd/Foo.tscn)")
    parser.add_argument("--godot", default=None, help="Override Godot executable path")
    parser.add_argument("--project", default=None, help="Godot project path (default: <repo>/godot)")
    parser.add_argument("--timeout", type=float, default=60.0, help="Wall-clock timeout in seconds (0 disables)")
    parser.add_argument("--quit-after", type=int, default=300, help="Pass --quit-after N for scene runs (0 disables)")
    parser.add_argument("--error-grace", type=float, default=1.5, help="Grace window before killing tree after fatal log")
    parser.add_argument("--marker", action="append", default=[], help="Required output substring (repeatable)")
    parser.add_argument("--log", default=None, help="Write captured stdout/stderr to this file")
    parser.add_argument("--windowed", action="store_true", help="Run without --headless")
    parser.add_argument("--rendering-driver", default=None, help="Godot rendering driver (e.g. opengl3)")
    parser.add_argument("--no-check-only", action="store_true", help="Skip GDScript --check-only preflight")
    parser.add_argument("--quiet-pass", action="store_true", help="Suppress full output on success")
    parser.add_argument("--keep-temp", action="store_true", help="Keep isolated temporary user:// directory")
    parser.add_argument("--user-dir", default=None, help="Explicit isolated temp root directory (caller-managed)")
    return parser.parse_known_args(argv)


def main(argv: list[str] | None = None) -> int:
    raw_argv = list(sys.argv[1:] if argv is None else argv)
    extra_after_sep: list[str] = []
    if "--" in raw_argv:
        sep_idx = raw_argv.index("--")
        extra_after_sep = raw_argv[sep_idx + 1 :]
        raw_argv = raw_argv[:sep_idx]

    args, unknown_args = parse_args(raw_argv)
    extra_args = unknown_args + extra_after_sep
    repo_root = _repo_root()
    project_dir = Path(args.project).resolve() if args.project else (repo_root / "godot")
    log_path = Path(args.log) if args.log else None

    try:
        godot_bin = _find_godot(repo_root, args.godot)
    except FileNotFoundError as exc:
        print(f"RUN_GODOT_TEST_FAIL: {exc}", file=sys.stderr)
        return 2

    owns_temp = args.user_dir is None
    if args.user_dir:
        temp_root = Path(args.user_dir).resolve()
        temp_root.mkdir(parents=True, exist_ok=True)
    else:
        temp_root = Path(tempfile.mkdtemp(prefix="lwsmf_godot_test_"))

    prev_sigterm = None
    has_sigterm = hasattr(signal, "SIGTERM") and threading.current_thread() is threading.main_thread()
    if has_sigterm:
        def _on_sigterm(signum: int, _frame: object) -> None:
            raise SystemExit(128 + signum)
        prev_sigterm = signal.signal(signal.SIGTERM, _on_sigterm)

    try:
        env = _child_env(repo_root, temp_root=temp_root)
        targets = [args.target] if args.target else []
        is_import_mode = "--import" in extra_args

        if not args.no_check_only and not is_import_mode:
            for script_res in _discover_gd_scripts(project_dir, targets, extra_args):
                chk_cmd = [
                    godot_bin,
                    "--headless",
                    "--path",
                    str(project_dir),
                    "--check-only",
                    "--script",
                    script_res,
                ]
                chk_rc, chk_lines, chk_err = _stream_run(
                    chk_cmd, env=env, timeout_sec=15.0, error_grace_sec=0.5, detect_fatal=True
                )
                if chk_rc != 0 or chk_err is not None:
                    _write_log(log_path, chk_lines)
                    print(
                        f"RUN_GODOT_TEST_FAIL stage=check-only script={script_res} rc={chk_rc} reason={chk_err}",
                        file=sys.stderr,
                    )
                    _print_tail(chk_lines)
                    return 1

        cmd = [godot_bin]
        if args.rendering_driver:
            cmd.extend(["--rendering-driver", args.rendering_driver])
        elif not args.windowed:
            cmd.append("--headless")
        cmd.extend(["--path", str(project_dir)])
        if args.quit_after > 0 and not is_import_mode:
            cmd.extend(["--quit-after", str(args.quit_after)])
        cmd.extend(extra_args)
        cmd.extend(targets)

        rc, lines, reason = _stream_run(
            cmd,
            env=env,
            timeout_sec=args.timeout,
            error_grace_sec=args.error_grace,
            detect_fatal=not is_import_mode,
        )
        _write_log(log_path, lines)

        joined = "\n".join(lines)
        missing_markers = [m for m in args.marker if m not in joined]
        if reason is not None or rc != 0 or missing_markers:
            detail = reason or (f"missing marker(s): {', '.join(missing_markers)}" if missing_markers else f"exit={rc}")
            print(
                f"RUN_GODOT_TEST_FAIL cmd={shlex.join(cmd)} rc={rc} reason={detail}",
                file=sys.stderr,
            )
            _print_tail(lines)
            return rc if rc != 0 else 1

        if not args.quiet_pass:
            for line in lines:
                print(line)
        return 0
    finally:
        if has_sigterm and prev_sigterm is not None:
            signal.signal(signal.SIGTERM, prev_sigterm)
        if owns_temp:
            if args.keep_temp:
                print(f"RUN_GODOT_TEST_TEMP={temp_root}", file=sys.stderr)
            else:
                shutil.rmtree(temp_root, ignore_errors=True)


if __name__ == "__main__":
    sys.exit(main())

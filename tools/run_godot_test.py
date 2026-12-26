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


def _kill_process_tree(proc: subprocess.Popen[str]) -> None:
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


def match_fatal_line(line: str) -> str | None:
    """Return a formatted fatal reason when line matches FATAL_LINE_PATTERNS."""
    for pat in FATAL_LINE_PATTERNS:
        if pat.search(line):
            return f"fatal error matched ({pat.pattern}): {line}"
    return None


def _stream_run(
    cmd: list[str],
    *,
    env: dict[str, str],
    timeout_sec: float,
    error_grace_sec: float,
    detect_fatal: bool = True,
) -> tuple[int, list[str], str | None]:
    popen_kwargs: dict[str, object] = {}
    if os.name == "nt":
        popen_kwargs["creationflags"] = getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0)
    else:
        popen_kwargs["start_new_session"] = True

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
    line_q: queue.Queue[str | None] = queue.Queue()

    def _reader() -> None:
        assert proc.stdout is not None
        try:
            for raw in proc.stdout:
                line_q.put(raw.rstrip("\r\n"))
        finally:
            line_q.put(None)

    thread = threading.Thread(target=_reader, daemon=True)
    thread.start()

    lines: list[str] = []
    start = time.monotonic()
    fatal_reason: str | None = None
    fatal_at: float | None = None
    timed_out = False
    eof = False

    try:
        while not eof:
            now = time.monotonic()
            if timeout_sec > 0 and (now - start) >= timeout_sec:
                timed_out = True
                _kill_process_tree(proc)
                break
            if fatal_at is not None and (now - fatal_at) >= error_grace_sec:
                _kill_process_tree(proc)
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

            lines.append(item)
            if detect_fatal and fatal_reason is None:
                matched = match_fatal_line(item)
                if matched is not None:
                    fatal_reason = matched
                    fatal_at = time.monotonic()
    except BaseException:
        _kill_process_tree(proc)
        raise
    finally:
        thread.join(timeout=1.5)
        if proc.stdout is not None:
            proc.stdout.close()
    while True:
        try:
            extra = line_q.get_nowait()
        except queue.Empty:
            break
        if extra is not None:
            lines.append(extra)
            if detect_fatal and fatal_reason is None:
                matched = match_fatal_line(extra)
                if matched is not None:
                    fatal_reason = matched

    try:
        rc = proc.wait(timeout=5.0)
    except subprocess.TimeoutExpired:
        _kill_process_tree(proc)
        rc = proc.wait(timeout=2.0)
    if timed_out:
        return 124, lines, f"timeout after {timeout_sec:.1f}s"
    if fatal_reason is not None:
        return 1, lines, fatal_reason
    return rc, lines, None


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

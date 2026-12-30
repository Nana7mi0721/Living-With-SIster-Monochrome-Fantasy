#!/usr/bin/env python3
"""Run Godot headless import/export with isolated settings and hang recovery."""
from __future__ import annotations

import argparse
import hashlib
import os
import queue  # noqa: F401
import re
import shlex
import shutil
import signal
import stat
import subprocess
import sys
import tempfile
import threading
import time
from pathlib import Path
from typing import NamedTuple

TOOLS_DIR = Path(__file__).resolve().parent
MOBILE_DIR = TOOLS_DIR / "mobile"
for _p in (str(TOOLS_DIR), str(MOBILE_DIR)):
    if _p not in sys.path:
        sys.path.insert(0, _p)

import env_check  # noqa: E402
import run_godot_test  # noqa: E402

ANSI_RE = re.compile(r"\x1b\[[0-9;]*m")
EDITOR_SHUTDOWN_RE = re.compile(
    r'ERROR: EditorSettings not instantiated yet when getting setting '
    r'"export/android/(android_sdk_path|shutdown_adb_on_exit)"\.?'
)
IMPORT_DONE_RE = re.compile(r'\[ DONE \]\s+loading_editor_layout')
EXPORT_DONE_RE = re.compile(r'\[ DONE \]\s+(?:savepack|export)')
EXPORT_ERROR_RE = re.compile(r"\b(?:error(?:\s+[a-z]+\d+)?|fatal):", re.IGNORECASE)
EXPORT_FATAL_PATTERNS = (
    re.compile(r"no solution file was found"),
    re.compile(r"Sdk not found"),
    re.compile(r"Export \.NET Project: Failed"),
    re.compile(r"\bCannot export\b"),
    re.compile(r"\bERROR:\s+Failed to export\b"),
    re.compile(r"\bERROR:\s+Project export for preset\b"),
    re.compile(r"ERROR:\s+导出:"),
    re.compile(r"\bBUILD FAILED\b"),
    re.compile(r"\bSCRIPT ERROR:"),
    re.compile(r"\bParse Error:"),
)
MSBUILD_ERROR_LINE_RE = re.compile(r"(?:error[: ]|Undefined symbols|FAILED|symbol\(s\) not found)")
ANDROID_SETTING_KEYS = (
    "export/android/android_sdk_path",
    "export/android/java_sdk_path",
    "export/android/debug_keystore",
    "export/android/debug_keystore_user",
    "export/android/debug_keystore_pass",
)


def _consistent_android_sdk_env(base_env: dict[str, str]) -> str:
    for key in ("ANDROID_HOME", "ANDROID_SDK_ROOT"):
        raw = base_env.get(key, "").strip()
        if raw and Path(raw).is_dir():
            return raw
    return ""


def _resolve_dotnet_exe(raw_dotnet: str | None, repo_root: Path) -> str:
    """Resolve an executable dotnet binary, normalizing MSYS paths and missing .exe on Windows."""
    local_env = run_godot_test._read_local_env(repo_root)
    candidates = [
        raw_dotnet or "",
        os.environ.get("DOTNET", ""),
        os.environ.get("DOTNET_BIN", ""),
        local_env.get("DOTNET", ""),
    ]
    for raw in candidates:
        norm = run_godot_test._normalize_tool_path(raw)
        if not norm:
            continue
        p = Path(norm)
        if not p.is_file() and os.name == "nt" and not norm.lower().endswith(".exe"):
            exe_p = Path(norm + ".exe")
            if exe_p.is_file():
                p = exe_p
        if p.is_file():
            return str(p)
    found = shutil.which("dotnet")
    return found or ""


def _link_or_copy_dir(src: Path, dst: Path) -> None:
    if not src.exists() or dst.exists():
        return
    dst.parent.mkdir(parents=True, exist_ok=True)
    if os.name == "nt":
        # Directory junctions work without Administrator or Developer Mode on Windows.
        res = subprocess.run(
            ["cmd", "/c", "mklink", "/J", str(dst), str(src)],
            stdin=subprocess.DEVNULL,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            timeout=15,
            check=False,
        )
        if res.returncode == 0 and dst.exists():
            return
    try:
        os.symlink(src, dst, target_is_directory=True)
    except OSError:
        shutil.copytree(src, dst, dirs_exist_ok=True)


def _prepare_isolated_config(
    temp_root: Path,
    base_env: dict[str, str],
    *,
    preserve_templates: bool,
) -> dict[str, str]:
    """Build isolated Godot config dirs so host network/proxy/ADB settings cannot stall exit."""
    # Read host Android SDK/keystore settings before replacing APPDATA/XDG_CONFIG_HOME.
    android_settings: dict[str, str] = {}
    for key in ANDROID_SETTING_KEYS:
        val = env_check.godot_editor_setting(key)
        if val:
            android_settings[key] = val

    env = dict(base_env)
    android_sdk = _consistent_android_sdk_env(base_env)
    if android_sdk:
        env["ANDROID_HOME"] = android_sdk
        env["ANDROID_SDK_ROOT"] = android_sdk
        android_settings["export/android/android_sdk_path"] = android_sdk
    if sys.platform == "darwin":
        real_home = Path(base_env.get("HOME", "").strip() or str(Path.home()))
        env.setdefault("NUGET_PACKAGES", str(real_home / ".nuget/packages"))
        env.setdefault("DOTNET_CLI_HOME", str(real_home))
    env = run_godot_test.prepare_isolated_user_env(temp_root, env, scrub_live_rng=True)

    host_godot_data: Path | None = None
    if sys.platform == "darwin":
        real_home = Path(base_env.get("HOME", "").strip() or str(Path.home()))
        host_godot_data = real_home / "Library/Application Support/Godot"
        darwin_home = Path(env["HOME"])
        godot_cfg_dir = darwin_home / "Library/Application Support/Godot"
        target_data_dir = godot_cfg_dir
        if (real_home / ".nuget/NuGet").is_dir():
            _link_or_copy_dir(real_home / ".nuget/NuGet", darwin_home / ".nuget/NuGet")
        if (real_home / ".dotnet").is_dir():
            _link_or_copy_dir(real_home / ".dotnet", darwin_home / ".dotnet")
    elif os.name == "nt":
        host_appdata = base_env.get("APPDATA", "").strip() or str(Path.home() / "AppData/Roaming")
        host_godot_data = Path(host_appdata) / "Godot"
        godot_cfg_dir = Path(env["APPDATA"]) / "Godot"
        target_data_dir = godot_cfg_dir
    else:
        host_xdg = base_env.get("XDG_DATA_HOME", "").strip() or str(Path.home() / ".local/share")
        host_godot_data = Path(host_xdg) / "godot"
        godot_cfg_dir = Path(env["XDG_CONFIG_HOME"]) / "godot"
        target_data_dir = Path(env["XDG_DATA_HOME"]) / "godot"
    godot_cfg_dir.mkdir(parents=True, exist_ok=True)

    if preserve_templates and host_godot_data is not None and host_godot_data.is_dir():
        for sub in ("export_templates", "keystores"):
            _link_or_copy_dir(host_godot_data / sub, target_data_dir / sub)

    lines = [
        '[gd_resource type="EditorSettings" format=3]',
        "",
        "[resource]",
        "network/connection/network_mode = 0",
        "network/connection/check_for_updates = 0",
        "export/android/shutdown_adb_on_exit = false",
    ]
    for key, val in android_settings.items():
        escaped = val.replace("\\", "/").replace('"', '\\"').replace("\r", "").replace("\n", "")
        lines.append(f'{key} = "{escaped}"')
    (godot_cfg_dir / "editor_settings-4.7.tres").write_text("\n".join(lines) + "\n", encoding="utf-8")
    return env


class _FileStamp(NamedTuple):
    size: int
    mtime_ns: int
    digest: bytes

    def fresh_since(self, old: _FileStamp | None) -> bool:
        return self.size > 0 and (
            old is None
            or self.mtime_ns > old.mtime_ns
            or self.size != old.size
            or self.digest != old.digest
        )


def _snapshot_output(path: Path) -> dict[Path, _FileStamp]:
    try:
        info = path.stat()
    except FileNotFoundError:
        return {}
    if stat.S_ISDIR(info.st_mode):
        # The iOS export target is an Xcode project directory.
        files = {}
        for child in path.iterdir():
            if not child.is_symlink():
                files.update(_snapshot_output(child))
        return files
    if not stat.S_ISREG(info.st_mode):
        return {}

    # Hash small files in full and bound I/O on multi-gigabyte packs.
    block = 64 * 1024
    with path.open("rb") as stream:
        digest = hashlib.sha256(stream.read(block))
        if info.st_size > block:
            stream.seek(max(block, info.st_size - block))
            digest.update(stream.read(block))
    return {path: _FileStamp(info.st_size, info.st_mtime_ns, digest.digest())}


def _expected_outputs_ready(before: dict[Path, dict[Path, _FileStamp]]) -> bool:
    if not before:
        return False
    for path, previous in before.items():
        current = _snapshot_output(path)
        if not any(stamp.fresh_since(previous.get(file)) for file, stamp in current.items()):
            return False
    return True


def _has_export_fatal(lines: list[str], *, strict_errors: bool = False) -> str | None:
    for raw in lines:
        line = ANSI_RE.sub("", raw).strip()
        for pat in EXPORT_FATAL_PATTERNS:
            if pat.search(line):
                return f"fatal export line ({pat.pattern}): {line}"
        if strict_errors and EXPORT_ERROR_RE.search(line) and not EDITOR_SHUTDOWN_RE.fullmatch(line):
            return f"fatal export line: {line}"
    return None


def _run_with_teardown_guard(
    cmd: list[str],
    *,
    env: dict[str, str],
    mode: str,
    timeout_sec: float,
    shutdown_grace_sec: float,
    expect_files: list[Path],
    quiet: bool,
) -> tuple[int, list[str], str]:
    try:
        before = {path: _snapshot_output(path) for path in expect_files} if mode == "export" else {}
    except OSError:
        return 1, [], "could not snapshot expected export outputs"

    completed = False
    teardown_after_completion = False

    def on_line(raw: str) -> float | None:
        nonlocal completed, teardown_after_completion
        if not quiet:
            print(raw, flush=True)
        line = ANSI_RE.sub("", raw).strip()
        if mode == "export" and EXPORT_DONE_RE.fullmatch(line):
            completed = True
            return None
        if mode == "import" and IMPORT_DONE_RE.fullmatch(line):
            completed = True
        else:
            shutdown = EDITOR_SHUTDOWN_RE.fullmatch(line)
            if line != "export/android/shutdown_adb_on_exit" and not (
                shutdown and shutdown.group(1) == "shutdown_adb_on_exit"
            ):
                return None
            teardown_after_completion = completed
        return shutdown_grace_sec if shutdown_grace_sec > 0 else None

    rc, lines, stopped = run_godot_test._run_process(
        cmd, env=env, timeout_sec=timeout_sec, on_line=on_line
    )
    fatal = _has_export_fatal(lines, strict_errors=mode == "export")
    if rc != 0 and stopped is None:
        return rc, lines, fatal or f"exit={rc}"
    if fatal is not None:
        return 1, lines, fatal
    if stopped == "incomplete cleanup":
        return 124, lines, stopped

    try:
        fresh = _expected_outputs_ready(before)
    except OSError:
        return 1, lines, "could not verify expected export outputs"

    if stopped is not None:
        import_done = mode == "import" and completed and stopped == "grace"
        export_done = mode == "export" and teardown_after_completion and fresh
        if import_done or export_done:
            print(
                f"WARN: Godot hung during exit teardown after completing ({mode}); terminated cleanly.",
                file=sys.stderr,
            )
            return 0, lines, ""
        if stopped == "timeout":
            return 124, lines, f"timeout after {timeout_sec:.1f}s"
        return 124, lines, "teardown hang without verified completion or fresh outputs"

    if before and not fresh:
        return 1, lines, "expected export output missing, empty, or unchanged after Godot exited"
    return 0, lines, ""


def _host_msbuild_log_roots(base_env: dict[str, str]) -> list[Path]:
    if sys.platform == "darwin":
        real_home = Path(base_env.get("HOME", "").strip() or str(Path.home()))
        return [real_home / "Library/Application Support/Godot/mono/build_logs"]
    if os.name == "nt":
        host_appdata = base_env.get("APPDATA", "").strip() or str(Path.home() / "AppData/Roaming")
        return [Path(host_appdata) / "Godot/mono/build_logs"]
    host_cfg = base_env.get("XDG_CONFIG_HOME", "").strip() or str(Path.home() / ".config")
    host_data = base_env.get("XDG_DATA_HOME", "").strip() or str(Path.home() / ".local/share")
    return [Path(host_cfg) / "godot/mono/build_logs", Path(host_data) / "godot/mono/build_logs"]


def _collect_msbuild_diagnostics(
    temp_root: Path,
    extra_roots: list[Path] | None = None,
    *,
    min_mtime: float = 0.0,
    tail_lines: int = 80,
    max_error_lines: int = 120,
) -> list[str]:
    candidates: list[tuple[float, Path]] = []
    if temp_root.is_dir():
        for p in temp_root.rglob("msbuild_log.txt"):
            if p.is_file():
                candidates.append((p.stat().st_mtime, p))
    for root in extra_roots or ():
        if not root.is_dir():
            continue
        for p in root.rglob("msbuild_log.txt"):
            if not p.is_file():
                continue
            mtime = p.stat().st_mtime
            if mtime >= min_mtime:
                candidates.append((mtime, p))
    if not candidates:
        return []

    candidates.sort(key=lambda item: item[0], reverse=True)
    _, latest = candidates[0]
    raw_lines = latest.read_text(encoding="utf-8", errors="replace").splitlines()
    if not raw_lines:
        return [f"=== msbuild_log diagnostics ({latest}): empty file ==="]

    error_lines = [line for line in raw_lines if MSBUILD_ERROR_LINE_RE.search(line)]
    if len(error_lines) > max_error_lines:
        error_lines = error_lines[-max_error_lines:]
    tail = raw_lines[-tail_lines:] if tail_lines > 0 else []

    out: list[str] = [f"=== msbuild_log diagnostics ({latest}) ==="]
    if error_lines:
        out.append(f"--- key error lines ({len(error_lines)}) ---")
        out.extend(error_lines)
    out.append(f"--- tail {len(tail)} lines ---")
    out.extend(tail)
    out.append("=== end msbuild_log diagnostics ===")
    return out


def parse_args(argv: list[str] | None = None) -> tuple[argparse.Namespace, list[str]]:
    parser = argparse.ArgumentParser(description="Run headless Godot import/export cleanly.")
    parser.add_argument("--godot", default=None, help="Godot console executable path")
    parser.add_argument("--dotnet", default=None, help="Override dotnet executable to enforce DOTNET_ROOT/PATH")
    parser.add_argument("--project", default=None, help="Godot project directory")
    parser.add_argument("--mode", choices=("import", "export"), default="export")
    parser.add_argument("--timeout", type=float, default=300.0)
    parser.add_argument("--shutdown-grace", type=float, default=10.0)
    parser.add_argument("--preserve-templates", action="store_true")
    parser.add_argument("--expect-file", action="append", default=[])
    parser.add_argument("--log", default=None)
    parser.add_argument("--quiet", action="store_true")
    return parser.parse_known_args(argv)


def main(argv: list[str] | None = None) -> int:
    raw_argv = list(sys.argv[1:] if argv is None else argv)
    extra_after_sep: list[str] = []
    if "--" in raw_argv:
        sep = raw_argv.index("--")
        extra_after_sep = raw_argv[sep + 1 :]
        raw_argv = raw_argv[:sep]

    args, unknown = parse_args(raw_argv)
    extra_args = unknown + extra_after_sep
    repo_root = Path(__file__).resolve().parents[1]
    project_dir = Path(args.project).resolve() if args.project else (repo_root / "godot")
    godot_bin = run_godot_test._find_godot(repo_root, args.godot)
    dotnet_bin = _resolve_dotnet_exe(args.dotnet, repo_root)

    env = os.environ.copy()
    if dotnet_bin:
        dotnet_dir = str(Path(dotnet_bin).resolve().parent)
        env["DOTNET"] = dotnet_bin
        env["DOTNET_ROOT"] = dotnet_dir
        env["PATH"] = dotnet_dir + os.pathsep + env.get("PATH", "")
    env["UseSharedCompilation"] = "false"
    env["MSBUILDDISABLENODEREUSE"] = "1"
    env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
    env["DOTNET_NOLOGO"] = "1"

    cmd = [godot_bin, "--headless", "--path", str(project_dir)]
    if args.mode == "import" and "--import" not in extra_args:
        cmd.extend(["--import", "--quit"])
    else:
        cmd.extend(extra_args)

    expect_files = [Path(p) for p in args.expect_file]
    log_path = Path(args.log) if args.log else None
    host_log_roots = _host_msbuild_log_roots(env)
    run_started_epoch = time.time() - 2.0

    prev_sigterm = None
    has_sigterm = hasattr(signal, "SIGTERM") and threading.current_thread() is threading.main_thread()
    if has_sigterm:
        def _on_sigterm(signum: int, _frame: object) -> None:
            raise SystemExit(128 + signum)
        prev_sigterm = signal.signal(signal.SIGTERM, _on_sigterm)

    try:
        with tempfile.TemporaryDirectory(prefix="lwsmf_godot_headless_") as tmp:
            isolated_env = _prepare_isolated_config(
                Path(tmp),
                env,
                preserve_templates=args.preserve_templates,
            )
            rc, lines, reason = _run_with_teardown_guard(
                cmd,
                env=isolated_env,
                mode=args.mode,
                timeout_sec=args.timeout,
                shutdown_grace_sec=args.shutdown_grace,
                expect_files=expect_files,
                quiet=args.quiet,
            )
            if rc != 0:
                diag_lines = _collect_msbuild_diagnostics(
                    Path(tmp),
                    extra_roots=[project_dir / ".godot/mono/build_logs", *host_log_roots],
                    min_mtime=run_started_epoch,
                )
                for diag_line in diag_lines:
                    print(diag_line, file=sys.stderr, flush=True)
                lines.extend(diag_lines)
    finally:
        if has_sigterm and prev_sigterm is not None:
            signal.signal(signal.SIGTERM, prev_sigterm)

    if log_path is not None:
        log_path.parent.mkdir(parents=True, exist_ok=True)
        log_path.write_text("\n".join(lines) + ("\n" if lines else ""), encoding="utf-8")

    if rc != 0:
        print(f"RUN_GODOT_HEADLESS_FAIL cmd={shlex.join(cmd)} rc={rc} reason={reason}", file=sys.stderr)
    return rc


if __name__ == "__main__":
    raise SystemExit(main())

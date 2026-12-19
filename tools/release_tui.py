#!/usr/bin/env python3
"""Interactive TUI & CLI release packager for LWSMF (Windows / Android / iOS).

Uses true-lossless WebP + WOLFDLT2 Modes 1-3 delta compression (`--lossless --delta`)
as the default release media baseline.
"""
from __future__ import annotations

import argparse
import dataclasses
import getpass
import hashlib
import io
import json
import os
import plistlib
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
import urllib.request
import zipfile
from dataclasses import dataclass
from pathlib import Path
from typing import Any

TOOLS_DIR = Path(__file__).resolve().parent
REPO_ROOT = TOOLS_DIR.parent
MOBILE_DIR = TOOLS_DIR / "mobile"
for _p in (str(TOOLS_DIR), str(MOBILE_DIR)):
    if _p not in sys.path:
        sys.path.insert(0, _p)

import env_check  # noqa: E402
import github_ios_ci  # noqa: E402
import ios_inject_data  # noqa: E402
import pack_media  # noqa: E402
import toolchain_env  # noqa: E402

try:
    from rich import box
    from rich.console import Console
    from rich.panel import Panel
    from rich.rule import Rule
    from rich.table import Table

    HAS_RICH = True
except ImportError:  # pragma: no cover - graceful fallback without rich
    HAS_RICH = False
    Console = None  # type: ignore[assignment]

CONFIG_PATH = REPO_ROOT / "work/out/release_tui_config.json"
LOG_DIR = REPO_ROOT / "work/out/release_tui_logs"
PUBLISH_FILES = toolchain_env.PUBLISH_FILES
VALID_MEDIA_MODES = ("lossless", "copy")
VALID_ANDROID_MODES = ("debug", "release")
SECRET_CONFIG_FIELDS = frozenset({"android_ks_pass", "android_key_pass"})
SENSITIVE_CLI_FLAGS = frozenset({"--ks-pass", "--key-pass", "--token", "--rayburst-secret", "--rayburst-rpc-secret"})
VERSION_RE = re.compile(r"^\d+(?:\.\d+){1,3}(?:-[0-9A-Za-z]+(?:\.[0-9A-Za-z]+)*)?$")

# Thin re-exports from toolchain_env for callers importing these helpers from release_tui.
parse_local_env_sh = toolchain_env.parse_local_env_sh
to_bash_path = toolchain_env.to_bash_path
find_bash_bin = toolchain_env.find_bash_bin
find_inno_setup = toolchain_env.find_inno_setup
find_custom_templates = toolchain_env.find_custom_templates


def find_dotnet_by_major(local_env: dict[str, str], min_major: int, exact_major: int | None = None) -> tuple[str | None, list[str]]:
    return toolchain_env.find_dotnet_by_major(
        local_env,
        min_major,
        exact_major,
        versions_fn=env_check.dotnet_sdk_versions,
    )


def inspect_publish_dir(repo_root: Path, platform_name: str = "all") -> tuple[Path, list[str], list[str]]:
    return toolchain_env.inspect_publish_dir(repo_root, platform_name=platform_name)


@dataclass
class ReleaseConfig:
    version: str = "0.1.2"
    media_mode: str = "lossless"
    media_delta: bool | None = None
    brotli: bool = True
    win_installer: bool = True
    include_hd: bool = False
    win_template: str = ""
    android_template: str = ""
    media_pak: str = ""
    android_mode: str = "debug"
    android_gradle_build: bool = True
    android_keystore: str = ""
    android_ks_user: str = "androiddebugkey"
    android_ks_pass: str = ""
    android_key_pass: str = ""
    ios_engine_ipa: str = ""
    allow_placeholder_icons: bool = False

    def __post_init__(self) -> None:
        if self.media_delta is None:
            resolved_mode = self.media_mode if self.media_mode in VALID_MEDIA_MODES else "lossless"
            self.media_delta = resolved_mode == "lossless"

    def normalized(self) -> "ReleaseConfig":
        ver = self.version.strip() or "0.1.2"
        mm = self.media_mode if self.media_mode in VALID_MEDIA_MODES else "lossless"
        am = self.android_mode if self.android_mode in VALID_ANDROID_MODES else "debug"
        return ReleaseConfig(
            version=ver,
            media_mode=mm,
            media_delta=bool(self.media_delta),
            brotli=bool(self.brotli),
            win_installer=bool(self.win_installer),
            include_hd=bool(self.include_hd),
            win_template=self.win_template.strip(),
            android_template=self.android_template.strip(),
            media_pak=self.media_pak.strip(),
            android_mode=am,
            android_gradle_build=bool(self.android_gradle_build),
            android_keystore=self.android_keystore.strip(),
            android_ks_user=self.android_ks_user.strip() or "androiddebugkey",
            android_ks_pass=self.android_ks_pass,
            android_key_pass=self.android_key_pass,
            ios_engine_ipa=self.ios_engine_ipa.strip(),
            allow_placeholder_icons=bool(self.allow_placeholder_icons),
        )


def android_track_label(cfg: ReleaseConfig) -> str:
    return (
        "Gradle + LwsmfAndroidImporter v2 插件（默认完整包）"
        if cfg.android_gradle_build
        else "零 Gradle 快轨（不含原生插件）"
    )


def _normalize_proxy_url(raw: str) -> str:
    cleaned = raw.strip()
    if not cleaned:
        return ""
    if "://" not in cleaned:
        return f"http://{cleaned}"
    return cleaned


def _inject_system_proxy_env(extra_env: dict[str, str]) -> None:
    has_http = any(os.environ.get(k, "").strip() for k in ("HTTP_PROXY", "http_proxy"))
    has_https = any(os.environ.get(k, "").strip() for k in ("HTTPS_PROXY", "https_proxy"))
    if has_http and has_https:
        return

    try:
        proxies = urllib.request.getproxies()
    except Exception:  # noqa: BLE001
        return
    if not isinstance(proxies, dict):
        return

    http_val = _normalize_proxy_url(str(proxies.get("http") or proxies.get("all") or ""))
    https_val = _normalize_proxy_url(str(proxies.get("https") or proxies.get("all") or ""))
    if not has_http and http_val:
        extra_env["HTTP_PROXY"] = http_val
        extra_env["http_proxy"] = http_val
    if not has_https and https_val:
        extra_env["HTTPS_PROXY"] = https_val
        extra_env["https_proxy"] = https_val


def _parse_env_bool_override(name: str) -> bool | None:
    raw = os.environ.get(name, "").strip().lower()
    if raw in ("1", "true", "yes", "on"):
        return True
    if raw in ("0", "false", "no", "off"):
        return False
    return None


def is_valid_version(version: str) -> bool:
    v = version.strip()
    return bool(v and ".." not in v and VERSION_RE.fullmatch(v))


def _normalize_native_path(value: str) -> str:
    stripped = value.strip()
    return toolchain_env.msys_to_native_path(stripped) if stripped else ""


def validate_config(cfg: ReleaseConfig) -> list[str]:
    """Return validation error messages for invalid version or conflicting options."""
    errors: list[str] = []
    if not is_valid_version(cfg.version):
        errors.append(
            f"无效版本号 {cfg.version!r}：仅允许数字与点分段（可选 -suffix，如 0.1.0 / 0.1.0-rc1），禁止路径字符"
        )
    if cfg.media_delta and cfg.media_mode != "lossless":
        errors.append("--delta 仅支持真无损模式（--media-mode lossless），不能与 copy 模式同时使用")
    if cfg.media_pak and not Path(_normalize_native_path(cfg.media_pak)).is_file():
        errors.append(f"指定的 --media-pak 文件不存在: {cfg.media_pak}")
    if cfg.win_template and not Path(_normalize_native_path(cfg.win_template)).is_file():
        errors.append(f"指定的 --win-template 文件不存在: {cfg.win_template}")
    if cfg.android_template and not Path(_normalize_native_path(cfg.android_template)).is_file():
        errors.append(f"指定的 --android-template 文件不存在: {cfg.android_template}")
    return errors


def _write_text_atomic(path: Path, text: str) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_name(f".{path.name}.{os.getpid()}.tmp")
    try:
        with tmp.open("w", encoding="utf-8", newline="\n") as handle:
            handle.write(text)
            handle.flush()
            os.fsync(handle.fileno())
        os.replace(tmp, path)
    finally:
        if tmp.exists():
            tmp.unlink(missing_ok=True)


def load_config(path: Path | None = None) -> ReleaseConfig:
    target = CONFIG_PATH if path is None else path
    env_ks_pass = os.environ.get("LWSMF_ANDROID_KS_PASS", "")
    env_key_pass = os.environ.get("LWSMF_ANDROID_KEY_PASS", "")
    env_gradle = _parse_env_bool_override("LWSMF_ANDROID_GRADLE_BUILD")
    default_gradle = bool(env_gradle) if env_gradle is not None else True
    if not target.is_file():
        return ReleaseConfig(
            android_gradle_build=default_gradle,
            android_ks_pass=env_ks_pass,
            android_key_pass=env_key_pass,
        ).normalized()
    try:
        raw = json.loads(target.read_text(encoding="utf-8"))
        if not isinstance(raw, dict):
            return ReleaseConfig(
                android_gradle_build=default_gradle,
                android_ks_pass=env_ks_pass,
                android_key_pass=env_key_pass,
            ).normalized()
        allowed_fields = {f.name for f in dataclasses.fields(ReleaseConfig)} - SECRET_CONFIG_FIELDS
        filtered = {k: v for k, v in raw.items() if k in allowed_fields}
        filtered["android_ks_pass"] = env_ks_pass
        filtered["android_key_pass"] = env_key_pass
        if env_gradle is not None:
            filtered["android_gradle_build"] = env_gradle
        elif "android_gradle_build" not in filtered:
            filtered["android_gradle_build"] = True
        return ReleaseConfig(**filtered).normalized()
    except (OSError, ValueError, TypeError):
        return ReleaseConfig(
            android_gradle_build=default_gradle,
            android_ks_pass=env_ks_pass,
            android_key_pass=env_key_pass,
        ).normalized()


def save_config(cfg: ReleaseConfig, path: Path | None = None) -> None:
    target = CONFIG_PATH if path is None else path
    payload = {
        k: v
        for k, v in dataclasses.asdict(cfg.normalized()).items()
        if k not in SECRET_CONFIG_FIELDS
    }
    _write_text_atomic(target, json.dumps(payload, ensure_ascii=False, indent=2) + "\n")


def _persist_ios_engine_ipa(ipa_path: str, path: Path | None = None) -> None:
    """Update only ios_engine_ipa in the persisted config without saving transient CLI overrides."""
    persisted = load_config(path)
    persisted.ios_engine_ipa = ipa_path
    save_config(persisted, path)


def inspect_media_pak(pak_path: Path) -> dict[str, Any]:
    if not pak_path.is_file():
        return {"exists": False, "bytes": 0, "entries": 0, "error": "missing"}
    try:
        names = pack_media.read_pak_index(pak_path)
        return {
            "exists": True,
            "bytes": pak_path.stat().st_size,
            "entries": len(names),
            "has_mapchip": any(n.startswith("mapchip/") for n in names),
            "error": "",
        }
    except Exception as exc:  # noqa: BLE001
        return {"exists": True, "bytes": pak_path.stat().st_size, "entries": 0, "error": str(exc)}


def discover_ios_engine_ipas(repo_root: Path, version: str = "") -> list[Path]:
    """Discover engine-only .ipa candidates sorted by matching version first, then mtime desc."""
    found: list[Path] = []
    for base in (repo_root / "work/out", repo_root / "dist/ios"):
        if not base.is_dir():
            continue
        for ipa in base.rglob("*.ipa"):
            if ipa.is_file() and not ipa.name.endswith("-full.ipa"):
                found.append(ipa)
    ver_tag = f"LWSMF-{version}-ios-" if version else ""

    def _sort_key(path: Path) -> tuple[int, float, str]:
        try:
            mtime = path.stat().st_mtime
        except OSError:
            mtime = 0.0
        matches_ver = 0 if (ver_tag and ver_tag in path.name) else 1
        return (matches_ver, -mtime, str(path))

    found.sort(key=_sort_key)
    return found


def _extract_ipa_version(path_str: str) -> str | None:
    name = Path(path_str).name
    m = re.match(r"^LWSMF-(.+)-ios-[^/\\]+\.ipa$", name, re.I)
    return m.group(1) if m else None


def resolve_effective_ios_ipa(cfg: ReleaseConfig, env_info: dict[str, Any]) -> str:
    """Resolve active engine-only IPA path, falling back when configured path is missing or stale-version."""
    discovered = [str(p) for p in (env_info.get("ios_engine_ipas") or []) if Path(p).is_file()]
    raw = (cfg.ios_engine_ipa or "").strip()
    if raw:
        raw_norm = _normalize_native_path(raw)
        if Path(raw_norm).is_file():
            raw_ver = _extract_ipa_version(raw_norm)
            if raw_ver is None or not cfg.version or raw_ver == cfg.version:
                return raw
            expected_prefix = f"LWSMF-{cfg.version}-ios-"
            for cand in discovered:
                if expected_prefix in Path(cand).name:
                    return cand
            return raw
    return discovered[0] if discovered else ""


def inspect_git_info(repo_root: Path) -> dict[str, Any]:
    info: dict[str, Any] = {"branch": "?", "commit": "?", "dirty": 0}
    try:
        info["branch"] = subprocess.check_output(
            ["git", "-C", str(repo_root), "rev-parse", "--abbrev-ref", "HEAD"],
            text=True,
            stderr=subprocess.DEVNULL,
        ).strip()
        info["commit"] = subprocess.check_output(
            ["git", "-C", str(repo_root), "rev-parse", "--short", "HEAD"],
            text=True,
            stderr=subprocess.DEVNULL,
        ).strip()
        status = subprocess.check_output(
            ["git", "-C", str(repo_root), "status", "--porcelain"],
            text=True,
            stderr=subprocess.DEVNULL,
        )
        info["dirty"] = len([line for line in status.splitlines() if line.strip()])
    except Exception:  # noqa: BLE001
        pass
    return info


def collect_environment(repo_root: Path, version: str = "") -> dict[str, Any]:
    local_env = toolchain_env.parse_local_env_sh(repo_root)
    godot = env_check.find_godot_bin()
    if not godot and local_env.get("GODOT") and Path(local_env["GODOT"]).is_file():
        godot = local_env["GODOT"]

    dotnet_win, dotnet_win_vers = find_dotnet_by_major(local_env, min_major=8, exact_major=8)
    dotnet_android, dotnet_android_vers = find_dotnet_by_major(local_env, min_major=9, exact_major=9)
    if dotnet_android is None:
        dotnet_android, dotnet_android_vers = find_dotnet_by_major(local_env, min_major=9)

    iscc, chinese_isl = toolchain_env.find_inno_setup(repo_root)
    templates_dir = env_check.godot_templates_dir(repo_root)
    custom_templates = toolchain_env.find_custom_templates(repo_root)
    publish_dir, publish_present, publish_missing = toolchain_env.inspect_publish_dir(repo_root)
    media_info = inspect_media_pak(repo_root / "work/all/media.pak")

    gd_ok = all((repo_root / "game_data" / f).is_file() for f in env_check.REQUIRED_GAME_DATA)
    proj_ok = all((repo_root / "work/all/BasicData" / f).is_file() for f in env_check.REQUIRED_PROJECTS)
    font_path = None
    for cand in (
        Path(os.environ.get("LWSMF_FONT_PATH", "")) if os.environ.get("LWSMF_FONT_PATH") else None,
        repo_root / "work/all/Lolita.ttf",
        repo_root / "work/all/Data/Lolita.ttf",
    ):
        if cand and cand.is_file():
            font_path = cand
            break

    hd_ready = (repo_root / "work/hd/hd_manifest.json").is_file()
    loose_media_ready = (repo_root / "work/all/Picture").is_dir() and (repo_root / "work/all/BGM").is_dir()

    try:
        import PIL  # noqa: F401

        pillow_ok = True
    except ImportError:
        pillow_ok = False

    ios_icon_path = publish_dir / "icon_mobile.jpg"
    gh_repo, gh_branch = github_ios_ci.detect_git_repo_and_branch(repo_root)
    gh_token_sources = [label for _, label in github_ios_ci.iter_github_token_candidates(repo_root)]
    rayburst_info = github_ios_ci.inspect_rayburst(repo_root)

    return {
        "git": inspect_git_info(repo_root),
        "bash": toolchain_env.find_bash_bin(),
        "godot": godot,
        "templates_dir": templates_dir,
        "dotnet_win": dotnet_win,
        "dotnet_win_vers": dotnet_win_vers,
        "dotnet_android": dotnet_android,
        "dotnet_android_vers": dotnet_android_vers,
        "java": env_check.find_jdk_tool("java", repo_root),
        "keytool": env_check.find_jdk_tool("keytool", repo_root),
        "android_sdk": env_check.find_android_sdk(repo_root),
        "debug_keystore": (repo_root / "work/out/android/debug.keystore").is_file(),
        "iscc": iscc,
        "chinese_isl": chinese_isl,
        "custom_templates": custom_templates,
        "publish_dir": publish_dir,
        "publish_present": publish_present,
        "publish_missing": publish_missing,
        "ios_icon_path": ios_icon_path if ios_icon_path.is_file() else None,
        "media_pak": media_info,
        "game_data_ok": gd_ok,
        "projects_ok": proj_ok,
        "font_path": font_path,
        "hd_ready": hd_ready,
        "loose_media_ready": loose_media_ready,
        "pillow_ok": pillow_ok,
        "ios_engine_ipas": discover_ios_engine_ipas(repo_root, version=version),
        "github_repo": gh_repo,
        "github_branch": gh_branch,
        "github_token_sources": gh_token_sources,
        "rayburst": rayburst_info,
    }


def fmt_mb(num_bytes: int) -> str:
    return f"{num_bytes / (1024 * 1024):.2f} MiB"


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def shared_lossless_media_pak_path(repo_root: Path) -> Path:
    return repo_root / "work/out/release_shared/media-lossless.pak"


def compute_lossless_media_fingerprint(repo_root: Path, use_delta: bool = True) -> str:
    """Compute content SHA-256 fingerprint across pack_media.py, work/all/media.pak, and work/all/SystemFile/*."""
    digest = hashlib.sha256()
    digest.update(b"delta=1\0" if use_delta else b"delta=0\0")
    packer_script = repo_root / "tools/pack_media.py"
    if not packer_script.is_file():
        packer_script = TOOLS_DIR / "pack_media.py"
    if packer_script.is_file():
        digest.update(b"pack_media.py\0")
        digest.update(sha256_file(packer_script).encode("ascii"))
    else:
        digest.update(b"pack_media.py\0missing")
    src_pak = repo_root / "work/all/media.pak"
    if src_pak.is_file():
        digest.update(b"\0media.pak\0")
        digest.update(sha256_file(src_pak).encode("ascii"))
    else:
        digest.update(b"\0media.pak\0missing")
    sys_dir = repo_root / "work/all/SystemFile"
    if sys_dir.is_dir():
        for p in sorted(sys_dir.rglob("*")):
            if p.is_file():
                rel = p.relative_to(sys_dir).as_posix()
                digest.update(f"\0sys:{rel}\0".encode("utf-8"))
                digest.update(sha256_file(p).encode("ascii"))
    return digest.hexdigest()


def ensure_shared_lossless_media_pak(repo_root: Path, ui: "UI", use_delta: bool = True) -> Path | None:
    """Build or reuse cached lossless media.pak for multi-target runs."""
    shared_pak = shared_lossless_media_pak_path(repo_root)
    meta_path = shared_pak.with_name(shared_pak.name + ".meta.json")
    fp = compute_lossless_media_fingerprint(repo_root, use_delta=use_delta)

    if shared_pak.is_file() and shared_pak.stat().st_size > 0 and meta_path.is_file():
        try:
            meta = json.loads(meta_path.read_text(encoding="utf-8"))
            if meta.get("fingerprint") == fp and meta.get("pak_sha256") == sha256_file(shared_pak):
                pack_media.read_pak_index(shared_pak)
                ui.print(
                    f"[green]✓ 命中三端共享无损媒体缓存: {shared_pak} ({fmt_mb(shared_pak.stat().st_size)})[/green]"
                    if HAS_RICH
                    else f"Cache hit shared lossless media.pak: {shared_pak}"
                )
                return shared_pak
        except (OSError, ValueError):
            pass

    src_pak = repo_root / "work/all/media.pak"
    with tempfile.TemporaryDirectory(prefix="lwsmf-shared-media-") as tmp:
        overlay = Path(tmp) / "overlay"
        sys_dst = overlay / "SystemFile"
        sys_dst.mkdir(parents=True, exist_ok=True)
        sys_src = repo_root / "work/all/SystemFile"
        if sys_src.is_dir():
            shutil.copytree(sys_src, sys_dst, dirs_exist_ok=True)
        cmd = [
            sys.executable,
            str(TOOLS_DIR / "pack_media.py"),
            "--from-pak",
            str(src_pak),
            "--out",
            str(shared_pak),
            "--lossless",
            *(["--delta"] if use_delta else []),
            "--extra-root",
            str(overlay),
        ]
        rc, _ = run_streaming_command(cmd, {}, repo_root, "生成三端共享无损 media.pak", ui)
        if rc != 0 or not shared_pak.is_file():
            return None

    _write_text_atomic(
        meta_path,
        json.dumps({"fingerprint": fp, "pak_sha256": sha256_file(shared_pak)}, indent=2) + "\n",
    )
    return shared_pak


def write_sha256sums(out_dir: Path, pattern: str = "*.ipa") -> Path | None:
    """Write SHA256SUMS.txt matching package_ios.sh format for files in out_dir."""
    files = sorted(p for p in out_dir.glob(pattern) if p.is_file())
    if not files:
        return None
    lines = [f"{sha256_file(p)}  {p.name}" for p in files]
    dest = out_dir / "SHA256SUMS.txt"
    _write_text_atomic(dest, "\n".join(lines) + "\n")
    return dest


def build_rebuild_media_command(
    repo_root: Path,
    media_mode: str = "lossless",
    media_delta: bool | None = None,
) -> list[str]:
    effective_delta = (media_mode == "lossless") if media_delta is None else bool(media_delta)
    if effective_delta and media_mode != "lossless":
        raise ValueError("--delta requires media_mode='lossless'")
    cmd = [
        sys.executable,
        str(repo_root / "tools/pack_media.py"),
        "--root",
        str(repo_root / "work/all"),
        "--prune-game-data",
        str(repo_root / "game_data"),
        "--out",
        str(repo_root / "work/all/media.pak"),
    ]
    if media_mode == "lossless":
        cmd.append("--lossless")
        if effective_delta:
            cmd.append("--delta")
    return cmd


def _sanitize_text(text: str, secrets: list[str] | tuple[str, ...] = ()) -> str:
    cleaned = text
    for secret in secrets:
        if secret and len(secret) >= 2:
            cleaned = cleaned.replace(secret, "***")
    return cleaned


def format_cmd(cmd: list[str]) -> str:
    """Render a CLI command for display while redacting sensitive flag values."""
    parts: list[str] = []
    redact_next = False
    for arg in cmd:
        if redact_next:
            parts.append("***")
            redact_next = False
            continue
        if arg in SENSITIVE_CLI_FLAGS:
            parts.append(arg)
            redact_next = True
            continue
        matched_prefix = next((flag for flag in SENSITIVE_CLI_FLAGS if arg.startswith(flag + "=")), None)
        if matched_prefix is not None:
            parts.append(f"{matched_prefix}=***")
            continue
        parts.append(shlex.quote(arg) if (" " in arg or "\t" in arg) else arg)
    return " ".join(parts)


def resolve_custom_template(
    target: str,
    cfg: ReleaseConfig,
    env_info: dict[str, Any],
) -> Path | None:
    explicit = cfg.win_template if target == "windows" else cfg.android_template
    raw = _normalize_native_path(explicit) if explicit else ""
    candidate = Path(raw) if raw else env_info.get("custom_templates", {}).get(target)
    if candidate is None:
        return None
    path = Path(candidate)
    return path if path.is_file() else None


def build_platform_plan(
    target: str,
    cfg: ReleaseConfig,
    env_info: dict[str, Any],
    repo_root: Path,
) -> tuple[list[str], dict[str, str], list[str]]:
    """Construct (command, extra_env, warnings) for windows / android / ios."""
    cfg = cfg.normalized()
    extra_env: dict[str, str] = {}
    warnings: list[str] = []
    bash = env_info.get("bash") or "bash"

    if env_info.get("godot"):
        godot_bash = to_bash_path(str(env_info["godot"]))
        extra_env["GODOT_BIN"] = godot_bash
        extra_env["GODOT"] = godot_bash

    if target == "windows":
        if env_info.get("dotnet_win"):
            dn = str(env_info["dotnet_win"])
            dn_bash = to_bash_path(dn)
            extra_env["DOTNET_BIN"] = dn_bash
            extra_env["DOTNET"] = dn
            extra_env["DOTNET_ROOT"] = str(Path(dn).resolve().parent)
        if env_info.get("iscc"):
            extra_env["ISCC_BIN"] = to_bash_path(env_info["iscc"])
        if env_info.get("chinese_isl"):
            extra_env["LWSMF_INNO_CHINESE_ISL"] = to_bash_path(env_info["chinese_isl"])

        args = [bash, "tools/package_release.sh", "--version", cfg.version]
        if cfg.media_pak:
            args.extend(["--media-pak", to_bash_path(cfg.media_pak)])
        elif cfg.media_mode == "lossless":
            args.append("--lossless")
            if cfg.media_delta:
                args.append("--delta")
        if cfg.brotli:
            args.append("--brotli")
        if cfg.include_hd:
            args.append("--hd")
        if cfg.win_installer:
            if env_info.get("iscc") and env_info.get("chinese_isl"):
                args.append("--installer")
            else:
                warnings.append("未检测到完整的 Inno Setup 或 ChineseSimplified.isl，本次仅生成便携 ZIP")
        win_tpl = resolve_custom_template("windows", cfg, env_info)
        if win_tpl:
            args.extend(["--template", to_bash_path(win_tpl)])
        else:
            warnings.append("未找到 Windows 定制 2D Mono 模板，正式构建将被阻断")
        if cfg.allow_placeholder_icons:
            args.append("--allow-placeholder")
        return args, extra_env, warnings

    if target == "android":
        if env_info.get("dotnet_android"):
            dn = str(env_info["dotnet_android"])
            dn_bash = to_bash_path(dn)
            extra_env["DOTNET_BIN"] = dn_bash
            extra_env["ANDROID_DOTNET"] = dn_bash
            extra_env["ANDROID_DOTNET_ROOT"] = str(Path(dn).resolve().parent)

        args = [bash, "tools/package_android.sh", "--version", cfg.version, "--force"]
        if cfg.android_mode == "release":
            args.append("--release")
            if cfg.android_keystore:
                args.extend(["--keystore", to_bash_path(cfg.android_keystore)])
            args.extend(["--ks-user", cfg.android_ks_user])
            # Pass keystore passwords only via child process environment, never CLI args.
            ks_pass = cfg.android_ks_pass or os.environ.get("LWSMF_ANDROID_KS_PASS", "")
            key_pass = cfg.android_key_pass or os.environ.get("LWSMF_ANDROID_KEY_PASS", "")
            if ks_pass:
                extra_env["LWSMF_ANDROID_KS_PASS"] = ks_pass
            if key_pass:
                extra_env["LWSMF_ANDROID_KEY_PASS"] = key_pass
        else:
            args.append("--debug")

        if cfg.media_pak:
            args.extend(["--media-pak", to_bash_path(cfg.media_pak)])
        elif cfg.media_mode == "lossless":
            args.append("--lossless")
            if cfg.media_delta:
                args.append("--delta")
        if cfg.brotli:
            args.append("--brotli")

        # Android custom template is built with target=template_release and only applies to release mode.
        if cfg.android_mode == "release":
            and_tpl = resolve_custom_template("android", cfg, env_info)
            if and_tpl:
                args.extend(["--template", to_bash_path(and_tpl)])
            else:
                warnings.append("未找到 Android Release 定制 2D Mono 模板，正式构建将被阻断")
        if cfg.allow_placeholder_icons:
            args.append("--allow-placeholder")
        elif cfg.android_mode != "release" and "icon_mobile.jpg" in env_info.get("publish_missing", []):
            warnings.append("缺失 work/all/_publish/icon_mobile.jpg，Android Debug 构建将回退使用项目默认图标")
        if cfg.android_gradle_build:
            args.append("--gradle-build")
            _inject_system_proxy_env(extra_env)
        return args, extra_env, warnings

    if target == "ios":
        resolved_ipa = resolve_effective_ios_ipa(cfg, env_info)
        ipa_path = Path(resolved_ipa) if resolved_ipa else None
        out_dir = repo_root / "dist/ios" / cfg.version
        out_ipa = out_dir / f"LWSMF-{cfg.version}-ios-arm64-full.ipa"
        args = [
            sys.executable,
            str(repo_root / "tools/mobile/ios_inject_data.py"),
            str(ipa_path) if ipa_path else "<engine-only-unsigned.ipa>",
            "--game-data",
            str(repo_root / "game_data"),
            "--work-all",
            str(repo_root / "work/all"),
            "--out",
            str(out_ipa),
            "--force",
        ]
        if cfg.media_pak:
            args.extend(["--media-pak", str(cfg.media_pak)])
        elif cfg.media_mode == "lossless":
            args.append("--lossless")
            if cfg.media_delta:
                args.append("--delta")
        if env_info.get("ios_icon_path"):
            args.extend(["--icon", str(env_info["ios_icon_path"])])
        elif cfg.allow_placeholder_icons:
            warnings.append("缺失 icon_mobile.jpg，iOS 将保留云端占位图标")
        if env_info.get("font_path"):
            args.extend(["--font", str(env_info["font_path"])])
        if cfg.brotli:
            args.append("--brotli")
        if ipa_path is None or not ipa_path.is_file():
            warnings.append("尚未指定 macOS CI 产出的无签名引擎壳 .ipa，可通过本小程序一键触发或拉取 ios-unsigned.yml")
        return args, extra_env, warnings

    raise ValueError(f"unsupported target: {target}")


def _strict_publish_files_for_target(target: str, cfg: ReleaseConfig) -> tuple[str, ...]:
    if target == "android" and cfg.android_mode != "release":
        return ()
    return toolchain_env.PLATFORM_PUBLISH_FILES.get(target, PUBLISH_FILES)


def _is_default_debug_keystore(cfg: ReleaseConfig) -> bool:
    if not cfg.android_keystore:
        return False
    ks_name = Path(_normalize_native_path(cfg.android_keystore)).name.lower()
    ks_user = (cfg.android_ks_user or "androiddebugkey").strip()
    return ks_name == "debug.keystore" and ks_user == "androiddebugkey"


def validate_target_readiness(
    target: str,
    cfg: ReleaseConfig,
    env_info: dict[str, Any],
    *,
    allow_ci_pending: bool = False,
    allow_missing_android_password: bool = False,
) -> list[str]:
    blockers: list[str] = []
    blockers.extend(validate_config(cfg))
    if not env_info["game_data_ok"]:
        blockers.append("game_data/*.json 不完整")
    if not env_info["projects_ok"]:
        blockers.append("work/all/BasicData/*.project 不完整")
    if not cfg.media_pak and (not env_info["media_pak"]["exists"] or env_info["media_pak"]["error"]):
        blockers.append("work/all/media.pak 缺失或损坏（可在菜单 [6] 一键按活体清单无损重建）")

    req_pub = _strict_publish_files_for_target(target, cfg)
    pub_missing = [name for name in env_info.get("publish_missing", []) if name in req_pub]

    if target in ("windows", "android"):
        if not env_info["bash"]:
            blockers.append("未检测到 Git Bash / MSYS2 bash（已排除 WSL System32\\bash.exe）")
        if not env_info["godot"]:
            blockers.append("未检测到 Godot 4.7.2 Mono 控制台程序")
        if pub_missing and not cfg.allow_placeholder_icons:
            blockers.append(
                f"发布美术母版缺失 ({len(pub_missing)}/{len(req_pub)}): " + ", ".join(pub_missing)
            )

    if target == "windows":
        if not env_info["dotnet_win"]:
            blockers.append("未检测到 .NET 8+ SDK（Windows 导出必需）")
        if resolve_custom_template("windows", cfg, env_info) is None:
            blockers.append("未找到 Windows 定制 2D Mono 模板，正式包禁止回退官方模板")
        if cfg.include_hd and not env_info["hd_ready"]:
            blockers.append("已开启 2× HD 选项但 work/hd/hd_manifest.json 不存在")
    elif target == "android":
        needs_official_templates = cfg.android_gradle_build or cfg.android_mode == "debug"
        if needs_official_templates and not env_info["templates_dir"]:
            blockers.append("未检测到 Godot 4.7.2.stable.mono 官方导出模板目录（Android Gradle 源码或 Debug 导出必需）")
        if not env_info["dotnet_android"]:
            blockers.append("未检测到 .NET 9+ SDK（Android 导出必需）")
        if not env_info["java"] or not env_info["keytool"]:
            blockers.append("未检测到 JDK (java/keytool)")
        if not env_info["android_sdk"]:
            blockers.append("未检测到 Android SDK (platform-tools & build-tools)")
        if cfg.android_mode == "release" and resolve_custom_template("android", cfg, env_info) is None:
            blockers.append("未找到 Android Release 定制 2D Mono 模板，正式包禁止回退官方模板")
        if cfg.android_mode == "release" and (not cfg.android_keystore or not Path(_normalize_native_path(cfg.android_keystore)).is_file()):
            blockers.append("Android Release 模式需要有效的 --keystore 文件路径")
        if (
            cfg.android_mode == "release"
            and not allow_missing_android_password
            and not _is_default_debug_keystore(cfg)
            and not (cfg.android_ks_pass or os.environ.get("LWSMF_ANDROID_KS_PASS", ""))
        ):
            blockers.append("Android Release 模式需要 Keystore 密码（设置 LWSMF_ANDROID_KS_PASS 或交互输入）")
    elif target == "ios":
        if allow_ci_pending:
            if not env_info.get("github_repo"):
                blockers.append("未检测到 GitHub 仓库（无法自动触发 ios-unsigned.yml）")
            if not env_info.get("github_token_sources"):
                blockers.append("未检测到 GitHub Token（菜单 [4] 可配置 PAT，或设置 GITHUB_TOKEN / gh auth）")
        else:
            resolved_ipa = resolve_effective_ios_ipa(cfg, env_info)
            ipa_path = Path(_normalize_native_path(resolved_ipa)) if resolved_ipa else None
            if ipa_path is None or not ipa_path.is_file():
                blockers.append("未提供 macOS CI 生成的 iOS 无签名引擎壳 .ipa 文件（可用 --ios-ci-fetch / --ios-ci-trigger 自动获取）")
            else:
                blockers.extend(ios_inject_data.validate_custom_engine_ipa(ipa_path))
        if not env_info.get("ios_icon_path") and not cfg.allow_placeholder_icons:
            blockers.append("缺失 work/all/_publish/icon_mobile.jpg（iOS 正式应用图标必需）")
    return blockers


def _safe_print(*args: Any, **kwargs: Any) -> None:
    stream = kwargs.get("file") or sys.stdout
    try:
        print(*args, **kwargs)
    except UnicodeEncodeError:
        enc = getattr(stream, "encoding", None) or "ascii"
        safe_args = tuple(
            str(arg).encode(enc, errors="replace").decode(enc, errors="replace")
            for arg in args
        )
        print(*safe_args, **kwargs)


class UI:
    def __init__(self) -> None:
        self.console = Console() if HAS_RICH else None

    def clear(self) -> None:
        if self.console:
            self.console.clear()
        else:
            os.system("cls" if os.name == "nt" else "clear")

    def print(self, *args: Any, **kwargs: Any) -> None:
        if self.console:
            self.console.print(*args, **kwargs)
        else:
            _safe_print(*args, **kwargs)

    def render_dashboard(self, cfg: ReleaseConfig, env_info: dict[str, Any]) -> None:
        git_info = env_info["git"]
        dirty_tag = f" [yellow]({git_info['dirty']} 处未提交)[/yellow]" if git_info["dirty"] else " [green](干净)[/green]"
        title_str = (
            f"妹相随～黑白世界的缤纷冒险～ · 三端无损发包控制台  "
            f"[dim]branch={git_info['branch']}@{git_info['commit']}[/dim]{dirty_tag}"
        )

        if not self.console:
            _safe_print("=" * 72)
            _safe_print(
                f"LWSMF Release Packager | {git_info['branch']}@{git_info['commit']} "
                f"| ver={cfg.version} | android={android_track_label(cfg)}"
            )
            _safe_print("=" * 72)
            return

        self.console.print(Panel(title_str, style="bold cyan", box=box.ROUNDED))

        status_table = Table(box=box.SIMPLE_HEAVY, expand=True, show_header=True, header_style="bold white")
        status_table.add_column("检查项", style="cyan", width=18)
        status_table.add_column("状态", width=9)
        status_table.add_column("详情", overflow="fold")

        def badge(ok: bool, warn: bool = False) -> str:
            if ok:
                return "[bold green]OK[/bold green]"
            if warn:
                return "[bold yellow]WARN[/bold yellow]"
            return "[bold red]MISSING[/bold red]"

        mode_parts = [
            "无损差分" if (cfg.media_mode == "lossless" and cfg.media_delta) else ("无损 WebP" if cfg.media_mode == "lossless" else "原字节直通"),
            "Brotli" if cfg.brotli else "无 Brotli",
            "Win 安装包+ZIP" if cfg.win_installer else "Win 仅 ZIP",
            f"Android {cfg.android_mode.upper()}{'' if cfg.android_gradle_build else '(无插件)'}",
            "正式图标" if not cfg.allow_placeholder_icons else "允许占位图标",
        ]
        if cfg.include_hd:
            mode_parts.append("2× HD")
        status_table.add_row(
            "版本与模式",
            badge(True),
            f"[bold green]v{cfg.version}[/bold green]  |  {' + '.join(mode_parts)}",
        )

        env_missing: list[str] = []
        if not env_info["godot"]:
            env_missing.append("Godot 4.7.2 Mono")
        if not env_info["dotnet_win"]:
            env_missing.append(".NET (Win)")
        if not env_info["dotnet_android"]:
            env_missing.append(".NET (Android)")
        if not env_info["android_sdk"]:
            env_missing.append("Android SDK")
        if not env_info["java"]:
            env_missing.append("JDK")
        inno_ok = bool(env_info["iscc"] and env_info["chinese_isl"])
        if env_missing:
            env_detail = f"缺失: {', '.join(env_missing)}"
        elif cfg.win_installer and not inno_ok:
            env_detail = "核心工具齐备（Inno Setup 或简体中文包缺失，Windows 将仅产出 ZIP）"
        else:
            ks_note = "debug.keystore 已就绪" if env_info["debug_keystore"] else "debug.keystore 首次导出自动生成"
            env_detail = f"Godot / .NET / Android SDK / JDK / Inno Setup 齐备（{ks_note}）"
        status_table.add_row(
            "本机环境",
            badge(not env_missing and (not cfg.win_installer or inno_ok), warn=not env_missing),
            env_detail,
        )

        mp = env_info["media_pak"]
        mp_ok = bool(mp["exists"] and not mp["error"])
        pub_miss = env_info["publish_missing"]
        pub_ok = len(pub_miss) == 0
        win_tpl = env_info["custom_templates"].get("windows")
        and_tpl = env_info["custom_templates"].get("android")
        ios_tpl = env_info["custom_templates"].get("ios")
        tpl_missing = [
            name
            for name, path in (("Win", win_tpl), ("Android", and_tpl), ("iOS", ios_tpl))
            if not path
        ]
        res_parts = [
            f"media.pak={'OK (' + fmt_mb(mp['bytes']) + ')' if mp_ok else '缺失'}",
            f"_publish={'完整' if pub_ok else '缺 ' + ','.join(pub_miss)}",
            f"定制模板={'三端齐备' if not tpl_missing else '缺 ' + ','.join(tpl_missing) + '（菜单 [4] 可更新）'}",
        ]
        res_ok = mp_ok and pub_ok and not tpl_missing
        res_warn = mp_ok and not tpl_missing and not pub_ok and cfg.allow_placeholder_icons
        status_table.add_row("资源与模板", badge(res_ok, warn=res_warn), "  |  ".join(res_parts))

        ios_ipa = resolve_effective_ios_ipa(cfg, env_info)
        ios_ipa_path = Path(_normalize_native_path(ios_ipa)) if ios_ipa else None
        ios_ipa_issues = (
            ios_inject_data.validate_custom_engine_ipa(ios_ipa_path)
            if ios_ipa_path is not None and ios_ipa_path.is_file()
            else []
        )
        local_ipa_ok = bool(ios_ipa_path and ios_ipa_path.is_file() and not ios_ipa_issues)
        gh_sources = env_info.get("github_token_sources") or []
        rb_info = env_info.get("rayburst") or {}
        ios_parts = [
            f"CI 鉴权={'OK (' + '/'.join(gh_sources) + ')' if gh_sources else '未配置（高级菜单 → iOS 可填 PAT）'}",
            f"本地壳={'可用' if local_ipa_ok else ('损坏' if ios_ipa_issues else '未下载（[1] 会自动触发 CI）')}",
        ]
        if rb_info.get("enabled") and rb_info.get("reachable"):
            ios_parts.append(f"RayBurst={rb_info.get('detail') or '就绪'}")
        status_table.add_row(
            "iOS 云端构建",
            badge(bool(gh_sources) or local_ipa_ok, warn=bool(local_ipa_ok and not gh_sources)),
            "  |  ".join(ios_parts),
        )
        self.console.print(status_table)

    def render_menu(self) -> None:
        items = [
            ("1", "一键三端发包（Win + Android + 自动触发 iOS CI + 自动验真）  [默认回车]", "bold green"),
            ("2", "修改版本号（直接输入新版本号并保存）", "yellow"),
            ("3", "校验已有 dist/ 产物（PE / APK 图标与 16KB / IPA / 哈希）", "cyan"),
            ("4", "高级菜单（单端补跑 / 更新定制模板 / 详细配置 / 运维工具）", "white"),
            ("0", "退出", "dim"),
        ]
        if self.console:
            t = Table(box=box.SIMPLE, show_header=False, pad_edge=False)
            t.add_column("Key", style="bold", width=5)
            t.add_column("Action")
            for k, desc, style in items:
                t.add_row(f"[{k}]", f"[{style}]{desc}[/{style}]")
            self.console.print(t)
        else:
            for k, desc, _ in items:
                print(f"  [{k}] {desc}")


def _kill_process_tree(proc: subprocess.Popen[str]) -> None:
    if proc.poll() is not None:
        return
    if os.name == "nt":
        subprocess.run(
            ["taskkill", "/F", "/T", "/PID", str(proc.pid)],
            stdin=subprocess.DEVNULL,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            check=False,
        )
    else:
        try:
            os.killpg(proc.pid, signal.SIGKILL)
        except (ProcessLookupError, PermissionError):
            try:
                proc.kill()
            except ProcessLookupError:
                pass
    try:
        proc.wait(timeout=3.0)
    except subprocess.TimeoutExpired:
        proc.kill()
        proc.wait(timeout=2.0)


def extract_failure_diagnostics(lines: list[str]) -> list[str]:
    """Extract Gradle, signing/tool, RUN_GODOT_HEADLESS_FAIL, and msbuild_log failure diagnostics."""
    gradle_diag: list[str] = []
    in_gradle = False
    for line in lines:
        if "FAILURE: Build failed with an exception." in line:
            in_gradle = True
            gradle_diag.append(line)
            continue
        if in_gradle:
            if line.strip().startswith("* Try:") or line.strip().startswith("BUILD FAILED"):
                gradle_diag.append(line)
                in_gradle = False
                continue
            gradle_diag.append(line)
            if len(gradle_diag) >= 25:
                in_gradle = False

    signing_diag = [
        line
        for line in lines
        if re.search(
            r"(?:Keystore was tampered with|\b(?:jarsigner|apksigner|zipalign|aapt2)\b.*(?:error|fail|invalid|unable|exception)|(?:error|fail|exception).*\b(?:jarsigner|apksigner|zipalign|aapt2)\b)",
            line,
            re.IGNORECASE,
        )
    ][-20:]

    headless_diag: list[str] = []
    msbuild_diag: list[str] = []
    msbuild_has_error = False
    in_msbuild = False
    for line in lines:
        if "=== msbuild_log diagnostics" in line:
            in_msbuild = True
            msbuild_diag.append(line)
            continue
        if in_msbuild:
            msbuild_diag.append(line)
            if re.search(r"\berror\s+[A-Z]+\d+\s*:|:\s+error\s+", line, re.IGNORECASE):
                msbuild_has_error = True
            if "=== end msbuild_log diagnostics ===" in line:
                in_msbuild = False
            continue
        if "RUN_GODOT_HEADLESS_FAIL" in line:
            headless_diag.append(line)

    diag: list[str] = []
    if gradle_diag:
        diag.extend(gradle_diag)
        if msbuild_has_error:
            diag.extend(msbuild_diag)
        diag.extend(headless_diag)
        return diag
    if signing_diag:
        diag.extend(signing_diag)
        if msbuild_has_error:
            diag.extend(msbuild_diag)
        diag.extend(headless_diag)
        return diag
    if msbuild_diag or headless_diag:
        return [*msbuild_diag, *headless_diag]
    return [
        line
        for line in lines
        if re.search(r"(?:^ERROR:|SCRIPT ERROR:|Parse Error:|Build FAILED|Traceback \(most recent call last\):)", line)
    ][-20:]


def _collect_env_secrets(extra_env: dict[str, str]) -> list[str]:
    secrets: list[str] = []
    for key in ("LWSMF_ANDROID_KS_PASS", "LWSMF_ANDROID_KEY_PASS"):
        for src in (extra_env.get(key, ""), os.environ.get(key, "")):
            if src:
                secrets.append(src)
    return secrets


def run_streaming_command(
    cmd: list[str],
    extra_env: dict[str, str],
    cwd: Path,
    label: str,
    ui: UI,
    *,
    log_dir: Path | None = None,
) -> tuple[int, float]:
    merged_env = os.environ.copy()
    merged_env.update(extra_env)
    merged_env.setdefault("PYTHONUTF8", "1")
    secrets = _collect_env_secrets(extra_env)

    ui.print(Rule(f"执行: {label}") if HAS_RICH else f"\n=== 执行: {label} ===")
    cmd_str = _sanitize_text(format_cmd(cmd), secrets)
    ui.print(f"[dim]$ {cmd_str}[/dim]" if HAS_RICH else f"$ {cmd_str}")

    ts = time.strftime("%Y%m%d-%H%M%S")
    safe_label = re.sub(r"[^0-9A-Za-z._-]+", "_", label).strip("_") or "step"
    target_log_dir = log_dir or (cwd / "work/out/release_tui_logs")
    target_log_dir.mkdir(parents=True, exist_ok=True)
    log_path = target_log_dir / f"{ts}_{safe_label}.log"

    t0 = time.monotonic()
    popen_kwargs: dict[str, Any] = {}
    if os.name != "nt":
        popen_kwargs["start_new_session"] = True

    proc = subprocess.Popen(
        cmd,
        cwd=str(cwd),
        env=merged_env,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
        encoding="utf-8",
        errors="replace",
        bufsize=1,
        **popen_kwargs,
    )
    assert proc.stdout is not None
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

    captured: list[str] = []
    interrupted = False
    try:
        with log_path.open("w", encoding="utf-8", newline="\n") as log_file:
            log_file.write(f"$ {cmd_str}\n")
            eof = False
            while not eof:
                try:
                    item = line_q.get(timeout=0.1)
                except queue.Empty:
                    if proc.poll() is not None and not thread.is_alive():
                        eof = True
                    continue
                if item is None:
                    eof = True
                    break
                sanitized = _sanitize_text(item, secrets)
                captured.append(sanitized)
                _safe_print(sanitized, flush=True)
                log_file.write(sanitized + "\n")
                log_file.flush()
    except KeyboardInterrupt:
        interrupted = True
        ui.print(
            "[yellow]检测到中断 (Ctrl+C)，等待子进程执行 cleanup（最多 5s）...[/yellow]"
            if HAS_RICH
            else "Interrupted (Ctrl+C), waiting up to 5s for child cleanup..."
        )
        if os.name != "nt" and proc.poll() is None:
            try:
                os.killpg(proc.pid, signal.SIGINT)
            except (ProcessLookupError, PermissionError):
                pass
        try:
            proc.wait(timeout=5.0)
        except subprocess.TimeoutExpired:
            _kill_process_tree(proc)
        ui.print(
            "[yellow]提示: 若中断发生在导出途中，请执行 `git status` 检查 godot/export_presets.cfg 或 godot/project.godot 是否已还原。[/yellow]"
            if HAS_RICH
            else "NOTE: Check `git status` to confirm godot/export_presets.cfg and godot/project.godot are clean."
        )
    finally:
        thread.join(timeout=1.5)
        if proc.stdout is not None:
            proc.stdout.close()

    rc = 130 if interrupted else proc.wait()
    elapsed = time.monotonic() - t0
    if rc == 0:
        ui.print(
            f"[bold green]✓ {label} 完成 ({elapsed:.1f}s) · 日志: {log_path}[/bold green]"
            if HAS_RICH
            else f"OK: {label} ({elapsed:.1f}s) log={log_path}"
        )
    else:
        ui.print(
            f"[bold red]✗ {label} 失败 (exit={rc}, {elapsed:.1f}s) · 日志: {log_path}[/bold red]"
            if HAS_RICH
            else f"FAIL: {label} (exit={rc}, {elapsed:.1f}s) log={log_path}"
        )
        diag = extract_failure_diagnostics(captured)
        if diag:
            ui.print("[bold yellow]--- 失败诊断摘要 ---[/bold yellow]" if HAS_RICH else "--- Failure diagnostics ---")
            for dline in diag:
                ui.print(f"  {dline}")
    return rc, elapsed


def prompt_text(label: str, default: str = "") -> str:
    suffix = f" [{default}]" if default else ""
    try:
        ans = input(f"{label}{suffix}: ").strip()
    except EOFError:
        return default
    return ans if ans else default


def _read_masked_secret_win32(prompt: str, getwch: Any, stream: Any) -> str:
    stream.write(prompt)
    stream.flush()
    chars: list[str] = []
    while True:
        ch = getwch()
        if ch in ("\r", "\n"):
            stream.write("\n")
            stream.flush()
            return "".join(chars)
        if ch == "\x03":
            stream.write("\n")
            stream.flush()
            raise KeyboardInterrupt
        if ch == "\x1a":
            stream.write("\n")
            stream.flush()
            raise EOFError
        if ch in ("\x00", "\xe0"):
            # Consume the second code unit of arrow/function keys instead of storing it.
            getwch()
            continue
        if ch in ("\b", "\x7f"):
            if chars:
                chars.pop()
                stream.write("\b \b")
                stream.flush()
            continue
        if ord(ch) < 32:
            continue
        chars.append(ch)
        stream.write("*")
        stream.flush()


def prompt_secret(label: str) -> str:
    try:
        if sys.platform == "win32" and sys.stdin.isatty() and sys.stdout.isatty():
            import msvcrt

            return _read_masked_secret_win32(f"{label}（输入显示 *）: ", msvcrt.getwch, sys.stdout).strip()
        return getpass.getpass(f"{label}（输入时不回显，输完直接回车）: ").strip()
    except EOFError:
        return ""


def prompt_yes_no(label: str, default: bool = True) -> bool:
    hint = "Y/n" if default else "y/N"
    try:
        ans = input(f"{label} ({hint}): ").strip().lower()
    except EOFError:
        return default
    if not ans:
        return default
    return ans in ("y", "yes", "1", "true", "是")


def _prompt_ios_ipa_candidate(discovered: list[Path], current: str, ui: UI) -> str:
    if discovered:
        ui.print("已发现的本地 iOS 引擎壳候选（按当前版本优先、时间倒序）：")
        for idx, cand in enumerate(discovered, 1):
            try:
                st = cand.stat()
                mtime = time.strftime("%Y-%m-%d %H:%M", time.localtime(st.st_mtime))
                meta = f"{fmt_mb(st.st_size)}, {mtime}"
            except OSError:
                meta = "?"
            ui.print(f"  [{idx}] {cand} ({meta})")
    default_ipa = current or (str(discovered[0]) if discovered else "")
    entered = prompt_text("输入序号或无签名引擎 IPA 路径（清空可输入 -）", default_ipa)
    if entered == "-":
        return ""
    if entered.isdigit() and 1 <= int(entered) <= len(discovered):
        return str(discovered[int(entered) - 1])
    return entered


def _prompt_configure_rayburst(repo_root: Path, ui: UI) -> None:
    rb_cfg = github_ios_ci.resolve_rayburst_config(repo_root)
    ui.print(Rule("配置 RayBurst 本地下载加速") if HAS_RICH else "\n--- RayBurst 配置 ---")
    enabled = prompt_yes_no("是否启用 RayBurst 接管 GitHub Actions 产物下载", default=rb_cfg.enabled)
    secret = rb_cfg.secret
    dl_dir = rb_cfg.download_dir
    if enabled:
        entered_secret = prompt_secret("输入 RayBurst 扩展 API 密钥（port 29110，留空保持现有设置）")
        if entered_secret:
            secret = entered_secret
        entered_dir = prompt_text("RayBurst 默认保存目录（用于自动搬运下载产物，留空自动识别）", dl_dir)
        dl_dir = entered_dir.strip()
    saved = github_ios_ci.save_local_rayburst_config(
        repo_root,
        enabled=enabled,
        port=rb_cfg.port,
        rpc_port=rb_cfg.rpc_port,
        secret=secret,
        download_dir=dl_dir,
    )
    info = github_ios_ci.inspect_rayburst(repo_root)
    ui.print(
        f"[green]✓ RayBurst 配置已保存至 {saved} (reachable={info.get('reachable')}, {info.get('detail')})[/green]"
        if HAS_RICH
        else f"Saved RayBurst config to {saved}: reachable={info.get('reachable')}"
    )


def edit_config_interactive(cfg: ReleaseConfig, env_info: dict[str, Any], ui: UI) -> ReleaseConfig:
    while True:
        ui.print(Rule("配置发包参数") if HAS_RICH else "\n--- 配置发包参数 ---")
        effective_ipa = resolve_effective_ios_ipa(cfg, env_info)
        ipa_label = effective_ipa or "未设置"
        if cfg.ios_engine_ipa and effective_ipa != cfg.ios_engine_ipa:
            ipa_label = f"{effective_ipa} (已自动替换过期路径)"
        rb_info = env_info.get("rayburst") or {}
        rb_label = (
            f"已启用 ({rb_info.get('detail') or '就绪'})"
            if rb_info.get("enabled") and rb_info.get("reachable")
            else ("已禁用" if not rb_info.get("enabled", True) else f"未就绪 ({rb_info.get('detail') or '未配置'})")
        )
        if cfg.android_mode == "release":
            android_signing_label = f"release ({cfg.android_keystore or '缺少 keystore，无法构建'})"
        else:
            android_signing_label = "debug (自动调试密钥)"
        options = [
            f"[1] 版本号                  : {cfg.version}",
            f"[2] 媒体压缩模式            : {('真无损 WebP + WOLFDLT2 Modes 1-3 差分（默认）' if cfg.media_delta else '真无损 WebP（无差分）') if cfg.media_mode == 'lossless' else '原字节直通'}",
            f"[3] game_data Brotli 压缩   : {'开启' if cfg.brotli else '关闭'}",
            f"[4] Windows Inno Setup 安装 : {'开启（ZIP + Setup）' if cfg.win_installer else '关闭（仅便携 ZIP）'}",
            f"[5] 附加 2× HD 媒体包       : {'开启' if cfg.include_hd else '关闭'}",
            f"[6] Android 构建签名模式    : {android_signing_label}",
            f"[7] iOS 引擎壳 IPA 路径     : {ipa_label}",
            f"[8] 缺失 _publish 允许占位  : {'允许（仅测试）' if cfg.allow_placeholder_icons else '禁止（正式发包推荐）'}",
            f"[9] Android Gradle 完整构建轨: {android_track_label(cfg)}",
            f"[10] WOLFDLT2 Modes 1-3 差分: {'开启 (默认 --delta)' if cfg.media_delta else '关闭'}",
            f"[11] RayBurst 下载加速      : {rb_label}",
            "[0] 保存并返回主菜单",
        ]
        for line in options:
            ui.print(line)

        choice = prompt_text("选择要修改的项", "0")
        if choice == "0":
            cfg = cfg.normalized()
            resolved_ipa = resolve_effective_ios_ipa(cfg, env_info)
            if resolved_ipa and (not cfg.ios_engine_ipa or not Path(_normalize_native_path(cfg.ios_engine_ipa)).is_file()):
                cfg.ios_engine_ipa = resolved_ipa
            save_config(cfg)
            return cfg
        if choice == "1":
            entered = prompt_text("输入语义化版本号（如 0.1.0 / 0.1.1）", cfg.version)
            if is_valid_version(entered):
                cfg.version = entered
                env_info["ios_engine_ipas"] = discover_ios_engine_ipas(REPO_ROOT, version=cfg.version)
                refreshed_ipa = resolve_effective_ios_ipa(cfg, env_info)
                if refreshed_ipa:
                    cfg.ios_engine_ipa = refreshed_ipa
            else:
                ui.print("[red]无效版本号，仅允许数字点分段及可选 -suffix。[/red]" if HAS_RICH else "Invalid version format.")
        elif choice == "2":
            cfg.media_mode = "copy" if cfg.media_mode == "lossless" else "lossless"
            if cfg.media_mode != "lossless":
                cfg.media_delta = False
        elif choice == "3":
            cfg.brotli = not cfg.brotli
        elif choice == "4":
            cfg.win_installer = not cfg.win_installer
        elif choice == "5":
            cfg.include_hd = not cfg.include_hd
        elif choice == "6":
            if cfg.android_mode == "release":
                cfg.android_mode = "debug"
                cfg.android_ks_pass = ""
                cfg.android_key_pass = ""
            else:
                entered_keystore = prompt_text("Release Keystore 路径 (.jks/.keystore，留空取消)", cfg.android_keystore)
                normalized_keystore = _normalize_native_path(entered_keystore)
                if not normalized_keystore or not Path(normalized_keystore).is_file():
                    ui.print(
                        "[red]Release Keystore 不存在，已保持 debug 模式。请先生成 .jks/.keystore 再切换。[/red]"
                        if HAS_RICH
                        else "Release keystore not found; keeping debug mode."
                    )
                    continue
                cfg.android_mode = "release"
                cfg.android_keystore = entered_keystore.strip()
                cfg.android_ks_user = prompt_text("Keystore Alias", cfg.android_ks_user)
                if _is_default_debug_keystore(cfg):
                    cfg.android_ks_pass = ""
                    cfg.android_key_pass = ""
                    ui.print("检测到 debug.keystore（androiddebugkey），将使用默认密码，无需手动输入。")
                else:
                    ks_pass = prompt_secret("Keystore Password（仅存内存不落盘，留空保持当前/环境变量）")
                    if ks_pass:
                        cfg.android_ks_pass = ks_pass
                    key_pass = prompt_secret("Key Password（仅存内存不落盘，留空同 Keystore Password）")
                    if key_pass:
                        cfg.android_key_pass = key_pass
        elif choice == "7":
            discovered = env_info.get("ios_engine_ipas") or []
            cfg.ios_engine_ipa = _prompt_ios_ipa_candidate(discovered, cfg.ios_engine_ipa, ui)
        elif choice == "8":
            cfg.allow_placeholder_icons = not cfg.allow_placeholder_icons
        elif choice == "9":
            cfg.android_gradle_build = not cfg.android_gradle_build
        elif choice == "10":
            cfg.media_delta = not cfg.media_delta
            if cfg.media_delta:
                cfg.media_mode = "lossless"
        elif choice == "11":
            _prompt_configure_rayburst(REPO_ROOT, ui)
            env_info["rayburst"] = github_ios_ci.inspect_rayburst(REPO_ROOT)
        cfg = cfg.normalized()
        save_config(cfg)


def dispatch_ios_ipa_via_ci(
    repo_root: Path,
    cfg: ReleaseConfig,
    ui: UI,
    *,
    ref: str = "",
) -> int | None:
    """Trigger ios-unsigned.yml without waiting for completion and return its run_id."""
    cmd = [
        sys.executable,
        str(repo_root / "tools/mobile/github_ios_ci.py"),
        "--dispatch-only",
        "--version",
        cfg.version,
    ]
    if ref:
        cmd.extend(["--ref", ref])
    label = f"并行预触发 GitHub Actions ios-unsigned.yml ({cfg.version})"
    ui.print(Rule(f"执行: {label}") if HAS_RICH else f"\n=== 执行: {label} ===")
    ui.print(f"[dim]$ {format_cmd(cmd)}[/dim]" if HAS_RICH else f"$ {format_cmd(cmd)}")
    env = os.environ.copy()
    env.setdefault("PYTHONUTF8", "1")
    t0 = time.monotonic()
    run_id: int | None = None
    popen_kwargs: dict[str, Any] = {}
    if os.name != "nt":
        popen_kwargs["start_new_session"] = True
    proc = subprocess.Popen(
        cmd,
        cwd=str(repo_root),
        env=env,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
        encoding="utf-8",
        errors="replace",
        **popen_kwargs,
    )
    assert proc.stdout is not None
    try:
        for line in proc.stdout:
            stripped = line.rstrip("\r\n")
            print(stripped, flush=True)
            m = re.match(r"^IOS_CI_DISPATCHED\s+run_id=(\d+)\b", stripped)
            if m:
                run_id = int(m.group(1))
        rc = proc.wait()
    except KeyboardInterrupt:
        if os.name != "nt" and proc.poll() is None:
            try:
                os.killpg(proc.pid, signal.SIGINT)
            except (ProcessLookupError, PermissionError):
                pass
        try:
            proc.wait(timeout=5.0)
        except subprocess.TimeoutExpired:
            _kill_process_tree(proc)
        return None
    finally:
        if proc.stdout is not None:
            proc.stdout.close()
    elapsed = time.monotonic() - t0
    if rc == 0 and run_id is not None and run_id > 0:
        ui.print(
            f"[bold green]✓ 已预触发 iOS CI run #{run_id} ({elapsed:.1f}s)，将在本地打包期间并行构建[/bold green]"
            if HAS_RICH
            else f"OK: dispatched iOS CI run #{run_id} ({elapsed:.1f}s)"
        )
        return run_id
    ui.print(
        f"[bold red]✗ 预触发 iOS CI 失败 (exit={rc}, {elapsed:.1f}s)[/bold red]"
        if HAS_RICH
        else f"FAIL: dispatch iOS CI (exit={rc})"
    )
    return None


def acquire_ios_ipa_via_ci(
    repo_root: Path,
    cfg: ReleaseConfig,
    ui: UI,
    *,
    mode: str,
    ref: str = "",
    run_id: int | None = None,
    rayburst_secret: str = "",
    rayburst_dir: str = "",
    no_rayburst: bool = False,
) -> Path | None:
    """Invoke tools/mobile/github_ios_ci.py to fetch, trigger, or wait for an ios-unsigned.yml IPA."""
    if mode == "wait" and run_id is not None:
        cmd = [
            sys.executable,
            str(repo_root / "tools/mobile/github_ios_ci.py"),
            "--wait-run-id",
            str(run_id),
            "--version",
            cfg.version,
        ]
        label = f"等待并拉取 iOS CI run #{run_id} ({cfg.version})"
    elif mode == "trigger":
        cmd = [
            sys.executable,
            str(repo_root / "tools/mobile/github_ios_ci.py"),
            "--trigger",
            "--version",
            cfg.version,
        ]
        label = f"GitHub Actions 触发并等待 ios-unsigned.yml ({cfg.version})"
    else:
        cmd = [
            sys.executable,
            str(repo_root / "tools/mobile/github_ios_ci.py"),
            "--fetch-latest",
            "--version",
            cfg.version,
        ]
        label = f"GitHub Actions 拉取最新 ios-unsigned.yml 引擎壳 ({cfg.version})"
    if ref and mode != "wait":
        cmd.extend(["--ref", ref])
    if rayburst_dir:
        cmd.extend(["--rayburst-dir", rayburst_dir])
    if no_rayburst:
        cmd.append("--no-rayburst")
    ui.print(Rule(f"执行: {label}") if HAS_RICH else f"\n=== 执行: {label} ===")
    ui.print(f"[dim]$ {format_cmd(cmd)}[/dim]" if HAS_RICH else f"$ {format_cmd(cmd)}")
    env = os.environ.copy()
    env.setdefault("PYTHONUTF8", "1")
    if rayburst_secret:
        env["LWSMF_RAYBURST_SECRET"] = rayburst_secret
    t0 = time.monotonic()
    ipa_path: Path | None = None
    popen_kwargs: dict[str, Any] = {}
    if os.name != "nt":
        popen_kwargs["start_new_session"] = True
    proc = subprocess.Popen(
        cmd,
        cwd=str(repo_root),
        env=env,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
        encoding="utf-8",
        errors="replace",
        **popen_kwargs,
    )
    assert proc.stdout is not None
    try:
        for line in proc.stdout:
            stripped = line.rstrip("\r\n")
            print(stripped, flush=True)
            m = re.match(r"^IOS_CI_IPA_OK\s+path=(.+?)\s+run_id=", stripped)
            if m:
                ipa_path = Path(m.group(1).strip())
        rc = proc.wait()
    except KeyboardInterrupt:
        if os.name != "nt" and proc.poll() is None:
            try:
                os.killpg(proc.pid, signal.SIGINT)
            except (ProcessLookupError, PermissionError):
                pass
        try:
            proc.wait(timeout=5.0)
        except subprocess.TimeoutExpired:
            _kill_process_tree(proc)
        return None
    finally:
        if proc.stdout is not None:
            proc.stdout.close()
    elapsed = time.monotonic() - t0
    if rc == 0 and ipa_path is not None and ipa_path.is_file():
        ui.print(
            f"[bold green]✓ 已获取 iOS 引擎壳: {ipa_path} ({elapsed:.1f}s)[/bold green]"
            if HAS_RICH
            else f"OK: {ipa_path} ({elapsed:.1f}s)"
        )
        return ipa_path
    ui.print(
        f"[bold red]✗ 获取 iOS 引擎壳失败 (exit={rc}, {elapsed:.1f}s)[/bold red]"
        if HAS_RICH
        else f"FAIL: GitHub Actions iOS CI (exit={rc})"
    )
    return None


def acquire_custom_templates_via_ci(
    repo_root: Path,
    ui: UI,
    *,
    mode: str,
    platform: str = "all",
    ref: str = "",
    rayburst_secret: str = "",
    rayburst_dir: str = "",
    no_rayburst: bool = False,
) -> dict[str, Path]:
    """Fetch or trigger+download custom-templates.yml artifacts into work/out/templates/<plat>/."""
    cmd = [
        sys.executable,
        str(repo_root / "tools/mobile/github_ios_ci.py"),
        "--trigger-templates" if mode == "trigger" else "--fetch-templates",
        "--template-platform",
        platform,
        "--out-dir",
        str(repo_root / "work/out/templates"),
    ]
    if ref:
        cmd.extend(["--ref", ref])
    if rayburst_dir:
        cmd.extend(["--rayburst-dir", rayburst_dir])
    if no_rayburst:
        cmd.append("--no-rayburst")
    label = (
        f"GitHub Actions 触发并拉取 custom-templates.yml ({platform})"
        if mode == "trigger"
        else f"GitHub Actions 拉取最新 custom-templates.yml ({platform})"
    )
    ui.print(Rule(f"执行: {label}") if HAS_RICH else f"\n=== 执行: {label} ===")
    ui.print(f"[dim]$ {format_cmd(cmd)}[/dim]" if HAS_RICH else f"$ {format_cmd(cmd)}")
    env = os.environ.copy()
    env.setdefault("PYTHONUTF8", "1")
    if rayburst_secret:
        env["LWSMF_RAYBURST_SECRET"] = rayburst_secret
    downloaded: dict[str, Path] = {}
    popen_kwargs: dict[str, Any] = {}
    if os.name != "nt":
        popen_kwargs["start_new_session"] = True
    proc = subprocess.Popen(
        cmd,
        cwd=str(repo_root),
        env=env,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
        encoding="utf-8",
        errors="replace",
        **popen_kwargs,
    )
    assert proc.stdout is not None
    try:
        for line in proc.stdout:
            stripped = line.rstrip("\r\n")
            print(stripped, flush=True)
            m = re.match(r"^CUSTOM_TEMPLATE_CI_OK\s+platform=(\S+)\s+path=(.+?)\s+run_id=", stripped)
            if m:
                downloaded[m.group(1)] = Path(m.group(2).strip())
        rc = proc.wait()
    except KeyboardInterrupt:
        if os.name != "nt" and proc.poll() is None:
            try:
                os.killpg(proc.pid, signal.SIGINT)
            except (ProcessLookupError, PermissionError):
                pass
        try:
            proc.wait(timeout=5.0)
        except subprocess.TimeoutExpired:
            _kill_process_tree(proc)
        return {}
    finally:
        if proc.stdout is not None:
            proc.stdout.close()
    if rc == 0 and downloaded:
        ui.print(
            f"[bold green]✓ 已更新 {len(downloaded)} 个定制模板 -> work/out/templates/[/bold green]"
            if HAS_RICH
            else f"OK: downloaded {len(downloaded)} templates"
        )
        return downloaded
    ui.print(
        f"[bold red]✗ 获取定制模板失败 (exit={rc})[/bold red]"
        if HAS_RICH
        else f"FAIL: custom templates CI (exit={rc})"
    )
    return {}


def resolve_ios_engine_ipa_interactive(
    cfg: ReleaseConfig,
    env_info: dict[str, Any],
    repo_root: Path,
    ui: UI,
    *,
    allow_skip: bool,
) -> str:
    """Interactive selector for obtaining or reusing the iOS engine-only IPA."""
    discovered: list[Path] = env_info.get("ios_engine_ipas") or []
    existing = resolve_effective_ios_ipa(cfg, env_info)
    default_branch = env_info.get("github_branch") or "master"

    while True:
        ui.print(Rule("iOS 引擎壳 (.ipa) 来源选择") if HAS_RICH else "\n--- iOS 引擎壳来源选择 ---")
        ui.print("  [1] 从 GitHub Actions 拉取最近一次成功的 ios-unsigned.yml 引擎壳")
        ui.print(f"  [2] 立即触发 GitHub Actions ios-unsigned.yml（分支: {default_branch}，等待构建并下载）")
        ui.print(f"  [3] 使用本地已有引擎壳 .ipa（候选: {len(discovered)} 个，默认: {existing or '无'}）")
        ui.print("  [4] 配置/更新 GitHub Token（仅保存到忽略目录 work/out/github_token.txt）")
        ui.print("  [5] 配置/检测 RayBurst 下载器（本地 29110 扩展 API / 保存目录）")
        ui.print(f"  [0] {'跳过 iOS，继续其余平台' if allow_skip else '取消返回主菜单'}")
        default_pick = "3" if existing else "1"
        pick = prompt_text("请选择 iOS 引擎壳获取方式", default_pick)

        if pick == "0":
            return ""
        if pick == "1":
            got = acquire_ios_ipa_via_ci(repo_root, cfg, ui, mode="fetch")
            if got:
                cfg.ios_engine_ipa = str(got)
                _persist_ios_engine_ipa(str(got))
                return str(got)
        elif pick == "2":
            ref = prompt_text("触发分支或 Tag", default_branch)
            got = acquire_ios_ipa_via_ci(repo_root, cfg, ui, mode="trigger", ref=ref)
            if got:
                cfg.ios_engine_ipa = str(got)
                _persist_ios_engine_ipa(str(got))
                return str(got)
        elif pick == "3":
            entered = _prompt_ios_ipa_candidate(discovered, existing, ui)
            if entered and Path(_normalize_native_path(entered)).is_file():
                cfg.ios_engine_ipa = entered
                _persist_ios_engine_ipa(entered)
                return entered
            ui.print(f"[yellow]文件不存在: {entered}[/yellow]" if HAS_RICH else f"File not found: {entered}")
        elif pick == "4":
            pat = prompt_secret("粘贴 GitHub PAT（需 actions:read+write 与 contents:read，留空取消）")
            if pat:
                saved = github_ios_ci.save_local_github_token(repo_root, pat)
                ui.print(f"[green]✓ Token 已保存至 {saved}（已 .gitignore，不入库）[/green]" if HAS_RICH else f"Saved token to {saved}")
        elif pick == "5":
            _prompt_configure_rayburst(repo_root, ui)
        else:
            ui.print(f"[yellow]无效选项: {pick}[/yellow]" if HAS_RICH else f"Invalid choice: {pick}")


def execute_targets(
    targets: list[str],
    cfg: ReleaseConfig,
    repo_root: Path,
    ui: UI,
    auto_yes: bool = False,
    *,
    prompt_ios_source: bool = False,
    keep_going: bool = False,
    trigger_ios_ci: bool = False,
    ios_ci_ref: str = "",
    verify_after: bool = False,
) -> int:
    env_info = collect_environment(repo_root, version=cfg.version)
    run_cfg = dataclasses.replace(cfg)
    ci_branch = ios_ci_ref.strip() or str(env_info.get("github_branch") or "master")

    if "ios" in targets and not trigger_ios_ci:
        resolved_ipa = resolve_effective_ios_ipa(run_cfg, env_info)
        if resolved_ipa:
            run_cfg.ios_engine_ipa = resolved_ipa

    # Unified missing _publish confirmation across strict release targets.
    seen_pub: set[str] = set()
    required_pub_list: list[str] = []
    for t in targets:
        for name in _strict_publish_files_for_target(t, run_cfg):
            if name not in seen_pub:
                seen_pub.add(name)
                required_pub_list.append(name)
    required_pub = tuple(required_pub_list)
    missing_pub = [name for name in env_info["publish_missing"] if name in required_pub]
    if "ios" in targets and not env_info.get("ios_icon_path") and "icon_mobile.jpg" not in missing_pub:
        missing_pub.append("icon_mobile.jpg")

    if missing_pub and not run_cfg.allow_placeholder_icons:
        ui.print(
            f"[bold yellow]检测到 {env_info['publish_dir']} 缺少 {len(missing_pub)}/{len(required_pub)} 个目标平台发行素材：[/bold yellow]"
            if HAS_RICH
            else f"Missing {len(missing_pub)}/{len(required_pub)} publish assets in {env_info['publish_dir']}:"
        )
        for name in missing_pub:
            ui.print(f"  - {name}")
        if not auto_yes:
            if prompt_yes_no("是否仅在本次构建中临时使用占位图标继续？（正式发布请选择 n 并先放入 _publish 素材）", default=False):
                run_cfg.allow_placeholder_icons = True
            else:
                ui.print("已取消本次构建。")
                return 1

    if "ios" in targets and trigger_ios_ci:
        if not auto_yes and not env_info.get("github_token_sources"):
            ui.print(
                "[yellow]未检测到 GitHub Token，触发 iOS CI (ios-unsigned.yml) 需要鉴权。[/yellow]"
                if HAS_RICH
                else "No GitHub token found for triggering ios-unsigned.yml."
            )
            pat = prompt_secret("粘贴 GitHub PAT（需 actions:read+write 与 contents:read，留空取消）")
            if pat:
                saved = github_ios_ci.save_local_github_token(repo_root, pat)
                ui.print(f"[green]✓ Token 已保存至 {saved}（已 .gitignore，不入库）[/green]" if HAS_RICH else f"Saved token to {saved}")
                env_info = collect_environment(repo_root, version=cfg.version)
        if int((env_info.get("git") or {}).get("dirty") or 0) > 0:
            ui.print(
                f"[yellow]提示: 当前工作区有未提交改动；iOS CI 将基于远端分支 {ci_branch} 构建引擎壳。[/yellow]"
                if HAS_RICH
                else f"NOTE: workspace has uncommitted changes; iOS CI builds remote branch {ci_branch}."
            )
    elif "ios" in targets and not auto_yes and (
        not run_cfg.ios_engine_ipa or not Path(_normalize_native_path(run_cfg.ios_engine_ipa)).is_file() or prompt_ios_source
    ):
        selected_ipa = resolve_ios_engine_ipa_interactive(
            run_cfg,
            env_info,
            repo_root,
            ui,
            allow_skip=len(targets) > 1,
        )
        if selected_ipa:
            run_cfg.ios_engine_ipa = selected_ipa
            cfg.ios_engine_ipa = selected_ipa
            _persist_ios_engine_ipa(selected_ipa)
            env_info = collect_environment(repo_root, version=cfg.version)
        elif len(targets) > 1:
            ui.print("[yellow]已跳过 iOS，继续其余平台。[/yellow]" if HAS_RICH else "Skipping iOS.")
            targets = [t for t in targets if t != "ios"]
        else:
            return 0

    if not targets:
        return 1

    # First pass catches structural blockers before asking for secrets. The password
    # itself is deliberately excluded here, then checked again after the prompt.
    for t in targets:
        blockers = validate_target_readiness(
            t,
            run_cfg,
            env_info,
            allow_ci_pending=(trigger_ios_ci and t == "ios"),
            allow_missing_android_password=True,
        )
        if blockers:
            ui.print(f"[bold red]{t.upper()} 构建前检查未通过：[/bold red]" if HAS_RICH else f"{t.upper()} blocked:")
            for b in blockers:
                ui.print(f"  - {b}")
            return 2

    if (
        "android" in targets
        and run_cfg.android_mode == "release"
        and not auto_yes
        and not _is_default_debug_keystore(run_cfg)
    ):
        if not (run_cfg.android_ks_pass or os.environ.get("LWSMF_ANDROID_KS_PASS", "")):
            run_cfg.android_ks_pass = prompt_secret("请输入 Android Release Keystore Password（仅存内存不落盘）")
        if run_cfg.android_ks_pass and not (run_cfg.android_key_pass or os.environ.get("LWSMF_ANDROID_KEY_PASS", "")):
            run_cfg.android_key_pass = prompt_secret("请输入 Key Password（留空同 Keystore Password）")

    # Re-validate after collecting the password, still before building shared media.pak.
    for t in targets:
        blockers = validate_target_readiness(t, run_cfg, env_info, allow_ci_pending=(trigger_ios_ci and t == "ios"))
        if blockers:
            ui.print(f"[bold red]{t.upper()} 构建前检查未通过：[/bold red]" if HAS_RICH else f"{t.upper()} blocked:")
            for b in blockers:
                ui.print(f"  - {b}")
            return 2

    if len(targets) >= 2 and run_cfg.media_mode == "lossless" and not run_cfg.media_pak:
        shared_pak = ensure_shared_lossless_media_pak(repo_root, ui, use_delta=run_cfg.media_delta)
        if shared_pak is None:
            return 1
        run_cfg.media_pak = str(shared_pak)

    ios_ci_cmd: list[str] = []
    if trigger_ios_ci and "ios" in targets:
        ios_ci_cmd = [
            sys.executable,
            str(repo_root / "tools/mobile/github_ios_ci.py"),
            "--trigger",
            "--version",
            run_cfg.version,
            "--ref",
            ci_branch,
        ]

    plans: list[tuple[str, list[str], dict[str, str]]] = []
    for t in targets:
        if t == "ios" and trigger_ios_ci:
            expected_ci_ipa = str(repo_root / "work/out/ios_ci" / run_cfg.version / f"LWSMF-{run_cfg.version}-ios-arm64.ipa")
            preview_cfg = dataclasses.replace(run_cfg, ios_engine_ipa=expected_ci_ipa)
            cmd, extra_env, warns = build_platform_plan("ios", preview_cfg, env_info, repo_root)
            warns = [w for w in warns if "无签名引擎壳" not in w]
        else:
            cmd, extra_env, warns = build_platform_plan(t, run_cfg, env_info, repo_root)
        for w in warns:
            ui.print(f"[yellow]WARN ({t}): {w}[/yellow]" if HAS_RICH else f"WARN ({t}): {w}")
        plans.append((t, cmd, extra_env))

    ui.print(Rule("构建执行计划") if HAS_RICH else "\n=== 构建执行计划 ===")
    for t, cmd, _ in plans:
        if t == "ios" and ios_ci_cmd:
            ci_note = f" [分支: {ci_branch}]"
            ui.print(
                f"  [bold cyan]{'IOS-CI':8s}[/bold cyan]{ci_note} -> {format_cmd(ios_ci_cmd)}"
                if HAS_RICH
                else f"  {'IOS-CI':8s}{ci_note} -> {format_cmd(ios_ci_cmd)}"
            )
        cmd_str = format_cmd(cmd)
        track_note = f" [{android_track_label(run_cfg)}]" if t == "android" else ""
        ui.print(
            f"  [bold cyan]{t.upper():8s}[/bold cyan]{track_note} -> {cmd_str}"
            if HAS_RICH
            else f"  {t.upper():8s}{track_note} -> {cmd_str}"
        )

    if not auto_yes and not prompt_yes_no("确认开始执行以上发包任务？", default=True):
        ui.print("已取消。")
        return 0

    results: list[tuple[str, int, float]] = []
    dispatched_ios_run_id: int | None = None
    ios_dispatch_failed = False
    early_dispatch_ios = bool(trigger_ios_ci and "ios" in targets and len(targets) > 1)
    if early_dispatch_ios:
        t_disp0 = time.monotonic()
        dispatched_ios_run_id = dispatch_ios_ipa_via_ci(repo_root, run_cfg, ui, ref=ci_branch)
        dt_disp = time.monotonic() - t_disp0
        if dispatched_ios_run_id is None:
            ios_dispatch_failed = True
            results.append(("ios-ci", 1, dt_disp))
            if not keep_going:
                results.append(("ios", 1, 0.0))
        else:
            results.append(("ios-ci-dispatch", 0, dt_disp))

    aborted_local = False
    if not (ios_dispatch_failed and not keep_going):
        for t, cmd, extra_env in plans:
            if t == "ios" and trigger_ios_ci:
                if ios_dispatch_failed:
                    results.append(("ios", 1, 0.0))
                    continue
                t_ci0 = time.monotonic()
                if dispatched_ios_run_id is not None:
                    got_ipa = acquire_ios_ipa_via_ci(
                        repo_root, run_cfg, ui, mode="wait", run_id=dispatched_ios_run_id
                    )
                else:
                    got_ipa = acquire_ios_ipa_via_ci(repo_root, run_cfg, ui, mode="trigger", ref=ci_branch)
                dt_ci = time.monotonic() - t_ci0
                if not got_ipa or not got_ipa.is_file():
                    results.append(("ios-ci", 1, dt_ci))
                    results.append(("ios", 1, 0.0))
                    if not keep_going:
                        break
                    continue
                results.append(("ios-ci", 0, dt_ci))
                run_cfg.ios_engine_ipa = str(got_ipa)
                cfg.ios_engine_ipa = str(got_ipa)
                _persist_ios_engine_ipa(str(got_ipa))
                env_info = collect_environment(repo_root, version=cfg.version)
                cmd, extra_env, _ = build_platform_plan("ios", run_cfg, env_info, repo_root)
            rc, dt = run_streaming_command(cmd, extra_env, repo_root, f"{t.upper()} 发包", ui)
            results.append((t, rc, dt))
            if rc == 0 and t == "ios":
                write_sha256sums(repo_root / "dist/ios" / run_cfg.version, pattern="*.ipa")
            if rc == 130 or (rc != 0 and not keep_going):
                aborted_local = t != "ios"
                break

    if aborted_local and dispatched_ios_run_id is not None:
        ui.print(
            f"[yellow]提示: 预触发的 iOS CI run #{dispatched_ios_run_id} 仍在 GitHub Actions 运行，稍后可在「高级菜单 → iOS」直接拉取。[/yellow]"
            if HAS_RICH
            else f"NOTE: iOS CI run #{dispatched_ios_run_id} is still running on GitHub Actions and can be fetched later."
        )

    ui.print(Rule("发包结果汇总") if HAS_RICH else "\n=== 发包结果汇总 ===")
    all_ok = bool(results) and all(rc == 0 for _, rc, _ in results)
    for t, rc, dt in results:
        tag = "[bold green]成功[/bold green]" if rc == 0 else f"[bold red]失败 (exit={rc})[/bold red]"
        ui.print(f"  {t.upper():10s}: {tag if HAS_RICH else ('OK' if rc == 0 else f'FAIL({rc})')}  ({dt:.1f}s)")
    if all_ok:
        show_dist_artifacts(repo_root, ui)
        if verify_after:
            verify_rc = verify_dist_artifacts(repo_root, run_cfg, ui, smoke_setup=False)
            if verify_rc != 0:
                return verify_rc
    return 0 if all_ok else 1


def show_dist_artifacts(repo_root: Path, ui: UI) -> None:
    dist_dir = repo_root / "dist"
    if not dist_dir.is_dir():
        ui.print("[dim]dist/ 尚无已导出产物。[/dim]" if HAS_RICH else "dist/ is empty.")
        return

    artifacts = sorted(
        [
            p
            for p in dist_dir.rglob("*")
            if p.is_file() and p.suffix.lower() in (".zip", ".exe", ".apk", ".ipa", ".txt") and p.parent.name != "game"
        ],
        key=lambda p: p.stat().st_mtime,
        reverse=True,
    )
    filtered = [p for p in artifacts if len(p.relative_to(dist_dir).parts) <= 3]
    if not filtered:
        ui.print("[dim]dist/ 尚无归档文件。[/dim]" if HAS_RICH else "No release archives in dist/.")
        return

    if HAS_RICH and ui.console:
        t = Table(title="dist/ 发布产物清单", box=box.SIMPLE_HEAVY, expand=True)
        t.add_column("文件", style="cyan")
        t.add_column("大小", justify="right", style="green")
        t.add_column("修改时间", style="dim")
        for p in filtered[:20]:
            rel = p.relative_to(dist_dir).as_posix()
            mtime = time.strftime("%Y-%m-%d %H:%M:%S", time.localtime(p.stat().st_mtime))
            t.add_row(rel, fmt_mb(p.stat().st_size), mtime)
        ui.console.print(t)
    else:
        for p in filtered[:20]:
            print(f"  {p.relative_to(dist_dir).as_posix():45s} {fmt_mb(p.stat().st_size)}")


def _find_aapt2() -> str | None:
    sdk = env_check.find_android_sdk()
    exe_name = "aapt2.exe" if os.name == "nt" else "aapt2"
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
    return shutil.which("aapt2")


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
        if "lib/arm64-v8a/libgodot_android.so" in names:
            meta["libgodot_bytes"] = zf.getinfo("lib/arm64-v8a/libgodot_android.so").file_size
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


def run_windows_setup_smoke(setup_exe: Path, expected_pak: Path, repo_root: Path, ui: UI) -> int:
    """Silently install Setup into a temporary directory under work/out, verify files, and uninstall."""
    if os.name != "nt":
        ui.print("Windows Setup 静默烟测仅适用于 Windows。")
        return 0
    smoke_dir = repo_root / "work/out/setup_smoke_verify"
    if smoke_dir.exists():
        shutil.rmtree(smoke_dir, ignore_errors=True)
    smoke_dir.parent.mkdir(parents=True, exist_ok=True)
    try:
        rc, _ = run_streaming_command(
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
            ui.print(f"[bold red]✗ Setup 烟测缺失文件: {', '.join(missing)}[/bold red]" if HAS_RICH else f"FAIL missing: {missing}")
            return 1

        if expected_pak.is_file():
            got_sha = sha256_file(smoke_dir / "work/all/media.pak")
            exp_sha = sha256_file(expected_pak)
            if got_sha != exp_sha:
                ui.print(f"[bold red]✗ Setup 落盘 media.pak SHA-256 不一致: {got_sha} != {exp_sha}[/bold red]" if HAS_RICH else "FAIL media.pak sha mismatch")
                return 1
            ui.print(f"[green]✓ Setup 静默安装校验通过，media.pak SHA-256 一致 ({got_sha[:16]}...)[/green]" if HAS_RICH else f"OK setup install media.pak={got_sha}")

        unins = smoke_dir / "unins000.exe"
        if unins.is_file():
            rc_un, _ = run_streaming_command(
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
        apps = sorted({n.split("/")[1] for n in names if n.startswith("Payload/") and len(n.split("/")) >= 2 and n.split("/")[1].endswith(".app")})
        if not apps:
            return ["IPA missing Payload/*.app bundle"], meta
        app_prefix = f"Payload/{apps[0]}"
        meta["app_prefix"] = app_prefix
        meta["brotli_json"] = f"{app_prefix}/game_data/programs.json.br" in names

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
    issues: list[str] = []
    if not manifest_path.is_file():
        return [f"missing hash manifest: {manifest_path}"]
    lines = [ln.strip() for ln in manifest_path.read_text(encoding="utf-8", errors="replace").splitlines() if ln.strip()]
    if not lines:
        return [f"empty hash manifest: {manifest_path}"]
    for line in lines:
        match = re.match(r"^([0-9a-fA-F]{64})\s+\*?(.+)$", line)
        if not match:
            issues.append(f"malformed hash line in {manifest_path.name}: {line}")
            continue
        expected_hash, rel = match.group(1).lower(), match.group(2).strip()
        target = base_dir / rel
        if not target.is_file():
            issues.append(f"hashed file missing ({manifest_path.name}): {rel}")
            continue
        actual_hash = sha256_file(target)
        if actual_hash != expected_hash:
            issues.append(f"SHA-256 mismatch for {rel}: expected {expected_hash} != {actual_hash}")
    return issues


def windows_dist_paths(repo_root: Path, cfg: ReleaseConfig) -> tuple[Path, Path]:
    """Return (dist_dir, setup_exe) matching package_release.sh naming for cfg."""
    cfg = cfg.normalized()
    pkg_name = f"LWSMF-{cfg.version}-windows-x64{'-hd' if cfg.include_hd else ''}"
    dist_root = repo_root / "dist"
    return dist_root / pkg_name, dist_root / f"{pkg_name}-setup.exe"


def verify_dist_artifacts(repo_root: Path, cfg: ReleaseConfig, ui: UI, smoke_setup: bool = False) -> int:
    """Run unified post-build verification across existing dist/ artifacts and write summary."""
    cfg = cfg.normalized()
    rc_all = 0
    checked_any = False
    summary_lines: list[str] = [
        f"LWSMF Release Verification Summary (version={cfg.version})",
        f"timestamp={time.strftime('%Y-%m-%d %H:%M:%S')}",
        f"media_mode={cfg.media_mode} brotli={cfg.brotli} include_hd={cfg.include_hd}",
        "",
    ]

    win_dir, win_setup = windows_dist_paths(repo_root, cfg)
    win_zip = win_dir.with_name(f"{win_dir.name}.zip")
    if win_dir.is_dir() or win_zip.is_file() or win_setup.is_file():
        checked_any = True
        win_ok = True
        if win_dir.is_dir():
            rc1, _ = run_streaming_command(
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
                rc2, _ = run_streaming_command(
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
            if bad_zip is not None:
                rc_all = 1
                win_ok = False
                ui.print(f"[bold red]✗ Windows ZIP CRC 校验失败: {bad_zip}[/bold red]" if HAS_RICH else f"FAIL ZIP CRC: {bad_zip}")
            else:
                ui.print(f"[green]✓ Windows ZIP CRC 校验通过: {win_zip.name}[/green]" if HAS_RICH else f"OK ZIP CRC: {win_zip.name}")
            zip_sha_file = win_zip.with_name(f"{win_zip.name}.sha256")
            if zip_sha_file.is_file():
                hash_issues = verify_sha256_manifest(zip_sha_file, win_zip.parent)
                if hash_issues:
                    rc_all = 1
                    win_ok = False
                    for issue in hash_issues:
                        ui.print(f"[bold red]✗ {issue}[/bold red]" if HAS_RICH else f"FAIL: {issue}")
                else:
                    ui.print(f"[green]✓ Windows ZIP SHA-256 清单核验通过 ({zip_sha_file.name})[/green]" if HAS_RICH else f"OK: {zip_sha_file.name}")
            summary_lines.append(f"[windows.zip] path={win_zip} bytes={win_zip.stat().st_size} sha256={sha256_file(win_zip)}")
        if win_setup.is_file():
            setup_sha_file = win_setup.with_name(f"{win_setup.name}.sha256")
            if setup_sha_file.is_file():
                hash_issues = verify_sha256_manifest(setup_sha_file, win_setup.parent)
                if hash_issues:
                    rc_all = 1
                    win_ok = False
                    for issue in hash_issues:
                        ui.print(f"[bold red]✗ {issue}[/bold red]" if HAS_RICH else f"FAIL: {issue}")
                else:
                    ui.print(f"[green]✓ Windows Setup SHA-256 清单核验通过 ({setup_sha_file.name})[/green]" if HAS_RICH else f"OK: {setup_sha_file.name}")
            summary_lines.append(f"[windows.setup] path={win_setup} bytes={win_setup.stat().st_size} sha256={sha256_file(win_setup)}")
        if smoke_setup and win_setup.is_file():
            rc_s = run_windows_setup_smoke(win_setup, win_dir / "work/all/media.pak", repo_root, ui)
            if rc_s != 0:
                rc_all = 1
                win_ok = False
        summary_lines.append(f"[windows.status] {'PASS' if win_ok else 'FAIL'}")

    apk_path = repo_root / "dist/android" / cfg.version / f"LWSMF-{cfg.version}-android-arm64.apk"
    if apk_path.is_file():
        checked_any = True
        and_ok = True
        rc3, _ = run_streaming_command(
            [sys.executable, str(repo_root / "tools/mobile/android_data.py"), "verify-apk", str(apk_path)],
            {},
            repo_root,
            "Android APK 结构与 16KB 验真 (verify-apk)",
            ui,
        )
        if rc3 != 0:
            rc_all = 1
            and_ok = False
        icon_issues, meta = verify_android_apk_icons(apk_path)
        so_tag = "定制 2D Mono 模板" if 0 < meta["libgodot_bytes"] < 60 * 1024 * 1024 else "官方 Mono 模板"
        ui.print(
            f"  Android APK 详情: libgodot_android.so={fmt_mb(meta['libgodot_bytes'])} ({so_tag}) | "
            f"Brotli={'开启' if meta['brotli_json'] else '未开启'} | "
            f"图标前景={meta['fg_bbox']} 背景={meta['bg_hex']}"
        )
        if so_tag != "定制 2D Mono 模板":
            rc_all = 1
            and_ok = False
        if icon_issues:
            rc_all = 1
            and_ok = False
            for issue in icon_issues:
                ui.print(f"[bold red]✗ Android 图标验真失败: {issue}[/bold red]" if HAS_RICH else f"FAIL: {issue}")
        else:
            ui.print("[bold green]✓ Android 自适应图标验真通过（无启动器黑边）[/bold green]" if HAS_RICH else "OK: Android adaptive icon verified")
        and_sums = apk_path.parent / "SHA256SUMS.txt"
        if and_sums.is_file():
            hash_issues = verify_sha256_manifest(and_sums, apk_path.parent)
            if hash_issues:
                rc_all = 1
                and_ok = False
                for issue in hash_issues:
                    ui.print(f"[bold red]✗ {issue}[/bold red]" if HAS_RICH else f"FAIL: {issue}")
            else:
                ui.print("[green]✓ Android SHA256SUMS.txt 核验通过[/green]" if HAS_RICH else "OK: Android SHA256SUMS.txt")
        summary_lines.append(
            f"[android.apk] path={apk_path} bytes={apk_path.stat().st_size} "
            f"sha256={sha256_file(apk_path)} status={'PASS' if and_ok else 'FAIL'}"
        )

    ios_ipa = repo_root / "dist/ios" / cfg.version / f"LWSMF-{cfg.version}-ios-arm64-full.ipa"
    if ios_ipa.is_file():
        checked_any = True
        ios_ok = True
        with zipfile.ZipFile(ios_ipa, "r") as zf:
            bad = zf.testzip()
            names = zf.namelist()
            has_pak = any(n.endswith("/work/all/media.pak") for n in names)
        ios_icon_issues, ios_meta = verify_ios_ipa_icons(ios_ipa)
        if bad is not None or not has_pak:
            rc_all = 1
            ios_ok = False
            ui.print(f"[bold red]✗ iOS IPA 校验失败: bad={bad} has_pak={has_pak}[/bold red]" if HAS_RICH else f"FAIL iOS IPA: bad={bad}")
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
                    ui.print(f"[bold red]✗ iOS 图标验真失败: {issue}[/bold red]" if HAS_RICH else f"FAIL iOS icon: {issue}")
            else:
                ui.print("[bold green]✓ iOS IPA ZIP CRC、媒体包与正式 AppIcon 验真通过[/bold green]" if HAS_RICH else "OK: iOS IPA verified")
        ios_sums = ios_ipa.parent / "SHA256SUMS.txt"
        if ios_sums.is_file():
            hash_issues = verify_sha256_manifest(ios_sums, ios_ipa.parent)
            if hash_issues:
                rc_all = 1
                ios_ok = False
                for issue in hash_issues:
                    ui.print(f"[bold red]✗ {issue}[/bold red]" if HAS_RICH else f"FAIL: {issue}")
            else:
                ui.print("[green]✓ iOS SHA256SUMS.txt 核验通过[/green]" if HAS_RICH else "OK: iOS SHA256SUMS.txt")
        summary_lines.append(
            f"[ios.ipa] path={ios_ipa} bytes={ios_ipa.stat().st_size} "
            f"sha256={sha256_file(ios_ipa)} status={'PASS' if ios_ok else 'FAIL'}"
        )

    if not checked_any:
        ui.print("[yellow]未在 dist/ 中找到当前版本号的导出产物。[/yellow]" if HAS_RICH else "No dist artifacts found for current version.")
        return rc_all

    summary_lines.extend(["", f"OVERALL={'PASS' if rc_all == 0 else 'FAIL'}"])
    summary_path = repo_root / "dist" / f"RELEASE_SUMMARY_{cfg.version}.txt"
    _write_text_atomic(summary_path, "\n".join(summary_lines) + "\n")
    ui.print(
        f"[cyan]已生成发包验真摘要: {summary_path}[/cyan]"
        if HAS_RICH
        else f"Wrote release summary: {summary_path}"
    )
    return rc_all


def run_deep_diagnostics(repo_root: Path, ui: UI) -> int:
    env_info = collect_environment(repo_root)
    extra_env: dict[str, str] = {}
    if env_info.get("godot"):
        extra_env["GODOT_BIN"] = str(env_info["godot"])
    if env_info.get("dotnet_android"):
        extra_env["DOTNET_BIN"] = str(env_info["dotnet_android"])

    rc1, _ = run_streaming_command(
        [sys.executable, str(repo_root / "tools/mobile/env_check.py"), "--target", "all"],
        extra_env,
        repo_root,
        "移动端与工具链体检 (env_check)",
        ui,
    )
    rc2, _ = run_streaming_command(
        [sys.executable, str(repo_root / "tools/release_audit.py"), "--repo-scan"],
        {},
        repo_root,
        "仓库隐私与路径审计 (--repo-scan)",
        ui,
    )
    cross_args = [sys.executable, str(repo_root / "tools/audit_cross_platform_assets.py"), "--allow-missing-references"]
    if env_info.get("media_pak", {}).get("exists") and not env_info.get("media_pak", {}).get("has_mapchip"):
        cross_args.append("--pruned")
    rc3, _ = run_streaming_command(
        cross_args,
        {},
        repo_root,
        "跨平台素材与字体一致性审计 (audit_cross_platform_assets)",
        ui,
    )

    pub_dir, present, _ = inspect_publish_dir(repo_root)
    ui.print(f"\n[bold]_publish 素材目录:[/bold] {pub_dir}" if HAS_RICH else f"\n_publish dir: {pub_dir}")
    for name in PUBLISH_FILES:
        mark = "[green]✓[/green]" if name in present else "[red]✗ 缺失[/red]"
        ui.print(f"  {mark if HAS_RICH else ('OK' if name in present else 'MISSING'):10s} {name}")
    return 0 if (rc1 == 0 and rc2 == 0 and rc3 == 0) else 1


def find_powershell_bin() -> str | None:
    for cand in ("pwsh.exe", "pwsh", "powershell.exe", "powershell"):
        found = shutil.which(cand)
        if found:
            return found
    return None


def run_integrity_repair(repo_root: Path, ui: UI, target_dir: Path | None = None, *, interactive: bool = True) -> int:
    if os.name != "nt":
        ui.print("NTFS 完整性修复仅适用于 Windows。")
        return 0
    ps_bin = find_powershell_bin()
    if not ps_bin:
        ui.print("[bold red]✗ 未找到 powershell.exe 或 pwsh.exe。[/bold red]" if HAS_RICH else "ERROR: powershell/pwsh not found")
        return 2

    chosen = target_dir
    if chosen is None and interactive:
        ui.print("选择需要修复 NTFS Medium IL 的目标目录：")
        ui.print(f"  [1] 整个仓库 ({repo_root})")
        ui.print(f"  [2] 发布输出 ({repo_root / 'dist'})")
        ui.print(f"  [3] 工作临时目录 ({repo_root / 'work/out'})")
        ui.print("  [4] 自定义目录")
        pick = prompt_text("请选择目标目录", "1")
        if pick == "2":
            chosen = repo_root / "dist"
        elif pick == "3":
            chosen = repo_root / "work/out"
        elif pick == "4":
            custom = prompt_text("输入自定义目录路径", str(repo_root))
            chosen = Path(custom)
        else:
            chosen = repo_root
    elif chosen is None:
        chosen = repo_root

    script = repo_root / "tools/fix_integrity_level.ps1"
    cmd = [ps_bin, "-ExecutionPolicy", "Bypass", "-File", str(script), "-Path", str(chosen)]
    rc, _ = run_streaming_command(cmd, {}, repo_root, f"修复 NTFS Medium IL ({chosen})", ui)
    if rc != 0 and (not interactive or prompt_yes_no("常规权限修复失败，是否追加 -GrantCurrentUser 重试？", default=True)):
        retry_cmd = [*cmd, "-GrantCurrentUser"]
        rc, _ = run_streaming_command(retry_cmd, {}, repo_root, f"修复 NTFS Medium IL (-GrantCurrentUser: {chosen})", ui)
    return rc


def _prompt_update_version(cfg: ReleaseConfig, env_info: dict[str, Any], ui: UI, repo_root: Path) -> ReleaseConfig:
    entered = prompt_text("输入语义化版本号（如 0.1.2 / 0.1.3）", cfg.version)
    if not is_valid_version(entered):
        ui.print("[red]无效版本号，仅允许数字点分段及可选 -suffix。[/red]" if HAS_RICH else "Invalid version format.")
        return cfg
    cfg.version = entered
    env_info["ios_engine_ipas"] = discover_ios_engine_ipas(repo_root, version=cfg.version)
    refreshed_ipa = resolve_effective_ios_ipa(cfg, env_info)
    if refreshed_ipa:
        cfg.ios_engine_ipa = refreshed_ipa
    cfg = cfg.normalized()
    save_config(cfg)
    ui.print(f"[green]✓ 版本号已更新为 {cfg.version}[/green]" if HAS_RICH else f"Version updated to {cfg.version}")
    return cfg


def _advanced_menu_loop(cfg: ReleaseConfig, env_info: dict[str, Any], repo_root: Path, ui: UI) -> ReleaseConfig:
    while True:
        ui.print(Rule("高级菜单（单端 / 模板 / 配置 / 运维）") if HAS_RICH else "\n--- 高级菜单 ---")
        adv_items = [
            "  [1] 仅导出 Windows x64（便携 ZIP + 可选 Setup）",
            "  [2] 仅导出 Android arm64 APK",
            "  [3] iOS arm64 打包（自选本地 IPA / 拉取或触发 CI / 配置 Token）",
            "  [4] 更新三端定制 2D Mono 模板（custom-templates.yml）",
            "  [5] 详细发包配置（媒体模式 / Brotli / Setup / 签名 / RayBurst / 占位图标）",
            "  [6] 重建剪枝无损 work/all/media.pak",
            "  [7] 环境与素材深度体检",
            "  [8] 修复工作区 NTFS 完整性级别（Medium IL）",
            "  [0] 返回主菜单",
        ]
        for line in adv_items:
            ui.print(line)
        sub = prompt_text("请选择高级操作", "0").strip().lower()
        if sub == "0":
            return cfg
        elif sub == "1":
            execute_targets(["windows"], cfg, repo_root, ui)
        elif sub == "2":
            execute_targets(["android"], cfg, repo_root, ui)
        elif sub == "3":
            execute_targets(["ios"], cfg, repo_root, ui, prompt_ios_source=True)
        elif sub == "4":
            ui.print("  [1] 拉取最近一次成功的 custom-templates.yml 三端定制模板")
            ui.print("  [2] 触发 custom-templates.yml 并等待下载")
            ui.print("  [0] 返回")
            t_sub = prompt_text("请选择模板操作", "1")
            if t_sub in ("1", "2"):
                plat = prompt_text("目标平台 (all / windows / android / ios)", "all")
                if plat not in ("all", "windows", "android", "ios"):
                    ui.print(f"[yellow]无效平台: {plat}[/yellow]" if HAS_RICH else f"Invalid platform: {plat}")
                elif t_sub == "1":
                    acquire_custom_templates_via_ci(repo_root, ui, mode="fetch", platform=plat)
                else:
                    ref = prompt_text("触发分支或 Tag", env_info.get("github_branch") or "master")
                    acquire_custom_templates_via_ci(repo_root, ui, mode="trigger", platform=plat, ref=ref)
        elif sub == "5":
            cfg = edit_config_interactive(cfg, env_info, ui)
        elif sub == "6":
            if not env_info["loose_media_ready"]:
                ui.print("[red]错误: work/all/ 缺少解包素材目录，无法从零重建 media.pak。[/red]" if HAS_RICH else "ERROR: loose work/all missing.")
            elif prompt_yes_no("确认按 game_data 活体清单剪枝死资产并重建真无损 work/all/media.pak？", default=True):
                cmd = build_rebuild_media_command(repo_root, cfg.media_mode, cfg.media_delta)
                run_streaming_command(cmd, {}, repo_root, "重建剪枝真无损 media.pak", ui)
        elif sub == "7":
            run_deep_diagnostics(repo_root, ui)
        elif sub == "8":
            run_integrity_repair(repo_root, ui, interactive=True)
        else:
            ui.print(f"[yellow]无效选项: {sub}[/yellow]" if HAS_RICH else f"Invalid choice: {sub}")
        env_info = collect_environment(repo_root, version=cfg.version)


def interactive_loop(repo_root: Path) -> int:
    ui = UI()
    cfg = load_config()
    while True:
        ui.clear()
        env_info = collect_environment(repo_root, version=cfg.version)
        ui.render_dashboard(cfg, env_info)
        ui.render_menu()
        choice = prompt_text("请输入操作编号", "1").strip().lower()
        if choice == "0":
            ui.print("再见！")
            return 0
        elif choice == "1":
            execute_targets(
                ["windows", "android", "ios"],
                cfg,
                repo_root,
                ui,
                trigger_ios_ci=True,
                verify_after=True,
            )
        elif choice == "2":
            cfg = _prompt_update_version(cfg, env_info, ui, repo_root)
            continue
        elif choice == "3":
            show_dist_artifacts(repo_root, ui)
            if prompt_yes_no("是否对当前版本 dist/ 产物执行统一验真（release_audit + PE + APK 图标 + 哈希）？", default=True):
                do_smoke = os.name == "nt" and prompt_yes_no("是否同时执行 Windows Setup 静默安装/卸载烟测？", default=False)
                verify_dist_artifacts(repo_root, cfg, ui, smoke_setup=do_smoke)
            if os.name == "nt" and (repo_root / "dist").is_dir():
                if prompt_yes_no("是否在资源管理器打开 dist/ 目录？", default=False):
                    os.startfile(str(repo_root / "dist"))  # type: ignore[attr-defined]
        elif choice == "4":
            cfg = _advanced_menu_loop(cfg, env_info, repo_root, ui)
            continue
        else:
            ui.print(f"[yellow]无效选项: {choice}[/yellow]" if HAS_RICH else f"Invalid choice: {choice}")

        try:
            input("\n按回车键返回主菜单...")
        except EOFError:
            return 0


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="LWSMF 交互式三端无损发包控制台 (TUI / CLI)")
    parser.add_argument("--check", action="store_true", help="打印环境与素材状态仪表盘后退出")
    parser.add_argument("--plan", action="store_true", help="仅打印解析后的构建命令，不实际执行")
    parser.add_argument("--build", default="", help="非交互批量构建目标，逗号分隔：windows,android,ios")
    parser.add_argument("--verify", action="store_true", help="对当前版本 dist/ 产物执行统一验真（PE + audit + APK 图标/16KB + 哈希）")
    parser.add_argument("--smoke-setup", action="store_true", help="与 --verify 或 --build 联用：执行 Windows Setup 静默装卸烟测")
    parser.add_argument("--rebuild-media", action="store_true", help="按活体清单剪枝并重建 Modes 1-3 差分无损 work/all/media.pak")
    parser.add_argument("--version", default="", help="覆盖版本号（如 0.1.0）")
    parser.add_argument("--media-mode", choices=VALID_MEDIA_MODES, default="", help="媒体模式: lossless 或 copy")
    delta_group = parser.add_mutually_exclusive_group()
    delta_group.add_argument(
        "--delta",
        dest="media_delta",
        action="store_const",
        const=True,
        default=None,
        help="无损模式下启用 WOLFDLT2 Modes 1-3 差分压缩（默认开启）",
    )
    delta_group.add_argument(
        "--no-delta",
        dest="media_delta",
        action="store_const",
        const=False,
        help="无损模式下关闭 WOLFDLT2 差分压缩，仅使用基础真无损 WebP",
    )
    parser.add_argument("--media-pak", default="", help="指定预构建的 media.pak 路径")
    parser.add_argument("--android-mode", choices=VALID_ANDROID_MODES, default="", help="Android 签名模式: debug 或 release")
    gradle_group = parser.add_mutually_exclusive_group()
    gradle_group.add_argument(
        "--android-gradle-build",
        dest="android_gradle_build",
        action="store_const",
        const=True,
        default=None,
        help="开启 Gradle + LwsmfAndroidImporter v2 插件完整构建（默认开启，传 --gradle-build）",
    )
    gradle_group.add_argument(
        "--no-android-gradle-build",
        dest="android_gradle_build",
        action="store_const",
        const=False,
        help="改用零 Gradle 快轨导出 Android（不含原生插件，不传 --gradle-build）",
    )
    parser.add_argument("--android-keystore", default="", help="Android Release Keystore 路径")
    parser.add_argument("--android-ks-user", default="", help="Android Keystore Alias")
    parser.add_argument("--no-brotli", action="store_true", help="关闭 game_data Brotli 压缩")
    parser.add_argument("--no-installer", action="store_true", help="关闭 Windows Inno Setup 安装包")
    parser.add_argument("--win-template", default="", help="显式指定 Windows 定制模板路径")
    parser.add_argument("--android-template", default="", help="显式指定 Android Release 定制模板路径")
    parser.add_argument("--hd", action="store_true", help="附加 2× HD 媒体包（Windows）")
    parser.add_argument("--ios-ipa", default="", help="指定无签名 iOS 引擎壳 .ipa 路径")
    parser.add_argument("--ios-ci-fetch", action="store_true", help="从 GitHub Actions 拉取最近一次成功的 ios-unsigned.yml 引擎壳")
    parser.add_argument("--ios-ci-trigger", action="store_true", help="触发 GitHub Actions ios-unsigned.yml 并等待拉取引擎壳")
    parser.add_argument("--ios-ci-ref", default="", help="配合 --ios-ci-trigger / --trigger-templates 使用的分支/Tag")
    parser.add_argument("--fetch-templates", action="store_true", help="从 GitHub Actions 拉取最近一次成功的 custom-templates.yml 定制模板")
    parser.add_argument("--trigger-templates", action="store_true", help="触发 GitHub Actions custom-templates.yml 并等待下载定制模板")
    parser.add_argument("--template-platform", choices=("all", "windows", "android", "ios"), default="all", help="配合 --fetch-templates / --trigger-templates 指定平台")
    parser.add_argument("--rayburst-secret", default="", help="RayBurst 扩展 API 密钥（可选，默认读取 work/out/rayburst.json）")
    parser.add_argument("--rayburst-dir", default="", help="RayBurst 默认下载目录覆盖")
    parser.add_argument("--no-rayburst", action="store_true", help="本次强制禁用 RayBurst 下载，改用内置 HTTP")
    parser.add_argument("--keep-going", action="store_true", help="批量构建时单个平台失败仍继续其余平台")
    parser.add_argument("--allow-placeholder", action="store_true", help="允许在缺失 _publish 时使用占位图标")
    parser.add_argument("--yes", action="store_true", help="跳过交互确认直接执行")
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = parse_args(argv)
    ui = UI()
    cfg = load_config()
    if args.version:
        cfg.version = args.version
    if args.media_mode:
        cfg.media_mode = args.media_mode
        if args.media_mode != "lossless" and args.media_delta is None:
            cfg.media_delta = False
    if args.media_delta is not None:
        cfg.media_delta = args.media_delta
    if args.media_pak:
        cfg.media_pak = args.media_pak
    if args.android_mode:
        cfg.android_mode = args.android_mode
    if args.android_gradle_build is not None:
        cfg.android_gradle_build = args.android_gradle_build
    if args.android_keystore:
        cfg.android_keystore = args.android_keystore
    if args.android_ks_user:
        cfg.android_ks_user = args.android_ks_user
    if args.no_brotli:
        cfg.brotli = False
    if args.no_installer:
        cfg.win_installer = False
    if args.win_template:
        cfg.win_template = args.win_template
    if args.android_template:
        cfg.android_template = args.android_template
    if args.hd:
        cfg.include_hd = True
    if args.ios_ipa:
        cfg.ios_engine_ipa = args.ios_ipa
    if args.allow_placeholder:
        cfg.allow_placeholder_icons = True
    cfg = cfg.normalized()

    if args.ios_ci_fetch and args.ios_ci_trigger:
        print("ERROR: --ios-ci-fetch and --ios-ci-trigger are mutually exclusive", file=sys.stderr)
        return 2
    if args.fetch_templates and args.trigger_templates:
        print("ERROR: --fetch-templates and --trigger-templates are mutually exclusive", file=sys.stderr)
        return 2
    if args.version and not is_valid_version(args.version):
        print(
            f"ERROR: 无效版本号 {args.version!r}：仅允许数字与点分段（可选 -suffix，如 0.1.0 / 0.1.0-rc1），禁止路径字符",
            file=sys.stderr,
        )
        return 2
    cfg_errors = validate_config(cfg)
    if cfg_errors:
        if args.build or args.plan or args.rebuild_media or args.media_delta is not None:
            for err in cfg_errors:
                _safe_print(f"ERROR: {err}", file=sys.stderr)
            return 2
        for err in cfg_errors:
            _safe_print(f"WARN: {err}", file=sys.stderr)

    if args.fetch_templates or args.trigger_templates:
        mode = "trigger" if args.trigger_templates else "fetch"
        tpl_kwargs: dict[str, Any] = {
            "mode": mode,
            "platform": args.template_platform,
            "ref": args.ios_ci_ref,
        }
        if args.rayburst_secret:
            tpl_kwargs["rayburst_secret"] = args.rayburst_secret
        if args.rayburst_dir:
            tpl_kwargs["rayburst_dir"] = args.rayburst_dir
        if args.no_rayburst:
            tpl_kwargs["no_rayburst"] = True
        downloaded = acquire_custom_templates_via_ci(REPO_ROOT, ui, **tpl_kwargs)
        if not downloaded:
            return 1
        if not args.check and not args.build and not args.plan and not args.verify and not args.ios_ci_fetch and not args.ios_ci_trigger:
            return 0

    if args.check:
        env_info = collect_environment(REPO_ROOT, version=cfg.version)
        ui.render_dashboard(cfg, env_info)
        return 0

    if args.rebuild_media:
        cmd = build_rebuild_media_command(REPO_ROOT, cfg.media_mode, cfg.media_delta)
        rc, _ = run_streaming_command(cmd, {}, REPO_ROOT, "重建剪枝真无损 media.pak", ui)
        return rc

    if args.ios_ci_fetch or args.ios_ci_trigger:
        mode = "trigger" if args.ios_ci_trigger else "fetch"
        ipa_kwargs: dict[str, Any] = {
            "mode": mode,
            "ref": args.ios_ci_ref,
        }
        if args.rayburst_secret:
            ipa_kwargs["rayburst_secret"] = args.rayburst_secret
        if args.rayburst_dir:
            ipa_kwargs["rayburst_dir"] = args.rayburst_dir
        if args.no_rayburst:
            ipa_kwargs["no_rayburst"] = True
        got_ipa = acquire_ios_ipa_via_ci(REPO_ROOT, cfg, ui, **ipa_kwargs)
        if not got_ipa:
            return 1
        cfg.ios_engine_ipa = str(got_ipa)
        _persist_ios_engine_ipa(str(got_ipa))
        if not args.build and not args.plan and not args.verify:
            return 0

    if args.verify and not args.build and not args.plan:
        return verify_dist_artifacts(REPO_ROOT, cfg, ui, smoke_setup=args.smoke_setup)

    if args.plan or args.build:
        targets = [t.strip().lower() for t in (args.build or "windows,android,ios").split(",") if t.strip()]
        invalid = [t for t in targets if t not in ("windows", "android", "ios")]
        if invalid:
            print(f"ERROR: unknown target(s): {', '.join(invalid)}", file=sys.stderr)
            return 2
        env_info = collect_environment(REPO_ROOT, version=cfg.version)
        if args.plan:
            ui.render_dashboard(cfg, env_info)
            plan_cfg = dataclasses.replace(cfg)
            if len(targets) >= 2 and plan_cfg.media_mode == "lossless" and not plan_cfg.media_pak:
                plan_cfg.media_pak = str(shared_lossless_media_pak_path(REPO_ROOT))
                _safe_print(f"PLAN SHARED_MEDIA: {plan_cfg.media_pak}")
            for t in targets:
                cmd, _, warns = build_platform_plan(t, plan_cfg, env_info, REPO_ROOT)
                blockers = validate_target_readiness(t, cfg, env_info)
                _safe_print(f"PLAN {t}: {format_cmd(cmd)}")
                if t == "android":
                    _safe_print(f"  ANDROID_TRACK: {android_track_label(plan_cfg)}")
                for w in warns:
                    _safe_print(f"  WARN: {w}")
                for b in blockers:
                    _safe_print(f"  BLOCKER: {b}")
            return 0
        rc = execute_targets(
            targets,
            cfg,
            REPO_ROOT,
            ui,
            auto_yes=args.yes,
            keep_going=args.keep_going,
        )
        if rc == 0 and (args.verify or args.smoke_setup):
            return verify_dist_artifacts(repo_root=REPO_ROOT, cfg=cfg, ui=ui, smoke_setup=args.smoke_setup)
        return rc

    try:
        return interactive_loop(REPO_ROOT)
    except KeyboardInterrupt:
        return 130


if __name__ == "__main__":
    raise SystemExit(main())

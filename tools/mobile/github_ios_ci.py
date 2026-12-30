#!/usr/bin/env python3
"""Trigger, poll, and download unsigned iOS engine-only IPA artifacts from GitHub Actions.

Uses Python standard library HTTP requests so it works on Windows without requiring `gh` CLI.
Authentication is resolved in order:
  1. Explicit `--token` CLI argument
  2. Ignored local token file `work/out/github_token.txt` (if present)
  3. `GITHUB_TOKEN` / `GH_TOKEN` environment variables
  4. `gh auth token` (when GitHub CLI is installed and logged in)
  5. `git credential fill` for https://github.com (Windows Credential Manager / Git helper)

Artifact downloads can optionally route through a local **RayBurst** instance
(Extension API on port 29110 or Aria2 JSON-RPC on port 29100), configured via
CLI flags, environment variables (`LWSMF_RAYBURST_SECRET` / `RAYBURST_SECRET`),
or untracked `work/out/rayburst.json`, with automatic fallback to built-in HTTP.
"""
from __future__ import annotations

import argparse
import hashlib
import http.client
import json
import os
import re
import shutil
import ssl
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
import zipfile
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path, PurePosixPath
from typing import Any, Callable

import ios_inject_data

API_BASE = "https://api.github.com"
DEFAULT_WORKFLOW = "ios-unsigned.yml"
CUSTOM_TEMPLATES_WORKFLOW = "custom-templates.yml"
CUSTOM_TEMPLATE_ARTIFACTS: dict[str, tuple[str, str]] = {
    "windows": ("lwsmf-custom-template-windows-x86_64", "windows_release_x86_64.exe"),
    "android": ("lwsmf-custom-template-android-arm64", "android_release.apk"),
    "ios": ("lwsmf-custom-template-ios-arm64", "ios.zip"),
}
USER_AGENT = "lwsmf-release-packager"
RETRYABLE_HTTP_STATUS = frozenset((429, 500, 502, 503, 504))
RETRYABLE_TRANSPORT_ERRORS = (
    http.client.IncompleteRead,
    http.client.RemoteDisconnected,
    ConnectionResetError,
    TimeoutError,
    ssl.SSLError,
)


class GitHubCIError(RuntimeError):
    """Raised when GitHub Actions API requests or artifact downloads fail."""


class _NoAuthCrossHostRedirectHandler(urllib.request.HTTPRedirectHandler):
    """Strip Authorization header when redirected off api.github.com (e.g. Azure blob storage)."""

    def redirect_request(self, req, fp, code, msg, headers, newurl):  # type: ignore[override]
        redirected = super().redirect_request(req, fp, code, msg, headers, newurl)
        if redirected is None:
            return None
        def _origin(url: str) -> tuple[str, str, int | None]:
            parsed = urllib.parse.urlparse(url)
            scheme = parsed.scheme.lower()
            host = (parsed.hostname or "").lower()
            port = parsed.port if parsed.port is not None else (443 if scheme == "https" else 80 if scheme == "http" else None)
            return (scheme, host, port)

        if _origin(req.full_url) != _origin(newurl):
            redirected.remove_header("Authorization")
            redirected.remove_header("Accept")
        return redirected


class _CaptureRedirectHandler(urllib.request.HTTPRedirectHandler):
    """Capture the first HTTP redirect Location without downloading the payload body."""

    def __init__(self) -> None:
        self.redirect_url: str | None = None

    def redirect_request(self, req, fp, code, msg, headers, newurl):  # type: ignore[override]
        self.redirect_url = newurl
        return None


LOOPBACK_RAYBURST_HOSTS = frozenset(("127.0.0.1", "localhost", "::1"))


def _validate_loopback_host(raw_host: str) -> str:
    stripped = raw_host.strip()
    bare = stripped[1:-1] if stripped.startswith("[") and stripped.endswith("]") else stripped
    if bare.lower() not in LOOPBACK_RAYBURST_HOSTS:
        raise GitHubCIError(f"Refusing non-loopback RayBurst host: {raw_host!r}")
    return "[::1]" if bare == "::1" else bare.lower()


@dataclass
class RayBurstConfig:
    enabled: bool = True
    host: str = "127.0.0.1"
    port: int = 29110
    secret: str = ""
    rpc_port: int = 29100
    rpc_secret: str = ""
    download_dir: str = ""
    source: str = "none"

    @property
    def has_credentials(self) -> bool:
        return self.enabled and bool(self.secret or self.rpc_secret)


def _detect_rayburst_default_dir() -> str:
    """Read only the non-secret default download folder preference from RayBurst if present."""
    candidates: list[Path] = []
    if os.name == "nt":
        appdata = os.environ.get("APPDATA", "").strip()
        if appdata:
            candidates.append(Path(appdata) / "dev.aninsomniacy.rayburst/system.json")
    else:
        xdg = os.environ.get("XDG_CONFIG_HOME", "").strip() or str(Path.home() / ".config")
        candidates.append(Path(xdg) / "dev.aninsomniacy.rayburst/system.json")
        candidates.append(Path.home() / "Library/Application Support/dev.aninsomniacy.rayburst/system.json")

    for sys_json in candidates:
        if not sys_json.is_file():
            continue
        try:
            data = json.loads(sys_json.read_text(encoding="utf-8", errors="replace"))
        except (OSError, ValueError):
            continue
        if isinstance(data, dict):
            raw_dir = str(data.get("dir") or "").strip()
            if raw_dir:
                return raw_dir
    return str(Path.home() / "Downloads")


def resolve_rayburst_config(
    repo_root: Path,
    *,
    explicit_secret: str = "",
    explicit_port: int | None = None,
    explicit_rpc_secret: str = "",
    explicit_rpc_port: int | None = None,
    explicit_dir: str = "",
    disable: bool = False,
) -> RayBurstConfig:
    """Resolve RayBurst API/RPC configuration from CLI, env, and untracked work/out/rayburst.json."""
    cfg = RayBurstConfig(enabled=not disable)
    if disable:
        cfg.source = "disabled"
        return cfg

    sources: list[str] = []
    file_path = repo_root / "work/out/rayburst.json"
    if file_path.is_file():
        try:
            raw = json.loads(file_path.read_text(encoding="utf-8"))
        except (OSError, ValueError):
            raw = {}
        if isinstance(raw, dict):
            if raw.get("enabled") is False:
                cfg.enabled = False
            if raw.get("host"):
                cfg.host = _validate_loopback_host(str(raw["host"]))
            if isinstance(raw.get("port"), int) and raw["port"] > 0:
                cfg.port = int(raw["port"])
            if raw.get("secret"):
                cfg.secret = str(raw["secret"]).strip()
            if isinstance(raw.get("rpc_port"), int) and raw["rpc_port"] > 0:
                cfg.rpc_port = int(raw["rpc_port"])
            if raw.get("rpc_secret"):
                cfg.rpc_secret = str(raw["rpc_secret"]).strip()
            if raw.get("download_dir"):
                cfg.download_dir = str(raw["download_dir"]).strip()
            sources.append("work/out/rayburst.json")

    env_disable = os.environ.get("LWSMF_NO_RAYBURST", "").strip().lower()
    if env_disable in ("1", "true", "yes", "on"):
        cfg.enabled = False
        cfg.source = "env:LWSMF_NO_RAYBURST"
        return cfg

    for env_key in ("LWSMF_RAYBURST_SECRET", "RAYBURST_SECRET"):
        val = os.environ.get(env_key, "").strip()
        if val:
            cfg.secret = val
            sources.append(f"env:{env_key}")
            break
    for env_key in ("LWSMF_RAYBURST_RPC_SECRET", "RAYBURST_RPC_SECRET"):
        val = os.environ.get(env_key, "").strip()
        if val:
            cfg.rpc_secret = val
            sources.append(f"env:{env_key}")
            break
    for env_key in ("LWSMF_RAYBURST_PORT", "RAYBURST_PORT"):
        val = os.environ.get(env_key, "").strip()
        if val.isdigit() and int(val) > 0:
            cfg.port = int(val)
            break
    for env_key in ("LWSMF_RAYBURST_RPC_PORT", "RAYBURST_RPC_PORT"):
        val = os.environ.get(env_key, "").strip()
        if val.isdigit() and int(val) > 0:
            cfg.rpc_port = int(val)
            break
    for env_key in ("LWSMF_RAYBURST_DIR", "RAYBURST_DOWNLOAD_DIR"):
        val = os.environ.get(env_key, "").strip()
        if val:
            cfg.download_dir = val
            break

    if explicit_secret.strip():
        cfg.secret = explicit_secret.strip()
        sources.append("cli")
    if explicit_port is not None and explicit_port > 0:
        cfg.port = explicit_port
    if explicit_rpc_secret.strip():
        cfg.rpc_secret = explicit_rpc_secret.strip()
        if "cli" not in sources:
            sources.append("cli")
    if explicit_rpc_port is not None and explicit_rpc_port > 0:
        cfg.rpc_port = explicit_rpc_port
    if explicit_dir.strip():
        cfg.download_dir = explicit_dir.strip()

    if not cfg.download_dir:
        cfg.download_dir = _detect_rayburst_default_dir()
    cfg.source = ", ".join(dict.fromkeys(sources)) if sources else "none"
    return cfg


def _current_windows_user() -> str:
    user = os.environ.get("USERNAME", "").strip()
    domain = os.environ.get("USERDOMAIN", "").strip()
    if domain and user:
        return f"{domain}\\{user}"
    if user:
        return user
    try:
        proc = subprocess.run(
            ["whoami"],
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=5,
            check=False,
        )
        if proc.returncode == 0 and proc.stdout.strip():
            return proc.stdout.strip()
    except (OSError, subprocess.SubprocessError):
        pass
    return ""


def _unique_temp_sibling(path: Path) -> Path:
    return path.with_name(f".{path.name}.{os.getpid()}.{uuid.uuid4().hex}.tmp")


def _write_restricted_text_file(path: Path, content: str) -> None:
    """Write a secret/config file readable only by the current user."""
    if path.is_symlink():
        raise GitHubCIError(f"Refusing to write credential file through symlink: {path}")
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp_path = _unique_temp_sibling(path)
    nofollow = getattr(os, "O_NOFOLLOW", 0)
    flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | nofollow
    fd = os.open(tmp_path, flags, 0o600)
    try:
        if os.name != "nt":
            try:
                with os.fdopen(fd, "w", encoding="utf-8") as handle:
                    handle.write(content)
            except BaseException:
                try:
                    os.close(fd)
                except OSError:
                    pass
                raise
            os.chmod(tmp_path, 0o600)
        else:
            # Close empty temp file first, lock down ACLs before any secret bytes touch disk, then reopen to write.
            os.close(fd)
            owner = _current_windows_user()
            if not owner:
                raise GitHubCIError("Cannot determine current Windows user to restrict credential ACL")
            icacls_env = os.environ.copy()
            icacls_env["MSYS2_ARG_CONV_EXCL"] = "*"
            try:
                proc = subprocess.run(
                    ["icacls.exe", str(tmp_path), "/inheritance:r", "/grant:r", f"{owner}:F"],
                    stdin=subprocess.DEVNULL,
                    stdout=subprocess.DEVNULL,
                    stderr=subprocess.DEVNULL,
                    env=icacls_env,
                    timeout=10,
                    check=False,
                )
            except (OSError, subprocess.SubprocessError) as exc:
                raise GitHubCIError(f"Failed to restrict credential ACL via icacls.exe: {exc}") from exc
            if proc.returncode != 0:
                raise GitHubCIError(f"icacls.exe failed with exit code {proc.returncode}")
            if tmp_path.is_symlink():
                raise GitHubCIError(f"Refusing to write credential through symlink: {tmp_path}")
            reopen_flags = os.O_WRONLY | os.O_TRUNC | nofollow
            fd2 = os.open(tmp_path, reopen_flags, 0o600)
            try:
                with os.fdopen(fd2, "w", encoding="utf-8") as handle:
                    handle.write(content)
            except BaseException:
                try:
                    os.close(fd2)
                except OSError:
                    pass
                raise
        if path.is_symlink():
            raise GitHubCIError(f"Refusing to replace symlink credential path: {path}")
        os.replace(tmp_path, path)
    except BaseException:
        tmp_path.unlink(missing_ok=True)
        raise


def save_local_rayburst_config(
    repo_root: Path,
    *,
    secret: str = "",
    rpc_secret: str = "",
    port: int = 29110,
    rpc_port: int = 29100,
    download_dir: str = "",
    enabled: bool = True,
) -> Path:
    path = repo_root / "work/out/rayburst.json"
    path.parent.mkdir(parents=True, exist_ok=True)
    existing: dict[str, Any] = {}
    if path.is_file():
        try:
            loaded = json.loads(path.read_text(encoding="utf-8"))
            if isinstance(loaded, dict):
                existing = loaded
        except (OSError, ValueError):
            existing = {}
    existing["enabled"] = bool(enabled)
    existing["port"] = int(port)
    existing["rpc_port"] = int(rpc_port)
    if secret.strip():
        existing["secret"] = secret.strip()
    if rpc_secret.strip():
        existing["rpc_secret"] = rpc_secret.strip()
    if download_dir.strip():
        existing["download_dir"] = download_dir.strip()
    content = json.dumps(existing, ensure_ascii=False, indent=2) + "\n"
    _write_restricted_text_file(path, content)
    return path


class RayBurstDownloader:
    """Download pre-signed artifact URLs via local RayBurst RPC or Extension API."""

    def __init__(self, cfg: RayBurstConfig) -> None:
        cfg.host = _validate_loopback_host(cfg.host)
        self.cfg = cfg
        # Loopback-only downloader must never route local API/RPC secrets through system HTTP(S) proxies.
        self._opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))

    @property
    def base_url(self) -> str:
        return f"http://{self.cfg.host}:{self.cfg.port}"

    @property
    def rpc_url(self) -> str:
        return f"http://{self.cfg.host}:{self.cfg.rpc_port}/jsonrpc"

    def _ext_request(
        self,
        method: str,
        path: str,
        payload: dict[str, Any] | None = None,
        *,
        timeout: float = 10.0,
    ) -> Any:
        headers = {"Authorization": f"Bearer {self.cfg.secret}", "Accept": "application/json"}
        data: bytes | None = None
        if payload is not None:
            data = json.dumps(payload).encode("utf-8")
            headers["Content-Type"] = "application/json"
        req = urllib.request.Request(f"{self.base_url}{path}", data=data, headers=headers, method=method)
        try:
            with self._opener.open(req, timeout=timeout) as resp:
                raw = resp.read().decode("utf-8", errors="replace")
                return json.loads(raw) if raw.strip() else {}
        except urllib.error.HTTPError as exc:
            detail = exc.read().decode("utf-8", errors="replace").strip()
            raise GitHubCIError(f"RayBurst Extension API {method} {path} failed (HTTP {exc.code}): {detail}") from exc
        except (urllib.error.URLError, TimeoutError, ValueError) as exc:
            raise GitHubCIError(f"RayBurst Extension API {method} {path} error: {exc}") from exc

    def _rpc_call(self, method: str, params: list[Any], *, timeout: float = 10.0) -> Any:
        full_params = [f"token:{self.cfg.rpc_secret}", *params] if self.cfg.rpc_secret else list(params)
        body = json.dumps({"jsonrpc": "2.0", "id": "lwsmf", "method": method, "params": full_params}).encode("utf-8")
        req = urllib.request.Request(
            self.rpc_url,
            data=body,
            headers={"Content-Type": "application/json"},
            method="POST",
        )
        try:
            with self._opener.open(req, timeout=timeout) as resp:
                parsed = json.loads(resp.read().decode("utf-8", errors="replace"))
        except (urllib.error.URLError, TimeoutError, ValueError) as exc:
            raise GitHubCIError(f"RayBurst RPC {method} error: {exc}") from exc
        if isinstance(parsed, dict) and parsed.get("error"):
            err = parsed["error"]
            raise GitHubCIError(f"RayBurst RPC {method} error: {err}")
        return parsed.get("result") if isinstance(parsed, dict) else parsed

    def check_capabilities(self) -> dict[str, Any]:
        data = self._ext_request("GET", "/downloads/capabilities", timeout=3.0)
        if not isinstance(data, dict) or data.get("product") != "rayburst":
            raise GitHubCIError(f"Unexpected RayBurst capabilities payload: {data!r}")
        return data

    def probe_available(self) -> tuple[bool, str]:
        if not self.cfg.has_credentials:
            return False, "not configured"
        if self.cfg.rpc_secret:
            try:
                ver = self._rpc_call("aria2.getVersion", [], timeout=2.0)
                if isinstance(ver, dict):
                    return True, f"rpc:{self.cfg.rpc_port}"
            except GitHubCIError:
                pass
        if self.cfg.secret:
            try:
                caps = self.check_capabilities()
                return True, f"ext:{self.cfg.port} (v{caps.get('protocolVersion', '?')})"
            except GitHubCIError as exc:
                return False, str(exc)
        return False, "unreachable"

    def _download_via_rpc(self, url: str, dest: Path, *, timeout_seconds: int = 1800) -> bool:
        dest.parent.mkdir(parents=True, exist_ok=True)
        options = {"dir": str(dest.parent.resolve()), "out": dest.name}
        gid = self._rpc_call("aria2.addUri", [[url], options], timeout=15.0)
        if not isinstance(gid, str) or not gid:
            raise GitHubCIError(f"RayBurst RPC aria2.addUri did not return a gid: {gid!r}")
        print(f"RayBurst RPC task queued (gid={gid}) -> {dest}", flush=True)
        t0 = time.monotonic()
        while time.monotonic() - t0 < timeout_seconds:
            info = self._rpc_call("aria2.tellStatus", [gid], timeout=10.0)
            if isinstance(info, dict):
                status = str(info.get("status") or "")
                if status == "complete":
                    if dest.is_file() and dest.stat().st_size > 0:
                        return True
                    files = info.get("files") or []
                    if files and isinstance(files[0], dict) and files[0].get("path"):
                        src_path = Path(str(files[0]["path"]))
                        if src_path.is_symlink():
                            raise GitHubCIError(f"Refusing symlink RayBurst RPC output: {src_path}")
                        allowed_roots = [dest.parent.resolve()]
                        if self.cfg.download_dir:
                            allowed_roots.append(Path(self.cfg.download_dir).resolve())
                        resolved_src = src_path.resolve()
                        if not any(
                            resolved_src.is_relative_to(root) and resolved_src != root
                            for root in allowed_roots
                        ):
                            raise GitHubCIError(
                                f"Refusing RayBurst RPC file outside download directory: {src_path}"
                            )
                        if resolved_src.is_file() and resolved_src != dest.resolve():
                            tmp_dest = _unique_temp_sibling(dest)
                            try:
                                shutil.move(str(resolved_src), str(tmp_dest))
                                os.replace(tmp_dest, dest)
                            finally:
                                tmp_dest.unlink(missing_ok=True)
                            return True
                    raise GitHubCIError(f"RayBurst RPC completed task {gid} but file is missing at {dest}")
                if status in ("error", "removed"):
                    raise GitHubCIError(
                        f"RayBurst RPC task {gid} failed (status={status}): {info.get('errorMessage') or 'unknown'}"
                    )
            time.sleep(1.0)
        raise GitHubCIError(f"RayBurst RPC task {gid} timed out after {timeout_seconds}s")

    def _resolve_completed_ext_file(self, task: dict[str, Any], unique_name: str) -> Path | None:
        raw_task_name = str(task.get("name") or "").strip()
        task_name = PurePosixPath(raw_task_name.replace("\\", "/")).name if raw_task_name else ""
        safe_unique = PurePosixPath(str(unique_name).replace("\\", "/")).name
        search_dirs: list[Path] = []
        if self.cfg.download_dir:
            search_dirs.append(Path(self.cfg.download_dir))
        detected = Path(_detect_rayburst_default_dir())
        if detected not in search_dirs:
            search_dirs.append(detected)
        home_dl = Path.home() / "Downloads"
        if home_dl not in search_dirs:
            search_dirs.append(home_dl)

        for d in search_dirs:
            d_resolved = d.resolve()
            for cand_name in dict.fromkeys((task_name, safe_unique)):
                safe_name = Path(cand_name).name
                if not safe_name or safe_name in (".", ".."):
                    continue
                cand = d / safe_name
                if cand.is_symlink():
                    continue
                if cand.resolve().is_relative_to(d_resolved) and cand.is_file() and cand.stat().st_size > 0:
                    return cand
        return None

    def _download_via_extension_api(
        self,
        url: str,
        dest: Path,
        filename_hint: str,
        *,
        timeout_seconds: int = 1800,
    ) -> bool:
        self.check_capabilities()
        unique_name = f"lwsmf-ci-{uuid.uuid4().hex[:8]}-{Path(filename_hint).name}"
        payload = {
            "url": url,
            "filename": unique_name,
            "filenameSource": "browser",
            "verify": False,
            "ack": "final",
        }
        print(f"Submitting download to RayBurst Extension API ({self.base_url})...", flush=True)
        resp = self._ext_request("POST", "/add", payload, timeout=130.0)
        if not isinstance(resp, dict):
            raise GitHubCIError(f"Invalid RayBurst /add response: {resp!r}")
        action = str(resp.get("action") or "")
        gid = str(resp.get("gid") or "")
        if action == "cancelled":
            raise GitHubCIError("RayBurst download was cancelled in the desktop dialog")
        if action == "fallback":
            raise GitHubCIError(f"RayBurst requested browser fallback: {resp.get('reason') or 'unknown'}")
        if action not in ("added", "accepted"):
            raise GitHubCIError(f"Unexpected RayBurst /add action: {resp!r}")

        print(f"RayBurst accepted task ({action}, gid={gid or '-'}) -> locating {unique_name}...", flush=True)
        t0 = time.monotonic()
        while time.monotonic() - t0 < timeout_seconds:
            tasks_data = self._ext_request("GET", "/tasks", timeout=10.0)
            tasks = tasks_data.get("tasks") if isinstance(tasks_data, dict) else []
            matched: dict[str, Any] | None = None
            for item in tasks or []:
                if not isinstance(item, dict):
                    continue
                if gid and str(item.get("gid") or "") == gid:
                    matched = item
                    break
                if not gid and str(item.get("name") or "") == unique_name:
                    matched = item
                    break
            if matched is not None:
                status = str(matched.get("status") or "")
                if status == "complete":
                    src = self._resolve_completed_ext_file(matched, unique_name)
                    if src is None:
                        raise GitHubCIError(
                            f"RayBurst completed '{matched.get('name')}', but file was not found under "
                            f"{self.cfg.download_dir or 'RayBurst download folder'} (check --rayburst-dir)"
                        )
                    dest.parent.mkdir(parents=True, exist_ok=True)
                    tmp_dest = _unique_temp_sibling(dest)
                    try:
                        shutil.move(str(src), str(tmp_dest))
                        os.replace(tmp_dest, dest)
                    finally:
                        if tmp_dest.exists():
                            tmp_dest.unlink(missing_ok=True)
                    return True
                if status in ("error", "removed"):
                    raise GitHubCIError(f"RayBurst download failed (gid={matched.get('gid')}, status={status})")
            time.sleep(1.0)
        raise GitHubCIError(f"Timed out waiting for RayBurst download completion after {timeout_seconds}s")

    def download_to(self, url: str, dest: Path, filename_hint: str) -> bool:
        if not self.cfg.has_credentials:
            return False
        if self.cfg.rpc_secret:
            try:
                if self._download_via_rpc(url, dest):
                    return True
            except GitHubCIError:
                if not self.cfg.secret:
                    raise
        if self.cfg.secret:
            return self._download_via_extension_api(url, dest, filename_hint)
        return False


def inspect_rayburst(repo_root: Path) -> dict[str, Any]:
    """Non-blocking status check for dashboards and diagnostics."""
    cfg = resolve_rayburst_config(repo_root)
    if not cfg.enabled:
        return {"enabled": False, "configured": False, "reachable": False, "detail": "disabled", "download_dir": cfg.download_dir}
    if not cfg.has_credentials:
        return {"enabled": True, "configured": False, "reachable": False, "detail": "not configured", "download_dir": cfg.download_dir}
    ok, detail = RayBurstDownloader(cfg).probe_available()
    return {
        "enabled": True,
        "configured": True,
        "reachable": ok,
        "port": cfg.port,
        "rpc_port": cfg.rpc_port,
        "source": cfg.source,
        "detail": detail,
        "download_dir": cfg.download_dir,
    }


def parse_github_repo_from_remote(url: str) -> str | None:
    raw = url.strip()
    if not raw:
        return None
    m = re.match(r"^(?:https?://(?:[^@/]+@)?|ssh://git@|git@)github\.com[:/]([^/\s]+)/([^/\s]+?)(?:\.git)?/?$", raw, re.I)
    if not m:
        return None
    return f"{m.group(1)}/{m.group(2)}"


def detect_git_repo_and_branch(repo_root: Path) -> tuple[str | None, str]:
    repo_slug: str | None = None
    branch = "master"
    try:
        remote = subprocess.check_output(
            ["git", "-C", str(repo_root), "remote", "get-url", "origin"],
            text=True,
            stderr=subprocess.DEVNULL,
        ).strip()
        repo_slug = parse_github_repo_from_remote(remote)
    except Exception:  # noqa: BLE001
        pass
    try:
        b = subprocess.check_output(
            ["git", "-C", str(repo_root), "rev-parse", "--abbrev-ref", "HEAD"],
            text=True,
            stderr=subprocess.DEVNULL,
        ).strip()
        if b and b != "HEAD":
            branch = b
    except Exception:  # noqa: BLE001
        pass
    return repo_slug, branch


def iter_github_token_candidates(repo_root: Path, explicit_token: str = "") -> list[tuple[str, str]]:
    """Return ordered unique (token, source_label) candidates without exposing secrets."""
    candidates: list[tuple[str, str]] = []
    seen: set[str] = set()

    def add(tok: str | None, label: str) -> None:
        val = (tok or "").strip()
        if val and val not in seen:
            seen.add(val)
            candidates.append((val, label))

    add(explicit_token, "cli")

    token_file = repo_root / "work/out/github_token.txt"
    if token_file.is_file():
        add(token_file.read_text(encoding="utf-8", errors="replace"), "work/out/github_token.txt")

    for key in ("GITHUB_TOKEN", "GH_TOKEN"):
        add(os.environ.get(key, ""), f"env:{key}")

    gh_bin = shutil.which("gh")
    if gh_bin:
        try:
            proc = subprocess.run(
                [gh_bin, "auth", "token"],
                capture_output=True,
                text=True,
                encoding="utf-8",
                errors="replace",
                timeout=10,
                check=False,
            )
            if proc.returncode == 0:
                add(proc.stdout, "gh")
        except Exception:  # noqa: BLE001
            pass

    git_bin = shutil.which("git")
    if git_bin:
        try:
            env = os.environ.copy()
            env["GIT_TERMINAL_PROMPT"] = "0"
            env["GCM_INTERACTIVE"] = "never"
            proc = subprocess.run(
                [git_bin, "credential", "fill"],
                input="protocol=https\nhost=github.com\n\n",
                capture_output=True,
                text=True,
                encoding="utf-8",
                errors="replace",
                env=env,
                timeout=10,
                check=False,
            )
            if proc.returncode == 0:
                for line in proc.stdout.splitlines():
                    if line.startswith("password="):
                        add(line.split("=", 1)[1], "git-credential")
                        break
        except Exception:  # noqa: BLE001
            pass

    return candidates


def resolve_github_token(repo_root: Path, explicit_token: str = "") -> tuple[str | None, str]:
    """Return the first available (token, source_label) without printing or logging the secret."""
    candidates = iter_github_token_candidates(repo_root, explicit_token)
    if candidates:
        return candidates[0]
    return None, "none"


def select_working_client(
    repo: str,
    repo_root: Path,
    explicit_token: str = "",
) -> tuple[GitHubActionsClient, str]:
    """Pick the first GitHub token candidate that authenticates successfully against /repos/<repo>."""
    candidates = iter_github_token_candidates(repo_root, explicit_token)
    last_err: GitHubCIError | None = None
    for tok, label in candidates:
        client = GitHubActionsClient(repo, tok)
        try:
            client.canonicalize_repo()
            return client, label
        except GitHubCIError as exc:
            last_err = exc
            if "HTTP 401" in str(exc):
                continue
            raise
    if last_err is not None:
        raise last_err
    raise GitHubCIError(
        "No valid GitHub token found. Set GITHUB_TOKEN / GH_TOKEN, run `gh auth login`, "
        "or save a fine-grained PAT (actions:read+write, contents:read) in work/out/github_token.txt."
    )


def save_local_github_token(repo_root: Path, token: str) -> Path:
    path = repo_root / "work/out/github_token.txt"
    content = token.strip() + "\n"
    _write_restricted_text_file(path, content)
    return path


class GitHubActionsClient:
    def __init__(
        self,
        repo: str,
        token: str | None,
        *,
        max_attempts: int = 4,
        retry_base_delay: float = 0.75,
        rayburst: RayBurstDownloader | None = None,
    ) -> None:
        self.repo = repo
        self.token = token
        self.max_attempts = max(1, max_attempts)
        self.retry_base_delay = max(0.0, retry_base_delay)
        self.rayburst = rayburst
        self._opener = urllib.request.build_opener(_NoAuthCrossHostRedirectHandler)

    def _headers(self, accept: str = "application/vnd.github+json") -> dict[str, str]:
        headers = {
            "Accept": accept,
            "User-Agent": USER_AGENT,
            "X-GitHub-Api-Version": "2022-11-28",
        }
        if self.token:
            headers["Authorization"] = f"Bearer {self.token}"
        return headers

    def _retry_delay(self, attempt: int, retry_after: str | None = None) -> None:
        delay = min(8.0, self.retry_base_delay * (2 ** (attempt - 1)))
        if retry_after:
            try:
                delay = max(delay, min(30.0, float(retry_after)))
            except ValueError:
                pass
        if delay > 0:
            time.sleep(delay)

    @staticmethod
    def _http_error_message(method: str, path: str, exc: urllib.error.HTTPError) -> str:
        try:
            detail = exc.read().decode("utf-8", errors="replace").strip()
        except Exception:
            detail = ""
        msg = f"GitHub API {method} {path} failed (HTTP {exc.code})"
        if detail:
            try:
                parsed = json.loads(detail)
                if isinstance(parsed, dict) and parsed.get("message"):
                    msg += f": {parsed['message']}"
            except ValueError:
                msg += f": {detail[:200]}"
        if exc.code in (401, 403):
            msg += " (check GITHUB_TOKEN / GH_TOKEN permissions: actions:write + actions:read)"
        return msg

    def request_json(self, method: str, path: str, body: dict[str, Any] | None = None) -> tuple[int, Any]:
        url = path if path.startswith("http") else f"{API_BASE}{path}"
        data = json.dumps(body).encode("utf-8") if body is not None else None
        headers = self._headers()
        if data is not None:
            headers["Content-Type"] = "application/json"
        attempts = self.max_attempts if method.upper() in ("GET", "HEAD") else 1
        for attempt in range(1, attempts + 1):
            req = urllib.request.Request(url, data=data, headers=headers, method=method)
            try:
                with self._opener.open(req, timeout=30) as resp:
                    raw = resp.read()
                    parsed = json.loads(raw.decode("utf-8")) if raw else {}
                    return resp.status, parsed
            except urllib.error.HTTPError as exc:
                retryable = exc.code in RETRYABLE_HTTP_STATUS
                if retryable and attempt < attempts:
                    retry_after = exc.headers.get("Retry-After") if exc.headers else None
                    exc.close()
                    self._retry_delay(attempt, retry_after)
                    continue
                raise GitHubCIError(self._http_error_message(method, path, exc)) from exc
            except RETRYABLE_TRANSPORT_ERRORS as exc:
                if attempt < attempts:
                    self._retry_delay(attempt)
                    continue
                raise GitHubCIError(
                    f"GitHub API network error ({path}): {type(exc).__name__}: {exc} "
                    f"after {attempts} attempts"
                ) from exc
            except urllib.error.URLError as exc:
                if attempt < attempts:
                    self._retry_delay(attempt)
                    continue
                raise GitHubCIError(
                    f"GitHub API network error ({path}): {exc.reason} after {attempts} attempts"
                ) from exc
            except (UnicodeDecodeError, json.JSONDecodeError) as exc:
                if attempt < attempts:
                    self._retry_delay(attempt)
                    continue
                raise GitHubCIError(f"GitHub API returned an incomplete JSON response ({path}): {exc}") from exc

    def resolve_redirect_url(self, url: str) -> str:
        """Resolve GitHub artifact download 302 redirect to a pre-signed direct URL without reading the payload."""
        handler = _CaptureRedirectHandler()
        opener = urllib.request.build_opener(handler)
        for attempt in range(1, self.max_attempts + 1):
            req = urllib.request.Request(url, headers=self._headers(), method="GET")
            try:
                with opener.open(req, timeout=30) as resp:
                    return handler.redirect_url or resp.geturl() or url
            except urllib.error.HTTPError as exc:
                loc = handler.redirect_url or (exc.headers.get("Location") if exc.headers else None)
                if exc.code in (301, 302, 303, 307, 308) and loc:
                    exc.close()
                    return urllib.parse.urljoin(url, loc)
                if exc.code in RETRYABLE_HTTP_STATUS and attempt < self.max_attempts:
                    retry_after = exc.headers.get("Retry-After") if exc.headers else None
                    exc.close()
                    self._retry_delay(attempt, retry_after)
                    continue
                raise GitHubCIError(f"Failed to resolve artifact redirect URL (HTTP {exc.code})") from exc
            except (*RETRYABLE_TRANSPORT_ERRORS, urllib.error.URLError) as exc:
                if attempt < self.max_attempts:
                    self._retry_delay(attempt)
                    continue
                reason = getattr(exc, "reason", str(exc))
                raise GitHubCIError(
                    f"Network error resolving artifact redirect: {type(exc).__name__}: {reason}"
                ) from exc
        return url

    def download_file(self, url: str, dest: Path) -> None:
        if self.rayburst is not None and self.rayburst.cfg.has_credentials:
            ok_rb, _detail = self.rayburst.probe_available()
            if ok_rb:
                try:
                    direct_url = self.resolve_redirect_url(url)
                    if self.rayburst.download_to(direct_url, dest, dest.name):
                        return
                except GitHubCIError as exc:
                    print(
                        f"WARNING: RayBurst download failed ({exc}); falling back to built-in HTTP...",
                        file=sys.stderr,
                        flush=True,
                    )

        dest.parent.mkdir(parents=True, exist_ok=True)
        for attempt in range(1, self.max_attempts + 1):
            req = urllib.request.Request(url, headers=self._headers(), method="GET")
            tmp = _unique_temp_sibling(dest)
            try:
                with self._opener.open(req, timeout=180) as resp, tmp.open("wb") as out:
                    expected_raw = resp.headers.get("Content-Length") if resp.headers else None
                    expected = int(expected_raw) if expected_raw and expected_raw.isdigit() else None
                    copied = 0
                    while True:
                        chunk = resp.read(1 << 20)
                        if not chunk:
                            break
                        out.write(chunk)
                        copied += len(chunk)
                    if expected is not None and copied != expected:
                        raise http.client.IncompleteRead(b"", max(0, expected - copied))
                os.replace(tmp, dest)
                return
            except urllib.error.HTTPError as exc:
                tmp.unlink(missing_ok=True)
                retryable = exc.code in RETRYABLE_HTTP_STATUS
                if retryable and attempt < self.max_attempts:
                    retry_after = exc.headers.get("Retry-After") if exc.headers else None
                    exc.close()
                    self._retry_delay(attempt, retry_after)
                    continue
                exc.close()
                raise GitHubCIError(f"Failed to download artifact (HTTP {exc.code})") from exc
            except (*RETRYABLE_TRANSPORT_ERRORS, urllib.error.URLError) as exc:
                tmp.unlink(missing_ok=True)
                if attempt < self.max_attempts:
                    self._retry_delay(attempt)
                    continue
                reason = getattr(exc, "reason", str(exc))
                raise GitHubCIError(
                    f"Network error downloading artifact: {type(exc).__name__}: {reason} "
                    f"after {self.max_attempts} attempts"
                ) from exc
            except BaseException:
                tmp.unlink(missing_ok=True)
                raise

    def canonicalize_repo(self) -> str:
        """Follow GitHub repository rename redirects so POST workflow_dispatch hits the canonical repo."""
        _, data = self.request_json("GET", f"/repos/{self.repo}")
        if isinstance(data, dict) and data.get("full_name"):
            self.repo = str(data["full_name"])
        return self.repo

    def list_workflow_runs(
        self,
        workflow: str = DEFAULT_WORKFLOW,
        *,
        event: str | None = None,
        status: str | None = None,
        per_page: int = 15,
    ) -> list[dict[str, Any]]:
        params = [f"per_page={per_page}"]
        if event:
            params.append(f"event={urllib.parse.quote(event)}")
        if status:
            params.append(f"status={urllib.parse.quote(status)}")
        qs = "&".join(params)
        _, data = self.request_json("GET", f"/repos/{self.repo}/actions/workflows/{workflow}/runs?{qs}")
        runs = data.get("workflow_runs") if isinstance(data, dict) else []
        return [r for r in runs if isinstance(r, dict)]

    def dispatch_workflow(
        self,
        workflow: str,
        ref: str,
        version: str = "0.1.2",
        *,
        inputs: dict[str, Any] | None = None,
    ) -> dict[str, Any] | None:
        payload_inputs = (
            dict(inputs)
            if inputs is not None
            else {"version": version}
        )
        status, data = self.request_json(
            "POST",
            f"/repos/{self.repo}/actions/workflows/{workflow}/dispatches",
            {"ref": ref, "inputs": payload_inputs, "return_run_details": True},
        )
        if status == 204:
            return None
        if status not in (200, 201):
            raise GitHubCIError(f"Unexpected status dispatching {workflow}: HTTP {status}")
        if not isinstance(data, dict) or not re.fullmatch(r"[1-9][0-9]*", str(data.get("workflow_run_id"))):
            raise GitHubCIError("Dispatch response has no valid workflow_run_id")
        return data

    def describe_failed_steps(self, run_id: int) -> list[str]:
        try:
            _, data = self.request_json("GET", f"/repos/{self.repo}/actions/runs/{run_id}/jobs")
        except GitHubCIError:
            return []
        lines: list[str] = []
        for job in data.get("jobs") or []:
            if not isinstance(job, dict):
                continue
            jname = str(job.get("name") or "job")
            for st in job.get("steps") or []:
                if isinstance(st, dict) and st.get("conclusion") == "failure":
                    lines.append(f"{jname} / step #{st.get('number')}: {st.get('name')}")
        return lines

    def list_run_artifacts(self, run_id: int) -> list[dict[str, Any]]:
        _, data = self.request_json("GET", f"/repos/{self.repo}/actions/runs/{run_id}/artifacts")
        arts = data.get("artifacts") if isinstance(data, dict) else []
        return [a for a in arts if isinstance(a, dict) and not a.get("expired")]


_SHA256_HEX_RE = re.compile(r"^[0-9a-fA-F]{64}$")


def _sha256(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def _verify_artifact_digest(artifact_zip: Path, raw_digest: str, *, required: bool = False) -> None:
    digest = raw_digest.strip()
    if not digest:
        if required:
            raise GitHubCIError("Missing SHA-256 artifact digest")
        return
    if not digest.lower().startswith("sha256:"):
        raise GitHubCIError(f"Unsupported artifact digest algorithm: {digest}")
    expected = digest.split(":", 1)[1].strip().lower()
    if not _SHA256_HEX_RE.match(expected):
        raise GitHubCIError(f"Invalid artifact digest format: {digest}")
    actual = _sha256(artifact_zip)
    if actual != expected:
        raise GitHubCIError(
            f"Artifact digest mismatch for {artifact_zip.name}: expected={expected} actual={actual}"
        )


def _verify_ipa_sha256sums(ipa_path: Path, sums_path: Path, *, expected_name: str | None = None) -> None:
    target_name = expected_name or ipa_path.name
    entries: dict[str, str] = {}
    for raw_line in sums_path.read_text(encoding="utf-8", errors="replace").splitlines():
        line = raw_line.strip()
        if not line or line.startswith("#"):
            continue
        parts = line.split(None, 1)
        if len(parts) != 2:
            continue
        digest_hex = parts[0].strip().lower()
        name = Path(parts[1].strip().lstrip("*")).name
        if name:
            entries[name] = digest_hex
    expected = entries.get(target_name)
    if not expected:
        raise GitHubCIError(f"SHA256SUMS.txt is missing an entry for {target_name}")
    if not _SHA256_HEX_RE.match(expected):
        raise GitHubCIError(f"Invalid SHA-256 entry in SHA256SUMS.txt for {target_name}")
    actual = _sha256(ipa_path)
    if actual != expected:
        raise GitHubCIError(
            f"IPA checksum mismatch for {target_name}: expected={expected} actual={actual}"
        )


def _default_last_run_checkpoint_path(repo_root: Path | None = None) -> Path:
    base = repo_root if repo_root is not None else Path(__file__).resolve().parents[2]
    return base / "work/out/ios_ci/last_run.json"


def _write_last_run_checkpoint(
    checkpoint_path: Path,
    *,
    repo: str,
    workflow: str,
    run_id: int,
    run_url: str,
    status: str,
    conclusion: str,
) -> None:
    payload = {
        "repo": repo,
        "workflow": workflow,
        "run_id": int(run_id),
        "run_url": run_url,
        "status": status,
        "conclusion": conclusion,
        "updated_at": datetime.now(timezone.utc).isoformat(),
    }
    tmp = _unique_temp_sibling(checkpoint_path)
    try:
        checkpoint_path.parent.mkdir(parents=True, exist_ok=True)
        tmp.write_text(json.dumps(payload, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        os.replace(tmp, checkpoint_path)
    except OSError as exc:
        print(f"WARNING: failed to persist checkpoint {checkpoint_path.name}: {exc}", file=sys.stderr, flush=True)
    finally:
        tmp.unlink(missing_ok=True)


def _is_transient_poll_error(exc: GitHubCIError) -> bool:
    msg = str(exc)
    lower = msg.lower()
    if "network error" in lower or "incomplete json" in lower:
        return True
    return any(f"(HTTP {code})" in msg for code in RETRYABLE_HTTP_STATUS)


def _select_ipa_artifact(artifacts: list[dict[str, Any]], version: str) -> dict[str, Any] | None:
    expected = f"LWSMF-{version}-ios-arm64"
    return next((art for art in artifacts if art.get("name") == expected and not art.get("expired")), None)


def extract_ipa_from_artifact_zip(
    artifact_zip: Path,
    out_dir: Path,
    *,
    expected_digest: str = "",
    expected_ipa_name: str | None = None,
    verify_checksums: bool = True,
) -> Path:
    _verify_artifact_digest(artifact_zip, expected_digest)
    out_dir.mkdir(parents=True, exist_ok=True)
    staged_ipa: tuple[Path, Path] | None = None
    staged_sums: tuple[Path, Path] | None = None
    try:
        with zipfile.ZipFile(artifact_zip, "r") as zf:
            bad = zf.testzip()
            if bad is not None:
                raise GitHubCIError(f"Downloaded artifact ZIP failed CRC check at {bad}")
            for info in zf.infolist():
                if info.is_dir():
                    continue
                name = Path(info.filename).name
                if not name or name in (".", ".."):
                    continue
                is_ipa = name.lower().endswith(".ipa")
                is_sums = name == "SHA256SUMS.txt"
                if is_ipa and expected_ipa_name and (name != expected_ipa_name or staged_ipa is not None):
                    raise GitHubCIError(f"Expected a single {expected_ipa_name} in artifact ZIP")
                if not (is_ipa or is_sums):
                    continue
                dest = out_dir / name
                tmp = _unique_temp_sibling(dest)
                try:
                    with zf.open(info, "r") as src, tmp.open("wb") as dst:
                        shutil.copyfileobj(src, dst, length=1 << 20)
                except BaseException:
                    tmp.unlink(missing_ok=True)
                    raise
                if is_ipa:
                    if staged_ipa is not None:
                        staged_ipa[0].unlink(missing_ok=True)
                    staged_ipa = (tmp, dest)
                else:
                    if staged_sums is not None:
                        staged_sums[0].unlink(missing_ok=True)
                    staged_sums = (tmp, dest)

        if staged_ipa is None:
            raise GitHubCIError("Artifact ZIP did not contain an .ipa file")
        tmp_ipa, dest_ipa = staged_ipa
        with zipfile.ZipFile(tmp_ipa, "r") as zf:
            if zf.testzip() is not None:
                raise GitHubCIError(f"Extracted IPA failed ZIP CRC check: {dest_ipa.name}")
        if verify_checksums:
            if staged_sums is None:
                raise GitHubCIError("Artifact ZIP did not contain SHA256SUMS.txt")
            _verify_ipa_sha256sums(tmp_ipa, staged_sums[0], expected_name=dest_ipa.name)
        if staged_sums is not None:
            os.replace(staged_sums[0], staged_sums[1])
            staged_sums = None
        os.replace(tmp_ipa, dest_ipa)
        staged_ipa = None
        return dest_ipa
    finally:
        if staged_ipa is not None:
            staged_ipa[0].unlink(missing_ok=True)
        if staged_sums is not None:
            staged_sums[0].unlink(missing_ok=True)


def download_run_ipa(
    client: GitHubActionsClient,
    run_id: int,
    version: str,
    out_dir: Path,
    *,
    artifacts: list[dict[str, Any]] | None = None,
) -> Path:
    arts = artifacts if artifacts is not None else client.list_run_artifacts(run_id)
    chosen = _select_ipa_artifact(arts, version)
    if chosen is None:
        raise GitHubCIError(f"Workflow run {run_id} has no active LWSMF-{version}-ios-arm64 artifact")

    dl_url = str(chosen.get("archive_download_url") or "")
    if not dl_url:
        raise GitHubCIError(f"Artifact {chosen.get('name')} has no archive_download_url")

    size_mb = int(chosen.get("size_in_bytes") or 0) / (1024 * 1024)
    print(f"Downloading artifact {chosen.get('name')} ({size_mb:.2f} MiB) from run #{run_id}...", flush=True)
    safe_art = re.sub(r"[^A-Za-z0-9._-]+", "-", str(chosen.get("name") or f"LWSMF-{version}-ios-arm64")).strip("-")
    with tempfile.TemporaryDirectory(prefix="lwsmf-gh-art-") as tmp:
        art_zip = Path(tmp) / f"{safe_art}-run{run_id}.zip"
        client.download_file(dl_url, art_zip)
        ipa = extract_ipa_from_artifact_zip(
            art_zip,
            out_dir,
            expected_digest=str(chosen.get("digest") or ""),
            expected_ipa_name=f"LWSMF-{version}-ios-arm64.ipa",
            verify_checksums=True,
        )
    engine_issues = ios_inject_data.validate_custom_engine_ipa(ipa)
    if engine_issues:
        raise GitHubCIError("; ".join(engine_issues))
    return ipa


def fetch_latest_ios_ipa(
    client: GitHubActionsClient,
    version: str,
    out_dir: Path,
    workflow: str = DEFAULT_WORKFLOW,
    *,
    ref: str | None = None,
) -> tuple[Path, int]:
    client.canonicalize_repo()
    runs = client.list_workflow_runs(workflow, status="completed", per_page=20)
    expected = f"LWSMF-{version}-ios-arm64"

    for run in runs:
        if run.get("conclusion") != "success":
            continue
        if not _matches_run(run, ref, {"version": version}):
            continue
        run_id = int(run["id"])
        arts = client.list_run_artifacts(run_id)
        if _select_ipa_artifact(arts, version) is not None:
            ipa = download_run_ipa(client, run_id, version, out_dir, artifacts=arts)
            return ipa, run_id

    raise GitHubCIError(
        f"No completed successful {workflow} run with an active {expected} artifact found in {client.repo}. "
        "Trigger a new build first (--trigger)."
    )


def _matches_run(run: dict[str, Any], ref: str | None, inputs: dict[str, str] | None) -> bool:
    if run.get("event", "workflow_dispatch") != "workflow_dispatch":
        return False
    if ref is not None and run.get("head_branch") != re.sub(r"^refs/(heads|tags)/", "", ref):
        return False
    return inputs is None or "inputs" not in run or run["inputs"] == inputs


def _register_dispatched_run(
    client: GitHubActionsClient,
    workflow: str,
    *,
    ref: str,
    expected_inputs: dict[str, str],
    dispatch_fn: Callable[[], dict[str, Any] | None],
    poll_interval: int = 15,
    timeout_seconds: int = 180,
) -> tuple[int, str, float]:
    client.canonicalize_repo()
    previous = client.list_workflow_runs(workflow, event="workflow_dispatch", per_page=100)
    last_id = max((int(r["id"]) for r in previous), default=0)
    details = dispatch_fn()
    t0 = time.monotonic()
    if details is not None:
        # The returned ID is bound to this POST even when GitHub omits input metadata.
        if not _matches_run(details, ref if "head_branch" in details else None, expected_inputs):
            raise GitHubCIError("Dispatch response does not match the requested ref or inputs")
        rid = int(details["workflow_run_id"])
        run_url = str(details.get("html_url") or f"https://github.com/{client.repo}/actions/runs/{rid}")
        print(f"Workflow run started: #{rid}  {run_url}", flush=True)
        return rid, run_url, time.monotonic() - t0

    # A legacy 204 response has no ID. Only explicit inputs can identify a candidate.
    while time.monotonic() - t0 < timeout_seconds:
        time.sleep(min(poll_interval, 5))
        runs = client.list_workflow_runs(workflow, event="workflow_dispatch", per_page=100)
        matches = [
            run for run in runs
            if int(run["id"]) > last_id and _matches_run(run, ref, expected_inputs)
        ]
        if len(matches) > 1 or (matches and "inputs" not in matches[0]):
            raise GitHubCIError("Cannot identify dispatched run without a unique ref and input match")
        if matches:
            rid = int(matches[0]["id"])
            run_url = str(matches[0].get("html_url") or "")
            print(f"Workflow run started: #{rid}  {run_url}", flush=True)
            return rid, run_url, time.monotonic() - t0
        elapsed = int(time.monotonic() - t0)
        print(f"  waiting for GitHub Actions run to register... ({elapsed}s)", flush=True)

    raise GitHubCIError(f"Timed out after {timeout_seconds}s waiting for dispatched {workflow} run to register")


def _wait_for_workflow_run(
    client: GitHubActionsClient,
    workflow: str,
    run_id: int,
    *,
    run_url: str = "",
    ref: str | None = None,
    expected_inputs: dict[str, str] | None = None,
    poll_interval: int = 15,
    timeout_seconds: int = 3600,
    started_at: float | None = None,
    checkpoint_path: Path | None = None,
    max_consecutive_errors: int = 5,
) -> tuple[int, str]:
    cp_path = checkpoint_path if checkpoint_path is not None else _default_last_run_checkpoint_path()
    _write_last_run_checkpoint(
        cp_path,
        repo=client.repo,
        workflow=workflow,
        run_id=run_id,
        run_url=run_url,
        status="pending",
        conclusion="",
    )
    t0 = started_at if started_at is not None else time.monotonic()
    first = True
    consecutive_errors = 0
    error_limit = max(1, max_consecutive_errors)
    while time.monotonic() - t0 < timeout_seconds:
        if not first:
            time.sleep(poll_interval)
        first = False
        try:
            _, current = client.request_json("GET", f"/repos/{client.repo}/actions/runs/{run_id}")
        except GitHubCIError as exc:
            if not _is_transient_poll_error(exc):
                raise
            consecutive_errors += 1
            if consecutive_errors >= error_limit:
                raise
            print(
                f"  WARNING: transient error polling run #{run_id} "
                f"({consecutive_errors}/{error_limit - 1}): {exc}",
                file=sys.stderr,
                flush=True,
            )
            continue
        consecutive_errors = 0
        if current.get("id") != run_id or not _matches_run(current, ref, expected_inputs):
            raise GitHubCIError(f"Workflow run #{run_id} does not match the requested ID, ref or inputs")
        if not run_url:
            run_url = str(current.get("html_url") or "")
        status = str(current.get("status") or "unknown")
        conclusion = str(current.get("conclusion") or "")
        _write_last_run_checkpoint(
            cp_path,
            repo=client.repo,
            workflow=workflow,
            run_id=run_id,
            run_url=run_url,
            status=status,
            conclusion=conclusion,
        )
        elapsed = int(time.monotonic() - t0)
        print(f"  run #{run_id}: status={status} conclusion={conclusion or '-'} ({elapsed}s)", flush=True)
        if status == "completed":
            if conclusion != "success":
                failed_steps = client.describe_failed_steps(run_id)
                step_note = f" | failed step(s): {'; '.join(failed_steps)}" if failed_steps else ""
                raise GitHubCIError(f"Workflow run #{run_id} finished with conclusion={conclusion}{step_note}: {run_url}")
            return run_id, run_url

    raise GitHubCIError(f"Timed out after {timeout_seconds}s waiting for {workflow} run #{run_id}: {run_url}")


def _dispatch_and_wait_workflow(
    client: GitHubActionsClient,
    workflow: str,
    ref: str,
    *,
    expected_inputs: dict[str, str],
    dispatch_fn: Callable[[], dict[str, Any] | None],
    poll_interval: int = 15,
    timeout_seconds: int = 3600,
    checkpoint_path: Path | None = None,
) -> tuple[int, str]:
    t0 = time.monotonic()
    run_id, run_url, _ = _register_dispatched_run(
        client,
        workflow,
        ref=ref,
        expected_inputs=expected_inputs,
        dispatch_fn=dispatch_fn,
        poll_interval=poll_interval,
        timeout_seconds=min(timeout_seconds, 300),
    )
    return _wait_for_workflow_run(
        client,
        workflow,
        run_id,
        run_url=run_url,
        ref=ref,
        expected_inputs=expected_inputs,
        poll_interval=poll_interval,
        timeout_seconds=timeout_seconds,
        started_at=t0,
        checkpoint_path=checkpoint_path,
    )


def dispatch_ios_ipa_run(
    client: GitHubActionsClient,
    ref: str,
    version: str,
    workflow: str = DEFAULT_WORKFLOW,
    poll_interval: int = 15,
    timeout_seconds: int = 180,
    *,
    checkpoint_path: Path | None = None,
) -> tuple[int, str]:
    def _dispatch() -> dict[str, Any] | None:
        print(
            f"Dispatching {workflow} on {client.repo}@{ref} "
            f"(version={version}, custom template required)...",
            flush=True,
        )
        return client.dispatch_workflow(workflow, ref, version)

    run_id, run_url, _ = _register_dispatched_run(
        client,
        workflow,
        ref=ref,
        expected_inputs={"version": version},
        dispatch_fn=_dispatch,
        poll_interval=poll_interval,
        timeout_seconds=timeout_seconds,
    )
    if checkpoint_path is not None:
        _write_last_run_checkpoint(
            checkpoint_path,
            repo=client.repo,
            workflow=workflow,
            run_id=run_id,
            run_url=run_url,
            status="queued",
            conclusion="",
        )
    return run_id, run_url


def wait_and_download_ios_ipa(
    client: GitHubActionsClient,
    run_id: int,
    version: str,
    out_dir: Path,
    workflow: str = DEFAULT_WORKFLOW,
    poll_interval: int = 15,
    timeout_seconds: int = 3600,
    *,
    ref: str | None = None,
) -> tuple[Path, int]:
    client.canonicalize_repo()
    _wait_for_workflow_run(
        client,
        workflow,
        run_id,
        ref=ref,
        expected_inputs={"version": version},
        poll_interval=poll_interval,
        timeout_seconds=timeout_seconds,
        checkpoint_path=out_dir / "last_run.json",
    )
    ipa = download_run_ipa(client, run_id, version, out_dir)
    return ipa, run_id


def trigger_and_download_ios_ipa(
    client: GitHubActionsClient,
    ref: str,
    version: str,
    out_dir: Path,
    workflow: str = DEFAULT_WORKFLOW,
    poll_interval: int = 15,
    timeout_seconds: int = 3600,
) -> tuple[Path, int]:
    def _dispatch() -> dict[str, Any] | None:
        print(
            f"Dispatching {workflow} on {client.repo}@{ref} "
            f"(version={version}, custom template required)...",
            flush=True,
        )
        return client.dispatch_workflow(workflow, ref, version)

    run_id, _ = _dispatch_and_wait_workflow(
        client,
        workflow,
        ref,
        expected_inputs={"version": version},
        dispatch_fn=_dispatch,
        poll_interval=poll_interval,
        timeout_seconds=timeout_seconds,
        checkpoint_path=out_dir / "last_run.json",
    )
    ipa = download_run_ipa(client, run_id, version, out_dir)
    return ipa, run_id


def extract_template_from_artifact_zip(artifact_zip: Path, expected_filename: str, out_dir: Path) -> Path:
    out_dir.mkdir(parents=True, exist_ok=True)
    extracted: Path | None = None
    with zipfile.ZipFile(artifact_zip, "r") as zf:
        bad = zf.testzip()
        if bad is not None:
            raise GitHubCIError(f"Downloaded template artifact ZIP failed CRC check at {bad}")
        for info in zf.infolist():
            if info.is_dir():
                continue
            name = Path(info.filename).name
            if name != expected_filename:
                continue
            dest = out_dir / expected_filename
            tmp = _unique_temp_sibling(dest)
            try:
                with zf.open(info, "r") as src, tmp.open("wb") as dst:
                    shutil.copyfileobj(src, dst, length=1 << 20)
                os.replace(tmp, dest)
            finally:
                if tmp.exists():
                    tmp.unlink(missing_ok=True)
            extracted = dest
            break
    if extracted is None or not extracted.is_file() or extracted.stat().st_size <= 0:
        raise GitHubCIError(f"Template artifact ZIP did not contain {expected_filename}")
    return extracted


def _normalize_template_platforms(platform: str) -> tuple[str, ...]:
    if platform == "all":
        return ("windows", "android", "ios")
    if platform not in CUSTOM_TEMPLATE_ARTIFACTS:
        raise ValueError(f"unsupported template platform: {platform}")
    return (platform,)


def download_custom_templates(
    client: GitHubActionsClient,
    run_id: int,
    out_root: Path,
    platforms: tuple[str, ...] = ("windows", "android", "ios"),
    *,
    artifacts: list[dict[str, Any]] | None = None,
) -> dict[str, Path]:
    arts = artifacts if artifacts is not None else client.list_run_artifacts(run_id)
    by_name = {str(a.get("name") or ""): a for a in arts}
    downloaded: dict[str, Path] = {}
    for plat in platforms:
        art_name, filename = CUSTOM_TEMPLATE_ARTIFACTS[plat]
        chosen = by_name.get(art_name)
        if chosen is None:
            continue
        dl_url = str(chosen.get("archive_download_url") or "")
        if not dl_url:
            raise GitHubCIError(f"Artifact {art_name} has no archive_download_url")
        size_mb = int(chosen.get("size_in_bytes") or 0) / (1024 * 1024)
        print(f"Downloading custom template {art_name} ({size_mb:.2f} MiB) from run #{run_id}...", flush=True)
        safe_art = re.sub(r"[^A-Za-z0-9._-]+", "-", art_name).strip("-")
        with tempfile.TemporaryDirectory(prefix=f"lwsmf-tpl-{plat}-") as tmp:
            art_zip = Path(tmp) / f"{safe_art}-run{run_id}.zip"
            client.download_file(dl_url, art_zip)
            _verify_artifact_digest(art_zip, str(chosen.get("digest") or ""), required=True)
            downloaded[plat] = extract_template_from_artifact_zip(art_zip, filename, out_root / plat)
            if plat == "android":
                try:
                    extract_template_from_artifact_zip(art_zip, "android_source.zip", out_root / plat)
                except GitHubCIError:
                    pass
    if not downloaded:
        raise GitHubCIError(f"Workflow run #{run_id} has no downloadable custom template artifacts for {platforms}")
    return downloaded


def fetch_latest_custom_templates(
    client: GitHubActionsClient,
    out_root: Path,
    platform: str = "all",
    workflow: str = CUSTOM_TEMPLATES_WORKFLOW,
) -> tuple[dict[str, Path], int]:
    client.canonicalize_repo()
    wanted = _normalize_template_platforms(platform)
    runs = client.list_workflow_runs(workflow, status="completed", per_page=20)
    downloaded: dict[str, Path] = {}
    latest_run_id = 0

    for run in runs:
        if run.get("conclusion") != "success":
            continue
        remaining = tuple(p for p in wanted if p not in downloaded)
        if not remaining:
            break
        run_id = int(run["id"])
        arts = client.list_run_artifacts(run_id)
        if not arts:
            continue
        present_names = {str(a.get("name") or "") for a in arts}
        match_plats = tuple(p for p in remaining if CUSTOM_TEMPLATE_ARTIFACTS[p][0] in present_names)
        if not match_plats:
            continue
        downloaded.update(download_custom_templates(client, run_id, out_root, match_plats, artifacts=arts))
        if latest_run_id == 0:
            latest_run_id = run_id

    if not downloaded:
        raise GitHubCIError(
            f"No completed successful {workflow} run with active custom template artifacts found in {client.repo}."
        )
    return downloaded, latest_run_id


def trigger_and_download_custom_templates(
    client: GitHubActionsClient,
    ref: str,
    out_root: Path,
    platform: str = "all",
    workflow: str = CUSTOM_TEMPLATES_WORKFLOW,
    poll_interval: int = 15,
    timeout_seconds: int = 5400,
) -> tuple[dict[str, Path], int]:
    wanted = _normalize_template_platforms(platform)

    def _dispatch() -> dict[str, Any] | None:
        print(f"Dispatching {workflow} on {client.repo}@{ref} (platform={platform})...", flush=True)
        return client.dispatch_workflow(workflow, ref, inputs={"platform": platform})

    run_id, _ = _dispatch_and_wait_workflow(
        client,
        workflow,
        ref,
        expected_inputs={"platform": platform},
        dispatch_fn=_dispatch,
        poll_interval=poll_interval,
        timeout_seconds=timeout_seconds,
        checkpoint_path=out_root / "last_run.json",
    )
    downloaded = download_custom_templates(client, run_id, out_root, wanted)
    return downloaded, run_id


def main(argv: list[str] | None = None) -> int:
    repo_root = Path(__file__).resolve().parents[2]
    detected_repo, detected_branch = detect_git_repo_and_branch(repo_root)

    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--fetch-latest", action="store_true", help="Download the latest successful ios-unsigned.yml IPA artifact")
    mode.add_argument("--trigger", action="store_true", help="Trigger ios-unsigned.yml on GitHub Actions, wait, and download IPA")
    mode.add_argument("--dispatch-only", action="store_true", help="Trigger ios-unsigned.yml, print registered run_id, and exit")
    mode.add_argument("--wait-run-id", type=int, default=None, help="Wait for an existing ios-unsigned.yml run_id and download IPA")
    mode.add_argument("--fetch-templates", action="store_true", help="Download latest custom-templates.yml artifacts")
    mode.add_argument("--trigger-templates", action="store_true", help="Trigger custom-templates.yml, wait, and download artifacts")
    mode.add_argument("--status", action="store_true", help="Show detected repo/branch/token source and recent workflow runs")
    parser.add_argument("--repo", default=detected_repo or "", help="GitHub repository owner/name (default: git origin)")
    parser.add_argument("--ref", default=detected_branch, help="Branch or tag for dispatch, IPA lookup and run verification")
    parser.add_argument("--version", default="0.1.2", help="Package version input / expected artifact version")
    parser.add_argument("--template-platform", choices=("all", "windows", "android", "ios"), default="all", help="Target platform(s) for custom-templates.yml")
    parser.add_argument("--workflow", default=DEFAULT_WORKFLOW, help="Workflow file name")
    parser.add_argument("--out-dir", type=Path, default=None, help="Output directory (default: work/out/ios_ci/<version> or work/out/templates)")
    parser.add_argument("--token-stdin", action="store_true", help="Read GitHub token from stdin instead of environment/CLI")
    parser.add_argument("--token", default="", help="DEPRECATED: prefer GITHUB_TOKEN/GH_TOKEN env var or --token-stdin")
    parser.add_argument("--rayburst-secret", default="", help="DEPRECATED: prefer LWSMF_RAYBURST_SECRET env var")
    parser.add_argument("--rayburst-port", type=int, default=None, help="Optional RayBurst Extension API port (default: 29110)")
    parser.add_argument("--rayburst-rpc-secret", default="", help="DEPRECATED: prefer LWSMF_RAYBURST_RPC_SECRET env var")
    parser.add_argument("--rayburst-rpc-port", type=int, default=None, help="Optional RayBurst RPC port (default: 29100)")
    parser.add_argument("--rayburst-dir", default="", help="Optional RayBurst download directory override")
    parser.add_argument("--no-rayburst", action="store_true", help="Disable RayBurst and use built-in HTTP download")
    parser.add_argument("--poll-interval", type=int, default=15, help="Polling interval in seconds")
    parser.add_argument(
        "--timeout",
        type=int,
        default=None,
        help="Max wait seconds (default: 5400 for --trigger-templates, 3600 for --trigger)",
    )
    args = parser.parse_args(argv)

    if not args.repo:
        print("ERROR: unable to detect GitHub repository from git origin; pass --repo owner/name", file=sys.stderr)
        return 2

    explicit_token = args.token
    if args.token:
        print(
            "WARNING: --token exposes credentials in process lists and is deprecated; use GITHUB_TOKEN/GH_TOKEN or --token-stdin.",
            file=sys.stderr,
        )
    if args.token_stdin:
        explicit_token = sys.stdin.read().strip()
    if args.rayburst_secret:
        print(
            "WARNING: --rayburst-secret is deprecated; set LWSMF_RAYBURST_SECRET in the environment instead.",
            file=sys.stderr,
        )
    if args.rayburst_rpc_secret:
        print(
            "WARNING: --rayburst-rpc-secret is deprecated; set LWSMF_RAYBURST_RPC_SECRET in the environment instead.",
            file=sys.stderr,
        )

    rb_cfg = resolve_rayburst_config(
        repo_root,
        explicit_secret=args.rayburst_secret,
        explicit_port=args.rayburst_port,
        explicit_rpc_secret=args.rayburst_rpc_secret,
        explicit_rpc_port=args.rayburst_rpc_port,
        explicit_dir=args.rayburst_dir,
        disable=args.no_rayburst,
    )

    try:
        client, source = select_working_client(args.repo, repo_root, explicit_token)
        if rb_cfg.has_credentials:
            client.rayburst = RayBurstDownloader(rb_cfg)
        if args.status:
            rb_info = inspect_rayburst(repo_root) if not (args.rayburst_secret or args.no_rayburst) else {
                "enabled": rb_cfg.enabled,
                "configured": rb_cfg.has_credentials,
                "reachable": RayBurstDownloader(rb_cfg).probe_available()[0] if rb_cfg.has_credentials else False,
                "port": rb_cfg.port,
                "download_dir": rb_cfg.download_dir,
            }
            print(f"GITHUB_CI_STATUS repo={client.repo} ref={args.ref} token_source={source}")
            print(
                f"RAYBURST_STATUS enabled={rb_info.get('enabled')} configured={rb_info.get('configured')} "
                f"reachable={rb_info.get('reachable')} port={rb_info.get('port', rb_cfg.port)} "
                f"dir={rb_info.get('download_dir') or '-'}"
            )
            runs = client.list_workflow_runs(args.workflow, per_page=5)
            for r in runs:
                print(
                    f"  run=#{r.get('id')} status={r.get('status')} conclusion={r.get('conclusion') or '-'} "
                    f"branch={r.get('head_branch')} created={r.get('created_at')}"
                )
            return 0

        if args.fetch_templates or args.trigger_templates:
            tpl_root = args.out_dir or (repo_root / "work/out/templates")
            tpl_wf = CUSTOM_TEMPLATES_WORKFLOW if args.workflow == DEFAULT_WORKFLOW else args.workflow
            if args.fetch_templates:
                downloaded, run_id = fetch_latest_custom_templates(
                    client, tpl_root, platform=args.template_platform, workflow=tpl_wf
                )
            else:
                tpl_timeout = args.timeout if args.timeout is not None else 5400
                downloaded, run_id = trigger_and_download_custom_templates(
                    client,
                    args.ref,
                    tpl_root,
                    platform=args.template_platform,
                    workflow=tpl_wf,
                    poll_interval=max(5, args.poll_interval),
                    timeout_seconds=max(60, tpl_timeout),
                )
            for plat, dest in sorted(downloaded.items()):
                print(f"CUSTOM_TEMPLATE_CI_OK platform={plat} path={dest} run_id={run_id} bytes={dest.stat().st_size}")
            return 0

        out_dir = args.out_dir or (repo_root / "work/out/ios_ci" / args.version)
        if args.dispatch_only:
            disp_timeout = args.timeout if args.timeout is not None else 180
            run_id, run_url = dispatch_ios_ipa_run(
                client,
                args.ref,
                args.version,
                workflow=args.workflow,
                poll_interval=max(5, args.poll_interval),
                timeout_seconds=max(15, disp_timeout),
                checkpoint_path=out_dir / "last_run.json",
            )
            print(f"IOS_CI_DISPATCHED run_id={run_id} url={run_url or '-'}")
            return 0
        if args.wait_run_id is not None:
            if args.wait_run_id <= 0:
                print("ERROR: --wait-run-id must be a positive integer", file=sys.stderr)
                return 2
            ipa_timeout = args.timeout if args.timeout is not None else 3600
            ipa, run_id = wait_and_download_ios_ipa(
                client,
                args.wait_run_id,
                args.version,
                out_dir,
                workflow=args.workflow,
                ref=args.ref,
                poll_interval=max(5, args.poll_interval),
                timeout_seconds=max(60, ipa_timeout),
            )
        elif args.fetch_latest:
            ipa, run_id = fetch_latest_ios_ipa(client, args.version, out_dir, workflow=args.workflow, ref=args.ref)
        else:
            ipa_timeout = args.timeout if args.timeout is not None else 3600
            ipa, run_id = trigger_and_download_ios_ipa(
                client,
                args.ref,
                args.version,
                out_dir,
                workflow=args.workflow,
                poll_interval=max(5, args.poll_interval),
                timeout_seconds=max(60, ipa_timeout),
            )
    except GitHubCIError as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1

    sha = _sha256(ipa)
    print(f"IOS_CI_IPA_OK path={ipa} run_id={run_id} bytes={ipa.stat().st_size} sha256={sha}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

"""Build privately, verify the staged bytes, then publish by one rename."""

from __future__ import annotations

import os
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path
from typing import Callable

from . import REPO
from .assets import MEDIA, asset_files, check_bundle, snapshot
from .auditor import audit_rust
from .manifest import build_manifest, canonical, check_version, verify_manifest
from .platforms import PLATFORMS, select_platforms
from .redact import ReleaseError
from .sdk_probe import missing_tools


def _run(command: list[str], label: str, **environment: str) -> None:
    result = subprocess.run(command, cwd=REPO, env={**os.environ, **environment},
                            stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    if result.returncode:
        raise ReleaseError(f"{label} failed (exit {result.returncode})")


def _preflight(names: tuple[str, ...], dry_run: bool, assets_dir: Path | None) -> None:
    if not dry_run and "ios" in names and assets_dir is None:
        raise ReleaseError("ios: complete assets required; engine-only IPA release refused")
    if assets_dir is not None:
        asset_files(assets_dir)
    if dry_run:
        return
    for name in names:
        builder = PLATFORMS[name].builder
        if name != "cli" and not (REPO / "crates/lwsmf-shell/Cargo.toml").is_file():
            raise ReleaseError(f"{name}: lwsmf-shell is not in this checkout")
        if builder and not (REPO / builder).is_file():
            raise ReleaseError(f"{name}: platform build script unavailable")
        if missing := missing_tools(name):
            raise ReleaseError(f"{name}: missing " + ", ".join(missing))


def _build(name: str, destination: Path, assets: Path | None, version: str) -> None:
    spec = PLATFORMS[name]
    artifact = destination / spec.artifact
    if spec.builder:
        _run(spec.command(), f"{name} host build", LWSMF_VERSION=version,
             LWSMF_ARTIFACT=str(artifact), LWSMF_ASSETS_DIR=str(assets) if assets else "")
    else:
        target = REPO / "target"
        _run(spec.command(), f"{name} cargo build", CARGO_TARGET_DIR=str(target))
        if spec.target != "native":
            target /= spec.target
        shutil.copy2(target / "release-dist" / spec.artifact, artifact)
        if assets:
            snapshot(assets, destination)
    if not artifact.is_file() or artifact.is_symlink() or not artifact.stat().st_size:
        raise ReleaseError(f"{name}: builder produced no regular artifact")
    if spec.builder:
        check_bundle(name, artifact, assets)


def _check_privacy(root: Path) -> None:
    from tools.release_audit import PRIVACY_PATTERNS

    for path in root.rglob("*"):
        if path.suffix in {".json", ".txt"} and path.is_file():
            with path.open(encoding="utf-8") as stream:
                for line in stream:
                    if any(pattern.search(line) for _, pattern in PRIVACY_PATTERNS):
                        raise ReleaseError("privacy audit: sensitive data in release text")


def release_six(version: str, out: Path, platforms: tuple[str, ...] = tuple(PLATFORMS), *,
                dry_run: bool = False, assets_dir: Path | None = None, audits: bool = True,
                status: Callable[[str], None] = print) -> dict:
    check_version(version)
    names = select_platforms(",".join(platforms))
    destination = Path(out).resolve() / version
    if destination.exists() or destination.is_symlink():
        raise ReleaseError("version already exists; choose another version or output root")
    if not audits and not dry_run:
        raise ReleaseError("live releases require all audits")
    _preflight(names, dry_run, assets_dir)
    if audits:
        status("Checking unsafe code, build profiles and landscape locks")
        if errors := audit_rust(REPO):
            raise ReleaseError("Rust audit: " + "; ".join(errors))
        status("Checking repository privacy")
        _run([sys.executable, "tools/release_audit.py", "--repo-scan"], "privacy audit")
    destination.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=destination.parent) as work:
        root = Path(work) / version
        root.mkdir()
        assets = None
        if assets_dir is not None and not dry_run:
            status("Validating asset snapshot with lwsmf-cli")
            assets = Path(work) / "snapshot-data"
            snapshot(assets_dir, assets)
            _check_privacy(assets)
            _run(["cargo", "run", "--locked", "--profile", "release-dist", "-p", "lwsmf-cli",
                  "--", "verify-assets", "--game-data", str(assets / "game_data"),
                  "--media-pak", str(assets / MEDIA)], "asset verification")
        for name in names:
            spec = PLATFORMS[name]
            stage = root / name
            stage.mkdir()
            if dry_run:
                status(f"{name}: planning {spec.artifact}")
                (stage / "plan.json").write_bytes(canonical({
                    "platform": name, "target": spec.target, "command": spec.command(),
                    "artifact": spec.artifact, "assets_requested": assets_dir is not None,
                    "assets_required": name == "ios", "audits": audits,
                }))
            else:
                status(f"{name}: building {spec.artifact}")
                _build(name, stage, assets, version)
        status("Building SHA-256 manifest")
        document = build_manifest(root, dry_run=dry_run, assets_complete=assets is not None)
        if not verify_manifest(root):
            raise ReleaseError("manifest verification failed")
        if audits:
            _check_privacy(root)
        root.rename(destination)
    status("Manifest verified; " + ("dry-run plan only" if dry_run else "release staged"))
    return document

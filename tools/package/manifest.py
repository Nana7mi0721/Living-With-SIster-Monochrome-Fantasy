"""Canonical release inventory. Never resolve paths supplied by a manifest."""

from __future__ import annotations

import hashlib
import json
import re
from pathlib import Path
from typing import BinaryIO

from .platforms import PLATFORMS
from .redact import ReleaseError

MANIFEST = "manifests/release-manifest.json"
CHECKSUMS = "manifests/SHA256SUMS.txt"


def check_version(version: str) -> None:
    if not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._+-]{0,79}", version) or version.endswith("."):
        raise ReleaseError("invalid version identifier")
    if re.fullmatch(r"(?i)(con|prn|aux|nul|com\d|lpt\d)(\..*)?", version):
        raise ReleaseError("reserved version identifier")


def sha256(stream: BinaryIO) -> str:
    digest = hashlib.sha256()
    for chunk in iter(lambda: stream.read(1024 * 1024), b""):
        digest.update(chunk)
    return digest.hexdigest()


def canonical(data: dict) -> bytes:
    return (json.dumps(data, sort_keys=True, indent=2) + "\n").encode("utf-8")


def _files(root: Path) -> list[Path]:
    result = []
    for entry in root.iterdir():
        if entry.is_symlink() or getattr(entry, "is_junction", lambda: False)():
            raise ReleaseError("links not allowed in release tree")
        if entry.is_dir():
            result.extend(_files(entry))
        elif entry.is_file():
            result.append(entry)
        else:
            raise ReleaseError("non-regular release entry")
    return result


def _inventory(root: Path, dry_run: bool, assets_complete: bool) -> tuple[dict, bytes]:
    check_version(root.name)
    names = {entry.name for entry in root.iterdir()}
    selected = names - {"manifests"}
    if not selected or not selected <= PLATFORMS.keys() or root.is_symlink():
        raise ReleaseError("invalid platform layout")
    if not dry_run and "ios" in selected and not assets_complete:
        raise ReleaseError("ios: cannot release an engine-only IPA")
    platforms = {name: {"target": PLATFORMS[name].target, "artifacts": []} for name in sorted(selected)}
    sums = {}
    for path in sorted(_files(root), key=lambda item: item.as_posix()):
        relative = path.relative_to(root).as_posix()
        if relative in (MANIFEST, CHECKSUMS):
            continue
        name = relative.partition("/")[0]
        if name not in platforms or not re.fullmatch(r"[a-zA-Z0-9._/-]+", relative):
            raise ReleaseError("invalid artifact path")
        with path.open("rb") as stream:
            sums[relative] = sha256(stream)
        platforms[name]["artifacts"].append({
            "path": relative, "bytes": path.stat().st_size, "sha256": sums[relative],
        })
    for name in platforms:
        expected = "plan.json" if dry_run else PLATFORMS[name].artifact
        if f"{name}/{expected}" not in sums:
            raise ReleaseError(f"{name}: missing planned artifact")
    document = {
        "schema": "lwsmf.release", "schema_version": 1, "version": root.name,
        "dry_run": dry_run, "assets_complete": assets_complete, "platforms": platforms,
    }
    sums[MANIFEST] = hashlib.sha256(canonical(document)).hexdigest()
    checksums = "".join(f"{digest}  {path}\n" for path, digest in sorted(sums.items()))
    return document, checksums.encode("utf-8")


def build_manifest(dist_version_dir: Path, *, dry_run: bool, assets_complete: bool) -> dict:
    root = Path(dist_version_dir)
    (root / "manifests").mkdir(exist_ok=True)
    document, checksums = _inventory(root, dry_run, assets_complete)
    (root / MANIFEST).write_bytes(canonical(document))
    (root / CHECKSUMS).write_bytes(checksums)
    return document


def verify_manifest(dist_version_dir: Path) -> bool:
    root = Path(dist_version_dir)
    try:
        if root.is_symlink() or (root / "manifests").is_symlink() or (root / MANIFEST).is_symlink():
            return False
        if (root / MANIFEST).stat().st_size > 4 * 1024 * 1024:
            return False
        contents = (root / MANIFEST).read_bytes()
        data = json.loads(contents)
        if not all(isinstance(data[key], bool) for key in ("dry_run", "assets_complete")):
            return False
        expected, checksums = _inventory(root, data["dry_run"], data["assets_complete"])
        return (contents == canonical(expected) and (root / CHECKSUMS).stat().st_size == len(checksums)
                and (root / CHECKSUMS).read_bytes() == checksums)
    except (OSError, KeyError, ValueError, TypeError, RecursionError, ReleaseError):
        return False

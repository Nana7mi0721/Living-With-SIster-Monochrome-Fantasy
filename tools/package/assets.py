"""Allowlisted data snapshot shared by the verifier and platform builders."""

from __future__ import annotations

import shutil
from pathlib import Path
from zipfile import BadZipFile, ZipFile

from .host_audit import ipa_has_assets
from .manifest import sha256
from .redact import ReleaseError

MEDIA = "work/all/media.pak"
REQUIRED = ("game_data/manifest.json", "game_data/programs.lwsbin", MEDIA)
OPTIONAL = ("game_data/programs.json", "game_data/map_tiles.json")


def asset_files(root: Path) -> list[str]:
    files = list(REQUIRED)
    for base in ("game_data/database.json", *OPTIONAL):
        variants = [name for name in (base, base + ".br") if (root / name).is_file()]
        if len(variants) > 1 or (not variants and base not in OPTIONAL):
            raise ReleaseError("assets: expected one database and unambiguous JSON variants")
        files.extend(variants)
    for name in files:
        path = root / name
        if (not path.is_file() or path.stat().st_size == 0 or path.is_symlink()
                or not path.resolve().is_relative_to(root.resolve())):
            raise ReleaseError("assets: missing, empty or linked data file")
    return files


def snapshot(source: Path, output: Path) -> None:
    for name in asset_files(source):
        path = output / name
        path.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(source / name, path)


def check_bundle(name: str, artifact: Path, assets: Path | None) -> None:
    if name == "ios" and (assets is None or not ipa_has_assets(artifact)):
        raise ReleaseError("ios: invalid or engine-only IPA")
    try:
        with ZipFile(artifact) as archive:
            members = archive.namelist()
            if len(members) != len(set(members)) or not members:
                raise ReleaseError(f"{name}: invalid bundle members")
            if assets is None:
                return
            roots = [item.removesuffix(MEDIA) for item in members if item.endswith("/" + MEDIA) or item == MEDIA]
            if len(roots) != 1:
                raise ReleaseError(f"{name}: expected one embedded media pack")
            for relative in asset_files(assets):
                original = assets / relative
                info = archive.getinfo(roots[0] + relative)
                if info.file_size != original.stat().st_size:
                    raise ReleaseError(f"{name}: embedded asset size mismatch")
                with archive.open(info) as embedded, original.open("rb") as source:
                    if sha256(embedded) != sha256(source):
                        raise ReleaseError(f"{name}: embedded asset checksum mismatch")
    except (BadZipFile, KeyError, RuntimeError, NotImplementedError) as exc:
        raise ReleaseError(f"{name}: invalid bundle or missing assets") from exc

#!/usr/bin/env python3
"""Release payload & repository hygiene audit for LWSMF.

Usage:
  python tools/release_audit.py --dist dist/LWSMF-0.1.2-windows-x64
  python tools/release_audit.py --repo-scan
"""
from __future__ import annotations

import argparse
import json
import os
import re
import subprocess
import sys
from pathlib import Path, PurePosixPath

try:
    from pack_media import read_pak_entries, read_pak_index
    import brotli_json
except ImportError:
    sys.path.insert(0, str(Path(__file__).resolve().parent))
    from pack_media import read_pak_entries, read_pak_index
    import brotli_json

REQUIRED_FILES = [
    "game/Lwsmf.exe",
    "game/Lwsmf.pck",
    "game/data_Lwsmf_windows_x86_64/Lwsmf.dll",
    "game_data/manifest.json",
    "work/all/media.pak",
    "work/all/BasicData/CDataBase.project",
    "work/all/BasicData/DataBase.project",
    "work/all/BasicData/SysDatabase.project",
]

BROTLI_OR_PLAIN_GAME_DATA = [
    "game_data/programs.json",
    "game_data/database.json",
    "game_data/map_tiles.json",
]

FORBIDDEN_STAGE_DIRS = [
    ".github",
    "converter",
    "docs",
    "oracle",
    "tools",
    "work/all/save",
    "work/all/MapChip",
    "work/all/MapData",
    "work/all/SystemFile",
    "work/all/mods",
    "work/all/.cache",
    "mods",
]

PRIVACY_PATTERNS: list[tuple[str, re.Pattern[str]]] = [
    ("hardcoded SteamLibrary path", re.compile(r"[A-Za-z]:[/\\]SteamLibrary[/\\]", re.I)),
    (
        "hardcoded Windows user home path",
        re.compile(
            r"(?<![A-Za-z0-9_])(?:[A-Za-z]:[/\\]|/[a-zA-Z]/)Users[/\\]"
            r"(?!(?:Public|Default|Default User|All Users|runner)\b)[A-Za-z0-9._-]+",
            re.I,
        ),
    ),
    (
        "hardcoded POSIX user home path",
        re.compile(r"(?:^|[\s\"'=(])/(?:Users|home)/(?!(?:runner|Shared)\b)[A-Za-z0-9._-]+/"),
    ),
    ("legacy repo identifier", re.compile(r"im[o]to[ _-]life", re.I)),
    (
        "personal email",
        re.compile(
            r"\b[A-Za-z0-9._%+-]+@"
            r"(?!example\.(?:com|org|net)\b|users\.noreply\.github\.com\b|github\.com\b|localhost\b)"
            r"(?:[A-Za-z0-9-]+\.)+"
            r"(?!png\b|jpg\b|jpeg\b|webp\b|gif\b|svg\b|tres\b|tscn\b)[A-Za-z]{2,}\b",
            re.I,
        ),
    ),
]

PROBE_EXTENSIONS = ("", ".png", ".jpg", ".bmp", ".jpeg", ".webp", ".ogg", ".mp3", ".wav")
MEDIA_EXTS = {".png", ".jpg", ".jpeg", ".bmp", ".webp", ".ogg", ".mp3", ".wav", ".ico", ".ttf", ".otf"}
WOLF_CTRL_RE = re.compile(
    r"\\(?:cself|self|cdb|udb|sdb|sys|font|space|sp|ax|ay|mx|my|at|[vscfmi-])\[",
    re.I,
)
LEADING_REL_RE = re.compile(r"^(?:\.\./|\./)+")


def _nonempty_file(path: Path) -> bool:
    return path.is_file() and path.stat().st_size > 0


def _logical_asset_path(item: dict) -> str:
    value = item.get("logical") or item.get("path") or item.get("source") or ""
    return str(value).replace("\\", "/").lstrip("/")


def _load_local_privacy_patterns(
    repo_root: Path,
    errors: list[str] | None = None,
) -> list[tuple[str, re.Pattern[str]]]:
    patterns_path = repo_root / "tools/local_privacy_patterns.txt"
    if not patterns_path.is_file():
        return []
    loaded: list[tuple[str, re.Pattern[str]]] = []
    try:
        lines = patterns_path.read_text(encoding="utf-8").splitlines()
    except OSError as exc:
        if errors is not None:
            errors.append(f"unreadable local privacy patterns file {patterns_path.name}: {exc}")
        return []
    for lineno, raw_line in enumerate(lines, 1):
        expr = raw_line.strip()
        if not expr or expr.startswith("#"):
            continue
        try:
            loaded.append((f"local pattern #{lineno}", re.compile(expr, re.I)))
        except re.error as exc:
            if errors is not None:
                errors.append(f"invalid regex in tools/local_privacy_patterns.txt:{lineno}: {exc}")
    return loaded


def _scan_text_privacy(
    path: Path,
    rel_label: str,
    errors: list[str],
    extra_patterns: list[tuple[str, re.Pattern[str]]] | None = None,
) -> None:
    try:
        text = path.read_text(encoding="utf-8", errors="ignore")
    except OSError as exc:
        errors.append(f"unreadable text file {rel_label}: {exc}")
        return
    patterns = PRIVACY_PATTERNS if not extra_patterns else [*PRIVACY_PATTERNS, *extra_patterns]
    for lineno, line in enumerate(text.splitlines(), 1):
        for label, pat in patterns:
            if pat.search(line):
                errors.append(f"privacy/path leak ({label}) at {rel_label}:{lineno}")


def _scan_decoded_json_privacy(
    data: object,
    rel_label: str,
    errors: list[str],
    patterns: list[tuple[str, re.Pattern[str]]],
) -> None:
    def walk(node: object) -> None:
        if isinstance(node, dict):
            for key, value in node.items():
                walk(key)
                walk(value)
        elif isinstance(node, list):
            for value in node:
                walk(value)
        elif isinstance(node, str):
            for label, pattern in patterns:
                if pattern.search(node):
                    errors.append(f"privacy/path leak ({label}) at {rel_label}:1")

    walk(data)


def _scan_json_privacy(
    path: Path,
    rel_label: str,
    errors: list[str],
    patterns: list[tuple[str, re.Pattern[str]]],
) -> bool:
    try:
        if path.name.lower().endswith(".json.br"):
            raw = brotli_json.decompress_bytes(path.read_bytes()).decode("utf-8")
        else:
            raw = path.read_text(encoding="utf-8")
        data = json.loads(raw)
    except (OSError, UnicodeError, ValueError, RuntimeError, subprocess.SubprocessError):
        return False
    _scan_decoded_json_privacy(data, rel_label, errors, patterns)
    return True


def audit(
    dist: Path,
    strict: bool = False,
    missing_out: list[str] | None = None,
    lossless: bool | None = None,
) -> tuple[list[str], dict[str, int]]:
    errors: list[str] = []
    stats = {"files": 0, "bytes": 0, "pak_entries": 0, "assets": 0}

    if not dist.is_dir():
        return [f"dist directory not found: {dist}"], stats

    for rel in REQUIRED_FILES:
        if not _nonempty_file(dist / rel):
            errors.append(f"missing or empty: {rel}")

    binary = dist / "game_data/programs.lwsbin"
    has_binary = binary.exists() or binary.is_symlink()
    for rel in BROTLI_OR_PLAIN_GAME_DATA:
        if rel == "game_data/programs.json" and has_binary:
            continue
        if not _nonempty_file(dist / rel) and not _nonempty_file(dist / f"{rel}.br"):
            errors.append(f"missing or empty: {rel} (or {rel}.br)")

    for rel in FORBIDDEN_STAGE_DIRS:
        if (dist / rel).exists():
            errors.append(f"forbidden directory must not be shipped: {rel}")

    for dat in (dist / "work/all/BasicData").glob("*.dat") if (dist / "work/all/BasicData").is_dir() else []:
        errors.append(f"redundant loose .dat in release: work/all/BasicData/{dat.name}")

    game_dir = dist / "game"
    if game_dir.is_dir():
        for pdb in game_dir.rglob("*.pdb"):
            errors.append(f"debug symbol file shipped: {pdb.relative_to(dist).as_posix()}")

    pck_path = dist / "game/Lwsmf.pck"
    if pck_path.is_file():
        needles = (
            b"core_cs.Tests/",
            b"addons/godot_ai",
            b"res://tests/",
            b"res://tests_gd/",
            b"mobile_data/",
        )
        found: set[bytes] = set()
        chunk_size = 1024 * 1024
        overlap = max(len(n) for n in needles) - 1
        tail = b""
        with pck_path.open("rb") as pck_fh:
            while len(found) < len(needles):
                chunk = pck_fh.read(chunk_size)
                if not chunk:
                    break
                buf = tail + chunk
                for needle in needles:
                    if needle not in found and needle in buf:
                        found.add(needle)
                        errors.append(
                            f"Lwsmf.pck contains excluded dev content matching {needle.decode('utf-8')}"
                        )
                tail = buf[-overlap:] if overlap > 0 else b""

    pak_paths: set[str] = set()
    pak_is_lossless = False
    pak_file = dist / "work/all/media.pak"
    if pak_file.is_file():
        try:
            entries = read_pak_entries(pak_file)
            stats["pak_entries"] = len(entries)
            pak_paths = {rel.replace("\\", "/").lower() for rel, _ in entries}
            pak_is_lossless = any(
                (len(raw) >= 12 and raw[:4] == b"RIFF" and raw[8:12] == b"WEBP") or raw.startswith(b"WOLFDLT")
                for _, raw in entries
            )
        except Exception as exc:  # noqa: BLE001 - report corrupted pack cleanly
            errors.append(f"invalid work/all/media.pak: {exc}")
    allow_pruned_mapchip = pak_is_lossless if lossless is None else bool(lossless)

    manifest_path = dist / "game_data/manifest.json"
    manifest: dict = {}
    if manifest_path.is_file():
        try:
            manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
        except Exception as exc:  # noqa: BLE001
            errors.append(f"invalid game_data/manifest.json: {exc}")
            manifest = {}

    if has_binary:
        from mobile.android_data import validate_lwsbin_file

        try:
            validate_lwsbin_file(binary)
        except ValueError as exc:
            errors.append(f"game_data/programs.lwsbin: {exc}")
        except OSError:
            errors.append("unreadable game_data/programs.lwsbin")

    for rel_json in ("programs.json", "database.json", "map_tiles.json"):
        p = dist / "game_data" / rel_json
        p_br = dist / "game_data" / f"{rel_json}.br"
        if p.is_file():
            try:
                json.loads(p.read_text(encoding="utf-8"))
            except Exception as exc:  # noqa: BLE001
                errors.append(f"invalid game_data/{rel_json}: {exc}")
        elif p_br.is_file():
            try:
                json.loads(brotli_json.decompress_bytes(p_br.read_bytes()).decode("utf-8"))
            except Exception as exc:  # noqa: BLE001
                errors.append(f"invalid game_data/{rel_json}.br: {exc}")

    for item in manifest.get("assets") or []:
        if not isinstance(item, dict):
            continue
        logical = _logical_asset_path(item)
        if not logical:
            continue
        low = logical.lower()
        if low.startswith("basicdata/"):
            if low.endswith(".project") and not _nonempty_file(dist / "work/all" / logical):
                errors.append(f"manifest project missing: work/all/{logical}")
            stats["assets"] += 1
            continue
        if allow_pruned_mapchip and low.startswith("mapchip/"):
            stats["assets"] += 1
            continue
        ext = Path(low).suffix
        if ext in MEDIA_EXTS or not ext:
            if not any((low + probe) in pak_paths for probe in PROBE_EXTENSIONS):
                errors.append(f"manifest asset missing in media.pak: {logical}")
                continue
        stats["assets"] += 1

    forbidden_dist_suffixes = (
        ".sav", ".sav.prev", ".wolf", ".keystore", ".jks",
        ".p12", ".pfx", ".pem", ".key", ".bak", ".tmp",
    )
    dist_text_exts = {
        ".txt", ".md", ".json", ".cfg", ".ini", ".bat", ".sh",
        ".ps1", ".log", ".xml", ".yml", ".yaml", ".csv",
    }
    local_patterns = _load_local_privacy_patterns(Path(__file__).resolve().parent.parent, errors)
    for path in dist.rglob("*"):
        if path.is_file():
            stats["files"] += 1
            stats["bytes"] += path.stat().st_size
            rel_label = path.relative_to(dist).as_posix()
            low_name = path.name.lower()
            if any(low_name.endswith(sfx) for sfx in forbidden_dist_suffixes):
                errors.append(f"forbidden file extension in dist: {rel_label}")
            patterns = PRIVACY_PATTERNS if not local_patterns else [*PRIVACY_PATTERNS, *local_patterns]
            if low_name.endswith(".json.br"):
                if not _scan_json_privacy(path, rel_label, errors, patterns):
                    errors.append(f"failed to scan brotli JSON for privacy: {rel_label}")
            elif path.suffix.lower() == ".json":
                if not _scan_json_privacy(path, rel_label, errors, patterns):
                    _scan_text_privacy(path, rel_label, errors, local_patterns)
            elif path.suffix.lower() in dist_text_exts:
                _scan_text_privacy(path, rel_label, errors, local_patterns)

    prog_path = dist / "game_data/programs.json"
    prog_br_path = dist / "game_data/programs.json.br"
    if (prog_path.is_file() or prog_br_path.is_file()) and pak_paths:
        programs = prog_path if prog_path.is_file() else prog_br_path
        try:
            total_refs, miss = audit_program_assets(programs, pak_paths)
        except (OSError, ValueError, RuntimeError, subprocess.SubprocessError):
            errors.append(f"failed to check program assets: game_data/{programs.name}")
            return errors, stats
        stats["program_asset_total"] = total_refs
        stats["program_asset_missing"] = len(miss)
        if missing_out is not None:
            missing_out.extend(miss)
        if strict and miss:
            errors.append(
                f"program assets missing in media.pak ({len(miss)}/{total_refs}): "
                + ", ".join(miss[:10])
            )

    return errors, stats


def audit_program_assets(programs_json: Path, pak_paths: set[str]) -> tuple[int, list[str]]:
    """Cross-check static picture/audio asset references in programs.json(.br) against media.pak."""
    if programs_json.suffix.lower() == ".br":
        data = json.loads(brotli_json.decompress_bytes(programs_json.read_bytes()).decode("utf-8"))
    else:
        data = json.loads(programs_json.read_text(encoding="utf-8"))
    basenames = {PurePosixPath(p).name for p in pak_paths}
    refs: set[str] = set()

    def walk(node: object) -> None:
        if isinstance(node, dict):
            if node.get("op") in (140, 150):
                for raw in node.get("strings") or []:
                    if not isinstance(raw, str):
                        continue
                    norm = raw.strip().replace("\\", "/")
                    low = LEADING_REL_RE.sub("", norm.lower())
                    if (
                        not norm
                        or low.startswith("<")
                        or WOLF_CTRL_RE.search(raw)
                        or "%" in norm
                        or "/" not in norm
                    ):
                        continue
                    if low.startswith("save/"):
                        continue
                    if PurePosixPath(low).suffix in MEDIA_EXTS:
                        refs.add(norm)
            for v in node.values():
                walk(v)
        elif isinstance(node, list):
            for x in node:
                walk(x)

    walk(data)
    missing: list[str] = []
    for ref in sorted(refs):
        low = LEADING_REL_RE.sub("", ref.lower())
        if low.startswith("save/"):
            continue
        if low in pak_paths:
            continue
        stem = PurePosixPath(low).with_suffix("").as_posix()
        if any((stem + ext) in pak_paths for ext in PROBE_EXTENSIONS if ext):
            continue
        if PurePosixPath(low).name in basenames:
            continue
        missing.append(ref)
    return len(refs), missing


def _git_env() -> dict[str, str]:
    env = dict(os.environ)
    for key in list(env):
        if key == "GIT_CONFIG_COUNT" or key.startswith(("GIT_CONFIG_KEY_", "GIT_CONFIG_VALUE_")):
            env.pop(key)
    return env


def repo_scan(repo_root: Path) -> list[str]:
    """Scan tracked repository text files for privacy and hardcoded path leaks."""
    errors: list[str] = []
    candidates: list[str] = []
    used_git = False
    if (repo_root / ".git").exists():
        try:
            proc = subprocess.run(
                ["git", "-C", str(repo_root), "ls-files", "-z", "--cached", "--others", "--exclude-standard"],
                capture_output=True,
                check=False,
                env=_git_env(),
            )
            if proc.returncode == 0:
                used_git = True
                candidates = [
                    item.decode("utf-8", errors="replace").strip()
                    for item in proc.stdout.split(b"\0")
                    if item
                ]
        except OSError:
            used_git = False
    if not used_git:
        skip_dirs = {
            ".git", ".godot", "work", "dist", "release", "target", "build",
            "__pycache__", "node_modules", ".recon", "_wolfref", "mod", "game_data",
        }
        for p in sorted(repo_root.rglob("*")):
            if not p.is_file():
                continue
            rel = p.relative_to(repo_root).as_posix()
            parts = p.relative_to(repo_root).parts[:-1]
            if any(part in skip_dirs for part in parts) or rel.startswith("godot/mobile_data/"):
                continue
            candidates.append(rel)

    exclude_prefixes = ("docs/vendor/", "docs/review/", "docs/archive/")
    forbidden_repo_suffixes = (
        ".sav", ".sav.prev", ".wolf", ".keystore", ".jks", ".p12", ".pfx", ".pem", ".key",
    )
    sensitive_dirs = (
        repo_root / "dist",
        repo_root / "godot/mobile_data",
        repo_root / "docs/vendor",
        repo_root / "docs/review",
        repo_root / "docs/archive",
    )
    for base_dir in sensitive_dirs:
        if not base_dir.is_dir():
            continue
        for sp in sorted(base_dir.rglob("*")):
            if not sp.is_file():
                continue
            low_name = sp.name.lower()
            if any(low_name.endswith(sfx) for sfx in forbidden_repo_suffixes):
                rel_sp = sp.relative_to(repo_root).as_posix()
                errors.append(f"forbidden secret or copyrighted archive file: {rel_sp}")
    exclude_files = {"tools/local_privacy_patterns.txt", "tools/local.env.sh"}
    text_exts = {
        ".cs", ".gd", ".py", ".sh", ".ps1", ".cfg", ".godot", ".csproj",
        ".yml", ".yaml", ".md", ".txt", ".bat", ".tscn", ".rs", ".toml", ".json",
        ".kt", ".kts", ".java", ".js", ".html", ".css", ".ini", ".gradle", ".swift",
        ".xml", ".properties", ".pro", ".mm", ".m", ".h",
        ".tmpl", ".iss", ".csv", ".ct", ".import", ".uid",
        ".env", ".plist", ".entitlements", ".pbxproj", ".xcconfig",
        ".props", ".targets", ".sln",
    }
    text_names = {".editorconfig", ".gitattributes", ".gitignore", ".env"}
    extra_patterns = _load_local_privacy_patterns(repo_root, errors)
    for rel in candidates:
        if not rel:
            continue
        if rel in exclude_files or rel.startswith(exclude_prefixes):
            continue
        p = repo_root / rel
        if not p.is_file():
            continue
        if p.suffix.lower() not in text_exts and p.name not in text_names:
            continue
        _scan_text_privacy(p, rel, errors, extra_patterns)
    return errors


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Audit LWSMF release staging or repo privacy hygiene")
    parser.add_argument("--dist", default="dist/LWSMF-0.1.2-windows-x64", help="release directory to audit")
    parser.add_argument("--repo-scan", action="store_true", help="scan tracked production/tool/core-doc files for leaks")
    parser.add_argument("--asset-audit", action="store_true", help="cross-check game_data/programs.json against work/all/media.pak")
    parser.add_argument("--strict", action="store_true", help="fail non-zero if --asset-audit finds any unreferenced/stub misses")
    parser.add_argument("--allow-missing-assets", action="store_true", help="allow missing programs.json asset references in audit mode")
    parser.add_argument("--lossless", action="store_true", help="apply pack_media.py lossless MapChip pruning when checking the manifest")
    args = parser.parse_args(argv)

    if args.asset_audit:
        repo_root = Path(__file__).resolve().parent.parent
        pak_file = repo_root / "work/all/media.pak"
        prog_plain = repo_root / "game_data/programs.json"
        prog_br = repo_root / "game_data/programs.json.br"
        prog_file = prog_plain if prog_plain.is_file() else (prog_br if prog_br.is_file() else None)
        if not pak_file.is_file() or prog_file is None:
            print("ASSET_AUDIT_SKIPPED missing work/all/media.pak or game_data/programs.json(.br)")
            return 1 if args.strict else 0
        pak_paths = read_pak_index(pak_file)
        total_refs, missing = audit_program_assets(prog_file, pak_paths)
        print(
            f"ASSET_AUDIT_REPORT total={total_refs} matched={total_refs - len(missing)} "
            f"missing={len(missing)} pak_entries={len(pak_paths)}"
        )
        for ref in missing[:20]:
            print(f"- {ref}")
        return 1 if (args.strict and missing) else 0

    if args.repo_scan:
        repo_root = Path(__file__).resolve().parent.parent
        errors = repo_scan(repo_root)
        if errors:
            print("REPO_PRIVACY_AUDIT_FAIL")
            for err in errors:
                print(f"- {err}")
            return 1
        print("REPO_PRIVACY_AUDIT_OK leaks=0")
        return 0

    dist = Path(args.dist).resolve()
    missing_prog_assets: list[str] = []
    errors, stats = audit(
        dist,
        strict=not args.allow_missing_assets,
        missing_out=missing_prog_assets,
        lossless=True if args.lossless else None,
    )
    if missing_prog_assets:
        print(
            f"PROGRAM_ASSET_MISSING count={len(missing_prog_assets)} "
            f"total={stats.get('program_asset_total', 0)}"
        )
        for ref in missing_prog_assets[:20]:
            print(f"- {ref}")
    if errors:
        print("RELEASE_AUDIT_FAIL")
        for error in errors:
            print(f"- {error}")
        return 1

    print(
        "RELEASE_AUDIT_OK "
        f"files={stats['files']} bytes={stats['bytes']} "
        f"pak_entries={stats['pak_entries']} assets={stats['assets']} "
        f"program_asset_missing={stats.get('program_asset_missing', 0)}"
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())

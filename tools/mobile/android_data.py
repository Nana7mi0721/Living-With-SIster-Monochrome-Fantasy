#!/usr/bin/env python3
"""Stage and verify Android mobile_data payloads and exported APKs for LWSMF.

Adapts the proven APK packaging pattern to LWSMF's data contract:
- Game data JSON files are staged with `.blob` suffixes as raw payloads.
- Database schemas (`work/all/BasicData/*.project`) are staged with `.blob`.
- A current programs.lwsbin replaces programs.json and stays seekable even with --brotli.
- `work/all/media.pak` is staged with `.blob.cfb` (so Android AssetManager keeps
  it STORED/uncompressed rather than deflating 400+ MB on APK build) and marked
  `"direct_res": true` in `mobile_data_manifest.json` for zero-copy `res://`
  reading without unpacking into `user://`.
- `mobile_data_manifest.json` records payload_digest & staging_version.
"""
from __future__ import annotations

import argparse
import hashlib
import io
import json
import os
import re
import shutil
import stat
import struct
import sys
import tempfile
import zipfile
import zlib
from pathlib import Path, PurePosixPath
from typing import BinaryIO, NoReturn

SCRIPT_DIR = Path(__file__).resolve().parent
TOOLS_DIR = SCRIPT_DIR.parent
REPO_ROOT = SCRIPT_DIR.parents[1]
if str(TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIR))

import brotli_json  # noqa: E402
import pack_media  # noqa: E402

MANIFEST_FILENAME = "mobile_data_manifest.json"
BLOB_SUFFIX = ".blob"
MEDIA_BLOB_SUFFIX = ".blob.cfb"
FONT_PAK_NAMES = {"lolita.ttf", "data/lolita.ttf"}
GAME_DATA_FILES = ("manifest.json", "programs.json", "database.json", "map_tiles.json")
BROTLI_GAME_DATA_FILES = set(brotli_json.BROTLI_JSON_NAMES)
LWSBIN_HEADER = struct.Struct("<8sIIiiiqqqq")
COMMON_INDEX = struct.Struct("<iqi16xI")
MAP_INDEX = struct.Struct("<iqi")
MIB = 1024 * 1024
PROJECT_FILES = ("CDataBase.project", "DataBase.project", "SysDatabase.project")
FORBIDDEN_SAVE_RE = re.compile(r"^(savedata.*\.sav(\.prev)?|save_\d+\.json|quicksave\.json|system\.json|.*\.(rpgsave|rvdata2|rxdata))(\.bak)?$", re.I)
FORBIDDEN_APK_PREFIXES = (
    "assets/core_cs.tests/",
    "assets/converter/",
    "assets/docs/",
    "assets/mobile_data/converter/",
    "assets/mobile_data/docs/",
    "assets/mobile_data/oracle/",
    "assets/mobile_data/tools/",
    "assets/oracle/",
    "assets/tools/",
    "addons/godot_ai/",
    "assets/tests/",
    "assets/tests_gd/",
    "assets/mobile_data/work/all/save/",
)


def fail(message: str) -> NoReturn:
    print(f"error: {message}", file=sys.stderr)
    raise SystemExit(1)


def is_within(path: Path, parent: Path) -> bool:
    try:
        path.relative_to(parent)
        return True
    except ValueError:
        return False


def ensure_safe_dest(dest: Path, allow_temp: bool = False) -> Path:
    if dest.is_symlink():
        fail(f"refusing symlink staging destination: {dest}")
    resolved = dest.resolve()
    allowed_mobile = (REPO_ROOT / "godot" / "mobile_data").resolve()
    allowed_work_out = (REPO_ROOT / "work" / "out").resolve()
    if resolved == allowed_mobile:
        return resolved
    if resolved != allowed_work_out and is_within(resolved, allowed_work_out):
        return resolved
    if allow_temp:
        return resolved
    fail(f"refusing destination outside godot/mobile_data or work/out: {dest}")
    raise AssertionError("unreachable")


def pak_has_font(pak_path: Path) -> bool:
    try:
        names = pack_media.read_pak_index(pak_path)
    except (OSError, ValueError, struct.error, IndexError):
        return False
    return any(n.lstrip("/") in FONT_PAK_NAMES for n in names)


def apk_pak_has_font(zf: zipfile.ZipFile, entry: str) -> bool:
    try:
        with zf.open(entry, "r") as f:
            header = f.read(pack_media.HEADER_SIZE)
            if len(header) < pack_media.HEADER_SIZE or header[:8] != pack_media.MAGIC:
                return False
            ver, flags, count, index_offset, index_size = struct.unpack("<HHIQQ", header[8:])
            if ver != pack_media.VERSION or flags != 0:
                return False
            f.seek(index_offset)
            enc_idx = f.read(index_size)
            if len(enc_idx) != index_size:
                return False
            idx = pack_media.xor_bytes(enc_idx, index_offset)
            pos = 0
            for _ in range(count):
                plen, _off, _sz, _crc = struct.unpack_from("<HQQI", idx, pos)
                pos += 22
                rel = idx[pos : pos + plen].decode("utf-8", errors="replace").replace("\\", "/").lstrip("/").lower()
                pos += plen
                if rel in FONT_PAK_NAMES:
                    return True
            return False
    except (OSError, ValueError, struct.error, IndexError, zipfile.BadZipFile):
        return False


def _read_lwsbin_index(stream: BinaryIO, length: int) -> tuple[bytes, bytes]:
    """Validate the boot index and leave the stream at the first record."""
    header = stream.read(LWSBIN_HEADER.size)
    if len(header) != LWSBIN_HEADER.size:
        raise ValueError("truncated programs.lwsbin header")
    magic, version, flags, strings, events, maps, pool_at, events_at, maps_at, data_at = LWSBIN_HEADER.unpack(header)
    if (magic, version, flags) != (b"LWSBIN01", 1, 0):
        raise ValueError("invalid programs.lwsbin header")
    if not (
        0 <= strings <= 512 * 1024 and 0 <= events <= 65_536 and 0 <= maps <= min(strings, 16_384)
        and pool_at == LWSBIN_HEADER.size and strings * 4 <= events_at - pool_at <= 32 * MIB
        and maps_at == events_at + events * COMMON_INDEX.size
        and data_at == maps_at + maps * MAP_INDEX.size and 0 <= length - data_at <= 32 * MIB
    ):
        raise ValueError("invalid programs.lwsbin section boundaries")

    metadata = stream.read(data_at - pool_at)
    if len(metadata) != data_at - pool_at:
        raise ValueError("truncated programs.lwsbin metadata")
    pos = 0
    pool_size = events_at - pool_at
    for _ in range(strings):
        if pos + 4 > pool_size:
            raise ValueError("truncated programs.lwsbin string length")
        size, = struct.unpack_from("<i", metadata, pos)
        pos += 4
        if not 0 <= size <= MIB or pos + size > pool_size:
            raise ValueError("invalid programs.lwsbin string bounds")
        try:
            metadata[pos:pos + size].decode("utf-8")
        except UnicodeDecodeError as exc:
            raise ValueError("invalid programs.lwsbin UTF-8") from exc
        pos += size
    if pos != pool_size:
        raise ValueError("invalid programs.lwsbin pool size")

    next_offset = data_at
    for count, layout, minimum in ((events, COMMON_INDEX, 4), (maps, MAP_INDEX, 5)):
        previous = None
        for _ in range(count):
            row = layout.unpack_from(metadata, pos)
            record_id, offset, size = row[:3]
            if previous is not None and record_id <= previous:
                raise ValueError("invalid programs.lwsbin index order")
            if offset != next_offset or not minimum <= size <= 16 * MIB or offset + size > length:
                raise ValueError("invalid programs.lwsbin record extent")
            # Map filenames own the first maps string IDs. Only events store a title ID.
            if layout is COMMON_INDEX and row[3] >= strings:
                raise ValueError("invalid programs.lwsbin title string ID")
            previous = record_id
            next_offset += size
            pos += layout.size
    if next_offset != length:
        raise ValueError("invalid programs.lwsbin payload size")
    return header, metadata


def validate_lwsbin_bytes(data: bytes) -> None:
    _read_lwsbin_index(io.BytesIO(data), len(data))


def validate_lwsbin_file(path: Path) -> None:
    if not stat.S_ISREG(path.lstat().st_mode):
        raise ValueError("programs.lwsbin must be a regular file")
    with path.open("rb") as stream:
        _read_lwsbin_index(stream, os.fstat(stream.fileno()).st_size)


def _json_sources(game_data: Path, name: str) -> list[Path]:
    candidates = [game_data / name]
    if name in BROTLI_GAME_DATA_FILES:
        candidates.append(game_data / (name + ".br"))
    return sorted((p for p in candidates if p.is_file() and p.stat().st_size),
                  key=lambda p: (p.stat().st_mtime_ns, p.suffix == ".br"), reverse=True)


def _valid_program_json(path: Path) -> bool:
    try:
        raw = path.read_bytes()
        if path.suffix == ".br":
            raw = brotli_json.decompress_bytes(raw)
        return isinstance(json.loads(raw.decode("utf-8")), dict)
    except Exception:  # Brotli providers have different exceptions for malformed input.
        return False


def _program_source(game_data: Path) -> Path:
    sources = _json_sources(game_data, "programs.json")
    binary = game_data / "programs.lwsbin"
    try:
        info = binary.lstat()
    except FileNotFoundError:
        if sources:
            return sources[0]
        raise ValueError("missing or empty programs.json(.br) or programs.lwsbin") from None
    if stat.S_ISLNK(info.st_mode):
        raise ValueError("refusing symlink programs.lwsbin")
    if not stat.S_ISREG(info.st_mode) or not info.st_size:
        raise ValueError("invalid or empty programs.lwsbin")
    try:
        validate_lwsbin_file(binary)
    except ValueError as exc:
        for source in sources:
            if _valid_program_json(source):
                return source
        raise ValueError(f"{exc}, no valid programs.json(.br) fallback") from exc
    if sources and info.st_mtime_ns < sources[0].stat().st_mtime_ns:
        return sources[0]
    return binary


def game_data_sources(game_data: Path) -> list[Path]:
    sources = []
    for name in GAME_DATA_FILES:
        if name == "programs.json":
            sources.append(_program_source(game_data))
            continue
        candidates = _json_sources(game_data, name)
        if not candidates:
            raise ValueError(f"missing or empty game_data file: {name}")
        sources.append(candidates[0])
    return sources


def collect_plan(
    game_data_dir: Path,
    work_all_dir: Path,
    media_pak_override: Path | None = None,
    font_path: Path | None = None,
    allow_missing_font: bool = False,
) -> list[tuple[str, Path, bool]]:
    """Return list of (logical_rel_posix, source_path, compact_json)."""
    items: list[tuple[str, Path, bool]] = []
    gd = game_data_dir.resolve()
    wa = work_all_dir.resolve()
    try:
        sources = game_data_sources(gd)
    except ValueError as exc:
        fail(str(exc))
    except OSError:
        fail("cannot read game_data files")
    for src in sources:
        items.append((f"game_data/{src.name}", src, src.name in BROTLI_GAME_DATA_FILES))

    for name in PROJECT_FILES:
        src = wa / "BasicData" / name
        if not src.is_file() or src.stat().st_size <= 0:
            fail(f"missing or empty project schema: {src}")
        items.append((f"work/all/BasicData/{name}", src, False))

    pak_src = (media_pak_override or (wa / "media.pak")).resolve()
    if not pak_src.is_file() or pak_src.stat().st_size <= 0:
        fail(f"missing or empty media.pak: {pak_src}")
    items.append(("work/all/media.pak", pak_src, False))

    if font_path is not None:
        f = font_path.resolve()
        if not f.is_file() or f.stat().st_size <= 0:
            fail(f"font file missing or empty: {font_path}")
        items.append(("work/all/Lolita.ttf", f, False))
    elif not allow_missing_font and not pak_has_font(pak_src):
        fail(
            "Lolita.ttf missing: pass --font /path/to/Lolita.ttf, include Lolita.ttf in media.pak, "
            "or pass --allow-missing-font"
        )

    return items


def _compact_json_bytes(src: Path) -> bytes:
    return brotli_json.compact_json_bytes(src)


def payload_digest(items: list[tuple[str, Path, bool]], use_brotli: bool = False) -> str:
    h = hashlib.sha256()
    if use_brotli:
        h.update(b"brotli=1\0")
    for logical, src, compact in sorted(items, key=lambda kv: kv[0]):
        h.update(logical.encode("utf-8") + b"\0")
        if compact:
            raw = _compact_json_bytes(src)
            h.update(brotli_json.compress_bytes(raw, quality=11) if use_brotli else raw)
        else:
            with src.open("rb") as f:
                for chunk in iter(lambda: f.read(1 << 20), b""):
                    h.update(chunk)
        h.update(b"\0")
    return h.hexdigest()


def cmd_plan(args: argparse.Namespace) -> int:
    items = collect_plan(
        args.game_data,
        args.work_all,
        args.media_pak,
        args.font,
        allow_missing_font=args.allow_missing_font,
    )
    total_raw = sum(p.stat().st_size for _, p, _ in items)
    media_override = str(args.media_pak) if args.media_pak else "-"
    print(f"ANDROID_DATA_PLAN entries={len(items)} source_bytes={total_raw} brotli={args.brotli} media_override={media_override}")
    for logical, src, compact in items:
        direct_res = logical.endswith("media.pak")
        logical_out = (logical + ".br") if (args.brotli and compact) else logical
        suffix = MEDIA_BLOB_SUFFIX if direct_res else BLOB_SUFFIX
        print(
            f"  {logical_out}{suffix:10s} <- {src.name} "
            f"({src.stat().st_size / 1024 / 1024:.2f} MB, compact_json={compact}, brotli={args.brotli and compact}, direct_res={direct_res})"
        )
    return 0


def cmd_stage(args: argparse.Namespace) -> int:
    from release.common import move_dir_with_retry

    safe_dest = ensure_safe_dest(args.dest, allow_temp=args.allow_temp)
    items = collect_plan(
        args.game_data,
        args.work_all,
        args.media_pak,
        args.font,
        allow_missing_font=args.allow_missing_font,
    )
    safe_dest.parent.mkdir(parents=True, exist_ok=True)
    stage_tmp = Path(tempfile.mkdtemp(prefix=f".{safe_dest.name}.", dir=str(safe_dest.parent)))
    backup_tmp: Path | None = None
    swapped = False
    try:
        digest_h = hashlib.sha256()
        if args.brotli:
            digest_h.update(b"brotli=1\0")

        staged_files: list[dict[str, object]] = []
        # Single pass over sorted logical paths: compress once, write to staging, and hash identically to payload_digest().
        for logical, src, compact in sorted(items, key=lambda kv: kv[0]):
            if FORBIDDEN_SAVE_RE.match(PurePosixPath(logical).name):
                fail(f"refusing player save file in mobile stage: {logical}")
            digest_h.update(logical.encode("utf-8") + b"\0")
            direct_res = logical.endswith("media.pak")
            logical_out = (logical + ".br") if (args.brotli and compact) else logical
            suffix = MEDIA_BLOB_SUFFIX if direct_res else BLOB_SUFFIX
            rel_out = logical_out + suffix
            dst = stage_tmp / rel_out
            dst.parent.mkdir(parents=True, exist_ok=True)
            file_sha = hashlib.sha256()
            if compact:
                raw = _compact_json_bytes(src)
                if args.brotli:
                    raw = brotli_json.compress_bytes(raw, quality=11)
                digest_h.update(raw)
                file_sha.update(raw)
                dst.write_bytes(raw)
                size_bytes = len(raw)
            else:
                shutil.copy2(src, dst)
                if logical == "game_data/programs.lwsbin":
                    try:
                        validate_lwsbin_file(dst)
                    except ValueError as exc:
                        fail(str(exc))
                with dst.open("rb") as fh:
                    for chunk in iter(lambda: fh.read(1 << 20), b""):
                        digest_h.update(chunk)
                        file_sha.update(chunk)
                size_bytes = dst.stat().st_size
            digest_h.update(b"\0")
            staged_files.append(
                {
                    "logical": logical_out,
                    "staged": rel_out,
                    "bytes": size_bytes,
                    "sha256": file_sha.hexdigest(),
                    "direct_res": direct_res,
                }
            )

        digest = digest_h.hexdigest()
        staging_version = f"{args.version.strip()}+{digest[:16]}"
        manifest_obj = {
            "schema": "lwsmf.mobile_data",
            "schema_version": 1,
            "version": args.version.strip(),
            "staging_version": staging_version,
            "payload_digest": digest,
            "files": staged_files,
        }
        m_fd, m_tmp_name = tempfile.mkstemp(prefix=f".{MANIFEST_FILENAME}.", suffix=".tmp", dir=str(stage_tmp))
        manifest_tmp = Path(m_tmp_name)
        with os.fdopen(m_fd, "w", encoding="utf-8", newline="\n") as mf:
            mf.write(json.dumps(manifest_obj, indent=2, ensure_ascii=False) + "\n")
        os.replace(manifest_tmp, stage_tmp / MANIFEST_FILENAME)

        if safe_dest.exists():
            backup_tmp = Path(tempfile.mkdtemp(prefix=f".{safe_dest.name}.bak.", dir=str(safe_dest.parent)))
            backup_tmp.rmdir()
            if backup_tmp.exists():
                shutil.rmtree(backup_tmp, ignore_errors=True)
            move_dir_with_retry(safe_dest, backup_tmp)
        try:
            move_dir_with_retry(stage_tmp, safe_dest)
            swapped = True
        except BaseException:
            if backup_tmp is not None and backup_tmp.exists() and not safe_dest.exists():
                move_dir_with_retry(backup_tmp, safe_dest)
                backup_tmp = None
            raise
        if backup_tmp is not None and backup_tmp.exists():
            shutil.rmtree(backup_tmp, ignore_errors=True)
            backup_tmp = None
    finally:
        if not swapped and stage_tmp.exists():
            shutil.rmtree(stage_tmp, ignore_errors=True)
        if backup_tmp is not None and backup_tmp.exists() and safe_dest.exists():
            shutil.rmtree(backup_tmp, ignore_errors=True)

    total_bytes = sum(int(f["bytes"]) for f in staged_files)
    print(f"ANDROID_DATA_STAGE_OK dest={safe_dest} version={staging_version} files={len(staged_files)} bytes={total_bytes}")
    return 0


def _verify_program_index(zf: zipfile.ZipFile, infos: dict[str, zipfile.ZipInfo]) -> bool:
    prefix = "assets/mobile_data/"
    manifest_name = prefix + MANIFEST_FILENAME
    logical = "game_data/programs.lwsbin"
    blob_name = prefix + logical + BLOB_SUFFIX
    if len(infos) != len(zf.infolist()):
        raise ValueError("duplicate APK entries")
    manifest = json.loads(zf.read(manifest_name))
    if not isinstance(manifest, dict) or not isinstance(manifest.get("files"), list):
        raise ValueError("expected a files array")
    declared = {}
    for entry in manifest["files"]:
        if not isinstance(entry, dict) or not all(
            isinstance(entry.get(key), str) and entry[key] for key in ("logical", "staged")
        ):
            raise ValueError("invalid file entry")
        path = entry["logical"]
        suffix = MEDIA_BLOB_SUFFIX if path == "work/all/media.pak" else BLOB_SUFFIX
        asset = prefix + entry["staged"]
        if entry["staged"] != path + suffix or asset in declared:
            raise ValueError(f"invalid or duplicate declaration for {path}")
        declared[asset] = entry
    for name in infos:
        if name.startswith(prefix) and name.endswith((BLOB_SUFFIX, MEDIA_BLOB_SUFFIX)) and name not in declared:
            raise ValueError(f"undeclared APK asset: {name}")

    index = declared.get(blob_name)
    if index is None:
        return False
    info = infos.get(blob_name)
    if info is None or info.file_size == 0:
        raise ValueError(f"missing or empty APK asset: {blob_name}")
    if stat.S_IFMT(info.external_attr >> 16) not in (0, stat.S_IFREG) or info.external_attr & 0x10:
        raise ValueError(f"not a regular file: {blob_name}")
    if index.get("direct_res", False) is not False:
        raise ValueError(f"expected an unpacked file for {logical}")
    if "bytes" in index and (type(index["bytes"]) is not int or index["bytes"] != info.file_size):
        raise ValueError(f"byte count mismatch for {blob_name}")
    expected = index.get("sha256")
    if not isinstance(expected, str) or not re.fullmatch(r"[0-9a-fA-F]{64}", expected):
        raise ValueError(f"missing or invalid sha256 for {logical}")
    digest = hashlib.sha256()
    with zf.open(info) as blob:
        for section in _read_lwsbin_index(blob, info.file_size):
            digest.update(section)
        for chunk in iter(lambda: blob.read(1 << 20), b""):
            digest.update(chunk)
        if blob.tell() != info.file_size:
            raise ValueError(f"truncated APK asset: {blob_name}")
    if digest.hexdigest() != expected.lower():
        raise ValueError(f"sha256 mismatch for {blob_name}")
    return True


def cmd_verify_apk(args: argparse.Namespace) -> int:
    apk = args.apk.resolve()
    if not apk.is_file() or not zipfile.is_zipfile(apk):
        fail(f"not a valid APK/ZIP archive: {apk}")

    errors: list[str] = []
    with zipfile.ZipFile(apk, "r") as zf:
        infos = {info.filename: info for info in zf.infolist()}
        manifest_entry = f"assets/mobile_data/{MANIFEST_FILENAME}"
        required = [
            manifest_entry,
            f"assets/mobile_data/work/all/media.pak{MEDIA_BLOB_SUFFIX}",
            *(f"assets/mobile_data/work/all/BasicData/{name}{BLOB_SUFFIX}" for name in PROJECT_FILES),
        ]
        for req in required:
            if req not in infos or infos[req].file_size <= 0:
                errors.append(f"missing or empty APK asset: {req}")
        has_program_index = False
        if manifest_entry in infos and infos[manifest_entry].file_size:
            try:
                has_program_index = _verify_program_index(zf, infos)
            except (ValueError, zipfile.BadZipFile, zlib.error, EOFError, RuntimeError, OSError) as exc:
                errors.append(f"{MANIFEST_FILENAME}: {exc}")
        for name in GAME_DATA_FILES:
            if name == "programs.json" and has_program_index:
                continue
            plain = f"assets/mobile_data/game_data/{name}{BLOB_SUFFIX}"
            br = f"assets/mobile_data/game_data/{name}.br{BLOB_SUFFIX}"
            has_plain = plain in infos and infos[plain].file_size > 0
            has_br = (name in BROTLI_GAME_DATA_FILES) and (br in infos and infos[br].file_size > 0)
            if not has_plain and not has_br:
                errors.append(f"missing or empty APK asset: {plain}")

        pak_entry = f"assets/mobile_data/work/all/media.pak{MEDIA_BLOB_SUFFIX}"
        if pak_entry in infos and infos[pak_entry].compress_type != zipfile.ZIP_STORED:
            errors.append(f"{pak_entry} must use ZIP_STORED (got {infos[pak_entry].compress_type})")

        font_entry = f"assets/mobile_data/work/all/Lolita.ttf{BLOB_SUFFIX}"
        has_font_blob = font_entry in infos and infos[font_entry].file_size > 0
        has_pak_font = (
            pak_entry in infos
            and infos[pak_entry].file_size > 0
            and apk_pak_has_font(zf, pak_entry)
        )
        if not getattr(args, "allow_missing_font", False) and not has_font_blob and not has_pak_font:
            errors.append(f"missing Lolita.ttf: neither {font_entry} nor lolita.ttf inside {pak_entry}")

        has_lwsmf_dll = any(
            name.startswith("assets/.godot/mono/publish/")
            and name.endswith("/Lwsmf.dll")
            and infos[name].file_size > 0
            for name in infos
        )
        if not has_lwsmf_dll:
            errors.append("APK missing non-empty assets/.godot/mono/publish/*/Lwsmf.dll")

        has_arm64_lib = any(name.startswith("lib/arm64-v8a/") and name.endswith(".so") for name in infos)
        if not has_arm64_lib:
            errors.append("APK has no lib/arm64-v8a/*.so native libraries")

        for name in infos:
            low = name.lower()
            for pref in FORBIDDEN_APK_PREFIXES:
                if pref in low:
                    errors.append(f"forbidden APK entry matching {pref}: {name}")
            if low.endswith(".pdb"):
                errors.append(f"forbidden debug symbol file in APK: {name}")
            base = PurePosixPath(name).name
            if FORBIDDEN_SAVE_RE.match(base):
                errors.append(f"forbidden player save slot in APK: {name}")

        sparse_pck = infos.get("assets/assets.sparsepck")
        if sparse_pck is not None and sparse_pck.file_size > 0:
            pck_bytes = zf.read(sparse_pck)
            for marker in (b"core_cs.Tests/", b"addons/godot_ai/", b"res://tests/", b"res://tests_gd/"):
                if marker in pck_bytes:
                    errors.append(f"forbidden PCK content in APK: {marker.decode('ascii')}")

    if errors:
        print("ANDROID_APK_VERIFY_FAIL")
        for err in errors:
            print(f"- {err}")
        return 1

    print(f"ANDROID_APK_VERIFY_OK apk={apk.name} entries={len(infos)}")
    return 0


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="command", required=True)

    for name in ("plan", "stage"):
        p = sub.add_parser(name)
        p.add_argument("--game-data", type=Path, default=REPO_ROOT / "game_data")
        p.add_argument("--work-all", type=Path, default=REPO_ROOT / "work/all")
        p.add_argument("--media-pak", type=Path, default=None, help="Optional prebuilt media.pak override")
        p.add_argument("--font", type=Path, default=None, help="Optional Lolita.ttf path")
        p.add_argument("--allow-missing-font", action="store_true", help="Allow staging without Lolita.ttf")
        p.add_argument("--brotli", action="store_true", help="Compress large game_data JSONs as .json.br")
        if name == "stage":
            p.add_argument("--version", default="0.1.2")
            p.add_argument("--dest", type=Path, default=REPO_ROOT / "godot/mobile_data")
            p.add_argument("--allow-temp", action="store_true")

    pv = sub.add_parser("verify-apk")
    pv.add_argument("apk", type=Path)
    pv.add_argument("--allow-missing-font", action="store_true", help="Allow APK verification without Lolita.ttf")

    args = parser.parse_args(argv)
    if args.command == "plan":
        return cmd_plan(args)
    if args.command == "stage":
        return cmd_stage(args)
    return cmd_verify_apk(args)


if __name__ == "__main__":
    sys.exit(main())

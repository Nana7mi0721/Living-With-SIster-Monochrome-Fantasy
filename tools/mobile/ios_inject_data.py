#!/usr/bin/env python3
"""Inject LWSMF runtime data (`game_data/` + `work/all/media.pak` + schemas) into an unsigned iOS IPA.

Pure-Python ZIP manipulation: works on Windows without macOS or external zip CLI,
preserves original Unix permissions & symlinks via `ZipInfo.external_attr`, and
verifies output ZIP CRCs before committing the atomic write.
"""
from __future__ import annotations

import argparse
import hashlib
import io
import json
import os
import plistlib
import re
import shutil
import stat
import struct
import sys
import tempfile
import zipfile
from datetime import datetime
from pathlib import Path, PurePosixPath

TOOLS_DIR = Path(__file__).resolve().parents[1]
if str(TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIR))

import brotli_json  # noqa: E402
import pack_media  # noqa: E402

GAME_DATA_FILES = ("manifest.json", "programs.json", "database.json", "map_tiles.json")
PROJECT_FILES = ("CDataBase.project", "DataBase.project", "SysDatabase.project")
CUSTOM_TEMPLATE_MARKER_NAME = "lwsmf_template.txt"
CUSTOM_TEMPLATE_MARKER_CONTENT = b"custom-2d-gles3-mono\n"
RUNTIME_FORBIDDEN_PCK_MARKERS = (
    b"core_cs.Tests/",
    b"addons/godot_ai/",
    b"res://tests/",
    b"res://tests_gd/",
)
RUNTIME_FORBIDDEN_IPA_PREFIX_RE = re.compile(
    r"^payload/[^/]+\.app/(?:converter|core_cs\.tests|docs|oracle|tests|tests_gd|tools)/",
    re.I,
)
RUNTIME_FORBIDDEN_IPA_EXTS = (
    ".sav", ".sav.prev", ".wolf", ".keystore", ".jks", ".p12", ".pfx", ".pem", ".key",
)
STORED_EXTENSIONS = {".ipa", ".zip", ".pak", ".br", ".ogg", ".mp3", ".wav", ".webp", ".png", ".jpg", ".jpeg"}
FONT_PAK_NAMES = {"lolita.ttf", "data/lolita.ttf"}
STREAM_CHUNK_BYTES = 1024 * 1024
IOS_ICON_SPECS: tuple[tuple[str, int], ...] = (
    ("AppIcon20x20@2x.png", 40),
    ("AppIcon20x20@3x.png", 60),
    ("AppIcon20x20@2x~ipad.png", 40),
    ("AppIcon29x29@2x.png", 58),
    ("AppIcon29x29@3x.png", 87),
    ("AppIcon29x29@2x~ipad.png", 58),
    ("AppIcon40x40@2x.png", 80),
    ("AppIcon40x40@3x.png", 120),
    ("AppIcon40x40@2x~ipad.png", 80),
    ("AppIcon60x60@2x.png", 120),
    ("AppIcon60x60@3x.png", 180),
    ("AppIcon76x76@2x~ipad.png", 152),
    ("AppIcon83.5x83.5@2x~ipad.png", 167),
    ("AppIcon1024x1024.png", 1024),
)
IOS_IPHONE_ICON_FILES = ["AppIcon60x60", "AppIcon40x40", "AppIcon29x29", "AppIcon20x20"]
IOS_IPAD_ICON_FILES = ["AppIcon60x60", "AppIcon76x76", "AppIcon83.5x83.5", "AppIcon40x40", "AppIcon29x29", "AppIcon20x20"]
MACH_O_MAGICS = frozenset(
    {
        0xFEEDFACE,
        0xCEFAEDFE,
        0xFEEDFACF,
        0xCFFAEDFE,
        0xCAFEBABE,
        0xBEBAFECA,
        0xCAFEBABF,
        0xBFBAFECA,
    }
)


def render_ios_app_icons(icon_path: Path) -> dict[str, bytes]:
    """Generate opaque RGB PNG AppIcon variants from a source image (center-cropped square)."""
    src = icon_path.resolve()
    if not src.is_file() or src.stat().st_size <= 0:
        fail(f"iOS icon source not found or empty: {icon_path}")
    try:
        from PIL import Image
    except ImportError:
        fail("Pillow is required for --icon (pip install pillow)")

    resampling = getattr(Image, "Resampling", Image).LANCZOS
    with Image.open(src) as raw:
        rgba = raw.convert("RGBA")
        side = min(rgba.width, rgba.height)
        left = (rgba.width - side) // 2
        top = (rgba.height - side) // 2
        cropped = rgba.crop((left, top, left + side, top + side))
        # iOS forbids alpha channels in AppIcon PNGs; flatten over white background.
        bg = Image.new("RGBA", cropped.size, (255, 255, 255, 255))
        bg.alpha_composite(cropped)
        square_rgb = bg.convert("RGB")

    rendered: dict[str, bytes] = {}
    for filename, dim in IOS_ICON_SPECS:
        buf = io.BytesIO()
        square_rgb.resize((dim, dim), resampling).save(buf, format="PNG", optimize=True)
        rendered[filename] = buf.getvalue()
    return rendered


def patch_info_plist_for_loose_icons(raw_plist: bytes) -> bytes:
    """Point CFBundleIcons/CFBundleIcons~ipad at loose AppIcon*.png files instead of Assets.car."""
    fmt = plistlib.FMT_BINARY if raw_plist.startswith(b"bplist") else plistlib.FMT_XML
    data = plistlib.loads(raw_plist)
    if not isinstance(data, dict):
        fail("Info.plist root is not a dictionary")

    # Remove CFBundleIconName so SpringBoard loads our injected loose PNGs instead of the CI
    # placeholder inside Assets.car, while keeping Assets.car intact for LaunchScreen SplashImage.
    data.pop("CFBundleIconName", None)
    for key, icon_files in (
        ("CFBundleIcons", IOS_IPHONE_ICON_FILES),
        ("CFBundleIcons~ipad", IOS_IPAD_ICON_FILES),
    ):
        section = data.get(key)
        if not isinstance(section, dict):
            section = {}
        primary = section.get("CFBundlePrimaryIcon")
        if not isinstance(primary, dict):
            primary = {}
        primary.pop("CFBundleIconName", None)
        primary["CFBundleIconFiles"] = list(icon_files)
        primary["UIPrerenderedIcon"] = True
        section["CFBundlePrimaryIcon"] = primary
        data[key] = section

    return plistlib.dumps(data, fmt=fmt)


def fail(message: str) -> None:
    print(f"error: {message}", file=sys.stderr)
    raise SystemExit(1)


def safe_member_name(name: str) -> str:
    if not name:
        fail("IPA contains an empty archive member name")
    if "\x00" in name:
        fail("IPA contains NUL in archive member name")
    if "\\" in name:
        fail(f"IPA contains backslash in archive member name: {name}")
    if name.startswith("/"):
        fail(f"IPA contains absolute path: {name}")
    parts = PurePosixPath(name.rstrip("/")).parts
    if not parts:
        fail(f"IPA contains empty normalized path: {name}")
    if parts[0] == ".." or any(part == ".." for part in parts):
        fail(f"IPA contains path traversal: {name}")
    if re.match(r"^[A-Za-z]:", parts[0]):
        fail(f"IPA contains drive-qualified path: {name}")
    return name


def app_prefix_from_names(names: list[str]) -> str:
    apps: set[str] = set()
    for name in names:
        parts = name.rstrip("/").split("/")
        if len(parts) >= 2 and parts[0] == "Payload" and parts[1].endswith(".app"):
            apps.add(parts[1])
    if not apps:
        fail("IPA has no Payload/*.app bundle")
    if len(apps) > 1:
        fail("IPA has multiple Payload/*.app bundles: " + ", ".join(sorted(apps)))
    return f"Payload/{next(iter(apps))}"


def _extract_ipa_version(path: Path | str) -> str | None:
    name = Path(path).name
    match = re.match(r"^LWSMF-(.+)-ios-[^/\\]+(?:-full)?\.ipa$", name, re.I)
    return match.group(1) if match else None


def _ios_version_code(version: str) -> int | None:
    match = re.match(r"^(\d+)\.(\d+)\.(\d+)", version.strip())
    if not match:
        return None
    return int(match.group(1)) * 10000 + int(match.group(2)) * 100 + int(match.group(3))


def validate_custom_engine_ipa(path: Path, expected_version: str | None = None) -> list[str]:
    issues: list[str] = []
    if not path.is_file() or not zipfile.is_zipfile(path):
        return [f"engine IPA is missing or invalid: {path}"]
    with zipfile.ZipFile(path, "r") as zf:
        names = zf.namelist()
        for name in names:
            low_name = name.lower()
            if RUNTIME_FORBIDDEN_IPA_PREFIX_RE.match(low_name):
                issues.append(f"engine IPA contains non-runtime payload: {name}")
            if any(low_name.endswith(ext) for ext in RUNTIME_FORBIDDEN_IPA_EXTS):
                issues.append(f"engine IPA contains forbidden file: {name}")
        app_dirs = sorted(
            {
                parts[1]
                for name in names
                for parts in [name.rstrip("/").split("/")]
                if len(parts) >= 2 and parts[0].lower() == "payload" and parts[1].lower().endswith(".app")
            }
        )
        if len(app_dirs) != 1:
            issues.append(f"engine IPA must contain exactly one Payload/*.app bundle (found {len(app_dirs)})")
        else:
            app_prefix = f"Payload/{app_dirs[0]}"
            info_plist_name = f"{app_prefix}/Info.plist"
            plist_data: dict[str, object] | None = None
            if info_plist_name not in names:
                issues.append(f"engine IPA is missing {info_plist_name}")
            else:
                try:
                    raw_plist = zf.read(info_plist_name)
                    decoded_plist = plistlib.loads(raw_plist)
                    if not isinstance(decoded_plist, dict):
                        raise ValueError("root is not a dictionary")
                    plist_data = decoded_plist
                except (OSError, plistlib.InvalidFileException, ValueError, TypeError) as exc:
                    issues.append(f"engine IPA has invalid {info_plist_name}: {exc}")

            if plist_data is not None:
                executable = plist_data.get("CFBundleExecutable")
                if not isinstance(executable, str) or not executable.strip():
                    issues.append(f"engine IPA {info_plist_name} has no non-empty CFBundleExecutable")
                else:
                    executable_name = executable.strip()
                    executable_path = f"{app_prefix}/{executable_name}"
                    if executable_path not in names:
                        issues.append(f"engine IPA executable is missing: {executable_path}")
                    else:
                        executable_info = zf.getinfo(executable_path)
                        if executable_info.is_dir() or executable_info.file_size <= 0:
                            issues.append(f"engine IPA executable is empty: {executable_path}")
                        else:
                            with zf.open(executable_path, "r") as executable_stream:
                                magic = executable_stream.read(4)
                            if len(magic) != 4 or int.from_bytes(magic, "big") not in MACH_O_MAGICS:
                                issues.append(f"engine IPA executable is not Mach-O: {executable_path}")

                if expected_version:
                    short_version = plist_data.get("CFBundleShortVersionString")
                    if str(short_version or "").strip() != expected_version.strip():
                        issues.append(
                            f"engine IPA version mismatch: expected {expected_version}, "
                            f"found CFBundleShortVersionString={short_version!r}"
                        )
                    expected_code = _ios_version_code(expected_version)
                    bundle_version = str(plist_data.get("CFBundleVersion") or "").strip()
                    if expected_code is not None and bundle_version != str(expected_code):
                        issues.append(
                            f"engine IPA build version mismatch: expected CFBundleVersion={expected_code}, "
                            f"found {bundle_version or '<missing>'}"
                        )
        markers = [
            name
            for name in names
            if name.endswith("/" + CUSTOM_TEMPLATE_MARKER_NAME) and name.startswith("Payload/")
        ]
        if len(markers) != 1:
            issues.append(f"engine IPA must contain exactly one {CUSTOM_TEMPLATE_MARKER_NAME} marker")
        elif zf.read(markers[0]) != CUSTOM_TEMPLATE_MARKER_CONTENT:
            issues.append(f"engine IPA was not built with the custom 2D Mono template: {markers[0]}")
        pck_names = [
            name
            for name in names
            if name.startswith("Payload/") and name.endswith("/Lwsmf.pck") and not name.endswith("/")
        ]
        if len(pck_names) != 1:
            issues.append("engine IPA must contain exactly one payload Lwsmf.pck")
        max_marker_len = max(len(m) for m in RUNTIME_FORBIDDEN_PCK_MARKERS)
        for name in pck_names:
            found_markers: set[bytes] = set()
            overlap = b""
            first_chunk = True
            valid_magic = True
            with zf.open(name, "r") as pck_stream:
                while True:
                    chunk = pck_stream.read(STREAM_CHUNK_BYTES)
                    if not chunk:
                        break
                    if first_chunk:
                        first_chunk = False
                        if len(chunk) < 4 or chunk[:4] != b"GDPC":
                            issues.append(f"engine IPA contains an invalid runtime PCK: {name}")
                            valid_magic = False
                            break
                    window = overlap + chunk
                    for marker in RUNTIME_FORBIDDEN_PCK_MARKERS:
                        if marker not in found_markers and marker in window:
                            found_markers.add(marker)
                            issues.append(f"engine IPA PCK contains non-runtime content: {marker.decode('ascii')}")
                    overlap = window[-(max_marker_len - 1) :] if max_marker_len > 1 else b""
            if first_chunk and valid_magic:
                issues.append(f"engine IPA contains an invalid runtime PCK: {name}")
    return issues


def clone_zipinfo(info: zipfile.ZipInfo) -> zipfile.ZipInfo:
    clone = zipfile.ZipInfo(info.filename, date_time=info.date_time)
    clone.compress_type = (
        info.compress_type
        if info.compress_type in (zipfile.ZIP_STORED, zipfile.ZIP_DEFLATED)
        else zipfile.ZIP_DEFLATED
    )
    clone.external_attr = info.external_attr
    clone.internal_attr = info.internal_attr
    clone.create_system = info.create_system
    clone.comment = info.comment
    clone.flag_bits = info.flag_bits & 0x800
    return clone


def data_zipinfo(arcname: str, is_dir: bool, timestamp: float, mode: int) -> zipfile.ZipInfo:
    try:
        dt = datetime.fromtimestamp(timestamp)
        date_time = (min(2107, max(1980, dt.year)), dt.month, dt.day, dt.hour, dt.minute, dt.second)
    except (OSError, OverflowError, ValueError):
        date_time = (1980, 1, 1, 0, 0, 0)
    suffix = "/" if is_dir else ""
    info = zipfile.ZipInfo(arcname + suffix, date_time=date_time)
    info.create_system = 3
    info.external_attr = (mode & 0xFFFF) << 16
    if is_dir:
        info.external_attr |= 0x10
        info.compress_type = zipfile.ZIP_STORED
    elif Path(arcname).suffix.lower() in STORED_EXTENSIONS:
        info.compress_type = zipfile.ZIP_STORED
    else:
        info.compress_type = zipfile.ZIP_DEFLATED
    return info


def pak_has_font(pak_path: Path) -> bool:
    try:
        names = pack_media.read_pak_index(pak_path)
    except (OSError, ValueError, struct.error, IndexError):
        return False
    return any(n.lstrip("/") in FONT_PAK_NAMES for n in names)


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(STREAM_CHUNK_BYTES), b""):
            digest.update(chunk)
    return digest.hexdigest()


def collect_payload_files(
    app_prefix: str,
    game_data_dir: Path,
    work_all_dir: Path,
    media_pak_override: Path | None,
    font_path: Path | None,
    use_brotli: bool = False,
    allow_missing_font: bool = False,
) -> tuple[dict[str, tuple[bytes | Path, float, int]], set[str]]:
    gd = game_data_dir.resolve()
    wa = work_all_dir.resolve()
    files: dict[str, tuple[bytes | Path, float, int]] = {}
    dirs = {
        f"{app_prefix}/game_data",
        f"{app_prefix}/work",
        f"{app_prefix}/work/all",
        f"{app_prefix}/work/all/BasicData",
    }

    for name in GAME_DATA_FILES:
        src = gd / name
        if not src.is_file() or src.stat().st_size <= 0:
            fail(f"missing or empty game_data/{name}: {src}")
        st = src.stat()
        if name in brotli_json.BROTLI_JSON_NAMES:
            raw = brotli_json.compact_json_bytes(src)
            if use_brotli:
                raw = brotli_json.compress_bytes(raw, quality=11)
                out_name = f"{name}.br"
            else:
                out_name = name
            payload: bytes | Path = raw
        else:
            payload = src
            out_name = name
        mode = stat.S_IFREG | (st.st_mode & 0o777)
        files[f"{app_prefix}/game_data/{out_name}"] = (payload, st.st_mtime, mode)
        if name == "programs.json":
            binary = brotli_json.fresh_program_binary(gd)
            if binary is not None:
                # Use the fallback's timestamp so local DOS time conversion cannot reverse freshness.
                files[f"{app_prefix}/game_data/programs.lwsbin"] = (binary, st.st_mtime, mode)

    for name in PROJECT_FILES:
        src = wa / "BasicData" / name
        if not src.is_file() or src.stat().st_size <= 0:
            fail(f"missing or empty BasicData/{name}: {src}")
        st = src.stat()
        files[f"{app_prefix}/work/all/BasicData/{name}"] = (src, st.st_mtime, stat.S_IFREG | (st.st_mode & 0o777))

    pak_src = (media_pak_override or (wa / "media.pak")).resolve()
    if not pak_src.is_file() or pak_src.stat().st_size <= 0:
        fail(f"missing or empty media.pak: {pak_src}")
    st = pak_src.stat()
    files[f"{app_prefix}/work/all/media.pak"] = (pak_src, st.st_mtime, stat.S_IFREG | (st.st_mode & 0o777))

    if font_path is not None:
        f = font_path.resolve()
        if not f.is_file() or f.stat().st_size <= 0:
            fail(f"font file not found or empty: {font_path}")
        st = f.stat()
        files[f"{app_prefix}/work/all/Lolita.ttf"] = (f, st.st_mtime, stat.S_IFREG | (st.st_mode & 0o777))
    elif not allow_missing_font and not pak_has_font(pak_src):
        fail(
            "Lolita.ttf missing: pass --font /path/to/Lolita.ttf, include Lolita.ttf in media.pak, "
            "or pass --allow-missing-font"
        )

    return files, dirs


def _payload_size(payload: bytes | Path) -> int:
    return len(payload) if isinstance(payload, bytes) else payload.stat().st_size


def inject(
    ipa: Path,
    game_data_dir: Path,
    work_all_dir: Path,
    output: Path,
    media_pak_override: Path | None,
    font: Path | None,
    force: bool,
    dry_run: bool = False,
    use_brotli: bool = False,
    allow_missing_font: bool = False,
    use_lossless: bool = False,
    use_delta: bool = False,
    icon_path: Path | None = None,
    expected_version: str | None = None,
) -> Path:
    if use_lossless and media_pak_override is not None:
        fail("--lossless and --media-pak are mutually exclusive")
    if use_delta and not use_lossless:
        fail("--delta requires --lossless")
    if ipa.is_symlink():
        fail(f"refusing symlink input IPA: {ipa}")
    source = ipa.resolve()
    if not source.is_file() or not zipfile.is_zipfile(source):
        fail(f"input IPA is missing or not a valid ZIP archive: {ipa}")
    if output.is_symlink():
        fail(f"refusing symlink output IPA: {output}")
    destination = output.resolve()
    target_version = (expected_version or _extract_ipa_version(destination) or "").strip() or None
    engine_issues = validate_custom_engine_ipa(source, expected_version=target_version)
    if engine_issues:
        fail("; ".join(engine_issues))
    if destination == source and not dry_run:
        fail("output IPA must differ from input IPA")
    if destination.exists() and not force and not dry_run:
        fail(f"output already exists (pass --force): {destination}")

    rendered_icons: dict[str, bytes] = {}
    if icon_path is not None:
        rendered_icons = render_ios_app_icons(icon_path)

    lossless_tmp: Path | None = None
    effective_media_pak = media_pak_override
    try:
        sysfile_dir = work_all_dir / "SystemFile"
        if sysfile_dir.is_symlink():
            fail(f"refusing symlink SystemFile directory: {sysfile_dir}")
        if sysfile_dir.is_dir():
            for dirpath, dirnames, filenames in os.walk(sysfile_dir, followlinks=False):
                base = Path(dirpath)
                for entry_name in (*dirnames, *filenames):
                    candidate = base / entry_name
                    if candidate.is_symlink():
                        fail(f"refusing symlink inside SystemFile: {candidate}")
        has_sysfile_overlay = sysfile_dir.is_dir() and any(p.is_file() for p in sysfile_dir.rglob("*"))
        if (use_lossless or (media_pak_override is None and has_sysfile_overlay)) and not dry_run:
            src_pak = (work_all_dir / "media.pak").resolve()
            if not src_pak.is_file() or src_pak.stat().st_size <= 0:
                fail(f"missing or empty media.pak: {src_pak}")
            destination.parent.mkdir(parents=True, exist_ok=True)
            lossless_tmp = Path(tempfile.mkdtemp(prefix="lwsmf-ios-pak-", dir=str(destination.parent)))
            repacked_pak = lossless_tmp / ("media-lossless.pak" if use_lossless else "media-copy.pak")
            pack_args = ["--from-pak", str(src_pak), "--out", str(repacked_pak)]
            if use_lossless:
                pack_args.append("--lossless")
                if use_delta:
                    pack_args.append("--delta")
            if sysfile_dir.is_dir():
                overlay_dir = lossless_tmp / "overlay"

                def _copy_no_symlink(src: str, dst: str) -> str:
                    if Path(src).is_symlink():
                        fail(f"refusing symlink inside SystemFile: {src}")
                    return shutil.copy2(src, dst)

                shutil.copytree(
                    sysfile_dir,
                    overlay_dir / "SystemFile",
                    symlinks=False,
                    copy_function=_copy_no_symlink,
                )
                pack_args.extend(["--extra-root", str(overlay_dir)])
            rc = pack_media.main(pack_args)
            if rc != 0 or not repacked_pak.is_file():
                mode_label = "true-lossless" if use_lossless else "SystemFile-merged copy"
                fail(f"failed to build {mode_label} media.pak for iOS injection")
            effective_media_pak = repacked_pak

        with zipfile.ZipFile(source, "r") as archive:
            infos = archive.infolist()
            names = [safe_member_name(info.filename) for info in infos]
            app_prefix = app_prefix_from_names(names)
            payload_files, payload_dirs = collect_payload_files(
                app_prefix,
                game_data_dir,
                work_all_dir,
                effective_media_pak,
                font,
                use_brotli=use_brotli,
                allow_missing_font=allow_missing_font,
            )

            if dry_run:
                total = sum(_payload_size(v[0]) for v in payload_files.values()) + sum(len(b) for b in rendered_icons.values())
                print(
                    f"IOS_INJECT_DRY_RUN app={app_prefix} files={len(payload_files)} "
                    f"icons={len(rendered_icons)} payload_bytes={total} lossless={use_lossless} out={destination}"
                )
                return destination

            destination.parent.mkdir(parents=True, exist_ok=True)
            with tempfile.NamedTemporaryFile(
                prefix=destination.name + ".",
                suffix=".tmp",
                dir=destination.parent,
                delete=False,
            ) as tmp_fh:
                temp = Path(tmp_fh.name)

            replace_prefixes = (f"{app_prefix}/game_data", f"{app_prefix}/work")
            info_plist_arc = f"{app_prefix}/Info.plist"
            patched_plist = False
            seen: set[str] = set()
            try:
                with zipfile.ZipFile(temp, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6, allowZip64=True) as out_zip:
                    for info, name in zip(infos, names):
                        norm = name.rstrip("/")
                        if any(norm == p or norm.startswith(p + "/") for p in replace_prefixes):
                            continue
                        if rendered_icons:
                            rel_in_app = norm[len(app_prefix) + 1 :] if norm.startswith(app_prefix + "/") else ""
                            if "/" not in rel_in_app and rel_in_app.startswith("AppIcon") and rel_in_app.lower().endswith(".png"):
                                continue
                        if name in seen:
                            fail(f"duplicate archive member in input IPA: {name}")
                        seen.add(name)
                        cloned = clone_zipinfo(info)
                        if info.is_dir():
                            out_zip.writestr(cloned, b"")
                        elif rendered_icons and norm == info_plist_arc:
                            raw_plist = archive.read(info)
                            out_zip.writestr(cloned, patch_info_plist_for_loose_icons(raw_plist))
                            patched_plist = True
                        else:
                            use_zip64 = info.file_size >= zipfile.ZIP64_LIMIT
                            with archive.open(info, "r") as src_stream, out_zip.open(cloned, "w", force_zip64=use_zip64) as dst_stream:
                                shutil.copyfileobj(src_stream, dst_stream, length=STREAM_CHUNK_BYTES)

                    now_ts = datetime.now().timestamp()
                    if rendered_icons:
                        if not patched_plist:
                            fail(f"input IPA is missing {info_plist_arc}; cannot patch CFBundleIcons for --icon")
                        icon_mtime = icon_path.stat().st_mtime if icon_path is not None else now_ts
                        for icon_name, icon_bytes in sorted(rendered_icons.items()):
                            arcname = f"{app_prefix}/{icon_name}"
                            zinfo = data_zipinfo(arcname, False, icon_mtime, stat.S_IFREG | 0o644)
                            out_zip.writestr(zinfo, icon_bytes)

                    for d in sorted(payload_dirs, key=str.lower):
                        out_zip.writestr(data_zipinfo(d, True, now_ts, stat.S_IFDIR | 0o755), b"")
                    for arcname in sorted(payload_files, key=str.lower):
                        payload, mtime, mode = payload_files[arcname]
                        zinfo = data_zipinfo(arcname, False, mtime, mode)
                        if isinstance(payload, Path):
                            use_zip64 = payload.stat().st_size >= zipfile.ZIP64_LIMIT
                            with payload.open("rb") as src_stream, out_zip.open(zinfo, "w", force_zip64=use_zip64) as dst_stream:
                                shutil.copyfileobj(src_stream, dst_stream, length=STREAM_CHUNK_BYTES)
                        else:
                            out_zip.writestr(zinfo, payload)

                with zipfile.ZipFile(temp, "r") as check_zip:
                    check_names = [safe_member_name(i.filename) for i in check_zip.infolist()]
                    if app_prefix_from_names(check_names) != app_prefix:
                        fail("output IPA bundle mismatch")
                    prog_req = f"{app_prefix}/game_data/programs.json" + (".br" if use_brotli else "")
                    req_list = [prog_req, f"{app_prefix}/work/all/media.pak"]
                    binary = f"{app_prefix}/game_data/programs.lwsbin"
                    if binary in payload_files:
                        req_list.append(binary)
                    if rendered_icons:
                        req_list.extend(
                            [
                                f"{app_prefix}/AppIcon60x60@2x.png",
                                f"{app_prefix}/AppIcon60x60@3x.png",
                                f"{app_prefix}/AppIcon1024x1024.png",
                            ]
                        )
                    for req in req_list:
                        if req not in check_names:
                            fail(f"output IPA missing injected entry: {req}")
                    issue = brotli_json.program_binary_archive_issue(check_zip, f"{app_prefix}/game_data")
                    if issue:
                        fail(f"output IPA: {issue}")
                    pak_info = check_zip.getinfo(f"{app_prefix}/work/all/media.pak")
                    if pak_info.compress_type != zipfile.ZIP_STORED:
                        fail(f"output IPA media.pak must be ZIP_STORED (got method={pak_info.compress_type})")
                    if rendered_icons:
                        plist_out = plistlib.loads(check_zip.read(info_plist_arc))
                        primary = (plist_out.get("CFBundleIcons") or {}).get("CFBundlePrimaryIcon") or {}
                        if "CFBundleIconName" in primary or "AppIcon60x60" not in (primary.get("CFBundleIconFiles") or []):
                            fail("output IPA Info.plist failed CFBundleIcons verification")
                    bad = check_zip.testzip()
                    if bad is not None:
                        fail(f"output IPA CRC check failed at: {bad}")

                os.replace(temp, destination)
            finally:
                if temp.exists():
                    temp.unlink()
    finally:
        if lossless_tmp is not None and lossless_tmp.exists():
            shutil.rmtree(lossless_tmp, ignore_errors=True)

    sha = sha256_file(destination)
    icon_note = f" icons={len(rendered_icons)}" if rendered_icons else ""
    print(f"IOS_INJECT_OK out={destination}{icon_note} sha256={sha}")
    return destination


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("ipa", type=Path, help="Engine-only unsigned IPA")
    parser.add_argument("--game-data", type=Path, default=Path("game_data"))
    parser.add_argument("--work-all", type=Path, default=Path("work/all"))
    parser.add_argument("--media-pak", type=Path, default=None)
    parser.add_argument("--lossless", action="store_true", help="Repack media.pak with pixel-exact lossless WebP + SystemFile overlay")
    parser.add_argument("--delta", action="store_true", help="Enable WOLFDLT2 lossless delta compression (requires --lossless)")
    parser.add_argument("--icon", type=Path, default=None, help="Replace IPA AppIcon PNGs + Info.plist using local icon_mobile.jpg")
    parser.add_argument("--font", type=Path, default=None)
    parser.add_argument("--allow-missing-font", action="store_true", help="Allow IPA injection without Lolita.ttf")
    parser.add_argument("--out", type=Path, default=None)
    parser.add_argument("--version", default="", help="Expected engine version, used to validate cached IPA metadata")
    parser.add_argument("--brotli", action="store_true", help="Compress large game_data JSONs as .json.br")
    parser.add_argument("--force", action="store_true")
    parser.add_argument("--dry-run", action="store_true")
    args = parser.parse_args(argv)

    out = args.out
    if out is None:
        stem = args.ipa.name[:-4] if args.ipa.name.lower().endswith(".ipa") else args.ipa.name
        out = args.ipa.with_name(f"{stem}-full.ipa")

    inject(
        args.ipa,
        args.game_data,
        args.work_all,
        out,
        args.media_pak,
        args.font,
        args.force,
        args.dry_run,
        use_brotli=args.brotli,
        allow_missing_font=args.allow_missing_font,
        use_lossless=args.lossless,
        use_delta=args.delta,
        icon_path=args.icon,
        expected_version=args.version.strip() or None,
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())

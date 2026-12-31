#!/usr/bin/env python3
"""Unit tests for LWSMF mobile packaging helpers (tools/mobile/*)."""
from __future__ import annotations

import argparse
import hashlib
import http.client
import io
import json
import os
import plistlib
import shutil
import stat
import struct
import subprocess
import sys
import tempfile
import unittest
import urllib.error
import zipfile
from pathlib import Path
from unittest import mock

MOBILE_DIR = Path(__file__).resolve().parent
TOOLS_DIR = MOBILE_DIR.parent
REPO_ROOT = TOOLS_DIR.parent
if str(REPO_ROOT) not in sys.path:
    sys.path.insert(0, str(REPO_ROOT))
if str(MOBILE_DIR) not in sys.path:
    sys.path.insert(0, str(MOBILE_DIR))
if str(TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIR))

import android_data  # noqa: E402
import audit_cross_platform_assets  # noqa: E402
import brotli_json  # noqa: E402
import env_check  # noqa: E402
import export_preset_template  # noqa: E402
import github_ios_ci  # noqa: E402
import ios_inject_data  # noqa: E402
import pack_media  # noqa: E402
import postprocess_android_apk  # noqa: E402
import release_audit  # noqa: E402
import release_tui  # noqa: E402
import run_godot_headless  # noqa: E402
import run_godot_test  # noqa: E402
import strip_android_static_libs  # noqa: E402
import sync_release_icons  # noqa: E402
import windows_pe  # noqa: E402
from converter.export.programs import encode_lwsbin  # noqa: E402


def _program_binary() -> bytes:
    return encode_lwsbin({
        "common_events": [{"id": 9, "title": "Start", "slots": [{"op": 0}]}, {"id": 11, "title": "終了"}],
        "maps": [{"id": 1, "file": "Map001.mps", "name": "Map", "width": 10, "height": 12},
                 {"id": 2, "file": "Map002.mps", "name": "広場", "width": 8, "height": 8}],
    })


def _make_fake_payload(root: Path, include_font: bool = True) -> tuple[Path, Path]:
    gd = root / "game_data"
    wa = root / "work/all"
    bd = wa / "BasicData"
    gd.mkdir(parents=True)
    bd.mkdir(parents=True)

    (gd / "manifest.json").write_text('{"schema":"lwsmf.manifest","assets":[]}\n', encoding="utf-8")
    (gd / "programs.json").write_text('{\n  "common_events": []\n}\n', encoding="utf-8")
    (gd / "database.json").write_text('{\n  "types": []\n}\n', encoding="utf-8")
    (gd / "map_tiles.json").write_text('{\n  "maps": []\n}\n', encoding="utf-8")
    for proj in android_data.PROJECT_FILES:
        (bd / proj).write_text("<Project/>\n", encoding="utf-8")
    pak_entries = [("SystemFile/WindowBase.png", b"PNG_STUB")]
    if include_font:
        pak_entries.append(("Lolita.ttf", b"TTF_STUB"))
    pack_media.write_pak(pak_entries, wa / "media.pak")
    return gd, wa


def _build_valid_apk(apk_path: Path, staged_dir: Path, skip_entry: str | None = None) -> None:
    with zipfile.ZipFile(apk_path, "w") as zf:
        for p in sorted(staged_dir.rglob("*")):
            if not p.is_file():
                continue
            rel = p.relative_to(staged_dir).as_posix()
            entry_name = f"assets/mobile_data/{rel}"
            if entry_name == skip_entry:
                continue
            ctype = zipfile.ZIP_STORED if rel.endswith(".blob.cfb") else zipfile.ZIP_DEFLATED
            zf.writestr(entry_name, p.read_bytes(), compress_type=ctype)
        if skip_entry != "assets/.godot/mono/publish/arm64/Lwsmf.dll":
            zf.writestr("assets/.godot/mono/publish/arm64/Lwsmf.dll", b"MZ_STUB", compress_type=zipfile.ZIP_DEFLATED)
        zf.writestr("lib/arm64-v8a/libgodot_android.so", b"\x7fELF", compress_type=zipfile.ZIP_DEFLATED)


def _build_synthetic_ipa(ipa_path: Path, extra_member: str | None = None) -> None:
    version = ios_inject_data._extract_ipa_version(ipa_path) or "0.1.2"
    parts = version.split(".")[:3]
    bundle_version = str(int(parts[0]) * 10000 + int(parts[1]) * 100 + int(parts[2])) if len(parts) == 3 and all(part.isdigit() for part in parts) else "1"
    with zipfile.ZipFile(ipa_path, "w", compression=zipfile.ZIP_DEFLATED) as zf:
        dir_info = zipfile.ZipInfo("Payload/Lwsmf.app/")
        dir_info.create_system = 3
        dir_info.external_attr = ((stat.S_IFDIR | 0o755) << 16) | 0x10
        zf.writestr(dir_info, b"")

        zf.writestr(
            "Payload/Lwsmf.app/Info.plist",
            plistlib.dumps(
                {
                    "CFBundleExecutable": "Lwsmf",
                    "CFBundleShortVersionString": version,
                    "CFBundleVersion": bundle_version,
                },
                fmt=plistlib.FMT_BINARY,
            ),
        )

        exe_info = zipfile.ZipInfo("Payload/Lwsmf.app/Lwsmf")
        exe_info.create_system = 3
        exe_info.external_attr = (stat.S_IFREG | 0o755) << 16
        zf.writestr(exe_info, b"\xcf\xfa\xed\xfe\x0c\x00\x00\x01_stub_macho")

        link_info = zipfile.ZipInfo("Payload/Lwsmf.app/Frameworks/Current")
        link_info.create_system = 3
        link_info.external_attr = (stat.S_IFLNK | 0o777) << 16
        zf.writestr(link_info, b"A")

        zf.writestr("Payload/Lwsmf.app/game_data/old.json", b"{}")
        zf.writestr(
            "Payload/Lwsmf.app/lwsmf_template.txt",
            ios_inject_data.CUSTOM_TEMPLATE_MARKER_CONTENT,
        )
        zf.writestr("Payload/Lwsmf.app/Lwsmf.pck", b"GDPC\x02\x00\x00\x00")

        if extra_member:
            zf.writestr(extra_member, b"bad")


def _build_synthetic_pe32_plus(trailing_pck: bytes = b"", lang_ids: tuple[int, ...] = (0x0409,)) -> bytes:
    """Build a minimal valid PE32+ executable with RT_VERSION (0x0409) + trailing bytes."""
    ffi = bytearray(52)
    struct.pack_into("<IIIIII", ffi, 0, windows_pe.VS_FFI_SIGNATURE, 0x00010000, 0x00000001, 0x00000000, 0x00000001, 0x00000000)

    def str_node(k: str, v: str) -> windows_pe.VersionNode:
        val = v.encode("utf-16-le") + b"\x00\x00"
        return windows_pe.VersionNode(0, 0, 0, k, 1, len(val) // 2, 0, len(val), val)

    st = windows_pe.VersionNode(
        0,
        0,
        0,
        "040904b0",
        1,
        0,
        0,
        0,
        b"",
        [
            str_node("CompanyName", "LWSMF Contributors"),
            str_node("FileVersion", "0.1.0.0"),
            str_node("ProductVersion", "0.1.0.0"),
        ],
    )
    sfi = windows_pe.VersionNode(0, 0, 0, "StringFileInfo", 1, 0, 0, 0, b"", [st])
    var = windows_pe.VersionNode(
        0,
        0,
        0,
        "Translation",
        0,
        4,
        0,
        4,
        struct.pack("<HH", 0x0409, 0x04B0),
    )
    vfi = windows_pe.VersionNode(0, 0, 0, "VarFileInfo", 1, 0, 0, 0, b"", [var])
    vs_root = windows_pe.VersionNode(0, 0, 0, "VS_VERSION_INFO", 0, len(ffi), 0, len(ffi), bytes(ffi), [sfi, vfi])
    vs_blob = windows_pe.serialize_version_tree(vs_root)

    # Resource layout inside .rsrc (RVA 0x2000):
    # lvl1 dir (24B) + lvl2 dir (24B) + lvl3 dir (16B + 8B per language) + data_entry (16B) + vs_blob
    lvl1_off = 0
    lvl2_off = 24
    lvl3_off = 48
    data_entry_off = lvl3_off + 16 + 8 * len(lang_ids)
    vs_off = data_entry_off + 16
    rsrc_rva = 0x2000
    rsrc_buf = bytearray(vs_off + len(vs_blob))

    struct.pack_into("<IIHHHH", rsrc_buf, lvl1_off, 0, 0, 0, 0, 0, 1)
    struct.pack_into("<II", rsrc_buf, lvl1_off + 16, windows_pe.RT_VERSION, 0x80000000 | lvl2_off)

    struct.pack_into("<IIHHHH", rsrc_buf, lvl2_off, 0, 0, 0, 0, 0, 1)
    struct.pack_into("<II", rsrc_buf, lvl2_off + 16, 1, 0x80000000 | lvl3_off)

    struct.pack_into("<IIHHHH", rsrc_buf, lvl3_off, 0, 0, 0, 0, 0, len(lang_ids))
    for index, lang in enumerate(lang_ids):
        struct.pack_into("<II", rsrc_buf, lvl3_off + 16 + index * 8, lang, data_entry_off)

    struct.pack_into("<IIII", rsrc_buf, data_entry_off, rsrc_rva + vs_off, len(vs_blob), 0, 0)
    rsrc_buf[vs_off : vs_off + len(vs_blob)] = vs_blob

    e_lfanew = 0x80
    opt_size = 240  # 112 + 16 * 8
    raw_rsrc_off = 0x400
    pe_buf = bytearray(raw_rsrc_off)
    pe_buf[0:2] = b"MZ"
    struct.pack_into("<I", pe_buf, 0x3C, e_lfanew)
    pe_buf[e_lfanew : e_lfanew + 4] = b"PE\x00\x00"
    coff_off = e_lfanew + 4
    struct.pack_into("<HHIIIHH", pe_buf, coff_off, 0x8664, 1, 0, 0, 0, opt_size, 0x0022)
    opt_off = coff_off + 20
    struct.pack_into("<H", pe_buf, opt_off, windows_pe.PE32_PLUS_MAGIC)
    struct.pack_into("<H", pe_buf, opt_off + 68, 2)
    struct.pack_into("<I", pe_buf, opt_off + 108, 16)
    struct.pack_into("<II", pe_buf, opt_off + 112 + 2 * 8, rsrc_rva, len(rsrc_buf))

    sec_off = opt_off + opt_size
    pe_buf[sec_off : sec_off + 8] = b".rsrc\x00\x00\x00"
    struct.pack_into("<IIII", pe_buf, sec_off + 8, len(rsrc_buf), rsrc_rva, len(rsrc_buf), raw_rsrc_off)

    return bytes(pe_buf) + bytes(rsrc_buf) + trailing_pck


class MobileToolsTest(unittest.TestCase):
    def test_program_binary_checks_pool_and_record_tables(self) -> None:
        data = _program_binary()
        android_data.validate_lwsbin_bytes(data)
        strings, = struct.unpack_from("<i", data, 16)
        pool, events, maps, payload = struct.unpack_from("<4q", data, 28)
        for field, fmt, offset, value in (
            ("magic", "B", 0, 0), ("version", "I", 8, 2), ("flags", "I", 12, 1),
            ("negative strings", "i", 16, -1), ("strings", "i", 16, 524289),
            ("events", "i", 20, 65537), ("maps", "i", 24, 16385),
            ("map names", "i", 16, 1), ("pool offset", "q", 28, 61),
            ("event offset", "q", 36, events + 1), ("map offset", "q", 44, maps - 1),
            ("data offset", "q", 52, payload + 1), ("extra pool bytes", "i", 16, strings - 1),
            ("missing string", "i", 16, strings + 1), ("negative size", "i", pool, -1),
            ("string overflow", "i", pool, events - pool), ("UTF-8", "B", pool + 4, 255),
            ("duplicate event", "i", events + 36, 9), ("unordered maps", "i", maps + 16, 0),
            ("event gap", "q", events + 4, payload + 1), ("map overlap", "q", maps + 4, payload),
            ("short event", "i", events + 12, 3), ("short map", "i", maps + 12, 4),
            ("title ID", "I", events + 32, strings),
        ):
            with self.subTest(field=field), self.assertRaisesRegex(ValueError, "programs.lwsbin"):
                damaged = bytearray(data)
                struct.pack_into("<" + fmt, damaged, offset, value)
                android_data.validate_lwsbin_bytes(bytes(damaged))
        for invalid in (data[:10], data[:payload - 1], data[:-1], data + b"x"):
            with self.subTest(length=len(invalid)), self.assertRaisesRegex(ValueError, "programs.lwsbin"):
                android_data.validate_lwsbin_bytes(invalid)

    def test_android_fresh_program_index_replaces_json_and_is_seekable(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            gd, wa = _make_fake_payload(root / "src")
            binary = gd / "programs.lwsbin"
            data = _program_binary()
            binary.write_bytes(data)
            stamp = (gd / "programs.json").stat().st_mtime_ns
            os.utime(binary, ns=(stamp, stamp))
            logical = "game_data/programs.lwsbin"
            plan = android_data.collect_plan(gd, wa)
            self.assertEqual([item for item in plan if item[0].startswith("game_data/programs.")],
                             [(logical, binary, False)])
            dest = root / "stage"
            for brotli in (False, True):
                with self.subTest(brotli=brotli):
                    args = ["--game-data", str(gd), "--work-all", str(wa)]
                    if brotli:
                        args.append("--brotli")
                    with mock.patch("sys.stdout", new_callable=io.StringIO) as output:
                        self.assertEqual(android_data.main(["plan", *args]), 0)
                    self.assertIn(logical + ".blob", output.getvalue())
                    self.assertNotIn("programs.json", output.getvalue())
                    self.assertEqual(android_data.main(["stage", *args, "--allow-temp", "--dest", str(dest)]), 0)
                    manifest = json.loads((dest / android_data.MANIFEST_FILENAME).read_bytes())
                    files = {f["logical"]: f for f in manifest["files"]}
                    for fallback in ("game_data/programs.json", "game_data/programs.json.br"):
                        self.assertNotIn(fallback, files)
                        self.assertFalse((dest / (fallback + ".blob")).exists())
                    tiles = "game_data/map_tiles.json" + (".br" if brotli else "")
                    self.assertLess(list(files).index(tiles), list(files).index(logical))
                    entry = files[logical]
                    self.assertEqual(entry["staged"], logical + ".blob")
                    self.assertFalse(entry["direct_res"])
                    self.assertEqual(entry["bytes"], len(data))
                    self.assertEqual(entry["sha256"], hashlib.sha256(data).hexdigest())
                    self.assertEqual((dest / entry["staged"]).read_bytes(), data)
                    self.assertEqual(manifest["payload_digest"],
                                     android_data.payload_digest(plan, brotli))
                    apk = root / "index.apk"
                    _build_valid_apk(apk, dest)
                    self.assertEqual(android_data.main(["verify-apk", str(apk)]), 0)
                    for required in ("manifest.json", "database.json", "map_tiles.json"):
                        with self.subTest(required=required):
                            name = required + (".br" if brotli and required != "manifest.json" else "")
                            _build_valid_apk(apk, dest, skip_entry=f"assets/mobile_data/game_data/{name}.blob")
                            self.assertEqual(android_data.main(["verify-apk", str(apk)]), 1)
            os.utime(binary, ns=(stamp, stamp + 1_000_000_000))
            self.assertEqual(android_data.collect_plan(gd, wa), plan)
            os.utime(binary, (1, 1))
            self.assertNotIn(binary, [src for _, src, _ in android_data.collect_plan(gd, wa)])

    def test_android_program_index_without_source_json(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            gd, wa = _make_fake_payload(root / "src")
            (gd / "programs.json").unlink()
            binary = gd / "programs.lwsbin"
            binary.write_bytes(_program_binary())
            dest = root / "stage"
            self.assertIn(("game_data/programs.lwsbin", binary, False), android_data.collect_plan(gd, wa))
            self.assertEqual(android_data.main([
                "stage", "--allow-temp", "--game-data", str(gd), "--work-all", str(wa), "--dest", str(dest),
            ]), 0)
            apk = root / "index.apk"
            _build_valid_apk(apk, dest)
            self.assertEqual(android_data.main(["verify-apk", str(apk)]), 0)
            binary.unlink()
            with self.assertRaises(SystemExit):
                android_data.collect_plan(gd, wa)

    def test_android_corrupt_index_requires_valid_json_fallback(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            gd, wa = _make_fake_payload(root / "src")
            binary = gd / "programs.lwsbin"
            source = gd / "programs.json"
            plain = source.read_bytes()
            source.unlink()
            data = _program_binary()
            for damaged in (data[:10], data[:-1], b"X" + data[1:], data + b"x"):
                with self.subTest(length=len(damaged)):
                    binary.write_bytes(damaged)
                    with mock.patch("sys.stderr", new_callable=io.StringIO) as errors, self.assertRaises(SystemExit):
                        android_data.collect_plan(gd, wa)
                    self.assertIn("programs.lwsbin", errors.getvalue())
                    self.assertFalse(env_check.android_game_data_ready(gd.parent))
            for fallback, content in ((source, plain), (gd / "programs.json.br", brotli_json.compress_bytes(plain))):
                with self.subTest(fallback=fallback.name):
                    fallback.write_bytes(content)
                    stamp = fallback.stat().st_mtime_ns
                    os.utime(binary, ns=(stamp, stamp))
                    plan = android_data.collect_plan(gd, wa)
                    self.assertIn((f"game_data/{fallback.name}", fallback, fallback == source), plan)
                    self.assertNotIn(binary, [src for _, src, _ in plan])
                    self.assertTrue(env_check.android_game_data_ready(gd.parent))
                    dest = root / "stage"
                    self.assertEqual(android_data.main([
                        "stage", "--allow-temp", "--game-data", str(gd), "--work-all", str(wa), "--dest", str(dest),
                    ]), 0)
                    self.assertEqual(list((dest / "game_data").glob("programs.*")),
                                     [dest / "game_data" / (fallback.name + ".blob")])
                    fallback.unlink()
            source.write_bytes(b"{")
            binary.write_bytes(data[:-1])
            for stamp in (source.stat().st_mtime_ns, 1_000_000_000):
                os.utime(binary, ns=(stamp, stamp))
                with self.subTest(stamp=stamp), self.assertRaises(SystemExit):
                    android_data.collect_plan(gd, wa)

    def test_android_stage_rechecks_selected_binary_before_swap(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            gd, wa = _make_fake_payload(root / "src")
            binary = gd / "programs.lwsbin"
            binary.write_bytes(_program_binary())
            plan = android_data.collect_plan(gd, wa)
            binary.write_bytes(binary.read_bytes()[:-1])
            dest = root / "stage"
            with mock.patch.object(android_data, "collect_plan", return_value=plan), self.assertRaises(SystemExit):
                android_data.main([
                    "stage", "--allow-temp", "--game-data", str(gd), "--work-all", str(wa), "--dest", str(dest),
                ])
            self.assertFalse(dest.exists())

    def test_android_absent_or_stale_program_index_uses_json(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            gd, wa = _make_fake_payload(root / "src")
            dest = root / "stage"
            apk = root / "fallback.apk"
            binary = gd / "programs.lwsbin"
            for stale in (False, True):
                if stale:
                    binary.write_bytes(_program_binary())
                    os.utime(binary, (1, 1))
                for brotli in (False, True):
                    with self.subTest(stale=stale, brotli=brotli):
                        plan = android_data.collect_plan(gd, wa)
                        self.assertIn(("game_data/programs.json", gd / "programs.json", True), plan)
                        self.assertNotIn(binary, [src for _, src, _ in plan])
                        args = ["stage", "--allow-temp", "--game-data", str(gd), "--work-all", str(wa), "--dest", str(dest)]
                        if brotli:
                            args.append("--brotli")
                        self.assertEqual(android_data.main(args), 0)
                        fallback = "programs.json.br.blob" if brotli else "programs.json.blob"
                        self.assertEqual(list((dest / "game_data").glob("programs.*")), [dest / "game_data" / fallback])
                        _build_valid_apk(apk, dest)
                        self.assertEqual(android_data.main(["verify-apk", str(apk)]), 0)
                        _build_valid_apk(apk, dest, skip_entry=f"assets/mobile_data/game_data/{fallback}")
                        self.assertEqual(android_data.main(["verify-apk", str(apk)]), 1)

    def test_verify_apk_checks_program_index_against_manifest(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            gd, wa = _make_fake_payload(root / "src")
            data = _program_binary()
            (gd / "programs.lwsbin").write_bytes(data)
            dest = root / "stage"
            self.assertEqual(android_data.main([
                "stage", "--allow-temp", "--game-data", str(gd), "--work-all", str(wa), "--dest", str(dest),
            ]), 0)
            manifest_path = dest / android_data.MANIFEST_FILENAME
            manifest = json.loads(manifest_path.read_bytes())
            index = next(f for f in manifest["files"] if f["logical"] == "game_data/programs.lwsbin")
            others = [f for f in manifest["files"] if f is not index]
            blob = dest / index["staged"]
            apk = root / "index.apk"
            for asset in (manifest_path, blob):
                with self.subTest(duplicate=asset.name):
                    _build_valid_apk(apk, dest)
                    with zipfile.ZipFile(apk, "a") as archive, self.assertWarns(UserWarning):
                        archive.writestr(f"assets/mobile_data/{asset.relative_to(dest).as_posix()}", asset.read_bytes())
                    self.assertEqual(android_data.main(["verify-apk", str(apk)]), 1)

            for case, declarations, content, expected in (
                ("valid", [index], data, 0),
                ("optional size", [{k: v for k, v in index.items() if k != "bytes"}], data, 0),
                ("neither index nor JSON", [], None, 1),
                ("missing", [index], None, 1),
                ("not unpacked", [dict(index, direct_res=True)], data, 1),
                ("empty", [dict(index, bytes=0, sha256=hashlib.sha256(b"").hexdigest())], b"", 1),
                ("truncated", [index], data[:-1], 1),
                ("wrong size", [dict(index, bytes=len(data) + 1)], data, 1),
                ("same-size corruption", [index], data.upper(), 1),
                ("changed title", [index], data.replace(b"Start", b"Other"), 1),
                ("missing digest", [{k: v for k, v in index.items() if k != "sha256"}], data, 1),
                ("bad digest", [dict(index, sha256="z" * 64)], data, 1),
                ("wrong staged path", [dict(index, staged="wrong.blob")], data, 1),
                ("wrong logical path", [dict(index, logical="wrong")], data, 1),
                ("duplicate declaration", [index, index], data, 1),
                ("undeclared", [], data, 1),
            ):
                with self.subTest(case=case):
                    manifest["files"] = others + declarations
                    manifest_path.write_bytes(json.dumps(manifest).encode())
                    if content is None:
                        blob.unlink(missing_ok=True)
                    else:
                        blob.write_bytes(content)
                    _build_valid_apk(apk, dest)
                    self.assertEqual(android_data.main(["verify-apk", str(apk)]), expected)

            for damaged in (data[:10], data[:-1], b"X" + data[1:], data + b"x"):
                with self.subTest(matching_digest=len(damaged)):
                    blob.write_bytes(damaged)
                    manifest["files"] = others + [dict(index, bytes=len(damaged), sha256=hashlib.sha256(damaged).hexdigest())]
                    manifest_path.write_bytes(json.dumps(manifest).encode())
                    _build_valid_apk(apk, dest)
                    with mock.patch("sys.stdout", new_callable=io.StringIO) as output:
                        self.assertEqual(android_data.main(["verify-apk", str(apk)]), 1)
                    self.assertIn("programs.lwsbin", output.getvalue())

    def test_verify_apk_json_fallback_cannot_mask_invalid_index(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            gd, wa = _make_fake_payload(root / "src")
            dest = root / "stage"
            self.assertEqual(android_data.main([
                "stage", "--allow-temp", "--game-data", str(gd), "--work-all", str(wa), "--dest", str(dest),
            ]), 0)
            apk = root / "legacy.apk"
            manifest_path = dest / android_data.MANIFEST_FILENAME
            manifest = json.loads(manifest_path.read_bytes())
            logical = "game_data/programs.lwsbin"
            data = _program_binary()
            blob = dest / (logical + ".blob")
            blob.write_bytes(data)
            _build_valid_apk(apk, dest)
            self.assertEqual(android_data.main(["verify-apk", str(apk)]), 1)
            manifest["files"].append({
                "logical": logical, "staged": logical + ".blob", "bytes": len(data),
                "sha256": hashlib.sha256(data).hexdigest(), "direct_res": False,
            })
            manifest_path.write_bytes(json.dumps(manifest).encode())
            _build_valid_apk(apk, dest)
            self.assertEqual(android_data.main(["verify-apk", str(apk)]), 0)
            blob.write_bytes(data.upper())
            _build_valid_apk(apk, dest)
            self.assertEqual(android_data.main(["verify-apk", str(apk)]), 1)
            _build_valid_apk(apk, dest, skip_entry=f"assets/mobile_data/{logical}.blob")
            self.assertEqual(android_data.main(["verify-apk", str(apk)]), 1)
            with zipfile.ZipFile(apk, "a") as archive:
                link = zipfile.ZipInfo(f"assets/mobile_data/{logical}.blob")
                link.create_system = 3
                link.external_attr = (stat.S_IFLNK | 0o777) << 16
                archive.writestr(link, data)
            self.assertEqual(android_data.main(["verify-apk", str(apk)]), 1)

    def test_verify_apk_rejects_duplicate_or_undeclared_program_json(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            gd, wa = _make_fake_payload(root / "src")
            dest = root / "stage"
            self.assertEqual(android_data.main([
                "stage", "--allow-temp", "--game-data", str(gd), "--work-all", str(wa), "--dest", str(dest),
            ]), 0)
            apk = root / "duplicate.apk"
            _build_valid_apk(apk, dest)
            with zipfile.ZipFile(apk, "a") as archive, self.assertWarns(UserWarning):
                archive.writestr("assets/mobile_data/game_data/programs.json.blob", b"{}")
            self.assertEqual(android_data.main(["verify-apk", str(apk)]), 1)
            manifest_path = dest / android_data.MANIFEST_FILENAME
            manifest = json.loads(manifest_path.read_bytes())
            entry = next(item for item in manifest["files"] if item["logical"] == "game_data/programs.json")
            manifest["files"].remove(entry)
            manifest_path.write_bytes(json.dumps(manifest).encode())
            _build_valid_apk(apk, dest)
            self.assertEqual(android_data.main(["verify-apk", str(apk)]), 1)

    def test_verify_apk_rejects_invalid_mobile_manifest_without_program_index(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            gd, wa = _make_fake_payload(root / "src")
            dest = root / "stage"
            self.assertEqual(android_data.main([
                "stage", "--allow-temp", "--game-data", str(gd), "--work-all", str(wa), "--dest", str(dest),
            ]), 0)
            apk = root / "invalid.apk"
            for raw in (b"{", b"[]", b"{}", b'{"files":{}}', b'{"files":[null]}', b'{"files":[{}]}'):
                with self.subTest(manifest=raw):
                    (dest / android_data.MANIFEST_FILENAME).write_bytes(raw)
                    _build_valid_apk(apk, dest)
                    self.assertEqual(android_data.main(["verify-apk", str(apk)]), 1)

    def test_android_stage_and_verify_apk(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            gd, wa = _make_fake_payload(t / "src")
            dest = t / "staged_mobile_data"
            rc = android_data.main(
                [
                    "stage",
                    "--game-data",
                    str(gd),
                    "--work-all",
                    str(wa),
                    "--dest",
                    str(dest),
                    "--version",
                    "0.1.0",
                    "--allow-temp",
                ]
            )
            self.assertEqual(rc, 0)
            manifest = json.loads((dest / "mobile_data_manifest.json").read_text(encoding="utf-8"))
            self.assertEqual(manifest["version"], "0.1.0")
            self.assertTrue((dest / "game_data/programs.json.blob").is_file())
            self.assertEqual((dest / "game_data/programs.json.blob").read_text(encoding="utf-8"), '{"common_events":[]}')
            self.assertTrue((dest / "work/all/media.pak.blob.cfb").is_file())

            apk = t / "test.apk"
            _build_valid_apk(apk, dest)
            self.assertEqual(android_data.main(["verify-apk", str(apk)]), 0)

            # Negative case: compressed media.pak.blob.cfb fails verify-apk
            bad_apk = t / "bad_deflate.apk"
            with zipfile.ZipFile(bad_apk, "w", compression=zipfile.ZIP_DEFLATED) as zf:
                with zipfile.ZipFile(apk, "r") as src_apk:
                    for info in src_apk.infolist():
                        zf.writestr(info.filename, src_apk.read(info.filename), compress_type=zipfile.ZIP_DEFLATED)
                zf.writestr("assets/mobile_data/work/all/save/save_01.json", b"{}")
            self.assertEqual(android_data.main(["verify-apk", str(bad_apk)]), 1)

            for required_entry in (
                "assets/mobile_data/mobile_data_manifest.json",
                "assets/mobile_data/game_data/manifest.json.blob",
                "assets/mobile_data/work/all/BasicData/CDataBase.project.blob",
                "assets/mobile_data/work/all/BasicData/SysDatabase.project.blob",
                "assets/.godot/mono/publish/arm64/Lwsmf.dll",
            ):
                missing_apk = t / "missing_entry.apk"
                _build_valid_apk(missing_apk, dest, skip_entry=required_entry)
                self.assertEqual(
                    android_data.main(["verify-apk", str(missing_apk)]),
                    1,
                    f"expected verify-apk to fail when {required_entry} is missing",
                )

    def test_android_safe_dest_rejects_outside(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            outside = Path(tmp) / "outside"
            with self.assertRaises(SystemExit):
                android_data.ensure_safe_dest(outside, allow_temp=False)

    def test_android_strip_static_libs_preserves_media_storage(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            source = t / "source.apk"
            output = t / "output.apk"
            media_name = "assets/mobile_data/work/all/media.pak.blob.cfb"
            with zipfile.ZipFile(source, "w") as zf:
                zf.writestr("lib/arm64-v8a/libmonosgen-2.0.a", b"static", compress_type=zipfile.ZIP_STORED)
                zf.writestr("lib/x86_64/libmonosgen-2.0.a", b"static", compress_type=zipfile.ZIP_STORED)
                zf.writestr("lib/arm64-v8a/libmonosgen-2.0.so", b"\x7fELF", compress_type=zipfile.ZIP_DEFLATED)
                zf.writestr(media_name, b"WOLFMPK1", compress_type=zipfile.ZIP_STORED)

            self.assertEqual(strip_android_static_libs.main([str(source), str(output)]), 0)
            with zipfile.ZipFile(output, "r") as zf:
                names = zf.namelist()
                self.assertNotIn("lib/arm64-v8a/libmonosgen-2.0.a", names)
                self.assertNotIn("lib/x86_64/libmonosgen-2.0.a", names)
                self.assertIn("lib/arm64-v8a/libmonosgen-2.0.so", names)
                self.assertEqual(zf.getinfo(media_name).compress_type, zipfile.ZIP_STORED)

    def test_android_postprocess_aligns_and_signs(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            apk = t / "app.apk"
            keystore = t / "debug.keystore"
            keystore.write_bytes(b"keystore")
            media_name = postprocess_android_apk.MEDIA_ENTRY
            with zipfile.ZipFile(apk, "w") as zf:
                zf.writestr("AndroidManifest.xml", b"manifest")
                zf.writestr("classes.dex", b"dex")
                zf.writestr("lib/arm64-v8a/libmonosgen-2.0.a", b"static", compress_type=zipfile.ZIP_STORED)
                zf.writestr("lib/arm64-v8a/libmonosgen-2.0.so", b"\x7fELF", compress_type=zipfile.ZIP_STORED)
                zf.writestr(media_name, b"WOLFMPK1", compress_type=zipfile.ZIP_STORED)

            zipalign = t / "zipalign"
            apksigner_jar = t / "apksigner.jar"
            zipalign.write_bytes(b"")
            apksigner_jar.write_bytes(b"")

            captured_sign_cmds: list[tuple[list[str], dict[str, str] | None]] = []

            def fake_run(command: list[str], **kwargs: object) -> subprocess.CompletedProcess[str]:
                if "sign" in command:
                    env_arg = kwargs.get("env")
                    captured_sign_cmds.append((list(command), dict(env_arg) if isinstance(env_arg, dict) else None))
                    shutil.copy2(command[-1], command[-2])
                elif "-f" in command:
                    shutil.copy2(command[-2], command[-1])
                return subprocess.CompletedProcess(command, 0, "", "")

            with mock.patch.object(postprocess_android_apk.subprocess, "run", side_effect=fake_run):
                rc = postprocess_android_apk.postprocess(
                    apk=apk,
                    keystore=keystore,
                    ks_user="androiddebugkey",
                    ks_pass="secret_ks_pw",
                    key_pass="secret_key_pw",
                    java="java",
                    zipalign=zipalign,
                    apksigner_jar=apksigner_jar,
                )
            self.assertEqual(rc, 0)
            self.assertEqual(len(captured_sign_cmds), 1)
            sign_cmd, sign_env = captured_sign_cmds[0]
            self.assertIn("--ks-pass=env:LWSMF_KS_PASS", sign_cmd)
            self.assertIn("--key-pass=env:LWSMF_KEY_PASS", sign_cmd)
            self.assertFalse(any("pass:" in arg for arg in sign_cmd), sign_cmd)
            self.assertNotIn("secret_ks_pw", " ".join(sign_cmd))
            self.assertNotIn("secret_key_pw", " ".join(sign_cmd))
            assert sign_env is not None
            self.assertEqual(sign_env.get("LWSMF_KS_PASS"), "secret_ks_pw")
            self.assertEqual(sign_env.get("LWSMF_KEY_PASS"), "secret_key_pw")
            with zipfile.ZipFile(apk, "r") as zf:
                names = zf.namelist()
                self.assertNotIn("lib/arm64-v8a/libmonosgen-2.0.a", names)
                self.assertEqual(zf.getinfo(media_name).compress_type, zipfile.ZIP_STORED)
            self.assertFalse(Path(str(apk) + ".idsig").exists())

            with mock.patch.object(Path, "is_symlink", autospec=True, side_effect=lambda p: p == apk):
                with self.assertRaises(SystemExit):
                    postprocess_android_apk.postprocess(
                        apk=apk,
                        keystore=keystore,
                        ks_user="androiddebugkey",
                        ks_pass="android",
                        key_pass=None,
                        java="java",
                        zipalign=zipalign,
                        apksigner_jar=apksigner_jar,
                    )

    def test_android_postprocess_finds_latest_build_tools(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            build_tools = Path(tmp) / "build-tools"
            for version in ("35.0.0", "36.1.0"):
                root = build_tools / version
                (root / "lib").mkdir(parents=True)
                (root / postprocess_android_apk._tool_name("zipalign")).write_bytes(b"")
                (root / "lib/apksigner.jar").write_bytes(b"")

            zipalign, apksigner_jar = postprocess_android_apk.find_build_tools(
                android_sdk=Path(tmp),
            )
            self.assertEqual(zipalign.parent.name, "36.1.0")
            self.assertEqual(apksigner_jar.parent.parent.name, "36.1.0")

    def test_ios_program_binary_follows_plain_and_brotli_fallback_in_ipa(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            gd, wa = _make_fake_payload(root / "src")
            binary = gd / "programs.lwsbin"
            binary.write_bytes(b"program index")
            stamp = 1_700_000_001_000_000_000
            os.utime(gd / "programs.json", ns=(stamp, stamp))
            os.utime(binary, ns=(stamp, stamp + 100))
            ipa, out = root / "in.ipa", root / "out.ipa"
            _build_synthetic_ipa(ipa)
            prefix = "Payload/Lwsmf.app/game_data/"
            for brotli in (False, True):
                with self.subTest(brotli=brotli):
                    ios_inject_data.inject(ipa, gd, wa, out, None, None, True, use_brotli=brotli)
                    with zipfile.ZipFile(out) as zf:
                        fallback = prefix + ("programs.json.br" if brotli else "programs.json")
                        index = zf.getinfo(prefix + binary.name)
                        self.assertEqual(zf.read(index), binary.read_bytes())
                        self.assertGreaterEqual(index.date_time, zf.getinfo(fallback).date_time)
                        self.assertLess(zf.namelist().index(fallback), zf.namelist().index(index.filename))

    def test_packagers_keep_json_when_program_binary_is_absent_or_stale(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            gd, wa = _make_fake_payload(root / "src")
            binary = gd / "programs.lwsbin"
            stamp = 1_700_000_001_000_000_000
            os.utime(gd / "programs.json", ns=(stamp, stamp))
            ipa, out = root / "in.ipa", root / "out.ipa"
            entry = "Payload/Lwsmf.app/game_data/programs.lwsbin"
            _build_synthetic_ipa(ipa, extra_member=entry)
            for case, data in (("absent", None), ("stale", b"old"), ("stale-empty", b"")):
                if data is not None:
                    binary.write_bytes(data)
                    os.utime(binary, ns=(stamp, stamp - 100))
                staged = root / case
                brotli_json.stage_game_data_dir(gd, staged)
                self.assertFalse((staged / binary.name).exists())
                self.assertTrue((staged / "programs.json").is_file())
                ios_inject_data.inject(ipa, gd, wa, out, None, None, True)
                with zipfile.ZipFile(out) as zf:
                    self.assertNotIn(entry, zf.namelist())
                    self.assertIn("Payload/Lwsmf.app/game_data/programs.json", zf.namelist())

    def test_packagers_reject_empty_or_symlink_program_binary(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            gd, wa = _make_fake_payload(root / "src")
            binary = gd / "programs.lwsbin"

            def assert_rejected(error: str) -> None:
                with mock.patch("sys.stderr", new_callable=io.StringIO) as stderr, self.assertRaises(SystemExit):
                    android_data.collect_plan(gd, wa)
                self.assertIn(error, stderr.getvalue())
                with self.assertRaisesRegex(SystemExit, error):
                    brotli_json.stage_game_data_dir(gd, root / "bad")
                with self.assertRaisesRegex(SystemExit, error):
                    ios_inject_data.collect_payload_files("Payload/Lwsmf.app", gd, wa, None, None)

            binary.touch()
            assert_rejected("empty")
            with self.subTest("dangling symlink"):
                binary.unlink()
                try:
                    binary.symlink_to("missing")
                except OSError:
                    self.skipTest("symlink creation unavailable")
                assert_rejected("symlink")

    def test_ios_verifier_rejects_empty_or_symlink_program_binary(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            ipa = Path(tmp) / "bad.ipa"
            name = "Payload/Lwsmf.app/game_data/programs.lwsbin"
            for kind, data in ((stat.S_IFREG, b""), (stat.S_IFLNK, b"target")):
                _build_synthetic_ipa(ipa)
                with zipfile.ZipFile(ipa, "a") as zf:
                    zf.writestr(zipfile.ZipInfo("Payload/Lwsmf.app/game_data/programs.json"), b"{}")
                    info = zipfile.ZipInfo(name)
                    info.create_system = 3
                    info.external_attr = (kind | 0o644) << 16
                    zf.writestr(info, data)
                issues, _ = release_tui.verify_ios_ipa_icons(ipa)
                self.assertTrue(any(name in issue for issue in issues), issues)

    def test_ios_inject_preserves_modes_and_replaces_data(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            gd, wa = _make_fake_payload(t / "src")
            font = t / "Lolita.ttf"
            font.write_bytes(b"TTF_STUB")
            ipa_in = t / "engine-only.ipa"
            ipa_out = t / "full.ipa"
            _build_synthetic_ipa(ipa_in)

            ios_inject_data.inject(
                ipa=ipa_in,
                game_data_dir=gd,
                work_all_dir=wa,
                output=ipa_out,
                media_pak_override=None,
                font=font,
                force=True,
            )

            with zipfile.ZipFile(ipa_out, "r") as zf:
                names = set(zf.namelist())
                self.assertNotIn("Payload/Lwsmf.app/game_data/old.json", names)
                self.assertIn("Payload/Lwsmf.app/game_data/programs.json", names)
                self.assertIn("Payload/Lwsmf.app/work/all/media.pak", names)
                self.assertIn("Payload/Lwsmf.app/work/all/Lolita.ttf", names)
                self.assertEqual(zf.getinfo("Payload/Lwsmf.app/work/all/media.pak").compress_type, zipfile.ZIP_STORED)
                exe_mode = (zf.getinfo("Payload/Lwsmf.app/Lwsmf").external_attr >> 16) & 0o777
                self.assertEqual(exe_mode, 0o755)
                lnk_type = (zf.getinfo("Payload/Lwsmf.app/Frameworks/Current").external_attr >> 16) & stat.S_IFMT(0o170000)
                self.assertEqual(lnk_type, stat.S_IFLNK)

    def test_ios_custom_engine_ipa_validation_requires_marker_and_runtime_pck(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)

            def write_ipa(
                name: str,
                *,
                marker: bytes | None = ios_inject_data.CUSTOM_TEMPLATE_MARKER_CONTENT,
                pck: bytes | None = b"GDPC\x02\x00\x00\x00",
            ) -> Path:
                path = root / name
                with zipfile.ZipFile(path, "w") as zf:
                    zf.writestr(
                        "Payload/Lwsmf.app/Info.plist",
                        plistlib.dumps(
                            {
                                "CFBundleExecutable": "Lwsmf",
                                "CFBundleShortVersionString": "0.1.2",
                                "CFBundleVersion": "102",
                            },
                            fmt=plistlib.FMT_BINARY,
                        ),
                    )
                    zf.writestr("Payload/Lwsmf.app/Lwsmf", b"\xcf\xfa\xed\xfe\x0c\x00\x00\x01engine")
                    if marker is not None:
                        zf.writestr("Payload/Lwsmf.app/lwsmf_template.txt", marker)
                    if pck is not None:
                        zf.writestr("Payload/Lwsmf.app/Lwsmf.pck", pck)
                return path

            self.assertEqual(ios_inject_data.validate_custom_engine_ipa(write_ipa("valid.ipa")), [])

            no_marker = ios_inject_data.validate_custom_engine_ipa(write_ipa("official.ipa", marker=None))
            self.assertTrue(any("exactly one lwsmf_template.txt" in issue for issue in no_marker), no_marker)

            wrong_marker = ios_inject_data.validate_custom_engine_ipa(
                write_ipa("wrong-marker.ipa", marker=b"official-template\n")
            )
            self.assertTrue(any("not built with the custom" in issue for issue in wrong_marker), wrong_marker)

            no_pck = ios_inject_data.validate_custom_engine_ipa(write_ipa("no-pck.ipa", pck=None))
            self.assertTrue(any("exactly one payload Lwsmf.pck" in issue for issue in no_pck), no_pck)

            bad_pck = ios_inject_data.validate_custom_engine_ipa(write_ipa("bad-pck.ipa", pck=b"NOPE"))
            self.assertTrue(any("invalid runtime PCK" in issue for issue in bad_pck), bad_pck)

            leaked_pck = ios_inject_data.validate_custom_engine_ipa(
                write_ipa("leaked.ipa", pck=b"GDPC\x02\x00\x00\x00res://core_cs.Tests/Foo.gd")
            )
            self.assertTrue(any("non-runtime content" in issue for issue in leaked_pck), leaked_pck)

            loose_converter = write_ipa("loose-converter.ipa")
            with zipfile.ZipFile(loose_converter, "a") as zf:
                zf.writestr("Payload/Lwsmf.app/converter/cli.py", b"dev")
            loose_issues = ios_inject_data.validate_custom_engine_ipa(loose_converter)
            self.assertTrue(any("non-runtime payload" in issue for issue in loose_issues), loose_issues)

    def test_ios_inject_rejects_traversal(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            gd, wa = _make_fake_payload(t / "src")
            bad_ipa = t / "traversal.ipa"
            _build_synthetic_ipa(bad_ipa, extra_member="Payload/Lwsmf.app/../../evil.txt")
            with self.assertRaises(SystemExit):
                ios_inject_data.inject(bad_ipa, gd, wa, t / "out.ipa", None, None, True)

    def test_export_preset_patch_and_env_check_parse(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            cfg = Path(tmp) / "export_presets.cfg"
            cfg.write_text(
                '[preset.0]\nname="Android"\nplatform="Android"\n\n'
                '[preset.0.options]\ncustom_template/debug=""\nkeystore/debug=""\n',
                encoding="utf-8",
            )
            export_preset_template.patch_option(cfg, "Android", "keystore/debug", "/tmp/debug.keystore")
            presets = env_check.parse_export_presets(cfg)
            self.assertEqual(presets["Android"]["keystore/debug"], "/tmp/debug.keystore")

            export_preset_template.patch_option(cfg, "Android", "custom_template/debug", r'C:\Godot\tpl "mono".apk')
            text = cfg.read_text(encoding="utf-8")
            self.assertIn(r'custom_template/debug="C:\\Godot\\tpl \"mono\".apk"', text)

            self.assertEqual(
                export_preset_template.main(
                    [
                        "--preset-file",
                        str(cfg),
                        "--preset",
                        "Android",
                        "--set-raw",
                        "version/code=100",
                    ]
                ),
                0,
            )
            self.assertIn("version/code=100\n", cfg.read_text(encoding="utf-8"))

            before = cfg.read_text(encoding="utf-8")
            for bad_value in ("line1\nkeystore/debug=\"evil\"", "line1\rline2"):
                with self.assertRaises(SystemExit) as cm:
                    export_preset_template.patch_option(cfg, "Android", "keystore/debug", bad_value, raw=False)
                self.assertEqual(cm.exception.code, 1)
                with self.assertRaises(SystemExit) as cm_raw:
                    export_preset_template.patch_option(cfg, "Android", "version/code", bad_value, raw=True)
                self.assertEqual(cm_raw.exception.code, 1)
            self.assertEqual(cfg.read_text(encoding="utf-8"), before)

    def test_android_env_check_and_stage_accept_binary_with_brotli_data(self) -> None:
        with (
            tempfile.TemporaryDirectory() as tmp,
            mock.patch.object(env_check, "find_dotnet_bin", return_value=None),
            mock.patch.object(env_check.toolchain_env, "find_dotnet_by_major", return_value=(None, [])),
        ):
            root = Path(tmp)
            gd, wa = _make_fake_payload(root)
            (gd / "programs.json").unlink()
            binary = gd / "programs.lwsbin"
            binary.write_bytes(_program_binary())
            for name in ("database.json", "map_tiles.json"):
                src = gd / name
                (gd / (name + ".br")).write_bytes(brotli_json.compress_bytes(src.read_bytes()))
                src.unlink()
            rows, blockers = env_check.check_environment(root, target="android")
            self.assertIn(("OK", "payload:game_data"), [(status, label) for status, label, _ in rows])
            dest = root / "stage"
            self.assertEqual(android_data.main([
                "stage", "--allow-temp", "--brotli", "--game-data", str(gd), "--work-all", str(wa), "--dest", str(dest),
            ]), 0)
            for name in ("database.json.br", "map_tiles.json.br", "programs.lwsbin"):
                self.assertEqual((dest / "game_data" / (name + ".blob")).read_bytes(), (gd / name).read_bytes())
            binary.write_bytes(binary.read_bytes()[:-1])
            rows, invalid_blockers = env_check.check_environment(root, target="android")
            self.assertIn(("MISSING", "payload:game_data"), [(status, label) for status, label, _ in rows])
            self.assertEqual(invalid_blockers, blockers + 1)

    def test_env_check_blockers_and_sdk_subdirs(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            incomplete_sdk = t / "sdk_incomplete"
            (incomplete_sdk / "platform-tools").mkdir(parents=True)
            self.assertFalse(env_check.is_valid_android_sdk(incomplete_sdk))

            valid_sdk = t / "sdk_valid"
            (valid_sdk / "platform-tools").mkdir(parents=True)
            (valid_sdk / "build-tools" / "34.0.0").mkdir(parents=True)
            self.assertTrue(env_check.is_valid_android_sdk(valid_sdk))

            repo = t / "repo"
            (repo / "godot").mkdir(parents=True)
            (repo / "godot/export_presets.cfg").write_text(
                '[preset.0]\nname="Windows Desktop"\nexclude_filter="mobile_data/*"\n'
                '[preset.1]\nname="Android"\nplatform="Android"\narchitectures/arm64-v8a=true\n',
                encoding="utf-8",
            )
            non_mono_tpl = t / "4.7.2.stable"
            non_mono_tpl.mkdir()
            with (
                mock.patch.object(env_check, "find_godot_bin", return_value=None),
                mock.patch.object(env_check, "godot_templates_dir", return_value=non_mono_tpl),
                mock.patch.object(env_check, "find_dotnet_bin", return_value=None),
                mock.patch.object(env_check, "find_jdk_tool", return_value=None),
                mock.patch.object(env_check, "find_android_sdk", return_value=None),
            ):
                rows, blockers = env_check.check_environment(repo, target="android")
                by_label = {label: status for status, label, _ in rows}
                self.assertEqual(by_label["godot"], "MISSING")
                self.assertEqual(by_label["templates_dir"], "MISSING")
                self.assertEqual(by_label["custom_template:android"], "MISSING")
                self.assertGreaterEqual(blockers, 5)

            fake_proc = mock.Mock(returncode=1, stdout="", stderr="boom stderr")
            with mock.patch.object(env_check.subprocess, "run", return_value=fake_proc):
                versions, err = env_check.dotnet_sdk_versions("dotnet")
                self.assertEqual(versions, [])
                self.assertIn("boom stderr", err)

    def test_windows_pe_localize_preserves_pck_and_updates_checksum(self) -> None:
        pck_tail = b"GDPC\x02\x00\x00\x00" + bytes(range(256)) + b"ODD"
        pe_bytes = _build_synthetic_pe32_plus(trailing_pck=pck_tail)
        with tempfile.TemporaryDirectory() as tmp:
            exe = Path(tmp) / "Lwsmf.exe"
            exe.write_bytes(pe_bytes)

            self.assertEqual(windows_pe.main(["--check", str(exe)]), 1)
            self.assertEqual(windows_pe.main(["--dry-run", str(exe)]), 0)
            self.assertEqual(exe.read_bytes(), pe_bytes)

            self.assertEqual(windows_pe.main([str(exe)]), 0)
            patched = exe.read_bytes()
            self.assertEqual(len(patched), len(pe_bytes))
            self.assertEqual(patched[-len(pck_tail) :], pck_tail)

            pe = windows_pe.parse_pe(patched)
            refs = windows_pe.find_version_resources(patched, pe)
            self.assertEqual([r.lang_id for r in refs], [0x0804])

            blob = patched[refs[0].data_offset : refs[0].data_offset + refs[0].data_size]
            tree = windows_pe.parse_version_tree(blob)
            sfi = next(c for c in tree.children if c.key == "StringFileInfo")
            self.assertEqual(sfi.children[0].key, "080404b0")
            vfi = next(c for c in tree.children if c.key == "VarFileInfo")
            trans = next(c for c in vfi.children if c.key == "Translation")
            self.assertEqual(struct.unpack_from("<HH", trans.value, 0), (0x0804, 0x04B0))

            expected_chk = windows_pe.compute_pe_checksum(patched, pe.checksum_offset)
            self.assertEqual(pe.original_checksum, expected_chk)
            self.assertNotEqual(pe.original_checksum, 0)
            self.assertEqual(windows_pe.main(["--check", str(exe)]), 0)
            self.assertEqual(windows_pe.main([str(exe)]), 0)

    def test_windows_pe_version_override(self) -> None:
        pck_tail = b"GDPC_TAIL_BYTES"
        pe_bytes = _build_synthetic_pe32_plus(trailing_pck=pck_tail)
        with tempfile.TemporaryDirectory() as tmp:
            exe = Path(tmp) / "Lwsmf.exe"
            exe.write_bytes(pe_bytes)

            rc = windows_pe.main(
                ["--file-version", "1.2.3.4", "--product-version", "5.6.7.8", str(exe)]
            )
            self.assertEqual(rc, 0)
            patched = exe.read_bytes()
            self.assertEqual(len(patched), len(pe_bytes))
            self.assertEqual(patched[-len(pck_tail) :], pck_tail)

            pe = windows_pe.parse_pe(patched)
            refs = windows_pe.find_version_resources(patched, pe)
            blob = patched[refs[0].data_offset : refs[0].data_offset + refs[0].data_size]
            tree = windows_pe.parse_version_tree(blob)
            self.assertEqual(struct.unpack_from("<IIII", tree.value, 8), (0x00010002, 0x00030004, 0x00050006, 0x00070008))

            self.assertEqual(
                windows_pe.main(
                    ["--check", "--file-version", "1.2.3.4", "--product-version", "5.6.7.8", str(exe)]
                ),
                0,
            )

    def test_windows_pe_rejects_invalid_and_symlink(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            bad = t / "not_pe.exe"
            bad.write_bytes(b"NOT_A_PE_BINARY" * 16)
            self.assertEqual(windows_pe.main([str(bad)]), 1)

            pe_bytes = _build_synthetic_pe32_plus()
            trunc = t / "truncated.exe"
            trunc.write_bytes(pe_bytes[:100])
            self.assertEqual(windows_pe.main([str(trunc)]), 1)

            missing = t / "missing.exe"
            self.assertEqual(windows_pe.main([str(missing)]), 1)

            real_exe = t / "real.exe"
            real_exe.write_bytes(pe_bytes)
            with mock.patch.object(Path, "is_symlink", return_value=True):
                self.assertEqual(windows_pe.main([str(real_exe)]), 1)

    def test_windows_pe_parse_lang_id_decimal_and_hex(self) -> None:
        self.assertEqual(windows_pe.parse_lang_id("2052"), 0x0804)
        self.assertEqual(windows_pe.parse_lang_id("0x0804"), 0x0804)
        self.assertEqual(windows_pe.parse_lang_id("1033"), 0x0409)
        self.assertEqual(windows_pe.parse_lang_id("0804"), 804)
        with self.assertRaises(argparse.ArgumentTypeError):
            windows_pe.parse_lang_id("0x10000")
        with self.assertRaises(argparse.ArgumentTypeError):
            windows_pe.parse_lang_id("abcd")

    def test_windows_pe_rejects_resource_past_end_of_file(self) -> None:
        pe_bytes = _build_synthetic_pe32_plus()
        cut = pe_bytes[:-4]
        pe = windows_pe.parse_pe(cut)
        with self.assertRaises(windows_pe.PEFormatError):
            windows_pe.find_version_resources(cut, pe)

    def test_windows_pe_rejects_duplicate_language_entries(self) -> None:
        same = _build_synthetic_pe32_plus(lang_ids=(0x0409, 0x0409))
        with self.assertRaises(windows_pe.PEFormatError):
            windows_pe.find_version_resources(same, windows_pe.parse_pe(same))

        both = _build_synthetic_pe32_plus(lang_ids=(0x0409, 0x0804))
        with tempfile.TemporaryDirectory() as tmp:
            exe = Path(tmp) / "Lwsmf.exe"
            exe.write_bytes(both)
            self.assertEqual(windows_pe.main([str(exe)]), 1)
            self.assertEqual(exe.read_bytes(), both)

    def test_brotli_json_android_ios_and_release_audit(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            gd, wa = _make_fake_payload(t / "src")
            staged_gd = t / "staged_gd"
            self.assertEqual(
                brotli_json.main(["--src", str(gd), "--dst", str(staged_gd), "--brotli", "--quality", "4"]),
                0,
            )
            self.assertTrue((staged_gd / "manifest.json").is_file())
            for name in ("programs.json", "database.json", "map_tiles.json"):
                self.assertFalse((staged_gd / name).exists())
                br = staged_gd / f"{name}.br"
                self.assertTrue(br.is_file())
                decoded = json.loads(brotli_json.decompress_bytes(br.read_bytes()).decode("utf-8"))
                self.assertEqual(decoded, json.loads((gd / name).read_text(encoding="utf-8")))

            # Android --brotli staging and verify-apk accept .json.br.blob entries.
            android_stage = t / "android_stage"
            rc = android_data.main(
                [
                    "stage",
                    "--version",
                    "0.2.0",
                    "--game-data",
                    str(gd),
                    "--work-all",
                    str(wa),
                    "--dest",
                    str(android_stage),
                    "--brotli",
                    "--allow-temp",
                ]
            )
            self.assertEqual(rc, 0)
            self.assertTrue((android_stage / "game_data/programs.json.br.blob").is_file())
            apk_path = t / "brotli.apk"
            _build_valid_apk(apk_path, android_stage)
            self.assertEqual(android_data.main(["verify-apk", str(apk_path)]), 0)

            # iOS --brotli injection stores .br entries without re-deflating.
            ipa_in = t / "engine.ipa"
            ipa_out = t / "full-br.ipa"
            _build_synthetic_ipa(ipa_in)
            rc = ios_inject_data.main(
                [
                    str(ipa_in),
                    "--game-data",
                    str(gd),
                    "--work-all",
                    str(wa),
                    "--out",
                    str(ipa_out),
                    "--brotli",
                ]
            )
            self.assertEqual(rc, 0)
            with zipfile.ZipFile(ipa_out, "r") as zf:
                info = zf.getinfo("Payload/Lwsmf.app/game_data/programs.json.br")
                self.assertEqual(info.compress_type, zipfile.ZIP_STORED)

            # release_audit accepts .json.br payloads cleanly.
            dist_dir = t / "dist_br"
            for rel in (
                "game/Lwsmf.exe",
                "game/Lwsmf.pck",
                "game/data_Lwsmf_windows_x86_64/Lwsmf.dll",
            ):
                p = dist_dir / rel
                p.parent.mkdir(parents=True, exist_ok=True)
                p.write_text("stub", encoding="utf-8")
            shutil.copytree(staged_gd, dist_dir / "game_data")
            shutil.copytree(wa, dist_dir / "work/all")
            shutil.copy2(REPO_ROOT / "godot/tests/fixtures/media_pack_tiny.pak", dist_dir / "work/all/media.pak")
            errors, _ = release_audit.audit(dist_dir)
            self.assertEqual(errors, [], f"unexpected release_audit errors: {errors}")

            for non_runtime in (".github", "converter", "docs", "oracle", "tools"):
                (dist_dir / non_runtime).mkdir()
                non_runtime_errors, _ = release_audit.audit(dist_dir)
                self.assertTrue(
                    any(non_runtime in e for e in non_runtime_errors),
                    non_runtime_errors,
                )
                (dist_dir / non_runtime).rmdir()

            pck = dist_dir / "game/Lwsmf.pck"
            pck.write_bytes(b"GDPC\x02\x00\x00\x00res://core_cs.Tests/Foo.gd")
            pck_errors, _ = release_audit.audit(dist_dir)
            self.assertTrue(any("Lwsmf.pck contains excluded dev content" in e for e in pck_errors), pck_errors)
            pck.write_bytes(b"stub")

            (dist_dir / "mods").mkdir()
            mods_errors, _ = release_audit.audit(dist_dir)
            self.assertTrue(any("mods" in e for e in mods_errors), mods_errors)

    def test_ios_strip_and_inno_setup_template(self) -> None:
        ios_script = (REPO_ROOT / "tools/release/ios_packager.py").read_text(encoding="utf-8")
        ios_inject_py = (REPO_ROOT / "tools/mobile/ios_inject_data.py").read_text(encoding="utf-8")
        for flag in (
            "STRIP_INSTALLED_PRODUCT=YES",
            "STRIP_STYLE=non-global",
            "DEPLOYMENT_POSTPROCESSING=YES",
            "COPY_PHASE_STRIP=YES",
            "DEBUG_INFORMATION_FORMAT=dwarf",
            "$(PROJECT_DIR)/native/liblwsmf_ios_picker.a",
            "UniformTypeIdentifiers",
            '"nm", "-gU"',
            '"dyld_info", "-exports"',
            "--delta",
        ):
            self.assertIn(flag, ios_script)
        self.assertIn("--extra-root", ios_inject_py)
        self.assertNotIn("shutil.rmtree(ios_native_dir", ios_script)
        self.assertIn("shutil.rmtree(stage_dir, ignore_errors=True)", ios_script)
        self.assertIn("shutil.rmtree(derived_data, ignore_errors=True)", ios_script)

        iss_tmpl = (REPO_ROOT / "tools/installer/lwsmf.iss.tmpl").read_text(encoding="utf-8")
        self.assertIn("Compression=lzma2/ultra64", iss_tmpl)
        self.assertIn("SolidCompression=yes", iss_tmpl)
        self.assertIn("LZMADictionarySize=65536", iss_tmpl)
        self.assertIn("media.pak", iss_tmpl)
        self.assertIn("nocompression", iss_tmpl)
        self.assertIn("SetupIconFile=@SETUP_ICON@", iss_tmpl)
        self.assertIn("WizardImageFile=@SETUP_FINISH@", iss_tmpl)
        self.assertIn('Source: "@SETUP_WELCOME@"', iss_tmpl)
        self.assertIn("PngImage.LoadFromFile", iss_tmpl)
        self.assertIn("WelcomePosterWidth = @WELCOME_POSTER_WIDTH@", iss_tmpl)
        self.assertIn("WelcomePosterHeight = @WELCOME_POSTER_HEIGHT@", iss_tmpl)
        self.assertIn("FinishPosterWidth = @FINISH_POSTER_WIDTH@", iss_tmpl)
        self.assertIn("FinishPosterHeight = @FINISH_POSTER_HEIGHT@", iss_tmpl)
        self.assertIn("WizardSmallImageFile=@SETUP_SMALL@", iss_tmpl)
        self.assertIn("WizardImageStretch=yes", iss_tmpl)
        self.assertIn("WizardImageBackColor=clWhite", iss_tmpl)
        self.assertNotIn("WizardKeepAspectRatio=yes", iss_tmpl)
        self.assertIn("WelcomeBanner.Width := BannerWidth", iss_tmpl)
        self.assertIn("LayoutWelcomePage", iss_tmpl)
        self.assertIn("TextAreaHeight := ScaleY(64)", iss_tmpl)
        self.assertIn("WelcomeTitle.Font.Style := [fsBold]", iss_tmpl)
        self.assertIn("LayoutFinishPage", iss_tmpl)
        self.assertIn("PosterHeight := (PosterWidth * FinishPosterHeight) div FinishPosterWidth", iss_tmpl)
        self.assertNotIn("PosterWidth := PosterHeight div 2", iss_tmpl)
        finish_layout = iss_tmpl.split("procedure LayoutFinishPage();", 1)[1].split(
            "procedure InitializeWizard();", 1
        )[0]
        self.assertIn("WizardBitmapImage2.Left", finish_layout)
        self.assertIn("WizardBitmapImage2.Top", finish_layout)
        self.assertIn("WizardBitmapImage2.Width", finish_layout)
        self.assertIn("WizardBitmapImage2.Height", finish_layout)
        self.assertNotIn("WizardBitmapImage.Left", finish_layout)
        self.assertIn("WizardForm.WizardBitmapImage2.Anchors := []", iss_tmpl)
        self.assertIn("WizardForm.WizardBitmapImage2.Visible := True", iss_tmpl)
        self.assertNotIn("WizardBackImageFile", iss_tmpl)
        self.assertIn("WizardStyle=modern", iss_tmpl)
        self.assertIn("WizardSizePercent=100,115", iss_tmpl)
        self.assertIn("DisableWelcomePage=no", iss_tmpl)
        self.assertIn("DisableReadyPage=yes", iss_tmpl)
        self.assertIn("DisableDirPage=no", iss_tmpl)
        self.assertIn("ShowLanguageDialog=no", iss_tmpl)
        self.assertIn("AppendDefaultDirName=yes", iss_tmpl)
        self.assertIn("DesktopIconCheck := TNewCheckBox.Create", iss_tmpl)
        self.assertIn("Check: ShouldCreateDesktopIcon", iss_tmpl)
        self.assertNotIn("[Tasks]", iss_tmpl)
        self.assertIn("AppPublisher=Inusuku", iss_tmpl)
        self.assertIn("Inusuku. All rights reserved.", iss_tmpl)
        self.assertIn("DefaultDirName={autopf}\\@APP_NAME@", iss_tmpl)
        self.assertNotIn("LWSMF Remake", iss_tmpl)
        self.assertNotIn('Name: "english"', iss_tmpl)
        self.assertIn("@EXTRA_LANGUAGES@", iss_tmpl)

        packaging = (REPO_ROOT / "tools/release/win_packager.py").read_text(encoding="utf-8")
        common_py = (REPO_ROOT / "tools/release/common.py").read_text(encoding="utf-8")
        self.assertIn("normalize_ntfs_integrity", common_py)
        self.assertIn('"/setintegritylevel", "M"', common_py)
        self.assertIn('env["MSYS2_ARG_CONV_EXCL"] = "*"', common_py)
        self.assertIn("for _ in range(3):", common_py)
        self.assertIn("ChineseSimplified.isl not found", packaging)
        self.assertIn("setup_small.png", packaging)
        self.assertIn("setup_welcome.png", packaging)
        self.assertIn("setup_finish.png", packaging)
        self.assertIn("@SETUP_FINISH@", packaging)
        self.assertIn("@WELCOME_POSTER_WIDTH@", packaging)
        self.assertIn("@WELCOME_POSTER_HEIGHT@", packaging)
        self.assertIn("@FINISH_POSTER_WIDTH@", packaging)
        self.assertIn('"60"', packaging)
        self.assertIn("package_release_import.log", packaging)
        self.assertIn("@SETUP_SMALL@", packaging)
        integrity_tool = (REPO_ROOT / "tools/fix_integrity_level.ps1").read_text(encoding="utf-8")
        self.assertIn("/setintegritylevel M", integrity_tool)
        self.assertIn("for ($attempt = 1; $attempt -le 3; $attempt++)", integrity_tool)

        self.assertEqual(release_audit.repo_scan(REPO_ROOT), [])

    def test_custom_template_builder_and_profile(self) -> None:
        import importlib.util
        import zipfile

        builder_path = REPO_ROOT / "tools/templates/build_custom_template.py"
        spec = importlib.util.spec_from_file_location("build_custom_template", builder_path)
        assert spec is not None and spec.loader is not None
        builder = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(builder)

        win_args = builder.build_scons_args("windows", 8)
        self.assertIn("-j8", win_args)
        self.assertIn("target=template_release", win_args)
        self.assertIn("module_mono_enabled=yes", win_args)
        self.assertIn("d3d12=no", win_args)
        self.assertIn("sdl=no", win_args)

        and_args = builder.build_scons_args("android", 4)
        self.assertIn("platform=android", and_args)
        self.assertIn("arch=arm64", and_args)
        self.assertIn("lto=thin", and_args)
        self.assertIn("swappy=no", and_args)
        self.assertIn("generate_apk=yes", and_args)

        ios_args = builder.build_scons_args("ios", 4)
        self.assertIn("platform=ios", ios_args)
        self.assertIn("arch=arm64", ios_args)
        self.assertIn("metal=no", ios_args)

        with self.assertRaises(ValueError):
            builder.build_scons_args("linux", 2)

        profile_ns: dict[str, object] = {}
        profile_src = (REPO_ROOT / "tools/templates/custom_2d_mono.py").read_text(encoding="utf-8")
        exec(compile(profile_src, "custom_2d_mono.py", "exec"), profile_ns)
        self.assertEqual(profile_ns.get("target"), "template_release")
        self.assertEqual(profile_ns.get("module_mono_enabled"), "yes")
        self.assertEqual(profile_ns.get("vulkan"), "no")
        self.assertEqual(profile_ns.get("accesskit"), "no")
        for forbidden in ("disable_3d", "disable_physics_3d", "disable_navigation_3d"):
            self.assertNotIn(forbidden, profile_ns)

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            bin_dir = root / "bin"
            bin_dir.mkdir()
            (bin_dir / "godot.windows.template_release.x86_64.console.exe").write_bytes(b"console")
            win_bin = bin_dir / "godot.windows.template_release.x86_64.exe"
            win_bin.write_bytes(b"win")
            self.assertEqual(builder.find_built_binary(bin_dir, "windows"), win_bin)

            and_bin = bin_dir / "android_release.apk"
            and_bin.write_bytes(b"apk")
            self.assertEqual(builder.find_built_binary(bin_dir, "android"), and_bin)

            and_mono_bin = bin_dir / "android_monoRelease.apk"
            and_mono_bin.write_bytes(b"mono-apk")
            self.assertEqual(builder.find_built_binary(bin_dir, "android"), and_mono_bin)
            and_bin.unlink()
            self.assertEqual(builder.find_built_binary(bin_dir, "android"), and_mono_bin)

            ios_bin = bin_dir / "libgodot.ios.template_release.arm64.a"
            ios_bin.write_bytes(b"NEW_ARM64_ARCHIVE")
            self.assertEqual(builder.find_built_binary(bin_dir, "ios"), ios_bin)

            base_zip = root / "base_ios.zip"
            with zipfile.ZipFile(base_zip, "w") as zf:
                zf.writestr("ios_xcode/libgodot.ios.release.arm64.a", b"OLD_RELEASE")
                zf.writestr("ios_xcode/libgodot.ios.debug.arm64.a", b"KEEP_DEBUG")
                zf.writestr("ios_xcode/libgodot.ios.release.arm64-simulator.a", b"KEEP_SIM")
                zf.writestr("ios_xcode/libgodot_camera.ios.release.arm64.a", b"KEEP_CAMERA")
                zf.writestr("ios_xcode/libgodot.visionos.release.arm64.a", b"KEEP_VISION")
                zf.writestr("ios_xcode/Info.plist", b"KEEP_PLIST")

            out_zip = root / "out" / "ios.zip"
            replaced = builder.inject_ios_static_lib(base_zip, ios_bin, out_zip)
            self.assertEqual(replaced, 1)
            with zipfile.ZipFile(out_zip, "r") as zf:
                self.assertEqual(zf.read("ios_xcode/libgodot.ios.release.arm64.a"), b"NEW_ARM64_ARCHIVE")
                self.assertEqual(zf.read("ios_xcode/libgodot.ios.debug.arm64.a"), b"KEEP_DEBUG")
                self.assertEqual(zf.read("ios_xcode/libgodot.ios.release.arm64-simulator.a"), b"KEEP_SIM")
                self.assertEqual(zf.read("ios_xcode/libgodot_camera.ios.release.arm64.a"), b"KEEP_CAMERA")
                self.assertEqual(zf.read("ios_xcode/libgodot.visionos.release.arm64.a"), b"KEEP_VISION")
                self.assertEqual(zf.read("ios_xcode/Info.plist"), b"KEEP_PLIST")

            bad_zip = root / "bad_ios.zip"
            with zipfile.ZipFile(bad_zip, "w") as zf:
                zf.writestr("ios_xcode/Info.plist", b"ONLY_PLIST")
            with self.assertRaises(RuntimeError):
                builder.inject_ios_static_lib(bad_zip, ios_bin, root / "out" / "bad.zip")

            camera_only_zip = root / "camera_only_ios.zip"
            with zipfile.ZipFile(camera_only_zip, "w") as zf:
                zf.writestr("ios_xcode/libgodot_camera.ios.release.arm64.a", b"CAMERA")
            with self.assertRaises(RuntimeError):
                builder.inject_ios_static_lib(camera_only_zip, ios_bin, root / "out" / "camera_only.zip")

            self.assertEqual(
                builder.main([
                    "--platform", "windows",
                    "--godot-src", str(root / "src"),
                    "--out", str(root / "dist"),
                    "--dry-run",
                ]),
                0,
            )

        wf_text = (REPO_ROOT / ".github/workflows/custom-templates.yml").read_text(encoding="utf-8")
        for needle in (
            "build-windows:",
            "build-android:",
            "build-ios:",
            "tools/templates/build_custom_template.py",
            "lib/arm64-v8a/libgodot_android.so",
            "IOS_TEMPLATE_VERIFY_OK",
        ):
            self.assertIn(needle, wf_text)
        self.assertNotIn("godot-src/bin", wf_text)

        common_py = (REPO_ROOT / "tools/release/common.py").read_text(encoding="utf-8")
        self.assertIn('"--format", "sln"', common_py)
        for script_rel in ("tools/release/win_packager.py", "tools/release/ios_packager.py"):
            script_text = (REPO_ROOT / script_rel).read_text(encoding="utf-8")
            self.assertIn("--template", script_text)
            self.assertIn("custom_template/release", script_text)
            self.assertIn("temp_solution", script_text)

        ios_script = (REPO_ROOT / "tools/release/ios_packager.py").read_text(encoding="utf-8")
        for bundle_suffix in (".xcframework", ".framework", ".xcodeproj", ".xcassets"):
            self.assertIn(bundle_suffix, ios_script)
        self.assertIn("plutil", ios_script)

        rel_script = (REPO_ROOT / "tools/release/win_packager.py").read_text(encoding="utf-8")
        iss_tmpl = (REPO_ROOT / "tools/installer/lwsmf.iss.tmpl").read_text(encoding="utf-8")
        self.assertIn("--version", rel_script)
        self.assertIn("ChineseSimplified.isl", rel_script)
        self.assertIn("@EXTRA_LANGUAGES@", iss_tmpl)

    def test_font_enforcement_android_and_ios(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            gd, wa = _make_fake_payload(t / "src", include_font=False)
            dest = t / "staged"
            ipa_in = t / "engine.ipa"
            _build_synthetic_ipa(ipa_in)

            with self.assertRaises(SystemExit):
                android_data.main(["plan", "--game-data", str(gd), "--work-all", str(wa)])
            with self.assertRaises(SystemExit):
                android_data.main(
                    ["stage", "--game-data", str(gd), "--work-all", str(wa), "--dest", str(dest), "--allow-temp"]
                )
            with self.assertRaises(SystemExit):
                ios_inject_data.main(
                    [str(ipa_in), "--game-data", str(gd), "--work-all", str(wa), "--out", str(t / "fail.ipa")]
                )

            # --allow-missing-font succeeds on stage/verify-apk/ios_inject_data, while strict verify-apk fails.
            self.assertEqual(
                android_data.main(
                    [
                        "stage",
                        "--game-data",
                        str(gd),
                        "--work-all",
                        str(wa),
                        "--dest",
                        str(dest),
                        "--allow-temp",
                        "--allow-missing-font",
                    ]
                ),
                0,
            )
            apk = t / "nofont.apk"
            _build_valid_apk(apk, dest)
            self.assertEqual(android_data.main(["verify-apk", str(apk)]), 1)
            self.assertEqual(android_data.main(["verify-apk", str(apk), "--allow-missing-font"]), 0)
            self.assertEqual(
                ios_inject_data.main(
                    [
                        str(ipa_in),
                        "--game-data",
                        str(gd),
                        "--work-all",
                        str(wa),
                        "--out",
                        str(t / "allow.ipa"),
                        "--allow-missing-font",
                    ]
                ),
                0,
            )

            # Passing --font satisfies Android stage + verify-apk without media.pak containing Lolita.ttf.
            font = t / "Lolita.ttf"
            font.write_bytes(b"TTF_FONT")
            dest_font = t / "staged_font"
            self.assertEqual(
                android_data.main(
                    [
                        "stage",
                        "--game-data",
                        str(gd),
                        "--work-all",
                        str(wa),
                        "--dest",
                        str(dest_font),
                        "--font",
                        str(font),
                        "--allow-temp",
                    ]
                ),
                0,
            )
            self.assertTrue((dest_font / "work/all/Lolita.ttf.blob").is_file())
            apk_font = t / "with_font.apk"
            _build_valid_apk(apk_font, dest_font)
            self.assertEqual(android_data.main(["verify-apk", str(apk_font)]), 0)

            # Case-insensitive Data/LOLITA.TTF inside media.pak satisfies both Android and iOS.
            pak_data_font = t / "data_font.pak"
            pack_media.write_pak([("Data/LOLITA.TTF", b"TTF_PAK")], pak_data_font)
            dest_pak = t / "staged_pak_font"
            self.assertEqual(
                android_data.main(
                    [
                        "stage",
                        "--game-data",
                        str(gd),
                        "--work-all",
                        str(wa),
                        "--media-pak",
                        str(pak_data_font),
                        "--dest",
                        str(dest_pak),
                        "--allow-temp",
                    ]
                ),
                0,
            )
            apk_pak = t / "pak_font.apk"
            _build_valid_apk(apk_pak, dest_pak)
            self.assertEqual(android_data.main(["verify-apk", str(apk_pak)]), 0)
            self.assertEqual(
                ios_inject_data.main(
                    [
                        str(ipa_in),
                        "--game-data",
                        str(gd),
                        "--work-all",
                        str(wa),
                        "--media-pak",
                        str(pak_data_font),
                        "--out",
                        str(t / "pak_font.ipa"),
                    ]
                ),
                0,
            )

    def test_audit_cross_platform_assets(self) -> None:
        import io as _io
        from PIL import Image

        def png_bytes(w: int, h: int) -> bytes:
            buf = _io.BytesIO()
            Image.new("RGBA", (w, h), (10, 20, 30, 255)).save(buf, format="PNG")
            return buf.getvalue()

        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            gd = t / "game_data"
            wa = t / "work/all"
            (wa / "SystemFile").mkdir(parents=True)
            (wa / "Picture").mkdir(parents=True)
            gd.mkdir(parents=True)

            charicon_bytes = png_bytes(16, 16)
            face_bytes = png_bytes(32, 16)
            (wa / "SystemFile/charicon.png").write_bytes(charicon_bytes)
            (wa / "Picture/face01.png").write_bytes(face_bytes)
            (wa / "Lolita.ttf").write_bytes(b"TTF")

            (gd / "programs.json").write_text(
                json.dumps({"common_events": [{"slots": [{"op": 140, "strings": ["Picture/face01.png"]}]}]}),
                encoding="utf-8",
            )
            (gd / "database.json").write_text(
                json.dumps({"cdata": {"types": [{"rows": [{"strings": ["SystemFile/charicon.png"]}]}]}}),
                encoding="utf-8",
            )

            pak = wa / "media.pak"
            pack_media.write_pak(
                [
                    ("SystemFile/charicon.png", charicon_bytes),
                    ("Picture/face01.png", face_bytes),
                    ("Lolita.ttf", b"TTF"),
                ],
                pak,
            )

            json_out = t / "report.json"
            rc = audit_cross_platform_assets.main(
                [
                    "--game-data",
                    str(gd),
                    "--work-all",
                    str(wa),
                    "--media-pak",
                    str(pak),
                    "--json-out",
                    str(json_out),
                ]
            )
            self.assertEqual(rc, 0)
            rep = json.loads(json_out.read_text(encoding="utf-8"))
            self.assertTrue(rep["ok"])

            # Referenced existing loose SystemFile/charicon.png missing from media.pak fails even with --allow-missing-references.
            pack_media.write_pak([("Picture/face01.png", face_bytes), ("Lolita.ttf", b"TTF")], pak)
            self.assertEqual(
                audit_cross_platform_assets.main(
                    [
                        "--game-data",
                        str(gd),
                        "--work-all",
                        str(wa),
                        "--media-pak",
                        str(pak),
                        "--allow-missing-references",
                    ]
                ),
                1,
            )

            # Basename determinism mismatch (loose Picture/dup.png vs pak SystemGraphic/dup.png) fails.
            (wa / "Picture/dup.png").write_bytes(charicon_bytes)
            pack_media.write_pak(
                [
                    ("SystemFile/charicon.png", charicon_bytes),
                    ("Picture/face01.png", face_bytes),
                    ("SystemGraphic/dup.png", charicon_bytes),
                    ("Lolita.ttf", b"TTF"),
                ],
                pak,
            )
            self.assertEqual(
                audit_cross_platform_assets.main(
                    ["--game-data", str(gd), "--work-all", str(wa), "--media-pak", str(pak)]
                ),
                1,
            )

            # --pruned validates pruned lossless/delta media.pak omitting MapChip/ and unreferenced dead files.
            (wa / "MapChip").mkdir(parents=True, exist_ok=True)
            (wa / "MapChip/tiles.png").write_bytes(charicon_bytes)
            (wa / "Picture/dead_unused.png").write_bytes(charicon_bytes)
            (wa / "Picture/dup.png").unlink()
            (gd / "programs.json").write_text(
                json.dumps(
                    {
                        "common_events": [
                            {"slots": [{"op": 140, "strings": ["Picture/face01.png", "MapChip/tiles.png"]}]}
                        ]
                    }
                ),
                encoding="utf-8",
            )
            pack_media.write_pak(
                [
                    ("SystemFile/charicon.png", charicon_bytes),
                    ("Picture/face01.png", face_bytes),
                    ("Lolita.ttf", b"TTF"),
                ],
                pak,
            )
            self.assertEqual(
                audit_cross_platform_assets.main(
                    ["--game-data", str(gd), "--work-all", str(wa), "--media-pak", str(pak)]
                ),
                1,
            )
            self.assertEqual(
                audit_cross_platform_assets.main(
                    ["--game-data", str(gd), "--work-all", str(wa), "--media-pak", str(pak), "--pruned"]
                ),
                0,
            )

    def test_ios_inject_streams_without_full_read_bytes(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            gd, wa = _make_fake_payload(t / "src")
            # Build a multi-MB media.pak (> 2x STREAM_CHUNK_BYTES) to exercise multi-chunk streaming.
            big_pak = t / "big_media.pak"
            pack_media.write_pak(
                [
                    ("Lolita.ttf", b"TTF_STUB"),
                    ("Picture/large.bin", b"\x5a" * (2 * 1024 * 1024 + 137)),
                ],
                big_pak,
            )
            ipa_in = t / "engine.ipa"
            ipa_out = t / "streamed.ipa"
            _build_synthetic_ipa(ipa_in)

            orig_read_bytes = Path.read_bytes

            def guarded_read_bytes(self_path: Path) -> bytes:
                if self_path.resolve() in (big_pak.resolve(), ipa_out.resolve()):
                    raise AssertionError(f"streaming violated: full read_bytes() called on {self_path.name}")
                return orig_read_bytes(self_path)

            with mock.patch.object(Path, "read_bytes", guarded_read_bytes):
                ios_inject_data.inject(
                    ipa=ipa_in,
                    game_data_dir=gd,
                    work_all_dir=wa,
                    output=ipa_out,
                    media_pak_override=big_pak,
                    font=None,
                    force=True,
                )

            self.assertTrue(ipa_out.is_file())
            with zipfile.ZipFile(ipa_out, "r") as zf:
                info = zf.getinfo("Payload/Lwsmf.app/work/all/media.pak")
                self.assertEqual(info.compress_type, zipfile.ZIP_STORED)
                self.assertEqual(info.file_size, big_pak.stat().st_size)
                self.assertIsNone(zf.testzip())

            # Verify chunked sha256_file matches stdlib hashlib.
            import hashlib as _hashlib

            expected_sha = _hashlib.sha256(orig_read_bytes(ipa_out)).hexdigest()
            self.assertEqual(ios_inject_data.sha256_file(ipa_out), expected_sha)

    def test_boot_splash_and_packaging_configs(self) -> None:
        proj_text = (REPO_ROOT / "godot/project.godot").read_text(encoding="utf-8")
        for line in (
            "boot_splash/bg_color=Color(0, 0, 0, 1)",
            'boot_splash/image="res://assets/boot/splash_static.png"',
            "boot_splash/fullsize=false",
            "boot_splash/stretch_mode=1",
            "boot_splash/use_filter=true",
            "boot_splash/show_image=true",
            "boot_splash/minimum_display_time=0",
        ):
            self.assertIn(line, proj_text)

        presets = env_check.parse_export_presets(REPO_ROOT / "godot/export_presets.cfg")
        self.assertEqual(presets["Android"]["launcher_icons/main_192x192"], "res://assets/boot/generated/android_icon_192.png")
        self.assertEqual(
            presets["Android"]["launcher_icons/adaptive_foreground_432x432"],
            "res://assets/boot/generated/android_adaptive_fg_432.png",
        )
        self.assertEqual(
            presets["Android"]["launcher_icons/adaptive_background_432x432"],
            "res://assets/boot/generated/android_adaptive_bg_432.png",
        )
        self.assertEqual(presets["Android"]["package/name"], "妹相随")
        self.assertEqual(presets["Windows Desktop"]["application/icon"], "res://assets/boot/generated/icon_pc.ico")
        self.assertEqual(presets["Windows Desktop"]["application/company_name"], "Inusuku")
        self.assertEqual(presets["Windows Desktop"]["application/product_name"], "妹相随～黑白世界的缤纷冒险～")
        self.assertEqual(presets["Windows Desktop"]["application/file_description"], "妹相随～黑白世界的缤纷冒险～")
        self.assertIn("Inusuku", presets["Windows Desktop"]["application/copyright"])
        self.assertIn("assets/boot/generated/*.bin", presets["Windows Desktop"]["include_filter"])
        self.assertIn("assets/boot/generated/icon_pc_taskbar.png", presets["Windows Desktop"]["include_filter"])
        self.assertNotIn("assets/boot/generated/*.png", presets["Windows Desktop"]["exclude_filter"])
        for platform_name in ("Windows Desktop", "Android", "iOS"):
            self.assertIn("core_cs.Tests/*", presets[platform_name]["exclude_filter"])
            self.assertIn("NuGet/*", presets[platform_name]["exclude_filter"])
        self.assertIn("addons/*", presets["Android"]["exclude_filter"])
        self.assertEqual(presets["iOS"]["icons/icon_1024x1024"], "res://assets/boot/generated/ios_icon_1024.png")
        self.assertNotIn("CFBundleDisplayName", presets["iOS"]["application/additional_plist_content"])
        self.assertNotIn("CFBundleName", presets["iOS"]["application/additional_plist_content"])
        self.assertIn(
            "<key>CADisableMinimumFrameDurationOnPhone</key><true/>",
            presets["iOS"]["application/additional_plist_content"],
        )
        self.assertEqual(presets["Android"]["gradle_build/use_gradle_build"], "false")
        self.assertEqual(presets["iOS"]["entitlements/increased_memory_limit"], "false")
        self.assertEqual(presets["iOS"]["storyboard/use_launch_screen_storyboard"], "true")
        self.assertEqual(presets["iOS"]["storyboard/image_scale_mode"], "1")
        self.assertEqual(presets["iOS"]["storyboard/custom_image@2x"], "res://assets/boot/splash_static.png")
        self.assertEqual(presets["iOS"]["storyboard/custom_image@3x"], "res://assets/boot/splash_static.png")
        self.assertEqual(presets["iOS"]["storyboard/use_custom_bg_color"], "true")
        self.assertEqual(presets["iOS"]["storyboard/custom_bg_color"], "Color(0, 0, 0, 1)")

        ios_script = (REPO_ROOT / "tools/release/ios_packager.py").read_text(encoding="utf-8")
        self.assertIn("SplashImage.imageset", ios_script)
        self.assertIn("LWSMF-{args.version}-ios-arm64.ipa", ios_script)
        self.assertIn("--allow-placeholder", ios_script)
        self.assertIn("CFBundleDisplayName", ios_script)
        self.assertIn("CFBundleName", ios_script)
        self.assertIn("refusing --out-dir outside dist/ios or work/out", ios_script)
        self.assertIn("--delta", ios_script)
        self.assertNotIn("--slim", ios_script)

        rel_script = (REPO_ROOT / "tools/release/win_packager.py").read_text(encoding="utf-8")
        self.assertIn("pck.is_file()", rel_script)
        self.assertIn('pkg_name = f"LWSMF-{args.version}-windows-x64"', rel_script)
        self.assertIn("sync_release_icons.py", rel_script)
        self.assertIn("--lossless", rel_script)
        self.assertIn("--delta", rel_script)
        self.assertNotIn("--slim", rel_script)
        self.assertIn("building true-lossless media.pak", rel_script)
        self.assertIn("--extra-root", rel_script)
        self.assertIn("work/out/inno/ChineseSimplified.isl", rel_script)
        self.assertIn("icon_pc_taskbar.png", rel_script)
        self.assertIn("backup_files((preset_file, project_file))", rel_script)
        self.assertIn("res://assets/boot/generated/icon_pc_taskbar.png", rel_script)
        self.assertIn(".sha256", rel_script)
        self.assertNotIn("SHA256SUMS.txt", rel_script)

        android_script = (REPO_ROOT / "tools/release/android_packager.py").read_text(encoding="utf-8")
        common_py = (REPO_ROOT / "tools/release/common.py").read_text(encoding="utf-8")
        self.assertIn("LWSMF-{args.version}-android-arm64.apk", android_script)
        self.assertIn("--delta", android_script)
        self.assertNotIn("--slim", android_script)
        self.assertIn('APP_LABEL_DEFAULT = "妹相随"', common_py)
        self.assertIn('"--format", "sln"', common_py)
        self.assertIn('"new", "sln"', common_py)
        self.assertIn("temp_solution", android_script)
        self.assertIn("ANDROID_DOTNET", android_script)
        self.assertIn("make_dotnet_env", android_script)
        self.assertIn("ANDROID_DOTNET_ROOT", android_script)
        self.assertIn("version/code={version_code}", android_script)
        self.assertIn('"ExportRelease"', android_script)
        self.assertIn('"--export-release"', android_script)
        self.assertNotIn("--export-debug", android_script)
        self.assertNotIn('build_mode == "debug"', android_script)

        game_root = (REPO_ROOT / "godot/presentation_gd/GameRoot.gd").read_text(encoding="utf-8")
        self.assertIn("icon_pc_dockbar.bin", game_root)
        self.assertIn("icon_pc_corner.bin", game_root)
        self.assertNotIn("icon_pc_dockbar.ico", game_root)
        self.assertNotIn("icon_pc_corner.ico", game_root)
        window_icons = (REPO_ROOT / "godot/presentation/WindowIcons.cs").read_text(encoding="utf-8")
        self.assertIn("IconSmall2", window_icons)
        self.assertIn("WmSetIcon, new IntPtr(IconSmall2)", window_icons)
        self.assertIn("_taskbarIcon", window_icons)
        self.assertIn("CreateIcon(dockbarIco, smallWidth, smallHeight)", window_icons)
        self.assertIn("SetClassLongPtr", window_icons)
        self.assertIn("GclpHiconSm", window_icons)
        self.assertIn("GetAncestor(hwnd, GaRoot)", window_icons)
        self.assertIn("_refresh_windows_window_icons.call_deferred", game_root)

    def test_sync_release_icons_and_installer_artwork(self) -> None:
        from PIL import Image

        def _png_size(path: Path) -> tuple[int, int]:
            with Image.open(path) as img:
                return img.size

        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            source = t / "publish"
            source.mkdir()
            mobile = Image.new("RGB", (64, 64), (24, 26, 32))
            mobile.save(source / "icon_mobile.jpg", format="JPEG")
            for name in ("icon_pc.png", "icon_pc_dock.png", "icon_pc_corner.png"):
                img = Image.new("RGBA", (512, 512), (0, 0, 0, 0))
                img.paste((220, 224, 232, 255), (96, 96, 416, 416))
                img.save(source / name, format="PNG")
            Image.new("RGB", (1536, 864), (80, 120, 180)).save(source / "setup_welcome.png", format="PNG")
            Image.new("RGBA", (904, 1174), (80, 120, 180, 255)).save(source / "setup_finish.png", format="PNG")

            out = t / "out"
            stage = t / "stage"
            rc = sync_release_icons.main(
                [
                    "--source-dir",
                    str(source),
                    "--out-dir",
                    str(out),
                    "--stage-res",
                    str(stage),
                ]
            )
            self.assertEqual(rc, 0)
            self.assertEqual(_png_size(out / "res/android_icon_192.png"), (192, 192))
            self.assertEqual(_png_size(out / "res/android_adaptive_fg_432.png"), (432, 432))
            self.assertEqual(_png_size(out / "res/android_adaptive_bg_432.png"), (432, 432))
            self.assertEqual(_png_size(out / "res/ios_icon_1024.png"), (1024, 1024))
            self.assertEqual(_png_size(out / "res/icon_pc_taskbar.png"), (256, 256))
            with Image.open(out / "res/android_adaptive_fg_432.png") as fg:
                bbox = fg.getchannel("A").getbbox()
                self.assertLessEqual(bbox[0], 72)
                self.assertLessEqual(bbox[1], 72)
                self.assertGreaterEqual(bbox[2], 360)
                self.assertGreaterEqual(bbox[3], 360)
            with Image.open(out / "res/android_adaptive_bg_432.png") as bg:
                self.assertGreaterEqual(min(bg.convert("RGB").getpixel((0, 0))), 220)
            self.assertEqual(_png_size(out / "installer/setup_welcome.png"), (1536, 864))
            with Image.open(out / "installer/setup_finish.png") as finish_poster:
                self.assertEqual(finish_poster.size, (904, 1174))
            self.assertEqual(_png_size(out / "installer/setup_small.png"), (55, 55))
            self.assertEqual(
                (out / "installer/setup_welcome.png").read_bytes(),
                (source / "setup_welcome.png").read_bytes(),
            )
            self.assertEqual(
                (out / "installer/setup_finish.png").read_bytes(),
                (source / "setup_finish.png").read_bytes(),
            )
            self.assertFalse((out / "installer/setup_poster.png").exists())
            self.assertFalse((out / "installer/setup_promo.png").exists())
            with Image.open(out / "installer/setup_small.png") as small:
                self.assertEqual(small.convert("RGBA").getpixel((0, 0)), (255, 255, 255, 255))
            for name in ("icon_pc.ico", "icon_pc_dockbar.ico", "icon_pc_corner.ico"):
                with Image.open(out / "res" / name) as ico:
                    self.assertIn((16, 16), ico.info["sizes"])
                    self.assertIn((256, 256), ico.info["sizes"])
            self.assertEqual(
                (stage / "icon_pc_dockbar.ico").read_bytes(),
                (out / "res/icon_pc_dockbar.ico").read_bytes(),
            )
            self.assertEqual(
                (stage / "icon_pc_taskbar.png").read_bytes(),
                (out / "res/icon_pc_taskbar.png").read_bytes(),
            )
            for name in ("icon_pc_dockbar.bin", "icon_pc_corner.bin"):
                self.assertEqual(
                    (stage / name).read_bytes(),
                    (out / "res" / name).read_bytes(),
                )
                self.assertEqual(
                    (out / "res" / name).read_bytes(),
                    (out / "res" / name.replace(".bin", ".ico")).read_bytes(),
                )
            manifest = json.loads((out / "manifest.json").read_text(encoding="utf-8"))
            self.assertFalse(manifest["placeholder"])
            self.assertEqual(manifest["installer"]["finish_width"], 904)
            self.assertEqual(manifest["installer"]["finish_height"], 1174)

            placeholder_out = t / "placeholder"
            rc2 = sync_release_icons.main(
                [
                    "--source-dir",
                    str(t / "missing"),
                    "--out-dir",
                    str(placeholder_out),
                    "--allow-placeholder",
                ]
            )
            self.assertEqual(rc2, 0)
            manifest2 = json.loads((placeholder_out / "manifest.json").read_text(encoding="utf-8"))
            self.assertTrue(manifest2["placeholder"])

    def test_pack_media_lossless_mode_preserves_pixels(self) -> None:
        from io import BytesIO
        from PIL import Image

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp) / "assets"
            (root / "Picture").mkdir(parents=True)
            (root / "MapChip").mkdir(parents=True)
            extra = Path(tmp) / "extra"
            (extra / "SystemFile").mkdir(parents=True)
            (extra / "Picture").mkdir(parents=True)

            source = Image.new("RGBA", (512, 512), (7, 11, 13, 0))
            for y in range(512):
                for x in range(512):
                    if (x - 256) ** 2 + (y - 256) ** 2 < 220**2:
                        source.putpixel((x, y), ((x * 3) % 256, (y * 5) % 256, (x + y) % 256, 255))
            source.save(root / "Picture/hero.png", format="PNG")

            jpg_bytes = BytesIO()
            Image.new("RGB", (64, 64), (80, 120, 180)).save(jpg_bytes, format="JPEG", quality=90)
            (root / "Picture/background.jpg").write_bytes(jpg_bytes.getvalue())
            Image.new("RGB", (32, 32), (20, 30, 40)).save(root / "MapChip/unused.png", format="PNG")
            Image.new("RGB", (16, 16), (40, 50, 60)).save(extra / "SystemFile/extra.png", format="PNG")
            Image.new("RGB", (16, 16), (250, 10, 20)).save(extra / "Picture/hero.png", format="PNG")

            pak = Path(tmp) / "media-lossless.pak"
            rc = pack_media.main(
                [
                    "--root",
                    str(root),
                    "--extra-root",
                    str(extra),
                    "--out",
                    str(pak),
                    "--lossless",
                    "--jobs",
                    "1",
                ]
            )
            self.assertEqual(rc, 0)

            entries = dict(pack_media.read_pak_entries(pak))
            self.assertNotIn("MapChip/unused.png", entries)
            self.assertEqual(entries["Picture/background.jpg"], jpg_bytes.getvalue())
            self.assertEqual(entries["Picture/hero.png"][:4], b"RIFF")
            self.assertEqual(entries["Picture/hero.png"][8:12], b"WEBP")
            self.assertIn("SystemFile/extra.png", entries)
            with Image.open(BytesIO(entries["Picture/hero.png"])) as decoded:
                self.assertEqual(decoded.convert("RGBA").tobytes(), source.tobytes())

    def test_verify_apk_rejects_leaked_test_assets(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            gd, wa = _make_fake_payload(t, include_font=True)
            staged = t / "staged"
            rc = android_data.main(
                ["stage", "--version", "0.1.0", "--game-data", str(gd), "--work-all", str(wa), "--dest", str(staged), "--allow-temp"]
            )
            self.assertEqual(rc, 0)
            apk = t / "leaked_tests.apk"
            _build_valid_apk(apk, staged)
            with zipfile.ZipFile(apk, "a") as zf:
                zf.writestr("assets/tests/smoke.tscn", "[gd_scene]\n")
            self.assertNotEqual(android_data.main(["verify-apk", str(apk)]), 0)

            test_assembly_apk = t / "leaked_test_assembly.apk"
            _build_valid_apk(test_assembly_apk, staged)
            with zipfile.ZipFile(test_assembly_apk, "a") as zf:
                zf.writestr("assets/core_cs.Tests/CoreCs.Tests.dll", b"MZ_STUB")
            self.assertNotEqual(android_data.main(["verify-apk", str(test_assembly_apk)]), 0)

            leaked_pck_apk = t / "leaked_pck.apk"
            _build_valid_apk(leaked_pck_apk, staged)
            with zipfile.ZipFile(leaked_pck_apk, "a") as zf:
                zf.writestr("assets/assets.sparsepck", b"GDPC\x02\x00\x00\x00res://core_cs.Tests/Foo.gd")
            self.assertNotEqual(android_data.main(["verify-apk", str(leaked_pck_apk)]), 0)

    def test_pack_media_prune_game_data_and_lossless_idempotent(self) -> None:
        from io import BytesIO
        from PIL import Image

        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            gd = t / "game_data"
            wa = t / "work/all"
            gd.mkdir(parents=True)
            (wa / "Picture").mkdir(parents=True)
            (wa / "EnemyGraphic").mkdir(parents=True)
            (wa / "SystemFile").mkdir(parents=True)
            (wa / "MapChip").mkdir(parents=True)

            live_img = Image.new("RGBA", (128, 128), (12, 34, 56, 255))
            live_img.save(wa / "Picture/live.png", format="PNG")
            Image.new("RGB", (64, 64), (99, 0, 0)).save(wa / "EnemyGraphic/dead.png", format="PNG")
            Image.new("RGB", (32, 32), (10, 20, 30)).save(wa / "SystemFile/ui.png", format="PNG")
            Image.new("RGB", (32, 32), (40, 50, 60)).save(wa / "MapChip/tile.png", format="PNG")

            (gd / "programs.json").write_text(
                json.dumps({"common_events": [{"slots": [{"op": 150, "strings": ["Picture/live.png"]}]}]}),
                encoding="utf-8",
            )
            (gd / "database.json").write_text(json.dumps({}), encoding="utf-8")
            (gd / "map_tiles.json").write_text(json.dumps({}), encoding="utf-8")
            (gd / "manifest.json").write_text(json.dumps({"assets": []}), encoding="utf-8")

            pak1 = t / "pruned.pak"
            rc1 = pack_media.main(
                [
                    "--root",
                    str(wa),
                    "--prune-game-data",
                    str(gd),
                    "--lossless",
                    "--out",
                    str(pak1),
                    "--jobs",
                    "1",
                ]
            )
            self.assertEqual(rc1, 0)
            entries1 = dict(pack_media.read_pak_entries(pak1))
            self.assertIn("Picture/live.png", entries1)
            self.assertIn("SystemFile/ui.png", entries1)
            self.assertNotIn("EnemyGraphic/dead.png", entries1)
            self.assertNotIn("MapChip/tile.png", entries1)
            with Image.open(BytesIO(entries1["Picture/live.png"])) as dec:
                self.assertEqual(dec.convert("RGBA").tobytes(), live_img.tobytes())

            # Repacking an already-lossless pak stays byte-identical on WebP entries.
            pak2 = t / "repacked.pak"
            rc2 = pack_media.main(["--from-pak", str(pak1), "--lossless", "--out", str(pak2), "--jobs", "1"])
            self.assertEqual(rc2, 0)
            self.assertEqual(dict(pack_media.read_pak_entries(pak2)), entries1)

    def test_pack_media_delta_exact_and_png_only_and_guardrails(self) -> None:
        from io import BytesIO
        import zlib
        import numpy as np
        from PIL import Image

        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            root = t / "assets"
            (root / "cg").mkdir(parents=True)
            (root / "BattleEffect").mkdir(parents=True)
            (root / "SystemFile").mkdir(parents=True)

            # 1. PNG pair where RGB differs under transparent Alpha=0 (exposes Pillow getbbox() bug).
            rng = np.random.default_rng(42)
            arr_base = rng.integers(0, 256, (256, 256, 4), dtype=np.uint8)
            arr_base[:32, :32, 3] = 0
            png_base = Image.fromarray(arr_base, mode="RGBA")
            arr_var = arr_base.copy()
            # Modify an opaque patch plus a transparent-alpha RGB-only pixel.
            arr_var[40:64, 40:64] = (220, 50, 90, 255)
            arr_var[10, 10] = (255, 0, 128, 0)
            png_var = Image.fromarray(arr_var, mode="RGBA")
            png_base.save(root / "cg/ev_01.png", format="PNG")
            png_var.save(root / "cg/ev_02.png", format="PNG")

            # 2. Cross-directory monochrome JPG trio (cg/ + DLC_data/) verifying JPG->VP8L,
            # Mode 2 sparse masked patch, and cross-directory bucketing.
            (root / "DLC_data").mkdir(parents=True)
            jpg_arr = np.full((288, 512, 3), 240, dtype=np.uint8)
            jpg_arr[128:, :] = 200
            for yy in range(0, 288, 12):
                jpg_arr[yy : yy + 2, :] = 32
            jpg_arr[64:144, 64:144] = rng.integers(30, 220, (80, 80, 1), dtype=np.uint8)
            jpg_base = Image.fromarray(jpg_arr, mode="RGB")
            jpg_buf1 = BytesIO()
            jpg_base.save(jpg_buf1, format="JPEG", quality=96, subsampling=0)
            jpg_base_bytes = jpg_buf1.getvalue()
            (root / "cg/bg_a.jpg").write_bytes(jpg_base_bytes)

            jpg_var_arr = jpg_arr.copy()
            jpg_var_arr[16:48, 16:48] = rng.integers(150, 250, (32, 32, 1), dtype=np.uint8)
            jpg_var_arr[224:256, 448:480] = rng.integers(20, 120, (32, 32, 1), dtype=np.uint8)
            jpg_var = Image.fromarray(jpg_var_arr, mode="RGB")
            jpg_buf2 = BytesIO()
            jpg_var.save(jpg_buf2, format="JPEG", quality=96, subsampling=0)
            jpg_var_bytes = jpg_buf2.getvalue()
            (root / "DLC_data/bg_b.jpg").write_bytes(jpg_var_bytes)

            # 3. Excluded prefixes (BattleEffect/, SystemFile/) and >2048px image guardrails.
            eff = Image.new("RGBA", (256, 256), (90, 90, 90, 255))
            eff.save(root / "BattleEffect/fx1.png", format="PNG")
            eff2 = eff.copy()
            eff2.putpixel((10, 10), (255, 0, 0, 255))
            eff2.save(root / "BattleEffect/fx2.png", format="PNG")

            sys_a = Image.new("RGBA", (64, 64), (10, 10, 10, 255))
            sys_b = sys_a.copy()
            sys_b.putpixel((5, 5), (250, 250, 250, 255))
            sys_a.save(root / "SystemFile/s1.png", format="PNG")
            sys_b.save(root / "SystemFile/s2.png", format="PNG")

            wide_a = Image.new("RGB", (2560, 128), (20, 30, 40))
            wide_b = wide_a.copy()
            wide_b.putpixel((10, 10), (250, 10, 10))
            wide_a.save(root / "cg/wide_a.png", format="PNG")
            wide_b.save(root / "cg/wide_b.png", format="PNG")

            # --delta without --lossless, out-of-range --delta-jpg-tolerance, and removed --slim must fail cleanly.
            bad_rc = pack_media.main(["--root", str(root), "--out", str(t / "bad.pak"), "--delta", "--jobs", "1"])
            self.assertEqual(bad_rc, 2)
            bad_tol = pack_media.main(
                ["--root", str(root), "--out", str(t / "bad2.pak"), "--lossless", "--delta", "--delta-jpg-tolerance", "3"]
            )
            self.assertEqual(bad_tol, 2)
            with self.assertRaises(SystemExit) as slim_cm:
                pack_media.main(["--root", str(root), "--out", str(t / "bad3.pak"), "--slim"])
            self.assertEqual(slim_cm.exception.code, 2)

            # Exact mode: PNG pair uses delta (0 pixel diff, catches Alpha=0 RGB diff at (10,10)),
            # cross-dir monochrome JPG pair uses JPG->VP8L + delta, excluded prefixes & >2048px stay non-delta.
            exact_pak = t / "exact.pak"
            rc_exact = pack_media.main(
                ["--root", str(root), "--out", str(exact_pak), "--lossless", "--delta", "--delta-mode", "exact", "--jobs", "1"]
            )
            self.assertEqual(rc_exact, 0)
            exact_entries = dict(pack_media.read_pak_entries(exact_pak))

            self.assertFalse(exact_entries["BattleEffect/fx1.png"].startswith(pack_media.DELTA_MAGIC))
            self.assertFalse(exact_entries["BattleEffect/fx2.png"].startswith(pack_media.DELTA_MAGIC))
            self.assertFalse(exact_entries["SystemFile/s1.png"].startswith(pack_media.DELTA_MAGIC))
            self.assertFalse(exact_entries["SystemFile/s2.png"].startswith(pack_media.DELTA_MAGIC))
            self.assertFalse(exact_entries["cg/wide_a.png"].startswith(pack_media.DELTA_MAGIC))
            self.assertFalse(exact_entries["cg/wide_b.png"].startswith(pack_media.DELTA_MAGIC))

            png_deltas = [k for k in ("cg/ev_01.png", "cg/ev_02.png") if exact_entries[k].startswith(pack_media.DELTA_MAGIC)]
            self.assertEqual(len(png_deltas), 1)
            delta_k = png_deltas[0]
            parsed_full = pack_media.parse_delta_header_full(exact_entries[delta_k])
            self.assertIsNotNone(parsed_full)
            d_mode, _d_flags, base_path, cw, ch, px, py, pw, ph, base_crc, poff = parsed_full  # type: ignore[misc]
            self.assertIn(d_mode, pack_media.DELTA_VALID_MODES)
            self.assertFalse(exact_entries[base_path].startswith(pack_media.DELTA_MAGIC))
            self.assertEqual(base_crc, zlib.crc32(exact_entries[base_path]) & 0xFFFFFFFF)
            # Bbox must include (10,10) where Alpha=0 RGB changed as well as (40..64).
            self.assertLessEqual(px, 10)
            self.assertLessEqual(py, 10)
            self.assertGreaterEqual(px + pw, 64)
            self.assertGreaterEqual(py + ph, 64)

            with Image.open(BytesIO(exact_entries[base_path])) as b_im, Image.open(
                BytesIO(exact_entries[delta_k][poff:])
            ) as p_im:
                recon = pack_media._reconstruct_delta_rgba(
                    np.asarray(b_im.convert("RGBA"), dtype=np.uint8),
                    d_mode,
                    px,
                    py,
                    pw,
                    ph,
                    np.asarray(p_im.convert("RGBA"), dtype=np.uint8),
                )
            expected_png = np.asarray((png_var if delta_k == "cg/ev_02.png" else png_base).convert("RGBA"))
            self.assertTrue(np.array_equal(recon, expected_png))

            # Cross-dir JPG pair: one becomes lossless WebP root, the other a WOLFDLT2 delta with max diff <= 2.
            jpg_deltas = [k for k in ("cg/bg_a.jpg", "DLC_data/bg_b.jpg") if exact_entries[k].startswith(pack_media.DELTA_MAGIC)]
            self.assertEqual(len(jpg_deltas), 1)
            j_delta_k = jpg_deltas[0]
            j_parsed = pack_media.parse_delta_header_full(exact_entries[j_delta_k])
            self.assertIsNotNone(j_parsed)
            j_mode, _, j_base, _, _, jx, jy, jw, jh, j_crc, j_poff = j_parsed  # type: ignore[misc]
            self.assertEqual(exact_entries[j_base][:4], b"RIFF")
            self.assertEqual(exact_entries[j_base][8:12], b"WEBP")
            self.assertEqual(j_crc, zlib.crc32(exact_entries[j_base]) & 0xFFFFFFFF)
            with Image.open(BytesIO(exact_entries[j_base])) as jb_im, Image.open(
                BytesIO(exact_entries[j_delta_k][j_poff:])
            ) as jp_im:
                j_recon = pack_media._reconstruct_delta_rgba(
                    np.asarray(jb_im.convert("RGBA"), dtype=np.uint8),
                    j_mode,
                    jx,
                    jy,
                    jw,
                    jh,
                    np.asarray(jp_im.convert("RGBA"), dtype=np.uint8),
                )
            orig_j_raw = jpg_var_bytes if j_delta_k == "DLC_data/bg_b.jpg" else jpg_base_bytes
            with Image.open(BytesIO(orig_j_raw)) as orig_j_im:
                orig_j_arr = np.asarray(orig_j_im.convert("RGBA"), dtype=np.int16)
            self.assertLessEqual(int(np.max(np.abs(j_recon.astype(np.int16) - orig_j_arr))), 2)

            # Repacking --from-pak with --lossless or --lossless --delta preserves WOLFDLT2 entries identically.
            repack_plain = t / "repack_plain.pak"
            self.assertEqual(
                pack_media.main(["--from-pak", str(exact_pak), "--lossless", "--out", str(repack_plain), "--jobs", "1"]),
                0,
            )
            self.assertEqual(dict(pack_media.read_pak_entries(repack_plain)), exact_entries)

            repack_delta = t / "repack_delta.pak"
            self.assertEqual(
                pack_media.main(
                    ["--from-pak", str(exact_pak), "--lossless", "--delta", "--out", str(repack_delta), "--jobs", "1"]
                ),
                0,
            )
            self.assertEqual(dict(pack_media.read_pak_entries(repack_delta)), exact_entries)

            # png-only mode keeps JPG entries byte-identical while still delta-encoding PNGs.
            png_only_pak = t / "png_only.pak"
            rc_po = pack_media.main(
                ["--root", str(root), "--out", str(png_only_pak), "--lossless", "--delta", "--delta-mode", "png-only", "--jobs", "1"]
            )
            self.assertEqual(rc_po, 0)
            po_entries = dict(pack_media.read_pak_entries(png_only_pak))
            self.assertEqual(po_entries["cg/bg_a.jpg"], jpg_base_bytes)
            self.assertEqual(po_entries["DLC_data/bg_b.jpg"], jpg_var_bytes)
            self.assertEqual(
                sum(1 for k in ("cg/ev_01.png", "cg/ev_02.png") if po_entries[k].startswith(pack_media.DELTA_MAGIC)),
                1,
            )

            # Referenced compressible BMP base + existing WOLFDLT2 must stay byte-identical on --from-pak --lossless --delta.
            bmp_im = Image.new("RGB", (256, 256), (32, 64, 96))
            bmp_buf = BytesIO()
            bmp_im.save(bmp_buf, format="BMP")
            bmp_base_bytes = bmp_buf.getvalue()
            patch_im = Image.new("RGBA", (8, 8), (200, 10, 10, 255))
            patch_bytes = pack_media._encode_delta_webp(patch_im, method=6, exact=True)
            var_delta_bytes = pack_media._pack_delta_blob(
                1, "cg/base.bmp", bmp_base_bytes, 256, 256, 0, 0, 8, 8, patch_bytes
            )
            delta_src_pak = t / "bmp_delta_src.pak"
            pack_media.write_pak([("cg/base.bmp", bmp_base_bytes), ("cg/var.bmp", var_delta_bytes)], delta_src_pak)

            delta_repack_pak = t / "bmp_delta_out.pak"
            self.assertEqual(
                pack_media.main(
                    ["--from-pak", str(delta_src_pak), "--out", str(delta_repack_pak), "--lossless", "--delta", "--jobs", "1"]
                ),
                0,
            )
            repacked_bmp_entries = dict(pack_media.read_pak_entries(delta_repack_pak))
            self.assertEqual(repacked_bmp_entries["cg/base.bmp"], bmp_base_bytes)
            self.assertEqual(repacked_bmp_entries["cg/var.bmp"], var_delta_bytes)

            lossless_only_pak = t / "bmp_lossless_only.pak"
            self.assertEqual(
                pack_media.main(
                    ["--from-pak", str(delta_src_pak), "--out", str(lossless_only_pak), "--lossless", "--jobs", "1"]
                ),
                0,
            )
            self.assertEqual(dict(pack_media.read_pak_entries(lossless_only_pak))["cg/base.bmp"], bmp_base_bytes)

    def test_release_tui_config_and_platform_plans(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            cfg_file = t / "cfg.json"
            cfg = release_tui.ReleaseConfig(version="0.2.0", win_installer=True)
            release_tui.save_config(cfg, cfg_file)
            loaded = release_tui.load_config(cfg_file)
            self.assertEqual(loaded.version, "0.2.0")

            # Legacy media_mode keys are ignored cleanly on load.
            cfg_file.write_text(json.dumps({"version": "0.1.0", "media_mode": "invalid_mode"}), encoding="utf-8")
            sanitized = release_tui.load_config(cfg_file)
            self.assertEqual(sanitized.version, "0.1.0")

            win_tpl = t / "windows_release_x86_64.exe"
            and_tpl = t / "android_release.apk"
            ipa_in = t / "LWSMF-0.2.0-ios-arm64.ipa"
            ios_icon = t / "icon_mobile.jpg"
            for f in (win_tpl, and_tpl, ios_icon):
                f.write_bytes(b"stub")
            _build_synthetic_ipa(ipa_in)

            fake_env = {
                "bash": "bash",
                "godot": "/fake/godot",
                "templates_dir": t,
                "dotnet_win": "/fake/dotnet8",
                "dotnet_win_vers": ["8.0.428"],
                "dotnet_android": "/fake/dotnet9",
                "dotnet_android_vers": ["9.0.321"],
                "java": "/fake/java",
                "keytool": "/fake/keytool",
                "android_sdk": "/fake/sdk",
                "debug_keystore": True,
                "iscc": t / "ISCC.exe",
                "chinese_isl": t / "ChineseSimplified.isl",
                "custom_templates": {"windows": win_tpl, "android": and_tpl, "ios": None},
                "publish_dir": t / "_publish",
                "publish_present": list(release_tui.PUBLISH_FILES),
                "publish_missing": [],
                "ios_icon_path": ios_icon,
                "media_pak": {"exists": True, "bytes": 1024, "entries": 10, "has_mapchip": False, "error": ""},
                "game_data_ok": True,
                "projects_ok": True,
                "font_path": t / "Lolita.ttf",
                "hd_ready": False,
                "loose_media_ready": True,
                "pillow_ok": True,
                "ios_engine_ipas": [ipa_in],
                "github_repo": "owner/repo",
                "github_branch": "master",
                "github_token_sources": ["git-credential"],
            }
            ks_file = t / "release.keystore"
            ks_file.write_bytes(b"ks")
            cfg.android_keystore = str(ks_file)
            cfg.android_ks_user = "releasealias"
            cfg.android_ks_pass = "android-test-ks"
            cfg.ios_engine_ipa = str(ipa_in)

            win_cmd, win_env, win_warns = release_tui.build_platform_plan("windows", cfg, fake_env, REPO_ROOT)
            self.assertIn("--lossless", win_cmd)
            self.assertIn("--delta", win_cmd)
            self.assertIn("--brotli", win_cmd)
            self.assertIn("--installer", win_cmd)
            self.assertIn("--template", win_cmd)
            self.assertNotIn("--slim", win_cmd)
            self.assertEqual(win_warns, [])
            self.assertEqual(win_env["DOTNET_BIN"], "/fake/dotnet8")

            and_cmd, and_env, and_warns = release_tui.build_platform_plan("android", cfg, fake_env, REPO_ROOT)
            self.assertIn("--lossless", and_cmd)
            self.assertIn("--delta", and_cmd)
            self.assertIn("--brotli", and_cmd)
            self.assertIn("--release", and_cmd)
            self.assertNotIn("--debug", and_cmd)
            self.assertIn("--template", and_cmd)
            self.assertNotIn("--slim", and_cmd)
            self.assertEqual(and_warns, [])
            self.assertEqual(and_env["ANDROID_DOTNET"], "/fake/dotnet9")

            and_rel_cfg = release_tui.ReleaseConfig(
                version="0.2.0",
                android_keystore=str(t / "rel.keystore"),
                android_ks_pass="ks-secret",
                android_key_pass="key-secret",
            )
            and_rel_cmd, and_rel_env, and_rel_warns = release_tui.build_platform_plan("android", and_rel_cfg, fake_env, REPO_ROOT)
            self.assertIn("--release", and_rel_cmd)
            self.assertIn("--template", and_rel_cmd)
            self.assertNotIn("--ks-pass", and_rel_cmd)
            self.assertNotIn("--key-pass", and_rel_cmd)
            self.assertNotIn("ks-secret", and_rel_cmd)
            self.assertEqual(and_rel_env["LWSMF_ANDROID_KS_PASS"], "ks-secret")
            self.assertEqual(and_rel_env["LWSMF_ANDROID_KEY_PASS"], "key-secret")
            self.assertEqual(and_rel_warns, [])

            ios_cmd, _, ios_warns = release_tui.build_platform_plan("ios", cfg, fake_env, REPO_ROOT)
            self.assertIn("--lossless", ios_cmd)
            self.assertIn("--delta", ios_cmd)
            self.assertIn("--icon", ios_cmd)
            self.assertIn("--brotli", ios_cmd)
            self.assertIn("--font", ios_cmd)
            self.assertEqual(ios_warns, [])
            self.assertEqual(release_tui.validate_target_readiness("windows", cfg, fake_env), [])
            self.assertEqual(release_tui.validate_target_readiness("android", cfg, fake_env), [])
            self.assertEqual(release_tui.validate_target_readiness("ios", cfg, fake_env), [])
            no_icon_env = dict(fake_env)
            no_icon_env["ios_icon_path"] = None
            self.assertTrue(any("icon_mobile.jpg" in b for b in release_tui.validate_target_readiness("ios", cfg, no_icon_env)))

            no_tpl_env = dict(fake_env)
            no_tpl_env["custom_templates"] = {"windows": None, "android": None, "ios": None}
            no_tpl_cfg = release_tui.ReleaseConfig(version="0.2.0", android_keystore=str(ks_file), android_ks_pass="pw")
            win_no_tpl_cmd, _, _ = release_tui.build_platform_plan("windows", no_tpl_cfg, no_tpl_env, REPO_ROOT)
            and_no_tpl_cmd, _, _ = release_tui.build_platform_plan("android", no_tpl_cfg, no_tpl_env, REPO_ROOT)
            self.assertNotIn("--official-template", win_no_tpl_cmd)
            self.assertNotIn("--template", win_no_tpl_cmd)
            self.assertNotIn("--official-template", and_no_tpl_cmd)
            self.assertNotIn("--template", and_no_tpl_cmd)
            self.assertTrue(
                any("定制" in b for b in release_tui.validate_target_readiness("windows", no_tpl_cfg, no_tpl_env))
            )

            # Python packagers receive native paths directly (no Git Bash path mangling).
            if os.name == "nt":
                win_path_env = dict(fake_env)
                win_path_env["godot"] = r"C:\Tools\godot\Godot_console.exe"
                win_path_env["dotnet_win"] = r"C:\Tools\dotnet8\dotnet.exe"
                win_path_env["dotnet_android"] = r"C:\Tools\dotnet9\dotnet.exe"
                _, wenv, _ = release_tui.build_platform_plan("windows", cfg, win_path_env, REPO_ROOT)
                _, aenv, _ = release_tui.build_platform_plan("android", cfg, win_path_env, REPO_ROOT)
                self.assertEqual(wenv["GODOT_BIN"], r"C:\Tools\godot\Godot_console.exe")
                self.assertEqual(wenv["DOTNET_BIN"], r"C:\Tools\dotnet8\dotnet.exe")
                self.assertEqual(aenv["DOTNET_BIN"], r"C:\Tools\dotnet9\dotnet.exe")

            # Formal release packagers require custom templates and expose no official fallback.
            for rel_py in (
                "tools/release/win_packager.py",
                "tools/release/android_packager.py",
                "tools/release/ios_packager.py",
            ):
                script_text = (REPO_ROOT / rel_py).read_text(encoding="utf-8")
                self.assertNotIn("--official-template", script_text)
                self.assertNotIn("LWSMF_OFFICIAL_TEMPLATE", script_text)
            release_py = (REPO_ROOT / "tools/release/win_packager.py").read_text(encoding="utf-8")
            self.assertNotIn("== staging converter ==", release_py)
            self.assertNotIn("docs/BASELINE.json", release_py)

    def test_ios_inject_lossless_and_android_icon_verify(self) -> None:
        from io import BytesIO
        from PIL import Image

        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            gd, wa = _make_fake_payload(t, include_font=True)
            # Build a real pak with a PNG + SystemFile overlay to exercise --lossless.
            src_assets = t / "src_assets"
            (src_assets / "Picture").mkdir(parents=True)
            img = Image.new("RGBA", (64, 64), (10, 20, 30, 255))
            img.save(src_assets / "Picture/cg.png", format="PNG")
            self.assertEqual(
                pack_media.main(["--root", str(src_assets), "--out", str(wa / "media.pak"), "--jobs", "1"]),
                0,
            )
            (wa / "SystemFile").mkdir(parents=True, exist_ok=True)
            Image.new("RGB", (16, 16), (200, 100, 50)).save(wa / "SystemFile/ui.png", format="PNG")
            (wa / "Lolita.ttf").write_bytes(b"FAKE-TTF")

            in_ipa = t / "engine.ipa"
            with zipfile.ZipFile(in_ipa, "w") as zf:
                zf.writestr(
                    "Payload/Lwsmf.app/Info.plist",
                    plistlib.dumps(
                        {
                            "CFBundleExecutable": "Lwsmf",
                            "CFBundleShortVersionString": "0.1.2",
                            "CFBundleVersion": "102",
                        },
                        fmt=plistlib.FMT_BINARY,
                    ),
                )
                zf.writestr("Payload/Lwsmf.app/Lwsmf", b"\xcf\xfa\xed\xfe\x0c\x00\x00\x01engine")
                zf.writestr(
                    "Payload/Lwsmf.app/lwsmf_template.txt",
                    ios_inject_data.CUSTOM_TEMPLATE_MARKER_CONTENT,
                )
                zf.writestr("Payload/Lwsmf.app/Lwsmf.pck", b"GDPC\x02\x00\x00\x00")
            out_ipa = t / "full.ipa"
            rc = ios_inject_data.main(
                [
                    str(in_ipa),
                    "--game-data",
                    str(gd),
                    "--work-all",
                    str(wa),
                    "--font",
                    str(wa / "Lolita.ttf"),
                    "--lossless",
                    "--brotli",
                    "--out",
                    str(out_ipa),
                    "--force",
                ]
            )
            self.assertEqual(rc, 0)
            with zipfile.ZipFile(out_ipa, "r") as zf:
                pak_bytes = zf.read("Payload/Lwsmf.app/work/all/media.pak")
            extracted_pak = t / "extracted.pak"
            extracted_pak.write_bytes(pak_bytes)
            entries = dict(pack_media.read_pak_entries(extracted_pak))
            self.assertIn("SystemFile/ui.png", entries)
            self.assertEqual(entries["Picture/cg.png"][:4], b"RIFF")
            with Image.open(BytesIO(entries["Picture/cg.png"])) as dec:
                self.assertEqual(dec.convert("RGBA").tobytes(), img.tobytes())

            # Android icon verifier accepts valid adaptive icons and catches dark background.
            good_apk = t / "good.apk"
            fg_buf = BytesIO()
            fg_img = Image.new("RGBA", (432, 432), (0, 0, 0, 0))
            fg_img.paste((220, 220, 220, 255), (60, 60, 372, 372))
            fg_img.save(fg_buf, format="WEBP", lossless=True)
            bg_buf = BytesIO()
            Image.new("RGB", (432, 432), (232, 232, 230)).save(bg_buf, format="WEBP", lossless=True)
            with zipfile.ZipFile(good_apk, "w") as zf:
                zf.writestr("lib/arm64-v8a/libgodot_android.so", b"x" * 1024)
                zf.writestr("assets/mobile_data/game_data/programs.json.br.blob", b"br")
                zf.writestr("res/mipmap-xxxhdpi-v4/icon_foreground.webp", fg_buf.getvalue())
                zf.writestr("res/mipmap-xxxhdpi-v4/icon_background.webp", bg_buf.getvalue())
            issues, meta = release_tui.verify_android_apk_icons(good_apk)
            self.assertEqual(issues, [])
            self.assertTrue(meta["brotli_json"])
            self.assertEqual(meta["bg_hex"], "#E8E8E6")

            bad_apk = t / "bad.apk"
            dark_buf = BytesIO()
            Image.new("RGB", (432, 432), (0, 0, 0)).save(dark_buf, format="WEBP", lossless=True)
            with zipfile.ZipFile(bad_apk, "w") as zf:
                zf.writestr("res/mipmap-xxxhdpi-v4/icon_foreground.webp", fg_buf.getvalue())
                zf.writestr("res/mipmap-xxxhdpi-v4/icon_background.webp", dark_buf.getvalue())
            bad_issues, _ = release_tui.verify_android_apk_icons(bad_apk)
            self.assertTrue(any("too dark" in msg for msg in bad_issues))

    def test_ios_icon_injection_and_github_ci_helpers(self) -> None:
        import urllib.request
        from io import BytesIO
        from PIL import Image

        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            gd, wa = _make_fake_payload(t, include_font=True)
            (wa / "Lolita.ttf").write_bytes(b"FAKE-TTF")

            icon_src = t / "icon_mobile.jpg"
            Image.new("RGB", (600, 400), (210, 140, 90)).save(icon_src, format="JPEG", quality=95)

            orig_plist = {
                "CFBundleExecutable": "Lwsmf",
                "CFBundleShortVersionString": "0.1.0",
                "CFBundleVersion": "100",
                "CFBundleIdentifier": "com.lwsmf.remake",
                "CFBundleDisplayName": "妹相随",
                "CFBundleIconName": "AppIcon",
                "CFBundleIcons": {
                    "CFBundlePrimaryIcon": {
                        "CFBundleIconName": "AppIcon",
                        "CFBundleIconFiles": ["AppIcon60x60"],
                    }
                },
                "CFBundleIcons~ipad": {
                    "CFBundlePrimaryIcon": {
                        "CFBundleIconName": "AppIcon",
                        "CFBundleIconFiles": ["AppIcon60x60", "AppIcon76x76"],
                    }
                },
            }
            in_ipa = t / "LWSMF-0.1.0-ios-arm64.ipa"
            with zipfile.ZipFile(in_ipa, "w") as zf:
                zf.writestr("Payload/Lwsmf.app/Info.plist", plistlib.dumps(orig_plist, fmt=plistlib.FMT_BINARY))
                zf.writestr("Payload/Lwsmf.app/Lwsmf", b"\xcf\xfa\xed\xfe\x0c\x00\x00\x01engine")
                zf.writestr(
                    "Payload/Lwsmf.app/lwsmf_template.txt",
                    ios_inject_data.CUSTOM_TEMPLATE_MARKER_CONTENT,
                )
                zf.writestr("Payload/Lwsmf.app/Lwsmf.pck", b"GDPC\x02\x00\x00\x00")
                zf.writestr("Payload/Lwsmf.app/Assets.car", b"CAR-SPLASH-DATA")
                zf.writestr("Payload/Lwsmf.app/AppIcon60x60@2x.png", b"old-placeholder")

            out_ipa = t / "LWSMF-0.1.0-ios-arm64-full.ipa"
            rc = ios_inject_data.main(
                [
                    str(in_ipa),
                    "--game-data",
                    str(gd),
                    "--work-all",
                    str(wa),
                    "--font",
                    str(wa / "Lolita.ttf"),
                    "--icon",
                    str(icon_src),
                    "--brotli",
                    "--out",
                    str(out_ipa),
                    "--force",
                ]
            )
            self.assertEqual(rc, 0)

            with zipfile.ZipFile(out_ipa, "r") as zf:
                # Assets.car must remain untouched so LaunchScreen SplashImage keeps working.
                self.assertEqual(zf.read("Payload/Lwsmf.app/Assets.car"), b"CAR-SPLASH-DATA")
                raw_plist = zf.read("Payload/Lwsmf.app/Info.plist")
                self.assertTrue(raw_plist.startswith(b"bplist"))
                patched = plistlib.loads(raw_plist)
                self.assertNotIn("CFBundleIconName", patched)
                self.assertNotIn("CFBundleIconName", patched["CFBundleIcons"]["CFBundlePrimaryIcon"])
                self.assertNotIn("CFBundleIconName", patched["CFBundleIcons~ipad"]["CFBundlePrimaryIcon"])
                self.assertIn("AppIcon60x60", patched["CFBundleIcons"]["CFBundlePrimaryIcon"]["CFBundleIconFiles"])
                self.assertIn("AppIcon76x76", patched["CFBundleIcons~ipad"]["CFBundlePrimaryIcon"]["CFBundleIconFiles"])
                with Image.open(BytesIO(zf.read("Payload/Lwsmf.app/AppIcon1024x1024.png"))) as icon_1024:
                    self.assertEqual(icon_1024.size, (1024, 1024))
                    self.assertEqual(icon_1024.mode, "RGB")

            issues, meta = release_tui.verify_ios_ipa_icons(out_ipa)
            self.assertEqual(issues, [])
            self.assertEqual(meta["icon_count"], len(ios_inject_data.IOS_ICON_SPECS))
            self.assertTrue(meta["brotli_json"])

            # GitHub Actions helper tests (pure offline).
            self.assertEqual(
                github_ios_ci.parse_github_repo_from_remote("https://github.com/org/repo.git"),
                "org/repo",
            )
            self.assertEqual(
                github_ios_ci.parse_github_repo_from_remote("git@github.com:org/repo.git"),
                "org/repo",
            )
            import hashlib as _hashlib

            art_zip = t / "artifact.zip"
            ipa_sha = _hashlib.sha256(in_ipa.read_bytes()).hexdigest()
            with zipfile.ZipFile(art_zip, "w") as zf:
                zf.write(in_ipa, "LWSMF-0.1.0-ios-arm64.ipa")
                zf.writestr("SHA256SUMS.txt", f"{ipa_sha}  LWSMF-0.1.0-ios-arm64.ipa\n")
            extracted = github_ios_ci.extract_ipa_from_artifact_zip(art_zip, t / "ci_out")
            self.assertEqual(extracted.name, "LWSMF-0.1.0-ios-arm64.ipa")
            self.assertTrue((t / "ci_out/SHA256SUMS.txt").is_file())

            handler = github_ios_ci._NoAuthCrossHostRedirectHandler()
            req = urllib.request.Request(
                "https://api.github.com/repos/org/repo/actions/artifacts/1/zip",
                headers={"Authorization": "Bearer secret", "Accept": "application/vnd.github+json"},
            )
            redir_cross = handler.redirect_request(req, None, 302, "Found", {}, "https://pipelines.actions.githubusercontent.com/blob")
            self.assertIsNotNone(redir_cross)
            self.assertFalse(redir_cross.has_header("Authorization"))
            redir_same = handler.redirect_request(req, None, 307, "Redirect", {}, "https://api.github.com/repos/org/newrepo")
            self.assertIsNotNone(redir_same)
            self.assertTrue(redir_same.has_header("Authorization"))

    def test_release_tui_secret_hygiene_and_hd_verify_paths(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            cfg_file = t / "release_tui_config.json"
            cfg = release_tui.ReleaseConfig(
                version="0.3.0",
                android_keystore=str(t / "release.keystore"),
                android_ks_user="releasekey",
                android_ks_pass="super-secret-ks",
                android_key_pass="super-secret-key",
            )
            release_tui.save_config(cfg, cfg_file)
            saved_text = cfg_file.read_text(encoding="utf-8")
            saved_json = json.loads(saved_text)
            self.assertNotIn("android_ks_pass", saved_json)
            self.assertNotIn("android_key_pass", saved_json)
            self.assertNotIn("super-secret-ks", saved_text)
            self.assertNotIn("super-secret-key", saved_text)

            # Legacy config keys (include_hd / android_gradle_build / media_mode) are ignored silently on load.
            cfg_file.write_text(
                json.dumps(
                    {
                        "version": "0.3.0",
                        "android_mode": "release",
                        "include_hd": True,
                        "android_gradle_build": False,
                        "media_mode": "copy",
                        "android_ks_pass": "leaked-pass",
                        "android_key_pass": "leaked-key",
                    }
                ),
                encoding="utf-8",
            )
            with mock.patch.dict(os.environ, {}, clear=False):
                os.environ.pop("LWSMF_ANDROID_KS_PASS", None)
                os.environ.pop("LWSMF_ANDROID_KEY_PASS", None)
                loaded = release_tui.load_config(cfg_file)
                self.assertEqual(loaded.android_ks_pass, "")
                self.assertEqual(loaded.android_key_pass, "")

            with mock.patch.dict(
                os.environ,
                {"LWSMF_ANDROID_KS_PASS": "env-ks", "LWSMF_ANDROID_KEY_PASS": "env-key"},
                clear=False,
            ):
                loaded_env = release_tui.load_config(cfg_file)
                self.assertEqual(loaded_env.android_ks_pass, "env-ks")
                self.assertEqual(loaded_env.android_key_pass, "env-key")

            # format_cmd redacts space-separated and equals-separated secret flags.
            cmd = [
                "bash",
                "tools/package_android.sh",
                "--ks-user",
                "releasekey",
                "--ks-pass",
                "super-secret-ks",
                "--key-pass=super-secret-key",
                "--token",
                "ghp_secret_value",
                "--token=ghp_inline_secret",
            ]
            rendered = release_tui.format_cmd(cmd)
            self.assertNotIn("super-secret-ks", rendered)
            self.assertNotIn("super-secret-key", rendered)
            self.assertNotIn("ghp_secret_value", rendered)
            self.assertNotIn("ghp_inline_secret", rendered)
            self.assertIn("--ks-pass ***", rendered)
            self.assertIn("--key-pass=***", rendered)
            self.assertIn("--token ***", rendered)
            self.assertIn("--token=***", rendered)
            self.assertIn("--ks-user releasekey", rendered)

            # windows_dist_paths returns canonical standard paths.
            std_dir, std_setup = release_tui.windows_dist_paths(t, cfg)
            self.assertEqual(std_dir, t / "dist/LWSMF-0.3.0-windows-x64")
            self.assertEqual(std_setup, t / "dist/LWSMF-0.3.0-windows-x64-setup.exe")

    def test_github_ios_ci_token_permissions_and_artifact_version_guard(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            # Token write creates file and on Unix enforces 0o600 permissions.
            with (
                mock.patch.object(github_ios_ci, "_current_windows_user", return_value="fixture"),
                mock.patch.object(github_ios_ci.subprocess, "run", return_value=subprocess.CompletedProcess(["icacls.exe"], 0)),
            ):
                saved = github_ios_ci.save_local_github_token(t, "ghp_test_token")
            self.assertEqual(saved.read_text(encoding="utf-8"), "ghp_test_token\n")
            if os.name != "nt":
                self.assertEqual(stat.S_IMODE(saved.stat().st_mode), 0o600)
            else:
                # Verify Unix permission code path explicitly on Windows hosts.
                with (
                    mock.patch.object(github_ios_ci.os, "name", "posix"),
                    mock.patch.object(github_ios_ci.os, "chmod") as mock_chmod,
                ):
                    github_ios_ci.save_local_github_token(t, "ghp_posix_token")
                    mock_chmod.assert_called_once()
                    chmod_path, chmod_mode = mock_chmod.call_args.args
                    self.assertEqual(chmod_mode, 0o600)
                    self.assertEqual(chmod_path.parent, saved.parent)
                    self.assertTrue(chmod_path.name.startswith(f".{saved.name}."), chmod_path)

            # Verify Windows path runs icacls.exe while temp file is still 0 bytes (before secret payload is written).
            seen_icacls: list[tuple[list[str], bytes]] = []

            def fake_icacls_run(cmd, **kwargs):
                if cmd and cmd[0] == "icacls.exe":
                    with open(cmd[1], "rb") as fh:
                        seen_icacls.append((list(cmd), fh.read()))
                return subprocess.CompletedProcess(cmd, 0)

            win_root = t / "win_acl_test"
            with (
                mock.patch.object(github_ios_ci.os, "name", "nt"),
                mock.patch.object(github_ios_ci, "_current_windows_user", return_value="TESTDOMAIN\\alice"),
                mock.patch.object(github_ios_ci.subprocess, "run", side_effect=fake_icacls_run),
            ):
                win_saved = github_ios_ci.save_local_github_token(win_root, "ghp_win_secret_payload")
                cfg_saved = github_ios_ci.save_local_rayburst_config(win_root, secret="rb_secret_payload")

            self.assertEqual(len(seen_icacls), 2)
            for cmd_args, content_during_icacls in seen_icacls:
                self.assertEqual(cmd_args[0], "icacls.exe")
                self.assertEqual(content_during_icacls, b"", "temp file must be 0 bytes when icacls.exe executes")
            self.assertEqual(win_saved.read_text(encoding="utf-8"), "ghp_win_secret_payload\n")
            self.assertEqual(json.loads(cfg_saved.read_text(encoding="utf-8"))["secret"], "rb_secret_payload")
            self.assertEqual(list((win_root / "work/out").glob(".*.tmp")), [])

            fake_client = mock.Mock()
            fake_client.repo = "org/repo"
            fake_client.list_workflow_runs.return_value = [{"id": 42, "conclusion": "success"}]
            fake_client.list_run_artifacts.return_value = [
                {"name": "LWSMF-0.1.0-ios-arm64", "archive_download_url": "https://example/art.zip", "size_in_bytes": 100}
            ]
            with (
                mock.patch.object(github_ios_ci, "download_run_ipa") as download,
                self.assertRaisesRegex(github_ios_ci.GitHubCIError, "LWSMF-0.2.0-ios-arm64"),
            ):
                github_ios_ci.fetch_latest_ios_ipa(fake_client, "0.2.0", t)
            download.assert_not_called()
            fake_client.list_run_artifacts.assert_called_once_with(42)
            with self.assertRaisesRegex(github_ios_ci.GitHubCIError, "LWSMF-0.2.0-ios-arm64"):
                github_ios_ci.download_run_ipa(fake_client, 42, "0.2.0", t)
            fake_client.download_file.assert_not_called()
            self.assertFalse((t / "LWSMF-0.1.0-ios-arm64.ipa").exists())

    def test_github_ios_ci_retries_truncated_responses_and_downloads(self) -> None:
        class FakeResponse:
            def __init__(
                self,
                *,
                status: int = 200,
                body: bytes = b"",
                headers: dict[str, str] | None = None,
                read_error: Exception | None = None,
                chunks: list[bytes] | None = None,
            ) -> None:
                self.status = status
                self.body = body
                self.headers = headers or {}
                self.read_error = read_error
                self.chunks = list(chunks or [])

            def __enter__(self) -> "FakeResponse":
                return self

            def __exit__(self, *args: object) -> bool:
                return False

            def read(self, _amt: int | None = None) -> bytes:
                if self.read_error is not None:
                    error = self.read_error
                    self.read_error = None
                    raise error
                if self.chunks:
                    return self.chunks.pop(0)
                return self.body

        client = github_ios_ci.GitHubActionsClient(
            "org/repo",
            "token",
            max_attempts=3,
            retry_base_delay=0.001,
        )
        bad_json = FakeResponse(read_error=http.client.IncompleteRead(b"partial", 20))
        good_json = FakeResponse(body=b'{"ok":true}')
        with (
            mock.patch.object(client._opener, "open", side_effect=[bad_json, good_json]) as open_mock,
            mock.patch.object(github_ios_ci.time, "sleep") as sleep_mock,
        ):
            status, payload = client.request_json("GET", "/repos/org/repo")
        self.assertEqual((status, payload), (200, {"ok": True}))
        self.assertEqual(open_mock.call_count, 2)
        self.assertEqual(sleep_mock.call_count, 1)

        with tempfile.TemporaryDirectory() as tmp:
            dest = Path(tmp) / "artifact.zip"
            dest.write_bytes(b"old")
            bad_download = FakeResponse(
                headers={"Content-Length": "10"},
                read_error=http.client.IncompleteRead(b"PK", 8),
            )
            good_download = FakeResponse(
                headers={"Content-Length": "3"},
                chunks=[b"PK\x03", b""],
            )
            with (
                mock.patch.object(client._opener, "open", side_effect=[bad_download, good_download]) as dl_mock,
                mock.patch.object(github_ios_ci.time, "sleep") as dl_sleep,
            ):
                client.download_file("https://example/artifact.zip", dest)
            self.assertEqual(dest.read_bytes(), b"PK\x03")
            self.assertEqual(dl_mock.call_count, 2)
            self.assertEqual(dl_sleep.call_count, 1)

        not_found = urllib.error.HTTPError(
            "https://api.github.com/repos/org/repo",
            404,
            "Not Found",
            {},
            None,
        )
        with (
            mock.patch.object(client._opener, "open", side_effect=not_found) as missing_mock,
            mock.patch.object(github_ios_ci.time, "sleep") as missing_sleep,
        ):
            with self.assertRaises(github_ios_ci.GitHubCIError):
                client.request_json("GET", "/repos/org/repo")
        self.assertEqual(missing_mock.call_count, 1)
        self.assertEqual(missing_sleep.call_count, 0)

    def test_run_godot_test_detects_fatal_in_drained_tail_output(self) -> None:
        self.assertIsNotNone(run_godot_test.match_fatal_line("SCRIPT ERROR: Nil base"))
        self.assertIsNone(run_godot_test.match_fatal_line("ALL_TESTS_OK"))

        # Even when a process exits 0 immediately after emitting a fatal line, _stream_run fails.
        rc, lines, reason = run_godot_test._stream_run(
            [sys.executable, "-c", "print('boot ok'); print('SCRIPT ERROR: late boom')"],
            env=os.environ.copy(),
            timeout_sec=10.0,
            error_grace_sec=0.2,
            detect_fatal=True,
        )
        self.assertEqual(rc, 1)
        self.assertIsNotNone(reason)
        self.assertIn("SCRIPT ERROR", reason or "")
        self.assertIn("SCRIPT ERROR: late boom", lines)

    def test_pack_media_lossless_errors_without_pillow(self) -> None:
        import builtins

        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            assets = t / "assets"
            (assets / "Picture").mkdir(parents=True)
            (assets / "Picture/a.png").write_bytes(b"\x89PNG\r\n\x1a\n")
            out_pak = t / "out.pak"

            real_import = builtins.__import__

            def block_pil(name: str, *args: object, **kwargs: object) -> object:
                if name == "PIL" or name.startswith("PIL."):
                    raise ImportError("No module named 'PIL'")
                return real_import(name, *args, **kwargs)

            with mock.patch.object(builtins, "__import__", side_effect=block_pil):
                rc = pack_media.main(["--root", str(assets), "--out", str(out_pak), "--lossless", "--jobs", "1"])
            self.assertEqual(rc, 2)
            self.assertFalse(out_pak.exists())

    def test_packaging_isolation_and_ci_workflow_guards(self) -> None:
        and_script = (REPO_ROOT / "tools/release/android_packager.py").read_text(encoding="utf-8")
        ios_script = (REPO_ROOT / "tools/release/ios_packager.py").read_text(encoding="utf-8")
        win_script = (REPO_ROOT / "tools/release/win_packager.py").read_text(encoding="utf-8")
        common_py = (REPO_ROOT / "tools/release/common.py").read_text(encoding="utf-8")
        self.assertIn("release_icons.android.{tag}", and_script)
        self.assertIn("release_icons.ios.{os.getpid()}", ios_script)
        self.assertIn('tempfile.mkdtemp(prefix="release_icons.win."', win_script)
        self.assertIn("sln.unlink(missing_ok=True)", common_py)
        self.assertIn("slnx.unlink(missing_ok=True)", common_py)
        self.assertIn("temp_solution", ios_script)
        self.assertIn("--allow-placeholder", ios_script)

        ios_wf = (REPO_ROOT / ".github/workflows/ios-unsigned.yml").read_text(encoding="utf-8")
        self.assertIn("--allow-placeholder", ios_wf)
        self.assertNotIn("use_custom_template:", ios_wf)
        self.assertIn("actions/cache/restore@caa296126883cff596d87d8935842f9db880ef25 # v5", ios_wf)
        self.assertIn("path: dist/templates/ios", ios_wf)
        self.assertIn(
            "custom-tpl-${{ env.GODOT_RELEASE }}-ios-arm64-${{ hashFiles('tools/templates/build_custom_template.py', 'tools/templates/custom_2d_mono.py') }}",
            ios_wf,
        )
        self.assertNotIn("restore-keys:", ios_wf)
        self.assertIn("IOS_TEMPLATE_VERIFY_OK", ios_wf)
        self.assertNotIn("template.unlink(missing_ok=True)", ios_wf)
        self.assertNotIn("--official-template", ios_wf)
        self.assertIn("custom iOS template cache is missing", ios_wf)

        csproj_text = (REPO_ROOT / "godot/Lwsmf.csproj").read_text(encoding="utf-8")
        self.assertNotIn("DirectPInvoke", csproj_text)
        mm_text = (REPO_ROOT / "godot/platform/ios/LwsmfIosFilePicker.mm").read_text(encoding="utf-8")
        self.assertIn("LWSMF_IOS_EXPORT", mm_text)

        tpl_wf = (REPO_ROOT / ".github/workflows/custom-templates.yml").read_text(encoding="utf-8")
        self.assertIn("scons==4.11.1 pillow==12.3.0", tpl_wf)
        self.assertIn('VENV_DIR="$RUNNER_TEMP/pyvenv"', tpl_wf)
        self.assertIn('echo "PYTHON_BIN=$VENV_DIR/bin/python" >> "$GITHUB_ENV"', tpl_wf)
        self.assertIn("--allow-placeholder", tpl_wf)
        self.assertIn('cygpath -m "$(pwd)"', tpl_wf)
        self.assertIn("dotnet build godot/Lwsmf.csproj -c Debug", tpl_wf)
        self.assertIn("python tools/run_godot_headless.py", tpl_wf)
        self.assertIn("new sln --format sln --name Lwsmf --output godot", tpl_wf)
        self.assertIn("rm -f godot/Lwsmf.sln godot/Lwsmf.slnx", tpl_wf)
        self.assertNotIn("--import --quit || true", tpl_wf)
        self.assertEqual(tpl_wf.count("uses: actions/cache/restore@caa296126883cff596d87d8935842f9db880ef25 # v5"), 3)
        self.assertEqual(tpl_wf.count("uses: actions/cache/save@caa296126883cff596d87d8935842f9db880ef25 # v5"), 3)
        self.assertLess(
            tpl_wf.index("Upload Windows custom template"),
            tpl_wf.index("Smoke-export Windows Desktop with custom template"),
        )
        self.assertLess(
            tpl_wf.index("Verify Android custom template structure"),
            tpl_wf.index("Upload Android custom template"),
        )
        expected_android_cache_key = (
            "custom-tpl-${{ env.GODOT_RELEASE }}-android-arm64-srcv2-"
            "ndk-${{ env.ANDROID_NDK_VERSION }}-sdk-${{ env.ANDROID_SDK_PLATFORM }}-"
            "build-tools-${{ env.ANDROID_BUILD_TOOLS_VERSION }}-"
            "${{ hashFiles('tools/templates/build_custom_template.py', 'tools/templates/custom_2d_mono.py') }}"
        )
        self.assertEqual(tpl_wf.count(f"key: {expected_android_cache_key}"), 2)
        self.assertLess(
            tpl_wf.index("Verify iOS custom template structure"),
            tpl_wf.index("Upload iOS custom template"),
        )
        self.assertLess(
            tpl_wf.index("Upload iOS custom template"),
            tpl_wf.index("Smoke-build unsigned iOS IPA with custom template"),
        )
        self.assertIn("actions: read", ios_wf)
        self.assertIn("lwsmf-custom-template-ios-arm64", ios_wf)
        self.assertIn("NoAuthCrossHostRedirect", ios_wf)
        self.assertIn("IOS_TEMPLATE_ARTIFACT_FALLBACK_OK", ios_wf)
        self.assertIn("runs?status=completed&per_page=20", ios_wf)
        self.assertIn('head_branch not in ("main", "master")', ios_wf)
        self.assertIn('conclusion != "success"', ios_wf)
        self.assertIn('printf \'%s\\n\' "${GODOT_VERSION}.stable.mono" > "$TEMPLATE_DIR/version.txt"', ios_wf)
        self.assertNotIn("Godot_v${GODOT_RELEASE}_mono_export_templates.tpz", ios_wf)
        self.assertIn("ANDROID_SOURCE_ZIP_READY", tpl_wf)
        self.assertIn("dist/templates/android/android_source.zip", tpl_wf)
        self.assertIn("ANDROID_SOURCE_VERIFY_OK", tpl_wf)

        ci_wf = (REPO_ROOT / ".github/workflows/ci.yml").read_text(encoding="utf-8")
        for target in (
            "python -m compileall -q tools converter oracle",
            "find tools -name '*.sh' -exec bash -c 'status=0; for f do bash -n \"$f\" || status=1; done; exit \"$status\"' _ {} +",
            "-warnaserror",
            "GodotTargetPlatform=android",
        ):
            self.assertIn(target, ci_wf)

    def test_run_godot_headless_isolation_and_teardown_recovery(self) -> None:
        for rel_py in (
            "tools/release/win_packager.py",
            "tools/release/android_packager.py",
            "tools/release/ios_packager.py",
        ):
            script_text = (REPO_ROOT / rel_py).read_text(encoding="utf-8")
            self.assertIn("run_godot_headless.py", script_text)
            self.assertIn("finally:", script_text)

        ios_script = (REPO_ROOT / "tools/release/ios_packager.py").read_text(encoding="utf-8")
        self.assertIn('"ExportRelease"', ios_script)
        self.assertIn('"Debug"', ios_script)
        self.assertLess(ios_script.index('"Debug"'), ios_script.index('"import"'))
        self.assertIn("check_godot_export_log_fatal", ios_script)
        self.assertIn("LwsmfIosFilePicker.mm", ios_script)
        self.assertIn("liblwsmf_ios_picker.a", ios_script)
        self.assertIn("-force_load", ios_script)
        self.assertIn("project.pbxproj", ios_script)

        rel_script = (REPO_ROOT / "tools/release/win_packager.py").read_text(encoding="utf-8")
        self.assertIn('"ExportRelease"', rel_script)
        self.assertIn('"Debug"', rel_script)
        self.assertLess(rel_script.index('"Debug"'), rel_script.index('"import"'))
        self.assertIn("check_godot_export_log_fatal", rel_script)
        self.assertNotIn("WARN: Godot import prewarm", rel_script)

        and_script = (REPO_ROOT / "tools/release/android_packager.py").read_text(encoding="utf-8")
        self.assertIn('"Debug"', and_script)
        self.assertLess(and_script.index('"Debug"'), and_script.index('"import"'))
        self.assertIn('"60"', and_script)
        self.assertNotIn('"30"', and_script)
        self.assertIn("check_godot_export_log_fatal", and_script)
        common_py = (REPO_ROOT / "tools/release/common.py").read_text(encoding="utf-8")
        self.assertIn("SCRIPT ERROR:|Parse Error:", common_py)

        godot_check = (REPO_ROOT / "tools/godot_check.sh").read_text(encoding="utf-8")
        self.assertIn("run_godot_headless.py", godot_check)

        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            isolated = run_godot_headless._prepare_isolated_config(
                t / "iso",
                os.environ.copy(),
                preserve_templates=False,
            )
            self.assertEqual(Path(isolated["APPDATA"]).resolve(), (t / "iso/appdata").resolve())
            self.assertEqual(Path(isolated["LOCALAPPDATA"]).resolve(), (t / "iso/localappdata").resolve())
            cfg_dir = (Path(isolated["APPDATA"]) / "Godot") if os.name == "nt" else (Path(isolated["XDG_CONFIG_HOME"]) / "godot")
            settings_text = (cfg_dir / "editor_settings-4.7.tres").read_text(encoding="utf-8")
            self.assertIn("network/connection/network_mode = 0", settings_text)
            self.assertIn("export/android/shutdown_adb_on_exit = false", settings_text)

            real_mac_home = t / "real_mac_home"
            (real_mac_home / "Library/Application Support/Godot/export_templates/4.7.2.stable.mono").mkdir(parents=True)
            (real_mac_home / "Library/Application Support/Godot/export_templates/4.7.2.stable.mono/version.txt").write_text(
                "4.7.2.stable.mono\n", encoding="utf-8"
            )
            (real_mac_home / ".nuget/NuGet").mkdir(parents=True)
            (real_mac_home / ".nuget/NuGet/NuGet.Config").write_text("<configuration/>\n", encoding="utf-8")
            (real_mac_home / ".dotnet/packs").mkdir(parents=True)
            (real_mac_home / ".dotnet/packs/marker.txt").write_text("ios-workload\n", encoding="utf-8")
            mac_base_env = {k: v for k, v in os.environ.items() if k not in ("NUGET_PACKAGES", "DOTNET_CLI_HOME")}
            mac_base_env["HOME"] = str(real_mac_home)
            with mock.patch.object(sys, "platform", "darwin"):
                mac_isolated = run_godot_headless._prepare_isolated_config(
                    t / "iso_mac",
                    mac_base_env,
                    preserve_templates=True,
                )
            self.assertEqual(Path(mac_isolated["HOME"]).resolve(), (t / "iso_mac/home").resolve())
            self.assertEqual(Path(mac_isolated["USERPROFILE"]).resolve(), (t / "iso_mac/home").resolve())
            self.assertEqual(Path(mac_isolated["NUGET_PACKAGES"]).resolve(), (real_mac_home / ".nuget/packages").resolve())
            self.assertEqual(Path(mac_isolated["DOTNET_CLI_HOME"]).resolve(), real_mac_home.resolve())
            mac_godot_dir = t / "iso_mac/home/Library/Application Support/Godot"
            self.assertTrue((mac_godot_dir / "editor_settings-4.7.tres").is_file())
            self.assertTrue((mac_godot_dir / "export_templates/4.7.2.stable.mono/version.txt").is_file())
            self.assertTrue((t / "iso_mac/home/.nuget/NuGet/NuGet.Config").is_file())
            self.assertTrue((t / "iso_mac/home/.dotnet/packs/marker.txt").is_file())

            out_bin = t / "Lwsmf.exe"
            # Teardown hang after export output exists and shutdown_adb_on_exit prints recovers cleanly.
            hang_script = (
                "import pathlib, sys, time; "
                f"pathlib.Path({str(out_bin)!r}).write_bytes(b'MZ'); "
                "print('[ DONE ] savepack', flush=True); "
                "print('ERROR: EditorSettings not instantiated yet when getting setting \"export/android/shutdown_adb_on_exit\".', flush=True); "
                "time.sleep(30)"
            )
            rc, lines, reason = run_godot_headless._run_with_teardown_guard(
                [sys.executable, "-c", hang_script],
                env=os.environ.copy(),
                mode="export",
                timeout_sec=10.0,
                shutdown_grace_sec=0.3,
                expect_files=[out_bin],
                quiet=True,
            )
            self.assertEqual(rc, 0, f"expected teardown hang recovery rc=0, got rc={rc} reason={reason} lines={lines}")

            # Fatal export error still fails even if output file exists and shutdown_adb_on_exit appears.
            fatal_script = (
                "import pathlib, time; "
                f"pathlib.Path({str(out_bin)!r}).write_bytes(b'MZ'); "
                "print('Export .NET Project: Failed', flush=True); "
                "print('ERROR: EditorSettings not instantiated yet when getting setting \"export/android/shutdown_adb_on_exit\".', flush=True); "
                "time.sleep(30)"
            )
            rc_fail, _, reason_fail = run_godot_headless._run_with_teardown_guard(
                [sys.executable, "-c", fatal_script],
                env=os.environ.copy(),
                mode="export",
                timeout_sec=10.0,
                shutdown_grace_sec=0.3,
                expect_files=[out_bin],
                quiet=True,
            )
            self.assertNotEqual(rc_fail, 0)
            self.assertIn("Export .NET Project: Failed", reason_fail)

            # Missing expected output after teardown hang must not silently succeed.
            missing_out = t / "missing.exe"
            rc_miss, _, _ = run_godot_headless._run_with_teardown_guard(
                [sys.executable, "-c", "import time; print('export/android/shutdown_adb_on_exit', flush=True); time.sleep(30)"],
                env=os.environ.copy(),
                mode="export",
                timeout_sec=10.0,
                shutdown_grace_sec=0.3,
                expect_files=[missing_out],
                quiet=True,
            )
            self.assertNotEqual(rc_miss, 0)

            script_err = (
                "import pathlib, time; "
                f"pathlib.Path({str(out_bin)!r}).write_bytes(b'MZ'); "
                "print('SCRIPT ERROR: Compile Error: Could not resolve class', flush=True); "
                "time.sleep(0.1)"
            )
            rc_script, _, reason_script = run_godot_headless._run_with_teardown_guard(
                [sys.executable, "-c", script_err],
                env=os.environ.copy(),
                mode="export",
                timeout_sec=10.0,
                shutdown_grace_sec=0.3,
                expect_files=[out_bin],
                quiet=True,
            )
            self.assertNotEqual(rc_script, 0)
            self.assertIn("SCRIPT ERROR:", reason_script)

    def test_run_godot_headless_dumps_msbuild_log_on_failure(self) -> None:
        import io as _io

        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            fake_proj = t / "proj"
            fake_proj.mkdir()
            build_dir = t / "appdata/Godot/mono/build_logs/hash_ExportRelease"
            build_dir.mkdir(parents=True)
            body_lines = [f"step line {i}" for i in range(1, 105)]
            body_lines.insert(5, "Undefined symbols for architecture arm64: _lwsmf_ios_present_import_picker")
            body_lines.insert(6, "clang: error: linker command failed with exit code 1")
            body_lines.append("Build FAILED.")
            (build_dir / "msbuild_log.txt").write_text("\n".join(body_lines) + "\n", encoding="utf-8")

            diag = run_godot_headless._collect_msbuild_diagnostics(t)
            joined = "\n".join(diag)
            self.assertIn("Undefined symbols for architecture arm64", joined)
            self.assertIn("clang: error: linker command failed", joined)
            self.assertIn("Build FAILED.", joined)
            self.assertIn("step line 104", joined)
            self.assertNotIn("step line 1\n", joined)

            # Verify run_godot_headless.main dumps isolated msbuild_log.txt before TemporaryDirectory cleanup.
            log_out = t / "export_fail.log"
            stderr_buf = _io.StringIO()

            def fake_run_guard(cmd: list[str], *, env: dict[str, str], **_kwargs: object) -> tuple[int, list[str], str]:
                del cmd
                cfg_root = Path(env["APPDATA"]) / "Godot/mono/build_logs/deadbeef_ExportRelease"
                cfg_root.mkdir(parents=True, exist_ok=True)
                (cfg_root / "msbuild_log.txt").write_text(
                    "Build started\nld: error: undefined symbol\nBuild FAILED.\n",
                    encoding="utf-8",
                )
                return 1, ["Export .NET Project: Failed"], "fatal export line"

            with (
                mock.patch.object(run_godot_headless.run_godot_test, "_find_godot", return_value="godot"),
                mock.patch.object(run_godot_headless, "_resolve_dotnet_exe", return_value="dotnet"),
                mock.patch.object(run_godot_headless, "_run_with_teardown_guard", side_effect=fake_run_guard),
                mock.patch.object(sys, "stderr", stderr_buf),
            ):
                rc = run_godot_headless.main(
                    [
                        "--project",
                        str(fake_proj),
                        "--mode",
                        "export",
                        "--log",
                        str(log_out),
                        "--quiet",
                    ]
                )
            self.assertEqual(rc, 1)
            self.assertIn("ld: error: undefined symbol", stderr_buf.getvalue())
            self.assertIn("Build FAILED.", stderr_buf.getvalue())
            log_text = log_out.read_text(encoding="utf-8")
            self.assertIn("Export .NET Project: Failed", log_text)
            self.assertIn("ld: error: undefined symbol", log_text)
            self.assertIn("Build FAILED.", log_text)

    def test_sync_release_icons_per_platform_modes(self) -> None:
        from PIL import Image

        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            mobile_only = t / "mobile_pub"
            mobile_only.mkdir()
            Image.new("RGB", (64, 64), (30, 40, 50)).save(mobile_only / "icon_mobile.jpg", format="JPEG")

            and_out = t / "and_out"
            rc_and = sync_release_icons.main(
                ["--platform", "android", "--source-dir", str(mobile_only), "--out-dir", str(and_out)]
            )
            self.assertEqual(rc_and, 0)
            and_manifest = json.loads((and_out / "manifest.json").read_text(encoding="utf-8"))
            self.assertEqual(and_manifest["platform"], "android")
            self.assertEqual(len(and_manifest["files"]), 3)
            self.assertTrue((and_out / "res/android_icon_192.png").is_file())
            self.assertFalse((and_out / "res/ios_icon_1024.png").exists())

            ios_out = t / "ios_out"
            rc_ios = sync_release_icons.main(
                ["--platform", "ios", "--source-dir", str(mobile_only), "--out-dir", str(ios_out)]
            )
            self.assertEqual(rc_ios, 0)
            ios_manifest = json.loads((ios_out / "manifest.json").read_text(encoding="utf-8"))
            self.assertEqual(ios_manifest["platform"], "ios")
            self.assertEqual(list(ios_manifest["files"].keys()), ["res/ios_icon_1024.png"])

            win_only = t / "win_pub"
            win_only.mkdir()
            for name in ("icon_pc.png", "icon_pc_dock.png", "icon_pc_corner.png"):
                Image.new("RGBA", (128, 128), (200, 200, 200, 255)).save(win_only / name, format="PNG")
            Image.new("RGB", (1536, 864), (80, 120, 180)).save(win_only / "setup_welcome.png", format="PNG")
            Image.new("RGBA", (904, 1174), (80, 120, 180, 255)).save(win_only / "setup_finish.png", format="PNG")

            win_out = t / "win_out"
            rc_win = sync_release_icons.main(
                ["--platform", "windows", "--source-dir", str(win_only), "--out-dir", str(win_out)]
            )
            self.assertEqual(rc_win, 0)
            win_manifest = json.loads((win_out / "manifest.json").read_text(encoding="utf-8"))
            self.assertEqual(win_manifest["platform"], "windows")
            self.assertEqual(len(win_manifest["files"]), 10)
            self.assertFalse((win_out / "res/android_icon_192.png").exists())

    def test_github_ci_custom_template_switch_and_artifact_download(self) -> None:
        client = github_ios_ci.GitHubActionsClient("org/repo", "tok")
        with mock.patch.object(client, "request_json", return_value=(204, {})) as req_mock:
            client.dispatch_workflow("ios-unsigned.yml", "master", "0.3.0")
        req_mock.assert_called_once_with(
            "POST",
            "/repos/org/repo/actions/workflows/ios-unsigned.yml/dispatches",
            {"ref": "master", "inputs": {"version": "0.3.0"}, "return_run_details": True},
        )

        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            art_zip = t / "win_tpl.zip"
            with zipfile.ZipFile(art_zip, "w") as zf:
                zf.writestr("windows_release_x86_64.exe", b"MZ_CUSTOM_TPL")

            fake_client = mock.Mock()
            fake_client.repo = "org/repo"
            fake_client.list_workflow_runs.return_value = [{"id": 77, "conclusion": "success"}]
            fake_client.list_run_artifacts.return_value = [
                {
                    "name": "lwsmf-custom-template-windows-x86_64",
                    "archive_download_url": "https://example/win_tpl.zip",
                    "size_in_bytes": 13,
                    "digest": "sha256:" + hashlib.sha256(art_zip.read_bytes()).hexdigest(),
                }
            ]
            fake_client.download_file.side_effect = lambda _url, dest: shutil.copy2(art_zip, dest)

            out_root = t / "templates"
            downloaded, run_id = github_ios_ci.fetch_latest_custom_templates(
                fake_client, out_root, platform="windows"
            )
            self.assertEqual(run_id, 77)
            self.assertEqual(downloaded["windows"], out_root / "windows/windows_release_x86_64.exe")
            self.assertEqual(downloaded["windows"].read_bytes(), b"MZ_CUSTOM_TPL")
            fake_client.list_run_artifacts.assert_called_once_with(77)

            # Partial .tmp file is cleaned up if extraction fails mid-write.
            fail_out = t / "fail_tpl"
            with mock.patch.object(github_ios_ci.shutil, "copyfileobj", side_effect=OSError("disk full")):
                with self.assertRaises(OSError):
                    github_ios_ci.extract_template_from_artifact_zip(
                        art_zip, "windows_release_x86_64.exe", fail_out
                    )
            self.assertFalse((fail_out / "windows_release_x86_64.exe.tmp").exists())

    def test_postprocess_android_apk_env_passwords_and_env_check_pillow(self) -> None:
        import builtins

        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            apk = t / "app.apk"
            ks = t / "rel.keystore"
            ks.write_bytes(b"ks")
            apk.write_bytes(b"stub")
            zipalign = t / "zipalign"
            apksigner = t / "apksigner.jar"
            zipalign.write_bytes(b"")
            apksigner.write_bytes(b"")

            with (
                mock.patch.dict(
                    os.environ,
                    {"LWSMF_ANDROID_KS_PASS": "env_ks_pw", "LWSMF_ANDROID_KEY_PASS": "env_key_pw"},
                    clear=True,
                ),
                mock.patch.object(postprocess_android_apk, "find_build_tools", return_value=(zipalign, apksigner)),
                mock.patch.object(postprocess_android_apk, "find_java", return_value="java"),
                mock.patch.object(postprocess_android_apk, "postprocess", return_value=0) as pp_mock,
            ):
                rc = postprocess_android_apk.main([str(apk), "--keystore", str(ks)])
            self.assertEqual(rc, 0)
            self.assertEqual(pp_mock.call_args.kwargs["ks_pass"], "env_ks_pw")
            self.assertEqual(pp_mock.call_args.kwargs["key_pass"], "env_key_pw")

            # Missing Pillow is reported as MISSING blocker in env_check.
            real_import = builtins.__import__

            def block_pil(name: str, *args: object, **kwargs: object) -> object:
                if name == "PIL" or name.startswith("PIL."):
                    raise ImportError("No module named 'PIL'")
                return real_import(name, *args, **kwargs)

            with (
                mock.patch.object(builtins, "__import__", side_effect=block_pil),
                mock.patch.object(env_check, "find_godot_bin", return_value="godot"),
                mock.patch.object(env_check, "godot_templates_dir", return_value=None),
                mock.patch.object(env_check, "find_dotnet_bin", return_value=None),
            ):
                rows, _ = env_check.check_environment(t, target="ios")
                by_label = {label: (status, detail) for status, label, detail in rows}
                self.assertEqual(by_label["python:Pillow"][0], "MISSING")
                self.assertIn("required", by_label["python:Pillow"][1])

    def test_release_audit_non_git_dir_and_workflow_script_hardening(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "tools").mkdir()
            (root / "tools/clean.py").write_text("print('ok')\n", encoding="utf-8")
            self.assertEqual(release_audit.repo_scan(root), [])
            leak_prefix = "C:" + "/Users/" + "alice/"
            (root / "tools/leak.py").write_text(f"PATH = '{leak_prefix}secret'\n", encoding="utf-8")
            leaks = release_audit.repo_scan(root)
            self.assertEqual(len(leaks), 1)

        ios_wf = (REPO_ROOT / ".github/workflows/ios-unsigned.yml").read_text(encoding="utf-8")
        tpl_wf = (REPO_ROOT / ".github/workflows/custom-templates.yml").read_text(encoding="utf-8")
        self.assertNotIn("github.event.inputs", ios_wf)
        self.assertNotIn("github.event.inputs", tpl_wf)
        self.assertIn("inputs.version", ios_wf)
        self.assertIn("inputs.platform", tpl_wf)
        self.assertIn("cache-hit", ios_wf)
        self.assertIn("cache-matched-key", ios_wf)
        self.assertIn("cache-hit", tpl_wf)
        self.assertIn("cache-matched-key", tpl_wf)

        and_py = (REPO_ROOT / "tools/release/android_packager.py").read_text(encoding="utf-8")
        common_py = (REPO_ROOT / "tools/release/common.py").read_text(encoding="utf-8")
        self.assertIn("normalize_cli_path", common_py)
        self.assertIn("to_godot_path", common_py)
        self.assertIn("from release.common import", and_py)
        self.assertIn('"android"', and_py)
        self.assertIn("custom Android release 2D Mono template is required", and_py)
        self.assertIn("LWSMF_ANDROID_KS_PASS", and_py)

        ios_py = (REPO_ROOT / "tools/release/ios_packager.py").read_text(encoding="utf-8")
        self.assertLess(
            ios_py.index("if delta and not lossless:"),
            ios_py.index('if platform.system() != "Darwin":'),
        )
        self.assertIn('"ios"', ios_py)
        self.assertIn("REQUIRED_PICKER_SYMBOLS", ios_py)

        rel_py = (REPO_ROOT / "tools/release/win_packager.py").read_text(encoding="utf-8")
        self.assertIn('"windows"', rel_py)
        self.assertIn("if media_pak_path is None and not (repo_root / \"work/all/media.pak\").is_file():", rel_py)
        self.assertIn('media_pak_path if media_pak_path is not None else repo_root / "work/all/media.pak"', rel_py)
        self.assertIn('setup_exe = repo_root / "dist" / f"{setup_base}.exe"', rel_py)

    def test_package_ios_local_network_plist_and_entitlement_guards(self) -> None:
        from release import ios_packager

        ios_py = (REPO_ROOT / "tools/release/ios_packager.py").read_text(encoding="utf-8")
        self.assertIn('"Network"', ios_py)
        self.assertIn("lwsmf_ios_trigger_local_network_privacy_alert", ios_py)
        self.assertIn("lwsmf_ios_get_classified_lan_ips", ios_py)
        self.assertIn("lwsmf_ios_get_max_refresh_rate_hz", ios_py)
        self.assertIn('"900"', ios_py)

        presets_text = (REPO_ROOT / "godot/export_presets.cfg").read_text(encoding="utf-8")
        self.assertNotIn("NSAllowsArbitraryLoads", presets_text)
        self.assertNotIn("com.apple.developer.networking.multicast", presets_text)

        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            app_dir = t / "Lwsmf"
            app_dir.mkdir()
            info_plist = app_dir / "Info.plist"
            info_plist.write_bytes(plistlib.dumps({"CFBundleIdentifier": "com.lwsmf.remake"}, fmt=plistlib.FMT_XML))
            priv_stage = t / ".generated_PrivacyInfo.xcprivacy"

            ios_packager.patch_info_plists_and_privacy(t, priv_stage)

            patched = plistlib.loads(info_plist.read_bytes())
            self.assertEqual(
                patched.get("NSLocalNetworkUsageDescription"),
                "用于在局域网内启动临时存档传输服务，供您的电脑或其他设备扫码导入导出游戏存档。",
            )
            self.assertIs(patched.get("CADisableMinimumFrameDurationOnPhone"), True)
            self.assertNotIn("NSAppTransportSecurity", patched)
            utis = {u["UTTypeIdentifier"]: u for u in patched["UTExportedTypeDeclarations"]}
            self.assertEqual(utis["com.lwsmf.remake.wolf-save"]["UTTypeConformsTo"], ["public.data"])
            self.assertEqual(utis["com.lwsmf.remake.hbox-save"]["UTTypeConformsTo"], ["public.data"])

            # Post-build verification passes on clean app bundle.
            built_app = t / "Built/Lwsmf.app"
            built_app.mkdir(parents=True)
            (built_app / "Info.plist").write_bytes(info_plist.read_bytes())
            ios_packager.verify_app_security(built_app, t)

            # Forbidden NSAllowsArbitraryLoads=True must fail patcher.
            bad_plist = t / "Bad/Info.plist"
            bad_plist.parent.mkdir()
            bad_plist.write_bytes(
                plistlib.dumps({"NSAppTransportSecurity": {"NSAllowsArbitraryLoads": True}}, fmt=plistlib.FMT_XML)
            )
            with self.assertRaises(RuntimeError):
                ios_packager.patch_info_plists_and_privacy(bad_plist.parent, priv_stage)

            # Forbidden multicast entitlement must fail post-build verification.
            ent_file = t / "Lwsmf.entitlements"
            ent_file.write_bytes(
                plistlib.dumps({"com.apple.developer.networking.multicast": True}, fmt=plistlib.FMT_XML)
            )
            with self.assertRaises(RuntimeError):
                ios_packager.verify_app_security(built_app, t)

    def test_export_preset_unset_and_android_sdk_override_guards(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            cfg = Path(tmp) / "export_presets.cfg"
            cfg.write_text(
                '[preset.1]\nname="Android"\nplatform="Android"\n\n'
                '[preset.1.options]\n'
                'gradle_build/use_gradle_build=false\n'
                'gradle_build/min_sdk=24\n'
                'gradle_build/target_sdk=36\n'
                'keystore/debug="/tmp/debug.keystore"\n',
                encoding="utf-8",
            )
            rc = export_preset_template.main(
                [
                    "--preset-file",
                    str(cfg),
                    "--preset",
                    "Android",
                    "--unset",
                    "gradle_build/min_sdk",
                    "--unset",
                    "gradle_build/target_sdk",
                ]
            )
            self.assertEqual(rc, 0)
            after = cfg.read_text(encoding="utf-8")
            self.assertNotIn("gradle_build/min_sdk=", after)
            self.assertNotIn("gradle_build/target_sdk=", after)
            self.assertIn("gradle_build/use_gradle_build=false\n", after)
            self.assertIn('keystore/debug="/tmp/debug.keystore"\n', after)

            # Idempotent when keys are already absent.
            rc2 = export_preset_template.main(
                [
                    "--preset-file",
                    str(cfg),
                    "--preset",
                    "Android",
                    "--unset",
                    "gradle_build/min_sdk",
                    "--unset",
                    "gradle_build/target_sdk",
                ]
            )
            self.assertEqual(rc2, 0)
            self.assertEqual(cfg.read_text(encoding="utf-8"), after)

        presets = env_check.parse_export_presets(REPO_ROOT / "godot/export_presets.cfg")
        android_opts = presets["Android"]
        if str(android_opts.get("gradle_build/use_gradle_build", "")).lower() == "false":
            self.assertNotIn("gradle_build/min_sdk", android_opts)
            self.assertNotIn("gradle_build/target_sdk", android_opts)

        and_py = (REPO_ROOT / "tools/release/android_packager.py").read_text(encoding="utf-8")
        self.assertIn("gradle_build/use_gradle_build=true", and_py)
        self.assertIn("gradle_build/min_sdk=24", and_py)
        self.assertIn("gradle_build/target_sdk=36", and_py)

    def test_release_tui_android_gradle_build_option(self) -> None:
        import io as _io

        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            cfg_file = t / "cfg.json"
            legacy_cfg_file = t / "legacy_cfg.json"
            legacy_cfg_file.write_text(
                json.dumps({"version": "0.1.0", "android_gradle_build": False}) + "\n",
                encoding="utf-8",
            )

            ks_file = t / "release.keystore"
            ks_file.write_bytes(b"ks")
            default_cfg = release_tui.ReleaseConfig(android_keystore=str(ks_file), android_ks_pass="pw")
            self.assertEqual(
                release_tui.android_track_label(default_cfg),
                "Gradle + LwsmfAndroidImporter v2 插件",
            )
            self.assertEqual(release_tui.load_config(legacy_cfg_file).version, "0.1.0")
            release_tui.save_config(default_cfg, cfg_file)
            self.assertNotIn("android_gradle_build", json.loads(cfg_file.read_text(encoding="utf-8")))

            win_tpl = t / "windows_release_x86_64.exe"
            and_tpl = t / "android_release.apk"
            for f in (win_tpl, and_tpl):
                f.write_bytes(b"stub")

            fake_env = {
                "bash": "bash",
                "godot": "/fake/godot",
                "templates_dir": t,
                "dotnet_win": "/fake/dotnet8",
                "dotnet_win_vers": ["8.0.428"],
                "dotnet_android": "/fake/dotnet9",
                "dotnet_android_vers": ["9.0.321"],
                "java": "/fake/java",
                "keytool": "/fake/keytool",
                "android_sdk": "/fake/sdk",
                "debug_keystore": True,
                "iscc": t / "ISCC.exe",
                "chinese_isl": t / "ChineseSimplified.isl",
                "custom_templates": {"windows": win_tpl, "android": and_tpl, "ios": None},
                "publish_dir": t / "_publish",
                "publish_present": list(release_tui.PUBLISH_FILES),
                "publish_missing": [],
                "ios_icon_path": None,
                "media_pak": {"exists": True, "bytes": 1024, "entries": 10, "has_mapchip": False, "error": ""},
                "game_data_ok": True,
                "projects_ok": True,
                "font_path": t / "Lolita.ttf",
                "loose_media_ready": True,
                "pillow_ok": True,
                "ios_engine_ipas": [],
                "github_repo": "owner/repo",
                "github_branch": "master",
                "github_token_sources": [],
                "git": {"branch": "master", "commit": "abc123", "dirty": 0},
            }

            clean_proxy_env = {
                k: v
                for k, v in os.environ.items()
                if k.upper() not in ("HTTP_PROXY", "HTTPS_PROXY")
            }
            with mock.patch.dict(os.environ, clean_proxy_env, clear=True):
                with mock.patch.object(
                    release_tui.urllib.request,
                    "getproxies",
                    return_value={"http": "127.0.0.1:18888", "https": "https://proxy.example:8443"},
                ):
                    default_cmd, default_env, _ = release_tui.build_platform_plan("android", default_cfg, fake_env, REPO_ROOT)
                    self.assertIn("--gradle-build", default_cmd)
                    self.assertEqual(default_env["HTTP_PROXY"], "http://127.0.0.1:18888")
                    self.assertEqual(default_env["http_proxy"], "http://127.0.0.1:18888")
                    self.assertEqual(default_env["HTTPS_PROXY"], "https://proxy.example:8443")
                    self.assertEqual(default_env["https_proxy"], "https://proxy.example:8443")
                    self.assertEqual(release_tui.validate_target_readiness("android", default_cfg, fake_env), [])

                with mock.patch.object(release_tui.urllib.request, "getproxies", return_value={}):
                    _, no_proxy_env, _ = release_tui.build_platform_plan("android", default_cfg, fake_env, REPO_ROOT)
                    self.assertNotIn("HTTP_PROXY", no_proxy_env)
                    self.assertNotIn("HTTPS_PROXY", no_proxy_env)

            with mock.patch.dict(
                os.environ,
                {"HTTP_PROXY": "http://explicit:9000", "HTTPS_PROXY": "http://explicit-s:9001"},
                clear=False,
            ):
                with mock.patch.object(
                    release_tui.urllib.request,
                    "getproxies",
                    return_value={"http": "http://sys:1111", "https": "http://sys:2222"},
                ):
                    _, explicit_env, _ = release_tui.build_platform_plan("android", default_cfg, fake_env, REPO_ROOT)
                    self.assertNotIn("HTTP_PROXY", explicit_env)
                    self.assertNotIn("HTTPS_PROXY", explicit_env)

            win_cmd, _, _ = release_tui.build_platform_plan("windows", default_cfg, fake_env, REPO_ROOT)
            self.assertNotIn("--gradle-build", win_cmd)

            no_sdk_env = dict(fake_env)
            no_sdk_env["android_sdk"] = None
            self.assertTrue(
                any("Android SDK" in b for b in release_tui.validate_target_readiness("android", default_cfg, no_sdk_env))
            )

            out_default = _io.StringIO()
            with (
                mock.patch.dict(os.environ, clean_proxy_env, clear=True),
                mock.patch.object(release_tui, "CONFIG_PATH", t / "fresh_cfg.json"),
                mock.patch.object(release_tui, "collect_environment", return_value=fake_env),
                mock.patch.object(release_tui.urllib.request, "getproxies", return_value={}),
                mock.patch.object(sys, "stdout", out_default),
            ):
                self.assertEqual(release_tui.main(["--build", "android", "--plan"]), 0)
            self.assertIn("Gradle + LwsmfAndroidImporter v2 插件", out_default.getvalue())
            self.assertIn("--gradle-build", out_default.getvalue())

    def test_export_preset_set_from_env_and_missing_env_fails(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            cfg = t / "export_presets.cfg"
            cfg.write_text(
                '[preset.1]\n\nname="Android"\n\n[preset.1.options]\n\nkeystore/release_password=""\n',
                encoding="utf-8",
            )
            with mock.patch.dict(os.environ, {"LWSMF_TEST_PASS": 's3cr"et\\1'}, clear=False):
                self.assertEqual(
                    export_preset_template.main(
                        [
                            "--preset-file",
                            str(cfg),
                            "--preset",
                            "Android",
                            "--set-from-env",
                            "keystore/release_password=LWSMF_TEST_PASS",
                        ]
                    ),
                    0,
                )
            text = cfg.read_text(encoding="utf-8")
            self.assertIn('keystore/release_password="s3cr\\"et\\\\1"', text)

            with mock.patch.dict(os.environ, {}, clear=False):
                os.environ.pop("LWSMF_MISSING_ENV_VAR", None)
                with self.assertRaises(SystemExit) as cm:
                    export_preset_template.main(
                        [
                            "--preset-file",
                            str(cfg),
                            "--preset",
                            "Android",
                            "--set-from-env",
                            "keystore/release_password=LWSMF_MISSING_ENV_VAR",
                        ]
                    )
                self.assertEqual(cm.exception.code, 1)

    def test_ios_inject_data_merges_systemfile_in_copy_mode(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            gd, wa = _make_fake_payload(t, include_font=True)
            sysfile_dir = wa / "SystemFile"
            sysfile_dir.mkdir(parents=True, exist_ok=True)
            overlay_bytes = b"COPY_MODE_OVERLAY"
            (sysfile_dir / "ExtraOverlay.png").write_bytes(overlay_bytes)

            ipa_in = t / "engine.ipa"
            ipa_out = t / "full.ipa"
            _build_synthetic_ipa(ipa_in)

            ios_inject_data.inject(
                ipa=ipa_in,
                game_data_dir=gd,
                work_all_dir=wa,
                output=ipa_out,
                media_pak_override=None,
                font=None,
                force=True,
                dry_run=False,
                use_lossless=False,
            )

            with zipfile.ZipFile(ipa_out, "r") as zf:
                extracted_pak = t / "extracted_media.pak"
                extracted_pak.write_bytes(zf.read("Payload/Lwsmf.app/work/all/media.pak"))
            entries = {name: data for name, data in pack_media.read_pak_entries(extracted_pak)}
            self.assertEqual(entries.get("SystemFile/ExtraOverlay.png"), overlay_bytes)

    def test_ios_inject_data_delta_requires_lossless_and_passes_flag(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            gd, wa = _make_fake_payload(t, include_font=True)
            ipa_in = t / "engine.ipa"
            ipa_out = t / "full.ipa"
            _build_synthetic_ipa(ipa_in)

            with self.assertRaises(SystemExit) as cm:
                ios_inject_data.main(
                    [
                        str(ipa_in),
                        "--game-data",
                        str(gd),
                        "--work-all",
                        str(wa),
                        "--out",
                        str(ipa_out),
                        "--force",
                        "--delta",
                    ]
                )
            self.assertEqual(cm.exception.code, 1)

            seen_pack_args: list[list[str]] = []
            orig_pack_main = pack_media.main

            def capture_pack_main(argv: list[str] | None = None) -> int:
                assert argv is not None
                seen_pack_args.append(list(argv))
                return orig_pack_main(argv)

            with mock.patch.object(ios_inject_data.pack_media, "main", side_effect=capture_pack_main):
                ios_inject_data.inject(
                    ipa=ipa_in,
                    game_data_dir=gd,
                    work_all_dir=wa,
                    output=ipa_out,
                    media_pak_override=None,
                    font=None,
                    force=True,
                    dry_run=False,
                    use_lossless=True,
                    use_delta=True,
                )
            self.assertEqual(len(seen_pack_args), 1)
            self.assertIn("--lossless", seen_pack_args[0])
            self.assertIn("--delta", seen_pack_args[0])

    def test_lib_release_common_and_packaging_hardening_guards(self) -> None:
        bash_bin = shutil.which("bash")
        if bash_bin:
            common_posix = (REPO_ROOT / "tools/lib_release_common.sh").as_posix()
            with tempfile.TemporaryDirectory() as tmp:
                t = Path(tmp)
                good_log = t / "good.log"
                good_log.write_text("Exporting project...\n[ DONE ] export\n", encoding="utf-8")
                bad_log = t / "bad.log"
                bad_log.write_text("ERROR: Project export for preset \"Android\" failed\n", encoding="utf-8")
                proc = subprocess.run(
                    [
                        bash_bin,
                        "-c",
                        (
                            f'ROOT="{REPO_ROOT.as_posix()}"\n'
                            f'source "{common_posix}"\n'
                            'printf "POSIX=%s\\n" "$(to_posix_path "C:\\\\Temp\\\\a.txt")"\n'
                            'printf "WIN=%s\\n" "$(to_win_path "/d/Build/app.apk")"\n'
                            f'check_godot_export_log_fatal "{good_log.as_posix()}" "good" && echo GOOD_OK\n'
                            f'! check_godot_export_log_fatal "{bad_log.as_posix()}" "bad" && echo BAD_CAUGHT\n'
                        ),
                    ],
                    capture_output=True,
                    text=True,
                    encoding="utf-8",
                    check=True,
                )
                self.assertIn("POSIX=/c/Temp/a.txt", proc.stdout)
                self.assertIn("WIN=D:/Build/app.apk", proc.stdout)
                self.assertIn("GOOD_OK", proc.stdout)
                self.assertIn("BAD_CAUGHT", proc.stdout)

        and_py = (REPO_ROOT / "tools/release/android_packager.py").read_text(encoding="utf-8")
        ios_py = (REPO_ROOT / "tools/release/ios_packager.py").read_text(encoding="utf-8")
        rel_py = (REPO_ROOT / "tools/release/win_packager.py").read_text(encoding="utf-8")
        for script in (and_py, ios_py, rel_py):
            self.assertIn("from release.common import", script)
            self.assertIn("temp_solution", script)
            self.assertIn("check_godot_export_log_fatal", script)

        self.assertIn("android_build_bak", and_py)
        self.assertIn("--set-from-env", and_py)
        self.assertIn("package/signed=false", and_py)
        self.assertIn("ShareTrampolineActivity", and_py)
        self.assertIn("android:screenOrientation", and_py)
        self.assertIn("building true-lossless media.pak for Android (delta=true)", and_py)
        self.assertNotIn("not found in --debug mode; falling back to placeholder icons", and_py)
        self.assertIn("not found in --release mode", and_py)

        self.assertIn("backup_files((preset_file,))", ios_py)
        self.assertIn("--media-pak", ios_py)

        gitignore_text = (REPO_ROOT / ".gitignore").read_text(encoding="utf-8")
        self.assertIn("/godot/android/", gitignore_text)
        self.assertIn("/godot/Lwsmf.sln", gitignore_text)
        self.assertIn("/godot/Lwsmf.slnx", gitignore_text)
        self.assertIn("/tools/local_privacy_patterns.txt", gitignore_text)
        self.assertNotIn("/tools/smoke/target/", gitignore_text)
        self.assertNotIn("/tools/wgpusmoke/target/", gitignore_text)

        self.assertFalse((REPO_ROOT / "tools/copyright_audit.py").exists())
        for rel_dev in ("tools/dev/env.sh", "tools/dev/env.ps1", "tools/dev/setpath.ps1"):
            self.assertTrue((REPO_ROOT / rel_dev).is_file())
        self.assertIn('/../.."', (REPO_ROOT / "tools/dev/env.sh").read_text(encoding="utf-8"))
        self.assertIn("Split-Path -Parent $T", (REPO_ROOT / "tools/dev/env.ps1").read_text(encoding="utf-8"))

        convert_bat = (REPO_ROOT / "converter/convert.bat").read_text(encoding="utf-8")
        self.assertIn("sys.version_info >= (3, 10)", convert_bat)
        self.assertIn("Microsoft Store", convert_bat)

    def test_github_ios_ci_split_dispatch_and_wait_modes(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            out_dir = Path(tmp)
            fake_ipa = out_dir / "LWSMF-0.1.2-ios-arm64.ipa"
            fake_ipa.write_bytes(b"PK\x03\x04")
            client = mock.Mock()
            client.repo = "owner/repo"
            client.canonicalize_repo.return_value = "owner/repo"
            client.list_workflow_runs.return_value = [{"id": 100, "head_branch": "master"}]
            client.dispatch_workflow.return_value = {"workflow_run_id": 101, "html_url": "https://example.invalid/run/101"}
            client.request_json.side_effect = [
                (200, {"id": 101, "status": "in_progress", "conclusion": None, "html_url": "https://example.invalid/run/101"}),
                (200, {"id": 101, "status": "completed", "conclusion": "success", "html_url": "https://example.invalid/run/101"}),
            ]
            with (
                mock.patch.object(github_ios_ci.time, "sleep"),
                mock.patch.object(github_ios_ci, "download_run_ipa", return_value=fake_ipa) as dl_mock,
            ):
                rid, url = github_ios_ci.dispatch_ios_ipa_run(client, "master", "0.1.2", poll_interval=5, timeout_seconds=30)
                self.assertEqual(rid, 101)
                self.assertEqual(url, "https://example.invalid/run/101")
                client.dispatch_workflow.assert_called_once()

                got_ipa, waited_rid = github_ios_ci.wait_and_download_ios_ipa(
                    client, rid, "0.1.2", out_dir, poll_interval=5, timeout_seconds=60
                )
                self.assertEqual(got_ipa, fake_ipa)
                self.assertEqual(waited_rid, 101)
                dl_mock.assert_called_once_with(client, 101, "0.1.2", out_dir)

            with (
                mock.patch.object(github_ios_ci, "detect_git_repo_and_branch", return_value=("owner/repo", "master")),
                mock.patch.object(github_ios_ci, "select_working_client", return_value=(client, "env")),
            ):
                rc_bad = github_ios_ci.main(["--wait-run-id", "0", "--version", "0.1.2"])
                self.assertEqual(rc_bad, 2)

    def test_rayburst_downloader_bypasses_system_proxy(self) -> None:
        from http.server import BaseHTTPRequestHandler, HTTPServer
        import threading

        seen_paths: list[str] = []

        class _Handler(BaseHTTPRequestHandler):
            def log_message(self, format: str, *args: object) -> None:
                return

            def do_GET(self) -> None:
                seen_paths.append(self.path)
                body = json.dumps({"product": "rayburst"}).encode("utf-8")
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)

            def do_POST(self) -> None:
                seen_paths.append(self.path)
                length = int(self.headers.get("Content-Length", "0"))
                _ = self.rfile.read(length)
                body = json.dumps({"jsonrpc": "2.0", "id": "lwsmf", "result": {"version": "1.37"}}).encode("utf-8")
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)

        server = HTTPServer(("127.0.0.1", 0), _Handler)
        port = server.server_address[1]
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        try:
            proxy_env = {
                "HTTP_PROXY": "http://127.0.0.1:9",
                "http_proxy": "http://127.0.0.1:9",
                "HTTPS_PROXY": "http://127.0.0.1:9",
                "https_proxy": "http://127.0.0.1:9",
            }
            with mock.patch.dict(os.environ, proxy_env, clear=False):
                cfg = github_ios_ci.RayBurstConfig(
                    host="127.0.0.1",
                    port=port,
                    rpc_port=port,
                    secret="ext-secret-123",
                    rpc_secret="rpc-secret-456",
                )
                dl = github_ios_ci.RayBurstDownloader(cfg)
                caps = dl.check_capabilities()
                self.assertEqual(caps.get("product"), "rayburst")
                ver = dl._rpc_call("aria2.getVersion", [])
                self.assertEqual(ver, {"version": "1.37"})
            self.assertEqual(seen_paths, ["/downloads/capabilities", "/jsonrpc"])
        finally:
            server.shutdown()
            server.server_close()

    def test_android_packager_safe_extract_zip_rejects_unsafe_members(self) -> None:
        from release import android_packager

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            dest = root / "out"
            dest.mkdir()

            bad_trav = root / "trav.zip"
            with zipfile.ZipFile(bad_trav, "w") as zf:
                zf.writestr("../escape.txt", "boom")
            with self.assertRaises(RuntimeError):
                android_packager._safe_extract_zip(bad_trav, dest)

            bad_sym = root / "sym.zip"
            with zipfile.ZipFile(bad_sym, "w") as zf:
                info = zipfile.ZipInfo("link.txt")
                info.external_attr = (0o120777 << 16)
                zf.writestr(info, "/etc/passwd")
            with self.assertRaises(RuntimeError):
                android_packager._safe_extract_zip(bad_sym, dest)

            good_zip = root / "good.zip"
            with zipfile.ZipFile(good_zip, "w") as zf:
                zf.writestr("sub/ok.txt", "hello")
            android_packager._safe_extract_zip(good_zip, dest)
            self.assertEqual((dest / "sub/ok.txt").read_text(encoding="utf-8"), "hello")

    def test_android_manifest_narrows_view_intent_and_ios_picker_guards(self) -> None:
        import xml.etree.ElementTree as ET

        manifest_path = (
            REPO_ROOT / "godot/addons/lwsmf_android_importer/android_plugin/src/main/AndroidManifest.xml"
        )
        root = ET.fromstring(manifest_path.read_text(encoding="utf-8"))
        ns = {"android": "http://schemas.android.com/apk/res/android"}
        view_filters = []
        send_filters = []
        for filt in root.findall(".//activity/intent-filter"):
            actions = {a.attrib.get(f"{{{ns['android']}}}name") for a in filt.findall("action")}
            if "android.intent.action.VIEW" in actions:
                view_filters.append(filt)
            if "android.intent.action.SEND" in actions or "android.intent.action.SEND_MULTIPLE" in actions:
                send_filters.append(filt)
        self.assertEqual(len(view_filters), 1)
        view_cats = {c.attrib.get(f"{{{ns['android']}}}name") for c in view_filters[0].findall("category")}
        view_mimes = {
            d.attrib.get(f"{{{ns['android']}}}mimeType")
            for d in view_filters[0].findall("data")
            if f"{{{ns['android']}}}mimeType" in d.attrib
        }
        view_schemes = {
            d.attrib.get(f"{{{ns['android']}}}scheme")
            for d in view_filters[0].findall("data")
            if f"{{{ns['android']}}}scheme" in d.attrib
        }
        self.assertNotIn("file", view_schemes)
        self.assertIn("content", view_schemes)
        self.assertNotIn("android.intent.category.BROWSABLE", view_cats)
        self.assertNotIn("*/*", view_mimes)
        self.assertIn("application/zip", view_mimes)
        self.assertIn("application/json", view_mimes)
        self.assertIn("application/octet-stream", view_mimes)
        self.assertEqual(len(send_filters), 2)
        for sf in send_filters:
            sf_mimes = {d.attrib.get(f"{{{ns['android']}}}mimeType") for d in sf.findall("data")}
            self.assertNotIn("*/*", sf_mimes)
            self.assertIn("application/zip", sf_mimes)
            self.assertIn("application/x-zip-compressed", sf_mimes)
            self.assertIn("application/json", sf_mimes)
            self.assertIn("application/octet-stream", sf_mimes)
            self.assertIn("text/plain", sf_mimes)

        mm_text = (REPO_ROOT / "godot/platform/ios/LwsmfIosFilePicker.mm").read_text(encoding="utf-8")
        self.assertIn("picker presentation timed out or was dismissed before appearing", mm_text)
        self.assertIn("if (!sInitialReady)", mm_text)
        self.assertIn("sLastWifiIfs = [wifi copy];", mm_text)
        self.assertIn("sLastWiredIfs = [wired copy];", mm_text)

    def test_ios_inject_data_rejects_symlinks_in_systemfile_overlay(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            gd = t / "game_data"
            wa = t / "work/all"
            gd.mkdir(parents=True)
            wa.mkdir(parents=True)
            for name in ios_inject_data.GAME_DATA_FILES:
                (gd / name).write_text("{}", encoding="utf-8")
            (wa / "BasicData").mkdir(parents=True)
            for name in ios_inject_data.PROJECT_FILES:
                (wa / "BasicData" / name).write_bytes(b"proj")
            pack_media.write_pak([("Lolita.ttf", b"TTF")], wa / "media.pak")

            ipa = t / "in.ipa"
            with zipfile.ZipFile(ipa, "w") as zf:
                zf.writestr(
                    "Payload/Lwsmf.app/Info.plist",
                    plistlib.dumps(
                        {
                            "CFBundleExecutable": "Lwsmf",
                            "CFBundleShortVersionString": "0.1.2",
                            "CFBundleVersion": "102",
                        },
                        fmt=plistlib.FMT_BINARY,
                    ),
                )
                zf.writestr("Payload/Lwsmf.app/Lwsmf", b"\xcf\xfa\xed\xfe\x0c\x00\x00\x01engine")
                zf.writestr("Payload/Lwsmf.app/Lwsmf.pck", b"GDPC\x02\x00\x00\x00")
                zf.writestr(
                    f"Payload/Lwsmf.app/{ios_inject_data.CUSTOM_TEMPLATE_MARKER_NAME}",
                    ios_inject_data.CUSTOM_TEMPLATE_MARKER_CONTENT,
                )

            outside = t / "secret.txt"
            outside.write_text("secret", encoding="utf-8")
            sysfile_dir = wa / "SystemFile"
            sysfile_dir.mkdir(parents=True)
            link_path = sysfile_dir / "escape.png"
            try:
                link_path.symlink_to(outside)
            except OSError:
                # Windows without Developer Mode may disallow real symlinks; mock Path.is_symlink.
                real_file = sysfile_dir / "escape.png"
                real_file.write_bytes(b"x")
                orig_is_symlink = Path.is_symlink

                def _fake_is_symlink(p: Path) -> bool:
                    return p.name == "escape.png" or orig_is_symlink(p)

                with mock.patch.object(Path, "is_symlink", autospec=True, side_effect=_fake_is_symlink):
                    with self.assertRaises(SystemExit):
                        ios_inject_data.inject(ipa, gd, wa, t / "out.ipa", None, None, True)
                return

            with self.assertRaises(SystemExit):
                ios_inject_data.inject(ipa, gd, wa, t / "out.ipa", None, None, True)

    def test_android_stage_single_pass_brotli_and_atomic_replace(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            gd, wa = _make_fake_payload(t / "src")
            dest = t / "stage_out"
            dest.mkdir()
            sentinel = dest / "keep_on_error.txt"
            sentinel.write_text("old", encoding="utf-8")

            items = android_data.collect_plan(gd, wa)
            expected_digest = android_data.payload_digest(items, use_brotli=True)

            with mock.patch.object(
                android_data.brotli_json,
                "compress_bytes",
                wraps=android_data.brotli_json.compress_bytes,
            ) as comp_mock:
                rc = android_data.main(
                    [
                        "stage",
                        "--game-data",
                        str(gd),
                        "--work-all",
                        str(wa),
                        "--dest",
                        str(dest),
                        "--version",
                        "0.1.2",
                        "--brotli",
                        "--allow-temp",
                    ]
                )
            self.assertEqual(rc, 0)
            self.assertEqual(comp_mock.call_count, 3)
            manifest = json.loads((dest / android_data.MANIFEST_FILENAME).read_text(encoding="utf-8"))
            self.assertEqual(manifest["payload_digest"], expected_digest)
            self.assertFalse(sentinel.exists())

            # Failure during staging leaves previous destination untouched and removes temp staging dir.
            keep_file = dest / "previous.txt"
            keep_file.write_text("intact", encoding="utf-8")
            with mock.patch.object(android_data.brotli_json, "compress_bytes", side_effect=RuntimeError("boom")):
                with self.assertRaises(RuntimeError):
                    android_data.main(
                        [
                            "stage",
                            "--game-data",
                            str(gd),
                            "--work-all",
                            str(wa),
                            "--dest",
                            str(dest),
                            "--version",
                            "0.1.3",
                            "--brotli",
                            "--allow-temp",
                        ]
                    )
            self.assertTrue(keep_file.is_file())
            self.assertEqual([p.name for p in t.iterdir() if p.name.startswith(".stage_out.")], [])

    def test_android_postprocess_deletes_intermediates_promptly(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            apk = t / "app.apk"
            keystore = t / "debug.keystore"
            keystore.write_bytes(b"ks")
            with zipfile.ZipFile(apk, "w") as zf:
                zf.writestr("AndroidManifest.xml", b"manifest")
                zf.writestr("classes.dex", b"dex")
                zf.writestr("lib/arm64-v8a/libmonosgen-2.0.so", b"\x7fELF", compress_type=zipfile.ZIP_STORED)
                zf.writestr(postprocess_android_apk.MEDIA_ENTRY, b"WOLFMPK1", compress_type=zipfile.ZIP_STORED)

            zipalign = t / "zipalign"
            apksigner_jar = t / "apksigner.jar"
            zipalign.write_bytes(b"")
            apksigner_jar.write_bytes(b"")
            observed: dict[str, bool] = {}

            def fake_run(command: list[str], **_kwargs: object) -> subprocess.CompletedProcess[str]:
                if "-f" in command:
                    shutil.copy2(command[-2], command[-1])
                elif "sign" in command:
                    work_dir = Path(command[-1]).parent
                    observed["stripped_exists_at_sign"] = (work_dir / "stripped.apk").exists()
                    shutil.copy2(command[-1], command[-2])
                elif "verify" in command:
                    work_dir = Path(command[-1]).parent
                    observed["aligned_exists_at_verify"] = (work_dir / "aligned.apk").exists()
                return subprocess.CompletedProcess(command, 0, "", "")

            with mock.patch.object(postprocess_android_apk.subprocess, "run", side_effect=fake_run):
                rc = postprocess_android_apk.postprocess(
                    apk=apk,
                    keystore=keystore,
                    ks_user="androiddebugkey",
                    ks_pass="android",
                    key_pass=None,
                    java="java",
                    zipalign=zipalign,
                    apksigner_jar=apksigner_jar,
                )
            self.assertEqual(rc, 0)
            self.assertFalse(observed["stripped_exists_at_sign"])
            self.assertFalse(observed["aligned_exists_at_verify"])

    def test_ios_validate_custom_engine_ipa_streams_pck_and_catches_split_marker(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            ipa = Path(tmp) / "split.ipa"
            chunk = ios_inject_data.STREAM_CHUNK_BYTES
            marker = b"addons/godot_ai/"
            prefix = b"GDPC" + b"\x00" * (chunk - 4 - 5)
            pck = prefix + marker + b"\x00" * 64
            with zipfile.ZipFile(ipa, "w", compression=zipfile.ZIP_STORED) as zf:
                zf.writestr("Payload/Lwsmf.app/lwsmf_template.txt", ios_inject_data.CUSTOM_TEMPLATE_MARKER_CONTENT)
                zf.writestr("Payload/Lwsmf.app/Lwsmf.pck", pck)

            orig_read = zipfile.ZipFile.read

            def guarded_read(self_zf: zipfile.ZipFile, name: str | zipfile.ZipInfo, pwd: bytes | None = None) -> bytes:
                arcname = name.filename if isinstance(name, zipfile.ZipInfo) else name
                if arcname.endswith("Lwsmf.pck"):
                    raise AssertionError("validate_custom_engine_ipa must stream Lwsmf.pck instead of calling zf.read()")
                return orig_read(self_zf, name, pwd)

            with mock.patch.object(zipfile.ZipFile, "read", autospec=True, side_effect=guarded_read):
                issues = ios_inject_data.validate_custom_engine_ipa(ipa)
            self.assertTrue(any("addons/godot_ai/" in issue for issue in issues), issues)

    def test_ios_validate_custom_engine_ipa_requires_single_app_and_macho_executable(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            valid_plist = plistlib.dumps(
                {
                    "CFBundleExecutable": "Lwsmf",
                    "CFBundleShortVersionString": "0.1.2",
                    "CFBundleVersion": "102",
                },
                fmt=plistlib.FMT_BINARY,
            )
            macho_arm64 = b"\xcf\xfa\xed\xfe\x0c\x00\x00\x01engine"

            def _make(name: str, entries: dict[str, bytes]) -> Path:
                p = t / name
                with zipfile.ZipFile(p, "w") as zf:
                    for arc, data in entries.items():
                        zf.writestr(arc, data)
                return p

            zero_app = _make("zero.ipa", {"Payload/readme.txt": b"hi"})
            self.assertTrue(
                any("exactly one Payload/*.app" in msg for msg in ios_inject_data.validate_custom_engine_ipa(zero_app))
            )

            two_apps = _make(
                "two.ipa",
                {
                    "Payload/A.app/Info.plist": valid_plist,
                    "Payload/A.app/Lwsmf": macho_arm64,
                    "Payload/B.app/Info.plist": valid_plist,
                    "Payload/B.app/Lwsmf": macho_arm64,
                },
            )
            self.assertTrue(
                any("exactly one Payload/*.app" in msg for msg in ios_inject_data.validate_custom_engine_ipa(two_apps))
            )

            missing_exec = _make(
                "no_exec.ipa",
                {
                    "Payload/Lwsmf.app/Info.plist": valid_plist,
                    "Payload/Lwsmf.app/Lwsmf.pck": b"GDPC\x02\x00\x00\x00",
                    f"Payload/Lwsmf.app/{ios_inject_data.CUSTOM_TEMPLATE_MARKER_NAME}": ios_inject_data.CUSTOM_TEMPLATE_MARKER_CONTENT,
                },
            )
            self.assertTrue(
                any("executable is missing" in msg for msg in ios_inject_data.validate_custom_engine_ipa(missing_exec))
            )

            non_macho = _make(
                "bad_magic.ipa",
                {
                    "Payload/Lwsmf.app/Info.plist": valid_plist,
                    "Payload/Lwsmf.app/Lwsmf": b"NOT_A_MACHO_BINARY",
                    "Payload/Lwsmf.app/Lwsmf.pck": b"GDPC\x02\x00\x00\x00",
                    f"Payload/Lwsmf.app/{ios_inject_data.CUSTOM_TEMPLATE_MARKER_NAME}": ios_inject_data.CUSTOM_TEMPLATE_MARKER_CONTENT,
                },
            )
            self.assertTrue(
                any("not Mach-O" in msg for msg in ios_inject_data.validate_custom_engine_ipa(non_macho))
            )

            good_ipa = _make(
                "LWSMF-0.1.2-ios-arm64.ipa",
                {
                    "Payload/Lwsmf.app/Info.plist": valid_plist,
                    "Payload/Lwsmf.app/Lwsmf": macho_arm64,
                    "Payload/Lwsmf.app/Lwsmf.pck": b"GDPC\x02\x00\x00\x00",
                    f"Payload/Lwsmf.app/{ios_inject_data.CUSTOM_TEMPLATE_MARKER_NAME}": ios_inject_data.CUSTOM_TEMPLATE_MARKER_CONTENT,
                },
            )
            self.assertEqual(ios_inject_data.validate_custom_engine_ipa(good_ipa, expected_version="0.1.2"), [])
            self.assertTrue(
                any(
                    "version mismatch" in msg
                    for msg in ios_inject_data.validate_custom_engine_ipa(good_ipa, expected_version="0.1.3")
                )
            )


if __name__ == "__main__":
    unittest.main()

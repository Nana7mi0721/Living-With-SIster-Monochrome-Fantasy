from __future__ import annotations

import io
import os
import struct
import subprocess
import tempfile
import unittest
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path
from unittest.mock import call, patch

from PIL import Image

from tools import pack_media as media
from tools.release import android_packager


def _image(mode: str = "RGBA", size: tuple[int, int] = (65, 67), fmt: str = "PNG") -> bytes:
    with Image.new(mode, size, "red") as image:
        buf = io.BytesIO()
        image.save(buf, format=fmt)
        return buf.getvalue()


def _astc_file(width: int, height: int, block_size: int) -> bytes:
    header = b"\x13\xab\xa1\x5c" + bytes([block_size, block_size, 1])
    header += width.to_bytes(3, "little") + height.to_bytes(3, "little") + b"\x01\x00\x00"
    count = (1 + (width - 1) // block_size) * (1 + (height - 1) // block_size)
    return header + bytes(range(16)) * count


class AstcHeaderTests(unittest.TestCase):
    def test_little_endian_header_and_edge_blocks(self) -> None:
        for width, height, footprint, count in ((1, 1, 4, 1), (13, 7, 6, 6), (8, 12, 4, 6), (8192, 1, 6, 1366)):
            for flags in range(4):
                with self.subTest(width=width, height=height, footprint=footprint, flags=flags):
                    blocks = bytes(range(16)) * count
                    alpha, srgb = bool(flags & 1), bool(flags & 2)
                    blob = media.pack_astc_blob(width, height, footprint, blocks, has_alpha=alpha, srgb=srgb)
                    expected_header = b"WOLFASTC" + bytes([1, footprint, flags, 0]) + struct.pack("<II", width, height)
                    self.assertEqual(blob, expected_header + blocks)
                    self.assertEqual(media.parse_astc_header(blob), media.AstcHeader(width, height, footprint, alpha, srgb))

    def test_rejects_truncated_or_padded_entries(self) -> None:
        blob = media.pack_astc_blob(7, 5, 4, bytes(64))
        for length in range(len(blob)):
            self.assertIsNone(media.parse_astc_header(blob[:length]))
        self.assertIsNone(media.parse_astc_header(blob + b"\0"))
        for length in (0, 16, 63, 65):
            with self.assertRaises(ValueError):
                media.pack_astc_blob(7, 5, 4, bytes(length))

    def test_rejects_invalid_fields_and_geometry(self) -> None:
        good = media.pack_astc_blob(4, 4, 4, bytes(16))
        for offset, value in ((0, 0), (7, 0), (8, 0), (8, 2), (9, 0), (9, 5), (9, 8), (10, 4), (10, 255), (11, 1)):
            raw = bytearray(good)
            raw[offset] = value
            self.assertIsNone(media.parse_astc_header(raw))
        for dimension in (0, 8193, 0x80000000, 0xffffffff):
            for offset in (12, 16):
                raw = bytearray(good)
                struct.pack_into("<I", raw, offset, dimension)
                self.assertIsNone(media.parse_astc_header(raw))
        for args in ((0, 1, 4), (1, 8193, 6), (4, 4, 5), (1, 1, 0)):
            with self.assertRaises(ValueError):
                media.pack_astc_blob(*args, b"")

    def test_astcenc_file_requires_exact_2d_geometry_and_byte_count(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "out.astc"
            for footprint in (4, 6):
                valid = _astc_file(257, 71, footprint)
                path.write_bytes(valid)
                blob = media._read_astc_file(path, 257, 71, footprint, True)
                self.assertEqual(blob[20:], valid[16:])
                self.assertEqual(media.parse_astc_header(blob), media.AstcHeader(257, 71, footprint, True, True))
                for offset in range(16):
                    bad = bytearray(valid)
                    bad[offset] ^= 1
                    path.write_bytes(bad)
                    with self.assertRaises(ValueError):
                        media._read_astc_file(path, 257, 71, footprint, True)
                for bad in (valid[:15], valid[:-1], valid + b"\0"):
                    path.write_bytes(bad)
                    with self.assertRaises(ValueError):
                        media._read_astc_file(path, 257, 71, footprint, True)


class AstcPackingTests(unittest.TestCase):
    def test_texture_policy_prioritizes_fine_edges(self) -> None:
        for name in ("SystemGraphic/a.png", "ficon/x.jpg", "BattleEffect/x.bmp", r"Picture\Status_1.png",
                     "PICTURE/UI_A.jpeg", "word/a.png", "hword/a.webp", "BalloonBase.png", "picture/balloonbase_a.png"):
            self.assertEqual(media.select_astc_block_size(name, 64, 64), 4, name)
        for folder in ("CG", "Fog_Background", "Picture", "Scene", "HScene", "cutin", "Kagura"):
            self.assertEqual(media.select_astc_block_size(f"{folder}/art.png", 1280, 720), 6)
        for name in ("SystemFile/logo.png", "SystemFile/balloonbase.png", "CG/icon.ico", "cg/a.ogg",
                     "word/a.ttf", "picture/font.otf", "misc/a.png", "mapchip/x.png"):
            self.assertIsNone(media.select_astc_block_size(name, 128, 128), name)
        for size in ((63, 64), (64, 63), (0, 10), (8193, 100)):
            self.assertIsNone(media.select_astc_block_size("cg/a.png", *size))

    def test_encoder_discovery_precedence(self) -> None:
        with patch.dict(os.environ, {"LWSMF_ASTCENC": "configured"}), patch.object(media.shutil, "which", side_effect=lambda x: x):
            self.assertEqual(media.find_astcenc("explicit"), "explicit")
            self.assertEqual(media.find_astcenc(), "configured")
        with patch.dict(os.environ, {"LWSMF_ASTCENC": ""}), patch.object(media.shutil, "which", side_effect=[None, None, "ok"]) as which:
            self.assertEqual(media.find_astcenc(), "ok")
            self.assertEqual(which.call_args_list, [call("astcenc"), call("astcenc-avx2"), call("astcenc-sse4.1")])

    def test_missing_encoder_fails_before_reading_input(self) -> None:
        errors = io.StringIO()
        with patch.object(media, "find_astcenc", return_value=None), redirect_stderr(errors):
            result = media.main(["--root", "absent", "--out", "unused.pak", "--android-astc"])
        self.assertNotEqual(result, 0)
        self.assertIn("--astcenc", errors.getvalue())
        self.assertIn("LWSMF_ASTCENC", errors.getvalue())

    def test_android_options_reject_incompatible_prebuilt_pack(self) -> None:
        args = android_packager.parse_args(["--android-astc", "--astcenc", "encoder", "--media-pak", "input.pak"])
        self.assertTrue(args.android_astc)
        self.assertEqual(args.astcenc, "encoder")
        with redirect_stderr(io.StringIO()) as errors:
            self.assertEqual(android_packager.package_android(args), 2)
        self.assertIn("--android-astc and --media-pak", errors.getvalue())

    def test_android_packager_preflights_and_forwards_encoder(self) -> None:
        with tempfile.TemporaryDirectory() as tmp, redirect_stderr(io.StringIO()) as errors, redirect_stdout(io.StringIO()):
            root = Path(tmp)
            encoder = str(root / "mock encoder.exe")
            tpl = root / "android_release.apk"
            tpl.write_bytes(b"tpl")
            args = android_packager.parse_args(["--android-astc", "--astcenc", encoder])
            with patch.object(media.shutil, "which", return_value=None):
                self.assertEqual(android_packager.package_android(args, root), 2)
                self.assertIn("LWSMF_ASTCENC", errors.getvalue())

            with (
                patch.object(media.shutil, "which", return_value=encoder),
                patch.object(android_packager, "resolve_godot_bin", return_value="godot"),
                patch.object(android_packager, "resolve_dotnet_bin", return_value="dotnet"),
                patch.object(android_packager, "resolve_custom_template", return_value=tpl),
                patch.object(android_packager, "resolve_font_path", return_value=None),
                patch.object(android_packager, "make_dotnet_env", return_value={}),
                patch.object(android_packager, "build_media_overlay"),
                patch.object(android_packager, "run_step", side_effect=[0, 0, RuntimeError("stop at packer")]) as run,
            ):
                self.assertEqual(android_packager.package_android(args, root), 1)
            command = run.call_args.args[0]
            self.assertEqual(Path(command[1]).name, "pack_media.py")
            self.assertIn("--android-astc", command)
            self.assertEqual(command[command.index("--astcenc") + 1], str(Path(encoder).resolve()))
            self.assertIn("--delta", command)

    def _mock_encoder(self, cmd: list[str], *, check: bool, capture_output: bool) -> None:
        self.assertTrue(check and capture_output)
        self.assertEqual(cmd[:2], ["mock encoder", "-cs"])
        self.assertEqual(cmd[4], "4x4")
        with Image.open(cmd[2]) as source:
            self.assertEqual(source.format, "PNG")
            self.assertIn(source.mode, ("RGB", "RGBA"))
            Path(cmd[3]).write_bytes(_astc_file(*source.size, 4))

    def test_pack_mixed_assets_with_and_without_encoder(self) -> None:
        with tempfile.TemporaryDirectory() as tmp, redirect_stdout(io.StringIO()):
            root = Path(tmp)
            items = {
                "Picture/UI_box.png": _image(),
                "cg/art.jpg": _image("RGB", (81, 64), "JPEG"),
                "cg/mini.png": _image(size=(63, 64)),
                "SystemFile/logo.png": _image(),
                "cg/a.wav": b"audio",
                "font.ttf": b"font",
                "cg/icon.ico": b"icon",
            }
            for name, raw in items.items():
                path = root / name
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(raw)
            out = root / "media.pak"
            args = ["--root", str(root), "--out", str(out), "--jobs", "2"]
            with patch.object(media, "find_astcenc", return_value="mock encoder") as find, \
                    patch.object(media.subprocess, "run", side_effect=self._mock_encoder) as run:
                self.assertEqual(media.main(args), 0)
                self.assertEqual(dict(media.read_pak_entries(out)), items)
                find.assert_not_called()
                self.assertEqual(media.main([*args, "--android-astc", "--astcenc", "custom"]), 0)
                find.assert_called_once_with("custom")
                self.assertEqual(run.call_count, 2)
            entries = dict(media.read_pak_entries(out))
            for name in ("Picture/UI_box.png", "cg/art.jpg"):
                with Image.open(io.BytesIO(items.pop(name))) as image:
                    blob = entries.pop(name)
                    self.assertEqual(media.parse_astc_header(blob), media.AstcHeader(*image.size, 4, image.mode == "RGBA", True))
                    self.assertEqual(blob[20:], _astc_file(*image.size, 4)[16:])
            self.assertEqual(entries, items)

    @unittest.skipIf(media._np is None, "NumPy is required for --delta")
    def test_astc_precedes_delta_and_preserves_existing_chains(self) -> None:
        with tempfile.TemporaryDirectory() as tmp, redirect_stdout(io.StringIO()):
            src, dest = Path(tmp) / "source.pak", Path(tmp) / "out.pak"
            base = _image()
            delta = media._pack_delta_blob(1, "cg/base.png", base, 65, 67, 0, 0, 4, 4, _image(size=(4, 4)))
            prepacked = media.pack_astc_blob(64, 64, 4, bytes(4096))
            items = {"cg/base.png": base, "cg/frame.png": delta, "cg/existing.png": prepacked}
            media.write_pak([*items.items(), ("cg/next.png", base), ("cg/other.png", base)], src)
            with patch.object(media, "find_astcenc", return_value="mock encoder"), \
                    patch.object(media.subprocess, "run", side_effect=self._mock_encoder) as run:
                result = media.main(["--from-pak", str(src), "--out", str(dest), "--lossless", "--delta",
                                     "--android-astc", "--jobs", "1"])
            self.assertEqual(result, 0)
            self.assertEqual(run.call_count, 2)
            packed = dict(media.read_pak_entries(dest))
            for key, raw in items.items():
                self.assertEqual(packed[key], raw)
            for name in ("cg/next.png", "cg/other.png"):
                self.assertIsNotNone(media.parse_astc_header(packed[name]))
                self.assertFalse(media._prepare_delta_candidate(0, name, packed[name]).eligible)

    def test_failed_encoding_preserves_existing_output(self) -> None:
        with tempfile.TemporaryDirectory() as tmp, patch.object(media, "find_astcenc", return_value="mock encoder"):
            src, dest = Path(tmp) / "source.pak", Path(tmp) / "out.pak"
            media.write_pak([("cg/art.png", _image())], src)
            dest.write_bytes(b"previous")
            args = ["--from-pak", str(src), "--out", str(dest), "--android-astc"]
            for failure in (subprocess.CalledProcessError(7, "private-path"), FileNotFoundError("private-path")):
                with patch.object(media.subprocess, "run", side_effect=failure), redirect_stderr(io.StringIO()) as errors:
                    self.assertNotEqual(media.main(args), 0)
                    self.assertNotIn("private-path", errors.getvalue())
                self.assertEqual(dest.read_bytes(), b"previous")

    def test_android_repack_rejects_corrupt_or_unrenderable_astc(self) -> None:
        with tempfile.TemporaryDirectory() as tmp, patch.object(media, "find_astcenc", return_value="mock encoder"):
            src, dest = Path(tmp) / "source.pak", Path(tmp) / "out.pak"
            art = media.pack_astc_blob(6, 6, 6, bytes(16))
            for raw, message in ((art[:-1], "invalid existing WOLFASTC"), (art, "6x6")):
                media.write_pak([("cg/art.png", raw)], src)
                with redirect_stderr(io.StringIO()) as errors:
                    self.assertEqual(media.main(["--from-pak", str(src), "--out", str(dest), "--android-astc"]), 2)
                self.assertIn(message, errors.getvalue())
                self.assertFalse(dest.exists())


if __name__ == "__main__":
    unittest.main()

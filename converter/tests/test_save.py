"""converter.export.save 的单元测试。"""
from __future__ import annotations

import os
import struct
import tempfile
import unittest
from unittest import mock

from converter import schema
from converter.export import save
from converter.parse import database
from converter.reader import WolfEof

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
SAVE_DIR = os.path.join(ROOT, "work", "retail_backup", "Save")
HAVE_SAVES = os.path.isdir(SAVE_DIR)


def _build_synthetic_save(
    play_time_seconds: int,
    file_version: int = 0x008C,
    trailer_bytes: bytes | None = None,
    *,
    encoding_marker: int = 0,
    chip_image: bytes = b"",
) -> bytes:
    """构造仅包含解析所需最小字段的加密存档字节流。"""
    def pack_str_u16(text: str = "") -> bytes:
        raw = text.encode("utf-8") + (b"\x00" if text else b"")
        return struct.pack("<H", len(raw)) + raw

    body = bytearray()
    body += pack_str_u16("")  # save_name
    body += struct.pack("<H", file_version)  # fv

    # Part1
    body += b"\x00" * 12  # 3x u32
    body += struct.pack("<III", 0, 0, 0xFFFFFFFF)  # mw=0, mh=0, sentinel
    body += struct.pack("<I", len(chip_image)) + chip_image
    body += b"\x00" * (31 * 4)  # 31x mem_data(4) empty
    body += struct.pack("<II", 0, 0)  # vars2_c, obj_c
    body += b"\x00" * (11 * 4)  # 11x u32
    body += struct.pack("<I", 0)  # vars3_c

    # Part2
    body += b"\x00\x00"
    vars3_21 = [0] * 19
    vars3_21[0] = play_time_seconds
    body += struct.pack("<19I", *vars3_21)
    body += b"\x00" * (
        6 + 4 + 6 + 36 + 3 + 8 + 8 + 12 + 13
        + 9 + 4 + 4 + 20 + 24 + 2 + 4 + 4 + 12
        + 14 + 14 + 5 + 1 + 6 + 20 + 8 + 8 + 16
        + 2 + 16 + 96 + 16 + 4 + 4
    )

    # SavePart2.h version trailer (272 B for 0x8D, 276 B for 0x8E)
    if file_version >= 0x008E:
        default_trailer = b"\x01" * 273 + b"\x00" * 3
    elif file_version >= 0x008D:
        default_trailer = b"\x01" * 272
    else:
        default_trailer = b""
    if trailer_bytes is not None:
        body += trailer_bytes
    else:
        body += default_trailer

    # Part3
    body += struct.pack("<6I", 0, 0, 0, 0, 0, 0)

    # Part4: skip_object + trailing fields
    body += b"\x00" * (21 + 2 + 8 + 2 + 20 + 12 + 3 + 4 + 2 + 16 + 4 + 12 + 2 + 21)
    body += struct.pack("<I", 0)  # p4_c
    body += b"\x00\x00"
    body += struct.pack("<II", 0, 0)  # p4_v2, p4_v3

    # Part5, VarDB, Part7, end_byte
    body += struct.pack("<H", 0)  # p5_v1
    body += b"\x00"  # VarDB u8
    body += struct.pack("<I", 0)  # t_count
    body += b"\x00"  # p7_v1
    body += b"\x19"  # end_byte

    plain = bytearray(0x15) + body
    plain[0] = 0x12
    plain[3] = 0x34
    plain[6] = encoding_marker
    plain[9] = 0x56
    plain[2] = sum(plain[0x14:]) & 0xFF
    return save.decrypt(bytes(plain))


class TestSaveImport(unittest.TestCase):
    def test_export_uses_each_save_header_for_cp932_and_utf8(self):
        import contextlib
        import io
        import json
        from converter import cli

        with tempfile.TemporaryDirectory() as tmp:
            for slot, marker, encoding in ((1, 0x54, "cp932"), (2, 0x55, "utf-8")):
                raw = _build_synthetic_save(
                    0, encoding_marker=marker, chip_image="あ①".encode(encoding) + b"\x00"
                )
                with open(os.path.join(tmp, f"SaveData{slot:02d}.sav"), "wb") as f:
                    f.write(raw)
            args = cli.build_parser().parse_args(["save", "--save-dir", tmp, "--reports", tmp])
            with contextlib.redirect_stdout(io.StringIO()):
                self.assertEqual(save.run(args), 0)
            with open(os.path.join(tmp, "save_import.json"), encoding="utf-8") as f:
                slots = json.load(f)["slots"]
            self.assertEqual([s["recovered"]["map"]["chip_image"] for s in slots], ["あ①", "あ①"])

    def test_invalid_save_string_reports_encoding_and_byte_offset(self):
        for encoding, raw in (("cp932", b"\x82"), ("utf-8", b"\xe3")):
            with self.subTest(encoding=encoding):
                reader = save.Reader(b"\x03\x00a" + raw + b"\x00", encoding=encoding)
                with self.assertRaisesRegex(ValueError, f"invalid {encoding} save string at 0x3"):
                    reader.mem_data_str(2)

    def test_play_time_vars3_21_is_seconds_and_clamps_frames(self):
        with tempfile.TemporaryDirectory() as tmp:
            p = os.path.join(tmp, "SaveData01.sav")
            with open(p, "wb") as f:
                f.write(_build_synthetic_save(21985))
            res = save.import_save_file(p, 1)
            self.assertTrue(res["checksum_ok"])
            self.assertEqual(
                res["recovered"]["play_time"],
                {
                    "frames": 21985 * 60,
                    "seconds": 21985,
                    "formatted": "06:06:25",
                },
            )

            p_max = os.path.join(tmp, "SaveData02.sav")
            with open(p_max, "wb") as f:
                f.write(_build_synthetic_save(0x10000000))
            res_max = save.import_save_file(p_max, 2)
            self.assertEqual(res_max["recovered"]["play_time"]["seconds"], 0x10000000)
            self.assertEqual(res_max["recovered"]["play_time"]["frames"], 0xFFFFFFFF)

    @unittest.skipUnless(HAVE_SAVES, "需要 work/retail_backup/Save")
    def test_import_all_retail_saves(self):
        for slot in range(1, 9):
            p = os.path.join(SAVE_DIR, f"SaveData{slot:02d}.sav")
            res = save.import_save_file(p, slot)
            self.assertEqual(res["index"], slot)
            self.assertTrue(res["checksum_ok"])
            self.assertEqual(len(res["recovered"]["variables"]), 800)
            self.assertGreater(len(res["recovered"]["pictures"]), 0)
            self.assertGreater(res["recovered"]["play_time"]["frames"], 0)
            self.assertEqual(res["not_recoverable"], save.NOT_RECOVERABLE)

    def test_short_save_file_is_rejected(self):
        with tempfile.TemporaryDirectory() as tmp:
            p = os.path.join(tmp, "short.sav")
            with open(p, "wb") as f:
                f.write(b"short")
            with self.assertRaises(ValueError):
                save.import_save_file(p, 1)
            with self.assertRaises(ValueError):
                save.decrypt(b"short")

    def test_database_rejects_zero_field_count_with_rows_and_oversized_rows(self):
        with tempfile.TemporaryDirectory() as tmp:
            p_zero = os.path.join(tmp, "zero_fields.dat")
            payload = (
                database.DB_MAGIC
                + bytes([0x01])
                + database.DB_MAGIC_TYPE
                + bytes([database.DB_VERSION])
                + struct.pack("<I", 1)  # type_count
                + database.DB_TYPE_SEPARATOR
                + struct.pack("<I", 0)  # data_id_method
                + struct.pack("<I", 0)  # field_count = 0
                + struct.pack("<I", 500000)  # excessive row_count
                + bytes([database.DB_FOOTER])
            )
            with open(p_zero, "wb") as f:
                f.write(payload)
            with self.assertRaises(ValueError):
                database.parse_database_file(p_zero)

            # Small zero-field placeholder tables (present in retail DataBase/SysDatabase) must still parse.
            p_small_zero = os.path.join(tmp, "small_zero_fields.dat")
            payload_small = (
                database.DB_MAGIC
                + bytes([0x01])
                + database.DB_MAGIC_TYPE
                + bytes([database.DB_VERSION])
                + struct.pack("<I", 1)
                + database.DB_TYPE_SEPARATOR
                + struct.pack("<I", 0)
                + struct.pack("<I", 0)
                + struct.pack("<I", 3)
                + bytes([database.DB_FOOTER])
            )
            with open(p_small_zero, "wb") as f:
                f.write(payload_small)
            parsed_small, _ = database.parse_database_file(p_small_zero)
            self.assertEqual(parsed_small["types"][0]["row_count"], 3)

            p_over = os.path.join(tmp, "oversized_rows.dat")
            payload_over = (
                database.DB_MAGIC
                + bytes([0x01])
                + database.DB_MAGIC_TYPE
                + bytes([database.DB_VERSION])
                + struct.pack("<I", 1)  # type_count
                + database.DB_TYPE_SEPARATOR
                + struct.pack("<I", 0)  # data_id_method
                + struct.pack("<I", 1)  # field_count = 1
                + struct.pack("<I", database.INT_START)  # 1 int field
                + struct.pack("<I", 1000)  # row_count > remaining // 4
                + bytes([database.DB_FOOTER])
            )
            with open(p_over, "wb") as f:
                f.write(payload_over)
            with self.assertRaises(ValueError):
                database.parse_database_file(p_over)

            p_cum_zero = os.path.join(tmp, "cumulative_zero_fields.dat")
            per_type_rows = 4_096
            type_count = 200_000 // per_type_rows + 1
            type_block = (
                database.DB_TYPE_SEPARATOR
                + struct.pack("<I", 0)  # data_id_method
                + struct.pack("<I", 0)  # field_count = 0
                + struct.pack("<I", per_type_rows)
            )
            payload_cum = (
                database.DB_MAGIC
                + bytes([0x01])
                + database.DB_MAGIC_TYPE
                + bytes([database.DB_VERSION])
                + struct.pack("<I", type_count)
                + type_block * type_count
                + bytes([database.DB_FOOTER])
            )
            with open(p_cum_zero, "wb") as f:
                f.write(payload_cum)
            with self.assertRaisesRegex(ValueError, "total rows"):
                database.parse_database_file(p_cum_zero)

    def test_save_reader_reuses_wolf_eof_and_schema_write_artifact_cleans_tmp(self):
        r = save.Reader(b"\x01\x02")
        with self.assertRaises(WolfEof):
            r.u32()

        with tempfile.TemporaryDirectory() as tmp:
            target = os.path.join(tmp, "out.json")
            with mock.patch("converter.schema.os.replace", side_effect=OSError("disk full")):
                with self.assertRaises(OSError):
                    schema.write_artifact({"ok": True}, target, "out.json")
            self.assertEqual(os.listdir(tmp), [])

    def test_cli_save_resolves_default_root_and_explicit_save_dir(self):
        import json
        from converter import cli

        with tempfile.TemporaryDirectory() as tmp:
            work_all = os.path.join(tmp, "work", "all")
            save_dir = os.path.join(tmp, "work", "retail_backup", "Save")
            reports_dir = os.path.join(tmp, "reports")
            os.makedirs(work_all, exist_ok=True)
            os.makedirs(save_dir, exist_ok=True)
            with open(os.path.join(save_dir, "SaveData01.sav"), "wb") as f:
                f.write(_build_synthetic_save(123))

            # Default --root pattern (<repo>/work/all) resolves sibling <repo>/work/retail_backup/Save.
            args = cli.build_parser().parse_args(["save", "--root", work_all, "--reports", reports_dir])
            self.assertEqual(save.resolve_save_dir(args), save_dir)
            self.assertEqual(save.run(args), 0)
            with open(os.path.join(reports_dir, "save_import.json"), "r", encoding="utf-8") as f:
                report = json.load(f)
            self.assertEqual(len(report["slots"]), 1)
            self.assertEqual(report["slots"][0]["index"], 1)

            # Default --root='work/all' resolves relative work/retail_backup/Save (not work/all/work/...).
            default_args = cli.build_parser().parse_args(["save"])
            self.assertEqual(os.path.normpath(save.resolve_save_dir(default_args)), os.path.normpath(save.DEFAULT_SAVE_DIR))

            # Explicit --save-dir overrides --root resolution.
            custom_dir = os.path.join(tmp, "custom_saves")
            os.makedirs(custom_dir, exist_ok=True)
            with open(os.path.join(custom_dir, "SaveData02.sav"), "wb") as f:
                f.write(_build_synthetic_save(456))
            args_custom = cli.build_parser().parse_args(
                ["save", "--root", work_all, "--save-dir", custom_dir, "--reports", reports_dir]
            )
            self.assertEqual(save.run(args_custom), 0)
            with open(os.path.join(reports_dir, "save_import.json"), "r", encoding="utf-8") as f:
                report2 = json.load(f)
            self.assertEqual([s["index"] for s in report2["slots"]], [2])

    def test_wolf_08d_and_08e_part2_trailer_is_skipped_before_part3(self):
        with tempfile.TemporaryDirectory() as tmp:
            for version, expected_trailer_len in (
                (0x008C, 0),
                (0x008D, 272),
                (0x008E, 276),
            ):
                # Distinct non-zero tail bytes catch under- or over-reading the trailer.
                trailer = bytes(
                    (i % 251) + 1 for i in range(expected_trailer_len)
                )
                raw = _build_synthetic_save(
                    3210, file_version=version, trailer_bytes=trailer
                )
                path = os.path.join(tmp, f"SaveData01_{version:02X}.sav")
                with open(path, "wb") as handle:
                    handle.write(raw)

                res = save.import_save_file(path, 1)
                self.assertTrue(res["checksum_ok"], f"version 0x{version:02X}")
                self.assertEqual(res["bytes"], len(raw))
                self.assertEqual(
                    res["recovered"]["play_time"]["seconds"], 3210
                )
                self.assertEqual(
                    res["recovered"]["play_time"]["frames"], 3210 * 60
                )

            # End-to-end CLI on a DLsite 0x8E file writes save_import.json.
            save_dir = os.path.join(tmp, "retail_dlsite")
            reports_dir = os.path.join(tmp, "reports")
            os.makedirs(save_dir, exist_ok=True)
            with open(os.path.join(save_dir, "SaveData02.sav"), "wb") as handle:
                handle.write(_build_synthetic_save(654, file_version=0x008E))
            from converter import cli
            args = cli.build_parser().parse_args([
                "save", "--save-dir", save_dir, "--reports", reports_dir
            ])
            self.assertEqual(save.run(args), 0)
            import json
            with open(os.path.join(reports_dir, "save_import.json"), encoding="utf-8") as handle:
                report = json.load(handle)
            self.assertEqual(report["producer"], schema.PRODUCER)
            self.assertEqual(len(report["slots"]), 1)
            self.assertEqual(report["slots"][0]["recovered"]["play_time"]["seconds"], 654)

    def test_save_missing_save_dir_returns_exit_2(self):
        import contextlib
        import io
        from converter import cli

        with tempfile.TemporaryDirectory() as tmp:
            missing_dir = os.path.join(tmp, "no_such_saves")
            reports_dir = os.path.join(tmp, "reports")
            args = cli.build_parser().parse_args([
                "save", "--save-dir", missing_dir, "--reports", reports_dir
            ])
            stderr = io.StringIO()
            with contextlib.redirect_stderr(stderr):
                code = save.run(args)
            self.assertEqual(code, 2)
            self.assertIn("not found", stderr.getvalue())
            self.assertFalse(os.path.exists(os.path.join(reports_dir, "save_import.json")))

    def test_save_checksum_mismatch_emits_warning(self):
        import contextlib
        import io
        import json
        from converter import cli

        with tempfile.TemporaryDirectory() as tmp:
            save_dir = os.path.join(tmp, "saves")
            reports_dir = os.path.join(tmp, "reports")
            os.makedirs(save_dir, exist_ok=True)
            bad = bytearray(_build_synthetic_save(42))
            bad[2] ^= 0xFF
            p = os.path.join(save_dir, "SaveData01.sav")
            with open(p, "wb") as f:
                f.write(bytes(bad))

            stderr = io.StringIO()
            with contextlib.redirect_stderr(stderr):
                res = save.import_save_file(p, 1)
            self.assertFalse(res["checksum_ok"])
            self.assertIn("warning:", stderr.getvalue())
            self.assertIn("checksum mismatch", stderr.getvalue())

            args = cli.build_parser().parse_args([
                "save", "--save-dir", save_dir, "--reports", reports_dir
            ])
            stderr_cli = io.StringIO()
            with contextlib.redirect_stderr(stderr_cli):
                self.assertEqual(save.run(args), 1)
            self.assertIn("checksum mismatch", stderr_cli.getvalue())
            with open(os.path.join(reports_dir, "save_import.json"), encoding="utf-8") as f:
                report = json.load(f)
            self.assertEqual(report["producer"], schema.PRODUCER)
            self.assertFalse(report["slots"][0]["checksum_ok"])

    def test_database_tileset_uses_reader_decode_and_check_count_bounds(self):
        from converter.reader import Reader

        r = Reader(b"\x00" * 8)
        self.assertEqual(r.check_count(2, 4, "ok"), 2)
        with self.assertRaises(WolfEof):
            r.check_count(-1, 4, "neg")
        with self.assertRaises(WolfEof):
            r.check_count(3, 4, "over")
        with self.assertRaises(WolfEof):
            r.u32_array(-1)
        with self.assertRaises(WolfEof):
            r.i32_array(-1)
        with self.assertRaises(WolfEof):
            Reader(struct.pack("<I", 1000)).t_str_array()

        def pack_t_str(raw: bytes) -> bytes:
            data = raw + b"\x00"
            return struct.pack("<I", len(data)) + data

        with tempfile.TemporaryDirectory() as tmp:
            # Valid TileSetData.dat (version 209 -> 15 autotile slots) with invalid UTF-8 bytes
            # in autotile[0] must record a decode warning via Reader.decode(raw).
            tileset_path = os.path.join(tmp, "TileSetData.dat")
            body = bytearray()
            body += database.TILE_MAGIC
            body.append(0x55)
            body += database.TILE_MAGIC_TYPE
            body.append(database.TILE_VERSION_209)
            body += struct.pack("<I", 1)  # count
            body += pack_t_str(b"ts")  # name
            body += pack_t_str(b"base")  # base_image
            body += pack_t_str(b"\xff\xfe")  # invalid UTF-8 autotile
            for _ in range(14):
                body += struct.pack("<I", 0)
            body.append(database.TILE_SEPARATOR)
            body += struct.pack("<I", 0)  # tag_count
            body.append(database.TILE_SEPARATOR)
            body += struct.pack("<I", 0)  # passable_count
            body.append(database.TILE_FOOTER)
            with open(tileset_path, "wb") as f:
                f.write(bytes(body))
            tilesets, warnings = database.parse_tileset_file(tileset_path)
            self.assertIn("\ufffd", tilesets[0]["autotiles"][0])
            self.assertEqual(len(warnings), 1)

            # Oversized count checks across Game.dat, TileSetData.dat, MapTree.dat.
            game_bad = os.path.join(tmp, "Game_bad.dat")
            with open(game_bad, "wb") as f:
                f.write(database.GAME_MAGIC + b"\x55" + struct.pack("<I", 0x7FFFFFFF))
            with self.assertRaises(ValueError):
                database.parse_game_dat(game_bad)

            tile_bad = os.path.join(tmp, "Tile_bad.dat")
            with open(tile_bad, "wb") as f:
                f.write(
                    database.TILE_MAGIC
                    + b"\x55"
                    + database.TILE_MAGIC_TYPE
                    + bytes([database.TILE_VERSION_210])
                    + struct.pack("<I", 0x7FFFFFFF)
                )
            with self.assertRaises(ValueError):
                database.parse_tileset_file(tile_bad)

            maptree_bad = os.path.join(tmp, "MapTree_bad.dat")
            with open(maptree_bad, "wb") as f:
                f.write(
                    database.MAPTREE_MAGIC
                    + bytes([database.MAPTREE_VERSION])
                    + struct.pack("<I", 0x7FFFFFFF)
                )
            with self.assertRaises(ValueError):
                database.parse_maptree_file(maptree_bad)

    def test_wolf_08e_truncated_trailer_is_rejected_fail_closed(self):
        with tempfile.TemporaryDirectory() as tmp:
            # Full 0x8E layout minus 276 trailer bytes cannot pretend trailer absent.
            full = _build_synthetic_save(100, file_version=0x008E)
            truncated = full[: -276]
            # Recompute checksum over corrupted range so only trailer skip catches it.
            dec = bytearray(save.decrypt(truncated))
            dec[2] = sum(dec[0x14:]) & 0xFF
            raw_bad = save.decrypt(bytes(dec))
            path = os.path.join(tmp, "SaveData01.sav")
            with open(path, "wb") as handle:
                handle.write(raw_bad)
            with self.assertRaises(WolfEof):
                save.import_save_file(path, 1)


if __name__ == "__main__":
    unittest.main()

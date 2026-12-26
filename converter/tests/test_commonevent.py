"""converter.parse.commonevent 的单元测试。

验证 CommonEvent.dat 的 550 个公共事件、163,828 槽、24,555 空槽、139,273 条真实指令与 47 种 opcode。
"""
from __future__ import annotations

import os
import struct
import tempfile
import unittest

from converter import schema
from converter.parse import commonevent

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
DAT_PATH = os.path.join(ROOT, "work", "all", "BasicData", "CommonEvent.dat")
HAVE_DAT = os.path.isfile(DAT_PATH)


class TestCommonEventReal(unittest.TestCase):
    @unittest.skipUnless(HAVE_DAT, "需要 work/all/BasicData/CommonEvent.dat")
    def test_load_real_common_events(self):
        res = commonevent.load(DAT_PATH)
        self.assertEqual(res["version_header"], 0x55)
        self.assertEqual(res["version"], 0xC9)
        self.assertEqual(res["count"], 550)
        self.assertEqual(len(res["events"]), 550)
        self.assertEqual(res["unknown_opcodes"], {})

        counts = schema.count_slots(res["events"])
        self.assertEqual(counts["events"], 550)
        self.assertEqual(counts["slots"], 163828)
        self.assertEqual(counts["blank_slots"], 24555)
        self.assertEqual(counts["real_instructions"], 139273)
        self.assertEqual(counts["distinct_opcodes"], 47)

        # 检查 ID 连续且无空隙 0..=549
        ids = [ev["id"] for ev in res["events"]]
        self.assertEqual(ids, list(range(0, 550)))

        # 验证每个 program 契约
        for ev in res["events"]:
            errs = schema.validate_program(ev)
            self.assertEqual(errs, [])


class TestCommonEventSynthetic(unittest.TestCase):
    def test_magic_error(self):
        bad_data = b"NOTWOLF"
        with tempfile.NamedTemporaryFile(delete=False) as f:
            f.write(bad_data)
            f.flush()
            temp_path = f.name
        try:
            with self.assertRaises(commonevent.CommonEventFormatError):
                commonevent.load(temp_path)
        finally:
            os.unlink(temp_path)

    def test_oversized_counts_are_rejected(self):
        from converter.reader import Reader, WolfEof

        header = (
            commonevent.MAGIC
            + bytes([commonevent.VERSION_HEADER])
            + commonevent.MAGIC_TYPE
            + bytes([commonevent.VERSION])
            + struct.pack("<I", 0x7FFFFFFF)
        )
        with tempfile.NamedTemporaryFile(delete=False) as f:
            f.write(header)
            temp_path = f.name
        try:
            with self.assertRaises(commonevent.CommonEventFormatError):
                commonevent.load(temp_path)
        finally:
            os.unlink(temp_path)

        # Oversized arg_page_count inside parse_event must fail closed via check_count.
        ev = bytearray([commonevent.EVENT_START])
        ev += struct.pack("<I", 0)  # id
        ev += bytes([0])  # raw_condition
        ev += struct.pack("<II", 0, 0)  # cond_var, cond_val
        ev += bytes([0, 0])  # arg counts
        ev += struct.pack("<I", 0)  # empty title
        ev += struct.pack("<I", 0)  # line_count = 0
        ev += commonevent.UNKNOWN_4
        ev += struct.pack("<I", 0)  # empty memo
        ev += bytes([commonevent.SEP_1])
        ev += struct.pack("<I", 0)  # arg_names = []
        ev += struct.pack("<I", 0x7FFFFFFF)  # oversized arg_page_count
        with self.assertRaises(WolfEof):
            commonevent.parse_event(Reader(bytes(ev)))

    def test_known_opcodes_shared_from_schema(self):
        self.assertIs(commonevent.KNOWN_OPCODES, schema.KNOWN_OPCODES)


if __name__ == "__main__":
    unittest.main()

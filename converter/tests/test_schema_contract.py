"""Executable contract tests replacing prose invariants in DATA_CONTRACT.md and TRACE_CONTRACT.md."""
from __future__ import annotations

import json
import tempfile
import unittest
from pathlib import Path

from converter import schema


class TestSchemaContract(unittest.TestCase):
    def test_constants_match_frozen_contract(self) -> None:
        self.assertEqual(schema.SCHEMA_VERSION, 1)
        self.assertEqual(schema.NO_RETURN_VALUE, 0xFFFFFFFF)
        self.assertEqual(schema.COMMON_SELF_BASE, 600)
        self.assertEqual(schema.MAP_SELF_BASE, 100)
        self.assertEqual(
            set(schema.BASELINE_SHA256.keys()),
            {"BasicData/Game.dat", "BasicData/CommonEvent.dat", "BasicData/DataBase.dat"},
        )

    def test_canonical_json_is_utf8_lf_sorted_no_bom(self) -> None:
        raw = schema.canonical_json({"b": 1, "a": "日本語"}).encode("utf-8")
        self.assertFalse(raw.startswith(b"\xef\xbb\xbf"))
        self.assertNotIn(b"\r\n", raw)
        self.assertTrue(raw.endswith(b"\n"))
        text = raw.decode("utf-8")
        self.assertLess(text.index('"a"'), text.index('"b"'))

    def test_blank_slot_normalization_and_validation(self) -> None:
        blank = schema.slot(0, 0, [1, 2], 3, ["ignored"], {"x": 1})
        self.assertEqual(blank["params"], [])
        self.assertEqual(blank["branch_depth"], 0)
        self.assertEqual(blank["strings"], [])
        self.assertIsNone(blank["move_route"])

        bad_prog = schema.program(
            "common_event", 1, "bad", schema.COMMON_SELF_BASE,
            [{"pc": 0, "op": 0, "params": [9], "branch_depth": 0, "strings": [], "move_route": None}],
            [], {}, {},
        )
        errs = schema.validate_program(bad_prog)
        self.assertTrue(any("blank slot 0 is not empty" in e for e in errs))

    def test_write_artifact_reproducible_bytes(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            p1 = str(Path(td) / "a.json")
            p2 = str(Path(td) / "b.json")
            payload = {**schema.envelope(schema.SCHEMA_PROGRAMS), "common_events": [], "maps": []}
            m1 = schema.write_artifact(payload, p1, "a.json")
            m2 = schema.write_artifact(payload, p2, "b.json")
            self.assertEqual(m1["sha256"], m2["sha256"])
            self.assertEqual(m1["bytes"], m2["bytes"])
            self.assertEqual(Path(p1).read_bytes(), Path(p2).read_bytes())
            parsed = json.loads(Path(p1).read_text(encoding="utf-8"))
            self.assertEqual(parsed["schema"], "wolf.programs")

    def test_known_opcodes_single_source_of_truth(self) -> None:
        from converter.parse import commonevent, mps

        self.assertIsInstance(schema.KNOWN_OPCODES, frozenset)
        self.assertEqual(len(schema.KNOWN_OPCODES), 50)
        self.assertIs(commonevent.KNOWN_OPCODES, schema.KNOWN_OPCODES)
        self.assertIs(mps.KNOWN_OPCODES, schema.KNOWN_OPCODES)


if __name__ == "__main__":
    unittest.main()

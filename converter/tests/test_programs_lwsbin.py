"""Cross-language v1 program index and command stream contract."""
from __future__ import annotations

import base64
import contextlib
import io
import json
import struct
import tempfile
import unittest
from pathlib import Path
from unittest import mock

from converter import cli, schema
from converter.export import programs


def _fixture() -> tuple[dict, bytes]:
    path = Path(__file__).resolve().parents[2] / "godot/core_cs.Tests/ProgramBinaryEquivalenceTests.cs"
    text = path.read_text(encoding="utf-8")
    source = text.split('FixtureJson = """', 1)[1].split('"""', 1)[0]
    binary = text.split('FixtureBinary = """', 1)[1].split('"""', 1)[0]
    return json.loads(source), base64.b64decode(binary)


class _Record:
    def __init__(self, data: bytes, pool: list[str]):
        self.stream = io.BytesIO(data)
        self.pool = pool

    def word(self):
        value = 0
        for shift in range(0, 35, 7):
            b = self.stream.read(1)[0]
            value += (b & 127) << shift
            if b < 128:
                return value if value < 2**31 else value - 2**32
        raise AssertionError("invalid LEB128")

    def text(self):
        return self.pool[self.word()]

    def array(self, read):
        return [read() for _ in range(self.word())]

    def route(self):
        fields = ("animation_frequency", "behavior_options", "move_frequency",
                  "move_route_mode", "move_speed", "route_options")
        out = {key: self.word() for key in fields}
        out["commands"] = self.array(lambda: (self.word(), self.array(self.word), self.array(self.word)))
        return out

    def slot(self):
        opcode, depth, flags = self.word(), self.word(), self.word()
        params = [self.word() for _ in range(flags // 2)]
        strings = self.array(self.text)
        return opcode, depth, params, strings, self.route() if flags & 1 else None


def _signed(n):
    return n if n < 2**31 else n - 2**32


class ProgramBinaryTests(unittest.TestCase):
    def test_deterministic_encoding_matches_csharp_fixture(self):
        doc, golden = _fixture()
        self.assertEqual(programs.encode_lwsbin(doc), golden)
        doc["common_events"].reverse()
        doc["maps"].reverse()
        self.assertEqual(programs.encode_lwsbin(doc), golden)

    def test_roundtrip_all_indexed_fields_and_interned_strings(self):
        doc, _ = _fixture()
        self.check_artifact(doc, programs.encode_lwsbin(doc))

    def check_artifact(self, doc, binary):
        magic, version, flags, count, ces, maps, strings_at, ce_at, maps_at, payload_at = struct.unpack_from(
            "<8s5I4Q", binary)
        self.assertEqual((magic, version, flags, strings_at), (b"LWSBIN01", 1, 0, 60))
        self.assertEqual((ces, maps), (len(doc["common_events"]), len(doc["maps"])))
        self.assertEqual(maps_at, ce_at + 36 * ces)
        self.assertEqual(payload_at, maps_at + 16 * maps)
        pos = strings_at
        pool = []
        for _ in range(count):
            size, = struct.unpack_from("<I", binary, pos)
            pool.append(binary[pos + 4:pos + 4 + size].decode("utf-8"))
            pos += 4 + size
        self.assertEqual(len(set(pool)), count)
        self.assertEqual(pos, ce_at)

        next_at = payload_at
        for i, event in enumerate(sorted(doc["common_events"], key=lambda e: e["id"])):
            eid, at, size, trigger, var, op, value, title = struct.unpack_from("<iQI4iI", binary, ce_at + i * 36)
            self.assertEqual((eid, at, pool[title]), (event["id"], next_at, event.get("title", "")))
            self.assertEqual([trigger, op, var, value],
                             list(map(_signed, event.get("run_condition_op_var_val", [0] * 4))))
            next_at += size
            rec = _Record(binary[at:next_at], pool)
            self.assertEqual(rec.word(), int("args" in event))
            if "args" in event:
                args = event["args"]
                self.assertEqual((rec.word(), rec.word()), (args["num"], args["str"]))
                self.assertEqual(rec.array(rec.text), args["names"])
                self.assertEqual(rec.array(rec.word), args["defaults"])
                self.assertEqual(rec.array(rec.word), args["special_spec"])
                self.assertEqual(rec.array(lambda: rec.array(rec.text)), args["string_pages"])
                self.assertEqual(rec.array(lambda: rec.array(rec.word)),
                                 [list(map(_signed, page)) for page in args["value_pages"]])
            self.check_program(rec, event, 600)
            self.assertEqual(rec.stream.read(), b"")

        for i, entry in enumerate(sorted(doc["maps"], key=lambda m: m["id"])):
            mid, at, size = struct.unpack_from("<iQI", binary, maps_at + 16 * i)
            self.assertEqual((mid, at, pool[i]), (entry["id"], next_at, entry["file"]))
            next_at += size
            rec = _Record(binary[at:next_at], pool)
            self.assertEqual(rec.text(), entry.get("name") or "")
            for key in ("width", "height", "tileset_id"):
                self.assertEqual(rec.word(), entry.get(key, 0))
            self.assertEqual(rec.word(), len(entry["events"]))
            for page in entry["events"]:
                self.assertEqual((rec.word(), rec.text(), rec.text()),
                                 (page["id"], page.get("title", ""), page.get("title", page.get("event_name", ""))))
                trigger, var, op, value = (rec.word() for _ in range(4))
                self.assertEqual([trigger, op, var, value], page.get("run_condition_op_var_val", [0] * 4))
                self.assertEqual(rec.word(), page.get("page_count", 1))
                for key in ("page", "x", "y"):
                    self.assertEqual(rec.word(), page.get(key, 0))
                self.assertEqual(rec.text(), page.get("graphic") or "")
                self.assertEqual(rec.word(), page.get("trigger", 0))
                self.assertEqual(rec.word(), page.get("direction", 2))
                for key in ("features", "collision_width", "collision_height"):
                    self.assertEqual(rec.word(), page.get(key, 0))
                self.assertEqual(rec.word(), page.get("stats", {}).get("real_instructions", 0))
                conditions = page.get("trigger_conditions", [])
                self.assertEqual(rec.word(), len(conditions))
                for c in conditions:
                    self.assertEqual(rec.word(), c.get("enabled", False))
                    for key in ("operator_code", "variable", "value"):
                        self.assertEqual(rec.word(), _signed(c.get(key, 0)))
                self.check_program(rec, page, 100)
            self.assertEqual(rec.stream.read(), b"")
        self.assertEqual(next_at, len(binary))

    def check_program(self, rec, program, default_self):
        self.assertEqual(rec.word() & 0xffffffff, program.get("return_value_id", 0xffffffff))
        self.assertEqual(rec.word(), program.get("self_base", default_self))
        self.assertEqual(rec.word(), len(program["slots"]))
        for slot in program["slots"]:
            route = slot.get("move_route")
            if route:
                route = dict(route)
                route["commands"] = [(c["kind"], list(map(_signed, c.get("u32_args", []))), c.get("u8_args", []))
                                     for c in route["commands"]]
            self.assertEqual(rec.slot(), (slot["op"], slot.get("branch_depth", 0),
                                          list(map(_signed, slot.get("params", []))), slot.get("strings", []), route))

    def test_cli_programs_and_all_emit_binary_without_changing_json(self):
        doc, golden = _fixture()
        doc["totals"] = {}
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            for rel in cli.REQUIRED_BASICDATA:
                (root / rel).parent.mkdir(parents=True, exist_ok=True)
                (root / rel).touch()
            for stage in ("programs", "all"):
                out = root / stage
                with mock.patch.object(programs, "build", return_value=(doc, [])), \
                        mock.patch.dict(cli.STAGES, {name: lambda _: 0 for name in cli.ALL_STAGES[1:]}), \
                        contextlib.redirect_stdout(io.StringIO()):
                    rc = cli.main([stage, "--root", tmp, "--out", str(out), "--reports", str(root / "reports")])
                self.assertEqual(rc, 0)
                self.assertEqual((out / "programs.json").read_bytes(), schema.canonical_json(doc).encode())
                self.assertEqual((out / "programs.lwsbin").read_bytes(), golden)

    def test_reject_duplicate_index_entries(self):
        for key in ("common_events", "maps"):
            with self.subTest(key=key), self.assertRaises(ValueError):
                programs.encode_lwsbin({key: [{"id": 1}, {"id": 1}]})

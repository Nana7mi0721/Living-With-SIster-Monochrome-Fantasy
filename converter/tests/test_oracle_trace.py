"""Unit tests for oracle trace diffing, multi-format loading, and deterministic summaries."""
from __future__ import annotations

import contextlib
import gzip
import io
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

from oracle import diff_route, diff_trace
from oracle.diff_trace import diff_traces, load_trace, write_summary_json


class TestOracleInputs(unittest.TestCase):
    step = {"step": 1, "frame": 0, "event_id": 42, "pc": 8, "op": 180, "vars": {}, "effects": []}
    trace = {
        "schema": "wolf.trace", "schema_version": 1, "seed": 0, "event_id": 42,
        "event_name": "", "total_steps": 1, "steps": [step],
    }
    route = {
        "schema": "wolf.route", "schema_version": 1, "route": "sample", "frames": 1,
        "total_steps": 1, "steps": [dict(step, map_id=-1, str_vars={})],
    }
    cases = ((diff_trace, trace), (diff_route, route))

    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.base = Path(tmp.name) / "base.json"
        self.target = Path(tmp.name) / "target.json"

    def _assert_exit(self, tool, base, target, expected):
        self.base.write_text(json.dumps(base), encoding="utf-8")
        self.target.write_text(json.dumps(target), encoding="utf-8")
        out, err = io.StringIO(), io.StringIO()
        with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
            code = tool.main([str(self.base), str(self.target)])
        self.assertEqual(code, expected, out.getvalue() + err.getvalue())
        if expected == 2:
            self.assertTrue(err.getvalue().strip())
            self.assertNotIn("DIFF_OK", out.getvalue())

    def test_matching_empty_or_incomplete_documents_are_invalid(self):
        for tool, doc in self.cases:
            for bad in (
                [], {}, {"schema": doc["schema"]},
                dict(doc, total_steps=0, steps=[]), dict(doc, total_steps=10, steps=[]),
                dict(doc, total_steps=10), dict(doc, total_steps=True), dict(doc, steps={}),
                dict(doc, schema_version=True), dict(doc, schema_version=2),
            ):
                with self.subTest(schema=doc["schema"], bad=bad):
                    self._assert_exit(tool, bad, bad, 2)

    def test_each_required_header_field_is_checked(self):
        for tool, doc in self.cases:
            for key in doc:
                with self.subTest(schema=doc["schema"], missing=key):
                    bad = dict(doc)
                    del bad[key]
                    self._assert_exit(tool, doc, bad, 2)

    def test_malformed_step_identity_variables_and_effects_are_invalid(self):
        for tool, doc in self.cases:
            step = doc["steps"][0]
            for item in (
                None, [], {}, dict(step, step=2), dict(step, frame=False),
                dict(step, pc="8"), dict(step, op=None), dict(step, map_id="1"),
                dict(step, vars=[]), dict(step, vars={"1": True}),
                dict(step, str_vars=None), dict(step, str_vars={"1": 3}),
                dict(step, effects={}), dict(step, effects=[None]), dict(step, effects=[{}]),
            ):
                with self.subTest(schema=doc["schema"], item=item):
                    bad = dict(doc, steps=[item])
                    self._assert_exit(tool, bad, bad, 2)

    def test_invalid_tail_precedes_first_divergence(self):
        for tool, doc in self.cases:
            with self.subTest(schema=doc["schema"]):
                changed = dict(doc["steps"][0], op=1)
                self._assert_exit(tool, doc, dict(doc, total_steps=2, steps=[changed, {}]), 2)

    def test_valid_matches_and_divergences_have_distinct_exit_codes(self):
        for tool, doc in self.cases:
            with self.subTest(schema=doc["schema"]):
                self._assert_exit(tool, doc, doc, 0)
                step = doc["steps"][0]
                changed = dict(step, effects=[{"kind": "wait", "duration": 1}])
                self._assert_exit(tool, doc, dict(doc, steps=[changed]), 1)
                longer = dict(doc, total_steps=2, steps=[step, dict(step, step=2)])
                self._assert_exit(tool, doc, longer, 1)

    def test_route_script_reads_gzip_and_reports_a_match(self):
        route = Path(diff_route.__file__).parent / "fixtures" / "main_route_rust_trace.json.gz"
        report = self.base.with_name("report.json")
        proc = subprocess.run(
            [sys.executable, diff_route.__file__, route, route, "--report", report],
            capture_output=True, text=True,
        )
        self.assertEqual(proc.returncode, 0, proc.stderr)
        self.assertEqual(json.loads(report.read_text(encoding="utf-8"))["matched_steps"], 149_655)


class TestOracleTrace(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.repo_root = Path(__file__).resolve().parent.parent.parent
        cls.fixtures_dir = cls.repo_root / "oracle" / "fixtures"
        cls.script_path = cls.repo_root / "oracle" / "diff_trace.py"
        cls.ref_data = json.loads((cls.fixtures_dir / "ce42_reference_trace.json").read_text(encoding="utf-8"))
        cls.corrupt_data = json.loads((cls.fixtures_dir / "ce42_corrupt_trace.json").read_text(encoding="utf-8"))

    @staticmethod
    def _write_jsonl(path: Path, data: dict, with_blanks: bool = False) -> None:
        header = {k: v for k, v in data.items() if k != "steps"}
        lines = [json.dumps(header, ensure_ascii=False)]
        if with_blanks:
            lines.insert(0, "")
            lines.append("   ")
        for st in data.get("steps", []):
            lines.append(json.dumps(st, ensure_ascii=False))
            if with_blanks:
                lines.append("")
        path.write_text("\n".join(lines) + "\n", encoding="utf-8")

    def test_reference_trace_identical(self) -> None:
        res = diff_traces(self.ref_data, self.ref_data)
        self.assertTrue(res.ok)
        self.assertEqual(res.matched_steps, 10)
        self.assertEqual(res.total_expected, 10)
        self.assertIsNone(res.divergence)

    def test_reference_trace_divergence(self) -> None:
        res = diff_traces(self.ref_data, self.corrupt_data)
        self.assertFalse(res.ok)
        self.assertIsNotNone(res.divergence)
        assert res.divergence is not None
        self.assertEqual(res.divergence.step, 6)
        self.assertEqual(res.divergence.field, "vars")

    def test_schema_mismatch(self) -> None:
        base = {"schema": "wrong", "schema_version": 1, "event_id": 42, "steps": []}
        target = {"schema": "wolf.trace", "schema_version": 1, "event_id": 42, "steps": []}
        res = diff_traces(base, target)
        self.assertFalse(res.ok)
        self.assertIn("Invalid schema", res.header_diff or "")

    def test_jsonl_match_and_divergence(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            tmp = Path(td)
            ref_jl = tmp / "ref.jsonl"
            bad_jl = tmp / "bad.jsonl"
            self._write_jsonl(ref_jl, self.ref_data, with_blanks=True)
            self._write_jsonl(bad_jl, self.corrupt_data)

            res_ok = diff_traces(load_trace(ref_jl), self.ref_data)
            self.assertTrue(res_ok.ok)
            self.assertEqual(res_ok.matched_steps, 10)

            res_bad = diff_traces(self.ref_data, load_trace(bad_jl))
            self.assertFalse(res_bad.ok)
            assert res_bad.divergence is not None
            self.assertEqual(res_bad.divergence.step, 6)
            self.assertEqual(res_bad.divergence.field, "vars")

    def test_matching_truncated_jsonl_files_exit_two(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            path = Path(td) / "partial.jsonl"
            self._write_jsonl(path, dict(self.ref_data, steps=self.ref_data["steps"][:-1]))
            with contextlib.redirect_stderr(io.StringIO()) as err:
                self.assertEqual(diff_trace.main([str(path), str(path)]), 2)
            self.assertIn("total_steps", err.getvalue())

    def test_json_gz_and_jsonl_gz(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            tmp = Path(td)
            gz = tmp / "ref.json.gz"
            with gzip.open(gz, "wt", encoding="utf-8") as f:
                json.dump(self.ref_data, f, ensure_ascii=False)
            self.assertEqual(load_trace(gz), self.ref_data)

            jlgz = tmp / "ref.jsonl.gz"
            header = {k: v for k, v in self.ref_data.items() if k != "steps"}
            payload = "\n".join(
                [json.dumps(header, ensure_ascii=False)]
                + [json.dumps(s, ensure_ascii=False) for s in self.ref_data["steps"]]
            ) + "\n"
            with gzip.open(jlgz, "wt", encoding="utf-8") as f:
                f.write(payload)
            self.assertTrue(diff_traces(load_trace(jlgz), self.ref_data).ok)

    def test_malformed_jsonl_corrupt_gzip_and_invalid_utf8_raise_value_error(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            tmp = Path(td)
            bad_files = [
                ("empty.jsonl", b"\n   \n"),
                ("bad_json.jsonl", b"{not valid json\n"),
                ("non_dict_header.jsonl", b"[1, 2, 3]\n"),
                ("embedded_steps.jsonl", b'{"schema":"wolf.trace","steps":[]}\n'),
                ("non_dict_step.jsonl", b'{"schema":"wolf.trace","schema_version":1,"event_id":1}\n[1]\n'),
                ("corrupt.json.gz", b"\x1f\x8b\x08\x00corrupt-gzip-payload"),
                ("bad_utf8.json", b"\xff\xfe\xfd"),
            ]
            for name, raw in bad_files:
                fp = tmp / name
                fp.write_bytes(raw)
                with self.subTest(case=name):
                    with self.assertRaises(ValueError):
                        load_trace(fp)

            # Subprocess CLI verification: malformed/corrupt inputs exit 2 with stderr message
            ref_path = self.fixtures_dir / "ce42_reference_trace.json"
            for name in ("bad_json.jsonl", "corrupt.json.gz", "bad_utf8.json"):
                proc = subprocess.run(
                    [sys.executable, str(self.script_path), str(tmp / name), str(ref_path)],
                    cwd=self.repo_root, capture_output=True, text=True,
                )
                self.assertEqual(proc.returncode, 2, f"{name} returned {proc.returncode}")
                self.assertTrue(proc.stderr.strip(), f"{name} produced empty stderr")

    def test_summary_json_deterministic_atomic_and_cleanup_on_failure(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            tmp = Path(td)
            ref_path = self.fixtures_dir / "ce42_reference_trace.json"
            corrupt_path = self.fixtures_dir / "ce42_corrupt_trace.json"
            s1 = tmp / "s1.json"
            s2 = tmp / "s2.json"
            rep = tmp / "legacy.json"

            p1 = subprocess.run(
                [sys.executable, str(self.script_path), str(ref_path), str(corrupt_path),
                 "--summary-json", str(s1), "--report", str(rep)],
                cwd=self.repo_root, capture_output=True, text=True,
            )
            self.assertEqual(p1.returncode, 1)
            self.assertTrue(rep.is_file())

            # Re-run from a different input path to verify zero path/timestamp leakage
            alt_corrupt = tmp / "copy_corrupt.json"
            alt_corrupt.write_bytes(corrupt_path.read_bytes())
            p2 = subprocess.run(
                [sys.executable, str(self.script_path), str(ref_path), str(alt_corrupt),
                 "--summary-json", str(s2)],
                cwd=self.repo_root, capture_output=True, text=True,
            )
            self.assertEqual(p2.returncode, 1)
            raw1 = s1.read_bytes()
            self.assertEqual(raw1, s2.read_bytes())
            self.assertFalse(raw1.startswith(b"\xef\xbb\xbf"))
            self.assertNotIn(b"\r\n", raw1)
            self.assertTrue(raw1.endswith(b"\n"))

            parsed = json.loads(raw1.decode("utf-8"))
            self.assertEqual(
                set(parsed.keys()),
                {"ok", "total_expected", "total_actual", "matched_steps", "header_diff", "divergence"},
            )
            self.assertEqual(
                raw1.decode("utf-8"),
                json.dumps(parsed, sort_keys=True, indent=2, ensure_ascii=False) + "\n",
            )

            # Simulated atomic replace failure must clean up temp file
            fail_dir = tmp / "fail_atomic"
            fail_dir.mkdir()
            target = fail_dir / "out.json"
            res = diff_traces(self.ref_data, self.ref_data)
            with mock.patch("oracle.diff_trace.os.replace", side_effect=OSError("disk full")):
                with self.assertRaises(OSError):
                    write_summary_json(target, res)
            self.assertEqual(list(fail_dir.iterdir()), [])


if __name__ == "__main__":
    unittest.main()

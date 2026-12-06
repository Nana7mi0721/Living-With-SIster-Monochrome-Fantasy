"""Unit tests for oracle trace diffing, multi-format loading, and deterministic summaries."""
from __future__ import annotations

import gzip
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

from oracle.diff_trace import diff_traces, load_trace, write_summary_json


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

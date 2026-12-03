"""Unit tests for oracle trace diffing (M0)."""
from __future__ import annotations

import json
import unittest
from pathlib import Path

from oracle.diff_trace import diff_traces


class TestOracleTrace(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.fixtures_dir = Path(__file__).resolve().parent.parent.parent / "oracle" / "fixtures"

    def test_reference_trace_identical(self) -> None:
        ref_path = self.fixtures_dir / "ce42_reference_trace.json"
        with open(ref_path, "r", encoding="utf-8") as f:
            data = json.load(f)

        res = diff_traces(data, data)
        self.assertTrue(res.ok)
        self.assertEqual(res.matched_steps, 10)
        self.assertEqual(res.total_expected, 10)
        self.assertIsNone(res.divergence)

    def test_reference_trace_divergence(self) -> None:
        ref_path = self.fixtures_dir / "ce42_reference_trace.json"
        corrupt_path = self.fixtures_dir / "ce42_corrupt_trace.json"
        with open(ref_path, "r", encoding="utf-8") as f:
            ref_data = json.load(f)
        with open(corrupt_path, "r", encoding="utf-8") as f:
            corrupt_data = json.load(f)

        res = diff_traces(ref_data, corrupt_data)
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


if __name__ == "__main__":
    unittest.main()

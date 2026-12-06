#!/usr/bin/env python3
"""Unit tests for tools/lint_repo_hygiene.py."""
from __future__ import annotations

import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import lint_repo_hygiene as lrh


class TestRepoHygieneLint(unittest.TestCase):
    def test_rejects_license_file_and_oss_claim(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            (root / "LICENSE").write_text("MIT", encoding="utf-8")
            (root / "README.md").write_text("This repo is licensed under the MIT License.\n", encoding="utf-8")
            errs = lrh.check_no_oss_license(root, ["LICENSE", "README.md"])
            self.assertEqual(len(errs), 2)

    def test_allows_negated_oss_notice(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            (root / "DISCLAIMER.md").write_text("严禁添加 MIT License，本项目无开源许可。\n", encoding="utf-8")
            errs = lrh.check_no_oss_license(root, ["DISCLAIMER.md"])
            self.assertEqual(errs, [])

    def test_rejects_forbidden_assets_and_temp_files(self) -> None:
        errs = lrh.check_no_forbidden_assets(["Data.wolf", "work/all/a.json", "output.txt", "ok.py"])
        self.assertEqual(len(errs), 3)

    def test_rejects_bom_and_crlf_but_allows_bat_crlf(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            (root / "bad.py").write_bytes(b"\xef\xbb\xbfprint(1)\r\n")
            (root / "ok.bat").write_bytes(b"@echo off\r\n")
            errs = lrh.check_encoding_and_eol(root, ["bad.py", "ok.bat"])
            self.assertEqual(len(errs), 2)

    def test_rejects_review_tag_and_past_narrative_comments(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            (root / "sample.py").write_text(
                "# W2-P1-01: fix\n"
                "# This used to return 0\n"
                "# Companion parser used to resolve labels\n"
                "x = 'Round-5'\n",
                encoding="utf-8",
            )
            errs = lrh.check_comment_hygiene(root, ["sample.py"])
            self.assertEqual(len(errs), 2)

    def test_deviations_patch_sync(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            (root / "godot/core_cs").mkdir(parents=True)
            (root / "docs/godot").mkdir(parents=True)
            (root / "godot/core_cs/GameSpecificPatches.cs").write_text(
                "/// PATCH-01\n/// PATCH-02\n", encoding="utf-8"
            )
            (root / "docs/godot/DEVIATIONS.md").write_text(
                "| `PATCH-01` | x |\n", encoding="utf-8"
            )
            errs = lrh.check_deviations_patch_sync(root)
            self.assertEqual(len(errs), 1)
            self.assertIn("PATCH-02", errs[0])

    def test_rejects_raw_godot_headless(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            (root / "tools").mkdir()
            (root / "tools/rogue.sh").write_text("godot --headless --path godot\n", encoding="utf-8")
            errs = lrh.check_no_raw_godot_headless(root, ["tools/rogue.sh"])
            self.assertEqual(len(errs), 1)

    def test_real_repo_passes(self) -> None:
        repo_root = Path(__file__).resolve().parent.parent
        self.assertEqual(lrh.run_all_checks(repo_root), [])


if __name__ == "__main__":
    unittest.main()

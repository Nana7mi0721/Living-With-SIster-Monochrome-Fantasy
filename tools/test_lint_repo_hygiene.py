#!/usr/bin/env python3
"""Unit tests for tools/lint_repo_hygiene.py."""
from __future__ import annotations

import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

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
        errs = lrh.check_no_forbidden_assets(
            [
                "Data.wolf",
                "work/all/a.json",
                "game_data/programs.json",
                "godot/mobile_data/manifest.json",
                "dist/out.zip",
                "release/pkg.zip",
                ".recon/notes.txt",
                "_wolfref/ref.txt",
                "mod/patch.zip",
                "media.pak",
                "Map001.mps",
                "DataBase.dat",
                "DataBase.project",
                "app.apk",
                "app.ipa",
                "output.txt",
                "release.keystore",
                "signing.jks",
                "cert.p12",
                "profile.mobileprovision",
                "priv.pem",
                "secret.key",
                "docs/vendor/secret.pak",
                "godot/tests/fixtures/media_pack_tiny.pak",
                "ok.py",
            ]
        )
        self.assertEqual(len(errs), 23)

    def test_vendor_docs_exemption_is_restricted_to_text_docs(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            (root / "docs/vendor").mkdir(parents=True)
            (root / "docs/vendor/LICENSE.txt").write_bytes(b"MIT License\r\n")
            (root / "docs/vendor/notes.md").write_bytes(b"MIT License\r\n")
            (root / "docs/vendor/helper.py").write_bytes(b"# MIT License\r\n")
            files = ["docs/vendor/LICENSE.txt", "docs/vendor/notes.md", "docs/vendor/helper.py"]
            self.assertEqual(lrh.check_no_oss_license(root, files), [])
            eol_errs = lrh.check_encoding_and_eol(root, files)
            self.assertEqual(len(eol_errs), 1)
            self.assertIn("docs/vendor/helper.py", eol_errs[0])

    def test_non_git_fallback_lists_work_and_game_data(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            (root / "work/all").mkdir(parents=True)
            (root / "game_data").mkdir(parents=True)
            (root / "godot/core_cs").mkdir(parents=True)
            (root / "work/all/dummy.txt").write_text("x", encoding="utf-8")
            (root / "game_data/programs.json").write_text("{}", encoding="utf-8")
            (root / "godot/core_cs/GameSpecificPatches.cs").write_text("/// PATCH-01\n", encoding="utf-8")
            with mock.patch("subprocess.run", side_effect=OSError("no git")):
                listed = lrh.list_repo_files(root)
                self.assertIn("work/all/dummy.txt", listed)
                self.assertIn("game_data/programs.json", listed)
                errs = lrh.run_all_checks(root)
            self.assertTrue(any("work/all/dummy.txt" in e for e in errs), errs)
            self.assertTrue(any("game_data/programs.json" in e for e in errs), errs)

    def test_rejects_bom_and_crlf_but_allows_bat_crlf(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            (root / "bad.py").write_bytes(b"\xef\xbb\xbfprint(1)\r\n")
            (root / "bad.kt").write_bytes(b"class A\r\n")
            (root / "bad.mm").write_bytes(b"// objcpp\r\n")
            (root / "bad.xml").write_bytes(b"<manifest/>\r\n")
            (root / "ok.bat").write_bytes(b"@echo off\r\n")
            errs = lrh.check_encoding_and_eol(root, ["bad.py", "bad.kt", "bad.mm", "bad.xml", "ok.bat"])
            self.assertEqual(len(errs), 5)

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
            (root / "Plugin.kt").write_text("// " + "R13" + "-P1-01: bypass fix\n", encoding="utf-8")
            (root / "Picker.mm").write_text("// previously was leaking\n", encoding="utf-8")
            errs = lrh.check_comment_hygiene(root, ["sample.py", "Plugin.kt", "Picker.mm"])
            self.assertEqual(len(errs), 4)

    def test_rejects_extended_review_tags_in_comments(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            (root / "sample.py").write_text(
                "# S1-01: setup regression\n"
                "# s8-99: lower-case regression\n"
                "# WO-42: work item\n"
                "# BUG-7: defect\n"
                "# PATCH-12: registered patch\n"
                "# S9-01: outside the retired series\n"
                "value = 'S2-02'\n",
                encoding="utf-8",
            )
            errs = lrh.check_comment_hygiene(root, ["sample.py"])
            self.assertEqual(len(errs), 4)
            self.assertTrue(any("S1-01" in err for err in errs), errs)
            self.assertTrue(any("WO-42" in err for err in errs), errs)
            self.assertTrue(any("BUG-7" in err for err in errs), errs)

    def test_rejects_numeric_round_review_tags_in_comments(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            (root / "sample.cs").write_text(
                "// R3-17: JSON-escaped path rule\n"
                "// r4-02: lower-case round defect\n"
                "// R10-01: multi-digit round defect\n"
                "// PATCH-03: registered patch stays allowed\n"
                "string label = \"R3-17\";\n",
                encoding="utf-8",
            )
            errs = lrh.check_comment_hygiene(root, ["sample.cs"])
            self.assertEqual(len(errs), 3)
            self.assertTrue(any("R3-17" in err for err in errs), errs)
            self.assertTrue(any("r4-02" in err for err in errs), errs)
            self.assertTrue(any("R10-01" in err for err in errs), errs)

    def test_rejects_decorative_banner_comments_in_code_and_tests(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            (root / "godot/core_cs").mkdir(parents=True)
            (root / "godot/tests").mkdir(parents=True)
            (root / "godot/core_cs/Sample.cs").write_text(
                "// ================\n"
                "var separator = \"--------\";\n"
                "// --dry-run stays valid\n",
                encoding="utf-8",
            )
            (root / "godot/tests/SampleTest.cs").write_text(
                "// -------- section banner --------\n"
                "Assert.True(true);\n",
                encoding="utf-8",
            )
            files = ["godot/core_cs/Sample.cs", "godot/tests/SampleTest.cs"]
            errs = lrh.check_comment_hygiene(root, files)
            self.assertEqual(len(errs), 2)
            self.assertTrue(any(err.startswith("godot/core_cs/Sample.cs:1:") for err in errs), errs)
            self.assertTrue(any(err.startswith("godot/tests/SampleTest.cs:1:") for err in errs), errs)

    def test_agents_and_ci_required_commands_stay_aligned(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            self.assertEqual(len(lrh.check_agents_ci_consistency(root)), 1)

            workflow = root / ".github/workflows"
            workflow.mkdir(parents=True)
            agents = root / "AGENTS.md"
            ci = workflow / "ci.yml"
            command_list = "\n".join(lrh.AGENTS_CI_REQUIRED_SNIPPETS)
            agents.write_text(command_list, encoding="utf-8")
            ci.write_text(command_list, encoding="utf-8")
            self.assertEqual(lrh.check_agents_ci_consistency(root), [])

            agents.write_text(
                command_list.replace("compileall -q tools converter oracle", ""),
                encoding="utf-8",
            )
            errs = lrh.check_agents_ci_consistency(root)
            self.assertEqual(len(errs), 1)
            self.assertIn("AGENTS.md", errs[0])
            self.assertIn("compileall -q tools converter oracle", errs[0])

            agents.write_text(command_list, encoding="utf-8")
            ci.write_text(command_list.replace("find tools -name '*.sh'", ""), encoding="utf-8")
            errs = lrh.check_agents_ci_consistency(root)
            self.assertEqual(len(errs), 1)
            self.assertIn(".github/workflows/ci.yml", errs[0])
            self.assertIn("find tools -name '*.sh'", errs[0])

    def test_deviations_patch_sync(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            errs_missing = lrh.check_deviations_patch_sync(root)
            self.assertEqual(len(errs_missing), 1)
            self.assertIn("missing authoritative patch registry", errs_missing[0])

            (root / "godot/core_cs").mkdir(parents=True)
            (root / "godot/core_cs/GameSpecificPatches.cs").write_text(
                "/// PATCH-01\n/// PATCH-03\n", encoding="utf-8"
            )
            errs_gap = lrh.check_deviations_patch_sync(root)
            self.assertEqual(len(errs_gap), 1)
            self.assertIn("not sequential", errs_gap[0])

            (root / "godot/core_cs/GameSpecificPatches.cs").write_text(
                "/// PATCH-01\n/// PATCH-02\n", encoding="utf-8"
            )
            self.assertEqual(lrh.check_deviations_patch_sync(root), [])

    def test_lint_decisions_checks_authoritative_docs_and_fails_closed(self) -> None:
        import lint_decisions as ld

        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            errs_missing_dec = ld.lint_decisions(root / "missing_DECISIONS.md")
            self.assertEqual(len(errs_missing_dec), 1)
            self.assertIn("missing decisions file", errs_missing_dec[0])

            errs = ld.lint_authoritative_docs(root)
            self.assertEqual(len(errs), len(ld.AUTHORITATIVE_DOCS))
            for rel in ld.AUTHORITATIVE_DOCS:
                p = root / rel
                p.parent.mkdir(parents=True, exist_ok=True)
                p.write_text("{}" if rel.endswith(".json") else "# ok\n", encoding="utf-8")
            self.assertEqual(ld.lint_authoritative_docs(root), [])
            (root / "docs/BASELINE.json").write_text("{broken", encoding="utf-8")
            self.assertEqual(len(ld.lint_authoritative_docs(root)), 1)

    def test_rejects_raw_godot_headless(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            (root / "tools").mkdir()
            (root / "tools/rogue.sh").write_text("godot --headless --path godot\n", encoding="utf-8")
            errs = lrh.check_no_raw_godot_headless(root, ["tools/rogue.sh"])
            self.assertEqual(len(errs), 1)

    def test_source_line_caps_rejects_oversized_non_allowlisted_file(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            src_dir = root / "godot/presentation_gd"
            src_dir.mkdir(parents=True)
            (src_dir / "OversizedHelper.gd").write_text("var x = 1\n" * 12, encoding="utf-8")
            (src_dir / "OversizedHelperTest.gd").write_text("var x = 1\n" * 20, encoding="utf-8")
            errs = lrh.check_source_line_caps(
                root,
                ["godot/presentation_gd/OversizedHelper.gd", "godot/presentation_gd/OversizedHelperTest.gd"],
                max_lines=10,
                legacy_caps={},
            )
            self.assertEqual(len(errs), 1)
            self.assertIn("OversizedHelper.gd", errs[0])
            self.assertIn("12 lines exceeds max source line limit (10)", errs[0])

    def test_source_line_caps_legacy_ratchet_allows_shrink_and_rejects_growth(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            src_dir = root / "godot/core_cs"
            src_dir.mkdir(parents=True)
            target = src_dir / "LegacySample.cs"
            rel = "godot/core_cs/LegacySample.cs"
            target.write_text("// line\n" * 15, encoding="utf-8")
            self.assertEqual(
                lrh.check_source_line_caps(root, [rel], max_lines=10, legacy_caps={rel: 15}),
                [],
            )
            target.write_text("// line\n" * 12, encoding="utf-8")
            self.assertEqual(
                lrh.check_source_line_caps(root, [rel], max_lines=10, legacy_caps={rel: 15}),
                [],
            )
            target.write_text("// line\n" * 16, encoding="utf-8")
            errs = lrh.check_source_line_caps(root, [rel], max_lines=10, legacy_caps={rel: 15})
            self.assertEqual(len(errs), 1)
            self.assertIn("16 lines exceeds legacy line cap (15)", errs[0])

    def test_source_line_caps_rejects_missing_legacy_entry(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            missing = "godot/presentation/RemovedFile.cs"
            errs = lrh.check_source_line_caps(
                root,
                [],
                max_lines=10,
                legacy_caps={missing: 20},
            )
            self.assertEqual(len(errs), 1)
            self.assertIn("missing file", errs[0])
            self.assertIn(missing, errs[0])

    def test_real_repo_passes(self) -> None:
        repo_root = Path(__file__).resolve().parent.parent
        self.assertEqual(lrh.run_all_checks(repo_root), [])


if __name__ == "__main__":
    unittest.main()

#!/usr/bin/env python3
"""Unit tests for release notes extraction, SHA256SUMS generation, and workflow contracts."""
from __future__ import annotations

import tempfile
import unittest
from pathlib import Path

from tools import extract_release_notes, generate_release_checksums

REPO_ROOT = Path(__file__).resolve().parent.parent


class ReleaseToolsTest(unittest.TestCase):
    def test_extract_existing_version_and_prerelease_fallback(self) -> None:
        changelog = (REPO_ROOT / "CHANGELOG.md").read_text(encoding="utf-8")
        notes = extract_release_notes.render_release_notes("v0.1.1", changelog)
        self.assertIn("WOLFDLT2", notes)
        self.assertIn(extract_release_notes.PLAYER_GUIDE_URL, notes)
        self.assertIn("LWSMF-0.1.1-windows-x64.zip", notes)
        self.assertFalse(extract_release_notes.is_prerelease_tag("v0.1.1"))

        pre_notes = extract_release_notes.render_release_notes("v0.1.1-rc1", changelog)
        self.assertIn("预发布版本", pre_notes)
        self.assertIn("WOLFDLT2", pre_notes)
        self.assertTrue(extract_release_notes.is_prerelease_tag("v0.1.1-rc1"))
        self.assertTrue(extract_release_notes.is_prerelease_tag("v0.2.0-pre"))
        self.assertTrue(extract_release_notes.is_prerelease_tag("v0.2.0-beta.2"))

        missing_notes = extract_release_notes.render_release_notes("v9.9.9", changelog)
        self.assertIn("CHANGELOG.md", missing_notes)

    def test_generate_and_verify_sha256sums(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "LWSMF-0.1.2-windows-x64.zip").write_bytes(b"zip-payload")
            (root / "LWSMF-0.1.2-android-arm64.apk").write_bytes(b"apk-payload")
            (root / "LWSMF-0.1.2-ios-arm64-full.ipa").write_bytes(b"ipa-payload")
            (root / "notes.txt").write_text("ignored non-artifact", encoding="utf-8")

            artifacts = generate_release_checksums.collect_artifacts([root])
            names = [p.name for p in artifacts]
            self.assertEqual(
                names,
                [
                    "LWSMF-0.1.2-android-arm64.apk",
                    "LWSMF-0.1.2-ios-arm64-full.ipa",
                    "LWSMF-0.1.2-windows-x64.zip",
                ],
            )
            sums_path = root / "SHA256SUMS.txt"
            rows = generate_release_checksums.generate_checksums(artifacts, sums_path)
            self.assertEqual(len(rows), 3)
            self.assertEqual(generate_release_checksums.verify_checksums(sums_path, root), [])

            (root / "LWSMF-0.1.2-android-arm64.apk").write_bytes(b"tampered")
            errors = generate_release_checksums.verify_checksums(sums_path, root)
            self.assertEqual(len(errors), 1)
            self.assertIn("checksum mismatch", errors[0])

    def test_ci_and_release_workflows_structure(self) -> None:
        ci_text = (REPO_ROOT / ".github/workflows/ci.yml").read_text(encoding="utf-8")
        self.assertIn("python-and-lint:", ci_text)
        self.assertIn("ubuntu-latest", ci_text)
        self.assertIn("dotnet-check:", ci_text)
        self.assertIn("android-plugin-test:", ci_text)
        self.assertIn("windows-latest", ci_text)
        self.assertIn("actions/cache@v5", ci_text)
        self.assertIn(r"\.nuget\packages", ci_text)
        self.assertIn("permissions:\n  contents: read", ci_text)

        rel_text = (REPO_ROOT / ".github/workflows/release-tag.yml").read_text(encoding="utf-8")
        self.assertIn("'v*'", rel_text)
        self.assertIn("workflow_dispatch:", rel_text)
        self.assertIn("tools/release_audit.py --repo-scan", rel_text)
        self.assertIn("tools/extract_release_notes.py", rel_text)
        self.assertIn("--draft", rel_text)
        self.assertIn("--prerelease", rel_text)
        self.assertIn("permissions:\n  contents: read", rel_text)
        self.assertIn("^v[0-9]+\\.[0-9]+\\.[0-9]+([-.][A-Za-z0-9.]+)?$", rel_text)
        self.assertNotIn("${{ inputs.tag }}", rel_text.split("run: |", 1)[1])
        self.assertNotIn("${{ steps.meta.outputs.tag }}", rel_text.split("run: |", 1)[1].split("env:", 1)[0])

        ios_wf = (REPO_ROOT / ".github/workflows/ios-unsigned.yml").read_text(encoding="utf-8")
        self.assertIn("permissions:\n  contents: read", ios_wf)
        self.assertIn("default: '0.1.1'", ios_wf)

        tpl_wf = (REPO_ROOT / ".github/workflows/custom-templates.yml").read_text(encoding="utf-8")
        self.assertIn("permissions:\n  contents: read", tpl_wf)
        self.assertIn('--version "0.1.1-custom"', tpl_wf)
        self.assertNotIn("ilammy/msvc-dev-cmd@v1\n", tpl_wf)


if __name__ == "__main__":
    unittest.main()

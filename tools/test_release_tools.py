#!/usr/bin/env python3
"""Unit tests for release notes extraction, SHA256SUMS generation, and workflow contracts."""
from __future__ import annotations

import io
import os
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest import mock

from tools import extract_release_notes, generate_release_checksums, pack_media, release_audit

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
        self.assertIn("GODOT_MONO_MACOS_SHA256", ios_wf)
        self.assertIn("GODOT_EXPORT_TEMPLATES_SHA256", ios_wf)
        self.assertIn("shasum -a 256 -c -", ios_wf)
        self.assertIn("^[0-9]+\\.[0-9]+\\.[0-9]+", ios_wf)

        tpl_wf = (REPO_ROOT / ".github/workflows/custom-templates.yml").read_text(encoding="utf-8")
        self.assertIn("permissions:\n  contents: read", tpl_wf)
        self.assertIn('--version "0.1.1-custom"', tpl_wf)
        self.assertNotIn("ilammy/msvc-dev-cmd@v1\n", tpl_wf)
        self.assertIn("GODOT_MONO_WIN64_SHA256", tpl_wf)
        self.assertIn("GODOT_MONO_MACOS_SHA256", tpl_wf)
        self.assertIn("GODOT_EXPORT_TEMPLATES_SHA256", tpl_wf)
        self.assertIn("sha256sum -c -", tpl_wf)
        self.assertIn("shasum -a 256 -c -", tpl_wf)
        self.assertIn("92f8681e349ef1f90891b792da95e3b2b0bd1ed610b78018c58feb2d87e15a9d", ci_text)
        self.assertIn("sha256sum -c -", ci_text)

    def test_verify_checksums_rejects_traversal_absolute_and_empty(self) -> None:
        digest = "a" * 64
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            sums = root / "SHA256SUMS.txt"
            sums.write_text("\n\n", encoding="utf-8")
            empty_errs = generate_release_checksums.verify_checksums(sums, root)
            self.assertTrue(any("empty checksum manifest" in e for e in empty_errs), empty_errs)

            sums.write_text(f"{digest}  ../outside.zip\n{digest}  /etc/passwd\n", encoding="utf-8")
            path_errs = generate_release_checksums.verify_checksums(sums, root)
            self.assertEqual(len(path_errs), 2, path_errs)
            self.assertTrue(all("unsafe artifact path" in e for e in path_errs), path_errs)

    def test_pack_media_default_tolerance_and_godot_check_strict_flags(self) -> None:
        self.assertEqual(pack_media.DELTA_DEFAULT_JPG_TOLERANCE, 0)
        godot_check = (REPO_ROOT / "tools/godot_check.sh").read_text(encoding="utf-8")
        self.assertIn("unset WOLF_LIVE_RNG", godot_check)
        self.assertIn("-warnaserror", godot_check)
        self.assertIn("-c ExportRelease -warnaserror", godot_check)

    def test_release_audit_asset_audit_strict_and_hotkeys_scan(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "godot").mkdir(parents=True)
            win_home = "C:" + "/Users/" + "alice/secret"
            (root / "godot/HOTKEYS.md").write_text(f"Leak: {win_home}\n", encoding="utf-8")
            leaks = release_audit.repo_scan(root)
            self.assertTrue(any("godot/HOTKEYS.md" in e for e in leaks), leaks)

            fake_tools = root / "tools"
            fake_tools.mkdir(parents=True)
            fake_script = fake_tools / "release_audit.py"
            fake_script.write_text("", encoding="utf-8")
            with mock.patch.object(release_audit, "__file__", str(fake_script)):
                with mock.patch("sys.stdout", new=io.StringIO()):
                    self.assertEqual(release_audit.main(["--asset-audit"]), 0)
                    self.assertEqual(release_audit.main(["--asset-audit", "--strict"]), 1)

    def test_package_scripts_validate_proxy_mirror_and_semver(self) -> None:
        android_sh = (REPO_ROOT / "tools/package_android.sh").read_text(encoding="utf-8")
        self.assertIn("SAFE_PROXY_HOST_RE", android_sh)
        self.assertIn("SAFE_MIRROR_URL_RE", android_sh)
        ios_sh = (REPO_ROOT / "tools/package_ios.sh").read_text(encoding="utf-8")
        self.assertIn("^[0-9]+\\.[0-9]+\\.[0-9]+", ios_sh)

    def test_release_packager_bat_disables_delayed_expansion_and_avoids_call_on_args(self) -> None:
        bat_path = REPO_ROOT / "tools/release_packager.bat"
        bat_text = bat_path.read_text(encoding="utf-8")
        self.assertIn("setlocal EnableExtensions DisableDelayedExpansion", bat_text)
        self.assertNotIn("EnableDelayedExpansion", bat_text)

        arg_lines = [line.strip() for line in bat_text.splitlines() if "%*" in line]
        self.assertGreaterEqual(len(arg_lines), 5)
        for line in arg_lines:
            self.assertFalse(
                line.lower().startswith("call "),
                f"must not use 'call' when forwarding %*: {line}",
            )

        batch_section = bat_text.split("\n:try_python_bin_batch", 1)[1].split("\n:try_python\r\n", 1)[0]
        if "\n:try_python\n" in bat_text and "\n:try_python\r\n" not in bat_text:
            batch_section = bat_text.split("\n:try_python_bin_batch", 1)[1].split("\n:try_python\n", 1)[0]
        self.assertIn('call "%CAND_PY%" -c "%PY_VER_CHECK%"', batch_section)
        self.assertIn('"%CAND_PY%" "tools\\release_tui.py" %*', batch_section)

        if os.name == "nt":
            import shutil
            import sys

            with tempfile.TemporaryDirectory() as tmp:
                fake_root = Path(tmp) / "pack!dir"
                (fake_root / "tools").mkdir(parents=True)
                shutil.copy(bat_path, fake_root / "tools" / "release_packager.bat")
                (fake_root / "tools" / "release_tui.py").write_text(
                    "import sys; print('ARGV=' + repr(sys.argv[1:]))\n",
                    encoding="utf-8",
                )

                env_exe = os.environ.copy()
                env_exe["PYTHON_BIN"] = sys.executable
                proc_exe = subprocess.run(
                    ["cmd.exe", "/d", "/c", r"tools\release_packager.bat", "--note", r"D:\妹!生活\data", "^%OS^%"],
                    cwd=str(fake_root),
                    env=env_exe,
                    capture_output=True,
                    text=True,
                    encoding="utf-8",
                    errors="replace",
                    timeout=15,
                    check=False,
                )
                self.assertEqual(proc_exe.returncode, 0, proc_exe.stderr)
                self.assertIn("ARGV=['--note', 'D:\\\\妹!生活\\\\data', '%OS%']", proc_exe.stdout)

                py_bat = fake_root / "py_wrapper.bat"
                py_bat.write_text(f'@echo off\r\n"{sys.executable}" %*\r\n', encoding="utf-8")
                env_bat = os.environ.copy()
                env_bat["PYTHON_BIN"] = str(py_bat)
                proc_bat = subprocess.run(
                    ["cmd.exe", "/d", "/c", r"tools\release_packager.bat", "--note", r"D:\妹!生活\data", "^%OS^%"],
                    cwd=str(fake_root),
                    env=env_bat,
                    capture_output=True,
                    text=True,
                    encoding="utf-8",
                    errors="replace",
                    timeout=15,
                    check=False,
                )
                self.assertEqual(proc_bat.returncode, 0, proc_bat.stderr)
                self.assertIn("ARGV=['--note', 'D:\\\\妹!生活\\\\data', '%OS%']", proc_bat.stdout)

    def test_pack_media_collect_loose_entries_skips_symlinks_and_out_of_root(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            root = t / "Data"
            outside = t / "outside"
            (root / "Pictures").mkdir(parents=True)
            (root / "BasicData").mkdir(parents=True)
            outside.mkdir(parents=True)

            normal = root / "Pictures" / "normal.png"
            normal.write_bytes(b"png")
            (root / "BasicData" / "ignored.png").write_bytes(b"png")
            secret = outside / "secret.png"
            secret.write_bytes(b"secret")

            link_path = root / "Pictures" / "real_link.png"
            try:
                os.symlink(secret, link_path)
            except OSError:
                pass
            else:
                entries = pack_media.collect_loose_entries(root)
                self.assertEqual([rel for rel, _ in entries], ["Pictures/normal.png"])
                link_path.unlink()

            sym_file = root / "Pictures" / "mock_symlink.png"
            sym_file.write_bytes(b"stub")
            escaped_file = root / "Pictures" / "escaped.png"
            escaped_file.write_bytes(b"stub")

            orig_is_symlink = Path.is_symlink
            orig_resolve = Path.resolve

            def fake_is_symlink(self_path: Path) -> bool:
                if self_path.name == "mock_symlink.png":
                    return True
                return orig_is_symlink(self_path)

            def fake_resolve(self_path: Path, strict: bool = False) -> Path:
                if self_path.name == "escaped.png":
                    return orig_resolve(secret, strict=strict)
                return orig_resolve(self_path, strict=strict)

            with (
                mock.patch.object(Path, "is_symlink", fake_is_symlink),
                mock.patch.object(Path, "resolve", fake_resolve),
            ):
                entries = pack_media.collect_loose_entries(root)

            self.assertEqual([rel for rel, _ in entries], ["Pictures/normal.png"])


if __name__ == "__main__":
    unittest.main()

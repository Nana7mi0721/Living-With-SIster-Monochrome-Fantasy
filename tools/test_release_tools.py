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
        self.assertIn("python -m compileall -q tools converter oracle", ci_text)
        self.assertIn("find tools -name '*.sh' -exec bash -n {} +", ci_text)
        self.assertIn("pillow==", ci_text)
        self.assertIn("numpy==", ci_text)

        rel_text = (REPO_ROOT / ".github/workflows/release-tag.yml").read_text(encoding="utf-8")
        self.assertIn("'v*'", rel_text)
        self.assertIn("workflow_dispatch:", rel_text)
        self.assertIn("tools/release_audit.py --repo-scan", rel_text)
        self.assertIn("tools/extract_release_notes.py", rel_text)
        self.assertIn("--draft", rel_text)
        self.assertIn("--prerelease=false", rel_text)
        self.assertIn("gh release view", rel_text)
        self.assertIn("isDraft", rel_text)
        self.assertIn("permissions:\n  contents: read", rel_text)
        self.assertIn("^v[0-9]+\\.[0-9]+\\.[0-9]+([-.][A-Za-z0-9.]+)?$", rel_text)
        self.assertNotIn("${{ inputs.tag }}", rel_text.split("run: |", 1)[1])
        self.assertNotIn("${{ steps.meta.outputs.tag }}", rel_text.split("run: |", 1)[1].split("env:", 1)[0])

        ios_wf = (REPO_ROOT / ".github/workflows/ios-unsigned.yml").read_text(encoding="utf-8")
        self.assertIn("permissions:\n  contents: read", ios_wf)
        self.assertIn("default: '0.1.2'", ios_wf)
        self.assertIn("GODOT_MONO_MACOS_SHA256", ios_wf)
        self.assertIn("GODOT_EXPORT_TEMPLATES_SHA256", ios_wf)
        self.assertIn("shasum -a 256 -c -", ios_wf)
        self.assertIn("^[0-9]+\\.[0-9]+\\.[0-9]+", ios_wf)
        self.assertIn("pillow==", ios_wf)

        tpl_wf = (REPO_ROOT / ".github/workflows/custom-templates.yml").read_text(encoding="utf-8")
        self.assertIn("permissions:\n  contents: read", tpl_wf)
        self.assertIn('--version "0.1.1-custom"', tpl_wf)
        self.assertNotIn("ilammy/msvc-dev-cmd@v1\n", tpl_wf)
        self.assertIn("GODOT_MONO_WIN64_SHA256", tpl_wf)
        self.assertIn("GODOT_MONO_MACOS_SHA256", tpl_wf)
        self.assertIn("GODOT_EXPORT_TEMPLATES_SHA256", tpl_wf)
        self.assertIn("sha256sum -c -", tpl_wf)
        self.assertIn("shasum -a 256 -c -", tpl_wf)
        self.assertIn("scons==", tpl_wf)
        self.assertIn("pillow==", tpl_wf)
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
        common_py = (REPO_ROOT / "tools/release/common.py").read_text(encoding="utf-8")
        self.assertIn("validate_semver_version", common_py)
        android_py = (REPO_ROOT / "tools/release/android_packager.py").read_text(encoding="utf-8")
        self.assertIn("SAFE_PROXY_HOST_RE", android_py)
        self.assertIn("SAFE_MIRROR_URL_RE", android_py)
        self.assertIn("validate_semver_version", android_py)
        ios_py = (REPO_ROOT / "tools/release/ios_packager.py").read_text(encoding="utf-8")
        self.assertIn("validate_semver_version", ios_py)
        win_py = (REPO_ROOT / "tools/release/win_packager.py").read_text(encoding="utf-8")
        self.assertIn("validate_semver_version", win_py)
        self.assertIn("if not args.demo:", win_py)

        from release.common import validate_semver_version

        validate_semver_version("0.1.1")
        validate_semver_version("0.2.0-rc.1")
        for bad in ("01.0.0", "0.1.1-01", "bad/../1"):
            with self.assertRaises(ValueError):
                validate_semver_version(bad)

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

    def test_pack_media_prune_protects_delta_base_and_checks_utf8_len(self) -> None:
        from PIL import Image

        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            im = Image.new("RGBA", (32, 32), (10, 20, 30, 255))
            buf = io.BytesIO()
            im.save(buf, format="PNG")
            base_bytes = buf.getvalue()

            patch_im = Image.new("RGBA", (8, 8), (200, 10, 10, 255))
            patch_bytes = pack_media._encode_delta_webp(patch_im, method=6, exact=True)
            delta_bytes = pack_media._pack_delta_blob(
                1, "cg/unreferenced_base.png", base_bytes, 32, 32, 0, 0, 8, 8, patch_bytes
            )
            mapchip_base_delta = pack_media._pack_delta_blob(
                1, "MapChip/base_tile.png", base_bytes, 32, 32, 0, 0, 8, 8, patch_bytes
            )

            src_pak = t / "src.pak"
            pack_media.write_pak(
                [
                    ("cg/unreferenced_base.png", base_bytes),
                    ("cg/live_variant.png", delta_bytes),
                    ("MapChip/base_tile.png", base_bytes),
                    ("cg/mapchip_variant.png", mapchip_base_delta),
                    ("cg/dead.png", base_bytes),
                ],
                src_pak,
            )

            gd = t / "game_data"
            gd.mkdir()
            (gd / "programs.json").write_text(
                '{"common_events": [{"commands": [{"op": 140, "strings": ["cg/live_variant.png", "cg/mapchip_variant.png"]}]}]}',
                encoding="utf-8",
            )
            (gd / "database.json").write_text("{}", encoding="utf-8")
            (gd / "map_tiles.json").write_text("{}", encoding="utf-8")
            (gd / "manifest.json").write_text('{"assets": []}', encoding="utf-8")

            # Copy-prune mode must protect existing delta base images from pruning.
            out_copy = t / "out_copy.pak"
            rc_copy = pack_media.main(
                ["--from-pak", str(src_pak), "--prune-game-data", str(gd), "--out", str(out_copy)]
            )
            self.assertEqual(rc_copy, 0)
            copy_entries = dict(pack_media.read_pak_entries(out_copy))
            self.assertIn("cg/unreferenced_base.png", copy_entries)
            self.assertIn("cg/live_variant.png", copy_entries)
            self.assertIn("MapChip/base_tile.png", copy_entries)
            self.assertNotIn("cg/dead.png", copy_entries)

            # Lossless-prune mode must protect both unreferenced and MapChip delta bases.
            out_lossless = t / "out_lossless.pak"
            rc_lossless = pack_media.main(
                ["--from-pak", str(src_pak), "--prune-game-data", str(gd), "--lossless", "--out", str(out_lossless), "--jobs", "1"]
            )
            self.assertEqual(rc_lossless, 0)
            lossless_entries = dict(pack_media.read_pak_entries(out_lossless))
            self.assertEqual(lossless_entries["cg/unreferenced_base.png"], base_bytes)
            self.assertEqual(lossless_entries["MapChip/base_tile.png"], base_bytes)
            self.assertIn("cg/live_variant.png", lossless_entries)
            self.assertIn("cg/mapchip_variant.png", lossless_entries)
            self.assertNotIn("cg/dead.png", lossless_entries)

            # UTF-8 byte length validation (> 65535 bytes must be rejected even if char count <= 65535).
            cjk_over = "cg/" + ("妹" * 25000) + ".png"
            self.assertLessEqual(len(cjk_over), 0xFFFF)
            self.assertGreater(len(cjk_over.encode("utf-8")), 0xFFFF)
            self.assertFalse(pack_media._is_valid_delta_base_path(cjk_over))
            self.assertTrue(pack_media._is_valid_delta_base_path("cg/正常_base.png"))

    def test_release_audit_repo_scan_uses_git_ls_files_and_excludes_safe_paths(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / ".git").mkdir()
            (root / "custom_dir").mkdir()
            (root / "docs/vendor").mkdir(parents=True)
            (root / "tools").mkdir()
            win_home = "C:" + "/Users/" + "alice/secret"
            (root / "custom_dir/leak.txt").write_text(f"Leak: {win_home}\n", encoding="utf-8")
            (root / "docs/vendor/NOTICE.txt").write_text(f"Ignored vendor path: {win_home}\n", encoding="utf-8")
            (root / "tools/local_privacy_patterns.txt").write_text("LOCAL_ONLY_TOKEN\n", encoding="utf-8")
            (root / "custom_dir/binary.png").write_bytes(b"\x89PNG\r\n\x1a\n" + win_home.encode("utf-8"))

            git_stdout = b"\0".join(
                [
                    b"custom_dir/leak.txt",
                    b"custom_dir/untracked_leak.java",
                    b"docs/vendor/NOTICE.txt",
                    b"tools/local_privacy_patterns.txt",
                    b"custom_dir/binary.png",
                ]
            ) + b"\0"
            (root / "custom_dir/untracked_leak.java").write_text(f"// {win_home}\n", encoding="utf-8")
            fake_proc = subprocess.CompletedProcess(
                ["git", "ls-files", "-z", "--cached", "--others", "--exclude-standard"],
                0,
                stdout=git_stdout,
                stderr=b"",
            )
            with mock.patch.object(release_audit.subprocess, "run", return_value=fake_proc) as run_mock:
                leaks = release_audit.repo_scan(root)
            run_args = run_mock.call_args.args[0]
            self.assertIn("--others", run_args)
            self.assertIn("--exclude-standard", run_args)
            self.assertEqual(len(leaks), 2, leaks)
            self.assertTrue(any("custom_dir/leak.txt" in item for item in leaks), leaks)
            self.assertTrue(any("custom_dir/untracked_leak.java" in item for item in leaks), leaks)

    def test_release_audit_dist_scans_text_files_for_privacy_leaks(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            dist = Path(tmp) / "dist"
            (dist / "game").mkdir(parents=True)
            (dist / "game_data").mkdir(parents=True)
            (dist / "work/all").mkdir(parents=True)
            win_home = "C:" + "/Users/" + "alice/secret"
            (dist / "README.txt").write_text(f"leaked path: {win_home}\n", encoding="utf-8")
            errors, _ = release_audit.audit(dist)
            self.assertTrue(
                any("privacy/path leak" in err and "README.txt" in err for err in errors),
                errors,
            )

    def test_pack_media_write_pak_rejects_path_exceeding_u16_utf8_bytes(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            out_pak = Path(tmp) / "too_long.pak"
            over_path = "cg/" + ("妹" * 22000) + ".png"
            self.assertGreater(len(over_path.encode("utf-8")), 0xFFFF)
            with self.assertRaises(ValueError):
                pack_media.write_pak([(over_path, b"data")], out_pak)
            self.assertFalse(out_pak.exists())

    def test_verify_release_runs_zipalign_16kb_check_and_reports_skip_when_missing(self) -> None:
        import zipfile
        from tools.release import verify as release_verify

        class _FakeUi:
            def __init__(self) -> None:
                self.lines: list[str] = []

            def print(self, msg: str = "", *_args, **_kwargs) -> None:
                self.lines.append(str(msg))

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            apk = root / "dist/android/0.1.2/LWSMF-0.1.2-android-arm64.apk"
            apk.parent.mkdir(parents=True)
            with zipfile.ZipFile(apk, "w") as zf:
                zf.writestr("lib/arm64-v8a/libgodot_android.so", b"\x00" * 1024)

            commands: list[list[str]] = []

            def _fake_run_cmd(cmd, _env, _cwd, _label, _ui):
                commands.append(list(cmd))
                return 0, []

            ui_with_tool = _FakeUi()
            with (
                mock.patch.object(release_verify, "_find_zipalign", return_value="/sdk/build-tools/36.1.0/zipalign"),
                mock.patch.object(
                    release_verify,
                    "verify_android_apk_icons",
                    return_value=([], {"libgodot_bytes": 1024, "brotli_json": True, "fg_bbox": (0, 0, 1, 1), "bg_hex": "#ffffff"}),
                ),
            ):
                rc = release_verify.verify_dist_artifacts(root, "0.1.2", ui_with_tool, _fake_run_cmd)
            self.assertEqual(rc, 0)
            self.assertTrue(
                any(cmd[:5] == ["/sdk/build-tools/36.1.0/zipalign", "-c", "-P", "16", "4"] for cmd in commands),
                commands,
            )

            commands.clear()
            ui_no_tool = _FakeUi()
            with (
                mock.patch.object(release_verify, "_find_zipalign", return_value=None),
                mock.patch.object(
                    release_verify,
                    "verify_android_apk_icons",
                    return_value=([], {"libgodot_bytes": 1024, "brotli_json": True, "fg_bbox": (0, 0, 1, 1), "bg_hex": "#ffffff"}),
                ),
            ):
                rc_skip = release_verify.verify_dist_artifacts(root, "0.1.2", ui_no_tool, _fake_run_cmd)
            self.assertEqual(rc_skip, 0)
            self.assertTrue(any("SKIP" in line and "zipalign" in line for line in ui_no_tool.lines), ui_no_tool.lines)


if __name__ == "__main__":
    unittest.main()

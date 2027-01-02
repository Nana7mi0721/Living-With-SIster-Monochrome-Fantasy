#!/usr/bin/env python3
"""Unit tests for release notes extraction, SHA256SUMS generation, and workflow contracts."""
from __future__ import annotations

import hashlib
import io
import os
import re
import shutil
import subprocess
import tempfile
import unittest
import zipfile
from pathlib import Path
from unittest import mock

from converter.export.programs import encode_lwsbin
from tools import brotli_json, extract_release_notes, generate_release_checksums, pack_media, release_audit
from tools import visual_regression
from tools.release import ios_packager, verify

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

    def test_ci_shell_gate_detects_syntax_error_in_second_script(self) -> None:
        bash_bin = shutil.which("bash")
        if not bash_bin:
            self.skipTest("requires Bash")
        ci = (REPO_ROOT / ".github/workflows/ci.yml").read_text(encoding="utf-8")
        command = next(s.strip().removeprefix("run: ") for s in ci.splitlines() if "find tools -name" in s)
        instructions = (REPO_ROOT / "AGENTS.md").read_text(encoding="utf-8")
        self.assertIn(f"`{command}`", instructions)
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "tools").mkdir()
            for name in ("first script.sh", "second script.sh", "third script.sh"):
                (root / "tools" / name).write_bytes(b"echo ok\n")

            def bash(script):
                env = {k: v for k, v in os.environ.items() if k != "BASH_ENV"}
                return subprocess.run(
                    [bash_bin, "--noprofile", "--norc", "-e", "-o", "pipefail", "-c", script],
                    cwd=root, env=env, capture_output=True, timeout=15,
                )

            files = bash("find tools -name '*.sh' -print0").stdout.rstrip(b"\0").split(b"\0")
            self.assertEqual(len(files), 3)
            self.assertEqual(bash(command).returncode, 0)
            (root / files[1].decode()).write_bytes(b"if true; then\n")
            failure = bash(command)
            self.assertNotEqual(failure.returncode, 0)
            self.assertIn(files[1], failure.stderr)

    def test_ci_and_release_workflows_structure(self) -> None:
        ci_text = (REPO_ROOT / ".github/workflows/ci.yml").read_text(encoding="utf-8")
        self.assertIn("python-and-lint:", ci_text)
        self.assertIn("ubuntu-latest", ci_text)
        self.assertIn("dotnet-check:", ci_text)
        self.assertIn("android-plugin-test:", ci_text)
        self.assertIn("windows-latest", ci_text)
        self.assertIn("actions/cache@caa296126883cff596d87d8935842f9db880ef25 # v5", ci_text)
        for wf_name in ("ci.yml", "release-tag.yml", "ios-unsigned.yml", "custom-templates.yml"):
            wf_text = (REPO_ROOT / ".github/workflows" / wf_name).read_text(encoding="utf-8")
            for line in wf_text.splitlines():
                stripped = line.strip()
                if stripped.startswith("uses:") or stripped.startswith("- uses:"):
                    self.assertRegex(stripped, r"uses:\s+[^@\s]+@[0-9a-f]{40}(\s+#.*)?$", f"{wf_name}: {stripped}")
        self.assertIn(r"\.nuget\packages", ci_text)
        self.assertIn("permissions:\n  contents: read", ci_text)
        self.assertIn("python -m compileall -q tools converter oracle", ci_text)
        self.assertIn("find tools -name '*.sh' -exec bash -c", ci_text)
        self.assertIn('bash -n "$f" || status=1', ci_text)
        self.assertIn('{ yes || true; } | "$SDKMANAGER" --sdk_root="$SDK_ROOT" --licenses >/dev/null', ci_text)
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
        self.assertIn('--version "0.1.2"', tpl_wf)
        self.assertEqual(tpl_wf.count("python-version: '3.12'"), 3)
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

    def test_release_audit_dist_validates_binary_with_or_without_json(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            dist = Path(tmp)
            for name in release_audit.REQUIRED_FILES:
                path = dist / name
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(b"{}")
            pack_media.write_pak([("Lolita.ttf", b"font")], dist / "work/all/media.pak")
            gd = dist / "game_data"
            (gd / "database.json").write_bytes(b"{}")
            (gd / "map_tiles.json").write_bytes(b"{}")
            data = encode_lwsbin({
                "common_events": [{"id": 9, "title": "Start", "slots": [{"op": 0}]}],
                "maps": [{"id": 1, "file": "Map001.mps", "name": "Map", "width": 10, "height": 12}],
            })
            binary = gd / "programs.lwsbin"
            for with_json in (False, True):
                if with_json:
                    (gd / "programs.json").write_bytes(b"{}")
                for payload in (data, b"", data[:10], data[:-1], b"X" + data[1:], data + b"x"):
                    with self.subTest(with_json=with_json, length=len(payload)):
                        binary.write_bytes(payload)
                        with mock.patch("sys.stdout", new_callable=io.StringIO) as output:
                            result = release_audit.main(["--dist", str(dist)])
                        if payload == data:
                            self.assertEqual(result, 0, output.getvalue())
                        else:
                            self.assertEqual(result, 1)
                            self.assertIn("game_data/programs.lwsbin", output.getvalue())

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

    def test_release_audit_lossless_mapchip_pruning_and_json_brotli_privacy(self) -> None:
        import json
        import brotli_json

        with tempfile.TemporaryDirectory() as tmp:
            dist = Path(tmp) / "dist"
            for name in release_audit.REQUIRED_FILES:
                path = dist / name
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(b"{}")
            gd = dist / "game_data"
            (gd / "programs.json").write_text("{}", encoding="utf-8")
            (gd / "database.json").write_text("{}", encoding="utf-8")
            (gd / "map_tiles.json").write_text("{}", encoding="utf-8")
            (gd / "manifest.json").write_text(
                json.dumps(
                    {
                        "assets": [
                            {"logical": "MapChip/town.png"},
                            {"logical": "Picture/hero.png"},
                        ]
                    }
                ),
                encoding="utf-8",
            )
            webp_stub = b"RIFF\x0c\x00\x00\x00WEBP\x00\x00\x00\x00"
            pack_media.write_pak([("Picture/hero.png", webp_stub)], dist / "work/all/media.pak")

            # Auto-detected lossless WebP media.pak allows pruned MapChip entries without --lossless.
            errors_auto, _ = release_audit.audit(dist, strict=True)
            self.assertEqual(errors_auto, [])

            # Non-MapChip missing assets must still fail strict manifest audit.
            (gd / "manifest.json").write_text(
                json.dumps(
                    {
                        "assets": [
                            {"logical": "MapChip/town.png"},
                            {"logical": "Picture/hero.png"},
                            {"logical": "Picture/missing.png"},
                        ]
                    }
                ),
                encoding="utf-8",
            )
            errors_missing, _ = release_audit.audit(dist, strict=True)
            self.assertTrue(
                any("Picture/missing.png" in err for err in errors_missing),
                errors_missing,
            )

            # Non-WebP copy media.pak rejects missing MapChip unless lossless=True is requested.
            (gd / "manifest.json").write_text(
                json.dumps({"assets": [{"logical": "MapChip/town.png"}, {"logical": "Picture/hero.png"}]}),
                encoding="utf-8",
            )
            pack_media.write_pak([("Picture/hero.png", b"\x89PNG\r\n\x1a\n")], dist / "work/all/media.pak")
            errors_copy, _ = release_audit.audit(dist, strict=True)
            self.assertTrue(any("MapChip/town.png" in err for err in errors_copy), errors_copy)
            errors_forced, _ = release_audit.audit(dist, strict=True, lossless=True)
            self.assertEqual(errors_forced, [])

            # Decoded JSON string scan catches backslash-escaped paths in plain JSON and Brotli .json.br.
            escaped_win_home = "C:" + "\\Users\\" + "alice\\Documents\\secret.txt"
            (gd / "database.json").write_text(json.dumps({"source": escaped_win_home}), encoding="utf-8")
            (gd / "map_tiles.json").unlink()
            (gd / "map_tiles.json.br").write_bytes(
                brotli_json.compress_bytes(json.dumps({"origin": escaped_win_home}).encode("utf-8"))
            )
            errors_priv, _ = release_audit.audit(dist, strict=True, lossless=True)
            self.assertTrue(
                any("privacy/path leak" in err and "database.json" in err for err in errors_priv),
                errors_priv,
            )
            self.assertTrue(
                any("privacy/path leak" in err and "map_tiles.json.br" in err for err in errors_priv),
                errors_priv,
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
                zf.writestr("lib/arm64-v8a/libgodot_android.so", b"\x7fELF" + b"\x00" * 14 + b"\xb7\x00" + b"\x00" * 1004)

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

    def test_verify_sha256_manifest_rejects_traversal_and_symlink(self) -> None:
        from tools.release import verify as release_verify

        digest = "b" * 64
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            target = root / "artifact.zip"
            target.write_bytes(b"ok")
            good_sha = generate_release_checksums.sha256_file(target)
            manifest = root / "SHA256SUMS.txt"
            manifest.write_text(f"{good_sha}  artifact.zip\n", encoding="utf-8")
            self.assertEqual(release_verify.verify_sha256_manifest(manifest, root), [])

            manifest.write_text(f"{digest}  ../escape.zip\n{digest}  /abs.zip\n", encoding="utf-8")
            errs = release_verify.verify_sha256_manifest(manifest, root)
            self.assertEqual(len(errs), 2, errs)
            self.assertTrue(all("unsafe artifact path" in e for e in errs), errs)

            manifest.write_text(f"{good_sha}  artifact.zip\n", encoding="utf-8")
            orig_is_symlink = Path.is_symlink

            def fake_symlink(self_path: Path) -> bool:
                return self_path.name == "artifact.zip" or orig_is_symlink(self_path)

            with mock.patch.object(Path, "is_symlink", autospec=True, side_effect=fake_symlink):
                sym_errs = release_verify.verify_sha256_manifest(manifest, root)
            self.assertTrue(any("symlink" in e for e in sym_errs), sym_errs)

    def test_android_packaging_preserves_existing_mobile_data(self) -> None:
        from tools.release import android_packager

        for flags, failure, expected in (
            (["--dry-run"], None, 0),
            (["--build-android-plugin"], None, 0),
            ([], RuntimeError("preflight failed"), 1),
            ([], None, 1),
        ):
            with self.subTest(flags=flags, failure=failure), tempfile.TemporaryDirectory() as tmp:
                root = Path(tmp)
                marker = root / "godot/mobile_data/keep"
                marker.parent.mkdir(parents=True)
                marker.write_bytes(b"original")
                (root / "media.pak").touch()
                tpl = root / "work/out/templates/android/android_release.apk"
                tpl.parent.mkdir(parents=True, exist_ok=True)
                tpl.write_bytes(b"tpl")
                args = android_packager.parse_args([*flags, "--media-pak", "media.pak"])
                run_step = mock.Mock(side_effect=failure)
                with mock.patch("builtins.print"), mock.patch.multiple(
                    android_packager,
                    resolve_godot_bin=mock.Mock(return_value="godot"),
                    resolve_dotnet_bin=mock.Mock(return_value="dotnet"),
                    find_gradle_java_home=mock.Mock(return_value=None),
                    resolve_custom_template=mock.Mock(return_value=tpl),
                    _build_android_importer_plugin=mock.Mock(),
                    run_step=run_step,
                ):
                    self.assertEqual(android_packager.package_android(args, root), expected)
                self.assertFalse(any("stage" in call.args[0] for call in run_step.call_args_list))
                self.assertEqual(marker.read_bytes(), b"original")

    def test_temp_solution_removes_only_generated_files(self) -> None:
        from tools.release import common

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            sln = root / "godot/Lwsmf.sln"
            sln.parent.mkdir()
            slnx = sln.with_suffix(".slnx")
            slnx.write_bytes(b"original")

            def create_solution(cmd, **kwargs):
                if cmd[1] == "new":
                    sln.touch()
                return subprocess.CompletedProcess(cmd, 0)

            with mock.patch.object(common.subprocess, "run", side_effect=create_solution):
                with common.temp_solution(root, "dotnet") as solution:
                    self.assertEqual(solution, sln)
                    self.assertTrue(sln.is_file())
            self.assertFalse(sln.exists())
            self.assertEqual(slnx.read_bytes(), b"original")

    def test_release_common_atomic_writes_and_template_dir_fallback(self) -> None:
        from tools.release import common as release_common

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            dest = root / "out.txt"
            release_common.write_text_atomic(dest, "line1\r\nline2\n")
            self.assertEqual(dest.read_bytes(), b"line1\nline2\n")
            self.assertEqual([p.name for p in root.iterdir()], ["out.txt"])

            with mock.patch.object(release_common.os, "replace", side_effect=OSError("disk full")):
                with self.assertRaises(OSError):
                    release_common.write_text_atomic(dest, "should-not-replace")
            self.assertEqual(dest.read_bytes(), b"line1\nline2\n")
            self.assertEqual([p.name for p in root.iterdir()], ["out.txt"])

            tpl_dir = root / "templates"
            tpl_dir.mkdir()
            (tpl_dir / "android_source.zip").write_bytes(b"PK")
            with mock.patch.object(release_common.env_check, "godot_templates_dir", return_value=tpl_dir):
                found = release_common.resolve_android_source_zip(root)
            self.assertEqual(found, tpl_dir / "android_source.zip")

    def test_release_common_redacts_command_credentials_and_surfaces_restore_failure(self) -> None:
        from tools.release import common as release_common

        command = [
            "java",
            "-Dhttps.proxyPassword=https-password",
            "-Dhttp.proxyPassword=http-password",
            "-Dhttp.proxyUser=proxy-user",
            "--ks-pass",
            "pass:keystore-password",
            "--key-pass=pass:key-password",
            "http://proxy-user:url-password@example.com",
        ]
        redacted = release_common.redact_command(command)
        for value in ("https-password", "http-password", "proxy-user", "keystore-password", "key-password", "url-password"):
            self.assertNotIn(value, redacted)
        self.assertIn("***", redacted)

        with mock.patch.object(
            release_common.subprocess,
            "run",
            return_value=subprocess.CompletedProcess(command, 1),
        ):
            with self.assertRaisesRegex(RuntimeError, "command failed") as failure:
                release_common.run_step(command)
        for value in ("https-password", "http-password", "proxy-user", "keystore-password", "key-password", "url-password"):
            self.assertNotIn(value, str(failure.exception))

        with tempfile.TemporaryDirectory() as tmp:
            target = Path(tmp) / "export_presets.cfg"
            target.write_bytes(b"original")
            with mock.patch.object(release_common, "write_bytes_atomic", side_effect=OSError("restore failed")):
                with self.assertRaisesRegex(RuntimeError, "failed to restore temporary files"):
                    with release_common.backup_files((target,)):
                        target.write_bytes(b"temporary")

    def test_windows_program_binary_stays_fresh_in_stage_and_zip(self) -> None:
        from tools.release import win_packager

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            src = root / "src"
            src.mkdir()
            source = src / "programs.json"
            source.write_bytes(b'{ "common_events": [] }')
            binary = src / "programs.lwsbin"
            binary.write_bytes(b"program index")
            stamp = 1_700_000_001_000_000_000
            os.utime(source, ns=(stamp, stamp))
            os.utime(binary, ns=(stamp, stamp))
            for brotli in (False, True):
                with self.subTest(brotli=brotli):
                    package = root / ("compressed" if brotli else "plain")
                    staged = package / "game_data"
                    fallback = "programs.json.br" if brotli else "programs.json"
                    self.assertEqual(brotli_json.stage_game_data_dir(src, staged, use_brotli=brotli), 2)
                    staged_mtime = (staged / binary.name).stat().st_mtime_ns
                    self.assertGreaterEqual(staged_mtime, (staged / fallback).stat().st_mtime_ns)
                    archive = package.with_suffix(".zip")
                    win_packager._create_zip_and_ledger(package, archive)
                    with zipfile.ZipFile(archive) as zf:
                        prefix = f"{package.name}/game_data/"
                        self.assertEqual(zf.read(prefix + binary.name), binary.read_bytes())
                        index = zf.getinfo(prefix + binary.name)
                        self.assertGreaterEqual(index.date_time, zf.getinfo(prefix + fallback).date_time)

    def test_windows_verifier_rejects_invalid_optional_program_binary(self) -> None:
        from tools.release import verify

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            package, _ = verify.windows_dist_paths(root, "0.1.2")
            package.parent.mkdir()
            archive = package.with_name(f"{package.name}.zip")
            prefix = f"{package.name}/game_data/"
            for data, second, result in ((None, 0, 0), (b"index", 2, 0), (b"", 2, 1), (b"index", 0, 1)):
                with self.subTest(data=data, second=second):
                    with zipfile.ZipFile(archive, "w") as zf:
                        zf.writestr(zipfile.ZipInfo(prefix + "programs.json", (2025, 1, 1, 0, 0, 2)), b"{}")
                        if data is not None:
                            info = zipfile.ZipInfo(prefix + "programs.lwsbin", (2025, 1, 1, 0, 0, second))
                            zf.writestr(info, data)
                    self.assertEqual(verify.verify_dist_artifacts(root, "0.1.2", mock.Mock(), mock.Mock()), result)

    def test_win_packager_render_iss_template_escapes_quotes_and_rejects_newlines(self) -> None:
        from tools.release import win_packager

        tmpl = (
            "[Setup]\n"
            'AppName=@APP_NAME@\n'
            "[Languages]\n"
            "@EXTRA_LANGUAGES@\n"
            "[Files]\n"
            'Source: "@STAGE_DIR@\\*"; DestDir: "{app}"\n'
            "[Code]\n"
            "  WelcomeTitle.Caption := 'Install @APP_NAME@ @APP_VERSION@';\n"
        )
        rendered = win_packager.render_iss_template(
            tmpl,
            {
                "@APP_NAME@": 'Bob\'s "Game"',
                "@APP_VERSION@": "1.0.0",
                "@STAGE_DIR@": r'C:\pkg "dir"',
            },
            extra_langs='Name: "chinesesimplified"; MessagesFile: "C:\\isl\\zh.isl"',
        )
        self.assertIn('AppName=Bob\'s ""Game""', rendered)
        self.assertIn('Source: "C:\\pkg ""dir""\\*"', rendered)
        self.assertIn("WelcomeTitle.Caption := 'Install Bob''s \"Game\" 1.0.0';", rendered)

        with self.assertRaises(ValueError):
            win_packager.render_iss_template(
                tmpl,
                {"@APP_NAME@": "bad\n[Run]\nFilename: evil", "@APP_VERSION@": "1.0.0", "@STAGE_DIR@": "C:\\x"},
                extra_langs='Name: "en"; MessagesFile: "en.isl"',
            )

    def test_wolfmpk1_bounds_validation_in_pack_media_and_audit(self) -> None:
        import struct
        from tools import audit_cross_platform_assets

        def _build_pak_with_entry(path: Path, off: int, sz: int, *, index_off_override: int | None = None, index_sz_override: int | None = None) -> None:
            name = b"a.bin"
            idx_plain = struct.pack("<HQQI", len(name), off, sz, 0) + name
            body = b"\x00" * 16
            idx_off = pack_media.HEADER_SIZE + len(body)
            hdr_idx_off = idx_off if index_off_override is None else index_off_override
            hdr_idx_sz = len(idx_plain) if index_sz_override is None else index_sz_override
            header = struct.pack("<8sHHIQQ", pack_media.MAGIC, pack_media.VERSION, 0, 1, hdr_idx_off, hdr_idx_sz)
            path.write_bytes(header + body + pack_media.xor_bytes(idx_plain, idx_off))

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            # Entry offset pointing into header.
            bad_hdr_off = root / "bad_hdr_off.pak"
            _build_pak_with_entry(bad_hdr_off, 4, 8)
            with self.assertRaises(ValueError):
                pack_media.read_pak_index(bad_hdr_off)
            with self.assertRaises(ValueError):
                audit_cross_platform_assets.read_pak_toc(bad_hdr_off)

            # Entry size overlapping into index section.
            bad_overlap = root / "bad_overlap.pak"
            _build_pak_with_entry(bad_overlap, pack_media.HEADER_SIZE, 32)
            with self.assertRaises(ValueError):
                pack_media.read_pak_entries(bad_overlap)
            with self.assertRaises(ValueError):
                audit_cross_platform_assets.read_pak_toc(bad_overlap)

            # Header index_offset past EOF.
            bad_idx_off = root / "bad_idx_off.pak"
            _build_pak_with_entry(bad_idx_off, pack_media.HEADER_SIZE, 4, index_off_override=999999)
            with self.assertRaises(ValueError):
                pack_media.read_pak_index(bad_idx_off)

            # Header index_size exceeding remaining bytes.
            bad_idx_sz = root / "bad_idx_sz.pak"
            _build_pak_with_entry(bad_idx_sz, pack_media.HEADER_SIZE, 4, index_sz_override=9999)
            with self.assertRaises(ValueError):
                audit_cross_platform_assets.read_pak_toc(bad_idx_sz)

    def test_lint_decisions_uses_sanitized_git_env(self) -> None:
        from tools import lint_decisions

        with mock.patch.dict(os.environ, {"GIT_CONFIG_COUNT": "1", "GIT_CONFIG_KEY_0": "core.x"}, clear=False):
            env = lint_decisions.sanitized_git_env()
        self.assertNotIn("GIT_CONFIG_COUNT", env)
        self.assertNotIn("GIT_CONFIG_KEY_0", env)


class AndroidEngineTests(unittest.TestCase):
    header = b"\x7fELF\x02\x01\x01" + bytes(9) + b"\x03\x00\xb7\x00"
    engine = "lib/arm64-v8a/libgodot_android.so"

    def test_large_pruned_engine_passes_without_size_cutoff(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            apk = Path(tmp) / "large.apk"
            with zipfile.ZipFile(apk, "w", zipfile.ZIP_DEFLATED, compresslevel=1) as zf:
                with zf.open(self.engine, "w") as stream:
                    stream.write(self.header + b"GLES3\x00GodotPhysicsServer3D\x00JoltPhysicsServer3D")
                    for _ in range(61):
                        stream.write(bytes(1 << 20))
            self.assertIsNone(verify._android_engine_issue(apk))

    def test_unpruned_renderers_are_rejected_across_read_boundaries(self) -> None:
        for marker in (b"SwappyVk_queuePresent", b"RendererSceneRenderRD", b"OpenXRInterface"):
            with self.subTest(marker=marker), tempfile.TemporaryDirectory() as tmp:
                apk = Path(tmp) / "official.apk"
                with zipfile.ZipFile(apk, "w") as zf:
                    zf.writestr(self.engine, self.header + bytes((1 << 20) - 3) + marker)
                self.assertIn(marker.decode("ascii"), verify._android_engine_issue(apk) or "")

    def test_engine_must_be_present_and_aarch64_elf(self) -> None:
        for data in (None, b"\x7fELF", bytes(18) + b"\xb7\x00", self.header[:-2] + b"\x3e\x00"):
            with self.subTest(data=data), tempfile.TemporaryDirectory() as tmp:
                apk = Path(tmp) / "invalid.apk"
                with zipfile.ZipFile(apk, "w") as zf:
                    if data is not None:
                        zf.writestr(self.engine, data)
                self.assertIsNotNone(verify._android_engine_issue(apk))

    def test_physics_symbols_without_gles3_are_rejected(self) -> None:
        for marker in (b"GodotPhysicsServer3D", b"JoltPhysicsServer3D"):
            with self.subTest(marker=marker), tempfile.TemporaryDirectory() as tmp:
                apk = Path(tmp) / "physics.apk"
                with zipfile.ZipFile(apk, "w") as zf:
                    zf.writestr(self.engine, self.header + marker)
                self.assertIn("3D physics", verify._android_engine_issue(apk) or "")


class VisualCaptureTests(unittest.TestCase):
    def test_missing_executable_preserves_existing_pngs(self) -> None:
        with tempfile.TemporaryDirectory() as tmp, mock.patch.object(
            visual_regression, "find_godot", side_effect=FileNotFoundError
        ):
            unrelated = Path(tmp) / "notes.png"
            previous = Path(tmp) / "01_title_menu.png"
            for path in (unrelated, previous):
                path.write_bytes(b"original")
            with self.assertRaises(FileNotFoundError):
                visual_regression.main(["--out-dir", tmp])
            for path in (unrelated, previous):
                self.assertEqual(path.read_bytes(), b"original")

    def test_only_fresh_allowlisted_images_are_published_and_included_in_sheet(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            out = Path(tmp)
            (out / "notes.png").write_bytes(b"unrelated")
            (out / "06_retail_dlc_stage.png").write_bytes(b"stale")

            def capture(*args, env, **kwargs):
                stage = Path(env["LWsmf_VISUAL_OUT"])
                self.assertEqual(stage.parent, out)
                (stage / "01_title_menu.png").write_bytes(b"new")
                (stage / "other.png").write_bytes(b"ignore")
                proc = mock.Mock(returncode=0)
                proc.communicate.return_value = ("VISUAL_REGRESSION_CAPTURE_OK", "")
                return proc

            def sheet(images, dest):
                self.assertEqual([name for name, _ in images], ["01_title_menu"])
                dest.write_bytes(b"sheet")

            with (
                mock.patch.object(visual_regression, "find_godot", return_value="stub"),
                mock.patch.object(visual_regression, "find_retail_save_dir", return_value=None),
                mock.patch.object(visual_regression.subprocess, "Popen", side_effect=capture),
                mock.patch.object(visual_regression, "build_contact_sheet", side_effect=sheet),
            ):
                self.assertEqual(visual_regression.main(["--out-dir", tmp]), 0)
            self.assertEqual(
                {p.name: p.read_bytes() for p in out.iterdir()},
                {"01_title_menu.png": b"new", "notes.png": b"unrelated", "visual_contact_sheet.png": b"sheet"},
            )


class IosPublicationTests(unittest.TestCase):
    def test_force_export_failure_keeps_previous_release_and_removes_staging(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            target = root / "dist/ios/1.2.3"
            target.mkdir(parents=True)
            old_ipa = target / "LWSMF-1.2.3-ios-arm64.ipa"
            old_ipa.write_bytes(b"previous")
            stub = root / "stub"
            stub.touch()
            args = ios_packager.parse_args([
                "--force", "--version", "1.2.3", "--template", str(stub),
                "--godot", str(stub), "--dotnet", str(stub),
            ])
            staged = []

            def run(cmd, **kwargs):
                if "--expect-file" in cmd:
                    stage = Path(cmd[-1]).parent
                    self.assertEqual(stage.parent, target.parent)
                    self.assertNotEqual(stage, target)
                    self.assertEqual(old_ipa.read_bytes(), b"previous")
                    (stage / old_ipa.name).write_bytes(b"partial")
                    staged.append(stage)
                    raise RuntimeError("export failed")

            with (
                mock.patch.object(ios_packager.platform, "system", return_value="Darwin"),
                mock.patch.object(ios_packager, "temp_solution"),
                mock.patch.object(ios_packager, "patch_export_preset"),
                mock.patch.object(ios_packager, "run_step", side_effect=run),
                mock.patch.object(ios_packager, "_publish_ios_directory") as publish,
                mock.patch("sys.stderr", new=io.StringIO()),
            ):
                self.assertEqual(ios_packager.package_ios(args, root), 1)
            publish.assert_not_called()
            self.assertEqual(len(staged), 1)
            self.assertFalse(staged[0].exists())
            self.assertEqual(old_ipa.read_bytes(), b"previous")
            self.assertEqual(list(target.parent.iterdir()), [target])

    def test_failed_directory_exchange_has_no_deletion_fallback(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            target = Path(tmp) / "release"
            stage = Path(tmp) / "staging"
            target.mkdir()
            stage.mkdir()
            (target / "previous.ipa").write_bytes(b"original")
            with mock.patch.object(ios_packager.ctypes, "CDLL") as library:
                rename = library.return_value.renamex_np
                rename.return_value = -1
                with self.assertRaises(OSError):
                    ios_packager._publish_ios_directory(stage, target, force=True)
                rename.assert_called_once_with(os.fsencode(stage), os.fsencode(target), 2)
            self.assertEqual((target / "previous.ipa").read_bytes(), b"original")


class IosPickerTests(unittest.TestCase):
    def test_linker_flags_preserve_picker_exports_once_per_configuration(self) -> None:
        symbols = ios_packager.REQUIRED_PICKER_SYMBOLS + (
            "lwsmf_ios_present_mod_import_picker",
            "lwsmf_ios_get_last_picker_error",
            "lwsmf_ios_handle_open_url",
        )
        for form, setting in (
            ("array", 'OTHER_LDFLAGS = ("$(inherited)", "-ObjC", "-framework", "UIKit");'),
            ("scalar", 'OTHER_LDFLAGS = "$(inherited) -ObjC -framework UIKit";'),
            ("absent", ""),
        ):
            with self.subTest(form=form), tempfile.TemporaryDirectory() as tmp:
                project = Path(tmp) / "project.pbxproj"
                lib = Path("native/liblwsmf_ios_picker.a")
                project.write_text(
                    "isa = XCBuildConfiguration;\nbuildSettings = {\n"
                    f"\tPRODUCT_NAME = Lwsmf;\n\t{setting}\n}};\n",
                    encoding="utf-8",
                )
                self.assertEqual(ios_packager.patch_pbxproj_ldflags(project, lib), 1)
                patched = project.read_text(encoding="utf-8")
                self.assertEqual(patched.count("OTHER_LDFLAGS"), 1)
                self.assertNotIn("-exported_symbol", patched)
                flags = re.findall(r'"([^"]+)"', patched)
                self.assertEqual(flags.count("$(inherited)"), 1)
                if setting:
                    self.assertEqual(flags.count("-ObjC"), 1)
                pairs = list(zip(flags, flags[1:]))
                self.assertEqual(flags.count("-force_load"), 1)
                self.assertIn(("-force_load", "$(PROJECT_DIR)/native/liblwsmf_ios_picker.a"), pairs)
                self.assertCountEqual(
                    [value for flag, value in pairs if flag == "-framework"],
                    ["UIKit", "Foundation", "UniformTypeIdentifiers", "Network"],
                )
                for sym in symbols:
                    self.assertEqual(flags.count(f"-Wl,-u,_{sym}"), 1, sym)
                ios_packager.patch_pbxproj_ldflags(project, lib)
                self.assertEqual(project.read_text(encoding="utf-8"), patched)

    def test_exported_picker_symbols_accept_nm_dyld_and_plain_names(self) -> None:
        for prefix in ("00000001000042a0 T _", "0x000042A0 _", ""):
            with self.subTest(prefix=prefix):
                exports = "\n".join(prefix + sym for sym in ios_packager.REQUIRED_PICKER_SYMBOLS)
                ios_packager.verify_exported_picker_symbols(exports, Path("Lwsmf"))

    def test_exported_picker_symbols_reject_missing_or_inexact_names(self) -> None:
        symbols = ios_packager.REQUIRED_PICKER_SYMBOLS
        for sym in symbols:
            for invalid in ("", f"__{sym}", f"_foo_{sym}", f"alt_{sym}", f"_{sym}_v2", f"{sym}_v2"):
                with self.subTest(symbol=sym, invalid=invalid):
                    exports = "\n".join(invalid if name == sym else f"_{name}" for name in symbols)
                    with self.assertRaisesRegex(RuntimeError, f"missing exported picker symbol: {sym}"):
                        ios_packager.verify_exported_picker_symbols(exports, "Lwsmf")


class AndroidApkPublicationTests(unittest.TestCase):
    def setUp(self) -> None:
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        (self.root / "godot").mkdir()
        self.apk = self.root / "dist/android/1.2.3/LWSMF-1.2.3-android-arm64.apk"
        self.apk.parent.mkdir(parents=True)
        self.apk.write_bytes(b"original")
        self.sums = self.apk.parent / "SHA256SUMS.txt"
        self.sums.write_bytes(b"original checksums")
        self.preset_commands: list[tuple[list[str], dict[str, str] | None]] = []
        self.release_tpl = self.root / "work/out/templates/android/android_release.apk"
        self.release_tpl.parent.mkdir(parents=True)
        self.release_tpl.write_bytes(b"tpl")
        self.keystore = self.root / "release.jks"
        self.keystore.write_bytes(b"ks")

    def _package(self, *flags: str, failure: str = "", android_source_zip: Path | None = None) -> int:
        captured: list[list[str]] = []
        self.last_run_commands = captured
        from tools.release import android_packager

        self.steps = []
        self.output = io.StringIO()
        self.build_version_checks: list[str] = []
        replace = os.replace

        def step(name):
            self.steps.append(name)
            if name == failure:
                if name in ("replace", "checksum"):
                    raise OSError(f"{name} failed")
                raise RuntimeError(f"{name} failed")

        def run(cmd, **kwargs):
            captured.append(list(cmd))
            self.assertEqual(self.apk.read_bytes(), b"original")
            if Path(cmd[1]).name == "export_preset_template.py":
                env_arg = kwargs.get("env")
                self.preset_commands.append((list(cmd), dict(env_arg) if isinstance(env_arg, dict) else None))
                if android_source_zip is not None:
                    build_version = (self.root / "godot/android/.build_version").read_text(encoding="utf-8")
                    set_args = [arg for arg in cmd if arg.startswith("gradle_build/android_source_template=")]
                    self.assertEqual(len(set_args), 1)
                    zip_text = set_args[0].split("=", 1)[1]
                    md5_hex = hashlib.md5(Path(zip_text).read_bytes(), usedforsecurity=False).hexdigest()
                    self.assertEqual(len(md5_hex), 32)
                    self.assertEqual(build_version, f"{zip_text} [{md5_hex}]\n")
                    self.build_version_checks.append(build_version)
            elif Path(cmd[1]).name == "pack_media.py":
                step("repack")
            elif "--expect-file" in cmd:
                self.candidate = Path(cmd[-1])
                self.assertEqual(self.candidate, Path(cmd[cmd.index("--expect-file") + 1]))
                self.assertEqual(self.candidate.parent, self.apk.parent)
                self.assertNotEqual(self.candidate, self.apk)
                self.assertEqual(self.candidate.suffix, ".apk")
                self.candidate.write_bytes(b"exported")
                Path(f"{self.candidate}.idsig").touch()
                step("export")
            elif "verify-apk" in cmd:
                self.assertEqual(Path(cmd[-1]), self.candidate)
                step("verify signed" if self.candidate.read_bytes() == b"signed" else "verify exported")
            elif Path(cmd[1]).name == "postprocess_android_apk.py":
                self.assertEqual(Path(cmd[2]), self.candidate)
                self.candidate.write_bytes(b"signed")
                step("sign")

        def verify_manifest(path):
            self.assertEqual(path, self.candidate)
            self.assertEqual(path.read_bytes(), b"signed")
            self.assertEqual(self.apk.read_bytes(), b"original")
            step("manifest")

        def publish(src, dst):
            if dst == self.apk and src == self.candidate:
                self.assertEqual(self.apk.read_bytes(), b"original")
                step("replace")
            elif dst == self.sums:
                self.assertEqual(self.apk.read_bytes(), b"signed")
                step("checksum")
            replace(src, dst)

        args = android_packager.parse_args(
            ["--version", "1.2.3", "--allow-placeholder", "--keystore", str(self.keystore), *flags]
        )
        with (
            mock.patch.multiple(
                android_packager,
                resolve_godot_bin=mock.Mock(return_value="godot"),
                resolve_dotnet_bin=mock.Mock(return_value="dotnet"),
                find_gradle_java_home=mock.Mock(return_value=None),
                resolve_android_source_zip=mock.Mock(return_value=android_source_zip),
                resolve_custom_template=mock.Mock(return_value=self.release_tpl),
                temp_solution=mock.MagicMock(),
                build_media_overlay=mock.Mock(),
                _build_android_importer_plugin=mock.Mock(),
                _enable_android_importer_in_project_godot=mock.Mock(),
                _verify_apk_manifest_with_aapt2=verify_manifest,
                run_step=run,
            ),
            mock.patch.object(android_packager.env_check, "find_android_sdk", return_value=None),
            mock.patch.object(os, "replace", side_effect=publish),
            mock.patch.dict(
                os.environ,
                getattr(self, "env_override", None) or {"LWSMF_ANDROID_KS_PASS": "unit-test-ks"},
                clear=False,
            ),
            mock.patch("sys.stdout", self.output),
            mock.patch("sys.stderr", self.output),
        ):
            result = android_packager.package_android(args, self.root)
        self.assertCountEqual(self.apk.parent.iterdir(), [self.apk, self.sums])
        return result

    def test_force_preserves_release_on_failure(self) -> None:
        for failure in ("repack", "export", "verify exported", "sign", "verify signed", "manifest", "replace", "checksum"):
            with self.subTest(failure=failure):
                self.assertEqual(self._package("--force", failure=failure), 1)
                self.assertEqual(self.steps[-1], failure)
                self.assertEqual(self.apk.read_bytes(), b"original")
                self.assertEqual(self.sums.read_bytes(), b"original checksums")

    def test_checksum_failure_restores_apk_without_hard_links(self) -> None:
        with mock.patch.object(os, "link", side_effect=OSError("hard links unavailable")):
            self.assertEqual(self._package("--force", failure="checksum"), 1)
        self.assertEqual(self.steps[-1], "checksum")
        self.assertEqual(self.apk.read_bytes(), b"original")
        self.assertEqual(self.sums.read_bytes(), b"original checksums")

    def test_force_replaces_only_after_verification(self) -> None:
        self.assertEqual(self._package("--force"), 0)
        self.assertEqual(self.steps, [
            "repack", "export", "verify exported", "sign", "verify signed", "manifest", "replace", "checksum",
        ])
        self.assertEqual(self.apk.read_bytes(), b"signed")
        sha = hashlib.sha256(b"signed").hexdigest()
        self.assertEqual(self.sums.read_bytes(), f"{sha}  {self.apk.name}\n".encode())
        self.assertIn(f"ANDROID_PACKAGE_OK apk={self.apk} bytes=6 sha256={sha}", self.output.getvalue())

    def test_packager_rejects_debug_flag_and_exports_release_only(self) -> None:
        from tools.release import android_packager

        with self.assertRaises(SystemExit):
            android_packager.parse_args(["--debug"])

        rc = self._package("--force", "--release")
        self.assertEqual(rc, 0)
        flat = [" ".join(c) for c in self.last_run_commands]
        self.assertFalse(any("--export-debug" in line or "ExportDebug" in line for line in flat))
        self.assertTrue(any("--export-release" in line for line in flat))
        self.assertTrue(any("ExportRelease" in line and "android" in line for line in flat))
        self.assertFalse(any("--debug-keystore" in line for line in flat))

    def test_existing_apk_requires_force_before_repack(self) -> None:
        self.assertEqual(self._package(), 2)
        self.assertIn(f"ERROR: APK already exists (pass --force): {self.apk}", self.output.getvalue())
        self.assertEqual(self.steps, [])
        self.assertEqual(self.apk.read_bytes(), b"original")
        self.assertEqual(self.sums.read_bytes(), b"original checksums")

    def test_dry_run_reports_final_path_and_preserves_apk(self) -> None:
        self.assertEqual(self._package("--force", "--dry-run"), 0)
        self.assertIn(f"ANDROID_PACKAGE_DRY_RUN_OK out={self.apk}", self.output.getvalue())
        self.assertEqual(self.steps, [])
        self.assertEqual(self.apk.read_bytes(), b"original")

    def test_android_export_preset_is_unsigned_and_contains_no_signing_credentials(self) -> None:
        with mock.patch.dict(
            os.environ,
            {
                "LWSMF_KS_PASS": "keystore-password",
                "LWSMF_ANDROID_KS_PASS": "android-keystore-password",
                "LWSMF_KEY_PASS": "key-password",
                "LWSMF_ANDROID_KEY_PASS": "android-key-password",
            },
            clear=False,
        ):
            self.assertEqual(self._package("--force"), 0)
        self.assertEqual(len(self.preset_commands), 1)
        preset_cmd, preset_env = self.preset_commands[0]
        preset_text = " ".join(preset_cmd)
        self.assertIn("package/signed=false", preset_text)
        self.assertNotIn("keystore/debug=", preset_text)
        self.assertNotIn("keystore/release=", preset_text)
        self.assertNotIn("keystore/debug_password", preset_text)
        self.assertNotIn("keystore/release_password", preset_text)
        for value in ("keystore-password", "android-keystore-password", "key-password", "android-key-password"):
            self.assertNotIn(value, preset_text)
        assert preset_env is not None
        for name in ("LWSMF_KS_PASS", "LWSMF_ANDROID_KS_PASS", "LWSMF_KEY_PASS", "LWSMF_ANDROID_KEY_PASS"):
            self.assertNotIn(name, preset_env)

    def test_plugin_build_stages_release_aar_only_and_runs_release_tasks(self) -> None:
        import zipfile
        from tools.release import android_packager

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            src_zip = root / "android_source.zip"
            with zipfile.ZipFile(src_zip, "w") as zf:
                zf.writestr("gradlew", b"#!/bin/sh\n")
                zf.writestr("gradlew.bat", b"@echo off\n")
                zf.writestr("gradle/wrapper/gradle-wrapper.jar", b"jar")
                zf.writestr("gradle/wrapper/gradle-wrapper.properties", b"dist")
                zf.writestr("libs/release/godot-lib.template_release.aar", b"rel-aar")
            java_home = root / "jdk21"
            (java_home / "bin").mkdir(parents=True)
            java_exe = java_home / "bin" / ("java.exe" if os.name == "nt" else "java")
            java_exe.write_bytes(b"java")
            sdk = root / "sdk"
            (sdk / "platform-tools").mkdir(parents=True)

            captured_cmds: list[list[str]] = []

            def fake_run(cmd, **_kwargs):
                captured_cmds.append(list(cmd))
                aar_dir = root / "godot/addons/lwsmf_android_importer/android_plugin/build/outputs/aar"
                aar_dir.mkdir(parents=True, exist_ok=True)
                (aar_dir / "lwsmf_android_importer-release.aar").write_bytes(b"built-release-aar")
                return 0

            with (
                mock.patch.object(android_packager, "resolve_android_source_zip", return_value=src_zip),
                mock.patch.object(android_packager.env_check, "find_android_sdk", return_value=str(sdk)),
                mock.patch.object(android_packager, "find_gradle_java_home", return_value=java_home),
                mock.patch.object(android_packager, "_java_major", return_value=21),
                mock.patch.object(android_packager, "run_step", side_effect=fake_run),
                mock.patch("builtins.print"),
            ):
                android_packager._build_android_importer_plugin(root, root / "bootstrap")

            self.assertEqual(len(captured_cmds), 1)
            gradle_cmd = captured_cmds[0]
            self.assertIn("testReleaseUnitTest", gradle_cmd)
            self.assertIn("assembleRelease", gradle_cmd)
            self.assertNotIn("assembleDebug", gradle_cmd)
            self.assertNotIn("testDebugUnitTest", gradle_cmd)
            self.assertNotIn("test", gradle_cmd)
            self.assertTrue((root / "godot/addons/lwsmf_android_importer/bin/release/lwsmf_android_importer-release.aar").is_file())
            self.assertFalse((root / "godot/addons/lwsmf_android_importer/bin/debug").exists())

    def test_android_release_password_enforced_for_formal_keystore(self) -> None:
        self.env_override = {"LWSMF_KS_PASS": "", "LWSMF_ANDROID_KS_PASS": "", "LWSMF_KS_PASS_FILE": ""}
        self.assertEqual(self._package("--force"), 2)
        self.assertIn("release keystore password is required", self.output.getvalue())

    def test_android_build_version_uses_godot_md5_protocol(self) -> None:
        from tools.release import android_packager

        base_zip = self.root / "work/out/android_source.zip"
        base_zip.parent.mkdir(parents=True, exist_ok=True)
        with zipfile.ZipFile(base_zip, "w") as zf:
            zf.writestr("base-marker.txt", b"base")

        def fake_prepare(_base, _tpl, out_zip, _jdk):
            Path(out_zip).parent.mkdir(parents=True, exist_ok=True)
            with zipfile.ZipFile(out_zip, "w") as zf:
                zf.writestr("gradlew", b"#!/bin/sh\n")
                zf.writestr("build/build.gradle", b"plugins {}\n")

        with mock.patch.object(android_packager, "_prepare_gradle_android_source_zip", side_effect=fake_prepare):
            self.assertEqual(self._package("--force", android_source_zip=base_zip), 0)

        self.assertEqual(len(self.build_version_checks), 1)

class PackagingBoundaryTests(unittest.TestCase):
    def test_move_dir_with_retry_retries_transient_windows_locks(self) -> None:
        from tools.release import common

        src, dst = Path("src_dir"), Path("dst_dir")
        errors = []
        for code in (5, 32, 5):
            err = PermissionError(code, "locked")
            err.winerror = code
            errors.append(err)
        fake_os = mock.Mock(replace=mock.Mock(side_effect=[*errors, None]))
        fake_os.name = "nt"
        with (
            mock.patch.object(common, "os", fake_os),
            mock.patch("time.sleep") as sleep_mock,
        ):
            common.move_dir_with_retry(src, dst, attempts=8, delay=0.25)
        self.assertEqual(fake_os.replace.call_count, 4)
        self.assertEqual(sleep_mock.call_count, 3)

    def test_move_dir_with_retry_exhausts_and_raises(self) -> None:
        from tools.release import common

        err = PermissionError(5, "locked")
        err.winerror = 5
        fake_os = mock.Mock(replace=mock.Mock(side_effect=err))
        fake_os.name = "nt"
        with (
            mock.patch.object(common, "os", fake_os),
            mock.patch("time.sleep") as sleep_mock,
        ):
            with self.assertRaises(PermissionError):
                common.move_dir_with_retry(Path("src"), Path("dst"), attempts=8, delay=0.25)
        self.assertEqual(fake_os.replace.call_count, 8)
        self.assertEqual(sleep_mock.call_count, 7)

    def test_move_dir_with_retry_does_not_retry_other_errors(self) -> None:
        from tools.release import common

        for winerror, host_os in ((13, "nt"), (5, "posix")):
            err = PermissionError(winerror, "denied")
            err.winerror = winerror
            fake_os = mock.Mock(replace=mock.Mock(side_effect=err))
            fake_os.name = host_os
            with (
                self.subTest(winerror=winerror, host_os=host_os),
                mock.patch.object(common, "os", fake_os),
                mock.patch("time.sleep") as sleep_mock,
            ):
                with self.assertRaises(PermissionError):
                    common.move_dir_with_retry(Path("src"), Path("dst"))
            fake_os.replace.assert_called_once()
            sleep_mock.assert_not_called()

    def test_win_packager_rolls_back_backup_dist_when_swap_fails(self) -> None:
        from tools.release import win_packager

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            for rel in ("godot", "game_data", "work/all"):
                (root / rel).mkdir(parents=True)
            (root / "work/all/media.pak").write_bytes(b"pak")
            stub = root / "stub.exe"
            stub.write_bytes(b"exe")
            template = root / "windows.zip"
            template.write_bytes(b"zip")
            args = win_packager.parse_args(["--version", "1.2.3", "--template", str(template), "--media-pak", str(root / "work/all/media.pak")])
            pkg_dir = root / "dist/LWSMF-1.2.3-windows-x64"
            pkg_dir.mkdir(parents=True)
            (pkg_dir / "marker.txt").write_text("previous", encoding="utf-8")

            def run(cmd, **_kwargs):
                if "--expect-file" in cmd:
                    exe_out = Path(cmd[cmd.index("--expect-file") + 1])
                    exe_out.parent.mkdir(parents=True, exist_ok=True)
                    exe_out.write_bytes(b"new-exe")
                    Path(cmd[cmd.index("--log") + 1]).write_text("", encoding="utf-8")

            def flaky_move(src, dst):
                src, dst = Path(src), Path(dst)
                if src.name.startswith(".LWSMF-") and dst == pkg_dir:
                    err = PermissionError(5, "locked")
                    err.winerror = 5
                    raise err
                os.replace(src, dst)

            with (
                mock.patch.object(win_packager, "resolve_godot_bin", return_value=str(stub)),
                mock.patch.object(win_packager, "resolve_dotnet_bin", return_value=str(stub)),
                mock.patch.object(win_packager, "temp_solution"),
                mock.patch.object(win_packager, "patch_export_preset"),
                mock.patch.object(win_packager, "patch_project_godot_icon"),
                mock.patch.object(win_packager, "build_media_overlay"),
                mock.patch.object(win_packager, "resolve_font_path", return_value=None),
                mock.patch.object(win_packager, "pak_contains_font", return_value=True),
                mock.patch.object(win_packager, "check_godot_export_log_fatal"),
                mock.patch.object(win_packager, "run_step", side_effect=run),
                mock.patch.object(win_packager, "move_dir_with_retry", side_effect=flaky_move),
                mock.patch("sys.stderr", new=io.StringIO()),
            ):
                self.assertEqual(win_packager.package_windows(args, root), 1)

            self.assertEqual((pkg_dir / "marker.txt").read_text(encoding="utf-8"), "previous")
            self.assertFalse(list((root / "work/out").glob("dist-backup-*")))
            self.assertFalse(list((root / "dist").glob(".LWSMF-*.staging.*")))

    def test_android_finally_restores_android_dir_and_cleans_mobile_data_temp_dirs(self) -> None:
        from tools.release import android_packager

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "godot").mkdir()
            (root / "godot/export_presets.cfg").write_text("[preset.0]\n", encoding="utf-8")
            preset_content = "[preset.0]\n"
            (root / "godot/android/build").mkdir(parents=True)
            (root / "godot/android/marker.txt").write_text("original-android", encoding="utf-8")
            tpl = root / "work/out/templates/android/android_release.apk"
            tpl.parent.mkdir(parents=True)
            tpl.write_bytes(b"tpl")
            base_src_zip = root / "android_source.zip"
            with zipfile.ZipFile(base_src_zip, "w") as zf:
                zf.writestr("gradlew", b"#!/bin/sh\n")
            keystore = root / "release.jks"
            keystore.write_bytes(b"ks")
            leftover = root / "godot/.mobile_data.stale-test"
            leftover.mkdir()
            (leftover / "f.txt").write_text("stale", encoding="utf-8")

            args = android_packager.parse_args(["--version", "1.2.3", "--force", "--allow-placeholder", "--keystore", str(keystore)])

            def fake_prepare(_base, _tpl, out_zip, _jdk):
                with zipfile.ZipFile(out_zip, "w") as zf:
                    zf.writestr("build/build.gradle", b"plugins {}")

            def run(cmd, **_kwargs):
                if "--expect-file" in cmd:
                    raise RuntimeError("simulated export failure")

            restore_calls: list[tuple[Path, Path]] = []
            real_move = android_packager.move_dir_with_retry

            def tracking_move(src, dst):
                src, dst = Path(src), Path(dst)
                restore_calls.append((src, dst))
                real_move(src, dst)

            with (
                mock.patch.object(android_packager, "resolve_godot_bin", return_value="godot"),
                mock.patch.object(android_packager, "resolve_dotnet_bin", return_value="dotnet"),
                mock.patch.object(android_packager, "resolve_android_source_zip", return_value=base_src_zip),
                mock.patch.object(android_packager, "_prepare_gradle_android_source_zip", side_effect=fake_prepare),
                mock.patch.object(android_packager, "find_gradle_java_home", return_value=None),
                mock.patch.object(android_packager, "_build_android_importer_plugin"),
                mock.patch.object(android_packager, "_enable_android_importer_in_project_godot"),
                mock.patch.object(android_packager, "build_media_overlay"),
                mock.patch.object(android_packager, "temp_solution"),
                mock.patch.object(android_packager, "run_step", side_effect=run),
                mock.patch.object(android_packager, "move_dir_with_retry", side_effect=tracking_move),
                mock.patch.dict(os.environ, {"LWSMF_ANDROID_KS_PASS": "custom-pass"}, clear=False),
                mock.patch("sys.stdout", new=io.StringIO()),
                mock.patch("sys.stderr", new=io.StringIO()),
            ):
                rc = android_packager.package_android(args, root)

            self.assertEqual(rc, 1)
            self.assertEqual((root / "godot/android/marker.txt").read_text(encoding="utf-8"), "original-android")
            self.assertFalse(leftover.exists())
            self.assertEqual((root / "godot/export_presets.cfg").read_text(encoding="utf-8"), preset_content)
            self.assertTrue(any(dst == root / "godot/android" for _, dst in restore_calls))

    def test_ios_full_package_passes_local_icon_to_injector(self) -> None:
        from tools.release import ios_packager

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "godot/assets/boot").mkdir(parents=True)
            (root / "godot/assets/boot/splash_static.png").write_bytes(b"png")
            (root / "godot/platform/ios").mkdir(parents=True)
            (root / "godot/platform/ios/LwsmfIosFilePicker.mm").write_text("// stub", encoding="utf-8")
            publish = root / "work/all/_publish"
            publish.mkdir(parents=True)
            icon_file = publish / "icon_mobile.jpg"
            icon_file.write_bytes(b"jpeg-icon")
            gd = root / "game_data"
            gd.mkdir()
            stub = root / "stub"
            stub.write_bytes(b"stub")
            template = root / "ios.zip"
            template.write_bytes(b"zip")

            args = ios_packager.parse_args([
                "--version", "1.2.3", "--template", str(template), "--godot", str(stub), "--dotnet", str(stub),
                "--game-data", str(gd), "--work-all", str(root / "work/all"), "--allow-placeholder",
            ])
            inj_calls: list[list[str]] = []

            def run(cmd, **_kwargs):
                if "--expect-file" in cmd:
                    staging = Path(cmd[cmd.index("--expect-file") + 1]).parent
                    xcodeproj = staging / "Lwsmf.xcodeproj"
                    xcodeproj.mkdir(parents=True)
                    (xcodeproj / "project.pbxproj").write_text("OTHER_LDFLAGS = (", encoding="utf-8")
                    return
                if cmd[0] == "ditto" and "-c" in cmd:
                    with zipfile.ZipFile(cmd[-1], "w") as zf:
                        zf.writestr("Payload/Lwsmf.app/PrivacyInfo.xcprivacy", b"plist")
                    return
                if cmd and Path(cmd[0]).name == "xcodebuild" and "build" in cmd:
                    derived = Path(cmd[cmd.index("-derivedDataPath") + 1])
                    app_dir = derived / "Build/Products/Release-iphoneos/Lwsmf.app"
                    app_dir.mkdir(parents=True, exist_ok=True)
                    (app_dir / "Lwsmf").write_bytes(b"mach-o")
                    (app_dir / "PrivacyInfo.xcprivacy").write_bytes(b"plist")
                    return
                if cmd and Path(cmd[0]).name == "ditto":
                    return
                if Path(cmd[1]).name == "ios_inject_data.py":
                    inj_calls.append(list(cmd))
                    with zipfile.ZipFile(cmd[cmd.index("--out") + 1], "w") as zf:
                        zf.writestr("Payload/Lwsmf.app/PrivacyInfo.xcprivacy", b"plist")

            def fake_run(cmd, **_kwargs):
                stdout = "Schemes:\n  Lwsmf\n" if "-list" in cmd else ""
                return subprocess.CompletedProcess(cmd, 0, stdout=stdout, stderr="")

            with (
                mock.patch.object(ios_packager.platform, "system", return_value="Darwin"),
                mock.patch.object(ios_packager, "temp_solution"),
                mock.patch.object(ios_packager, "patch_export_preset"),
                mock.patch.object(ios_packager, "patch_info_plists_and_privacy"),
                mock.patch.object(ios_packager, "patch_pbxproj_ldflags", return_value=1),
                mock.patch.object(ios_packager, "register_privacy_in_pbxproj"),
                mock.patch.object(ios_packager, "verify_launch_splash"),
                mock.patch.object(ios_packager, "verify_exported_picker_symbols"),
                mock.patch.object(ios_packager, "verify_app_security"),
                mock.patch.object(ios_packager.ios_inject_data, "validate_custom_engine_ipa", return_value=[]),
                mock.patch.object(ios_packager, "_publish_ios_directory"),
                mock.patch.object(ios_packager.subprocess, "run", side_effect=fake_run),
                mock.patch.object(ios_packager, "run_step", side_effect=run),
                mock.patch.dict(os.environ, {"LWSMF_PUBLISH_DIR": str(publish)}),
                mock.patch("sys.stdout", new=io.StringIO()),
            ):
                self.assertEqual(ios_packager.package_ios(args, root), 0)

        self.assertEqual(len(inj_calls), 1)
        inj_cmd = inj_calls[0]
        self.assertIn("--icon", inj_cmd)
        self.assertEqual(inj_cmd[inj_cmd.index("--icon") + 1], str(icon_file))

    def test_release_audit_fails_closed_on_corrupt_brotli_json(self) -> None:
        class DecoderError(Exception):
            pass

        decoder = mock.Mock(error=DecoderError)
        decoder.decompress.side_effect = DecoderError("decoder failed")
        for provider in ("brotli", "brotlicffi"):
            modules = {"brotli": None, provider: decoder}
            with self.subTest(provider=provider), mock.patch.dict("sys.modules", modules):
                with self.assertRaises(ValueError) as caught:
                    brotli_json.decompress_bytes(b"not-valid-brotli")
                self.assertIsInstance(caught.exception.__cause__, DecoderError)

        with tempfile.TemporaryDirectory() as tmp:
            dist = Path(tmp)
            gd = dist / "game_data"
            gd.mkdir(parents=True)
            (gd / "programs.json.br").write_bytes(b"not-valid-brotli")
            errors, _ = release_audit.audit(dist, strict=False)
            self.assertTrue(
                any("programs.json.br" in e for e in errors),
                f"expected corrupt .json.br failure, got: {errors}",
            )
            self.assertIn("failed to scan brotli JSON for privacy: game_data/programs.json.br", errors)

            pak = dist / "work/all/media.pak"
            pak.parent.mkdir(parents=True)
            pack_media.write_pak([("Picture/hero.png", b"image")], pak)
            errors, stats = release_audit.audit(dist, strict=True)
            self.assertEqual(stats["pak_entries"], 1)
            self.assertIn("failed to scan brotli JSON for privacy: game_data/programs.json.br", errors)
            self.assertIn("failed to check program assets: game_data/programs.json.br", errors)
            self.assertNotIn("program_asset_total", stats)


if __name__ == "__main__":
    unittest.main()

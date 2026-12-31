#!/usr/bin/env python3
"""Unit tests for toolchain_env, release_packager.bat, and release_tui upgrades."""
from __future__ import annotations

import io
import json
import os
import plistlib
import shutil
import subprocess
import sys
import tempfile
import types
import unittest
import zipfile
from contextlib import ExitStack
from pathlib import Path
from unittest import mock

TOOLS_DIR = Path(__file__).resolve().parent
REPO_ROOT = TOOLS_DIR.parent
MOBILE_DIR = TOOLS_DIR / "mobile"
for _p in (str(REPO_ROOT), str(TOOLS_DIR), str(MOBILE_DIR)):
    if _p not in sys.path:
        sys.path.insert(0, _p)

import pack_media  # noqa: E402
import release_tui  # noqa: E402
import toolchain_env  # noqa: E402
import ios_inject_data  # noqa: E402
from converter.export.programs import encode_lwsbin  # noqa: E402


def _write_custom_engine_ipa(path: Path, pck: bytes = b"GDPC") -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    version = release_tui._extract_ipa_version(str(path)) or "0.1.2"
    parts = version.split(".")[:3]
    bundle_version = str(int(parts[0]) * 10000 + int(parts[1]) * 100 + int(parts[2])) if len(parts) == 3 and all(part.isdigit() for part in parts) else "1"
    with zipfile.ZipFile(path, "w") as zf:
        zf.writestr(
            "Payload/Lwsmf.app/Info.plist",
            plistlib.dumps(
                {
                    "CFBundleExecutable": "Lwsmf",
                    "CFBundleShortVersionString": version,
                    "CFBundleVersion": bundle_version,
                },
                fmt=plistlib.FMT_BINARY,
            ),
        )
        zf.writestr("Payload/Lwsmf.app/Lwsmf", b"\xcf\xfa\xed\xfe\x0c\x00\x00\x01engine")
        zf.writestr(
            "Payload/Lwsmf.app/lwsmf_template.txt",
            ios_inject_data.CUSTOM_TEMPLATE_MARKER_CONTENT,
        )
        zf.writestr("Payload/Lwsmf.app/Lwsmf.pck", pck)


class ToolchainEnvTest(unittest.TestCase):
    def test_parse_local_env_and_path_conversion(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "tools").mkdir()
            tpl_dir = root / "Godot/export_templates/4.7.2.stable.mono"
            tpl_dir.mkdir(parents=True)
            (tpl_dir / "version.txt").write_text("4.7.2.stable.mono\n", encoding="utf-8")
            tpl_value = toolchain_env.to_bash_path(tpl_dir) if os.name == "nt" else str(tpl_dir)
            (root / "tools/local.env.sh").write_text(
                '# comment\n'
                'export GODOT="/c/Tools/Godot.exe"\n'
                "DOTNET='/d/sdks/dotnet/dotnet.exe'\n"
                f'export GODOT_TEMPLATES_DIR="{tpl_value}"\n',
                encoding="utf-8",
            )
            parsed = toolchain_env.parse_local_env_sh(root)
            with mock.patch.dict(os.environ, {"GODOT_TEMPLATES_DIR": ""}, clear=False):
                self.assertEqual(toolchain_env.godot_templates_dir(root).resolve(), tpl_dir.resolve())
            if os.name == "nt":
                self.assertEqual(parsed["GODOT"], "C:/Tools/Godot.exe")
                self.assertEqual(parsed["DOTNET"], "D:/sdks/dotnet/dotnet.exe")
                self.assertEqual(toolchain_env.to_bash_path(r"E:\Work\out.pak"), "/e/Work/out.pak")
                self.assertEqual(toolchain_env.to_win_path("/e/Work/out.pak"), "E:/Work/out.pak")
            else:
                self.assertEqual(parsed["GODOT"], "/c/Tools/Godot.exe")

    def test_find_bash_bin_excludes_wsl_system32(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            msys_bash = Path(tmp) / "usr/bin/bash.exe"
            msys_bash.parent.mkdir(parents=True)
            msys_bash.write_bytes(b"stub")
            msys_bash_str = str(msys_bash)

            checked_paths: list[str] = []

            def record_missing(path: str) -> bool:
                checked_paths.append(path)
                return False

            with mock.patch.object(toolchain_env.os, "name", "nt"):
                with (
                    mock.patch.dict(
                        os.environ,
                        {
                            "BASH_BIN": "",
                            "PROGRAMFILES": "",
                            "PROGRAMFILES(X86)": "",
                            "LOCALAPPDATA": "",
                            "USERPROFILE": "",
                            "MSYS2_ROOT": "",
                        },
                        clear=False,
                    ),
                    mock.patch.object(toolchain_env.os.path, "isfile", side_effect=record_missing),
                    mock.patch.object(toolchain_env.shutil, "which", return_value=r"C:\Windows\System32\bash.exe"),
                ):
                    self.assertIsNone(toolchain_env.find_bash_bin())
                # Empty env vars must not produce relative candidate paths in CWD.
                self.assertTrue(all(p.startswith("C:\\") for p in checked_paths), checked_paths)

                with (
                    mock.patch.dict(os.environ, {"BASH_BIN": msys_bash_str}, clear=False),
                    mock.patch.object(toolchain_env.shutil, "which", return_value=r"C:\Windows\System32\bash.exe"),
                ):
                    self.assertEqual(toolchain_env.find_bash_bin(), msys_bash_str)

    def test_per_platform_publish_checks_and_custom_templates(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            pub = root / "work/all/_publish"
            pub.mkdir(parents=True)
            (pub / "icon_mobile.jpg").write_bytes(b"jpg")

            # Empty LWSMF_PUBLISH_DIR falls back to repo_root/work/all/_publish.
            with mock.patch.dict(os.environ, {"LWSMF_PUBLISH_DIR": "   "}, clear=False):
                pub_dir, present_empty, _ = toolchain_env.inspect_publish_dir(root, "android")
                pub_dir_t, present_t, _ = toolchain_env.inspect_publish_for_targets(root, ["ios"])
                self.assertEqual(pub_dir, pub)
                self.assertEqual(pub_dir_t, pub)
                self.assertEqual(present_empty, ["icon_mobile.jpg"])
                self.assertEqual(present_t, ["icon_mobile.jpg"])

            with mock.patch.dict(os.environ, {"LWSMF_PUBLISH_DIR": str(pub)}, clear=False):
                _, present_and, miss_and = toolchain_env.inspect_publish_dir(root, "android")
                _, present_ios, miss_ios = toolchain_env.inspect_publish_dir(root, "ios")
                _, present_win, miss_win = toolchain_env.inspect_publish_dir(root, "windows")
                self.assertEqual(present_and, ["icon_mobile.jpg"])
                self.assertEqual(miss_and, [])
                self.assertEqual(present_ios, ["icon_mobile.jpg"])
                self.assertEqual(miss_ios, [])
                self.assertEqual(present_win, [])
                self.assertEqual(len(miss_win), 5)

            if os.name == "nt":
                msys_pub = toolchain_env.to_bash_path(pub)
                with mock.patch.dict(os.environ, {"LWSMF_PUBLISH_DIR": msys_pub}, clear=False):
                    resolved_pub, present_msys, _ = toolchain_env.inspect_publish_dir(root, "android")
                    self.assertEqual(resolved_pub.resolve(), pub.resolve())
                    self.assertEqual(present_msys, ["icon_mobile.jpg"])

            for rel in (
                "work/out/templates/windows/windows_release_x86_64.exe",
                "work/out/templates/android/android_release.apk",
                "work/out/templates/ios/ios.zip",
            ):
                p = root / rel
                p.parent.mkdir(parents=True, exist_ok=True)
                p.write_bytes(b"tpl")
            found = toolchain_env.find_custom_templates(root)
            self.assertIsNotNone(found["windows"])
            self.assertIsNotNone(found["android"])
            self.assertIsNotNone(found["ios"])


class ReleasePackagerBatTest(unittest.TestCase):
    def test_release_packager_bat_structure_and_crlf(self) -> None:
        bat_path = REPO_ROOT / "tools/release_packager.bat"
        raw = bat_path.read_bytes()
        self.assertIn(b"\r\n", raw)
        text = raw.decode("utf-8")
        for needle in (
            "EnableExtensions DisableDelayedExpansion",
            "chcp 65001",
            "PYTHONUTF8=1",
            "PYTHONIOENCODING=utf-8",
            'pushd "%ROOT%"',
            "sys.version_info >= (3, 10)",
            "PYTHON_BIN",
            "py -3",
            "python3",
            "%ERRORLEVEL%",
            'if not "%RC%"=="0" pause',
        ):
            self.assertIn(needle, text)
        self.assertNotIn("EnableDelayedExpansion", text)
        self.assertIn('"%CAND_PY%" "tools\\release_tui.py" %*', text)
        self.assertIn('if /i "%CAND_EXT%"==".bat" goto :try_python_bin_batch', text)

    @unittest.skipUnless(os.name == "nt", "batch execution test requires Windows cmd.exe")
    def test_release_packager_bat_python_probe_and_exit_code(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            fake_bin = Path(tmp) / "fake_bad_py.bat"
            fake_bin.write_text("@echo off\r\nexit /b 9009\r\n", encoding="utf-8")
            env = os.environ.copy()
            env["PYTHON_BIN"] = str(fake_bin)
            proc = subprocess.run(
                ["cmd", "/c", str(REPO_ROOT / "tools/release_packager.bat"), "--version", "bad/../ver"],
                input="\n",
                cwd=str(REPO_ROOT),
                env=env,
                capture_output=True,
                text=True,
                encoding="utf-8",
                errors="replace",
                check=False,
            )
            self.assertEqual(proc.returncode, 2)


class ReleaseTuiInputAndPlanTest(unittest.TestCase):
    def setUp(self) -> None:
        stack = ExitStack()
        self.addCleanup(stack.close)
        self.root = Path(stack.enter_context(tempfile.TemporaryDirectory()))
        self.template = self.root / "template"
        self.template.write_bytes(b"template")
        self.env = {
            "publish_missing": [], "publish_dir": self.root, "ios_icon_path": self.template,
            "game_data_ok": True, "projects_ok": True, "loose_media_ready": True,
            "media_pak": {"exists": True, "error": ""},
            "godot": "godot", "dotnet_win": "dotnet", "dotnet_android": "dotnet",
            "templates_dir": self.root, "java": "java", "keytool": "keytool", "android_sdk": self.root,
            "custom_templates": {"windows": self.template, "android": self.template},
            "github_repo": "owner/repo", "github_branch": "main", "github_token_sources": ["test"],
        }
        stack.enter_context(mock.patch.object(release_tui, "REPO_ROOT", self.root))
        stack.enter_context(mock.patch.object(release_tui, "CONFIG_PATH", self.root / "config.json"))
        stack.enter_context(mock.patch.dict(os.environ, {"LWSMF_ANDROID_KS_PASS": "", "LWSMF_ANDROID_KEY_PASS": ""}))
        stack.enter_context(mock.patch.object(release_tui, "HAS_RICH", False))
        self.out = stack.enter_context(mock.patch.object(sys, "stdout", io.StringIO()))
        self.default_cfg = release_tui.ReleaseConfig(
            version="0.1.2",
            android_keystore=str(self.template),
            android_ks_user="releasealias",
            android_ks_pass="pw",
        )
        stack.enter_context(mock.patch.object(release_tui, "load_config", return_value=self.default_cfg))
        self.collect = stack.enter_context(mock.patch.object(release_tui, "collect_environment", return_value=self.env))
        for method in ("clear", "render_dashboard", "render_menu"):
            stack.enter_context(mock.patch.object(release_tui.UI, method))
        self.actions = stack.enter_context(mock.patch.multiple(
            release_tui, acquire_custom_templates_via_ci=mock.DEFAULT, acquire_ios_ipa_via_ci=mock.DEFAULT,
            dispatch_ios_ipa_via_ci=mock.DEFAULT, ensure_shared_lossless_media_pak=mock.DEFAULT,
            run_streaming_command=mock.DEFAULT, verify_dist_artifacts=mock.DEFAULT,
            _persist_ios_engine_ipa=mock.DEFAULT, save_config=mock.DEFAULT,
        ))
        for name in ("save_local_github_token", "save_local_rayburst_config"):
            self.actions[name] = stack.enter_context(mock.patch.object(release_tui.github_ios_ci, name))

    def assert_no_actions(self) -> None:
        for action in self.actions.values():
            action.assert_not_called()

    def test_prompts_distinguish_enter_from_eof_and_closed_stdin(self) -> None:
        with mock.patch.object(sys, "stdin", io.StringIO("\n\n\n\n")) as stream:
            self.assertEqual(release_tui.prompt_text("menu", "1"), "1")
            self.assertTrue(release_tui.prompt_yes_no("confirm"))
            self.assertFalse(release_tui.prompt_yes_no("confirm", False))
            self.assertEqual(release_tui.prompt_secret("password"), "")
            for closed in (False, True):
                if closed:
                    stream.close()
                with self.assertRaises(EOFError):
                    release_tui.prompt_text("menu", "1")
                with self.assertRaises(EOFError):
                    release_tui.prompt_yes_no("confirm")
                with self.assertRaises(EOFError):
                    release_tui.prompt_secret("password")
        with (
            mock.patch.object(sys, "stdin", io.StringIO()) as tty,
            mock.patch.object(tty, "isatty", return_value=True),
            mock.patch.object(release_tui.getpass, "getpass", side_effect=["", EOFError]),
        ):
            self.assertEqual(release_tui.prompt_secret("password"), "")
            with self.assertRaises(EOFError):
                release_tui.prompt_secret("password")

    def test_menu_eof_exits_without_selecting_defaults_or_saving(self) -> None:
        for answers in ("", "2\n", "3\n", "4\n", "4\n4\n2\nall\n", "4\n5\n4\n", "4\n6\n"):
            with (
                self.subTest(answers=answers),
                mock.patch.object(sys, "stdin", io.StringIO(answers)),
                mock.patch.object(release_tui, "execute_targets") as build,
            ):
                self.assertEqual(release_tui.main([]), 0)
                build.assert_not_called()
                self.assert_no_actions()

    def test_menu_enter_selects_full_build_but_eof_cancels_confirmation(self) -> None:
        with mock.patch.object(sys, "stdin", io.StringIO("\n")):
            self.assertEqual(release_tui.interactive_loop(self.root), 0)
        self.assertIn("IOS-CI", self.out.getvalue())
        self.assertIn("已取消。", self.out.getvalue())
        self.assertNotIn("按回车键返回主菜单", self.out.getvalue())
        self.assert_no_actions()

    def test_cli_decline_and_eof_skip_media_build_verification_and_smoke(self) -> None:
        for answer in ("n\n", ""):
            with self.subTest(answer=answer), mock.patch.object(sys, "stdin", io.StringIO(answer)):
                rc = release_tui.main(["--build", "windows,android", "--verify", "--smoke-setup"])
                self.assertEqual(rc, 130)
                self.assertIn(str(release_tui.shared_lossless_media_pak_path(self.root)), self.out.getvalue())
                self.assertIn("已取消。", self.out.getvalue())
                self.assert_no_actions()

    def test_password_eof_cancels_before_cli_downloads_or_build(self) -> None:
        for answers in ("", "first\n"):
            with self.subTest(answers=answers), mock.patch.object(sys, "stdin", io.StringIO(answers)):
                rc = release_tui.main([
                    "--build", "android,ios", "--trigger-templates", "--ios-ci-fetch", "--verify",
                    "--android-keystore", str(self.template),
                ])
                self.assertEqual(rc, 130)
                self.assertIn("已取消。", self.out.getvalue())
                self.assert_no_actions()

    def test_check_and_rebuild_flags_cannot_bypass_build_confirmation(self) -> None:
        for flags in (["--check", "--trigger-templates"], ["--rebuild-media"]):
            for answers in ("", "n\n"):
                with (
                    self.subTest(flags=flags, answers=answers),
                    mock.patch.object(sys, "stdin", io.StringIO(answers)),
                    mock.patch.object(release_tui.github_ios_ci, "detect_git_repo_and_branch", return_value=("org/repo", "main")),
                ):
                    self.assertEqual(release_tui.main(["--build", "windows", *flags]), 130)
                    self.assert_no_actions()

    def test_cancelled_ios_build_does_not_fetch_dispatch_or_persist_inputs(self) -> None:
        ipa = self.root / "local.ipa"
        _write_custom_engine_ipa(ipa)
        self.env["ios_engine_ipas"] = [ipa]
        for answers in ("1\nn\n", "2\nmain\n", "3\n\nn\n", "0\n"):
            with self.subTest(answers=answers), mock.patch.object(sys, "stdin", io.StringIO(answers)):
                cfg = release_tui.ReleaseConfig()
                rc = release_tui.execute_targets(["ios"], cfg, self.root, release_tui.UI(), prompt_ios_source=True)
                self.assertEqual(rc, 130)
                self.assertEqual(cfg.ios_engine_ipa, "")
                self.assert_no_actions()
        self.env["github_token_sources"] = []
        with mock.patch.object(sys, "stdin", io.StringIO("\npending\nn\n")):
            self.assertEqual(release_tui.interactive_loop(self.root), 0)
        self.assertNotIn("pending", self.out.getvalue())
        self.assert_no_actions()

    def test_confirmed_ci_downloads_are_rechecked_and_used_for_build(self) -> None:
        ipa = self.root / "download.ipa"
        _write_custom_engine_ipa(ipa)
        self.collect.side_effect = [dict(self.env, custom_templates={}), self.env]
        self.actions["acquire_custom_templates_via_ci"].return_value = {"windows": self.template}
        self.actions["acquire_ios_ipa_via_ci"].return_value = ipa
        self.actions["ensure_shared_lossless_media_pak"].return_value = self.root / "media.pak"
        run = self.actions["run_streaming_command"]
        run.return_value = (0, 0.1)
        with mock.patch.object(sys, "stdin", io.StringIO("y\n")):
            rc = release_tui.main([
                "--build", "windows,ios", "--fetch-templates", "--template-platform", "windows",
                "--ios-ci-trigger", "--ios-ci-ref", "test-ref",
            ])
        self.assertEqual(rc, 0)
        self.assertEqual(self.actions["acquire_custom_templates_via_ci"].call_args.kwargs["mode"], "fetch")
        self.assertEqual(self.actions["acquire_ios_ipa_via_ci"].call_args.kwargs, {"mode": "trigger", "ref": "test-ref"})
        self.actions["_persist_ios_engine_ipa"].assert_called_once_with(str(ipa))
        self.assertIn(str(self.template), run.call_args_list[0].args[0])
        self.assertIn(str(ipa), run.call_args_list[1].args[0])

    def test_confirmed_build_uses_actual_shared_media_path_and_verifies(self) -> None:
        actual = self.root / "actual.pak"
        media = self.actions["ensure_shared_lossless_media_pak"]
        media.return_value = actual
        run = self.actions["run_streaming_command"]
        run.return_value = (0, 0.1)
        verify = self.actions["verify_dist_artifacts"]
        verify.return_value = 0
        for flags in ([], ["--yes"]):
            with self.subTest(flags=flags), mock.patch.object(sys, "stdin", io.StringIO("" if flags else "\n")):
                self.assertEqual(release_tui.main(["--build", "windows,android", "--smoke-setup", *flags]), 0)
                media.assert_called_once()
                self.assertEqual(run.call_count, 2)
                for call in run.call_args_list:
                    cmd = call.args[0]
                    self.assertEqual(cmd[cmd.index("--media-pak") + 1], str(actual))
                verify.assert_called_once()
                self.assertTrue(verify.call_args.kwargs["smoke_setup"])
                for action in (media, run, verify):
                    action.reset_mock()

    def test_plan_reports_all_requested_steps_without_running_them(self) -> None:
        self.env["custom_templates"] = {}
        for mode in ("fetch", "trigger"):
            with self.subTest(mode=mode), mock.patch.object(release_tui, "execute_targets") as build:
                self.out.seek(0)
                self.out.truncate()
                rc = release_tui.main([
                    "--plan", "--build", "windows,android,ios", "--check", "--yes", "--rebuild-media",
                    f"--{mode}-templates", "--template-platform", "windows", f"--ios-ci-{mode}",
                    "--ios-ci-ref", "test-ref", "--rayburst-secret", "private-value", "--verify", "--smoke-setup",
                ])
                self.assertEqual(rc, 0)
                output = self.out.getvalue()
                for part in (
                    f"PLAN TEMPLATES: --{mode}-templates --template-platform windows", "PLAN REBUILD_MEDIA:",
                    "pack_media.py", f"PLAN IOS_CI: --ios-ci-{mode}", "--ios-ci-ref test-ref",
                    "PLAN SHARED_MEDIA:", "PLAN windows:", "PLAN android:", "ANDROID_TRACK:", "PLAN ios:",
                    "WARN:", "BLOCKER:", "PLAN VERIFY:", "--smoke-setup",
                ):
                    self.assertIn(part, output)
                self.assertNotIn("private-value", output)
                self.assertTrue(self.collect.call_args.kwargs["for_plan"])
                build.assert_not_called()
                self.assert_no_actions()

    def test_plan_validates_targets_versions_config_and_exclusive_flags(self) -> None:
        for invalid in (
            ["--build", "unknown"], ["--build", ","], ["--version", "bad/ver"],
            ["--media-pak", str(self.root / "missing.pak")], ["--fetch-templates", "--trigger-templates"],
            ["--ios-ci-fetch", "--ios-ci-trigger"],
        ):
            with self.subTest(invalid=invalid), mock.patch.object(sys, "stderr", io.StringIO()) as errors:
                self.assertEqual(release_tui.main(["--plan", "--rebuild-media", *invalid]), 2)
                self.assertIn("ERROR:", errors.getvalue())
                self.collect.assert_not_called()
                self.assert_no_actions()

class ReleaseTuiUpgradeTest(unittest.TestCase):
    def test_dashboard_and_android_preflight_agree_when_keytool_missing(self) -> None:
        template = Path("template.apk")
        env_info: dict = {
            "git": {"branch": "master", "commit": "abc1234", "dirty": 0},
            "godot": "godot", "dotnet_win": "dotnet", "dotnet_android": "dotnet",
            "android_sdk": "sdk", "java": "java", "keytool": None,
            "iscc": "iscc", "chinese_isl": "zh.isl", "debug_keystore": True,
            "custom_templates": {"windows": template, "android": template, "ios": template},
            "media_pak": {"exists": True, "bytes": 1024, "error": ""},
            "publish_missing": [], "publish_dir": ".", "publish_present": [],
            "ios_icon_path": None, "custom_android_source": template,
            "game_data_ok": True, "android_game_data_ok": True, "projects_ok": True,
            "templates_dir": ".", "github_repo": "o/r", "github_branch": "master",
            "github_token_sources": ["env"], "version": "0.1.2",
        }
        rows: list[tuple[str, str, str]] = []
        table = mock.MagicMock()
        table.add_row.side_effect = lambda label, status, detail: rows.append((label, str(status), str(detail)))
        with (
            mock.patch.object(release_tui, "HAS_RICH", True),
            mock.patch.object(release_tui, "Console", return_value=mock.MagicMock()),
            mock.patch.object(release_tui, "box", types.SimpleNamespace(ROUNDED=None, SIMPLE_HEAVY=None)),
            mock.patch.object(release_tui, "Table", return_value=table),
            mock.patch.object(release_tui, "Panel", return_value="panel"),
        ):
            ui = release_tui.UI()
            ui.render_dashboard(release_tui.ReleaseConfig(), env_info)
        env_row = next(r for r in rows if r[0] == "本机环境")
        self.assertIn("MISSING", env_row[1])
        self.assertIn("JDK", env_row[2])

        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            pak = t / "media.pak"
            ks = t / "release.keystore"
            ks.write_bytes(b"ks")
            pak.write_bytes(b"pak")
            env_info["custom_templates"]["android"] = t / "android_release.apk"
            env_info["custom_templates"]["android"].write_bytes(b"tpl")
            cfg = release_tui.ReleaseConfig(android_keystore=str(ks), android_ks_pass="pw", media_pak=str(pak))
            env_info["media_pak"] = {"exists": True, "bytes": 3, "error": ""}
            blockers = release_tui.validate_target_readiness("android", cfg, env_info)
        self.assertTrue(any("未检测到 JDK (java/keytool)" in b for b in blockers))

    def test_version_validation_mutex_and_atomic_save(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            self.assertTrue(release_tui.is_valid_version("0.1.0"))
            self.assertTrue(release_tui.is_valid_version("0.2.1-rc1"))
            self.assertFalse(release_tui.is_valid_version("../evil"))
            self.assertFalse(release_tui.is_valid_version("0.1.0;rm -rf"))

            bad_cfg = release_tui.ReleaseConfig(version="bad/ver", win_template="foo.exe")
            errs = release_tui.validate_config(bad_cfg)
            self.assertTrue(any("无效版本号" in e for e in errs))
            self.assertTrue(any("--win-template" in e for e in errs))

            cfg_path = t / "cfg/release_tui_config.json"
            release_tui.save_config(release_tui.ReleaseConfig(version="1.2.3", android_ks_pass="secret"), cfg_path)
            self.assertEqual([p.name for p in cfg_path.parent.iterdir()], ["release_tui_config.json"])
            self.assertNotIn("secret", cfg_path.read_text(encoding="utf-8"))

            self.assertEqual(release_tui.main(["--fetch-templates", "--trigger-templates"]), 2)
            self.assertEqual(release_tui.main(["--version", "bad/../1"]), 2)

    def test_discover_ios_engine_ipas_sorts_version_then_mtime(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            old_match = root / "work/out/ios_ci/old/LWSMF-0.2.0-ios-arm64.ipa"
            new_match = root / "work/out/ios_ci/new/LWSMF-0.2.0-ios-arm64.ipa"
            newer_other = root / "dist/ios/0.3.0/LWSMF-0.3.0-ios-arm64.ipa"
            ignored_full = root / "dist/ios/0.2.0/LWSMF-0.2.0-ios-arm64-full.ipa"
            for p in (old_match, new_match, newer_other, ignored_full):
                p.parent.mkdir(parents=True, exist_ok=True)
                p.write_bytes(b"ipa")

            os.utime(old_match, (1000, 1000))
            os.utime(new_match, (2000, 2000))
            os.utime(newer_other, (3000, 3000))

            found = release_tui.discover_ios_engine_ipas(root, version="0.2.0")
            self.assertEqual(found, [new_match, old_match, newer_other])

    def test_shared_lossless_media_pak_cache_and_multi_target_plan(self) -> None:
        from PIL import Image

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "work/all/SystemFile").mkdir(parents=True)
            img_buf = io.BytesIO()
            Image.new("RGBA", (32, 32), (10, 20, 30, 255)).save(img_buf, format="PNG")
            pack_media.write_pak([("Picture/cg.png", img_buf.getvalue()), ("Lolita.ttf", b"TTF")], root / "work/all/media.pak")
            (root / "work/all/SystemFile/ui.png").write_bytes(img_buf.getvalue())

            ui = release_tui.UI()
            with mock.patch.object(ui, "print"):
                pak1 = release_tui.ensure_shared_lossless_media_pak(root, ui)
                self.assertIsNotNone(pak1)
                assert pak1 is not None
                self.assertTrue(pak1.is_file())

                with mock.patch.object(release_tui, "run_streaming_command") as run_mock:
                    pak2 = release_tui.ensure_shared_lossless_media_pak(root, ui)
                self.assertEqual(pak2, pak1)
                run_mock.assert_not_called()

                (root / "work/all/SystemFile/ui2.png").write_bytes(img_buf.getvalue())
                with mock.patch.object(release_tui, "run_streaming_command", wraps=release_tui.run_streaming_command) as run_mock2:
                    pak3 = release_tui.ensure_shared_lossless_media_pak(root, ui)
                self.assertEqual(pak3, pak1)
                self.assertEqual(run_mock2.call_count, 1)

                # Changing tools/pack_media.py invalidates the shared lossless fingerprint.
                (root / "tools").mkdir(exist_ok=True)
                packer = root / "tools/pack_media.py"
                packer.write_text("# v1\n", encoding="utf-8")
                fp1 = release_tui.compute_lossless_media_fingerprint(root)
                packer.write_text("# v2\n", encoding="utf-8")
                fp2 = release_tui.compute_lossless_media_fingerprint(root)
                self.assertNotEqual(fp1, fp2)

    def test_execute_targets_ios_publish_prompt_keep_going_and_sha256sums(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "work/all").mkdir(parents=True)
            ipa = root / "LWSMF-0.2.0-ios-arm64.ipa"
            _write_custom_engine_ipa(ipa)
            out_ipa = root / "dist/ios/0.2.0/LWSMF-0.2.0-ios-arm64-full.ipa"
            out_ipa.parent.mkdir(parents=True)
            out_ipa.write_bytes(b"full-ipa")
            win_tpl = root / "windows_release_x86_64.exe"
            and_tpl = root / "android_release.apk"
            win_tpl.write_bytes(b"MZ")
            and_tpl.write_bytes(b"PK")

            fake_env = {
                "bash": "bash",
                "godot": "/fake/godot",
                "templates_dir": root,
                "dotnet_win": "/fake/dotnet8",
                "dotnet_win_vers": ["8.0.1"],
                "dotnet_android": "/fake/dotnet9",
                "dotnet_android_vers": ["9.0.1"],
                "java": "/fake/java",
                "keytool": "/fake/keytool",
                "android_sdk": "/fake/sdk",
                "debug_keystore": True,
                "iscc": None,
                "chinese_isl": None,
                "custom_templates": {"windows": win_tpl, "android": and_tpl, "ios": None},
                "publish_dir": root / "_publish",
                "publish_present": [],
                "publish_missing": list(release_tui.PUBLISH_FILES),
                "ios_icon_path": None,
                "media_pak": {"exists": True, "bytes": 100, "entries": 1, "has_mapchip": False, "error": ""},
                "game_data_ok": True,
                "projects_ok": True,
                "font_path": None,
                "hd_ready": False,
                "loose_media_ready": True,
                "pillow_ok": True,
                "ios_engine_ipas": [ipa],
                "github_repo": "org/repo",
                "github_branch": "master",
                "github_token_sources": [],
            }
            cfg = release_tui.ReleaseConfig(version="0.2.0", ios_engine_ipa=str(ipa))
            ui = release_tui.UI()

            # Single-target iOS missing icon_mobile.jpg triggers placeholder prompt and continues when confirmed.
            with (
                mock.patch.object(release_tui, "collect_environment", return_value=fake_env),
                mock.patch.object(release_tui, "prompt_yes_no", side_effect=[True, True]) as prompt_mock,
                mock.patch.object(release_tui, "run_streaming_command", return_value=(0, 0.1)) as run_mock,
                mock.patch.object(ui, "print"),
            ):
                rc = release_tui.execute_targets(["ios"], cfg, root, ui, auto_yes=False)
            self.assertEqual(rc, 0)
            self.assertEqual(prompt_mock.call_count, 2)
            self.assertEqual(run_mock.call_count, 1)
            sums = (out_ipa.parent / "SHA256SUMS.txt").read_text(encoding="utf-8")
            self.assertIn("LWSMF-0.2.0-ios-arm64-full.ipa", sums)

            # keep_going=True runs second target even when first fails.
            prebuilt_pak = root / "prebuilt.pak"
            prebuilt_pak.write_bytes(b"pak")
            ks_file = root / "release.keystore"
            ks_file.write_bytes(b"ks")
            cfg_kg = release_tui.ReleaseConfig(
                version="0.2.0",
                media_pak=str(prebuilt_pak),
                ios_engine_ipa=str(ipa),
                android_keystore=str(ks_file),
                android_ks_pass="pw",
            )
            fake_env_ok = dict(fake_env)
            fake_env_ok["publish_missing"] = []
            fake_env_ok["ios_icon_path"] = ipa
            with (
                mock.patch.object(release_tui, "collect_environment", return_value=fake_env_ok),
                mock.patch.object(release_tui, "run_streaming_command", side_effect=[(1, 0.1), (0, 0.1)]) as run_mock2,
                mock.patch.object(ui, "print"),
            ):
                rc_kg = release_tui.execute_targets(["windows", "android"], cfg_kg, root, ui, auto_yes=True, keep_going=True)
            self.assertEqual(rc_kg, 1)
            self.assertEqual(run_mock2.call_count, 2)

    def test_run_streaming_command_tee_diagnostics_and_ctrl_c(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            ui = release_tui.UI()
            script = (
                "import sys; "
                "print('hello secret_pw_123'); "
                "print('=== msbuild_log diagnostics (x) ==='); "
                "print('error CS0001: boom'); "
                "print('=== end msbuild_log diagnostics ==='); "
                "print('RUN_GODOT_HEADLESS_FAIL cmd=x rc=1 reason=fail'); "
                "sys.exit(1)"
            )
            printed: list[str] = []
            with mock.patch.object(ui, "print", side_effect=lambda *a, **kw: printed.append(" ".join(str(x) for x in a))):
                rc, _ = release_tui.run_streaming_command(
                    [sys.executable, "-c", script],
                    {"LWSMF_ANDROID_KS_PASS": "secret_pw_123"},
                    root,
                    "diag_step",
                    ui,
                )
            self.assertEqual(rc, 1)
            logs = list((root / "work/out/release_tui_logs").glob("*_diag_step.log"))
            self.assertEqual(len(logs), 1)
            log_text = logs[0].read_text(encoding="utf-8")
            self.assertNotIn("secret_pw_123", log_text)
            self.assertIn("hello ***", log_text)
            joined_ui = "\n".join(printed)
            self.assertIn("error CS0001: boom", joined_ui)
            self.assertIn("RUN_GODOT_HEADLESS_FAIL", joined_ui)

            # KeyboardInterrupt waits up to 5s then kills process tree cleanly.
            fake_proc = mock.Mock()
            fake_proc.pid = 99999
            fake_proc.stdout = io.StringIO("line1\n")
            fake_proc.poll.return_value = None
            fake_proc.wait.side_effect = subprocess.TimeoutExpired(cmd="x", timeout=5.0)
            with (
                mock.patch.object(release_tui.subprocess, "Popen", return_value=fake_proc),
                mock.patch.object(release_tui, "_kill_process_tree") as kill_mock,
                mock.patch.object(release_tui.queue.Queue, "get", side_effect=KeyboardInterrupt),
                mock.patch.object(ui, "print"),
            ):
                rc_int, _ = release_tui.run_streaming_command([sys.executable, "-V"], {}, root, "int_step", ui)
            self.assertEqual(rc_int, 130)
            kill_mock.assert_called_once_with(fake_proc)

    def test_verify_dist_artifacts_summary_and_hash_checks(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            dist = root / "dist"
            win_zip = dist / "LWSMF-0.1.0-windows-x64.zip"
            win_zip.parent.mkdir(parents=True)
            with zipfile.ZipFile(win_zip, "w") as zf:
                zf.writestr("LWSMF-0.1.0-windows-x64/game/Lwsmf.exe", "MZ")
                zf.writestr("LWSMF-0.1.0-windows-x64/work/all/media.pak", "WOLFMPK1")
            sha_win = release_tui.sha256_file(win_zip)
            win_zip.with_name(win_zip.name + ".sha256").write_text(
                f"{sha_win}  {win_zip.name}\n", encoding="utf-8"
            )

            ios_dir = dist / "ios/0.1.0"
            ios_dir.mkdir(parents=True)
            ios_ipa = ios_dir / "LWSMF-0.1.0-ios-arm64-full.ipa"
            plist = {
                "CFBundleExecutable": "Lwsmf",
                "CFBundleShortVersionString": "0.1.0",
                "CFBundleVersion": "100",
                "CFBundleIcons": {"CFBundlePrimaryIcon": {"CFBundleIconFiles": ["AppIcon60x60"]}},
                "CFBundleIcons~ipad": {"CFBundlePrimaryIcon": {"CFBundleIconFiles": ["AppIcon76x76"]}},
            }
            with zipfile.ZipFile(ios_ipa, "w") as zf:
                zf.writestr("Payload/Lwsmf.app/Lwsmf", b"\xcf\xfa\xed\xfe\x0c\x00\x00\x01engine")
                zf.writestr("Payload/Lwsmf.app/work/all/media.pak", b"WOLFMPK1")
                zf.writestr(
                    "Payload/Lwsmf.app/lwsmf_template.txt",
                    ios_inject_data.CUSTOM_TEMPLATE_MARKER_CONTENT,
                )
                zf.writestr("Payload/Lwsmf.app/Lwsmf.pck", b"GDPC\x02\x00\x00\x00")
                zf.writestr("Payload/Lwsmf.app/Info.plist", plistlib.dumps(plist, fmt=plistlib.FMT_BINARY))
                for fname in (
                    "AppIcon60x60@2x.png",
                    "AppIcon60x60@3x.png",
                    "AppIcon76x76@2x~ipad.png",
                    "AppIcon1024x1024.png",
                ):
                    from PIL import Image

                    buf = io.BytesIO()
                    dim = 1024 if "1024" in fname else (180 if "3x" in fname else (152 if "ipad" in fname else 120))
                    Image.new("RGB", (dim, dim), (10, 20, 30)).save(buf, format="PNG")
                    zf.writestr(f"Payload/Lwsmf.app/{fname}", buf.getvalue())
            release_tui.write_sha256sums(ios_dir, "*.ipa")

            cfg = release_tui.ReleaseConfig(version="0.1.0")
            ui = release_tui.UI()
            with mock.patch.object(ui, "print"):
                rc = release_tui.verify_dist_artifacts(root, cfg, ui)
            self.assertEqual(rc, 0)
            summary = dist / "RELEASE_SUMMARY_0.1.0.txt"
            self.assertTrue(summary.is_file())
            self.assertIn("OVERALL=PASS", summary.read_text(encoding="utf-8"))

            # Tampered hash manifest fails verification.
            win_zip.with_name(win_zip.name + ".sha256").write_text(f"{'0' * 64}  {win_zip.name}\n", encoding="utf-8")
            with mock.patch.object(ui, "print"):
                rc_bad = release_tui.verify_dist_artifacts(root, cfg, ui)
            self.assertEqual(rc_bad, 1)

    def test_ci_forwarding_and_integrity_repair_helpers(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            ui = release_tui.UI()
            cfg = release_tui.ReleaseConfig(version="0.5.0")

            seen_cmds: list[list[str]] = []
            seen_kwargs: list[dict[str, object]] = []
            seen_streams: list[io.StringIO] = []

            class FakePopen:
                def __init__(self, cmd: list[str], **kw: object) -> None:
                    seen_cmds.append(cmd)
                    seen_kwargs.append(dict(kw))
                    ipa = root / "work/out/ios_ci/0.5.0/LWSMF-0.5.0-ios-arm64.ipa"
                    ipa.parent.mkdir(parents=True, exist_ok=True)
                    ipa.write_bytes(b"ipa")
                    self.stdout = io.StringIO(f"IOS_CI_IPA_OK path={ipa} run_id=123\n")
                    seen_streams.append(self.stdout)

                def poll(self) -> int:
                    return 0

                def wait(self, timeout: float | None = None) -> int:
                    return 0

            with (
                mock.patch.object(release_tui.subprocess, "Popen", side_effect=FakePopen),
                mock.patch.object(ui, "print"),
            ):
                got = release_tui.acquire_ios_ipa_via_ci(root, cfg, ui, mode="trigger")
            self.assertIsNotNone(got)
            self.assertNotIn("--official-template", seen_cmds[0])
            self.assertTrue(seen_streams[0].closed)
            if os.name != "nt":
                self.assertTrue(seen_kwargs[0].get("start_new_session"))

            # Verify POSIX start_new_session=True and PermissionError fallback in _kill_process_tree.
            fake_proc = mock.Mock()
            fake_proc.pid = 4242
            fake_proc.poll.return_value = None
            fake_proc.wait.return_value = 0
            with (
                mock.patch.object(release_tui.release_common.os, "name", "posix"),
                mock.patch.object(release_tui.release_common.os, "killpg", create=True, side_effect=PermissionError("denied")),
                mock.patch.object(release_tui.release_common.signal, "SIGKILL", create=True, new=9),
            ):
                release_tui._kill_process_tree(fake_proc)
            fake_proc.kill.assert_called_once()

            # Integrity repair supports pwsh and retries with -GrantCurrentUser.
            if os.name == "nt":
                with (
                    mock.patch.object(release_tui, "find_powershell_bin", return_value="pwsh.exe"),
                    mock.patch.object(release_tui, "run_streaming_command", side_effect=[(1, 0.1), (0, 0.1)]) as run_ps,
                    mock.patch.object(ui, "print"),
                ):
                    rc_rep = release_tui.run_integrity_repair(root, ui, target_dir=root / "dist", interactive=False)
                self.assertEqual(rc_rep, 0)
                self.assertEqual(run_ps.call_count, 2)
                self.assertIn("-GrantCurrentUser", run_ps.call_args_list[1].args[0])

    def test_validate_config_msys_nonblocking_check_and_ios_ci_fetch_persistence(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            cfg_path = root / "release_tui_config.json"

            # validate_config normalizes MSYS drive paths through msys_to_native_path.
            existing_pak = root / "prebuilt.pak"
            existing_pak.write_bytes(b"WOLFMPK1")
            msys_pak = toolchain_env.to_bash_path(existing_pak) if os.name == "nt" else str(existing_pak)
            self.assertEqual(
                release_tui.validate_config(release_tui.ReleaseConfig(version="0.2.0", media_pak=msys_pak)),
                [],
            )

            # Saved config with stale path warns on --check (non-blocking) but hard-blocks --plan/--build.
            stale_cfg = release_tui.ReleaseConfig(
                version="0.2.0",
                win_template=str(root / "deleted_template.exe"),
            )
            release_tui.save_config(stale_cfg, cfg_path)
            stderr_buf = io.StringIO()
            with (
                mock.patch.object(release_tui, "CONFIG_PATH", cfg_path),
                mock.patch.object(release_tui, "collect_environment", return_value={"git": {"branch": "m", "commit": "1", "dirty": 0}}),
                mock.patch.object(release_tui.UI, "render_dashboard") as render_mock,
                mock.patch.object(sys, "stderr", stderr_buf),
            ):
                rc_check = release_tui.main(["--check"])
            self.assertEqual(rc_check, 0)
            self.assertIn("WARN:", stderr_buf.getvalue())
            render_mock.assert_called_once()

            stderr_plan = io.StringIO()
            with (
                mock.patch.object(release_tui, "CONFIG_PATH", cfg_path),
                mock.patch.object(sys, "stderr", stderr_plan),
            ):
                rc_plan = release_tui.main(["--plan"])
            self.assertEqual(rc_plan, 2)
            self.assertIn("ERROR:", stderr_plan.getvalue())

            # --ios-ci-fetch persists only ios_engine_ipa without writing transient CLI overrides.
            base_cfg = release_tui.ReleaseConfig(
                version="0.2.0",
                win_installer=True,
            )
            release_tui.save_config(base_cfg, cfg_path)
            fetched_ipa = root / "fetched.ipa"
            fetched_ipa.write_bytes(b"ipa")
            with (
                mock.patch.object(release_tui, "CONFIG_PATH", cfg_path),
                mock.patch.object(release_tui, "acquire_ios_ipa_via_ci", return_value=fetched_ipa),
            ):
                rc_fetch = release_tui.main(
                    ["--ios-ci-fetch", "--version", "9.9.9", "--no-installer"]
                )
            self.assertEqual(rc_fetch, 0)
            reloaded = release_tui.load_config(cfg_path)
            self.assertEqual(reloaded.ios_engine_ipa, str(fetched_ipa))
            self.assertEqual(reloaded.version, "0.2.0")
            self.assertTrue(reloaded.win_installer)

    def test_android_readiness_accepts_only_valid_binary_without_program_json(self) -> None:
        with tempfile.TemporaryDirectory() as tmp, mock.patch.object(
            release_tui, "find_dotnet_by_major", return_value=("dotnet", ["9.0.0"])
        ):
            root = Path(tmp)
            gd = root / "game_data"
            gd.mkdir()
            (gd / "manifest.json").write_bytes(b"{}")
            (gd / "database.json").write_bytes(b"{}")
            (gd / "map_tiles.json").write_bytes(b"{}")
            data = encode_lwsbin({
                "common_events": [{"id": 9, "title": "Start", "slots": [{"op": 0}]}],
                "maps": [{"id": 1, "file": "Map001.mps", "name": "Map", "width": 10, "height": 12}],
            })
            ks_file = root / "release.keystore"
            ks_file.write_bytes(b"ks")
            cfg = release_tui.ReleaseConfig(version="0.1.0", android_keystore=str(ks_file), android_ks_pass="pw")
            for payload, ready in ((data, True), (data[:10], False), (data[:-1], False), (b"X" + data[1:], False)):
                with self.subTest(length=len(payload)):
                    (gd / "programs.lwsbin").write_bytes(payload)
                    env = release_tui.collect_environment(root, for_plan=True)
                    env.update(projects_ok=True, media_pak={"exists": True, "error": ""}, godot="godot",
                               templates_dir=root, java="java", keytool="keytool", android_sdk=root,
                               publish_missing=[], publish_dir=root, custom_templates={"windows": None, "android": ks_file, "ios": None})
                    self.assertFalse(env["game_data_ok"])
                    blockers = release_tui.validate_target_readiness("android", cfg, env)
                    if ready:
                        self.assertEqual(blockers, [])
                    else:
                        self.assertTrue(any("programs.lwsbin" in item for item in blockers), blockers)

    def test_android_release_icon_policy_and_apk_png_support(self) -> None:
        from PIL import Image

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            and_tpl = root / "android_release.apk"
            and_tpl.write_bytes(b"stub")
            fake_env = {
                "bash": "bash",
                "godot": "/fake/godot",
                "templates_dir": root,
                "dotnet_win": "/fake/dotnet8",
                "dotnet_win_vers": ["8.0.428"],
                "dotnet_android": "/fake/dotnet9",
                "dotnet_android_vers": ["9.0.321"],
                "java": "/fake/java",
                "keytool": "/fake/keytool",
                "android_sdk": "/fake/sdk",
                "debug_keystore": True,
                "iscc": None,
                "chinese_isl": None,
                "custom_templates": {"windows": None, "android": and_tpl, "ios": None},
                "publish_dir": root / "_publish",
                "publish_present": [],
                "publish_missing": list(release_tui.PUBLISH_FILES),
                "ios_icon_path": None,
                "media_pak": {"exists": True, "bytes": 100, "entries": 1, "has_mapchip": False, "error": ""},
                "game_data_ok": True,
                "projects_ok": True,
                "font_path": None,
                "hd_ready": False,
                "loose_media_ready": True,
                "pillow_ok": True,
                "ios_engine_ipas": [],
                "github_repo": "org/repo",
                "github_branch": "master",
                "github_token_sources": [],
            }

            ks = root / "rel.keystore"
            ks.write_bytes(b"ks")
            rel_cfg = release_tui.ReleaseConfig(
                version="0.1.0",
                android_keystore=str(ks),
                android_ks_pass="pw",
                allow_placeholder_icons=False,
            )
            rel_blockers = release_tui.validate_target_readiness("android", rel_cfg, fake_env)
            self.assertTrue(any("icon_mobile.jpg" in b for b in rel_blockers))

            with_icon_env = {**fake_env, "publish_missing": [], "ios_icon_path": fake_env["ios_icon_path"] or "icon_mobile.jpg"}
            self.assertEqual(release_tui.validate_target_readiness("android", rel_cfg, with_icon_env), [])
            and_cmd, and_env, warns = release_tui.build_platform_plan("android", rel_cfg, with_icon_env, root)
            self.assertIn("--release", and_cmd)
            self.assertIn("--template", and_cmd)
            self.assertNotIn("--debug", and_cmd)
            self.assertNotIn("--ks-pass", and_cmd)
            self.assertEqual(and_env["LWSMF_ANDROID_KS_PASS"], "pw")
            self.assertEqual(warns, [])

            custom_tpl_cfg = release_tui.ReleaseConfig(
                version="0.1.0",
                android_keystore=str(ks),
                android_ks_pass="pw",
                allow_placeholder_icons=True,
            )
            self.assertEqual(release_tui.validate_target_readiness("android", custom_tpl_cfg, fake_env), [])
            ui = release_tui.UI()
            with (
                mock.patch.object(release_tui, "collect_environment", return_value=fake_env),
                mock.patch.object(release_tui, "run_streaming_command", return_value=(0, 0.1)) as run_mock,
                mock.patch.object(ui, "print"),
            ):
                rc_rel = release_tui.execute_targets(["android"], custom_tpl_cfg, root, ui, auto_yes=True)
            self.assertEqual(rc_rel, 0)
            self.assertEqual(run_mock.call_count, 1)

            no_tpl_env = {**fake_env, "custom_templates": {"windows": None, "android": None, "ios": None}}
            self.assertTrue(any("定制" in b for b in release_tui.validate_target_readiness("android", custom_tpl_cfg, no_tpl_env)))

            # verify_android_apk_icons accepts both .png and .webp adaptive icons.
            for ext in ("png", "webp"):
                apk = root / f"test_{ext}.apk"
                fg_buf = io.BytesIO()
                bg_buf = io.BytesIO()
                Image.new("RGBA", (432, 432), (20, 40, 80, 255)).save(fg_buf, format=ext.upper())
                Image.new("RGB", (432, 432), (255, 255, 255)).save(bg_buf, format=ext.upper())
                with zipfile.ZipFile(apk, "w") as zf:
                    zf.writestr(f"res/mipmap-xxxhdpi-v4/icon_foreground.{ext}", fg_buf.getvalue())
                    zf.writestr(f"res/mipmap-xxxhdpi-v4/icon_background.{ext}", bg_buf.getvalue())
                issues, meta = release_tui.verify_android_apk_icons(apk)
                self.assertEqual(issues, [], msg=(ext, issues))
                self.assertEqual(meta["bg_hex"], "#FFFFFF")

            obfuscated_apk = root / "test_obfuscated.apk"
            fg_buf = io.BytesIO()
            bg_buf = io.BytesIO()
            Image.new("RGBA", (432, 432), (20, 40, 80, 255)).save(fg_buf, format="WEBP")
            Image.new("RGB", (432, 432), (255, 255, 255)).save(bg_buf, format="WEBP")
            with zipfile.ZipFile(obfuscated_apk, "w") as zf:
                zf.writestr("res/4l.webp", fg_buf.getvalue())
                zf.writestr("res/3E.webp", bg_buf.getvalue())
            aapt2_output = (
                "    type mipmap id=0a entryCount=2\n"
                "      resource 0x7f0a0001 mipmap/icon_background\n"
                "        (xxxhdpi) (file) res/3E.webp type=WEBP\n"
                "      resource 0x7f0a0002 mipmap/icon_foreground\n"
                "        (xxxhdpi) (file) res/4l.webp type=WEBP\n"
            )
            fake_proc = mock.Mock(returncode=0, stdout=aapt2_output)
            with (
                mock.patch.object(release_tui.release_verify, "_find_aapt2", return_value="aapt2"),
                mock.patch.object(release_tui.release_verify.subprocess, "run", return_value=fake_proc),
            ):
                issues, meta = release_tui.verify_android_apk_icons(obfuscated_apk)
            self.assertEqual(issues, [], msg=issues)
            self.assertEqual(meta["bg_hex"], "#FFFFFF")

    def test_android_release_preflight_precedes_password_prompt(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            and_tpl = root / "android_release.apk"
            and_tpl.write_bytes(b"tpl")
            fake_env = {
                "game_data_ok": True,
                "projects_ok": True,
                "media_pak": {"exists": True, "bytes": 100, "entries": 1, "has_mapchip": False, "error": ""},
                "publish_missing": [],
                "publish_dir": root / "_publish",
                "bash": "bash",
                "godot": "/fake/godot",
                "templates_dir": root,
                "dotnet_android": "/fake/dotnet9",
                "java": "/fake/java",
                "keytool": "/fake/keytool",
                "android_sdk": "/fake/sdk",
                "custom_templates": {"windows": None, "android": and_tpl, "ios": None},
            }
            ui = release_tui.UI()

            # Missing keystore is a structural blocker: never ask for a password first.
            cfg_missing_ks = release_tui.ReleaseConfig(
                version="0.1.2",
                allow_placeholder_icons=True,
            )
            printed: list[str] = []
            with (
                mock.patch.object(release_tui, "collect_environment", return_value=fake_env),
                mock.patch.object(release_tui, "prompt_secret") as secret_mock,
                mock.patch.object(release_tui, "run_streaming_command") as run_mock,
                mock.patch.object(ui, "print", side_effect=lambda *a, **k: printed.append(" ".join(str(x) for x in a))),
                mock.patch.dict(os.environ, {"LWSMF_ANDROID_KS_PASS": "", "LWSMF_ANDROID_KEY_PASS": ""}, clear=False),
            ):
                rc_missing = release_tui.execute_targets(["android"], cfg_missing_ks, root, ui)
            self.assertEqual(rc_missing, 2)
            secret_mock.assert_not_called()
            run_mock.assert_not_called()
            self.assertIn("--keystore", "\n".join(printed))

            # A present keystore allows exactly one password prompt; a blank result blocks.
            keystore = root / "release.jks"
            keystore.write_bytes(b"ks")
            cfg_no_pass = release_tui.ReleaseConfig(
                version="0.1.2",
                android_keystore=str(keystore),
                allow_placeholder_icons=True,
            )
            printed.clear()
            with (
                mock.patch.object(release_tui, "collect_environment", return_value=fake_env),
                mock.patch.object(release_tui, "prompt_secret", return_value="") as secret_mock2,
                mock.patch.object(release_tui, "run_streaming_command") as run_mock2,
                mock.patch.object(ui, "print", side_effect=lambda *a, **k: printed.append(" ".join(str(x) for x in a))),
                mock.patch.dict(os.environ, {"LWSMF_ANDROID_KS_PASS": "", "LWSMF_ANDROID_KEY_PASS": ""}, clear=False),
            ):
                rc_no_pass = release_tui.execute_targets(["android"], cfg_no_pass, root, ui)
            self.assertEqual(rc_no_pass, 2)
            self.assertEqual(secret_mock2.call_count, 1)
            run_mock2.assert_not_called()
            self.assertIn("Keystore 密码", "\n".join(printed))

            full_blockers = release_tui.validate_target_readiness("android", cfg_no_pass, fake_env)
            self.assertTrue(any("Keystore 密码" in blocker for blocker in full_blockers))
            preflight_blockers = release_tui.validate_target_readiness(
                "android",
                cfg_no_pass,
                fake_env,
                allow_missing_android_password=True,
            )
            self.assertFalse(any("Keystore 密码" in blocker for blocker in preflight_blockers))

            # debug.keystore with androiddebugkey skips the password prompt and readiness blocker.
            dbg_ks = root / "debug.keystore"
            dbg_ks.write_bytes(b"ks")
            cfg_dbg_ks = release_tui.ReleaseConfig(
                version="0.1.2",
                android_keystore=str(dbg_ks),
                android_ks_user="androiddebugkey",
                allow_placeholder_icons=True,
            )
            self.assertFalse(
                any("Keystore 密码" in blocker for blocker in release_tui.validate_target_readiness("android", cfg_dbg_ks, fake_env))
            )
            with (
                mock.patch.object(release_tui, "collect_environment", return_value=fake_env),
                mock.patch.object(release_tui, "prompt_secret") as dbg_secret_mock,
                mock.patch.object(release_tui, "prompt_yes_no", return_value=True),
                mock.patch.object(release_tui, "run_streaming_command", return_value=(0, 0.1)) as dbg_run_mock,
                mock.patch.object(release_tui, "show_dist_artifacts"),
                mock.patch.object(ui, "print"),
                mock.patch.dict(os.environ, {"LWSMF_ANDROID_KS_PASS": "", "LWSMF_ANDROID_KEY_PASS": ""}, clear=False),
            ):
                rc_dbg_ks = release_tui.execute_targets(["android"], cfg_dbg_ks, root, ui)
            self.assertEqual(rc_dbg_ks, 0)
            dbg_secret_mock.assert_not_called()
            dbg_run_mock.assert_called_once()
            dbg_env = dbg_run_mock.call_args.args[1]
            self.assertEqual(dbg_env.get("LWSMF_ANDROID_KS_PASS"), "android")
            self.assertEqual(dbg_env.get("LWSMF_ANDROID_KEY_PASS"), "android")

    def test_win32_masked_secret_echoes_asterisks_and_ignores_special_keys(self) -> None:
        stream = io.StringIO()
        keys = iter(["a", "b", "\xe0", "K", "\x16", "\b", "c", "\x7f", "d", "\r"])
        result = release_tui._read_masked_secret_win32("pwd: ", lambda: next(keys), stream)
        self.assertEqual(result, "ad")
        self.assertEqual(stream.getvalue(), "pwd: **\b \b*\b \b*\n")

        with self.assertRaises(KeyboardInterrupt):
            release_tui._read_masked_secret_win32("p: ", lambda: "\x03", io.StringIO())
        with self.assertRaises(EOFError):
            release_tui._read_masked_secret_win32("p: ", lambda: "\x1a", io.StringIO())

    def test_android_signing_menu_updates_keystore_without_persisting_passwords(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            env_info = {"ios_engine_ipas": []}
            ui = release_tui.UI()

            ks = root / "release.jks"
            ks.write_bytes(b"ks")

            # Configuring a release keystore stores path/alias only, never the password on disk.
            with (
                mock.patch.object(release_tui, "prompt_text", side_effect=["3", str(ks), "releasealias", "0"]),
                mock.patch.object(release_tui, "prompt_secret", side_effect=["mem-ks-pass", "mem-key-pass"]) as secret_mock,
                mock.patch.object(release_tui, "save_config") as save_mock,
                mock.patch.object(ui, "print"),
            ):
                cfg_blank = release_tui.edit_config_interactive(
                    release_tui.ReleaseConfig(version="0.1.2"),
                    env_info,
                    ui,
                )
            self.assertEqual(cfg_blank.android_keystore, str(ks))
            self.assertEqual(cfg_blank.android_ks_user, "releasealias")
            self.assertEqual(cfg_blank.android_ks_pass, "mem-ks-pass")
            self.assertEqual(secret_mock.call_count, 2)
            self.assertGreaterEqual(save_mock.call_count, 1)
            saved_cfg = save_mock.call_args_list[-1].args[0]
            self.assertEqual(saved_cfg.android_keystore, str(ks))

            # Legacy config JSON with android_mode="debug" is ignored and never written back.
            legacy_path = root / "legacy_config.json"
            legacy_path.write_text(
                json.dumps({"version": "0.1.2", "android_mode": "debug", "android_keystore": str(ks)}) + "\n",
                encoding="utf-8",
            )
            loaded = release_tui.load_config(legacy_path)
            self.assertFalse(hasattr(loaded, "android_mode"))
            self.assertEqual(loaded.android_keystore, str(ks))
            release_tui.save_config(loaded, legacy_path)
            self.assertNotIn("android_mode", json.loads(legacy_path.read_text(encoding="utf-8")))

            # Clearing the keystore via blank input resets signing fields.
            with (
                mock.patch.object(release_tui, "prompt_text", side_effect=["3", "", "0"]),
                mock.patch.object(release_tui, "prompt_secret") as secret_mock2,
                mock.patch.object(release_tui, "save_config") as save_mock2,
                mock.patch.object(ui, "print"),
            ):
                cfg_cleared = release_tui.edit_config_interactive(cfg_blank, env_info, ui)
            self.assertEqual(cfg_cleared.android_keystore, "")
            self.assertEqual(cfg_cleared.android_ks_pass, "")
            secret_mock2.assert_not_called()
            self.assertEqual(save_mock2.call_args_list[-1].args[0].android_keystore, "")

    def test_godot_runner_fatal_patterns_and_toolchain_delegation(self) -> None:
        import run_godot_headless
        import run_godot_test

        for fatal_line in (
            "ERROR: Cannot export project",
            "Cannot export template mismatch",
            "ERROR: Project export for preset \"Android\" failed.",
            "ERROR: 导出: 资源打包失败",
            "BUILD FAILED in 3s",
        ):
            self.assertTrue(
                any(pat.search(fatal_line) for pat in run_godot_headless.EXPORT_FATAL_PATTERNS),
                msg=fatal_line,
            )

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            fake_dn_dir = root / "dotnet9"
            fake_dn_dir.mkdir()
            fake_dn = fake_dn_dir / ("dotnet.exe" if os.name == "nt" else "dotnet")
            fake_dn.write_bytes(b"stub")
            fake_godot = root / "Godot_console.exe"
            fake_godot.write_bytes(b"stub")
            (root / "tools").mkdir()
            (root / "tools/local.env.sh").write_text(
                f'export GODOT="{toolchain_env.to_bash_path(fake_godot)}"\n'
                f'export DOTNET="{toolchain_env.to_bash_path(fake_dn)}"\n',
                encoding="utf-8",
            )
            parsed = run_godot_test._read_local_env(root)
            self.assertEqual(Path(parsed["GODOT"]).resolve(), fake_godot.resolve())

            with mock.patch.dict(
                os.environ,
                {"DOTNET_ROOT": str(root / "stale_dotnet8"), "DOTNET": "", "DOTNET_BIN": "", "GODOT": "", "GODOT_BIN": ""},
                clear=False,
            ):
                resolved_godot = run_godot_test._find_godot(root, None)
                self.assertEqual(Path(resolved_godot).resolve(), fake_godot.resolve())
                child_env = run_godot_test._child_env(root)
                self.assertEqual(Path(child_env["DOTNET_ROOT"]).resolve(), fake_dn_dir.resolve())

    def test_delta_packaging_wiring_fingerprint_and_validation(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "tools").mkdir(parents=True)
            (root / "work/all").mkdir(parents=True)
            (root / "tools/pack_media.py").write_text("# stub\n", encoding="utf-8")
            (root / "work/all/media.pak").write_bytes(b"PAK")
            ipa = root / "engine.ipa"
            ipa.write_bytes(b"ipa")

            cfg_default = release_tui.ReleaseConfig()
            self.assertEqual(release_tui.validate_config(cfg_default), [])

            fp_no_delta = release_tui.compute_lossless_media_fingerprint(root, use_delta=False)
            fp_delta = release_tui.compute_lossless_media_fingerprint(root, use_delta=True)
            self.assertNotEqual(fp_no_delta, fp_delta)
            self.assertEqual(release_tui.compute_lossless_media_fingerprint(root), fp_delta)

            rebuild_default = release_tui.build_rebuild_media_command(root)
            self.assertIn("--lossless", rebuild_default)
            self.assertIn("--delta", rebuild_default)
            rebuild_cmd = release_tui.build_rebuild_media_command(root, "lossless", media_delta=True)
            self.assertIn("--lossless", rebuild_cmd)
            self.assertIn("--delta", rebuild_cmd)
            with self.assertRaises(ValueError):
                release_tui.build_rebuild_media_command(root, "copy", media_delta=True)

            fake_env = {
                "bash": "bash",
                "godot": "/fake/godot",
                "templates_dir": root,
                "dotnet_win": "/fake/dotnet8",
                "dotnet_win_vers": ["8.0.1"],
                "dotnet_android": "/fake/dotnet9",
                "dotnet_android_vers": ["9.0.1"],
                "java": "/fake/java",
                "keytool": "/fake/keytool",
                "android_sdk": "/fake/sdk",
                "debug_keystore": True,
                "iscc": None,
                "chinese_isl": None,
                "custom_templates": {"windows": None, "android": None, "ios": None},
                "publish_dir": root / "_publish",
                "publish_present": list(release_tui.PUBLISH_FILES),
                "publish_missing": [],
                "ios_icon_path": None,
                "media_pak": {"exists": True, "bytes": 100, "entries": 1, "has_mapchip": False, "error": ""},
                "game_data_ok": True,
                "projects_ok": True,
                "font_path": None,
                "loose_media_ready": True,
                "pillow_ok": True,
                "ios_engine_ipas": [],
                "github_repo": "owner/repo",
                "github_branch": "master",
                "github_token_sources": [],
                "git": {"branch": "master", "commit": "abc123", "dirty": 0},
            }

            cfg_std = release_tui.ReleaseConfig(ios_engine_ipa=str(ipa))
            self.assertEqual(release_tui.validate_config(cfg_std), [])
            for plat in ("windows", "android", "ios"):
                cmd_std, _, _ = release_tui.build_platform_plan(plat, cfg_std, fake_env, root)
                self.assertIn("--lossless", cmd_std)
                self.assertIn("--delta", cmd_std)
                self.assertIn("--brotli", cmd_std)

            with (
                mock.patch.object(release_tui, "CONFIG_PATH", root / "missing_cfg.json"),
                mock.patch.object(release_tui, "collect_environment", return_value=fake_env),
            ):
                self.assertEqual(
                    release_tui.main(["--plan", "--build", "windows"]),
                    0,
                )
                # Simulate Windows CI without rich + cp1252 stdout encoding.
                cp1252_buf = io.TextIOWrapper(io.BytesIO(), encoding="cp1252", errors="strict")
                with (
                    mock.patch.object(release_tui, "HAS_RICH", False),
                    mock.patch.object(sys, "stdout", cp1252_buf),
                ):
                    self.assertEqual(
                        release_tui.main(["--plan", "--build", "windows"]),
                        0,
                    )
                cp1252_buf.flush()
                self.assertIn("PLAN windows:", cp1252_buf.buffer.getvalue().decode("cp1252"))

            # run_deep_diagnostics passes --pruned when media.pak has no MapChip.
            ui = release_tui.UI()
            seen_diag_cmds: list[list[str]] = []
            with (
                mock.patch.object(release_tui, "collect_environment", return_value=fake_env),
                mock.patch.object(
                    release_tui,
                    "run_streaming_command",
                    side_effect=lambda cmd, *_args, **_kw: seen_diag_cmds.append(list(cmd)) or (0, 0.1),
                ),
                mock.patch.object(release_tui, "inspect_publish_dir", return_value=(root / "_publish", [], [])),
                mock.patch.object(ui, "print"),
            ):
                self.assertEqual(release_tui.run_deep_diagnostics(root, ui), 0)
            cross_cmd = next(c for c in seen_diag_cmds if "audit_cross_platform_assets.py" in " ".join(c))
            self.assertIn("--pruned", cross_cmd)

            bash_bin = toolchain_env.find_bash_bin()
            if bash_bin:
                repo_root = Path(__file__).resolve().parents[1]
                bash_env = os.environ.copy()
                bash_env["CHERE_INVOKING"] = "1"
                if not bash_env.get("PYTHON_BIN"):
                    bash_env["PYTHON_BIN"] = toolchain_env.to_bash_path(sys.executable)
                for rel_sh in ("tools/package_release.sh", "tools/package_android.sh", "tools/package_ios.sh"):
                    script_arg = toolchain_env.to_bash_path(repo_root / rel_sh)
                    proc_slim = subprocess.run(
                        [bash_bin, script_arg, "--slim"],
                        cwd=str(repo_root),
                        env=bash_env,
                        capture_output=True,
                        text=True,
                        encoding="utf-8",
                        check=False,
                    )
                    self.assertEqual(proc_slim.returncode, 2, msg=(rel_sh, proc_slim.stdout, proc_slim.stderr))

    def test_resolve_effective_ios_ipa_falls_back_from_stale_or_missing_version(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            ipa_010 = root / "work/out/ios_ci/0.1.0/LWSMF-0.1.0-ios-arm64.ipa"
            ipa_011 = root / "work/out/ios_ci/0.1.1/LWSMF-0.1.1-ios-arm64.ipa"
            _write_custom_engine_ipa(ipa_011)

            pub_dir = root / "work/all/_publish"
            pub_dir.mkdir(parents=True, exist_ok=True)
            (pub_dir / "icon_mobile.jpg").write_bytes(b"jpg")

            fake_env = {
                "game_data_ok": True,
                "projects_ok": True,
                "media_pak": {"exists": True, "bytes": 100, "entries": 1, "has_mapchip": False, "error": ""},
                "ios_engine_ipas": [ipa_011],
                "ios_icon_path": pub_dir / "icon_mobile.jpg",
                "font_path": None,
                "publish_missing": [],
                "publish_dir": pub_dir,
            }

            # Missing old 0.1.0 path must auto-fallback to existing 0.1.1 IPA.
            cfg_missing = release_tui.ReleaseConfig(version="0.1.1", ios_engine_ipa=str(ipa_010))
            self.assertEqual(release_tui.resolve_effective_ios_ipa(cfg_missing, fake_env), str(ipa_011))
            self.assertEqual(release_tui.validate_target_readiness("ios", cfg_missing, fake_env), [])
            ios_cmd, _, ios_warns = release_tui.build_platform_plan("ios", cfg_missing, fake_env, root)
            self.assertIn(str(ipa_011), ios_cmd)
            self.assertEqual(ios_warns, [])

            # Existing 0.1.0 IPA when version is 0.1.1 and 0.1.1 IPA exists must prefer 0.1.1 IPA.
            _write_custom_engine_ipa(ipa_010)
            self.assertEqual(release_tui.resolve_effective_ios_ipa(cfg_missing, fake_env), str(ipa_011))

            # Explicit custom-named IPA that exists on disk is preserved.
            custom_ipa = root / "custom_engine.ipa"
            _write_custom_engine_ipa(custom_ipa)
            cfg_custom = release_tui.ReleaseConfig(version="0.1.1", ios_engine_ipa=str(custom_ipa))
            self.assertEqual(release_tui.resolve_effective_ios_ipa(cfg_custom, fake_env), str(custom_ipa))

            # RayBurst secrets must be redacted in command formatting.
            redacted = release_tui.format_cmd(["python", "tool.py", "--rayburst-secret", "topsecret123"])
            self.assertNotIn("topsecret123", redacted)
            self.assertIn("***", redacted)

    def test_execute_targets_full_suite_triggers_ios_ci_then_injects(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            cfg_file = root / "release_tui_config.json"
            pub_dir = root / "work/all/_publish"
            pub_dir.mkdir(parents=True)
            (pub_dir / "icon_mobile.jpg").write_bytes(b"jpg")
            (pub_dir / "icon_desktop.png").write_bytes(b"png")
            shared_pak = root / "work/out/release_shared/media-lossless.pak"
            shared_pak.parent.mkdir(parents=True)
            shared_pak.write_bytes(b"pak")
            win_tpl = root / "windows_release_x86_64.exe"
            and_tpl = root / "android_release.apk"
            win_tpl.write_bytes(b"MZ")
            and_tpl.write_bytes(b"PK")

            fake_env = {
                "git": {"branch": "master", "commit": "abc123", "dirty": 0},
                "bash": "/bin/bash",
                "godot": "/bin/godot",
                "templates_dir": root / "tpls",
                "dotnet_win": "/bin/dotnet",
                "dotnet_win_vers": ["8.0.1"],
                "dotnet_android": "/bin/dotnet",
                "dotnet_android_vers": ["9.0.1"],
                "java": "/bin/java",
                "keytool": "/bin/keytool",
                "android_sdk": root / "sdk",
                "debug_keystore": True,
                "iscc": None,
                "chinese_isl": None,
                "custom_templates": {"windows": win_tpl, "android": and_tpl, "ios": None},
                "publish_dir": pub_dir,
                "publish_present": ["icon_mobile.jpg", "icon_desktop.png"],
                "publish_missing": [],
                "ios_icon_path": pub_dir / "icon_mobile.jpg",
                "media_pak": {"exists": True, "bytes": 100, "entries": 1, "has_mapchip": False, "error": ""},
                "game_data_ok": True,
                "projects_ok": True,
                "font_path": None,
                "hd_ready": False,
                "loose_media_ready": True,
                "pillow_ok": True,
                "ios_engine_ipas": [],
                "github_repo": "owner/repo",
                "github_branch": "master",
                "github_token_sources": ["git-credential"],
                "rayburst": {"enabled": True, "configured": True, "reachable": True, "detail": "ext:29110 (v3)"},
            }

            fetched_ipa = root / "work/out/ios_ci/0.1.1/LWSMF-0.1.1-ios-arm64.ipa"
            seen_steps: list[tuple[str, list[str]]] = []

            def fake_dispatch(_repo_root: Path, _cfg: release_tui.ReleaseConfig, _ui: release_tui.UI, **kwargs: object) -> int:
                seen_steps.append(("ios-ci-dispatch", [str(kwargs.get("ref"))]))
                return 777

            def fake_acquire(_repo_root: Path, _cfg: release_tui.ReleaseConfig, _ui: release_tui.UI, **kwargs: object) -> Path:
                self.assertEqual(kwargs.get("ref"), "master")
                seen_steps.append(("ios-ci-wait", [str(kwargs.get("mode")), str(kwargs.get("run_id"))]))
                fetched_ipa.parent.mkdir(parents=True, exist_ok=True)
                fetched_ipa.write_bytes(b"PK\x03\x04ci-ipa")
                return fetched_ipa

            def fake_run(cmd: list[str], _env: dict[str, str], _cwd: Path, label: str, _ui: release_tui.UI) -> tuple[int, float]:
                seen_steps.append((label, list(cmd)))
                if label.startswith("IOS"):
                    out_ipa = root / "dist/ios/0.1.1/LWSMF-0.1.1-ios-arm64-full.ipa"
                    out_ipa.parent.mkdir(parents=True, exist_ok=True)
                    out_ipa.write_bytes(b"PK\x03\x04full-ipa")
                return 0, 0.05

            ks_file = root / "release.keystore"
            ks_file.write_bytes(b"ks")
            cfg = release_tui.ReleaseConfig(
                version="0.1.1",
                allow_placeholder_icons=True,
                ios_engine_ipa="",
                android_keystore=str(ks_file),
                android_ks_pass="pw",
            )
            ui = release_tui.UI()
            with (
                mock.patch.object(release_tui, "CONFIG_PATH", cfg_file),
                mock.patch.object(release_tui, "collect_environment", return_value=fake_env),
                mock.patch.object(release_tui, "ensure_shared_lossless_media_pak", return_value=shared_pak),
                mock.patch.object(release_tui, "dispatch_ios_ipa_via_ci", side_effect=fake_dispatch),
                mock.patch.object(release_tui, "acquire_ios_ipa_via_ci", side_effect=fake_acquire),
                mock.patch.object(release_tui, "run_streaming_command", side_effect=fake_run),
                mock.patch.object(release_tui, "show_dist_artifacts"),
                mock.patch.object(ui, "print"),
            ):
                rc = release_tui.execute_targets(
                    ["windows", "android", "ios"],
                    cfg,
                    root,
                    ui,
                    auto_yes=True,
                    trigger_ios_ci=True,
                )

            self.assertEqual(rc, 0)
            self.assertEqual(
                [label for label, _ in seen_steps],
                ["ios-ci-dispatch", "WINDOWS 发包", "ANDROID 发包", "ios-ci-wait", "IOS 发包"],
            )
            self.assertEqual(seen_steps[0][1], ["master"])
            self.assertEqual(seen_steps[3][1], ["wait", "777"])
            ios_cmd = seen_steps[4][1]
            self.assertIn(str(fetched_ipa), ios_cmd)
            self.assertIn(str(shared_pak), ios_cmd)
            self.assertTrue((root / "dist/ios/0.1.1/SHA256SUMS.txt").is_file())
            self.assertEqual(release_tui.load_config(cfg_file).ios_engine_ipa, str(fetched_ipa))

            # Interactive menu choice "1" must invoke execute_targets with trigger_ios_ci=True and verify_after=True.
            with (
                mock.patch.object(release_tui, "CONFIG_PATH", cfg_file),
                mock.patch.object(release_tui, "collect_environment", return_value=fake_env),
                mock.patch.object(release_tui.UI, "clear"),
                mock.patch.object(release_tui.UI, "render_dashboard"),
                mock.patch.object(release_tui.UI, "render_menu"),
                mock.patch.object(release_tui.UI, "print"),
                mock.patch.object(release_tui, "prompt_text", side_effect=["1", "0"]),
                mock.patch("builtins.input", return_value=""),
                mock.patch.object(release_tui, "execute_targets", return_value=0) as exec_mock,
            ):
                self.assertEqual(release_tui.interactive_loop(root), 0)
            self.assertTrue(exec_mock.call_args.kwargs.get("trigger_ios_ci"))
            self.assertTrue(exec_mock.call_args.kwargs.get("verify_after"))

    def test_extract_failure_diagnostics_prioritizes_gradle_over_msbuild_copy_noise(self) -> None:
        lines = [
            "FAILURE: Build failed with an exception.",
            "* What went wrong:",
            "Execution failed for task ':packageMonoRelease'.",
            "> com.android.ide.common.signing.KeytoolException: keystore password was incorrect",
            "* Try:",
            "=== msbuild_log diagnostics (x) ===",
            "\tCopy: copying System.dll",
            "=== end msbuild_log diagnostics ===",
            "RUN_GODOT_HEADLESS_FAIL cmd=x rc=1 reason=export",
        ]
        diag = release_tui.extract_failure_diagnostics(lines)
        joined = "\n".join(diag)
        self.assertIn("KeytoolException: keystore password was incorrect", joined)
        self.assertIn("RUN_GODOT_HEADLESS_FAIL", joined)
        self.assertNotIn("copying System.dll", joined)

        with_cs_error = [*lines[:6], "Program.cs(1,1): error CS0103: missing", *lines[7:]]
        diag_cs = release_tui.extract_failure_diagnostics(with_cs_error)
        self.assertIn("error CS0103: missing", "\n".join(diag_cs))

    def test_execute_targets_verify_after_runs_only_on_success(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            win_tpl = root / "win.exe"
            win_tpl.write_bytes(b"MZ")
            fake_env = {
                "game_data_ok": True,
                "projects_ok": True,
                "media_pak": {"exists": True, "bytes": 100, "entries": 1, "has_mapchip": False, "error": ""},
                "publish_dir": root / "_publish",
                "publish_present": list(release_tui.PUBLISH_FILES),
                "publish_missing": [],
                "bash": "bash",
                "godot": "/fake/godot",
                "templates_dir": root,
                "dotnet_win": "/fake/dotnet",
                "dotnet_android": "/fake/dotnet9",
                "java": "/fake/java",
                "keytool": "/fake/keytool",
                "android_sdk": "/fake/sdk",
                "iscc": None,
                "chinese_isl": None,
                "custom_templates": {"windows": win_tpl, "android": None, "ios": None},
                "debug_keystore": True,
                "font_path": None,
                "hd_ready": False,
                "loose_media_ready": True,
                "pillow_ok": True,
                "ios_engine_ipas": [],
            }
            cfg = release_tui.ReleaseConfig(version="0.1.2", allow_placeholder_icons=True)
            ui = release_tui.UI()
            with (
                mock.patch.object(release_tui, "collect_environment", return_value=fake_env),
                mock.patch.object(release_tui, "run_streaming_command", return_value=(0, 0.1)),
                mock.patch.object(release_tui, "show_dist_artifacts"),
                mock.patch.object(release_tui, "verify_dist_artifacts", return_value=0) as verify_mock,
                mock.patch.object(ui, "print"),
            ):
                rc_ok = release_tui.execute_targets(["windows"], cfg, root, ui, auto_yes=True, verify_after=True)
            self.assertEqual(rc_ok, 0)
            verify_mock.assert_called_once()

            with (
                mock.patch.object(release_tui, "collect_environment", return_value=fake_env),
                mock.patch.object(release_tui, "run_streaming_command", return_value=(1, 0.1)),
                mock.patch.object(release_tui, "show_dist_artifacts"),
                mock.patch.object(release_tui, "verify_dist_artifacts", return_value=0) as verify_mock_fail,
                mock.patch.object(ui, "print"),
            ):
                rc_fail = release_tui.execute_targets(["windows"], cfg, root, ui, auto_yes=True, verify_after=True)
            self.assertEqual(rc_fail, 1)
            verify_mock_fail.assert_not_called()

    def test_extract_failure_diagnostics_catches_signing_errors_and_tracebacks(self) -> None:
        signing_lines = [
            "=== msbuild_log diagnostics ===",
            "  Copying file to bin/Lwsmf.dll",
            "=== end msbuild_log diagnostics ===",
            "apksigner failed: Keystore was tampered with, or password was incorrect",
            "aapt2 error: resource drawable/icon not found",
        ]
        diag = release_tui.extract_failure_diagnostics(signing_lines)
        self.assertTrue(any("Keystore was tampered with" in line for line in diag))
        self.assertTrue(any("aapt2 error" in line for line in diag))
        self.assertFalse(any("Copying file" in line for line in diag))

        tb_lines = [
            "step running...",
            "Traceback (most recent call last):",
            "ValueError: bad manifest",
        ]
        self.assertEqual(
            release_tui.extract_failure_diagnostics(tb_lines),
            ["Traceback (most recent call last):"],
        )

    def test_redaction_replaces_longer_overlapping_secrets_first(self) -> None:
        for values in (["ABCD", "ABCDEF"], ["ABCDEF", "ABCD", "ABCD"]):
            self.assertEqual(release_tui._sanitize_text("ABCDEF ABCD", values), "*** ***")

    def test_redaction_hides_proxy_userinfo_in_logs_and_commands(self) -> None:
        for scheme in ("http", "https", "socks5", "socks5h", "HTTP"):
            host = "proxy.invalid:1080"
            url = f"{scheme}://alice:p%40ss:word@{host}/path"
            safe = f"{scheme}://***@{host}/path"
            self.assertEqual(release_tui._sanitize_text(f"proxy={url} {url}"), f"proxy={safe} {safe}")
            self.assertEqual(release_tui.format_cmd(["client", "--proxy", url]), f"client --proxy {safe}")
        plain = "https://example.invalid/users/@me"
        self.assertEqual(release_tui._sanitize_text(plain), plain)

    def test_default_android_keystore_password_is_excluded_from_generic_substring_redaction(self) -> None:
        with mock.patch.dict(os.environ, {"LWSMF_KS_PASS": "android"}, clear=False):
            secrets = release_tui._collect_env_secrets(
                {"LWSMF_ANDROID_KS_PASS": "android"},
                ("android", "custom-ks-secret-987"),
            )
        self.assertNotIn("android", secrets)
        self.assertIn("custom-ks-secret-987", secrets)
        text = "python tools/mobile/android_data.py stage --out dist/android"
        self.assertEqual(release_tui._sanitize_text(text, secrets), text)
        self.assertEqual(release_tui._sanitize_text("secret=custom-ks-secret-987", secrets), "secret=***")

    def test_secret_collection_redaction_and_non_shell_clear(self) -> None:
        env_tokens = {
            "LWSMF_RAYBURST_SECRET": "rb-ext-tok-999",
            "LWSMF_RAYBURST_RPC_SECRET": "rb-rpc-tok-888",
            "GITHUB_TOKEN": "ghp_secret_token_777",
            "GH_TOKEN": "gho_secret_token_666",
        }
        with mock.patch.dict(os.environ, env_tokens, clear=False):
            secrets = release_tui._collect_env_secrets(
                {"LWSMF_ANDROID_KS_PASS": "ks-pass-555"},
                ("cli-rb-secret-444",),
            )
        for expected in (
            "ks-pass-555",
            "rb-ext-tok-999",
            "rb-rpc-tok-888",
            "ghp_secret_token_777",
            "gho_secret_token_666",
            "cli-rb-secret-444",
        ):
            self.assertIn(expected, secrets)

        cmd = [
            "python",
            "tools/mobile/github_ios_ci.py",
            "--rayburst-secret",
            "cli-rb-secret-444",
            "--rayburst-rpc-secret=rb-rpc-tok-888",
        ]
        rendered = release_tui._sanitize_text(release_tui.format_cmd(cmd), secrets)
        self.assertNotIn("cli-rb-secret-444", rendered)
        self.assertNotIn("rb-rpc-tok-888", rendered)
        self.assertIn("--rayburst-secret ***", rendered)
        self.assertIn("--rayburst-rpc-secret=***", rendered)

        ui = release_tui.UI()
        ui.console = None
        buf = io.StringIO()
        with mock.patch.object(release_tui.os, "system") as sys_mock, mock.patch.object(release_tui.sys, "stdout", buf):
            ui.clear()
        sys_mock.assert_not_called()
        self.assertEqual(buf.getvalue(), "\x1b[2J\x1b[H")

    def test_run_streaming_popen_timeout_and_tree_cleanup(self) -> None:
        from release import common as release_common

        rc, interrupted, timed_out = release_common.run_streaming_popen(
            [sys.executable, "-c", "import time; time.sleep(10)"],
            timeout=0.3,
        )
        self.assertEqual(rc, 124)
        self.assertFalse(interrupted)
        self.assertTrue(timed_out)

        def _boom(_line: str) -> None:
            raise RuntimeError("callback failure")

        fake_proc = mock.Mock()
        fake_proc.pid = 55555
        fake_proc.stdout = io.StringIO("line1\n")
        fake_proc.poll.return_value = None
        fake_proc.wait.return_value = 0
        kill_mock = mock.Mock()
        with self.assertRaises(RuntimeError):
            release_common.run_streaming_popen(
                [sys.executable, "-V"],
                on_line=_boom,
                popen_fn=lambda *_a, **_kw: fake_proc,
                kill_fn=kill_mock,
            )
        kill_mock.assert_called_once_with(fake_proc)
        self.assertTrue(fake_proc.stdout.closed)

    def test_ci_streaming_helpers_handle_non_ascii_on_cp1252(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            ui = release_tui.UI()
            cfg = release_tui.ReleaseConfig(version="0.5.0")
            fake_proc = mock.Mock()
            fake_proc.pid = 1234
            fake_proc.stdout = io.StringIO("中文日志\nIOS_CI_DISPATCHED run_id=77\n")
            fake_proc.poll.return_value = 0
            fake_proc.wait.return_value = 0
            cp1252_buf = io.TextIOWrapper(io.BytesIO(), encoding="cp1252", errors="strict")
            with (
                mock.patch.object(release_tui.subprocess, "Popen", return_value=fake_proc),
                mock.patch.object(sys, "stdout", cp1252_buf),
                mock.patch.object(ui, "print"),
            ):
                rid = release_tui.dispatch_ios_ipa_via_ci(root, cfg, ui)
            self.assertEqual(rid, 77)
            self.assertTrue(fake_proc.stdout.closed)

    def test_run_godot_headless_escapes_tres_quotes_and_handles_sigterm(self) -> None:
        import run_godot_headless

        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            clean_env = {k: v for k, v in os.environ.items() if k not in ("ANDROID_HOME", "ANDROID_SDK_ROOT")}
            with mock.patch.object(
                run_godot_headless.env_check,
                "godot_editor_setting",
                side_effect=lambda k: 'C:\\SDK "test"\nline2' if k == "export/android/android_sdk_path" else None,
            ):
                env = run_godot_headless._prepare_isolated_config(t, clean_env, preserve_templates=False)
            if os.name == "nt":
                tres_path = Path(env["APPDATA"]) / "Godot/editor_settings-4.7.tres"
            elif sys.platform == "darwin":
                tres_path = Path(env["HOME"]) / "Library/Application Support/Godot/editor_settings-4.7.tres"
            else:
                tres_path = Path(env["XDG_CONFIG_HOME"]) / "godot/editor_settings-4.7.tres"
            tres_text = tres_path.read_text(encoding="utf-8")
            self.assertIn('export/android/android_sdk_path = "C:/SDK \\"test\\"line2"', tres_text)

            src = (REPO_ROOT / "tools/run_godot_headless.py").read_text(encoding="utf-8")
            self.assertIn("signal.signal(signal.SIGTERM, _on_sigterm)", src)

    def test_ios_readiness_blocks_mismatched_cached_engine_version(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            ipa_012 = root / "work/out/ios_ci/0.1.2/LWSMF-0.1.2-ios-arm64.ipa"
            _write_custom_engine_ipa(ipa_012)
            env_info = {
                "game_data_ok": True,
                "android_game_data_ok": True,
                "projects_ok": True,
                "media_pak": {"exists": True, "bytes": 100, "entries": 1, "has_mapchip": False, "error": ""},
                "publish_dir": root / "_publish",
                "publish_present": list(release_tui.PUBLISH_FILES),
                "publish_missing": [],
                "ios_engine_ipas": [ipa_012],
                "ios_icon_path": root / "icon.jpg",
                "custom_templates": {"windows": None, "android": None, "ios": None},
            }
            cfg_mismatch = release_tui.ReleaseConfig(
                version="0.1.3",
                ios_engine_ipa=str(ipa_012),
                allow_placeholder_icons=True,
            )
            blockers = release_tui.validate_target_readiness("ios", cfg_mismatch, env_info)
            self.assertTrue(any("version mismatch" in b for b in blockers), blockers)

            cfg_match = release_tui.ReleaseConfig(
                version="0.1.2",
                ios_engine_ipa=str(ipa_012),
                allow_placeholder_icons=True,
            )
            self.assertEqual(release_tui.validate_target_readiness("ios", cfg_match, env_info), [])


if __name__ == "__main__":
    unittest.main()

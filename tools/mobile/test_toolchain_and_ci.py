#!/usr/bin/env python3
"""Unit tests for repository privacy audit, toolchain env probing, and CI checks."""
from __future__ import annotations

import http.server
import io
import json
import os
import shutil
import subprocess
import sys
import tempfile
import threading
import unittest
from datetime import datetime, timezone
from pathlib import Path
from unittest import mock

MOBILE_DIR = Path(__file__).resolve().parent
TOOLS_DIR = MOBILE_DIR.parent
REPO_ROOT = TOOLS_DIR.parent
for _p in (str(MOBILE_DIR), str(TOOLS_DIR)):
    if _p not in sys.path:
        sys.path.insert(0, _p)

import env_check  # noqa: E402
import github_ios_ci  # noqa: E402
import release_audit  # noqa: E402
import toolchain_env  # noqa: E402


class ToolchainAndCiTest(unittest.TestCase):
    def test_run_godot_headless_normalizes_android_sdk_environment(self) -> None:
        import run_godot_headless

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            sdk_home = root / "sdk-home"
            sdk_root = root / "sdk-root"
            sdk_home.mkdir()
            sdk_root.mkdir()
            base_env = os.environ.copy()
            base_env["ANDROID_HOME"] = str(sdk_home)
            base_env["ANDROID_SDK_ROOT"] = str(sdk_root)
            base_env["APPDATA"] = str(root / "appdata")
            base_env["LOCALAPPDATA"] = str(root / "localappdata")

            def fake_editor_setting(key: str) -> str:
                if key == "export/android/android_sdk_path":
                    return str(root / "stale-sdk")
                return ""

            with mock.patch.object(
                run_godot_headless.env_check,
                "godot_editor_setting",
                side_effect=fake_editor_setting,
            ):
                isolated = run_godot_headless._prepare_isolated_config(
                    root / "isolated",
                    base_env,
                    preserve_templates=False,
                )

            self.assertEqual(Path(isolated["ANDROID_HOME"]).resolve(), sdk_home.resolve())
            self.assertEqual(Path(isolated["ANDROID_SDK_ROOT"]).resolve(), sdk_home.resolve())
            cfg_dir = (
                Path(isolated["APPDATA"]) / "Godot"
                if os.name == "nt"
                else Path(isolated["XDG_CONFIG_HOME"]) / "godot"
            )
            settings_text = (cfg_dir / "editor_settings-4.7.tres").read_text(encoding="utf-8")
            expected = str(sdk_home).replace("\\", "/")
            self.assertIn(f'export/android/android_sdk_path = "{expected}"', settings_text)
            self.assertNotIn("stale-sdk", settings_text)

    def test_release_audit_generic_pii_local_patterns_and_platform_scan(self) -> None:
        # Repository self-scan must pass (including release_audit.py and godot/platform/*).
        self.assertEqual(release_audit.repo_scan(REPO_ROOT), [])

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "tools").mkdir(parents=True)
            (root / "godot/platform/ios").mkdir(parents=True)

            # Safe content: runner home, technical emails, @2x/@3x asset filenames.
            (root / "tools/clean.py").write_text(
                'CI_HOME = "/home/runner/work"\n'
                'MAC_CI = "/Users/runner/work"\n'
                'PLACEHOLDER = "maintainer@example.com"\n'
                'GH_NOREPLY = "123+bot@users.noreply.github.com"\n'
                'ICON = "AppIcon60x60@3x.png"\n',
                encoding="utf-8",
            )
            (root / "godot/platform/ios/Bridge.mm").write_text(
                '// Safe iOS bridge source\nstatic const char *kTag = "LWSMF";\n',
                encoding="utf-8",
            )
            self.assertEqual(release_audit.repo_scan(root), [])

            # Generic Windows/POSIX user home paths & personal email must trigger detections.
            win_home = "C:" + "/Users/" + "alice/proj"
            linux_home = "/home/" + "alice/work/"
            (root / "tools/win_leak.py").write_text(f'P = "{win_home}"\n', encoding="utf-8")
            (root / "tools/linux_leak.sh").write_text(f'DIR="{linux_home}"\n', encoding="utf-8")
            sample_email = "developer" + "@" + "personal-domain.test"
            (root / "godot/platform/ios/Leak.mm").write_text(
                f"// contact: {sample_email}\n",
                encoding="utf-8",
            )

            # Optional local_privacy_patterns.txt adds custom ignored patterns cleanly.
            (root / "tools/local_privacy_patterns.txt").write_text(
                "# comment line\n\nSECRET_WORKSTATION_TOKEN\n",
                encoding="utf-8",
            )
            (root / "tools/local_hit.py").write_text('HOST = "SECRET_WORKSTATION_TOKEN"\n', encoding="utf-8")

            leaks = release_audit.repo_scan(root)
            self.assertTrue(any("tools/win_leak.py" in e for e in leaks), leaks)
            self.assertTrue(any("tools/linux_leak.sh" in e for e in leaks), leaks)
            self.assertTrue(any("godot/platform/ios/Leak.mm" in e for e in leaks), leaks)
            self.assertTrue(any("tools/local_hit.py" in e for e in leaks), leaks)
            self.assertFalse(any("tools/clean.py" in e for e in leaks), leaks)

    def test_github_ios_ci_timeout_defaults_by_mode(self) -> None:
        fake_client = mock.Mock()
        fake_client.repo = "owner/repo"
        out_root = Path(tempfile.gettempdir()) / "lwsmf_ci_timeout_test"

        with (
            mock.patch.object(github_ios_ci, "detect_git_repo_and_branch", return_value=("owner/repo", "master")),
            mock.patch.object(github_ios_ci, "select_working_client", return_value=(fake_client, "env")),
            mock.patch.object(github_ios_ci, "trigger_and_download_custom_templates", return_value=({}, 101)) as tpl_mock,
            mock.patch.object(github_ios_ci, "trigger_and_download_ios_ipa") as ipa_mock,
        ):
            rc = github_ios_ci.main(["--trigger-templates", "--out-dir", str(out_root)])
            self.assertEqual(rc, 0)
            self.assertEqual(tpl_mock.call_args.kwargs["timeout_seconds"], 5400)

            rc_override = github_ios_ci.main(["--trigger-templates", "--timeout", "1800", "--out-dir", str(out_root)])
            self.assertEqual(rc_override, 0)
            self.assertEqual(tpl_mock.call_args.kwargs["timeout_seconds"], 1800)

            fake_ipa = out_root / "fake.ipa"
            out_root.mkdir(parents=True, exist_ok=True)
            fake_ipa.write_bytes(b"ipa")
            try:
                ipa_mock.return_value = (fake_ipa, 202)
                rc_ipa = github_ios_ci.main(["--trigger", "--out-dir", str(out_root)])
                self.assertEqual(rc_ipa, 0)
                self.assertEqual(ipa_mock.call_args.kwargs["timeout_seconds"], 3600)
            finally:
                if fake_ipa.exists():
                    fake_ipa.unlink()

    def test_dotnet_subprocess_env_overrides_stale_dotnet_root_and_normalizes_paths(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            dn8_dir = root / "dotnet8"
            dn9_dir = root / "dotnet9"
            dn8_dir.mkdir()
            dn9_dir.mkdir()
            dn9_bin = dn9_dir / ("dotnet.exe" if os.name == "nt" else "dotnet")
            dn9_bin.write_bytes(b"stub")

            captured_env: dict[str, str] = {}

            def fake_run(cmd: list[str], **kwargs: object) -> subprocess.CompletedProcess[str]:
                captured_env.update(kwargs["env"])  # type: ignore[arg-type]
                return subprocess.CompletedProcess(cmd, 0, stdout="9.0.300 [sdk]\n", stderr="")

            with mock.patch.dict(os.environ, {"DOTNET_ROOT": str(dn8_dir)}, clear=False):
                versions, err = toolchain_env.dotnet_sdk_versions(str(dn9_bin), runner=fake_run)
                self.assertEqual(err, "")
                self.assertEqual(versions, ["9.0.300"])
                self.assertEqual(Path(captured_env["DOTNET_ROOT"]).resolve(), dn9_dir.resolve())

                with mock.patch.object(env_check.subprocess, "run", return_value=subprocess.CompletedProcess(["dotnet"], 0, stdout="android 9.0\n", stderr="")) as wl_run:
                    workloads, werr = env_check.dotnet_workloads(str(dn9_bin))
                    self.assertEqual(werr, "")
                    self.assertIn("android", workloads)
                    self.assertEqual(
                        Path(wl_run.call_args.kwargs["env"]["DOTNET_ROOT"]).resolve(),
                        dn9_dir.resolve(),
                    )

            sdk_dir = root / "AndroidSdk"
            (sdk_dir / "platform-tools").mkdir(parents=True)
            (sdk_dir / "build-tools/36.1.0").mkdir(parents=True)
            (sdk_dir / "platforms/android-36").mkdir(parents=True)
            jdk_bin = root / "jdk17/bin"
            jdk_bin.mkdir(parents=True)
            java_exe = jdk_bin / ("java.exe" if os.name == "nt" else "java")
            keytool_exe = jdk_bin / ("keytool.exe" if os.name == "nt" else "keytool")
            java_exe.write_bytes(b"stub")
            keytool_exe.write_bytes(b"stub")

            sdk_env_val = toolchain_env.to_bash_path(sdk_dir) if os.name == "nt" else str(sdk_dir)
            jdk_env_val = toolchain_env.to_bash_path(root / "jdk17") if os.name == "nt" else str(root / "jdk17")
            with mock.patch.dict(
                os.environ,
                {"ANDROID_HOME": sdk_env_val, "ANDROID_SDK_ROOT": "", "JAVA_HOME": jdk_env_val},
                clear=False,
            ):
                self.assertEqual(Path(env_check.find_android_sdk() or "").resolve(), sdk_dir.resolve())
                self.assertEqual(Path(env_check.find_jdk_tool("java") or "").resolve(), java_exe.resolve())

            (root / "tools").mkdir()
            (root / "tools/local.env.sh").write_text(
                f'export ANDROID_HOME="{sdk_env_val}"\nexport JAVA_HOME="{jdk_env_val}"\n',
                encoding="utf-8",
            )
            with mock.patch.dict(
                os.environ,
                {"ANDROID_HOME": "", "ANDROID_SDK_ROOT": "", "JAVA_HOME": ""},
                clear=False,
            ):
                self.assertEqual(
                    Path(env_check.find_android_sdk(root) or "").resolve(),
                    sdk_dir.resolve(),
                )
                self.assertEqual(
                    Path(env_check.find_jdk_tool("keytool", root) or "").resolve(),
                    keytool_exe.resolve(),
                )

    def test_find_jdk_tool_falls_back_to_gradle_env_jbr_and_scan_roots(self) -> None:
        from release import android_packager

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            exe_name = "java.exe" if os.name == "nt" else "java"
            kt_name = "keytool.exe" if os.name == "nt" else "keytool"

            gradle_jdk = root / "gradle_jdk"
            (gradle_jdk / "bin").mkdir(parents=True)
            (gradle_jdk / "bin" / exe_name).write_bytes(b"")
            (gradle_jdk / "bin" / kt_name).write_bytes(b"")

            jbr_root = root / "Android/Android Studio/jbr"
            (jbr_root / "bin").mkdir(parents=True)
            (jbr_root / "bin" / exe_name).write_bytes(b"")
            (jbr_root / "bin" / kt_name).write_bytes(b"")

            vendor_root = root / "Java/jdk-21"
            (vendor_root / "bin").mkdir(parents=True)
            (vendor_root / "bin" / kt_name).write_bytes(b"")
            (vendor_root / "bin" / exe_name).write_bytes(b"")

            clean_env = {
                "GRADLE_JAVA_HOME": "",
                "JAVA_HOME": "",
                "ProgramFiles": str(root),
                "ProgramW6432": "",
                "LOCALAPPDATA": "",
                "PATH": "",
            }
            with (
                mock.patch.dict(os.environ, clean_env, clear=True),
                mock.patch.object(env_check, "godot_editor_setting", return_value=None),
                mock.patch.object(toolchain_env, "parse_local_env_sh", return_value={}),
                mock.patch.object(
                    env_check,
                    "_jdk_scan_roots",
                    return_value=[root / "Java", root / "Android/Android Studio/jbr"],
                ),
            ):
                # Missing JAVA_HOME: ProgramFiles vendor scan finds jdk-21 even without java on PATH.
                self.assertEqual(
                    Path(env_check.find_jdk_tool("java", root) or "").resolve(),
                    (vendor_root / "bin" / exe_name).resolve(),
                )

                # GRADLE_JAVA_HOME takes priority and supplies keytool.
                os.environ["GRADLE_JAVA_HOME"] = str(gradle_jdk)
                self.assertEqual(
                    Path(env_check.find_jdk_tool("keytool", root) or "").resolve(),
                    (gradle_jdk / "bin" / kt_name).resolve(),
                )

                # Stale GRADLE_JAVA_HOME falls through to other candidates instead of returning None.
                os.environ["GRADLE_JAVA_HOME"] = str(root / "nonexistent_jdk")
                self.assertEqual(
                    Path(env_check.find_jdk_tool("java", root) or "").resolve(),
                    (vendor_root / "bin" / exe_name).resolve(),
                )

                # Stale GRADLE_JAVA_HOME falls through to jbr when vendor scan is absent.
                for tool_file in ("java" + (".exe" if os.name == "nt" else ""), "keytool" + (".exe" if os.name == "nt" else "")):
                    (vendor_root / "bin" / tool_file).unlink()
                self.assertEqual(
                    Path(env_check.find_jdk_tool("java", root) or "").resolve(),
                    (jbr_root / "bin" / exe_name).resolve(),
                )

            # find_gradle_java_home and find_jdk_tool draw from the same candidate list.
            self.assertIn("env_check.jdk_home_candidates", (Path(android_packager.__file__).read_text(encoding="utf-8")))

    def test_env_check_android_prefers_dotnet9_and_reports_plugin_sdk(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "godot").mkdir(parents=True)
            (root / "godot/export_presets.cfg").write_text(
                '[preset.0]\nname="Windows Desktop"\nexclude_filter="mobile_data/*"\n\n'
                '[preset.1]\nname="Android"\nplatform="Android"\n\n'
                '[preset.1.options]\narchitectures/arm64-v8a=true\n',
                encoding="utf-8",
            )
            tpl_dir = root / "4.7.2.stable.mono"
            tpl_dir.mkdir()
            for fname in env_check.REQUIRED_MONO_TEMPLATES["android"]:
                (tpl_dir / fname).write_bytes(b"tpl")
            custom_android = root / "work/out/templates/android/android_release.apk"
            custom_android.parent.mkdir(parents=True)
            custom_android.write_bytes(b"custom")

            sdk_dir = root / "sdk"
            (sdk_dir / "platform-tools").mkdir(parents=True)
            (sdk_dir / "build-tools/36.1.0").mkdir(parents=True)

            with (
                mock.patch.object(env_check, "find_godot_bin", return_value="/fake/godot"),
                mock.patch.object(env_check, "godot_templates_dir", return_value=tpl_dir),
                mock.patch.object(env_check, "find_dotnet_bin", return_value="/fake/dotnet8/dotnet"),
                mock.patch.object(env_check.toolchain_env, "find_dotnet_by_major", return_value=("/fake/dotnet9/dotnet", ["9.0.321"])),
                mock.patch.object(env_check, "dotnet_sdk_versions", return_value=(["9.0.321"], "")),
                mock.patch.object(env_check, "dotnet_workloads", return_value=({"android"}, "")),
                mock.patch.object(env_check, "find_jdk_tool", return_value="/fake/jdk/bin/java"),
                mock.patch.object(env_check, "find_android_sdk", return_value=str(sdk_dir)),
            ):
                rows_warn, blockers_warn = env_check.check_environment(root, target="android")
                self.assertEqual(blockers_warn, 0)
                status_map = {label: (status, detail) for status, label, detail in rows_warn}
                self.assertEqual(status_map["dotnet"][1], "/fake/dotnet9/dotnet")
                self.assertEqual(status_map["dotnet_sdk:android"][0], "OK")
                self.assertEqual(status_map["android_sdk:plugin"][0], "WARN")
                self.assertEqual(status_map["custom_template:android"][0], "OK")

                (sdk_dir / "platforms/android-36").mkdir(parents=True)
                rows_ok, blockers_ok = env_check.check_environment(root, target="android")
                self.assertEqual(blockers_ok, 0)
                ok_map = {label: (status, detail) for status, label, detail in rows_ok}
                self.assertEqual(ok_map["android_sdk:plugin"][0], "OK")

                custom_android.unlink()
                rows_no_custom, blockers_no_custom = env_check.check_environment(root, target="android")
                no_custom_map = {label: (status, detail) for status, label, detail in rows_no_custom}
                self.assertEqual(no_custom_map["custom_template:android"][0], "MISSING")
                self.assertGreater(blockers_no_custom, 0)

    def test_ci_workflow_and_converter_unittest_discovery(self) -> None:
        oracle_test = (REPO_ROOT / "converter/tests/test_oracle_trace.py").read_text(encoding="utf-8")
        self.assertNotIn("import pytest", oracle_test)
        self.assertIn("unittest.TestCase", oracle_test)

        ci_yml = (REPO_ROOT / ".github/workflows/ci.yml").read_text(encoding="utf-8")
        self.assertIn('discover -s tools/mobile -p "test_*.py"', ci_yml)
        self.assertIn('discover -s tools -p "test_*.py"', ci_yml)
        self.assertIn('discover -s converter/tests -p "test_*.py"', ci_yml)

    def test_rayburst_extension_api_download_redirect_and_fallback(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            rb_dl_dir = root / "rayburst_downloads"
            rb_dl_dir.mkdir(parents=True)
            artifact_bytes = b"PK\x03\x04rayburst-test-payload-0.1.1"
            state: dict[str, object] = {"ext_action": "added", "add_urls": [], "last_task_name": ""}

            class Handler(http.server.BaseHTTPRequestHandler):
                def log_message(self, format: str, *args: object) -> None:
                    return

                def do_GET(self) -> None:  # noqa: N802
                    if self.path == "/downloads/capabilities":
                        if self.headers.get("Authorization") != "Bearer test-rb-secret":
                            self.send_response(401)
                            self.end_headers()
                            return
                        body = json.dumps({"product": "rayburst", "protocolVersion": 3}).encode("utf-8")
                        self.send_response(200)
                        self.send_header("Content-Type", "application/json")
                        self.send_header("Content-Length", str(len(body)))
                        self.end_headers()
                        self.wfile.write(body)
                        return
                    if self.path == "/tasks":
                        task_name = str(state["last_task_name"])
                        tasks = (
                            [{"gid": "gid-1", "name": task_name, "status": "complete"}]
                            if task_name
                            else []
                        )
                        body = json.dumps({"tasks": tasks}).encode("utf-8")
                        self.send_response(200)
                        self.send_header("Content-Type", "application/json")
                        self.send_header("Content-Length", str(len(body)))
                        self.end_headers()
                        self.wfile.write(body)
                        return
                    if self.path == "/gh/archive.zip":
                        self.send_response(302)
                        self.send_header("Location", f"http://127.0.0.1:{self.server.server_port}/blob/artifact.zip")
                        self.end_headers()
                        return
                    if self.path == "/blob/artifact.zip":
                        self.send_response(200)
                        self.send_header("Content-Length", str(len(artifact_bytes)))
                        self.end_headers()
                        self.wfile.write(artifact_bytes)
                        return
                    self.send_response(404)
                    self.end_headers()

                def do_POST(self) -> None:  # noqa: N802
                    if self.path == "/add":
                        if self.headers.get("Authorization") != "Bearer test-rb-secret":
                            self.send_response(401)
                            self.end_headers()
                            return
                        length = int(self.headers.get("Content-Length") or "0")
                        payload = json.loads(self.rfile.read(length).decode("utf-8"))
                        urls = state["add_urls"]
                        assert isinstance(urls, list)
                        urls.append(payload["url"])
                        fname = str(payload["filename"])
                        action = str(state["ext_action"])
                        if action == "added":
                            state["last_task_name"] = fname
                            (rb_dl_dir / fname).write_bytes(artifact_bytes)
                            resp = {"action": "added", "gid": "gid-1"}
                        else:
                            resp = {"action": action, "gid": ""}
                        body = json.dumps(resp).encode("utf-8")
                        self.send_response(200)
                        self.send_header("Content-Type", "application/json")
                        self.send_header("Content-Length", str(len(body)))
                        self.end_headers()
                        self.wfile.write(body)
                        return
                    self.send_response(404)
                    self.end_headers()

            server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
            port = server.server_port
            t = threading.Thread(target=server.serve_forever, daemon=True)
            t.start()
            try:
                with (
                    mock.patch.object(github_ios_ci, "_current_windows_user", return_value="fixture"),
                    mock.patch.object(github_ios_ci.subprocess, "run", return_value=subprocess.CompletedProcess(["icacls.exe"], 0)),
                ):
                    github_ios_ci.save_local_rayburst_config(
                        root,
                        secret="test-rb-secret",
                        port=port,
                        rpc_port=port + 1,
                        download_dir=str(rb_dl_dir),
                        enabled=True,
                    )
                rb_cfg = github_ios_ci.resolve_rayburst_config(root)
                self.assertTrue(rb_cfg.has_credentials)
                self.assertEqual(rb_cfg.download_dir, str(rb_dl_dir))
                info = github_ios_ci.inspect_rayburst(root)
                self.assertTrue(info["reachable"])

                client = github_ios_ci.GitHubActionsClient(
                    "owner/repo",
                    "gh-tok",
                    max_attempts=1,
                    retry_base_delay=0.0,
                    rayburst=github_ios_ci.RayBurstDownloader(rb_cfg),
                )
                dest1 = root / "out1/LWSMF-0.1.1-ios-arm64-run1.zip"
                dest1.parent.mkdir(parents=True)
                client.download_file(f"http://127.0.0.1:{port}/gh/archive.zip", dest1)
                self.assertEqual(dest1.read_bytes(), artifact_bytes)
                self.assertEqual(
                    state["add_urls"],
                    [f"http://127.0.0.1:{port}/blob/artifact.zip"],
                )

                # If user cancels or RayBurst declines, fall back transparently to built-in HTTP.
                state["ext_action"] = "cancelled"
                dest2 = root / "out2/LWSMF-0.1.1-ios-arm64-run2.zip"
                dest2.parent.mkdir(parents=True)
                with mock.patch("sys.stderr", new=io.StringIO()):
                    client.download_file(f"http://127.0.0.1:{port}/gh/archive.zip", dest2)
                self.assertEqual(dest2.read_bytes(), artifact_bytes)

                disabled = github_ios_ci.resolve_rayburst_config(root, disable=True)
                self.assertFalse(disabled.enabled)
                self.assertFalse(disabled.has_credentials)
            finally:
                server.shutdown()
                server.server_close()

    def test_run_godot_test_user_dir_isolation_and_cleanup(self) -> None:
        import run_godot_test

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            base_env = {
                "APPDATA": "/host/appdata",
                "LOCALAPPDATA": "/host/localappdata",
                "XDG_DATA_HOME": "/host/xdg_data",
                "XDG_CONFIG_HOME": "/host/xdg_cfg",
                "XDG_CACHE_HOME": "/host/xdg_cache",
                "HOME": "/host/home",
                "USERPROFILE": "/host/home",
                "WOLF_LIVE_RNG": "1",
            }
            iso = run_godot_test.prepare_isolated_user_env(root, base_env)
            for key in ("APPDATA", "LOCALAPPDATA", "XDG_DATA_HOME", "XDG_CONFIG_HOME", "XDG_CACHE_HOME", "HOME", "USERPROFILE"):
                self.assertTrue(Path(iso[key]).resolve().is_relative_to(root.resolve()), (key, iso[key]))
            self.assertNotIn("WOLF_LIVE_RNG", iso)
            self.assertIn("NUGET_PACKAGES", iso)

            seen_temp_dirs: list[Path] = []

            def fake_stream(cmd: list[str], *, env: dict[str, str], **kwargs: object) -> tuple[int, list[str], str | None]:
                seen_temp_dirs.append(Path(env["APPDATA"]).parent)
                self.assertNotIn("WOLF_LIVE_RNG", env)
                return 0, ["TEST_OK"], None

            with (
                mock.patch.object(run_godot_test, "_find_godot", return_value="godot"),
                mock.patch.object(run_godot_test, "_stream_run", side_effect=fake_stream),
            ):
                rc = run_godot_test.main(["--no-check-only", "--quiet-pass", "res://tests_gd/Fake.tscn"])
                self.assertEqual(rc, 0)
                self.assertEqual(len(seen_temp_dirs), 1)
                self.assertFalse(seen_temp_dirs[0].exists())

                err_buf = io.StringIO()
                with mock.patch("sys.stderr", err_buf):
                    rc_keep = run_godot_test.main(["--no-check-only", "--quiet-pass", "--keep-temp", "res://tests_gd/Fake.tscn"])
                self.assertEqual(rc_keep, 0)
                kept_dir = seen_temp_dirs[1]
                try:
                    self.assertTrue(kept_dir.exists())
                    self.assertIn(f"RUN_GODOT_TEST_TEMP={kept_dir}", err_buf.getvalue())
                finally:
                    import shutil
                    shutil.rmtree(kept_dir, ignore_errors=True)

    def test_release_audit_scans_player_guide_and_docs(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "docs").mkdir(parents=True)
            win_home = "C:" + "/Users/" + "alice/secret"
            (root / "PLAYER_GUIDE.md").write_text(f"Path: {win_home}\n", encoding="utf-8")
            (root / "docs/notes.md").write_text(f"Doc: {win_home}\n", encoding="utf-8")
            leaks = release_audit.repo_scan(root)
            self.assertTrue(any("PLAYER_GUIDE.md" in e for e in leaks), leaks)
            self.assertTrue(any("docs/notes.md" in e for e in leaks), leaks)

    def test_postprocess_android_apk_requires_password_for_release_keystores(self) -> None:
        import postprocess_android_apk

        with tempfile.TemporaryDirectory() as tmp:
            t = Path(tmp)
            apk = t / "a.apk"
            ks = t / "release.keystore"
            apk.write_bytes(b"")
            ks.write_bytes(b"")
            with mock.patch.dict(os.environ, {}, clear=True):
                with mock.patch("sys.stderr", new=io.StringIO()):
                    with self.assertRaises(SystemExit) as ctx:
                        postprocess_android_apk.main([str(apk), "--keystore", str(ks)])
                self.assertNotEqual(ctx.exception.code, 0)

                with mock.patch("sys.stderr", new=io.StringIO()):
                    with self.assertRaises(SystemExit) as ctx_debug_flag:
                        postprocess_android_apk.main([str(apk), "--keystore", str(ks), "--debug-keystore"])
                self.assertNotEqual(ctx_debug_flag.exception.code, 0)

            with (
                mock.patch.dict(os.environ, {"LWSMF_ANDROID_KS_PASS": "android"}, clear=True),
                mock.patch.object(postprocess_android_apk, "find_build_tools", return_value=(t / "zipalign", t / "apksigner.jar")),
                mock.patch.object(postprocess_android_apk, "find_java", return_value="java"),
                mock.patch.object(postprocess_android_apk, "postprocess", return_value=0) as pp_mock,
            ):
                rc = postprocess_android_apk.main([str(apk), "--keystore", str(ks)])
                self.assertEqual(rc, 0)
                self.assertEqual(pp_mock.call_args.kwargs["ks_pass"], "android")

    def test_github_ios_ci_sanitizes_ext_filename_and_tightens_acl(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            dl_dir = root / "dl"
            dl_dir.mkdir()
            (root / "outside.bin").write_bytes(b"secret")
            (dl_dir / "safe.bin").write_bytes(b"ok")
            cfg = github_ios_ci.RayBurstConfig(secret="s", download_dir=str(dl_dir))
            dl = github_ios_ci.RayBurstDownloader(cfg)
            self.assertIsNone(dl._resolve_completed_ext_file({"name": "../outside.bin"}, "missing.bin"))
            self.assertIsNone(dl._resolve_completed_ext_file({"name": "..\\outside.bin"}, "missing.bin"))
            found = dl._resolve_completed_ext_file({"name": "../../safe.bin"}, "missing.bin")
            self.assertEqual(found, dl_dir / "safe.bin")

            with mock.patch.object(
                github_ios_ci.subprocess,
                "run",
                return_value=subprocess.CompletedProcess(["icacls.exe"], 0),
            ) as run_mock:
                github_ios_ci.save_local_github_token(root, "tok_abc")
                if os.name == "nt":
                    self.assertTrue(
                        any("icacls.exe" in (call.args[0][0] if call.args else "") for call in run_mock.call_args_list),
                        run_mock.call_args_list,
                    )
            self.assertEqual((root / "work/out/github_token.txt").read_text(encoding="utf-8").strip(), "tok_abc")

    def test_github_ios_ci_acl_fail_closed_loopback_and_rpc_bounds(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            out_dir = root / "work/out"
            out_dir.mkdir(parents=True)
            cfg_file = out_dir / "rayburst.json"
            cfg_file.write_text(json.dumps({"host": "evil.example.com"}), encoding="utf-8")
            with self.assertRaises(github_ios_ci.GitHubCIError):
                github_ios_ci.resolve_rayburst_config(root)
            with self.assertRaises(github_ios_ci.GitHubCIError):
                github_ios_ci.RayBurstDownloader(github_ios_ci.RayBurstConfig(host="192.168.1.50"))

            if os.name == "nt":
                with mock.patch.object(
                    github_ios_ci.subprocess,
                    "run",
                    return_value=subprocess.CompletedProcess(["icacls.exe"], 5),
                ):
                    with self.assertRaises(github_ios_ci.GitHubCIError):
                        github_ios_ci._write_restricted_text_file(out_dir / "secret.txt", "tok")
                self.assertFalse((out_dir / "secret.txt").exists())
                self.assertEqual(list(out_dir.glob(".secret.txt.*.tmp")), [])

                with mock.patch.object(github_ios_ci, "_current_windows_user", return_value=""):
                    with self.assertRaises(github_ios_ci.GitHubCIError):
                        github_ios_ci._write_restricted_text_file(out_dir / "secret2.txt", "tok")
                self.assertFalse((out_dir / "secret2.txt").exists())

            dl_dir = root / "dl"
            dl_dir.mkdir()
            outside = root / "outside.bin"
            outside.write_bytes(b"secret")
            dl = github_ios_ci.RayBurstDownloader(
                github_ios_ci.RayBurstConfig(rpc_secret="rpc", download_dir=str(dl_dir))
            )
            dest = root / "dest/out.zip"
            dest.parent.mkdir()
            with mock.patch.object(
                dl,
                "_rpc_call",
                side_effect=[
                    "gid-1",
                    {"status": "complete", "files": [{"path": str(outside)}]},
                ],
            ):
                with self.assertRaises(github_ios_ci.GitHubCIError):
                    dl._download_via_rpc("http://127.0.0.1/a.zip", dest)
            self.assertTrue(outside.exists())

    def test_run_godot_headless_and_visual_regression_isolation(self) -> None:
        import run_godot_headless
        import visual_regression

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            base_env = {
                "APPDATA": "/host/appdata",
                "LOCALAPPDATA": "/host/localappdata",
                "XDG_DATA_HOME": "/host/xdg_data",
                "XDG_CONFIG_HOME": "/host/xdg_cfg",
                "XDG_CACHE_HOME": "/host/xdg_cache",
                "HOME": "/host/home",
                "USERPROFILE": "/host/home",
                "WOLF_LIVE_RNG": "1",
            }
            iso = run_godot_headless._prepare_isolated_config(root, base_env, preserve_templates=False)
            for key in ("APPDATA", "LOCALAPPDATA", "XDG_DATA_HOME", "XDG_CONFIG_HOME", "XDG_CACHE_HOME", "HOME", "USERPROFILE"):
                self.assertTrue(Path(iso[key]).resolve().is_relative_to(root.resolve()), (key, iso[key]))
            self.assertNotIn("WOLF_LIVE_RNG", iso)

            fake_proc = mock.Mock()
            fake_proc.stdout = io.StringIO("")
            fake_proc.poll.return_value = None
            with (
                mock.patch.object(run_godot_headless.subprocess, "Popen", return_value=fake_proc),
                mock.patch.object(run_godot_headless.run_godot_test, "_kill_process_tree") as kill_mock,
            ):
                fake_proc_q_err = KeyboardInterrupt()
                with mock.patch.object(run_godot_headless.queue.Queue, "get", side_effect=fake_proc_q_err):
                    with self.assertRaises(KeyboardInterrupt):
                        run_godot_headless._run_with_teardown_guard(
                            ["godot"],
                            env=iso,
                            mode="export",
                            timeout_sec=10.0,
                            shutdown_grace_sec=5.0,
                            expect_files=[],
                            quiet=True,
                        )
                kill_mock.assert_called_once_with(fake_proc)

            seen_env: dict[str, str] = {}
            seen_cmds: list[list[str]] = []

            def _record_and_capture(cmd: list[str], **kwargs: object) -> None:
                seen_cmds.append(list(cmd))
                seen_env.update(kwargs["env"])  # type: ignore[arg-type]
                out_dir = Path(seen_env["LWsmf_VISUAL_OUT"])
                from PIL import Image

                Image.new("RGB", (16, 16), (0, 0, 0)).save(out_dir / "01_title_menu.png")

            class _FakeProc:
                pid = 1234
                returncode = 0

                def __init__(self, *, text: bool) -> None:
                    self._text = text

                def poll(self) -> int:
                    return 0

                def communicate(self, timeout: float | None = None) -> tuple[str | bytes, str | bytes]:
                    _ = timeout
                    if self._text:
                        return "VISUAL_REGRESSION_CAPTURE_OK\n", ""
                    return b"VISUAL_REGRESSION_CAPTURE_OK\n", b""

                def __enter__(self) -> "_FakeProc":
                    return self

                def __exit__(self, *_args: object) -> None:
                    return None

            def fake_subproc_popen(cmd: list[str], **kwargs: object) -> _FakeProc:
                _record_and_capture(cmd, **kwargs)
                return _FakeProc(text=bool(kwargs.get("text", False) or kwargs.get("universal_newlines", False)))

            def fake_subproc_run(cmd: list[str], **kwargs: object) -> subprocess.CompletedProcess[str]:
                _record_and_capture(cmd, **kwargs)
                return subprocess.CompletedProcess(cmd, 0, stdout="VISUAL_REGRESSION_CAPTURE_OK\n", stderr="")

            with (
                mock.patch.dict(os.environ, base_env, clear=False),
                mock.patch.object(visual_regression, "find_godot", return_value="godot"),
                mock.patch.object(visual_regression, "find_retail_save_dir", return_value=None),
                mock.patch.object(visual_regression.subprocess, "Popen", side_effect=fake_subproc_popen),
                mock.patch.object(visual_regression.subprocess, "run", side_effect=fake_subproc_run),
            ):
                rc = visual_regression.main(["--out-dir", str(root / "vis_out")])
            self.assertEqual(rc, 0)
            self.assertEqual(len(seen_cmds), 1)
            self.assertNotEqual(Path(seen_env["LWsmf_VISUAL_OUT"]), root / "vis_out")
            self.assertTrue((root / "vis_out/01_title_menu.png").is_file())
            self.assertNotIn("WOLF_LIVE_RNG", seen_env)
            for key in ("APPDATA", "LOCALAPPDATA", "XDG_DATA_HOME", "XDG_CONFIG_HOME", "XDG_CACHE_HOME", "HOME", "USERPROFILE"):
                self.assertNotEqual(seen_env[key], base_env[key])

    def test_extract_ipa_and_download_verify_sha256sums_and_artifact_digest(self) -> None:
        import hashlib
        import zipfile

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            ipa_src = root / "LWSMF-0.1.2-ios-arm64.ipa"
            with zipfile.ZipFile(ipa_src, "w") as zf:
                zf.writestr("Payload/Lwsmf.app/Info.plist", b"plist")
            ipa_bytes = ipa_src.read_bytes()
            ipa_sha = hashlib.sha256(ipa_bytes).hexdigest()

            art_ok = root / "art_ok.zip"
            with zipfile.ZipFile(art_ok, "w") as zf:
                zf.writestr("LWSMF-0.1.2-ios-arm64.ipa", ipa_bytes)
                zf.writestr("SHA256SUMS.txt", f"{ipa_sha}  LWSMF-0.1.2-ios-arm64.ipa\n")
            art_ok_sha = hashlib.sha256(art_ok.read_bytes()).hexdigest()

            out_ok = root / "out_ok"
            extracted = github_ios_ci.extract_ipa_from_artifact_zip(
                art_ok, out_ok, expected_digest=f"sha256:{art_ok_sha}"
            )
            self.assertEqual(extracted.read_bytes(), ipa_bytes)
            self.assertTrue((out_ok / "SHA256SUMS.txt").is_file())

            # Wrong artifact digest is rejected before any file is committed to out_dir.
            out_bad_digest = root / "out_bad_digest"
            with self.assertRaises(github_ios_ci.GitHubCIError):
                github_ios_ci.extract_ipa_from_artifact_zip(
                    art_ok, out_bad_digest, expected_digest=f"sha256:{'0' * 64}"
                )
            self.assertFalse((out_bad_digest / "LWSMF-0.1.2-ios-arm64.ipa").exists())

            # Unsupported or malformed artifact digest fails closed.
            for bad_digest in ("sha512:" + "a" * 128, "sha256:not-hex"):
                with self.assertRaises(github_ios_ci.GitHubCIError):
                    github_ios_ci.extract_ipa_from_artifact_zip(
                        art_ok, root / "out_fmt", expected_digest=bad_digest
                    )

            # Mismatched SHA256SUMS.txt entry rejects extraction and cleans up temp files.
            art_bad_sum = root / "art_bad_sum.zip"
            with zipfile.ZipFile(art_bad_sum, "w") as zf:
                zf.writestr("LWSMF-0.1.2-ios-arm64.ipa", ipa_bytes)
                zf.writestr("SHA256SUMS.txt", f"{'f' * 64}  LWSMF-0.1.2-ios-arm64.ipa\n")
            out_bad_sum = root / "out_bad_sum"
            with self.assertRaises(github_ios_ci.GitHubCIError):
                github_ios_ci.extract_ipa_from_artifact_zip(art_bad_sum, out_bad_sum)
            self.assertFalse((out_bad_sum / "LWSMF-0.1.2-ios-arm64.ipa").exists())
            self.assertEqual(list(out_bad_sum.glob(".*.tmp")), [])

            # Missing SHA256SUMS.txt fails closed.
            art_no_sum = root / "art_no_sum.zip"
            with zipfile.ZipFile(art_no_sum, "w") as zf:
                zf.writestr("LWSMF-0.1.2-ios-arm64.ipa", ipa_bytes)
            with self.assertRaises(github_ios_ci.GitHubCIError):
                github_ios_ci.extract_ipa_from_artifact_zip(art_no_sum, root / "out_no_sum")

            # download_run_ipa enforces API metadata digest end-to-end.
            fake_client = mock.Mock()
            fake_client.download_file.side_effect = lambda _url, dst: dst.write_bytes(art_ok.read_bytes())
            art_meta_ok = {
                "name": "LWSMF-0.1.2-ios-arm64",
                "archive_download_url": "https://example.invalid/art.zip",
                "size_in_bytes": len(art_ok.read_bytes()),
                "digest": f"sha256:{art_ok_sha}",
            }
            with mock.patch.object(github_ios_ci.ios_inject_data, "validate_custom_engine_ipa", return_value=[]):
                got = github_ios_ci.download_run_ipa(
                    fake_client, 77, "0.1.2", root / "dl_ok", artifacts=[art_meta_ok]
                )
            self.assertEqual(got.read_bytes(), ipa_bytes)

            art_meta_bad = dict(art_meta_ok, digest=f"sha256:{'1' * 64}")
            with self.assertRaises(github_ios_ci.GitHubCIError):
                github_ios_ci.download_run_ipa(
                    fake_client, 77, "0.1.2", root / "dl_bad", artifacts=[art_meta_bad]
                )

    def test_matching_artifact_label_cannot_publish_a_different_ipa_version(self) -> None:
        import zipfile

        def download(_url, dest):
            with zipfile.ZipFile(dest, "w") as archive:
                archive.writestr("LWSMF-1.0.1-ios-arm64.ipa", b"unexpected version")

        client = mock.Mock()
        client.download_file.side_effect = download
        client.list_run_artifacts.return_value = [
            {"name": "LWSMF-1.0.0-ios-arm64", "archive_download_url": "https://example.invalid/ipa.zip"}
        ]
        with tempfile.TemporaryDirectory() as tmp:
            out = Path(tmp)
            with self.assertRaisesRegex(github_ios_ci.GitHubCIError, "LWSMF-1.0.0-ios-arm64.ipa"):
                github_ios_ci.download_run_ipa(client, 34, "1.0.0", out)
            self.assertEqual(list(out.iterdir()), [])

    def test_dispatch_uses_returned_id_even_with_concurrent_runs_on_same_branch(self) -> None:
        client = github_ios_ci.GitHubActionsClient("owner/repo", None)
        response = {"workflow_run_id": 202, "html_url": "https://example.invalid/run/202"}
        with (
            mock.patch.object(client, "canonicalize_repo"),
            mock.patch.object(client, "request_json", return_value=(200, response)) as request,
            mock.patch.object(client, "list_workflow_runs", side_effect=[
                [{"id": 200}],
                [{"id": 203, "head_branch": "main", "inputs": {"version": "1.2.3"}}],
            ]) as runs,
        ):
            result = github_ios_ci.dispatch_ios_ipa_run(client, "main", "1.2.3")
        self.assertEqual(result, (202, response["html_url"]))
        self.assertEqual(runs.call_count, 1)
        request.assert_called_once_with(
            "POST", "/repos/owner/repo/actions/workflows/ios-unsigned.yml/dispatches",
            {"ref": "main", "inputs": {"version": "1.2.3"}, "return_run_details": True},
        )

    def test_legacy_dispatch_matches_branch_and_all_requested_inputs(self) -> None:
        for inputs, wrong in (
            ({"version": "1.2.3"}, {"version": "1.2.30"}),
            ({"platform": "ios"}, {"platform": "all"}),
        ):
            client = mock.Mock(repo="owner/repo")
            client.list_workflow_runs.side_effect = [
                [{"id": 80}],
                [
                    {"id": 80, "head_branch": "main", "inputs": inputs},
                    {"id": 84, "head_branch": "other", "inputs": inputs},
                    {"id": 83, "head_branch": "main", "inputs": wrong},
                    {"id": 82, "head_branch": "main", "inputs": inputs, "event": "push"},
                    {"id": 81, "head_branch": "main", "inputs": inputs},
                ],
            ]
            rid, _, _ = github_ios_ci._register_dispatched_run(
                client, "build.yml", ref="refs/heads/main", expected_inputs=inputs,
                dispatch_fn=lambda: None, poll_interval=0,
            )
            self.assertEqual(rid, 81)

    def test_legacy_dispatch_rejects_ambiguous_and_unverifiable_runs(self) -> None:
        run = {"id": 101, "head_branch": "main", "inputs": {"version": "1.0.0"}}
        for candidates in ([run, dict(run, id=102)], [{"id": 103, "head_branch": "main"}]):
            client = mock.Mock(repo="owner/repo")
            client.dispatch_workflow.return_value = None
            client.list_workflow_runs.side_effect = [[], candidates]
            with self.assertRaisesRegex(github_ios_ci.GitHubCIError, "unique"):
                github_ios_ci.dispatch_ios_ipa_run(client, "main", "1.0.0", poll_interval=0)
            client.download_file.assert_not_called()

    def test_run_metadata_mismatch_stops_before_download(self) -> None:
        current = {"id": 51, "status": "completed", "conclusion": "success",
                   "head_branch": "main", "inputs": {"version": "1.0.0"}}
        for change in ({"id": 52}, {"head_branch": "dev"}, {"inputs": {"version": "1.0.1"}}):
            client = mock.Mock(repo="owner/repo")
            client.list_workflow_runs.return_value = []
            client.dispatch_workflow.return_value = {"workflow_run_id": 51}
            client.request_json.return_value = (200, {**current, **change})
            with tempfile.TemporaryDirectory() as tmp, self.assertRaisesRegex(github_ios_ci.GitHubCIError, "match"):
                github_ios_ci.trigger_and_download_ios_ipa(client, "main", "1.0.0", Path(tmp))
            client.list_run_artifacts.assert_not_called()
            client.download_file.assert_not_called()

    def test_template_download_checks_digest_before_any_extraction(self) -> None:
        client = mock.Mock()
        client.download_file.side_effect = lambda _url, path: path.write_bytes(b"invalid archive")
        for digest in (None, " ", "sha256:" + "0" * 64, "sha512:" + "0" * 128):
            art = {"name": github_ios_ci.CUSTOM_TEMPLATE_ARTIFACTS["android"][0],
                   "archive_download_url": "https://example.invalid/template.zip"}
            if digest is not None:
                art["digest"] = digest
            with (
                self.subTest(digest=digest),
                tempfile.TemporaryDirectory() as tmp,
                mock.patch.object(github_ios_ci, "extract_template_from_artifact_zip") as extract,
            ):
                with self.assertRaisesRegex(github_ios_ci.GitHubCIError, "digest"):
                    github_ios_ci.download_custom_templates(client, 99, Path(tmp), ("android",), artifacts=[art])
                extract.assert_not_called()
                self.assertEqual(list(Path(tmp).iterdir()), [])

    def test_register_dispatched_run_filters_by_head_branch(self) -> None:
        client = mock.Mock()
        client.repo = "owner/repo"
        client.canonicalize_repo.return_value = "owner/repo"
        client.list_workflow_runs.side_effect = [
            [{"id": 10, "head_branch": "master", "created_at": "2026-01-01T00:00:00Z"}],
            [
                {"id": 11, "head_branch": "feature/other", "created_at": "2099-01-01T00:00:00Z", "html_url": "https://example.invalid/11"},
                {"id": 12, "created_at": "2099-01-01T00:00:00Z", "html_url": "https://example.invalid/12"},
            ],
            [
                {"id": 11, "head_branch": "feature/other", "created_at": "2099-01-01T00:00:00Z", "html_url": "https://example.invalid/11"},
                {"id": 13, "head_branch": "release/0.1.2", "inputs": {"version": "0.1.2"}, "html_url": "https://example.invalid/13"},
            ],
        ]
        with mock.patch.object(github_ios_ci.time, "sleep"):
            rid, url, _elapsed = github_ios_ci._register_dispatched_run(
                client,
                "ios-unsigned.yml",
                ref="release/0.1.2",
                expected_inputs={"version": "0.1.2"},
                dispatch_fn=lambda: None,
                poll_interval=1,
                timeout_seconds=30,
            )
        self.assertEqual(rid, 13)
        self.assertEqual(url, "https://example.invalid/13")

    def test_wait_for_workflow_run_persists_checkpoint_and_tolerates_transient_errors(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            cp = Path(tmp) / "last_run.json"
            client = mock.Mock()
            client.repo = "owner/repo"
            client.request_json.side_effect = [
                github_ios_ci.GitHubCIError("GitHub API GET /x failed (HTTP 502): Bad Gateway"),
                github_ios_ci.GitHubCIError("GitHub API network error (/x): reset after 4 attempts"),
                (200, {"id": 55, "status": "in_progress", "conclusion": None, "html_url": "https://example.invalid/55"}),
                github_ios_ci.GitHubCIError("GitHub API GET /x failed (HTTP 503): Service Unavailable"),
                (200, {"id": 55, "status": "completed", "conclusion": "success", "html_url": "https://example.invalid/55"}),
            ]
            with (
                mock.patch.object(github_ios_ci.time, "sleep"),
                mock.patch("sys.stderr", new=io.StringIO()),
            ):
                rid, url = github_ios_ci._wait_for_workflow_run(
                    client,
                    "ios-unsigned.yml",
                    55,
                    poll_interval=1,
                    timeout_seconds=60,
                    checkpoint_path=cp,
                    max_consecutive_errors=3,
                )
            self.assertEqual((rid, url), (55, "https://example.invalid/55"))
            self.assertTrue(cp.is_file())
            data = json.loads(cp.read_text(encoding="utf-8"))
            self.assertEqual(data["run_id"], 55)
            self.assertEqual(data["status"], "completed")
            self.assertEqual(data["conclusion"], "success")
            self.assertEqual(data["workflow"], "ios-unsigned.yml")
            self.assertEqual(list(cp.parent.glob(".*.tmp")), [])

            # Non-transient HTTP errors (e.g. 404) fail immediately.
            client_404 = mock.Mock()
            client_404.repo = "owner/repo"
            client_404.request_json.side_effect = github_ios_ci.GitHubCIError(
                "GitHub API GET /x failed (HTTP 404): Not Found"
            )
            with self.assertRaises(github_ios_ci.GitHubCIError):
                github_ios_ci._wait_for_workflow_run(
                    client_404, "ios-unsigned.yml", 56, checkpoint_path=cp, max_consecutive_errors=5
                )

            # Consecutive transient errors exceeding the limit still abort.
            client_503 = mock.Mock()
            client_503.repo = "owner/repo"
            client_503.request_json.side_effect = [
                github_ios_ci.GitHubCIError("GitHub API GET /x failed (HTTP 503): down"),
                github_ios_ci.GitHubCIError("GitHub API GET /x failed (HTTP 503): down"),
            ]
            with (
                mock.patch.object(github_ios_ci.time, "sleep"),
                mock.patch("sys.stderr", new=io.StringIO()),
            ):
                with self.assertRaises(github_ios_ci.GitHubCIError):
                    github_ios_ci._wait_for_workflow_run(
                        client_503, "ios-unsigned.yml", 57, checkpoint_path=cp, max_consecutive_errors=2
                    )

    def test_download_file_atomic_replace_and_cleanup_on_http_error(self) -> None:
        import urllib.error

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            dest = root / "artifact.zip"
            dest.write_bytes(b"original-bytes")
            client = github_ios_ci.GitHubActionsClient("owner/repo", "tok", max_attempts=1, retry_base_delay=0.0)

            http_err = urllib.error.HTTPError("https://example.invalid/art.zip", 404, "Not Found", {}, None)
            with mock.patch.object(client._opener, "open", side_effect=http_err):
                with self.assertRaises(github_ios_ci.GitHubCIError):
                    client.download_file("https://example.invalid/art.zip", dest)
            self.assertEqual(dest.read_bytes(), b"original-bytes")
            self.assertEqual(list(root.glob(".*.tmp")), [])

            # Partial stream failure must preserve existing dest and remove temp sibling.
            class PartialResp:
                headers = {"Content-Length": "100"}

                def __init__(self) -> None:
                    self._sent = False

                def __enter__(self) -> "PartialResp":
                    return self

                def __exit__(self, *_args: object) -> None:
                    return None

                def read(self, _n: int = -1) -> bytes:
                    if not self._sent:
                        self._sent = True
                        return b"partial"
                    raise OSError("disk read boom")

            with mock.patch.object(client._opener, "open", return_value=PartialResp()):
                with self.assertRaises(OSError):
                    client.download_file("https://example.invalid/art.zip", dest)
            self.assertEqual(dest.read_bytes(), b"original-bytes")
            self.assertEqual(list(root.glob(".*.tmp")), [])

    def test_workflow_yaml_integrity_ordering_and_release_guards(self) -> None:
        custom_tpl = (REPO_ROOT / ".github/workflows/custom-templates.yml").read_text(encoding="utf-8")
        verify_idx = custom_tpl.index("name: Verify Android custom template structure")
        upload_idx = custom_tpl.index("name: Upload Android custom template")
        self.assertLess(verify_idx, upload_idx)
        android_verify_block = custom_tpl[verify_idx:upload_idx]
        self.assertIn("steps.tpl-android-src.outcome == 'success'", android_verify_block)
        self.assertIn("id: tpl-android-verify", android_verify_block)
        self.assertIn("head_sha", android_verify_block)
        android_upload_block = custom_tpl[upload_idx:custom_tpl.index("build-ios:", upload_idx)]
        self.assertIn("steps.tpl-android-verify.outcome == 'success'", android_upload_block)
        self.assertNotIn("zf.read(main_lib) == zf.read(camera_lib)", custom_tpl)
        self.assertIn("stream_sha256", custom_tpl)
        self.assertIn("id: tpl-ios-verify", custom_tpl)
        self.assertIn("steps.tpl-ios-verify.outcome == 'success'", custom_tpl)

        ios_wf = (REPO_ROOT / ".github/workflows/ios-unsigned.yml").read_text(encoding="utf-8")
        self.assertNotIn("zf.read(main_lib) == zf.read(camera_lib)", ios_wf)
        self.assertIn("stream_sha256", ios_wf)
        self.assertIn('art.get("digest")', ios_wf)
        self.assertIn("fallback artifact digest mismatch", ios_wf)
        self.assertIn("head_sha", ios_wf)

        rel_wf = (REPO_ROOT / ".github/workflows/release-tag.yml").read_text(encoding="utf-8")
        self.assertIn("allow_published_overwrite:", rel_wf)
        self.assertIn('"$IS_DRAFT" != "true"', rel_wf)
        self.assertIn('"$ALLOW_PUBLISHED_OVERWRITE" != "true"', rel_wf)
        self.assertIn("Refusing to overwrite already-published Release", rel_wf)
        self.assertNotIn("template_head_sha=", ios_wf)

    def test_godot_check_setsid_runs_wrapper_in_shell_and_isolates_children(self) -> None:
        script = (REPO_ROOT / "tools/godot_check.sh").read_text(encoding="utf-8")
        self.assertNotIn("setsid bash -c", script)
        self.assertIn("run_in_job_group()", script)
        self.assertIn("LWSMF_JOB_PGID_FILE", script)
        self.assertIn('run_job_wrapper "$i" "${JOB_LABELS[$i]}" "${cmd_parts[@]}" &', script)

        bash_bin = shutil.which("bash")
        if not bash_bin:
            return
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            shim_dir = root / "bin"
            shim_dir.mkdir()
            # Simulate a POSIX host where setsid exists on PATH; invoking unexported bash functions
            # through setsid would exit 127, whereas run_in_job_group wraps only external commands.
            setsid_shim = shim_dir / "setsid"
            setsid_shim.write_text('#!/usr/bin/env bash\nexec "$@"\n', encoding="utf-8")
            setsid_shim.chmod(0o755)
            probe = root / "probe.sh"
            probe.write_text(
                "\n".join(
                    [
                        "set -euo pipefail",
                        f'ROOT_TEMP="{root.as_posix()}/rt"',
                        'mkdir -p "$ROOT_TEMP"',
                        "run_in_job_group() {",
                        '  if [ -n "${LWSMF_JOB_PGID_FILE:-}" ] && command -v setsid >/dev/null 2>&1; then',
                        '    local child_pid="" rc=0',
                        '    setsid "$@" &',
                        '    child_pid=$!',
                        '    printf "%s\\n" "$child_pid" > "$LWSMF_JOB_PGID_FILE"',
                        '    wait "$child_pid" || rc=$?',
                        '    rm -f "$LWSMF_JOB_PGID_FILE"',
                        '    return "$rc"',
                        "  fi",
                        '  "$@"',
                        "}",
                        "sample_job() {",
                        '  run_in_job_group env PROBE_VAL=ok true',
                        "}",
                        "run_job_wrapper() {",
                        '  local idx="$1" label="$2"; shift 2',
                        '  local job_pgid_file="$ROOT_TEMP/pgid_$idx"',
                        '  ( set -e; LWSMF_JOB_PGID_FILE="$job_pgid_file" "$@" )',
                        "}",
                        'run_job_wrapper 0 "probe" sample_job &',
                        "wait $!",
                    ]
                )
                + "\n",
                encoding="utf-8",
            )
            env = os.environ.copy()
            env["PATH"] = f"{shim_dir}{os.pathsep}{env.get('PATH', '')}"
            proc = subprocess.run([bash_bin, probe.as_posix()], env=env, capture_output=True, text=True, timeout=15)
            self.assertEqual(proc.returncode, 0, msg=f"stderr={proc.stderr} stdout={proc.stdout}")

    def test_ios_packaging_atomicity_and_ref_prefix_stripping(self) -> None:
        ios_packager_src = (REPO_ROOT / "tools/release/ios_packager.py").read_text(encoding="utf-8")
        self.assertIn("os.replace(tmp_ipa, ipa_path)", ios_packager_src)
        self.assertIn("tmp_ipa.unlink(missing_ok=True)", ios_packager_src)

        ios_inject_src = (REPO_ROOT / "tools/mobile/ios_inject_data.py").read_text(encoding="utf-8")
        self.assertIn('tempfile.mkdtemp(prefix="lwsmf-ios-pak-", dir=str(destination.parent))', ios_inject_src)

        # _register_dispatched_run must match refs/heads/<branch> against GitHub's head_branch.
        created = datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")

        class FakeClient:
            repo = "owner/repo"

            def __init__(self) -> None:
                self._calls = 0

            def canonicalize_repo(self) -> None:
                pass

            def list_workflow_runs(self, workflow: str, event: str = "", per_page: int = 10) -> list[dict]:
                self._calls += 1
                if self._calls == 1:
                    return []
                return [
                    {
                        "id": 9901,
                        "head_branch": "master",
                        "inputs": {"version": "0.1.2"},
                        "created_at": created,
                        "html_url": "https://github.com/owner/repo/actions/runs/9901",
                    }
                ]

        rid, url, _ = github_ios_ci._register_dispatched_run(
            FakeClient(),  # type: ignore[arg-type]
            "ios-unsigned.yml",
            ref="refs/heads/master",
            expected_inputs={"version": "0.1.2"},
            dispatch_fn=lambda: None,
            poll_interval=0,
            timeout_seconds=5,
        )
        self.assertEqual(rid, 9901)
        self.assertIn("9901", url)


if __name__ == "__main__":
    unittest.main()

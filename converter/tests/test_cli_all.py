"""converter.cli 的 `all` 阶段测试（不读取真实 50MB 数据）。"""

from __future__ import annotations

import contextlib
import io
import os
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

from converter import cli


def _touch(path: str) -> None:
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "wb") as handle:
        handle.write(b"")


def _make_data_root(base: str, missing: tuple[str, ...] = ()) -> str:
    """构造只含必需占位文件的合法 Data 目录。"""
    root = os.path.join(base, "Data")
    for rel in cli.REQUIRED_BASICDATA:
        if rel in missing:
            continue
        _touch(os.path.join(root, *rel.split("/")))
    os.makedirs(os.path.join(root, "MapData"), exist_ok=True)
    return root


class TestAllStage(unittest.TestCase):
    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self.base = self._tmp.name
        self.root = _make_data_root(self.base)
        self.out = os.path.join(self.base, "out")
        self.reports = os.path.join(self.base, "reports")

    def _run(self, argv: list[str]) -> tuple[int, str, str]:
        stdout = io.StringIO()
        stderr = io.StringIO()
        with contextlib.redirect_stdout(stdout), contextlib.redirect_stderr(stderr):
            code = cli.main(argv)
        return code, stdout.getvalue(), stderr.getvalue()

    def _fake_stages(self, calls: list[tuple[str, str, str, str]], codes=None):
        codes = codes or {}

        def make(name: str):
            def fake(args) -> int:
                calls.append((name, args.root, args.out, args.reports))
                return codes.get(name, 0)

            return fake

        return mock.patch.dict(cli.STAGES, {name: make(name) for name in cli.ALL_STAGES})

    def _argv(self) -> list[str]:
        return [
            "all",
            "--root",
            self.root,
            "--out",
            self.out,
            "--reports",
            self.reports,
        ]

    def test_all_runs_stages_in_order_and_prints_marker(self) -> None:
        calls: list[tuple[str, str, str, str]] = []
        with self._fake_stages(calls):
            code, stdout, stderr = self._run(self._argv())

        self.assertEqual(code, 0)
        self.assertEqual([call[0] for call in calls], list(cli.ALL_STAGES))
        stage_dirs = {(call[1], call[2], call[3]) for call in calls}
        self.assertEqual(len(stage_dirs), 1)
        stage_root, stage_out, stage_reports = next(iter(stage_dirs))
        self.assertEqual(stage_root, self.root)
        self.assertNotEqual(os.path.abspath(stage_out), os.path.abspath(self.out))
        self.assertNotEqual(os.path.abspath(stage_reports), os.path.abspath(self.reports))
        self.assertIn("CONVERT_ALL_OK ", stdout)
        self.assertIn(
            f"CONVERT_ALL_OK root={self.root} out={self.out} reports={self.reports}",
            stdout,
        )
        self.assertIn("[1/5] programs ...", stdout)
        self.assertIn("[5/5] validate OK", stdout)
        self.assertEqual(stderr, "")

    def test_all_commits_staged_outputs_on_success_and_cleans_stage_dirs(self) -> None:
        def make(name: str):
            def fake(args) -> int:
                if name == "programs":
                    with open(os.path.join(args.out, "programs.json"), "w", encoding="utf-8") as f:
                        f.write('{"v": "new"}\n')
                elif name == "validate":
                    with open(os.path.join(args.reports, "reconcile.json"), "w", encoding="utf-8") as f:
                        f.write('{"ok": true}\n')
                return 0

            return fake

        with mock.patch.dict(cli.STAGES, {name: make(name) for name in cli.ALL_STAGES}):
            code, stdout, stderr = self._run(self._argv())

        self.assertEqual(code, 0, stderr)
        self.assertIn("CONVERT_ALL_OK", stdout)
        with open(os.path.join(self.out, "programs.json"), "r", encoding="utf-8") as f:
            self.assertEqual(f.read(), '{"v": "new"}\n')
        with open(os.path.join(self.reports, "reconcile.json"), "r", encoding="utf-8") as f:
            self.assertEqual(f.read(), '{"ok": true}\n')
        leftovers = [n for n in os.listdir(self.base) if n.startswith(".convert-stage-")]
        self.assertEqual(leftovers, [])

    def test_all_preserves_existing_out_when_validate_fails(self) -> None:
        os.makedirs(self.out, exist_ok=True)
        existing_path = os.path.join(self.out, "programs.json")
        with open(existing_path, "w", encoding="utf-8") as f:
            f.write('{"v": "old"}\n')

        def make(name: str):
            def fake(args) -> int:
                if name == "programs":
                    with open(os.path.join(args.out, "programs.json"), "w", encoding="utf-8") as f:
                        f.write('{"v": "new"}\n')
                elif name == "database":
                    with open(os.path.join(args.out, "database.json"), "w", encoding="utf-8") as f:
                        f.write('{"db": true}\n')
                elif name == "validate":
                    with open(os.path.join(args.reports, "reconcile.json"), "w", encoding="utf-8") as f:
                        f.write('{"ok": false}\n')
                    return 1
                return 0

            return fake

        with mock.patch.dict(cli.STAGES, {name: make(name) for name in cli.ALL_STAGES}):
            code, stdout, stderr = self._run(self._argv())

        self.assertEqual(code, 1)
        self.assertNotIn("CONVERT_ALL_OK", stdout)
        self.assertIn("validate FAILED (exit 1)", stderr)
        with open(existing_path, "r", encoding="utf-8") as f:
            self.assertEqual(f.read(), '{"v": "old"}\n')
        self.assertFalse(os.path.exists(os.path.join(self.out, "database.json")))
        self.assertFalse(os.path.exists(os.path.join(self.reports, "reconcile.json")))
        leftovers = [n for n in os.listdir(self.base) if n.startswith(".convert-stage-")]
        self.assertEqual(leftovers, [])

    def test_all_stops_at_first_failure(self) -> None:
        calls: list[tuple[str, str, str, str]] = []
        with self._fake_stages(calls, codes={"database": 7}):
            code, stdout, stderr = self._run(self._argv())

        self.assertEqual(code, 7)
        self.assertEqual([call[0] for call in calls], ["programs", "database"])
        self.assertNotIn("CONVERT_ALL_OK", stdout)
        self.assertIn("database FAILED (exit 7)", stderr)
        self.assertNotIn("map-tiles", stderr)

    def test_all_negative_stage_code_becomes_nonzero(self) -> None:
        calls: list[tuple[str, str, str, str]] = []
        with self._fake_stages(calls, codes={"programs": -2}):
            code, stdout, stderr = self._run(self._argv())

        self.assertEqual(code, 1)
        self.assertEqual([call[0] for call in calls], ["programs"])
        self.assertNotIn("CONVERT_ALL_OK", stdout)
        self.assertIn("programs FAILED (exit -2)", stderr)

    def test_all_missing_root_returns_2_without_running_stages(self) -> None:
        calls: list[tuple[str, str, str, str]] = []
        missing_root = os.path.join(self.base, "does-not-exist")
        with self._fake_stages(calls):
            code, stdout, stderr = self._run(
                ["all", "--root", missing_root, "--out", self.out, "--reports", self.reports]
            )

        self.assertEqual(code, 2)
        self.assertEqual(calls, [])
        self.assertIn("root directory not found", stderr)
        self.assertIn(missing_root, stderr)
        self.assertNotIn("CONVERT_ALL_OK", stdout)

    def test_all_missing_basicdata_returns_2_and_names_file(self) -> None:
        missing_base = self.base + "-missing"
        root = _make_data_root(missing_base, missing=("BasicData/CDataBase.dat",))
        self.addCleanup(shutil.rmtree, missing_base, ignore_errors=True)
        calls: list[tuple[str, str, str, str]] = []
        with self._fake_stages(calls):
            code, stdout, stderr = self._run(
                ["all", "--root", root, "--out", self.out, "--reports", self.reports]
            )

        self.assertEqual(code, 2)
        self.assertEqual(calls, [])
        self.assertIn("missing required BasicData file(s)", stderr)
        self.assertIn("BasicData/CDataBase.dat", stderr)
        self.assertNotIn("CONVERT_ALL_OK", stdout)

    def test_all_unwritable_out_returns_2_without_running_stages(self) -> None:
        blocker = os.path.join(self.base, "out-is-a-file")
        with open(blocker, "wb") as handle:
            handle.write(b"x")
        calls: list[tuple[str, str, str, str]] = []
        with self._fake_stages(calls):
            code, stdout, stderr = self._run(
                ["all", "--root", self.root, "--out", blocker, "--reports", self.reports]
            )

        self.assertEqual(code, 2)
        self.assertEqual(calls, [])
        self.assertIn("out directory not writable", stderr)
        self.assertNotIn("CONVERT_ALL_OK", stdout)

    def test_all_unwritable_reports_returns_2_without_running_stages(self) -> None:
        blocker = os.path.join(self.base, "reports-is-a-file")
        with open(blocker, "wb") as handle:
            handle.write(b"x")
        calls: list[tuple[str, str, str, str]] = []
        with self._fake_stages(calls):
            code, stdout, stderr = self._run(
                ["all", "--root", self.root, "--out", self.out, "--reports", blocker]
            )

        self.assertEqual(code, 2)
        self.assertEqual(calls, [])
        self.assertIn("reports directory not writable", stderr)
        self.assertNotIn("CONVERT_ALL_OK", stdout)

    def test_all_does_not_swallow_stage_exception(self) -> None:
        def boom(args) -> int:
            raise RuntimeError("stage exploded")

        with mock.patch.dict(cli.STAGES, {"programs": boom}):
            with self.assertRaises(RuntimeError):
                self._run(self._argv())

    def test_manifest_skips_symlinks(self) -> None:
        link_path = os.path.join(self.root, "evil_link.txt")
        secret_file = os.path.join(self.base, "secret.txt")
        with open(secret_file, "wb") as f:
            f.write(b"secret")
        try:
            os.symlink(secret_file, link_path)
        except OSError:
            self.skipTest("symlinks unavailable in this environment")
        with mock.patch.object(cli.schema, "BASELINE_SHA256", {}):
            code, stdout, _ = self._run(
                ["manifest", "--root", self.root, "--out", self.out, "--reports", self.reports]
            )
        self.assertEqual(code, 0)
        self.assertIn('"assets": 0', stdout)

    @unittest.skipUnless(os.name == "nt", "Windows batch wrapper test")
    def test_convert_bat_preserves_bang_and_blocks_cd_injection(self) -> None:
        repo_root = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
        bat_src = os.path.join(repo_root, "converter", "convert.bat")
        with tempfile.TemporaryDirectory() as tmp:
            fake_root = os.path.join(tmp, "妹!生活 & echo INJECTED")
            os.makedirs(os.path.join(fake_root, "converter"))
            shutil.copy(bat_src, os.path.join(fake_root, "converter", "convert.bat"))
            with open(os.path.join(fake_root, "converter", "__init__.py"), "w", encoding="utf-8") as f:
                f.write("")
            with open(os.path.join(fake_root, "converter", "__main__.py"), "w", encoding="utf-8") as f:
                f.write("import sys; print('ARGV=' + repr(sys.argv[1:]))\n")
            env = os.environ.copy()
            env["PYTHON_BIN"] = sys.executable
            proc = subprocess.run(
                ["cmd.exe", "/d", "/c", "converter\\convert.bat", "--root", "D:\\妹!生活\\data"],
                cwd=fake_root,
                env=env,
                capture_output=True,
                text=True,
                encoding="utf-8",
                errors="replace",
                timeout=15,
                check=False,
            )
        self.assertEqual(proc.returncode, 0, proc.stderr)
        self.assertIn("ARGV=['all', '--root', 'D:\\\\妹!生活\\\\data']", proc.stdout)
        self.assertIn("工作目录：", proc.stdout)
        self.assertEqual(proc.stdout.count("INJECTED"), 1)

    def test_cli_rejects_traversal_output_names_and_route_count_bounds(self) -> None:
        from converter.parse import command

        code, _, stderr = self._run(
            ["manifest", "--root", self.root, "--out", self.out, "--reports", self.reports, "--programs-name", "../escape.json"]
        )
        self.assertEqual(code, 2)
        self.assertIn("invalid --programs-name", stderr)

        bad_route = bytes([0, 0, 0, 0, 0, 0]) + (10_000_000).to_bytes(4, "little")
        with self.assertRaises(ValueError):
            command.read_route(command.Reader(bad_route))


if __name__ == "__main__":
    unittest.main()

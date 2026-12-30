"""Subprocess and artifact checks for the Godot runners."""
from __future__ import annotations

import contextlib
import io
import os
import signal
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from pathlib import Path
from unittest import mock

TOOLS_DIR = Path(__file__).resolve().parent
if str(TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIR))

import run_godot_headless as headless  # noqa: E402
import run_godot_test as runner  # noqa: E402

_DONE = "print('[ DONE ] savepack')"
_SHUTDOWN = """print('ERROR: EditorSettings not instantiated yet when getting setting "export/android/shutdown_adb_on_exit".')"""
_WRITE = "out.write_bytes(b'new')"
_HANG = "time.sleep(10)"


class ExportTests(unittest.TestCase):
    def setUp(self) -> None:
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.out = Path(tmp.name) / "release.pck"

    def run_export(
        self, *steps: str, outputs: list[Path] | None = None, grace: float = 0.1, timeout: float = 3
    ) -> tuple[int, list[str], str]:
        script = "\n".join(("import os, sys, time, pathlib", "out = pathlib.Path(sys.argv[1])", *steps))
        with contextlib.redirect_stderr(io.StringIO()):
            return headless._run_with_teardown_guard(
                [sys.executable, "-u", "-c", script, str(self.out)],
                env=os.environ.copy(),
                mode="export",
                timeout_sec=timeout,
                shutdown_grace_sec=grace,
                expect_files=[self.out] if outputs is None else outputs,
                quiet=True,
            )

    def test_exit_status_survives_shutdown_messages_and_stale_output(self) -> None:
        self.out.write_bytes(b"old")
        rc, _, reason = self.run_export(_DONE, _SHUTDOWN, "sys.exit(9)", grace=1)
        self.assertEqual(rc, 9)
        self.assertEqual(reason, "exit=9")

    def test_exit_status_survives_shutdown_messages_without_expected_outputs(self) -> None:
        rc, _, _ = self.run_export(_DONE, _SHUTDOWN, "sys.exit(9)", outputs=[], grace=1)
        self.assertEqual(rc, 9)

    def test_fresh_output_and_marker_do_not_override_exit_status(self) -> None:
        rc, _, _ = self.run_export(_WRITE, _DONE, _SHUTDOWN, "sys.exit(9)", grace=1)
        self.assertEqual(rc, 9)

    def test_normal_success_requires_only_declared_outputs(self) -> None:
        self.assertEqual(self.run_export(outputs=[])[0], 0)
        self.assertEqual(self.run_export(_WRITE)[0], 0)
        self.assertNotEqual(self.run_export(_DONE)[0], 0)

    def test_teardown_requires_nonempty_fresh_outputs_for_every_target(self) -> None:
        other = self.out.with_suffix(".exe")
        self.out.write_bytes(b"old")
        for case, steps, outputs in (
            ("unspecified", [], []),
            ("unchanged", [], [self.out]),
            ("missing", [_WRITE], [self.out, other]),
            ("empty", ["out.write_bytes(b'')"], [self.out]),
            ("partially updated", ["out.with_suffix('.exe').write_bytes(b'new')"], [self.out, other]),
        ):
            with self.subTest(case=case):
                self.out.write_bytes(b"old")
                rc, _, reason = self.run_export(*steps, _DONE, _SHUTDOWN, _HANG, outputs=outputs)
                self.assertEqual(rc, 124, reason)

    def test_teardown_needs_a_matching_completion_marker_before_shutdown(self) -> None:
        for steps in (
            (_SHUTDOWN,),
            ("print('[ DONE ] dotnet_publish_project')", _SHUTDOWN),
            (_SHUTDOWN, _DONE),
        ):
            with self.subTest(steps=steps):
                self.out.unlink(missing_ok=True)
                rc, _, _ = self.run_export(_WRITE, *steps, _HANG)
                self.assertEqual(rc, 124)

    def test_teardown_recovers_fresh_savepack(self) -> None:
        rc, lines, reason = self.run_export(_WRITE, _DONE, _SHUTDOWN, _HANG)
        self.assertEqual((rc, reason), (0, ""))
        self.assertIn("[ DONE ] savepack", lines)
        self.assertEqual(self.out.read_bytes(), b"new")

    def test_colored_android_completion_recovers_at_wall_clock_timeout(self) -> None:
        rc, _, reason = self.run_export(
            _WRITE,
            r"print('\x1b[92m[ DONE ]\x1b[39m \x1b[1mexport\x1b[22m')",
            _SHUTDOWN.replace("shutdown_adb_on_exit", "android_sdk_path"),
            _SHUTDOWN,
            _HANG,
            grace=0,
            timeout=0.8,
        )
        self.assertEqual((rc, reason), (0, ""))

    def test_timeout_without_teardown_evidence_fails(self) -> None:
        rc, _, _ = self.run_export(
            _WRITE, _DONE, "print('export/android/shutdown_adb_on_exit = false')", _HANG, timeout=0.6
        )
        self.assertEqual(rc, 124)

    def test_wall_clock_timeout_rejects_stale_and_unspecified_outputs(self) -> None:
        self.out.write_bytes(b"old")
        for outputs in ([self.out], []):
            with self.subTest(outputs=bool(outputs)):
                rc, _, _ = self.run_export(_DONE, _SHUTDOWN, _HANG, outputs=outputs, grace=0, timeout=0.5)
                self.assertEqual(rc, 124)

    def test_export_error_after_completion_prevents_recovery(self) -> None:
        rc, _, reason = self.run_export(
            _WRITE, _DONE, _SHUTDOWN, "print('ERROR: unable to finalize archive')", _HANG
        )
        self.assertNotEqual(rc, 0)
        self.assertIn("unable to finalize archive", reason)

    def test_equal_size_rewrite_with_preserved_timestamp_uses_digest(self) -> None:
        self.out.write_bytes(b"old")
        stamp = self.out.stat().st_mtime_ns
        rc, _, reason = self.run_export(
            _WRITE, f"os.utime(out, ns=({stamp}, {stamp}))", _DONE, _SHUTDOWN, _HANG
        )
        self.assertEqual(rc, 0, reason)
        self.assertEqual(self.out.stat().st_mtime_ns, stamp)
        self.assertEqual(self.out.read_bytes(), b"new")

    def test_large_artifact_tail_and_advancing_mtime_each_establish_freshness(self) -> None:
        with self.out.open("wb") as stream:
            stream.seek(8 * 1024 * 1024)
            stream.write(b"a")
        stamp = self.out.stat().st_mtime_ns
        before = {self.out: headless._snapshot_output(self.out)}
        self.assertFalse(headless._expected_outputs_ready(before))
        with self.out.open("r+b") as stream:
            stream.seek(-1, os.SEEK_END)
            stream.write(b"b")
        os.utime(self.out, ns=(stamp, stamp))
        self.assertTrue(headless._expected_outputs_ready(before))
        before = {self.out: headless._snapshot_output(self.out)}
        os.utime(self.out, ns=(stamp, stamp + 5_000_000_000))
        self.assertTrue(headless._expected_outputs_ready(before))

    def test_xcode_project_requires_a_new_or_updated_nonempty_member(self) -> None:
        project = self.out.with_suffix(".xcodeproj")
        project.mkdir()
        (project / "project.pbxproj").write_bytes(b"old")
        self.assertNotEqual(self.run_export(_DONE, _SHUTDOWN, _HANG, outputs=[project])[0], 0)
        rc, _, reason = self.run_export(
            "(out.with_suffix('.xcodeproj') / 'project.pbxproj').write_bytes(b'new')",
            _DONE, _SHUTDOWN, _HANG, outputs=[project],
        )
        self.assertEqual(rc, 0, reason)


_PARENT = """
import os, pathlib, subprocess, sys, time

child = subprocess.Popen(
    [sys.executable, '-u', '-c', 'import signal, time; signal.signal(signal.SIGTERM, signal.SIG_IGN); time.sleep(10)'],
    stdout=sys.stdout, stderr=sys.stderr,
)
pathlib.Path(sys.argv[1]).write_text(str(child.pid), encoding='ascii')
print('started', file=sys.stderr, flush=True)
if sys.argv[2] == 'hang':
    time.sleep(10)
    os._exit(0)
os._exit(int(sys.argv[2]))
"""


def _running(pid: int) -> bool:
    if os.name == "nt":
        import _winapi

        try:
            handle = _winapi.OpenProcess(_winapi.SYNCHRONIZE, False, pid)
        except OSError as exc:
            if exc.winerror == 87:
                return False
            raise
        try:
            return _winapi.WaitForSingleObject(handle, 0) == _winapi.WAIT_TIMEOUT
        finally:
            _winapi.CloseHandle(handle)

    try:
        os.kill(pid, 0)
        # A container's init can leave a terminated, reparented child awaiting collection.
        if sys.platform.startswith("linux"):
            return Path(f"/proc/{pid}/stat").read_text().rsplit(")", 1)[1].split()[0] != "Z"
        return True
    except (ProcessLookupError, FileNotFoundError):
        return False


def _run_wrapper(name: str, cmd: list[str], timeout: float) -> tuple[int, list[str], str | None]:
    if name == "test":
        return runner._stream_run(cmd, env=os.environ.copy(), timeout_sec=timeout, error_grace_sec=0.1)
    return headless._run_with_teardown_guard(
        cmd, env=os.environ.copy(), mode="export", timeout_sec=timeout,
        shutdown_grace_sec=0.1, expect_files=[], quiet=True,
    )


class ProcessTreeTests(unittest.TestCase):
    def check_tree(self, name: str, action: str, expected: int) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            pid_file = Path(tmp) / "child.pid"
            cmd = [sys.executable, "-u", "-c", _PARENT, str(pid_file), action]
            started = time.monotonic()
            try:
                rc, lines, reason = _run_wrapper(name, cmd, 1.0 if action == "hang" else 5.0)
                self.assertLess(time.monotonic() - started, 3.5)
                self.assertIn("started", lines)
                self.assertEqual(rc, expected, reason)
                pid = int(pid_file.read_text(encoding="ascii"))
                deadline = time.monotonic() + 1.0
                while _running(pid) and time.monotonic() < deadline:
                    time.sleep(0.02)
                self.assertFalse(_running(pid), "grandchild survived tree cleanup")
            finally:
                if pid_file.exists():
                    pid = int(pid_file.read_text(encoding="ascii"))
                    if _running(pid):
                        with contextlib.suppress(ProcessLookupError):
                            os.kill(pid, signal.SIGTERM if os.name == "nt" else signal.SIGKILL)

    def test_inherited_pipes_close_after_leader_exits(self) -> None:
        for name in ("test", "headless"):
            for status in (0, 9):
                with self.subTest(wrapper=name, status=status):
                    self.check_tree(name, str(status), status)

    def test_timeout_terminates_leader_and_descendants(self) -> None:
        for name in ("test", "headless"):
            with self.subTest(wrapper=name):
                self.check_tree(name, "hang", 124)

    def test_eof_before_leader_exit_still_obeys_timeout(self) -> None:
        cmd = [sys.executable, "-c", "import os,time; os.close(1); os.close(2); time.sleep(10)"]
        for name in ("test", "headless"):
            with self.subTest(wrapper=name):
                started = time.monotonic()
                rc, _, _ = _run_wrapper(name, cmd, 0.3)
                self.assertEqual(rc, 124)
                self.assertLess(time.monotonic() - started, 2.5)

    def test_independent_failure_racing_with_grace_expiry_retains_exit_code(self) -> None:
        proc = mock.Mock(stdout=io.StringIO("done\n"), returncode=9)
        proc.poll.return_value = None
        with (
            mock.patch.object(subprocess, "Popen", return_value=proc),
            mock.patch.object(runner, "_kill_process_tree"),
        ):
            rc, _, stopped = runner._run_process(["dummy"], env={}, timeout_sec=1, on_line=lambda _: 0)
        self.assertEqual(rc, 9)
        self.assertIsNone(stopped)

    def test_import_can_recover_after_editor_layout_completion(self) -> None:
        script = "import time; print('[ DONE ] loading_editor_layout', flush=True); time.sleep(10)"
        with contextlib.redirect_stderr(io.StringIO()):
            rc, _, reason = headless._run_with_teardown_guard(
                [sys.executable, "-c", script], env=os.environ.copy(), mode="import",
                timeout_sec=2, shutdown_grace_sec=0.1, expect_files=[], quiet=True,
            )
        self.assertEqual((rc, reason), (0, ""))

    def test_pipe_owned_by_outside_writer_cannot_block_cleanup(self) -> None:
        for name in ("test", "headless"):
            with self.subTest(wrapper=name):
                read_fd, write_fd = os.pipe()
                reader = os.fdopen(read_fd, "r", encoding="utf-8")
                proc = mock.Mock(stdout=reader, returncode=0)
                proc.poll.return_value = 0
                with (
                    os.fdopen(write_fd, "w", encoding="utf-8") as writer,
                    mock.patch.object(subprocess, "Popen", return_value=proc),
                    mock.patch.object(runner, "_kill_process_tree"),
                ):
                    timer = threading.Timer(4.0, writer.close)
                    timer.start()
                    try:
                        started = time.monotonic()
                        rc, _, _ = _run_wrapper(name, ["dummy"], 0.2)
                        self.assertLess(time.monotonic() - started, 2.0)
                        self.assertNotEqual(rc, 0)
                    finally:
                        timer.cancel()
                        timer.join(timeout=1.0)
                deadline = time.monotonic() + 1.0
                while not reader.closed and time.monotonic() < deadline:
                    time.sleep(0.01)
                self.assertTrue(reader.closed)

    def test_posix_signals_the_group_when_leader_is_already_reaped(self) -> None:
        proc = mock.Mock(pid=1234)
        proc.poll.return_value = 0
        with (
            mock.patch.object(runner, "os") as posix,
            mock.patch.object(signal, "SIGKILL", 9, create=True),
            mock.patch.object(time, "sleep"),
        ):
            posix.name = "posix"
            runner._kill_process_tree(proc)
            self.assertEqual(posix.killpg.call_args_list, [
                mock.call(proc.pid, signal.SIGTERM), mock.call(proc.pid, signal.SIGKILL),
            ])
            posix.killpg.side_effect = ProcessLookupError()
            runner._kill_process_tree(proc)
            proc.kill.assert_not_called()

    def test_windows_taskkill_fallback_includes_an_exited_leader(self) -> None:
        proc = mock.Mock(pid=1234)
        proc.poll.return_value = 0
        with mock.patch.object(runner, "os") as windows, mock.patch.object(subprocess, "run") as taskkill:
            windows.name = "nt"
            runner._kill_process_tree(proc)
            self.assertEqual(taskkill.call_args.args[0], ["taskkill", "/F", "/T", "/PID", "1234"])
            self.assertGreater(taskkill.call_args.kwargs["timeout"], 0)


    @unittest.skipUnless(os.name == "nt", "requires Windows Job Objects")
    def test_native_job_terminates_and_closes_after_leader_exit(self) -> None:
        api = runner._kernel32
        with (
            mock.patch.object(api, "AssignProcessToJobObject", wraps=api.AssignProcessToJobObject) as assign,
            mock.patch.object(api, "TerminateJobObject", wraps=api.TerminateJobObject) as terminate,
            mock.patch.object(api, "CloseHandle", wraps=api.CloseHandle) as close,
        ):
            self.check_tree("test", "0", 0)
            job = assign.call_args.args[0]
            terminate.assert_called_once_with(job, 124)
            close.assert_any_call(job)

    @unittest.skipUnless(os.name == "nt", "requires Windows Job Objects")
    def test_last_handle_close_kills_child_without_explicit_termination(self) -> None:
        proc = subprocess.Popen(
            [sys.executable, "-c", "import time; time.sleep(10)"],
            creationflags=runner._CREATE_SUSPENDED,
        )
        try:
            job = runner._assign_windows_job(proc)
            self.assertIsNotNone(job)
            try:
                runner._resume_windows_child(proc)
                self.assertIsNone(proc.poll())
            finally:
                self.assertTrue(runner._kernel32.CloseHandle(job))
            self.assertIsNotNone(proc.wait(timeout=2))
        finally:
            if proc.poll() is None:
                proc.kill()
                proc.wait(timeout=2)

    @unittest.skipUnless(os.name == "nt", "requires Windows Job Objects")
    def test_denied_assignment_closes_job_and_resumes_child_with_fallback(self) -> None:
        api = runner._kernel32
        with (
            mock.patch.object(api, "AssignProcessToJobObject", return_value=False) as assign,
            mock.patch.object(api, "CloseHandle", wraps=api.CloseHandle) as close,
            mock.patch.object(subprocess, "run") as taskkill,
        ):
            rc, lines, _ = _run_wrapper("test", [sys.executable, "-c", "print('resumed')"], 2.0)
            self.assertEqual((rc, lines), (0, ["resumed"]))
            close.assert_any_call(assign.call_args.args[0])
            taskkill.assert_called_once()
            self.assertEqual(taskkill.call_args.args[0][:4], ["taskkill", "/F", "/T", "/PID"])


if __name__ == "__main__":
    unittest.main()

import io
import tempfile
import unittest
from contextlib import redirect_stdout
from pathlib import Path
from unittest.mock import patch

from tools.package.redact import ReleaseError
from tools.package.tui.app import main
from tools.package.tui.runner import State
from tools.package.tui.views import menu, summary


class ConsoleTests(unittest.TestCase):
    def test_non_tty_does_not_prompt_or_build(self):
        with patch("sys.stdin", io.StringIO("r\n")), patch.object(State, "run") as run:
            with redirect_stdout(io.StringIO()) as output:
                self.assertEqual(main(), 0)
            self.assertIn("Non-TTY", output.getvalue())
            run.assert_not_called()

    def test_selection_and_private_asset_toggle(self):
        state = State()
        state.update("p", "cli, linux")
        self.assertEqual(state.platforms, ("linux", "cli"))
        with self.assertRaises(ReleaseError):
            state.update("p", "unknown")
        self.assertEqual(state.platforms, ("linux", "cli"))
        state.update("a", "local-assets")
        self.assertIn("Assets: selected", menu(state))
        self.assertNotIn("local-assets", menu(state))
        state.update("a", "")
        self.assertIsNone(state.assets_dir)

    def test_live_mode_reenables_and_locks_audits(self):
        state = State()
        self.assertTrue(state.dry_run)
        state.update("g")
        self.assertFalse(state.audits)
        state.update("d")
        self.assertFalse(state.dry_run)
        self.assertTrue(state.audits)
        with self.assertRaises(ReleaseError):
            state.update("g")
        state.update("d")
        self.assertTrue(state.dry_run)

    def test_headless_plan_reports_progress_and_summary(self):
        with tempfile.TemporaryDirectory() as directory:
            state = State(out=Path(directory))
            state.update("p", "windows,cli")
            state.update("v", "1.0")
            state.update("g")
            progress = []
            document = state.run(progress.append)
            self.assertTrue(any("windows: planning" in line for line in progress))
            self.assertIn("Manifest verified", progress[-1])
            self.assertIn("dry-run 1.0: 2 targets, 2 files", summary(document))
            self.assertNotIn(directory, summary(document))
            self.assertEqual({item.name for item in (state.out / state.version).iterdir()},
                             {"windows", "cli", "manifests"})

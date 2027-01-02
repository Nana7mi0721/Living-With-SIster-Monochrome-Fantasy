import re
import unittest

from tools.package.github_audit import WORKFLOW, job_blocks, workflow_errors


class WorkflowTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.text = WORKFLOW.read_text(encoding="utf-8")
        cls.jobs = job_blocks(cls.text)

    def test_exact_job_set(self):
        self.assertEqual(self.jobs.keys(), {
            "check-and-test", "linux-check", "macos-check", "android-check", "ios-check",
            "ohos-check", "tooling-and-audit",
        })
        for block in self.jobs.values():
            self.assertIn("runs-on:", block)
            self.assertIn("steps:", block)

    def test_actions_pinned_and_python_consistent(self):
        actions = re.findall(r"\buses:\s*(\S+)", self.text)
        self.assertTrue(actions)
        for action in actions:
            self.assertRegex(action, r"^[\w./-]+@[0-9a-f]{40}$")
        self.assertIn("actions/cache@caa296126883cff596d87d8935842f9db880ef25", actions)
        versions = re.findall(r"(?m)^\s*python-version:\s*(.+)$", self.text)
        self.assertTrue(versions)
        self.assertEqual(versions, ["'3.12'"] * self.text.count("actions/setup-python@"))

    def test_read_only_workflow_does_not_reference_credentials(self):
        self.assertEqual(workflow_errors(self.text), [])
        self.assertNotRegex(self.text, r"(?i)\bsecrets\b|\b(?:password|token|authorization)\s*[:=]")
        self.assertIn("persist-credentials: false", self.text)
        self.assertTrue(workflow_errors(self.text + "\n      - run: printenv\n"))

    def test_host_paths_and_gradle_fallback(self):
        linux = self.jobs["linux-check"]
        self.assertIn("target/debug/lwsmf)", linux)
        self.assertNotIn("target/debug/lwsmf-shell", linux)
        android = self.jobs["android-check"]
        self.assertLess(android.index("test -f platforms/android/gradlew"), android.index("bash gradlew"))
        self.assertIn("app/src/main/AndroidManifest.xml", android)
        self.assertIn("build.gradle.kts", android)
        harmony = self.jobs["ohos-check"]
        self.assertLess(harmony.index("cd platforms/harmony"), harmony.index("cd platforms/ohos"))

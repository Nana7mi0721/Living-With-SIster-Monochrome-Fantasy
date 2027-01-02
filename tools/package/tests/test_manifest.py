import hashlib
import io
import json
import tempfile
import unittest
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path

from tools.package.__main__ import main
from tools.package.manifest import CHECKSUMS, MANIFEST, verify_manifest
from tools.package.redact import redact
from tools.package.release import release_six


class ManifestTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.out = Path(temporary.name) / "dist"
        self.root = self.out / "1.2.3"

    def test_dry_run_writes_only_relative_plans_and_matching_checksums(self):
        output = io.StringIO()
        with redirect_stdout(output), redirect_stderr(output):
            result = main(["release-six", "--version", self.root.name, "--out", str(self.out), "--dry-run"])
        self.assertEqual(result, 0, output.getvalue())
        targets = {"windows", "macos", "linux", "android", "ios", "ohos", "cli"}
        self.assertEqual({child.name for child in self.root.iterdir()}, targets | {"manifests"})
        document = json.loads((self.root / MANIFEST).read_bytes())
        self.assertTrue(document["dry_run"])
        self.assertFalse(document["assets_complete"])
        self.assertEqual(document["platforms"].keys(), targets)
        self.assertNotIn(self.out.parent.name, output.getvalue())
        for target in targets:
            artifact, = document["platforms"][target]["artifacts"]
            self.assertEqual(artifact["path"], f"{target}/plan.json")
            contents = (self.root / artifact["path"]).read_bytes()
            self.assertEqual(artifact["sha256"], hashlib.sha256(contents).hexdigest())
            self.assertEqual(artifact["bytes"], len(contents))
        lines = (self.root / CHECKSUMS).read_text(encoding="utf-8").splitlines()
        self.assertEqual(len(lines), len(targets) + 1)
        for line in lines:
            digest, relative = line.split("  ")
            contents = (self.root / relative).read_bytes()
            self.assertNotIn(self.out.parent.name.encode(), contents)
            self.assertEqual(hashlib.sha256(contents).hexdigest(), digest)
        self.assertTrue(verify_manifest(self.root))

    def test_reproducible_across_output_roots(self):
        for base in (self.out, self.out.parent / "other"):
            release_six(self.root.name, base, ("cli",), dry_run=True, audits=False, status=lambda _: None)
        for name in (MANIFEST, CHECKSUMS):
            self.assertEqual((self.root / name).read_bytes(),
                             (self.out.parent / "other" / self.root.name / name).read_bytes())

    def test_verification_rejects_changed_missing_and_unlisted_files(self):
        release_six(self.root.name, self.out, ("linux",), dry_run=True, audits=False, status=lambda _: None)
        for name in ("linux/plan.json", MANIFEST, CHECKSUMS):
            with self.subTest(path=name):
                path = self.root / name
                original = path.read_bytes()
                path.write_bytes(original + b" ")
                self.assertFalse(verify_manifest(self.root))
                path.unlink()
                self.assertFalse(verify_manifest(self.root))
                path.write_bytes(original)
                self.assertTrue(verify_manifest(self.root))
        (self.root / "linux/extra").write_bytes(b"unexpected")
        self.assertFalse(verify_manifest(self.root))

    def test_paths_are_redacted_and_version_cannot_escape_output(self):
        self.assertEqual(redact("error: " + str(self.out)), "error: <path>")
        with redirect_stderr(io.StringIO()) as errors:
            result = main(["release-six", "--version", "../escape", "--out", str(self.out), "--dry-run"])
        self.assertNotEqual(result, 0)
        self.assertNotIn(self.out.parent.name, errors.getvalue())
        self.assertFalse((self.out.parent / "escape").exists())

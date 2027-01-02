import io
import json
import plistlib
import tempfile
import unittest
from contextlib import redirect_stdout
from pathlib import Path
from zipfile import ZipFile

from tools.package import REPO
from tools.package.__main__ import main
from tools.package.auditor import CORE, audit_rust
from tools.package.host_audit import audit_hosts
from tools.package.redact import ReleaseError
from tools.package.release import release_six


class WorkspaceTests(unittest.TestCase):
    def test_real_workspace_passes_cli_audit(self):
        self.assertEqual(audit_rust(REPO), [])
        with redirect_stdout(io.StringIO()) as output:
            self.assertEqual(main(["audit-rust", "--repo", str(REPO)]), 0)
        self.assertIn("0 violations", output.getvalue())

    def fixture(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        root = Path(temporary.name)
        (root / "Cargo.toml").write_text(
            '[workspace]\nmembers = ["crates/*"]\n[profile.dev]\nopt-level = 1\n'
            '[profile.dev.package."*"]\ndebug = false\n', encoding="utf-8")
        for name in CORE | {"lwsmf-shell"}:
            crate = root / "crates" / name
            (crate / "src").mkdir(parents=True)
            (crate / "Cargo.toml").write_text('[lib]\ndoctest = false\n', encoding="utf-8")
            policy = "deny" if name == "lwsmf-shell" else "forbid"
            (crate / "src/lib.rs").write_text(f"#![{policy}(unsafe_code)]\n", encoding="utf-8")
        self.assertEqual(audit_rust(root), [])
        return root

    def test_core_requires_actual_forbid_attribute_and_disabled_doctests(self):
        root = self.fixture()
        crate = root / "crates/lwsmf-format"
        (crate / "src/lib.rs").write_text("// #![forbid(unsafe_code)]", encoding="utf-8")
        (crate / "Cargo.toml").write_text("[lib]\ndoctest = true", encoding="utf-8")
        errors = "\n".join(audit_rust(root))
        self.assertIn("#![forbid(unsafe_code)]", errors)
        self.assertIn("doctest = false", errors)

    def test_shell_requires_deny_and_adjacent_safety_justification(self):
        root = self.fixture()
        source = root / "crates/lwsmf-shell/src/lib.rs"
        source.write_text("fn host() { unsafe {} }", encoding="utf-8")
        errors = "\n".join(audit_rust(root))
        self.assertIn("#![deny(unsafe_code)]", errors)
        self.assertIn("// SAFETY:", errors)
        self.assertNotIn(root.name, errors)
        source.write_text('#![deny(unsafe_code)]\nfn host() {\n// SAFETY: no pointer access\n'
                          'unsafe {}\nunsafe {} // SAFETY: no external calls\nlet text = "unsafe {}";\n}',
                          encoding="utf-8")
        self.assertEqual(audit_rust(root), [])

    def test_multiple_integration_binaries_fail(self):
        root = self.fixture()
        tests = root / "crates/lwsmf-cli/tests"
        tests.mkdir()
        (tests / "commands.rs").touch()
        self.assertEqual(audit_rust(root), [])
        (tests / "other.rs").touch()
        self.assertIn("single integration test entry", "\n".join(audit_rust(root)))

    def test_unpacked_debug_info_fails(self):
        root = self.fixture()
        with (root / "Cargo.toml").open("a", encoding="utf-8") as stream:
            stream.write('[profile.release]\nsplit-debuginfo = "unpacked"\n')
        self.assertIn("split-debuginfo", "\n".join(audit_rust(root)))


class HostTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.repo = Path(temporary.name)
        self.hosts = self.repo / "platforms"
        self.android = self.hosts / "android/app/src/main/AndroidManifest.xml"
        self.ios = self.hosts / "ios/Info.plist"
        self.harmony = self.hosts / "harmony/entry/src/main/module.json5"
        for path in (self.android, self.ios, self.harmony):
            path.parent.mkdir(parents=True)
        self.android.write_text('<manifest xmlns:android="http://schemas.android.com/apk/res/android">'
                                '<application><activity android:screenOrientation="sensorLandscape"/>'
                                '</application></manifest>', encoding="utf-8")
        self.ios.write_bytes(plistlib.dumps({"UISupportedInterfaceOrientations": ["UIInterfaceOrientationLandscapeLeft"]}))
        self.harmony.write_text(json.dumps({"module": {"abilities": [{"orientation": "auto_rotation_landscape"}]}}),
                                encoding="utf-8")
        self.assertEqual(audit_hosts(self.repo), [])

    def test_android_portrait_rejected(self):
        self.android.write_bytes(self.android.read_bytes().replace(b"sensorLandscape", b"portrait"))
        self.assertIn("android: ", "\n".join(audit_hosts(self.repo)))

    def test_ios_portrait_rejected(self):
        self.ios.write_bytes(self.ios.read_bytes().replace(b"LandscapeLeft", b"Portrait"))
        self.assertIn("ios: ", "\n".join(audit_hosts(self.repo)))

    def test_harmony_takes_precedence_over_legacy_ohos(self):
        fallback = self.hosts / "ohos/module.json5"
        fallback.parent.mkdir()
        fallback.write_bytes(self.harmony.read_bytes())
        self.harmony.write_bytes(self.harmony.read_bytes().replace(b"auto_rotation_landscape", b"portrait"))
        self.assertIn("ohos: ", "\n".join(audit_hosts(self.repo)))
        self.harmony.unlink()
        for folder in ("harmony/entry/src/main", "harmony/entry/src", "harmony/entry", "harmony"):
            (self.hosts / folder).rmdir()
        self.assertEqual(audit_hosts(self.repo), [])

    def test_engine_only_ipa_is_rejected_before_and_after_build(self):
        with self.assertRaisesRegex(ReleaseError, "engine-only"):
            release_six("preview", self.repo / "dist", ("ios",))
        with ZipFile(self.ios.with_name("empty.ipa"), "w") as archive:
            archive.writestr("Payload/Game.app/Info.plist", self.ios.read_bytes())
            archive.writestr("Payload/Game.app/Game", b"engine")
        self.assertIn("engine-only IPA", "\n".join(audit_hosts(self.repo)))

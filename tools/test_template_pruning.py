"""Regression checks for the Godot Mono release template and Android export preset."""
from __future__ import annotations

import configparser
import runpy
import tempfile
import unittest
from pathlib import Path

from tools.templates import build_custom_template as builder


REPO_ROOT = Path(__file__).resolve().parents[1]
REQUIRED_MODULES = (
    "mono", "gdscript", "regex", "mbedtls", "zip",
    "freetype", "text_server_adv",
    "astcenc", "bmp", "jpg", "tga", "webp", "mp3", "ogg", "vorbis",
    "navigation_3d", "interactive_music", "jsonrpc", "visual_shader",
)
PRUNED_MODULES = (
    "godot_physics_2d", "godot_physics_3d", "jolt_physics", "navigation_2d",
    "basis_universal", "bcdec", "betsy", "cvtt", "etcpak", "msdfgen", "svg", "text_server_fb",
    "camera", "csg", "dds", "enet", "fbx", "gltf", "gridmap", "hdr", "ktx", "meshoptimizer",
    "mobile_vr", "multiplayer", "noise", "openxr", "raycast", "theora", "tinyexr", "upnp",
    "vhacd", "webrtc", "websocket", "webxr", "xatlas_unwrap",
)


class TemplatePruningTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.profile = runpy.run_path(str(builder.DEFAULT_PROFILE))
        args = builder.build_scons_args("android", jobs=2)
        cls.android = dict(arg.split("=", 1) for arg in args if "=" in arg)

    def test_release_uses_speed_optimization_and_android_thin_lto(self) -> None:
        for key, value in {
            "target": "template_release",
            "production": "yes",
            "optimize": "speed",
            "debug_symbols": "no",
            "separate_debug_symbols": "no",
            "vulkan": "no",
        }.items():
            with self.subTest(option=key):
                self.assertEqual(self.profile[key], value)
                self.assertEqual(self.android.get(key, value), value)
        self.assertEqual(self.android["lto"], "thin")
        self.assertNotIn("lto", self.profile)

    def test_viewport_and_server_bindings_remain_available(self) -> None:
        for flag in (
            "disable_3d", "disable_physics_2d", "disable_physics_3d",
            "disable_navigation_2d", "disable_navigation_3d", "disable_xr",
        ):
            with self.subTest(option=flag):
                self.assertNotIn(flag, self.profile)
                self.assertNotIn(flag, self.android)

    def test_runtime_codecs_and_managed_classes_are_enabled(self) -> None:
        for module in REQUIRED_MODULES:
            with self.subTest(module=module):
                key = f"module_{module}_enabled"
                self.assertEqual(self.profile[key], "yes")
                self.assertEqual(self.android.get(key, "yes"), "yes")

    def test_unused_modules_are_disabled(self) -> None:
        for module in PRUNED_MODULES:
            with self.subTest(module=module):
                key = f"module_{module}_enabled"
                self.assertEqual(self.profile[key], "no")
                self.assertEqual(self.android.get(key, "no"), "no")

    def test_resolved_modules_reject_missing_codec_or_unexpected_backend(self) -> None:
        header = "".join(f"#define MODULE_{name.upper()}_ENABLED\n" for name in REQUIRED_MODULES)
        builder.verify_android_modules(header)
        with self.assertRaisesRegex(RuntimeError, "module_mp3_enabled"):
            builder.verify_android_modules(header.replace("#define MODULE_MP3_ENABLED\n", ""))
        with self.assertRaisesRegex(RuntimeError, "module_jolt_physics_enabled"):
            builder.verify_android_modules(header + "#define MODULE_JOLT_PHYSICS_ENABLED\n")

    def test_template_selection_prefers_mono_and_rejects_ambiguous_builds(self) -> None:
        for platform, stem, suffix in (
            ("windows", "godot.windows.template_release.x86_64", ".exe"),
            ("ios", "libgodot.ios.template_release.arm64", ".a"),
        ):
            with self.subTest(platform=platform), tempfile.TemporaryDirectory() as tmp:
                bin_dir = Path(tmp) / "bin"
                bin_dir.mkdir()
                (bin_dir / f"{stem}{suffix}").touch()
                mono = bin_dir / f"{stem}.mono{suffix}"
                mono.touch()
                self.assertEqual(builder.find_built_binary(bin_dir, platform), mono)

                (bin_dir / f"{stem}.other.mono{suffix}").touch()
                with self.assertRaisesRegex(RuntimeError, "Ambiguous"):
                    builder.find_built_binary(bin_dir, platform)

    def test_android_template_cache_tracks_installed_toolchain(self) -> None:
        workflow = (REPO_ROOT / ".github/workflows/custom-templates.yml").read_text(encoding="utf-8")
        android = workflow.split("  build-android:", 1)[1].split("  build-ios:", 1)[0]
        job, steps = android.split("    steps:", 1)
        install = next(line for line in steps.splitlines() if '"$SDKMANAGER" --sdk_root=' in line and "ndk;" in line)
        self.assertIn('ANDROID_NDK_ROOT=$SDK_ROOT/ndk/${ANDROID_NDK_VERSION}', steps)
        keys = []
        for action in ("restore", "save"):
            step, = (s for s in steps.split("      - name:") if f"uses: actions/cache/{action}@" in s)
            key, = (line.strip() for line in step.splitlines() if line.strip().startswith("key:"))
            keys.append(key)
        self.assertEqual(keys[0], keys[1])
        for package, variable, version in (
            ("ndk", "ANDROID_NDK_VERSION", "29.0.14206865"),
            ("platforms", "ANDROID_SDK_PLATFORM", "android-36"),
            ("build-tools", "ANDROID_BUILD_TOOLS_VERSION", "36.1.0"),
        ):
            with self.subTest(package=package):
                self.assertIn(f'{variable}: "{version}"', job)
                self.assertIn(f'"{package};${{{variable}}}"', install)
                self.assertIn("${{ env." + variable + " }}", keys[0])

    def test_android_preset_keeps_gradle_disabled(self) -> None:
        presets = configparser.ConfigParser(interpolation=None)
        presets.read(REPO_ROOT / "godot" / "export_presets.cfg", encoding="utf-8")
        android, = (name for name in presets.sections() if presets[name].get("platform") == '"Android"')
        self.assertEqual(presets[f"{android}.options"]["gradle_build/use_gradle_build"], "false")


if __name__ == "__main__":
    unittest.main()

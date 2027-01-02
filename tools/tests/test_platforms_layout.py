import json
import os
from pathlib import Path
import plistlib
import re
import shutil
import subprocess
import sys
import tempfile
import unittest
import xml.etree.ElementTree as ET


PLATFORMS = Path(__file__).resolve().parents[2] / "platforms"
ANDROID = PLATFORMS / "android"
MAIN = ANDROID / "app/src/main"
KOTLIN = MAIN / "java/com/lwsmf/remake"
IOS = PLATFORMS / "ios"
HARMONY = PLATFORMS / "harmony/entry/src/main"
PACKAGE = "com.lwsmf.remake"
ATTR = "{http://schemas.android.com/apk/res/android}"


def text(path: Path) -> str:
    return path.read_text(encoding="utf-8")


def sources():
    excluded = {"build", ".gradle", ".hvigor", "oh_modules", "libs", "__pycache__", "rawfile"}
    for root, dirs, names in os.walk(PLATFORMS):
        dirs[:] = [name for name in dirs if name not in excluded and not name.endswith(".xcodeproj")]
        for name in names:
            if name not in {"local.properties", ".DS_Store"}:
                yield Path(root) / name


class PlatformsLayoutTest(unittest.TestCase):
    def test_host_trees(self):
        expected = {
            PLATFORMS: ["README.md", "stage_assets.py"],
            ANDROID: ["settings.gradle.kts", "build.gradle.kts", "app/build.gradle.kts", "build_android.sh"],
            MAIN: ["AndroidManifest.xml", "res/values/styles.xml", "res/xml/save_paths.xml"],
            KOTLIN: ["LwsmfGameActivity.kt", "LanIpHelper.kt", "HostFiles.kt"],
            IOS: ["project.yml", "Info.plist", "Sources/main.m", "Sources/LwsmfIosHost.h",
                  "Sources/LwsmfIosHost.m", "build_ios.sh"],
            PLATFORMS / "macos": ["Info.plist", "bundle_app.sh"],
            PLATFORMS / "linux": ["AppRun", "lwsmf.desktop", "build_appimage.sh", "lwsmf.svg"],
            PLATFORMS / "harmony": ["AppScope/app.json5"],
            HARMONY: ["module.json5", "ets/entryability/EntryAbility.ets", "ets/pages/Index.ets",
                      "cpp/CMakeLists.txt", "cpp/napi_bridge.cpp", "resources/base/profile/main_pages.json"],
        }
        for folder, names in expected.items():
            for name in names:
                with self.subTest(host=folder.relative_to(PLATFORMS), file=name):
                    self.assertTrue((folder / name).is_file())
                    self.assertGreater((folder / name).stat().st_size, 0)

    def test_host_sources_are_utf8_lf(self):
        for path in [*sources(), Path(__file__), Path(__file__).with_name("__init__.py")]:
            with self.subTest(file=path.name):
                source = path.read_bytes().decode("utf-8")
                self.assertFalse(source.startswith("\ufeff"))
                self.assertNotIn("\r", source)

    def test_shell_syntax(self):
        bash = shutil.which("bash")
        self.assertIsNotNone(bash, "Bash must be on PATH")
        for path in sources():
            if path.suffix == ".sh" or path.name == "AppRun":
                with self.subTest(script=path.name):
                    result = subprocess.run([bash, "-n", path.name], cwd=path.parent,
                                            capture_output=True, text=True, errors="replace", timeout=15)
                    self.assertEqual(result.returncode, 0, result.stderr)

    def test_android_landscape_and_permissions(self):
        manifest = ET.parse(MAIN / "AndroidManifest.xml")
        activities = manifest.findall("./application/activity")
        self.assertEqual(len(activities), 1)
        activity = activities[0]
        self.assertEqual(activity.get(ATTR + "name"), ".LwsmfGameActivity")
        self.assertEqual(activity.get(ATTR + "screenOrientation"), "sensorLandscape")
        self.assertEqual(set(activity.attrib[ATTR + "configChanges"].split("|")), {
            "orientation", "screenSize", "screenLayout", "smallestScreenSize", "keyboardHidden", "uiMode", "density",
        })
        theme = manifest.find("application").attrib[ATTR + "theme"].split("/")[-1]
        styles = ET.parse(MAIN / "res/values/styles.xml")
        items = {item.get("name"): item.text for item in styles.findall(f"./style[@name='{theme}']/item")}
        self.assertEqual(items["android:windowLayoutInDisplayCutoutMode"], "shortEdges")
        self.assertEqual(items["android:windowFullscreen"], "true")
        self.assertEqual({node.get(ATTR + "name") for node in manifest.getroot() if node.tag.startswith("uses-permission")}, {
            "android.permission.INTERNET", "android.permission.ACCESS_NETWORK_STATE", "android.permission.ACCESS_WIFI_STATE",
        })
        provider = manifest.find("./application/provider")
        self.assertEqual(provider.get(ATTR + "authorities"), "${applicationId}.saveprovider")
        self.assertEqual(provider.get(ATTR + "exported"), "false")
        paths = ET.parse(MAIN / "res/xml/save_paths.xml")
        self.assertEqual([(node.tag, node.get("path")) for node in paths.getroot()], [("cache-path", "save-exports/")])

    def test_android_sdk_audio_and_pak(self):
        gradle = text(ANDROID / "app/build.gradle.kts")
        self.assertIn(f'applicationId = "{PACKAGE}"', gradle)
        for key, value in {"minSdk": 26, "compileSdk": 36, "targetSdk": 36}.items():
            self.assertEqual(re.findall(rf"(?m)^\s*{key}\s*=\s*(\d+)\s*$", gradle), [str(value)])
        for key, values in {"androidResources.noCompress": {"pak", "br", "lwsbin"},
                            "ndk.abiFilters": {"arm64-v8a"}}.items():
            match = re.search(rf"(?m)^\s*{re.escape(key)}\s*\+=\s*listOf\(([^)]*)\)", gradle)
            self.assertIsNotNone(match, key)
            self.assertEqual(set(re.findall(r'"([^"]+)"', match[1])), values)
        for path in sources():
            if path.is_relative_to(ANDROID):
                self.assertNotRegex(text(path).lower(), r"oboe|libc\+\+_shared", path.name)
        self.assertIn("ZIP_STORED", text(ANDROID / "build_android.sh"))

    def test_android_callbacks_and_staging(self):
        host = text(KOTLIN / "LwsmfGameActivity.kt")
        for method in ("nativeSetInsets", "nativeSetLanIpv4Hint", "nativeOnAudioFocus", "nativeOnBackPressed",
                       "nativeSetMediaPakFd", "nativeAssetsReady", "nativeImportSave", "nativeExportSave"):
            self.assertIn(f"external fun {method}(", host)
            self.assertGreater(host.count(method), 1)
        for token in ("SDK_INT >= 30", "SDK_INT >= 31", "Surface.CHANGE_FRAME_RATE_ALWAYS",
                      "Surface.FRAME_RATE_COMPATIBILITY_FIXED_SOURCE", "nativeOnAudioFocus(gain, 30)",
                      "Type.displayCutout()", "Type.systemBars()", "OpenDocument()", "CreateDocument(",
                      'openFd("game/media.pak")', "pak.startOffset", "pak.length"):
            self.assertIn(token, host)
        files = text(KOTLIN / "HostFiles.kt")
        self.assertIn('context.filesDir.resolve("bundled-data")', files)
        self.assertNotRegex(files, r'filesDir\.delete|resolve\("Save"\)|uri\.(?:path|toString)')
        for token in ("ATOMIC_MOVE", "SCHEME_CONTENT", "total <= limit", "zip.size() in 1..1024",
                      "entry.size in 0..remaining", "crc.value == entry.crc"):
            self.assertIn(token, files)
        lan = text(KOTLIN / "LanIpHelper.kt")
        for token in ("TRANSPORT_WIFI", "NET_CAPABILITY_NOT_VPN", "TRANSPORT_CELLULAR", "TRANSPORT_VPN",
                      "Inet4Address", "isSiteLocalAddress", "!it.isLoopbackAddress", "!it.isLinkLocalAddress"):
            self.assertIn(token, lan)

    def test_android_pak_fd_ownership_transfers_only_on_success(self):
        host = text(KOTLIN / "LwsmfGameActivity.kt")
        transfer = host[host.index('assets.openFd("game/media.pak")'):]
        detach = transfer.index("val detachedFd = pak.parcelFileDescriptor.detachFd()")
        self.assertLess(transfer.index("val offset = pak.startOffset"), detach)
        self.assertLess(transfer.index("val length = pak.length"), detach)
        self.assertNotIn("pak.parcelFileDescriptor.fd", transfer)
        self.assertRegex(transfer[detach:], (
            r"var accepted = false\s+try\s*\{\s*"
            r"accepted = nativeSetMediaPakFd\(detachedFd, offset, length\)\s+accepted\s*"
            r"\} finally \{\s*if \(!accepted\) ParcelFileDescriptor\.adoptFd\(detachedFd\)\.close\(\)"
        ))

    def test_ios_and_harmony_shell_c_abi(self):
        harmony = text(HARMONY / "cpp/napi_bridge.cpp")
        for path in (IOS / "Sources/LwsmfIosHost.h", HARMONY / "cpp/napi_bridge.cpp"):
            declarations = text(path).splitlines()
            for signature in (
                "const char *lwsmf_shell_version(void);",
                "int lwsmf_shell_ios_main(int argc, char *argv[]);",
                "void lwsmf_shell_set_insets(uint32_t left, uint32_t top, uint32_t right, uint32_t bottom);",
                "bool lwsmf_shell_set_lan_ipv4_hint(uint32_t address);",
                "void lwsmf_shell_on_audio_focus(bool focused);",
                "void lwsmf_shell_on_lifecycle(uint32_t tag);",
            ):
                with self.subTest(file=path.name, signature=signature):
                    self.assertIn(signature, declarations)
        host = text(IOS / "Sources/LwsmfIosHost.m")
        self.assertIn("uint32_t address = 0;", host)
        self.assertIn("ntohl(sin->sin_addr.s_addr)", host)
        self.assertIn("lwsmf_shell_set_lan_ipv4_hint(address);", host)
        self.assertIn("lwsmf_shell_on_lifecycle(foreground ? 1u : 0u);", harmony)
        self.assertNotIn("lwsmf_shell_harmony_foreground", harmony)
        for source in (host, harmony):
            self.assertNotRegex(source, r"lwsmf_shell_on_audio_focus\([^;]*,")

    def test_ios_landscape_and_capabilities(self):
        info = plistlib.loads((IOS / "Info.plist").read_bytes())
        self.assertEqual(info["CFBundleIdentifier"], PACKAGE)
        self.assertIn("UISupportedInterfaceOrientations", info)
        for key, values in info.items():
            if key.startswith("UISupportedInterfaceOrientations"):
                self.assertCountEqual(values, ["UIInterfaceOrientationLandscapeLeft", "UIInterfaceOrientationLandscapeRight"])
        self.assertNotIn("Portrait", str(info))
        for flag in ("CADisableMinimumFrameDurationOnPhone", "UIFileSharingEnabled", "LSSupportsOpeningDocumentsInPlace"):
            self.assertIs(info[flag], True)
        self.assertTrue(info["NSLocalNetworkUsageDescription"].strip())
        project = text(IOS / "project.yml")
        for token in (PACKAGE, 'IPHONEOS_DEPLOYMENT_TARGET: "15.0"', "liblwsmf_shell.a", "buildPhase: resources"):
            self.assertIn(token, project)
        for framework in ("Metal", "QuartzCore", "AudioToolbox", "AVFoundation", "UIKit", "UniformTypeIdentifiers", "GameController"):
            self.assertIn(f"- sdk: {framework}.framework", project)
        self.assertIn("lwsmf_shell_ios_main(argc, argv)", text(IOS / "Sources/main.m"))
        host = text(IOS / "Sources/LwsmfIosHost.m")
        for token in ("AVAudioSessionInterruptionNotification", "AVAudioSessionRouteChangeNotification",
                      "UIDocumentPickerViewController", "stopAccessingSecurityScopedResource", "getifaddrs", '"en0"',
                      "lwsmf_shell_on_audio_focus(", "lwsmf_shell_set_insets(", "lwsmf_shell_set_lan_ipv4_hint("):
            self.assertIn(token, host)

    def test_desktop_targets(self):
        info = plistlib.loads((PLATFORMS / "macos/Info.plist").read_bytes())
        self.assertEqual(info["CFBundleIdentifier"], PACKAGE)
        self.assertIs(info["NSHighResolutionCapable"], True)
        self.assertEqual(info["LSMinimumSystemVersion"], "12.0")
        mac = text(PLATFORMS / "macos/bundle_app.sh")
        for token in ("aarch64-apple-darwin", "release-dist", "LWSMF.app", "codesign --force --sign -"):
            self.assertIn(token, mac)
        linux = text(PLATFORMS / "linux/build_appimage.sh")
        for token in ("x86_64-unknown-linux-gnu", "release-dist", "--features xdg-portal", "ldd", "libgtk", "appimagetool"):
            self.assertIn(token, linux)

    def test_harmony_landscape_and_native_start_order(self):
        app = json.loads(text(PLATFORMS / "harmony/AppScope/app.json5"))["app"]
        self.assertEqual(app["bundleName"], PACKAGE)
        module = json.loads(text(HARMONY / "module.json5"))["module"]
        self.assertEqual(module["mainElement"], "EntryAbility")
        self.assertEqual([item["orientation"] for item in module["abilities"]], ["auto_rotation_landscape"])
        ability = text(HARMONY / module["abilities"][0]["srcEntry"])
        inject = ability.index("this.configured = shell.setFilesDir(this.context.filesDir)")
        guard = ability.index("if (!this.configured) return;", ability.index("onWindowStageCreate("))
        self.assertLess(inject, guard)
        self.assertLess(guard, ability.index("stage.loadContent('pages/Index')"))
        for token in ("onBackground()", "onForeground()", "AUTO_ROTATION_LANDSCAPE", "setWindowLayoutFullScreen(true)"):
            self.assertIn(token, ability)
        page = text(HARMONY / "ets/pages/Index.ets")
        for token in ("type: XComponentType.SURFACE", "libraryname: 'lwsmf_shell'", "DocumentViewPicker", "copySave("):
            self.assertIn(token, page)
        bridge = text(HARMONY / "cpp/napi_bridge.cpp")
        start = bridge[bridge.index("void created("):bridge.index("void changed(")]
        self.assertLess(start.index("if (filesDir.empty()"), start.index("lwsmf_shell_harmony_start("))
        self.assertRegex(bridge, r"if \(!lwsmf_shell_set_files_dir\(path\)\) return boolean\(env, false\);\s*filesDir = path;")
        for token in ("OH_NativeXComponent_RegisterCallback", "OH_NativeVSync_RequestFrame", "OH_NativeVSync_Destroy",
                      "OH_AudioRenderer_Start", "OH_AudioRenderer_Release", "napi_module_register"):
            self.assertIn(token, bridge)
        self.assertIn("liblwsmf_shell.a", text(HARMONY / "cpp/CMakeLists.txt"))

    def test_asset_injection_fails_closed_and_smoke_drops_stale_data(self):
        with tempfile.TemporaryDirectory() as temp:
            base = Path(temp)
            script = base / "stage_assets.py"
            script.write_bytes((PLATFORMS / script.name).read_bytes())
            game = base / "ios/build/game"
            source = base / "data"
            source.mkdir()
            env = os.environ.copy()
            env["LWSMF_ASSETS"] = str(source)

            def run(*args):
                return subprocess.run([sys.executable, str(script), str(game), *args], env=env,
                                      capture_output=True, timeout=15).returncode

            self.assertNotEqual(run(), 0)
            pak = source / "media.pak"
            pak.touch()
            self.assertNotEqual(run(), 0)
            pak.write_bytes(b"fixture")
            self.assertEqual(run(), 0)
            self.assertEqual((game / pak.name).read_bytes(), pak.read_bytes())
            (source / "Save").mkdir()
            self.assertNotEqual(run(), 0)
            del env["LWSMF_ASSETS"]
            self.assertNotEqual(run(), 0)
            self.assertEqual(run("--allow-empty-assets"), 0)
            self.assertEqual(list(game.iterdir()), [])

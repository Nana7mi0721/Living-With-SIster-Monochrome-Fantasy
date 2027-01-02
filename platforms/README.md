# Native hosts

The five hosts own platform lifecycle, file pickers and packaging, not game logic or save decoding.
This checkout does **not** contain the `lwsmf-shell` Cargo package. The declarations below are the
integration contract, not evidence of a successful engine link. The structural tests run without a
device SDK, signing identity, engine or game data.

## Building

Run the following from the repository root. Use Bash, Python 3.10+, Cargo with the indicated targets
installed, and a locked workspace containing `lwsmf-shell`. Set `LWSMF_ASSETS` to a dedicated, trusted
directory of prepared runtime data with a nonempty `media.pak` at its root. Do not point it at a
project, user data or installation directory. The scripts copy into ignored build directories only.
The host looks for `game/media.pak` and its siblings; update data by rebuilding, not by modifying saves.

| Host | Command or integration | Requirements and output |
| --- | --- | --- |
| Android | `bash platforms/android/build_android.sh` | SDK 36 (`ANDROID_HOME`), NDK (`ANDROID_NDK_HOME`), JDK 17, Gradle 8.11.1 and cargo-ndk; arm64 unsigned release APK. The verifier requires the Rust library alone and a stored, nonempty pak. |
| iOS | `bash platforms/ios/build_ios.sh` | Xcode with iOS device SDK, XcodeGen and `aarch64-apple-ios`; unsigned `.app` in a fresh `ios/build/products.*` directory. With `LWSMF_ASSETS` unset, `--allow-empty-assets` permits a compile-only smoke build. Do not distribute it. |
| macOS | `bash platforms/macos/bundle_app.sh [--ad-hoc]` | Xcode tools and `aarch64-apple-darwin`; `LWSMF.app` under `macos/build`. Resolve data via the bundle's Resources directory. |
| Linux | `bash platforms/linux/build_appimage.sh` | Native x86_64 GNU/Linux, `ldd`, `appimagetool` and a desktop shell with the `xdg-portal` feature. AppRun passes `LWSMF_GAME_DIR`; install an XDG desktop portal backend for file dialogs. |
| HarmonyOS NEXT | Import the Stage sources into a DevEco workspace. | Configure the entry native build to use `src/main/cpp/CMakeLists.txt`. Supply `entry/libs/arm64-v8a/liblwsmf_shell.a` and game resources under `entry/src/main/resources/rawfile/game`. Use the target SDK's native window, VSync and OHAudio libraries. |

Use the same application ID **and** signing identity for an Android upgrade. Set `LWSMF_VERSION_CODE`
above the installed version. Never uninstall or clear storage to upgrade. `files/Save/` belongs to the
engine; only `files/bundled-data/` is versioned by the host. Test an upgrade on a disposable profile
with known saves before release. Signing, store provisioning and distribution are outside these scripts.

## Engine boundary

- Cargo outputs: `lwsmf-shell` desktop executable, `liblwsmf_shell.so` Android cdylib with the
  AndroidX GameActivity entry points, and `liblwsmf_shell.a` Apple mobile / HarmonyOS staticlib.
  Use the Android native audio backend for API 26 and up. Export the Kotlin instance methods from
  `com.lwsmf.remake.LwsmfGameActivity` via JNI. Do not start reading data until `nativeAssetsReady`.
  `nativeSetMediaPakFd` takes ownership of the detached descriptor only on success. Respect the supplied
  offset and length and close it at replacement or shutdown. Kotlin closes it on rejection or exception.
  Call `pickImport()` or `pickExport()` for SAF.
- On iOS the Rust entry owns UIKit and Metal. Call `lwsmf_ios_attach` on the main thread after installing
  the root controller, `lwsmf_ios_refresh_lan` when opening LAN transfer and `lwsmf_ios_pick_save` for
  document actions. See `ios/Sources/LwsmfIosHost.h` for the C ABI. Insets are physical pixels in
  left/top/right/bottom order. The C ABI takes host-order IPv4 integers (zero clears the hint); hints
  never authorize peers. Audio focus is boolean; Rust applies the 30 ms ramp. Lifecycle tags are
  suspended (0), resumed (1), memory warning (2) and back pressed (3).
- HarmonyOS registers N-API without starting the engine. `setFilesDir` must succeed before page load;
  surface creation starts rendering. Borrow the native window only until destruction. Return stereo
  signed 16-bit PCM at 48 kHz from the audio callback without blocking. Long-press for save transfer.
- Save functions take borrowed private paths, not provider URIs. Import must validate the actual format,
  entry names, sizes, expansion and integrity and commit atomically before returning. Never trust an
  extension or host preflight alone. Export writes a bounded ZIP to the requested staging path. Both
  functions are synchronous and return success; never retain paths beyond the call. Handle shutdown
  and callbacks from file workers safely. The host removes the temporary file after the transfer.

## Verification

`python -m unittest discover -s tools -p "test_*.py"` includes the platform tests. To run just these
checks use `python -m unittest discover -s tools/tests -p "test_platforms_layout.py"`. Bash must be on
PATH. The tests cover source layout, permissions, landscape and frame-rate settings, staging guards,
bridge order and shell syntax. They do not substitute for linking, device lifecycle or upgrade tests.

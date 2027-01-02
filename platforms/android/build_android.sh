#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "$0")"
: "${ANDROID_HOME:?Android SDK required}" "${ANDROID_NDK_HOME:?Android NDK required}"
[[ -f "$ANDROID_HOME/platforms/android-36/android.jar" && -f "$ANDROID_NDK_HOME/source.properties" ]] || {
    echo 'Install Android SDK 36 and the selected NDK.' >&2
    exit 1
}
export CARGO_TARGET_DIR="$PWD/../../target"
python3 ../stage_assets.py app/build/injected/assets/game
cargo ndk -t arm64-v8a -p 26 -o "$PWD/app/build/injected/jniLibs" build \
    --locked --profile release-dist --package lwsmf-shell --lib
gradle --no-daemon -PlwsmfVersionCode="${LWSMF_VERSION_CODE:-1}" :app:assembleRelease
python3 - app/build/outputs/apk/release/app-release-unsigned.apk <<'PY'
from pathlib import Path
import sys
import zipfile

with zipfile.ZipFile(sys.argv[1]) as apk:
    libraries = [name for name in apk.namelist() if name.endswith(".so")]
    if libraries != ["lib/arm64-v8a/liblwsmf_shell.so"]:
        sys.exit("Unexpected APK native libraries")
    path = "assets/game/media.pak"
    if apk.namelist().count(path) != 1:
        sys.exit("Expected one media.pak")
    member = apk.getinfo(path)
    expected = Path("app/build/injected", path).stat().st_size
    if not expected or member.file_size != expected or member.compress_type != zipfile.ZIP_STORED:
        sys.exit("Invalid or compressed media.pak")
PY

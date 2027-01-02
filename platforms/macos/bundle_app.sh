#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "$0")"
if [[ $# -gt 1 || ( $# -eq 1 && $1 != --ad-hoc ) ]]; then
    echo 'Usage: bundle_app.sh [--ad-hoc]' >&2
    exit 2
fi
export CARGO_TARGET_DIR="$PWD/../../target" MACOSX_DEPLOYMENT_TARGET=12.0
target=aarch64-apple-darwin
cargo build --locked --target "$target" --profile release-dist --package lwsmf-shell --bin lwsmf-shell
mkdir -p build
app="$(mktemp -d build/bundle.XXXXXXXX)/LWSMF.app"
mkdir -p "$app/Contents/MacOS"
install -m 755 "$CARGO_TARGET_DIR/$target/release-dist/lwsmf-shell" "$app/Contents/MacOS/LWSMF"
install -m 644 Info.plist "$app/Contents/Info.plist"
python3 ../stage_assets.py "$app/Contents/Resources/game"
if [[ ${1:-} == --ad-hoc ]]; then
    codesign --force --sign - "$app"
    codesign --verify --strict "$app"
fi
printf '%s\n' "$app"

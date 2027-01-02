#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "$0")"
export CARGO_TARGET_DIR="$PWD/../../target"
target=x86_64-unknown-linux-gnu
cargo build --locked --target "$target" --profile release-dist --package lwsmf-shell \
    --bin lwsmf-shell --no-default-features --features xdg-portal
binary="$CARGO_TARGET_DIR/$target/release-dist/lwsmf-shell"
links=$(LC_ALL=C ldd "$binary")
if grep -Eiq 'libgtk|not found' <<<"$links"; then
    echo 'GTK or unresolved shared library in Linux binary' >&2
    exit 1
fi
mkdir -p build
output=$(mktemp -d build/bundle.XXXXXXXX)
app="$output/LWSMF.AppDir"
mkdir -p "$app/usr/bin" "$app/usr/share/applications" "$app/usr/share/icons/hicolor/scalable/apps"
install -m 755 "$binary" "$app/usr/bin/lwsmf"
install -m 755 AppRun "$app/AppRun"
install -m 644 lwsmf.desktop "$app/usr/share/applications/"
install -m 644 lwsmf.svg "$app/usr/share/icons/hicolor/scalable/apps/"
ln -s usr/share/applications/lwsmf.desktop "$app/lwsmf.desktop"
ln -s usr/share/icons/hicolor/scalable/apps/lwsmf.svg "$app/lwsmf.svg"
python3 ../stage_assets.py "$app/usr/share/lwsmf/game"
ARCH=x86_64 appimagetool "$app" "$output/LWSMF-x86_64.AppImage"

#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "$0")"
if [[ $# -gt 1 || ( $# -eq 1 && $1 != --allow-empty-assets ) ]]; then
    echo 'Usage: build_ios.sh [--allow-empty-assets]' >&2
    exit 2
fi
python3 ../stage_assets.py build/game "$@"
export CARGO_TARGET_DIR="$PWD/../../target" IPHONEOS_DEPLOYMENT_TARGET=15.0
cargo build --locked --profile release-dist --target aarch64-apple-ios --package lwsmf-shell --lib
xcodegen generate --spec project.yml
products=$(mktemp -d "$PWD/build/products.XXXXXXXX")
xcodebuild -project LWSMF.xcodeproj -target LWSMF -configuration Release -sdk iphoneos \
    CONFIGURATION_BUILD_DIR="$products" CODE_SIGNING_ALLOWED=NO build
if [[ $# -eq 0 || -n ${LWSMF_ASSETS:-} ]]; then
    pak="$products/LWSMF.app/game/media.pak"
    [[ -s "$pak" ]] && cmp -s build/game/media.pak "$pak" || {
        echo 'Missing or mismatched bundled media.pak' >&2
        exit 1
    }
fi

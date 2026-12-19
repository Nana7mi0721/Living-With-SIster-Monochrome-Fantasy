#!/usr/bin/env bash
# Thin compatibility wrapper delegating to tools/release/android_packager.py.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PYTHON_BIN="${PYTHON_BIN:-${PYTHON:-$(command -v python3 2>/dev/null || command -v python 2>/dev/null || true)}}"
[ -n "$PYTHON_BIN" ] || { echo "ERROR: python not found (set PYTHON_BIN=...)" >&2; exit 2; }
export PYTHONPATH="$ROOT/tools${PYTHONPATH:+:$PYTHONPATH}"
exec "$PYTHON_BIN" -m release.android_packager "$@"

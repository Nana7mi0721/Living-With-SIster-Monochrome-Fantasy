"""Write a minimal synthetic game for the headless CI verifier."""

import hashlib
import json
import struct
import sys
from pathlib import Path


def write_fixture(root: Path) -> None:
    root.mkdir(parents=True)
    artifacts = {}
    for key, filename, contents in (
        ("database", "database.json", b'{"cdata":{"types":[{"fields":[],"rows":[{}]}]}}'),
        ("programs", "programs.lwsbin", struct.pack("<8sI16x4Q", b"LWSBIN01", 1, 60, 60, 60, 60)),
    ):
        (root / filename).write_bytes(contents)
        artifacts[key] = {"path": filename, "bytes": len(contents), "sha256": hashlib.sha256(contents).hexdigest()}
    manifest = {
        "schema": "wolf.manifest", "schema_version": 1, "assets": [], "artifacts": artifacts,
        "counts": {"maps": 0, "common_events": 0, "slots": 0},
    }
    (root / "manifest.json").write_text(json.dumps(manifest), encoding="utf-8")


if __name__ == "__main__":
    write_fixture(Path(sys.argv[1]))

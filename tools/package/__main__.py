"""Command line interface for Rust distribution tooling."""

from __future__ import annotations

import argparse
import sys
from pathlib import Path

from . import REPO
from .auditor import audit_rust
from .platforms import PLATFORMS, select_platforms
from .redact import ReleaseError, redact
from .release import release_six


class Parser(argparse.ArgumentParser):
    def error(self, message: str) -> None:
        super().error("invalid arguments; see --help")


def main(argv: list[str] | None = None) -> int:
    parser = Parser(prog="python -m tools.package")
    commands = parser.add_subparsers(dest="command", required=True)
    release = commands.add_parser("release-six", help="stage a versioned release or plan")
    release.add_argument("--version", required=True)
    release.add_argument("--out", type=Path, required=True, help="parent of the new version directory")
    release.add_argument("--platforms", default=",".join(PLATFORMS), help=",".join(PLATFORMS))
    release.add_argument("--dry-run", action="store_true", help="write plans, not binaries or assets")
    release.add_argument("--assets-dir", type=Path, help="root containing game_data and work/all/media.pak")
    audit = commands.add_parser("audit-rust", help="check workspace and platform redlines")
    audit.add_argument("--repo", type=Path, default=REPO)
    commands.add_parser("tui", help="start interactive console")
    args = parser.parse_args(argv)
    try:
        if args.command == "tui":
            from .tui.app import main as console
            return console()
        if args.command == "audit-rust":
            errors = audit_rust(args.repo)
            for error in errors:
                print(error, file=sys.stderr)
            print(f"Rust audit: {len(errors)} violations")
            return int(bool(errors))
        release_six(args.version, args.out, select_platforms(args.platforms),
                    dry_run=args.dry_run, assets_dir=args.assets_dir)
        return 0
    except ReleaseError as exc:
        print(redact(str(exc)), file=sys.stderr)
    except (OSError, ValueError):
        print("Cannot read inputs or stage output; check files and tools", file=sys.stderr)
    return 1


if __name__ == "__main__":
    raise SystemExit(main())

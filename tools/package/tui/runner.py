"""Console state and actions, independent of terminal I/O."""

from __future__ import annotations

from dataclasses import dataclass
from pathlib import Path
from typing import Callable

from ..manifest import check_version
from ..platforms import PLATFORMS, select_platforms
from ..redact import ReleaseError
from ..release import release_six


@dataclass
class State:
    version: str = "preview"
    out: Path = Path("dist")
    platforms: tuple[str, ...] = tuple(PLATFORMS)
    dry_run: bool = True
    assets_dir: Path | None = None
    audits: bool = True

    def update(self, action: str, value: str = "") -> None:
        if action == "p":
            self.platforms = select_platforms(value)
        elif action == "d":
            self.dry_run = not self.dry_run
            if not self.dry_run:
                self.audits = True
        elif action == "a":
            self.assets_dir = Path(value) if value else None
        elif action == "g":
            if not self.dry_run:
                raise ReleaseError("audit gates are mandatory for live builds")
            self.audits = not self.audits
        elif action == "v":
            check_version(value)
            self.version = value
        elif action == "o" and value:
            self.out = Path(value)
        else:
            raise ReleaseError("unknown command or missing input")

    def run(self, status: Callable[[str], None] = print) -> dict:
        return release_six(self.version, self.out, self.platforms, dry_run=self.dry_run,
                           assets_dir=self.assets_dir, audits=self.audits, status=status)

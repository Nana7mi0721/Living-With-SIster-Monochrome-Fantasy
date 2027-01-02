"""Interactive line mode with a read-only fallback for redirected streams."""

import sys

from ..platforms import PLATFORMS
from ..redact import ReleaseError, redact
from .runner import State
from .views import menu, summary

PROMPTS = {
    "p": "Platforms (comma-separated: " + ",".join(PLATFORMS) + "): ",
    "a": "Assets directory (empty to disable): ",
    "v": "Version: ",
    "o": "Output root: ",
}


def main() -> int:
    state = State()
    if not sys.stdin.isatty() or not sys.stdout.isatty():
        print(menu(state))
        print("Non-TTY: no build started. Use python -m tools.package release-six --help")
        return 0
    while True:
        print(menu(state))
        try:
            action = input("> ").strip().lower()
            if action == "q":
                return 0
            if action == "r":
                if state.dry_run or input("Build live release? [y/N] ").strip().lower() == "y":
                    print(summary(state.run()))
            else:
                state.update(action, input(PROMPTS[action]).strip() if action in PROMPTS else "")
        except ReleaseError as exc:
            print(redact(str(exc)))
        except (OSError, ValueError):
            print("Cannot read inputs or stage output; check files and tools")
        except (KeyboardInterrupt, EOFError):
            return 0

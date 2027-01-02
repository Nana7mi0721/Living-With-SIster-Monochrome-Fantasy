"""Keep local paths and command diagnostics out of release reports."""

import re

_PATH = re.compile(r"(?i)(?:[a-z]:[/\\]|\\\\|(?<![\w./])/(?!/)|~/)[^\r\n]*")
_SENSITIVE = re.compile(r"(?i)\b(?:authorization|password|token|secret|api[_-]?key)\s*[:=].*")


def redact(text: str) -> str:
    return _PATH.sub("<path>", _SENSITIVE.sub("<redacted>", text))


class ReleaseError(Exception):
    """A diagnostic built only from fixed labels, not external process output."""

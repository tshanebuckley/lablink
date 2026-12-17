"""Check that every part carries the same version, and (given one) that it is the tag's.

python scripts/version.py            prints the version
python scripts/version.py v0.1.0     fails unless the parts are all 0.1.0
"""

from __future__ import annotations

import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
PLACES = {
    "core/Cargo.toml": r'^version = "([^"]+)"',
    "bindings/python/pyproject.toml": r'^version = "([^"]+)"',
    "bindings/python/lablink/__init__.py": r'^__version__ = "([^"]+)"',
    "bindings/dotnet/LabLink/LabLink.csproj": r"<Version>([^<]+)</Version>",
    "bindings/dotnet/LabLink.Maui/LabLink.Maui.csproj": r"<Version>([^<]+)</Version>",
}


def main(tag: str | None = None) -> None:
    found = {}
    for place, pattern in PLACES.items():
        m = re.search(pattern, (ROOT / place).read_text(encoding="utf-8"), re.MULTILINE)
        found[place] = m.group(1) if m else None
    versions = set(found.values())
    if len(versions) != 1 or None in versions:
        sys.exit(
            "the parts disagree on the version:\n"
            + "\n".join(f"  {v}  {p}" for p, v in found.items())
        )
    (version,) = versions
    if tag and tag.removeprefix("v") != version:
        sys.exit(
            f"the tag says {tag} but the parts say {version}: set the version in\n  "
            + "\n  ".join(PLACES)
        )
    print(version)


if __name__ == "__main__":
    main(*sys.argv[1:2])

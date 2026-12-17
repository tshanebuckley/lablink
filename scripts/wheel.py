"""Build the Python wheel for one platform: the package with that platform's core library inside.

    python scripts/wheel.py <core library file> <platform tag> [output folder]
    python scripts/wheel.py core/target/release/lablink_core.dll win_amd64

The package loads the library with ctypes, so one wheel serves every Python 3 on that platform
(py3-none-<platform>). Needs: pip install build wheel.
"""

from __future__ import annotations

import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
NAMES = ("liblablink_core.so", "liblablink_core.dylib", "lablink_core.dll")


def main(library: str, platform: str, out: str = "dist") -> None:
    lib = Path(library).resolve()
    if lib.name not in NAMES or not lib.is_file():
        sys.exit(f"{library}: not a built core library ({', '.join(NAMES)})")
    dest = Path(out).resolve()
    dest.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory() as tmp:
        src = Path(tmp) / "python"
        shutil.copytree(
            ROOT / "bindings" / "python",
            src,
            ignore=shutil.ignore_patterns(
                "__pycache__", "*.egg-info", "build", "dist", *NAMES
            ),
        )
        shutil.copy2(lib, src / "lablink" / lib.name)
        shutil.copy2(ROOT / "LICENSE", src / "LICENSE")
        subprocess.run(
            [
                sys.executable,
                "-m",
                "build",
                "--wheel",
                "--outdir",
                str(Path(tmp) / "any"),
                str(src),
            ],
            check=True,
        )
        (any_wheel,) = (Path(tmp) / "any").glob("*.whl")
        subprocess.run(
            [
                sys.executable,
                "-m",
                "wheel",
                "tags",
                "--remove",
                "--platform-tag",
                platform,
                str(any_wheel),
            ],
            check=True,
        )
        for wheel in (Path(tmp) / "any").glob("*.whl"):
            shutil.copy2(wheel, dest / wheel.name)
            print(dest / wheel.name)


if __name__ == "__main__":
    if len(sys.argv) not in (3, 4):
        sys.exit(__doc__)
    main(*sys.argv[1:])

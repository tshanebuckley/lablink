"""The QR code of a session, as a picture (needs the `qr` extra: segno)."""

from __future__ import annotations

import io


def _code(text: str):
    try:
        import segno
    except ImportError as e:  # pragma: no cover - depends on the install
        raise RuntimeError("showing a QR code needs segno: pip install lablink[qr]") from e
    return segno.make(text, error="m")


def png(text: str, scale: int = 8, border: int = 4) -> bytes:
    """The QR code of `text` (a session's qr_text) as PNG bytes, dark on white."""
    out = io.BytesIO()
    _code(text).save(out, kind="png", scale=scale, border=border)
    return out.getvalue()


def matrix(text: str) -> list[list[bool]]:
    """The QR code's modules, row by row (True: dark), to draw it yourself."""
    return [[bool(cell) for cell in row] for row in _code(text).matrix]

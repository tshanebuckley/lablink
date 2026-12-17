"""An in-memory link, for tests and examples: no radio, the packets are handed across directly."""

from __future__ import annotations

from lablink._core import Session


def pump(a: Session, b: Session) -> int:
    """Carry every waiting packet from each session to the other until nothing moves. Returns how
    many packets crossed."""
    n = 0
    moved = True
    while moved:
        moved = False
        for src, dst in ((a, b), (b, a)):
            for packet in src.outputs():
                dst.feed(packet)
                n += 1
                moved = True
    return n

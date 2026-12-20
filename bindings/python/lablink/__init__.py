"""lablink: a short-lived, encrypted link from a phone to a desktop program, opened by a QR code.

    receiver = lablink.Session.receiver("recap", ["recap.metadata"])
    show(receiver.qr_text)                      # the phone scans this
    ... the transport (Bluetooth) carries packets: receiver.feed(packet), receiver.outputs()
    for event in receiver.events(): ...         # Connected, Message, Reply, Closed

The protocol is in the shared core (Rust, loaded here through its C interface); this package adds
the messages (YAML with inline documentation), the QR picture (lablink.qr), the desktop's Bluetooth
side (lablink.ble) and, for tests, an in-memory link. See SPEC.md.
"""

from lablink._core import CHAR_TO_RECEIVER, CHAR_TO_SENDER, VERSION, LablinkError, Session, library_path
from lablink.events import Closed, Connected, Event, Message, Reply
from lablink.memory import pump
from lablink.message import Document, MessageError, compose, parse

__all__ = [
    "CHAR_TO_RECEIVER", "CHAR_TO_SENDER", "VERSION", "Closed", "Connected", "Document", "Event", "LablinkError",
    "Message", "MessageError", "Reply", "Session", "compose", "library_path", "parse", "pump",
]  # fmt: skip
__version__ = "0.1.3"

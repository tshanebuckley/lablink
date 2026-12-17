"""What a session reports."""

from __future__ import annotations

from dataclasses import dataclass

REASONS = {0: "done", 1: "expired", 2: "idle", 3: "bad proof", 4: "protocol error"}


@dataclass(frozen=True)
class Connected:
    """Both sides proved they hold the key from the QR code: messages can flow."""


@dataclass(frozen=True)
class Message:
    """Receiver: a message arrived (its YAML text). Answer it with Session.reply."""

    text: str

    def document(self):
        from lablink.message import parse

        return parse(self.text)


@dataclass(frozen=True)
class Reply:
    """Sender: the receiver's answer to the message sent before."""

    accepted: bool
    note: str


@dataclass(frozen=True)
class Closed:
    """The session is over. reason: done, expired, idle, bad proof (the other side did not hold the
    key) or protocol error."""

    reason: str


Event = Connected | Message | Reply | Closed

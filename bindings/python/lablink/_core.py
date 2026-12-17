"""The core library through its C interface (core/include/lablink.h)."""

from __future__ import annotations

import ctypes
import os
import sys
import time
import uuid
from collections.abc import Iterator
from pathlib import Path

from lablink.events import REASONS, Closed, Connected, Event, Message, Reply


class LablinkError(Exception):
    """The core refused: not a lablink QR code, an expired session, a message out of turn or too large."""


def library_path() -> Path:
    """The core library: $LABLINK_LIB, else the one shipped inside this package."""
    if os.environ.get("LABLINK_LIB"):
        return Path(os.environ["LABLINK_LIB"])
    name = {"win32": "lablink_core.dll", "darwin": "liblablink_core.dylib"}.get(sys.platform, "liblablink_core.so")
    return Path(__file__).with_name(name)


def _load() -> ctypes.CDLL:
    path = library_path()
    if not path.is_file():
        raise LablinkError(f"lablink's core library is missing: {path} (build core/ with cargo, or set LABLINK_LIB)")
    lib = ctypes.CDLL(str(path))
    c, vp, u8p = ctypes, ctypes.c_void_p, ctypes.c_char_p
    sig = {
        "lablink_version": (c.c_uint32, []),
        "lablink_characteristic": (None, [c.c_int32, u8p]),
        "lablink_receiver_new": (vp, [u8p, u8p, c.c_uint32, c.c_uint64, u8p, c.c_size_t]),
        "lablink_sender_new": (vp, [u8p, c.c_uint64, u8p, c.c_size_t]),
        "lablink_free": (None, [vp]),
        "lablink_text": (c.c_int32, [vp, c.c_int32, u8p, c.c_size_t]),
        "lablink_service_uuid": (None, [vp, u8p]),
        "lablink_expires": (c.c_uint64, [vp]),
        "lablink_state": (c.c_int32, [vp]),
        "lablink_set_packet_size": (None, [vp, c.c_uint32]),
        "lablink_start": (c.c_int32, [vp, c.c_uint64, u8p, c.c_size_t]),
        "lablink_feed": (None, [vp, u8p, c.c_size_t, c.c_uint64]),
        "lablink_tick": (None, [vp, c.c_uint64]),
        "lablink_send": (c.c_int32, [vp, u8p, c.c_size_t, u8p, c.c_size_t]),
        "lablink_reply": (c.c_int32, [vp, c.c_int32, u8p, u8p, c.c_size_t]),
        "lablink_close": (None, [vp]),
        "lablink_output_size": (c.c_int32, [vp]),
        "lablink_next_output": (c.c_int32, [vp, u8p, c.c_size_t]),
        "lablink_event_size": (c.c_int32, [vp]),
        "lablink_next_event": (c.c_int32, [vp, c.POINTER(c.c_int32), c.POINTER(c.c_int32), u8p, c.c_size_t]),
    }
    for name, (res, args) in sig.items():
        fn = getattr(lib, name)
        fn.restype, fn.argtypes = res, args
    return lib


_LIB: ctypes.CDLL | None = None


def lib() -> ctypes.CDLL:
    global _LIB
    if _LIB is None:
        _LIB = _load()
    return _LIB


def _characteristic(which: int) -> uuid.UUID:
    buf = ctypes.create_string_buffer(16)
    lib().lablink_characteristic(which, buf)
    return uuid.UUID(bytes=buf.raw)


def __getattr__(name: str):  # (the constants need the library: looked up when first used)
    if name == "VERSION":
        return lib().lablink_version()
    if name == "CHAR_TO_SENDER":
        return _characteristic(0)
    if name == "CHAR_TO_RECEIVER":
        return _characteristic(1)
    raise AttributeError(name)


ERR = 256


class Session:
    """One session, for either side. It does no input or output: give it the packets that arrived
    (feed) and send the packets it has waiting (outputs); events() says what happened.
    `clock`: a function returning the unix time (for tests)."""

    def __init__(self, handle: int, clock=time.time):
        self._h = handle
        self._clock = clock

    # ---- making one ---------------------------------------------------------------------------------
    @classmethod
    def receiver(cls, app: str, kinds: list[str], ttl: int = 0, clock=time.time) -> Session:
        """The desktop side: a new session that accepts these message kinds, valid for ttl seconds
        (0: five minutes; at most thirty). Show its qr_text as a QR code."""
        err = ctypes.create_string_buffer(ERR)
        h = lib().lablink_receiver_new(app.encode(), ",".join(kinds).encode(), ttl, int(clock()), err, ERR)
        if not h:
            raise LablinkError(err.value.decode())
        return cls(h, clock)

    @classmethod
    def sender(cls, qr_text: str, clock=time.time) -> Session:
        """The phone side: the session a scanned QR text describes."""
        err = ctypes.create_string_buffer(ERR)
        h = lib().lablink_sender_new(qr_text.encode(), int(clock()), err, ERR)
        if not h:
            raise LablinkError(err.value.decode())
        return cls(h, clock)

    def __del__(self):
        h, self._h = getattr(self, "_h", None), None
        if h and _LIB is not None:
            _LIB.lablink_free(h)

    # ---- what it is -----------------------------------------------------------------------------------
    def _text(self, what: int) -> str:
        buf = ctypes.create_string_buffer(512)
        n = lib().lablink_text(self._h, what, buf, 512)
        return buf.raw[:n].decode()

    @property
    def qr_text(self) -> str:
        return self._text(0)

    @property
    def app(self) -> str:
        return self._text(1)

    @property
    def kinds(self) -> list[str]:
        return [k for k in self._text(2).split(",") if k]

    @property
    def service_uuid(self) -> uuid.UUID:
        """The BLE service the sender advertises and the receiver looks for."""
        buf = ctypes.create_string_buffer(16)
        lib().lablink_service_uuid(self._h, buf)
        return uuid.UUID(bytes=buf.raw)

    @property
    def expires(self) -> int:
        return lib().lablink_expires(self._h)

    @property
    def state(self) -> str:
        return ("waiting", "open", "closed")[lib().lablink_state(self._h)]

    def set_packet_size(self, size: int) -> None:
        """The largest packet the transport carries (BLE: the negotiated MTU minus 3)."""
        lib().lablink_set_packet_size(self._h, size)

    # ---- running it -----------------------------------------------------------------------------------
    def _check(self, rc: int, err) -> None:
        if rc < 0:
            raise LablinkError(err.value.decode())

    def start(self) -> None:
        """Receiver: the transport is connected; say hello."""
        err = ctypes.create_string_buffer(ERR)
        self._check(lib().lablink_start(self._h, int(self._clock()), err, ERR), err)

    def feed(self, packet: bytes) -> None:
        """A packet arrived from the other side."""
        lib().lablink_feed(self._h, packet, len(packet), int(self._clock()))

    def tick(self) -> None:
        """Time passed: closes the session if it expired or went quiet. Call about once a second."""
        lib().lablink_tick(self._h, int(self._clock()))

    def send(self, text: str) -> None:
        """Sender: send one message (YAML text). Its answer arrives as a Reply event."""
        data = text.encode()
        err = ctypes.create_string_buffer(ERR)
        self._check(lib().lablink_send(self._h, data, len(data), err, ERR), err)

    def reply(self, accepted: bool, note: str = "") -> None:
        """Receiver: answer the message just received."""
        err = ctypes.create_string_buffer(ERR)
        self._check(lib().lablink_reply(self._h, int(accepted), note.encode(), err, ERR), err)

    def close(self) -> None:
        lib().lablink_close(self._h)

    def outputs(self) -> Iterator[bytes]:
        """The packets waiting to be sent, in order."""
        while (n := lib().lablink_output_size(self._h)) >= 0:
            buf = ctypes.create_string_buffer(max(n, 1))
            lib().lablink_next_output(self._h, buf, n)
            yield buf.raw[:n]

    def events(self) -> Iterator[Event]:
        """What happened since the last call."""
        while (n := lib().lablink_event_size(self._h)) >= 0:
            buf = ctypes.create_string_buffer(max(n, 1))
            kind, flag = ctypes.c_int32(), ctypes.c_int32()
            lib().lablink_next_event(self._h, ctypes.byref(kind), ctypes.byref(flag), buf, n)
            data = buf.raw[:n]
            if kind.value == 1:
                yield Connected()
            elif kind.value == 2:
                yield Message(data.decode())
            elif kind.value == 3:
                yield Reply(bool(flag.value), data.decode())
            else:
                yield Closed(REASONS.get(flag.value, "protocol error"))

"""The desktop side over Bluetooth LE (needs the `ble` extra: bleak).

The phone advertises the session's service once it has scanned the QR code; this side looks
for that service, connects, and carries the session's packets: it writes to one
characteristic and is notified on the other.

    session = lablink.Session.receiver("recap", ["recap.metadata"])
    show(lablink.qr.png(session.qr_text))
    async for event in lablink.ble.receive(session, on_message=decide):
        ...

`receive` ends when the session closes (done, expired, idle, or an error).
"""

from __future__ import annotations

import asyncio
import inspect
from collections.abc import AsyncIterator, Callable

from . import _core
from .events import Closed, Message


class BluetoothError(RuntimeError):
    """Bluetooth is off or missing, or the phone could not be reached."""


def _bleak():
    try:
        import bleak
    except ImportError as e:  # pragma: no cover - depends on the install
        raise BluetoothError("the phone link needs bleak: pip install lablink[ble]") from e
    return bleak


async def receive(
    session: _core.Session,
    on_message: Callable[[Message], tuple[bool, str] | None] | None = None,
    tick: float = 0.5,
) -> AsyncIterator[object]:
    """Wait for the phone, connect, and yield the session's events until it closes.

    `on_message(message)` answers a message: return (accepted, note), or None to answer
    yourself later with `session.reply` (the phone waits for it). It may be a coroutine
    function, to ask the person first. Without it every message is accepted."""
    bleak = _bleak()
    service = str(session.service_uuid)
    to_sender, to_receiver = str(_core.CHAR_TO_SENDER), str(_core.CHAR_TO_RECEIVER)
    try:
        device = None
        while device is None:
            session.tick()
            for event in session.events():
                yield event
                if isinstance(event, Closed):
                    return
            device = await bleak.BleakScanner.find_device_by_filter(
                lambda _d, adv: service.lower() in [u.lower() for u in adv.service_uuids], timeout=3.0
            )
    except bleak.BleakError as e:
        raise BluetoothError(f"Bluetooth could not be used: {e}") from e

    arrived: asyncio.Queue[bytes] = asyncio.Queue()
    dropped = asyncio.Event()
    loop = asyncio.get_running_loop()
    try:
        async with bleak.BleakClient(
            device, disconnected_callback=lambda _c: loop.call_soon_threadsafe(dropped.set)
        ) as client:
            # the packet a write without a response can carry: MTU less the 3 bytes of its header
            session.set_packet_size(max(20, min(client.mtu_size - 3, 509)))
            await client.start_notify(to_receiver, lambda _c, data: arrived.put_nowait(bytes(data)))
            session.start()
            while True:
                for packet in session.outputs():
                    await client.write_gatt_char(to_sender, packet, response=True)
                closed = False
                for event in session.events():
                    if isinstance(event, Message):
                        answer = (True, "") if on_message is None else on_message(event)
                        if inspect.isawaitable(answer):
                            answer = await answer
                        if answer is not None:
                            session.reply(bool(answer[0]), str(answer[1]))
                    yield event
                    closed = closed or isinstance(event, Closed)
                if closed:
                    for packet in session.outputs():
                        await client.write_gatt_char(to_sender, packet, response=True)
                    return
                if dropped.is_set() and arrived.empty():
                    session.close()
                    continue
                try:
                    session.feed(await asyncio.wait_for(arrived.get(), tick))
                except asyncio.TimeoutError:
                    session.tick()
    except bleak.BleakError as e:
        raise BluetoothError(f"the link to the phone was lost: {e}") from e

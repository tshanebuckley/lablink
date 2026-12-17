"""The desktop's Bluetooth side, against a stand-in for bleak: a phone in memory."""

import asyncio
import sys
import types

import lablink
from lablink import ble


def fake_bleak(phone: lablink.Session, mtu=64):
    """A bleak whose only device is `phone` (a sender session), advertising its service."""
    mod = types.ModuleType("bleak")

    class BleakError(Exception):
        pass

    class Scanner:
        @staticmethod
        async def find_device_by_filter(match, timeout):
            adv = types.SimpleNamespace(service_uuids=[str(phone.service_uuid).upper()])
            return "phone" if match(None, adv) else None

    class Client:
        mtu_size = mtu

        def __init__(self, device, disconnected_callback=None):
            self.notify = None

        async def __aenter__(self):
            return self

        async def __aexit__(self, *a):
            return False

        async def start_notify(self, char, callback):
            assert char == str(lablink.CHAR_TO_RECEIVER)
            self.notify = callback

        async def write_gatt_char(self, char, data, response):
            assert char == str(lablink.CHAR_TO_SENDER) and len(data) <= mtu - 3
            phone.feed(bytes(data))
            for event in phone.events():
                Client.seen.append(event)
                if isinstance(event, lablink.Connected):
                    phone.send(
                        lablink.compose("recap.metadata", {"moi": 1}, docs={"moi": "Multiplicity of infection."})
                    )
                elif isinstance(event, lablink.Reply):
                    phone.close()
            for packet in phone.outputs():
                self.notify(None, bytearray(packet))

    Client.seen = []
    mod.BleakError, mod.BleakScanner, mod.BleakClient = BleakError, Scanner, Client
    return mod, Client


def test_a_message_arrives_over_the_bluetooth_side(monkeypatch):
    receiver = lablink.Session.receiver("recap", ["recap.metadata"])
    phone = lablink.Session.sender(receiver.qr_text)
    mod, client = fake_bleak(phone)
    monkeypatch.setitem(sys.modules, "bleak", mod)
    asked = []

    async def decide(message):
        asked.append(message.document())
        return True, "applied to img07.tif"

    async def run():
        return [e async for e in ble.receive(receiver, on_message=decide, tick=0.01)]

    events = asyncio.run(asyncio.wait_for(run(), 10))
    assert [type(e).__name__ for e in events] == ["Connected", "Message", "Closed"]
    assert events[-1].reason == "done"
    assert asked[0].fields == {"moi": 1} and asked[0].docs == {"moi": "Multiplicity of infection."}
    assert lablink.Reply(True, "applied to img07.tif") in client.seen

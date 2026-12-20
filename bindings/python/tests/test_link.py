"""The Python wrapper against the core, over the in-memory link."""

import pytest

import lablink

NOW = 1_800_000_000


class Clock:
    def __init__(self):
        self.t = NOW

    def __call__(self):
        return self.t


def pair(clock=None):
    clock = clock or Clock()
    r = lablink.Session.receiver("recap", ["recap.metadata"], clock=clock)
    s = lablink.Session.sender(r.qr_text, clock=clock)
    assert (s.app, s.kinds, s.expires) == ("recap", ["recap.metadata"], NOW + 300)
    assert r.service_uuid == s.service_uuid and r.state == "waiting"
    r.start()
    assert lablink.pump(r, s) == 3  # hello, its answer, the confirmation
    assert list(r.events()) == [lablink.Connected()] and list(s.events()) == [lablink.Connected()]
    assert r.state == s.state == "open"
    return r, s, clock


def test_a_message_with_its_documentation_crosses_and_is_answered():
    r, s, _ = pair()
    s.set_packet_size(23)  # (a small Bluetooth packet: the message is split and put together again)
    text = lablink.compose(
        "recap.metadata",
        {"viral_strain": "KOS", "moi": 1, "organoid_age_days": 79, "treatment": None, "note": "a # in text: kept"},
        docs={"viral_strain": "Virus strain the culture was infected with.", "moi": "Multiplicity of infection.",
              "organoid_age_days": "Age of the organoid when it was fixed,\nin days."},
        description="Slide metadata scanned at the microscope.", sent_by="LabelForge 0.3",
    )  # fmt: skip
    s.send(text)
    with pytest.raises(lablink.LablinkError, match="wait for the reply"):
        s.send(text)
    lablink.pump(r, s)
    (got,) = r.events()
    assert got == lablink.Message(text)
    doc = got.document()
    assert doc.kind == "recap.metadata" and doc.sent_by == "LabelForge 0.3"
    assert doc.fields == {"viral_strain": "KOS", "moi": 1, "organoid_age_days": 79, "treatment": None,
                          "note": "a # in text: kept"}  # fmt: skip
    assert doc.docs == {"viral_strain": "Virus strain the culture was infected with.",
                        "moi": "Multiplicity of infection.",
                        "organoid_age_days": "Age of the organoid when it was fixed, in days."}  # fmt: skip
    assert doc.description == "Slide metadata scanned at the microscope."
    assert lablink.parse(doc.text()) == doc  # (written again and read again: the same values and documentation)
    r.reply(True, "applied to img07.tif")
    lablink.pump(r, s)
    assert list(s.events()) == [lablink.Reply(True, "applied to img07.tif")]
    s.close()
    lablink.pump(r, s)
    assert list(r.events()) == [lablink.Closed("done")] and r.state == "closed"


def test_errors_are_said_plainly():
    with pytest.raises(lablink.LablinkError, match="not a lablink QR code"):
        lablink.Session.sender("https://example.com")
    clock = Clock()
    r = lablink.Session.receiver("recap", ["recap.metadata"], ttl=10, clock=clock)
    clock.t += 10
    with pytest.raises(lablink.LablinkError, match="expired"):
        lablink.Session.sender(r.qr_text, clock=clock)
    with pytest.raises(lablink.LablinkError):
        lablink.Session.receiver("re cap", ["x"])
    r, s, clock = pair()
    with pytest.raises(lablink.LablinkError, match="answers a message"):
        r.reply(True)
    clock.t += 60
    s.tick()
    assert list(s.events()) == [lablink.Closed("idle")]
    lablink.pump(r, s)
    assert r.state == "closed"


def test_a_sender_without_the_key_is_refused():
    r = lablink.Session.receiver("recap", ["recap.metadata"], clock=Clock())
    other = lablink.Session.receiver("recap", ["recap.metadata"], clock=Clock())
    # another session's key with this session's ID is what someone who only overheard the radio has
    head, tail = other.qr_text.split("?")
    import base64

    raw = bytearray(base64.urlsafe_b64decode(head.split(":")[1] + "=="))
    mine = base64.urlsafe_b64decode(r.qr_text.split("?")[0].split(":")[1] + "==")
    raw[:8], raw[40:] = mine[:8], mine[40:]
    forged = "LABLINK1:" + base64.urlsafe_b64encode(bytes(raw)).decode().rstrip("=") + "?" + tail
    s = lablink.Session.sender(forged, clock=Clock())
    assert s.service_uuid == r.service_uuid
    r.start()
    lablink.pump(r, s)
    assert list(r.events()) == [lablink.Closed("bad proof")] and s.state == "closed"


def test_messages_are_checked():
    from lablink.message import MessageError

    for bad, why in (("kind: x\n", "lablink: 1"), ("lablink: 1\n", "needs a `kind`"),
                     ("lablink: 1\nkind: x\nfields: [1]\n", "mapping"), ("lablink: 1\nkind: x\nfields:\n  a: [1]\n", "a: its value"),
                     ("a: [", "not valid YAML")):  # fmt: skip
        with pytest.raises(MessageError, match=why):
            lablink.parse(bad)
    with pytest.raises(MessageError):
        lablink.compose("x", {"two words": 1})
    doc = lablink.parse("lablink: 1\nkind: x\nlater_key: 3\nfields: {}\n")  # (unknown keys are ignored)
    assert doc.fields == {} and lablink.compose("x", {}) == "lablink: 1\nkind: x\nkind_version: 1\nfields: {}\n"
    assert lablink.VERSION == 1 and lablink.CHAR_TO_SENDER != lablink.CHAR_TO_RECEIVER


def test_an_unquoted_value_is_null_true_false_a_decimal_number_or_text():
    # (plain YAML 1.1 would make a date, 750, 8, 1000 and True of the first five: a label's date is text)
    doc = lablink.parse(
        "lablink: 1\nkind: x\nfields:\n  day: 2026-12-18\n  at: 12:30\n  code: 010\n  big: 1_000\n  ok: yes\n"
        "  n: 3\n  x: -1.5e3\n  t: True\n  f: false\n  none: ~\n  empty:\n  quoted: '7'\n  stamp: 2026-12-18T10:00:00Z\n"
    )
    assert doc.fields == {
        "day": "2026-12-18", "at": "12:30", "code": 10, "big": "1_000", "ok": "yes", "n": 3, "x": -1500.0, "t": True,
        "f": False, "none": None, "empty": None, "quoted": "7", "stamp": "2026-12-18T10:00:00Z",
    }  # fmt: skip
    again = lablink.parse(lablink.compose("x", doc.fields))  # (what is written quotes such text: any reader agrees)
    assert again.fields == doc.fields and "day: '2026-12-18'" in again.text()


def test_a_text_that_is_no_message_is_refused_with_the_packages_own_error():
    for bad in ("not: a message", "lablink: 1\nfields: {a: 1}\n", "lablink: 1\nkind: x\nfields:\n  a: [1]\n", ": :"):
        with pytest.raises(lablink.MessageError):
            lablink.parse(bad)

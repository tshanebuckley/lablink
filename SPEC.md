# lablink protocol 1

What crosses between a **receiver** (the desktop program that shows the QR code) and a
**sender** (the phone app that scans it). This describes what the core in `core/` does; where
the two disagree, the core's tests decide and this page is wrong.

## 1. The QR code

    LABLINK1:<base64url, no padding, of 44 bytes>?app=<name>&kinds=<kind>,<kind>

The 44 bytes: session ID (8, random), key (32, random), expiry (4, Unix seconds, big-endian).
`app` is the receiver's name and `kinds` the message kinds it accepts: letters, digits, `.`,
`_` and `-`, 1 to 64 each, 1 to 8 kinds. The code is valid until its expiry: 300 s after it was made unless the receiver
asks otherwise, 1800 s at most. A sender refuses text that is not of this shape or has expired.

The key never crosses the radio. Seeing the screen is what admits a sender.

Test vector: session ID bytes 1..8, key 32 × 0x09, expiry 1 800 000 300, app `recap`, kind
`recap.metadata` gives

    LABLINK1:AQIDBAUGBwgJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCWtJ0yw?app=recap&kinds=recap.metadata

## 2. Bluetooth

The sender is the BLE peripheral, the receiver the central.

- **Service UUID**: the first 16 bytes of SHA-256("lablink service" | session ID), with the
  version-4 and variant bits set. The sender advertises it; the receiver scans for it. It
  differs for every session and says nothing about the key.
- **Characteristics** (fixed; `lablink_characteristic` gives them): one the receiver writes
  to (receiver to sender), one the sender notifies on (sender to receiver).
- The receiver subscribes to notifications, then sends the first packet.
- A packet fits one write or one notification: at most MTU - 3 bytes (20 before the MTU is
  raised) and never more than 509: an attribute's value is at most 512 bytes whatever the MTU. Each side tells the core its packet size (default 180, at least 20).
- **Which central is the receiver.** A phone's GATT server hears of every Bluetooth LE
  connection the phone has (its own printer or watch too), and any device in range can
  subscribe to the advertised service. So the sender trusts no device for connecting,
  subscribing or writing first: each central that writes gets an opening of its own (a sender
  session made from the same QR code), and the receiver is the central whose opening completes,
  i.e. that proved it holds the key. A failed opening ends only that central's attempt; once one
  central has proved the key, the sender serves no other.

Any other transport that delivers packets whole and in order will do; the core knows nothing
of Bluetooth.

## 3. Packets

    [type 1][flags 1][sequence 2, little-endian][payload]

Types: 1 HELLO, 2 HELLO_ACK, 3 CONFIRM, 4 DATA, 5 REPLY, 6 BYE. Flag bit 0 marks the last
packet of a message; sequence counts the packets of one message from 0. A message longer than
a packet is split after encryption and joined before decryption.

## 4. Opening

| | Packet | Payload |
| --- | --- | --- |
| receiver | HELLO | nonce R (16 random bytes) |
| sender | HELLO_ACK | nonce S (16) and proof S |
| receiver | CONFIRM | proof R |

A proof is HMAC-SHA256 under the QR key of a side letter (`S` or `R`), the session ID and both
nonces. A wrong proof closes the session (*bad proof*): the other side did not see the QR code.
After CONFIRM both sides are **open**.

Two keys, one for each direction, come from HKDF-SHA256 of the QR key with both nonces as salt.
A recorded session cannot be replayed: the nonces are new each time.

## 5. Messages and replies

- The sender sends one message (DATA), at most 64 KiB, and waits.
- The receiver answers it (REPLY): one byte, accepted or refused, and a note of at most 500
  characters. Then the sender may send the next. At most 32 messages a session.
- Either side ends the session with BYE.

DATA, REPLY and BYE are sealed with ChaCha20-Poly1305: the nonce is the count of messages sent
in that direction; the session ID and the packet type are authenticated with it. Anything that
does not open, or arrives out of turn, closes the session (*protocol error*).

## 6. Closing

A session closes when a side says BYE (*done*), the QR code's expiry passes, open or not
(*expired*), nothing arrives for 60 s (*idle*), a proof is wrong (*bad proof*) or a packet is
malformed (*protocol error*). A closed session stays closed; a new link needs a new QR code.

## 7. What a message says

UTF-8 YAML:

    lablink: 1                 # the envelope's version
    kind: recap.metadata       # what this is; the receiver lists the kinds it accepts
    kind_version: 1            # the kind's own version
    sent_by: LabelForge 0.3    # optional
    # What the message is: comments directly above `fields:`.
    fields:
      moi: 1  # What the field means: a comment on its line,
      # or on the lines directly above it.
      viral_strain: KOS

Field values are scalars: text, numbers, true / false, null. An unquoted value is null (`null`,
`~`, nothing), `true` / `false`, a decimal number, or else text: `2026-12-18`, `12:30` and `yes`
are text, whatever a plain YAML reader would make of them. A writer quotes text that starts with
a digit, so that any YAML reader agrees. Field names: a letter or `_`,
then letters, digits, `_`, `.`, `-`. The documentation is ordinary YAML comments, so any YAML
reader gets the values; the wrappers also return the comments (`docs`, `description`).
`test-vectors/message.yaml` is read alike by both wrappers.

What a receiver does with a message is its own business. It must not act on a kind it did not
list, and should show the person what arrived before applying it.

## 8. What this does not protect against

- Someone who photographs the QR code within its lifetime can link in the phone's place. Keep
  lifetimes short; the receiver shows what arrived and who sent it before applying anything.
- Bluetooth range and jamming: the link can be prevented, not read.
- A compromised phone or desktop.

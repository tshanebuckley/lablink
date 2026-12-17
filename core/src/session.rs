//! One session, for either role. See SPEC.md sections 2 to 4.

use std::collections::VecDeque;

use base64::engine::general_purpose::URL_SAFE_NO_PAD as B64;
use base64::Engine;
use chacha20poly1305::aead::{Aead, KeyInit, Payload};
use chacha20poly1305::{ChaCha20Poly1305, Key, Nonce};
use hkdf::Hkdf;
use hmac::{Hmac, Mac};
use sha2::{Digest, Sha256};
use subtle::ConstantTimeEq;

use crate::{DEFAULT_PACKET, DEFAULT_TTL, IDLE_TIMEOUT, MAX_MESSAGE, MAX_MESSAGES, MAX_TTL, MIN_PACKET};

const PREFIX: &str = "LABLINK1:";
const HEADER: usize = 4; // type, flags, sequence (u16 LE)
const LAST: u8 = 1;

const T_HELLO: u8 = 1; // receiver -> sender: nonce_r (16)
const T_HELLO_ACK: u8 = 2; // sender -> receiver: nonce_s (16) | proof_s (32)
const T_CONFIRM: u8 = 3; // receiver -> sender: proof_r (32)
const T_DATA: u8 = 4; // sender -> receiver: a chunk of a sealed message
const T_REPLY: u8 = 5; // receiver -> sender: a chunk of a sealed reply (accepted byte | note)
const T_BYE: u8 = 6; // either: the session is over

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Role {
    Receiver,
    Sender,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum CloseReason {
    /// The application or the other side ended it.
    Done = 0,
    /// Its lifetime ran out.
    Expired = 1,
    /// No packet for IDLE_TIMEOUT seconds.
    Idle = 2,
    /// The other side did not prove it holds the key (someone who has not seen the QR code).
    BadProof = 3,
    /// A packet that breaks the protocol: wrong order, failed decryption, over a limit.
    Protocol = 4,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum Event {
    /// Both sides proved they hold the key: messages can flow.
    Connected,
    /// Receiver: a whole message arrived (its YAML text as bytes). Answer it with `reply`.
    Message(Vec<u8>),
    /// Sender: the receiver's answer to the message sent before: accepted or not, and a note.
    Reply { accepted: bool, note: String },
    /// The session is over.
    Closed(CloseReason),
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum SessionError {
    /// The QR text is not a lablink code this version reads.
    BadQr(&'static str),
    /// The code's session has run out.
    Expired,
    /// Not possible now: before the link is connected, after it closed, or for this role.
    WrongState(&'static str),
    /// Over a limit (message size, message count).
    TooLarge(&'static str),
}

impl std::fmt::Display for SessionError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            SessionError::BadQr(w) => write!(f, "not a lablink QR code: {w}"),
            SessionError::Expired => write!(f, "this code has expired: show a new one"),
            SessionError::WrongState(w) => write!(f, "{w}"),
            SessionError::TooLarge(w) => write!(f, "{w}"),
        }
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
enum State {
    New,       // made; the receiver has not said hello yet
    HelloSent, // receiver: waits for the sender's proof
    AckSent,   // sender: waits for the receiver's proof
    Open,
    Closed,
}

pub struct Session {
    role: Role,
    sid: [u8; 8],
    key: [u8; 32],
    expires: u64,
    app: String,
    kinds: Vec<String>,
    state: State,
    packet: usize,
    nonce_r: [u8; 16],
    nonce_s: [u8; 16],
    send_key: [u8; 32],
    recv_key: [u8; 32],
    sent: u64,     // sealed messages sent (the AEAD counter of this direction)
    received: u64, // sealed messages opened
    awaiting_reply: bool,
    owed_reply: bool,
    partial: Vec<u8>,
    partial_type: u8,
    next_seq: u16,
    last_packet: u64,
    out: VecDeque<Vec<u8>>,
    events: VecDeque<Event>,
}

fn random<const N: usize>() -> [u8; N] {
    let mut b = [0u8; N];
    getrandom::getrandom(&mut b).expect("the system has no random numbers");
    b
}

fn mac(key: &[u8; 32], who: u8, sid: &[u8; 8], nr: &[u8; 16], ns: &[u8; 16]) -> [u8; 32] {
    let mut m = <Hmac<Sha256> as Mac>::new_from_slice(key).expect("any key length");
    m.update(b"lablink proof");
    m.update(&[who]);
    m.update(sid);
    m.update(nr);
    m.update(ns);
    m.finalize().into_bytes().into()
}

impl Session {
    /// Receiver: a new session, valid for `ttl` seconds from `now` (unix time). `app` is the
    /// receiving application's name and `kinds` the message kinds it accepts: both are shown to
    /// the sender through the QR code (letters, digits, '.', '_' and '-' only).
    pub fn receiver(app: &str, kinds: &[&str], ttl: u32, now: u64) -> Result<Session, SessionError> {
        let ok = |s: &str| !s.is_empty() && s.len() <= 64 && s.bytes().all(|c| c.is_ascii_alphanumeric() || b"._-".contains(&c));
        if !ok(app) || kinds.is_empty() || kinds.len() > 8 || !kinds.iter().all(|k| ok(k)) {
            return Err(SessionError::WrongState("app and kinds: 1 to 64 letters, digits, '.', '_' or '-' each; 1 to 8 kinds"));
        }
        let ttl = if ttl == 0 { DEFAULT_TTL } else { ttl.min(MAX_TTL) };
        Ok(Session::new(Role::Receiver, random(), random(), now + ttl as u64, app, kinds.iter().map(|s| s.to_string()).collect(), now))
    }

    /// Receiver, for tests and test vectors: a session with a given ID and key.
    pub fn receiver_with(sid: [u8; 8], key: [u8; 32], expires: u64, app: &str, kinds: &[&str], now: u64) -> Session {
        Session::new(Role::Receiver, sid, key, expires, app, kinds.iter().map(|s| s.to_string()).collect(), now)
    }

    /// Sender: the session a scanned QR text describes.
    pub fn sender(qr: &str, now: u64) -> Result<Session, SessionError> {
        let rest = qr.trim().strip_prefix(PREFIX).ok_or(SessionError::BadQr("it does not start with LABLINK1:"))?;
        let (blob, query) = rest.split_once('?').unwrap_or((rest, ""));
        let raw = B64.decode(blob).map_err(|_| SessionError::BadQr("its data is damaged"))?;
        if raw.len() != 44 {
            return Err(SessionError::BadQr("its data has the wrong length"));
        }
        let (mut sid, mut key) = ([0u8; 8], [0u8; 32]);
        sid.copy_from_slice(&raw[..8]);
        key.copy_from_slice(&raw[8..40]);
        let expires = u32::from_be_bytes([raw[40], raw[41], raw[42], raw[43]]) as u64;
        if now >= expires {
            return Err(SessionError::Expired);
        }
        let (mut app, mut kinds) = (String::new(), Vec::new());
        for part in query.split('&') {
            match part.split_once('=') {
                Some(("app", v)) => app = v.to_string(),
                Some(("kinds", v)) => kinds = v.split(',').filter(|k| !k.is_empty()).map(|k| k.to_string()).collect(),
                _ => {} // (keys a later version adds are ignored)
            }
        }
        Ok(Session::new(Role::Sender, sid, key, expires, &app, kinds, now))
    }

    fn new(role: Role, sid: [u8; 8], key: [u8; 32], expires: u64, app: &str, kinds: Vec<String>, now: u64) -> Session {
        Session {
            role, sid, key, expires, app: app.to_string(), kinds, state: State::New, packet: DEFAULT_PACKET,
            nonce_r: [0; 16], nonce_s: [0; 16], send_key: [0; 32], recv_key: [0; 32], sent: 0, received: 0,
            awaiting_reply: false, owed_reply: false, partial: Vec::new(), partial_type: 0, next_seq: 0,
            last_packet: now, out: VecDeque::new(), events: VecDeque::new(),
        }
    }

    pub fn role(&self) -> Role { self.role }
    pub fn app(&self) -> &str { &self.app }
    pub fn kinds(&self) -> &[String] { &self.kinds }
    pub fn expires(&self) -> u64 { self.expires }
    pub fn is_open(&self) -> bool { self.state == State::Open }
    pub fn is_closed(&self) -> bool { self.state == State::Closed }

    /// The text of the QR code for this session.
    pub fn qr_text(&self) -> String {
        let mut raw = Vec::with_capacity(44);
        raw.extend_from_slice(&self.sid);
        raw.extend_from_slice(&self.key);
        raw.extend_from_slice(&(self.expires as u32).to_be_bytes());
        format!("{PREFIX}{}?app={}&kinds={}", B64.encode(raw), self.app, self.kinds.join(","))
    }

    /// The BLE service the sender advertises and the receiver looks for: derived from the
    /// session ID, so it says nothing about the key.
    pub fn service_uuid(&self) -> [u8; 16] {
        let mut h = Sha256::new();
        h.update(b"lablink service");
        h.update(self.sid);
        let d = h.finalize();
        let mut u = [0u8; 16];
        u.copy_from_slice(&d[..16]);
        u[6] = (u[6] & 0x0f) | 0x40;
        u[8] = (u[8] & 0x3f) | 0x80;
        u
    }

    /// The largest packet the transport carries (for BLE: the negotiated MTU minus 3).
    pub fn set_packet_size(&mut self, size: usize) {
        self.packet = size.clamp(MIN_PACKET, 4096);
    }

    /// Receiver: the transport is connected; say hello. (The sender waits for it.)
    pub fn start(&mut self, now: u64) -> Result<(), SessionError> {
        if self.role != Role::Receiver || self.state != State::New {
            return Err(SessionError::WrongState("only a new receiver session can start"));
        }
        if self.check_time(now) {
            return Ok(());
        }
        self.nonce_r = random();
        self.push(T_HELLO, &self.nonce_r.clone());
        self.state = State::HelloSent;
        self.last_packet = now;
        Ok(())
    }

    /// The time passed: close the session if it expired or went quiet. Call it now and then.
    pub fn tick(&mut self, now: u64) {
        self.check_time(now);
    }

    fn check_time(&mut self, now: u64) -> bool {
        if self.state == State::Closed {
            return true;
        }
        if now >= self.expires {
            self.close_with(CloseReason::Expired, true);
        } else if self.state != State::New && now.saturating_sub(self.last_packet) >= IDLE_TIMEOUT {
            self.close_with(CloseReason::Idle, true);
        }
        self.state == State::Closed
    }

    /// End the session and tell the other side.
    pub fn close(&mut self) {
        self.close_with(CloseReason::Done, true);
    }

    fn close_with(&mut self, why: CloseReason, tell: bool) {
        if self.state == State::Closed {
            return;
        }
        if tell {
            self.out.push_back(vec![T_BYE, LAST, 0, 0, why as u8]);
        }
        self.state = State::Closed;
        self.key = [0; 32];
        self.send_key = [0; 32];
        self.recv_key = [0; 32];
        self.partial.clear();
        self.events.push_back(Event::Closed(why));
    }

    pub fn next_output(&mut self) -> Option<Vec<u8>> { self.out.pop_front() }
    pub fn next_event(&mut self) -> Option<Event> { self.events.pop_front() }

    fn push(&mut self, kind: u8, body: &[u8]) {
        let room = self.packet - HEADER;
        let chunks: Vec<&[u8]> = if body.is_empty() { vec![&[][..]] } else { body.chunks(room).collect() };
        let n = chunks.len();
        for (i, c) in chunks.into_iter().enumerate() {
            let mut p = Vec::with_capacity(HEADER + c.len());
            p.push(kind);
            p.push(if i + 1 == n { LAST } else { 0 });
            p.extend_from_slice(&(i as u16).to_le_bytes());
            p.extend_from_slice(c);
            self.out.push_back(p);
        }
    }

    fn derive(&mut self) {
        let mut salt = [0u8; 32];
        salt[..16].copy_from_slice(&self.nonce_r);
        salt[16..].copy_from_slice(&self.nonce_s);
        let hk = Hkdf::<Sha256>::new(Some(&salt), &self.key);
        let (mut s2r, mut r2s) = ([0u8; 32], [0u8; 32]);
        hk.expand(b"lablink sender to receiver", &mut s2r).expect("32 bytes");
        hk.expand(b"lablink receiver to sender", &mut r2s).expect("32 bytes");
        (self.send_key, self.recv_key) = if self.role == Role::Sender { (s2r, r2s) } else { (r2s, s2r) };
    }

    fn seal(&mut self, kind: u8, plain: &[u8]) -> Vec<u8> {
        let mut nonce = [0u8; 12];
        nonce[4..].copy_from_slice(&self.sent.to_be_bytes());
        let mut aad = self.sid.to_vec();
        aad.push(kind);
        self.sent += 1;
        ChaCha20Poly1305::new(Key::from_slice(&self.send_key))
            .encrypt(Nonce::from_slice(&nonce), Payload { msg: plain, aad: &aad })
            .expect("sealing cannot fail")
    }

    fn open(&mut self, kind: u8, sealed: &[u8]) -> Option<Vec<u8>> {
        let mut nonce = [0u8; 12];
        nonce[4..].copy_from_slice(&self.received.to_be_bytes());
        let mut aad = self.sid.to_vec();
        aad.push(kind);
        let plain = ChaCha20Poly1305::new(Key::from_slice(&self.recv_key))
            .decrypt(Nonce::from_slice(&nonce), Payload { msg: sealed, aad: &aad })
            .ok()?;
        self.received += 1;
        Some(plain)
    }

    /// Sender: send one message (its YAML text). The receiver's answer arrives as Event::Reply;
    /// the next message can be sent after it.
    pub fn send(&mut self, message: &[u8]) -> Result<(), SessionError> {
        if self.role != Role::Sender || self.state != State::Open {
            return Err(SessionError::WrongState("messages are sent by the sender, once the link is connected"));
        }
        if self.awaiting_reply {
            return Err(SessionError::WrongState("wait for the reply to the last message first"));
        }
        if message.is_empty() || message.len() > MAX_MESSAGE {
            return Err(SessionError::TooLarge("a message is 1 byte to 64 KiB"));
        }
        if std::str::from_utf8(message).is_err() {
            return Err(SessionError::WrongState("a message is UTF-8 text"));
        }
        if self.sent >= MAX_MESSAGES as u64 {
            return Err(SessionError::TooLarge("this session has carried its 32 messages: start a new one"));
        }
        let sealed = self.seal(T_DATA, message);
        self.push(T_DATA, &sealed);
        self.awaiting_reply = true;
        Ok(())
    }

    /// Receiver: answer the message just received: accepted or not, with a short note the
    /// sender can show ("applied to img07.tif", "no image selected").
    pub fn reply(&mut self, accepted: bool, note: &str) -> Result<(), SessionError> {
        if self.role != Role::Receiver || self.state != State::Open || !self.owed_reply {
            return Err(SessionError::WrongState("a reply answers a message that was just received"));
        }
        let note: String = note.chars().take(500).collect();
        let mut plain = vec![accepted as u8];
        plain.extend_from_slice(note.as_bytes());
        let sealed = self.seal(T_REPLY, &plain);
        self.push(T_REPLY, &sealed);
        self.owed_reply = false;
        Ok(())
    }

    /// A packet arrived from the other side.
    pub fn feed(&mut self, packet: &[u8], now: u64) {
        if self.check_time(now) {
            return;
        }
        if packet.len() < HEADER {
            return self.close_with(CloseReason::Protocol, true);
        }
        self.last_packet = now;
        let (kind, last, seq, body) = (packet[0], packet[1] & LAST != 0, u16::from_le_bytes([packet[2], packet[3]]), &packet[HEADER..]);
        if kind == T_BYE {
            return self.close_with(CloseReason::Done, false);
        }
        // reassemble: chunks of one frame arrive in order, with nothing in between
        if seq != self.next_seq || (seq > 0 && kind != self.partial_type) || self.partial.len() + body.len() > MAX_MESSAGE + 64 {
            return self.close_with(CloseReason::Protocol, true);
        }
        self.partial_type = kind;
        self.partial.extend_from_slice(body);
        if !last {
            self.next_seq = seq + 1;
            return;
        }
        self.next_seq = 0;
        let frame = std::mem::take(&mut self.partial);
        match (self.role, self.state, kind) {
            (Role::Sender, State::New, T_HELLO) if frame.len() == 16 => {
                self.nonce_r.copy_from_slice(&frame);
                self.nonce_s = random();
                let mut body = self.nonce_s.to_vec();
                body.extend_from_slice(&mac(&self.key, b'S', &self.sid, &self.nonce_r, &self.nonce_s));
                self.push(T_HELLO_ACK, &body);
                self.state = State::AckSent;
            }
            (Role::Receiver, State::HelloSent, T_HELLO_ACK) if frame.len() == 48 => {
                self.nonce_s.copy_from_slice(&frame[..16]);
                let want = mac(&self.key, b'S', &self.sid, &self.nonce_r, &self.nonce_s);
                if !bool::from(want.ct_eq(&frame[16..])) {
                    return self.close_with(CloseReason::BadProof, true);
                }
                let proof = mac(&self.key, b'R', &self.sid, &self.nonce_r, &self.nonce_s);
                self.push(T_CONFIRM, &proof);
                self.derive();
                self.state = State::Open;
                self.events.push_back(Event::Connected);
            }
            (Role::Sender, State::AckSent, T_CONFIRM) if frame.len() == 32 => {
                let want = mac(&self.key, b'R', &self.sid, &self.nonce_r, &self.nonce_s);
                if !bool::from(want.ct_eq(&frame)) {
                    return self.close_with(CloseReason::BadProof, true);
                }
                self.derive();
                self.state = State::Open;
                self.events.push_back(Event::Connected);
            }
            (Role::Receiver, State::Open, T_DATA) if !self.owed_reply && self.received < MAX_MESSAGES as u64 => {
                match self.open(T_DATA, &frame) {
                    Some(plain) if std::str::from_utf8(&plain).is_ok() => {
                        self.owed_reply = true;
                        self.events.push_back(Event::Message(plain));
                    }
                    _ => self.close_with(CloseReason::Protocol, true),
                }
            }
            (Role::Sender, State::Open, T_REPLY) if self.awaiting_reply => match self.open(T_REPLY, &frame) {
                Some(plain) if !plain.is_empty() => {
                    self.awaiting_reply = false;
                    let note = String::from_utf8_lossy(&plain[1..]).into_owned();
                    self.events.push_back(Event::Reply { accepted: plain[0] == 1, note });
                }
                _ => self.close_with(CloseReason::Protocol, true),
            },
            _ => self.close_with(CloseReason::Protocol, true),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const NOW: u64 = 1_800_000_000;

    /// Carry every waiting packet across, both ways, until nothing moves.
    fn pump(a: &mut Session, b: &mut Session, now: u64) {
        loop {
            let mut moved = false;
            while let Some(p) = a.next_output() { b.feed(&p, now); moved = true; }
            while let Some(p) = b.next_output() { a.feed(&p, now); moved = true; }
            if !moved { break; }
        }
    }

    fn pair() -> (Session, Session) {
        let mut r = Session::receiver("recap", &["recap.metadata"], 0, NOW).unwrap();
        let mut s = Session::sender(&r.qr_text(), NOW).unwrap();
        assert_eq!((s.app(), s.kinds(), s.expires()), ("recap", &["recap.metadata".to_string()][..], NOW + 300));
        assert_eq!(r.service_uuid(), s.service_uuid());
        r.start(NOW).unwrap();
        pump(&mut r, &mut s, NOW);
        assert_eq!((r.next_event(), s.next_event()), (Some(Event::Connected), Some(Event::Connected)));
        (r, s)
    }

    #[test]
    fn a_message_and_its_reply_cross_in_small_packets() {
        let (mut r, mut s) = pair();
        r.set_packet_size(20);
        s.set_packet_size(23);
        let text = "lablink: 1\nkind: recap.metadata\nfields:\n  moi: 1  # multiplicity of infection\n".repeat(40);
        s.send(text.as_bytes()).unwrap();
        assert!(s.send(b"again").is_err()); // (one at a time)
        pump(&mut r, &mut s, NOW + 1);
        assert_eq!(r.next_event(), Some(Event::Message(text.clone().into_bytes())));
        r.reply(true, "applied to img07.tif").unwrap();
        assert!(r.reply(true, "twice").is_err());
        pump(&mut r, &mut s, NOW + 2);
        assert_eq!(s.next_event(), Some(Event::Reply { accepted: true, note: "applied to img07.tif".into() }));
        s.send(b"kind: x\n").unwrap(); // the next message, refused this time
        pump(&mut r, &mut s, NOW + 3);
        assert_eq!(r.next_event(), Some(Event::Message(b"kind: x\n".to_vec())));
        r.reply(false, "no image selected").unwrap();
        pump(&mut r, &mut s, NOW + 3);
        assert_eq!(s.next_event(), Some(Event::Reply { accepted: false, note: "no image selected".into() }));
        s.close();
        pump(&mut r, &mut s, NOW + 4);
        assert_eq!((r.next_event(), s.next_event()), (Some(Event::Closed(CloseReason::Done)), Some(Event::Closed(CloseReason::Done))));
        assert!(r.is_closed() && s.send(b"x").is_err());
    }

    #[test]
    fn someone_without_the_key_is_refused() {
        let mut r = Session::receiver("recap", &["recap.metadata"], 0, NOW).unwrap();
        let qr = r.qr_text();
        // the same session ID (it is public: the service UUID comes from it) with another key
        let raw = B64.decode(qr[PREFIX.len()..].split('?').next().unwrap()).unwrap();
        let mut forged = raw.clone();
        forged[8..40].copy_from_slice(&[7u8; 32]);
        let mut s = Session::sender(&format!("{PREFIX}{}?app=recap&kinds=recap.metadata", B64.encode(forged)), NOW).unwrap();
        r.start(NOW).unwrap();
        pump(&mut r, &mut s, NOW);
        assert_eq!(r.next_event(), Some(Event::Closed(CloseReason::BadProof)));
        assert!(s.is_closed() && !r.is_open());
    }

    #[test]
    fn tampered_replayed_and_out_of_order_packets_close_the_session() {
        let (mut r, mut s) = pair();
        s.send(b"kind: a\n").unwrap();
        let mut p = s.next_output().unwrap();
        let n = p.len();
        p[n - 1] ^= 1; // one bit of the ciphertext
        r.feed(&p, NOW);
        assert_eq!(r.next_event(), Some(Event::Closed(CloseReason::Protocol)));

        let (mut r, mut s) = pair();
        s.send(b"kind: a\n").unwrap();
        let p = s.next_output().unwrap();
        r.feed(&p, NOW);
        assert!(matches!(r.next_event(), Some(Event::Message(_))));
        r.reply(true, "").unwrap();
        r.feed(&p, NOW); // the same packet again
        assert!(r.is_closed());

        let (mut r, mut s) = pair();
        s.set_packet_size(20);
        s.send(&[b'x'; 200]).unwrap();
        let _first = s.next_output().unwrap();
        r.feed(&s.next_output().unwrap(), NOW); // the second chunk without the first
        assert!(r.is_closed());
    }

    #[test]
    fn sessions_expire_and_go_idle() {
        let r = Session::receiver("recap", &["k"], 10, NOW).unwrap();
        assert_eq!(Session::sender(&r.qr_text(), NOW + 10).err(), Some(SessionError::Expired));
        let (mut r, mut s) = pair();
        s.tick(NOW + IDLE_TIMEOUT);
        assert_eq!(s.next_event(), Some(Event::Closed(CloseReason::Idle)));
        r.tick(NOW + 300);
        assert_eq!(r.next_event(), Some(Event::Closed(CloseReason::Expired)));
        assert_eq!(Session::receiver("recap", &["k"], 99_999, NOW).unwrap().expires(), NOW + MAX_TTL as u64);
    }

    #[test]
    fn qr_texts_are_checked() {
        for bad in ["", "hello", "LABLINK2:abc", "LABLINK1:!!!", "LABLINK1:AAAA"] {
            assert!(matches!(Session::sender(bad, NOW), Err(SessionError::BadQr(_))), "{bad}");
        }
        assert!(Session::receiver("re cap", &["k"], 0, NOW).is_err() && Session::receiver("recap", &[], 0, NOW).is_err());
        let r = Session::receiver("recap", &["a.b", "c-d"], 0, NOW).unwrap();
        let s = Session::sender(&format!("  {}&later=1\n", r.qr_text()), NOW).unwrap(); // (spaces, keys of a later version)
        assert_eq!(s.kinds(), &["a.b".to_string(), "c-d".to_string()]);
    }

    #[test]
    fn limits_hold() {
        let (mut r, mut s) = pair();
        assert!(matches!(s.send(&vec![b'a'; MAX_MESSAGE + 1]), Err(SessionError::TooLarge(_))));
        assert!(s.send(&[0xff, 0xfe]).is_err() && s.send(b"").is_err()); // (not text; empty)
        assert!(r.send(b"x").is_err() && s.reply(true, "").is_err()); // (wrong role)
        for i in 0..MAX_MESSAGES {
            s.send(format!("n: {i}\n").as_bytes()).unwrap();
            pump(&mut r, &mut s, NOW);
            assert!(matches!(r.next_event(), Some(Event::Message(_))));
            r.reply(true, "ok").unwrap();
            pump(&mut r, &mut s, NOW);
            assert!(matches!(s.next_event(), Some(Event::Reply { .. })));
        }
        assert!(matches!(s.send(b"one more\n"), Err(SessionError::TooLarge(_))));
    }

    #[test]
    fn the_test_vector_is_reproduced() {
        // (test-vectors/session.txt: what every implementation must produce from these inputs)
        let r = Session::receiver_with([1, 2, 3, 4, 5, 6, 7, 8], [9u8; 32], 1_800_000_300, "recap", &["recap.metadata"], NOW);
        assert_eq!(r.qr_text(), "LABLINK1:AQIDBAUGBwgJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCQkJCWtJ0yw?app=recap&kinds=recap.metadata");
        assert_eq!(crate::uuid_text(&r.service_uuid()).len(), 36);
    }
}

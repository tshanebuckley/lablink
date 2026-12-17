//! The C interface (include/lablink.h): what the Python and .NET wrappers call.
//!
//! Conventions: text is UTF-8, NUL-terminated going in; coming out it is written into the
//! caller's buffer without a NUL and its length returned. A function that can fail returns 0 or
//! a length on success and -1 on failure, with the reason written (NUL-terminated) into `err`.
//! A session handle is used from one thread at a time.

use std::ffi::{c_char, CStr};
use std::slice;

use crate::session::{Event, Session};

pub struct Handle {
    s: Session,
    out: Option<Vec<u8>>,
    event: Option<Event>,
}

unsafe fn text<'a>(p: *const c_char) -> Option<&'a str> {
    if p.is_null() { None } else { CStr::from_ptr(p).to_str().ok() }
}

unsafe fn fail(err: *mut c_char, cap: usize, why: &str) -> i32 {
    if !err.is_null() && cap > 0 {
        let b = why.as_bytes();
        let n = b.len().min(cap - 1);
        std::ptr::copy_nonoverlapping(b.as_ptr(), err as *mut u8, n);
        *err.add(n) = 0;
    }
    -1
}

unsafe fn put(src: &[u8], buf: *mut u8, cap: usize) -> i32 {
    if buf.is_null() || cap < src.len() {
        return -1;
    }
    std::ptr::copy_nonoverlapping(src.as_ptr(), buf, src.len());
    src.len() as i32
}

fn boxed(s: Session) -> *mut Handle {
    Box::into_raw(Box::new(Handle { s, out: None, event: None }))
}

/// The protocol version (1).
#[no_mangle]
pub extern "C" fn lablink_version() -> u32 {
    crate::VERSION as u32
}

/// The GATT characteristic UUIDs: which 0 = receiver writes to the sender, 1 = sender notifies
/// the receiver. Writes 16 bytes.
///
/// # Safety
/// `out16` points to 16 writable bytes.
#[no_mangle]
pub unsafe extern "C" fn lablink_characteristic(which: i32, out16: *mut u8) {
    let u = if which == 0 { crate::CHAR_TO_SENDER } else { crate::CHAR_TO_RECEIVER };
    std::ptr::copy_nonoverlapping(u.as_ptr(), out16, 16);
}

/// Receiver: a new session. kinds: the accepted message kinds, comma-separated. ttl: seconds
/// (0: the default, 300). now: unix time. NULL on failure (see err).
///
/// # Safety
/// `app` and `kinds` are NUL-terminated; `err` points to `err_cap` writable bytes or is NULL.
#[no_mangle]
pub unsafe extern "C" fn lablink_receiver_new(
    app: *const c_char, kinds: *const c_char, ttl: u32, now: u64, err: *mut c_char, err_cap: usize,
) -> *mut Handle {
    let (Some(app), Some(kinds)) = (text(app), text(kinds)) else {
        fail(err, err_cap, "app and kinds must be UTF-8 text");
        return std::ptr::null_mut();
    };
    let list: Vec<&str> = kinds.split(',').filter(|k| !k.is_empty()).collect();
    match Session::receiver(app, &list, ttl, now) {
        Ok(s) => boxed(s),
        Err(e) => {
            fail(err, err_cap, &e.to_string());
            std::ptr::null_mut()
        }
    }
}

/// Sender: the session of a scanned QR text. NULL on failure (not a lablink code, expired).
///
/// # Safety
/// `qr` is NUL-terminated; `err` points to `err_cap` writable bytes or is NULL.
#[no_mangle]
pub unsafe extern "C" fn lablink_sender_new(qr: *const c_char, now: u64, err: *mut c_char, err_cap: usize) -> *mut Handle {
    let Some(qr) = text(qr) else {
        fail(err, err_cap, "the QR text must be UTF-8");
        return std::ptr::null_mut();
    };
    match Session::sender(qr, now) {
        Ok(s) => boxed(s),
        Err(e) => {
            fail(err, err_cap, &e.to_string());
            std::ptr::null_mut()
        }
    }
}

/// Free a session (its keys are wiped when it closes; freeing an open one closes it first).
///
/// # Safety
/// `h` came from lablink_receiver_new or lablink_sender_new and is not used again.
#[no_mangle]
pub unsafe extern "C" fn lablink_free(h: *mut Handle) {
    if !h.is_null() {
        let mut b = Box::from_raw(h);
        b.s.close();
    }
}

/// Text about the session into buf: what 0 = the QR text, 1 = the receiving app's name, 2 = the
/// accepted kinds (comma-separated), 3 = the service UUID as text. Returns its length, or -1 if
/// buf is too small (512 bytes always suffice).
///
/// # Safety
/// `h` is a live session; `buf` points to `cap` writable bytes.
#[no_mangle]
pub unsafe extern "C" fn lablink_text(h: *const Handle, what: i32, buf: *mut u8, cap: usize) -> i32 {
    let s = &(*h).s;
    let t = match what {
        0 => s.qr_text(),
        1 => s.app().to_string(),
        2 => s.kinds().join(","),
        _ => crate::uuid_text(&s.service_uuid()),
    };
    put(t.as_bytes(), buf, cap)
}

/// The BLE service UUID of the session (16 bytes).
///
/// # Safety
/// `h` is a live session; `out16` points to 16 writable bytes.
#[no_mangle]
pub unsafe extern "C" fn lablink_service_uuid(h: *const Handle, out16: *mut u8) {
    let u = (*h).s.service_uuid();
    std::ptr::copy_nonoverlapping(u.as_ptr(), out16, 16);
}

/// When the session expires (unix time).
///
/// # Safety
/// `h` is a live session.
#[no_mangle]
pub unsafe extern "C" fn lablink_expires(h: *const Handle) -> u64 {
    (*h).s.expires()
}

/// 0 = not connected yet, 1 = open (messages can flow), 2 = closed.
///
/// # Safety
/// `h` is a live session.
#[no_mangle]
pub unsafe extern "C" fn lablink_state(h: *const Handle) -> i32 {
    let s = &(*h).s;
    if s.is_closed() { 2 } else if s.is_open() { 1 } else { 0 }
}

/// The largest packet the transport carries (BLE: the negotiated MTU minus 3). Default 180.
///
/// # Safety
/// `h` is a live session.
#[no_mangle]
pub unsafe extern "C" fn lablink_set_packet_size(h: *mut Handle, size: u32) {
    (*h).s.set_packet_size(size as usize);
}

/// Receiver: the transport is connected; say hello.
///
/// # Safety
/// `h` is a live session; `err` points to `err_cap` writable bytes or is NULL.
#[no_mangle]
pub unsafe extern "C" fn lablink_start(h: *mut Handle, now: u64, err: *mut c_char, err_cap: usize) -> i32 {
    match (*h).s.start(now) {
        Ok(()) => 0,
        Err(e) => fail(err, err_cap, &e.to_string()),
    }
}

/// A packet arrived from the other side.
///
/// # Safety
/// `h` is a live session; `packet` points to `len` readable bytes.
#[no_mangle]
pub unsafe extern "C" fn lablink_feed(h: *mut Handle, packet: *const u8, len: usize, now: u64) {
    (*h).s.feed(slice::from_raw_parts(packet, len), now);
}

/// Time passed: closes the session if it expired or went quiet. Call about once a second.
///
/// # Safety
/// `h` is a live session.
#[no_mangle]
pub unsafe extern "C" fn lablink_tick(h: *mut Handle, now: u64) {
    (*h).s.tick(now);
}

/// Sender: send one message (UTF-8 text, at most 64 KiB). The answer arrives as a reply event.
///
/// # Safety
/// `h` is a live session; `message` points to `len` readable bytes; `err` as above.
#[no_mangle]
pub unsafe extern "C" fn lablink_send(h: *mut Handle, message: *const u8, len: usize, err: *mut c_char, err_cap: usize) -> i32 {
    match (*h).s.send(slice::from_raw_parts(message, len)) {
        Ok(()) => 0,
        Err(e) => fail(err, err_cap, &e.to_string()),
    }
}

/// Receiver: answer the message just received (accepted 1 or 0, a short note).
///
/// # Safety
/// `h` is a live session; `note` is NUL-terminated or NULL; `err` as above.
#[no_mangle]
pub unsafe extern "C" fn lablink_reply(h: *mut Handle, accepted: i32, note: *const c_char, err: *mut c_char, err_cap: usize) -> i32 {
    match (*h).s.reply(accepted != 0, text(note).unwrap_or("")) {
        Ok(()) => 0,
        Err(e) => fail(err, err_cap, &e.to_string()),
    }
}

/// End the session and tell the other side (send what lablink_next_output then gives).
///
/// # Safety
/// `h` is a live session.
#[no_mangle]
pub unsafe extern "C" fn lablink_close(h: *mut Handle) {
    (*h).s.close();
}

/// The size of the next packet to send, or -1 if there is none.
///
/// # Safety
/// `h` is a live session.
#[no_mangle]
pub unsafe extern "C" fn lablink_output_size(h: *mut Handle) -> i32 {
    let h = &mut *h;
    if h.out.is_none() {
        h.out = h.s.next_output();
    }
    h.out.as_ref().map_or(-1, |p| p.len() as i32)
}

/// The next packet to send, into buf. Returns its length, -1 if there is none or buf is too
/// small (ask lablink_output_size first; the packet then stays waiting).
///
/// # Safety
/// `h` is a live session; `buf` points to `cap` writable bytes.
#[no_mangle]
pub unsafe extern "C" fn lablink_next_output(h: *mut Handle, buf: *mut u8, cap: usize) -> i32 {
    if lablink_output_size(h) < 0 {
        return -1;
    }
    let hh = &mut *h;
    let n = put(hh.out.as_ref().unwrap(), buf, cap);
    if n >= 0 {
        hh.out = None;
    }
    n
}

fn payload(e: &Event) -> &[u8] {
    match e {
        Event::Message(m) => m,
        Event::Reply { note, .. } => note.as_bytes(),
        _ => &[],
    }
}

/// The size of the next event's data (0 for events without any), or -1 if there is no event.
///
/// # Safety
/// `h` is a live session.
#[no_mangle]
pub unsafe extern "C" fn lablink_event_size(h: *mut Handle) -> i32 {
    let h = &mut *h;
    if h.event.is_none() {
        h.event = h.s.next_event();
    }
    h.event.as_ref().map_or(-1, |e| payload(e).len() as i32)
}

/// The next event. kind: 1 connected; 2 a message arrived (its text in buf); 3 the reply to the
/// message sent (flag: 1 accepted, 0 refused; the note in buf); 4 closed (flag: 0 done, 1
/// expired, 2 idle, 3 the other side did not hold the key, 4 protocol error). Returns the data's
/// length, or -1 if there is no event or buf is too small (ask lablink_event_size first).
///
/// # Safety
/// `h` is a live session; `kind` and `flag` point to writable int32; `buf` to `cap` bytes.
#[no_mangle]
pub unsafe extern "C" fn lablink_next_event(h: *mut Handle, kind: *mut i32, flag: *mut i32, buf: *mut u8, cap: usize) -> i32 {
    if lablink_event_size(h) < 0 {
        return -1;
    }
    let hh = &mut *h;
    let e = hh.event.as_ref().unwrap();
    let data = payload(e);
    if data.len() > cap || (buf.is_null() && !data.is_empty()) {
        return -1;
    }
    let (k, f) = match e {
        Event::Connected => (1, 0),
        Event::Message(_) => (2, 0),
        Event::Reply { accepted, .. } => (3, *accepted as i32),
        Event::Closed(why) => (4, *why as i32),
    };
    *kind = k;
    *flag = f;
    if !data.is_empty() {
        std::ptr::copy_nonoverlapping(data.as_ptr(), buf, data.len());
    }
    let n = data.len() as i32;
    hh.event = None;
    n
}

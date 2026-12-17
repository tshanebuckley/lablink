//! lablink core: the protocol of a short-lived, encrypted link from a phone (sender) to a desktop
//! program (receiver), opened by a QR code the desktop shows. See SPEC.md.
//!
//! The core does no input or output. The application gives it the packets that arrived (`feed`)
//! and the current time, and takes from it the packets to send (`next_output`) and what happened
//! (`next_event`). Bluetooth, the camera and the screen belong to the application.

mod ffi;
pub mod session;

pub use session::{CloseReason, Event, Role, Session, SessionError};

/// Protocol version carried in the QR text ("LABLINK1:").
pub const VERSION: u8 = 1;
/// GATT characteristic the receiver writes to (receiver to sender).
pub const CHAR_TO_SENDER: [u8; 16] = uuid(*b"lablink:to-sendr");
/// GATT characteristic the sender notifies on (sender to receiver).
pub const CHAR_TO_RECEIVER: [u8; 16] = uuid(*b"lablink:to-recvr");
/// Largest message (the YAML text), in bytes.
pub const MAX_MESSAGE: usize = 64 * 1024;
/// Most messages in one session.
pub const MAX_MESSAGES: u32 = 32;
/// Default and longest lifetime of a session, in seconds.
pub const DEFAULT_TTL: u32 = 300;
pub const MAX_TTL: u32 = 1800;
/// A session with no packet for this long is closed, in seconds.
pub const IDLE_TIMEOUT: u64 = 60;
/// Default and smallest packet size (what fits one BLE write or notification).
pub const DEFAULT_PACKET: usize = 180;
pub const MIN_PACKET: usize = 20;

/// 16 fixed bytes as a version-4-shaped UUID (so Bluetooth stacks accept it as a custom UUID).
const fn uuid(mut b: [u8; 16]) -> [u8; 16] {
    b[6] = (b[6] & 0x0f) | 0x40;
    b[8] = (b[8] & 0x3f) | 0x80;
    b
}

/// A UUID's 16 bytes as text, "xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx".
pub fn uuid_text(b: &[u8; 16]) -> String {
    let h: String = b.iter().map(|x| format!("{x:02x}")).collect();
    format!("{}-{}-{}-{}-{}", &h[0..8], &h[8..12], &h[12..16], &h[16..20], &h[20..32])
}

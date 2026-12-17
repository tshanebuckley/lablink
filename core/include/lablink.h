/* lablink: a short-lived, encrypted link from a phone to a desktop program, opened by a QR code.
 *
 * The C interface of the core library (protocol 1). The core does no input or output: the
 * caller carries packets (lablink_feed for those that arrived, lablink_next_output for those
 * to send) and reads what happened (lablink_next_event). Times are Unix seconds. Text is
 * UTF-8; `err` buffers receive a zero-terminated message when a call fails (returns NULL or
 * a negative number). A handle is used from one thread at a time. See SPEC.md.
 */
#ifndef LABLINK_H
#define LABLINK_H

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

typedef struct lablink_session lablink_session;

/* what: lablink_text */
#define LABLINK_TEXT_QR 0
#define LABLINK_TEXT_APP 1
#define LABLINK_TEXT_KINDS 2 /* comma separated */
#define LABLINK_TEXT_UUID 3  /* the service UUID as text */

/* lablink_state */
#define LABLINK_WAITING 0
#define LABLINK_OPEN 1
#define LABLINK_CLOSED 2

/* event kinds: lablink_next_event */
#define LABLINK_EVENT_CONNECTED 1
#define LABLINK_EVENT_MESSAGE 2 /* buf: the message text */
#define LABLINK_EVENT_REPLY 3   /* flag: 1 accepted, 0 refused; buf: the note */
#define LABLINK_EVENT_CLOSED 4  /* flag: 0 done, 1 expired, 2 idle, 3 bad proof, 4 protocol error */

uint32_t lablink_version(void);

/* The two GATT characteristics, 16 bytes each, big-endian.
 * which 0: receiver writes to sender; 1: sender notifies receiver. */
void lablink_characteristic(int32_t which, uint8_t *out16);

/* The desktop side. kinds_csv: the message kinds it accepts, comma separated.
 * ttl: seconds the QR code is valid (0: 300; at most 1800). */
lablink_session *lablink_receiver_new(const char *app, const char *kinds_csv, uint32_t ttl,
                                      uint64_t now, char *err, size_t err_cap);
/* The phone side, from the text of a scanned QR code. */
lablink_session *lablink_sender_new(const char *qr, uint64_t now, char *err, size_t err_cap);
void lablink_free(lablink_session *h);

/* Copies the text (no terminator); returns its length, or -1 if cap is too small. */
int32_t lablink_text(const lablink_session *h, int32_t what, uint8_t *buf, size_t cap);
void lablink_service_uuid(const lablink_session *h, uint8_t *out16);
uint64_t lablink_expires(const lablink_session *h);
int32_t lablink_state(const lablink_session *h);
/* The largest packet the transport carries (BLE: MTU - 3). Default 180, at least 20. */
void lablink_set_packet_size(lablink_session *h, uint32_t size);

/* Receiver: the transport is connected; queue the hello. */
int32_t lablink_start(lablink_session *h, uint64_t now, char *err, size_t err_cap);
void lablink_feed(lablink_session *h, const uint8_t *packet, size_t len, uint64_t now);
void lablink_tick(lablink_session *h, uint64_t now);
/* Sender: one message (at most 64 KiB); wait for its reply before the next. */
int32_t lablink_send(lablink_session *h, const uint8_t *message, size_t len, char *err, size_t err_cap);
/* Receiver: answer the message just received. note: at most 500 characters. */
int32_t lablink_reply(lablink_session *h, int32_t accepted, const char *note, char *err, size_t err_cap);
void lablink_close(lablink_session *h);

/* Packets to send: size of the next one (-1: none), then take it. */
int32_t lablink_output_size(lablink_session *h);
int32_t lablink_next_output(lablink_session *h, uint8_t *buf, size_t cap);
/* Events: size of the next one's text (-1: none), then take it: fills kind and
 * flag, copies the text and returns its length, or -1. */
int32_t lablink_event_size(lablink_session *h);
int32_t lablink_next_event(lablink_session *h, int32_t *kind, int32_t *flag, uint8_t *buf, size_t cap);

#ifdef __cplusplus
}
#endif
#endif

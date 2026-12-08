//! The platform-event wire: a type-erased record stream between event producers (a host's platform layer) and C#'s dispatcher, carrying event types core never has to know about.
//!
//! One record is `type_id: u64` + `size: u32` (a 12-byte native-endian header) followed by `size` payload bytes, packed with no alignment; both sides decode by copy (`read_unaligned` / C#'s `MemoryMarshal.Read`), never by reference into the buffer. The payload is the `#[repr(C)]` bytes of one `#[buckminster_struct(event)]` type with padding zeroed, then, for a type marked `tail`, a variable-length byte tail (UTF-8 text, say) that `size` covers; consumers must never read outside the declared fields and the tail. Identity is [`EventTypeId`], a hash of package and type name, so any crate can mint event types without a central registry and the id survives boundaries `std::any::TypeId` cannot (languages, builds, files). Records never leave the process yet; a persisted trace format would have to pin endianness and layout versioning. There is deliberately no timestamp: a replay-friendly clock is undesigned, and it will come by widening the header, not per-event.

use std::mem::size_of;

use crate::ffi::BuckminsterWire;

/// Stable cross-language event-type identity: FNV-1a 64 over `"<CARGO_PKG_NAME>::<TypeName>"`, exactly as spelled (package names keep their hyphens). Derived by the buckminster_struct macro, never hand-written, so it cannot drift from the type; buckminster-ffi-dump validates global uniqueness, which makes 64 bits collision-safe in practice.
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub struct EventTypeId(u64);

impl EventTypeId {
    pub const fn of(package: &str, name: &str) -> EventTypeId {
        let mut hash = FNV_OFFSET;
        hash = fnv1a(hash, package.as_bytes());
        hash = fnv1a(hash, b"::");
        hash = fnv1a(hash, name.as_bytes());
        EventTypeId(hash)
    }

    pub const fn raw(self) -> u64 {
        self.0
    }
}

const FNV_OFFSET: u64 = 0xcbf2_9ce4_8422_2325;
const FNV_PRIME: u64 = 0x0000_0100_0000_01b3;

const fn fnv1a(mut hash: u64, bytes: &[u8]) -> u64 {
    let mut index = 0;
    while index < bytes.len() {
        hash ^= bytes[index] as u64;
        hash = hash.wrapping_mul(FNV_PRIME);
        index += 1;
    }
    hash
}

/// A type that crosses the event wire.
///
/// # Safety
///
/// Implemented only by the `#[buckminster_struct(event)]` expansion (and test types here). `TYPE_ID` must be derived from the type's own package and name: a lying id misdecodes as some other type on the far side. The bytes go through [`BuckminsterWire`], whose contract keeps padding zeroed.
pub unsafe trait EventPayload:
    BuckminsterWire + crate::ffi::BuckminsterMirrored + Copy
{
    const TYPE_ID: EventTypeId;
    /// Whether the type's records carry a variable-length tail after the struct (`#[buckminster_struct(event, tail)]`): it is pushed with [`EventQueue::push_tail`], never [`EventQueue::push`].
    const HAS_TAIL: bool;
}

const RECORD_HEADER: usize = 12;

/// The byte-stream event queue a host's platform layer fills and its poll export drains.
pub struct EventQueue {
    buffer: Vec<u8>,
    cursor: usize,
    records: usize,
}

impl EventQueue {
    pub fn new() -> EventQueue {
        EventQueue {
            buffer: Vec::new(),
            cursor: 0,
            records: 0,
        }
    }

    pub fn push<T: EventPayload>(&mut self, event: &T) {
        assert!(
            !T::HAS_TAIL,
            "an event type with a tail is pushed with push_tail"
        );
        self.push_record(event, &[]);
    }

    /// Pushes an event of a type marked `tail`, with its tail bytes after the struct.
    pub fn push_tail<T: EventPayload>(&mut self, event: &T, tail: &[u8]) {
        assert!(
            T::HAS_TAIL,
            "an event type without a tail is pushed with push"
        );
        self.push_record(event, tail);
    }

    fn push_record<T: EventPayload>(&mut self, event: &T, tail: &[u8]) {
        let size = u32::try_from(size_of::<T>() + tail.len())
            .expect("an event record larger than u32::MAX is nonsense");
        let start = self.buffer.len();
        self.buffer.resize(start + RECORD_HEADER + size as usize, 0);
        self.buffer[start..start + 8].copy_from_slice(&T::TYPE_ID.raw().to_ne_bytes());
        self.buffer[start + 8..start + RECORD_HEADER].copy_from_slice(&size.to_ne_bytes());
        let payload = start + RECORD_HEADER;
        event.buckminster_write_wire(&mut self.buffer[payload..payload + size_of::<T>()]);
        self.buffer[payload + size_of::<T>()..].copy_from_slice(tail);
        self.records += 1;
    }

    /// Copies as many whole records as fit into `out` and returns (bytes written, records remaining). A record that doesn't fit stays queued. When not even the first fits, nothing is drained: 0 is returned with the records remaining, and the head record's 12-byte header is written into `out` (when `out` has room for it), so the caller learns the size to grow its buffer to. An empty `out` is a sizing probe.
    pub fn drain_into(&mut self, out: &mut [u8]) -> (usize, usize) {
        let mut written = 0;
        while self.cursor < self.buffer.len() {
            let size = u32::from_ne_bytes(
                self.buffer[self.cursor + 8..self.cursor + RECORD_HEADER]
                    .try_into()
                    .expect("header slice is 4 bytes"),
            );
            let record_len = RECORD_HEADER + size as usize;
            if record_len <= out.len() - written {
                out[written..written + record_len]
                    .copy_from_slice(&self.buffer[self.cursor..self.cursor + record_len]);
                written += record_len;
                self.advance(record_len);
            } else {
                if written == 0 && out.len() >= RECORD_HEADER {
                    out[..RECORD_HEADER]
                        .copy_from_slice(&self.buffer[self.cursor..self.cursor + RECORD_HEADER]);
                }
                break;
            }
        }
        (written, self.records)
    }

    /// [`drain_into`](Self::drain_into) as a host's poll export returns it: (bytes written, records remaining) as the FFI's u32s.
    pub fn poll(&mut self, out: &mut [u8]) -> (u32, u32) {
        let (written, remaining) = self.drain_into(out);
        (written as u32, remaining as u32)
    }

    fn advance(&mut self, record_len: usize) {
        self.cursor += record_len;
        self.records -= 1;
        if self.cursor == self.buffer.len() {
            self.buffer.clear();
            self.cursor = 0;
        }
    }
}

impl Default for EventQueue {
    fn default() -> EventQueue {
        EventQueue::new()
    }
}

/// Permanent test export: the event-type-id hash of an identity string (`"<package>::<TypeName>"`), so a stale library or hash drift fails a test instead of silently mis-routing events.
#[crate::ffi::buckminster_export]
pub fn test_event_type_id(identity: &str) -> u64 {
    fnv1a(FNV_OFFSET, identity.as_bytes())
}

#[cfg(test)]
mod tests {
    use super::*;

    // Hand-written stand-ins for the #[buckminster_struct(event)] expansion, so these tests exercise the queue without the macro.
    #[repr(C)]
    #[derive(Clone, Copy, PartialEq, Debug)]
    struct EventProbe {
        window: u64,
        value: u32,
        // 4 bytes of trailing padding, so the zeroed-padding contract is exercised.
    }
    impl crate::ffi::BuckminsterMirrored for EventProbe {}
    unsafe impl BuckminsterWire for EventProbe {
        fn buckminster_write_wire(&self, out: &mut [u8]) {
            out[std::mem::offset_of!(EventProbe, window)..][..8]
                .copy_from_slice(&self.window.to_ne_bytes());
            out[std::mem::offset_of!(EventProbe, value)..][..4]
                .copy_from_slice(&self.value.to_ne_bytes());
        }
    }
    unsafe impl EventPayload for EventProbe {
        const TYPE_ID: EventTypeId = EventTypeId::of("buckminster-core", "EventProbe");
        const HAS_TAIL: bool = false;
    }

    #[repr(C)]
    #[derive(Clone, Copy, PartialEq, Debug)]
    struct EventTiny {
        value: u32,
    }
    impl crate::ffi::BuckminsterMirrored for EventTiny {}
    unsafe impl BuckminsterWire for EventTiny {
        fn buckminster_write_wire(&self, out: &mut [u8]) {
            out[..4].copy_from_slice(&self.value.to_ne_bytes());
        }
    }
    unsafe impl EventPayload for EventTiny {
        const TYPE_ID: EventTypeId = EventTypeId::of("buckminster-core", "EventTiny");
        const HAS_TAIL: bool = false;
    }

    #[repr(C)]
    #[derive(Clone, Copy, PartialEq, Debug)]
    struct EventTailed {
        value: u32,
    }
    impl crate::ffi::BuckminsterMirrored for EventTailed {}
    unsafe impl BuckminsterWire for EventTailed {
        fn buckminster_write_wire(&self, out: &mut [u8]) {
            out[..4].copy_from_slice(&self.value.to_ne_bytes());
        }
    }
    unsafe impl EventPayload for EventTailed {
        const TYPE_ID: EventTypeId = EventTypeId::of("buckminster-core", "EventTailed");
        const HAS_TAIL: bool = true;
    }

    fn decode<T: EventPayload>(record: &[u8]) -> T {
        let type_id = u64::from_ne_bytes(record[..8].try_into().unwrap());
        let size = u32::from_ne_bytes(record[8..12].try_into().unwrap()) as usize;
        assert_eq!(type_id, T::TYPE_ID.raw());
        assert_eq!(size, size_of::<T>());
        unsafe { std::ptr::read_unaligned(record[12..].as_ptr().cast::<T>()) }
    }

    // The hash is a cross-language contract, so the algorithm is pinned by vector, not just by round-trip.
    #[buckminster_test_support::test]
    fn type_id_hash_is_pinned() {
        assert_eq!(EventTypeId::of("a", "b").raw(), 0x19059f82dcfafc7e);
        assert_eq!(
            EventTypeId::of("buckminster-core", "EventProbe").raw(),
            0x40b3dcacfc989084
        );
        assert_eq!(fnv1a(FNV_OFFSET, b""), FNV_OFFSET);
        assert_eq!(fnv1a(FNV_OFFSET, b"a::b"), EventTypeId::of("a", "b").raw());
    }

    #[buckminster_test_support::test]
    fn push_then_drain_round_trips() {
        let mut queue = EventQueue::new();
        queue.push(&EventProbe {
            window: 7,
            value: 42,
        });
        queue.push(&EventTiny { value: 9 });
        let mut out = [0u8; 256];
        let (written, remaining) = queue.drain_into(&mut out);
        assert_eq!(remaining, 0);
        let first_len = RECORD_HEADER + size_of::<EventProbe>();
        let second_len = RECORD_HEADER + size_of::<EventTiny>();
        assert_eq!(written, first_len + second_len);
        assert_eq!(
            decode::<EventProbe>(&out[..first_len]),
            EventProbe {
                window: 7,
                value: 42
            }
        );
        assert_eq!(
            decode::<EventTiny>(&out[first_len..first_len + second_len]),
            EventTiny { value: 9 }
        );
    }

    #[buckminster_test_support::test]
    fn padding_bytes_are_zero_on_the_wire() {
        assert_eq!(
            size_of::<EventProbe>(),
            16,
            "EventProbe is the padded-payload case; if its layout changed, pick a new padded type"
        );
        let mut queue = EventQueue::new();
        queue.push(&EventProbe {
            window: u64::MAX,
            value: u32::MAX,
        });
        let mut out = [0xAAu8; 64];
        let (written, _) = queue.drain_into(&mut out);
        assert_eq!(written, RECORD_HEADER + 16);
        assert_eq!(&out[RECORD_HEADER + 12..RECORD_HEADER + 16], &[0, 0, 0, 0]);
    }

    #[buckminster_test_support::test]
    fn a_record_that_does_not_fit_waits_for_the_next_call() {
        let mut queue = EventQueue::new();
        queue.push(&EventTiny { value: 1 });
        queue.push(&EventTiny { value: 2 });
        let record_len = RECORD_HEADER + size_of::<EventTiny>();
        let mut out = vec![0u8; record_len];
        let (written, remaining) = queue.drain_into(&mut out);
        assert_eq!((written, remaining), (record_len, 1));
        assert_eq!(decode::<EventTiny>(&out).value, 1);
        let (written, remaining) = queue.drain_into(&mut out);
        assert_eq!((written, remaining), (record_len, 0));
        assert_eq!(decode::<EventTiny>(&out).value, 2);
    }

    #[buckminster_test_support::test]
    fn a_tail_round_trips_after_the_struct() {
        let mut queue = EventQueue::new();
        queue.push_tail(&EventTailed { value: 7 }, "héllo".as_bytes());
        queue.push_tail(&EventTailed { value: 8 }, &[]);
        let mut out = [0u8; 64];
        let (written, remaining) = queue.drain_into(&mut out);
        assert_eq!(remaining, 0);
        let first = RECORD_HEADER + 4 + "héllo".len();
        assert_eq!(written, first + RECORD_HEADER + 4);
        assert_eq!(
            u32::from_ne_bytes(out[8..12].try_into().unwrap()) as usize,
            4 + "héllo".len()
        );
        assert_eq!(&out[RECORD_HEADER + 4..first], "héllo".as_bytes());
        assert_eq!(
            u32::from_ne_bytes(out[first + 8..first + 12].try_into().unwrap()),
            4,
            "an empty tail adds nothing"
        );
    }

    #[buckminster_test_support::test]
    fn a_tail_type_is_pushed_only_with_its_tail() {
        let mut queue = EventQueue::new();
        let plain = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
            queue.push(&EventTailed { value: 1 })
        }));
        assert!(plain.is_err());
        let tailed = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
            queue.push_tail(&EventTiny { value: 1 }, b"x")
        }));
        assert!(tailed.is_err());
    }

    #[buckminster_test_support::test]
    fn a_record_bigger_than_the_buffer_stays_queued_and_reports_its_size() {
        let mut queue = EventQueue::new();
        let big = vec![b'a'; 300];
        queue.push(&EventTiny { value: 1 });
        queue.push_tail(&EventTailed { value: 2 }, &big);
        let mut out = vec![0u8; 64];
        // The tiny record fits; the big one waits behind it.
        assert_eq!(queue.drain_into(&mut out), (RECORD_HEADER + 4, 1));
        // Alone at the head, it can't fit: nothing drains, and its header says how much room it needs.
        assert_eq!(queue.drain_into(&mut out), (0, 1));
        let size = u32::from_ne_bytes(out[8..12].try_into().unwrap()) as usize;
        assert_eq!(size, 4 + big.len());
        out.resize(RECORD_HEADER + size, 0);
        assert_eq!(queue.drain_into(&mut out), (RECORD_HEADER + size, 0));
        assert_eq!(&out[RECORD_HEADER + 4..], &big[..]);
    }

    #[buckminster_test_support::test]
    fn an_empty_out_buffer_probes_without_dropping() {
        let mut queue = EventQueue::new();
        queue.push(&EventTiny { value: 5 });
        assert_eq!(queue.drain_into(&mut []), (0, 1));
        let mut out = [0u8; 64];
        let (written, remaining) = queue.drain_into(&mut out);
        assert_eq!((written, remaining), (RECORD_HEADER + 4, 0));
        assert_eq!(decode::<EventTiny>(&out[..RECORD_HEADER + 4]).value, 5);
    }

    #[crate::ffi::buckminster_enum]
    #[repr(u32)]
    #[derive(Clone, Copy, PartialEq, Debug)]
    enum ProbeMode {
        Alpha = 1,
        Beta = 2,
    }

    #[crate::ffi::buckminster_struct]
    #[repr(C)]
    #[derive(Clone, Copy, PartialEq, Debug)]
    struct ProbeTagged {
        mode: ProbeMode,
        value: u32,
    }

    // The u8 forces three padding bytes before the nested struct, so the padding contract must hold across nesting.
    #[crate::ffi::buckminster_struct(event)]
    #[repr(C)]
    #[derive(Clone, Copy, PartialEq, Debug)]
    struct EventNested {
        tag: u8,
        inner: ProbeTagged,
    }

    #[buckminster_test_support::test]
    fn enum_and_nested_struct_fields_write_their_bytes_and_leave_padding_zero() {
        assert_eq!(
            size_of::<EventNested>(),
            12,
            "tag, 3 padding bytes, then the 8-byte inner"
        );
        let mut queue = EventQueue::new();
        queue.push(&EventNested {
            tag: 0xFF,
            inner: ProbeTagged {
                mode: ProbeMode::Beta,
                value: u32::MAX,
            },
        });
        let mut out = [0xAAu8; 64];
        let (written, _) = queue.drain_into(&mut out);
        assert_eq!(written, RECORD_HEADER + 12);
        let payload = &out[RECORD_HEADER..RECORD_HEADER + 12];
        assert_eq!(payload[0], 0xFF);
        assert_eq!(
            &payload[1..4],
            &[0, 0, 0],
            "interior padding before the nested field stays zero"
        );
        let inner = std::mem::offset_of!(EventNested, inner);
        let mode = inner + std::mem::offset_of!(ProbeTagged, mode);
        assert_eq!(
            &payload[mode..mode + 4],
            &2u32.to_ne_bytes(),
            "the enum writes its repr"
        );
        let value = inner + std::mem::offset_of!(ProbeTagged, value);
        assert_eq!(&payload[value..value + 4], &u32::MAX.to_ne_bytes());
        assert_eq!(
            decode::<EventNested>(&out[..written]).inner.mode,
            ProbeMode::Beta
        );
    }

    #[buckminster_test_support::test]
    fn draining_an_empty_queue_is_a_quiet_no_op() {
        let mut queue = EventQueue::new();
        let mut out = [0u8; 16];
        assert_eq!(queue.drain_into(&mut out), (0, 0));
    }
}

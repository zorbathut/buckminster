//! The platform-event wire: a type-erased record stream between event producers (a host's platform layer) and C#'s dispatcher, carrying event types core never has to know about.
//!
//! One record is `type_id: u64` + `size: u32` (a 12-byte header, native-endian) followed by `size` payload bytes, records packed with no alignment; both sides decode by copy (`read_unaligned` / C#'s `MemoryMarshal.Read`), never by reference into the buffer. The payload is the `#[repr(C)]` bytes of one `#[buckminster_struct(event)]` type, with any padding bytes zeroed by the queue -- consumers must never read outside the declared fields. Identity is [`EventTypeId`], a hash of the owning package and type name, so any crate can mint event types with no central number registry and the id survives every boundary `std::any::TypeId` cannot (languages, builds, files). Records never leave the process today; a persisted trace format would pin endianness and layout versioning when it arrives. There is deliberately no timestamp in the header: what a deterministic-replay-friendly clock even means is undesigned, and per SDL's ms-to-ns regret it will be added by widening the header, not bolted on per-event.

use std::mem::size_of;

use crate::ffi::BuckminsterWire;

/// Stable cross-language event-type identity: FNV-1a 64 over `"<CARGO_PKG_NAME>::<TypeName>"`, exactly as spelled (package names keep their hyphens). Derived by the buckminster_struct macro from the compiling crate, never hand-written, so the id cannot drift from the type; buckminster-ffi-dump validates global uniqueness across every registered event type, which is what makes 64 bits collision-safe in practice.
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
/// Implemented ONLY by the `#[buckminster_struct(event)]` expansion (plus hand-written test types in this module). `TYPE_ID` must be derived from the type's own package and name -- the id IS the type's identity on the wire, and an id that lies misdecodes as some other type on the far side. The bytes themselves go through the [`BuckminsterWire`] supertrait, whose contract keeps padding zeroed.
pub unsafe trait EventPayload:
    BuckminsterWire + crate::ffi::BuckminsterMirrored + Copy
{
    const TYPE_ID: EventTypeId;
}

const RECORD_HEADER: usize = 12;

/// Why the failed drain also DROPS the record: the C# drain loop treats written == 0 with records remaining as "come back with the same buffer", so a permanently undrainable record would spin it forever -- dropping is what re-arms progress, and the error (mapped to InvalidArgument at the export) is what makes the bug loud instead of silent.
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum EventDrainError {
    /// The head record can never fit the caller's buffer; it has been dropped. Carries the raw id and full record length -- type names are not retained at runtime.
    RecordOversize { type_id: u64, record_len: usize },
}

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
        let size = u32::try_from(size_of::<T>())
            .expect("an event payload larger than u32::MAX is nonsense");
        let start = self.buffer.len();
        self.buffer.resize(start + RECORD_HEADER + size as usize, 0);
        self.buffer[start..start + 8].copy_from_slice(&T::TYPE_ID.raw().to_ne_bytes());
        self.buffer[start + 8..start + RECORD_HEADER].copy_from_slice(&size.to_ne_bytes());
        event.buckminster_write_wire(&mut self.buffer[start + RECORD_HEADER..]);
        self.records += 1;
    }

    /// Copies as many WHOLE records as fit into `out`, front of the queue first, and returns (bytes written, records remaining). A record that does not fit the remaining space stays queued for the next call -- unless it could never fit `out` at all, the oversize error case above. An empty `out` is a sizing probe, not an oversize condition: it drains nothing and drops nothing.
    pub fn drain_into(&mut self, out: &mut [u8]) -> Result<(usize, usize), EventDrainError> {
        let mut written = 0;
        while self.cursor < self.buffer.len() {
            let type_id = u64::from_ne_bytes(
                self.buffer[self.cursor..self.cursor + 8]
                    .try_into()
                    .expect("header slice is 8 bytes"),
            );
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
            } else if written == 0 && !out.is_empty() && record_len > out.len() {
                self.advance(record_len);
                return Err(EventDrainError::RecordOversize {
                    type_id,
                    record_len,
                });
            } else {
                break;
            }
        }
        Ok((written, self.records))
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

/// Permanent test export, buckminster_test_* family: the event-type-id hash of one identity string (`"<package>::<TypeName>"`), so C# tests can verify every generated TypeId constant against the live native library -- a stale library or a hash-algorithm drift fails here instead of silently mis-routing events.
#[crate::ffi::buckminster_export]
pub fn test_event_type_id(identity: &str) -> u64 {
    fnv1a(FNV_OFFSET, identity.as_bytes())
}

#[cfg(test)]
mod tests {
    use super::*;

    // Hand-written stand-ins for the macro expansion; the real thing arrives with #[buckminster_struct(event)].
    #[repr(C)]
    #[derive(Clone, Copy, PartialEq, Debug)]
    struct EventProbe {
        window: u64,
        value: u32,
        // 4 bytes of trailing padding: the zeroed-padding contract is exercised, not assumed.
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
    }

    fn decode<T: EventPayload>(record: &[u8]) -> T {
        let type_id = u64::from_ne_bytes(record[..8].try_into().unwrap());
        let size = u32::from_ne_bytes(record[8..12].try_into().unwrap()) as usize;
        assert_eq!(type_id, T::TYPE_ID.raw());
        assert_eq!(size, size_of::<T>());
        unsafe { std::ptr::read_unaligned(record[12..].as_ptr().cast::<T>()) }
    }

    // The hash is a cross-language contract (ffigen emits the value the macro computed; the C# canary re-derives it through buckminster_test_event_type_id), so the algorithm is pinned by vector, not just by round-trip.
    #[test]
    fn type_id_hash_is_pinned() {
        assert_eq!(EventTypeId::of("a", "b").raw(), 0x19059f82dcfafc7e);
        assert_eq!(
            EventTypeId::of("buckminster-core", "EventProbe").raw(),
            0x40b3dcacfc989084
        );
        assert_eq!(fnv1a(FNV_OFFSET, b""), FNV_OFFSET);
        assert_eq!(fnv1a(FNV_OFFSET, b"a::b"), EventTypeId::of("a", "b").raw());
    }

    #[test]
    fn push_then_drain_round_trips() {
        let mut queue = EventQueue::new();
        queue.push(&EventProbe {
            window: 7,
            value: 42,
        });
        queue.push(&EventTiny { value: 9 });
        let mut out = [0u8; 256];
        let (written, remaining) = queue.drain_into(&mut out).unwrap();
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

    #[test]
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
        let (written, _) = queue.drain_into(&mut out).unwrap();
        assert_eq!(written, RECORD_HEADER + 16);
        assert_eq!(&out[RECORD_HEADER + 12..RECORD_HEADER + 16], &[0, 0, 0, 0]);
    }

    #[test]
    fn a_record_that_does_not_fit_waits_for_the_next_call() {
        let mut queue = EventQueue::new();
        queue.push(&EventTiny { value: 1 });
        queue.push(&EventTiny { value: 2 });
        let record_len = RECORD_HEADER + size_of::<EventTiny>();
        let mut out = vec![0u8; record_len];
        let (written, remaining) = queue.drain_into(&mut out).unwrap();
        assert_eq!((written, remaining), (record_len, 1));
        assert_eq!(decode::<EventTiny>(&out).value, 1);
        let (written, remaining) = queue.drain_into(&mut out).unwrap();
        assert_eq!((written, remaining), (record_len, 0));
        assert_eq!(decode::<EventTiny>(&out).value, 2);
    }

    #[test]
    fn an_oversize_record_reports_and_drops() {
        let mut queue = EventQueue::new();
        queue.push(&EventProbe {
            window: 1,
            value: 2,
        });
        queue.push(&EventTiny { value: 3 });
        let mut out = [0u8; RECORD_HEADER + 4];
        let error = queue.drain_into(&mut out).unwrap_err();
        assert_eq!(
            error,
            EventDrainError::RecordOversize {
                type_id: EventProbe::TYPE_ID.raw(),
                record_len: RECORD_HEADER + size_of::<EventProbe>(),
            }
        );
        // The oversize record is gone; the queue keeps draining behind it.
        let (written, remaining) = queue.drain_into(&mut out).unwrap();
        assert_eq!(
            (written, remaining),
            (RECORD_HEADER + size_of::<EventTiny>(), 0)
        );
        assert_eq!(decode::<EventTiny>(&out[..RECORD_HEADER + 4]).value, 3);
    }

    #[test]
    fn an_empty_out_buffer_probes_without_dropping() {
        let mut queue = EventQueue::new();
        queue.push(&EventTiny { value: 5 });
        assert_eq!(queue.drain_into(&mut []).unwrap(), (0, 1));
        let mut out = [0u8; 64];
        let (written, remaining) = queue.drain_into(&mut out).unwrap();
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

    // The u8 forces three padding bytes before the nested struct: the padding contract now has to hold across a nesting boundary too.
    #[crate::ffi::buckminster_struct(event)]
    #[repr(C)]
    #[derive(Clone, Copy, PartialEq, Debug)]
    struct EventNested {
        tag: u8,
        inner: ProbeTagged,
    }

    #[test]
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
        let (written, _) = queue.drain_into(&mut out).unwrap();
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

    #[test]
    fn draining_an_empty_queue_is_a_quiet_no_op() {
        let mut queue = EventQueue::new();
        let mut out = [0u8; 16];
        assert_eq!(queue.drain_into(&mut out).unwrap(), (0, 0));
    }
}

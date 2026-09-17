//! The FFI entry-point rails -- every fallible `buckminster_*` export is a thin `extern "C"` fn whose body runs inside [`guard`], which contains panics, maps errors to codes, and stores the message for [`buckminster_last_error_message`] -- plus the per-call seams generated wrappers invoke from inside those bodies ([`object_access_check`]). Public because macro-generated export wrappers (buckminster-ffi-macros) call these through the stable `::buckminster_core::ffi::` path -- from this crate and from any future module crate that depends on core alike.

use std::cell::{Cell, RefCell};
use std::ffi::{CString, c_char};
use std::fmt;
use std::marker::PhantomData;
use std::ops::{BitOr, BitOrAssign};
use std::panic::{AssertUnwindSafe, catch_unwind};

use crate::demesne::Demesne;

// Re-exported so exporting code imports the attribute macros and the rails from one place (`use crate::ffi::{buckminster_export, guard, ...}`).
pub use buckminster_ffi_macros::{
    buckminster_enum, buckminster_export, buckminster_object, buckminster_struct, buckminster_trait,
};

#[cfg(feature = "ffi-dump")]
pub use inventory;
#[cfg(feature = "ffi-dump")]
pub mod meta;

/// Marker implemented by every type that may appear in an FFI signature or a mirrored-struct field: #[buckminster_struct] types, plain #[buckminster_enum] types, and `Flags<E>` (a #[buckminster_enum(flags)] bit enum is deliberately NOT marked -- it crosses only as the set). #[buckminster_export] asserts it for each mirrored type in a signature, so an unmarked type fails EVERY build with a trait error, not just dump builds.
#[diagnostic::on_unimplemented(
    message = "`{Self}` is not an FFI-mirrored type",
    note = "types in FFI signatures and mirrored-struct fields must carry #[buckminster_struct] or #[buckminster_enum]",
    note = "a #[buckminster_enum(flags)] bit enum crosses as a set: write `Flags<{Self}>`"
)]
pub trait BuckminsterMirrored {}

/// A type that crosses the FFI by value as a primitive scalar -- its `Repr` -- where only some `Repr` values are valid, so construction is validated; its values are exactly the values of one generated C# enum. Implemented by every plain #[buckminster_enum] type (`#[repr(i32)]`/`#[repr(u32)]`), and by `Flags<E>` (`#[repr(transparent)]` over u32) for the #[buckminster_enum(flags)] bit enums, which do not implement it themselves -- one bit is not a value that crosses; the set is. The export macro's enum-param glue goes through this, so an out-of-range discriminant arriving from C# is InvalidArgument -- never a transmuted invalid enum value. The type authors its own rejection message (`invalid LogLevel discriminant 9`); the glue only prefixes where the value arrived.
#[diagnostic::on_unimplemented(
    message = "`{Self}` does not cross the FFI by value",
    note = "#[buckminster_enum] types and `Flags<E>` sets pass by value; a #[buckminster_struct] passes by reference (`&{Self}`)",
    note = "a #[buckminster_enum(flags)] bit enum crosses as a set: write `Flags<{Self}>`"
)]
pub trait BuckminsterRepr: Copy {
    type Repr: Copy + std::fmt::Display;
    fn buckminster_from_raw(raw: Self::Repr) -> Result<Self, String>;
    fn buckminster_raw(self) -> Self::Repr;
}

/// Field-wise wire serialization, implemented by every #[buckminster_struct] type (a generated per-field walk over offset_of!) and by the FFI scalars; `EventQueue::push` writes a record through it.
///
/// # Safety
///
/// `buckminster_write_wire` must place each field's native-endian bytes at its `#[repr(C)]` offset within `out` (exactly `size_of::<Self>()` bytes, handed over zeroed) and touch nothing else, so the zeroed bytes stay zero where the type has padding -- a whole-struct byte copy would smuggle uninitialized padding onto the event wire (UB to read, and non-reproducible for the future recorded-trace format).
pub unsafe trait BuckminsterWire {
    fn buckminster_write_wire(&self, out: &mut [u8]);
}

// bool is deliberately absent: it is outside the mirrored-field vocabulary (no C-ABI-agreed width), so nothing can ask to write one.
macro_rules! scalar_wire {
    ($($ty:ty),*) => {$(
        unsafe impl BuckminsterWire for $ty {
            #[inline]
            fn buckminster_write_wire(&self, out: &mut [u8]) {
                out[..std::mem::size_of::<$ty>()].copy_from_slice(&self.to_ne_bytes());
            }
        }
    )*};
}
scalar_wire!(i8, u8, i16, u16, i32, u32, i64, u64, f32, f64, usize);

/// Validation of raw bytes BEFORE they are ever read as Self, implemented by every mirrored type: scalars are always valid, a #[buckminster_enum] checks its discriminant, a #[buckminster_struct] walks its fields naming the offending one. The export macro runs it on every pointer-crossing mirror (`&T`, `&mut T`, `&[T]`) before forming the reference, so an out-of-range discriminant arriving from C# is InvalidArgument -- never a transmuted invalid enum value, which would be UB the moment the reference existed.
///
/// # Safety
///
/// Implementations may read only through `*const <field type>` / `*const Repr` and must never form a `&Self` or read a `Self`: the bytes may not be a valid `Self` yet, which is the whole point.
pub unsafe trait BuckminsterValidate {
    /// Ok if the bytes at `ptr` are a valid `Self`; Err names the offending field path and value.
    ///
    /// # Safety
    ///
    /// `ptr` must be non-null, aligned for `Self`, and point at `size_of::<Self>()` readable bytes of one allocation.
    unsafe fn buckminster_validate_raw(ptr: *const Self) -> Result<(), String>;
}

macro_rules! scalar_validate {
    ($($ty:ty),*) => {$(
        unsafe impl BuckminsterValidate for $ty {
            #[inline]
            unsafe fn buckminster_validate_raw(_ptr: *const Self) -> Result<(), String> {
                Ok(())
            }
        }
    )*};
}
scalar_validate!(i8, u8, i16, u16, i32, u32, i64, u64, f32, f64, usize);

// The flags vocabulary: a `#[buckminster_enum(flags)]` enum names the bits, and `Flags<E>` is a set of them. The bit enum itself never crosses the FFI; the set does, wherever a plain enum can (by value, as a mirrored-struct field), validated the same way -- a bit the enum does not declare is rejected, in both directions.

/// Bit vocabulary of a `#[buckminster_enum(flags)]` type: every variant is one distinct power-of-two u32 bit, and values are sets, spelled `Flags<Self>`. Generated by the attribute, never hand-implemented.
pub trait BuckminsterFlags: Copy {
    /// The enum's name, for rejection messages.
    const NAME: &'static str;
    /// Every declared bit, OR-ed together.
    const ALL: u32;
    fn bit(self) -> u32;
}

/// A set of `E`'s bits, `#[repr(transparent)]` over u32. `KeyModifiers::Shift | KeyModifiers::Control` spells one; the C# mirror is the `[Flags]` enum generated from `E`.
#[repr(transparent)]
// fn(E) -> E: the marker names E without owning one, so Flags is Send + Sync whatever E is.
pub struct Flags<E>(u32, PhantomData<fn(E) -> E>);

impl<E: BuckminsterFlags> Flags<E> {
    /// The set with no bits.
    pub const fn empty() -> Self {
        Flags(0, PhantomData)
    }

    /// None if `bits` has a bit `E` does not declare.
    pub fn from_bits(bits: u32) -> Option<Self> {
        if (bits & !E::ALL) == 0 {
            Some(Flags(bits, PhantomData))
        } else {
            None
        }
    }

    /// The raw bits, as they cross the FFI.
    pub fn bits(self) -> u32 {
        self.0
    }

    /// Whether `flag`'s bit is in the set.
    pub fn contains(self, flag: E) -> bool {
        (self.0 & flag.bit()) != 0
    }
}

impl<E> Clone for Flags<E> {
    fn clone(&self) -> Self {
        *self
    }
}

impl<E> Copy for Flags<E> {}

impl<E> PartialEq for Flags<E> {
    fn eq(&self, other: &Self) -> bool {
        self.0 == other.0
    }
}

impl<E> Eq for Flags<E> {}

impl<E: BuckminsterFlags> fmt::Debug for Flags<E> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "{}({:#x})", E::NAME, self.0)
    }
}

impl<E: BuckminsterFlags> From<E> for Flags<E> {
    fn from(flag: E) -> Self {
        Flags(flag.bit(), PhantomData)
    }
}

impl<E: BuckminsterFlags> BitOr<E> for Flags<E> {
    type Output = Flags<E>;

    fn bitor(self, flag: E) -> Flags<E> {
        Flags(self.0 | flag.bit(), PhantomData)
    }
}

impl<E: BuckminsterFlags> BitOrAssign<E> for Flags<E> {
    fn bitor_assign(&mut self, flag: E) {
        self.0 |= flag.bit();
    }
}

impl<E: BuckminsterFlags> BuckminsterMirrored for Flags<E> {}

impl<E: BuckminsterFlags> BuckminsterRepr for Flags<E> {
    type Repr = u32;

    fn buckminster_from_raw(raw: u32) -> Result<Self, String> {
        Self::from_bits(raw).ok_or_else(|| {
            format!(
                "undeclared {} bits {:#x} in {raw:#x}",
                E::NAME,
                raw & !E::ALL
            )
        })
    }

    fn buckminster_raw(self) -> u32 {
        self.0
    }
}

unsafe impl<E: BuckminsterFlags> BuckminsterWire for Flags<E> {
    fn buckminster_write_wire(&self, out: &mut [u8]) {
        self.0.buckminster_write_wire(out)
    }
}

unsafe impl<E: BuckminsterFlags> BuckminsterValidate for Flags<E> {
    unsafe fn buckminster_validate_raw(ptr: *const Self) -> Result<(), String> {
        // Any u32 is a valid Flags bit pattern as far as the language goes; the read is through the repr anyway, matching the enum rail.
        let raw = unsafe { std::ptr::read(ptr.cast::<u32>()) };
        Self::buckminster_from_raw(raw).map(drop)
    }
}

// The dump identity is the bit enum's: a Flags<E> field or parameter reads as mirror `E` in the dump, and E's enum record says it is a flags enum. Unambiguous only because the bit enum cannot cross bare -- if that ever changes, the dump needs a set marker on the field or parameter, not just on the enum.
#[cfg(feature = "ffi-dump")]
impl<E: BuckminsterFlags + meta::BuckminsterMirror> meta::BuckminsterMirror for Flags<E> {
    const CRATE: &'static str = <E as meta::BuckminsterMirror>::CRATE;
    const NAME: &'static str = <E as meta::BuckminsterMirror>::NAME;
}

/// Error codes returned by every fallible buckminster_* export. Future codes append; no generic catch-all.
#[buckminster_enum]
#[repr(i32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum FfiCode {
    Ok = 0,
    Panic = 1,
    CallbackError = 2,
    InvalidArgument = 3,
    Poisoned = 4,
}

/// The FFI-problem channel: stale/destroyed handles, poisoned scopes, wrong-thread calls, protocol violations (bad pointers, invalid UTF-8), unconfigured subsystems. Surfaced to C# as exceptions because hitting one means a bug or a dead object -- never expected control flow. Domain failures (an operation that can legitimately not succeed) are NOT FfiErrors: model them as ordinary returned data, and give the export the plain non-Result form when it has no FFI-lifecycle concerns at all.
#[derive(Debug)]
pub struct FfiError {
    pub code: FfiCode,
    pub message: String,
}

impl FfiError {
    pub fn new(code: FfiCode, message: impl Into<String>) -> FfiError {
        FfiError {
            code,
            message: message.into(),
        }
    }
}

thread_local! {
    // The message backing buckminster_last_error_message, per calling thread. None whenever the last guarded call on this thread succeeded.
    static LAST_ERROR: RefCell<Option<CString>> = const { RefCell::new(None) };
    // The per-thread FFI-call token: nonzero while a guard is live on this thread, unique per (thread, call). Log records stamp it at emit; the drain compares it to decide whether the delivery-time managed stack was captured under the very call that emitted the record. Plain thread-locals, no global atomic: the token is only ever compared alongside the thread id, so per-thread uniqueness suffices and the per-call cost stays at a Cell bump. INVARIANT the C# side leans on: the counter never resets for the process lifetime -- the engine's per-drain managed-capture cache keys on the token alone, and a cycle-scoped counter would let a stale cached stack masquerade as fresh.
    static CALL_TOKEN: Cell<u64> = const { Cell::new(0) };
    static CALL_COUNTER: Cell<u64> = const { Cell::new(0) };
}

// Scopes one guard's call token: enter stamps a fresh token, drop RESTORES the previous one -- never clears. Guards nest (a log sink re-entering buckminster_* mid-drain runs a nested guard), and a clear-on-exit would zero the outer call's token halfway through its own drain, killing correlation for the rest of the batch. 0 is only ever the base of the stack ("outside any export").
struct CallTokenScope {
    previous: u64,
}

impl CallTokenScope {
    fn enter() -> CallTokenScope {
        let previous = CALL_TOKEN.get();
        let next = CALL_COUNTER.get() + 1;
        CALL_COUNTER.set(next);
        CALL_TOKEN.set(next);
        CallTokenScope { previous }
    }
}

impl Drop for CallTokenScope {
    fn drop(&mut self) {
        CALL_TOKEN.set(self.previous);
    }
}

/// The current FFI-call token for this thread (0 = not inside any export). Public within the crate's logging seam only in spirit -- it exists for record stamping and drain correlation.
pub(crate) fn current_call_token() -> u64 {
    CALL_TOKEN.get()
}

/// Runs an export body with the standard rails: `catch_unwind` so no panic crosses the FFI, the exit-drain (buffered log records deliver at the tail of EVERY export, records-before-result -- see logging::drain_at_exit), error-to-code mapping, and last-error storage. Success clears the stored error, so a null from `buckminster_last_error_message` always means "last call on this thread succeeded".
///
/// Sequencing is load-bearing: body, then drain, then LAST_ERROR as the FINAL act. The log sink is C# code whose nested `buckminster_*` calls clobber this thread's LAST_ERROR -- storing the body's error before draining would let a sink's successful nested call clear it, breaking "null means success" exactly on the failed-call-with-diagnostics case.
///
/// LAST_ERROR is only ever borrowed inside store_error/clear_error, never across `body()` or the drain -- a callback reentering `buckminster_*` on this thread nests `guard` (PLAN.md callback rule 4, applied to the wrapper itself).
pub fn guard(body: impl FnOnce() -> Result<(), FfiError>) -> i32 {
    // The default panic hook stays installed: a contained panic still prints its backtrace to stderr, which is loud and intended.
    //
    // AssertUnwindSafe is justified because the only state this module observes after a caught panic is LAST_ERROR, which is written after everything else. The rail's contract for callers: Panic means the state the body was mutating is suspect. For globals- and demesne-scoped exports that suspicion is enforced -- globals.rs/demesne.rs catch the panic inside their lock scopes and mark the scope poisoned (every later op but shutdown/destroy returns Poisoned), then re-report it through this rail as an FfiError; a panic reaching the catch_unwind below is one from outside any such scope.
    // The token scope must outlive the DRAIN, not just the body: the drain is where records are compared against the live token, and it runs inside this guard.
    let _call_token = CallTokenScope::enter();
    // Each catch maps its payload to a message IMMEDIATELY: panic_message takes the hook's stashed capture, and deferring the body's take past the drain would let a drain panic overwrite the stash -- decorating the body's panic with the drain's location and trace.
    let body_outcome =
        catch_unwind(AssertUnwindSafe(body)).map_err(|payload| panic_message(&payload));
    // The drain runs unconditionally (a routine error return or a contained panic deserves its diagnostics more, not less) and under its own catch_unwind: it executes outside the body's containment, and an unwind from here would cross the extern "C" boundary and abort the process.
    let drain_outcome = catch_unwind(AssertUnwindSafe(crate::logging::drain_at_exit))
        .map_err(|payload| panic_message(&payload));
    // Precedence: the body's outcome always wins the return code. A drain failure surfaces as this call's result only when the body succeeded; when both fail, the body's code and message return and the sink's exception is still in the C# stash (FfiCall takes it unconditionally and attaches it -- true for the standard thunk, which always stashes before returning nonzero; a hypothetical non-stashing registrant would lose its drain error here), while a drain PANIC alongside a body failure is reported only by the panic hook's stderr backtrace -- accepted, the body's error must not be masked.
    match body_outcome {
        Ok(Ok(())) => match drain_outcome {
            Ok(Ok(())) => {
                clear_error();
                FfiCode::Ok as i32
            }
            Ok(Err(error)) => {
                store_error(error.message);
                error.code as i32
            }
            Err(message) => {
                store_error(message);
                FfiCode::Panic as i32
            }
        },
        Ok(Err(error)) => {
            // An FfiError carrying Ok would report success to the caller while storing an error message, silently breaking "null means the last call succeeded".
            debug_assert!(
                error.code != FfiCode::Ok,
                "FfiError constructed with FfiCode::Ok"
            );
            store_error(error.message);
            error.code as i32
        }
        Err(message) => {
            store_error(message);
            FfiCode::Panic as i32
        }
    }
}

/// The per-call access-check seam for object bindings: every child-object export calls this first inside its [`crate::demesne::with_demesne`] body, before the child accessor and handle resolution, so a future wrong-thread or conformance failure reports as itself rather than as a stale handle. Empty by design until a policy exists -- thread-affinity checks and a stricter-than-necessary portability conformance mode (run the web backend's rules natively to catch violations before porting) attach here, and retrofitting a per-call hook after a dozen resource types exist is the expensive version. When that policy lands, expose the per-demesne state it reads as `pub(crate)`, not `pub` -- widening `Demesne`'s public surface would undo the point of housing the check here.
#[expect(unused_variables)]
#[inline]
pub fn object_access_check(demesne: &Demesne, export: &'static str) -> Result<(), FfiError> {
    Ok(())
}

// CString::new fails on interior NULs; the message must never be silently lost, so sanitize instead.
fn store_error(message: String) {
    let sanitized = message.replace('\0', "\\0");
    let cstring = CString::new(sanitized).expect("no interior NULs remain after sanitizing");
    LAST_ERROR.with(|slot| {
        *slot.borrow_mut() = Some(cstring);
    });
}

fn clear_error() {
    LAST_ERROR.with(|slot| {
        *slot.borrow_mut() = None;
    });
}

/// The human-readable text of a caught panic payload, enriched with the hook's capture when one is stashed: the panic's source location and its symbolized, pruned native trace ride the message into the FfiError -- so the exception FfiCall raises C#-side carries the Rust half of the story in its message, and its own managed stack carries the other. Shared by `guard` and the scoped inner catches (globals.rs, demesne.rs), which convert a panic into a poison + Panic-coded FfiError instead of letting it unwind through the held MutexGuard; every catch site calling this exactly once per caught panic is the stash's take discipline.
pub fn panic_message(payload: &Box<dyn std::any::Any + Send>) -> String {
    let text = if let Some(text) = payload.downcast_ref::<&str>() {
        (*text).to_string()
    } else if let Some(text) = payload.downcast_ref::<String>() {
        text.clone()
    } else {
        "panic payload of unknown type".to_string()
    };
    let Some(capture) = crate::logging::take_panic_capture() else {
        // No capture means the hook never saw this panic (logging was never configured); the payload text alone is still the honest report.
        return text;
    };
    let mut message = text;
    if !capture.location.is_empty() {
        message.push_str(&format!("\npanicked at {}", capture.location));
    }
    let trace = capture.trace_text();
    if !trace.is_empty() {
        message.push('\n');
        message.push_str(&trace);
    }
    message
}

/// The (ptr, len) span contract for string-taking exports, with the empty-span null pointer allowance (C#'s fixed on an empty array pins null; from_raw_parts(null, 0) is UB-adjacent and must never be constructed). Shared by hand-written exports and macro-generated wrappers alike.
///
/// # Safety
/// `ptr` must point to `len` readable bytes when `len > 0` (invalid UTF-8 is rejected as an error, not UB).
pub unsafe fn utf8_arg<'a>(ptr: *const u8, len: usize, what: &str) -> Result<&'a str, FfiError> {
    if len == 0 {
        return Ok("");
    }
    if ptr.is_null() {
        return Err(FfiError::new(
            FfiCode::InvalidArgument,
            format!("{what}: null pointer with nonzero length"),
        ));
    }
    let bytes = unsafe { std::slice::from_raw_parts(ptr, len) };
    std::str::from_utf8(bytes)
        .map_err(|_| FfiError::new(FfiCode::InvalidArgument, format!("{what}: not valid UTF-8")))
}

/// Null if the last `buckminster_*` call on this thread succeeded; otherwise the error message, valid until the next `buckminster_*` call other than `buckminster_last_error_message` itself on the same thread (reading is non-destructive and repeatable). Callers copy immediately. This is the one deliberate exception to "every export runs inside guard": it is infallible, and routing it through guard would clear the very error it exists to read.
#[unsafe(no_mangle)]
pub extern "C" fn buckminster_last_error_message() -> *const c_char {
    LAST_ERROR.with(|slot| match slot.borrow().as_ref() {
        Some(message) => message.as_ptr(),
        None => std::ptr::null(),
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn stored_error() -> Option<String> {
        LAST_ERROR.with(|slot| {
            slot.borrow().as_ref().map(|message| {
                message
                    .to_str()
                    .expect("stored messages are valid UTF-8")
                    .to_string()
            })
        })
    }

    #[test]
    fn guard_contains_panic_and_captures_message() {
        // The panic hook is process-global; without this explicit install the enrichment below would depend on whether some other test configured logging first (installing is Once-idempotent, so this is race-free with configure). Any test asserting panic-message shape must do the same.
        crate::logging::install_panic_hook();
        let code = guard(|| panic!("test panic message"));
        assert_eq!(code, FfiCode::Panic as i32);
        let error = stored_error().unwrap();
        assert!(
            error.starts_with("test panic message"),
            "panic payload must lead the stored error: {error}"
        );
        assert!(
            error.contains("panicked at"),
            "the hook's location enrichment must follow the payload: {error}"
        );
    }

    #[test]
    fn guard_maps_error_to_its_code() {
        let code = guard(|| Err(FfiError::new(FfiCode::InvalidArgument, "bad input")));
        assert_eq!(code, FfiCode::InvalidArgument as i32);
        assert_eq!(stored_error().as_deref(), Some("bad input"));
    }

    #[test]
    fn guard_success_clears_stored_error() {
        guard(|| Err(FfiError::new(FfiCode::InvalidArgument, "bad input")));
        let code = guard(|| Ok(()));
        assert_eq!(code, FfiCode::Ok as i32);
        assert_eq!(stored_error(), None);
    }

    #[test]
    fn store_error_sanitizes_interior_nuls() {
        store_error("before\0after".to_string());
        assert_eq!(stored_error().as_deref(), Some("before\\0after"));
    }

    #[buckminster_enum(flags)]
    #[repr(u32)]
    #[derive(Clone, Copy, PartialEq, Eq, Debug)]
    enum Bits {
        A = 1,
        B = 2,
        D = 8,
    }

    #[test]
    fn from_bits_accepts_exactly_the_declared_bits() {
        assert_eq!(Bits::ALL, 11);
        assert_eq!(Flags::<Bits>::from_bits(0), Some(Flags::empty()));
        assert_eq!(Flags::<Bits>::from_bits(11).map(Flags::bits), Some(11));
        assert_eq!(Flags::<Bits>::from_bits(4), None);
        assert_eq!(Flags::<Bits>::from_bits(12), None);
    }

    #[test]
    fn sets_build_from_bits_with_or() {
        let set = Bits::A | Bits::D;
        assert_eq!(Some(set), Flags::from_bits(9));
        assert!(set.contains(Bits::A));
        assert!(!set.contains(Bits::B));
        let mut grown = Flags::from(Bits::B);
        grown |= Bits::A;
        assert_eq!(grown.bits(), 3);
        assert_eq!((grown | Bits::D).bits(), 11);
        assert_eq!(format!("{grown:?}"), "Bits(0x3)");
    }

    #[test]
    fn the_enum_rail_round_trips_and_rejects_with_the_offending_bits() {
        let set = Flags::<Bits>::buckminster_from_raw(3).expect("declared bits");
        assert_eq!(set.buckminster_raw(), 3);
        let error = Flags::<Bits>::buckminster_from_raw(0x13).expect_err("0x10 is undeclared");
        assert!(error.contains("Bits"), "{error}");
        assert!(error.contains("0x10"), "{error}");
        assert!(error.contains("0x13"), "{error}");
    }

    #[test]
    fn wire_and_raw_validation_go_through_the_u32() {
        let mut out = [0u8; 4];
        (Bits::A | Bits::D).buckminster_write_wire(&mut out);
        assert_eq!(out, 9u32.to_ne_bytes());

        let valid: u32 = 9;
        let invalid: u32 = 0x10;
        let valid_result =
            unsafe { Flags::<Bits>::buckminster_validate_raw((&raw const valid).cast()) };
        assert_eq!(valid_result, Ok(()));
        let error = unsafe { Flags::<Bits>::buckminster_validate_raw((&raw const invalid).cast()) }
            .expect_err("0x10 is undeclared");
        assert!(error.contains("Bits"), "{error}");
    }
}

//! The FFI entry-point rails: [`guard`] wraps every fallible `buckminster_*` export body, and per-call seams like [`object_access_check`] live here. Public because macro-generated wrappers in any crate call them through `::buckminster_core::ffi::`.

use std::cell::{Cell, RefCell};
use std::fmt;
use std::marker::PhantomData;
use std::ops::{BitOr, BitOrAssign};
use std::panic::{AssertUnwindSafe, catch_unwind};

use crate::demesne::Demesne;

// Re-exported so exporting code imports the attribute macros and the rails from one place.
pub use buckminster_ffi_macros::{
    buckminster_descriptor, buckminster_enum, buckminster_export, buckminster_object,
    buckminster_struct, buckminster_trait,
};

pub mod desc;

#[cfg(feature = "ffi-dump")]
pub use inventory;
#[cfg(feature = "ffi-dump")]
pub mod meta;

/// Marker for every type allowed in an FFI signature or mirrored-struct field. A flags bit enum is deliberately unmarked: only `Flags<E>` crosses. #[buckminster_export] asserts it, so an unmarked type fails every build, not just dump builds.
#[diagnostic::on_unimplemented(
    message = "`{Self}` is not an FFI-mirrored type",
    note = "types in FFI signatures and mirrored-struct fields must carry #[buckminster_struct] or #[buckminster_enum]",
    note = "a #[buckminster_enum(flags)] bit enum crosses as a set: write `Flags<{Self}>`"
)]
pub trait BuckminsterMirrored {}

/// A root declared by `buckminster_roots!`: a binding class whose identity is the demesne. Placements name roots by path, and the macros check the path against this trait, so a typo fails the build.
pub trait BuckminsterRoot {
    const CRATE: &'static str;
    const NAME: &'static str;
}

/// Declares roots: binding classes whose identity is the demesne itself (WebGPU's device and queue), each a marker type that placements name. `public Name` or `internal Name`; `(member: Child, ...)` lists child roots the root hands out as members.
#[macro_export]
macro_rules! buckminster_roots {
    ($($(#[doc = $doc:literal])* $visibility:ident $name:ident $(($($member:ident: $child:ident),* $(,)?))?),* $(,)?) => {
        $(
            $(#[doc = $doc])*
            pub struct $name;

            impl $crate::ffi::BuckminsterRoot for $name {
                const CRATE: &'static str = ::core::env!("CARGO_PKG_NAME");
                const NAME: &'static str = ::core::stringify!($name);
            }

            #[cfg(feature = "ffi-dump")]
            $crate::ffi::inventory::submit! {
                $crate::ffi::meta::MetaRoot {
                    crate_name: ::core::env!("CARGO_PKG_NAME"),
                    name: ::core::stringify!($name),
                    docs: &[$($doc),*],
                    audience: $crate::buckminster_roots!(@audience $visibility),
                    children: &[$($($crate::ffi::meta::MetaRootChild { member: ::core::stringify!($member), root: <$child as $crate::ffi::BuckminsterRoot>::NAME }),*)?],
                }
            }
        )*
    };
    (@audience public) => { ::core::option::Option::Some("game") };
    (@audience internal) => { ::core::option::Option::None };
}

/// A type that crosses the FFI by value as a `Repr` scalar, validated on the way in: its values are exactly those of one generated C# enum. An invalid value is InvalidArgument, never a transmuted enum. Flags bit enums don't implement it; `Flags<E>` does. The type authors its rejection message (`invalid LogLevel discriminant 9`); the export glue only prefixes where the value arrived.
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

/// Field-wise wire serialization, implemented by every #[buckminster_struct] type and the FFI scalars.
///
/// # Safety
///
/// `buckminster_write_wire` must place each field's native-endian bytes at its `#[repr(C)]` offset within `out` (exactly `size_of::<Self>()` bytes, handed over zeroed) and touch nothing else, so padding stays zero. A whole-struct byte copy would smuggle uninitialized padding onto the event wire (UB to read, and non-reproducible for a future recorded trace).
pub unsafe trait BuckminsterWire {
    fn buckminster_write_wire(&self, out: &mut [u8]);
}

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

// One byte, 0 or 1: Rust's bool layout, and the C# mirror's backing byte.
unsafe impl BuckminsterWire for bool {
    #[inline]
    fn buckminster_write_wire(&self, out: &mut [u8]) {
        out[0] = u8::from(*self);
    }
}

/// Validates raw bytes before they are read as Self. The export macro runs it on every pointer-crossing mirror before forming the reference, since a reference to an invalid enum value is UB the moment it exists.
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

unsafe impl BuckminsterValidate for bool {
    unsafe fn buckminster_validate_raw(ptr: *const Self) -> Result<(), String> {
        // Through u8: reading a bool that holds 2 is already UB.
        let raw = unsafe { std::ptr::read(ptr.cast::<u8>()) };
        if raw > 1 {
            return Err(format!("invalid bool byte {raw}"));
        }
        Ok(())
    }
}

// Flags: only the set crosses the FFI, validated like a plain enum, and an undeclared bit is rejected both ways.

/// Bit vocabulary of a `#[buckminster_enum(flags)]` type: each variant is one distinct u32 bit. Generated by the attribute, never hand-implemented.
pub trait BuckminsterFlags: Copy {
    /// The enum's name, for rejection messages.
    const NAME: &'static str;
    /// Every declared bit, OR-ed together.
    const ALL: u32;
    fn bit(self) -> u32;
}

/// A set of `E`'s bits, `#[repr(transparent)]` over u32; its C# mirror is the `[Flags]` enum generated from `E`.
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

    /// Clears `flag`'s bit; a no-op when it is not in the set.
    pub fn remove(&mut self, flag: E) {
        self.0 &= !flag.bit();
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

// A Flags<E> reads as mirror `E` in the dump, whose enum record says it is flags. Unambiguous only because the bit enum cannot cross bare; if that changes, the dump needs a set marker on the field or parameter.
#[cfg(feature = "ffi-dump")]
impl<E: BuckminsterFlags + meta::BuckminsterMirror> meta::BuckminsterMirror for Flags<E> {
    const CRATE: &'static str = <E as meta::BuckminsterMirror>::CRATE;
    const NAME: &'static str = <E as meta::BuckminsterMirror>::NAME;
}

/// Error codes returned by every fallible buckminster_* export. Each failure code attributes the fault: Panic and Poisoned are the engine's own (internal), External is a dependency's, InvalidArgument is the FFI caller's, Validation is the caller's too, and CallbackError carries whatever the callback threw. Attribution says whose bug to report and is never branched on to recover domain behavior; the one branch is bookkeeping, not recovery: a consuming call refuses with InvalidArgument before removing anything, so a binding retires the wrappers a call consumed on any other outcome. Future codes append.
#[buckminster_enum]
#[repr(i32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum FfiCode {
    Ok = 0,
    Panic = 1,
    CallbackError = 2,
    InvalidArgument = 3,
    Poisoned = 4,
    External = 5,
    /// A provider rejected the operation after its handles validated, so any consumed inputs were taken: the caller's bug.
    Validation = 6,
}

/// The FFI-problem channel, surfaced to C# as exceptions because each is a bug somewhere: the caller's (stale handles, wrong-thread calls, protocol violations, unconfigured subsystems: InvalidArgument), a dependency's (a driver, provider or OS breaking its contract during the call: External), or the engine's own, which is a panic rather than a returned code. A dead object is the aftermath of an engine bug (Poisoned). Domain failures, and dependency outcomes a correct program must plan for (no GPU adapter), are not FfiErrors: return them as ordinary data.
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
    static LAST_ERROR: RefCell<Option<String>> = const { RefCell::new(None) };
    // Nonzero while a guard is live, unique per (thread, call); the drain uses it to tell which call emitted a record. Per-thread uniqueness suffices: the drain also compares the thread id, and the C# cache is ThreadStatic. INVARIANT the C# side relies on: the counter never resets for the process lifetime, because a cycle-scoped counter would let a stale cached stack pass as fresh.
    static CALL_TOKEN: Cell<u64> = const { Cell::new(0) };
    static CALL_COUNTER: Cell<u64> = const { Cell::new(0) };
    // How many guards are live. Not derived from the token, which `unattributed` zeroes inside one.
    static CALL_DEPTH: Cell<u32> = const { Cell::new(0) };
}

// Restores rather than clears: guards nest, and clearing would zero the outer call's token for the rest of its drain.
struct CallTokenScope {
    previous: u64,
}

impl CallTokenScope {
    fn enter() -> CallTokenScope {
        let previous = CALL_TOKEN.get();
        let next = CALL_COUNTER.get() + 1;
        CALL_COUNTER.set(next);
        CALL_TOKEN.set(next);
        CALL_DEPTH.set(CALL_DEPTH.get() + 1);
        CallTokenScope { previous }
    }
}

impl Drop for CallTokenScope {
    fn drop(&mut self) {
        CALL_DEPTH.set(CALL_DEPTH.get() - 1);
        CALL_TOKEN.set(self.previous);
    }
}

/// The current FFI-call token for this thread (0 = not inside any export), for record stamping and drain correlation.
pub(crate) fn current_call_token() -> u64 {
    CALL_TOKEN.get()
}

/// Whether this thread is inside an export, and so has a call whose exit-drain is to deliver what it logs here (or, for what a log sink logs, a later call's).
pub(crate) fn inside_call() -> bool {
    CALL_DEPTH.get() > 0
}

/// Runs `f` with this thread's records unattributed to the export it runs inside, so the drain splices no managed stack into them. For records that report something an earlier call caused (a provider's deferred error report, delivered by a later pump): the stack of the call that happens to deliver it would point at the wrong code, and a wrong managed stack is worse than none. The records are still this thread's, delivered by the export it runs inside.
pub fn unattributed<R>(f: impl FnOnce() -> R) -> R {
    let previous = CALL_TOKEN.replace(0);
    let restore = CallTokenRestore { previous };
    let result = f();
    drop(restore);
    result
}

// A panic inside `unattributed` must not leave the thread's token zeroed for the rest of the export.
struct CallTokenRestore {
    previous: u64,
}

impl Drop for CallTokenRestore {
    fn drop(&mut self) {
        CALL_TOKEN.set(self.previous);
    }
}

/// Runs an export body with the standard rails: panic containment, the exit-drain (see logging::drain_at_exit), error-to-code mapping and last-error storage. Success clears the stored error, so a null `buckminster_last_error_message` always means the last call on this thread succeeded.
///
/// LAST_ERROR is stored last, after the drain: the C# sink's nested `buckminster_*` calls would otherwise clear the body's error.
///
/// LAST_ERROR is never borrowed across `body()` or the drain, since a re-entering callback nests `guard` (PLAN.md callback rule 4).
pub fn guard(body: impl FnOnce() -> Result<(), FfiError>) -> i32 {
    // The default panic hook stays installed: a contained panic still prints its backtrace to stderr, deliberately.
    //
    // AssertUnwindSafe is justified because after a caught panic this module observes only LAST_ERROR, written last. Panic tells the caller the body's state is suspect; globals.rs/demesne.rs enforce that by poisoning their scopes before re-reporting, so a panic reaching this catch_unwind comes from outside any such scope.
    // The token scope must outlive the drain, not just the body: the drain compares records against the live token.
    let _call_token = CallTokenScope::enter();
    // Map payloads immediately: panic_message takes the hook's stash, and a drain panic would overwrite it.
    let body_outcome =
        catch_unwind(AssertUnwindSafe(body)).map_err(|payload| panic_message(&payload));
    // Its own catch_unwind: an unwind here would cross the extern "C" boundary and abort.
    let drain_outcome = catch_unwind(AssertUnwindSafe(crate::logging::drain_at_exit))
        .map_err(|payload| panic_message(&payload));
    // The body's outcome wins the return code; a drain failure surfaces only on body success. When both fail, the sink's exception stays stashed for FfiCall (the standard thunk always stashes; a non-stashing registrant would lose it) and a drain panic shows only in the hook's stderr backtrace.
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
            // An FfiError carrying Ok would report success while storing an error message, breaking "null means the last call succeeded".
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

/// The per-call access-check seam for object bindings, called first in every child-object export so a future wrong-thread or conformance failure reports as itself, not as a stale handle. Empty until a policy exists; retrofitting the hook later is the expensive version. Expose any per-demesne state it reads as `pub(crate)`, not `pub`: widening Demesne's public surface would undo the point of housing the check here.
#[expect(unused_variables)]
#[inline]
pub fn object_access_check(demesne: &Demesne, export: &'static str) -> Result<(), FfiError> {
    Ok(())
}

/// What `#[buckminster_object]` implements on each entry type it binds: the entry's handle marker and its registry, the object's `access` accessor with the ctx discarded. Generated wrappers reach a consumed parameter's registry through it, so a `#[buckminster(consumes)]` parameter is written as the entry type the body receives (`Vec<Entry>` for a list) and the wrapper does the removal.
pub trait ObjectEntry: Sized {
    type Marker;
    /// None when the module state holding the registry was never attached to the demesne.
    fn registry(
        demesne: crate::rid::Rid<crate::handle::Demesne>,
        d: &mut Demesne,
    ) -> Option<&mut crate::rid::RidAllocator<Self::Marker, Self>>;
}

/// A call-scope hook, named by `scope = <Type>` on `#[buckminster_object]` or an access-owning placed export: it runs a generated wrapper's body (everything after the access check, consumed-parameter removal included) under the demesne lock, and may turn the body's success into an error, typically a provider's validation report (FfiCode::Validation). It must not fail with InvalidArgument once the body ran: bindings read InvalidArgument from a consuming call as "refused before anything was removed". `call` is the export's name, for messages. A create's entry is inserted only after `run` succeeds, so a failing scope registers nothing.
pub trait CallScope {
    fn run<R>(
        demesne: crate::rid::Rid<crate::handle::Demesne>,
        d: &mut Demesne,
        call: &'static str,
        body: impl FnOnce(&mut Demesne) -> Result<R, FfiError>,
    ) -> Result<R, FfiError>;
}

fn store_error(message: String) {
    LAST_ERROR.with(|slot| {
        *slot.borrow_mut() = Some(message);
    });
}

fn clear_error() {
    LAST_ERROR.with(|slot| {
        *slot.borrow_mut() = None;
    });
}

/// The text of a caught panic payload plus the hook's stashed location and pruned native trace, so the C# exception carries the Rust half. Shared by `guard` and the scoped catches in globals.rs/demesne.rs; each catch site calls it exactly once per panic, which is the stash's take discipline.
pub fn panic_message(payload: &Box<dyn std::any::Any + Send>) -> String {
    let text = if let Some(text) = payload.downcast_ref::<&str>() {
        (*text).to_string()
    } else if let Some(text) = payload.downcast_ref::<String>() {
        text.clone()
    } else {
        "panic payload of unknown type".to_string()
    };
    let Some(capture) = crate::logging::take_panic_capture() else {
        // No capture means the hook never saw this panic (logging was never configured).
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

/// The (ptr, len) span contract for string-taking exports. An empty span may carry a null pointer (C#'s fixed on an empty array pins null), so from_raw_parts(null, 0) is never constructed.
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

/// Null, with `*len` set to 0, if the last `buckminster_*` call on this thread succeeded; else the UTF-8 bytes of its error message, `*len` of them, with no terminator (a message may hold NULs). Valid until the next `buckminster_*` call other than this one on the same thread (reads are non-destructive and repeatable); copy immediately. Unguarded, because guarding it would clear the error it reads.
///
/// # Safety
/// `len` must be non-null and writable.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn buckminster_last_error_message(len: *mut usize) -> *const u8 {
    LAST_ERROR.with(|slot| {
        let (ptr, length) = match slot.borrow().as_ref() {
            // Never null, even for an empty message (a String's pointer is non-null), so a stored "" stays distinct from success; keep it that way.
            Some(message) => (message.as_ptr(), message.len()),
            None => (std::ptr::null(), 0),
        };
        unsafe { len.write(length) };
        ptr
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn stored_error() -> Option<String> {
        LAST_ERROR.with(|slot| slot.borrow().clone())
    }

    #[buckminster_test_support::test]
    fn guard_contains_panic_and_captures_message() {
        // Installed explicitly: the hook is process-global, so otherwise the enrichment below would depend on test order. Installing is Once-idempotent.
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

    #[buckminster_test_support::test]
    fn guard_maps_error_to_its_code() {
        let code = guard(|| Err(FfiError::new(FfiCode::InvalidArgument, "bad input")));
        assert_eq!(code, FfiCode::InvalidArgument as i32);
        assert_eq!(stored_error().as_deref(), Some("bad input"));
    }

    // A deferred report delivered inside a guard must carry no call token, or the drain splices the delivering call's managed stack into it; the token comes back afterwards, panic or not.
    #[buckminster_test_support::test]
    fn unattributed_clears_the_call_token_and_restores_it() {
        guard(|| {
            let token = current_call_token();
            assert_ne!(token, 0, "a guard sets a token");
            unattributed(|| assert_eq!(current_call_token(), 0));
            assert_eq!(current_call_token(), token);
            let unwound = std::panic::catch_unwind(|| unattributed(|| panic!("inside")));
            assert!(unwound.is_err());
            assert_eq!(current_call_token(), token, "restored after a panic too");
            Ok(())
        });
    }

    fn read_last_error() -> Option<Vec<u8>> {
        let mut len = usize::MAX;
        let ptr = unsafe { buckminster_last_error_message(&mut len) };
        if ptr.is_null() {
            assert_eq!(len, 0, "success writes a zero length");
            return None;
        }
        Some(unsafe { std::slice::from_raw_parts(ptr, len) }.to_vec())
    }

    #[buckminster_test_support::test]
    fn last_error_message_reads_by_length() {
        store_error("before\0after".to_string());
        assert_eq!(read_last_error().as_deref(), Some(&b"before\0after"[..]));
        store_error(String::new());
        assert_eq!(
            read_last_error().as_deref(),
            Some(&b""[..]),
            "an empty message is not success"
        );
        clear_error();
        assert_eq!(read_last_error(), None);
    }

    #[buckminster_test_support::test]
    fn guard_success_clears_stored_error() {
        guard(|| Err(FfiError::new(FfiCode::InvalidArgument, "bad input")));
        let code = guard(|| Ok(()));
        assert_eq!(code, FfiCode::Ok as i32);
        assert_eq!(stored_error(), None);
    }

    #[buckminster_enum(flags)]
    #[repr(u32)]
    #[derive(Clone, Copy, PartialEq, Eq, Debug)]
    enum Bits {
        A = 1,
        B = 2,
        D = 8,
    }

    #[buckminster_test_support::test]
    fn from_bits_accepts_exactly_the_declared_bits() {
        assert_eq!(Bits::ALL, 11);
        assert_eq!(Flags::<Bits>::from_bits(0), Some(Flags::empty()));
        assert_eq!(Flags::<Bits>::from_bits(11).map(Flags::bits), Some(11));
        assert_eq!(Flags::<Bits>::from_bits(4), None);
        assert_eq!(Flags::<Bits>::from_bits(12), None);
    }

    #[buckminster_test_support::test]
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

    #[buckminster_test_support::test]
    fn the_enum_rail_round_trips_and_rejects_with_the_offending_bits() {
        let set = Flags::<Bits>::buckminster_from_raw(3).expect("declared bits");
        assert_eq!(set.buckminster_raw(), 3);
        let error = Flags::<Bits>::buckminster_from_raw(0x13).expect_err("0x10 is undeclared");
        assert!(error.contains("Bits"), "{error}");
        assert!(error.contains("0x10"), "{error}");
        assert!(error.contains("0x13"), "{error}");
    }

    #[buckminster_test_support::test]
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

    #[buckminster_test_support::test]
    fn bool_writes_one_wire_byte_and_validates_only_zero_and_one() {
        let mut out = [7u8; 1];
        true.buckminster_write_wire(&mut out);
        assert_eq!(out, [1]);
        false.buckminster_write_wire(&mut out);
        assert_eq!(out, [0]);

        // Raw bytes only: a `bool` holding 2 is UB the moment it exists.
        for byte in [0u8, 1] {
            let result = unsafe { bool::buckminster_validate_raw((&raw const byte).cast()) };
            assert_eq!(result, Ok(()), "byte {byte}");
        }
        let invalid: u8 = 2;
        let error = unsafe { bool::buckminster_validate_raw((&raw const invalid).cast()) }
            .expect_err("2 is not a bool");
        assert!(error.contains("bool"), "{error}");
        assert!(error.contains('2'), "{error}");
    }
}

//! buckminster-core: kernel primitives under a flat C FFI.

// The buckminster_* macros emit paths rooted at ::buckminster_core::ffi so the same expansion works from any exporting crate; this alias makes those paths resolve inside this crate too.
extern crate self as buckminster_core;

pub mod demesne;
pub mod event;
pub mod ffi;
mod globals;
pub mod handle;
pub mod logging;
pub mod rid;

use ffi::{
    FfiCode, FfiError, Flags, buckminster_enum, buckminster_export, buckminster_struct,
    buckminster_trait,
};
use globals::EngineConfig;

// Export conventions (see ARCHITECTURE.md, FFI section): fallible exports return an i32 FfiCode and write results through out-params; out-params are non-null by caller contract. #[buckminster_export] mechanizes all of this; buckminster_last_error_message (ffi.rs) is the one deliberate hand-written exception.

/// Adds two i32s, erroring on overflow -- the permanent walking-skeleton demonstrator of the fallible-export path.
#[buckminster_export(ret_names(sum))]
fn add(a: i32, b: i32) -> Result<i32, FfiError> {
    a.checked_add(b).ok_or_else(|| {
        FfiError::new(
            FfiCode::InvalidArgument,
            format!("buckminster_add overflow: {a} + {b} does not fit in i32"),
        )
    })
}

/// Permanent test-only trait: the callback-machinery demonstrator. Its C# test implementations do arithmetic, throw, and reenter the FFI, pinning the full round trip on every target. Internal: a test demonstrator must not appear in game-facing C# surface.
#[buckminster_trait(internal)]
pub trait CallbackDemo {
    /// Transforms a value however the implementation likes.
    fn invoke(&mut self, value: i32) -> Result<i32, FfiError>;
}

/// Permanent test-only export: proxies one CallbackDemo invocation, taking ownership of the vtable -- the drop at return releases the C#-side registration, so the test also pins the deterministic-lifetime half of the contract.
#[buckminster_export(ret_names(result))]
fn test_callback_demo(callback: &CallbackDemoVtable, value: i32) -> Result<i32, FfiError> {
    let mut proxy = CallbackDemoProxy::from_vtable(*callback);
    proxy.invoke(value)
}

/// Permanent test-only export: proves panic containment against the shipped artifact (feature-gating it would mean tests run against a different .so than the build produced).
#[buckminster_export]
fn test_panic() -> Result<(), FfiError> {
    panic!("deliberate panic for FFI containment testing")
}

/// Permanent test-only export: negates a bool through the generated bool-as-u8 marshaling in the plain (infallible) form -- the emitter's bool paths have no production consumer yet, so this probe keeps them exercised on every target.
#[buckminster_export]
fn test_bool_negate(flag: bool) -> bool {
    !flag
}

/// Permanent test-only export: echoes an EngineConfig, exercising the generated struct-by-ref parameter and struct-by-value return paths that have no production consumer yet.
#[buckminster_export]
fn test_config_echo(config: &EngineConfig) -> EngineConfig {
    *config
}

/// Permanent test-only bit vocabulary: with `TestInner.bits` and `buckminster_test_flags_echo` it keeps the flags shape exercised on every target -- the `[Flags]` C# mirror, the mask arm of the generated validator, and by-value set validation on the way into Rust.
#[buckminster_enum(flags)]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum TestBits {
    A = 1,
    B = 2,
}

/// Permanent test-only mirror: an enum-bearing and flags-bearing struct meant to be nested inside an event payload -- the shape no production type has yet. With EventTestNested it exercises the emitter's mirror-field arms, the flattened C# validator with two-level paths (its switch arm and its mask arm side by side), the nested layout test, and nested validation on the way into Rust, on every target.
#[buckminster_struct]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct TestInner {
    pub level: crate::logging::LogLevel,
    pub value: u32,
    pub bits: Flags<TestBits>,
}

/// Permanent test-only event payload nesting TestInner; the u8 forces interior padding before the nested struct.
#[buckminster_struct(event)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventTestNested {
    pub tag: u8,
    pub inner: TestInner,
}

/// Permanent test-only export: echoes the nested enum-bearing payload, exercising field-path validation on the way in (an undeclared discriminant two levels down is InvalidArgument naming `payload: inner: level`).
#[buckminster_export]
fn test_nested_echo(payload: &EventTestNested) -> EventTestNested {
    *payload
}

/// Permanent test-only export: echoes a flag set's bits, exercising the by-value flag-set parameter glue (an undeclared bit is InvalidArgument naming the vocabulary and the offending bits). The bits come back as a plain integer: the set type is not in the return vocabulary.
#[buckminster_export]
fn test_flags_echo(bits: Flags<TestBits>) -> u32 {
    bits.bits()
}

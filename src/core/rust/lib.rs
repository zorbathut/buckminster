//! buckminster-core: kernel primitives under a flat C FFI.

// The macros emit ::buckminster_core::ffi paths so they work from any crate; this alias makes them resolve here too.
extern crate self as buckminster_core;

mod console;
pub mod demesne;
pub mod event;
pub mod ffi;
pub mod frames;
mod globals;
pub mod handle;
pub mod lifecycle;
pub mod lock;
pub mod logging;
mod probe;
pub mod registry;
pub mod rid;
mod symbolizer;
pub mod thread;

use ffi::{
    FfiCode, FfiError, Flags, buckminster_enum, buckminster_export, buckminster_struct,
    buckminster_trait,
};
use globals::EngineConfig;

// Export conventions (ARCHITECTURE.md, FFI section): fallible exports return an i32 FfiCode and write results through out-params (non-null by caller contract). #[buckminster_export] mechanizes this; buckminster_last_error_message (ffi.rs) is the one hand-written exception.

/// Adds two i32s, erroring on overflow; the permanent demonstrator of the fallible-export path.
#[buckminster_export(ret_names(sum))]
fn add(a: i32, b: i32) -> Result<i32, FfiError> {
    a.checked_add(b).ok_or_else(|| {
        FfiError::new(
            FfiCode::InvalidArgument,
            format!("buckminster_add overflow: {a} + {b} does not fit in i32"),
        )
    })
}

/// Permanent test-only trait demonstrating the callback machinery round trip on every target. Internal so it stays out of game-facing C# surface.
#[buckminster_trait(internal)]
pub trait CallbackDemo {
    /// Transforms a value however the implementation likes.
    fn invoke(&mut self, value: i32) -> Result<i32, FfiError>;
}

/// Permanent test-only export: proxies one CallbackDemo invocation, taking ownership of the vtable, so the drop at return also exercises the C#-side release.
#[buckminster_export(ret_names(result))]
fn test_callback_demo(callback: &CallbackDemoVtable, value: i32) -> Result<i32, FfiError> {
    let mut proxy = CallbackDemoProxy::from_vtable(*callback);
    proxy.invoke(value)
}

/// Permanent test-only export: takes a parameter named `value`, the name the macro gives an unnamed single return, so every C# build compiles the parameter beside the out-param derived from that return.
#[buckminster_export]
fn test_value_increment(value: i32) -> i32 {
    value.wrapping_add(1)
}

/// Permanent test-only export: proves panic containment. Not feature-gated, so tests run against the shipped artifact.
#[buckminster_export]
fn test_panic() -> Result<(), FfiError> {
    panic!("deliberate panic for FFI containment testing")
}

/// Permanent test-only export: fails with InvalidArgument and exactly the given message, so tests can see an error message cross the boundary byte for byte.
#[buckminster_export]
fn test_fail_with(message: &str) -> Result<(), FfiError> {
    Err(FfiError::new(FfiCode::InvalidArgument, message))
}

/// Permanent test-only export: whether this build's Rust can start threads. Every native build can; a wasm build only when its std was built with atomics (the threaded web variant), since the prebuilt emscripten std panics on spawn. The test runners gate their thread tests on it.
#[buckminster_export]
fn test_threads_available() -> bool {
    // The Rust tests' thread gates spell the same cfg.
    cfg!(any(
        not(target_os = "emscripten"),
        target_feature = "atomics"
    ))
}

/// Permanent test-only export: negates a bool, exercising the infallible bool-as-u8 marshaling that has no production consumer yet.
#[buckminster_export]
fn test_bool_negate(flag: bool) -> bool {
    !flag
}

/// Permanent test-only export: echoes an EngineConfig, exercising the generated struct-by-ref parameter and struct-by-value return paths that have no production consumer yet.
#[buckminster_export]
fn test_config_echo(config: &EngineConfig) -> EngineConfig {
    *config
}

/// Permanent test-only bit vocabulary exercising the flags shape: the `[Flags]` C# mirror, the validator's mask arm, and by-value set validation into Rust.
#[buckminster_enum(flags)]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum TestBits {
    A = 1,
    B = 2,
}

/// Permanent test-only mirror: an enum-, flags-, bool- and handle-bearing struct nested inside an event payload, a shape no production type has yet. Exercises mirror fields, two-level validator paths, the nested layout test, and nested validation into Rust.
#[buckminster_struct]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct TestInner {
    pub level: crate::logging::LogLevel,
    pub value: u32,
    pub bits: Flags<TestBits>,
    pub flag: bool,
    pub demesne: crate::rid::Rid<crate::handle::Demesne>,
}

/// Permanent test-only event payload nesting TestInner; the u8 forces interior padding before the nested struct.
#[buckminster_struct(event)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventTestNested {
    pub tag: u8,
    pub inner: TestInner,
}

/// Permanent test-only event payload with a tail, for the dispatcher's tail tests.
#[buckminster_struct(event, tail)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventTestTail {
    pub tag: u32,
}

/// Permanent test-only export: echoes the nested payload, exercising field-path validation on the way in.
#[buckminster_export]
fn test_nested_echo(payload: &EventTestNested) -> EventTestNested {
    *payload
}

/// Permanent test-only export: echoes a log level, exercising the enum-by-value return path on every target.
#[buckminster_export]
fn test_level_echo(level: crate::logging::LogLevel) -> crate::logging::LogLevel {
    level
}

/// Permanent test-only export: echoes a flag set, exercising by-value flag-set parameters and returns.
#[buckminster_export]
fn test_flags_echo(bits: Flags<TestBits>) -> Flags<TestBits> {
    bits
}

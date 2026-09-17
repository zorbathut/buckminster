//! The input module's Rust half: the raw-key vocabulary (keycode) and the input event payloads any platform host produces. Future input families (the unified pointer events, text/IME, gamepad) land in this crate too.

pub mod keycode;

use buckminster_core::ffi::buckminster_struct;

/// A physical key went down or up in the focused window.
#[buckminster_struct(event)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventKey {
    pub window: u64,
    /// The physical key. Validated on decode: the generated C# validator rejects a record whose discriminant the Rust `KeyCode` list does not declare, so a producer's bad value is loud at the dispatcher, never a garbage enum in a handler.
    pub keycode: keycode::KeyCode,
    /// 1 = the key went down, 0 = it came up.
    pub pressed: u8,
    /// 1 = an OS auto-repeat while the key is held -- a flag on the same event, not a separate kind; 0 = a fresh transition.
    pub repeat: u8,
    /// MODIFIER_* bits.
    pub modifiers: u32,
}

pub const MODIFIER_SHIFT: u32 = 1;
pub const MODIFIER_CONTROL: u32 = 2;
pub const MODIFIER_ALT: u32 = 4;
pub const MODIFIER_META: u32 = 8;

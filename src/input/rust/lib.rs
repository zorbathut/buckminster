//! The input module's Rust half: the raw-key vocabulary (keycode) and the input event payloads any platform host produces. Future input families (the unified pointer events, text/IME, gamepad) land in this crate too.

pub mod keycode;

use buckminster_core::ffi::buckminster_struct;

/// A physical key went down or up in the focused window.
#[buckminster_struct(event)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventKey {
    pub window: u64,
    /// A `keycode::KeyCode` discriminant. Deliberately not the enum type itself: mirrored-enum fields are outside the emitter's field vocabulary, and crossing as the raw repr means an out-of-range value is the consumer's explicit decode decision rather than a transmuted invalid enum.
    pub keycode: u32,
    /// KEY_FLAG_* bits.
    pub flags: u32,
    /// MODIFIER_* bits.
    pub modifiers: u32,
}

pub const KEY_FLAG_PRESSED: u32 = 1;
pub const KEY_FLAG_REPEAT: u32 = 2;

pub const MODIFIER_SHIFT: u32 = 1;
pub const MODIFIER_CONTROL: u32 = 2;
pub const MODIFIER_ALT: u32 = 4;
pub const MODIFIER_META: u32 = 8;

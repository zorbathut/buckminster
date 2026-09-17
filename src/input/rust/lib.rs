//! The input module's Rust half: the raw-key vocabulary (keycode) and the input event payloads any platform host produces. Future input families (the unified pointer events, text/IME, gamepad) land in this crate too.

pub mod keycode;

use buckminster_core::ffi::{Flags, buckminster_enum, buckminster_struct};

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
    /// The modifier keys held when the event fired. Validated on decode like the keycode: a bit `KeyModifiers` does not declare is loud at the dispatcher.
    pub modifiers: Flags<KeyModifiers>,
}

/// The modifier keys, one bit each; a key event carries the set of those held. Left and right keys are not distinguished here (the `KeyCode` of the modifier's own key event is).
#[buckminster_enum(public, flags)]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum KeyModifiers {
    Shift = 1,
    Control = 2,
    Alt = 4,
    /// The OS key: Windows, Command, Super (winit's name for it).
    Meta = 8,
}

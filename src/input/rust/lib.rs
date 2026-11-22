//! The input module's Rust half: the raw-key vocabulary and the input event payloads platform hosts produce. Future input families (pointer, text/IME, gamepad) land here too.

pub mod keycode;

use buckminster_core::ffi::{Flags, buckminster_enum, buckminster_struct};

/// A physical key went down or up in the focused window.
#[buckminster_struct(event)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventKey {
    pub window: u64,
    /// The physical key. Validated on decode: a discriminant the Rust `KeyCode` list does not declare is rejected by the generated C# validator, loudly at the dispatcher, never a garbage enum in a handler.
    pub keycode: keycode::KeyCode,
    /// True when the key went down, false when it came up.
    pub pressed: bool,
    /// True for an OS auto-repeat while the key is held (a flag, not a separate event kind), false for a fresh transition.
    pub repeat: bool,
    /// The modifier keys held when the event fired. Validated on decode like `keycode`: a bit `KeyModifiers` does not declare is loud at the dispatcher.
    pub modifiers: Flags<KeyModifiers>,
}

/// The modifier keys, one bit each. Left and right are not distinguished here; the modifier's own key event's `KeyCode` does that.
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

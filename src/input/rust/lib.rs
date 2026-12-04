//! The input module's Rust half: the raw-key vocabulary (`KeyCode`, `KeyModifiers`). Payloads of input that addresses no window (gamepad) belong here too. Window-addressed payloads such as `EventKey` live in windowing, which resolves their target window; they carry this crate's vocabulary.

pub mod keycode;
pub mod modifiers;

use buckminster_core::ffi::buckminster_enum;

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

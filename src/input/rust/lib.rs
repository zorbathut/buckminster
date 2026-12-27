//! The input module's Rust half: the raw-key vocabulary (`KeyCode`, `KeyModifiers`), the mouse's (`MouseButton`), touch's (`TouchPhase`), the gamepad's (`gamepad`: `GamepadButton`, `GamepadAxis`), text input's (`TextInsertKind`, `TextDeleteDirection`), and the semantics a UI exchanges with its platform (`semantics`). Payloads live with the module that resolves them: window-addressed ones such as `EventKey` in windowing, which resolves their target window, and the gamepad's in the gamepad package; they carry this crate's vocabulary.

pub mod gamepad;
pub mod keycode;
pub mod modifiers;
pub mod semantics;

use buckminster_core::ffi::buckminster_enum;

/// The modifier keys, one bit each. Left and right are not distinguished here; the modifier's own key event's `KeyCode` does that.
#[buckminster_enum(audience = "game", flags)]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum KeyModifiers {
    Shift = 1,
    Control = 2,
    Alt = 4,
    /// The OS key: Windows, Command, Super (winit's name for it).
    Meta = 8,
}

/// A mouse button. The names are the buttons as the OS reports them, after any swap it makes for a left-handed user. A button past these five is `Unidentified`, as a key `KeyCode` doesn't name is.
#[buckminster_enum(audience = "game")]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum MouseButton {
    Unidentified = 0,
    Left = 1,
    Right = 2,
    Middle = 3,
    /// The thumb button that navigates back (X11 button 8, DOM button 3).
    Back = 4,
    /// The thumb button that navigates forward (X11 button 9, DOM button 4).
    Forward = 5,
}

/// What a touch contact did.
#[buckminster_enum(audience = "game")]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum TouchPhase {
    /// A finger touched the window: a new contact.
    Down = 1,
    Move = 2,
    /// The finger lifted, or the system took the contact away.
    Up = 3,
}

/// Where inserted text came from.
#[buckminster_enum(audience = "game")]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum TextInsertKind {
    /// Typed: a key that produces text, with no composition.
    Typed = 0,
    /// The commit that ends an IME composition.
    Composed = 1,
    /// A paste.
    Pasted = 2,
}

/// Which way a deletion goes from the caret, for keyboards that delete without sending keys (Android's).
#[buckminster_enum(audience = "game")]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum TextDeleteDirection {
    Backward = 0,
    Forward = 1,
}

//! The windowing module's Rust half: the window-addressed event vocabulary platform hosts produce (the desktop host's winit layer today). Each struct's generated C# mirror, layout test and type id derive from the definitions here. Future windowing wire vocabulary (fullscreen, DPI/scale, monitors) lands here too.

pub mod handle;
pub mod held;

use buckminster_core::ffi::{Flags, buckminster_struct};
use buckminster_core::rid::Rid;
use buckminster_input::KeyModifiers;
use buckminster_input::keycode::KeyCode;

/// A window's client area was resized.
#[buckminster_struct(event)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventWindowResized {
    pub window: Rid<handle::Window>,
    pub width: u32,
    pub height: u32,
}

/// The user asked the window to close. Advisory only: the consumer decides whether to destroy.
#[buckminster_struct(event)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventWindowCloseRequested {
    pub window: Rid<handle::Window>,
}

/// Keyboard focus entered or left a window.
#[buckminster_struct(event)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventWindowFocusChanged {
    pub window: Rid<handle::Window>,
    /// True when the window gained focus, false when it lost it.
    pub focused: bool,
}

/// A physical key went down or up in the focused window.
#[buckminster_struct(event)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventKey {
    pub window: Rid<handle::Window>,
    /// The physical key. Validated on decode: a discriminant the Rust `KeyCode` list does not declare is rejected by the generated C# validator, loudly at the dispatcher, never a garbage enum in a handler.
    pub keycode: KeyCode,
    /// True when the key went down, false when it came up.
    pub pressed: bool,
    /// True for an OS auto-repeat while the key is held (a flag, not a separate event kind), false for a fresh transition.
    pub repeat: bool,
    /// The modifier keys held once this event has applied: a Shift press carries `Shift`, and its release drops it unless the other Shift is still down. Validated on decode like `keycode`: a bit `KeyModifiers` does not declare is loud at the dispatcher.
    pub modifiers: Flags<KeyModifiers>,
}

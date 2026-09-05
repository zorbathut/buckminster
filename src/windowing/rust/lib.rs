//! The windowing module's Rust half: the window-addressed event vocabulary any platform host produces (the desktop host's winit layer today; future hosts translate their own native events into these). The cross-language single source: each struct's generated C# mirror, layout test, and type id all derive from the definitions here. Future windowing wire vocabulary (fullscreen, DPI/scale, monitors) lands in this crate too.

use buckminster_core::ffi::buckminster_struct;

/// A window's client area was resized.
#[buckminster_struct(event)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventWindowResized {
    pub window: u64,
    pub width: u32,
    pub height: u32,
}

/// The user asked the window to close. Advisory only: the consumer decides whether to destroy.
#[buckminster_struct(event)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventWindowCloseRequested {
    pub window: u64,
}

/// Keyboard focus entered (focused = 1) or left (focused = 0) a window.
#[buckminster_struct(event)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventWindowFocusChanged {
    pub window: u64,
    pub focused: u32,
}

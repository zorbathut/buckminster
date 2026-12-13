//! The gamepad package's Rust half: the pad records every host produces (`EventGamepad*`, carrying input's `GamepadButton` and `GamepadAxis`), and the shared machinery that produces them, [`tracker::GamepadTracker`], which both hosts feed so their pads behave alike (ARCHITECTURE "Gamepads"). Pads address no window, so their records are this package's, routed by its own C# module rather than windowing's.
//!
//! A pad on the wire is a connection: `pad` numbers it, never reused within a host's run, so a pad that comes back is a new number. A host reports pads only while the gamepad module has started it (`IPlatformGamepads`).

#[cfg(not(target_os = "emscripten"))]
pub mod desktop;
pub mod tracker;
pub mod web;

use buckminster_core::ffi::buckminster_struct;
use buckminster_input::gamepad::{GamepadAxis, GamepadButton};

/// A pad connected. The record's tail is its name, UTF-8. Its buttons and axes read released and centred until their own records say otherwise.
#[buckminster_struct(event, tail)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventGamepadConnected {
    /// The connection's number, which every later record about it carries.
    pub pad: u64,
    /// The USB vendor id, or 0 when the platform doesn't say (no vendor is 0).
    pub vendor: u16,
    /// The USB product id, or 0 when the platform doesn't say.
    pub product: u16,
    /// Whether the platform maps the pad onto the standard layout. An unmapped pad reports no buttons or axes.
    pub mapped: bool,
}

/// A pad disconnected, after records releasing whatever it held (cancelled) and centring its deflected axes. Its number is never used again.
#[buckminster_struct(event)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventGamepadDisconnected {
    pub pad: u64,
}

/// A pad's button went down or up. Every press gets exactly one release: a disconnect or the app losing focus releases what's held, marked `cancelled`.
#[buckminster_struct(event)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventGamepadButton {
    pub pad: u64,
    /// Validated on decode like `EventKey`'s keycode.
    pub button: GamepadButton,
    /// True when the button went down, false when it came up.
    pub pressed: bool,
    /// True for a release the user didn't make (a disconnect, a focus loss). Input that acts on a release should treat it as a cancel.
    pub cancelled: bool,
}

/// A pad's axis moved: its latest value, at most once per pump. Sticks run from -1 to 1, positive right and down; triggers from 0 to 1.
#[buckminster_struct(event)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventGamepadAxis {
    pub pad: u64,
    /// Validated on decode like `EventKey`'s keycode.
    pub axis: GamepadAxis,
    pub value: f32,
}

//! The windowing module's Rust half: the window-addressed event vocabulary platform hosts produce, and the shared machinery they produce some of it through (`held`, `keys`, `metrics`, `mouse`, `touch`, `input` over the ones a focus change touches, and `phone`, a phone's app over all of them), so the hosts agree by construction. Each struct's generated C# mirror, layout test and type id derive from the definitions here. Future windowing wire vocabulary (fullscreen, monitors) lands here too.

pub mod handle;
pub mod held;
pub mod input;
pub mod keys;
pub mod metrics;
pub mod mouse;
pub mod phone;
pub mod text;
pub mod touch;

use buckminster_core::ffi::{Flags, buckminster_enum, buckminster_struct};
use buckminster_core::rid::Rid;
use buckminster_input::keycode::KeyCode;
use buckminster_input::semantics::SemanticAction;
use buckminster_input::{
    KeyModifiers, MouseButton, TextDeleteDirection, TextInsertKind, TouchPhase,
};

/// A window's client area was resized.
#[buckminster_struct(event)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventWindowResized {
    pub window: Rid<handle::Window>,
    pub width: u32,
    pub height: u32,
}

/// A window's display scale changed: how many physical pixels make one logical pixel where it is shown, from the OS's display scaling and, on the web, the page's zoom. Always finite and positive. Reported on its own, never folded into a resize: on desktop the resize the change causes follows it at once, and on the web the two can arrive a frame apart.
#[buckminster_struct(event)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventWindowScaleChanged {
    pub window: Rid<handle::Window>,
    pub scale: f32,
}

/// A window's safe area changed: how far in from each edge, in physical pixels, the system's own things may cover it (a notch or camera, rounded corners, a home indicator, system bars). A window starts with the one its creation gave, and on desktop has none. A turn of the screen changes it along with the size; the safe area is reported first.
#[buckminster_struct(event)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventWindowSafeAreaChanged {
    pub window: Rid<handle::Window>,
    pub left: u32,
    pub top: u32,
    pub right: u32,
    pub bottom: u32,
}

/// The unit a window's requested size is in. Either way the window then reports its size in physical pixels.
#[buckminster_enum(audience = "game")]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum WindowSizeUnit {
    /// Logical pixels: the size times the display scale, so the window looks the same size on any monitor.
    Logical = 0,
    /// Physical (device) pixels, kept through the first display scale the platform reports (a Wayland window learns it once shown). Later scale changes, a move to another monitor, keep its logical size, as for `Logical`.
    Physical = 1,
}

/// The user asked the window to close. Advisory: the consumer decides whether to destroy.
#[buckminster_struct(event)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventWindowCloseRequested {
    pub window: Rid<handle::Window>,
}

/// The user asked to go back: the system's Back on a phone, a button or a gesture, which no other host has. The engine offers it to the window's UI, then the game, and when neither takes it, puts the app in the background where the platform can, or else turns it into a close request.
#[buckminster_struct(event)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventWindowBackRequested {
    pub window: Rid<handle::Window>,
}

/// The native window died outside the engine (on X11, another client's XDestroyWindow). The engine's own destroys never report one: a host untracks a window before it drops the native one. The engine closes the window in reply, a close its handlers can't decline (`Window.CloseRequested`).
#[buckminster_struct(event)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventWindowLost {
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

/// A physical key went down or up in the focused window. Every press gets exactly one release, in the window it went down in: a window losing focus releases what's still held, marked `cancelled`, in press order and with no modifiers, before its focus change; a release the platform lost goes out, cancelled, before the key's next press; when a key event without Meta follows one with it (Meta's own release, usually), every non-modifier key still held goes out cancelled ahead of it, since macOS browsers lose the release of a key let go while Command is down; on every platform alike, a key still held across a Command tap comes up then, and its later repeats and release are dropped; a key already down when focus came is never reported, nor are its repeats and release.
#[buckminster_struct(event)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventKey {
    pub window: Rid<handle::Window>,
    /// The physical key. Validated on decode: a discriminant the Rust `KeyCode` list does not declare is rejected by the generated C# validator, loudly at the dispatcher, never a garbage enum in a handler.
    pub keycode: KeyCode,
    /// The character the key types under the active layout with no modifiers held, as a Unicode scalar value, or 0 for a key that types none (Enter, an arrow, a modifier). Shortcuts match on it, so Ctrl+Z follows the Z wherever the layout puts it; game bindings stay on `keycode`. The web undoes only Shift and Caps Lock, so there a shifted symbol reads as itself and a character AltGr or Option made reads as 0.
    pub character: u32,
    /// True when the key went down, false when it came up.
    pub pressed: bool,
    /// True for an OS auto-repeat while the key is held (a flag, not a separate event kind), false for a fresh transition.
    pub repeat: bool,
    /// True for a release made for the platform, which didn't report one as it happened: the window lost focus with the key down, or the key's release may have been lost (see the event's summary). A release the platform reports later pairs with nothing. Input that acts on a release (a button's click) should treat it as a cancel.
    pub cancelled: bool,
    /// The modifier keys held once this event has applied: a Shift press carries `Shift`, and its release drops it unless the other Shift is still down. Validated on decode like `keycode`: a bit `KeyModifiers` does not declare is loud at the dispatcher.
    pub modifiers: Flags<KeyModifiers>,
}

/// The mouse moved over a window, or anywhere while a button pressed in it is still held. Positions are in device pixels from the client area's top-left corner, the unit `EventWindowResized` uses, so `[0, width) x [0, height)` is inside; one outside that is reported only while a button is held.
#[buckminster_struct(event)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventMouseMoved {
    pub window: Rid<handle::Window>,
    pub x: f32,
    pub y: f32,
    /// The modifier keys held, as the platform reports them. Validated on decode like `EventKey`'s.
    pub modifiers: Flags<KeyModifiers>,
}

/// A mouse button went down or up. Every press gets exactly one release, in the window it went down in: a window losing focus, or the browser cancelling the pointer, releases what's still held, marked `cancelled` and with no modifiers.
#[buckminster_struct(event)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventMouseButton {
    pub window: Rid<handle::Window>,
    /// Validated on decode like `EventKey`'s keycode.
    pub button: MouseButton,
    /// True when the button went down, false when it came up.
    pub pressed: bool,
    /// True for a release the user didn't make (focus loss, a cancelled pointer). Input that acts on a release (a button's click) should treat it as a cancel.
    pub cancelled: bool,
    /// Where the mouse was, as `EventMouseMoved` reports it.
    pub x: f32,
    pub y: f32,
    pub modifiers: Flags<KeyModifiers>,
}

/// The mouse wheel turned, in notches (a fraction for a smooth-scrolling device). A positive `delta_y` is the wheel rolled away from the user, and a positive `delta_x` a tilt to the right.
#[buckminster_struct(event)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventMouseWheel {
    pub window: Rid<handle::Window>,
    pub delta_x: f32,
    pub delta_y: f32,
    /// Where the mouse was, as `EventMouseMoved` reports it.
    pub x: f32,
    pub y: f32,
    pub modifiers: Flags<KeyModifiers>,
}

/// The mouse entered or left a window. While a button pressed in the window is held, the mouse counts as inside it wherever it is, so a drag out of the window reports leaving after the last release.
#[buckminster_struct(event)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventMouseInsideChanged {
    pub window: Rid<handle::Window>,
    /// True when the mouse entered, false when it left.
    pub inside: bool,
}

/// A finger touched a window, moved on it or lifted. Each touch is a contact of its own, numbered once by the host and never again in the run, whatever number the platform gives it; it goes down once and comes up once, in the window it went down in, and is reported wherever it moves meanwhile. A window losing focus and the app being suspended cancel the contacts still down. No mouse event is ever made from a touch.
#[buckminster_struct(event)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventTouch {
    pub window: Rid<handle::Window>,
    pub contact: u32,
    /// Validated on decode like `EventKey`'s keycode.
    pub phase: TouchPhase,
    /// True for an Up the user didn't make: the system took the contact for a gesture of its own, or the window lost focus. Input that acts on a lift should treat it as a cancel.
    pub cancelled: bool,
    /// Where the contact is, in the unit of `EventMouseMoved`'s; for a cancelled one, where it was last.
    pub x: f32,
    pub y: f32,
}

/// Text to insert at the caret of whatever is editing in the window: typed, committed by the IME, or pasted. The text is the record's tail, UTF-8 with no control characters.
#[buckminster_struct(event, tail)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventTextInsert {
    pub window: Rid<handle::Window>,
    /// The text-input session (`TextInputState.session`) current when the text was queued. A `Composed` insert from a session that has since changed ends a composition the field already committed or dropped, and is dropped.
    pub session: u64,
    pub kind: TextInsertKind,
}

/// The IME's composition changed: the record's tail (UTF-8) replaces the whole composition, and an empty one clears it. A composed `EventTextInsert` ends the composition, with a clear before it when one showed.
#[buckminster_struct(event, tail)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventTextPreedit {
    pub window: Rid<handle::Window>,
    /// As `EventTextInsert`'s: composition from a session that has since changed is dropped.
    pub session: u64,
    /// Whether the IME shows a caret in the composition, from `cursor_start` to `cursor_end` (UTF-8 byte offsets into the tail; equal for a caret, apart for a highlighted clause).
    pub has_cursor: bool,
    pub cursor_start: u32,
    pub cursor_end: u32,
}

/// Delete one character from the caret of whatever is editing in the window, from a keyboard that deletes without sending a key.
#[buckminster_struct(event)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventTextDelete {
    pub window: Rid<handle::Window>,
    pub direction: TextDeleteDirection,
}

/// Assistive tech started or stopped reading the window; started again while active, it wants the whole tree again. While active, the window's semantics writer pushes updates (`SemanticUpdate`), the first after activation the whole tree; while inactive, it pushes nothing.
#[buckminster_struct(event)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventSemanticsActive {
    pub window: Rid<handle::Window>,
    pub active: bool,
}

/// Assistive tech asked a node of the window's semantics tree to do something. A SetValue's text is the record's tail (UTF-8), empty otherwise.
#[buckminster_struct(event, tail)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventSemanticAction {
    pub window: Rid<handle::Window>,
    /// The node's id in the last update pushed; it may have left the tree since, as the request was in flight.
    pub node: u64,
    pub action: SemanticAction,
    /// A range's new value, for SetValue on a range.
    pub number: f64,
}

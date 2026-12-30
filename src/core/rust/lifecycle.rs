//! The app's lifecycle as a host reports it: one record on the event wire, in order with the input and window events around it.

use crate::ffi::{buckminster_enum, buckminster_struct};

/// What the system did to the app as a whole. Suspended is neither visible nor running: a phone's app in the background, a hidden browser tab. An app that is visible but inactive only loses its windows' focus, and a desktop app is never suspended, minimized included.
#[buckminster_enum(audience = "game")]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum LifecycleEvent {
    /// The app is about to stop running, and this is the last the system promises to let it do: it may be ended while suspended with no further word. A game saves here, before its handler returns, and quickly, since the system allows only a few seconds. On the web a save made as the page closes can still be lost, so a game there also saves as it goes (Storage).
    Suspended = 1,
    /// The app runs again after a Suspended.
    Resumed = 2,
}

/// The app was suspended or resumed: engine-wide, so it names no window. A host pushes each only when the state changes, a Suspended first.
///
/// To suspend, a host releases what is held as cancelled, takes focus from its windows, pushes Suspended last, and runs one frame to deliver it all (`frames::run`, or `MainLoop.Iterate` for a host that owns its loop), outside its platform's frames, which may already have stopped. That frame runs no tick and no render, and when it returns the game's handlers have finished, so a platform whose callback must be held until then can return from it. After that the host needn't run frames until it pushes Resumed; one it does run only pumps events.
#[buckminster_struct(event)]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EventLifecycle {
    pub event: LifecycleEvent,
}

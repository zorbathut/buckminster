//! What Android's UI thread tells the engine's of an activity (lib.rs has what each means).

use std::sync::mpsc::Sender;

use buckminster_core::ffi::Flags;
use buckminster_input::{KeyModifiers, TouchPhase};
use buckminster_windowing::phone::{KeyReport, Layout, Touch};

use crate::inputs::Key;

pub enum Report {
    Attached,
    /// The launch's number (Run::launched).
    Launched(u64),
    Shown,
    /// Answered, by dropping the sender, once the game heard of it.
    Hidden(Sender<()>),
    WindowGiven,
    /// Answered, by dropping the sender, once nothing draws in the window.
    WindowTaken(Sender<()>),
    LaidOut(Layout),
    Focused(bool),
    Touched {
        phase: TouchPhase,
        cancelled: bool,
        touch: Touch<i32>,
    },
    Key(KeyReport<Key>),
    /// `buttons` is Android's set of those down.
    Moused {
        over: bool,
        x: f32,
        y: f32,
        buttons: i32,
        modifiers: Flags<KeyModifiers>,
    },
    Wheeled {
        delta_x: f32,
        delta_y: f32,
        modifiers: Flags<KeyModifiers>,
    },
    BackRequested,
    Detached {
        for_good: bool,
    },
}

//! What is held in a host's windows and which of them has focus, together, because losing focus ends what is held, and so does the app's suspension: the one place those sequences are written, so the hosts agree by construction (ARCHITECTURE "Hosts behave alike"). A host feeds its raw reports to the trackers in here, and its focus changes to the whole. While the app is suspended it feeds focus changes only: input reported then would be held into the resume.

use buckminster_core::event::EventQueue;
use buckminster_core::lifecycle::{EventLifecycle, LifecycleEvent};
use buckminster_core::rid::Rid;
use buckminster_input::modifiers::ModifierKeysHeld;

use crate::EventWindowFocusChanged;
use crate::handle::Window;
use crate::held::DroppedKeys;
use crate::keys::KeyTracker;
use crate::mouse::MouseTracker;
use crate::touch::TouchTracker;

/// One host's input state across its windows. `K` is the platform's own key identity, `B` its mouse buttons' and `C` its touch contacts'.
pub struct WindowInput<K, B, C> {
    /// Cleared on every focus change, gain included: releases made while unfocused never arrive.
    pub modifier_keys_held: ModifierKeysHeld<K>,
    pub keys: KeyTracker<K>,
    pub mouse: MouseTracker<B>,
    pub touch: TouchTracker<C>,
    /// Keys pressed into a composition, which are the IME's.
    pub ime_keys: DroppedKeys<K>,
    // The windows the platform last said have focus: more than one only between one's loss and another's gain.
    focused: Vec<Rid<Window>>,
    suspended: bool,
}

impl<K, B, C> Default for WindowInput<K, B, C> {
    fn default() -> WindowInput<K, B, C> {
        WindowInput {
            modifier_keys_held: ModifierKeysHeld::default(),
            keys: KeyTracker::default(),
            mouse: MouseTracker::default(),
            touch: TouchTracker::default(),
            ime_keys: DroppedKeys::default(),
            focused: Vec::new(),
            suspended: false,
        }
    }
}

impl<K: PartialEq, B: PartialEq, C: PartialEq> WindowInput<K, B, C> {
    /// `window` gained or lost focus. A loss first cancels every touch in it and releases every mouse button and key still down in it, cancelled and with no modifiers, as X11 reports focus-out releases: the platform's own go wherever focus went, or, under the web's pointer capture, arrive late and pair with nothing. While the app is suspended its windows have no focus whatever the platform says, which is kept for the resume.
    pub fn focus_changed(&mut self, events: &mut EventQueue, window: Rid<Window>, focused: bool) {
        self.unfocus(window);
        if focused {
            self.focused.push(window);
        }
        if !self.suspended {
            self.report_focus(events, window, focused);
        }
    }

    fn report_focus(&mut self, events: &mut EventQueue, window: Rid<Window>, focused: bool) {
        if !focused {
            self.release_all(events, window);
        }
        self.modifier_keys_held.clear();
        events.push(&EventWindowFocusChanged { window, focused });
    }

    fn release_all(&mut self, events: &mut EventQueue, window: Rid<Window>) {
        self.mouse.release_all(events, window);
        self.touch.cancel_all(events, window);
        self.keys.release_all(events, window);
        self.ime_keys.forget_window(window);
    }

    /// The app is being suspended (`EventLifecycle`): takes focus from the windows that have it, releases what any other still holds, has `release_others` end what this doesn't track (the pads), and reports the suspension, last of all. The host then runs one frame to deliver it. Nothing when it is suspended already.
    pub fn suspend(
        &mut self,
        events: &mut EventQueue,
        release_others: impl FnOnce(&mut EventQueue),
    ) {
        if self.suspended {
            return;
        }
        self.suspended = true;
        for window in self.focused.clone() {
            self.report_focus(events, window, false);
        }
        for window in self
            .mouse
            .windows_held()
            .into_iter()
            .chain(self.touch.windows_held())
            .chain(self.keys.windows_held())
        {
            self.release_all(events, window);
        }
        release_others(events);
        events.push(&EventLifecycle {
            event: LifecycleEvent::Suspended,
        });
    }

    /// The app runs again: reports that, then the focus of the windows the platform says have it, ahead of any input. Nothing when it wasn't suspended.
    pub fn resume(&mut self, events: &mut EventQueue) {
        if !self.suspended {
            return;
        }
        self.suspended = false;
        events.push(&EventLifecycle {
            event: LifecycleEvent::Resumed,
        });
        for window in self.focused.clone() {
            self.report_focus(events, window, true);
        }
    }

    /// Whether any window has focus.
    pub fn any_focused(&self) -> bool {
        !self.suspended && !self.focused.is_empty()
    }

    /// `window` has focus no longer, with nothing to report: its native window died, so no focus loss will come.
    pub fn unfocus(&mut self, window: Rid<Window>) {
        self.focused.retain(|known| *known != window);
    }

    /// Forgets a destroyed window, reporting nothing for it.
    pub fn forget(&mut self, window: Rid<Window>) {
        self.keys.forget(window);
        self.mouse.forget(window);
        self.touch.forget(window);
        self.ime_keys.forget_window(window);
        self.unfocus(window);
    }
}

#[cfg(test)]
mod tests {
    use buckminster_core::event::EventPayload;
    use buckminster_core::ffi::Flags;
    use buckminster_input::keycode::KeyCode;
    use buckminster_input::{MouseButton, TouchPhase};

    use super::*;
    use crate::{EventKey, EventMouseButton, EventMouseInsideChanged, EventTouch};

    type Input = WindowInput<u32, u32, u32>;

    fn window(raw: u64) -> Rid<Window> {
        Rid::from_raw(raw)
    }

    // Each polled record as one line, so a test reads as the sequence a handler sees.
    fn lines(events: &mut EventQueue) -> Vec<String> {
        let mut buf = vec![0u8; 4096];
        let (written, remaining) = events.poll(&mut buf);
        assert_eq!(remaining, 0);
        let mut lines = Vec::new();
        let mut at = 0;
        while at < written as usize {
            let type_id = u64::from_ne_bytes(buf[at..at + 8].try_into().unwrap());
            let size = u32::from_ne_bytes(buf[at + 8..at + 12].try_into().unwrap()) as usize;
            lines.push(line(type_id, &buf[at + 12..at + 12 + size]));
            at += 12 + size;
        }
        lines
    }

    fn read<T: EventPayload>(payload: &[u8]) -> T {
        assert_eq!(payload.len(), std::mem::size_of::<T>());
        unsafe { std::ptr::read_unaligned(payload.as_ptr().cast::<T>()) }
    }

    fn line(type_id: u64, payload: &[u8]) -> String {
        let up = |pressed: bool, cancelled: bool| match (pressed, cancelled) {
            (true, _) => "down",
            (false, false) => "up",
            (false, true) => "up cancelled",
        };
        if type_id == EventKey::TYPE_ID.raw() {
            let e: EventKey = read(payload);
            format!(
                "{} {:?} {}",
                e.window.raw(),
                e.keycode,
                up(e.pressed, e.cancelled)
            )
        } else if type_id == EventMouseButton::TYPE_ID.raw() {
            let e: EventMouseButton = read(payload);
            format!(
                "{} {:?} {}",
                e.window.raw(),
                e.button,
                up(e.pressed, e.cancelled)
            )
        } else if type_id == EventTouch::TYPE_ID.raw() {
            let e: EventTouch = read(payload);
            let down = e.phase == TouchPhase::Down;
            format!("{} touch {}", e.window.raw(), up(down, e.cancelled))
        } else if type_id == EventMouseInsideChanged::TYPE_ID.raw() {
            let e: EventMouseInsideChanged = read(payload);
            format!("{} inside {}", e.window.raw(), e.inside)
        } else if type_id == EventWindowFocusChanged::TYPE_ID.raw() {
            let e: EventWindowFocusChanged = read(payload);
            format!("{} focus {}", e.window.raw(), e.focused)
        } else if type_id == EventLifecycle::TYPE_ID.raw() {
            let e: EventLifecycle = read(payload);
            format!("{:?}", e.event)
        } else {
            panic!("unexpected record type {type_id:#x}")
        }
    }

    // A key, a mouse button and a finger down in `window`.
    fn hold(input: &mut Input, events: &mut EventQueue, window: Rid<Window>) {
        let none = Flags::empty();
        input.keys.key(
            events,
            window,
            1,
            KeyCode::KeyA,
            0,
            false,
            true,
            false,
            none,
        );
        input.mouse.moved(events, window, 1.0, 1.0, none);
        input.mouse.crossed(events, window, true);
        input
            .mouse
            .button(events, window, 1, MouseButton::Left, true, none);
        input.touch.down(events, window, 1, 2.0, 2.0);
    }

    #[buckminster_test_support::test]
    fn losing_focus_releases_what_the_window_holds_before_it_is_reported() {
        let mut events = EventQueue::new();
        let mut input = Input::default();
        input.focus_changed(&mut events, window(1), true);
        hold(&mut input, &mut events, window(1));
        lines(&mut events);
        assert!(input.any_focused());
        input.focus_changed(&mut events, window(1), false);
        assert!(!input.any_focused());
        assert_eq!(
            lines(&mut events),
            [
                "1 Left up cancelled",
                "1 touch up cancelled",
                "1 KeyA up cancelled",
                "1 focus false"
            ]
        );
    }

    // Window 2 holds input without having focus, as a page's canvas can.
    #[buckminster_test_support::test]
    fn suspending_ends_everything_held_and_resuming_gives_focus_back_first() {
        let mut events = EventQueue::new();
        let mut input = Input::default();
        input.focus_changed(&mut events, window(1), true);
        hold(&mut input, &mut events, window(1));
        hold(&mut input, &mut events, window(2));
        lines(&mut events);
        input.suspend(&mut events, |events| {
            events.push(&EventMouseInsideChanged {
                window: window(9),
                inside: false,
            });
        });
        input.suspend(&mut events, |_| panic!("suspended already"));
        assert!(!input.any_focused());
        assert_eq!(
            lines(&mut events),
            [
                "1 Left up cancelled",
                "1 touch up cancelled",
                "1 KeyA up cancelled",
                "1 focus false",
                "2 Left up cancelled",
                "2 touch up cancelled",
                "2 KeyA up cancelled",
                "9 inside false",
                "Suspended"
            ]
        );
        input.resume(&mut events);
        input.resume(&mut events);
        assert!(input.any_focused());
        assert_eq!(lines(&mut events), ["Resumed", "1 focus true"]);
    }

    #[buckminster_test_support::test]
    fn focus_moving_while_suspended_is_reported_at_the_resume() {
        let mut events = EventQueue::new();
        let mut input = Input::default();
        input.focus_changed(&mut events, window(1), true);
        input.suspend(&mut events, |_| {});
        lines(&mut events);
        input.focus_changed(&mut events, window(1), false);
        input.focus_changed(&mut events, window(2), true);
        assert_eq!(lines(&mut events), Vec::<String>::new());
        input.resume(&mut events);
        assert_eq!(lines(&mut events), ["Resumed", "2 focus true"]);
    }

    #[buckminster_test_support::test]
    fn a_forgotten_window_holds_nothing_and_has_no_focus() {
        let mut events = EventQueue::new();
        let mut input = Input::default();
        input.focus_changed(&mut events, window(1), true);
        hold(&mut input, &mut events, window(1));
        lines(&mut events);
        input.forget(window(1));
        assert!(!input.any_focused());
        input.focus_changed(&mut events, window(1), false);
        assert_eq!(lines(&mut events), ["1 focus false"]);
    }
}

//! What is held in a host's windows and which of them has focus, together, because losing focus ends what is held: the one place that sequence is written, so the hosts agree by construction (ARCHITECTURE "Hosts behave alike"). A host feeds its raw reports to the trackers in here, and its focus changes to the whole.

use buckminster_core::event::EventQueue;
use buckminster_core::rid::Rid;
use buckminster_input::modifiers::ModifierKeysHeld;

use crate::EventWindowFocusChanged;
use crate::handle::Window;
use crate::held::DroppedKeys;
use crate::keys::KeyTracker;
use crate::mouse::MouseTracker;

/// One host's input state across its windows. `K` is the platform's own key identity and `B` its mouse buttons'.
pub struct WindowInput<K, B> {
    /// Cleared on every focus change, gain included: releases made while unfocused never arrive.
    pub modifier_keys_held: ModifierKeysHeld<K>,
    pub keys: KeyTracker<K>,
    pub mouse: MouseTracker<B>,
    /// Keys pressed into a composition, which are the IME's.
    pub ime_keys: DroppedKeys<K>,
    // The windows the platform last said have focus: more than one only between one's loss and another's gain.
    focused: Vec<Rid<Window>>,
}

impl<K, B> Default for WindowInput<K, B> {
    fn default() -> WindowInput<K, B> {
        WindowInput {
            modifier_keys_held: ModifierKeysHeld::default(),
            keys: KeyTracker::default(),
            mouse: MouseTracker::default(),
            ime_keys: DroppedKeys::default(),
            focused: Vec::new(),
        }
    }
}

impl<K: PartialEq, B: PartialEq> WindowInput<K, B> {
    /// `window` gained or lost focus. A loss first releases every mouse button and key still down in it, cancelled and with no modifiers, as X11 reports focus-out releases: the platform's own go wherever focus went, or, under the web's pointer capture, arrive late and pair with nothing.
    pub fn focus_changed(&mut self, events: &mut EventQueue, window: Rid<Window>, focused: bool) {
        self.unfocus(window);
        if focused {
            self.focused.push(window);
        } else {
            self.mouse.release_all(events, window);
            self.keys.release_all(events, window);
            self.ime_keys.forget_window(window);
        }
        self.modifier_keys_held.clear();
        events.push(&EventWindowFocusChanged { window, focused });
    }

    /// Whether any window has focus.
    pub fn any_focused(&self) -> bool {
        !self.focused.is_empty()
    }

    /// `window` has focus no longer, with nothing to report: its native window died, so no focus loss will come.
    pub fn unfocus(&mut self, window: Rid<Window>) {
        self.focused.retain(|known| *known != window);
    }

    /// Forgets a destroyed window, reporting nothing for it.
    pub fn forget(&mut self, window: Rid<Window>) {
        self.keys.forget(window);
        self.mouse.forget(window);
        self.ime_keys.forget_window(window);
        self.unfocus(window);
    }
}

#[cfg(test)]
mod tests {
    use buckminster_core::event::EventPayload;
    use buckminster_core::ffi::Flags;
    use buckminster_input::MouseButton;
    use buckminster_input::keycode::KeyCode;

    use super::*;
    use crate::{EventKey, EventMouseButton, EventMouseInsideChanged};

    type Input = WindowInput<u32, u32>;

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
        } else if type_id == EventMouseInsideChanged::TYPE_ID.raw() {
            let e: EventMouseInsideChanged = read(payload);
            format!("{} inside {}", e.window.raw(), e.inside)
        } else if type_id == EventWindowFocusChanged::TYPE_ID.raw() {
            let e: EventWindowFocusChanged = read(payload);
            format!("{} focus {}", e.window.raw(), e.focused)
        } else {
            panic!("unexpected record type {type_id:#x}")
        }
    }

    // A key and a mouse button down in `window`.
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
                "1 KeyA up cancelled",
                "1 focus false"
            ]
        );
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

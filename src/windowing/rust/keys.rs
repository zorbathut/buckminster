//! The keyboard's one path onto the wire: every host feeds its platform's key reports, once its IME has had its say (`held::DroppedKeys`), to a [`KeyTracker`], which keeps the keys held in each window and pushes `EventKey` records, so the hosts agree by construction (ARCHITECTURE "Hosts behave alike").

use buckminster_core::event::EventQueue;
use buckminster_core::ffi::Flags;
use buckminster_core::rid::Rid;
use buckminster_input::KeyModifiers;
use buckminster_input::keycode::KeyCode;

use crate::EventKey;
use crate::handle::Window;
use crate::held::HeldInWindows;

/// One host's held keys across its windows. `K` is the platform's own key identity, so two keys the vocabulary can't name (both `Unidentified`) still pair their presses and releases apart; each carries the `KeyCode` and character its press reported, for the release a focus loss makes.
pub struct KeyTracker<K> {
    held: HeldInWindows<K, (KeyCode, u32)>,
}

impl<K> Default for KeyTracker<K> {
    fn default() -> KeyTracker<K> {
        KeyTracker {
            held: HeldInWindows::default(),
        }
    }
}

impl<K: PartialEq> KeyTracker<K> {
    /// The platform reported `key` going down (`pressed`), repeating or coming up in `window`, with `modifiers` held once it applied. A repeat or release of a key not held (it went down before focus came, or a focus loss already released it) is dropped. A fresh press of a key already held means its release was lost (macOS browsers send none for a key pressed under Command): that release goes out first, cancelled, since when the user let go is unknown.
    #[allow(clippy::too_many_arguments)]
    pub fn key(
        &mut self,
        events: &mut EventQueue,
        window: Rid<Window>,
        key: K,
        keycode: KeyCode,
        character: u32,
        pressed: bool,
        repeat: bool,
        modifiers: Flags<KeyModifiers>,
    ) {
        if !pressed {
            if self.held.release(window, &key).is_none() {
                // Expected: the key went down before focus came, or a focus loss already released it.
                return;
            }
            push(
                events, window, keycode, character, false, false, false, modifiers,
            );
        } else if repeat {
            if !self.held.is_held(window, &key) {
                // Expected: the key went down before focus came, and the platform repeats it anyway (a browser does).
                return;
            }
            push(
                events, window, keycode, character, true, true, false, modifiers,
            );
        } else {
            if let Some((lost_keycode, lost_character)) = self.held.release(window, &key) {
                push(
                    events,
                    window,
                    lost_keycode,
                    lost_character,
                    false,
                    false,
                    true,
                    Flags::empty(),
                );
            }
            self.held.press(window, key, (keycode, character));
            push(
                events, window, keycode, character, true, false, false, modifiers,
            );
        }
    }

    /// Releases every key still held in `window`, cancelled, in press order and with no modifiers: the window lost focus, and the platform may never report their releases.
    pub fn release_all(&mut self, events: &mut EventQueue, window: Rid<Window>) {
        for (_, (keycode, character)) in self.held.release_window(window) {
            push(
                events,
                window,
                keycode,
                character,
                false,
                false,
                true,
                Flags::empty(),
            );
        }
    }

    /// Forgets a destroyed window, reporting nothing for it.
    pub fn forget(&mut self, window: Rid<Window>) {
        self.held.release_window(window);
    }
}

#[allow(clippy::too_many_arguments)]
fn push(
    events: &mut EventQueue,
    window: Rid<Window>,
    keycode: KeyCode,
    character: u32,
    pressed: bool,
    repeat: bool,
    cancelled: bool,
    modifiers: Flags<KeyModifiers>,
) {
    events.push(&EventKey {
        window,
        keycode,
        character,
        pressed,
        repeat,
        cancelled,
        modifiers,
    });
}

#[cfg(test)]
mod tests {
    use buckminster_core::event::EventPayload;

    use super::*;

    const NONE: Flags<KeyModifiers> = Flags::empty();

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
            assert_eq!(type_id, EventKey::TYPE_ID.raw(), "not a key record");
            assert_eq!(size, std::mem::size_of::<EventKey>());
            let e: EventKey =
                unsafe { std::ptr::read_unaligned(buf[at + 12..].as_ptr().cast::<EventKey>()) };
            let state = match (e.pressed, e.repeat) {
                (true, false) => "down",
                (true, true) => "repeat",
                (false, _) => "up",
            };
            lines.push(format!(
                "{} {:?} {state} {}{}",
                e.window.raw(),
                e.keycode,
                e.modifiers.bits(),
                if e.cancelled { " cancelled" } else { "" }
            ));
            at += 12 + size;
        }
        lines
    }

    fn window(raw: u64) -> Rid<Window> {
        Rid::from_raw(raw)
    }

    fn report(
        keys: &mut KeyTracker<u16>,
        events: &mut EventQueue,
        window: Rid<Window>,
        key: u16,
        keycode: KeyCode,
        pressed: bool,
        repeat: bool,
    ) {
        let shift = Flags::from(KeyModifiers::Shift);
        keys.key(
            events,
            window,
            key,
            keycode,
            0,
            pressed,
            repeat,
            if pressed { shift } else { NONE },
        );
    }

    #[buckminster_test_support::test]
    fn focus_loss_releases_what_is_held_in_press_order_cancelled() {
        let mut events = EventQueue::new();
        let mut keys = KeyTracker::<u16>::default();
        report(
            &mut keys,
            &mut events,
            window(1),
            87,
            KeyCode::KeyW,
            true,
            false,
        );
        report(
            &mut keys,
            &mut events,
            window(2),
            81,
            KeyCode::KeyQ,
            true,
            false,
        );
        report(
            &mut keys,
            &mut events,
            window(1),
            65,
            KeyCode::KeyA,
            true,
            false,
        );
        report(
            &mut keys,
            &mut events,
            window(1),
            65,
            KeyCode::KeyA,
            true,
            true,
        );
        keys.release_all(&mut events, window(1));
        assert_eq!(
            lines(&mut events),
            vec![
                "1 KeyW down 1",
                "2 KeyQ down 1",
                "1 KeyA down 1",
                "1 KeyA repeat 1",
                "1 KeyW up 0 cancelled",
                "1 KeyA up 0 cancelled",
            ]
        );
        keys.release_all(&mut events, window(2));
        assert_eq!(
            lines(&mut events),
            vec!["2 KeyQ up 0 cancelled"],
            "another window's keys stay held until its own focus loss"
        );
    }

    #[buckminster_test_support::test]
    fn each_press_gets_one_release_and_strays_are_dropped() {
        let mut events = EventQueue::new();
        let mut keys = KeyTracker::<u16>::default();
        // S went down before focus came: its repeats and release are strays.
        report(
            &mut keys,
            &mut events,
            window(1),
            83,
            KeyCode::KeyS,
            true,
            true,
        );
        report(
            &mut keys,
            &mut events,
            window(1),
            87,
            KeyCode::KeyW,
            true,
            false,
        );
        report(
            &mut keys,
            &mut events,
            window(1),
            87,
            KeyCode::KeyW,
            true,
            true,
        );
        report(
            &mut keys,
            &mut events,
            window(1),
            83,
            KeyCode::KeyS,
            false,
            false,
        );
        report(
            &mut keys,
            &mut events,
            window(1),
            87,
            KeyCode::KeyW,
            false,
            false,
        );
        report(
            &mut keys,
            &mut events,
            window(1),
            87,
            KeyCode::KeyW,
            false,
            false,
        );
        assert_eq!(
            lines(&mut events),
            vec!["1 KeyW down 1", "1 KeyW repeat 1", "1 KeyW up 0"]
        );
    }

    #[buckminster_test_support::test]
    fn a_fresh_press_of_a_held_key_first_releases_it_cancelled() {
        let mut events = EventQueue::new();
        let mut keys = KeyTracker::<u16>::default();
        // Command+S in a macOS browser: S's release never comes.
        report(
            &mut keys,
            &mut events,
            window(1),
            83,
            KeyCode::KeyS,
            true,
            false,
        );
        report(
            &mut keys,
            &mut events,
            window(1),
            83,
            KeyCode::KeyS,
            true,
            false,
        );
        report(
            &mut keys,
            &mut events,
            window(1),
            83,
            KeyCode::KeyS,
            false,
            false,
        );
        assert_eq!(
            lines(&mut events),
            vec![
                "1 KeyS down 1",
                "1 KeyS up 0 cancelled",
                "1 KeyS down 1",
                "1 KeyS up 0"
            ]
        );
    }

    #[buckminster_test_support::test]
    fn a_release_after_a_focus_loss_pairs_with_nothing() {
        let mut events = EventQueue::new();
        let mut keys = KeyTracker::<u16>::default();
        report(
            &mut keys,
            &mut events,
            window(1),
            87,
            KeyCode::KeyW,
            true,
            false,
        );
        keys.release_all(&mut events, window(1));
        // X11 and Windows synthesize a release too, and Wayland may report the real one late.
        report(
            &mut keys,
            &mut events,
            window(1),
            87,
            KeyCode::KeyW,
            false,
            false,
        );
        assert_eq!(
            lines(&mut events),
            vec!["1 KeyW down 1", "1 KeyW up 0 cancelled"]
        );
    }

    #[buckminster_test_support::test]
    fn unnamed_keys_pair_by_their_platform_identity() {
        let mut events = EventQueue::new();
        let mut keys = KeyTracker::<u16>::default();
        report(
            &mut keys,
            &mut events,
            window(1),
            400,
            KeyCode::Unidentified,
            true,
            false,
        );
        report(
            &mut keys,
            &mut events,
            window(1),
            401,
            KeyCode::Unidentified,
            true,
            false,
        );
        report(
            &mut keys,
            &mut events,
            window(1),
            400,
            KeyCode::Unidentified,
            false,
            false,
        );
        lines(&mut events);
        keys.release_all(&mut events, window(1));
        assert_eq!(lines(&mut events), vec!["1 Unidentified up 0 cancelled"]);
    }

    #[buckminster_test_support::test]
    fn a_forgotten_window_releases_nothing() {
        let mut events = EventQueue::new();
        let mut keys = KeyTracker::<u16>::default();
        report(
            &mut keys,
            &mut events,
            window(1),
            87,
            KeyCode::KeyW,
            true,
            false,
        );
        lines(&mut events);
        keys.forget(window(1));
        keys.release_all(&mut events, window(1));
        assert_eq!(lines(&mut events), Vec::<String>::new());
    }
}

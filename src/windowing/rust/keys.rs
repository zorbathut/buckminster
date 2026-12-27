//! The keyboard's one path onto the wire: every host feeds its platform's key reports, once its IME has had its say (`held::DroppedKeys`), to a [`KeyTracker`], which keeps the keys held in each window and pushes `EventKey` records, so the hosts agree by construction (ARCHITECTURE "Hosts behave alike").

use buckminster_core::event::EventQueue;
use buckminster_core::ffi::Flags;
use buckminster_core::rid::Rid;
use buckminster_input::KeyModifiers;
use buckminster_input::keycode::KeyCode;

use crate::EventKey;
use crate::handle::Window;
use crate::held::HeldInWindows;

/// One host's held keys across its windows. `K` is the platform's own key identity, so two keys the vocabulary can't name (both `Unidentified`) still pair their presses and releases apart; each carries what its press reported, for the release the tracker makes when the platform's is lost.
pub struct KeyTracker<K> {
    held: HeldInWindows<K, HeldKey>,
    // The windows whose last key event had Meta held: what is held there may have been let go unreported (`KeyTracker::key`).
    under_meta: Vec<Rid<Window>>,
}

struct HeldKey {
    keycode: KeyCode,
    character: u32,
    // A modifier key's release always arrives, Command or not.
    modifier: bool,
}

impl<K> Default for KeyTracker<K> {
    fn default() -> KeyTracker<K> {
        KeyTracker {
            held: HeldInWindows::default(),
            under_meta: Vec::new(),
        }
    }
}

impl<K: PartialEq> KeyTracker<K> {
    /// The windows a key is held in.
    pub fn windows_held(&self) -> Vec<Rid<Window>> {
        self.held.windows()
    }

    /// The platform reported `key` going down (`pressed`), repeating or coming up in `window`, with `modifiers` held once it applied; `modifier` says whether the key is itself a modifier key. A repeat or release of a key not held (it went down before focus came, or a focus loss already released it) is dropped. Two releases are made here when the platform's may have been lost, each cancelled, since when the user let go is unknown:
    /// - A fresh press of a key already held: its release went missing.
    /// - The window's first key event without Meta after one with it releases every non-modifier key still held there, before the event's own record: macOS browsers send no release for a key let go while Command is down, and nothing later says it happened. A key still physically held across a Command tap is released too, and its real release, and its repeats, then pair with nothing; every host does this, so games see one behavior (ARCHITECTURE "Hosts behave alike"). The trigger is the modifier set, not a tracked Meta key, so a Command already down when focus came still counts; but it is this tracker's next event, so a Meta release the host drops before it (a key the IME took, a press the window never saw) defers the releases to the window's next key event.
    #[allow(clippy::too_many_arguments)]
    pub fn key(
        &mut self,
        events: &mut EventQueue,
        window: Rid<Window>,
        key: K,
        keycode: KeyCode,
        character: u32,
        modifier: bool,
        pressed: bool,
        repeat: bool,
        modifiers: Flags<KeyModifiers>,
    ) {
        let was_under_meta = self.under_meta.contains(&window);
        self.under_meta.retain(|known| *known != window);
        if modifiers.contains(KeyModifiers::Meta) {
            self.under_meta.push(window);
        } else if was_under_meta {
            for (_, lost) in self.held.release_where(window, |held| !held.modifier) {
                push_lost(events, window, &lost);
            }
        }
        if !pressed {
            if self.held.release(window, &key).is_none() {
                // Expected: the key went down before focus came, or a focus loss or Meta's release already released it.
                return;
            }
            push(
                events, window, keycode, character, false, false, false, modifiers,
            );
        } else if repeat {
            if !self.held.is_held(window, &key) {
                // Expected: the key went down before focus came, or was released early as Meta came up, and the platform repeats it anyway (a browser does).
                return;
            }
            push(
                events, window, keycode, character, true, true, false, modifiers,
            );
        } else {
            if let Some(lost) = self.held.release(window, &key) {
                push_lost(events, window, &lost);
            }
            self.held.press(
                window,
                key,
                HeldKey {
                    keycode,
                    character,
                    modifier,
                },
            );
            push(
                events, window, keycode, character, true, false, false, modifiers,
            );
        }
    }

    /// Releases every key still held in `window`, cancelled, in press order and with no modifiers: the window lost focus, and the platform may never report their releases.
    pub fn release_all(&mut self, events: &mut EventQueue, window: Rid<Window>) {
        self.under_meta.retain(|known| *known != window);
        for (_, held) in self.held.release_window(window) {
            push_lost(events, window, &held);
        }
    }

    /// Forgets a destroyed window, reporting nothing for it.
    pub fn forget(&mut self, window: Rid<Window>) {
        self.under_meta.retain(|known| *known != window);
        self.held.release_window(window);
    }
}

// A release the platform never reported (`KeyTracker::key`, `KeyTracker::release_all`).
fn push_lost(events: &mut EventQueue, window: Rid<Window>, held: &HeldKey) {
    push(
        events,
        window,
        held.keycode,
        held.character,
        false,
        false,
        true,
        Flags::empty(),
    );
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
            false,
            pressed,
            repeat,
            if pressed { shift } else { NONE },
        );
    }

    const META_LEFT: u16 = 125;
    const META_RIGHT: u16 = 126;
    const SHIFT_LEFT: u16 = 42;

    // A press or release in window 1, with the modifier set it reports once applied: Meta's own keys, Shift, or any other key by its keycode.
    fn press(
        keys: &mut KeyTracker<u16>,
        events: &mut EventQueue,
        key: u16,
        keycode: KeyCode,
        modifiers: Flags<KeyModifiers>,
    ) {
        let modifier = matches!(key, META_LEFT | META_RIGHT | SHIFT_LEFT);
        keys.key(
            events,
            window(1),
            key,
            keycode,
            0,
            modifier,
            true,
            false,
            modifiers,
        );
    }

    fn release(
        keys: &mut KeyTracker<u16>,
        events: &mut EventQueue,
        key: u16,
        keycode: KeyCode,
        modifiers: Flags<KeyModifiers>,
    ) {
        let modifier = matches!(key, META_LEFT | META_RIGHT | SHIFT_LEFT);
        keys.key(
            events,
            window(1),
            key,
            keycode,
            0,
            modifier,
            false,
            false,
            modifiers,
        );
    }

    fn meta() -> Flags<KeyModifiers> {
        Flags::from(KeyModifiers::Meta)
    }

    #[buckminster_test_support::test]
    fn metas_release_first_releases_the_keys_held_under_it_cancelled_in_press_order() {
        let mut events = EventQueue::new();
        let mut keys = KeyTracker::<u16>::default();
        // Command+S then Command+D in a macOS browser: neither release comes.
        press(&mut keys, &mut events, META_LEFT, KeyCode::MetaLeft, meta());
        press(&mut keys, &mut events, 83, KeyCode::KeyS, meta());
        press(&mut keys, &mut events, 68, KeyCode::KeyD, meta());
        release(&mut keys, &mut events, META_LEFT, KeyCode::MetaLeft, NONE);
        let meta = meta().bits();
        assert_eq!(
            lines(&mut events),
            vec![
                format!("1 MetaLeft down {meta}"),
                format!("1 KeyS down {meta}"),
                format!("1 KeyD down {meta}"),
                "1 KeyS up 0 cancelled".to_string(),
                "1 KeyD up 0 cancelled".to_string(),
                "1 MetaLeft up 0".to_string(),
            ]
        );
    }

    #[buckminster_test_support::test]
    fn a_key_pressed_before_meta_and_held_through_it_is_released_too() {
        let mut events = EventQueue::new();
        let mut keys = KeyTracker::<u16>::default();
        // Its release under Command would be lost; held on, its real release comes later and pairs with nothing.
        press(&mut keys, &mut events, 75, KeyCode::KeyK, NONE);
        press(&mut keys, &mut events, META_LEFT, KeyCode::MetaLeft, meta());
        release(&mut keys, &mut events, META_LEFT, KeyCode::MetaLeft, NONE);
        release(&mut keys, &mut events, 75, KeyCode::KeyK, NONE);
        let meta = meta().bits();
        assert_eq!(
            lines(&mut events),
            vec![
                "1 KeyK down 0".to_string(),
                format!("1 MetaLeft down {meta}"),
                "1 KeyK up 0 cancelled".to_string(),
                "1 MetaLeft up 0".to_string(),
            ]
        );
    }

    #[buckminster_test_support::test]
    fn a_key_released_under_meta_and_one_pressed_after_it_are_left_alone() {
        let mut events = EventQueue::new();
        let mut keys = KeyTracker::<u16>::default();
        // Where the platform reports it, a release under Meta is the real one.
        press(&mut keys, &mut events, META_LEFT, KeyCode::MetaLeft, meta());
        press(&mut keys, &mut events, 75, KeyCode::KeyK, meta());
        release(&mut keys, &mut events, 75, KeyCode::KeyK, meta());
        release(&mut keys, &mut events, META_LEFT, KeyCode::MetaLeft, NONE);
        press(&mut keys, &mut events, 87, KeyCode::KeyW, NONE);
        press(&mut keys, &mut events, 65, KeyCode::KeyA, NONE);
        let meta = meta().bits();
        assert_eq!(
            lines(&mut events),
            vec![
                format!("1 MetaLeft down {meta}"),
                format!("1 KeyK down {meta}"),
                format!("1 KeyK up {meta}"),
                "1 MetaLeft up 0".to_string(),
                "1 KeyW down 0".to_string(),
                "1 KeyA down 0".to_string(),
            ]
        );
    }

    #[buckminster_test_support::test]
    fn releasing_one_of_two_metas_releases_nothing() {
        let mut events = EventQueue::new();
        let mut keys = KeyTracker::<u16>::default();
        press(&mut keys, &mut events, META_LEFT, KeyCode::MetaLeft, meta());
        press(
            &mut keys,
            &mut events,
            META_RIGHT,
            KeyCode::MetaRight,
            meta(),
        );
        press(&mut keys, &mut events, 75, KeyCode::KeyK, meta());
        release(&mut keys, &mut events, META_LEFT, KeyCode::MetaLeft, meta());
        lines(&mut events);
        release(&mut keys, &mut events, META_RIGHT, KeyCode::MetaRight, NONE);
        assert_eq!(
            lines(&mut events),
            vec!["1 KeyK up 0 cancelled", "1 MetaRight up 0"]
        );
    }

    #[buckminster_test_support::test]
    fn modifier_keys_held_under_meta_stay_held() {
        let mut events = EventQueue::new();
        let mut keys = KeyTracker::<u16>::default();
        // A modifier key's release arrives under Command, so Shift is still down.
        let shift_meta = Flags::from(KeyModifiers::Shift) | KeyModifiers::Meta;
        press(&mut keys, &mut events, META_LEFT, KeyCode::MetaLeft, meta());
        press(
            &mut keys,
            &mut events,
            SHIFT_LEFT,
            KeyCode::ShiftLeft,
            shift_meta,
        );
        release(
            &mut keys,
            &mut events,
            META_LEFT,
            KeyCode::MetaLeft,
            Flags::from(KeyModifiers::Shift),
        );
        lines(&mut events);
        keys.release_all(&mut events, window(1));
        assert_eq!(lines(&mut events), vec!["1 ShiftLeft up 0 cancelled"]);
    }

    #[buckminster_test_support::test]
    fn a_key_released_early_drops_its_repeats_and_real_release() {
        let mut events = EventQueue::new();
        let mut keys = KeyTracker::<u16>::default();
        // W held to walk across a Command tap: it comes up with Command, and stays up until pressed again.
        press(&mut keys, &mut events, 87, KeyCode::KeyW, NONE);
        press(&mut keys, &mut events, META_LEFT, KeyCode::MetaLeft, meta());
        release(&mut keys, &mut events, META_LEFT, KeyCode::MetaLeft, NONE);
        lines(&mut events);
        keys.key(
            &mut events,
            window(1),
            87,
            KeyCode::KeyW,
            0,
            false,
            true,
            true,
            NONE,
        );
        release(&mut keys, &mut events, 87, KeyCode::KeyW, NONE);
        press(&mut keys, &mut events, 87, KeyCode::KeyW, NONE);
        assert_eq!(lines(&mut events), vec!["1 KeyW down 0"]);
    }

    #[buckminster_test_support::test]
    fn a_repress_under_meta_and_metas_release_each_release_once() {
        let mut events = EventQueue::new();
        let mut keys = KeyTracker::<u16>::default();
        // Command+S twice in a macOS browser: the second press releases the first, Command's release the second.
        press(&mut keys, &mut events, META_LEFT, KeyCode::MetaLeft, meta());
        press(&mut keys, &mut events, 83, KeyCode::KeyS, meta());
        press(&mut keys, &mut events, 83, KeyCode::KeyS, meta());
        release(&mut keys, &mut events, META_LEFT, KeyCode::MetaLeft, NONE);
        let meta = meta().bits();
        assert_eq!(
            lines(&mut events),
            vec![
                format!("1 MetaLeft down {meta}"),
                format!("1 KeyS down {meta}"),
                "1 KeyS up 0 cancelled".to_string(),
                format!("1 KeyS down {meta}"),
                "1 KeyS up 0 cancelled".to_string(),
                "1 MetaLeft up 0".to_string(),
            ]
        );
    }

    #[buckminster_test_support::test]
    fn a_press_that_ends_meta_releases_its_own_key_once() {
        let mut events = EventQueue::new();
        let mut keys = KeyTracker::<u16>::default();
        // Command's release dropped before the tracker (a key the IME took): S, pressed again without Meta, ends it.
        press(&mut keys, &mut events, META_LEFT, KeyCode::MetaLeft, meta());
        press(&mut keys, &mut events, 83, KeyCode::KeyS, meta());
        lines(&mut events);
        press(&mut keys, &mut events, 83, KeyCode::KeyS, NONE);
        assert_eq!(
            lines(&mut events),
            vec!["1 KeyS up 0 cancelled", "1 KeyS down 0"]
        );
    }

    #[buckminster_test_support::test]
    fn metas_release_in_one_window_leaves_anothers_keys() {
        let mut events = EventQueue::new();
        let mut keys = KeyTracker::<u16>::default();
        // Hosts release a window's keys as it loses focus, so this pins only the bookkeeping: the rule is the window's own, released by its own next event.
        keys.key(
            &mut events,
            window(2),
            75,
            KeyCode::KeyK,
            0,
            false,
            true,
            false,
            meta(),
        );
        press(&mut keys, &mut events, META_LEFT, KeyCode::MetaLeft, meta());
        release(&mut keys, &mut events, META_LEFT, KeyCode::MetaLeft, NONE);
        lines(&mut events);
        keys.key(
            &mut events,
            window(2),
            76,
            KeyCode::KeyL,
            0,
            false,
            true,
            false,
            NONE,
        );
        assert_eq!(
            lines(&mut events),
            vec!["2 KeyK up 0 cancelled", "2 KeyL down 0"]
        );
    }

    #[buckminster_test_support::test]
    fn a_meta_already_down_when_focus_came_still_releases_on_its_way_up() {
        let mut events = EventQueue::new();
        let mut keys = KeyTracker::<u16>::default();
        // Command held into the window: its press never came, so its release is a stray, but the modifier set says it went.
        press(&mut keys, &mut events, 83, KeyCode::KeyS, meta());
        release(&mut keys, &mut events, META_LEFT, KeyCode::MetaLeft, NONE);
        assert_eq!(
            lines(&mut events),
            vec![
                format!("1 KeyS down {}", meta().bits()),
                "1 KeyS up 0 cancelled".to_string()
            ]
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

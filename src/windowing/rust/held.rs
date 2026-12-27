//! What is held down in which window: keys, mouse buttons, touch contacts. A host whose platform loses track of releases (a window losing focus never hears them) releases what's still held through this, in the window it went down in.

use buckminster_core::rid::Rid;

use crate::handle::Window;

/// Things held down, each keyed by the platform's own identity `K` (so a key or button the vocabulary can't name still pairs its press with its release) and carrying the `V` its press reported, in press order.
pub struct HeldInWindows<K, V>(Vec<Held<K, V>>);

struct Held<K, V> {
    window: Rid<Window>,
    key: K,
    value: V,
}

impl<K, V> Default for HeldInWindows<K, V> {
    fn default() -> HeldInWindows<K, V> {
        HeldInWindows(Vec::new())
    }
}

impl<K: PartialEq, V> HeldInWindows<K, V> {
    /// Records a press in `window`; false when `key` was already held there (an auto-repeat, or a duplicate press), which records nothing.
    pub fn press(&mut self, window: Rid<Window>, key: K, value: V) -> bool {
        if self.is_held(window, &key) {
            return false;
        }
        self.0.push(Held { window, key, value });
        true
    }

    /// Records a release in `window`, returning what the press recorded, or None when `key` wasn't held there (it went down before focus came, or was already released).
    pub fn release(&mut self, window: Rid<Window>, key: &K) -> Option<V> {
        let index = self
            .0
            .iter()
            .position(|held| held.window == window && held.key == *key)?;
        Some(self.0.remove(index).value)
    }

    pub fn is_held(&self, window: Rid<Window>, key: &K) -> bool {
        self.0
            .iter()
            .any(|held| held.window == window && held.key == *key)
    }

    /// What `key`'s press in `window` recorded, while it is held there, to keep up to date.
    pub fn get_mut(&mut self, window: Rid<Window>, key: &K) -> Option<&mut V> {
        self.0
            .iter_mut()
            .find(|held| held.window == window && held.key == *key)
            .map(|held| &mut held.value)
    }

    /// Releases `key` in every window it's held in.
    pub fn release_everywhere(&mut self, key: &K) {
        self.0.retain(|held| held.key != *key);
    }

    /// Whether anything is held in `window`.
    pub fn any_in(&self, window: Rid<Window>) -> bool {
        self.0.iter().any(|held| held.window == window)
    }

    /// The windows anything is held in, each once, in press order.
    pub fn windows(&self) -> Vec<Rid<Window>> {
        let mut windows = Vec::new();
        for held in &self.0 {
            if !windows.contains(&held.window) {
                windows.push(held.window);
            }
        }
        windows
    }

    /// Releases everything held in `window`, returning it in press order. Everything held elsewhere stays.
    pub fn release_window(&mut self, window: Rid<Window>) -> Vec<(K, V)> {
        self.release_where(window, |_| true)
    }

    /// Releases what is held in `window` and `chosen` by what its press recorded, returning it in press order. The rest stays.
    pub fn release_where(
        &mut self,
        window: Rid<Window>,
        chosen: impl Fn(&V) -> bool,
    ) -> Vec<(K, V)> {
        let (released, kept) = std::mem::take(&mut self.0)
            .into_iter()
            .partition(|held| held.window == window && chosen(&held.value));
        self.0 = kept;
        released
            .into_iter()
            .map(|held: Held<K, V>| (held.key, held.value))
            .collect()
    }
}

/// Key presses a host drops, and the releases that pair with them: one the IME took (a key typed into a composition is the composition's, never the game's), or one the platform synthesized for a key already down when focus came (the window never saw it go down). A dropped press drops the key until its own release or a `restore`, its repeats and further presses included, whatever the key reads as by then; a release whose press was delivered is always delivered, so a game key held into a composition still comes up. Keyed by the platform's own key identity, as `HeldInWindows` is.
pub struct DroppedKeys<K>(HeldInWindows<K, ()>);

impl<K> Default for DroppedKeys<K> {
    fn default() -> DroppedKeys<K> {
        DroppedKeys(HeldInWindows::default())
    }
}

impl<K: PartialEq> DroppedKeys<K> {
    /// Whether a key event in `window` reaches the engine: false for a press that is `taken`, for any press of a key whose press was dropped until its release, and for that release.
    pub fn deliver(&mut self, window: Rid<Window>, key: K, pressed: bool, taken: bool) -> bool {
        if pressed {
            if taken || self.0.is_held(window, &key) {
                self.0.press(window, key, ());
                return false;
            }
            return true;
        }
        self.0.release(window, &key).is_none()
    }

    /// Ends the drop of `key` in every window, so its next press and release are delivered: the platform has shown the dropped press was real after all (on X11, a raw press that came after the focus change).
    pub fn restore(&mut self, key: &K) {
        self.0.release_everywhere(key);
    }

    /// Forgets `window`'s dropped presses, at a focus loss: their releases may never come, and must not swallow a later real one. Not at a focus gain, which a platform's synthesized presses may come before or after.
    pub fn forget_window(&mut self, window: Rid<Window>) {
        self.0.release_window(window);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[buckminster_test_support::test]
    fn a_press_pairs_with_one_release_in_its_window() {
        let (first, second) = (Rid::<Window>::from_raw(1), Rid::<Window>::from_raw(2));
        let mut held = HeldInWindows::default();
        assert!(held.press(first, "a", 10));
        assert!(!held.press(first, "a", 11), "a repeat records nothing");
        assert!(
            held.press(second, "a", 20),
            "the same key in another window is its own press"
        );
        assert_eq!(held.release(second, &"a"), Some(20));
        assert_eq!(
            held.release(second, &"a"),
            None,
            "a second release pairs with nothing"
        );
        assert_eq!(
            held.release(first, &"a"),
            Some(10),
            "the first press kept its value"
        );
    }

    #[buckminster_test_support::test]
    fn releasing_a_window_takes_only_its_keys_in_press_order() {
        let (first, second) = (Rid::<Window>::from_raw(1), Rid::<Window>::from_raw(2));
        let mut held = HeldInWindows::default();
        held.press(first, "w", ());
        held.press(second, "q", ());
        held.press(first, "shift", ());
        assert_eq!(held.release_window(first), vec![("w", ()), ("shift", ())]);
        assert!(!held.is_held(first, &"w"));
        assert!(held.is_held(second, &"q"));
    }

    #[buckminster_test_support::test]
    fn a_dropped_press_drops_only_its_own_release() {
        let window = Rid::<Window>::from_raw(1);
        let mut dropped = DroppedKeys::default();
        // W held for walking, then the IME takes A.
        assert!(dropped.deliver(window, "w", true, false));
        assert!(!dropped.deliver(window, "a", true, true));
        // W comes up mid-composition: its press was delivered, so its release is.
        assert!(dropped.deliver(window, "w", false, false));
        assert!(
            !dropped.deliver(window, "a", false, false),
            "A's release follows its dropped press"
        );
        assert!(
            dropped.deliver(window, "a", false, false),
            "an unpaired release passes through"
        );
    }

    #[buckminster_test_support::test]
    fn a_dropped_key_stays_dropped_until_its_release() {
        let window = Rid::<Window>::from_raw(1);
        let mut dropped = DroppedKeys::default();
        // X11 synthesizes a press for W, down since before focus came; its auto-repeat then arrives as a fresh press.
        assert!(!dropped.deliver(window, "w", true, true));
        assert!(!dropped.deliver(window, "w", true, false));
        assert!(!dropped.deliver(window, "w", false, false));
        assert!(
            dropped.deliver(window, "w", true, false),
            "the next press is a real one"
        );
    }

    #[buckminster_test_support::test]
    fn a_restored_key_delivers_its_next_press_and_release() {
        let window = Rid::<Window>::from_raw(1);
        let mut dropped = DroppedKeys::default();
        // X11 read the keyboard after S went down, so it synthesized a press for S, which the raw press then shows went down after focus came.
        assert!(!dropped.deliver(window, "s", true, true));
        dropped.restore(&"s");
        assert!(dropped.deliver(window, "s", true, false), "the real press");
        assert!(dropped.deliver(window, "s", false, false), "its release");
    }

    #[buckminster_test_support::test]
    fn a_restore_ends_the_hold_in_every_window_and_leaves_other_keys() {
        let (first, second) = (Rid::<Window>::from_raw(1), Rid::<Window>::from_raw(2));
        let mut dropped = DroppedKeys::default();
        assert!(!dropped.deliver(first, "s", true, true));
        assert!(!dropped.deliver(second, "s", true, true));
        assert!(!dropped.deliver(first, "w", true, true));
        dropped.restore(&"s");
        assert!(dropped.deliver(first, "s", true, false));
        assert!(dropped.deliver(second, "s", true, false));
        assert!(!dropped.deliver(first, "w", true, false), "W stays dropped");
    }

    #[buckminster_test_support::test]
    fn a_focus_change_forgets_dropped_presses() {
        let window = Rid::<Window>::from_raw(1);
        let mut dropped = DroppedKeys::default();
        assert!(!dropped.deliver(window, "a", true, true));
        dropped.forget_window(window);
        assert!(dropped.deliver(window, "a", true, false));
        assert!(
            dropped.deliver(window, "a", false, false),
            "the real release isn't swallowed"
        );
    }
}

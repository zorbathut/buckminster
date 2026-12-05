//! What is held down in which window: keys, mouse buttons. A host whose platform loses track of releases (a window losing focus never hears them) releases what's still held through this, in the window it went down in.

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

    /// Whether anything is held in `window`.
    pub fn any_in(&self, window: Rid<Window>) -> bool {
        self.0.iter().any(|held| held.window == window)
    }

    /// Releases everything held in `window`, returning it in press order. Everything held elsewhere stays.
    pub fn release_window(&mut self, window: Rid<Window>) -> Vec<(K, V)> {
        let (released, kept) = std::mem::take(&mut self.0)
            .into_iter()
            .partition(|held| held.window == window);
        self.0 = kept;
        released
            .into_iter()
            .map(|held: Held<K, V>| (held.key, held.value))
            .collect()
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
}

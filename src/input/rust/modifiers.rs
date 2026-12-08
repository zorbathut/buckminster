//! The modifier set a key event carries, as `EventKey` defines it: the modifier keys held once the event has applied. Platforms report their own modifier state, from before the event (X11) or after it, and per modifier rather than per key, so releasing one of two held Shifts reads as Shift released. Every host's platform layer runs its key events through [`ModifierKeysHeld`] so the hosts agree by construction.

use buckminster_core::ffi::Flags;

use crate::KeyModifiers;

/// Whether a modifier set makes a key a command (Ctrl+Z, Cmd+C) rather than typing: Control without Alt (Control with Alt is Windows' AltGr, which types) or Meta. The one rule for it: typed text is dropped under it (`buckminster_windowing::text`), C#'s `KeyEventData.IsCommand` and the web page's `printable` mirror it, and tests pin each copy to the same cases.
pub fn is_command(modifiers: Flags<KeyModifiers>) -> bool {
    modifiers.contains(KeyModifiers::Meta)
        || (modifiers.contains(KeyModifiers::Control) && !modifiers.contains(KeyModifiers::Alt))
}

/// The modifier keys down right now, by physical key (`K`, the platform's own key identity, so a key the platform can't name still pairs its press with its release), each with the bit it set at press: releasing one Shift while the other is down must keep Shift. Clear it on every focus change: releases made while unfocused never arrive.
pub struct ModifierKeysHeld<K>(Vec<(K, KeyModifiers)>);

impl<K> Default for ModifierKeysHeld<K> {
    fn default() -> ModifierKeysHeld<K> {
        ModifierKeysHeld(Vec::new())
    }
}

impl<K: PartialEq> ModifierKeysHeld<K> {
    /// Records a key event and returns its modifier set as it stands once the event has applied, from the platform's `reported` state (before or after the event, either works). `bit` is the modifier bit the key sets while held, None for any other key; the host judges it from the key's logical meaning, so a remap (Caps Lock as Control) counts. It is consulted only for a key not already held: the bit recorded at press wins over the event's, which a layout change mid-hold can alter.
    pub fn modifiers_for_event(
        &mut self,
        reported: Flags<KeyModifiers>,
        physical: K,
        bit: Option<KeyModifiers>,
        pressed: bool,
    ) -> Flags<KeyModifiers> {
        let (bit, still_held) = self.apply(physical, bit, pressed);
        let mut modifiers = reported;
        match bit {
            Some(bit) if still_held => modifiers |= bit,
            Some(bit) => modifiers.remove(bit),
            None => {}
        }
        modifiers
    }

    /// Records a key event; returns the modifier bit the key carries (None for any other key) and whether some key still holds that bit afterwards.
    fn apply(
        &mut self,
        physical: K,
        bit: Option<KeyModifiers>,
        pressed: bool,
    ) -> (Option<KeyModifiers>, bool) {
        let recorded = self.0.iter().position(|(key, _)| *key == physical);
        let bit = match (recorded, pressed) {
            (Some(index), true) => Some(self.0[index].1),
            (Some(index), false) => Some(self.0.remove(index).1),
            (None, pressed) => {
                if let (Some(bit), true) = (bit, pressed) {
                    self.0.push((physical, bit));
                }
                bit
            }
        };
        let still_held = bit.is_some_and(|bit| self.0.iter().any(|&(_, held)| held == bit));
        (bit, still_held)
    }

    pub fn clear(&mut self) {
        self.0.clear();
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::keycode::KeyCode;

    const SHIFT: Option<KeyModifiers> = Some(KeyModifiers::Shift);

    fn key(
        held: &mut ModifierKeysHeld<KeyCode>,
        reported: Flags<KeyModifiers>,
        code: KeyCode,
        bit: Option<KeyModifiers>,
        pressed: bool,
    ) -> Flags<KeyModifiers> {
        held.modifiers_for_event(reported, code, bit, pressed)
    }

    #[buckminster_test_support::test]
    fn commands_are_control_without_alt_or_meta() {
        let set = |bits: &[KeyModifiers]| bits.iter().fold(Flags::empty(), |all, &bit| all | bit);
        assert!(!is_command(set(&[])));
        assert!(!is_command(set(&[KeyModifiers::Shift])));
        assert!(is_command(set(&[KeyModifiers::Control])));
        assert!(is_command(set(&[
            KeyModifiers::Control,
            KeyModifiers::Shift
        ])));
        assert!(
            !is_command(set(&[KeyModifiers::Control, KeyModifiers::Alt])),
            "AltGr types"
        );
        assert!(!is_command(set(&[KeyModifiers::Alt])));
        assert!(is_command(set(&[KeyModifiers::Meta])));
        assert!(is_command(set(&[KeyModifiers::Meta, KeyModifiers::Alt])));
    }

    #[buckminster_test_support::test]
    fn a_modifier_keys_own_event_carries_the_state_after_it() {
        for (code, modifier) in [
            (KeyCode::ShiftLeft, KeyModifiers::Shift),
            (KeyCode::ControlLeft, KeyModifiers::Control),
            (KeyCode::AltLeft, KeyModifiers::Alt),
            (KeyCode::MetaLeft, KeyModifiers::Meta),
        ] {
            let mut held = ModifierKeysHeld::default();
            // Reported from before each event, as X11 delivers it.
            assert_eq!(
                key(&mut held, Flags::empty(), code, Some(modifier), true),
                Flags::from(modifier),
                "{code:?} down"
            );
            assert_eq!(
                key(
                    &mut held,
                    Flags::from(modifier),
                    code,
                    Some(modifier),
                    false
                ),
                Flags::empty(),
                "{code:?} up"
            );
        }
    }

    #[buckminster_test_support::test]
    fn a_reported_state_from_after_the_event_gives_the_same_result() {
        let mut held = ModifierKeysHeld::default();
        let shift = Flags::from(KeyModifiers::Shift);
        assert_eq!(
            key(&mut held, shift, KeyCode::ShiftLeft, SHIFT, true),
            shift
        );
        assert_eq!(
            key(&mut held, Flags::empty(), KeyCode::ShiftLeft, SHIFT, false),
            Flags::empty()
        );
    }

    #[buckminster_test_support::test]
    fn releasing_one_of_two_held_shifts_keeps_shift() {
        let mut held = ModifierKeysHeld::default();
        let shift = Flags::from(KeyModifiers::Shift);
        assert_eq!(
            key(&mut held, Flags::empty(), KeyCode::ShiftLeft, SHIFT, true),
            shift
        );
        assert_eq!(
            key(&mut held, shift, KeyCode::ShiftRight, SHIFT, true),
            shift
        );
        // A browser reports Shift gone here; the held right Shift keeps it.
        assert_eq!(
            key(&mut held, Flags::empty(), KeyCode::ShiftLeft, SHIFT, false),
            shift
        );
        assert_eq!(
            key(&mut held, shift, KeyCode::ShiftRight, SHIFT, false),
            Flags::empty()
        );
    }

    #[buckminster_test_support::test]
    fn other_modifiers_held_are_left_alone() {
        let mut held = ModifierKeysHeld::default();
        let control = Flags::from(KeyModifiers::Control);
        assert_eq!(
            key(&mut held, control, KeyCode::ShiftLeft, SHIFT, true),
            KeyModifiers::Control | KeyModifiers::Shift
        );
        assert_eq!(
            key(
                &mut held,
                KeyModifiers::Control | KeyModifiers::Shift,
                KeyCode::ShiftLeft,
                SHIFT,
                false
            ),
            control
        );
    }

    #[buckminster_test_support::test]
    fn a_key_with_no_bit_adds_none() {
        let mut held = ModifierKeysHeld::default();
        assert_eq!(
            key(&mut held, Flags::empty(), KeyCode::AltRight, None, true),
            Flags::empty()
        );
        assert_eq!(
            key(&mut held, Flags::empty(), KeyCode::AltRight, None, false),
            Flags::empty()
        );
    }

    #[buckminster_test_support::test]
    fn a_remapped_key_sets_the_bit_it_was_given() {
        let mut held = ModifierKeysHeld::default();
        let control = Some(KeyModifiers::Control);
        assert_eq!(
            key(&mut held, Flags::empty(), KeyCode::CapsLock, control, true),
            Flags::from(KeyModifiers::Control)
        );
        assert_eq!(
            key(
                &mut held,
                Flags::from(KeyModifiers::Control),
                KeyCode::CapsLock,
                control,
                false
            ),
            Flags::empty()
        );
    }

    #[buckminster_test_support::test]
    fn clear_forgets_the_held_keys() {
        let mut held = ModifierKeysHeld::default();
        let shift = Flags::from(KeyModifiers::Shift);
        key(&mut held, Flags::empty(), KeyCode::ShiftLeft, SHIFT, true);
        held.clear();
        assert_eq!(
            key(&mut held, Flags::empty(), KeyCode::ShiftRight, SHIFT, true),
            shift
        );
        assert_eq!(
            key(&mut held, shift, KeyCode::ShiftRight, SHIFT, false),
            Flags::empty()
        );
    }

    #[buckminster_test_support::test]
    fn a_repeat_press_is_idempotent() {
        let mut held = ModifierKeysHeld::default();
        let shift = Flags::from(KeyModifiers::Shift);
        key(&mut held, Flags::empty(), KeyCode::ShiftLeft, SHIFT, true);
        assert_eq!(
            key(&mut held, shift, KeyCode::ShiftLeft, SHIFT, true),
            shift
        );
        assert_eq!(
            key(&mut held, shift, KeyCode::ShiftLeft, SHIFT, false),
            Flags::empty()
        );
    }

    #[buckminster_test_support::test]
    fn the_bit_recorded_at_press_wins_over_a_changed_one() {
        let mut held = ModifierKeysHeld::default();
        let control = Some(KeyModifiers::Control);
        let shift = Flags::from(KeyModifiers::Shift);
        assert_eq!(
            key(&mut held, Flags::empty(), KeyCode::CapsLock, SHIFT, true),
            shift
        );
        assert_eq!(
            key(&mut held, shift, KeyCode::CapsLock, control, true),
            shift
        );
        assert_eq!(
            key(&mut held, shift, KeyCode::CapsLock, control, false),
            Flags::empty()
        );
    }

    #[buckminster_test_support::test]
    fn a_release_never_seen_pressed_drops_only_its_own_bit() {
        let mut held = ModifierKeysHeld::default();
        assert_eq!(
            key(
                &mut held,
                KeyModifiers::Control | KeyModifiers::Shift,
                KeyCode::ShiftLeft,
                SHIFT,
                false
            ),
            Flags::from(KeyModifiers::Control)
        );
    }

    #[buckminster_test_support::test]
    fn a_non_modifier_key_passes_the_reported_state_through() {
        let mut held = ModifierKeysHeld::default();
        for reported in [
            Flags::empty(),
            Flags::from(KeyModifiers::Shift),
            KeyModifiers::Shift | KeyModifiers::Alt,
        ] {
            assert_eq!(
                key(&mut held, reported, KeyCode::KeyA, None, true),
                reported
            );
            assert_eq!(
                key(&mut held, reported, KeyCode::KeyA, None, false),
                reported
            );
        }
    }
}

//! Android's keyboard and mouse, named as the engine does. Numbers in, so it is tested where the engine builds.

use buckminster_core::ffi::Flags;
use buckminster_input::keycode::KeyCode;
use buckminster_input::{KeyModifiers, MouseButton};

/// A key as Android identifies it: `scan` is the Linux scan code, 0 for a key that no keyboard's was (another app's, a tool's), and `code` Android's key code, which follows the user's layout.
#[derive(Clone, Copy, PartialEq, Debug)]
pub struct Key {
    pub scan: i32,
    pub code: i32,
}

// AKEYCODE_* (android/keycodes.h), of the keys that set a modifier.
const ALT_LEFT: i32 = 57;
const ALT_RIGHT: i32 = 58;
const SHIFT_LEFT: i32 = 59;
const SHIFT_RIGHT: i32 = 60;
const CTRL_LEFT: i32 = 113;
const CTRL_RIGHT: i32 = 114;
const META_LEFT: i32 = 117;
const META_RIGHT: i32 = 118;

// AMETA_*_ON (android/input.h).
const META_STATES: [(i32, KeyModifiers); 4] = [
    (0x1, KeyModifiers::Shift),
    (0x2, KeyModifiers::Alt),
    (0x1000, KeyModifiers::Control),
    (0x10000, KeyModifiers::Meta),
];

// AMOTION_EVENT_BUTTON_* (android/input.h).
const BUTTONS: [(i32, MouseButton); 5] = [
    (0x1, MouseButton::Left),
    (0x2, MouseButton::Right),
    (0x4, MouseButton::Middle),
    (0x8, MouseButton::Back),
    (0x10, MouseButton::Forward),
];

// Each key's Linux scan code, as winit names them on desktop Linux, and the Android key code its US layout gives it (Generic.kl), or 0 where it gives none of its own.
#[rustfmt::skip]
const KEYS: &[(KeyCode, i32, i32)] = &[
    (KeyCode::Backquote, 41, 68),
    (KeyCode::Backslash, 43, 73),
    (KeyCode::BracketLeft, 26, 71),
    (KeyCode::BracketRight, 27, 72),
    (KeyCode::Comma, 51, 55),
    (KeyCode::Digit0, 11, 7),
    (KeyCode::Digit1, 2, 8),
    (KeyCode::Digit2, 3, 9),
    (KeyCode::Digit3, 4, 10),
    (KeyCode::Digit4, 5, 11),
    (KeyCode::Digit5, 6, 12),
    (KeyCode::Digit6, 7, 13),
    (KeyCode::Digit7, 8, 14),
    (KeyCode::Digit8, 9, 15),
    (KeyCode::Digit9, 10, 16),
    (KeyCode::Equal, 13, 70),
    (KeyCode::IntlBackslash, 86, 0),
    (KeyCode::IntlRo, 89, 217),
    (KeyCode::IntlYen, 124, 216),
    (KeyCode::KeyA, 30, 29),
    (KeyCode::KeyB, 48, 30),
    (KeyCode::KeyC, 46, 31),
    (KeyCode::KeyD, 32, 32),
    (KeyCode::KeyE, 18, 33),
    (KeyCode::KeyF, 33, 34),
    (KeyCode::KeyG, 34, 35),
    (KeyCode::KeyH, 35, 36),
    (KeyCode::KeyI, 23, 37),
    (KeyCode::KeyJ, 36, 38),
    (KeyCode::KeyK, 37, 39),
    (KeyCode::KeyL, 38, 40),
    (KeyCode::KeyM, 50, 41),
    (KeyCode::KeyN, 49, 42),
    (KeyCode::KeyO, 24, 43),
    (KeyCode::KeyP, 25, 44),
    (KeyCode::KeyQ, 16, 45),
    (KeyCode::KeyR, 19, 46),
    (KeyCode::KeyS, 31, 47),
    (KeyCode::KeyT, 20, 48),
    (KeyCode::KeyU, 22, 49),
    (KeyCode::KeyV, 47, 50),
    (KeyCode::KeyW, 17, 51),
    (KeyCode::KeyX, 45, 52),
    (KeyCode::KeyY, 21, 53),
    (KeyCode::KeyZ, 44, 54),
    (KeyCode::Minus, 12, 69),
    (KeyCode::Period, 52, 56),
    (KeyCode::Quote, 40, 75),
    (KeyCode::Semicolon, 39, 74),
    (KeyCode::Slash, 53, 76),
    (KeyCode::AltLeft, 56, 57),
    (KeyCode::AltRight, 100, 58),
    (KeyCode::Backspace, 14, 67),
    (KeyCode::CapsLock, 58, 115),
    (KeyCode::ContextMenu, 127, 82),
    (KeyCode::ControlLeft, 29, 113),
    (KeyCode::ControlRight, 97, 114),
    (KeyCode::Enter, 28, 66),
    (KeyCode::MetaLeft, 125, 117),
    (KeyCode::MetaRight, 126, 118),
    (KeyCode::ShiftLeft, 42, 59),
    (KeyCode::ShiftRight, 54, 60),
    (KeyCode::Space, 57, 62),
    (KeyCode::Tab, 15, 61),
    (KeyCode::Convert, 92, 214),
    (KeyCode::KanaMode, 93, 215),
    (KeyCode::Lang1, 122, 218),
    (KeyCode::Lang2, 123, 212),
    (KeyCode::Lang3, 90, 0),
    (KeyCode::Lang4, 91, 0),
    (KeyCode::Lang5, 85, 211),
    (KeyCode::NonConvert, 94, 213),
    (KeyCode::Delete, 111, 112),
    (KeyCode::End, 107, 123),
    (KeyCode::Home, 102, 122),
    (KeyCode::Insert, 110, 124),
    (KeyCode::PageDown, 109, 93),
    (KeyCode::PageUp, 104, 92),
    (KeyCode::ArrowDown, 108, 20),
    (KeyCode::ArrowLeft, 105, 21),
    (KeyCode::ArrowRight, 106, 22),
    (KeyCode::ArrowUp, 103, 19),
    (KeyCode::NumLock, 69, 143),
    (KeyCode::Numpad0, 82, 144),
    (KeyCode::Numpad1, 79, 145),
    (KeyCode::Numpad2, 80, 146),
    (KeyCode::Numpad3, 81, 147),
    (KeyCode::Numpad4, 75, 148),
    (KeyCode::Numpad5, 76, 149),
    (KeyCode::Numpad6, 77, 150),
    (KeyCode::Numpad7, 71, 151),
    (KeyCode::Numpad8, 72, 152),
    (KeyCode::Numpad9, 73, 153),
    (KeyCode::NumpadAdd, 78, 157),
    (KeyCode::NumpadComma, 121, 159),
    (KeyCode::NumpadDecimal, 83, 158),
    (KeyCode::NumpadDivide, 98, 154),
    (KeyCode::NumpadEnter, 96, 160),
    (KeyCode::NumpadEqual, 117, 161),
    (KeyCode::NumpadMultiply, 55, 155),
    (KeyCode::NumpadSubtract, 74, 156),
    (KeyCode::Escape, 1, 111),
    (KeyCode::PrintScreen, 99, 120),
    (KeyCode::ScrollLock, 70, 116),
    (KeyCode::Pause, 119, 121),
    (KeyCode::MediaPlayPause, 164, 85),
    (KeyCode::MediaStop, 166, 86),
    (KeyCode::MediaTrackNext, 163, 87),
    (KeyCode::MediaTrackPrevious, 165, 88),
    (KeyCode::AudioVolumeDown, 114, 25),
    (KeyCode::AudioVolumeMute, 113, 164),
    (KeyCode::AudioVolumeUp, 115, 24),
    (KeyCode::F1, 59, 131),
    (KeyCode::F2, 60, 132),
    (KeyCode::F3, 61, 133),
    (KeyCode::F4, 62, 134),
    (KeyCode::F5, 63, 135),
    (KeyCode::F6, 64, 136),
    (KeyCode::F7, 65, 137),
    (KeyCode::F8, 66, 138),
    (KeyCode::F9, 67, 139),
    (KeyCode::F10, 68, 140),
    (KeyCode::F11, 87, 141),
    (KeyCode::F12, 88, 142),
    (KeyCode::F13, 183, 0),
    (KeyCode::F14, 184, 0),
    (KeyCode::F15, 185, 0),
    (KeyCode::F16, 186, 0),
    (KeyCode::F17, 187, 0),
    (KeyCode::F18, 188, 0),
    (KeyCode::F19, 189, 0),
    (KeyCode::F20, 190, 0),
    (KeyCode::F21, 191, 0),
    (KeyCode::F22, 192, 0),
    (KeyCode::F23, 193, 0),
    (KeyCode::F24, 194, 0),];

/// The physical key: by its scan code, since layouts move the key codes (French ones swap A and Q), and by its key code where it has none.
pub fn keycode_from_key(key: Key) -> KeyCode {
    let named = if key.scan != 0 {
        KEYS.iter().find(|&&(_, scan, _)| scan == key.scan)
    } else {
        KEYS.iter()
            .find(|&&(_, _, code)| code != 0 && code == key.code)
    };
    named.map_or(KeyCode::Unidentified, |&(name, _, _)| name)
}

/// The modifier a key sets while held, by what the layout makes of it, so a remap (Caps Lock as Control) counts.
pub fn modifier_from_key(key: Key) -> Option<KeyModifiers> {
    match key.code {
        SHIFT_LEFT | SHIFT_RIGHT => Some(KeyModifiers::Shift),
        CTRL_LEFT | CTRL_RIGHT => Some(KeyModifiers::Control),
        ALT_LEFT | ALT_RIGHT => Some(KeyModifiers::Alt),
        META_LEFT | META_RIGHT => Some(KeyModifiers::Meta),
        _ => None,
    }
}

/// What Android's meta state says is held.
pub fn modifiers_from_meta_state(state: i32) -> Flags<KeyModifiers> {
    let mut modifiers = Flags::empty();
    for (bit, modifier) in META_STATES {
        if state & bit != 0 {
            modifiers |= modifier;
        }
    }
    modifiers
}

/// The character EventKey carries, from what Android says the key types with no modifiers: 0 for a control character (Enter's) and for a dead key's accent, which Android marks in the top bit.
pub fn character_from_android(character: i32) -> u32 {
    u32::try_from(character)
        .ok()
        .and_then(char::from_u32)
        .filter(|character| !character.is_control())
        .map_or(0, u32::from)
}

/// The mouse's buttons that are down, of which Android gives the whole set with each of its reports.
#[derive(Default)]
pub struct Buttons(i32);

impl Buttons {
    /// Takes the set that is down, and returns each button that changed, by its bit, with its name and whether it went down.
    pub fn changed(&mut self, down: i32) -> Vec<(i32, MouseButton, bool)> {
        let changed = self.0 ^ down;
        self.0 = down;
        (0..i32::BITS)
            .map(|bit| 1 << bit)
            .filter(|bit| changed & bit != 0)
            .map(|bit| {
                let name = BUTTONS
                    .iter()
                    .find(|&&(known, _)| known == bit)
                    .map_or(MouseButton::Unidentified, |&(_, name)| name);
                (bit, name, down & bit != 0)
            })
            .collect()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    // AKEYCODE_BACK, and the scan code a keyboard's or a mouse's sends.
    const BACK: Key = Key { scan: 158, code: 4 };

    #[buckminster_test_support::test]
    fn each_code_names_one_key() {
        for (i, &(name, scan, code)) in KEYS.iter().enumerate() {
            for &(other, other_scan, other_code) in &KEYS[i + 1..] {
                assert!(
                    name != other && scan != other_scan && (code == 0 || code != other_code),
                    "{name:?} and {other:?}"
                );
            }
        }
    }

    #[buckminster_test_support::test]
    fn a_key_is_named_by_where_it_is_whatever_the_layout_makes_of_it() {
        // Where a US keyboard has Q, which a French layout makes A.
        let key = Key { scan: 16, code: 29 };
        assert_eq!(keycode_from_key(key), KeyCode::KeyQ);
        // A tool's, which has no place.
        assert_eq!(keycode_from_key(Key { scan: 0, ..key }), KeyCode::KeyA);
        assert_eq!(
            keycode_from_key(Key { scan: 0, code: 0 }),
            KeyCode::Unidentified
        );
    }

    #[buckminster_test_support::test]
    fn back_is_no_key() {
        assert_eq!(keycode_from_key(BACK), KeyCode::Unidentified);
        assert_eq!(
            keycode_from_key(Key { scan: 0, ..BACK }),
            KeyCode::Unidentified
        );
    }

    #[buckminster_test_support::test]
    fn modifiers_are_the_layouts() {
        // Caps Lock's place, remapped.
        let key = Key {
            scan: 58,
            code: CTRL_LEFT,
        };
        assert_eq!(modifier_from_key(key), Some(KeyModifiers::Control));
        assert_eq!(modifier_from_key(BACK), None);
        // Shift, by its left key, and Meta, with Caps Lock on.
        let modifiers = modifiers_from_meta_state(0x1 | 0x40 | 0x10000 | 0x100000);
        assert!(modifiers.contains(KeyModifiers::Shift) && modifiers.contains(KeyModifiers::Meta));
        assert!(!modifiers.contains(KeyModifiers::Alt));
        assert!(!modifiers.contains(KeyModifiers::Control));
    }

    #[buckminster_test_support::test]
    fn only_a_printable_character_is_one() {
        assert_eq!(character_from_android('q' as i32), 'q' as u32);
        assert_eq!(character_from_android(' ' as i32), ' ' as u32);
        assert_eq!(character_from_android('\n' as i32), 0);
        assert_eq!(character_from_android(0), 0);
        // A dead circumflex.
        assert_eq!(character_from_android(i32::MIN | '^' as i32), 0);
    }

    #[buckminster_test_support::test]
    fn buttons_change_one_by_one() {
        let mut buttons = Buttons::default();
        assert_eq!(buttons.changed(0x1), [(0x1, MouseButton::Left, true)]);
        assert_eq!(buttons.changed(0x1), []);
        assert_eq!(
            buttons.changed(0x2 | 0x20),
            [
                (0x1, MouseButton::Left, false),
                (0x2, MouseButton::Right, true),
                (0x20, MouseButton::Unidentified, true)
            ]
        );
    }
}

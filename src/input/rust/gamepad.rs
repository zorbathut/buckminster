//! The gamepad vocabulary: buttons and axes named by position on the W3C Gamepad API's "standard" layout, whose button and axis indices their discriminants are, so a browser's standard pad maps by index. Both lists are append-only: a game's saved bindings name them. Pads address no window; their records live in the gamepad package.

use buckminster_core::ffi::buckminster_enum;

/// A gamepad button, named by position rather than by label (South is Xbox's A and PlayStation's Cross). Discriminants are the W3C standard layout's button indices.
#[buckminster_enum(audience = "game")]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum GamepadButton {
    /// The right cluster's bottom button.
    FaceSouth = 0,
    /// The right cluster's right button.
    FaceEast = 1,
    /// The right cluster's left button.
    FaceWest = 2,
    /// The right cluster's top button.
    FaceNorth = 3,
    BumperLeft = 4,
    BumperRight = 5,
    /// The left trigger, pressed past the engine's threshold; its travel is `GamepadAxis::TriggerLeft`.
    TriggerLeft = 6,
    /// The right trigger, pressed past the engine's threshold; its travel is `GamepadAxis::TriggerRight`.
    TriggerRight = 7,
    /// The left of the centre buttons: Back, Select, View, Share.
    Back = 8,
    /// The right of the centre buttons: Start, Options, Menu.
    Start = 9,
    /// The left stick, pressed in.
    StickLeft = 10,
    /// The right stick, pressed in.
    StickRight = 11,
    DpadUp = 12,
    DpadDown = 13,
    DpadLeft = 14,
    DpadRight = 15,
    /// The centre logo button: Xbox, PS, Home.
    Guide = 16,
}

impl GamepadButton {
    /// Every button, in discriminant order.
    pub const ALL: [GamepadButton; 17] = [
        GamepadButton::FaceSouth,
        GamepadButton::FaceEast,
        GamepadButton::FaceWest,
        GamepadButton::FaceNorth,
        GamepadButton::BumperLeft,
        GamepadButton::BumperRight,
        GamepadButton::TriggerLeft,
        GamepadButton::TriggerRight,
        GamepadButton::Back,
        GamepadButton::Start,
        GamepadButton::StickLeft,
        GamepadButton::StickRight,
        GamepadButton::DpadUp,
        GamepadButton::DpadDown,
        GamepadButton::DpadLeft,
        GamepadButton::DpadRight,
        GamepadButton::Guide,
    ];

    /// The button at a W3C standard layout index, or None past the layout's last.
    pub fn from_index(index: usize) -> Option<GamepadButton> {
        GamepadButton::ALL.get(index).copied()
    }
}

/// A gamepad axis. Sticks run from -1 to 1, positive right and down, as the W3C standard layout's do (and screen space's); triggers run from 0, released, to 1. Values are the platform's, with no deadzone: that is the game's choice. Discriminants 0 to 3 are the W3C standard layout's axis indices; the triggers, buttons with a value there, follow.
#[buckminster_enum(audience = "game")]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum GamepadAxis {
    StickLeftX = 0,
    StickLeftY = 1,
    StickRightX = 2,
    StickRightY = 3,
    TriggerLeft = 4,
    TriggerRight = 5,
}

impl GamepadAxis {
    /// Every axis, in discriminant order.
    pub const ALL: [GamepadAxis; 6] = [
        GamepadAxis::StickLeftX,
        GamepadAxis::StickLeftY,
        GamepadAxis::StickRightX,
        GamepadAxis::StickRightY,
        GamepadAxis::TriggerLeft,
        GamepadAxis::TriggerRight,
    ];

    /// The stick axis at a W3C standard layout index, or None past the layout's four.
    pub fn from_stick_index(index: usize) -> Option<GamepadAxis> {
        GamepadAxis::ALL[..4].get(index).copied()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[buckminster_test_support::test]
    fn every_button_sits_at_its_standard_index() {
        for (index, button) in GamepadButton::ALL.iter().enumerate() {
            assert_eq!(*button as usize, index);
            assert_eq!(GamepadButton::from_index(index), Some(*button));
        }
        assert_eq!(GamepadButton::from_index(GamepadButton::ALL.len()), None);
    }

    #[buckminster_test_support::test]
    fn every_axis_sits_at_its_index_and_only_sticks_have_standard_ones() {
        for (index, axis) in GamepadAxis::ALL.iter().enumerate() {
            assert_eq!(*axis as usize, index);
        }
        assert_eq!(
            GamepadAxis::from_stick_index(3),
            Some(GamepadAxis::StickRightY)
        );
        assert_eq!(GamepadAxis::from_stick_index(4), None);
    }
}

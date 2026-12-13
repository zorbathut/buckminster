//! The desktop host's pads: gilrs (evdev on Linux, Windows.Gaming.Input on Windows, IOKit on macOS) turned into reports for the shared tracker. gilrs' own filters are off, so its values reach the tracker raw: no deadzone, no jitter filter, and a hat d-pad comes as axes, which become the four d-pad buttons here. Its force-feedback thread stays off until rumble exists.
//!
//! gilrs starts threads of its own (hotplug, and polling on some backends) at the start; they only feed its queue, which the pump drains on the host's thread. It reports no connect for pads already present, so the start connects them itself, sorted for a stable numbering, and it reads no button state at a connect, so a button held as its pad connects is reported only when it next changes, where the web reports it held.

use buckminster_core::event::EventQueue;
use buckminster_input::gamepad::{GamepadAxis, GamepadButton};
use gilrs::{Axis, Button, EventType, GamepadId, Gilrs, GilrsBuilder};

use crate::tracker::GamepadTracker;

/// A hat's position past which a direction counts as held; a hat reports -1, 0 or 1.
const HAT_HELD: f32 = 0.5;

/// The pads one desktop platform instance reads.
#[derive(Default)]
pub struct DesktopPads {
    gilrs: Option<Gilrs>,
    tracker: GamepadTracker<GamepadId>,
}

impl DesktopPads {
    /// Starts gilrs and connects the pads already present. A platform gilrs can't read (no backend, udev unavailable) is an error for the host to report; the pads then stay empty.
    pub fn start(&mut self) -> Result<(), String> {
        if self.gilrs.is_some() {
            return Ok(());
        }
        let gilrs = GilrsBuilder::new()
            .with_default_filters(false)
            .with_force_feedback(false)
            .build()
            .map_err(|error| format!("gamepads: gilrs couldn't start: {error}"))?;
        self.tracker.start();
        let mut present: Vec<GamepadId> = gilrs.gamepads().map(|(id, _)| id).collect();
        // gilrs lists pads in its discovery order (udev's on Linux), which varies; uuid and name are the pad's own, and the id breaks a tie between identical pads.
        present.sort_by_key(|id| {
            let pad = gilrs.gamepad(*id);
            (pad.uuid(), pad.name().to_owned(), usize::from(*id))
        });
        for id in present {
            self.connect(&gilrs, id);
        }
        self.gilrs = Some(gilrs);
        Ok(())
    }

    /// Stops reading pads, dropping gilrs and its threads.
    pub fn stop(&mut self) {
        self.gilrs = None;
        self.tracker.stop();
    }

    /// Drains gilrs' events into the tracker and ends the host's pump; see [`GamepadTracker::pump`].
    pub fn pump(&mut self, events: &mut EventQueue, focused: bool) {
        if let Some(mut gilrs) = self.gilrs.take() {
            while let Some(event) = gilrs.next_event() {
                match event.event {
                    EventType::Connected => self.connect(&gilrs, event.id),
                    EventType::Disconnected => self.tracker.disconnected(event.id),
                    EventType::ButtonChanged(button, value, _) => match button_from_gilrs(button) {
                        Some(button) => self.tracker.button(event.id, button, value),
                        None => self
                            .tracker
                            .dropped(event.id, &format!("button {button:?}")),
                    },
                    EventType::AxisChanged(axis, value, _) => {
                        for input in inputs_from_axis(axis, value) {
                            match input {
                                Input::Button(button, value) => {
                                    self.tracker.button(event.id, button, value)
                                }
                                Input::Axis(axis, value) => {
                                    self.tracker.axis(event.id, axis, value)
                                }
                                Input::Dropped => {
                                    self.tracker.dropped(event.id, &format!("axis {axis:?}"))
                                }
                            }
                        }
                    }
                    // A press, release or repeat comes with a ButtonChanged carrying its value, which decides; the rest (a dropped connection's events, force feedback) carries no input.
                    _ => {}
                }
            }
            self.gilrs = Some(gilrs);
        }
        self.tracker.pump(events, focused);
    }

    fn connect(&mut self, gilrs: &Gilrs, id: GamepadId) {
        let pad = gilrs.gamepad(id);
        // Every pad gilrs opens counts as mapped: without an SDL mapping it falls back to its default layout, and can't tell a driver that gives the standard one from a device that has none (gilrs' mapping_source never says None). A wheel or joystick then reports whichever of its inputs that layout names, where the web reports it unmapped.
        let mapped = true;
        self.tracker.connected(
            id,
            pad.name(),
            pad.vendor_id().unwrap_or(0),
            pad.product_id().unwrap_or(0),
            mapped,
        );
    }
}

/// gilrs' name for a button in the vocabulary, or None for one it doesn't name (gilrs' C and Z, and Unknown).
pub fn button_from_gilrs(button: Button) -> Option<GamepadButton> {
    Some(match button {
        Button::South => GamepadButton::FaceSouth,
        Button::East => GamepadButton::FaceEast,
        Button::West => GamepadButton::FaceWest,
        Button::North => GamepadButton::FaceNorth,
        // gilrs calls the bumpers triggers, and the triggers its second ones.
        Button::LeftTrigger => GamepadButton::BumperLeft,
        Button::RightTrigger => GamepadButton::BumperRight,
        Button::LeftTrigger2 => GamepadButton::TriggerLeft,
        Button::RightTrigger2 => GamepadButton::TriggerRight,
        Button::Select => GamepadButton::Back,
        Button::Start => GamepadButton::Start,
        Button::Mode => GamepadButton::Guide,
        Button::LeftThumb => GamepadButton::StickLeft,
        Button::RightThumb => GamepadButton::StickRight,
        Button::DPadUp => GamepadButton::DpadUp,
        Button::DPadDown => GamepadButton::DpadDown,
        Button::DPadLeft => GamepadButton::DpadLeft,
        Button::DPadRight => GamepadButton::DpadRight,
        Button::C | Button::Z | Button::Unknown => return None,
    })
}

/// What one of gilrs' axis reports means in the vocabulary.
#[derive(Debug, PartialEq)]
pub enum Input {
    Button(GamepadButton, f32),
    Axis(GamepadAxis, f32),
    Dropped,
}

/// gilrs' axis report as the vocabulary's inputs. gilrs' stick Y is positive up and the vocabulary's down, so it's flipped; a hat d-pad's axes (gilrs' DPadX and DPadY, also positive up) press and release the d-pad buttons; LeftZ, RightZ and Unknown aren't the vocabulary's.
pub fn inputs_from_axis(axis: Axis, value: f32) -> Vec<Input> {
    let held = |held: bool| if held { 1.0 } else { 0.0 };
    match axis {
        Axis::LeftStickX => vec![Input::Axis(GamepadAxis::StickLeftX, value)],
        Axis::LeftStickY => vec![Input::Axis(GamepadAxis::StickLeftY, -value)],
        Axis::RightStickX => vec![Input::Axis(GamepadAxis::StickRightX, value)],
        Axis::RightStickY => vec![Input::Axis(GamepadAxis::StickRightY, -value)],
        Axis::DPadX => vec![
            Input::Button(GamepadButton::DpadLeft, held(value <= -HAT_HELD)),
            Input::Button(GamepadButton::DpadRight, held(value >= HAT_HELD)),
        ],
        Axis::DPadY => vec![
            Input::Button(GamepadButton::DpadUp, held(value >= HAT_HELD)),
            Input::Button(GamepadButton::DpadDown, held(value <= -HAT_HELD)),
        ],
        Axis::LeftZ | Axis::RightZ | Axis::Unknown => vec![Input::Dropped],
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[buckminster_test_support::test]
    fn every_gilrs_button_but_c_z_and_unknown_maps_and_none_twice() {
        let all = [
            Button::South,
            Button::East,
            Button::North,
            Button::West,
            Button::C,
            Button::Z,
            Button::LeftTrigger,
            Button::LeftTrigger2,
            Button::RightTrigger,
            Button::RightTrigger2,
            Button::Select,
            Button::Start,
            Button::Mode,
            Button::LeftThumb,
            Button::RightThumb,
            Button::DPadUp,
            Button::DPadDown,
            Button::DPadLeft,
            Button::DPadRight,
            Button::Unknown,
        ];
        let mapped: Vec<GamepadButton> = all
            .iter()
            .filter_map(|button| button_from_gilrs(*button))
            .collect();
        assert_eq!(mapped.len(), GamepadButton::ALL.len());
        for button in GamepadButton::ALL {
            assert_eq!(
                mapped.iter().filter(|seen| **seen == button).count(),
                1,
                "{button:?}"
            );
        }
        assert_eq!(
            button_from_gilrs(Button::LeftTrigger2),
            Some(GamepadButton::TriggerLeft)
        );
        assert_eq!(
            button_from_gilrs(Button::LeftTrigger),
            Some(GamepadButton::BumperLeft)
        );
    }

    #[buckminster_test_support::test]
    fn stick_y_is_flipped_to_positive_down() {
        assert_eq!(
            inputs_from_axis(Axis::LeftStickY, 0.5),
            vec![Input::Axis(GamepadAxis::StickLeftY, -0.5)]
        );
        assert_eq!(
            inputs_from_axis(Axis::RightStickY, -1.0),
            vec![Input::Axis(GamepadAxis::StickRightY, 1.0)]
        );
        assert_eq!(
            inputs_from_axis(Axis::LeftStickX, 0.25),
            vec![Input::Axis(GamepadAxis::StickLeftX, 0.25)]
        );
    }

    #[buckminster_test_support::test]
    fn a_hat_d_pad_presses_and_releases_the_d_pad_buttons() {
        assert_eq!(
            inputs_from_axis(Axis::DPadX, -1.0),
            vec![
                Input::Button(GamepadButton::DpadLeft, 1.0),
                Input::Button(GamepadButton::DpadRight, 0.0)
            ]
        );
        assert_eq!(
            inputs_from_axis(Axis::DPadX, 0.0),
            vec![
                Input::Button(GamepadButton::DpadLeft, 0.0),
                Input::Button(GamepadButton::DpadRight, 0.0)
            ]
        );
        assert_eq!(
            inputs_from_axis(Axis::DPadY, 1.0),
            vec![
                Input::Button(GamepadButton::DpadUp, 1.0),
                Input::Button(GamepadButton::DpadDown, 0.0)
            ]
        );
    }

    #[buckminster_test_support::test]
    fn z_axes_and_unknown_drop() {
        for axis in [Axis::LeftZ, Axis::RightZ, Axis::Unknown] {
            assert_eq!(inputs_from_axis(axis, 0.7), vec![Input::Dropped]);
        }
    }
}

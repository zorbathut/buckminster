//! The pads' one path onto the wire: each host reports what its platform says about its pads to a [`GamepadTracker`] as it hears it (desktop, every transition gilrs reports; the web, every snapshot the page took) and calls [`GamepadTracker::pump`] once at the end of its pump with whether one of its windows has focus. The tracker pushes the `EventGamepad*` records, so the hosts agree by construction (ARCHITECTURE "Hosts behave alike").
//!
//! Its rules, each a record contract in lib.rs:
//! - a connection is numbered once and never again;
//! - every button's pressed state comes from its value through one hysteresis, whatever the platform thinks pressed is, and every press gets exactly one release;
//! - an axis is reported when it changed, once per pump, with its latest value: the platform's own, no deadzone;
//! - a pad's input reaches the wire only while one of the host's windows has focus, judged as it stands at the end of the pump, so focus moving between two of the host's windows changes nothing; a focus loss releases what's held (cancelled) and centres deflected axes, and a button held across a focus gain isn't pressed until it is pressed again, as keys behave, while axes report where they are;
//! - a button held when its pad connects is pressed, so the press that reveals a pad to a web page isn't lost;
//! - a pad its platform doesn't map onto the standard layout reports nothing but its connection and disconnection;
//! - nothing reaches the wire while the tracker is stopped.

use buckminster_core::event::EventQueue;
use buckminster_input::gamepad::{GamepadAxis, GamepadButton};

use crate::{
    EventGamepadAxis, EventGamepadButton, EventGamepadConnected, EventGamepadDisconnected,
};

// A button's value at or past this presses it, and below RELEASE_BELOW releases it. The gap keeps a trigger resting near the line from chattering. Every button goes through them, digital ones (0 or 1) trivially, so neither gilrs' nor a browser's own notion of pressed decides anything.
const PRESS_AT: f32 = 0.5;
const RELEASE_BELOW: f32 = 0.4;

const BUTTONS: usize = GamepadButton::ALL.len();
const AXES: usize = GamepadAxis::ALL.len();

// What a platform reported, kept in order until the pump, when the focus it applies under is known.
enum Report<P> {
    Connected {
        platform: P,
        name: String,
        vendor: u16,
        product: u16,
        mapped: bool,
    },
    Disconnected(P),
    Button(P, GamepadButton, f32),
    Axis(P, GamepadAxis, f32),
    Dropped(P, String),
}

/// One host's pads. `P` is the platform's own identity for a pad (gilrs' id, a browser's pad index), which the tracker maps to the wire's connection numbers.
pub struct GamepadTracker<P> {
    started: bool,
    // Whether one of the host's windows had focus at the end of the last pump.
    focused: bool,
    next_pad: u64,
    pads: Vec<Pad<P>>,
    reports: Vec<Report<P>>,
}

struct Pad<P> {
    platform: P,
    pad: u64,
    mapped: bool,
    buttons: [Button; BUTTONS],
    axes: [f32; AXES],
    reported_axes: [f32; AXES],
    // Inputs outside the vocabulary already logged for this pad, so each is logged once.
    dropped: Vec<String>,
}

#[derive(Clone, Copy, Default)]
struct Button {
    // The hysteresis's state: whether the platform's value says the button is down.
    down: bool,
    // Whether the wire was told it's down.
    reported: bool,
    // Down across a focus gain: not pressed until it comes up and goes down again.
    stale: bool,
}

impl<P> Default for GamepadTracker<P> {
    fn default() -> GamepadTracker<P> {
        GamepadTracker {
            started: false,
            focused: false,
            next_pad: 1,
            pads: Vec::new(),
            reports: Vec::new(),
        }
    }
}

impl<P: PartialEq> GamepadTracker<P> {
    /// Whether the gamepad module has started the host's pads.
    pub fn started(&self) -> bool {
        self.started
    }

    /// Starts reporting: the host then reports every pad already present as connected, and whatever follows.
    pub fn start(&mut self) {
        self.started = true;
    }

    /// Stops reporting and forgets every pad, with no records: the module that started it is shutting down. A later start numbers the pads still present afresh.
    pub fn stop(&mut self) {
        self.started = false;
        self.focused = false;
        self.pads.clear();
        self.reports.clear();
    }

    /// The platform's pad `platform` connected. `mapped` is whether the platform maps it onto the standard layout; an unmapped pad's buttons and axes are never reported.
    pub fn connected(&mut self, platform: P, name: &str, vendor: u16, product: u16, mapped: bool) {
        self.report(Report::Connected {
            platform,
            name: name.to_owned(),
            vendor,
            product,
            mapped,
        });
    }

    /// The platform's pad `platform` disconnected.
    pub fn disconnected(&mut self, platform: P) {
        self.report(Report::Disconnected(platform));
    }

    /// A button's value, from 0 (released) to 1 (fully pressed); a digital button's is 0 or 1. A trigger's value is also its axis.
    pub fn button(&mut self, platform: P, button: GamepadButton, value: f32) {
        self.report(Report::Button(platform, button, value));
    }

    /// An axis's value: a stick's from -1 to 1, positive right and down; a trigger's from 0 to 1.
    pub fn axis(&mut self, platform: P, axis: GamepadAxis, value: f32) {
        self.report(Report::Axis(platform, axis, value));
    }

    /// An input of `platform`'s outside the vocabulary (a button past the standard layout's, an axis it doesn't name) was dropped; logged once per pad and `what`, at Debug.
    pub fn dropped(&mut self, platform: P, what: &str) {
        self.report(Report::Dropped(platform, what.to_owned()));
    }

    /// Ends the host's pump: applies everything reported since the last, under `focused` (whether one of the host's windows has focus now), and pushes the records.
    pub fn pump(&mut self, events: &mut EventQueue, focused: bool) {
        let reports = std::mem::take(&mut self.reports);
        if !self.started {
            return;
        }
        let was_focused = self.focused;
        self.focused = focused;
        if was_focused && !focused {
            for pad in &mut self.pads {
                pad.release_all(events);
                pad.centre_axes(events);
            }
        } else if focused && !was_focused {
            for pad in &mut self.pads {
                for button in &mut pad.buttons {
                    button.stale = button.down;
                }
            }
        }
        for report in reports {
            self.apply(events, report);
        }
        if focused {
            for pad in &mut self.pads {
                pad.report_axes(events);
            }
        }
    }

    fn report(&mut self, report: Report<P>) {
        if self.started {
            self.reports.push(report);
        }
    }

    fn apply(&mut self, events: &mut EventQueue, report: Report<P>) {
        match report {
            Report::Connected {
                platform,
                name,
                vendor,
                product,
                mapped,
            } => {
                // A second connect of a pad the platform never disconnected: the first connection is over.
                self.disconnect(events, &platform);
                let pad = self.next_pad;
                self.next_pad += 1;
                events.push_tail(
                    &EventGamepadConnected {
                        pad,
                        vendor,
                        product,
                        mapped,
                    },
                    name.as_bytes(),
                );
                self.pads.push(Pad {
                    platform,
                    pad,
                    mapped,
                    buttons: [Button::default(); BUTTONS],
                    axes: [0.0; AXES],
                    reported_axes: [0.0; AXES],
                    dropped: Vec::new(),
                });
            }
            Report::Disconnected(platform) => self.disconnect(events, &platform),
            Report::Button(platform, button, value) => {
                let focused = self.focused;
                if let Some(pad) = self
                    .pads
                    .iter_mut()
                    .find(|pad| pad.platform == platform && pad.mapped)
                {
                    pad.button(events, button, value, focused);
                }
            }
            Report::Axis(platform, axis, value) => {
                if let Some(pad) = self
                    .pads
                    .iter_mut()
                    .find(|pad| pad.platform == platform && pad.mapped)
                {
                    pad.axes[axis as usize] = value;
                }
            }
            Report::Dropped(platform, what) => {
                if let Some(pad) = self.pads.iter_mut().find(|pad| pad.platform == platform)
                    && !pad.dropped.contains(&what)
                {
                    log::debug!(
                        "gamepad {}: dropped {what}, which the gamepad vocabulary doesn't name",
                        pad.pad
                    );
                    pad.dropped.push(what);
                }
            }
        }
    }

    fn disconnect(&mut self, events: &mut EventQueue, platform: &P) {
        let Some(index) = self.pads.iter().position(|pad| pad.platform == *platform) else {
            return;
        };
        let mut pad = self.pads.remove(index);
        pad.release_all(events);
        pad.centre_axes(events);
        events.push(&EventGamepadDisconnected { pad: pad.pad });
    }
}

impl<P> Pad<P> {
    fn button(
        &mut self,
        events: &mut EventQueue,
        button: GamepadButton,
        value: f32,
        focused: bool,
    ) {
        match button {
            GamepadButton::TriggerLeft => self.axes[GamepadAxis::TriggerLeft as usize] = value,
            GamepadButton::TriggerRight => self.axes[GamepadAxis::TriggerRight as usize] = value,
            _ => {}
        }
        let state = &mut self.buttons[button as usize];
        if !state.down && value >= PRESS_AT {
            state.down = true;
            if focused && !state.stale {
                state.reported = true;
                events.push(&EventGamepadButton {
                    pad: self.pad,
                    button,
                    pressed: true,
                    cancelled: false,
                });
            }
        } else if state.down && value < RELEASE_BELOW {
            state.down = false;
            state.stale = false;
            if state.reported {
                state.reported = false;
                events.push(&EventGamepadButton {
                    pad: self.pad,
                    button,
                    pressed: false,
                    cancelled: false,
                });
            }
        }
    }

    fn release_all(&mut self, events: &mut EventQueue) {
        for button in GamepadButton::ALL {
            let state = &mut self.buttons[button as usize];
            if state.reported {
                state.reported = false;
                events.push(&EventGamepadButton {
                    pad: self.pad,
                    button,
                    pressed: false,
                    cancelled: true,
                });
            }
        }
    }

    fn centre_axes(&mut self, events: &mut EventQueue) {
        for axis in GamepadAxis::ALL {
            if self.reported_axes[axis as usize] != 0.0 {
                self.reported_axes[axis as usize] = 0.0;
                events.push(&EventGamepadAxis {
                    pad: self.pad,
                    axis,
                    value: 0.0,
                });
            }
        }
    }

    fn report_axes(&mut self, events: &mut EventQueue) {
        for axis in GamepadAxis::ALL {
            let value = self.axes[axis as usize];
            if value != self.reported_axes[axis as usize] {
                self.reported_axes[axis as usize] = value;
                events.push(&EventGamepadAxis {
                    pad: self.pad,
                    axis,
                    value,
                });
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use buckminster_core::event::EventPayload;

    fn lines(events: &mut EventQueue) -> Vec<String> {
        let mut buf = vec![0u8; 1 << 16];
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
        assert!(payload.len() >= std::mem::size_of::<T>());
        unsafe { std::ptr::read_unaligned(payload.as_ptr().cast::<T>()) }
    }

    fn line(type_id: u64, payload: &[u8]) -> String {
        if type_id == EventGamepadConnected::TYPE_ID.raw() {
            let e: EventGamepadConnected = read(payload);
            let name =
                std::str::from_utf8(&payload[std::mem::size_of::<EventGamepadConnected>()..])
                    .unwrap();
            format!(
                "{} connected {name} {:04x}:{:04x} mapped={}",
                e.pad, e.vendor, e.product, e.mapped
            )
        } else if type_id == EventGamepadDisconnected::TYPE_ID.raw() {
            let e: EventGamepadDisconnected = read(payload);
            format!("{} disconnected", e.pad)
        } else if type_id == EventGamepadButton::TYPE_ID.raw() {
            let e: EventGamepadButton = read(payload);
            let state = if e.pressed { "down" } else { "up" };
            format!(
                "{} {:?} {state}{}",
                e.pad,
                e.button,
                if e.cancelled { " cancelled" } else { "" }
            )
        } else if type_id == EventGamepadAxis::TYPE_ID.raw() {
            let e: EventGamepadAxis = read(payload);
            format!("{} {:?} {}", e.pad, e.axis, e.value)
        } else {
            panic!("not a gamepad record: {type_id:#x}")
        }
    }

    // A started tracker with platform pad 7 connected and focus on, its connect already drained.
    fn connected() -> (GamepadTracker<u32>, EventQueue) {
        let mut events = EventQueue::new();
        let mut pads = GamepadTracker::<u32>::default();
        pads.start();
        pads.connected(7, "Pad", 0x045e, 0x028e, true);
        pads.pump(&mut events, true);
        assert_eq!(
            lines(&mut events),
            vec!["1 connected Pad 045e:028e mapped=true"]
        );
        (pads, events)
    }

    #[buckminster_test_support::test]
    fn every_press_gets_one_release_and_repeated_values_report_nothing() {
        let (mut pads, mut events) = connected();
        pads.button(7, GamepadButton::FaceSouth, 1.0);
        pads.button(7, GamepadButton::FaceSouth, 1.0);
        pads.button(7, GamepadButton::FaceSouth, 0.0);
        pads.button(7, GamepadButton::FaceSouth, 0.0);
        pads.pump(&mut events, true);
        assert_eq!(
            lines(&mut events),
            vec!["1 FaceSouth down", "1 FaceSouth up"]
        );
    }

    #[buckminster_test_support::test]
    fn the_hysteresis_decides_pressed_and_a_trigger_is_also_its_axis() {
        let (mut pads, mut events) = connected();
        // Up to the line, back below it but above the release, then past the line again: one press, no chatter.
        for value in [0.3, 0.5, 0.45, 0.6, 0.39, 0.0] {
            pads.button(7, GamepadButton::TriggerLeft, value);
        }
        pads.pump(&mut events, true);
        assert_eq!(
            lines(&mut events),
            vec!["1 TriggerLeft down", "1 TriggerLeft up"]
        );
        pads.button(7, GamepadButton::TriggerRight, 0.25);
        pads.pump(&mut events, true);
        assert_eq!(lines(&mut events), vec!["1 TriggerRight 0.25"]);
    }

    #[buckminster_test_support::test]
    fn axes_report_once_per_pump_with_their_latest_value_and_only_when_changed() {
        let (mut pads, mut events) = connected();
        pads.axis(7, GamepadAxis::StickLeftX, 0.1);
        pads.axis(7, GamepadAxis::StickLeftX, -0.75);
        pads.axis(7, GamepadAxis::StickLeftY, 0.0);
        pads.pump(&mut events, true);
        assert_eq!(lines(&mut events), vec!["1 StickLeftX -0.75"]);
        pads.axis(7, GamepadAxis::StickLeftX, -0.75);
        pads.pump(&mut events, true);
        assert_eq!(lines(&mut events), Vec::<String>::new());
    }

    #[buckminster_test_support::test]
    fn a_disconnect_releases_cancelled_and_centres_then_a_reconnect_is_a_new_pad() {
        let (mut pads, mut events) = connected();
        pads.button(7, GamepadButton::DpadUp, 1.0);
        pads.axis(7, GamepadAxis::StickRightY, 0.5);
        pads.pump(&mut events, true);
        pads.disconnected(7);
        pads.connected(7, "Pad", 0x045e, 0x028e, true);
        pads.pump(&mut events, true);
        assert_eq!(
            lines(&mut events),
            vec![
                "1 DpadUp down",
                "1 StickRightY 0.5",
                "1 DpadUp up cancelled",
                "1 StickRightY 0",
                "1 disconnected",
                "2 connected Pad 045e:028e mapped=true",
            ]
        );
    }

    #[buckminster_test_support::test]
    fn a_focus_loss_releases_and_centres_and_a_button_held_across_the_gain_waits_for_its_next_press()
     {
        let (mut pads, mut events) = connected();
        pads.button(7, GamepadButton::Start, 1.0);
        pads.button(7, GamepadButton::FaceEast, 1.0);
        pads.axis(7, GamepadAxis::StickLeftX, 1.0);
        pads.pump(&mut events, true);
        assert_eq!(
            lines(&mut events),
            vec!["1 Start down", "1 FaceEast down", "1 StickLeftX 1"]
        );
        // Unfocused, input changes the state but reaches nothing.
        pads.pump(&mut events, false);
        pads.button(7, GamepadButton::FaceEast, 0.0);
        pads.button(7, GamepadButton::FaceNorth, 1.0);
        pads.pump(&mut events, false);
        // The loss releases in vocabulary order, then centres.
        assert_eq!(
            lines(&mut events),
            vec![
                "1 FaceEast up cancelled",
                "1 Start up cancelled",
                "1 StickLeftX 0"
            ]
        );
        // Back in focus: Start and FaceNorth, held across the gain, wait; the stick reports where it is.
        pads.pump(&mut events, true);
        assert_eq!(lines(&mut events), vec!["1 StickLeftX 1"]);
        pads.button(7, GamepadButton::FaceNorth, 0.0);
        pads.button(7, GamepadButton::FaceNorth, 1.0);
        pads.pump(&mut events, true);
        assert_eq!(lines(&mut events), vec!["1 FaceNorth down"]);
    }

    #[buckminster_test_support::test]
    fn focus_moving_between_windows_within_a_pump_releases_nothing() {
        let (mut pads, mut events) = connected();
        pads.button(7, GamepadButton::BumperLeft, 1.0);
        pads.pump(&mut events, true);
        assert_eq!(lines(&mut events), vec!["1 BumperLeft down"]);
        // The host saw one window lose focus and another gain it, and ended the pump focused.
        pads.pump(&mut events, true);
        pads.button(7, GamepadButton::BumperLeft, 0.0);
        pads.pump(&mut events, true);
        assert_eq!(lines(&mut events), vec!["1 BumperLeft up"]);
    }

    #[buckminster_test_support::test]
    fn a_button_held_at_connect_is_pressed_even_as_focus_arrives() {
        let mut events = EventQueue::new();
        let mut pads = GamepadTracker::<u32>::default();
        pads.start();
        pads.connected(3, "Pad", 0, 0, true);
        pads.button(3, GamepadButton::FaceSouth, 1.0);
        pads.pump(&mut events, true);
        assert_eq!(
            lines(&mut events),
            vec!["1 connected Pad 0000:0000 mapped=true", "1 FaceSouth down"]
        );
    }

    #[buckminster_test_support::test]
    fn pads_connect_and_disconnect_unfocused_but_their_input_waits_for_focus() {
        let mut events = EventQueue::new();
        let mut pads = GamepadTracker::<u32>::default();
        pads.start();
        pads.connected(3, "Pad", 0, 0, true);
        pads.axis(3, GamepadAxis::StickLeftY, 0.5);
        pads.pump(&mut events, false);
        assert_eq!(
            lines(&mut events),
            vec!["1 connected Pad 0000:0000 mapped=true"]
        );
        pads.disconnected(3);
        pads.pump(&mut events, false);
        assert_eq!(lines(&mut events), vec!["1 disconnected"]);
    }

    #[buckminster_test_support::test]
    fn nothing_reaches_the_wire_while_stopped_and_a_restart_numbers_pads_afresh() {
        let (mut pads, mut events) = connected();
        pads.stop();
        pads.connected(8, "Other", 0, 0, false);
        pads.button(7, GamepadButton::FaceSouth, 1.0);
        pads.pump(&mut events, true);
        assert_eq!(lines(&mut events), Vec::<String>::new());
        pads.start();
        pads.connected(7, "Pad", 0x045e, 0x028e, true);
        pads.pump(&mut events, true);
        assert_eq!(
            lines(&mut events),
            vec!["2 connected Pad 045e:028e mapped=true"]
        );
    }

    #[buckminster_test_support::test]
    fn an_unmapped_pad_reports_its_connection_and_nothing_else() {
        let mut events = EventQueue::new();
        let mut pads = GamepadTracker::<u32>::default();
        pads.start();
        pads.connected(4, "Wheel", 0x046d, 0xc24f, false);
        pads.button(4, GamepadButton::FaceSouth, 1.0);
        pads.axis(4, GamepadAxis::StickLeftX, 0.5);
        pads.pump(&mut events, true);
        pads.disconnected(4);
        pads.pump(&mut events, true);
        assert_eq!(
            lines(&mut events),
            vec!["1 connected Wheel 046d:c24f mapped=false", "1 disconnected"]
        );
    }

    #[buckminster_test_support::test]
    fn a_press_in_the_pump_that_loses_focus_never_reaches_the_wire() {
        let (mut pads, mut events) = connected();
        pads.button(7, GamepadButton::FaceWest, 1.0);
        pads.pump(&mut events, false);
        assert_eq!(lines(&mut events), Vec::<String>::new());
        // Still down when focus returns: held across the gain, so it waits for its next press.
        pads.pump(&mut events, true);
        assert_eq!(lines(&mut events), Vec::<String>::new());
    }

    #[buckminster_test_support::test]
    fn a_trigger_held_across_a_focus_gain_reports_its_travel_but_not_its_press() {
        let (mut pads, mut events) = connected();
        pads.pump(&mut events, false);
        pads.button(7, GamepadButton::TriggerRight, 0.9);
        pads.pump(&mut events, false);
        pads.pump(&mut events, true);
        assert_eq!(lines(&mut events), vec!["1 TriggerRight 0.9"]);
    }

    #[buckminster_test_support::test]
    fn a_second_connect_of_a_live_pad_ends_its_first_connection() {
        let (mut pads, mut events) = connected();
        pads.button(7, GamepadButton::Guide, 1.0);
        pads.connected(7, "Pad", 0x045e, 0x028e, true);
        pads.pump(&mut events, true);
        assert_eq!(
            lines(&mut events),
            vec![
                "1 Guide down",
                "1 Guide up cancelled",
                "1 disconnected",
                "2 connected Pad 045e:028e mapped=true"
            ]
        );
    }
}

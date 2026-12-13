//! The web host's pads: what the page samples from the browser's Gamepad API (`navigator.getGamepads()`), turned into reports for the shared tracker. Pure parsing over the page's numbers, so it builds and is tested natively; host-web feeds it.
//!
//! The page samples on its animation frames while the pads are started, reporting each pad present as a snapshot (its index, id, mapping and every button's and axis's value) and each index that emptied. A pad's identity on the page is its index, which the browser reuses, so an index whose id changed is a new pad. A browser shows no pad until a button is pressed or a stick moved on it (its privacy rule), and updates none in a hidden page.

use buckminster_core::event::EventQueue;
use buckminster_input::gamepad::{GamepadAxis, GamepadButton};

use crate::tracker::GamepadTracker;

/// The pads one web platform instance has heard of.
#[derive(Default)]
pub struct WebPads {
    tracker: GamepadTracker<u32>,
    // The id each live index carries, to tell a reused index from the same pad.
    known: Vec<(u32, String)>,
}

impl WebPads {
    pub fn start(&mut self) {
        self.tracker.start();
    }

    pub fn stop(&mut self) {
        self.tracker.stop();
        self.known.clear();
    }

    /// The page saw the pad at `index`: its `id` and `mapping` as the browser gives them, and the value of every button (0 to 1) and axis (-1 to 1, positive right and down) it reports.
    pub fn snapshot(&mut self, index: u32, id: &str, mapping: &str, buttons: &[f32], axes: &[f32]) {
        if !self.tracker.started() {
            return;
        }
        match self.known.iter().position(|(known, _)| *known == index) {
            Some(at) if self.known[at].1 == id => {}
            Some(at) => {
                self.tracker.disconnected(index);
                self.known[at].1 = id.to_owned();
                self.connect(index, id, mapping);
            }
            None => {
                self.known.push((index, id.to_owned()));
                self.connect(index, id, mapping);
            }
        }
        if mapping != "standard" {
            return;
        }
        for (at, value) in buttons.iter().enumerate() {
            match GamepadButton::from_index(at) {
                Some(button) => self.tracker.button(index, button, *value),
                None => self.tracker.dropped(index, &format!("button {at}")),
            }
        }
        for (at, value) in axes.iter().enumerate() {
            match GamepadAxis::from_stick_index(at) {
                Some(axis) => self.tracker.axis(index, axis, *value),
                None => self.tracker.dropped(index, &format!("axis {at}")),
            }
        }
    }

    /// The page saw no pad at `index`, which held one.
    pub fn gone(&mut self, index: u32) {
        if let Some(at) = self.known.iter().position(|(known, _)| *known == index) {
            self.known.remove(at);
            self.tracker.disconnected(index);
        }
    }

    /// Ends the host's pump; see [`GamepadTracker::pump`].
    pub fn pump(&mut self, events: &mut EventQueue, focused: bool) {
        self.tracker.pump(events, focused);
    }

    fn connect(&mut self, index: u32, id: &str, mapping: &str) {
        let (name, vendor, product) = parse_id(id);
        self.tracker
            .connected(index, &name, vendor, product, mapping == "standard");
    }
}

/// A browser's pad id split into the pad's name and its USB vendor and product ids (0 where the id has none). Chrome writes `Name (STANDARD GAMEPAD Vendor: 045e Product: 028e)`, without `STANDARD GAMEPAD ` for an unmapped pad, and `Name (XInput STANDARD GAMEPAD)` or `Name (STANDARD GAMEPAD)` where it knows no ids; Firefox writes `045e-028e-Name`, unpadded (`54c-5c4-Name`) on macOS. Anything else is all name.
pub fn parse_id(id: &str) -> (String, u16, u16) {
    if let Some(open) = id.rfind(" (")
        && let Some(inner) = id[open + 2..].strip_suffix(')')
    {
        let name = id[..open].to_owned();
        let inner = inner.strip_prefix("STANDARD GAMEPAD ").unwrap_or(inner);
        if let Some(rest) = inner.strip_prefix("Vendor: ")
            && let Some((vendor, product)) = rest.split_once(" Product: ")
            && let (Ok(vendor), Ok(product)) = (
                u16::from_str_radix(vendor, 16),
                u16::from_str_radix(product, 16),
            )
        {
            return (name, vendor, product);
        }
        if inner.ends_with("STANDARD GAMEPAD") {
            return (name, 0, 0);
        }
    }
    let mut parts = id.splitn(3, '-');
    if let (Some(vendor), Some(product), Some(name)) = (parts.next(), parts.next(), parts.next())
        && (1..=4).contains(&vendor.len())
        && (1..=4).contains(&product.len())
        && let (Ok(vendor), Ok(product)) = (
            u16::from_str_radix(vendor, 16),
            u16::from_str_radix(product, 16),
        )
    {
        return (name.to_owned(), vendor, product);
    }
    (id.to_owned(), 0, 0)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{
        EventGamepadAxis, EventGamepadButton, EventGamepadConnected, EventGamepadDisconnected,
    };
    use buckminster_core::event::EventPayload;

    fn lines(events: &mut EventQueue) -> Vec<String> {
        let mut buf = vec![0u8; 1 << 16];
        let (written, _) = events.poll(&mut buf);
        let mut lines = Vec::new();
        let mut at = 0;
        while at < written as usize {
            let type_id = u64::from_ne_bytes(buf[at..at + 8].try_into().unwrap());
            let size = u32::from_ne_bytes(buf[at + 8..at + 12].try_into().unwrap()) as usize;
            let payload = &buf[at + 12..at + 12 + size];
            lines.push(if type_id == EventGamepadConnected::TYPE_ID.raw() {
                let e: EventGamepadConnected = read(payload);
                let name =
                    std::str::from_utf8(&payload[std::mem::size_of::<EventGamepadConnected>()..])
                        .unwrap();
                format!(
                    "{} connected {name} {:04x}:{:04x} mapped={}",
                    e.pad, e.vendor, e.product, e.mapped
                )
            } else if type_id == EventGamepadDisconnected::TYPE_ID.raw() {
                format!(
                    "{} disconnected",
                    read::<EventGamepadDisconnected>(payload).pad
                )
            } else if type_id == EventGamepadButton::TYPE_ID.raw() {
                let e: EventGamepadButton = read(payload);
                format!(
                    "{} {:?} {}",
                    e.pad,
                    e.button,
                    if e.pressed { "down" } else { "up" }
                )
            } else if type_id == EventGamepadAxis::TYPE_ID.raw() {
                let e: EventGamepadAxis = read(payload);
                format!("{} {:?} {}", e.pad, e.axis, e.value)
            } else {
                panic!("not a gamepad record: {type_id:#x}")
            });
            at += 12 + size;
        }
        lines
    }

    fn read<T: EventPayload>(payload: &[u8]) -> T {
        unsafe { std::ptr::read_unaligned(payload.as_ptr().cast::<T>()) }
    }

    const CHROME: &str = "Xbox 360 Controller (STANDARD GAMEPAD Vendor: 045e Product: 028e)";

    fn buttons(pressed: &[usize]) -> Vec<f32> {
        (0..17)
            .map(|at| if pressed.contains(&at) { 1.0 } else { 0.0 })
            .collect()
    }

    #[buckminster_test_support::test]
    fn ids_split_into_name_vendor_and_product_in_both_browsers_forms() {
        assert_eq!(
            parse_id(CHROME),
            ("Xbox 360 Controller".to_owned(), 0x045e, 0x028e)
        );
        assert_eq!(
            parse_id("Odd Pad (Vendor: 1234 Product: abcd)"),
            ("Odd Pad".to_owned(), 0x1234, 0xabcd)
        );
        assert_eq!(
            parse_id("Xbox 360 Controller (XInput STANDARD GAMEPAD)"),
            ("Xbox 360 Controller".to_owned(), 0, 0)
        );
        assert_eq!(
            parse_id("045e-028e-Microsoft X-Box 360 pad"),
            ("Microsoft X-Box 360 pad".to_owned(), 0x045e, 0x028e)
        );
        assert_eq!(
            parse_id("54c-5c4-Wireless Controller"),
            ("Wireless Controller".to_owned(), 0x054c, 0x05c4)
        );
        assert_eq!(
            parse_id("Android Pad (STANDARD GAMEPAD)"),
            ("Android Pad".to_owned(), 0, 0)
        );
        assert_eq!(
            parse_id("Some Pad (wired)"),
            ("Some Pad (wired)".to_owned(), 0, 0)
        );
        assert_eq!(parse_id("plain"), ("plain".to_owned(), 0, 0));
    }

    #[buckminster_test_support::test]
    fn a_standard_snapshot_connects_the_pad_and_reports_its_buttons_and_sticks() {
        let mut pads = WebPads::default();
        let mut events = EventQueue::new();
        pads.start();
        // The revealing press: held as the pad first appears.
        pads.snapshot(0, CHROME, "standard", &buttons(&[0]), &[0.0, 0.5, 0.0, 0.0]);
        pads.pump(&mut events, true);
        assert_eq!(
            lines(&mut events),
            vec![
                "1 connected Xbox 360 Controller 045e:028e mapped=true",
                "1 FaceSouth down",
                "1 StickLeftY 0.5"
            ]
        );
        let mut trigger = buttons(&[]);
        trigger[7] = 0.75;
        pads.snapshot(0, CHROME, "standard", &trigger, &[0.0, 0.5, 0.0, 0.0]);
        pads.pump(&mut events, true);
        assert_eq!(
            lines(&mut events),
            vec![
                "1 FaceSouth up",
                "1 TriggerRight down",
                "1 TriggerRight 0.75"
            ]
        );
    }

    #[buckminster_test_support::test]
    fn an_unmapped_pad_connects_with_no_inputs_and_inputs_past_the_layout_drop() {
        let mut pads = WebPads::default();
        let mut events = EventQueue::new();
        pads.start();
        pads.snapshot(
            0,
            "Wheel (Vendor: 046d Product: c24f)",
            "",
            &[1.0, 1.0],
            &[0.3],
        );
        let mut extra = buttons(&[17]);
        extra.push(1.0);
        pads.snapshot(1, CHROME, "standard", &extra, &[0.0, 0.0, 0.0, 0.0, 0.9]);
        pads.pump(&mut events, true);
        assert_eq!(
            lines(&mut events),
            vec![
                "1 connected Wheel 046d:c24f mapped=false",
                "2 connected Xbox 360 Controller 045e:028e mapped=true"
            ]
        );
    }

    #[buckminster_test_support::test]
    fn an_emptied_or_reused_index_ends_the_old_pad() {
        let mut pads = WebPads::default();
        let mut events = EventQueue::new();
        pads.start();
        pads.snapshot(0, CHROME, "standard", &buttons(&[]), &[0.0; 4]);
        pads.snapshot(
            0,
            "045e-0b12-Xbox Series Pad",
            "standard",
            &buttons(&[]),
            &[0.0; 4],
        );
        pads.gone(0);
        pads.gone(0);
        pads.pump(&mut events, true);
        assert_eq!(
            lines(&mut events),
            vec![
                "1 connected Xbox 360 Controller 045e:028e mapped=true",
                "1 disconnected",
                "2 connected Xbox Series Pad 045e:0b12 mapped=true",
                "2 disconnected",
            ]
        );
    }

    #[buckminster_test_support::test]
    fn snapshots_before_the_start_are_ignored() {
        let mut pads = WebPads::default();
        let mut events = EventQueue::new();
        pads.snapshot(0, CHROME, "standard", &buttons(&[0]), &[0.0; 4]);
        pads.start();
        pads.pump(&mut events, true);
        assert_eq!(lines(&mut events), Vec::<String>::new());
    }
}

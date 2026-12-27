//! The mouse's one path onto the wire: every host feeds its platform's raw mouse reports to a [`MouseTracker`], which keeps what the records' contracts need (the last position, whether the mouse is inside, the buttons held) and pushes `EventMouse*` records, so the hosts agree by construction (ARCHITECTURE "Hosts behave alike").
//!
//! Its rules, each a record contract in lib.rs: every press gets exactly one release, in its window; while a button is held the window keeps the mouse, inside and moving, wherever it goes (X11's implicit grab, the web's pointer capture); a move outside with no button held is remembered but not reported (winit reports the pointer's position on every focus gain, wherever it is); a press or wheel turn needs a position to report, and one arriving before any (and, for a wheel turn, without one of its own) is dropped with a warning rather than reported at a made-up origin.

use buckminster_core::event::EventQueue;
use buckminster_core::ffi::Flags;
use buckminster_core::rid::Rid;
use buckminster_input::{KeyModifiers, MouseButton};

use crate::handle::Window;
use crate::held::HeldInWindows;
use crate::{EventMouseButton, EventMouseInsideChanged, EventMouseMoved, EventMouseWheel};

/// How many CSS (logical) pixels of a pixel-measured wheel delta make a notch: Chrome's delta for one notch on Linux, at device pixel ratios 1 and 2 alike (measured under the web smoke's Xvfb). Another browser's or OS's notch, and any touchpad's, is this guess. A platform measuring in physical pixels divides by its scale factor first.
pub const PIXELS_PER_NOTCH: f32 = 120.0;

/// One host's mouse state across its windows. `B` is the platform's own button identity, so two buttons the vocabulary can't name still pair their presses and releases apart.
pub struct MouseTracker<B> {
    windows: Vec<MouseWindow>,
    held: HeldInWindows<B, MouseButton>,
}

struct MouseWindow {
    window: Rid<Window>,
    // None until the platform first reports where the mouse is.
    position: Option<(f32, f32)>,
    // The platform's own crossing state; the reported state is this or a held button.
    over: bool,
    reported_inside: bool,
}

impl<B> Default for MouseTracker<B> {
    fn default() -> MouseTracker<B> {
        MouseTracker {
            windows: Vec::new(),
            held: HeldInWindows::default(),
        }
    }
}

impl<B: PartialEq> MouseTracker<B> {
    /// The windows a button is held in.
    pub fn windows_held(&self) -> Vec<Rid<Window>> {
        self.held.windows()
    }

    /// The mouse moved to (`x`, `y`) device pixels in `window`'s client area. Reported while the mouse is inside or a button is held; a report of the position already known reports nothing.
    pub fn moved(
        &mut self,
        events: &mut EventQueue,
        window: Rid<Window>,
        x: f32,
        y: f32,
        modifiers: Flags<KeyModifiers>,
    ) {
        let state = self.state(window);
        if state.position == Some((x, y)) {
            return;
        }
        state.position = Some((x, y));
        if state.reported_inside {
            events.push(&EventMouseMoved {
                window,
                x,
                y,
                modifiers,
            });
        }
    }

    /// The platform says the mouse entered (`over`) or left `window`.
    pub fn crossed(&mut self, events: &mut EventQueue, window: Rid<Window>, over: bool) {
        self.state(window).over = over;
        self.report_inside(events, window);
    }

    /// A button went down or up in `window`, at the last position the platform reported. `platform` is the button's platform identity and `button` its name.
    pub fn button(
        &mut self,
        events: &mut EventQueue,
        window: Rid<Window>,
        platform: B,
        button: MouseButton,
        pressed: bool,
        modifiers: Flags<KeyModifiers>,
    ) {
        let Some((x, y)) = self.state(window).position else {
            log::warn!(
                "mouse button {button:?} {} in window {:#x} before any position was reported; dropped",
                if pressed { "press" } else { "release" },
                window.raw()
            );
            return;
        };
        let button = if pressed {
            if !self.held.press(window, platform, button) {
                // A duplicate press: the platform repeated one, or it went down while another device held it.
                return;
            }
            // The press makes the mouse inside, if the platform's enter hasn't yet.
            self.report_inside(events, window);
            button
        } else {
            match self.held.release(window, &platform) {
                Some(button) => button,
                // Expected: a focus loss or a cancel already released it, or it went down before this window had the mouse.
                None => return,
            }
        };
        events.push(&EventMouseButton {
            window,
            button,
            pressed,
            cancelled: false,
            x,
            y,
            modifiers,
        });
        if !pressed {
            self.report_inside(events, window);
        }
    }

    /// The wheel turned in `window` by (`delta_x`, `delta_y`) notches, signed as `EventMouseWheel` documents, at the last position the platform reported, or at `fallback`, the wheel event's own position where the platform gives one, when it has reported none yet.
    pub fn wheel(
        &mut self,
        events: &mut EventQueue,
        window: Rid<Window>,
        delta_x: f32,
        delta_y: f32,
        fallback: Option<(f32, f32)>,
        modifiers: Flags<KeyModifiers>,
    ) {
        let Some((x, y)) = self.state(window).position.or(fallback) else {
            log::warn!(
                "mouse wheel in window {:#x} before any position was reported; dropped",
                window.raw()
            );
            return;
        };
        events.push(&EventMouseWheel {
            window,
            delta_x,
            delta_y,
            x,
            y,
            modifiers,
        });
    }

    /// Releases every button still held in `window`, cancelled, at its last position with no modifiers: the platform will never report their releases (the window lost focus, or the browser cancelled the pointer).
    pub fn release_all(&mut self, events: &mut EventQueue, window: Rid<Window>) {
        let released = self.held.release_window(window);
        if released.is_empty() {
            return;
        }
        // A button is only ever held at a known position.
        let (x, y) = self
            .state(window)
            .position
            .expect("a held button implies a known position");
        for (_, button) in released {
            events.push(&EventMouseButton {
                window,
                button,
                pressed: false,
                cancelled: true,
                x,
                y,
                modifiers: Flags::empty(),
            });
        }
        self.report_inside(events, window);
    }

    /// Forgets a destroyed window, reporting nothing for it.
    pub fn forget(&mut self, window: Rid<Window>) {
        self.windows.retain(|state| state.window != window);
        self.held.release_window(window);
    }

    fn report_inside(&mut self, events: &mut EventQueue, window: Rid<Window>) {
        let held = self.held.any_in(window);
        let state = self.state(window);
        let inside = state.over || held;
        if inside != state.reported_inside {
            state.reported_inside = inside;
            events.push(&EventMouseInsideChanged { window, inside });
        }
    }

    fn state(&mut self, window: Rid<Window>) -> &mut MouseWindow {
        let index = match self.windows.iter().position(|state| state.window == window) {
            Some(index) => index,
            None => {
                self.windows.push(MouseWindow {
                    window,
                    position: None,
                    over: false,
                    reported_inside: false,
                });
                self.windows.len() - 1
            }
        };
        &mut self.windows[index]
    }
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
            let payload = &buf[at + 12..at + 12 + size];
            lines.push(line(type_id, payload));
            at += 12 + size;
        }
        lines
    }

    fn read<T: EventPayload>(payload: &[u8]) -> T {
        assert_eq!(payload.len(), std::mem::size_of::<T>());
        unsafe { std::ptr::read_unaligned(payload.as_ptr().cast::<T>()) }
    }

    fn line(type_id: u64, payload: &[u8]) -> String {
        if type_id == EventMouseMoved::TYPE_ID.raw() {
            let e: EventMouseMoved = read(payload);
            format!("{} move {} {}", e.window.raw(), e.x, e.y)
        } else if type_id == EventMouseButton::TYPE_ID.raw() {
            let e: EventMouseButton = read(payload);
            let state = if e.pressed { "down" } else { "up" };
            format!(
                "{} {:?} {state} {} {} {}{}",
                e.window.raw(),
                e.button,
                e.x,
                e.y,
                e.modifiers.bits(),
                if e.cancelled { " cancelled" } else { "" }
            )
        } else if type_id == EventMouseWheel::TYPE_ID.raw() {
            let e: EventMouseWheel = read(payload);
            format!(
                "{} wheel {} {} at {} {}",
                e.window.raw(),
                e.delta_x,
                e.delta_y,
                e.x,
                e.y
            )
        } else if type_id == EventMouseInsideChanged::TYPE_ID.raw() {
            let e: EventMouseInsideChanged = read(payload);
            format!("{} inside {}", e.window.raw(), e.inside)
        } else {
            panic!("not a mouse record: {type_id:#x}")
        }
    }

    fn window(raw: u64) -> Rid<Window> {
        Rid::from_raw(raw)
    }

    #[buckminster_test_support::test]
    fn enter_precedes_the_moves_and_a_repeated_position_reports_nothing() {
        let mut events = EventQueue::new();
        let mut mouse = MouseTracker::<u16>::default();
        mouse.crossed(&mut events, window(1), true);
        mouse.moved(&mut events, window(1), 10.0, 20.0, NONE);
        mouse.moved(&mut events, window(1), 10.0, 20.0, NONE);
        mouse.moved(&mut events, window(1), 11.5, 20.0, NONE);
        mouse.crossed(&mut events, window(1), false);
        assert_eq!(
            lines(&mut events),
            vec![
                "1 inside true",
                "1 move 10 20",
                "1 move 11.5 20",
                "1 inside false"
            ]
        );
    }

    #[buckminster_test_support::test]
    fn a_move_outside_with_nothing_held_is_remembered_but_not_reported() {
        let mut events = EventQueue::new();
        let mut mouse = MouseTracker::<u16>::default();
        // winit's focus-gain report of a pointer elsewhere on the screen.
        mouse.moved(&mut events, window(1), -40.0, 900.0, NONE);
        assert_eq!(lines(&mut events), Vec::<String>::new());
        // Entering reports no move for it: the platform's next report is where the mouse came in.
        mouse.crossed(&mut events, window(1), true);
        mouse.moved(&mut events, window(1), 0.0, 30.0, NONE);
        assert_eq!(lines(&mut events), vec!["1 inside true", "1 move 0 30"]);
    }

    #[buckminster_test_support::test]
    fn each_press_gets_one_release_and_strays_are_dropped() {
        let mut events = EventQueue::new();
        let mut mouse = MouseTracker::<u16>::default();
        let shift = Flags::from(KeyModifiers::Shift);
        mouse.crossed(&mut events, window(1), true);
        mouse.moved(&mut events, window(1), 5.0, 6.0, NONE);
        mouse.button(&mut events, window(1), 1, MouseButton::Left, true, shift);
        mouse.button(&mut events, window(1), 1, MouseButton::Left, true, shift);
        mouse.button(&mut events, window(1), 3, MouseButton::Right, false, NONE);
        mouse.button(&mut events, window(1), 1, MouseButton::Left, false, NONE);
        mouse.button(&mut events, window(1), 1, MouseButton::Left, false, NONE);
        assert_eq!(
            lines(&mut events),
            vec![
                "1 inside true",
                "1 move 5 6",
                "1 Left down 5 6 1",
                "1 Left up 5 6 0",
            ]
        );
    }

    #[buckminster_test_support::test]
    fn unnamed_buttons_pair_by_their_platform_identity() {
        let mut events = EventQueue::new();
        let mut mouse = MouseTracker::<u16>::default();
        mouse.crossed(&mut events, window(1), true);
        mouse.moved(&mut events, window(1), 1.0, 1.0, NONE);
        mouse.button(
            &mut events,
            window(1),
            10,
            MouseButton::Unidentified,
            true,
            NONE,
        );
        mouse.button(
            &mut events,
            window(1),
            11,
            MouseButton::Unidentified,
            true,
            NONE,
        );
        mouse.button(
            &mut events,
            window(1),
            10,
            MouseButton::Unidentified,
            false,
            NONE,
        );
        mouse.button(
            &mut events,
            window(1),
            11,
            MouseButton::Unidentified,
            false,
            NONE,
        );
        let buttons: Vec<String> = lines(&mut events)
            .into_iter()
            .filter(|line| line.contains("Unidentified"))
            .collect();
        assert_eq!(buttons.len(), 4, "{buttons:?}");
    }

    #[buckminster_test_support::test]
    fn a_held_button_keeps_the_mouse_inside_until_its_release() {
        let mut events = EventQueue::new();
        let mut mouse = MouseTracker::<u16>::default();
        mouse.crossed(&mut events, window(1), true);
        mouse.moved(&mut events, window(1), 50.0, 50.0, NONE);
        mouse.button(&mut events, window(1), 1, MouseButton::Left, true, NONE);
        // Dragged out: the platform says it left, and moves keep coming from outside.
        mouse.crossed(&mut events, window(1), false);
        mouse.moved(&mut events, window(1), -10.0, 50.0, NONE);
        mouse.button(&mut events, window(1), 1, MouseButton::Left, false, NONE);
        mouse.moved(&mut events, window(1), -20.0, 50.0, NONE);
        assert_eq!(
            lines(&mut events),
            vec![
                "1 inside true",
                "1 move 50 50",
                "1 Left down 50 50 0",
                "1 move -10 50",
                "1 Left up -10 50 0",
                "1 inside false",
            ]
        );
    }

    #[buckminster_test_support::test]
    fn releasing_a_window_releases_only_its_buttons_at_its_last_position() {
        let mut events = EventQueue::new();
        let mut mouse = MouseTracker::<u16>::default();
        let shift = Flags::from(KeyModifiers::Shift);
        for (raw, x) in [(1, 10.0), (2, 20.0)] {
            mouse.crossed(&mut events, window(raw), true);
            mouse.moved(&mut events, window(raw), x, x, NONE);
            mouse.button(&mut events, window(raw), 1, MouseButton::Left, true, shift);
        }
        mouse.button(&mut events, window(1), 2, MouseButton::Middle, true, shift);
        mouse.crossed(&mut events, window(1), false);
        lines(&mut events);
        mouse.release_all(&mut events, window(1));
        assert_eq!(
            lines(&mut events),
            vec![
                "1 Left up 10 10 0 cancelled",
                "1 Middle up 10 10 0 cancelled",
                "1 inside false"
            ]
        );
        // The platform's own late release pairs with nothing now.
        mouse.button(&mut events, window(1), 1, MouseButton::Left, false, NONE);
        mouse.button(&mut events, window(2), 1, MouseButton::Left, false, NONE);
        assert_eq!(lines(&mut events), vec!["2 Left up 20 20 0"]);
    }

    #[buckminster_test_support::test]
    fn a_press_or_wheel_before_any_position_is_dropped_with_a_warning() {
        log.expect(log::Level::Warn, |record| {
            record.message.contains("mouse button Left press")
        });
        log.expect(log::Level::Warn, |record| {
            record.message.contains("mouse wheel")
        });
        let mut events = EventQueue::new();
        let mut mouse = MouseTracker::<u16>::default();
        mouse.crossed(&mut events, window(1), true);
        mouse.button(&mut events, window(1), 1, MouseButton::Left, true, NONE);
        mouse.wheel(&mut events, window(1), 0.0, 1.0, None, NONE);
        assert_eq!(lines(&mut events), vec!["1 inside true"]);
    }

    #[buckminster_test_support::test]
    fn a_wheel_turn_before_any_position_takes_its_own() {
        let mut events = EventQueue::new();
        let mut mouse = MouseTracker::<u16>::default();
        mouse.crossed(&mut events, window(1), true);
        mouse.wheel(&mut events, window(1), 0.0, 1.0, Some((3.0, 4.0)), NONE);
        mouse.moved(&mut events, window(1), 5.0, 6.0, NONE);
        mouse.wheel(&mut events, window(1), 0.0, 1.0, Some((3.0, 4.0)), NONE);
        assert_eq!(
            lines(&mut events),
            vec![
                "1 inside true",
                "1 wheel 0 1 at 3 4",
                "1 move 5 6",
                "1 wheel 0 1 at 5 6"
            ]
        );
    }

    #[buckminster_test_support::test]
    fn a_forgotten_window_starts_over() {
        let mut events = EventQueue::new();
        let mut mouse = MouseTracker::<u16>::default();
        mouse.crossed(&mut events, window(1), true);
        mouse.moved(&mut events, window(1), 1.0, 1.0, NONE);
        mouse.button(&mut events, window(1), 1, MouseButton::Left, true, NONE);
        lines(&mut events);
        mouse.forget(window(1));
        mouse.crossed(&mut events, window(1), true);
        assert_eq!(lines(&mut events), vec!["1 inside true"]);
    }
}

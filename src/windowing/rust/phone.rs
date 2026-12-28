//! A phone's app as the engine sees it, its one window, focus, touch and suspension: a phone host's reports, turned into the shared windowing vocabulary, so the phone hosts agree by construction (ARCHITECTURE "What a phone's host must do"). The native side, and what the window draws through, are each host's own.

use buckminster_core::event::EventQueue;
use buckminster_core::ffi::{FfiCode, FfiError, Flags};
use buckminster_core::rid::{Rid, RidAllocator};
use buckminster_input::keycode::KeyCode;
use buckminster_input::{KeyModifiers, MouseButton, TouchPhase};

use crate::EventWindowBackRequested;
use crate::handle::Window;
use crate::input::WindowInput;
use crate::metrics::{Insets, WindowMetrics};

/// What the platform says of the app's screen: its size in physical pixels, its display scale, and what the system may cover of it.
#[derive(Clone, Copy, PartialEq, Debug)]
pub struct Layout {
    pub width: u32,
    pub height: u32,
    pub scale: f32,
    pub safe_area: Insets,
}

/// A finger's contact as the platform reports it: `id` tells it from the others down at once, and its position is in physical pixels.
#[derive(Clone, Copy)]
pub struct Touch<C> {
    pub id: C,
    pub x: f32,
    pub y: f32,
}

/// A key a keyboard reported: what [`crate::keys::KeyTracker::key`] takes of it, `modifiers` as the platform says, before the key or after, and `modifier` the one the key sets.
pub struct KeyReport<K> {
    pub key: K,
    pub keycode: KeyCode,
    pub character: u32,
    pub modifier: Option<KeyModifiers>,
    pub pressed: bool,
    pub repeat: bool,
    pub modifiers: Flags<KeyModifiers>,
}

/// `K`, `B` and `C` are the platform's identities of a key, a mouse button and a touch contact, as [`WindowInput`]'s are.
pub struct PhoneApp<K, B, C> {
    windows: RidAllocator<Window, ()>,
    open: Option<Rid<Window>>,
    events: EventQueue,
    metrics: WindowMetrics,
    input: WindowInput<K, B, C>,
    // The last one the platform gave, for a window opened while it shows none. None before the first.
    layout: Option<Layout>,
    // Whether the app is the one in use, which is its window's focus: a window opened later starts with it.
    active: bool,
}

impl<K: PartialEq, B: PartialEq, C: PartialEq> PhoneApp<K, B, C> {
    /// `windows` names the host's window handles in error messages, as RidAllocator::new takes it.
    pub fn new(windows: &'static str) -> PhoneApp<K, B, C> {
        PhoneApp {
            windows: RidAllocator::new(windows),
            open: None,
            events: EventQueue::new(),
            metrics: WindowMetrics::default(),
            input: WindowInput::default(),
            layout: None,
            active: false,
        }
    }

    /// Opens the app's window, which fills what the system gives the app whatever size the game asked for. One at a time: a phone shows one. `call` names the host's call in the error.
    pub fn window_open(&mut self, call: &str) -> Result<(Rid<Window>, Layout), FfiError> {
        if self.open.is_some() {
            return Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!(
                    "{call}: the app's window is already open, and a phone's app has only one; close it first"
                ),
            ));
        }
        let Some(layout) = self.layout else {
            return Err(FfiError::new(
                FfiCode::External,
                format!("{call}: the app was never shown, so it has no size to give a window"),
            ));
        };
        let window = self.windows.insert(());
        self.open = Some(window);
        self.metrics.created(
            window,
            layout.width,
            layout.height,
            layout.scale,
            layout.safe_area,
        );
        if self.active {
            self.input.focus_changed(&mut self.events, window, true);
        }
        Ok((window, layout))
    }

    pub fn window_close(&mut self, window: Rid<Window>, call: &str) -> Result<(), FfiError> {
        self.window_check(window, call)?;
        self.windows
            .remove(window)
            .expect("the open window is in its allocator");
        self.open = None;
        self.metrics.forget(window);
        self.input.forget(window);
        Ok(())
    }

    /// Refuses a handle that isn't the open window's.
    pub fn window_check(&self, window: Rid<Window>, call: &str) -> Result<(), FfiError> {
        match self.windows.try_get(window) {
            Ok(()) => Ok(()),
            Err(why) => Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!("{call}: invalid handle {:#x}: {why}", window.raw()),
            )),
        }
    }

    pub fn laid_out(&mut self, layout: Layout) {
        self.layout = Some(layout);
        let Some(window) = self.open else {
            return;
        };
        self.metrics
            .scale_changed(&mut self.events, window, layout.scale);
        self.metrics
            .safe_area_changed(&mut self.events, window, layout.safe_area);
        self.metrics
            .resized(&mut self.events, window, layout.width, layout.height);
    }

    /// The app became the one in use, or something else did: another app, or the system over it.
    pub fn active(&mut self, active: bool) {
        if self.active == active {
            return;
        }
        self.active = active;
        if let Some(window) = self.open {
            self.input.focus_changed(&mut self.events, window, active);
        }
    }

    // The window that gets the user's input: none while something else is the one in use, whose input a platform may still report. What was held went with the focus, and anything let in now would be held into its return.
    fn window_in_use(&self) -> Option<Rid<Window>> {
        self.open.filter(|_| self.active)
    }

    pub fn key(&mut self, report: KeyReport<K>)
    where
        K: Clone,
    {
        let Some(window) = self.window_in_use() else {
            return;
        };
        let modifiers = self.input.modifier_keys_held.modifiers_for_event(
            report.modifiers,
            report.key.clone(),
            report.modifier,
            report.pressed,
        );
        self.input.keys.key(
            &mut self.events,
            window,
            report.key,
            report.keycode,
            report.character,
            report.modifier.is_some(),
            report.pressed,
            report.repeat,
            modifiers,
        );
    }

    /// Where the mouse is, in physical pixels, and whether that is over the window or it just left.
    pub fn mouse_moved(&mut self, over: bool, x: f32, y: f32, modifiers: Flags<KeyModifiers>) {
        let Some(window) = self.window_in_use() else {
            return;
        };
        if over {
            self.input.mouse.crossed(&mut self.events, window, true);
        }
        self.input
            .mouse
            .moved(&mut self.events, window, x, y, modifiers);
        if !over {
            self.input.mouse.crossed(&mut self.events, window, false);
        }
    }

    /// `button` changed where the mouse last was.
    pub fn mouse_button(
        &mut self,
        button: B,
        name: MouseButton,
        pressed: bool,
        modifiers: Flags<KeyModifiers>,
    ) {
        if let Some(window) = self.window_in_use() {
            self.input
                .mouse
                .button(&mut self.events, window, button, name, pressed, modifiers);
        }
    }

    /// The wheel turned where the mouse last was, by notches signed as `EventMouseWheel`'s are.
    pub fn mouse_wheel(&mut self, delta_x: f32, delta_y: f32, modifiers: Flags<KeyModifiers>) {
        if let Some(window) = self.window_in_use() {
            self.input
                .mouse
                .wheel(&mut self.events, window, delta_x, delta_y, None, modifiers);
        }
    }

    /// Contacts that the platform reports together. A platform may give them in no order, as UIKit does, so they are taken by where they are.
    pub fn touched(&mut self, phase: TouchPhase, cancelled: bool, mut touches: Vec<Touch<C>>) {
        let Some(window) = self.window_in_use() else {
            return;
        };
        touches.sort_by(|a, b| a.x.total_cmp(&b.x).then(a.y.total_cmp(&b.y)));
        for Touch { id, x, y } in touches {
            let events = &mut self.events;
            match (phase, cancelled) {
                (TouchPhase::Down, _) => self.input.touch.down(events, window, id, x, y),
                (TouchPhase::Move, _) => self.input.touch.moved(events, window, &id, x, y),
                (TouchPhase::Up, false) => self.input.touch.up(events, window, &id, x, y),
                (TouchPhase::Up, true) => self.input.touch.cancel(events, window, &id),
            }
        }
    }

    /// The user asked to go back, by the system's own button or gesture.
    pub fn back_requested(&mut self) {
        if let Some(window) = self.open {
            self.events.push(&EventWindowBackRequested { window });
        }
    }

    /// The app leaves the screen, or the game quits: whatever is held is let go, and the engine told, last. Nothing when it already was.
    pub fn suspend(&mut self) {
        // No phone host reports pads yet, so there are none to release.
        self.input.suspend(&mut self.events, |_| {});
    }

    /// The app is on the screen again, if it had left it.
    pub fn resume(&mut self) {
        self.input.resume(&mut self.events);
    }

    pub fn poll(&mut self, buf: &mut [u8]) -> (u32, u32) {
        self.events.poll(buf)
    }
}

#[cfg(test)]
mod tests {
    use buckminster_core::event::EventPayload;
    use buckminster_core::lifecycle::EventLifecycle;

    use crate::{
        EventKey, EventMouseButton, EventMouseInsideChanged, EventMouseMoved, EventMouseWheel,
        EventTouch, EventWindowFocusChanged, EventWindowResized, EventWindowSafeAreaChanged,
        EventWindowScaleChanged,
    };

    use super::*;

    type PhoneApp = super::PhoneApp<u32, u32, usize>;

    const CALL: &str = "test";

    const PORTRAIT: Layout = Layout {
        width: 1206,
        height: 2622,
        scale: 3.0,
        safe_area: NO_INSETS,
    };
    const NO_INSETS: Insets = Insets {
        left: 0,
        top: 0,
        right: 0,
        bottom: 0,
    };

    fn read<T: EventPayload>(payload: &[u8]) -> T {
        assert_eq!(payload.len(), std::mem::size_of::<T>());
        unsafe { std::ptr::read_unaligned(payload.as_ptr().cast::<T>()) }
    }

    // Each polled record as one line, so a test reads as the sequence a handler sees.
    fn lines(app: &mut PhoneApp) -> Vec<String> {
        let mut buf = vec![0u8; 4096];
        let (written, remaining) = app.poll(&mut buf);
        assert_eq!(remaining, 0);
        let mut lines = Vec::new();
        let mut at = 0;
        while at < written as usize {
            let type_id = u64::from_ne_bytes(buf[at..at + 8].try_into().unwrap());
            let size = u32::from_ne_bytes(buf[at + 8..at + 12].try_into().unwrap()) as usize;
            let payload = &buf[at + 12..at + 12 + size];
            lines.push(if type_id == EventWindowResized::TYPE_ID.raw() {
                let e: EventWindowResized = read(payload);
                format!("resized {} {}", e.width, e.height)
            } else if type_id == EventWindowScaleChanged::TYPE_ID.raw() {
                let e: EventWindowScaleChanged = read(payload);
                format!("scale {}", e.scale)
            } else if type_id == EventWindowFocusChanged::TYPE_ID.raw() {
                let e: EventWindowFocusChanged = read(payload);
                format!("focused {}", e.focused)
            } else if type_id == EventWindowSafeAreaChanged::TYPE_ID.raw() {
                let e: EventWindowSafeAreaChanged = read(payload);
                format!("safe {} {} {} {}", e.left, e.top, e.right, e.bottom)
            } else if type_id == EventTouch::TYPE_ID.raw() {
                let e: EventTouch = read(payload);
                let cancelled = if e.cancelled { " cancelled" } else { "" };
                format!("#{} {:?} {} {}{cancelled}", e.contact, e.phase, e.x, e.y)
            } else if type_id == EventKey::TYPE_ID.raw() {
                let e: EventKey = read(payload);
                let cancelled = if e.cancelled { " cancelled" } else { "" };
                let (key, down, held) = (e.keycode, e.pressed, e.modifiers.bits());
                format!("{key:?} {down} {held}{cancelled}")
            } else if type_id == EventMouseMoved::TYPE_ID.raw() {
                let e: EventMouseMoved = read(payload);
                format!("mouse {} {}", e.x, e.y)
            } else if type_id == EventMouseInsideChanged::TYPE_ID.raw() {
                let e: EventMouseInsideChanged = read(payload);
                format!("inside {}", e.inside)
            } else if type_id == EventMouseButton::TYPE_ID.raw() {
                let e: EventMouseButton = read(payload);
                let cancelled = if e.cancelled { " cancelled" } else { "" };
                format!("{:?} {} {} {}{cancelled}", e.button, e.pressed, e.x, e.y)
            } else if type_id == EventMouseWheel::TYPE_ID.raw() {
                let e: EventMouseWheel = read(payload);
                format!("wheel {} {} {} {}", e.delta_x, e.delta_y, e.x, e.y)
            } else if type_id == EventWindowBackRequested::TYPE_ID.raw() {
                "back".to_owned()
            } else if type_id == EventLifecycle::TYPE_ID.raw() {
                let e: EventLifecycle = read(payload);
                format!("{:?}", e.event)
            } else {
                panic!("unexpected record type {type_id:#x}")
            });
            at += 12 + size;
        }
        lines
    }

    // A shown app whose window is open, with what that reported taken off the queue.
    fn opened() -> (PhoneApp, Rid<Window>) {
        let mut app = PhoneApp::new("test::windows");
        app.laid_out(PORTRAIT);
        app.active(true);
        let (window, _) = app.window_open(CALL).expect("opens");
        lines(&mut app);
        (app, window)
    }

    #[buckminster_test_support::test]
    fn a_second_window_is_refused_until_the_first_closes() {
        let (mut app, first) = opened();
        assert!(app.window_open(CALL).is_err());
        app.window_close(first, CALL).expect("closes");
        assert!(app.window_close(first, CALL).is_err());
        let (second, _) = app.window_open(CALL).expect("opens again");
        assert_ne!(first, second);
        assert!(app.window_check(first, "test").is_err());
        assert!(app.window_check(second, "test").is_ok());
    }

    #[buckminster_test_support::test]
    fn a_window_opens_with_the_last_layout_and_needs_one() {
        let mut app = PhoneApp::new("test::windows");
        assert!(app.window_open(CALL).is_err());
        app.laid_out(PORTRAIT);
        assert_eq!(app.window_open(CALL).expect("opens").1, PORTRAIT);
        // Creation said it all.
        app.laid_out(PORTRAIT);
        assert!(lines(&mut app).is_empty());
    }

    #[buckminster_test_support::test]
    fn a_window_opened_while_the_app_is_in_use_starts_focused() {
        let mut app = PhoneApp::new("test::windows");
        app.laid_out(PORTRAIT);
        // With no window there is nobody to tell.
        app.active(true);
        assert!(lines(&mut app).is_empty());
        let (window, _) = app.window_open(CALL).expect("opens");
        assert_eq!(lines(&mut app), ["focused true"]);
        app.active(true);
        app.active(false);
        assert_eq!(lines(&mut app), ["focused false"]);
        app.window_close(window, CALL).expect("closes");
        app.window_open(CALL).expect("opens again");
        assert!(lines(&mut app).is_empty());
    }

    #[buckminster_test_support::test]
    fn a_layout_that_changed_is_reported_once() {
        let (mut app, _) = opened();
        let landscape = Layout {
            width: PORTRAIT.height,
            height: PORTRAIT.width,
            safe_area: Insets {
                left: 186,
                ..NO_INSETS
            },
            ..PORTRAIT
        };
        app.laid_out(landscape);
        app.laid_out(landscape);
        // The safe area first, so a handler of the resize sees both.
        assert_eq!(lines(&mut app), ["safe 186 0 0 0", "resized 2622 1206"]);
    }

    // In the order a platform reports a trip to the background: inactive, then hidden, then shown, then active.
    #[buckminster_test_support::test]
    fn a_trip_to_the_background_lets_go_of_what_is_held_and_gives_focus_back_after_it() {
        let (mut app, _) = opened();
        let finger = Touch {
            id: 7,
            x: 1.0,
            y: 2.0,
        };
        app.touched(TouchPhase::Down, false, vec![finger]);
        lines(&mut app);
        app.active(false);
        app.suspend();
        app.suspend();
        assert_eq!(
            lines(&mut app),
            ["#1 Up 1 2 cancelled", "focused false", "Suspended"]
        );
        app.touched(TouchPhase::Down, false, vec![finger]);
        app.resume();
        app.resume();
        app.active(true);
        assert_eq!(lines(&mut app), ["Resumed", "focused true"]);
    }

    // A game that quits is suspended with the app still active.
    #[buckminster_test_support::test]
    fn suspending_an_app_in_use_takes_its_focus() {
        let (mut app, _) = opened();
        app.suspend();
        assert_eq!(lines(&mut app), ["focused false", "Suspended"]);
    }

    #[buckminster_test_support::test]
    fn touches_reported_together_are_numbered_by_where_they_are() {
        let left = Touch {
            id: 9,
            x: 10.0,
            y: 50.0,
        };
        let right = Touch {
            id: 4,
            x: 20.0,
            y: 40.0,
        };
        // With no window there is nobody to tell.
        PhoneApp::new("test::windows").touched(TouchPhase::Down, false, vec![left]);
        let (mut app, _) = opened();
        app.touched(TouchPhase::Down, false, vec![right, left]);
        app.touched(TouchPhase::Up, false, vec![right]);
        app.touched(TouchPhase::Up, true, vec![left]);
        assert_eq!(
            lines(&mut app),
            [
                "#1 Down 10 50",
                "#2 Down 20 40",
                "#2 Up 20 40",
                "#1 Up 10 50 cancelled"
            ]
        );
    }

    fn pressed(keycode: KeyCode, modifier: Option<KeyModifiers>) -> KeyReport<u32> {
        KeyReport {
            key: keycode as u32,
            keycode,
            character: 0,
            modifier,
            pressed: true,
            repeat: false,
            modifiers: Flags::empty(),
        }
    }

    #[buckminster_test_support::test]
    fn a_trip_to_the_background_releases_keys_and_buttons() {
        let (mut app, _) = opened();
        let none = Flags::empty();
        app.mouse_moved(true, 5.0, 6.0, none);
        app.mouse_button(1, MouseButton::Left, true, none);
        app.key(pressed(KeyCode::ShiftLeft, Some(KeyModifiers::Shift)));
        assert_eq!(
            lines(&mut app),
            [
                "inside true",
                "mouse 5 6",
                "Left true 5 6",
                "ShiftLeft true 1"
            ]
        );
        app.active(false);
        assert_eq!(
            lines(&mut app),
            [
                "Left false 5 6 cancelled",
                "ShiftLeft false 0 cancelled",
                "focused false"
            ]
        );
        // What still comes of the trip.
        app.key(pressed(KeyCode::KeyA, None));
        app.mouse_moved(true, 7.0, 8.0, none);
        app.mouse_button(2, MouseButton::Right, true, none);
        app.mouse_wheel(0.0, 1.0, none);
        assert!(lines(&mut app).is_empty());
        app.active(true);
        // The Shift let go meanwhile isn't still held.
        app.key(pressed(KeyCode::KeyA, None));
        app.mouse_wheel(0.0, 1.0, none);
        assert_eq!(
            lines(&mut app),
            ["focused true", "KeyA true 0", "wheel 0 1 5 6"]
        );
    }

    #[buckminster_test_support::test]
    fn a_mouse_that_leaves_moves_there_first() {
        let (mut app, _) = opened();
        app.mouse_moved(true, 5.0, 6.0, Flags::empty());
        app.mouse_moved(false, 0.0, 6.0, Flags::empty());
        assert_eq!(
            lines(&mut app),
            ["inside true", "mouse 5 6", "mouse 0 6", "inside false"]
        );
    }

    #[buckminster_test_support::test]
    fn back_goes_to_the_open_window() {
        // With no window there is nobody to tell.
        let mut app = PhoneApp::new("test::windows");
        app.back_requested();
        assert!(lines(&mut app).is_empty());
        let (mut app, _) = opened();
        app.back_requested();
        assert_eq!(lines(&mut app), ["back"]);
    }
}

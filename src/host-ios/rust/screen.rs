//! The app's one window as the engine sees it, and what it is told of the app: the native side's reports (app.rs), turned into the shared windowing vocabulary. Nothing here is iOS's, so it is tested where the engine builds.

use buckminster_core::event::EventQueue;
use buckminster_core::ffi::{FfiCode, FfiError};
use buckminster_core::rid::{Rid, RidAllocator};
use buckminster_input::TouchPhase;
use buckminster_windowing::handle::Window;
use buckminster_windowing::input::WindowInput;
use buckminster_windowing::metrics::{Insets, WindowMetrics};

/// What UIKit says of the view: its size in physical pixels, how many of them make a point, and what the system may cover of it.
#[derive(Clone, Copy, PartialEq, Debug)]
pub struct Layout {
    pub width: u32,
    pub height: u32,
    pub scale: f32,
    pub safe_area: Insets,
}

/// How far a safe area lies in from each edge, in points.
#[derive(Clone, Copy)]
pub struct PointInsets {
    pub left: f64,
    pub top: f64,
    pub right: f64,
    pub bottom: f64,
}

impl Layout {
    /// From UIKit's units: sizes in points, and the pixels in one.
    pub fn from_points(width: f64, height: f64, safe_area: PointInsets, scale: f64) -> Layout {
        // Up, so a pixel the system covers in part is outside the safe area.
        let inset = |points: f64| (points * scale).ceil() as u32;
        Layout {
            width: (width * scale).round() as u32,
            height: (height * scale).round() as u32,
            scale: scale as f32,
            safe_area: Insets {
                left: inset(safe_area.left),
                top: inset(safe_area.top),
                right: inset(safe_area.right),
                bottom: inset(safe_area.bottom),
            },
        }
    }
}

/// A finger's contact as UIKit reports it: `id` tells it from the others down at once, and its position is in physical pixels.
#[derive(Clone, Copy)]
pub struct Touch {
    pub id: usize,
    pub x: f32,
    pub y: f32,
}

pub struct Screen {
    windows: RidAllocator<Window, ()>,
    open: Option<Rid<Window>>,
    events: EventQueue,
    metrics: WindowMetrics,
    // Touch alone so far: no keys or mouse to identify.
    input: WindowInput<(), (), usize>,
    // The last one UIKit gave, for a window opened while it shows none. None before the first.
    layout: Option<Layout>,
    // Whether the app is the one in use, which is its window's focus: a window opened later starts with it.
    active: bool,
}

impl Screen {
    pub fn new() -> Screen {
        Screen {
            windows: RidAllocator::new("host-ios::windows"),
            open: None,
            events: EventQueue::new(),
            metrics: WindowMetrics::default(),
            input: WindowInput::default(),
            layout: None,
            active: false,
        }
    }

    /// Opens the app's window, which fills what the system gives the app whatever size the game asked for. One at a time: a phone shows one.
    pub fn window_open(&mut self) -> Result<(Rid<Window>, Layout), FfiError> {
        if self.open.is_some() {
            return Err(FfiError::new(
                FfiCode::InvalidArgument,
                "ios window create: the app's window is already open, and an iOS app has only one; close it first",
            ));
        }
        let Some(layout) = self.layout else {
            return Err(FfiError::new(
                FfiCode::External,
                "ios window create: the app was never shown, so it has no size to give a window",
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

    pub fn window_close(&mut self, window: Rid<Window>) -> Result<(), FfiError> {
        self.window_check(window, "ios window destroy")?;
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

    /// Contacts that UIKit reports together. It gives them in no order, so they are taken by where they are.
    pub fn touched(&mut self, phase: TouchPhase, cancelled: bool, mut touches: Vec<Touch>) {
        let Some(window) = self.open else {
            return;
        };
        // UIKit may still report one after the app stopped being the one in use, which cancelled all there were: a contact let in now would be held into the return.
        if !self.active {
            return;
        }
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

    /// The app leaves the screen, or the game quits: whatever is held is let go, and the engine told, last. Nothing when it already was.
    pub fn suspend(&mut self) {
        // No pads to release.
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
    use buckminster_windowing::{
        EventTouch, EventWindowFocusChanged, EventWindowResized, EventWindowSafeAreaChanged,
        EventWindowScaleChanged,
    };

    use super::*;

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
    fn lines(screen: &mut Screen) -> Vec<String> {
        let mut buf = vec![0u8; 4096];
        let (written, remaining) = screen.poll(&mut buf);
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
    fn opened() -> (Screen, Rid<Window>) {
        let mut screen = Screen::new();
        screen.laid_out(PORTRAIT);
        screen.active(true);
        let (window, _) = screen.window_open().expect("opens");
        lines(&mut screen);
        (screen, window)
    }

    #[buckminster_test_support::test]
    fn a_layout_is_in_physical_pixels() {
        let none = PointInsets {
            left: 0.0,
            top: 0.0,
            right: 0.0,
            bottom: 0.0,
        };
        assert_eq!(Layout::from_points(402.0, 874.0, none, 3.0), PORTRAIT);
        let notch = PointInsets { top: 62.1, ..none };
        let layout = Layout::from_points(402.0, 874.0, notch, 3.0);
        assert_eq!(layout.safe_area.top, 187);
    }

    #[buckminster_test_support::test]
    fn a_second_window_is_refused_until_the_first_closes() {
        let (mut screen, first) = opened();
        assert!(screen.window_open().is_err());
        screen.window_close(first).expect("closes");
        assert!(screen.window_close(first).is_err());
        let (second, _) = screen.window_open().expect("opens again");
        assert_ne!(first, second);
        assert!(screen.window_check(first, "test").is_err());
        assert!(screen.window_check(second, "test").is_ok());
    }

    #[buckminster_test_support::test]
    fn a_window_opens_with_the_last_layout_and_needs_one() {
        let mut screen = Screen::new();
        assert!(screen.window_open().is_err());
        screen.laid_out(PORTRAIT);
        assert_eq!(screen.window_open().expect("opens").1, PORTRAIT);
        // Creation said it all.
        screen.laid_out(PORTRAIT);
        assert!(lines(&mut screen).is_empty());
    }

    #[buckminster_test_support::test]
    fn a_window_opened_while_the_app_is_in_use_starts_focused() {
        let mut screen = Screen::new();
        screen.laid_out(PORTRAIT);
        // With no window there is nobody to tell.
        screen.active(true);
        assert!(lines(&mut screen).is_empty());
        let (window, _) = screen.window_open().expect("opens");
        assert_eq!(lines(&mut screen), ["focused true"]);
        screen.active(true);
        screen.active(false);
        assert_eq!(lines(&mut screen), ["focused false"]);
        screen.window_close(window).expect("closes");
        screen.window_open().expect("opens again");
        assert!(lines(&mut screen).is_empty());
    }

    #[buckminster_test_support::test]
    fn a_layout_that_changed_is_reported_once() {
        let (mut screen, _) = opened();
        let landscape = Layout {
            width: PORTRAIT.height,
            height: PORTRAIT.width,
            safe_area: Insets {
                left: 186,
                ..NO_INSETS
            },
            ..PORTRAIT
        };
        screen.laid_out(landscape);
        screen.laid_out(landscape);
        // The safe area first, so a handler of the resize sees both.
        assert_eq!(lines(&mut screen), ["safe 186 0 0 0", "resized 2622 1206"]);
    }

    // In the order UIKit reports a trip to the background: inactive, then hidden, then shown, then active.
    #[buckminster_test_support::test]
    fn a_trip_to_the_background_lets_go_of_what_is_held_and_gives_focus_back_after_it() {
        let (mut screen, _) = opened();
        let finger = Touch {
            id: 7,
            x: 1.0,
            y: 2.0,
        };
        screen.touched(TouchPhase::Down, false, vec![finger]);
        lines(&mut screen);
        screen.active(false);
        screen.suspend();
        screen.suspend();
        assert_eq!(
            lines(&mut screen),
            ["#1 Up 1 2 cancelled", "focused false", "Suspended"]
        );
        screen.touched(TouchPhase::Down, false, vec![finger]);
        screen.resume();
        screen.resume();
        screen.active(true);
        assert_eq!(lines(&mut screen), ["Resumed", "focused true"]);
    }

    // A game that quits is suspended with the app still active.
    #[buckminster_test_support::test]
    fn suspending_an_app_in_use_takes_its_focus() {
        let (mut screen, _) = opened();
        screen.suspend();
        assert_eq!(lines(&mut screen), ["focused false", "Suspended"]);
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
        Screen::new().touched(TouchPhase::Down, false, vec![left]);
        let (mut screen, _) = opened();
        screen.touched(TouchPhase::Down, false, vec![right, left]);
        screen.touched(TouchPhase::Up, false, vec![right]);
        screen.touched(TouchPhase::Up, true, vec![left]);
        assert_eq!(
            lines(&mut screen),
            [
                "#1 Down 10 50",
                "#2 Down 20 40",
                "#2 Up 20 40",
                "#1 Up 10 50 cancelled"
            ]
        );
    }
}

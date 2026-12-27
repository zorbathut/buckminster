//! A window's size, display scale and safe area's one path onto the wire: every host seeds a [`WindowMetrics`] with what it knew at creation and feeds it every raw report of them, and it pushes `EventWindowResized`, `EventWindowScaleChanged` and `EventWindowSafeAreaChanged` only for a value that differs from the last one known, so the hosts dedupe alike by construction (ARCHITECTURE "Hosts behave alike"). Creation's values are a best guess on some platforms (a Wayland window has no output until shown, a web canvas is laid out by the page after it exists), so a later report that differs is always pushed: the seed is what makes that correction exact rather than a guess at what C# was told.

use buckminster_core::event::EventQueue;
use buckminster_core::rid::Rid;

use crate::handle::Window;
use crate::{EventWindowResized, EventWindowSafeAreaChanged, EventWindowScaleChanged};

/// How far a safe area lies in from each of a window's edges, in physical pixels.
#[derive(Clone, Copy, Default, PartialEq, Eq, Debug)]
pub struct Insets {
    pub left: u32,
    pub top: u32,
    pub right: u32,
    pub bottom: u32,
}

/// One host's last reported size, scale and safe area per window.
#[derive(Default)]
pub struct WindowMetrics {
    windows: Vec<Reported>,
}

struct Reported {
    window: Rid<Window>,
    size: (u32, u32),
    scale: f32,
    safe_area: Insets,
}

impl WindowMetrics {
    /// Seeds `window` with the size, scale and safe area creation reported to C#, so a report of the same values pushes nothing. A host seeds a window before the platform can report anything for it.
    pub fn created(
        &mut self,
        window: Rid<Window>,
        width: u32,
        height: u32,
        scale: f32,
        safe_area: Insets,
    ) {
        self.windows.push(Reported {
            window,
            size: (width, height),
            scale,
            safe_area,
        });
    }

    /// The platform says `window`'s client area is `width` x `height` device pixels.
    pub fn resized(
        &mut self,
        events: &mut EventQueue,
        window: Rid<Window>,
        width: u32,
        height: u32,
    ) {
        let Some(state) = self.state(window) else {
            return;
        };
        if state.size == (width, height) {
            return;
        }
        state.size = (width, height);
        events.push(&EventWindowResized {
            window,
            width,
            height,
        });
    }

    /// The platform says `window`'s display scale is `scale`, which its source keeps finite and positive (winit asserts it; a browser's `devicePixelRatio` is).
    pub fn scale_changed(&mut self, events: &mut EventQueue, window: Rid<Window>, scale: f32) {
        let Some(state) = self.state(window) else {
            return;
        };
        if state.scale == scale {
            return;
        }
        state.scale = scale;
        events.push(&EventWindowScaleChanged { window, scale });
    }

    /// The platform says `window`'s safe area is `safe_area`. A host reporting a new size with it reports this first, so a handler of the resize sees both.
    pub fn safe_area_changed(
        &mut self,
        events: &mut EventQueue,
        window: Rid<Window>,
        safe_area: Insets,
    ) {
        let Some(state) = self.state(window) else {
            return;
        };
        if state.safe_area == safe_area {
            return;
        }
        state.safe_area = safe_area;
        let Insets {
            left,
            top,
            right,
            bottom,
        } = safe_area;
        events.push(&EventWindowSafeAreaChanged {
            window,
            left,
            top,
            right,
            bottom,
        });
    }

    /// Forgets a destroyed window, reporting nothing for it.
    pub fn forget(&mut self, window: Rid<Window>) {
        self.windows.retain(|state| state.window != window);
    }

    // None for a window not seeded or already forgotten: a report the page queued for a window destroyed since, an expected race, dropped here as C# would drop it.
    fn state(&mut self, window: Rid<Window>) -> Option<&mut Reported> {
        self.windows.iter_mut().find(|state| state.window == window)
    }
}

#[cfg(test)]
mod tests {
    use buckminster_core::event::EventPayload;

    use super::*;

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
        if type_id == EventWindowResized::TYPE_ID.raw() {
            let e: EventWindowResized = read(payload);
            format!("{} resized {} {}", e.window.raw(), e.width, e.height)
        } else if type_id == EventWindowScaleChanged::TYPE_ID.raw() {
            let e: EventWindowScaleChanged = read(payload);
            format!("{} scale {}", e.window.raw(), e.scale)
        } else if type_id == EventWindowSafeAreaChanged::TYPE_ID.raw() {
            let e: EventWindowSafeAreaChanged = read(payload);
            format!(
                "{} safe {} {} {} {}",
                e.window.raw(),
                e.left,
                e.top,
                e.right,
                e.bottom
            )
        } else {
            panic!("unexpected record type {type_id:#x}")
        }
    }

    fn window(raw: u64) -> Rid<Window> {
        Rid::from_raw(raw)
    }

    #[buckminster_test_support::test]
    fn a_report_of_the_seeded_values_pushes_nothing_and_a_different_one_pushes_once() {
        let mut metrics = WindowMetrics::default();
        let mut events = EventQueue::new();
        metrics.created(window(7), 640, 360, 2.0, Insets::default());
        metrics.resized(&mut events, window(7), 640, 360);
        metrics.scale_changed(&mut events, window(7), 2.0);
        assert!(lines(&mut events).is_empty());
        metrics.resized(&mut events, window(7), 800, 600);
        metrics.resized(&mut events, window(7), 800, 600);
        assert_eq!(lines(&mut events), ["7 resized 800 600"]);
    }

    #[buckminster_test_support::test]
    fn a_scale_change_then_the_resize_it_causes_pushes_both_in_order() {
        let mut metrics = WindowMetrics::default();
        let mut events = EventQueue::new();
        metrics.created(window(7), 640, 360, 1.0, Insets::default());
        // As desktop reports winit's ScaleFactorChanged and the Resized that follows it in the same dispatch.
        metrics.scale_changed(&mut events, window(7), 2.0);
        metrics.resized(&mut events, window(7), 1280, 720);
        // The same size again, as a window manager's configure repeats it.
        metrics.resized(&mut events, window(7), 1280, 720);
        assert_eq!(lines(&mut events), ["7 scale 2", "7 resized 1280 720"]);
        // The window manager then corrects the size.
        metrics.resized(&mut events, window(7), 1280, 700);
        assert_eq!(lines(&mut events), ["7 resized 1280 700"]);
    }

    #[buckminster_test_support::test]
    fn a_scale_only_change_pushes_only_the_scale() {
        let mut metrics = WindowMetrics::default();
        let mut events = EventQueue::new();
        metrics.created(window(7), 640, 360, 2.0, Insets::default());
        metrics.scale_changed(&mut events, window(7), 2.2);
        metrics.resized(&mut events, window(7), 640, 360);
        assert_eq!(lines(&mut events), ["7 scale 2.2"]);
    }

    #[buckminster_test_support::test]
    fn a_safe_area_starts_as_none_and_is_reported_once_per_change() {
        let mut metrics = WindowMetrics::default();
        let mut events = EventQueue::new();
        let notch = Insets {
            top: 90,
            bottom: 40,
            ..Insets::default()
        };
        metrics.created(window(7), 640, 360, 1.0, Insets::default());
        metrics.safe_area_changed(&mut events, window(7), Insets::default());
        metrics.safe_area_changed(&mut events, window(7), notch);
        metrics.safe_area_changed(&mut events, window(7), notch);
        metrics.safe_area_changed(&mut events, window(8), notch);
        assert_eq!(lines(&mut events), ["7 safe 0 90 0 40"]);
    }

    #[buckminster_test_support::test]
    fn windows_are_tracked_apart_and_a_forgotten_one_reports_nothing() {
        let mut metrics = WindowMetrics::default();
        let mut events = EventQueue::new();
        metrics.created(window(7), 640, 360, 1.0, Insets::default());
        metrics.created(window(8), 640, 360, 1.0, Insets::default());
        metrics.resized(&mut events, window(8), 10, 10);
        metrics.forget(window(7));
        metrics.resized(&mut events, window(7), 1, 1);
        metrics.scale_changed(&mut events, window(7), 3.0);
        metrics.resized(&mut events, window(9), 1, 1);
        assert_eq!(lines(&mut events), ["8 resized 10 10"]);
    }
}

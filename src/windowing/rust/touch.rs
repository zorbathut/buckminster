//! Touch's one path onto the wire: every host feeds its platform's raw touch reports to a [`TouchTracker`], which numbers the contacts, keeps where each is, and pushes `EventTouch` records, so the hosts agree by construction (ARCHITECTURE "Hosts behave alike").
//!
//! Its rules are the record's contract (`EventTouch`): every contact gets a number of its own, never the platform's, which some reuse at once; it goes down once and comes up once, in its window; and a contact the system takes away comes up cancelled at its last position, since platforms report a cancel at no position or at a made-up one.

use buckminster_core::event::EventQueue;
use buckminster_core::rid::Rid;
use buckminster_input::TouchPhase;

use crate::EventTouch;
use crate::handle::Window;
use crate::held::HeldInWindows;

/// One host's contacts across its windows. `C` is the platform's own contact identity, unique among the contacts down at once.
pub struct TouchTracker<C> {
    contacts: HeldInWindows<C, Contact>,
    last_number: u32,
}

#[derive(Clone, Copy)]
struct Contact {
    number: u32,
    x: f32,
    y: f32,
}

impl<C> Default for TouchTracker<C> {
    fn default() -> TouchTracker<C> {
        TouchTracker {
            contacts: HeldInWindows::default(),
            last_number: 0,
        }
    }
}

impl<C: PartialEq> TouchTracker<C> {
    /// The windows a contact is down in.
    pub fn windows_held(&self) -> Vec<Rid<Window>> {
        self.contacts.windows()
    }

    /// A finger touched `window` at (`x`, `y`) device pixels. A `platform` identity still down there is another finger's by now, its lift lost, so that one is cancelled first.
    pub fn down(
        &mut self,
        events: &mut EventQueue,
        window: Rid<Window>,
        platform: C,
        x: f32,
        y: f32,
    ) {
        self.cancel(events, window, &platform);
        // Wraps after four billion touches.
        self.last_number = self.last_number.wrapping_add(1);
        let contact = Contact {
            number: self.last_number,
            x,
            y,
        };
        self.contacts.press(window, platform, contact);
        push(events, window, contact, TouchPhase::Down, false);
    }

    /// A finger moved; a report of the position already known reports nothing, nor does one of a contact that isn't down, as a late report of a cancelled one isn't.
    pub fn moved(
        &mut self,
        events: &mut EventQueue,
        window: Rid<Window>,
        platform: &C,
        x: f32,
        y: f32,
    ) {
        let Some(contact) = self.contacts.get_mut(window, platform) else {
            return;
        };
        if (contact.x, contact.y) == (x, y) {
            return;
        }
        (contact.x, contact.y) = (x, y);
        push(events, window, *contact, TouchPhase::Move, false);
    }

    /// A finger lifted at (`x`, `y`). Nothing for a contact that isn't down: a focus loss or a cancel already ended it, an expected race.
    pub fn up(
        &mut self,
        events: &mut EventQueue,
        window: Rid<Window>,
        platform: &C,
        x: f32,
        y: f32,
    ) {
        if let Some(contact) = self.contacts.release(window, platform) {
            push(
                events,
                window,
                Contact { x, y, ..contact },
                TouchPhase::Up,
                false,
            );
        }
    }

    /// The system took a contact away (a gesture of its own, the browser scrolling). Nothing for one that isn't down.
    pub fn cancel(&mut self, events: &mut EventQueue, window: Rid<Window>, platform: &C) {
        if let Some(contact) = self.contacts.release(window, platform) {
            push(events, window, contact, TouchPhase::Up, true);
        }
    }

    /// Cancels every contact still down in `window`, in the order they went down: the window lost focus or the app is being suspended, after which the platform may report nothing more of them.
    pub fn cancel_all(&mut self, events: &mut EventQueue, window: Rid<Window>) {
        for (_, contact) in self.contacts.release_window(window) {
            push(events, window, contact, TouchPhase::Up, true);
        }
    }

    /// Forgets a destroyed window, reporting nothing for it.
    pub fn forget(&mut self, window: Rid<Window>) {
        self.contacts.release_window(window);
    }
}

fn push(
    events: &mut EventQueue,
    window: Rid<Window>,
    contact: Contact,
    phase: TouchPhase,
    cancelled: bool,
) {
    events.push(&EventTouch {
        window,
        contact: contact.number,
        phase,
        cancelled,
        x: contact.x,
        y: contact.y,
    });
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
        let size = std::mem::size_of::<EventTouch>();
        buf[..written as usize]
            .chunks(12 + size)
            .map(|record| {
                assert_eq!(record[..8], EventTouch::TYPE_ID.raw().to_ne_bytes());
                let e: EventTouch =
                    unsafe { std::ptr::read_unaligned(record[12..].as_ptr().cast()) };
                format!(
                    "{} #{} {:?} {} {}{}",
                    e.window.raw(),
                    e.contact,
                    e.phase,
                    e.x,
                    e.y,
                    if e.cancelled { " cancelled" } else { "" }
                )
            })
            .collect()
    }

    fn window(raw: u64) -> Rid<Window> {
        Rid::from_raw(raw)
    }

    #[buckminster_test_support::test]
    fn contacts_are_numbered_once_each_whatever_the_platform_reuses() {
        let mut events = EventQueue::new();
        let mut touch = TouchTracker::<i32>::default();
        touch.down(&mut events, window(1), 0, 1.0, 2.0);
        touch.down(&mut events, window(1), 1, 3.0, 4.0);
        touch.moved(&mut events, window(1), &1, 5.0, 6.0);
        touch.moved(&mut events, window(1), &1, 5.0, 6.0);
        touch.up(&mut events, window(1), &0, 1.0, 3.0);
        touch.down(&mut events, window(1), 0, 7.0, 8.0);
        assert_eq!(
            lines(&mut events),
            vec![
                "1 #1 Down 1 2",
                "1 #2 Down 3 4",
                "1 #2 Move 5 6",
                "1 #1 Up 1 3",
                "1 #3 Down 7 8"
            ]
        );
    }

    #[buckminster_test_support::test]
    fn a_cancelled_contact_comes_up_where_it_was_last_and_only_once() {
        let mut events = EventQueue::new();
        let mut touch = TouchTracker::<i32>::default();
        touch.down(&mut events, window(1), 4, 1.0, 1.0);
        touch.moved(&mut events, window(1), &4, 9.0, 9.0);
        touch.cancel(&mut events, window(1), &4);
        touch.cancel(&mut events, window(1), &4);
        touch.moved(&mut events, window(1), &4, 0.0, 0.0);
        touch.up(&mut events, window(1), &4, 0.0, 0.0);
        assert_eq!(
            lines(&mut events),
            vec!["1 #1 Down 1 1", "1 #1 Move 9 9", "1 #1 Up 9 9 cancelled"]
        );
    }

    #[buckminster_test_support::test]
    fn cancelling_a_window_ends_its_contacts_and_no_others() {
        let mut events = EventQueue::new();
        let mut touch = TouchTracker::<i32>::default();
        touch.down(&mut events, window(1), 1, 1.0, 1.0);
        touch.down(&mut events, window(1), 2, 2.0, 2.0);
        touch.down(&mut events, window(2), 3, 3.0, 3.0);
        lines(&mut events);
        touch.cancel_all(&mut events, window(1));
        touch.up(&mut events, window(2), &3, 3.0, 3.0);
        assert_eq!(
            lines(&mut events),
            vec![
                "1 #1 Up 1 1 cancelled",
                "1 #2 Up 2 2 cancelled",
                "2 #3 Up 3 3"
            ]
        );
    }

    #[buckminster_test_support::test]
    fn a_lost_lift_is_made_up_before_its_identity_goes_down_again() {
        let mut events = EventQueue::new();
        let mut touch = TouchTracker::<i32>::default();
        touch.down(&mut events, window(1), 1, 1.0, 1.0);
        touch.down(&mut events, window(1), 1, 2.0, 2.0);
        assert_eq!(
            lines(&mut events),
            vec!["1 #1 Down 1 1", "1 #1 Up 1 1 cancelled", "1 #2 Down 2 2"]
        );
    }

    #[buckminster_test_support::test]
    fn a_forgotten_window_reports_nothing() {
        let mut events = EventQueue::new();
        let mut touch = TouchTracker::<i32>::default();
        touch.down(&mut events, window(1), 1, 1.0, 1.0);
        lines(&mut events);
        touch.forget(window(1));
        touch.up(&mut events, window(1), &1, 1.0, 1.0);
        assert_eq!(lines(&mut events), Vec::<String>::new());
    }
}

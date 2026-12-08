//! Text input as the hosts report it, so they agree by construction: each feeds what its platform says (typed text, an IME's composition and commit, a paste, a deletion), and this decides what reaches the engine as `EventTextInsert`, `EventTextPreedit` and `EventTextDelete`. Composition is stamped with the text-input session it started in, so whatever an IME sends for a composition after the session changed (a commit the reset provoked, a late clear) is recognizably stale, and the engine drops it.

use buckminster_core::event::EventQueue;
use buckminster_core::ffi::Flags;
use buckminster_core::rid::Rid;
use buckminster_input::modifiers::is_command;
use buckminster_input::{KeyModifiers, TextDeleteDirection, TextInsertKind};

use crate::handle::Window;
use crate::{EventTextDelete, EventTextInsert, EventTextPreedit};

/// The largest paste passed on, in bytes: far past any text field's use, and short of what would make a single event record unwieldy. A bigger one is reported and dropped.
pub const MAX_PASTE_BYTES: usize = 4 * 1024 * 1024;

/// Each window's text-input session, and its composition: whether one shows, and the session it started in.
#[derive(Default)]
pub struct TextNormalizer(Vec<WindowText>);

struct WindowText {
    window: Rid<Window>,
    session: u64,
    composing: bool,
    composition_session: u64,
}

impl TextNormalizer {
    /// Sets the window's session (`TextInputState.session`, or 0 when nothing is editing), returning whether it changed, when the host resets its IME. A composition in flight keeps the session it started in.
    pub fn set_session(&mut self, window: Rid<Window>, session: u64) -> bool {
        let entry = self.entry(window);
        if entry.session == session {
            return false;
        }
        entry.session = session;
        true
    }

    /// The platform's input method started afresh (winit's `Ime::Enabled`): whatever composition was showing is over, so the next one starts in the current session even if the old one never said it ended.
    pub fn ime_enabled(&mut self, window: Rid<Window>) {
        self.entry(window).composing = false;
    }

    /// Text a key press typed, as the platform reports it with the key. Dropped on a release, and for a command (`is_command`): Ctrl+Z is a shortcut, and macOS reports Cmd+Z as typing "z".
    pub fn typed(
        &mut self,
        events: &mut EventQueue,
        window: Rid<Window>,
        text: &str,
        pressed: bool,
        modifiers: Flags<KeyModifiers>,
    ) {
        if !pressed || is_command(modifiers) {
            return;
        }
        let session = self.entry(window).session;
        self.insert(events, window, text, TextInsertKind::Typed, session);
    }

    /// The IME's composition, replacing the last; empty clears it. `cursor` is its caret or highlighted clause, as UTF-8 byte offsets into `text`. A clear when nothing shows (winit 0.30 sends one before every commit) is no change, and reaches nobody.
    pub fn preedit(
        &mut self,
        events: &mut EventQueue,
        window: Rid<Window>,
        text: &str,
        cursor: Option<(usize, usize)>,
    ) {
        // A platform's offsets are input like any other: one off the text, or inside a character, is reported and the caret dropped rather than passed on to misplace it.
        let cursor = cursor.filter(|&(start, end)| {
            let fits = text.is_char_boundary(start) && text.is_char_boundary(end);
            if !fits {
                log::error!("the IME's composition cursor {start}..{end} isn't on character boundaries of its {}-byte text; dropping the cursor", text.len());
            }
            fits
        });
        let entry = self.entry(window);
        if text.is_empty() && !entry.composing {
            return;
        }
        if !entry.composing {
            entry.composition_session = entry.session;
        }
        entry.composing = !text.is_empty();
        let session = entry.composition_session;
        let (start, end) = cursor.unwrap_or((0, 0));
        events.push_tail(
            &EventTextPreedit {
                window,
                session,
                has_cursor: cursor.is_some(),
                cursor_start: start as u32,
                cursor_end: end as u32,
            },
            text.as_bytes(),
        );
    }

    /// The IME committing `text`, which ends its composition: the composition clears first, and the commit carries the session the composition started in (the current one, for a commit with no composition before it).
    pub fn commit(&mut self, events: &mut EventQueue, window: Rid<Window>, text: &str) {
        let entry = self.entry(window);
        let session = if entry.composing {
            entry.composition_session
        } else {
            entry.session
        };
        self.preedit(events, window, "", None);
        self.insert(events, window, text, TextInsertKind::Composed, session);
    }

    /// A paste of `text`. One past `MAX_PASTE_BYTES` is reported and dropped.
    pub fn paste(&mut self, events: &mut EventQueue, window: Rid<Window>, text: &str) {
        if text.len() > MAX_PASTE_BYTES {
            log::warn!(
                "a paste of {} bytes is past the {MAX_PASTE_BYTES}-byte limit; it was dropped",
                text.len()
            );
            return;
        }
        let session = self.entry(window).session;
        self.insert(events, window, text, TextInsertKind::Pasted, session);
    }

    /// A deletion from a keyboard that sends no key for it.
    pub fn delete(
        &mut self,
        events: &mut EventQueue,
        window: Rid<Window>,
        direction: TextDeleteDirection,
    ) {
        events.push(&EventTextDelete { window, direction });
    }

    /// Forgets a destroyed window.
    pub fn forget(&mut self, window: Rid<Window>) {
        self.0.retain(|entry| entry.window != window);
    }

    // Control characters never reach the engine as text: Enter, Tab, Backspace and Escape are keys. A paste's line breaks stay; the field decides what a single line makes of them.
    fn insert(
        &mut self,
        events: &mut EventQueue,
        window: Rid<Window>,
        text: &str,
        kind: TextInsertKind,
        session: u64,
    ) {
        let kept: String = if kind == TextInsertKind::Pasted {
            text.replace("\r\n", "\n")
                .replace('\r', "\n")
                .chars()
                .filter(|c| !c.is_control() || *c == '\n' || *c == '\t')
                .collect()
        } else {
            text.chars().filter(|c| !c.is_control()).collect()
        };
        if kept.is_empty() {
            return;
        }
        events.push_tail(
            &EventTextInsert {
                window,
                session,
                kind,
            },
            kept.as_bytes(),
        );
    }

    fn entry(&mut self, window: Rid<Window>) -> &mut WindowText {
        let index = match self.0.iter().position(|entry| entry.window == window) {
            Some(index) => index,
            None => {
                self.0.push(WindowText {
                    window,
                    session: 0,
                    composing: false,
                    composition_session: 0,
                });
                self.0.len() - 1
            }
        };
        &mut self.0[index]
    }
}

#[cfg(test)]
mod tests {
    use buckminster_core::event::EventPayload;

    use super::*;

    // What one pump queued, as (type, session, tail) per record, with the delete direction as its tail.
    fn drain(events: &mut EventQueue) -> Vec<(&'static str, u64, String)> {
        let mut out = vec![0u8; 4096];
        let (written, remaining) = events.drain_into(&mut out);
        assert_eq!(remaining, 0);
        let mut records = Vec::new();
        let mut cursor = 0;
        while cursor < written {
            let id = u64::from_ne_bytes(out[cursor..cursor + 8].try_into().unwrap());
            let size =
                u32::from_ne_bytes(out[cursor + 8..cursor + 12].try_into().unwrap()) as usize;
            let payload = &out[cursor + 12..cursor + 12 + size];
            let record = if id == EventTextInsert::TYPE_ID.raw() {
                let event: EventTextInsert =
                    unsafe { std::ptr::read_unaligned(payload.as_ptr().cast()) };
                let tail =
                    String::from_utf8(payload[size_of::<EventTextInsert>()..].to_vec()).unwrap();
                (
                    match event.kind {
                        TextInsertKind::Typed => "typed",
                        TextInsertKind::Composed => "composed",
                        TextInsertKind::Pasted => "pasted",
                    },
                    event.session,
                    tail,
                )
            } else if id == EventTextPreedit::TYPE_ID.raw() {
                let event: EventTextPreedit =
                    unsafe { std::ptr::read_unaligned(payload.as_ptr().cast()) };
                let tail =
                    String::from_utf8(payload[size_of::<EventTextPreedit>()..].to_vec()).unwrap();
                ("preedit", event.session, tail)
            } else if id == EventTextDelete::TYPE_ID.raw() {
                let event: EventTextDelete =
                    unsafe { std::ptr::read_unaligned(payload.as_ptr().cast()) };
                ("delete", 0, format!("{:?}", event.direction))
            } else {
                panic!("unexpected record {id:#x}");
            };
            records.push(record);
            cursor += 12 + size;
        }
        records
    }

    fn window() -> Rid<Window> {
        Rid::from_raw(1)
    }

    #[buckminster_test_support::test]
    fn typed_text_drops_releases_shortcuts_and_control_characters() {
        let (mut text, mut events) = (TextNormalizer::default(), EventQueue::new());
        let none = Flags::empty();
        text.typed(&mut events, window(), "a", true, none);
        text.typed(&mut events, window(), "a", false, none);
        text.typed(
            &mut events,
            window(),
            "z",
            true,
            Flags::from(KeyModifiers::Control),
        );
        text.typed(
            &mut events,
            window(),
            "z",
            true,
            Flags::from(KeyModifiers::Meta),
        );
        text.typed(
            &mut events,
            window(),
            "@",
            true,
            Flags::from(KeyModifiers::Control) | KeyModifiers::Alt,
        );
        text.typed(&mut events, window(), "\r", true, none);
        text.typed(&mut events, window(), "\u{8}", true, none);
        assert_eq!(
            drain(&mut events),
            vec![("typed", 0, "a".into()), ("typed", 0, "@".into())]
        );
    }

    #[buckminster_test_support::test]
    fn a_commit_clears_the_composition_once_and_inserts() {
        let (mut text, mut events) = (TextNormalizer::default(), EventQueue::new());
        text.set_session(window(), 4);
        text.preedit(&mut events, window(), "に", Some((3, 3)));
        // winit 0.30 clears before committing, and the commit clears again: the composition clears once.
        text.preedit(&mut events, window(), "", None);
        text.commit(&mut events, window(), "日本");
        // A clear with nothing showing reaches nobody.
        text.preedit(&mut events, window(), "", None);
        assert_eq!(
            drain(&mut events),
            vec![
                ("preedit", 4, "に".into()),
                ("preedit", 4, "".into()),
                ("composed", 4, "日本".into())
            ]
        );
    }

    #[buckminster_test_support::test]
    fn events_carry_the_session_current_when_queued() {
        let (mut text, mut events) = (TextNormalizer::default(), EventQueue::new());
        assert!(text.set_session(window(), 1));
        assert!(
            !text.set_session(window(), 1),
            "the same session is no change"
        );
        text.preedit(&mut events, window(), "ㅎ", None);
        assert!(text.set_session(window(), 2));
        // The new session starts with nothing composing, and stamps what comes next.
        text.typed(&mut events, window(), "x", true, Flags::empty());
        assert_eq!(
            drain(&mut events),
            vec![("preedit", 1, "ㅎ".into()), ("typed", 2, "x".into())]
        );
    }

    #[buckminster_test_support::test]
    fn a_paste_keeps_line_breaks_as_newlines_and_deletes_pass_through() {
        let (mut text, mut events) = (TextNormalizer::default(), EventQueue::new());
        text.paste(&mut events, window(), "a\r\nb\rc\td\u{7}");
        text.delete(&mut events, window(), TextDeleteDirection::Backward);
        assert_eq!(
            drain(&mut events),
            vec![
                ("pasted", 0, "a\nb\nc\td".into()),
                ("delete", 0, "Backward".into())
            ]
        );
    }
}

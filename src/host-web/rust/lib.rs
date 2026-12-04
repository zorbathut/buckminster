//! buckminster-host-web: the web host's Rust half, linked into the wasm executor (buckminster-wasm-root). A web window is a page canvas: the C# platform module (ModulePlatformWeb) puts the canvas in the page and registers it here under a window handle, and the render surface is made from its CSS selector. Page events come the other way: the platform module takes them from the page each pump and pushes them here, onto its own event queue, where they are translated into the windowing vocabulary and polled as event-wire records, as desktop's are. It compiles natively too, so the FFI dump sees its exports; only surface creation needs the web provider.

pub mod handle;

use std::sync::Mutex;

use buckminster_core::event::{EventPayload, EventQueue};
use buckminster_core::ffi::{FfiCode, FfiError, Flags, buckminster_export};
use buckminster_core::rid::{Rid, RidAllocator};
use buckminster_input::KeyModifiers;
use buckminster_input::keycode::KeyCode;
use buckminster_input::modifiers::ModifierKeysHeld;
use buckminster_windowing::handle::Window;
use buckminster_windowing::{EventKey, EventWindowFocusChanged, EventWindowResized};

struct WebWindow {
    selector: String,
}

// Process-wide like the desktop platform: one page, one set of canvases, whatever the demesnes.
static WINDOWS: Mutex<Option<RidAllocator<Window, WebWindow>>> = Mutex::new(None);

fn with_windows<R>(body: impl FnOnce(&mut RidAllocator<Window, WebWindow>) -> R) -> R {
    let mut guard = WINDOWS
        .lock()
        .expect("web window registry poisoned: a panic escaped a registry body");
    body(guard.get_or_insert_with(|| RidAllocator::new("host-web::windows")))
}

/// Registers the page element `element_id` (a canvas the caller already put in the page) as a window and returns its handle.
#[buckminster_export(ret_names(window))]
fn web_window_create(element_id: &str) -> Result<Rid<Window>, FfiError> {
    if element_id.is_empty()
        || !element_id
            .chars()
            .all(|c| c.is_ascii_alphanumeric() || c == '-' || c == '_')
    {
        return Err(FfiError::new(
            FfiCode::InvalidArgument,
            format!(
                "web window create: element id {element_id:?} must be non-empty ASCII letters, digits, '-' or '_', so it names the canvas as a CSS selector unescaped"
            ),
        ));
    }
    Ok(with_windows(|windows| {
        windows.insert(WebWindow {
            selector: format!("#{element_id}"),
        })
    }))
}

/// Forgets a window; the caller removes its canvas from the page.
#[buckminster_export]
fn web_window_destroy(window: Rid<Window>) -> Result<(), FfiError> {
    with_windows(|windows| match windows.remove(window) {
        Ok(_) => Ok(()),
        Err(why) => Err(FfiError::new(
            FfiCode::InvalidArgument,
            format!(
                "web window destroy: invalid handle {:#x}: {why}",
                window.raw()
            ),
        )),
    })
}

/// Creates a WebGPU render surface presenting to the window's canvas on the given demesne. Returns the null handle, with the reason logged, when the demesne has no ready render device.
#[buckminster_export(ret_names(surface))]
fn web_window_render_surface_create(
    window: Rid<Window>,
    demesne: Rid<buckminster_core::handle::Demesne>,
) -> Result<Rid<buckminster_rll::handle::Surface>, FfiError> {
    // Resolved before the RLL takes the demesne lock, so no lock edge runs between the two.
    let selector = with_windows(|windows| match windows.try_get(window) {
        Ok(entry) => Ok(entry.selector.clone()),
        Err(why) => Err(FfiError::new(
            FfiCode::InvalidArgument,
            format!(
                "web window render surface create: invalid handle {:#x}: {why}",
                window.raw()
            ),
        )),
    })?;
    create_surface(demesne, &selector)
}

#[cfg(target_os = "emscripten")]
fn create_surface(
    demesne: Rid<buckminster_core::handle::Demesne>,
    selector: &str,
) -> Result<Rid<buckminster_rll::handle::Surface>, FfiError> {
    buckminster_rll::surface::render_surface_create(
        demesne,
        buckminster_rll::surface::SurfaceSource::canvas(selector)?,
    )
}

// Native builds exist for the FFI dump; nothing native registers a canvas to call this with.
#[cfg(not(target_os = "emscripten"))]
fn create_surface(
    _demesne: Rid<buckminster_core::handle::Demesne>,
    selector: &str,
) -> Result<Rid<buckminster_rll::handle::Surface>, FfiError> {
    Err(FfiError::new(
        FfiCode::External,
        format!("web window render surface create: canvas {selector} can only present on web"),
    ))
}

// One queue per platform instance (the wasm test host makes one per test), so no page event outlives its platform into the next.
static EVENT_QUEUES: Mutex<Option<RidAllocator<handle::WebEvents, WebEvents>>> = Mutex::new(None);

struct WebEvents {
    events: EventQueue,
    // By DOM `code`, which names even a key KeyCode doesn't. Cleared on every focus change, as desktop's is.
    modifier_keys_held: ModifierKeysHeld<String>,
    // Every key down, in press order, with the window it went down in: a canvas losing focus gets no key-up for them, so focus loss releases them, as winit's synthesized releases do on desktop. A window destroyed with keys down leaves its entries until the queue goes, bounded by the keys on a keyboard.
    keys_held: Vec<KeyHeld>,
}

struct KeyHeld {
    window: Rid<Window>,
    code: String,
    keycode: KeyCode,
}

fn with_event_queues<R>(
    body: impl FnOnce(&mut RidAllocator<handle::WebEvents, WebEvents>) -> R,
) -> R {
    let mut guard = EVENT_QUEUES
        .lock()
        .expect("web event queue registry poisoned: a panic escaped a registry body");
    body(guard.get_or_insert_with(|| RidAllocator::new("host-web::event-queues")))
}

fn with_event_queue<R>(
    queue: Rid<handle::WebEvents>,
    what: &str,
    body: impl FnOnce(&mut WebEvents) -> R,
) -> Result<R, FfiError> {
    with_event_queues(|queues| match queues.try_get_mut(queue) {
        Ok(events) => Ok(body(events)),
        Err(why) => Err(FfiError::new(
            FfiCode::InvalidArgument,
            format!(
                "{what}: invalid event queue handle {:#x}: {why}",
                queue.raw()
            ),
        )),
    })
}

fn push_event<T: EventPayload>(
    queue: Rid<handle::WebEvents>,
    what: &str,
    event: &T,
) -> Result<(), FfiError> {
    with_event_queue(queue, what, |queue| queue.events.push(event))
}

/// Creates a platform instance's event queue, which the page's events are pushed onto and polled from.
#[buckminster_export(ret_names(queue))]
fn web_events_create() -> Rid<handle::WebEvents> {
    with_event_queues(|queues| {
        queues.insert(WebEvents {
            events: EventQueue::new(),
            modifier_keys_held: ModifierKeysHeld::default(),
            keys_held: Vec::new(),
        })
    })
}

/// Destroys an event queue, dropping any events still on it.
#[buckminster_export]
fn web_events_destroy(queue: Rid<handle::WebEvents>) -> Result<(), FfiError> {
    with_event_queues(|queues| match queues.remove(queue) {
        Ok(_) => Ok(()),
        Err(why) => Err(FfiError::new(
            FfiCode::InvalidArgument,
            format!(
                "web events destroy: invalid handle {:#x}: {why}",
                queue.raw()
            ),
        )),
    })
}

/// Polls a queue's events into `buf` as whole event-wire records (format on buckminster_core::event), returning the bytes written and how many records remain queued.
#[buckminster_export(ret_names(written, remaining))]
fn web_events_poll(queue: Rid<handle::WebEvents>, buf: &mut [u8]) -> Result<(u32, u32), FfiError> {
    with_event_queue(queue, "web events poll", |queue| queue.events.poll(buf))
}

/// Queues a window's resize to `width` x `height` device pixels.
#[buckminster_export]
fn web_event_resized(
    queue: Rid<handle::WebEvents>,
    window: Rid<Window>,
    width: u32,
    height: u32,
) -> Result<(), FfiError> {
    push_event(
        queue,
        "web event resized",
        &EventWindowResized {
            window,
            width,
            height,
        },
    )
}

/// Queues a window's focus gain or loss. A loss first releases every key still down in the window, with no modifiers, as X11 reports focus-out releases.
#[buckminster_export]
fn web_event_focus_changed(
    queue: Rid<handle::WebEvents>,
    window: Rid<Window>,
    focused: bool,
) -> Result<(), FfiError> {
    with_event_queue(queue, "web event focus changed", |queue| {
        if !focused {
            let (released, kept) = std::mem::take(&mut queue.keys_held)
                .into_iter()
                .partition(|held| held.window == window);
            queue.keys_held = kept;
            for held in released {
                queue.events.push(&EventKey {
                    window,
                    keycode: held.keycode,
                    pressed: false,
                    repeat: false,
                    modifiers: Flags::empty(),
                });
            }
        }
        // Releases made while unfocused never arrive.
        queue.modifier_keys_held.clear();
        queue
            .events
            .push(&EventWindowFocusChanged { window, focused });
    })
}

/// Queues a key going down or up in a window. `code` is the DOM event's `code`, a W3C UI Events code, which names the key in KeyCode's vocabulary; one KeyCode doesn't name is Unidentified, as on desktop. `key` is the DOM event's `key`, which says whether the key is a modifier, and `modifiers` the event's own modifier flags, which the queue's held modifier keys correct to the set once the event has applied (buckminster_input::modifiers).
#[buckminster_export]
fn web_event_key(
    queue: Rid<handle::WebEvents>,
    window: Rid<Window>,
    code: &str,
    key: &str,
    pressed: bool,
    repeat: bool,
    modifiers: Flags<KeyModifiers>,
) -> Result<(), FfiError> {
    with_event_queue(queue, "web event key", |queue| {
        let keycode = KeyCode::from_name(code).unwrap_or(KeyCode::Unidentified);
        let recorded = queue
            .keys_held
            .iter()
            .position(|held| held.window == window && held.code == code);
        match (recorded, pressed) {
            (None, true) => queue.keys_held.push(KeyHeld {
                window,
                code: code.to_string(),
                keycode,
            }),
            (Some(index), false) => {
                queue.keys_held.remove(index);
            }
            // A repeat, or the release of a key that went down before focus came.
            _ => {}
        }
        let modifiers = queue.modifier_keys_held.modifiers_for_event(
            modifiers,
            code.to_string(),
            modifier_bit(code, key),
            pressed,
        );
        queue.events.push(&EventKey {
            window,
            keycode,
            pressed,
            repeat,
            modifiers,
        });
    })
}

/// The modifier bit a key sets while held. Desktop judges it by the key's logical meaning without modifiers applied; the DOM's `key` has them applied (Shift+Alt_L is `Meta` on X11's default keymap), so a modifier key's own physical `code` decides instead, and `key` only for any other key, so a remap (Caps Lock as Control) still counts. AltGraph, a level shift, sets none.
fn modifier_bit(code: &str, key: &str) -> Option<KeyModifiers> {
    if key == "AltGraph" {
        return None;
    }
    match code {
        "ShiftLeft" | "ShiftRight" => Some(KeyModifiers::Shift),
        "ControlLeft" | "ControlRight" => Some(KeyModifiers::Control),
        "AltLeft" | "AltRight" => Some(KeyModifiers::Alt),
        "MetaLeft" | "MetaRight" => Some(KeyModifiers::Meta),
        _ => match key {
            "Shift" => Some(KeyModifiers::Shift),
            "Control" => Some(KeyModifiers::Control),
            "Alt" => Some(KeyModifiers::Alt),
            "Meta" => Some(KeyModifiers::Meta),
            _ => None,
        },
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[buckminster_test_support::test]
    fn element_ids_must_be_plain_selectors() {
        let error = web_window_create("a b").expect_err("a space would break the selector");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        let window = web_window_create("buckminster-window-1").expect("a plain id is fine");
        web_window_destroy(window).expect("destroy");
        web_window_destroy(window).expect_err("a destroyed window's handle is stale");
    }

    fn header(record: &[u8]) -> (u64, usize) {
        (
            u64::from_ne_bytes(record[..8].try_into().unwrap()),
            u32::from_ne_bytes(record[8..12].try_into().unwrap()) as usize,
        )
    }

    fn payload<T: EventPayload>(record: &[u8]) -> T {
        let (type_id, size) = header(record);
        assert_eq!(type_id, T::TYPE_ID.raw());
        assert_eq!(size, std::mem::size_of::<T>());
        unsafe { std::ptr::read_unaligned(record[12..].as_ptr().cast::<T>()) }
    }

    #[buckminster_test_support::test]
    fn pushed_events_poll_as_windowing_records_in_order() {
        let queue = web_events_create();
        let window = Rid::<Window>::from_raw(7);
        web_event_resized(queue, window, 640, 360).expect("resized");
        web_event_focus_changed(queue, window, true).expect("focus");
        web_event_key(
            queue,
            window,
            "ShiftLeft",
            "Shift",
            true,
            false,
            Flags::from(KeyModifiers::Shift),
        )
        .expect("known key");
        web_event_key(queue, window, "NotAKey", "x", false, true, Flags::empty())
            .expect("unknown key");
        let mut buf = [0u8; 1024];
        let (written, remaining) = web_events_poll(queue, &mut buf).expect("poll");
        assert_eq!(remaining, 0);
        let mut records = Vec::new();
        let mut at = 0;
        while at < written as usize {
            let (_, size) = header(&buf[at..]);
            records.push(&buf[at..at + 12 + size]);
            at += 12 + size;
        }
        assert_eq!(records.len(), 4);
        let resized: EventWindowResized = payload(records[0]);
        assert_eq!(
            (resized.window, resized.width, resized.height),
            (window, 640, 360)
        );
        let focus: EventWindowFocusChanged = payload(records[1]);
        assert!(focus.focused);
        let shift: EventKey = payload(records[2]);
        assert_eq!(shift.keycode, KeyCode::ShiftLeft);
        assert!(shift.pressed && !shift.repeat);
        assert_eq!(shift.modifiers, Flags::from(KeyModifiers::Shift));
        let unknown: EventKey = payload(records[3]);
        assert_eq!(unknown.keycode, KeyCode::Unidentified);
        assert!(!unknown.pressed && unknown.repeat);
        web_events_destroy(queue).expect("destroy");
    }

    #[buckminster_test_support::test]
    fn queues_are_separate_and_stale_after_destroy() {
        let first = web_events_create();
        let second = web_events_create();
        web_event_focus_changed(first, Rid::from_raw(1), false).expect("push");
        let mut buf = [0u8; 256];
        assert_eq!(web_events_poll(second, &mut buf).expect("poll"), (0, 0));
        web_events_destroy(first).expect("destroy");
        let error = web_event_focus_changed(first, Rid::from_raw(1), true)
            .expect_err("a destroyed queue's handle is stale");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        web_events_destroy(second).expect("destroy");
    }

    // Browsers report a modifier per modifier, not per key: releasing one of two held Shifts reads as Shift gone.
    #[buckminster_test_support::test]
    fn held_modifier_keys_correct_the_browsers_flags_until_focus_changes() {
        let queue = web_events_create();
        let window = Rid::<Window>::from_raw(7);
        let shift = Flags::from(KeyModifiers::Shift);
        web_event_key(queue, window, "ShiftLeft", "Shift", true, false, shift).expect("key");
        web_event_key(queue, window, "ShiftRight", "Shift", true, false, shift).expect("key");
        web_event_key(
            queue,
            window,
            "ShiftLeft",
            "Shift",
            false,
            false,
            Flags::empty(),
        )
        .expect("key");
        web_event_focus_changed(queue, window, false).expect("focus");
        web_event_key(queue, window, "KeyA", "a", true, false, Flags::empty()).expect("key");
        let mut buf = [0u8; 1024];
        let (written, _) = web_events_poll(queue, &mut buf).expect("poll");
        let mut keys = Vec::new();
        let mut at = 0;
        while at < written as usize {
            let (type_id, size) = header(&buf[at..]);
            if type_id == EventKey::TYPE_ID.raw() {
                keys.push(payload::<EventKey>(&buf[at..at + 12 + size]).modifiers);
            }
            at += 12 + size;
        }
        // The fourth is focus loss releasing the right Shift.
        assert_eq!(
            keys,
            vec![shift, shift, shift, Flags::empty(), Flags::empty()]
        );
        web_events_destroy(queue).expect("destroy");
    }

    fn keys(queue: Rid<handle::WebEvents>) -> Vec<String> {
        let mut buf = [0u8; 1024];
        let (written, _) = web_events_poll(queue, &mut buf).expect("poll");
        let mut lines = Vec::new();
        let mut at = 0;
        while at < written as usize {
            let (type_id, size) = header(&buf[at..]);
            let record = &buf[at..at + 12 + size];
            if type_id == EventKey::TYPE_ID.raw() {
                let key: EventKey = payload(record);
                lines.push(format!(
                    "{} {} {:?} {}",
                    key.window.raw(),
                    key.keycode.name(),
                    key.pressed,
                    key.modifiers.bits()
                ));
            } else {
                let focus: EventWindowFocusChanged = payload(record);
                lines.push(format!("{} focus {:?}", focus.window.raw(), focus.focused));
            }
            at += 12 + size;
        }
        lines
    }

    #[buckminster_test_support::test]
    fn focus_loss_releases_the_windows_held_keys_first() {
        let queue = web_events_create();
        let (first, second) = (Rid::<Window>::from_raw(1), Rid::<Window>::from_raw(2));
        let shift = Flags::from(KeyModifiers::Shift);
        web_event_key(queue, first, "KeyW", "w", true, false, Flags::empty()).expect("key");
        web_event_key(queue, first, "ShiftLeft", "Shift", true, false, shift).expect("key");
        web_event_key(queue, first, "KeyW", "W", true, true, shift).expect("repeat");
        web_event_key(queue, second, "KeyQ", "q", true, false, Flags::empty()).expect("key");
        web_event_focus_changed(queue, first, false).expect("focus");
        web_event_focus_changed(queue, second, false).expect("focus");
        assert_eq!(
            keys(queue),
            vec![
                "1 KeyW true 0",
                "1 ShiftLeft true 1",
                "1 KeyW true 1",
                "2 KeyQ true 0",
                "1 KeyW false 0",
                "1 ShiftLeft false 0",
                "1 focus false",
                "2 KeyQ false 0",
                "2 focus false",
            ]
        );
        web_events_destroy(queue).expect("destroy");
    }

    #[buckminster_test_support::test]
    fn modifier_keys_set_their_bit_by_code_and_other_keys_by_dom_key() {
        for (code, key, bit) in [
            ("ShiftLeft", "Shift", Some(KeyModifiers::Shift)),
            ("ControlRight", "Control", Some(KeyModifiers::Control)),
            ("AltLeft", "Alt", Some(KeyModifiers::Alt)),
            // X11's default keymap: Alt with Shift held is Meta_L, and the browser says so in `key`.
            ("AltLeft", "Meta", Some(KeyModifiers::Alt)),
            ("MetaLeft", "Meta", Some(KeyModifiers::Meta)),
            ("AltRight", "AltGraph", None),
            // A remap: Caps Lock acting as Control.
            ("CapsLock", "Control", Some(KeyModifiers::Control)),
            ("CapsLock", "CapsLock", None),
            ("KeyA", "a", None),
        ] {
            assert_eq!(modifier_bit(code, key), bit, "{code} {key}");
        }
    }
}

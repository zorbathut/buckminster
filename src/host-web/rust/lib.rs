//! buckminster-host-web: the web host's Rust half, linked into the wasm executor (buckminster-wasm-root). A web window is a page canvas: the C# platform module (ModulePlatformWeb) puts the canvas in the page and registers it here under a window handle, and the render surface is made from its CSS selector. Page events come the other way: the platform module takes them from the page each pump and pushes them here, onto its own event queue, where they are translated into the windowing vocabulary and polled as event-wire records, as desktop's are. It compiles natively too, so the FFI dump sees its exports; only surface creation needs the web provider.

pub mod handle;

use std::sync::Mutex;

use buckminster_core::event::{EventPayload, EventQueue};
use buckminster_core::ffi::{FfiCode, FfiError, buckminster_export};
use buckminster_core::rid::{Rid, RidAllocator};
use buckminster_windowing::handle::Window;
use buckminster_windowing::{EventWindowFocusChanged, EventWindowResized};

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

/// Queues a window's focus gain or loss.
#[buckminster_export]
fn web_event_focus_changed(
    queue: Rid<handle::WebEvents>,
    window: Rid<Window>,
    focused: bool,
) -> Result<(), FfiError> {
    push_event(
        queue,
        "web event focus changed",
        &EventWindowFocusChanged { window, focused },
    )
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
}

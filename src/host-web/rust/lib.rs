//! buckminster-host-web: the web host's Rust half, linked into the wasm executor (buckminster-wasm-root). A web window is a page canvas: the C# platform module (ModulePlatformWeb) puts the canvas in the page and registers it here under a window handle, and the render surface is made from its CSS selector. Page events come the other way: the platform module takes them from the page each pump and pushes them here, onto its own event queue, where they are translated into the windowing vocabulary and polled as event-wire records, as desktop's are. It compiles natively too, so the FFI dump sees its exports; only surface creation needs the web provider.

pub mod frames;
pub mod handle;
mod page;
mod semantics;

use std::panic::{AssertUnwindSafe, catch_unwind, resume_unwind};

use buckminster_core::event::EventQueue;
use buckminster_core::ffi::{FfiCode, FfiError, Flags, buckminster_export};
use buckminster_core::lock::Mutex;
use buckminster_core::lock_class;
use buckminster_core::rid::{Rid, RidAllocator};
#[cfg(target_os = "emscripten")]
use buckminster_core::thread::ThreadOwner;
use buckminster_input::keycode::KeyCode;
use buckminster_input::{KeyModifiers, MouseButton, TextDeleteDirection};
use buckminster_windowing::handle::Window;
use buckminster_windowing::input::WindowInput;
use buckminster_windowing::metrics::{Insets, WindowMetrics};
use buckminster_windowing::text::TextNormalizer;
use buckminster_windowing::{EventSemanticAction, EventSemanticsActive};

struct WebWindow {
    // The canvas's element id, and the selector naming it.
    id: String,
    selector: String,
}

// Process-wide like the desktop platform, and thread-bound like it: one page, one set of canvases, whatever the demesnes, and every call from the thread that made the first, the one the page hands its canvases to. Windows and event queues share the binding.
#[cfg(target_os = "emscripten")]
static OWNER: ThreadOwner = ThreadOwner::new();
lock_class! { LOCK_WEB_WINDOWS }
static WINDOWS: Mutex<Option<RidAllocator<Window, WebWindow>>> =
    Mutex::new(&LOCK_WEB_WINDOWS, None);

// Natively this crate exists only for the FFI dump and its unit tests, which libtest runs on threads of their own, so the binding holds on the web alone.
fn bind() -> Result<(), FfiError> {
    #[cfg(target_os = "emscripten")]
    OWNER.claim_or_verify("the web platform (buckminster_web_*)")?;
    Ok(())
}

#[track_caller]
fn with_windows<R>(
    body: impl FnOnce(&mut RidAllocator<Window, WebWindow>) -> Result<R, FfiError>,
) -> Result<R, FfiError> {
    bind()?;
    with_contained(&WINDOWS, "host-web::windows", body)
}

// Runs body on a registry, created on first use, with the panic caught inside the lock and re-raised after it drops: the export's guard still reports Panic, and the registry stays usable rather than poisoned for every later call, as desktop's platform state is (ARCHITECTURE.md "Poison policy": unscoped exports poison nothing).
#[track_caller]
fn with_contained<M, T, R>(
    registry: &Mutex<Option<RidAllocator<M, T>>>,
    allocator_name: &'static str,
    body: impl FnOnce(&mut RidAllocator<M, T>) -> Result<R, FfiError>,
) -> Result<R, FfiError> {
    let outcome = {
        let mut guard = registry
            .lock()
            .expect("web registry poisoned: a panic escaped its containment");
        catch_unwind(AssertUnwindSafe(|| {
            body(guard.get_or_insert_with(|| RidAllocator::new(allocator_name)))
        }))
    };
    outcome.unwrap_or_else(|payload| resume_unwind(payload))
}

/// The thread the page hands this platform's canvases to (emscripten's pthread for it), for host.js `createCanvas`: the platform's own thread when it is a worker, as on a threaded build, or 0 when it is the page's thread, which keeps its canvases in the page.
#[buckminster_export(ret_names(thread))]
fn web_platform_canvas_thread() -> Result<u64, FfiError> {
    bind()?;
    Ok(page::canvas_thread())
}

/// Whether the browser has stored everything the game wrote to its storage, for `Storage.AreKept`. Any thread may ask: the page answers.
#[buckminster_export(ret_names(kept))]
fn web_storage_kept() -> Result<bool, FfiError> {
    Ok(page::storage_kept())
}

/// Registers the page element `element_id` (a canvas the caller made, handed to this thread if `web_platform_canvas_thread` said so, which may join the page only after this) as a window and returns its handle.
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
    with_windows(|windows| {
        // A transferred canvas arrives after this returns, when the thread next takes a message, so it is always expected first.
        page::canvas_want(element_id);
        Ok(windows.insert(WebWindow {
            id: element_id.to_string(),
            selector: format!("#{element_id}"),
        }))
    })
}

/// Forgets a window; the caller removes its canvas from the page.
#[buckminster_export]
fn web_window_destroy(window: Rid<Window>) -> Result<(), FfiError> {
    with_windows(|windows| match windows.remove(window) {
        Ok(entry) => {
            page::canvas_forget(&entry.id);
            Ok(())
        }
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
lock_class! { LOCK_WEB_EVENT_QUEUES }
static EVENT_QUEUES: Mutex<Option<RidAllocator<handle::WebEvents, WebEvents>>> =
    Mutex::new(&LOCK_WEB_EVENT_QUEUES, None);

struct WebEvents {
    events: EventQueue,
    // Keys by DOM `code`, which names even a key KeyCode doesn't; buttons by their DOM `button` number; contacts by DOM `pointerId`.
    input: WindowInput<String, i32, i32>,
    // Seeded per window at creation (web_events_window_created), forgotten at its destruction (web_events_window_destroyed).
    metrics: WindowMetrics,
    text: TextNormalizer,
    #[cfg(feature = "gamepad")]
    pads: buckminster_gamepad::web::WebPads,
}

#[track_caller]
fn with_event_queues<R>(
    body: impl FnOnce(&mut RidAllocator<handle::WebEvents, WebEvents>) -> Result<R, FfiError>,
) -> Result<R, FfiError> {
    bind()?;
    with_contained(&EVENT_QUEUES, "host-web::event-queues", body)
}

#[track_caller]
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

/// Creates a platform instance's event queue, which the page's events are pushed onto and polled from.
#[buckminster_export(ret_names(queue))]
fn web_events_create() -> Result<Rid<handle::WebEvents>, FfiError> {
    with_event_queues(|queues| {
        Ok(queues.insert(WebEvents {
            events: EventQueue::new(),
            input: WindowInput::default(),
            metrics: WindowMetrics::default(),
            text: TextNormalizer::default(),
            #[cfg(feature = "gamepad")]
            pads: buckminster_gamepad::web::WebPads::default(),
        }))
    })
}

/// Tells the queue a window's client size in device pixels and display scale as its creation reported them to the engine, so the page's first observations of the same values report nothing and any difference is reported. Before the page starts the window's events.
#[buckminster_export]
fn web_events_window_created(
    queue: Rid<handle::WebEvents>,
    window: Rid<Window>,
    width: u32,
    height: u32,
    scale: f32,
) -> Result<(), FfiError> {
    with_event_queue(queue, "web events window created", |queue| {
        // The page's insets come with the canvas's first observations, since it is laid out only then.
        queue
            .metrics
            .created(window, width, height, scale, Insets::default())
    })
}

/// Tells the queue a window is gone, so its held keys, size and scale are forgotten and a report the page queued for it before it went is dropped.
#[buckminster_export]
fn web_events_window_destroyed(
    queue: Rid<handle::WebEvents>,
    window: Rid<Window>,
) -> Result<(), FfiError> {
    with_event_queue(queue, "web events window destroyed", |queue| {
        queue.input.forget(window);
        queue.metrics.forget(window)
    })
}

/// Starts or stops the queue's pads (`IPlatformGamepads`): while started, the page's pad snapshots become pad records. Refused by a build that doesn't link the gamepad package, which a game without the gamepad module never asks for.
#[buckminster_export]
fn web_events_gamepads(queue: Rid<handle::WebEvents>, started: bool) -> Result<(), FfiError> {
    gamepads(queue, started)
}

#[cfg(feature = "gamepad")]
fn gamepads(queue: Rid<handle::WebEvents>, started: bool) -> Result<(), FfiError> {
    with_event_queue(queue, "web events gamepads", |queue| {
        if started {
            queue.pads.start();
        } else {
            queue.pads.stop();
        }
    })
}

#[cfg(not(feature = "gamepad"))]
fn gamepads(_queue: Rid<handle::WebEvents>, _started: bool) -> Result<(), FfiError> {
    Err(FfiError::new(
        FfiCode::External,
        "web events gamepads: this build doesn't link the gamepad package",
    ))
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

/// Queues one pump's page events, as host.js `takeEvents` encodes them: a record per line, its fields split by tabs, the kind first, then the window's handle in decimal and the kind's own fields in this order:
///
/// - `resized`: width, height (device pixels)
/// - `scale`: scale (the page's `devicePixelRatio`)
/// - `safearea`: left, top, right, bottom (device pixels in from the canvas's edges)
/// - `focus`: focused
/// - `key`: code, key, pressed, repeat, composing (the page's text element was composing: the key is the IME's), then the modifiers
/// - `text`: session, how (`typed`, `commit` or `paste`), text
/// - `preedit`: session, text, has_cursor, cursor_start, cursor_end (UTF-16 offsets into the text, as the page counts)
/// - `delete`: backward
/// - `mouse`: x, y, css_width, css_height, device_width, device_height, pointer (the pointer event it comes from: `down`, `up` or `move`, `PointerEvent`), button, buttons, then the modifiers
/// - `crossed`: over
/// - `wheel`: x, y, css_width, css_height, device_width, device_height, wheel_delta_x, wheel_delta_y (the event's legacy `wheelDeltaX`, `wheelDeltaY`), then the modifiers
/// - `cancel`: nothing more
/// - `touch`: x, y, css_width, css_height, device_width, device_height, pointer_id (the DOM's), touch (the pointer event it comes from: `down`, `move`, `up` or `cancel`)
/// - `semantics`: active (the page's accessibility mirror is on; it always is, from a window's start)
/// - `action`: node (its id, decimal), action (`semantics::action_name`'s), number, text (percent-encoded): assistive tech's request of a mirrored node
/// - `pad`, with `-` for the window (a pad addresses none): index, id, mapping (both percent-encoded), buttons and axes (each a comma-separated list of values, empty for none): one pad's snapshot, the page's samples taken on its animation frames while the pads are started
/// - `padgone`, with `-` for the window: index, where a pad was and isn't
/// - `lifecycle`, with `-` for the window (it is the app's): suspended, the page having been hidden or shown again
/// - `problem`, with `-` for the window: message (percent-encoded), logged as an error: something that went wrong in the page outside any call of the engine's
///
/// Booleans are `0` or `1`, numbers are JS's own decimal form, `code`, `key` and text are percent-encoded (`encodeURIComponent`), since a key can be any character, a session is the text-input session the page last heard of when the record was queued, and the modifiers are four booleans: shift, control, alt, meta. Each record is translated as the matching `web_event_*` function below describes. The page wrote every record, so a malformed one is an engine bug and fails the push, queueing nothing after it.
#[buckminster_export]
fn web_events_push(queue: Rid<handle::WebEvents>, records: &str) -> Result<(), FfiError> {
    for record in records.split('\n').filter(|record| !record.is_empty()) {
        push_record(queue, record)?;
    }
    // The pump's end, when the focus it ends with is known.
    #[cfg(feature = "gamepad")]
    with_event_queue(queue, "web events push", |queue| {
        let focused = queue.input.any_focused();
        queue.pads.pump(&mut queue.events, focused);
    })?;
    Ok(())
}

fn push_record(queue: Rid<handle::WebEvents>, record: &str) -> Result<(), FfiError> {
    let mut fields = Fields {
        record,
        parts: record.split('\t'),
    };
    let kind = fields.text_raw("kind")?;
    if kind == "pad" || kind == "padgone" {
        return push_pad_record(queue, kind, fields);
    }
    if kind == "lifecycle" {
        fields.no_window()?;
        let suspended = fields.bool("suspended")?;
        fields.finish()?;
        return web_event_lifecycle(queue, suspended);
    }
    if kind == "problem" {
        fields.no_window()?;
        let message = fields.text("message")?;
        fields.finish()?;
        log::error!("{message}");
        return Ok(());
    }
    let window = Rid::<Window>::from_raw(fields.parse::<u64>("window")?);
    match kind {
        "resized" => web_event_resized(
            queue,
            window,
            fields.parse("width")?,
            fields.parse("height")?,
        ),
        "scale" => web_event_scale_changed(queue, window, fields.parse("scale")?),
        "safearea" => {
            let safe_area = Insets {
                left: fields.parse("left")?,
                top: fields.parse("top")?,
                right: fields.parse("right")?,
                bottom: fields.parse("bottom")?,
            };
            with_event_queue(queue, "web event safe area", |queue| {
                queue
                    .metrics
                    .safe_area_changed(&mut queue.events, window, safe_area)
            })
        }
        "focus" => web_event_focus_changed(queue, window, fields.bool("focused")?),
        "key" => {
            let code = fields.text("code")?;
            let key = fields.text("key")?;
            let pressed = fields.bool("pressed")?;
            let repeat = fields.bool("repeat")?;
            let composing = fields.bool("composing")?;
            web_event_key(
                queue,
                window,
                &code,
                &key,
                pressed,
                repeat,
                composing,
                fields.modifiers()?,
            )
        }
        "text" => {
            let session = fields.parse("session")?;
            let how = fields.text_raw("how")?;
            let text = fields.text("text")?;
            with_event_queue(queue, "web event text", |queue| {
                queue.text.set_session(window, session);
                match how {
                    "typed" => {
                        queue
                            .text
                            .typed(&mut queue.events, window, &text, true, Flags::empty())
                    }
                    "commit" => queue.text.commit(&mut queue.events, window, &text),
                    "paste" => queue.text.paste(&mut queue.events, window, &text),
                    _ => return Err(format!("unknown text input '{how}'")),
                }
                Ok(())
            })?
            .map_err(|why| fields.error(why))
        }
        "preedit" => {
            let session = fields.parse("session")?;
            let text = fields.text("text")?;
            let has_cursor = fields.bool("has_cursor")?;
            let start: usize = fields.parse("cursor_start")?;
            let end: usize = fields.parse("cursor_end")?;
            let cursor = if has_cursor {
                match (utf16_to_byte(&text, start), utf16_to_byte(&text, end)) {
                    (Some(start), Some(end)) => Some((start, end)),
                    _ => {
                        return Err(fields.error(format!(
                            "the composition cursor {start}..{end} isn't within its text"
                        )));
                    }
                }
            } else {
                None
            };
            with_event_queue(queue, "web event preedit", |queue| {
                queue.text.set_session(window, session);
                queue.text.preedit(&mut queue.events, window, &text, cursor);
            })
        }
        "delete" => {
            let direction = if fields.bool("backward")? {
                TextDeleteDirection::Backward
            } else {
                TextDeleteDirection::Forward
            };
            with_event_queue(queue, "web event delete", |queue| {
                queue.text.delete(&mut queue.events, window, direction);
            })
        }
        "mouse" => web_event_mouse(
            queue,
            window,
            fields.parse("x")?,
            fields.parse("y")?,
            fields.parse("css_width")?,
            fields.parse("css_height")?,
            fields.parse("device_width")?,
            fields.parse("device_height")?,
            fields.parse("pointer")?,
            fields.parse("button")?,
            fields.parse("buttons")?,
            fields.modifiers()?,
        ),
        "crossed" => web_event_mouse_crossed(queue, window, fields.bool("over")?),
        "wheel" => web_event_mouse_wheel(
            queue,
            window,
            fields.parse("x")?,
            fields.parse("y")?,
            fields.parse("css_width")?,
            fields.parse("css_height")?,
            fields.parse("device_width")?,
            fields.parse("device_height")?,
            fields.parse("wheel_delta_x")?,
            fields.parse("wheel_delta_y")?,
            fields.modifiers()?,
        ),
        "cancel" => web_event_mouse_cancel(queue, window),
        "touch" => {
            let x = fields.parse("x")?;
            let y = fields.parse("y")?;
            let css_width = fields.parse("css_width")?;
            let css_height = fields.parse("css_height")?;
            let device_width = fields.parse("device_width")?;
            let device_height = fields.parse("device_height")?;
            let id = fields.parse("pointer_id")?;
            let touch = fields.text_raw("touch")?;
            let (x, y) = device_position(x, y, css_width, css_height, device_width, device_height);
            with_event_queue(queue, "web event touch", |queue| {
                let events = &mut queue.events;
                match touch {
                    "down" => queue.input.touch.down(events, window, id, x, y),
                    "move" => queue.input.touch.moved(events, window, &id, x, y),
                    "up" => queue.input.touch.up(events, window, &id, x, y),
                    "cancel" => queue.input.touch.cancel(events, window, &id),
                    _ => return Err(format!("unknown touch '{touch}'")),
                }
                Ok(())
            })?
            .map_err(|why| fields.error(why))
        }
        "semantics" => {
            let active = fields.bool("active")?;
            with_event_queue(queue, "web event semantics", |queue| {
                queue.events.push(&EventSemanticsActive { window, active });
            })
        }
        "action" => {
            let node = fields.parse("node")?;
            let name = fields.text_raw("action")?;
            let Some(action) = semantics::action_named(name) else {
                return Err(fields.error(format!("unknown action '{name}'")));
            };
            let number = fields.parse("number")?;
            let text = fields.text("text")?;
            with_event_queue(queue, "web event action", |queue| {
                queue.events.push_tail(
                    &EventSemanticAction {
                        window,
                        node,
                        action,
                        number,
                    },
                    text.as_bytes(),
                );
            })
        }
        _ => Err(fields.error(format!("unknown kind '{kind}'"))),
    }?;
    fields.finish()
}

// A pad record, read whether or not this build links the gamepad package, so a malformed one fails the push either way.
fn push_pad_record(
    queue: Rid<handle::WebEvents>,
    kind: &str,
    mut fields: Fields<'_>,
) -> Result<(), FfiError> {
    fields.no_window()?;
    let index: u32 = fields.parse("index")?;
    if kind == "padgone" {
        fields.finish()?;
        return pad_gone(queue, index);
    }
    let id = fields.text("id")?;
    let mapping = fields.text("mapping")?;
    let buttons = fields.values("buttons")?;
    let axes = fields.values("axes")?;
    fields.finish()?;
    pad_snapshot(queue, index, &id, &mapping, &buttons, &axes)
}

#[cfg(feature = "gamepad")]
fn pad_snapshot(
    queue: Rid<handle::WebEvents>,
    index: u32,
    id: &str,
    mapping: &str,
    buttons: &[f32],
    axes: &[f32],
) -> Result<(), FfiError> {
    with_event_queue(queue, "web event pad", |queue| {
        queue.pads.snapshot(index, id, mapping, buttons, axes)
    })
}

#[cfg(feature = "gamepad")]
fn pad_gone(queue: Rid<handle::WebEvents>, index: u32) -> Result<(), FfiError> {
    with_event_queue(queue, "web event pad gone", |queue| queue.pads.gone(index))
}

// The page sends pad records only once started, which this build refuses.
#[cfg(not(feature = "gamepad"))]
fn pad_snapshot(
    _queue: Rid<handle::WebEvents>,
    _index: u32,
    _id: &str,
    _mapping: &str,
    _buttons: &[f32],
    _axes: &[f32],
) -> Result<(), FfiError> {
    Err(FfiError::new(
        FfiCode::External,
        "web event pad: this build doesn't link the gamepad package, so its pads were never started",
    ))
}

#[cfg(not(feature = "gamepad"))]
fn pad_gone(_queue: Rid<handle::WebEvents>, _index: u32) -> Result<(), FfiError> {
    Err(FfiError::new(
        FfiCode::External,
        "web event pad gone: this build doesn't link the gamepad package, so its pads were never started",
    ))
}

// One record's fields, read in order, each failure naming the field and the record.
struct Fields<'a> {
    record: &'a str,
    parts: std::str::Split<'a, char>,
}

impl<'a> Fields<'a> {
    fn error(&self, what: String) -> FfiError {
        FfiError::new(
            FfiCode::InvalidArgument,
            format!(
                "web events push: {what} in page event record {:?}",
                self.record
            ),
        )
    }

    fn text_raw(&mut self, name: &str) -> Result<&'a str, FfiError> {
        match self.parts.next() {
            Some(field) => Ok(field),
            None => Err(self.error(format!("missing field {name}"))),
        }
    }

    // The window field of a record that addresses none.
    fn no_window(&mut self) -> Result<(), FfiError> {
        match self.text_raw("window")? {
            "-" => Ok(()),
            other => Err(self.error(format!(
                "field window is {other:?}, not '-': this kind addresses no window"
            ))),
        }
    }

    fn parse<T: std::str::FromStr>(&mut self, name: &str) -> Result<T, FfiError> {
        let field = self.text_raw(name)?;
        field.parse().map_err(|_| {
            self.error(format!(
                "field {name} is {field:?}, not a {}",
                std::any::type_name::<T>()
            ))
        })
    }

    fn bool(&mut self, name: &str) -> Result<bool, FfiError> {
        match self.text_raw(name)? {
            "0" => Ok(false),
            "1" => Ok(true),
            field => Err(self.error(format!("field {name} is {field:?}, not 0 or 1"))),
        }
    }

    fn text(&mut self, name: &str) -> Result<String, FfiError> {
        let field = self.text_raw(name)?;
        percent_decode(field).ok_or_else(|| {
            self.error(format!(
                "field {name} is {field:?}, not percent-encoded UTF-8"
            ))
        })
    }

    // A comma-separated list of finite numbers, empty for none.
    fn values(&mut self, name: &str) -> Result<Vec<f32>, FfiError> {
        let field = self.text_raw(name)?;
        if field.is_empty() {
            return Ok(Vec::new());
        }
        field
            .split(',')
            .map(|value| value.parse::<f32>().ok().filter(|value| value.is_finite()))
            .collect::<Option<Vec<f32>>>()
            .ok_or_else(|| {
                self.error(format!(
                    "field {name} is {field:?}, not a comma-separated list of finite numbers"
                ))
            })
    }

    fn modifiers(&mut self) -> Result<Flags<KeyModifiers>, FfiError> {
        let mut held = Flags::empty();
        for (name, bit) in [
            ("shift", KeyModifiers::Shift),
            ("control", KeyModifiers::Control),
            ("alt", KeyModifiers::Alt),
            ("meta", KeyModifiers::Meta),
        ] {
            if self.bool(name)? {
                held |= bit;
            }
        }
        Ok(held)
    }

    fn finish(mut self) -> Result<(), FfiError> {
        match self.parts.next() {
            None => Ok(()),
            Some(extra) => Err(self.error(format!("unexpected field {extra:?} after the last"))),
        }
    }
}

// A UTF-16 offset into text (as the page counts) as a byte offset, or None past the end or inside a character.
fn utf16_to_byte(text: &str, offset: usize) -> Option<usize> {
    let mut units = 0;
    for (byte, character) in text.char_indices() {
        if units == offset {
            return Some(byte);
        }
        units += character.len_utf16();
    }
    (units == offset).then_some(text.len())
}

// encodeURIComponent's inverse: %XX escapes are UTF-8 bytes. None for a broken escape or bytes that aren't UTF-8.
fn percent_decode(text: &str) -> Option<String> {
    let bytes = text.as_bytes();
    let mut decoded = Vec::with_capacity(bytes.len());
    let mut at = 0;
    while at < bytes.len() {
        if bytes[at] == b'%' {
            let hex = text.get(at + 1..at + 3)?;
            decoded.push(u8::from_str_radix(hex, 16).ok()?);
            at += 3;
        } else {
            decoded.push(bytes[at]);
            at += 1;
        }
    }
    String::from_utf8(decoded).ok()
}

/// A window's canvas measured `width` x `height` device pixels: queued as a resize when that differs from the size last reported.
fn web_event_resized(
    queue: Rid<handle::WebEvents>,
    window: Rid<Window>,
    width: u32,
    height: u32,
) -> Result<(), FfiError> {
    with_event_queue(queue, "web event resized", |queue| {
        queue
            .metrics
            .resized(&mut queue.events, window, width, height)
    })
}

/// The page's device pixel ratio is `scale`: queued as the window's scale change when that differs from the scale last reported.
fn web_event_scale_changed(
    queue: Rid<handle::WebEvents>,
    window: Rid<Window>,
    scale: f32,
) -> Result<(), FfiError> {
    with_event_queue(queue, "web event scale", |queue| {
        queue
            .metrics
            .scale_changed(&mut queue.events, window, scale)
    })
}

/// Queues a window's focus gain or loss.
fn web_event_focus_changed(
    queue: Rid<handle::WebEvents>,
    window: Rid<Window>,
    focused: bool,
) -> Result<(), FfiError> {
    with_event_queue(queue, "web event focus changed", |queue| {
        queue
            .input
            .focus_changed(&mut queue.events, window, focused);
    })
}

/// Queues the app's suspension, ending everything held first, or its resumption.
fn web_event_lifecycle(queue: Rid<handle::WebEvents>, suspended: bool) -> Result<(), FfiError> {
    with_event_queue(queue, "web event lifecycle", |queue| {
        if suspended {
            queue.input.suspend(&mut queue.events, |events| {
                #[cfg(feature = "gamepad")]
                queue.pads.pump(events, false);
                #[cfg(not(feature = "gamepad"))]
                let _ = events;
            });
        } else {
            queue.input.resume(&mut queue.events);
        }
    })
}

/// Queues a key going down or up in a window. `code` is the DOM event's `code`, a W3C UI Events code, which names the key in KeyCode's vocabulary; one KeyCode doesn't name is Unidentified, as on desktop. `key` is the DOM event's `key`, which says whether the key is a modifier, and `modifiers` the event's own modifier flags, which the queue's held modifier keys correct to the set once the event has applied (buckminster_input::modifiers).
#[allow(clippy::too_many_arguments)]
fn web_event_key(
    queue: Rid<handle::WebEvents>,
    window: Rid<Window>,
    code: &str,
    key: &str,
    pressed: bool,
    repeat: bool,
    composing: bool,
    modifiers: Flags<KeyModifiers>,
) -> Result<(), FfiError> {
    with_event_queue(queue, "web event key", |queue| {
        // Every report the page made, as on desktop.
        let bit = modifier_bit(code, key);
        let held = queue.input.modifier_keys_held.modifiers_for_event(
            modifiers,
            code.to_string(),
            bit,
            pressed,
        );
        // A key pressed into a composition is the IME's: it and its release go no further.
        if !queue
            .input
            .ime_keys
            .deliver(window, code.to_string(), pressed, composing && pressed)
        {
            return;
        }
        let keycode = KeyCode::from_name(code).unwrap_or(KeyCode::Unidentified);
        let character = key_character(key, modifiers);
        queue.input.keys.key(
            &mut queue.events,
            window,
            code.to_string(),
            keycode,
            character,
            bit.is_some(),
            pressed,
            repeat,
            held,
        );
    })
}

/// The character a key types with no modifiers held, as EventKey carries it, from the DOM's `key`, which has the modifiers applied: Shift and Caps Lock are undone for a letter, and a character typed with Alt (AltGr on Windows, Option on macOS) reads as 0, since what the key types without it is unknown here. A key whose `key` isn't one printable character (Enter, `Dead`) types none.
fn key_character(key: &str, modifiers: Flags<KeyModifiers>) -> u32 {
    let mut chars = key.chars();
    let (Some(only), None) = (chars.next(), chars.next()) else {
        return 0;
    };
    if only.is_control() || modifiers.contains(KeyModifiers::Alt) {
        return 0;
    }
    // Lowercased whatever Shift says, since Caps Lock uppercases a letter too.
    let mut lower = only.to_lowercase();
    if let (Some(unshifted), None) = (lower.next(), lower.next()) {
        return unshifted as u32;
    }
    only as u32
}

/// One page mouse report's position in the window's device pixels: `x`, `y` are CSS pixels from the canvas's content box, which is `css_width` x `css_height` CSS pixels and `device_width` x `device_height` device pixels, the size the window last reported, so positions and `Window.Width` agree by construction.
fn device_position(
    x: f64,
    y: f64,
    css_width: f64,
    css_height: f64,
    device_width: u32,
    device_height: u32,
) -> (f32, f32) {
    let scale = |value: f64, css: f64, device: u32| -> f32 {
        if css > 0.0 {
            (value * f64::from(device) / css) as f32
        } else {
            // A collapsed canvas: nothing to scale by, and nothing inside.
            0.0
        }
    };
    (
        scale(x, css_width, device_width),
        scale(y, css_height, device_height),
    )
}

/// A DOM `button` number's button: 0 main, 1 auxiliary, 2 secondary, 3 back, 4 forward (W3C UI Events). Any other, such as a pen's eraser (5), is Unidentified.
fn mouse_button_from_dom(button: i32) -> MouseButton {
    match button {
        0 => MouseButton::Left,
        1 => MouseButton::Middle,
        2 => MouseButton::Right,
        3 => MouseButton::Back,
        4 => MouseButton::Forward,
        _ => MouseButton::Unidentified,
    }
}

/// The pointer event a page mouse report comes from (`pointerdown`, `pointerup`, `pointermove`), which says which way its `button` went: a pointerdown is its button's press and a pointerup its release (Pointer Events fires them only for the first button down and the last one up), while a pointermove carries a chorded button's change, which only the `buttons` mask tells the direction of.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum PointerEvent {
    Down,
    Up,
    Move,
}

impl std::str::FromStr for PointerEvent {
    type Err = ();

    fn from_str(name: &str) -> Result<PointerEvent, ()> {
        match name {
            "down" => Ok(PointerEvent::Down),
            "up" => Ok(PointerEvent::Up),
            "move" => Ok(PointerEvent::Move),
            _ => Err(()),
        }
    }
}

/// A DOM `button` number's bit in the `buttons` mask, which orders the auxiliary and secondary buttons the other way round.
fn dom_button_bit(button: i32) -> u32 {
    match button {
        1 => 4,
        2 => 2,
        _ => 1u32.checked_shl(button as u32).unwrap_or(0),
    }
}

/// What the DOM's legacy `wheelDelta` counts to a notch, on every browser and platform: the one wheel measure browsers agree on. Their standard deltas don't: one notch is 120 CSS px in Chrome, 100 px in Firefox on Windows and 6 lines in Firefox under GTK, and a page reading `deltaMode` first changes Firefox's unit.
const WHEEL_DELTA_PER_NOTCH: f32 = 120.0;

/// A DOM wheel event's legacy `wheelDeltaX`, `wheelDeltaY` in notches, signed as `EventMouseWheel` is: a positive `wheelDeltaY` is the wheel rolled away from the user, as ours; a positive `wheelDeltaX` is the wheel tilted left (it is the negated `deltaX`), so x flips.
fn wheel_notches(wheel_delta_x: f64, wheel_delta_y: f64) -> (f32, f32) {
    // Zero added so an unscrolled axis reads 0, never -0 (negating 0 makes one, and the DOM can report one).
    (
        0.0 - wheel_delta_x as f32 / WHEEL_DELTA_PER_NOTCH + 0.0,
        wheel_delta_y as f32 / WHEEL_DELTA_PER_NOTCH + 0.0,
    )
}

/// Queues a page mouse report in a window: the mouse at (`x`, `y`), positioned as `device_position` describes, and `button` (the DOM's: the button whose press or release this is, -1 for none) changed the way its `pointer` event says, or, on a pointermove, to whether `buttons` (the DOM mask of buttons down) holds it. A button pressed or released while another is held arrives on a pointermove, which is why every report can carry a change. The mask says nothing more: a button already down when the mouse came in, or still down after its window let it go, is no press. `modifiers` are the event's own flags, reported as they are.
// The page's raw report, field for field: a struct for it would be a mirrored type with one producer.
#[allow(clippy::too_many_arguments)]
fn web_event_mouse(
    queue: Rid<handle::WebEvents>,
    window: Rid<Window>,
    x: f64,
    y: f64,
    css_width: f64,
    css_height: f64,
    device_width: u32,
    device_height: u32,
    pointer: PointerEvent,
    button: i32,
    buttons: u32,
    modifiers: Flags<KeyModifiers>,
) -> Result<(), FfiError> {
    with_event_queue(queue, "web event mouse", |queue| {
        let (x, y) = device_position(x, y, css_width, css_height, device_width, device_height);
        queue
            .input
            .mouse
            .moved(&mut queue.events, window, x, y, modifiers);
        if button >= 0 {
            // The event over the mask where they disagree: Firefox on Linux leaves the back and forward buttons out of the mask (WAITING.md "Firefox on Linux: Back and Forward missing from `buttons`").
            let pressed = match pointer {
                PointerEvent::Down => true,
                PointerEvent::Up => false,
                PointerEvent::Move => buttons & dom_button_bit(button) != 0,
            };
            queue.input.mouse.button(
                &mut queue.events,
                window,
                button,
                mouse_button_from_dom(button),
                pressed,
                modifiers,
            );
        }
    })
}

/// Queues the mouse entering (`over`) or leaving a window's canvas.
fn web_event_mouse_crossed(
    queue: Rid<handle::WebEvents>,
    window: Rid<Window>,
    over: bool,
) -> Result<(), FfiError> {
    with_event_queue(queue, "web event mouse crossed", |queue| {
        queue.input.mouse.crossed(&mut queue.events, window, over);
    })
}

/// Queues a wheel turn in a window: the DOM event's legacy `wheel_delta_x`, `wheel_delta_y` (see `wheel_notches`), at the mouse's last reported position, as desktop's are; the event's own position, as `web_event_mouse` takes one, counts only before there is one, since it is in whole CSS pixels, coarser than the pointer events'.
#[allow(clippy::too_many_arguments)]
fn web_event_mouse_wheel(
    queue: Rid<handle::WebEvents>,
    window: Rid<Window>,
    x: f64,
    y: f64,
    css_width: f64,
    css_height: f64,
    device_width: u32,
    device_height: u32,
    wheel_delta_x: f64,
    wheel_delta_y: f64,
    modifiers: Flags<KeyModifiers>,
) -> Result<(), FfiError> {
    let (notches_x, notches_y) = wheel_notches(wheel_delta_x, wheel_delta_y);
    with_event_queue(queue, "web event mouse wheel", |queue| {
        let at = device_position(x, y, css_width, css_height, device_width, device_height);
        queue.input.mouse.wheel(
            &mut queue.events,
            window,
            notches_x,
            notches_y,
            Some(at),
            modifiers,
        );
    })
}

/// Queues the browser giving up on a window's mouse buttons (pointercancel, or pointer capture lost with buttons down): every button still held there is released.
fn web_event_mouse_cancel(
    queue: Rid<handle::WebEvents>,
    window: Rid<Window>,
) -> Result<(), FfiError> {
    with_event_queue(queue, "web event mouse cancel", |queue| {
        queue.input.mouse.release_all(&mut queue.events, window);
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
    use buckminster_core::event::EventPayload;
    use buckminster_core::lifecycle::{EventLifecycle, LifecycleEvent};
    use buckminster_windowing::{
        EventKey, EventTextDelete, EventTextInsert, EventTextPreedit, EventTouch,
        EventWindowFocusChanged, EventWindowResized, EventWindowScaleChanged,
    };

    // The same keys desktop's key_character pins, read from the DOM's `key`: the hosts agree where the web can know the answer.
    #[buckminster_test_support::test]
    fn key_characters_undo_shift_and_name_no_character_for_other_keys() {
        let none = Flags::empty();
        assert_eq!(key_character("z", none), 'z' as u32);
        assert_eq!(
            key_character("Z", Flags::from(KeyModifiers::Shift)),
            'z' as u32
        );
        assert_eq!(key_character("я", none), 'я' as u32);
        assert_eq!(
            key_character("Я", Flags::from(KeyModifiers::Shift)),
            'я' as u32
        );
        assert_eq!(
            key_character("z", Flags::from(KeyModifiers::Control)),
            'z' as u32,
            "Control changes nothing the DOM reports"
        );
        assert_eq!(
            key_character("@", Flags::from(KeyModifiers::Alt)),
            0,
            "AltGr's level is unknown here"
        );
        assert_eq!(key_character("Enter", none), 0);
        assert_eq!(key_character("Dead", none), 0);
    }

    #[buckminster_test_support::test]
    fn element_ids_must_be_plain_selectors() {
        let error = web_window_create("a b").expect_err("a space would break the selector");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        let window = web_window_create("buckminster-window-1").expect("a plain id is fine");
        web_window_destroy(window).expect("destroy");
        web_window_destroy(window).expect_err("a destroyed window's handle is stale");
    }

    // The registries are process-wide, so a poisoned lock would break every later web call, unlike desktop's, which a panic leaves usable.
    #[buckminster_test_support::test]
    fn a_panicking_registry_body_leaves_the_registries_usable() {
        let windows = std::panic::catch_unwind(|| {
            with_windows(|_| -> Result<(), FfiError> { panic!("a windows body panics") })
        });
        assert!(windows.is_err(), "the panic reaches the caller");
        let queues = std::panic::catch_unwind(|| {
            with_event_queues(|_| -> Result<(), FfiError> { panic!("an event queues body panics") })
        });
        assert!(queues.is_err(), "the panic reaches the caller");
        let window =
            web_window_create("buckminster-window-after-panic").expect("windows still work");
        web_window_destroy(window).expect("destroy");
        let queue = web_events_create().expect("event queues still work");
        web_events_destroy(queue).expect("destroy");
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

    // A record whose struct a tail follows.
    #[cfg(feature = "gamepad")]
    fn payload_prefix<T: EventPayload>(record: &[u8]) -> T {
        let (type_id, size) = header(record);
        assert_eq!(type_id, T::TYPE_ID.raw());
        assert!(size >= std::mem::size_of::<T>());
        unsafe { std::ptr::read_unaligned(record[12..].as_ptr().cast::<T>()) }
    }

    #[buckminster_test_support::test]
    fn pushed_events_poll_as_windowing_records_in_order() {
        let queue = web_events_create().expect("create");
        // Seeded at another size, so the resize below is a change.
        web_events_window_created(queue, Rid::from_raw(7), 1, 1, 1.0).expect("seed");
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
            false,
            Flags::from(KeyModifiers::Shift),
        )
        .expect("known key");
        web_event_key(
            queue,
            window,
            "NotAKey",
            "x",
            true,
            false,
            false,
            Flags::empty(),
        )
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
        assert!(unknown.pressed && !unknown.repeat);
        web_events_destroy(queue).expect("destroy");
    }

    // Text records go through the shared normalizer stamped with the page's session, with the composition cursor turned from UTF-16 into bytes, and a key pressed into a composition goes no further, its release with it.
    #[buckminster_test_support::test]
    fn text_records_and_composing_keys_translate() {
        let queue = web_events_create().expect("create");
        web_events_push(
            queue,
            "key\t7\tKeyN\tProcess\t1\t0\t1\t0\t0\t0\t0\npreedit\t7\t3\t%F0%9F%91%8D%E3%81%AB\t1\t3\t3\nkey\t7\tKeyN\tn\t0\t0\t0\t0\t0\t0\t0\ntext\t7\t3\tcommit\t%E6%97%A5\ntext\t7\t3\tpaste\ta%0D%0Ab\ndelete\t7\t1\n",
        )
        .expect("push");
        let mut buf = [0u8; 1024];
        let (written, remaining) = web_events_poll(queue, &mut buf).expect("poll");
        assert_eq!(remaining, 0);
        let mut kinds = Vec::new();
        let mut at = 0;
        while at < written as usize {
            let (id, size) = header(&buf[at..]);
            let record = &buf[at..at + 12 + size];
            if id == EventTextPreedit::TYPE_ID.raw() && kinds.is_empty() {
                // A tail follows the struct, so it is read past rather than sized exactly.
                let preedit: EventTextPreedit =
                    unsafe { std::ptr::read_unaligned(record[12..].as_ptr().cast()) };
                assert_eq!(
                    (preedit.session, preedit.has_cursor, preedit.cursor_start),
                    (3, true, 7),
                    "after the thumbs-up's four bytes and the に's three"
                );
            }
            kinds.push(if id == EventTextPreedit::TYPE_ID.raw() {
                "preedit"
            } else if id == EventTextInsert::TYPE_ID.raw() {
                "insert"
            } else if id == EventTextDelete::TYPE_ID.raw() {
                "delete"
            } else {
                "other"
            });
            at += 12 + size;
        }
        // No key records: the composing press was dropped, and its release with it.
        assert_eq!(
            kinds,
            vec!["preedit", "preedit", "insert", "insert", "delete"]
        );
        web_events_destroy(queue).expect("destroy");
    }

    // Size and scale records against what creation reported: the page sends every raw observation, and only a difference is queued. A scale the page can't have produced fails the push.
    #[buckminster_test_support::test]
    fn size_and_scale_records_report_only_differences_from_creation() {
        let queue = web_events_create().expect("create");
        let window = Rid::<Window>::from_raw(7);
        web_events_window_created(queue, window, 640, 360, 2.0).expect("seed");
        web_events_push(
            queue,
            "resized\t7\t640\t360\nscale\t7\t2\nscale\t7\t2.200000047683716\nresized\t7\t704\t396\nresized\t7\t704\t396\n",
        )
        .expect("push");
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
        assert_eq!(records.len(), 2);
        let scale: EventWindowScaleChanged = payload(records[0]);
        assert_eq!((scale.window, scale.scale), (window, 2.2));
        let resized: EventWindowResized = payload(records[1]);
        assert_eq!((resized.width, resized.height), (704, 396));
        assert!(web_events_push(queue, "scale\t7\tlarge\n").is_err());
        // A report the page queued before the window went is dropped.
        web_events_window_destroyed(queue, window).expect("forget");
        web_events_push(queue, "resized\t7\t1\t1\nscale\t7\t3\n").expect("push");
        assert_eq!(web_events_poll(queue, &mut buf).expect("poll"), (0, 0));
        web_events_destroy(queue).expect("destroy");
    }

    // The page's encoding (host.js takeEvents) against the parser: each kind's fields in their order, an escaped key, and the modifiers' bit order.
    #[buckminster_test_support::test]
    fn pushed_records_translate_as_the_event_functions_do() {
        let queue = web_events_create().expect("create");
        // Seeded at another size, so the resize below is a change.
        web_events_window_created(queue, Rid::from_raw(7), 1, 1, 1.0).expect("seed");
        web_events_push(
            queue,
            "resized\t7\t640\t360\nfocus\t7\t1\nkey\t7\tShiftLeft\tShift\t1\t0\t0\t1\t0\t0\t0\nkey\t7\tBackslash\t%C3%A9%09\t1\t0\t0\t0\t0\t0\t0\nkey\t7\tBackslash\t%C3%A9%09\t1\t1\t0\t0\t1\t1\t1\n",
        )
        .expect("push");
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
        assert_eq!(records.len(), 5);
        let resized: EventWindowResized = payload(records[0]);
        assert_eq!(
            (resized.window.raw(), resized.width, resized.height),
            (7, 640, 360)
        );
        let focus: EventWindowFocusChanged = payload(records[1]);
        assert!(focus.focused);
        let shift: EventKey = payload(records[2]);
        assert_eq!(
            (shift.keycode, shift.pressed, shift.repeat),
            (KeyCode::ShiftLeft, true, false)
        );
        assert_eq!(shift.modifiers, Flags::from(KeyModifiers::Shift));
        let other: EventKey = payload(records[4]);
        assert_eq!((other.keycode, other.repeat), (KeyCode::Backslash, true));
        assert_eq!(
            other.modifiers,
            Flags::from(KeyModifiers::Control) | KeyModifiers::Alt | KeyModifiers::Meta
        );
        web_events_destroy(queue).expect("destroy");
    }

    // Every kind's field order against the page's (host.js recordFields), the mouse kinds included: each record pushed through the string matches the same event pushed through its function.
    #[buckminster_test_support::test]
    fn every_kind_pushes_as_its_event_function_does() {
        let window = Rid::<Window>::from_raw(7);
        let modifiers = Flags::from(KeyModifiers::Shift) | KeyModifiers::Meta;
        let poll = |queue: Rid<handle::WebEvents>| {
            let mut buf = [0u8; 4096];
            let (written, remaining) = web_events_poll(queue, &mut buf).expect("poll");
            assert_eq!(remaining, 0);
            buf[..written as usize].to_vec()
        };
        let pushed = web_events_create().expect("create");
        web_events_push(
            pushed,
            "mouse\t7\t10.5\t20\t100\t50\t200\t100\tdown\t2\t2\t1\t0\t0\t1\ncrossed\t7\t1\nwheel\t7\t10.5\t20\t100\t50\t200\t100\t-120\t240\t1\t0\t0\t1\nmouse\t7\t11\t21\t100\t50\t200\t100\tup\t2\t0\t1\t0\t0\t1\nmouse\t7\t12\t21\t100\t50\t200\t100\tmove\t2\t3\t1\t0\t0\t1\ncancel\t7\n",
        )
        .expect("push");
        let called = web_events_create().expect("create");
        web_event_mouse(
            called,
            window,
            10.5,
            20.0,
            100.0,
            50.0,
            200,
            100,
            PointerEvent::Down,
            2,
            2,
            modifiers,
        )
        .expect("mouse");
        web_event_mouse_crossed(called, window, true).expect("crossed");
        web_event_mouse_wheel(
            called, window, 10.5, 20.0, 100.0, 50.0, 200, 100, -120.0, 240.0, modifiers,
        )
        .expect("wheel");
        web_event_mouse(
            called,
            window,
            11.0,
            21.0,
            100.0,
            50.0,
            200,
            100,
            PointerEvent::Up,
            2,
            0,
            modifiers,
        )
        .expect("mouse");
        web_event_mouse(
            called,
            window,
            12.0,
            21.0,
            100.0,
            50.0,
            200,
            100,
            PointerEvent::Move,
            2,
            3,
            modifiers,
        )
        .expect("mouse");
        web_event_mouse_cancel(called, window).expect("cancel");
        let from_string = poll(pushed);
        assert!(!from_string.is_empty());
        assert_eq!(from_string, poll(called));
        web_events_destroy(pushed).expect("destroy");
        web_events_destroy(called).expect("destroy");
    }

    #[buckminster_test_support::test]
    fn a_malformed_record_fails_the_push_naming_what_is_wrong() {
        let queue = web_events_create().expect("create");
        for (records, says) in [
            ("bogus\t7", "unknown kind 'bogus'"),
            ("focus\t7", "missing field focused"),
            ("focus\t7\t2", "not 0 or 1"),
            ("focus\t7\t1\t1", "unexpected field"),
            ("resized\t7\t-1\t1", "field width"),
            ("key\t7\tKeyA\t%ZZ\t1\t0\t0\t0\t0\t0", "not percent-encoded"),
            (
                "mouse\t7\t5\t5\t320\t180\t640\t360\thover\t0\t1\t0\t0\t0\t0",
                "field pointer is \"hover\"",
            ),
        ] {
            let error = web_events_push(queue, records).expect_err(records);
            assert_eq!(error.code, FfiCode::InvalidArgument);
            assert!(
                error.message.contains(says),
                "{records:?}: {}",
                error.message
            );
        }
        web_events_destroy(queue).expect("destroy");
    }

    #[buckminster_test_support::test]
    fn a_malformed_pad_record_fails_the_push_whatever_the_build_links() {
        let queue = web_events_create().expect("create");
        for (records, says) in [
            ("pad\t7\t0\tid\tstandard\t\t", "addresses no window"),
            ("pad\t-\tx\tid\tstandard\t\t", "field index"),
            (
                "pad\t-\t0\tid\tstandard\t1,nope\t",
                "comma-separated list of finite numbers",
            ),
            (
                "pad\t-\t0\tid\tstandard\t1,NaN\t",
                "comma-separated list of finite numbers",
            ),
            ("padgone\t-\t0\t1", "unexpected field"),
        ] {
            let error = web_events_push(queue, records).expect_err(records);
            assert_eq!(error.code, FfiCode::InvalidArgument);
            assert!(
                error.message.contains(says),
                "{records:?}: {}",
                error.message
            );
        }
        web_events_destroy(queue).expect("destroy");
    }

    #[cfg(not(feature = "gamepad"))]
    #[buckminster_test_support::test]
    fn a_build_without_the_gamepad_package_refuses_pads() {
        let queue = web_events_create().expect("create");
        assert_eq!(
            web_events_gamepads(queue, true).expect_err("start").code,
            FfiCode::External
        );
        assert_eq!(
            web_events_push(queue, "pad\t-\t0\tid\tstandard\t1\t0")
                .expect_err("pad")
                .code,
            FfiCode::External
        );
        assert_eq!(
            web_events_push(queue, "padgone\t-\t0")
                .expect_err("gone")
                .code,
            FfiCode::External
        );
        web_events_destroy(queue).expect("destroy");
    }

    // The page's pads become pad records while started, their input only while a window has focus as the pump ends.
    #[cfg(feature = "gamepad")]
    #[buckminster_test_support::test]
    fn pad_snapshots_become_pad_records_and_their_input_follows_focus() {
        use buckminster_gamepad::{
            EventGamepadButton, EventGamepadConnected, EventGamepadDisconnected,
        };
        let queue = web_events_create().expect("create");
        let pads = |queue| -> Vec<String> {
            let mut buf = [0u8; 4096];
            let (written, _) = web_events_poll(queue, &mut buf).expect("poll");
            let mut lines = Vec::new();
            let mut at = 0;
            while at < written as usize {
                let (type_id, size) = header(&buf[at..]);
                let record = &buf[at..at + 12 + size];
                if type_id == EventGamepadConnected::TYPE_ID.raw() {
                    let e: EventGamepadConnected = payload_prefix(record);
                    lines.push(format!(
                        "connected {} {:04x}:{:04x}",
                        e.pad, e.vendor, e.product
                    ));
                } else if type_id == EventGamepadButton::TYPE_ID.raw() {
                    let e: EventGamepadButton = payload(record);
                    lines.push(format!(
                        "{:?} {}{}",
                        e.button,
                        if e.pressed { "down" } else { "up" },
                        if e.cancelled { " cancelled" } else { "" }
                    ));
                } else if type_id == EventGamepadDisconnected::TYPE_ID.raw() {
                    lines.push("disconnected".to_owned());
                } else if type_id == EventLifecycle::TYPE_ID.raw() {
                    let e: EventLifecycle = payload(record);
                    lines.push(format!("{:?}", e.event));
                }
                at += 12 + size;
            }
            lines
        };
        let press = "pad\t-\t0\t045e-028e-Pad\tstandard\t1,0\t0,0,0,0";
        let release = "pad\t-\t0\t045e-028e-Pad\tstandard\t0,0\t0,0,0,0";
        // Not started: the page sends none, and a stray one is dropped.
        web_events_push(queue, press).expect("push");
        assert_eq!(pads(queue), Vec::<String>::new());
        web_events_gamepads(queue, true).expect("start");
        web_events_push(queue, &format!("focus\t7\t1\n{press}")).expect("push");
        assert_eq!(pads(queue), vec!["connected 1 045e:028e", "FaceSouth down"]);
        // Focus moving between two windows within a pump releases nothing.
        web_events_push(queue, "focus\t7\t0\nfocus\t8\t1").expect("push");
        assert_eq!(pads(queue), Vec::<String>::new());
        web_events_push(queue, "focus\t8\t0").expect("push");
        assert_eq!(pads(queue), vec!["FaceSouth up cancelled"]);
        web_events_push(queue, &format!("{release}\npadgone\t-\t0")).expect("push");
        assert_eq!(pads(queue), vec!["disconnected"]);
        // Hiding the page releases the pads' input ahead of the suspension, not at the pump's end.
        web_events_push(queue, &format!("focus\t7\t1\n{press}")).expect("push");
        pads(queue);
        web_events_push(queue, "focus\t7\t0\nlifecycle\t-\t1").expect("push");
        assert_eq!(pads(queue), vec!["FaceSouth up cancelled", "Suspended"]);
        web_events_destroy(queue).expect("destroy");
    }

    // Positions scale from the canvas's CSS box as the mouse's do; the page reports a cancel at no position, and again after a lift.
    #[buckminster_test_support::test]
    fn page_touches_become_contacts_that_end_once() {
        let queue = web_events_create().expect("create");
        let box_of = "100\t50\t200\t100";
        web_events_push(
            queue,
            &format!(
                "touch\t7\t1\t2\t{box_of}\t11\tdown\ntouch\t7\t3\t4\t{box_of}\t12\tdown\ntouch\t7\t5\t6\t{box_of}\t11\tmove\ntouch\t7\t5\t6\t{box_of}\t11\tup\ntouch\t7\t0\t0\t{box_of}\t11\tcancel\nfocus\t7\t0\ntouch\t7\t0\t0\t{box_of}\t12\tcancel"
            ),
        )
        .expect("push");
        let mut buf = [0u8; 1024];
        let (written, _) = web_events_poll(queue, &mut buf).expect("poll");
        let mut lines = Vec::new();
        let mut at = 0;
        while at < written as usize {
            let (type_id, size) = header(&buf[at..]);
            let record = &buf[at..at + 12 + size];
            if type_id == EventTouch::TYPE_ID.raw() {
                let e: EventTouch = payload(record);
                lines.push(format!(
                    "#{} {:?} {} {} {}",
                    e.contact, e.phase, e.x, e.y, e.cancelled
                ));
            } else {
                assert!(!payload::<EventWindowFocusChanged>(record).focused);
                lines.push("unfocused".to_owned());
            }
            at += 12 + size;
        }
        assert_eq!(
            lines,
            vec![
                "#1 Down 2 4 false",
                "#2 Down 6 8 false",
                "#1 Move 10 12 false",
                "#1 Up 10 12 false",
                "#2 Up 6 8 true",
                "unfocused"
            ]
        );
        let error = web_events_push(queue, &format!("touch\t7\t1\t2\t{box_of}\t11\tpat"))
            .expect_err("no such touch");
        assert!(error.message.contains("unknown touch"), "{}", error.message);
        web_events_destroy(queue).expect("destroy");
    }

    #[buckminster_test_support::test]
    fn the_page_hiding_and_showing_suspend_and_resume() {
        let queue = web_events_create().expect("create");
        web_events_push(queue, "lifecycle\t-\t1\nlifecycle\t-\t0").expect("push");
        let mut buf = [0u8; 256];
        let (written, remaining) = web_events_poll(queue, &mut buf).expect("poll");
        assert_eq!((written, remaining), (32, 0));
        assert_eq!(
            payload::<EventLifecycle>(&buf[..16]).event,
            LifecycleEvent::Suspended
        );
        assert_eq!(
            payload::<EventLifecycle>(&buf[16..32]).event,
            LifecycleEvent::Resumed
        );
        let error = web_events_push(queue, "lifecycle\t7\t1").expect_err("it is the app's");
        assert!(
            error.message.contains("addresses no window"),
            "{}",
            error.message
        );
        web_events_destroy(queue).expect("destroy");
    }

    #[buckminster_test_support::test]
    fn queues_are_separate_and_stale_after_destroy() {
        let first = web_events_create().expect("create");
        let second = web_events_create().expect("create");
        web_event_focus_changed(first, Rid::from_raw(1), false).expect("push");
        let mut buf = [0u8; 256];
        assert_eq!(web_events_poll(second, &mut buf).expect("poll"), (0, 0));
        web_events_destroy(first).expect("destroy");
        let error = web_event_focus_changed(first, Rid::from_raw(1), true)
            .expect_err("a destroyed queue's handle is stale");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        web_events_destroy(second).expect("destroy");
    }

    // The DOM key records (code, key, pressed, metaKey) of a sequence in window 1, as a macOS browser reports them.
    fn dom_keys(queue: Rid<handle::WebEvents>, sequence: &[(&str, &str, bool, bool)]) {
        for &(code, key, pressed, meta) in sequence {
            let modifiers = if meta {
                Flags::from(KeyModifiers::Meta)
            } else {
                Flags::empty()
            };
            web_event_key(
                queue,
                Rid::from_raw(1),
                code,
                key,
                pressed,
                false,
                false,
                modifiers,
            )
            .expect("key");
        }
    }

    // macOS browsers send no keyup for a key let go while Command is down; Command's own keyup comes.
    #[buckminster_test_support::test]
    fn commands_release_releases_the_keys_whose_release_it_hid() {
        let queue = web_events_create().expect("create");
        // Command+S.
        dom_keys(
            queue,
            &[
                ("MetaLeft", "Meta", true, true),
                ("KeyS", "s", true, true),
                ("MetaLeft", "Meta", false, false),
            ],
        );
        assert_eq!(
            records(queue),
            vec![
                "MetaLeft down 8",
                "KeyS down 8",
                "KeyS up 0 cancelled",
                "MetaLeft up 0"
            ]
        );
        // S pressed first, let go under Command.
        dom_keys(
            queue,
            &[
                ("KeyS", "s", true, false),
                ("MetaLeft", "Meta", true, true),
                ("MetaLeft", "Meta", false, false),
            ],
        );
        assert_eq!(
            records(queue),
            vec![
                "KeyS down 0",
                "MetaLeft down 8",
                "KeyS up 0 cancelled",
                "MetaLeft up 0"
            ]
        );
        // Command held as the window gained focus: the page never saw it go down.
        web_event_focus_changed(queue, Rid::from_raw(1), true).expect("focus");
        dom_keys(
            queue,
            &[
                ("KeyS", "s", true, true),
                ("MetaLeft", "Meta", false, false),
            ],
        );
        assert_eq!(
            records(queue),
            vec!["focus true", "KeyS down 8", "KeyS up 0 cancelled"]
        );
        web_events_destroy(queue).expect("destroy");
    }

    // Browsers report a modifier per modifier, not per key: releasing one of two held Shifts reads as Shift gone.
    #[buckminster_test_support::test]
    fn held_modifier_keys_correct_the_browsers_flags_until_focus_changes() {
        let queue = web_events_create().expect("create");
        let window = Rid::<Window>::from_raw(7);
        let shift = Flags::from(KeyModifiers::Shift);
        web_event_key(
            queue,
            window,
            "ShiftLeft",
            "Shift",
            true,
            false,
            false,
            shift,
        )
        .expect("key");
        web_event_key(
            queue,
            window,
            "ShiftRight",
            "Shift",
            true,
            false,
            false,
            shift,
        )
        .expect("key");
        web_event_key(
            queue,
            window,
            "ShiftLeft",
            "Shift",
            false,
            false,
            false,
            Flags::empty(),
        )
        .expect("key");
        web_event_focus_changed(queue, window, false).expect("focus");
        web_event_key(
            queue,
            window,
            "KeyA",
            "a",
            true,
            false,
            false,
            Flags::empty(),
        )
        .expect("key");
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
    fn focus_loss_releases_the_windows_held_keys_first_and_their_late_reports_go_nowhere() {
        let queue = web_events_create().expect("create");
        let (first, second) = (Rid::<Window>::from_raw(1), Rid::<Window>::from_raw(2));
        let shift = Flags::from(KeyModifiers::Shift);
        web_event_key(
            queue,
            first,
            "KeyW",
            "w",
            true,
            false,
            false,
            Flags::empty(),
        )
        .expect("key");
        web_event_key(
            queue,
            first,
            "ShiftLeft",
            "Shift",
            true,
            false,
            false,
            shift,
        )
        .expect("key");
        web_event_key(queue, first, "KeyW", "W", true, true, false, shift).expect("repeat");
        web_event_key(
            queue,
            second,
            "KeyQ",
            "q",
            true,
            false,
            false,
            Flags::empty(),
        )
        .expect("key");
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
        // Q, still down when focus comes back, repeats and comes up: the window never saw it go down, so neither reaches it.
        web_event_focus_changed(queue, second, true).expect("focus");
        web_event_key(
            queue,
            second,
            "KeyQ",
            "q",
            true,
            true,
            false,
            Flags::empty(),
        )
        .expect("repeat");
        web_event_key(
            queue,
            second,
            "KeyQ",
            "q",
            false,
            false,
            false,
            Flags::empty(),
        )
        .expect("key");
        assert_eq!(keys(queue), vec!["2 focus true"]);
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

    // Every record as a line, mouse records in full, so a test reads as the sequence a handler sees.
    fn records(queue: Rid<handle::WebEvents>) -> Vec<String> {
        use buckminster_windowing::{
            EventMouseButton, EventMouseInsideChanged, EventMouseMoved, EventMouseWheel,
        };
        let mut buf = [0u8; 4096];
        let (written, remaining) = web_events_poll(queue, &mut buf).expect("poll");
        assert_eq!(remaining, 0);
        let mut lines = Vec::new();
        let mut at = 0;
        while at < written as usize {
            let (type_id, size) = header(&buf[at..]);
            let record = &buf[at..at + 12 + size];
            lines.push(if type_id == EventMouseMoved::TYPE_ID.raw() {
                let e: EventMouseMoved = payload(record);
                format!("move {} {} {}", e.x, e.y, e.modifiers.bits())
            } else if type_id == EventMouseButton::TYPE_ID.raw() {
                let e: EventMouseButton = payload(record);
                format!(
                    "{:?} {} {} {} {}{}",
                    e.button,
                    if e.pressed { "down" } else { "up" },
                    e.x,
                    e.y,
                    e.modifiers.bits(),
                    if e.cancelled { " cancelled" } else { "" }
                )
            } else if type_id == EventMouseWheel::TYPE_ID.raw() {
                let e: EventMouseWheel = payload(record);
                format!("wheel {} {} at {} {}", e.delta_x, e.delta_y, e.x, e.y)
            } else if type_id == EventMouseInsideChanged::TYPE_ID.raw() {
                let e: EventMouseInsideChanged = payload(record);
                format!("inside {}", e.inside)
            } else if type_id == EventWindowFocusChanged::TYPE_ID.raw() {
                let e: EventWindowFocusChanged = payload(record);
                format!("focus {}", e.focused)
            } else if type_id == EventKey::TYPE_ID.raw() {
                let e: EventKey = payload(record);
                format!(
                    "{:?} {} {}{}",
                    e.keycode,
                    if e.pressed { "down" } else { "up" },
                    e.modifiers.bits(),
                    if e.cancelled { " cancelled" } else { "" }
                )
            } else {
                panic!("unexpected record type {type_id:#x}")
            });
            at += 12 + size;
        }
        lines
    }

    // A report at CSS position (x, y) in a 320 x 180 CSS canvas of 640 x 360 device pixels (a device pixel ratio of 2), from `pointer`, `button` changed (-1: none) and `buttons` down.
    fn mouse(
        queue: Rid<handle::WebEvents>,
        x: f64,
        y: f64,
        pointer: PointerEvent,
        button: i32,
        buttons: u32,
    ) {
        web_event_mouse(
            queue,
            Rid::from_raw(1),
            x,
            y,
            320.0,
            180.0,
            640,
            360,
            pointer,
            button,
            buttons,
            Flags::empty(),
        )
        .expect("mouse");
    }

    #[buckminster_test_support::test]
    fn mouse_reports_scale_to_device_pixels_and_name_their_button_changes() {
        let queue = web_events_create().expect("create");
        let window = Rid::<Window>::from_raw(1);
        web_event_mouse_crossed(queue, window, true).expect("crossed");
        mouse(queue, 50.25, 10.0, PointerEvent::Move, -1, 0);
        mouse(queue, 50.25, 10.0, PointerEvent::Down, 0, 1);
        // A chord: the secondary button goes down and up on pointermoves while the main one is held.
        mouse(queue, 50.25, 10.0, PointerEvent::Move, 2, 3);
        mouse(queue, 50.25, 10.0, PointerEvent::Move, 2, 1);
        mouse(queue, 60.0, 10.0, PointerEvent::Move, -1, 1);
        mouse(queue, 60.0, 10.0, PointerEvent::Up, 0, 0);
        // The auxiliary, back and forward buttons, and a pen's eraser.
        for (button, bit) in [(1, 4), (3, 8), (4, 16), (5, 32)] {
            mouse(queue, 60.0, 10.0, PointerEvent::Down, button, bit);
            mouse(queue, 60.0, 10.0, PointerEvent::Up, button, 0);
        }
        assert_eq!(
            records(queue),
            vec![
                "inside true",
                "move 100.5 20 0",
                "Left down 100.5 20 0",
                "Right down 100.5 20 0",
                "Right up 100.5 20 0",
                "move 120 20 0",
                "Left up 120 20 0",
                "Middle down 120 20 0",
                "Middle up 120 20 0",
                "Back down 120 20 0",
                "Back up 120 20 0",
                "Forward down 120 20 0",
                "Forward up 120 20 0",
                "Unidentified down 120 20 0",
                "Unidentified up 120 20 0",
            ]
        );
        web_events_destroy(queue).expect("destroy");
    }

    #[buckminster_test_support::test]
    fn a_button_down_without_its_press_here_is_no_press() {
        let queue = web_events_create().expect("create");
        let window = Rid::<Window>::from_raw(1);
        // Dragged in from elsewhere on the page with the main button down, then released over the canvas.
        web_event_mouse_crossed(queue, window, true).expect("crossed");
        mouse(queue, 5.0, 5.0, PointerEvent::Move, -1, 1);
        mouse(queue, 6.0, 5.0, PointerEvent::Move, -1, 1);
        mouse(queue, 6.0, 5.0, PointerEvent::Up, 0, 0);
        web_event_mouse_crossed(queue, window, false).expect("crossed");
        assert_eq!(
            records(queue),
            vec![
                "inside true",
                "move 10 10 0",
                "move 12 10 0",
                "inside false"
            ]
        );
        web_events_destroy(queue).expect("destroy");
    }

    #[buckminster_test_support::test]
    fn a_pointerdown_presses_and_a_pointerup_releases_whatever_the_mask_says() {
        let queue = web_events_create().expect("create");
        let window = Rid::<Window>::from_raw(1);
        web_event_mouse_crossed(queue, window, true).expect("crossed");
        // Firefox on Linux: the back and forward buttons missing from the mask (WAITING.md "Firefox on Linux: Back and Forward missing from `buttons`").
        mouse(queue, 5.0, 5.0, PointerEvent::Down, 3, 0);
        mouse(queue, 5.0, 5.0, PointerEvent::Up, 3, 0);
        mouse(queue, 5.0, 5.0, PointerEvent::Down, 4, 0);
        mouse(queue, 5.0, 5.0, PointerEvent::Up, 4, 0);
        // A release whose mask still holds its bit is a release.
        mouse(queue, 5.0, 5.0, PointerEvent::Down, 0, 1);
        mouse(queue, 5.0, 5.0, PointerEvent::Up, 0, 1);
        assert_eq!(
            records(queue),
            vec![
                "inside true",
                "move 10 10 0",
                "Back down 10 10 0",
                "Back up 10 10 0",
                "Forward down 10 10 0",
                "Forward up 10 10 0",
                "Left down 10 10 0",
                "Left up 10 10 0",
            ]
        );
        web_events_destroy(queue).expect("destroy");
    }

    #[buckminster_test_support::test]
    fn a_pointermoves_change_reads_the_mask_and_repeated_presses_are_one() {
        let queue = web_events_create().expect("create");
        let window = Rid::<Window>::from_raw(1);
        web_event_mouse_crossed(queue, window, true).expect("crossed");
        // As Chrome reports it: back pressed and released on pointermoves while the main button is held.
        mouse(queue, 5.0, 5.0, PointerEvent::Down, 0, 1);
        mouse(queue, 5.0, 5.0, PointerEvent::Move, 3, 9);
        mouse(queue, 5.0, 5.0, PointerEvent::Move, 3, 1);
        mouse(queue, 5.0, 5.0, PointerEvent::Up, 0, 0);
        // As Firefox on Linux reports back held through a main-button click: back's pointerdown carries no bit, so the main button's press is a second pointerdown, and back's release a pointermove.
        mouse(queue, 5.0, 5.0, PointerEvent::Down, 3, 0);
        mouse(queue, 5.0, 5.0, PointerEvent::Down, 0, 1);
        mouse(queue, 5.0, 5.0, PointerEvent::Move, 3, 1);
        mouse(queue, 5.0, 5.0, PointerEvent::Up, 0, 0);
        // A press of a button already held is no second press.
        mouse(queue, 5.0, 5.0, PointerEvent::Down, 2, 2);
        mouse(queue, 5.0, 5.0, PointerEvent::Down, 2, 2);
        mouse(queue, 5.0, 5.0, PointerEvent::Up, 2, 0);
        // No change, whatever the event: only the move.
        mouse(queue, 6.0, 5.0, PointerEvent::Down, -1, 0);
        assert_eq!(
            records(queue),
            vec![
                "inside true",
                "move 10 10 0",
                "Left down 10 10 0",
                "Back down 10 10 0",
                "Back up 10 10 0",
                "Left up 10 10 0",
                "Back down 10 10 0",
                "Left down 10 10 0",
                "Back up 10 10 0",
                "Left up 10 10 0",
                "Right down 10 10 0",
                "Right up 10 10 0",
                "move 12 10 0",
            ]
        );
        web_events_destroy(queue).expect("destroy");
    }

    #[buckminster_test_support::test]
    fn a_held_back_button_ends_at_firefoxs_capture_loss_on_linux() {
        // Accepted (WAITING.md "Firefox on Linux: Back and Forward missing from `buttons`"): with back held, Firefox counts no button down, so releasing a main-button click loses the pointer capture, whose cancel releases back early; back's own pointerup later is a release of nothing held.
        let queue = web_events_create().expect("create");
        let window = Rid::<Window>::from_raw(1);
        web_event_mouse_crossed(queue, window, true).expect("crossed");
        mouse(queue, 5.0, 5.0, PointerEvent::Down, 3, 0);
        mouse(queue, 5.0, 5.0, PointerEvent::Down, 0, 1);
        mouse(queue, 5.0, 5.0, PointerEvent::Up, 0, 0);
        web_event_mouse_cancel(queue, window).expect("cancel");
        mouse(queue, 5.0, 5.0, PointerEvent::Up, 3, 0);
        assert_eq!(
            records(queue),
            vec![
                "inside true",
                "move 10 10 0",
                "Back down 10 10 0",
                "Left down 10 10 0",
                "Left up 10 10 0",
                "Back up 10 10 0 cancelled",
            ]
        );
        web_events_destroy(queue).expect("destroy");
    }

    #[buckminster_test_support::test]
    fn a_back_press_under_a_held_button_is_lost_in_firefox_on_linux() {
        // Accepted (WAITING.md "Firefox on Linux: Back and Forward missing from `buttons`"): back pressed and released while the main button is held arrive as two pointermoves with button 3 and buttons 1, the same event, so neither is a press.
        let queue = web_events_create().expect("create");
        let window = Rid::<Window>::from_raw(1);
        web_event_mouse_crossed(queue, window, true).expect("crossed");
        mouse(queue, 5.0, 5.0, PointerEvent::Down, 0, 1);
        mouse(queue, 5.0, 5.0, PointerEvent::Move, 3, 1);
        mouse(queue, 5.0, 5.0, PointerEvent::Move, 3, 1);
        mouse(queue, 5.0, 5.0, PointerEvent::Up, 0, 0);
        assert_eq!(
            records(queue),
            vec![
                "inside true",
                "move 10 10 0",
                "Left down 10 10 0",
                "Left up 10 10 0",
            ]
        );
        web_events_destroy(queue).expect("destroy");
    }

    #[buckminster_test_support::test]
    fn mouse_positions_follow_the_reported_size_at_a_fractional_ratio() {
        assert_eq!(
            device_position(10.0, 4.0, 400.0, 200.0, 500, 250),
            (12.5, 5.0)
        );
        assert_eq!(device_position(0.0, 0.0, 0.0, 0.0, 0, 0), (0.0, 0.0));
    }

    #[buckminster_test_support::test]
    fn a_cancel_or_focus_loss_releases_the_held_buttons() {
        let queue = web_events_create().expect("create");
        let window = Rid::<Window>::from_raw(1);
        web_event_mouse_crossed(queue, window, true).expect("crossed");
        mouse(queue, 5.0, 5.0, PointerEvent::Down, 0, 1);
        web_event_mouse_cancel(queue, window).expect("cancel");
        mouse(queue, 5.0, 5.0, PointerEvent::Down, 2, 2);
        web_event_focus_changed(queue, window, false).expect("focus");
        // Still captured: the drag's moves go on with the button down, and its release comes last; neither is a press or a second release.
        mouse(queue, 7.0, 5.0, PointerEvent::Move, -1, 2);
        mouse(queue, 7.0, 5.0, PointerEvent::Up, 2, 0);
        assert_eq!(
            records(queue),
            vec![
                "inside true",
                "move 10 10 0",
                "Left down 10 10 0",
                "Left up 10 10 0 cancelled",
                "Right down 10 10 0",
                "Right up 10 10 0 cancelled",
                "focus false",
                "move 14 10 0",
            ]
        );
        web_events_destroy(queue).expect("destroy");
    }

    #[buckminster_test_support::test]
    fn wheel_deltas_are_notches_signed_as_the_wire_says() {
        // One notch rolled away, as Chrome (120 CSS px), Firefox on Windows (100 px) and Firefox under GTK (6 lines) all report it in wheelDelta.
        assert_eq!(wheel_notches(0.0, 120.0), (0.0, 1.0));
        assert_eq!(wheel_notches(0.0, -120.0), (0.0, -1.0));
        // wheelDeltaX > 0 is the wheel tilted left (it is the negated deltaX).
        assert_eq!(wheel_notches(120.0, 0.0), (-1.0, 0.0));
        // A touchpad's or a high-resolution wheel's fraction of a notch stays a fraction.
        assert_eq!(wheel_notches(-60.0, 30.0), (0.5, 0.25));
        let zero = wheel_notches(0.0, -0.0);
        assert!(
            zero.0.is_sign_positive() && zero.1.is_sign_positive(),
            "{zero:?}"
        );
    }

    #[buckminster_test_support::test]
    fn a_wheel_turn_is_reported_where_the_mouse_is_or_else_where_it_says() {
        let queue = web_events_create().expect("create");
        let window = Rid::<Window>::from_raw(1);
        let wheel = |x: f64, y: f64| {
            web_event_mouse_wheel(
                queue,
                window,
                x,
                y,
                320.0,
                180.0,
                640,
                360,
                0.0,
                120.0,
                Flags::empty(),
            )
            .expect("wheel");
        };
        web_event_mouse_crossed(queue, window, true).expect("crossed");
        // Before any pointer event: the wheel event's own position.
        wheel(4.0, 5.0);
        mouse(queue, 7.5, 8.0, PointerEvent::Move, -1, 0);
        wheel(7.0, 8.0);
        assert_eq!(
            records(queue),
            vec![
                "inside true",
                "wheel 0 1 at 8 10",
                "move 15 16 0",
                "wheel 0 1 at 15 16"
            ]
        );
        web_events_destroy(queue).expect("destroy");
    }
}

//! The desktop platform layer (platform code is host territory, which keeps the wasm builds free of windowing symbols): winit wrapped in pump mode behind flat buckminster_platform_*/buckminster_window_* exports. Events buffer as typed records on core's event wire (buckminster_core::event) and C# PULLS them via bulk poll -- no Rust->C# callback ever fires from in here, which is what keeps callback rule 4 trivially honest against winit's own dispatch reentrancy.
//!
//! The platform layer is a PROCESS SINGLETON (one winit event loop, one event buffer) and is THREAD-BOUND: the first platform call claims the calling thread, every later platform call must come from it (winit's EventLoop is !Send; the loop is built with with_any_thread so "owner" is simply whoever called first). This is stricter than the engine's general threading model; ARCHITECTURE.md's threading section carries the contract.
//!
//! Error-code stance, written down deliberately: unavailability (no display server, dead loop) reports as InvalidArgument with a descriptive message rather than a dedicated code -- per errors-are-bugs, a host that wants to fall back headless PROGRAMMATICALLY needs a capability query (Godot's has_feature analog, future work), not error-code probing.

use std::cell::RefCell;
use std::collections::HashMap;
use std::ffi::c_void;
use std::num::NonZeroU32;
use std::sync::Arc;
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::Duration;

use winit::application::ApplicationHandler;
use winit::dpi::PhysicalSize;
use winit::event::{ElementState, WindowEvent};
use winit::event_loop::{ActiveEventLoop, EventLoop};
use winit::keyboard::{ModifiersState, PhysicalKey};
use winit::window::{Window, WindowId};

use buckminster_core::event::{EventDrainError, EventQueue};
use buckminster_core::ffi::{FfiCode, FfiError, Flags, buckminster_export};
use buckminster_core::rid::{Rid, RidAllocator};
use buckminster_input::keycode::KeyCode;
use buckminster_input::{EventKey, KeyModifiers};
use buckminster_windowing::{
    EventWindowCloseRequested, EventWindowFocusChanged, EventWindowResized,
};

use crate::handle;

// Consumes the input module's exported single-source keycode list to build the winit translation -- the same list its KeyCode enum is built from, so the two can never fork. winit's KeyCode is #[non_exhaustive], so the wildcard arm is mandatory: variants winit adds later degrade to Unidentified rather than failing the build -- accepted, since Unidentified is loud in name and the exhaustive C#<->Rust check still holds.
macro_rules! winit_mapping {
    ($(($name:ident, $value:literal, $winit:ident)),* $(,)?) => {
        fn keycode_from_winit(code: winit::keyboard::KeyCode) -> KeyCode {
            match code {
                $(winit::keyboard::KeyCode::$winit => KeyCode::$name,)*
                _ => KeyCode::Unidentified,
            }
        }
    };
}

buckminster_input::keycode_list!(winit_mapping);

// Thread affinity: winit's EventLoop is !Send, so all platform state lives in a thread_local and an atomic owner token makes any wrong-thread call a loud error instead of an invisible second event loop. Thread tokens are process-unique counters (ThreadId::as_u64 is unstable).
static NEXT_THREAD_TOKEN: AtomicU64 = AtomicU64::new(1);
static OWNER_TOKEN: AtomicU64 = AtomicU64::new(0);
thread_local! {
    static THREAD_TOKEN: u64 = NEXT_THREAD_TOKEN.fetch_add(1, Ordering::Relaxed);
    static PLATFORM: RefCell<Option<PlatformState>> = const { RefCell::new(None) };
}

struct PlatformState {
    event_loop: EventLoop<()>,
    app: App,
    // Set when a pump reports PumpStatus::Exit: the loop is dead, later window creates must fail loudly instead of queueing forever.
    exited: bool,
}

struct CommandCreate {
    token: u64,
    title: String,
    width: u32,
    height: u32,
}

// softbuffer 0RGB: dark slate -- obviously a window, obviously not rendering yet.
const CLEAR_COLOR: u32 = 0x0020_2430;

// The interim clear presenter. Field order is drop order: surface before context. It exists because Wayland MAPS a window only once a buffer is committed -- without a present, the window is a taskbar entry with no surface on screen.
struct Presenter {
    surface: softbuffer::Surface<Arc<Window>, Arc<Window>>,
    _context: softbuffer::Context<Arc<Window>>,
}

// A live window plus its presentation state. The window is an Arc because a WebGPU render surface clones it as a keep-alive (the RLL pins the native window for the surface's lifetime; a demesne destroyed off the platform thread then drops the winit Window there -- sound by winit's Send+Sync contract, though Windows' thread-affine HWND destruction is the case the build-only Windows CI never exercises). The presenter is None once a render surface owns presentation -- dropped at attach and never restored, so it doubles as a one-attach-per-window-EVER guard: two live swapchains on one native window is compositor-level breakage, and surface RE-creation (the device-loss recovery path) is deliberately unbuilt until M7/M8 brings that story.
struct WindowEntry {
    presenter: Option<Presenter>,
    window: Arc<Window>,
}

impl WindowEntry {
    // A present failure is diagnostics, not a crash: log and let the next redraw retry. No-op once a render surface owns presentation (frames are C#-driven from then on).
    fn present_clear(&mut self) {
        let Some(presenter) = self.presenter.as_mut() else {
            return;
        };
        let size = self.window.inner_size();
        let (Some(width), Some(height)) =
            (NonZeroU32::new(size.width), NonZeroU32::new(size.height))
        else {
            return;
        };
        let result = presenter.surface.resize(width, height).and_then(|()| {
            let mut buffer = presenter.surface.buffer_mut()?;
            buffer.fill(CLEAR_COLOR);
            buffer.present()
        });
        if let Err(error) = result {
            log::warn!("window clear present failed: {error}");
        }
    }
}

struct App {
    windows: RidAllocator<handle::Window, WindowEntry>,
    by_winit_id: HashMap<WindowId, Rid<handle::Window>>,
    events: EventQueue,
    create_queue: Vec<CommandCreate>,
    create_results: Vec<(u64, Result<Rid<handle::Window>, String>)>,
    next_create_token: u64,
    // Deliberately ONE field, not per-window, even though winit addresses ModifiersChanged to a window: the keyboard is one physical device, key events only reach the focused window, and winit re-delivers modifier state on focus change, so device-global self-corrects. (A ModifiersChanged for a just-destroyed window is dropped by the unknown-window gate above the match -- also self-correcting at the next focus.)
    modifiers: Flags<KeyModifiers>,
}

impl App {
    // Constructing the window allocator claims a process-global RID allocator id, so this panics if the id space is exhausted -- the one way App::new can fail. Unwinding out of with_platform leaves the PLATFORM slot unassigned, so the next platform call builds a second EventLoop in a process that is supposed to have exactly one. Unreachable short of ~16.7M allocators in one process, so it stays a panic rather than a fallible return.
    fn new() -> App {
        App {
            windows: RidAllocator::new("host-desktop::windows"),
            by_winit_id: HashMap::new(),
            events: EventQueue::new(),
            create_queue: Vec::new(),
            create_results: Vec::new(),
            next_create_token: 1,
            modifiers: Flags::empty(),
        }
    }
}

/// winit's modifier state as our set. Super is the key W3C (and KeyModifiers) calls Meta.
fn modifier_set(state: ModifiersState) -> Flags<KeyModifiers> {
    let mut held = Flags::empty();
    if state.shift_key() {
        held |= KeyModifiers::Shift;
    }
    if state.control_key() {
        held |= KeyModifiers::Control;
    }
    if state.alt_key() {
        held |= KeyModifiers::Alt;
    }
    if state.super_key() {
        held |= KeyModifiers::Meta;
    }
    held
}

impl ApplicationHandler for App {
    fn resumed(&mut self, _event_loop: &ActiveEventLoop) {
        // Desktop fires this once at startup and window creation happens via the command queue in about_to_wait; Android-style surface lifecycles are a future-platform concern. NOTE the render-work cliff: winit requires RedrawRequested/Suspended/Resumed to be handled synchronously inside the callback, NOT buffered like our event set -- the render surface work must come back here.
    }

    fn about_to_wait(&mut self, event_loop: &ActiveEventLoop) {
        // The only place &ActiveEventLoop exists, hence the only place windows can be created; buckminster_window_create queues a command and pumps once to flush through here.
        for command in self.create_queue.drain(..) {
            let attributes = Window::default_attributes()
                .with_title(&command.title)
                .with_inner_size(PhysicalSize::new(command.width, command.height));
            match event_loop.create_window(attributes) {
                Ok(window) => {
                    let window = Arc::new(window);
                    let winit_id = window.id();
                    match softbuffer::Context::new(window.clone()).and_then(|context| {
                        softbuffer::Surface::new(&context, window.clone())
                            .map(|surface| (context, surface))
                    }) {
                        Ok((context, surface)) => {
                            // The first present happens on the RedrawRequested this triggers; until then the window is unmapped on Wayland.
                            window.request_redraw();
                            let rid = self.windows.insert(WindowEntry {
                                presenter: Some(Presenter {
                                    surface,
                                    _context: context,
                                }),
                                window,
                            });
                            self.by_winit_id.insert(winit_id, rid);
                            self.create_results.push((command.token, Ok(rid)));
                        }
                        Err(error) => {
                            self.create_results.push((
                                command.token,
                                Err(format!("clear presenter setup failed: {error}")),
                            ));
                        }
                    }
                }
                Err(error) => {
                    self.create_results
                        .push((command.token, Err(error.to_string())));
                }
            }
        }
    }

    fn window_event(
        &mut self,
        _event_loop: &ActiveEventLoop,
        window_id: WindowId,
        event: WindowEvent,
    ) {
        let Some(&rid) = self.by_winit_id.get(&window_id) else {
            // Queued events can outlive an explicit destroy by a pump; nothing to attach them to, and C# never learns the id. Debug-visible, not silent.
            log::debug!(
                "platform event for unknown window {window_id:?} dropped (destroyed last pump?)"
            );
            return;
        };
        match event {
            WindowEvent::RedrawRequested => {
                // Serviced synchronously in-callback per winit's pump contract (the cliff noted in resumed, arrived early via the clear presenter).
                if let Some(entry) = self.windows.get_mut(rid) {
                    entry.present_clear();
                }
            }
            WindowEvent::Resized(size) => {
                if let Some(entry) = self.windows.get(rid) {
                    entry.window.request_redraw();
                }
                self.events.push(&EventWindowResized {
                    window: rid.raw(),
                    width: size.width,
                    height: size.height,
                });
            }
            WindowEvent::CloseRequested => {
                // Advisory only: C# decides whether to destroy; the platform layer never tears down a window on its own.
                self.events
                    .push(&EventWindowCloseRequested { window: rid.raw() });
            }
            WindowEvent::Focused(focused) => {
                self.events.push(&EventWindowFocusChanged {
                    window: rid.raw(),
                    focused: focused as u8,
                });
            }
            WindowEvent::ModifiersChanged(modifiers) => {
                // Replaced wholesale, never merged into: re-deriving the field from winit's state each time is what makes the device-global field self-correcting.
                self.modifiers = modifier_set(modifiers.state());
            }
            WindowEvent::KeyboardInput { event, .. } => {
                let keycode = match event.physical_key {
                    PhysicalKey::Code(code) => keycode_from_winit(code),
                    PhysicalKey::Unidentified(_) => KeyCode::Unidentified,
                };
                self.events.push(&EventKey {
                    window: rid.raw(),
                    keycode,
                    pressed: (event.state == ElementState::Pressed) as u8,
                    repeat: event.repeat as u8,
                    modifiers: self.modifiers,
                });
            }
            _ => {}
        }
    }
}

fn claim_or_verify_owner() -> Result<(), FfiError> {
    let token = THREAD_TOKEN.with(|t| *t);
    match OWNER_TOKEN.compare_exchange(0, token, Ordering::Relaxed, Ordering::Relaxed) {
        Ok(_) => Ok(()),
        Err(owner) if owner == token => Ok(()),
        Err(_) => Err(FfiError::new(
            FfiCode::InvalidArgument,
            "platform windowing is thread-bound: all buckminster_platform_*/buckminster_window_* calls must come from the thread that made the first one",
        )),
    }
}

// Runs body with the platform state, creating the event loop on first use. The RefCell stays borrowed across the body, so platform exports must never re-enter each other -- same shape as the demesne registry's lock discipline.
fn with_platform<R>(
    body: impl FnOnce(&mut PlatformState) -> Result<R, FfiError>,
) -> Result<R, FfiError> {
    claim_or_verify_owner()?;
    PLATFORM.with(|cell| {
        let mut slot = cell.borrow_mut();
        if slot.is_none() {
            let mut builder = EventLoop::builder();
            // with_any_thread: the atomic owner token is the real guard; winit's own main-thread assertion would otherwise panic when the host's first platform call happens to run off the process main thread (legal under our contract). macOS has no such override and hard-requires the main thread -- a documented future-platform note.
            #[cfg(target_os = "linux")]
            {
                use winit::platform::wayland::EventLoopBuilderExtWayland;
                use winit::platform::x11::EventLoopBuilderExtX11;
                EventLoopBuilderExtWayland::with_any_thread(&mut builder, true);
                EventLoopBuilderExtX11::with_any_thread(&mut builder, true);
            }
            #[cfg(target_os = "windows")]
            {
                use winit::platform::windows::EventLoopBuilderExtWindows;
                EventLoopBuilderExtWindows::with_any_thread(&mut builder, true);
            }
            let event_loop = builder.build().map_err(|error| FfiError::new(FfiCode::InvalidArgument, format!("platform event loop creation failed (headless environment / no display server? winit selects Wayland when WAYLAND_DISPLAY is set, else X11 via DISPLAY): {error}")))?;
            *slot = Some(PlatformState { event_loop, app: App::new(), exited: false });
        }
        body(slot.as_mut().expect("just initialized above"))
    })
}

fn pump_once(state: &mut PlatformState) {
    use winit::platform::pump_events::{EventLoopExtPumpEvents, PumpStatus};
    if state.exited {
        return;
    }
    if let PumpStatus::Exit(_) = state
        .event_loop
        .pump_app_events(Some(Duration::ZERO), &mut state.app)
    {
        state.exited = true;
    }
}

/// Drives the platform event loop exactly one non-blocking pump. See the module doc for the thread-affinity contract.
#[buckminster_export]
fn platform_pump() -> Result<(), FfiError> {
    with_platform(|state| {
        pump_once(state);
        if state.exited {
            // A dead loop must not pump green forever -- that's the banned silent-swallow shape. events_poll stays functional so the buffered tail can still drain.
            return Err(FfiError::new(
                FfiCode::InvalidArgument,
                "the platform event loop has exited and cannot be pumped again",
            ));
        }
        Ok(())
    })
}

/// Polls buffered platform events into `buf` as whole event-wire records (the format contract lives on buckminster_core::event): returns the bytes written and how many records remain buffered (per-frame bulk pull; no callback ever fires from the platform layer).
#[buckminster_export(ret_names(written, remaining))]
fn platform_events_poll(buf: &mut [u8]) -> Result<(u32, u32), FfiError> {
    with_platform(|state| match state.app.events.drain_into(buf) {
        Ok((written, remaining)) => Ok((written as u32, remaining as u32)),
        Err(EventDrainError::RecordOversize {
            type_id,
            record_len,
        }) => Err(FfiError::new(
            FfiCode::InvalidArgument,
            format!(
                "event record (type id {type_id:#018x}, {record_len} bytes) cannot fit the poll buffer and was dropped; grow the buffer"
            ),
        )),
    })
}

/// Creates a native window and returns its handle. Creation is synchronous: the command queues into winit's about_to_wait and is flushed by an immediate pump, and a command that cannot drain (dead loop) is a loud error, never a garbage handle.
#[buckminster_export(ret_names(window))]
fn window_create(title: &str, width: u32, height: u32) -> Result<Rid<handle::Window>, FfiError> {
    with_platform(|state| {
        let token = state.app.next_create_token;
        state.app.next_create_token += 1;
        state.app.create_queue.push(CommandCreate {
            token,
            title: title.to_string(),
            width,
            height,
        });
        // Flush the command through about_to_wait immediately so creation is synchronous; the pump may buffer unrelated events, which simply poll out later.
        pump_once(state);
        if let Some(index) = state
            .app
            .create_results
            .iter()
            .position(|(t, _)| *t == token)
        {
            match state.app.create_results.swap_remove(index).1 {
                Ok(rid) => Ok(rid),
                Err(message) => Err(FfiError::new(
                    FfiCode::InvalidArgument,
                    format!("window creation failed: {message}"),
                )),
            }
        } else {
            // The command never drained: the loop exited (PumpStatus::Exit) or the pump never reached about_to_wait. Loud, never a garbage RID.
            state
                .app
                .create_queue
                .retain(|command| command.token != token);
            Err(FfiError::new(
                FfiCode::InvalidArgument,
                "window creation did not complete: the platform event loop is no longer running",
            ))
        }
    })
}

/// Destroys a native window. Cooperative close: CloseRequested is advisory, this is what actually tears down.
#[buckminster_export]
fn window_destroy(window: Rid<handle::Window>) -> Result<(), FfiError> {
    with_platform(|state| {
        match state.app.windows.remove(window) {
            Ok(entry) => {
                state.app.by_winit_id.remove(&entry.window.id());
                // Dropping the entry (presenter, then the window Arc) closes it -- unless a live render surface still holds the keep-alive Arc, in which case the native window survives untracked until that surface is destroyed. Correct order is surface-then-window; the keep-alive makes the wrong order safe, not invisible.
                drop(entry);
                Ok(())
            }
            Err(why) => {
                let raw = window.raw();
                Err(FfiError::new(
                    FfiCode::InvalidArgument,
                    format!("window destroy: invalid handle {raw:#x}: {why}"),
                ))
            }
        }
    })
}

/// Sets a native window's title.
#[buckminster_export]
fn window_set_title(window: Rid<handle::Window>, title: &str) -> Result<(), FfiError> {
    with_platform(|state| match state.app.windows.get(window) {
        Some(entry) => {
            entry.window.set_title(title);
            Ok(())
        }
        None => {
            let raw = window.raw();
            Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!("window set_title: invalid handle {raw:#x}"),
            ))
        }
    })
}

/// Creates a WebGPU render surface for the window on the given demesne. The platform seam runs Rust-to-Rust into the RLL (platform pointers never cross the FFI); on success the interim clear presenter is dropped and the render surface owns presentation. Fail-soft null handle -- reason logged -- when the window is already surfaced, the platform's handle flavor is unsupported, or the demesne has no ready render device.
#[buckminster_export(ret_names(surface))]
fn window_render_surface_create(
    window: Rid<handle::Window>,
    demesne: Rid<buckminster_core::handle::Demesne>,
) -> Result<Rid<buckminster_rll::handle::Surface>, FfiError> {
    use buckminster_rll::surface::SurfaceSource;
    use winit::raw_window_handle::{
        HasDisplayHandle, HasWindowHandle, RawDisplayHandle, RawWindowHandle,
    };
    // Phase 1, under the platform borrow: resolve the entry, copy the raw handles out as data, clone the keep-alive Arc. The borrow is released before the RLL call so no cross-module lock edge exists (the platform is thread-bound, so nothing races the entry in between).
    let resolved = with_platform(|state| {
        let Some(entry) = state.app.windows.get(window) else {
            let raw = window.raw();
            return Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!("window render surface create: invalid handle {raw:#x}"),
            ));
        };
        if entry.presenter.is_none() {
            log::error!(
                "window render surface create: window {:#x} already had a render surface attached (one attach per window until the device-loss recovery story); returning the null handle",
                window.raw()
            );
            return Ok(None);
        }
        let handles = entry.window.display_handle().and_then(|display| {
            entry
                .window
                .window_handle()
                .map(|w| (display.as_raw(), w.as_raw()))
        });
        let (display, window_handle) = match handles {
            Ok(pair) => pair,
            Err(error) => {
                log::error!(
                    "window render surface create: raw handles unavailable for window {:#x} ({error}); returning the null handle",
                    window.raw()
                );
                return Ok(None);
            }
        };
        let source = match (display, window_handle) {
            (RawDisplayHandle::Wayland(display), RawWindowHandle::Wayland(surface)) => {
                SurfaceSource::Wayland {
                    display: display.display.as_ptr(),
                    surface: surface.surface.as_ptr(),
                }
            }
            (RawDisplayHandle::Xlib(display), RawWindowHandle::Xlib(xlib_window)) => {
                SurfaceSource::Xlib {
                    display: display
                        .display
                        .map_or(std::ptr::null_mut(), |pointer| pointer.as_ptr()),
                    // Not useless everywhere: rwh's Xlib window id is c_ulong, which is only u64 on this target's family; the lossless conversion is what keeps other widths compiling.
                    #[allow(clippy::useless_conversion)]
                    window: u64::from(xlib_window.window),
                }
            }
            (RawDisplayHandle::Windows(_), RawWindowHandle::Win32(win32)) => {
                SurfaceSource::WindowsHwnd {
                    // hinstance may legitimately be absent; wgpu-native falls back to GetModuleHandle on null.
                    hinstance: win32
                        .hinstance
                        .map_or(std::ptr::null_mut(), |value| value.get() as *mut c_void),
                    hwnd: win32.hwnd.get() as *mut c_void,
                }
            }
            _ => {
                log::error!(
                    "window render surface create: unsupported platform handle flavor for window {:#x}; returning the null handle",
                    window.raw()
                );
                return Ok(None);
            }
        };
        Ok(Some((source, entry.window.clone())))
    })?;
    let Some((source, keep_alive)) = resolved else {
        return Ok(Rid::NULL);
    };
    // Phase 2, no platform state held: the RLL takes the demesne's own lock internally.
    let surface =
        buckminster_rll::surface::render_surface_create(demesne, source, Box::new(keep_alive))?;
    if surface.is_null() {
        return Ok(surface);
    }
    // Phase 3: the render surface owns presentation now; drop the interim presenter (kept on every failure path above, so a surfaceless window never goes permanently unpainted).
    with_platform(|state| {
        if let Some(entry) = state.app.windows.get_mut(window) {
            entry.presenter = None;
        }
        Ok(())
    })?;
    Ok(surface)
}

/// Reads a native window's inner (client) size in physical pixels.
#[buckminster_export(ret_names(width, height))]
fn window_size(window: Rid<handle::Window>) -> Result<(u32, u32), FfiError> {
    with_platform(|state| match state.app.windows.get(window) {
        Some(entry) => {
            let size = entry.window.inner_size();
            Ok((size.width, size.height))
        }
        None => {
            let raw = window.raw();
            Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!("window size: invalid handle {raw:#x}"),
            ))
        }
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn modifier_state_maps_each_key_to_its_own_bit() {
        for (state, modifier) in [
            (ModifiersState::SHIFT, KeyModifiers::Shift),
            (ModifiersState::CONTROL, KeyModifiers::Control),
            (ModifiersState::ALT, KeyModifiers::Alt),
            (ModifiersState::SUPER, KeyModifiers::Meta),
        ] {
            assert_eq!(modifier_set(state), Flags::from(modifier), "{state:?}");
        }
        assert_eq!(modifier_set(ModifiersState::empty()), Flags::empty());
        assert_eq!(
            modifier_set(ModifiersState::SHIFT | ModifiersState::SUPER),
            KeyModifiers::Shift | KeyModifiers::Meta
        );
    }

    #[test]
    fn winit_mapping_is_name_faithful() {
        // Every winit code we map must land on the identically-named Buckminster code -- spot anchors plus the structural guarantee from the shared keycode_list.
        assert_eq!(
            keycode_from_winit(winit::keyboard::KeyCode::Escape),
            KeyCode::Escape
        );
        assert_eq!(
            keycode_from_winit(winit::keyboard::KeyCode::KeyW),
            KeyCode::KeyW
        );
        assert_eq!(
            keycode_from_winit(winit::keyboard::KeyCode::ArrowUp),
            KeyCode::ArrowUp
        );
        assert_eq!(
            keycode_from_winit(winit::keyboard::KeyCode::NumpadEnter),
            KeyCode::NumpadEnter
        );
    }
}

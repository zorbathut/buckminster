//! The desktop platform layer: winit in pump mode behind flat buckminster_platform_*/buckminster_window_* exports (host territory, which keeps windowing symbols out of the wasm builds). Events buffer on core's event wire (buckminster_core::event) and C# pulls them via bulk poll; no Rust->C# callback fires from here, which keeps callback rule 4 honest against winit's dispatch reentrancy.
//!
//! A process singleton (one event loop, one event buffer) and thread-bound: the first platform call claims its thread and every later call must come from it, because winit's EventLoop is !Send. Stricter than the engine's general threading model; ARCHITECTURE.md's threading section carries the contract.
//!
//! Event loop and window creation failures (no display server, a window the OS refuses) and a dead loop are the windowing layer's and report as External with a descriptive message: nothing here ever asks the loop to exit, so an exited loop is winit's or the OS's doing. A wrong-thread call is the caller's, InvalidArgument. Neither is a fallback signal: a host that wants to fall back headless programmatically needs a capability query (future work), not error-code probing.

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
use winit::keyboard::{Key, ModifiersState, NamedKey, PhysicalKey};
use winit::platform::modifier_supplement::KeyEventExtModifierSupplement;
use winit::window::{Window, WindowId};

use buckminster_core::event::{EventDrainError, EventQueue};
use buckminster_core::ffi::{FfiCode, FfiError, Flags, buckminster_export};
use buckminster_core::rid::{Rid, RidAllocator};
use buckminster_input::KeyModifiers;
use buckminster_input::keycode::KeyCode;
use buckminster_windowing::{
    EventKey, EventWindowCloseRequested, EventWindowFocusChanged, EventWindowResized,
};

use buckminster_windowing::handle;

// Built from the same keycode list as KeyCode, so the two can't fork. winit's KeyCode is #[non_exhaustive], so variants winit adds later degrade to Unidentified rather than failing the build: accepted, since Unidentified is loud in name and the exhaustive C#<->Rust check still holds.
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

// State lives in a thread_local; the atomic owner token makes a wrong-thread call a loud error instead of an invisible second event loop. Tokens are counters because ThreadId::as_u64 is unstable.
static NEXT_THREAD_TOKEN: AtomicU64 = AtomicU64::new(1);
static OWNER_TOKEN: AtomicU64 = AtomicU64::new(0);
thread_local! {
    static THREAD_TOKEN: u64 = NEXT_THREAD_TOKEN.fetch_add(1, Ordering::Relaxed);
    static PLATFORM: RefCell<Option<PlatformState>> = const { RefCell::new(None) };
}

struct PlatformState {
    event_loop: EventLoop<()>,
    app: App,
    // The loop is dead: later window creates must fail loudly instead of queueing forever.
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

// Interim clear presenter: Wayland maps a window only once a buffer is committed. Field order is drop order: surface before context.
struct Presenter {
    surface: softbuffer::Surface<Arc<Window>, Arc<Window>>,
    _context: softbuffer::Context<Arc<Window>>,
}

// The window is an Arc because a render surface holds a clone as keep-alive; a demesne destroyed off the platform thread then drops the Window there, sound by winit's Send+Sync contract (Windows' thread-affine HWND destruction is untested by the build-only Windows CI). The presenter is None once a render surface owns presentation and is never restored, so it doubles as a one-attach-per-window guard: two swapchains on one native window break the compositor, and surface re-creation (device-loss recovery) is unbuilt.
struct WindowEntry {
    presenter: Option<Presenter>,
    window: Arc<Window>,
}

impl WindowEntry {
    // A present failure is logged and the next redraw retries. No-op once a render surface owns presentation.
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
    // One field, not per-window: the keyboard is one device, key events only reach the focused window, and winit re-delivers modifier state on focus change, so it self-corrects (including after a ModifiersChanged dropped for a destroyed window).
    modifiers: Flags<KeyModifiers>,
    // Process-wide like `modifiers`. Cleared on every focus change, gain included: releases made while unfocused never arrive, nor does focus loss for a destroyed window, and on gain X11 re-presses every held key synthetically.
    modifier_keys_held: ModifierKeysHeld,
}

impl App {
    // Panics if the RID allocator id space is exhausted, leaving PLATFORM unassigned so the next call would build a second EventLoop. Unreachable short of ~16.7M allocators, so it stays a panic.
    fn new() -> App {
        App {
            windows: RidAllocator::new("host-desktop::windows"),
            by_winit_id: HashMap::new(),
            events: EventQueue::new(),
            create_queue: Vec::new(),
            create_results: Vec::new(),
            next_create_token: 1,
            modifiers: Flags::empty(),
            modifier_keys_held: ModifierKeysHeld::default(),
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

/// The modifier bit a key sets while held, by its logical key without modifiers applied: a remap (Caps Lock as Control) counts and AltGr does not, and a layout's shifted level (Shift+Alt as Meta_L, which winit reports as unidentified) cannot hide the key. Super is the key W3C (and KeyModifiers) calls Meta.
fn modifier_bit(logical: &Key) -> Option<KeyModifiers> {
    match logical {
        Key::Named(NamedKey::Shift) => Some(KeyModifiers::Shift),
        Key::Named(NamedKey::Control) => Some(KeyModifiers::Control),
        Key::Named(NamedKey::Alt) => Some(KeyModifiers::Alt),
        Key::Named(NamedKey::Super) => Some(KeyModifiers::Meta),
        // A level shift with no bit in the set.
        Key::Named(NamedKey::AltGraph) => None,
        _ => None,
    }
}

/// The modifier keys down right now, by physical key, each with the bit it set at press: releasing one Shift while the other is down must keep Shift.
#[derive(Default)]
struct ModifierKeysHeld(Vec<(PhysicalKey, KeyModifiers)>);

impl ModifierKeysHeld {
    /// Records a key event and returns its modifier set as it stands once the event has applied, from winit's `reported` state (see modifiers_for_key).
    fn modifiers_for_event(
        &mut self,
        reported: Flags<KeyModifiers>,
        physical: PhysicalKey,
        logical: &Key,
        pressed: bool,
    ) -> Flags<KeyModifiers> {
        let (bit, still_held) = self.apply(physical, logical, pressed);
        modifiers_for_key(reported, bit, still_held)
    }

    /// Records a key event; returns the modifier bit the key carries (None for any other key) and whether some key still holds that bit afterwards.
    fn apply(
        &mut self,
        physical: PhysicalKey,
        logical: &Key,
        pressed: bool,
    ) -> (Option<KeyModifiers>, bool) {
        let recorded = self.0.iter().position(|&(key, _)| key == physical);
        // The bit recorded at press wins over the event's own logical key, which a layout change mid-hold can alter.
        let bit = match (recorded, pressed) {
            (Some(index), true) => Some(self.0[index].1),
            (Some(index), false) => Some(self.0.remove(index).1),
            (None, pressed) => {
                let bit = modifier_bit(logical);
                if let (Some(bit), true) = (bit, pressed) {
                    self.0.push((physical, bit));
                }
                bit
            }
        };
        let still_held = bit.is_some_and(|bit| self.0.iter().any(|&(_, held)| held == bit));
        (bit, still_held)
    }

    fn clear(&mut self) {
        self.0.clear();
    }
}

/// A key event's modifier set as it stands once the event has applied, whether winit's reported state is from before the event or after it.
fn modifiers_for_key(
    reported: Flags<KeyModifiers>,
    bit: Option<KeyModifiers>,
    still_held: bool,
) -> Flags<KeyModifiers> {
    let mut modifiers = reported;
    match bit {
        Some(bit) if still_held => modifiers |= bit,
        Some(bit) => modifiers.remove(bit),
        None => {}
    }
    modifiers
}

impl ApplicationHandler for App {
    fn resumed(&mut self, _event_loop: &ActiveEventLoop) {
        // Desktop fires this once at startup; windows are created in about_to_wait. Note winit requires RedrawRequested/Suspended/Resumed to be handled synchronously in-callback, not buffered like our event set, so the render surface work must come back here.
    }

    fn about_to_wait(&mut self, event_loop: &ActiveEventLoop) {
        // The only place &ActiveEventLoop exists, hence the only place windows can be created.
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
                            // Until the first present this triggers, the window is unmapped on Wayland.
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
            // Queued events can outlive a destroy by one pump.
            log::debug!(
                "platform event for unknown window {window_id:?} dropped (destroyed last pump?)"
            );
            return;
        };
        match event {
            WindowEvent::RedrawRequested => {
                // Synchronous in-callback, per winit's contract (see resumed).
                if let Some(entry) = self.windows.get_mut(rid) {
                    entry.present_clear();
                }
            }
            WindowEvent::Resized(size) => {
                if let Some(entry) = self.windows.get(rid) {
                    entry.window.request_redraw();
                }
                self.events.push(&EventWindowResized {
                    window: rid,
                    width: size.width,
                    height: size.height,
                });
            }
            WindowEvent::CloseRequested => {
                // Advisory: the platform layer never tears down a window on its own.
                self.events.push(&EventWindowCloseRequested { window: rid });
            }
            WindowEvent::Focused(focused) => {
                self.modifier_keys_held.clear();
                self.events.push(&EventWindowFocusChanged {
                    window: rid,
                    focused,
                });
            }
            WindowEvent::ModifiersChanged(modifiers) => {
                // Replaced wholesale, never merged, which is what makes it self-correcting.
                self.modifiers = modifier_set(modifiers.state());
            }
            WindowEvent::KeyboardInput { event, .. } => {
                let keycode = match event.physical_key {
                    PhysicalKey::Code(code) => keycode_from_winit(code),
                    PhysicalKey::Unidentified(_) => KeyCode::Unidentified,
                };
                let pressed = event.state == ElementState::Pressed;
                let modifiers = self.modifier_keys_held.modifiers_for_event(
                    self.modifiers,
                    event.physical_key,
                    &event.key_without_modifiers(),
                    pressed,
                );
                self.events.push(&EventKey {
                    window: rid,
                    keycode,
                    pressed,
                    repeat: event.repeat,
                    modifiers,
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

// The RefCell stays borrowed across the body, so platform exports must never re-enter each other.
fn with_platform<R>(
    body: impl FnOnce(&mut PlatformState) -> Result<R, FfiError>,
) -> Result<R, FfiError> {
    claim_or_verify_owner()?;
    PLATFORM.with(|cell| {
        let mut slot = cell.borrow_mut();
        if slot.is_none() {
            let mut builder = EventLoop::builder();
            // The owner token is the real guard; winit's main-thread assertion would otherwise panic on a legal off-main-thread first call. macOS has no such override and requires the main thread.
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
            let event_loop = builder.build().map_err(|error| FfiError::new(FfiCode::External, format!("platform event loop creation failed (headless environment / no display server? winit selects Wayland when WAYLAND_DISPLAY is set, else X11 via DISPLAY): {error}")))?;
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
            // A dead loop must not pump green forever. events_poll still works so the buffered tail can drain.
            return Err(FfiError::new(
                FfiCode::External,
                "the platform event loop has exited and cannot be pumped again",
            ));
        }
        Ok(())
    })
}

/// Polls buffered platform events into `buf` as whole event-wire records (format on buckminster_core::event), returning the bytes written and how many records remain buffered.
#[buckminster_export(ret_names(written, remaining))]
fn platform_events_poll(buf: &mut [u8]) -> Result<(u32, u32), FfiError> {
    with_platform(|state| Ok(events_drain(&mut state.app.events, buf)))
}

// Panics on a record that can never fit: the poll buffer is ModuleEvents' own fixed one, so an engine event outgrowing it is an engine bug.
fn events_drain(events: &mut EventQueue, buf: &mut [u8]) -> (u32, u32) {
    match events.drain_into(buf) {
        Ok((written, remaining)) => (written as u32, remaining as u32),
        Err(EventDrainError::RecordOversize {
            type_id,
            record_len,
        }) => panic!(
            "event record (type id {type_id:#018x}, {record_len} bytes) cannot fit the {}-byte poll buffer and was dropped; grow ModuleEvents' poll buffer",
            buf.len()
        ),
    }
}

/// Creates a native window and returns its handle. Synchronous: the command is flushed through about_to_wait by an immediate pump, and one that cannot drain (dead loop) is an error.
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
        // The pump may also buffer unrelated events, which poll out later.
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
                    FfiCode::External,
                    format!("window creation failed: {message}"),
                )),
            }
        } else {
            // The loop exited or the pump never reached about_to_wait.
            state
                .app
                .create_queue
                .retain(|command| command.token != token);
            Err(FfiError::new(
                FfiCode::External,
                "window creation did not complete: the platform event loop is no longer running",
            ))
        }
    })
}

/// Destroys a native window. CloseRequested is advisory; this is what tears down.
#[buckminster_export]
fn window_destroy(window: Rid<handle::Window>) -> Result<(), FfiError> {
    with_platform(|state| {
        match state.app.windows.remove(window) {
            Ok(entry) => {
                state.app.by_winit_id.remove(&entry.window.id());
                // Closes the window unless a live render surface still holds the keep-alive Arc; then it survives untracked until that surface is destroyed. Correct order is surface-then-window; the keep-alive makes the wrong order safe, not invisible.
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
    with_platform(|state| match state.app.windows.try_get(window) {
        Ok(entry) => {
            entry.window.set_title(title);
            Ok(())
        }
        Err(why) => {
            let raw = window.raw();
            Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!("window set_title: invalid handle {raw:#x}: {why}"),
            ))
        }
    })
}

/// Creates a WebGPU render surface for the window on the given demesne; on success the render surface owns presentation. Platform pointers go Rust-to-Rust into the RLL and never cross the FFI. Returns the null handle, with the reason logged, when the window already has a surface, its handles are unavailable or of an unsupported flavor, or the demesne has no ready render device.
#[buckminster_export(ret_names(surface))]
fn window_render_surface_create(
    window: Rid<handle::Window>,
    demesne: Rid<buckminster_core::handle::Demesne>,
) -> Result<Rid<buckminster_rll::handle::Surface>, FfiError> {
    use buckminster_rll::surface::SurfaceSource;
    use winit::raw_window_handle::{
        HasDisplayHandle, HasWindowHandle, RawDisplayHandle, RawWindowHandle,
    };
    // Phase 1, under the platform borrow: copy the raw handles out and clone the keep-alive. The borrow is released before the RLL call so no cross-module lock edge exists; the platform is thread-bound, so nothing races the entry meanwhile.
    let resolved = with_platform(|state| {
        let entry = match state.app.windows.try_get(window) {
            Ok(entry) => entry,
            Err(why) => {
                let raw = window.raw();
                return Err(FfiError::new(
                    FfiCode::InvalidArgument,
                    format!("window render surface create: invalid handle {raw:#x}: {why}"),
                ));
            }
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
        // SAFETY (every arm): the handles come from this live winit window, and the keep-alive is a clone of the window's Arc, so the window and its handles stay valid while it lives.
        let keep_alive = Box::new(entry.window.clone());
        let source = match (display, window_handle) {
            (RawDisplayHandle::Wayland(display), RawWindowHandle::Wayland(surface)) => unsafe {
                SurfaceSource::wayland(
                    display.display.as_ptr(),
                    surface.surface.as_ptr(),
                    keep_alive,
                )
            },
            (RawDisplayHandle::Xlib(display), RawWindowHandle::Xlib(xlib_window)) => {
                let Some(xlib_display) = display.display else {
                    log::error!(
                        "window render surface create: the windowing library reports no Xlib display for window {:#x}; returning the null handle",
                        window.raw()
                    );
                    return Ok(None);
                };
                unsafe {
                    SurfaceSource::xlib(
                        xlib_display.as_ptr(),
                        // rwh's Xlib window id is c_ulong, which isn't u64 on every target.
                        #[allow(clippy::useless_conversion)]
                        u64::from(xlib_window.window),
                        keep_alive,
                    )
                }
            }
            (RawDisplayHandle::Windows(_), RawWindowHandle::Win32(win32)) => unsafe {
                SurfaceSource::windows_hwnd(
                    // hinstance may legitimately be absent; wgpu-native falls back to GetModuleHandle on null.
                    win32
                        .hinstance
                        .map_or(std::ptr::null_mut(), |value| value.get() as *mut c_void),
                    win32.hwnd.get() as *mut c_void,
                    keep_alive,
                )
            },
            _ => {
                log::error!(
                    "window render surface create: unsupported platform handle flavor for window {:#x}; returning the null handle",
                    window.raw()
                );
                return Ok(None);
            }
        };
        Ok(Some(source))
    })?;
    let Some(source) = resolved else {
        return Ok(Rid::NULL);
    };
    // Phase 2, no platform state held: the RLL takes the demesne lock.
    let surface = buckminster_rll::surface::render_surface_create(demesne, source)?;
    if surface.is_null() {
        return Ok(surface);
    }
    // Phase 3: drop the interim presenter. Every failure path above keeps it, so a surfaceless window never goes unpainted.
    with_platform(|state| {
        if let Some(entry) = state.app.windows.get_mut(window) {
            entry.presenter = None;
        }
        Ok(())
    })?;
    Ok(surface)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[buckminster_test_support::test]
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

    use winit::keyboard::KeyCode as Code;

    const SHIFT: Key = Key::Named(NamedKey::Shift);

    fn key(
        held: &mut ModifierKeysHeld,
        reported: Flags<KeyModifiers>,
        code: Code,
        logical: &Key,
        pressed: bool,
    ) -> Flags<KeyModifiers> {
        held.modifiers_for_event(reported, PhysicalKey::Code(code), logical, pressed)
    }

    #[buckminster_test_support::test]
    fn a_modifier_keys_own_event_carries_the_state_after_it() {
        for (code, logical, modifier) in [
            (Code::ShiftLeft, SHIFT, KeyModifiers::Shift),
            (
                Code::ControlLeft,
                Key::Named(NamedKey::Control),
                KeyModifiers::Control,
            ),
            (Code::AltLeft, Key::Named(NamedKey::Alt), KeyModifiers::Alt),
            (
                Code::SuperLeft,
                Key::Named(NamedKey::Super),
                KeyModifiers::Meta,
            ),
        ] {
            let mut held = ModifierKeysHeld::default();
            // Reported from before each event, as X11 delivers it.
            assert_eq!(
                key(&mut held, Flags::empty(), code, &logical, true),
                Flags::from(modifier),
                "{code:?} down"
            );
            assert_eq!(
                key(&mut held, Flags::from(modifier), code, &logical, false),
                Flags::empty(),
                "{code:?} up"
            );
        }
    }

    #[buckminster_test_support::test]
    fn a_reported_state_from_after_the_event_gives_the_same_result() {
        let mut held = ModifierKeysHeld::default();
        let shift = Flags::from(KeyModifiers::Shift);
        assert_eq!(key(&mut held, shift, Code::ShiftLeft, &SHIFT, true), shift);
        assert_eq!(
            key(&mut held, Flags::empty(), Code::ShiftLeft, &SHIFT, false),
            Flags::empty()
        );
    }

    #[buckminster_test_support::test]
    fn releasing_one_of_two_held_shifts_keeps_shift() {
        let mut held = ModifierKeysHeld::default();
        let shift = Flags::from(KeyModifiers::Shift);
        assert_eq!(
            key(&mut held, Flags::empty(), Code::ShiftLeft, &SHIFT, true),
            shift
        );
        assert_eq!(key(&mut held, shift, Code::ShiftRight, &SHIFT, true), shift);
        assert_eq!(key(&mut held, shift, Code::ShiftLeft, &SHIFT, false), shift);
        assert_eq!(
            key(&mut held, shift, Code::ShiftRight, &SHIFT, false),
            Flags::empty()
        );
    }

    #[buckminster_test_support::test]
    fn other_modifiers_held_are_left_alone() {
        let mut held = ModifierKeysHeld::default();
        let control = Flags::from(KeyModifiers::Control);
        assert_eq!(
            key(&mut held, control, Code::ShiftLeft, &SHIFT, true),
            KeyModifiers::Control | KeyModifiers::Shift
        );
        assert_eq!(
            key(
                &mut held,
                KeyModifiers::Control | KeyModifiers::Shift,
                Code::ShiftLeft,
                &SHIFT,
                false
            ),
            control
        );
    }

    #[buckminster_test_support::test]
    fn altgr_on_the_right_alt_key_adds_no_bit() {
        let mut held = ModifierKeysHeld::default();
        let altgr = Key::Named(NamedKey::AltGraph);
        assert_eq!(
            key(&mut held, Flags::empty(), Code::AltRight, &altgr, true),
            Flags::empty()
        );
        assert_eq!(
            key(&mut held, Flags::empty(), Code::AltRight, &altgr, false),
            Flags::empty()
        );
    }

    #[buckminster_test_support::test]
    fn a_remapped_logical_modifier_is_honoured() {
        let mut held = ModifierKeysHeld::default();
        let control = Key::Named(NamedKey::Control);
        assert_eq!(
            key(&mut held, Flags::empty(), Code::CapsLock, &control, true),
            Flags::from(KeyModifiers::Control)
        );
        assert_eq!(
            key(
                &mut held,
                Flags::from(KeyModifiers::Control),
                Code::CapsLock,
                &control,
                false
            ),
            Flags::empty()
        );
    }

    #[buckminster_test_support::test]
    fn focus_loss_forgets_the_held_keys() {
        let mut held = ModifierKeysHeld::default();
        let shift = Flags::from(KeyModifiers::Shift);
        key(&mut held, Flags::empty(), Code::ShiftLeft, &SHIFT, true);
        held.clear();
        assert_eq!(
            key(&mut held, Flags::empty(), Code::ShiftRight, &SHIFT, true),
            shift
        );
        assert_eq!(
            key(&mut held, shift, Code::ShiftRight, &SHIFT, false),
            Flags::empty()
        );
    }

    #[buckminster_test_support::test]
    fn a_repeat_press_is_idempotent() {
        let mut held = ModifierKeysHeld::default();
        let shift = Flags::from(KeyModifiers::Shift);
        key(&mut held, Flags::empty(), Code::ShiftLeft, &SHIFT, true);
        assert_eq!(key(&mut held, shift, Code::ShiftLeft, &SHIFT, true), shift);
        assert_eq!(
            key(&mut held, shift, Code::ShiftLeft, &SHIFT, false),
            Flags::empty()
        );
    }

    #[buckminster_test_support::test]
    fn the_bit_recorded_at_press_wins_over_a_changed_logical_key() {
        let mut held = ModifierKeysHeld::default();
        let control = Key::Named(NamedKey::Control);
        let shift = Flags::from(KeyModifiers::Shift);
        assert_eq!(
            key(&mut held, Flags::empty(), Code::CapsLock, &SHIFT, true),
            shift
        );
        assert_eq!(key(&mut held, shift, Code::CapsLock, &control, true), shift);
        assert_eq!(
            key(&mut held, shift, Code::CapsLock, &control, false),
            Flags::empty()
        );
    }

    #[buckminster_test_support::test]
    fn a_release_never_seen_pressed_drops_only_its_own_bit() {
        let mut held = ModifierKeysHeld::default();
        assert_eq!(
            key(
                &mut held,
                KeyModifiers::Control | KeyModifiers::Shift,
                Code::ShiftLeft,
                &SHIFT,
                false
            ),
            Flags::from(KeyModifiers::Control)
        );
    }

    #[buckminster_test_support::test]
    fn a_non_modifier_key_passes_the_reported_state_through() {
        let mut held = ModifierKeysHeld::default();
        let letter = Key::Character("a".into());
        for reported in [
            Flags::empty(),
            Flags::from(KeyModifiers::Shift),
            KeyModifiers::Shift | KeyModifiers::Alt,
        ] {
            assert_eq!(
                key(&mut held, reported, Code::KeyA, &letter, true),
                reported
            );
            assert_eq!(
                key(&mut held, reported, Code::KeyA, &letter, false),
                reported
            );
        }
    }

    #[buckminster_test_support::test]
    fn an_event_record_too_big_for_the_poll_buffer_panics_and_is_dropped() {
        let mut events = EventQueue::new();
        events.push(&EventWindowResized {
            window: Rid::from_raw(1),
            width: 2,
            height: 3,
        });
        events.push(&EventWindowCloseRequested {
            window: Rid::from_raw(1),
        });
        // Fits the close request's record but not the resize's.
        let mut buf = [0u8; 20];
        let outcome = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
            events_drain(&mut events, &mut buf)
        }));
        assert!(outcome.is_err(), "an oversize record must panic");
        // The panic still dropped the record, so the drain loop moves on to the one behind it.
        assert_eq!(events_drain(&mut events, &mut buf), (20, 0));
    }

    #[buckminster_test_support::test]
    fn winit_mapping_is_name_faithful() {
        // Spot anchors; the shared keycode_list gives the structural guarantee.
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

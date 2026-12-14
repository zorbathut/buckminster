//! The desktop platform layer: winit in pump mode behind flat buckminster_platform_*/buckminster_window_* exports (host territory, which keeps windowing symbols out of the wasm builds). Events buffer on core's event wire (buckminster_core::event) and C# pulls them via bulk poll; no Rust->C# callback fires from here, which keeps callback rule 4 honest against winit's dispatch reentrancy.
//!
//! A process singleton (one event loop, one event buffer) and thread-bound: the first platform call claims its thread and every later call must come from it, because winit's EventLoop is !Send. One thread for the whole process, where demesnes are bound one each to their own creating threads; ARCHITECTURE.md's threading section carries the contract.
//!
//! Event loop and window creation failures (no display server, a window the OS refuses) and a dead loop are the windowing layer's and report as External with a descriptive message: nothing here ever asks the loop to exit, so an exited loop is winit's or the OS's doing. A wrong-thread call is the caller's, InvalidArgument. Neither is a fallback signal: a host that wants to fall back headless programmatically needs a capability query (future work), not error-code probing.

use std::cell::RefCell;
use std::collections::HashMap;
use std::num::NonZeroU32;
use std::sync::Arc;
use std::time::Duration;

use winit::application::ApplicationHandler;
use winit::dpi::{LogicalSize, PhysicalSize, Size};
use winit::dpi::{PhysicalPosition, PhysicalSize as PhysicalExtent};
use winit::event::{
    DeviceEvent, DeviceId, ElementState, Ime, MouseScrollDelta, RawKeyEvent, WindowEvent,
};
use winit::event_loop::{ActiveEventLoop, EventLoop};
use winit::keyboard::{Key, ModifiersState, NamedKey, PhysicalKey};
use winit::platform::modifier_supplement::KeyEventExtModifierSupplement;
use winit::window::{Window, WindowId};

use buckminster_core::event::EventQueue;
use buckminster_core::ffi::{FfiCode, FfiError, Flags, buckminster_export};
use buckminster_core::rid::{Rid, RidAllocator};
use buckminster_core::thread::ThreadOwner;
use buckminster_input::keycode::KeyCode;
use buckminster_input::modifiers::ModifierKeysHeld;
use buckminster_input::semantics::SemanticUpdate;
use buckminster_input::{KeyModifiers, MouseButton};
use buckminster_windowing::held::DroppedKeys;
use buckminster_windowing::keys::KeyTracker;
use buckminster_windowing::text::TextNormalizer;
use buckminster_windowing::{
    EventSemanticAction, EventSemanticsActive, EventWindowCloseRequested, EventWindowFocusChanged,
    EventWindowLost, WindowSizeUnit,
};

use crate::semantics;

use buckminster_windowing::handle;
use buckminster_windowing::metrics::WindowMetrics;
use buckminster_windowing::mouse::{MouseTracker, PIXELS_PER_NOTCH};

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

// State lives in a thread_local; the owner makes a wrong-thread call a loud error instead of an invisible second event loop.
static OWNER: ThreadOwner = ThreadOwner::new();
thread_local! {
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
    unit: WindowSizeUnit,
}

// A created window as creation knew it: its handle, its client size in physical pixels and its display scale, which seed the metrics tracker.
struct Created {
    window: Rid<handle::Window>,
    width: u32,
    height: u32,
    scale: f32,
}

// softbuffer 0RGB: dark slate -- obviously a window, obviously not rendering yet.
const CLEAR_COLOR: u32 = 0x0020_2430;

// Interim clear presenter: Wayland maps a window only once a buffer is committed. Field order is drop order: surface before context.
struct Presenter {
    surface: softbuffer::Surface<Arc<Window>, Arc<Window>>,
    _context: softbuffer::Context<Arc<Window>>,
}

// The window is an Arc because a render surface owns a clone of it. That clone is let go of on the platform thread too, which macOS needs (a winit window dropped off the main thread waits on it): a render surface is made by a platform call on its demesne's thread (window_render_surface_create), and a demesne is pinned to the thread that made it. The presenter is None once a render surface owns presentation and is never restored, so it doubles as a one-attach-per-window guard: two swapchains on one native window break the compositor, and surface re-creation (device-loss recovery) is unbuilt.
struct WindowEntry {
    presenter: Option<Presenter>,
    // The CAMetalLayer a render surface presents to, made at the first one, a sublayer of the window's view that follows its size and scale. Before `window`, so it goes first; the provider holds its own retain while a surface uses it.
    #[cfg(target_os = "macos")]
    metal_layer: Option<raw_window_metal::Layer>,
    window: Arc<Window>,
    // The caret rect last given to the IME, so an unchanged one isn't resent every pump.
    ime_caret: Option<[f32; 4]>,
    access: accesskit_winit::Adapter,
    // The window's whole tree, which the adapter's activation handler answers from.
    access_tree: semantics::Tree,
    // A physical size it was asked for, until the first scale change: a platform that learns the scale only once the window is shown (Wayland) would otherwise keep the request's logical size, scaling it.
    physical_request: Option<PhysicalSize<u32>>,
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
    create_results: Vec<(u64, Result<Created, String>)>,
    next_create_token: u64,
    // One field, not per-window: the keyboard is one device, key events only reach the focused window, and winit re-delivers modifier state on focus change, so it self-corrects (including after a ModifiersChanged dropped for a destroyed window).
    modifiers: Flags<KeyModifiers>,
    // Process-wide like `modifiers`. Cleared on every focus change, gain included: releases made while unfocused never arrive, nor does focus loss for a destroyed window.
    modifier_keys_held: ModifierKeysHeld<PhysicalKey>,
    mouse: MouseTracker<winit::event::MouseButton>,
    keys: KeyTracker<PhysicalKey>,
    metrics: WindowMetrics,
    ime_keys: DroppedKeys<PhysicalKey>,
    // Keys down since before focus came, which winit reports a synthetic press for on X11 and Windows.
    unseen_keys: DroppedKeys<PhysicalKey>,
    text: TextNormalizer,
    // Opened on first use and kept: on X11 the clipboard's contents are served from it, and go when it does.
    clipboard: Option<arboard::Clipboard>,
    // Windows that asked to paste, served at the next pump, so a paste never lands among the records being drained when it was asked for.
    pastes: Vec<Rid<handle::Window>>,
    // What AccessKit's handlers asked, from their own threads, reported at the next pump.
    access_requests: semantics::Requests,
    // The windows winit last said have focus: more than one only between one's loss and another's gain.
    focused: Vec<Rid<handle::Window>>,
    #[cfg(feature = "gamepad")]
    pads: buckminster_gamepad::desktop::DesktopPads,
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
            mouse: MouseTracker::default(),
            keys: KeyTracker::default(),
            metrics: WindowMetrics::default(),
            ime_keys: DroppedKeys::default(),
            unseen_keys: DroppedKeys::default(),
            text: TextNormalizer::default(),
            clipboard: None,
            pastes: Vec::new(),
            access_requests: semantics::Requests::default(),
            focused: Vec::new(),
            #[cfg(feature = "gamepad")]
            pads: buckminster_gamepad::desktop::DesktopPads::default(),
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

fn mouse_button_from_winit(button: winit::event::MouseButton) -> MouseButton {
    match button {
        winit::event::MouseButton::Left => MouseButton::Left,
        winit::event::MouseButton::Right => MouseButton::Right,
        winit::event::MouseButton::Middle => MouseButton::Middle,
        winit::event::MouseButton::Back => MouseButton::Back,
        winit::event::MouseButton::Forward => MouseButton::Forward,
        winit::event::MouseButton::Other(_) => MouseButton::Unidentified,
    }
}

/// A wheel turn in notches, signed as `EventMouseWheel` is. winit's positive x moves the content right, which is the wheel tilted left, so x flips; its positive y is the wheel rolled away, as ours. A pixel delta (touchpads, outside X11) is physical pixels, which the window's `scale_factor` turns into the logical pixels `PIXELS_PER_NOTCH` counts.
fn wheel_notches(delta: MouseScrollDelta, scale_factor: f64) -> (f32, f32) {
    match delta {
        // Subtracted from zero, not negated, so an untilted wheel reads 0, never -0.
        MouseScrollDelta::LineDelta(x, y) => (0.0 - x, y),
        MouseScrollDelta::PixelDelta(position) => (
            (0.0 - (position.x / scale_factor) as f32) / PIXELS_PER_NOTCH,
            (position.y / scale_factor) as f32 / PIXELS_PER_NOTCH,
        ),
    }
}

/// The character a key types with no modifiers held, as EventKey carries it: 0 unless the layout gives the key exactly one character, a printable one.
fn key_character(unmodified: &Key) -> u32 {
    let Key::Character(text) = unmodified else {
        return 0;
    };
    let mut chars = text.chars();
    match (chars.next(), chars.next()) {
        (Some(only), None) if !only.is_control() => only as u32,
        _ => 0,
    }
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

impl ApplicationHandler for App {
    /// Device events arrive while no window has focus, on X11, so an arm added here filters by focus itself.
    ///
    /// A raw key press is X11's word that a key went down now: it arrives before the window's press, and never for the server's auto-repeat, so a key whose press was synthesized at focus but went down after the focus change is restored before its real press comes, while a key held since before focus raised its raw press before anything was dropped. A client injecting its own repeats as presses (VNC, input sharing such as Barrier) raises raw presses for them too, so there a key held into focus counts as pressed at its next repeat: an accepted limitation. Only keys dropped as unseen are restored; a key the IME took stays the composition's.
    fn device_event(
        &mut self,
        _event_loop: &ActiveEventLoop,
        _device: DeviceId,
        event: DeviceEvent,
    ) {
        if let DeviceEvent::Key(RawKeyEvent {
            physical_key,
            state: ElementState::Pressed,
        }) = event
        {
            self.unseen_keys.restore(&physical_key);
        }
    }

    fn resumed(&mut self, _event_loop: &ActiveEventLoop) {
        // Desktop fires this once at startup; windows are created in about_to_wait. Note winit requires RedrawRequested/Suspended/Resumed to be handled synchronously in-callback, not buffered like our event set, so the render surface work must come back here.
    }

    fn about_to_wait(&mut self, event_loop: &ActiveEventLoop) {
        // The only place &ActiveEventLoop exists, hence the only place windows can be created.
        for command in self.create_queue.drain(..) {
            // Created hidden and shown once set up, so whatever must exist before a window is first shown (an accessibility adapter) can be made in between.
            let attributes = Window::default_attributes()
                .with_title(&command.title)
                .with_inner_size(match command.unit {
                    WindowSizeUnit::Logical => Size::Logical(LogicalSize::new(
                        f64::from(command.width),
                        f64::from(command.height),
                    )),
                    WindowSizeUnit::Physical => {
                        Size::Physical(PhysicalSize::new(command.width, command.height))
                    }
                })
                .with_visible(false);
            // winit's file drag-and-drop calls OleInitialize, which needs a single-threaded COM apartment and panics on the platform thread when the host made it MTA, as .NET does for Main and every thread it starts. Nothing consumes file drops yet; supporting them means an STA platform thread.
            #[cfg(target_os = "windows")]
            let attributes = {
                use winit::platform::windows::WindowAttributesExtWindows;
                attributes.with_drag_and_drop(false)
            };
            match event_loop.create_window(attributes) {
                Ok(window) => {
                    let window = Arc::new(window);
                    let winit_id = window.id();
                    match softbuffer::Context::new(window.clone()).and_then(|context| {
                        softbuffer::Surface::new(&context, window.clone())
                            .map(|surface| (context, surface))
                    }) {
                        Ok((context, surface)) => {
                            let access_tree = semantics::Tree::default();
                            let access = accesskit_winit::Adapter::with_direct_handlers(
                                event_loop,
                                &window,
                                semantics::Handler::new(
                                    winit_id,
                                    &self.access_requests,
                                    &access_tree,
                                ),
                                semantics::Handler::new(
                                    winit_id,
                                    &self.access_requests,
                                    &access_tree,
                                ),
                                semantics::Handler::new(
                                    winit_id,
                                    &self.access_requests,
                                    &access_tree,
                                ),
                            );
                            window.set_visible(true);
                            // Until the first present this triggers, the window is unmapped on Wayland.
                            window.request_redraw();
                            // Narrowed to the wire's f32, which UiRoot.Scale also is.
                            let scale = window.scale_factor() as f32;
                            let size = window.inner_size();
                            let rid = self.windows.insert(WindowEntry {
                                physical_request: match command.unit {
                                    WindowSizeUnit::Logical => None,
                                    WindowSizeUnit::Physical => {
                                        Some(PhysicalSize::new(command.width, command.height))
                                    }
                                },
                                ime_caret: None,
                                access,
                                access_tree,
                                presenter: Some(Presenter {
                                    surface,
                                    _context: context,
                                }),
                                #[cfg(target_os = "macos")]
                                metal_layer: None,
                                window,
                            });
                            self.by_winit_id.insert(winit_id, rid);
                            self.metrics.created(rid, size.width, size.height, scale);
                            self.create_results.push((
                                command.token,
                                Ok(Created {
                                    window: rid,
                                    width: size.width,
                                    height: size.height,
                                    scale,
                                }),
                            ));
                            // Always on, as on the web: the engine keeps the window's tree current, so an adapter asking for it gets it at once.
                            self.events.push(&EventSemanticsActive {
                                window: rid,
                                active: true,
                            });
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
        if let Some(entry) = self.windows.get_mut(rid) {
            // AccessKit sees every event first, as it asks.
            entry.access.process_event(&entry.window, &event);
        }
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
                self.metrics
                    .resized(&mut self.events, rid, size.width, size.height);
            }
            // Reported at once. The platform's suggested size is left alone, so a window keeps its logical size where the platform allows, except at the first change of a window asked for in physical pixels, which keeps those. Every backend sends its Resized for the size it then applies within this same dispatch, so it reaches C# in the same pump.
            WindowEvent::ScaleFactorChanged {
                scale_factor,
                mut inner_size_writer,
            } => {
                if let Some(size) = self
                    .windows
                    .get_mut(rid)
                    .and_then(|entry| entry.physical_request.take())
                    && let Err(error) = inner_size_writer.request_inner_size(size)
                {
                    log::warn!(
                        "window {:#x} couldn't keep its requested {}x{} physical pixels through its first scale change: {error}",
                        rid.raw(),
                        size.width,
                        size.height
                    );
                }
                self.metrics
                    .scale_changed(&mut self.events, rid, scale_factor as f32);
            }
            WindowEvent::CloseRequested => {
                // Advisory: the platform layer never tears down a window on its own.
                self.events.push(&EventWindowCloseRequested { window: rid });
            }
            // Only a death outside the engine reaches here: window_destroy untracks a window before dropping it, and a backend that reports that drop at all does so in a later dispatch, where the lookup above drops it (Windows replays it early in the next pump, before about_to_wait creates new windows, and X11 hands out XIDs incrementally, so no new window has taken the id). The entry stays, over a dead native window, until C# destroys the Window in reply.
            WindowEvent::Destroyed => {
                self.focused.retain(|known| *known != rid);
                self.events.push(&EventWindowLost { window: rid });
            }
            WindowEvent::Focused(focused) => {
                self.focused.retain(|known| *known != rid);
                if focused {
                    self.focused.push(rid);
                }
                if !focused {
                    // Their releases go wherever focus went (on Wayland and macOS winit synthesizes none), so they are released here first.
                    self.mouse.release_all(&mut self.events, rid);
                    self.keys.release_all(&mut self.events, rid);
                    self.ime_keys.forget_window(rid);
                    self.unseen_keys.forget_window(rid);
                }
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
            WindowEvent::KeyboardInput {
                event,
                is_synthetic,
                ..
            } => {
                let keycode = match event.physical_key {
                    PhysicalKey::Code(code) => keycode_from_winit(code),
                    PhysicalKey::Unidentified(_) => KeyCode::Unidentified,
                };
                let pressed = event.state == ElementState::Pressed;
                // winit synthesizes a release for each held key when focus leaves (X11, Windows), which the focus loss above makes on every backend.
                if is_synthetic && !pressed {
                    return;
                }
                // Every report the platform made, so a modifier down since before focus still counts once its key is known.
                let bit = modifier_bit(&event.key_without_modifiers());
                let modifiers = self.modifier_keys_held.modifiers_for_event(
                    self.modifiers,
                    event.physical_key,
                    bit,
                    pressed,
                );
                // Windows reports a key the IME takes as Process; the other platforms never deliver one.
                let taken = event.logical_key == Key::Named(NamedKey::Process);
                if !self
                    .ime_keys
                    .deliver(rid, event.physical_key, pressed, taken)
                {
                    return;
                }
                // winit synthesizes a press for each key already down when focus comes (X11, Windows), which the window never saw go down, as a page never does; X11 then reports its first auto-repeat as a fresh press. Its keyboard read can come after the focus change, though, so a key pressed just after it is synthesized too, until its raw press restores it (device_event).
                if self
                    .unseen_keys
                    .deliver(rid, event.physical_key, pressed, is_synthetic)
                {
                    let character = key_character(&event.key_without_modifiers());
                    self.keys.key(
                        &mut self.events,
                        rid,
                        event.physical_key,
                        keycode,
                        character,
                        bit.is_some(),
                        pressed,
                        event.repeat,
                        modifiers,
                    );
                }
                // Text is its own stream, as on the web's text element: a key held since before focus that the OS repeats still types.
                if let (Some(text), false) = (&event.text, is_synthetic) {
                    self.text
                        .typed(&mut self.events, rid, text, pressed, self.modifiers);
                }
            }
            // Enabled and Disabled mean different things per backend (a composition starting on Windows, an input method entering on Wayland), so only the composition itself is reported; both mean no composition shows any more.
            WindowEvent::Ime(Ime::Enabled) => {
                self.text.ime_enabled(rid);
            }
            WindowEvent::Ime(Ime::Preedit(text, cursor)) => {
                self.text.preedit(&mut self.events, rid, &text, cursor);
            }
            WindowEvent::Ime(Ime::Commit(text)) => {
                self.text.commit(&mut self.events, rid, &text);
            }
            WindowEvent::Ime(Ime::Disabled) => {
                self.text.preedit(&mut self.events, rid, "", None);
            }
            WindowEvent::CursorEntered { .. } => {
                self.mouse.crossed(&mut self.events, rid, true);
            }
            WindowEvent::CursorLeft { .. } => {
                self.mouse.crossed(&mut self.events, rid, false);
            }
            WindowEvent::CursorMoved { position, .. } => {
                self.mouse.moved(
                    &mut self.events,
                    rid,
                    position.x as f32,
                    position.y as f32,
                    self.modifiers,
                );
            }
            WindowEvent::MouseInput { state, button, .. } => {
                self.mouse.button(
                    &mut self.events,
                    rid,
                    button,
                    mouse_button_from_winit(button),
                    state == ElementState::Pressed,
                    self.modifiers,
                );
            }
            WindowEvent::MouseWheel { delta, .. } => {
                let scale_factor = self
                    .windows
                    .get(rid)
                    .expect("a window mapped by its winit id has an entry")
                    .window
                    .scale_factor();
                let (x, y) = wheel_notches(delta, scale_factor);
                // winit puts no position on a wheel turn, so there is no fallback for one before any move.
                self.mouse
                    .wheel(&mut self.events, rid, x, y, None, self.modifiers);
            }
            _ => {}
        }
    }
}

// The RefCell stays borrowed across the body, so platform exports must never re-enter each other.
fn with_platform<R>(
    body: impl FnOnce(&mut PlatformState) -> Result<R, FfiError>,
) -> Result<R, FfiError> {
    // Before the claim, so a refused thread doesn't take the platform from the main thread. winit would panic instead.
    #[cfg(target_os = "macos")]
    if !on_main_thread() {
        return Err(FfiError::new(
            FfiCode::InvalidArgument,
            "platform windowing (buckminster_platform_*, buckminster_window_*) is called off the process's main thread: on macOS its calls must all come from the main thread, which the generated Program.Main runs on",
        ));
    }
    OWNER.claim_or_verify("platform windowing (buckminster_platform_*, buckminster_window_*)")?;
    PLATFORM.with(|cell| {
        let mut slot = cell.borrow_mut();
        if slot.is_none() {
            let mut builder = EventLoop::builder();
            // The owner token is the real guard; winit's main-thread assertion would otherwise panic on a legal off-main-thread first call. macOS has no such override: there the main-thread check above refuses other threads first.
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
            // On X11, raw key presses are what restore a key whose press was synthesized from a keyboard read that came after it went down (App::device_event). Selected only while focused, they would miss the press that raced the focus change. Only X11: on Windows this would sink every process's input in the background, and Wayland and macOS have no raw keys.
            #[cfg(target_os = "linux")]
            {
                use winit::platform::x11::EventLoopExtX11;
                if event_loop.is_x11() {
                    event_loop.listen_device_events(winit::event_loop::DeviceEvents::Always);
                }
            }
            #[cfg(target_os = "macos")]
            crate::quit::install();
            *slot = Some(PlatformState { event_loop, app: App::new(), exited: false });
        }
        body(slot.as_mut().expect("just initialized above"))
    })
}

#[cfg(target_os = "macos")]
fn on_main_thread() -> bool {
    unsafe extern "C" {
        // libSystem's: whether the calling thread is the process's main thread.
        fn pthread_main_np() -> std::ffi::c_int;
    }
    // SAFETY: no arguments, no preconditions.
    unsafe { pthread_main_np() != 0 }
}

fn pump_once(state: &mut PlatformState) {
    use winit::platform::pump_events::{EventLoopExtPumpEvents, PumpStatus};
    if state.exited {
        return;
    }
    serve_pastes(&mut state.app);
    serve_access_requests(&mut state.app);
    if let PumpStatus::Exit(_) = state
        .event_loop
        .pump_app_events(Some(Duration::ZERO), &mut state.app)
    {
        state.exited = true;
    }
    #[cfg(target_os = "macos")]
    if crate::quit::take_requested() {
        // Quit asks every window to close, as each one's close button would, in handle order so the order doesn't hang on the map's.
        let mut windows: Vec<Rid<handle::Window>> =
            state.app.by_winit_id.values().copied().collect();
        if windows.is_empty() {
            log::warn!(
                "macOS Quit with no window open: nothing to ask to close, so it does nothing"
            );
        }
        windows.sort_by_key(|window| window.raw());
        for window in windows {
            state.app.events.push(&EventWindowCloseRequested { window });
        }
    }
    // The pump's end, when the focus it ends with is known.
    #[cfg(feature = "gamepad")]
    {
        let focused = !state.app.focused.is_empty();
        state.app.pads.pump(&mut state.app.events, focused);
    }
}

/// Starts or stops the platform's pads (`IPlatformGamepads`): while started, each pump reports them through the shared tracker. A platform gilrs can't read reports a warning and has no pads, rather than failing the game's start. Refused by a build that doesn't link the gamepad package, which a game without the gamepad module never asks for.
#[buckminster_export]
fn platform_gamepads(started: bool) -> Result<(), FfiError> {
    with_platform(|state| gamepads(state, started))
}

#[cfg(feature = "gamepad")]
fn gamepads(state: &mut PlatformState, started: bool) -> Result<(), FfiError> {
    if !started {
        state.app.pads.stop();
    } else if let Err(why) = state.app.pads.start() {
        log::warn!("{why}; this run has no gamepads");
    }
    Ok(())
}

#[cfg(not(feature = "gamepad"))]
fn gamepads(_state: &mut PlatformState, _started: bool) -> Result<(), FfiError> {
    Err(FfiError::new(
        FfiCode::External,
        "platform gamepads: this build doesn't link the gamepad package",
    ))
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
    with_platform(|state| Ok(state.app.events.poll(buf)))
}

/// Creates a native window of `width` x `height` in `unit` and returns its handle, its client size in physical pixels and its display scale, as best known at creation: a later difference is reported as an event. Synchronous: the command is flushed through about_to_wait by an immediate pump, and one that cannot drain (dead loop) is an error.
#[buckminster_export(ret_names(window, actual_width, actual_height, scale))]
fn window_create(
    title: &str,
    width: u32,
    height: u32,
    unit: WindowSizeUnit,
) -> Result<(Rid<handle::Window>, u32, u32, f32), FfiError> {
    with_platform(|state| {
        let token = state.app.next_create_token;
        state.app.next_create_token += 1;
        state.app.create_queue.push(CommandCreate {
            token,
            title: title.to_string(),
            width,
            height,
            unit,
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
                Ok(created) => Ok((created.window, created.width, created.height, created.scale)),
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
                state.app.mouse.forget(window);
                state.app.keys.forget(window);
                state.app.ime_keys.forget_window(window);
                state.app.unseen_keys.forget_window(window);
                state.app.focused.retain(|known| *known != window);
                state.app.metrics.forget(window);
                state.app.text.forget(window);
                // Closes the window unless a live render surface still owns a clone of the Arc; then it survives untracked until that surface is destroyed. Correct order is surface-then-window; the surface's clone makes the wrong order safe, not invisible.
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

/// Feeds a native window's text agent the field being edited in it: its session (`TextInputState.Session`, or 0 when nothing is editing) and its caret, in the window's pixels, where the IME puts its candidate window. A new session resets the IME, so a composition in flight never lands in the next field; with none, the IME is off, so keys never compose.
#[buckminster_export]
fn window_set_text_input(
    window: Rid<handle::Window>,
    session: u64,
    caret_x: f32,
    caret_y: f32,
    caret_width: f32,
    caret_height: f32,
) -> Result<(), FfiError> {
    with_platform(|platform| {
        let active = session != 0;
        match platform.app.windows.try_get_mut(window) {
            Ok(entry) => {
                let changed = platform.app.text.set_session(window, session);
                if changed {
                    // winit 0.30's only reset: off, then on again for the new session.
                    entry.window.set_ime_allowed(false);
                    entry.ime_caret = None;
                    if active {
                        entry.window.set_ime_allowed(true);
                    }
                }
                let caret = [caret_x, caret_y, caret_width, caret_height];
                if active && entry.ime_caret != Some(caret) {
                    entry.window.set_ime_cursor_area(
                        PhysicalPosition::new(caret[0], caret[1]),
                        PhysicalExtent::new(caret[2], caret[3]),
                    );
                    entry.ime_caret = Some(caret);
                }
                Ok(())
            }
            Err(why) => {
                let raw = window.raw();
                Err(FfiError::new(
                    FfiCode::InvalidArgument,
                    format!("window set_text_input: invalid handle {raw:#x}: {why}"),
                ))
            }
        }
    })
}

fn with_clipboard<R>(
    app: &mut App,
    body: impl FnOnce(&mut arboard::Clipboard) -> Result<R, arboard::Error>,
) -> Result<R, arboard::Error> {
    if app.clipboard.is_none() {
        app.clipboard = Some(arboard::Clipboard::new()?);
    }
    body(app.clipboard.as_mut().expect("opened above"))
}

/// Puts text on the OS clipboard. A clipboard the OS won't give is reported and the copy is lost; nothing a caller could do differs.
#[buckminster_export]
fn platform_clipboard_write(text: &str) -> Result<(), FfiError> {
    with_platform(|state| {
        if let Err(error) = with_clipboard(&mut state.app, |clipboard| clipboard.set_text(text)) {
            log::warn!("copying to the clipboard failed: {error}");
        }
        Ok(())
    })
}

/// Asks for the OS clipboard's text, which the next pump reads and queues to the window as a paste (EventTextInsert, Pasted). An empty clipboard, or one holding no text, pastes nothing.
#[buckminster_export]
fn platform_clipboard_request_paste(window: Rid<handle::Window>) -> Result<(), FfiError> {
    with_platform(|state| {
        state.app.pastes.push(window);
        Ok(())
    })
}

// Reports what AccessKit asked since the last pump. One for a window gone since is dropped: it was in flight when the window went.
fn serve_access_requests(app: &mut App) {
    for (id, request) in app.access_requests.take() {
        let Some(&window) = app.by_winit_id.get(&id) else {
            continue;
        };
        if let Some((node, action, number, text)) = semantics::semantic_action(&request) {
            app.events.push_tail(
                &EventSemanticAction {
                    window,
                    node,
                    action,
                    number,
                },
                text.as_bytes(),
            );
        }
    }
}

/// Applies a change to a native window's semantics tree, for assistive tech: kept whole for an adapter that asks for it, and passed to one already reading.
#[buckminster_export]
fn window_set_semantics(
    window: Rid<handle::Window>,
    update: SemanticUpdate<'_>,
) -> Result<(), FfiError> {
    with_platform(|platform| match platform.app.windows.try_get_mut(window) {
        Ok(entry) => {
            let translated = semantics::tree_update(&update);
            entry.access_tree.apply(&translated);
            // The tree's lock is released by now: AccessKit may ask for the tree from inside this call.
            entry.access.update_if_active(|| translated);
            Ok(())
        }
        Err(why) => {
            let raw = window.raw();
            Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!("window set_semantics: invalid handle {raw:#x}: {why}"),
            ))
        }
    })
}

// The pastes asked for since the last pump, ahead of what the pump brings.
fn serve_pastes(app: &mut App) {
    for window in std::mem::take(&mut app.pastes) {
        match with_clipboard(app, |clipboard| clipboard.get_text()) {
            Ok(text) => app.text.paste(&mut app.events, window, &text),
            // Expected: nothing to paste.
            Err(arboard::Error::ContentNotAvailable) => {}
            Err(error) => log::warn!("pasting from the clipboard failed: {error}"),
        }
    }
}

/// Creates a WebGPU render surface for the window on the given demesne; on success the render surface owns presentation and holds the window until it is destroyed. Platform pointers go Rust-to-Rust into the RLL and never cross the FFI. Returns the null handle, with the reason logged, when the window already has a surface, its handles are unavailable or of an unsupported flavor, or the demesne has no ready render device.
#[buckminster_export(ret_names(surface))]
fn window_render_surface_create(
    window: Rid<handle::Window>,
    demesne: Rid<buckminster_core::handle::Demesne>,
) -> Result<Rid<buckminster_rll::handle::Surface>, FfiError> {
    use buckminster_rll::surface::SurfaceSource;
    // Phase 1, under the platform borrow: hand the RLL a clone of the window's Arc, whose handles it reads here. The borrow is released before the RLL takes the demesne lock so no cross-module lock edge exists; the platform is thread-bound, so nothing races the entry meanwhile.
    let resolved = with_platform(|state| {
        let entry = match state.app.windows.try_get_mut(window) {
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
        #[cfg(target_os = "macos")]
        {
            let layer = match &entry.metal_layer {
                Some(layer) => layer.clone(),
                None => {
                    use winit::raw_window_handle::{HasWindowHandle, RawWindowHandle};
                    let handle = entry.window.window_handle().map(|handle| handle.as_raw());
                    let Ok(RawWindowHandle::AppKit(appkit)) = handle else {
                        log::error!(
                            "window render surface create: window {:#x} has no AppKit view ({handle:?}); returning the null handle",
                            window.raw()
                        );
                        return Ok(None);
                    };
                    // SAFETY: the view is the window's, alive while the entry holds the window, and this is the main thread (with_platform refuses any other on macOS), which AppKit requires.
                    let layer = unsafe { raw_window_metal::Layer::from_ns_view(appkit.ns_view) };
                    entry.metal_layer.insert(layer).clone()
                }
            };
            Ok(Some(SurfaceSource::metal_layer(
                layer,
                entry.window.clone(),
            )))
        }
        #[cfg(not(target_os = "macos"))]
        Ok(SurfaceSource::window(entry.window.clone()))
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

    // libtest runs tests off the main thread, so any platform call is one from the wrong thread.
    #[cfg(target_os = "macos")]
    #[buckminster_test_support::test]
    fn off_the_main_thread_on_macos_platform_calls_are_refused() {
        let error = with_platform(|_| Ok(())).expect_err("a test thread isn't the main thread");
        // A refusal, where winit's own check would have panicked (FfiCode::Panic).
        assert!(
            matches!(error.code, FfiCode::InvalidArgument),
            "{}",
            error.message
        );
    }

    #[buckminster_test_support::test]
    fn key_characters_are_one_printable_character_or_none() {
        assert_eq!(key_character(&Key::Character("z".into())), 'z' as u32);
        assert_eq!(key_character(&Key::Character("я".into())), 'я' as u32);
        assert_eq!(key_character(&Key::Named(NamedKey::Enter)), 0);
        assert_eq!(
            key_character(&Key::Character("\u{7f}".into())),
            0,
            "a control character types nothing"
        );
        assert_eq!(
            key_character(&Key::Character("ab".into())),
            0,
            "a key typing several characters has no one character"
        );
    }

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

    #[buckminster_test_support::test]
    fn modifier_keys_set_their_bit_by_logical_key() {
        for (logical, modifier) in [
            (NamedKey::Shift, Some(KeyModifiers::Shift)),
            (NamedKey::Control, Some(KeyModifiers::Control)),
            (NamedKey::Alt, Some(KeyModifiers::Alt)),
            (NamedKey::Super, Some(KeyModifiers::Meta)),
            (NamedKey::AltGraph, None),
            (NamedKey::CapsLock, None),
        ] {
            assert_eq!(modifier_bit(&Key::Named(logical)), modifier, "{logical:?}");
        }
        assert_eq!(modifier_bit(&Key::Character("a".into())), None);
    }

    #[buckminster_test_support::test]
    fn mouse_buttons_map_by_name_and_extras_are_unidentified() {
        use winit::event::MouseButton as Winit;
        for (winit, button) in [
            (Winit::Left, MouseButton::Left),
            (Winit::Right, MouseButton::Right),
            (Winit::Middle, MouseButton::Middle),
            (Winit::Back, MouseButton::Back),
            (Winit::Forward, MouseButton::Forward),
            (Winit::Other(10), MouseButton::Unidentified),
        ] {
            assert_eq!(mouse_button_from_winit(winit), button, "{winit:?}");
        }
    }

    #[buckminster_test_support::test]
    fn wheel_notches_follow_the_x_button_that_made_them() {
        // What winit's X11 backend reports for wheel buttons 4 to 7, beside the notches EventMouseWheel defines for each: 4 rolls away (up), 5 toward, 6 tilts left, 7 right.
        for (button, delta, notches) in [
            (4, MouseScrollDelta::LineDelta(0.0, 1.0), (0.0, 1.0)),
            (5, MouseScrollDelta::LineDelta(0.0, -1.0), (0.0, -1.0)),
            (6, MouseScrollDelta::LineDelta(1.0, 0.0), (-1.0, 0.0)),
            (7, MouseScrollDelta::LineDelta(-1.0, 0.0), (1.0, 0.0)),
        ] {
            assert_eq!(wheel_notches(delta, 1.0), notches, "X button {button}");
        }
        // Physical pixels at a scale factor of 2: twice the logical pixels a notch counts.
        let pixels = MouseScrollDelta::PixelDelta(winit::dpi::PhysicalPosition::new(
            2.0 * f64::from(PIXELS_PER_NOTCH),
            -4.0 * f64::from(PIXELS_PER_NOTCH),
        ));
        assert_eq!(wheel_notches(pixels, 2.0), (-1.0, -2.0));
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

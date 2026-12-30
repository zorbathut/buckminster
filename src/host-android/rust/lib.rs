//! buckminster-host-android: the Android host's Rust half and the native link root C# loads there. The app's native side is app.rs; everything else builds on every platform, since the FFI dump links this crate on the machine that builds.
//!
//! The activities are C#'s (src/host-android-app), which hands what Android tells them over here on Android's UI thread; the engine runs on a thread of its own (`android_app_run`).

// Hard references: an unreferenced dependency is not linked into the dylib at all, silently dropping every buckminster_* export it defines (see host-desktop's lib.rs). An optional package's line is gated on its feature (Cargo.toml).
use buckminster_core as _;
#[cfg(feature = "format-png-read")]
use buckminster_format_png_read as _;
#[cfg(feature = "gamepad")]
use buckminster_gamepad as _;
use buckminster_general as _;
use buckminster_input as _;
use buckminster_rll as _;
#[cfg(feature = "text")]
use buckminster_text as _;

// The Android side alone uses these; their tests run on every platform.
#[cfg_attr(not(target_os = "android"), allow(dead_code))]
mod activities;
#[cfg(target_os = "android")]
mod app;
#[cfg(not(target_os = "android"))]
#[path = "app_absent.rs"]
mod app;
#[cfg_attr(not(target_os = "android"), allow(dead_code))]
mod inputs;
#[cfg_attr(not(target_os = "android"), allow(dead_code))]
mod logline;
#[cfg(target_os = "android")]
mod native;
#[cfg_attr(not(target_os = "android"), allow(dead_code))]
mod report;
#[cfg(target_os = "android")]
mod streams;

use buckminster_core::ffi::{FfiError, buckminster_export};
use buckminster_core::rid::Rid;
use buckminster_input::TouchPhase;
use buckminster_windowing::handle::Window;
use buckminster_windowing::metrics::Insets;
use buckminster_windowing::phone::{KeyReport, Layout, Touch};

/// Sends the process's standard output and standard error to Android's log, in numbered messages of two tags, from here on. Once a process, before anything writes to them.
#[buckminster_export]
fn android_streams_begin() -> Result<(), FfiError> {
    app::streams_begin()
}

/// Waits until all that was written to the process's output streams is in Android's log, and closes them: for the end of the process.
#[buckminster_export]
fn android_streams_end() -> Result<(), FfiError> {
    app::streams_end()
}

/// Runs the app on the calling thread, once a process, with what a frame does already registered there (HostFrames.Register), and returns when the run is over: the frames stopped, or the last activity closed before the first. Frames follow the display's refresh while an activity is on the screen; the first, which starts the engine, waits for its window too, unless the app is `headless` and has none to wait for.
#[buckminster_export]
fn android_app_run(headless: bool) -> Result<(), FfiError> {
    app::run(headless)
}

/// The process will have no run, as when the app was launched with arguments that mean nothing: from here on nothing waits for one. In place of `android_app_run`.
#[buckminster_export]
fn android_app_refuse() -> Result<(), FfiError> {
    app::run_refused();
    Ok(())
}

/// Whether the player closed the app's last activity, which ends the run: the frame that sees it queues exit.
#[buckminster_export(ret_names(ending))]
fn android_app_ending() -> Result<bool, FfiError> {
    app::ending()
}

/// Queues what leaving the screen would, for a game that quits: whatever is held let go, then the suspension. Nothing when the app is already suspended.
#[buckminster_export]
fn android_app_suspend() -> Result<(), FfiError> {
    app::suspend()
}

/// Polls the app's events into `buf` as whole event-wire records (format on buckminster_core::event), returning the bytes written and how many records remain queued. They are queued between frames.
#[buckminster_export(ret_names(written, remaining))]
fn android_events_poll(buf: &mut [u8]) -> Result<(u32, u32), FfiError> {
    app::events_poll(buf)
}

/// Opens the app's one window, which has the size Android gives the app, and returns it with its size in physical pixels, its display scale and its safe area's insets. Refused while one is open.
#[allow(clippy::type_complexity)]
#[buckminster_export(ret_names(window, width, height, scale, left, top, right, bottom))]
fn android_window_create() -> Result<(Rid<Window>, u32, u32, f32, u32, u32, u32, u32), FfiError> {
    let (window, layout) = app::window_create()?;
    let safe = layout.safe_area;
    Ok((
        window,
        layout.width,
        layout.height,
        layout.scale,
        safe.left,
        safe.top,
        safe.right,
        safe.bottom,
    ))
}

/// Closes the app's window; the app goes on showing what was last drawn in it.
#[buckminster_export]
fn android_window_destroy(window: Rid<Window>) -> Result<(), FfiError> {
    app::window_destroy(window)
}

/// Refuses a window that isn't the app's open one.
#[buckminster_export]
fn android_window_check(window: Rid<Window>) -> Result<(), FfiError> {
    app::window_check(window, "android window check")
}

/// Creates a WebGPU render surface presenting to the window on the given demesne. Returns the null handle, with the reason logged, when the demesne has no ready render device.
#[buckminster_export(ret_names(surface))]
fn android_window_render_surface_create(
    window: Rid<Window>,
    demesne: Rid<buckminster_core::handle::Demesne>,
) -> Result<Rid<buckminster_rll::handle::Surface>, FfiError> {
    app::window_render_surface_create(window, demesne)
}

// What Android's UI thread tells of an activity, by a number the host gives each, a new one for each it makes. What an older activity than the newest says is dropped (activities.rs).

/// Android made the activity, in which the run goes on.
#[buckminster_export]
fn android_activity_attached(activity: u64) -> Result<(), FfiError> {
    app::report(activity, app::Report::Attached);
    Ok(())
}

/// The activity is gone, `for_good` when it was closed rather than taken back by Android, which may make another of it. For good ends the run, if no newer one took it over.
#[buckminster_export]
fn android_activity_detached(activity: u64, for_good: bool) -> Result<(), FfiError> {
    app::report(activity, app::Report::Detached { for_good });
    Ok(())
}

/// The app was launched again and Android, rather than make another activity, told this one.
#[buckminster_export]
fn android_activity_launched(activity: u64) -> Result<(), FfiError> {
    app::launched(activity);
    Ok(())
}

/// Whether the activity was made, or the app launched again into it, too late for the run, which was over before it could go on: it needs another process, with a run of its own.
#[buckminster_export(ret_names(missed))]
fn android_activity_run_missed(activity: u64) -> Result<bool, FfiError> {
    Ok(app::run_missed(activity))
}

/// The activity came onto the screen.
#[buckminster_export]
fn android_activity_shown(activity: u64) -> Result<(), FfiError> {
    app::report(activity, app::Report::Shown);
    Ok(())
}

/// The activity left the screen. Returns once the game heard of it, or after a few seconds, with an error logged; at once until the engine is ready (`android_app_ready`).
#[buckminster_export]
fn android_activity_hidden(activity: u64) -> Result<(), FfiError> {
    app::hidden(activity);
    Ok(())
}

/// The engine is ready, the game's load included: before, it can't be told that the activity left the screen while it loads, and has nothing to save.
#[buckminster_export]
fn android_app_ready() -> Result<(), FfiError> {
    app::ready();
    Ok(())
}

/// The activity became the one in use, or something else did: another app, or the system over it.
#[buckminster_export]
fn android_activity_focused(activity: u64, focused: bool) -> Result<(), FfiError> {
    app::report(activity, app::Report::Focused(focused));
    Ok(())
}

/// The activity's size in physical pixels, its display scale and its safe area's insets, before its window is given and whenever one changes.
#[allow(clippy::too_many_arguments)]
#[buckminster_export]
fn android_activity_laid_out(
    activity: u64,
    width: u32,
    height: u32,
    scale: f32,
    left: u32,
    top: u32,
    right: u32,
    bottom: u32,
) -> Result<(), FfiError> {
    let safe_area = Insets {
        left,
        top,
        right,
        bottom,
    };
    app::report(
        activity,
        app::Report::LaidOut(Layout {
            width,
            height,
            scale,
            safe_area,
        }),
    );
    Ok(())
}

/// The activity has a window to draw in: `surface` is the JNI handle of its android.view.Surface, and `env` the calling thread's JNI environment, both of which C# has as numbers. The one place a platform's pointers cross the FFI: the activity that owns the surface is C#'s.
#[buckminster_export]
fn android_activity_window_given(activity: u64, env: u64, surface: u64) -> Result<(), FfiError> {
    app::window_given(activity, env, surface)
}

/// Android takes the activity's window back as soon as this returns, which it does once nothing draws there.
#[buckminster_export]
fn android_activity_window_taken(activity: u64) -> Result<(), FfiError> {
    app::window_taken(activity);
    Ok(())
}

/// A finger landed, moved or lifted at a position in physical pixels, or, `cancelled`, was taken over by Android. `finger` tells it from the others down at once.
#[buckminster_export]
fn android_activity_touched(
    activity: u64,
    phase: TouchPhase,
    cancelled: bool,
    finger: i32,
    x: f32,
    y: f32,
) -> Result<(), FfiError> {
    let touch = Touch { id: finger, x, y };
    app::report(
        activity,
        app::Report::Touched {
            phase,
            cancelled,
            touch,
        },
    );
    Ok(())
}

/// A keyboard's key went down, repeated or came up: its Linux scan code, 0 where a tool sent it, Android's key code, the character it types with no modifiers as Android gives it, and Android's meta state. Back isn't one (`android_activity_back_requested`), nor are a gamepad's buttons.
#[allow(clippy::too_many_arguments)]
#[buckminster_export]
fn android_activity_key(
    activity: u64,
    scan: i32,
    code: i32,
    character: i32,
    pressed: bool,
    repeat: bool,
    meta_state: i32,
) -> Result<(), FfiError> {
    let key = inputs::Key { scan, code };
    app::report(
        activity,
        app::Report::Key(KeyReport {
            key,
            keycode: inputs::keycode_from_key(key),
            character: inputs::character_from_android(character),
            modifier: inputs::modifier_from_key(key),
            pressed,
            repeat,
            modifiers: inputs::modifiers_from_meta_state(meta_state),
        }),
    );
    Ok(())
}

/// Where the mouse is, in physical pixels, whether that is `over` the activity or it just left, and which of its buttons are down (Android's button state).
#[buckminster_export]
fn android_activity_moused(
    activity: u64,
    over: bool,
    x: f32,
    y: f32,
    buttons: i32,
    meta_state: i32,
) -> Result<(), FfiError> {
    app::report(
        activity,
        app::Report::Moused {
            over,
            x,
            y,
            buttons,
            modifiers: inputs::modifiers_from_meta_state(meta_state),
        },
    );
    Ok(())
}

/// The mouse's wheel turned, by notches signed as `EventMouseWheel`'s are, which is how Android signs them.
#[buckminster_export]
fn android_activity_wheeled(
    activity: u64,
    delta_x: f32,
    delta_y: f32,
    meta_state: i32,
) -> Result<(), FfiError> {
    app::report(
        activity,
        app::Report::Wheeled {
            delta_x,
            delta_y,
            modifiers: inputs::modifiers_from_meta_state(meta_state),
        },
    );
    Ok(())
}

/// The user asked to go back, by Android's button or gesture.
#[buckminster_export]
fn android_activity_back_requested(activity: u64) -> Result<(), FfiError> {
    app::report(activity, app::Report::BackRequested);
    Ok(())
}

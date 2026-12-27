//! buckminster-host-ios: the iOS host's Rust half and the native link root C# loads there. The app's UIKit side is app.rs; everything else builds on every platform, since the FFI dump links this crate on the machine that builds.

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

#[cfg(target_os = "ios")]
mod app;
#[cfg(not(target_os = "ios"))]
#[path = "app_absent.rs"]
mod app;
// app.rs alone uses it; its tests run on every platform.
#[cfg_attr(not(target_os = "ios"), allow(dead_code))]
mod screen;

use std::io::Write;

use buckminster_core::ffi::{FfiCode, FfiError, buckminster_export};
use buckminster_core::rid::Rid;
use buckminster_windowing::handle::Window;

/// Enters UIKit, which never returns: the process ends inside, once the frames stop. Call it on the main thread, once, with what a frame does already registered there (HostFrames.Register): the first runs when the app is first shown.
#[buckminster_export]
fn ios_app_run() -> Result<(), FfiError> {
    app::run()
}

/// Opens the app's one window, which has the size the system gives the app, and returns it with its size in physical pixels, its display scale and its safe area's insets. Refused while one is open.
#[allow(clippy::type_complexity)]
#[buckminster_export(ret_names(window, width, height, scale, left, top, right, bottom))]
fn ios_window_create() -> Result<(Rid<Window>, u32, u32, f32, u32, u32, u32, u32), FfiError> {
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
fn ios_window_destroy(window: Rid<Window>) -> Result<(), FfiError> {
    app::window_destroy(window)
}

/// Names the window where iOS shows a name for an app's screen.
#[buckminster_export]
fn ios_window_set_title(window: Rid<Window>, title: &str) -> Result<(), FfiError> {
    app::window_set_title(window, title)
}

/// Creates a WebGPU render surface presenting to the window on the given demesne. Returns the null handle, with the reason logged, when the demesne has no ready render device.
#[buckminster_export(ret_names(surface))]
fn ios_window_render_surface_create(
    window: Rid<Window>,
    demesne: Rid<buckminster_core::handle::Demesne>,
) -> Result<Rid<buckminster_rll::handle::Surface>, FfiError> {
    app::window_render_surface_create(window, demesne)
}

/// Queues what leaving the screen would, for a game that quits: whatever is held let go, then the suspension. Nothing when the app is already suspended.
#[buckminster_export]
fn ios_app_suspend() -> Result<(), FfiError> {
    app::suspend()
}

/// Polls the app's events into `buf` as whole event-wire records (format on buckminster_core::event), returning the bytes written and how many records remain queued. UIKit queues them as they happen, between frames.
#[buckminster_export(ret_names(written, remaining))]
fn ios_events_poll(buf: &mut [u8]) -> Result<(u32, u32), FfiError> {
    app::events_poll(buf)
}

/// Writes text to the process's standard output, or its standard error. .NET's own console on iOS writes to the system log instead, where whoever launched the app can't read it.
#[buckminster_export]
fn ios_console_write(error: bool, text: &[u8]) -> Result<(), FfiError> {
    let written = if error {
        std::io::stderr().write_all(text)
    } else {
        let mut stdout = std::io::stdout().lock();
        stdout.write_all(text).and_then(|()| stdout.flush())
    };
    // Whoever launched the app may have closed its end, as a pipe's reader does, which leaves nowhere to say so and is no reason to fail the game.
    match written {
        Err(failure) if failure.kind() != std::io::ErrorKind::BrokenPipe => Err(FfiError::new(
            FfiCode::External,
            format!("ios console write: {failure}"),
        )),
        _ => Ok(()),
    }
}

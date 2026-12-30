//! app.rs on every other platform, where the crate builds for the FFI dump and its own tests: there is no Android to run the app, so everything is refused, and what an activity would report is dropped.

use buckminster_core::ffi::{FfiCode, FfiError};
use buckminster_core::handle::Demesne;
use buckminster_core::rid::Rid;
use buckminster_rll::handle::Surface;
use buckminster_windowing::handle::Window;
use buckminster_windowing::phone::Layout;

pub(crate) use crate::report::Report;

fn refused<T>() -> Result<T, FfiError> {
    Err(FfiError::new(
        FfiCode::External,
        "the Android host runs only on Android",
    ))
}

pub(crate) fn streams_begin() -> Result<(), FfiError> {
    refused()
}

pub(crate) fn streams_end() -> Result<(), FfiError> {
    refused()
}

pub(crate) fn run(_headless: bool) -> Result<(), FfiError> {
    refused()
}

pub(crate) fn ending() -> Result<bool, FfiError> {
    refused()
}

pub(crate) fn suspend() -> Result<(), FfiError> {
    refused()
}

pub(crate) fn events_poll(_buf: &mut [u8]) -> Result<(u32, u32), FfiError> {
    refused()
}

pub(crate) fn window_create() -> Result<(Rid<Window>, Layout), FfiError> {
    refused()
}

pub(crate) fn window_destroy(_window: Rid<Window>) -> Result<(), FfiError> {
    refused()
}

pub(crate) fn window_check(_window: Rid<Window>, _call: &str) -> Result<(), FfiError> {
    refused()
}

pub(crate) fn window_render_surface_create(
    _window: Rid<Window>,
    _demesne: Rid<Demesne>,
) -> Result<Rid<Surface>, FfiError> {
    refused()
}

pub(crate) fn report(_activity: u64, _report: Report) {}

pub(crate) fn hidden(_activity: u64) {}

pub(crate) fn launched(_activity: u64) {}

pub(crate) fn ready() {}

pub(crate) fn window_given(_activity: u64, _env: u64, _surface: u64) -> Result<(), FfiError> {
    refused()
}

pub(crate) fn window_taken(_activity: u64) {}

pub(crate) fn run_refused() {}

pub(crate) fn run_missed(_activity: u64) -> bool {
    false
}

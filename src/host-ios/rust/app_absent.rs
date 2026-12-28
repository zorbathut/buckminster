//! app.rs on every other platform, where the crate builds for the FFI dump and its own tests: UIKit exists only on iOS, so everything is refused.

use buckminster_core::ffi::{FfiCode, FfiError};
use buckminster_core::handle::Demesne;
use buckminster_core::rid::Rid;
use buckminster_rll::handle::Surface;
use buckminster_windowing::handle::Window;
use buckminster_windowing::phone::Layout;

fn refused<T>() -> Result<T, FfiError> {
    Err(FfiError::new(
        FfiCode::External,
        "the iOS host runs only on iOS, where UIKit is",
    ))
}

pub(crate) fn run() -> Result<(), FfiError> {
    refused()
}

pub(crate) fn window_create() -> Result<(Rid<Window>, Layout), FfiError> {
    refused()
}

pub(crate) fn window_destroy(_window: Rid<Window>) -> Result<(), FfiError> {
    refused()
}

pub(crate) fn window_set_title(_window: Rid<Window>, _title: &str) -> Result<(), FfiError> {
    refused()
}

pub(crate) fn window_render_surface_create(
    _window: Rid<Window>,
    _demesne: Rid<Demesne>,
) -> Result<Rid<Surface>, FfiError> {
    refused()
}

pub(crate) fn suspend() -> Result<(), FfiError> {
    refused()
}

pub(crate) fn events_poll(_buf: &mut [u8]) -> Result<(u32, u32), FfiError> {
    refused()
}

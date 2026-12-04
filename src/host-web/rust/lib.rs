//! buckminster-host-web: the web host's Rust half, linked into the wasm executor (buckminster-wasm-root). A web window is a page canvas: the C# platform module (ModulePlatformWeb) puts the canvas in the page and registers it here under a window handle, and the render surface is made from its CSS selector. It compiles natively too, so the FFI dump sees its exports; only surface creation needs the web provider.

use std::sync::Mutex;

use buckminster_core::ffi::{FfiCode, FfiError, buckminster_export};
use buckminster_core::rid::{Rid, RidAllocator};
use buckminster_windowing::handle;

struct WebWindow {
    selector: String,
}

// Process-wide like the desktop platform: one page, one set of canvases, whatever the demesnes.
static WINDOWS: Mutex<Option<RidAllocator<handle::Window, WebWindow>>> = Mutex::new(None);

fn with_windows<R>(body: impl FnOnce(&mut RidAllocator<handle::Window, WebWindow>) -> R) -> R {
    let mut guard = WINDOWS
        .lock()
        .expect("web window registry poisoned: a panic escaped a registry body");
    body(guard.get_or_insert_with(|| RidAllocator::new("host-web::windows")))
}

/// Registers the page element `element_id` (a canvas the caller already put in the page) as a window and returns its handle.
#[buckminster_export(ret_names(window))]
fn web_window_create(element_id: &str) -> Result<Rid<handle::Window>, FfiError> {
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
fn web_window_destroy(window: Rid<handle::Window>) -> Result<(), FfiError> {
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
    window: Rid<handle::Window>,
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
}

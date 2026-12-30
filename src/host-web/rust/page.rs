//! The worker side of handing canvases over, through this crate's emscripten JS library (src/host-web/js/library_buckminster_host_web.js). On a threaded build managed code and the render device live on a worker, so each window's canvas is transferred from the page to the platform's thread as an OffscreenCanvas, arriving a turn after the window is made; on a single-threaded one the platform's thread is the page's own, and canvases stay in the page. Native builds compile these as no-ops for the FFI dump.

#[cfg(target_os = "emscripten")]
mod js {
    unsafe extern "C" {
        pub(super) fn pthread_self() -> usize;
        pub(super) fn emscripten_is_main_browser_thread() -> bool;
        pub(super) fn buckminster_host_web_canvas_want(id: *const u8, id_len: usize);
        pub(super) fn buckminster_host_web_canvas_forget(id: *const u8, id_len: usize);
        pub(super) fn buckminster_storage_kept() -> i32;
    }
}

/// The thread the page hands this thread's canvases to, as emscripten names it (its pthread): this one when it is a worker, or 0 when it is the page's own thread, which keeps its canvases in the page.
pub(crate) fn canvas_thread() -> u64 {
    #[cfg(target_os = "emscripten")]
    {
        if unsafe { js::emscripten_is_main_browser_thread() } {
            0
        } else {
            unsafe { js::pthread_self() as u64 }
        }
    }
    #[cfg(not(target_os = "emscripten"))]
    {
        0
    }
}

/// Expects the canvas `id` (an element id, no '#'): when it arrives, this thread registers it under its selector, where emdawnwebgpu's lookup finds it.
pub(crate) fn canvas_want(id: &str) {
    #[cfg(target_os = "emscripten")]
    unsafe {
        js::buckminster_host_web_canvas_want(id.as_ptr(), id.len())
    };
    #[cfg(not(target_os = "emscripten"))]
    let _ = id;
}

/// No longer expects the canvas `id`, and drops it if it arrived: one arriving later is dropped on arrival.
pub(crate) fn canvas_forget(id: &str) {
    #[cfg(target_os = "emscripten")]
    unsafe {
        js::buckminster_host_web_canvas_forget(id.as_ptr(), id.len())
    };
    #[cfg(not(target_os = "emscripten"))]
    let _ = id;
}

/// Whether the browser has stored everything the page gave it (src/host-web/js/library_buckminster_storage.js), which the page's thread answers whichever asks.
pub(crate) fn storage_kept() -> bool {
    #[cfg(target_os = "emscripten")]
    {
        unsafe { js::buckminster_storage_kept() != 0 }
    }
    #[cfg(not(target_os = "emscripten"))]
    {
        false
    }
}

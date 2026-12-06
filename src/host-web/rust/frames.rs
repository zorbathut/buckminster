//! The web host's frame loop: the browser's animation frames on the thread that starts them, each calling the host's C# frame (HostWeb). It runs in Rust so that on a threaded build the frames fire in the worker that owns the canvases and the render device, which then presents what a frame drew when the frame returns; a page-side loop would have to call C# synchronously across threads, which the threaded runtime refuses.

#[cfg(target_os = "emscripten")]
use std::cell::RefCell;

use buckminster_core::ffi::{FfiCode, FfiError, buckminster_export, buckminster_trait};

/// One frame of the web host, implemented by the host's C#. A callback from a browser frame has no FFI call around it to rethrow in, so an implementation catches its own exceptions, reports them, and stops the frames instead: an exception reaching the generated thunk is logged here as an engine bug, and its stashed copy is never collected.
#[buckminster_trait(internal)]
pub trait WebFrames {
    /// Runs one frame; false stops the frames.
    fn frame(&mut self) -> Result<bool, FfiError>;
}

// The running loop's callback, per thread since a frame loop runs on the thread that started it; one per page in practice. Released (unregistering its C# half) when the frames stop. RUNNING outlives the slot's emptiness during a frame, when the callback is out of it, so a start from inside a frame is still refused.
#[cfg(target_os = "emscripten")]
thread_local! {
    static FRAMES: RefCell<Option<WebFramesProxy>> = const { RefCell::new(None) };
    static RUNNING: std::cell::Cell<bool> = const { std::cell::Cell::new(false) };
}

#[cfg(target_os = "emscripten")]
unsafe extern "C" {
    // EM_BOOL is C's bool.
    fn emscripten_request_animation_frame_loop(
        callback: extern "C" fn(f64, *mut std::ffi::c_void) -> bool,
        user_data: *mut std::ffi::c_void,
    );
}

/// Starts calling `frames` once per browser animation frame on this thread, until it returns false. One loop per thread: a second start while one runs is refused.
#[buckminster_export]
fn web_frames_start(frames: &WebFramesVtable) -> Result<(), FfiError> {
    start(frames)
}

#[cfg(target_os = "emscripten")]
fn start(frames: &WebFramesVtable) -> Result<(), FfiError> {
    // Taken first so a refusal releases its C# registration as the proxy drops; the running loop keeps its own.
    let proxy = WebFramesProxy::from_vtable(*frames);
    if RUNNING.get() {
        return Err(FfiError::new(
            FfiCode::InvalidArgument,
            "web frames start: this thread's frames are already running",
        ));
    }
    RUNNING.set(true);
    FRAMES.with(|slot| *slot.borrow_mut() = Some(proxy));
    unsafe { emscripten_request_animation_frame_loop(frame, std::ptr::null_mut()) };
    Ok(())
}

// Native builds exist for the FFI dump; nothing native has browser frames to start.
#[cfg(not(target_os = "emscripten"))]
fn start(frames: &WebFramesVtable) -> Result<(), FfiError> {
    drop(WebFramesProxy::from_vtable(*frames));
    Err(FfiError::new(
        FfiCode::External,
        "web frames start: browser frames exist only on web",
    ))
}

// One animation frame, guarded like an export (ffi::guard): a panic is contained, reported by the panic hook on the console, and stops the frames, and the log records the frame left buffered are delivered before it returns, since no FFI call encloses it to drain them. Guard's return code has no caller to read it, so the body reports its own failures through the log, and a failure of guard's own (a panic, or the delivery of those records) goes to the console.
#[cfg(target_os = "emscripten")]
extern "C" fn frame(_time: f64, _user_data: *mut std::ffi::c_void) -> bool {
    let mut more = false;
    let code = buckminster_core::ffi::guard(|| {
        // Taken out of the slot for the call (callback rule 4: no borrow held across it), and put back while the frames go on.
        let Some(mut frames) = FRAMES.with(|slot| slot.borrow_mut().take()) else {
            // Logged rather than returned: guard's error code has no caller here to read it.
            log::error!(
                "web frames: a frame fired with no callback registered, an engine bug; stopping the frames"
            );
            return Ok(());
        };
        match frames.frame() {
            Ok(true) => {
                more = true;
                FRAMES.with(|slot| *slot.borrow_mut() = Some(frames));
            }
            Ok(false) => {}
            Err(error) => log::error!(
                "web frames: the host's frame threw, an engine bug, since it catches its own exceptions; stopping the frames: {}",
                error.message
            ),
        }
        Ok(())
    });
    if code != FfiCode::Ok as i32 {
        eprintln!(
            "web frames: a frame failed with FFI code {code} (a panic, reported above, or a log sink that threw while delivering the frame's records)"
        );
    }
    if !more {
        RUNNING.set(false);
    }
    more
}

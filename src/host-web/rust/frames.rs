//! The web host's frame loop: the browser's animation frames on the thread that starts them, each running the host's registered frame (buckminster_core::frames). It runs in Rust so that on a threaded build the frames fire in the worker that owns the canvases and the render device, which then presents what a frame drew when the frame returns; a page-side loop would have to call C# synchronously across threads, which the threaded runtime refuses.

#[cfg(not(target_os = "emscripten"))]
use buckminster_core::ffi::FfiCode;
use buckminster_core::ffi::{FfiError, buckminster_export};

#[cfg(target_os = "emscripten")]
unsafe extern "C" {
    // EM_BOOL is C's bool.
    fn emscripten_request_animation_frame_loop(
        callback: extern "C" fn(f64, *mut std::ffi::c_void) -> bool,
        user_data: *mut std::ffi::c_void,
    );
}

/// Starts running this thread's registered frame (HostFrames.Register) once per browser animation frame, until it returns false. Call it once per registration, right after it: a second loop would run the same frames twice as often.
#[buckminster_export]
fn web_frames_start() -> Result<(), FfiError> {
    start()
}

#[cfg(target_os = "emscripten")]
fn start() -> Result<(), FfiError> {
    unsafe { emscripten_request_animation_frame_loop(frame, std::ptr::null_mut()) };
    Ok(())
}

// Native builds exist for the FFI dump; nothing native has browser frames to start.
#[cfg(not(target_os = "emscripten"))]
fn start() -> Result<(), FfiError> {
    Err(FfiError::new(
        FfiCode::External,
        "web frames start: browser frames exist only on web",
    ))
}

#[cfg(target_os = "emscripten")]
extern "C" fn frame(_time: f64, _user_data: *mut std::ffi::c_void) -> bool {
    buckminster_core::frames::run()
}

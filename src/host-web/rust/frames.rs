//! The web host's frame loop: the browser's animation frames on the thread that starts them, each running the host's registered frame (buckminster_core::frames), and one more when the page is hidden, which is how the game hears it is suspended. It runs in Rust so that on a threaded build the frames fire in the worker that owns the canvases and the render device, which then presents what a frame drew when the frame returns; a page-side loop would have to call C# synchronously across threads, which the threaded runtime refuses.

#[cfg(not(target_os = "emscripten"))]
use buckminster_core::ffi::FfiCode;
use buckminster_core::ffi::{FfiError, buckminster_export};

/// Starts running this thread's registered frame (HostFrames.Register) once per browser animation frame, until it returns false. The frame is registered right after this, before the browser can ask for one; refused while a loop runs on this thread, which would run the same frames twice as often.
///
/// A hidden page gets no animation frames, so hiding it runs one frame at once, whose pump finds the page hidden and suspends the game (host.js trackVisibility). The browser's animation frames start again by themselves when the page shows, and the first one resumes it.
#[buckminster_export]
fn web_frames_start() -> Result<(), FfiError> {
    start()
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
use page::start;

#[cfg(target_os = "emscripten")]
mod page {
    use std::cell::Cell;
    use std::ffi::c_void;
    use std::ptr::null_mut;

    use buckminster_core::ffi::{FfiCode, FfiError};

    type VisibilityCallback = extern "C" fn(i32, *const VisibilityChangeEvent, *mut c_void) -> bool;

    // emscripten/html5.h's EmscriptenVisibilityChangeEvent.
    #[repr(C)]
    struct VisibilityChangeEvent {
        hidden: bool,
        _visibility_state: i32,
    }

    // emscripten/html5.h's EM_CALLBACK_THREAD_CONTEXT_CALLING_THREAD: the page hears the event and forwards it to the thread that asked, waking it.
    const CALLING_THREAD: usize = 2;

    unsafe extern "C" {
        // EM_BOOL is C's bool.
        fn emscripten_request_animation_frame_loop(
            callback: extern "C" fn(f64, *mut c_void) -> bool,
            user_data: *mut c_void,
        );
        fn emscripten_set_visibilitychange_callback_on_thread(
            user_data: *mut c_void,
            use_capture: bool,
            callback: Option<VisibilityCallback>,
            target_thread: usize,
        ) -> i32;
    }

    // The loop running on this thread, by number, or 0 for none. A frame run on hiding can be the last, with an animation frame of its loop still to come, perhaps after another loop has started; that one finds the number isn't its own and ends.
    thread_local! {
        static RUNNING: Cell<usize> = const { Cell::new(0) };
        static STARTED: Cell<usize> = const { Cell::new(0) };
    }

    pub(super) fn start() -> Result<(), FfiError> {
        if RUNNING.get() != 0 {
            return Err(FfiError::new(
                FfiCode::InvalidArgument,
                "web frames start: this thread's frames are already running",
            ));
        }
        let result = unsafe {
            emscripten_set_visibilitychange_callback_on_thread(
                null_mut(),
                false,
                Some(visibility_changed),
                CALLING_THREAD,
            )
        };
        // EMSCRIPTEN_RESULT_SUCCESS
        if result != 0 {
            return Err(FfiError::new(
                FfiCode::External,
                format!(
                    "web frames start: emscripten can't report the page's visibility (EMSCRIPTEN_RESULT {result})"
                ),
            ));
        }
        let number = STARTED.get() + 1;
        STARTED.set(number);
        RUNNING.set(number);
        unsafe { emscripten_request_animation_frame_loop(frame, number as *mut c_void) };
        Ok(())
    }

    fn run() {
        if !buckminster_core::frames::run() {
            RUNNING.set(0);
            // No callback unregisters. The result is success for any document, which start had.
            unsafe {
                emscripten_set_visibilitychange_callback_on_thread(
                    null_mut(),
                    false,
                    None,
                    CALLING_THREAD,
                )
            };
        }
    }

    extern "C" fn frame(_time: f64, number: *mut c_void) -> bool {
        if RUNNING.get() != number as usize {
            return false;
        }
        run();
        RUNNING.get() == number as usize
    }

    extern "C" fn visibility_changed(
        _event_type: i32,
        event: *const VisibilityChangeEvent,
        _user_data: *mut c_void,
    ) -> bool {
        // Showing the page needs nothing: its animation frames start again. On a threaded build, a change forwarded before the last frame unregistered this arrives with no loop running, an expected race.
        if unsafe { (*event).hidden } && RUNNING.get() != 0 {
            run();
        }
        false
    }
}

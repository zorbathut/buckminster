//! The frame callback of a host that doesn't own its loop: one whose platform calls it for each frame (a browser's animation frames, a phone's display link or choreographer). The host's C# registers what one frame does (HostFrames), and the host's Rust calls `run` whenever its platform wants a frame.
//!
//! The callback says only what a frame does and whether to go on. When to run one is the host's decision: it can leave frames out for as long as it likes, as while its app is suspended, and start again with nothing to re-register.

use std::cell::RefCell;

use crate::ffi::{FfiCode, FfiError, buckminster_export, buckminster_trait, guard};

/// One frame of a host whose platform calls it, implemented by core's C# (HostFrames). A platform's callback has no FFI call around it to rethrow in, so the implementation catches its own exceptions, reports them, and stops the frames instead: an exception reaching the generated thunk is logged here as an engine bug, and its stashed copy is never collected.
#[buckminster_trait(internal)]
pub trait FrameCallback {
    /// Runs one frame; false stops the frames.
    fn frame(&mut self) -> Result<bool, FfiError>;
}

enum Slot {
    Empty,
    Registered(FrameCallbackProxy),
    // The callback is out of the slot, in a call (callback rule 4: no borrow held across it).
    InFrame,
}

// Per thread, since a host's frames all run on the thread that registered them. The callback is released (unregistering its C# half) when the frames stop.
thread_local! {
    static SLOT: RefCell<Slot> = const { RefCell::new(Slot::Empty) };
}

/// Makes `callback` what `run` calls on this thread, until it returns false. One per thread: registering a second before then is refused.
#[buckminster_export]
fn frame_callback_register(callback: &FrameCallbackVtable) -> Result<(), FfiError> {
    // Taken first so a refusal releases its C# registration as the proxy drops; the registered callback keeps its own.
    let proxy = FrameCallbackProxy::from_vtable(*callback);
    SLOT.with_borrow_mut(|slot| {
        if !matches!(slot, Slot::Empty) {
            return Err(FfiError::new(
                FfiCode::InvalidArgument,
                "frame callback register: this thread already has a frame callback, whose frames haven't stopped",
            ));
        }
        *slot = Slot::Registered(proxy);
        Ok(())
    })
}

/// Runs one frame of this thread's callback, and returns whether the host should go on running them. After false the callback is gone, and a host that wants more frames registers again.
///
/// Guarded like an export (ffi::guard), so a host calls it straight from its platform's callback: a panic is contained, reported by the panic hook, and stops the frames, and the log records the frame left buffered are delivered before it returns, since no FFI call encloses it to drain them. Guard's return code has no caller to read it, so the frame's own failures go through the log, and a failure of guard's own (a panic, or the delivery of those records) goes to stderr.
///
/// Frames never nest: a call from inside a frame, as from a platform that runs its event loop within one, is refused with a logged error, and the frame already running decides whether to go on.
pub fn run() -> bool {
    let mut callback = match SLOT.replace(Slot::InFrame) {
        Slot::Registered(callback) => callback,
        Slot::InFrame => {
            guarded(|| log::error!("frames: a frame was asked for inside another; refusing it"));
            return true;
        }
        Slot::Empty => {
            SLOT.set(Slot::Empty);
            guarded(|| {
                log::error!(
                    "frames: a frame was asked for with no callback registered; stopping the frames"
                );
            });
            return false;
        }
    };
    let mut more = false;
    guarded(|| match callback.frame() {
        Ok(go_on) => more = go_on,
        Err(error) => log::error!(
            "frames: the frame threw, an engine bug, since it catches its own exceptions; stopping the frames: {}",
            error.message
        ),
    });
    if more {
        SLOT.set(Slot::Registered(callback));
    } else {
        SLOT.set(Slot::Empty);
        // Released inside a guard too, which contains a failing release and delivers what it logs.
        guarded(|| drop(callback));
    }
    more
}

// Runs a body under guard for a caller that has nobody to hand guard's code to.
fn guarded(body: impl FnOnce()) {
    let code = guard(|| {
        body();
        Ok(())
    });
    if code != FfiCode::Ok as i32 {
        eprintln!(
            "frames: a frame failed with FFI code {code} (a panic, reported above, or a log sink that threw while delivering the frame's records)"
        );
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::cell::Cell;

    thread_local! {
        static FRAMES: Cell<u32> = const { Cell::new(0) };
        static RELEASED: Cell<u32> = const { Cell::new(0) };
        // What a frame does: the code it returns, and whether to go on.
        static BODY: Cell<fn() -> (i32, bool)> = const { Cell::new(|| (0, true)) };
    }

    extern "C" fn frame(_userdata: u64, out_value: *mut u8) -> i32 {
        FRAMES.set(FRAMES.get() + 1);
        let (code, more) = BODY.get()();
        unsafe { *out_value = u8::from(more) };
        code
    }

    extern "C" fn release(_userdata: u64) -> i32 {
        RELEASED.set(RELEASED.get() + 1);
        0
    }

    // The wasm runner runs every test on one thread.
    fn reset() {
        SLOT.set(Slot::Empty);
        FRAMES.set(0);
        RELEASED.set(0);
    }

    fn register(body: fn() -> (i32, bool)) -> Result<(), FfiError> {
        BODY.set(body);
        frame_callback_register(&FrameCallbackVtable {
            userdata: 1,
            frame,
            release,
        })
    }

    #[buckminster_test_support::test]
    fn frames_run_until_one_returns_false_which_releases_the_callback() {
        reset();
        register(|| (0, FRAMES.get() < 3)).expect("registers");
        assert!(run());
        assert!(run());
        assert_eq!(RELEASED.get(), 0);
        assert!(!run());
        assert_eq!((FRAMES.get(), RELEASED.get()), (3, 1));
        register(|| (0, true)).expect("the stopped frames make room for others");
        assert!(run());
    }

    #[buckminster_test_support::test]
    fn a_failing_frame_stops_the_frames_with_an_error() {
        reset();
        log.expect(log::Level::Error, |record| {
            record.target == "buckminster_core::frames"
        });
        register(|| (1, true)).expect("registers");
        assert!(!run());
        assert_eq!(RELEASED.get(), 1);
    }

    #[buckminster_test_support::test]
    fn a_frame_inside_a_frame_is_refused_and_the_outer_goes_on() {
        reset();
        log.expect(log::Level::Error, |record| {
            record.target == "buckminster_core::frames"
        });
        register(|| {
            if FRAMES.get() == 1 {
                assert!(run(), "the refusal doesn't stop the frames");
            }
            (0, true)
        })
        .expect("registers");
        assert!(run());
        assert_eq!(FRAMES.get(), 1);
        assert!(run());
        assert_eq!((FRAMES.get(), RELEASED.get()), (2, 0));
    }

    #[buckminster_test_support::test]
    fn a_second_callback_is_refused_and_released_even_from_inside_a_frame() {
        reset();
        register(|| {
            let inside = register(BODY.get()).expect_err("a frame is running");
            assert_eq!(inside.code, FfiCode::InvalidArgument);
            (0, true)
        })
        .expect("registers");
        let between = register(BODY.get()).expect_err("the first is registered");
        assert_eq!(between.code, FfiCode::InvalidArgument);
        assert_eq!(RELEASED.get(), 1);
        assert!(run());
        assert_eq!((FRAMES.get(), RELEASED.get()), (1, 2));
    }

    #[buckminster_test_support::test]
    fn a_frame_with_no_callback_reports_and_stops() {
        reset();
        log.expect(log::Level::Error, |record| {
            record.target == "buckminster_core::frames"
        });
        assert!(!run());
    }
}

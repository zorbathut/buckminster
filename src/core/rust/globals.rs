//! The process-global engine lifecycle across the FFI. `buckminster_globals_init`/`buckminster_globals_shutdown` bracket one cycle; init configures the log pipeline and resets the state (also the poison-recovery path). Many cycles per process are supported. The tick counter lives here because there is one sim clock; demesnes do not tick.

use std::panic::{AssertUnwindSafe, catch_unwind};

use crate::ffi::{FfiCode, FfiError, buckminster_export, buckminster_struct, panic_message};
use crate::lock::Mutex;
use crate::lock_class;
use crate::logging::LogLevelFilter;

/// Globals init config. The log fields feed logging::configure (process-scoped, last-wins across cycles).
#[buckminster_struct(audience = "game")]
#[repr(C)]
#[derive(Clone, Copy)]
pub struct EngineConfig {
    /// Threshold for the buffered log channel delivered to the log sink: records at or below it are buffered (Off disables the channel).
    pub log_level_max: LogLevelFilter,
    /// How many log records wait for delivery at most, for each thread that logs and for the records logged outside any engine call; beyond it the oldest drop (loudly reported). Must be at least 1.
    pub log_buffer_capacity: u32,
    /// Threshold for the immediate stderr echo, independent of log_level_max: records clearing it go to stderr at emit time, before buffering, so it survives crashes.
    pub log_stderr_level_max: LogLevelFilter,
    /// Threshold for native stacktrace capture on buffered Rust-side records (Off = never): records at or below it carry a backtrace, symbolized at delivery. Capture costs microseconds; symbolization (tens of ms the first time, ~100us after) is paid at delivery. Wasm has no native capture, but a record delivered under its own FFI call still carries the spliced managed stack.
    pub log_stacktrace_level_max: LogLevelFilter,
}

struct Globals {
    initialized: bool,
    tick_count: u64,
    // Set by a caught panic: every later globals op returns Poisoned, except shutdown (teardown must keep working) and init (the recovery path).
    poisoned: bool,
}

lock_class! { LOCK_GLOBALS }
static GLOBALS: Mutex<Globals> = Mutex::new(
    &LOCK_GLOBALS,
    Globals {
        initialized: false,
        tick_count: 0,
        poisoned: false,
    },
);

// As with demesne.rs's with_demesne, catch_unwind runs inside the lock scope so a panic can never poison the std mutex. Unlike with_demesne, the one global lock is held across the whole body, so the body must not call into C# or re-enter any buckminster_* export.
#[track_caller]
fn with_globals<R>(body: impl FnOnce(&mut Globals) -> Result<R, FfiError>) -> Result<R, FfiError> {
    let mut globals = GLOBALS
        .lock()
        .expect("GLOBALS mutex poisoned: a panic escaped the globals-scoped containment");
    if !globals.initialized {
        return Err(FfiError::new(
            FfiCode::InvalidArgument,
            "the engine globals are not initialized; call buckminster_globals_init first",
        ));
    }
    if globals.poisoned {
        return Err(FfiError::new(
            FfiCode::Poisoned,
            "the engine globals are poisoned by an earlier panic; the state is suspect -- shut down and re-initialize",
        ));
    }
    match catch_unwind(AssertUnwindSafe(|| body(&mut globals))) {
        Ok(result) => result,
        Err(payload) => {
            globals.poisoned = true;
            Err(FfiError::new(FfiCode::Panic, panic_message(&payload)))
        }
    }
}

/// Initializes the engine globals for one cycle: configures the log pipeline (last-wins) and resets the tick count and poison. A re-init without shutdown is simply a reset; the C# facade guards against it.
#[buckminster_export]
fn globals_init(config: &EngineConfig) -> Result<(), FfiError> {
    // Validation lives in logging::configure, which owns the constraints.
    crate::logging::configure(
        config.log_level_max,
        config.log_stderr_level_max,
        config.log_stacktrace_level_max,
        config.log_buffer_capacity,
    )?;
    let mut globals = GLOBALS
        .lock()
        .expect("GLOBALS mutex poisoned: a panic escaped the globals-scoped containment");
    *globals = Globals {
        initialized: true,
        tick_count: 0,
        poisoned: false,
    };
    // Same lock scope as the counter reset, so the two cannot diverge across cycles.
    crate::logging::store_tick(0);
    Ok(())
}

/// Shuts the engine globals down and closes the C#-facing logging exports until the next init. Idempotent, and works on poisoned or never-initialized globals; its exit-drain delivers the final buffered log tail through the still-registered sink.
#[buckminster_export]
fn globals_shutdown() {
    let mut globals = GLOBALS
        .lock()
        .expect("GLOBALS mutex poisoned: a panic escaped the globals-scoped containment");
    globals.initialized = false;
    crate::logging::shutdown();
}

/// Advances the global tick and returns the new tick count.
#[buckminster_export(ret_names(tick_count))]
fn globals_tick(dt: f64) -> Result<u64, FfiError> {
    with_globals(|globals| {
        // Unused until a subsystem consumes it; the signature is PLAN.md's tick-as-callee contract.
        let _ = dt;
        globals.tick_count += 1;
        crate::logging::store_tick(globals.tick_count);
        Ok(globals.tick_count)
    })
}

/// Permanent test-only export: panics inside the globals scope, proving the global poison latch and its init recovery.
#[buckminster_export]
fn globals_test_panic() -> Result<(), FfiError> {
    with_globals(|_globals| panic!("deliberate panic for globals poison testing"))
}

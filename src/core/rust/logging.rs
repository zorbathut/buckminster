//! The unified log pipeline, both languages through one path: Rust code logs via the `log` crate, C# logs via the `Log` facade over [`buckminster_log`] -- one buffer, one ordering, one filter, one echo channel, one delivery path. Two delivery channels: the immediate channel (stderr today; the seam for future network error reporting or editor-over-socket) fires at emit time, crash-proof and zero-latency; the registered log sink (C#) is delivered by the exit-drain at the tail of every `buckminster_*` call (ffi::guard), where every lock and borrow is provably released but the causal C# call is still on the stack. Buffering rather than a synchronous callback per statement is what keeps callback rule 4 honest: a `log::info!` deep inside borrowed engine state must not re-enter C#.
//!
//! Logging is process-scoped (the log crate's logger is a process global; per-demesne separation is a non-goal): config and sink registration are last-wins across globals-init cycles.

use std::borrow::Cow;
use std::cell::Cell;
use std::collections::VecDeque;
use std::io::Write;
use std::sync::atomic::{AtomicBool, AtomicI32, AtomicU32, AtomicU64, Ordering};
use std::sync::{Mutex, Once, OnceLock, RwLock};
use std::time::Instant;

use crate::ffi::{
    BuckminsterRepr, FfiCode, FfiError, buckminster_enum, buckminster_export, buckminster_trait,
};

/// The delivery target for buffered log records: the engine's sink adapter implements the generated ILogSink over the host's LogRecord delegate; the exit-drain invokes it at the tail of every buckminster_* call. Internal: the public sink surface is the record delegate -- this wire-shaped interface is plumbing. The record span behind the write is valid only for the duration of the call.
#[buckminster_trait(internal)]
pub trait LogSink {
    /// Delivers one serialized record. One byte buffer rather than flat parameters for the same reason as the event wire -- and load-bearingly so: Mono-wasm's native-to-interp trampolines reject the wide flat signature outright, and a single buffer also means growing the record never changes this signature again.
    ///
    /// Wire format (native-endian, packed, decode by copy): `level: i32` (a validated LogLevel discriminant), `line: u32`, `tick: u64`, `time_micros: u64`, `thread: u64`, `call_id: u64`, `flags: u32` (bit 0: splice_managed -- the delivery-time managed stack was captured under the very call that emitted this record; capture and splice it), then four length-prefixed UTF-8 strings (`len: u32` + bytes each): category, file, trace ("" = none), message.
    ///
    /// A failure (a throwing C# sink) surfaces as CallbackError from the call whose exit-drain was delivering. Do NOT replace or clear the sink from inside Write: the drain invokes through a vtable copied before delivery, so the superseded registration dies mid-drain and the remaining records of that drain fail loudly against the dead key.
    fn write(&mut self, record: &[u8]) -> Result<(), FfiError>;
}

// Bit 0 of the wire flags word; the remaining bits are reserved (zero).
const WIRE_FLAG_SPLICE_MANAGED: u32 = 1;

// Serializes one record into the reusable wire buffer, per the format documented on LogSink::write. The trace is passed separately from the record: it exists only in symbolized form at drain time.
fn serialize_record(record: &BufferedRecord, splice_managed: bool, trace: &str, out: &mut Vec<u8>) {
    fn push_str(out: &mut Vec<u8>, value: &str) {
        out.extend_from_slice(&(value.len() as u32).to_ne_bytes());
        out.extend_from_slice(value.as_bytes());
    }
    out.clear();
    out.extend_from_slice(&record.level.to_ne_bytes());
    out.extend_from_slice(&record.line.to_ne_bytes());
    out.extend_from_slice(&record.tick.to_ne_bytes());
    out.extend_from_slice(&record.time_micros.to_ne_bytes());
    out.extend_from_slice(&record.thread.to_ne_bytes());
    out.extend_from_slice(&record.call_id.to_ne_bytes());
    let flags = if splice_managed {
        WIRE_FLAG_SPLICE_MANAGED
    } else {
        0
    };
    out.extend_from_slice(&flags.to_ne_bytes());
    push_str(out, &record.category);
    push_str(out, &record.file);
    push_str(out, trace);
    push_str(out, &record.message);
}

// Prunes a symbolized backtrace down to the frames that belong to the emitting code, as a pure function over the Display text (unit-testable; a format drift breaks a test, not production, silently). Top: capture/logging/log-crate machinery is stripped until the first real frame. Bottom: the walk stops at the FFI rails (guard and the catch_unwind plumbing above it) -- frames past our own extern entry are JIT territory the unwinder cannot describe -- or at the first unresolvable frame. Anything non-Captured (wasm: Unsupported) prunes to "".
fn prune_trace(formatted: &str, status: std::backtrace::BacktraceStatus) -> String {
    if status != std::backtrace::BacktraceStatus::Captured {
        return String::new();
    }
    fn frame_symbol(line: &str) -> Option<&str> {
        let trimmed = line.trim_start();
        let (index, rest) = trimmed.split_once(": ")?;
        if !index.is_empty() && index.bytes().all(|byte| byte.is_ascii_digit()) {
            Some(rest)
        } else {
            None
        }
    }
    fn is_top_noise(symbol: &str) -> bool {
        // The ::tests exclusion keeps this module's own unit tests able to exercise the pruner on real captures.
        (symbol.contains("buckminster_core::logging") && !symbol.contains("::tests::"))
            || symbol.starts_with("log::")
            || symbol.contains("std::backtrace")
            || symbol.starts_with("backtrace::")
            || is_panic_noise(symbol)
    }
    // Panic-hook captures lead with the panic machinery instead of the logging machinery; sharing one top-noise set keeps the pruner a single function, and none of these can be a legitimate first user frame in either mode.
    fn is_panic_noise(symbol: &str) -> bool {
        // PanicHookInfo catches the boxed hook-invocation frame (Box<dyn Fn(&PanicHookInfo)>::call), which inlining sometimes leaves standing as its own symbol.
        symbol.contains("core::panicking")
            || symbol.contains("std::sys::backtrace")
            || symbol == "rust_begin_unwind"
            || symbol.contains("panic_fmt")
            || symbol.contains("PanicHookInfo")
    }
    fn is_stop(symbol: &str) -> bool {
        // Deliberately NOT a stop: core::ops::function::FnOnce -- closure dispatch appears mid-stack in ordinary Rust (thread bodies, boxed callbacks), and truncating there would silently eat legitimate callers. The rails below it (__rust_try, std::panicking) still end the walk, at the cost of occasionally showing one dispatch frame.
        symbol.contains("buckminster_core::ffi::guard")
            || symbol.starts_with("std::panicking")
            || symbol.contains("__rust_try")
            || symbol.starts_with("std::panic::catch_unwind")
            || symbol == "<unknown>"
    }
    let mut kept: Vec<&str> = Vec::new();
    let mut in_top = true;
    let mut keep_continuations = false;
    for line in formatted.lines() {
        if let Some(symbol) = frame_symbol(line) {
            // Ordering is load-bearing: a panic capture LEADS with std::panicking frames (hook machinery) that must strip as top noise, while the same symbols at the bottom (catch_unwind plumbing) are the stop -- so the stop check only applies once a real frame has been kept.
            if in_top && (is_top_noise(symbol) || symbol.starts_with("std::panicking")) {
                keep_continuations = false;
                continue;
            }
            if is_stop(symbol) {
                break;
            }
            in_top = false;
            keep_continuations = true;
            kept.push(line);
        } else if keep_continuations {
            // The "at file:line" continuation belongs to the frame above it.
            kept.push(line);
        }
    }
    kept.join("\n")
}

// One buffered log record, the unit the drain delivers.
struct BufferedRecord {
    level: i32,
    category: String,
    file: Cow<'static, str>,
    line: u32,
    tick: u64,
    time_micros: u64,
    thread: u64,
    call_id: u64,
    // Captured raw at emit (frames only); symbolized and pruned at drain, only when a delivery actually happens.
    trace: Option<std::backtrace::Backtrace>,
    message: String,
}

struct LogBuffer {
    records: VecDeque<BufferedRecord>,
    dropped: u64,
}

static BUFFER: Mutex<LogBuffer> = Mutex::new(LogBuffer {
    records: VecDeque::new(),
    dropped: 0,
});
static LOG_SINK: Mutex<Option<LogSinkProxy>> = Mutex::new(None);
// Per-channel thresholds and capacity, read on every log statement, written by every buckminster_globals_init (last-wins). Two independent thresholds: the log crate's single global max_level is set to the max of both, and each channel filters itself here -- otherwise configuring {buffer: Error, stderr: Trace} would silently cap stderr at Error.
static LEVEL_BUFFER: AtomicI32 = AtomicI32::new(0);
static LEVEL_STDERR: AtomicI32 = AtomicI32::new(0);
// Native stacktrace capture threshold for buffered Rust-side records (0 = never); capture at emit is microseconds, symbolization waits for the drain.
static LEVEL_STACKTRACE: AtomicI32 = AtomicI32::new(0);
static CAPACITY: AtomicU32 = AtomicU32::new(0);
// Distinguishes "never configured" (buckminster_log fails loudly -- a silent-success Log.Error before any engine exists is unacceptable) from configured-Off (legitimate, written-down silence).
static CONFIGURED: AtomicBool = AtomicBool::new(false);
static INSTALL: Once = Once::new();
static LOGGER: LoggerBuckminster = LoggerBuckminster;
// The engine tick at emit time, mirrored from globals as an atomic rather than read from GLOBALS: with_globals holds the GLOBALS mutex across bodies that log, so a lock read here would deadlock.
static TICK: AtomicU64 = AtomicU64::new(0);
// The process log epoch: first initialization wins (config is last-wins, but the timebase must not move mid-process). Record timestamps are process-relative; a host cannot recover wall-clock time for a buffered record.
static EPOCH: OnceLock<Instant> = OnceLock::new();
// Engine-assigned per-thread record ids, lazily handed out on first log. 0 is never assigned (it reads as "unknown thread" in a record).
static THREAD_COUNTER: AtomicU64 = AtomicU64::new(1);
// Per-category max-level overrides for the BUFFER channel only -- the stderr threshold's independence is a deliberate carve-out and stays sovereign. A Vec, not a map: lookup is a longest-prefix scan and the entry count is small. The atomic emptiness flag keeps the no-overrides emit path free of the lock.
static CATEGORY_OVERRIDES: RwLock<Vec<(String, i32)>> = RwLock::new(Vec::new());
static OVERRIDES_PRESENT: AtomicBool = AtomicBool::new(false);

thread_local! {
    static THREAD_ID: Cell<u64> = const { Cell::new(0) };
}

fn current_thread_id() -> u64 {
    THREAD_ID.with(|slot| {
        let mut id = slot.get();
        if id == 0 {
            id = THREAD_COUNTER.fetch_add(1, Ordering::Relaxed);
            slot.set(id);
        }
        id
    })
}

/// Mirrors the globals tick counter for log records; called by globals_init (reset) and globals_tick (advance) inside their locked bodies so the mirror cannot diverge from the counter.
pub(crate) fn store_tick(value: u64) {
    TICK.store(value, Ordering::Relaxed);
}

fn time_micros_now() -> u64 {
    EPOCH
        .get()
        .map_or(0, |epoch| epoch.elapsed().as_micros() as u64)
}

// The panic capture stash, written by the installed hook and taken by ffi::panic_message: the hook OVERWRITES unconditionally (every caught panic fired it, so a take always pairs with the latest panic), every catch site takes exactly once via panic_message, and a take that finds None appends nothing rather than guessing.
pub(crate) struct PanicCapture {
    pub(crate) location: String,
    trace: std::backtrace::Backtrace,
}

impl PanicCapture {
    /// The symbolized, pruned trace. Symbolization here can run under a poisoned scope's lock (the scoped catches call panic_message while holding it) -- a deliberate exception to the symbolize-outside-locks rule: the scope is already dead, panics are rare, and the diagnostics are worth tens of milliseconds once.
    pub(crate) fn trace_text(&self) -> String {
        prune_trace(&self.trace.to_string(), self.trace.status())
    }
}

thread_local! {
    static PANIC_STASH: std::cell::RefCell<Option<PanicCapture>> = const { std::cell::RefCell::new(None) };
}

static PANIC_HOOK: Once = Once::new();

// Wraps the current panic hook once per process (take_hook/set_hook -- update_hook is unstable on the pinned toolchain): stash a capture for panic_message, then run the previous hook, so the default hook's stderr report (which ffi::guard's containment deliberately relies on) is untouched. force_capture: panics are never hot, and the env-var gate must not decide engine diagnostics. pub(crate) for tests that assert panic-message shape: the hook is process-global, so such a test must install it explicitly to see the enriched shape deterministically instead of racing whichever test configures logging first.
pub(crate) fn install_panic_hook() {
    PANIC_HOOK.call_once(|| {
        let previous = std::panic::take_hook();
        std::panic::set_hook(Box::new(move |info| {
            let capture = PanicCapture {
                location: info
                    .location()
                    .map_or_else(String::new, |location| location.to_string()),
                trace: std::backtrace::Backtrace::force_capture(),
            };
            PANIC_STASH.with(|stash| *stash.borrow_mut() = Some(capture));
            previous(info);
        }));
    });
}

pub(crate) fn take_panic_capture() -> Option<PanicCapture> {
    PANIC_STASH.with(|stash| stash.borrow_mut().take())
}

/// Logs through `log::warn!` the first time this call site executes in the process (a per-site static latch, the UE ensure shape); later executions are free no-ops. Process-lifetime, deliberately: a per-callsite static cannot reset, so unlike the C# once-latches these do NOT clear per engine cycle. All `log::warn!` argument forms pass through.
#[macro_export]
macro_rules! warn_once {
    ($($arg:tt)*) => {{
        static FIRED: ::std::sync::atomic::AtomicBool = ::std::sync::atomic::AtomicBool::new(false);
        if !FIRED.swap(true, ::std::sync::atomic::Ordering::Relaxed) {
            ::log::warn!($($arg)*);
        }
    }};
}

/// The Error-level twin of [`warn_once!`].
#[macro_export]
macro_rules! error_once {
    ($($arg:tt)*) => {{
        static FIRED: ::std::sync::atomic::AtomicBool = ::std::sync::atomic::AtomicBool::new(false);
        if !FIRED.swap(true, ::std::sync::atomic::Ordering::Relaxed) {
            ::log::error!($($arg)*);
        }
    }};
}

// Segment-aware prefix matching: an override on "winit" governs "winit" and "winit::event_loop", never "winit_extras" -- a plain string prefix would make "Render" swallow "Renderer".
fn override_applies(key: &str, target: &str) -> bool {
    target == key
        || (target.len() > key.len()
            && target.starts_with(key)
            && target[key.len()..].starts_with("::"))
}

// The buffer-channel threshold for one record: the longest-matching category override, else the base threshold. Longest wins so "game::ui" can open up inside a quieted "game".
fn effective_buffer_level(category: &str) -> i32 {
    if !OVERRIDES_PRESENT.load(Ordering::Relaxed) {
        return LEVEL_BUFFER.load(Ordering::Relaxed);
    }
    let overrides = CATEGORY_OVERRIDES
        .read()
        .expect("category overrides lock poisoned");
    let mut best: Option<(usize, i32)> = None;
    for (key, level) in overrides.iter() {
        if override_applies(key, category) && best.is_none_or(|(len, _)| key.len() > len) {
            best = Some((key.len(), *level));
        }
    }
    best.map_or_else(|| LEVEL_BUFFER.load(Ordering::Relaxed), |(_, level)| level)
}

// The one place the log crate's global max_level is computed: max of both base thresholds and every override, so a category opened above the base ceiling actually emits. Called by configure and the override exports; splitting the computation across them is how an override-raised ceiling would get clobbered.
fn apply_global_max_level() {
    let mut max = LEVEL_BUFFER
        .load(Ordering::Relaxed)
        .max(LEVEL_STDERR.load(Ordering::Relaxed));
    for (_, level) in CATEGORY_OVERRIDES
        .read()
        .expect("category overrides lock poisoned")
        .iter()
    {
        max = max.max(*level);
    }
    // Every stored repr came in as a typed LogLevelFilter, so the conversion back cannot fail; the atomics hold reprs because the per-record comparisons want i32s.
    log::set_max_level(log::LevelFilter::from(
        LogLevelFilter::buckminster_from_raw(max)
            .expect("stored thresholds are LogLevelFilter reprs"),
    ));
}

thread_local! {
    // True while the exit-drain is delivering on this thread: nested buckminster_* calls made by the log sink skip their own exit-drain (no recursion, no livelock; their records wait for the next exit). Managed only by DrainScopeGuard -- a panic leaving this set would silently kill all future delivery.
    static DRAINING: Cell<bool> = const { Cell::new(false) };
}

struct DrainScopeGuard;

impl DrainScopeGuard {
    fn enter() -> Option<DrainScopeGuard> {
        DRAINING.with(|flag| {
            if flag.get() {
                None
            } else {
                flag.set(true);
                Some(DrainScopeGuard)
            }
        })
    }
}

impl Drop for DrainScopeGuard {
    fn drop(&mut self) {
        DRAINING.with(|flag| flag.set(false));
    }
}

/// Log severity as it crosses the FFI: the log crate's Level values. A record's level is never "off" -- thresholds are the LogLevelFilter below, this plus Off. Exists as a Rust enum to be the generated C# mirror's source of truth; Rust code itself logs through the log crate's own Level.
#[buckminster_enum(public)]
#[repr(i32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum LogLevel {
    Error = 1,
    Warn = 2,
    Info = 3,
    Debug = 4,
    Trace = 5,
}

// The i32s crossing the FFI are the log crate's Level discriminants; the LogLevel mirror above and the generated C# enum carry them. The crate pins Error=1 in source but not as documented API -- this makes the mirror compiler-enforced.
const _: () = assert!(
    log::Level::Error as i32 == LogLevel::Error as i32
        && log::Level::Warn as i32 == LogLevel::Warn as i32
        && log::Level::Info as i32 == LogLevel::Info as i32
        && log::Level::Debug as i32 == LogLevel::Debug as i32
        && log::Level::Trace as i32 == LogLevel::Trace as i32
);

/// A log threshold as it crosses the FFI: the log crate's LevelFilter values -- LogLevel plus Off. This is the domain of every EngineConfig threshold and of per-category overrides (Off silences); a record's own severity is a LogLevel, which has no Off. Validated wherever it crosses: as a struct field by the generated raw-bytes walk, as a parameter by the generated enum glue.
#[buckminster_enum(public)]
#[repr(i32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum LogLevelFilter {
    Off = 0,
    Error = 1,
    Warn = 2,
    Info = 3,
    Debug = 4,
    Trace = 5,
}

// Thresholds compare against record levels as raw i32s (the atomics below), so the two enums must agree on every shared discriminant, and Off must sit below every level.
const _: () = assert!(
    LogLevelFilter::Off as i32 == 0
        && LogLevelFilter::Error as i32 == LogLevel::Error as i32
        && LogLevelFilter::Warn as i32 == LogLevel::Warn as i32
        && LogLevelFilter::Info as i32 == LogLevel::Info as i32
        && LogLevelFilter::Debug as i32 == LogLevel::Debug as i32
        && LogLevelFilter::Trace as i32 == LogLevel::Trace as i32
);

// The drift guard against the log crate: a LogLevelFilter variant without a log::LevelFilter counterpart fails to compile here. The reverse is unguarded -- a new upstream filter level simply stays unreachable from the FFI.
impl From<LogLevelFilter> for log::LevelFilter {
    fn from(filter: LogLevelFilter) -> log::LevelFilter {
        match filter {
            LogLevelFilter::Off => log::LevelFilter::Off,
            LogLevelFilter::Error => log::LevelFilter::Error,
            LogLevelFilter::Warn => log::LevelFilter::Warn,
            LogLevelFilter::Info => log::LevelFilter::Info,
            LogLevelFilter::Debug => log::LevelFilter::Debug,
            LogLevelFilter::Trace => log::LevelFilter::Trace,
        }
    }
}

// The immediate channel: fires at emit time, before buffering -- zero latency and crash-proof (the record is out before the log statement returns; a hard crash one instruction later can't lose it). stderr is today's only implementation; future channels (network error reporting, editor-over-socket) attach here. Site fields ride the echo (nearly free, and the crash-proof channel deserves them most); the TRACE deliberately does not -- symbolization at emit would cost the very milliseconds the drain-time design defers, on the channel whose contract is zero latency. The write failure is deliberately discarded: the diagnostics channel of last resort discarding its own I/O failure is the one legitimate carve-out from the silent-error ban -- a panicking write (eprintln!) would fire per log line in a host with a dead stderr, poisoning scopes from inside globals- or demesne-scoped bodies.
fn channel_immediate(level: i32, category: &str, file: &str, line: u32, message: &str) {
    if file.is_empty() {
        let _ = writeln!(
            std::io::stderr(),
            "[buckminster:{level}] {category} {message}"
        );
    } else {
        let _ = writeln!(
            std::io::stderr(),
            "[buckminster:{level}] {category} {file}:{line} {message}"
        );
    }
}

struct LoggerBuckminster;

impl log::Log for LoggerBuckminster {
    fn enabled(&self, _metadata: &log::Metadata) -> bool {
        // The global max_level gate (max of both channel thresholds) runs before this; per-channel filtering happens in log().
        true
    }

    fn log(&self, record: &log::Record) {
        // file_static() is free for macro-emitted records (a &'static str baked by file!()); the owned fallback only fires for hand-built Records.
        let file = match record.file_static() {
            Some(file) => Cow::Borrowed(file),
            None => Cow::Owned(record.file().unwrap_or("").to_string()),
        };
        // Format BEFORE any lock is taken (inside emit_record): a panicking Display impl must not poison the process-global buffer mutex (this global has no poison-containment machinery).
        emit_record(
            record.level() as i32,
            record.target().to_string(),
            file,
            record.line().unwrap_or(0),
            true,
            record.args().to_string(),
        );
    }

    fn flush(&self) {}
}

// The convergence point of both producers -- the log-crate logger above and the buckminster_log export below: one echo, one buffer, one overflow policy. Callers have already passed the log crate's global max_level gate (the macros apply it; the export re-applies it explicitly). native_capture distinguishes Rust-side records (capture a backtrace when the level clears the threshold) from managed-originated ones (the interesting half of their stack is managed, spliced at delivery -- a native capture here would only photograph the log export's own plumbing).
fn emit_record(
    level: i32,
    category: String,
    file: Cow<'static, str>,
    line: u32,
    native_capture: bool,
    message: String,
) {
    if level <= LEVEL_STDERR.load(Ordering::Relaxed) {
        channel_immediate(level, &category, &file, line, &message);
    }
    if level <= effective_buffer_level(&category) {
        // Capture inside the buffer branch (a record bound only for the stderr echo never pays it) but BEFORE the buffer lock, same discipline as the formatting above -- the microsecond walk must not serialize concurrent emitters through the global mutex. force_capture, not capture: the env-var gate caches a process-global decision from the HOST process environment, and this knob must answer to EngineConfig alone. Frames only; symbolization waits for the drain. Wasm skips outright -- capture is Unsupported there and even the no-op walk allocates.
        let trace = if cfg!(not(target_os = "emscripten"))
            && native_capture
            && level <= LEVEL_STACKTRACE.load(Ordering::Relaxed)
        {
            Some(std::backtrace::Backtrace::force_capture())
        } else {
            None
        };
        let mut buffer = BUFFER.lock().expect("log buffer mutex poisoned");
        let capacity = CAPACITY.load(Ordering::Relaxed) as usize;
        while buffer.records.len() >= capacity {
            // Drop-oldest and count: the drain reports the loss loudly instead of the buffer growing without bound under a host that never calls in.
            buffer.records.pop_front();
            buffer.dropped += 1;
        }
        buffer.records.push_back(BufferedRecord {
            level,
            category,
            file,
            line,
            tick: TICK.load(Ordering::Relaxed),
            time_micros: time_micros_now(),
            thread: current_thread_id(),
            call_id: crate::ffi::current_call_token(),
            trace,
            message,
        });
    }
}

/// Called by every buckminster_globals_init: installs the logger and the panic-hook wrap once (both process-permanent), clears the per-category overrides (runtime tuning starts fresh each cycle), then re-applies thresholds and capacity (last-wins -- first-wins would make any multi-cycle process, including the whole test corpus, order-dependent on which cycle configured first).
pub fn configure(
    log_level_max: LogLevelFilter,
    log_stderr_level_max: LogLevelFilter,
    log_stacktrace_level_max: LogLevelFilter,
    log_buffer_capacity: u32,
) -> Result<(), FfiError> {
    if log_buffer_capacity == 0 {
        // Validated here, at this module's own seam, because a zero capacity reaching the log path is not just lossy -- the drop-oldest loop on an empty deque would spin forever holding the buffer lock.
        return Err(FfiError::new(
            FfiCode::InvalidArgument,
            "log_buffer_capacity must be at least 1 (a zero-capacity buffer would drop every record)",
        ));
    }
    // Typed on the way in (the generated raw-bytes walk on buckminster_globals_init's EngineConfig rejected any undeclared discriminant), stored as the reprs the per-record comparisons want.
    LEVEL_BUFFER.store(log_level_max as i32, Ordering::Relaxed);
    LEVEL_STDERR.store(log_stderr_level_max as i32, Ordering::Relaxed);
    LEVEL_STACKTRACE.store(log_stacktrace_level_max as i32, Ordering::Relaxed);
    CAPACITY.store(log_buffer_capacity, Ordering::Relaxed);
    // Category overrides are runtime tuning within one config cycle, not config: each configure starts them clean, so a test's (or previous cycle's) overrides can never leak forward.
    CATEGORY_OVERRIDES
        .write()
        .expect("category overrides lock poisoned")
        .clear();
    OVERRIDES_PRESENT.store(false, Ordering::Relaxed);
    EPOCH.get_or_init(Instant::now);
    INSTALL.call_once(|| {
        log::set_logger(&LOGGER)
            .expect("a logger was already installed by something else in the process");
    });
    install_panic_hook();
    apply_global_max_level();
    CONFIGURED.store(true, Ordering::Relaxed);
    Ok(())
}

/// The exit-drain, called from ffi::guard at the tail of every export: deliver buffered records to the registered log sink, records-before-result, unconditionally (a routine error return or a contained panic deserves its diagnostics MORE, not less). Returns Ok(()) when there is nothing to do (no sink, empty buffer, or already draining on this thread).
///
/// The registration is copied out of its mutex and both locks are released before any sink invocation (callback rule 4). Snapshot-only: records logged by the sink itself wait for the next exit. If the sink fails mid-drain, the failed record is lost WITH the sink's error as its loud marker (redelivering it would make a deterministically-throwing sink a poison pill wedging every future call), and the undelivered tail is pushed back to the buffer front. Exception: the synthesized drop-report's count stays in the buffer until a delivery succeeds -- losing the "N records never reached the log sink" record would defeat the loudness invariant itself.
pub fn drain_at_exit() -> Result<(), FfiError> {
    let Some(_scope) = DrainScopeGuard::enter() else {
        return Ok(());
    };
    // Copy the vtable out and invoke through it (the trait is implemented for the vtable itself): the owning proxy stays in the mutex, and no lock is held across the sink call (callback rule 4 -- a sink reentering buckminster_log_sink_set would otherwise deadlock).
    let Some(mut sink) = LOG_SINK
        .lock()
        .expect("log sink mutex poisoned")
        .as_ref()
        .map(LogSinkProxy::vtable)
    else {
        return Ok(());
    };
    let (mut records, dropped) = {
        let mut buffer = BUFFER.lock().expect("log buffer mutex poisoned");
        let records = std::mem::take(&mut buffer.records);
        // TAKEN, not read: two concurrent drains reading the same count and both subtracting it later would underflow. Each drain owns the count it took; an undelivered report re-adds its share below.
        (records, std::mem::take(&mut buffer.dropped))
    };
    if records.is_empty() && dropped == 0 {
        return Ok(());
    }
    if dropped > 0 {
        // The report is synthesized at drain time, so its tick/time are NEWER than the records it is pushed in front of; its thread is the draining thread, not any emitter's.
        records.push_front(BufferedRecord {
            level: log::Level::Warn as i32,
            category: "buckminster_core::logging".to_string(),
            file: Cow::Borrowed(""),
            line: 0,
            tick: TICK.load(Ordering::Relaxed),
            time_micros: time_micros_now(),
            thread: current_thread_id(),
            call_id: 0,
            trace: None,
            message: format!("{dropped} log record(s) never reached the log sink: buffer capacity exceeded (stderr may have carried them)"),
        });
    }
    let mut drop_report_pending = dropped > 0;
    let mut wire = Vec::new();
    while let Some(record) = records.pop_front() {
        // Level validation stays on this side of the wire: the C# decoder casts the i32 straight to LogLevel on the strength of this check.
        LogLevel::buckminster_from_raw(record.level)
            .expect("buffered levels are log crate discriminants");
        // Symbolization happens here and only here -- at delivery, outside every engine lock (capture may run under GLOBALS; a slow symbolization there would serialize the engine). First trace in a process builds the DWARF context (tens of ms); later ones are ~100us.
        let trace_text = record.trace.as_ref().map_or_else(String::new, |trace| {
            prune_trace(&trace.to_string(), trace.status())
        });
        // The splice decision is made HERE, entirely Rust-side, so C# holds zero policy: the delivery-time managed stack belongs to a record only if it was emitted on this thread, under this very guard (the token scope covers the drain), and its level clears the stacktrace threshold. A record from a worker thread or an earlier call delivers without a splice -- a wrong managed stack is worse than none.
        let splice_managed = record.level <= LEVEL_STACKTRACE.load(Ordering::Relaxed)
            && record.call_id != 0
            && record.call_id == crate::ffi::current_call_token()
            && record.thread == current_thread_id();
        serialize_record(&record, splice_managed, &trace_text, &mut wire);
        if let Err(error) = sink.write(&wire) {
            let mut buffer = BUFFER.lock().expect("log buffer mutex poisoned");
            while let Some(record) = records.pop_back() {
                buffer.records.push_front(record);
            }
            if drop_report_pending {
                // The taken count goes back: the loudness invariant (the loss reports until actually delivered) survives a throwing sink, and drops accrued meanwhile keep accumulating on top.
                buffer.dropped += dropped;
            }
            return Err(error);
        }
        // Once the report has landed nothing needs clearing -- the count was taken at the snapshot.
        drop_report_pending = false;
    }
    Ok(())
}

/// Registers the process-wide log sink (last-wins, like all logging config): takes ownership of the vtable, so replacing or clearing releases the previous registration deterministically. Clearing is a separate export because there is no null vtable.
#[buckminster_export]
fn log_sink_set(sink: &LogSinkVtable) -> Result<(), FfiError> {
    // replace(), not plain assignment: assigning would drop the superseded proxy INSIDE the MutexGuard's scope, firing its release thunk (a C# callback) while Rust holds the lock -- callback rule 4. The old proxy must drop after the guard is gone.
    let superseded = LOG_SINK
        .lock()
        .expect("log sink mutex poisoned")
        .replace(LogSinkProxy::from_vtable(*sink));
    drop(superseded);
    Ok(())
}

/// Clears the log sink registration (dropping the proxy releases the C#-side registration). This call's own exit-drain sees no sink and delivers nothing -- the last delivery point was the preceding call's exit; a stranded pushback tail stays buffered (stderr already carried it) until a new registration.
#[buckminster_export]
fn log_sink_clear() -> Result<(), FfiError> {
    // take() for the same rule-4 reason as log_sink_set: the proxy's release thunk must fire after the lock is released, not during the assignment.
    let removed = LOG_SINK.lock().expect("log sink mutex poisoned").take();
    drop(removed);
    Ok(())
}

/// Sets a per-category max level for the buffered channel (the stderr echo keeps its own independent threshold). Matching is segment-aware longest-prefix: "winit" governs "winit" and "winit::event_loop" but never "winit_extras", and a longer key wins over a shorter one, so a subcategory can open up inside a quieted parent. Off silences the category; levels above the base threshold really deliver (the global gate widens to cover every override). Last-wins per category; runtime tuning within one config cycle -- the next globals-init starts clean.
#[buckminster_export]
fn log_category_level_set(category: &str, level_max: LogLevelFilter) -> Result<(), FfiError> {
    if !CONFIGURED.load(Ordering::Relaxed) {
        return Err(FfiError::new(
            FfiCode::InvalidArgument,
            "logging is not configured; initialize the engine first (category overrides are runtime tuning on a configured pipeline)",
        ));
    }
    {
        let mut overrides = CATEGORY_OVERRIDES
            .write()
            .expect("category overrides lock poisoned");
        match overrides.iter_mut().find(|(key, _)| key == category) {
            Some(entry) => entry.1 = level_max as i32,
            None => overrides.push((category.to_string(), level_max as i32)),
        }
        OVERRIDES_PRESENT.store(true, Ordering::Relaxed);
    }
    apply_global_max_level();
    Ok(())
}

/// Removes every per-category override, returning the buffered channel to its base threshold alone.
#[buckminster_export]
fn log_category_levels_clear() -> Result<(), FfiError> {
    if !CONFIGURED.load(Ordering::Relaxed) {
        // Same gate as the set export: there is nothing legitimate to clear before a pipeline exists, and recomputing the global max_level on an unconfigured process would be a silent side effect.
        return Err(FfiError::new(
            FfiCode::InvalidArgument,
            "logging is not configured; initialize the engine first (category overrides are runtime tuning on a configured pipeline)",
        ));
    }
    CATEGORY_OVERRIDES
        .write()
        .expect("category overrides lock poisoned")
        .clear();
    OVERRIDES_PRESENT.store(false, Ordering::Relaxed);
    apply_global_max_level();
    Ok(())
}

/// Permanent test-only export: logs one Error record from a spawned-and-joined worker thread, proving the correlation negative -- a record emitted off the FFI thread must deliver WITHOUT a managed-stack splice (its call token is 0 and its thread is not the draining one), while still carrying its own native trace where the platform supports capture.
#[buckminster_export]
fn log_test_emit_off_thread(msg: &str) -> Result<(), FfiError> {
    let message = msg.to_string();
    std::thread::spawn(move || {
        log::error!("{message}");
    })
    .join()
    .map_err(|_| FfiError::new(FfiCode::Panic, "off-thread log emitter panicked"))?;
    Ok(())
}

/// The C#-logging entry point (the `Log` facade's other half): converges on the same emit_record path Rust records take -- same buffer, same ordering, same thresholds, same channels. Category and file/line are supplied by the managed caller (the facade's caller-info attributes). Also serves the pipeline tests as their deterministic injection probe.
#[buckminster_export]
fn log(level: LogLevel, category: &str, msg: &str, file: &str, line: u32) -> Result<(), FfiError> {
    if !CONFIGURED.load(Ordering::Relaxed) {
        // Before any engine has configured logging, even the stderr echo is dead (the global max_level defaults to Off) -- a silent-success Log.Error would be unacceptable from a facade whose point is loudness.
        return Err(FfiError::new(
            FfiCode::InvalidArgument,
            "logging is not configured; initialize the engine first (Engine.Initialize installs and configures the log pipeline)",
        ));
    }
    // Discriminant validation happened in the generated glue; this match is the total LogLevel -> log::Level bridge.
    let log_level = match level {
        LogLevel::Error => log::Level::Error,
        LogLevel::Warn => log::Level::Warn,
        LogLevel::Info => log::Level::Info,
        LogLevel::Debug => log::Level::Debug,
        LogLevel::Trace => log::Level::Trace,
    };
    // The macro path isn't used (it stamps its own callsite metadata), so the log crate's global max_level gate is re-applied explicitly -- C# records must honor set_max_level exactly as Rust records do.
    if log_level <= log::max_level() {
        emit_record(
            level.buckminster_raw(),
            category.to_string(),
            Cow::Owned(file.to_string()),
            line,
            false,
            msg.to_string(),
        );
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn override_matching_is_segment_aware() {
        assert!(override_applies("winit", "winit"));
        assert!(override_applies("winit", "winit::event_loop"));
        assert!(override_applies("game::ui", "game::ui::button"));
        assert!(!override_applies("winit", "winit_extras"));
        assert!(!override_applies("Render", "Renderer"));
        assert!(!override_applies("winit::event_loop", "winit"));
    }

    struct LoggerCapture;

    static CAPTURED: Mutex<Vec<(i32, String)>> = Mutex::new(Vec::new());

    impl log::Log for LoggerCapture {
        fn enabled(&self, _metadata: &log::Metadata) -> bool {
            true
        }

        fn log(&self, record: &log::Record) {
            CAPTURED
                .lock()
                .expect("capture mutex poisoned")
                .push((record.level() as i32, record.args().to_string()));
        }

        fn flush(&self) {}
    }

    // The unit-test process never runs configure, so the process-global logger slot is free for a capturing logger; a second test wanting one must share this install (set_logger is once-per-process, loudly).
    #[test]
    fn once_macros_fire_exactly_once_per_site() {
        log::set_logger(&LoggerCapture)
            .expect("no other logger installed in the unit-test process");
        log::set_max_level(log::LevelFilter::Trace);
        for _ in 0..3 {
            crate::warn_once!("repeat site");
        }
        for _ in 0..2 {
            crate::error_once!("error site");
        }
        // A distinct call site is a distinct latch, even with identical text.
        crate::error_once!("error site sibling");
        // Other tests in this binary log through the same process-global logger; only this test's own messages are in scope.
        let captured = CAPTURED.lock().expect("capture mutex poisoned");
        let mine: Vec<(i32, String)> = captured
            .iter()
            .filter(|(_, message)| {
                message.starts_with("repeat site") || message.starts_with("error site")
            })
            .cloned()
            .collect();
        assert_eq!(
            mine.as_slice(),
            &[
                (log::Level::Warn as i32, "repeat site".to_string()),
                (log::Level::Error as i32, "error site".to_string()),
                (log::Level::Error as i32, "error site sibling".to_string())
            ]
        );
    }

    // A REAL capture from this module: the pruner sees genuine std Backtrace text, not a hand-invented fixture. Dev builds carry full debug info, so symbol names resolve.
    fn capture_here() -> std::backtrace::Backtrace {
        std::backtrace::Backtrace::force_capture()
    }

    #[test]
    #[cfg(not(target_os = "emscripten"))]
    fn prune_strips_capture_noise_and_test_runner_rails() {
        let trace = capture_here();
        assert_eq!(trace.status(), std::backtrace::BacktraceStatus::Captured);
        let pruned = prune_trace(&trace.to_string(), trace.status());
        assert!(
            pruned.contains("capture_here"),
            "the emitting frame survives: {pruned}"
        );
        assert!(
            !pruned.contains("force_capture"),
            "capture machinery stripped: {pruned}"
        );
        assert!(
            !pruned.contains("__rust_try"),
            "runner rails truncated: {pruned}"
        );
    }

    #[test]
    fn prune_stops_at_the_guard_and_keeps_continuation_lines() {
        // Recorded-shape fixture: the frame/at line structure of a real std Backtrace Display, with the rail frames a guarded export capture ends in.
        let formatted = "   0: buckminster_core::logging::emit_record
             at core/rust/logging.rs:1:1
   1: game::simulate
             at game/src/lib.rs:10:5
   2: buckminster_log::{{closure}}
   3: std::panicking::try::do_call
   4: __rust_try
   5: buckminster_core::ffi::guard
   6: buckminster_log
";
        let pruned = prune_trace(formatted, std::backtrace::BacktraceStatus::Captured);
        assert!(
            pruned.contains("game::simulate"),
            "user frame kept: {pruned}"
        );
        assert!(
            pruned.contains("game/src/lib.rs:10:5"),
            "continuation line rides its frame: {pruned}"
        );
        assert!(
            pruned.contains("{{closure}}"),
            "the export body closure is legitimate code: {pruned}"
        );
        assert!(
            !pruned.contains("emit_record"),
            "top noise stripped: {pruned}"
        );
        assert!(!pruned.contains("guard"), "rails truncated: {pruned}");
        assert!(
            !pruned.contains("panicking"),
            "unwind plumbing truncated: {pruned}"
        );
    }

    #[test]
    fn prune_stops_at_the_first_unresolvable_frame_and_empties_unsupported() {
        let formatted = "   0: game::simulate
   1: <unknown>
   2: also_unreachable
";
        let pruned = prune_trace(formatted, std::backtrace::BacktraceStatus::Captured);
        assert_eq!(pruned, "   0: game::simulate");
        assert_eq!(
            prune_trace(
                "   0: anything
",
                std::backtrace::BacktraceStatus::Unsupported
            ),
            ""
        );
    }

    #[test]
    fn panic_capture_stashes_location_and_pruned_trace() {
        install_panic_hook();
        let result = std::panic::catch_unwind(|| panic!("stash probe"));
        assert!(result.is_err());
        let capture = take_panic_capture().expect("the hook stashed a capture");
        assert!(
            capture.location.contains("logging.rs"),
            "location names this file: {}",
            capture.location
        );
        #[cfg(not(target_os = "emscripten"))]
        {
            let pruned = capture.trace_text();
            assert!(
                pruned.contains("panic_capture_stashes"),
                "the panicking frame survives: {pruned}"
            );
            assert!(
                !pruned.contains("std::panicking"),
                "panic machinery stripped top and bottom: {pruned}"
            );
        }
        assert!(
            take_panic_capture().is_none(),
            "a take leaves None -- no stale stash for the next panic_message"
        );
    }

    // The one test that touches the process-global override state: nothing else in this binary reads it (configure never runs here), and it restores emptiness on the way out.
    #[test]
    fn longest_override_wins_and_absent_falls_back() {
        LEVEL_BUFFER.store(2, Ordering::Relaxed);
        {
            let mut overrides = CATEGORY_OVERRIDES
                .write()
                .expect("category overrides lock poisoned");
            overrides.push(("game".to_string(), 1));
            overrides.push(("game::ui".to_string(), 5));
        }
        OVERRIDES_PRESENT.store(true, Ordering::Relaxed);
        assert_eq!(effective_buffer_level("game::net"), 1);
        assert_eq!(effective_buffer_level("game::ui::button"), 5);
        assert_eq!(effective_buffer_level("physics"), 2);
        CATEGORY_OVERRIDES
            .write()
            .expect("category overrides lock poisoned")
            .clear();
        OVERRIDES_PRESENT.store(false, Ordering::Relaxed);
        assert_eq!(effective_buffer_level("game::net"), 2);
        LEVEL_BUFFER.store(0, Ordering::Relaxed);
    }
}

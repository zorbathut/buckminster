//! The unified log pipeline: Rust logs via the `log` crate and C# via the `Log` facade over [`buckminster_log`], down one path. Records echo immediately to stderr and buffer for the C# sink, which the exit-drain (ffi::guard) delivers at the tail of every `buckminster_*` call, on the thread that logged them, once every lock is released but while the causal C# call is still on the stack. Buffering keeps callback rule 4 honest: a `log::info!` inside borrowed engine state must not re-enter C#.
//!
//! Logging is process-scoped, so config and sink registration are last-wins across globals-init cycles.

use std::borrow::Cow;
use std::cell::Cell;
use std::collections::{BTreeMap, VecDeque};
use std::io::Write;
use std::sync::atomic::{AtomicBool, AtomicI32, AtomicU32, AtomicU64, Ordering};
use std::sync::{Once, OnceLock};
use std::time::Instant;

use crate::ffi::{
    BuckminsterRepr, FfiCode, FfiError, buckminster_enum, buckminster_export, buckminster_trait,
};
use crate::lock::{Mutex, RwLock};
use crate::lock_class;

/// The delivery target for buffered records, implemented by the engine's sink adapter. Internal: the public surface is the LogRecord delegate. The record span is valid only for the duration of the call.
#[buckminster_trait(internal)]
pub trait LogSink {
    /// Delivers one serialized record. One buffer rather than flat parameters because Mono-wasm's trampolines reject the wide flat signature, and growing the record never changes this signature.
    ///
    /// Wire format (native-endian, packed, decode by copy): `level: i32` (a validated LogLevel discriminant), `line: u32`, `tick: u64`, `time_micros: u64`, `thread: u64`, `call_id: u64`, `flags: u32` (bit 0: splice_managed -- the delivery-time managed stack was captured under the very call that emitted this record; capture and splice it; bit 1: background -- not logged by an engine call of the thread it is delivered on), then four length-prefixed UTF-8 strings (`len: u32` + bytes each): category, file, trace ("" = none), message.
    ///
    /// Returns whether the sink took the record. One it threw on is lost, the exception held for finish. Do not replace or clear the sink from inside Write: the drain holds a copied vtable, so the rest of that drain would fail against the dead key.
    fn write(&mut self, record: &[u8]) -> Result<bool, FfiError>;

    /// Ends a delivery in which write returned false, throwing what the sink threw, which surfaces as CallbackError from the delivering call. Not thrown by write itself: engine calls the sink makes for the delivery's later records would find the exception in the callback stash and take it for their own.
    fn finish(&mut self) -> Result<(), FfiError>;
}

// The wire flags word; the remaining bits are reserved (zero).
const WIRE_FLAG_SPLICE_MANAGED: u32 = 1;
const WIRE_FLAG_BACKGROUND: u32 = 2;

// Per the format documented on LogSink::write. The trace comes separately: it exists only symbolized, at drain time.
fn serialize_record(record: &BufferedRecord, flags: u32, trace: &str, out: &mut Vec<u8>) {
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
    out.extend_from_slice(&flags.to_ne_bytes());
    push_str(out, &record.category);
    push_str(out, &record.file);
    push_str(out, trace);
    push_str(out, &record.message);
}

// A frame symbol with its generic arguments dropped, which is what the pruner judges a frame's module by. v0 mangling (coverage builds use it) writes a generic's type arguments into the symbol, so a frame generic over another module's type would otherwise read as that module's. A `<` after a name or `::` opens generic arguments; any other opens a qualified self (`<T as Trait>::f`, `<unknown>`), which is kept.
fn symbol_path(symbol: &str) -> String {
    let mut path = String::with_capacity(symbol.len());
    let mut depth = 0usize;
    let mut previous = ' ';
    for c in symbol.chars() {
        if depth > 0 {
            match c {
                '<' => depth += 1,
                // The `>` of a `->` in a fn-pointer or Fn-trait argument closes nothing.
                '>' if previous != '-' => depth -= 1,
                _ => {}
            }
        } else if c == '<' && (previous.is_alphanumeric() || matches!(previous, '_' | ':')) {
            depth = 1;
            if path.ends_with("::") {
                path.truncate(path.len() - 2);
            }
        } else {
            path.push(c);
        }
        previous = c;
    }
    path
}

// Prunes a symbolized backtrace to the emitting code's frames; pure over the Display text so format drift breaks a test, not production. Strips capture and logging machinery at the top, and stops at the FFI rails (beyond them is JIT territory the unwinder cannot describe), a thread's entry (below it is only std's thread start), or the first unresolvable frame.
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
    fn is_top_noise(path: &str, symbol: &str) -> bool {
        // The ::tests exclusion lets this module's unit tests exercise the pruner on real captures.
        (path.contains("buckminster_core::logging") && !path.contains("::tests::"))
            || path.starts_with("log::")
            || path.starts_with("<log::")
            || path.contains("std::backtrace")
            || path.starts_with("backtrace::")
            || is_panic_noise(path, symbol)
    }
    // Panic-hook captures lead with panic machinery; none of these can be a real first user frame.
    fn is_panic_noise(path: &str, symbol: &str) -> bool {
        path.contains("core::panicking")
            || path.contains("std::sys::backtrace")
            || path == "rust_begin_unwind"
            || path.contains("panic_fmt")
            // The whole symbol, generic arguments included: they are what name the boxed hook-invocation frame, which inlining sometimes leaves standing.
            || symbol.contains("PanicHookInfo")
    }
    fn is_stop(symbol: &str) -> bool {
        // Deliberately not a stop: FnOnce closure dispatch appears mid-stack in ordinary Rust, and the rails below it still end the walk.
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
            let path = symbol_path(symbol);
            // std's never-inlined marker for the bottom of a thread's own code, which no capture leads with (a panic's leads with __rust_end_short_backtrace), so it ends the walk even before a real frame: a thread whose frames were all machinery has none of its own to show.
            if path.ends_with("__rust_begin_short_backtrace") {
                break;
            }
            // A panic capture leads with std::panicking frames that strip as top noise, while the same symbols at the bottom are the stop, so stops apply only after a real frame.
            if in_top && (is_top_noise(&path, symbol) || path.starts_with("std::panicking")) {
                keep_continuations = false;
                continue;
            }
            if is_stop(&path) {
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
    // Captured raw at emit; symbolized and pruned at drain, only when delivered.
    trace: Option<std::backtrace::Backtrace>,
    message: String,
}

// The owner of records logged outside any engine call (a driver's callback, a gamepad library's thread): no call is there to deliver them, so any thread's next one does. current_thread_id never assigns 0.
const OWNER_BACKGROUND: u64 = 0;

#[derive(Default)]
struct LogQueue {
    // Each with its place in the emission order of all queues.
    records: VecDeque<(u64, BufferedRecord)>,
    dropped: u64,
}

// A queue per owner: the thread whose engine call logged the record, or OWNER_BACKGROUND. Only the owner's calls deliver its queue, so a record reaches the sink, and a throwing sink its exception, in the code that logged it. One lock over all of them rather than thread-locals, so Initialize and Shutdown can reach a finished thread's.
struct LogBuffer {
    queues: BTreeMap<u64, LogQueue>,
    sequence: u64,
}

impl LogBuffer {
    // Capacity is per queue, so a thread that logs a lot can't push out a record another's call is about to deliver.
    fn push(&mut self, owner: u64, record: BufferedRecord, capacity: usize) {
        let queue = self.queues.entry(owner).or_default();
        while queue.records.len() >= capacity {
            // Drop oldest and count: the drain reports the loss loudly instead of the queue growing without bound under a thread that never calls in.
            queue.records.pop_front();
            queue.dropped += 1;
        }
        queue.records.push_back((self.sequence, record));
        self.sequence += 1;
    }

    // What an exit on `thread` delivers, by owner: the background queue and its own.
    fn take(&mut self, thread: u64) -> Vec<(u64, LogQueue)> {
        [OWNER_BACKGROUND, thread]
            .into_iter()
            .filter_map(|owner| self.queues.remove_entry(&owner))
            .collect()
    }

    // Capacity isn't applied here: this call's exit usually delivers these at once, and if there is no sink, the next background record trims them.
    fn background_all_but(&mut self, thread: u64) {
        let own = self.queues.remove_entry(&thread);
        let mut background = LogQueue::default();
        for queue in std::mem::take(&mut self.queues).into_values() {
            background.records.extend(queue.records);
            background.dropped += queue.dropped;
        }
        background
            .records
            .make_contiguous()
            .sort_by_key(|(sequence, _)| *sequence);
        self.queues.insert(OWNER_BACKGROUND, background);
        self.queues.extend(own);
    }
}

// Moves every other thread's records to the background queue, for this call's exit to deliver: a thread that is done calling never would, and this call is the first with a sink, or the last.
fn background_other_threads() {
    BUFFER
        .lock()
        .expect("log buffer mutex poisoned")
        .background_all_but(crate::thread::current_thread_id());
}

// Whose queue a record logged here, now, goes to.
fn record_owner() -> u64 {
    if crate::ffi::inside_call() {
        crate::thread::current_thread_id()
    } else {
        OWNER_BACKGROUND
    }
}

// The log's locks are leaves: anything may log under any engine lock, and nothing is taken under these.
lock_class! { LOCK_LOG_BUFFER: leaf }
lock_class! { LOCK_LOG_SINK: leaf }
lock_class! { LOCK_LOG_CATEGORY_OVERRIDES: leaf }

static BUFFER: Mutex<LogBuffer> = Mutex::new(
    &LOCK_LOG_BUFFER,
    LogBuffer {
        queues: BTreeMap::new(),
        sequence: 0,
    },
);
static LOG_SINK: Mutex<Option<LogSinkProxy>> = Mutex::new(&LOCK_LOG_SINK, None);
// Read on every log statement, written by every globals_init. Each channel filters itself beneath the single global max_level; otherwise {buffer: Error, stderr: Trace} would cap stderr at Error.
static LEVEL_BUFFER: AtomicI32 = AtomicI32::new(0);
static LEVEL_STDERR: AtomicI32 = AtomicI32::new(0);
// Native stacktrace capture threshold for buffered Rust-side records (0 = never).
static LEVEL_STACKTRACE: AtomicI32 = AtomicI32::new(0);
static CAPACITY: AtomicU32 = AtomicU32::new(0);
// Whether an engine is alive, from globals_init to globals_shutdown: the C#-facing exports fail loudly outside that window, so a record or override can't land in a later cycle. Distinct from configured-Off (deliberate silence). An atomic mirror, like TICK, so these exports never take the GLOBALS lock. Rust-originated records ignore it: between cycles, buffering is their only report path.
static LIVE: AtomicBool = AtomicBool::new(false);
static INSTALL: Once = Once::new();
static LOGGER: LoggerBuckminster = LoggerBuckminster;
// Mirrored as an atomic: with_globals holds the GLOBALS mutex across bodies that log, so reading GLOBALS here would deadlock.
static TICK: AtomicU64 = AtomicU64::new(0);
// First initialization wins: config is last-wins, but the timebase must not move mid-process. Timestamps are process-relative; wall-clock time is not recoverable for a buffered record.
static EPOCH: OnceLock<Instant> = OnceLock::new();
// Buffer channel only, deliberately: stderr's threshold stays independent. A Vec because lookup is a longest-prefix scan over few entries; the flag keeps the no-overrides path lock-free.
static CATEGORY_OVERRIDES: RwLock<Vec<(String, i32)>> =
    RwLock::new(&LOCK_LOG_CATEGORY_OVERRIDES, Vec::new());
static OVERRIDES_PRESENT: AtomicBool = AtomicBool::new(false);

/// Mirrors the globals tick counter for log records, updated inside globals' locked bodies so it cannot diverge.
pub(crate) fn store_tick(value: u64) {
    TICK.store(value, Ordering::Relaxed);
}

fn time_micros_now() -> u64 {
    EPOCH
        .get()
        .map_or(0, |epoch| epoch.elapsed().as_micros() as u64)
}

// Written by the hook, taken by ffi::panic_message. The hook overwrites unconditionally, so a take pairs with the latest panic.
pub(crate) struct PanicCapture {
    pub(crate) location: String,
    trace: std::backtrace::Backtrace,
}

impl PanicCapture {
    /// The symbolized, pruned trace. May run under a poisoned scope's lock, a deliberate exception to symbolizing outside locks: the scope is dead and panics are rare.
    pub(crate) fn trace_text(&self) -> String {
        prune_trace(&self.trace.to_string(), self.trace.status())
    }
}

thread_local! {
    static PANIC_STASH: std::cell::RefCell<Option<PanicCapture>> = const { std::cell::RefCell::new(None) };
}

static PANIC_HOOK: Once = Once::new();

// Wraps the previous hook once per process: stash a capture, then run the previous hook so the default stderr report is untouched. force_capture so the env-var gate cannot decide engine diagnostics. pub(crate) so tests asserting panic-message shape can install it deterministically.
pub(crate) fn install_panic_hook() {
    PANIC_HOOK.call_once(|| {
        let previous = std::panic::take_hook();
        std::panic::set_hook(Box::new(move |info| {
            let capture = PanicCapture {
                location: info.location().map_or_else(String::new, |location| {
                    format!(
                        "{}:{}:{}",
                        engine_source_path(Cow::Borrowed(location.file())),
                        location.line(),
                        location.column()
                    )
                }),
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

/// Logs through `log::warn!` the first time this call site executes in the process. Unlike the C# once-latches it never resets per engine cycle: a per-callsite static cannot.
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

// Segment-aware: "winit" governs "winit::event_loop" but not "winit_extras"; a plain prefix would make "Render" swallow "Renderer".
fn override_applies(key: &str, target: &str) -> bool {
    target == key
        || (target.len() > key.len()
            && target.starts_with(key)
            && target[key.len()..].starts_with("::"))
}

// Longest matching override wins, so "game::ui" can open up inside a quieted "game".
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

// The only place the global max_level is computed: the max of both base thresholds and every override, so an override above the base actually emits. Computing it piecemeal would clobber an override-raised ceiling.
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
    // Every stored repr came in as a typed LogLevelFilter, so the conversion back cannot fail.
    log::set_max_level(log::LevelFilter::from(
        LogLevelFilter::buckminster_from_raw(max)
            .expect("stored thresholds are LogLevelFilter reprs"),
    ));
}

thread_local! {
    // Set while the exit-drain delivers on this thread; nested calls from the sink skip their own drain and their records wait for the next exit. Managed only by DrainScopeGuard: a panic leaving it set would kill all future delivery.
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

/// Log severity as it crosses the FFI: the log crate's Level values. The source of the generated C# mirror; Rust code logs through `log::Level`.
#[buckminster_enum(audience = "game")]
#[repr(i32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum LogLevel {
    Error = 1,
    Warn = 2,
    Info = 3,
    Debug = 4,
    Trace = 5,
}

// The log crate pins these discriminants in source but not as documented API, so this makes the mirror compiler-enforced.
const _: () = assert!(
    log::Level::Error as i32 == LogLevel::Error as i32
        && log::Level::Warn as i32 == LogLevel::Warn as i32
        && log::Level::Info as i32 == LogLevel::Info as i32
        && log::Level::Debug as i32 == LogLevel::Debug as i32
        && log::Level::Trace as i32 == LogLevel::Trace as i32
);

/// A log threshold as it crosses the FFI: LogLevel plus Off, matching the log crate's LevelFilter.
#[buckminster_enum(audience = "game")]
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

// Thresholds compare against record levels as raw i32s, so shared discriminants must agree and Off must sit below every level.
const _: () = assert!(
    LogLevelFilter::Off as i32 == 0
        && LogLevelFilter::Error as i32 == LogLevel::Error as i32
        && LogLevelFilter::Warn as i32 == LogLevel::Warn as i32
        && LogLevelFilter::Info as i32 == LogLevel::Info as i32
        && LogLevelFilter::Debug as i32 == LogLevel::Debug as i32
        && LogLevelFilter::Trace as i32 == LogLevel::Trace as i32
);

// A LogLevelFilter variant with no log::LevelFilter counterpart fails to compile here; the reverse is unguarded.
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

// The immediate channel, written before buffering so a crash right after can't lose the record. No trace: symbolizing at emit would cost the milliseconds the drain defers. The write error is deliberately discarded, the one carve-out from the silent-error ban: a panicking eprintln! would fire per line with a dead stderr, poisoning scopes from inside globals- or demesne-scoped bodies.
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
        // The global max_level gate (see apply_global_max_level) runs before this; per-channel filtering happens in log().
        true
    }

    fn log(&self, record: &log::Record) {
        // The owned fallback only fires for hand-built Records.
        let file = match record.file_static() {
            Some(file) => Cow::Borrowed(file),
            None => Cow::Owned(record.file().unwrap_or("").to_string()),
        };
        // Format before emit_record takes any lock: a panicking Display impl must not poison the buffer mutex.
        emit_record(
            record.level() as i32,
            record.target().to_string(),
            engine_source_path(file),
            record.line().unwrap_or(0),
            true,
            record.args().to_string(),
        );
    }

    fn flush(&self) {}
}

// Source paths as records carry them: /-separated on every platform, as C#'s are, since rustc writes file!() with the build host's separator. Unconditional, because cfg!(windows) names the target and wasm built on Windows carries backslashes too; records' paths are for matching and display, so a backslash inside a Unix file name is the only loss. The form records carry is ARCHITECTURE.md "Logging"'s; log::Record::file() is the raw form, not it.
fn source_path<'a>(file: Cow<'a, str>) -> Cow<'a, str> {
    if file.contains('\\') {
        Cow::Owned(file.replace('\\', "/"))
    } else {
        file
    }
}

// Where the cargo workspace sits in the repo: cargo hands rustc workspace crates' paths relative to it, and records carry them from the repo root, as C#'s PathMap writes engine paths. Rests on only the engine's own workspace yielding relative paths: a game crate's, or a dependency's under a remap to a relative target (cargo's trim-paths), would silently read ./src/ too, so the export's remap keeps every path outside the workspace absolute-shaped (tools/lib/cargodirs.py remap_flags). LogPipelineTests resolves both languages' records against the tree to pin the two roots together.
const ENGINE_SOURCE_ROOT: &str = "./src/";

// The Rust producers' path, as records carry it (ARCHITECTURE.md "Logging"): separated by source_path, then rooted if relative. Rootedness is judged by string shape, not Path::is_absolute, which reads C:/ as relative on wasm; absolute paths (crates.io and git dependencies, the standard library) and the empty path of hand-built records keep their form.
fn engine_source_path<'a>(file: Cow<'a, str>) -> Cow<'a, str> {
    let file = source_path(file);
    let bytes = file.as_bytes();
    let rooted = file.is_empty()
        || file.starts_with('/')
        || (bytes.len() >= 2 && bytes[0].is_ascii_alphabetic() && bytes[1] == b':');
    if rooted {
        file
    } else {
        Cow::Owned(format!("{ENGINE_SOURCE_ROOT}{file}"))
    }
}

// Both producers converge here. Callers have already passed the global max_level gate. native_capture is false for managed records: their interesting stack is spliced at delivery, and a native capture would only show the log export's plumbing.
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
        // Before the buffer lock, so the walk does not serialize emitters. force_capture because the env-var gate reads the host environment, and this knob must answer to EngineConfig alone. Skipped on wasm, where capture is Unsupported and still allocates.
        let trace = if cfg!(not(target_os = "emscripten"))
            && native_capture
            && level <= LEVEL_STACKTRACE.load(Ordering::Relaxed)
        {
            Some(std::backtrace::Backtrace::force_capture())
        } else {
            None
        };
        let record = BufferedRecord {
            level,
            category,
            file,
            line,
            tick: TICK.load(Ordering::Relaxed),
            time_micros: time_micros_now(),
            thread: crate::thread::current_thread_id(),
            call_id: crate::ffi::current_call_token(),
            trace,
            message,
        };
        let capacity = CAPACITY.load(Ordering::Relaxed) as usize;
        BUFFER
            .lock()
            .expect("log buffer mutex poisoned")
            .push(record_owner(), record, capacity);
    }
}

/// Called by every globals_init: installs the logger and panic hook once, clears category overrides, then applies thresholds and capacity. Last-wins, because first-wins would make multi-cycle processes order-dependent.
pub fn configure(
    log_level_max: LogLevelFilter,
    log_stderr_level_max: LogLevelFilter,
    log_stacktrace_level_max: LogLevelFilter,
    log_buffer_capacity: u32,
) -> Result<(), FfiError> {
    if log_buffer_capacity == 0 {
        // A zero capacity would make the drop-oldest loop spin forever holding the buffer lock.
        return Err(FfiError::new(
            FfiCode::InvalidArgument,
            "log_buffer_capacity must be at least 1 (a zero-capacity buffer would drop every record)",
        ));
    }
    // Typed on the way in: the generated raw-bytes walk over EngineConfig rejected any undeclared discriminant.
    LEVEL_BUFFER.store(log_level_max as i32, Ordering::Relaxed);
    LEVEL_STDERR.store(log_stderr_level_max as i32, Ordering::Relaxed);
    LEVEL_STACKTRACE.store(log_stacktrace_level_max as i32, Ordering::Relaxed);
    CAPACITY.store(log_buffer_capacity, Ordering::Relaxed);
    // Overrides are runtime tuning, so each cycle starts clean.
    CATEGORY_OVERRIDES
        .write()
        .expect("category overrides lock poisoned")
        .clear();
    OVERRIDES_PRESENT.store(false, Ordering::Relaxed);
    EPOCH.get_or_init(Instant::now);
    INSTALL.call_once(|| {
        log::set_logger(&LOGGER)
            .expect("a logger was already installed in this process; in a Rust test binary that is buckminster-test-support's strict test logger, and Rust tests can't run the engine log pipeline (they log through the facade to that logger instead)");
    });
    install_panic_hook();
    apply_global_max_level();
    LIVE.store(true, Ordering::Relaxed);
    Ok(())
}

/// Whether a record logged now reaches anyone soon: an engine is alive to deliver it, or this process logs to some other logger (a Rust test's). A threshold that filters it out still counts, being asked for. Otherwise it's dropped, or waits for an engine that may never start, so a report that mustn't be lost goes to stderr instead.
pub fn is_heard() -> bool {
    LIVE.load(Ordering::Relaxed)
        || (!INSTALL.is_completed() && log::max_level() >= log::LevelFilter::Warn)
}

/// Called by globals_shutdown: from here until the next configure, the C#-facing logging exports fail loudly. The shutdown export's own exit-drain still delivers what is buffered, whichever thread logged it.
pub(crate) fn shutdown() {
    LIVE.store(false, Ordering::Relaxed);
    background_other_threads();
}

// Hands one record, from `owner`'s queue, to the sink, returning whether it took it (LogSink::write). `wire` is scratch, reused across a drain.
fn deliver(
    sink: &mut LogSinkVtable,
    owner: u64,
    record: &BufferedRecord,
    wire: &mut Vec<u8>,
) -> Result<bool, FfiError> {
    // Level validation stays on this side of the wire: the C# decoder casts the i32 straight to LogLevel on the strength of this check.
    LogLevel::buckminster_from_raw(record.level)
        .expect("buffered levels are log crate discriminants");
    // Symbolize only here, outside every engine lock: capture may run under GLOBALS. The first trace builds the DWARF context (tens of ms); later ones take ~100us.
    let trace_text = record.trace.as_ref().map_or_else(String::new, |trace| {
        prune_trace(&trace.to_string(), trace.status())
    });
    // Splice only a record emitted on this thread under this guard at a traced level; a wrong managed stack is worse than none. C# holds no policy of its own.
    let mut flags = 0;
    if record.level <= LEVEL_STACKTRACE.load(Ordering::Relaxed)
        && record.call_id != 0
        && record.call_id == crate::ffi::current_call_token()
        && record.thread == crate::thread::current_thread_id()
    {
        flags |= WIRE_FLAG_SPLICE_MANAGED;
    }
    if owner != crate::thread::current_thread_id() {
        flags |= WIRE_FLAG_BACKGROUND;
    }
    serialize_record(record, flags, &trace_text, wire);
    sink.write(wire)
}

/// The exit-drain, called by ffi::guard at the tail of every export: delivers this thread's buffered records, and the background ones, to the sink before the call's result, even on failure. Ok(()) when there is nothing to do.
///
/// No lock is held across a sink call (callback rule 4), and records the sink itself logs wait for the next exit. A record the sink fails on is lost with the sink's error as its marker (redelivery would make a throwing sink a poison pill), and the sink still gets the rest: kept for a later call, they would surface in code that didn't log them. Everything it threw surfaces at the end, from LogSink::finish. The drop report's count stays buffered until delivered, so the loss is always reported.
pub fn drain_at_exit() -> Result<(), FfiError> {
    let Some(_scope) = DrainScopeGuard::enter() else {
        return Ok(());
    };
    // A copied vtable, so a sink re-entering buckminster_log_sink_set cannot deadlock.
    let Some(mut sink) = LOG_SINK
        .lock()
        .expect("log sink mutex poisoned")
        .as_ref()
        .map(LogSinkProxy::vtable)
    else {
        return Ok(());
    };
    let queues = BUFFER
        .lock()
        .expect("log buffer mutex poisoned")
        .take(crate::thread::current_thread_id());
    if queues.is_empty() {
        return Ok(());
    }
    let mut reports = Vec::new();
    let mut records = Vec::new();
    for (owner, queue) in queues {
        if queue.dropped > 0 {
            reports.push((owner, queue.dropped));
        }
        records.extend(
            queue
                .records
                .into_iter()
                .map(|(sequence, record)| (sequence, owner, record)),
        );
    }
    // Several queues' records in the order they were logged.
    records.sort_by_key(|(sequence, _, _)| *sequence);
    let mut all_taken = true;
    let mut wire = Vec::new();
    for (owner, dropped) in reports {
        // Synthesized at drain time, so its tick and time are newer than the records it precedes, and its thread is the draining thread.
        let report = BufferedRecord {
            level: log::Level::Warn as i32,
            category: "buckminster_core::logging".to_string(),
            file: Cow::Borrowed(""),
            line: 0,
            tick: TICK.load(Ordering::Relaxed),
            time_micros: time_micros_now(),
            thread: crate::thread::current_thread_id(),
            call_id: 0,
            trace: None,
            message: format!(
                "{dropped} log record(s) never reached the log sink: buffer capacity exceeded (stderr may have carried them)"
            ),
        };
        let taken = deliver(&mut sink, owner, &report, &mut wire);
        if !matches!(taken, Ok(true)) {
            all_taken = false;
            // The taken count goes back; drops accrued meanwhile accumulate on top.
            BUFFER
                .lock()
                .expect("log buffer mutex poisoned")
                .queues
                .entry(owner)
                .or_default()
                .dropped += dropped;
        }
        taken?;
    }
    for (_, owner, record) in records {
        all_taken &= deliver(&mut sink, owner, &record, &mut wire)?;
    }
    if !all_taken {
        sink.finish()?;
    }
    Ok(())
}

/// Registers the process-wide log sink, last-wins, and delivers everything buffered to it. Owning the vtable means replacing or clearing releases the previous registration deterministically.
#[buckminster_export]
fn log_sink_set(sink: &LogSinkVtable) -> Result<(), FfiError> {
    // replace(), not assignment, so the superseded proxy's release thunk (a C# callback) fires after the lock is gone (callback rule 4).
    let superseded = LOG_SINK
        .lock()
        .expect("log sink mutex poisoned")
        .replace(LogSinkProxy::from_vtable(*sink));
    drop(superseded);
    // Records logged with no sink registered may be any thread's.
    background_other_threads();
    Ok(())
}

/// Clears the log sink registration. Delivers nothing itself: the last delivery point is the preceding call's exit-drain. Records still buffered stay so until a new registration.
#[buckminster_export]
fn log_sink_clear() -> Result<(), FfiError> {
    // take() for the same rule-4 reason as log_sink_set.
    let removed = LOG_SINK.lock().expect("log sink mutex poisoned").take();
    drop(removed);
    Ok(())
}

/// Sets a per-category max level for the buffered channel, matched by segment-aware longest prefix; stderr is unaffected. Off silences; levels above the base threshold really deliver. The next globals-init clears all overrides.
#[buckminster_export]
fn log_category_level_set(category: &str, level_max: LogLevelFilter) -> Result<(), FfiError> {
    if !LIVE.load(Ordering::Relaxed) {
        return Err(FfiError::new(
            FfiCode::InvalidArgument,
            "no engine is alive (before the first Engine.Initialize, or between Engine.Shutdown and the next Engine.Initialize); category overrides are runtime tuning on a live pipeline",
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
    if !LIVE.load(Ordering::Relaxed) {
        // Same gate as the set export: recomputing max_level with no engine alive would be a silent side effect.
        return Err(FfiError::new(
            FfiCode::InvalidArgument,
            "no engine is alive (before the first Engine.Initialize, or between Engine.Shutdown and the next Engine.Initialize); category overrides are runtime tuning on a live pipeline",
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

/// The calling thread's JS stack, for the managed half of a log record's trace on web builds whose managed stack walker sees no frames (AOT-compiled code; src/core/cs/ManagedStackTrace.cs): written into `buf` as UTF-8 when it fits, returning its length in bytes: it was written when that is less than `buf`'s, and a caller whose buffer was short asks again with a bigger one. Taken in the calling thread's own JS context, which on a threaded build is a worker, where a JS call from C# would run on the page. Empty, returning 0, where there is no JS.
#[buckminster_export(ret_names(needed))]
fn log_js_stack(buf: &mut [u8]) -> u32 {
    #[cfg(target_os = "emscripten")]
    {
        unsafe extern "C" {
            // Evaluates JS in the calling thread's own context, returning its result as a C string in a buffer of that context's, valid until its next call there; null for a null result.
            fn emscripten_run_script_string(
                script: *const std::ffi::c_char,
            ) -> *const std::ffi::c_char;
        }
        // The innermost 10 frames JS keeps by default are the runtime's own interop frames, so the limit is lifted for this one capture and put back, since it is the whole context's. Emscripten's own script runner rather than a JS library of core's, which every wasm link of core, Rust's test binaries included, would have to carry.
        const SCRIPT: &std::ffi::CStr = c"(() => { const limit = Error.stackTraceLimit; Error.stackTraceLimit = 200; try { return new Error().stack ?? ''; } finally { Error.stackTraceLimit = limit; } })()";
        let result = unsafe { emscripten_run_script_string(SCRIPT.as_ptr()) };
        if result.is_null() {
            return 0;
        }
        let stack = unsafe { std::ffi::CStr::from_ptr(result) }.to_bytes();
        if stack.len() < buf.len() {
            buf[..stack.len()].copy_from_slice(stack);
        }
        stack.len() as u32
    }
    #[cfg(not(target_os = "emscripten"))]
    {
        let _ = buf;
        0
    }
}

/// Permanent test-only export: logs one Error from a joined worker thread, which must deliver with its native trace but no managed splice.
#[buckminster_export]
fn log_test_emit_off_thread(msg: &str) -> Result<(), FfiError> {
    let message = msg.to_string();
    std::thread::spawn(move || crate::probe::log_error_from_worker(&message))
        .join()
        .map_err(|_| FfiError::new(FfiCode::Panic, "off-thread log emitter panicked"))?;
    Ok(())
}

/// Permanent test-only export: why a native trace may have come back empty (a fresh capture, unpruned, and on Windows its symbolizer's state), for a test whose trace assertion failed. Written into `buf` as UTF-8 when it fits, returning its length in bytes, as log_js_stack.
#[buckminster_export(ret_names(needed))]
fn log_test_symbolizer_report(buf: &mut [u8]) -> u32 {
    let report = crate::symbolizer::report();
    if report.len() < buf.len() {
        buf[..report.len()].copy_from_slice(report.as_bytes());
    }
    report.len() as u32
}

/// Permanent test-only export: writes one serialized record straight to the registered sink, minus its final byte or with one trailing byte, proving a malformed record fails the C# decoder loudly and reaches the caller through CallbackError. Bypasses the drain loop, which only ever serializes whole records.
#[buckminster_export]
fn log_test_write_malformed(trailing_byte: bool) -> Result<(), FfiError> {
    // A copied vtable with no lock held across the call, as in drain_at_exit.
    let Some(mut sink) = LOG_SINK
        .lock()
        .expect("log sink mutex poisoned")
        .as_ref()
        .map(LogSinkProxy::vtable)
    else {
        return Err(FfiError::new(
            FfiCode::InvalidArgument,
            "log_test_write_malformed: no log sink is registered",
        ));
    };
    let record = BufferedRecord {
        level: log::Level::Info as i32,
        category: "buckminster_core::logging".to_string(),
        file: Cow::Borrowed(""),
        line: 0,
        tick: TICK.load(Ordering::Relaxed),
        time_micros: time_micros_now(),
        thread: crate::thread::current_thread_id(),
        call_id: 0,
        trace: None,
        message: "malformed record".to_string(),
    };
    let mut wire = Vec::new();
    serialize_record(&record, 0, "", &mut wire);
    if trailing_byte {
        wire.push(0);
    } else {
        wire.pop();
    }
    if !sink.write(&wire)? {
        sink.finish()?;
    }
    Ok(())
}

/// The C# logging entry point behind the `Log` facade, converging on the same emit_record path as Rust records.
#[buckminster_export]
fn log(level: LogLevel, category: &str, msg: &str, file: &str, line: u32) -> Result<(), FfiError> {
    if !LIVE.load(Ordering::Relaxed) {
        // Before the first configure even the stderr echo is dead (max_level defaults to Off); after a shutdown the record would buffer into the next cycle's sink.
        return Err(FfiError::new(
            FfiCode::InvalidArgument,
            "no engine is alive (before the first Engine.Initialize, or between Engine.Shutdown and the next Engine.Initialize); Engine.Initialize opens the log pipeline",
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
    // The macro path isn't used (it stamps its own callsite metadata), so the global max_level gate is re-applied explicitly.
    if log_level <= log::max_level() {
        emit_record(
            level.buckminster_raw(),
            category.to_string(),
            // Already rooted by C#'s PathMap; only a path outside its root can still carry backslashes.
            Cow::Owned(source_path(Cow::Borrowed(file)).into_owned()),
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

    #[buckminster_test_support::test]
    fn source_paths_are_slash_separated_on_every_target() {
        assert_eq!(
            source_path(Cow::Borrowed(r"core\rust\demesne.rs")),
            "core/rust/demesne.rs"
        );
        assert_eq!(
            source_path(Cow::Borrowed("core/rust/demesne.rs")),
            "core/rust/demesne.rs"
        );
    }

    #[buckminster_test_support::test]
    fn engine_source_paths_take_the_repo_root_and_rooted_paths_keep_theirs() {
        let rooted = |path: &str| engine_source_path(Cow::Borrowed(path)).into_owned();
        assert_eq!(rooted("core/rust/demesne.rs"), "./src/core/rust/demesne.rs");
        assert_eq!(
            rooted(r"core\rust\demesne.rs"),
            "./src/core/rust/demesne.rs"
        );
        for kept in [
            "/home/dev/.cargo/registry/src/index.crates.io-1/wgpu-core-25.0.0/src/lib.rs",
            "/rustc/0123abcd/library/std/src/panicking.rs",
            "C:/Users/dev/.cargo/registry/src/x/lib.rs",
            "",
        ] {
            assert_eq!(rooted(kept), kept);
        }
        assert_eq!(rooted(r"C:\Users\dev\lib.rs"), "C:/Users/dev/lib.rs");
        assert_eq!(rooted(r"\\server\share\lib.rs"), "//server/share/lib.rs");
    }

    // The paths an export's remap gives everything outside the workspace (tools/lib/cargodirs.py remap_flags) stay theirs, not the engine's; the workspace's own map to the relative form cargo already gives them.
    #[buckminster_test_support::test]
    fn engine_source_paths_keep_the_exports_remapped_paths() {
        for kept in [
            "/cargo/registry/src/index.crates.io-1/wgpu-core-25.0.0/src/lib.rs",
            "/cargo/git/checkouts/winit-1/5a82761/src/lib.rs",
            "/rust/library/std/src/panicking.rs",
            "/target/x86_64-unknown-linux-gnu/export/build/x/out/gen.rs",
            "/build/build/x/out/gen.rs",
        ] {
            assert_eq!(engine_source_path(Cow::Borrowed(kept)), kept);
        }
        assert_eq!(
            engine_source_path(Cow::Borrowed("core/rust/demesne.rs")),
            "./src/core/rust/demesne.rs"
        );
    }

    #[buckminster_test_support::test]
    fn override_matching_is_segment_aware() {
        assert!(override_applies("winit", "winit"));
        assert!(override_applies("winit", "winit::event_loop"));
        assert!(override_applies("game::ui", "game::ui::button"));
        assert!(!override_applies("winit", "winit_extras"));
        assert!(!override_applies("Render", "Renderer"));
        assert!(!override_applies("winit::event_loop", "winit"));
    }

    #[buckminster_test_support::test]
    fn once_macros_fire_exactly_once_per_site() {
        for _ in 0..3 {
            crate::warn_once!("repeat site");
        }
        for _ in 0..2 {
            crate::error_once!("error site");
        }
        // A distinct call site is a distinct latch, even with identical text.
        crate::error_once!("error site sibling");
        log.expect(log::Level::Warn, |record| record.target == module_path!());
        log.expect(log::Level::Error, |record| record.target == module_path!());
        log.expect(log::Level::Error, |record| record.target == module_path!());
        let seen: Vec<(log::Level, String)> = log
            .records()
            .into_iter()
            .map(|record| (record.level, record.message))
            .collect();
        assert_eq!(
            seen,
            vec![
                (log::Level::Warn, "repeat site".to_string()),
                (log::Level::Error, "error site".to_string()),
                (log::Level::Error, "error site sibling".to_string())
            ]
        );
    }

    // A real capture from this module, not a hand-invented fixture. Dev builds carry full debug info, so symbols resolve.
    #[cfg(not(target_os = "emscripten"))]
    fn capture_here() -> std::backtrace::Backtrace {
        std::backtrace::Backtrace::force_capture()
    }

    #[buckminster_test_support::test]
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

    #[buckminster_test_support::test]
    fn prune_stops_at_the_guard_and_keeps_continuation_lines() {
        // The frame/at line structure of a real std Backtrace Display, ending in a guarded export's rail frames.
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

    #[buckminster_test_support::test]
    fn symbol_path_drops_generic_arguments_and_keeps_qualified_selves() {
        assert_eq!(
            symbol_path(
                "std::thread::lifecycle::spawn_unchecked::<game::run::{closure#0}, ()>::{closure#1}"
            ),
            "std::thread::lifecycle::spawn_unchecked::{closure#1}"
        );
        assert_eq!(
            symbol_path(
                "<core::panic::AssertUnwindSafe<game::Wrapped<u8>> as core::ops::function::FnOnce<()>>::call_once"
            ),
            "<core::panic::AssertUnwindSafe as core::ops::function::FnOnce>::call_once"
        );
        assert_eq!(
            symbol_path("game::apply::<fn(u8) -> game::Out, game::Second>"),
            "game::apply"
        );
        assert_eq!(symbol_path("<unknown>"), "<unknown>");
        assert_eq!(
            symbol_path("buckminster_log::{{closure}}"),
            "buckminster_log::{{closure}}"
        );
    }

    #[buckminster_test_support::test]
    fn prune_judges_a_frames_module_by_its_path_not_its_generic_arguments() {
        // v0-mangled frames (coverage builds mangle v0), generic over logging's and panic machinery's types.
        let formatted = "   0: buckminster_core::logging::emit_record
   1: game::simulate::<buckminster_core::logging::LogLevel>
             at game/src/lib.rs:10:5
   2: game::step::<core::panicking::AssertKind>
   3: std::panicking::catch_unwind::do_call::<buckminster_core::ffi::guard::Probe>
   4: __rust_try
";
        let pruned = prune_trace(formatted, std::backtrace::BacktraceStatus::Captured);
        assert!(
            pruned.starts_with("   1: game::simulate::<"),
            "a user frame generic over logging's type leads: {pruned}"
        );
        assert!(
            pruned.contains("game::step"),
            "a user frame generic over a panic type is kept: {pruned}"
        );
        assert!(!pruned.contains("do_call"), "rails truncated: {pruned}");
    }

    #[buckminster_test_support::test]
    fn prune_strips_the_log_crates_trait_impl_frames() {
        // The log crate's own frames as an unoptimized build leaves them standing, the trait impl in qualified-self form.
        let formatted = "   0: buckminster_core::logging::emit_record
   1: <buckminster_core::logging::LoggerBuckminster as log::Log>::log
   2: <log::__private_api::GlobalLogger as log::Log>::log
   3: log::__private_api::log_impl
   4: game::simulate
";
        let pruned = prune_trace(formatted, std::backtrace::BacktraceStatus::Captured);
        assert_eq!(pruned, "   4: game::simulate");
    }

    #[buckminster_test_support::test]
    #[cfg(not(target_os = "emscripten"))]
    fn prune_stops_a_real_spawned_threads_capture_at_its_entry() {
        let trace = std::thread::spawn(capture_here)
            .join()
            .expect("the capturing thread ran");
        let pruned = prune_trace(&trace.to_string(), trace.status());
        assert!(
            pruned.contains("capture_here"),
            "the thread's own frame survives: {pruned}"
        );
        assert!(
            !pruned.contains("begin_short_backtrace") && !pruned.contains("spawn_unchecked"),
            "std's thread start is left out: {pruned}"
        );
    }

    #[buckminster_test_support::test]
    fn prune_stops_at_a_threads_entry() {
        // A spawned thread's capture as each symbolizer names std's entry marker: legacy and v0 mangling (coverage builds use v0), and an MSVC PDB's.
        for entry in [
            "std::sys::backtrace::__rust_begin_short_backtrace",
            "std::sys::backtrace::__rust_begin_short_backtrace::<game::spawn_worker::{closure#0}, ()>",
            "std::sys::backtrace::__rust_begin_short_backtrace<game::spawn_worker::closure_env$0,tuple$<> >",
        ] {
            let formatted = format!(
                "   0: buckminster_core::logging::emit_record
   1: game::worker_step
             at game/src/lib.rs:10:5
   2: game::spawn_worker::{{{{closure}}}}
   3: {entry}
   4: std::thread::lifecycle::spawn_unchecked::{{{{closure}}}}::{{{{closure}}}}
   5: <alloc::boxed::Box<F,A> as core::ops::function::FnOnce<Args>>::call_once
"
            );
            let pruned = prune_trace(&formatted, std::backtrace::BacktraceStatus::Captured);
            assert!(
                pruned.ends_with("   2: game::spawn_worker::{{closure}}"),
                "the thread's own frames are kept and std's thread start is not, for {entry}: {pruned}"
            );
            assert!(
                pruned.contains("game/src/lib.rs:10:5"),
                "continuation kept: {pruned}"
            );
        }
        // A thread whose only frames are logging's has nothing of its own to show, rather than std's thread start.
        let machinery_only = "   0: buckminster_core::logging::emit_record
   1: std::sys::backtrace::__rust_begin_short_backtrace
   2: std::thread::lifecycle::spawn_unchecked::{{closure}}::{{closure}}
";
        assert_eq!(
            prune_trace(machinery_only, std::backtrace::BacktraceStatus::Captured),
            ""
        );
    }

    #[buckminster_test_support::test]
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

    #[buckminster_test_support::test]
    fn panic_capture_stashes_location_and_pruned_trace() {
        install_panic_hook();
        let result = std::panic::catch_unwind(|| panic!("stash probe"));
        assert!(result.is_err());
        let capture = take_panic_capture().expect("the hook stashed a capture");
        assert!(
            capture.location.starts_with("./src/core/rust/logging.rs:"),
            "location names this file from the repo root, /-separated: {}",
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

    // A deferred GPU report has no call token, but the pump that logs it is still the call that delivers it.
    #[buckminster_test_support::test]
    fn a_record_is_its_calls_threads_even_unattributed_and_background_outside_any_call() {
        assert_eq!(record_owner(), OWNER_BACKGROUND);
        let code = crate::ffi::guard(|| {
            assert_eq!(record_owner(), crate::thread::current_thread_id());
            crate::ffi::unattributed(|| {
                assert_eq!(record_owner(), crate::thread::current_thread_id())
            });
            Ok(())
        });
        assert_eq!(code, FfiCode::Ok as i32);
        assert_eq!(record_owner(), OWNER_BACKGROUND);
    }

    fn queued(message: &str) -> BufferedRecord {
        BufferedRecord {
            level: LogLevel::Info as i32,
            category: String::new(),
            file: Cow::Borrowed(""),
            line: 0,
            tick: 0,
            time_micros: 0,
            thread: 0,
            call_id: 0,
            trace: None,
            message: message.to_string(),
        }
    }

    // What a drain on `thread` would take: each owner's messages and drop count.
    fn taken(buffer: &mut LogBuffer, thread: u64) -> Vec<(u64, Vec<String>, u64)> {
        buffer
            .take(thread)
            .into_iter()
            .map(|(owner, queue)| {
                let messages = queue.records.into_iter().map(|(_, r)| r.message).collect();
                (owner, messages, queue.dropped)
            })
            .collect()
    }

    fn strings(messages: &[&str]) -> Vec<String> {
        messages.iter().map(|message| message.to_string()).collect()
    }

    #[buckminster_test_support::test]
    fn a_threads_take_leaves_other_threads_records_and_capacity_is_per_owner() {
        let mut buffer = LogBuffer {
            queues: BTreeMap::new(),
            sequence: 0,
        };
        buffer.push(1, queued("one"), 2);
        for message in ["two a", "two b", "two c"] {
            buffer.push(2, queued(message), 2);
        }
        buffer.push(OWNER_BACKGROUND, queued("driver"), 2);
        assert_eq!(
            taken(&mut buffer, 1),
            [
                (OWNER_BACKGROUND, strings(&["driver"]), 0),
                (1, strings(&["one"]), 0)
            ]
        );
        assert_eq!(
            taken(&mut buffer, 2),
            [(2, strings(&["two b", "two c"]), 1)]
        );
        assert!(taken(&mut buffer, 1).is_empty());
    }

    #[buckminster_test_support::test]
    fn backgrounding_other_threads_merges_in_logging_order_and_keeps_ones_own() {
        let mut buffer = LogBuffer {
            queues: BTreeMap::new(),
            sequence: 0,
        };
        buffer.push(3, queued("a"), 1);
        buffer.push(1, queued("own"), 1);
        buffer.push(2, queued("dropped"), 1);
        buffer.push(OWNER_BACKGROUND, queued("b"), 1);
        buffer.push(2, queued("c"), 1);
        buffer.background_all_but(1);
        assert_eq!(
            taken(&mut buffer, 1),
            [
                (OWNER_BACKGROUND, strings(&["a", "b", "c"]), 1),
                (1, strings(&["own"]), 0)
            ]
        );
    }

    // The only test touching the global override state: nothing else here reads it (configure never runs), and it restores emptiness on exit.
    #[buckminster_test_support::test]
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

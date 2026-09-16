using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Buckminster.Ffi;

namespace Buckminster;

// C#'s one point of access for logging: every record round-trips through the Rust core (buckminster_log), so C# and Rust records share one buffer, one ordering, one set of thresholds, one stderr echo, and one delivery path to the engine's log sink. A record emitted here is delivered to the log sink synchronously, by this very call's exit-drain -- causal stacks preserved. Logging is process-scoped, hence static. Calling before any engine has been created is a loud error, not silence.
//
// The caller-info attributes stamp each record's site for free at compile time (file paths are repo-relative via the PathMap build setting, matching Rust's file!()). Category defaults to "cs" -- C# has no compile-time module path to mirror Rust's default target.
[StackTraceHidden]
public static class Log
{
    public static void Error(string message, string? category = null, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        Emit(LogLevel.Error, message, category, file, line);
    }

    public static void Warn(string message, string? category = null, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        Emit(LogLevel.Warn, message, category, file, line);
    }

    public static void Info(string message, string? category = null, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        Emit(LogLevel.Info, message, category, file, line);
    }

    public static void Debug(string message, string? category = null, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        Emit(LogLevel.Debug, message, category, file, line);
    }

    public static void Trace(string message, string? category = null, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        Emit(LogLevel.Trace, message, category, file, line);
    }

    // The "just log this exception" call: Error level, full ToString -- type, message, stack trace, inner exceptions.
    public static void Ex(Exception exception, string? category = null, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        Emit(LogLevel.Error, exception.ToString(), category, file, line);
    }

    // One latch per (call site, key): the compiler-filled site alone for the plain "warn once ever here" case, plus the optional key for once-per-thing-from-one-site (a resource id, an event type id). The parameter order matches the plain siblings (message, category, ...) so a positional second argument means the same thing on every Log method; the key rides third. Cleared by Engine.Initialize -- latch lifetime is the engine cycle.
    private static readonly ConcurrentDictionary<(string File, int Line, object? Key), byte> onceLatches = new ConcurrentDictionary<(string, int, object?), byte>();

    // Logs at Warn the first time this call site (and key) is hit in the current engine cycle; returns whether it fired, so callers can route the repeat case elsewhere (a quieter level, a counter) instead of losing it.
    public static bool WarnOnce(string message, string? category = null, object? key = null, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        if (!onceLatches.TryAdd((file, line, key), 0))
        {
            return false;
        }
        Emit(LogLevel.Warn, message, category, file, line);
        return true;
    }

    public static bool ErrorOnce(string message, string? category = null, object? key = null, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        if (!onceLatches.TryAdd((file, line, key), 0))
        {
            return false;
        }
        Emit(LogLevel.Error, message, category, file, line);
        return true;
    }

    internal static void ResetOnceLatches()
    {
        onceLatches.Clear();
    }

    // Per-category runtime max level for the buffered channel (the stderr echo keeps its own threshold). Segment-aware longest-prefix matching: "winit" governs "winit" and "winit::event_loop", never "winit_extras", and a longer key wins, so a subcategory can open up inside a quieted parent. Off silences the category; levels above the engine config's base threshold really deliver. Runtime tuning within one engine cycle -- the next Initialize starts clean.
    public static void CategoryLevelSet(string category, LogLevelFilter levelMax)
    {
        Native.LogCategoryLevelSet(category, levelMax);
    }

    // Removes every per-category override, returning the buffered channel to its base threshold alone.
    public static void CategoryLevelsClear()
    {
        Native.LogCategoryLevelsClear();
    }

    private static void Emit(LogLevel level, string message, string? category, string file, int line)
    {
        // FfiCall rethrows a throwing log sink's exception right here -- at the causal call site, which is the point of exit-drain delivery.
        Native.Log(level, category ?? "cs", message, file, (uint)line);
    }
}

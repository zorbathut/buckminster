using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Buckminster.Ffi;

namespace Buckminster;

// C#'s logging entry point. Records round-trip through the Rust core, so both languages share one path, threshold set and per-thread ordering. The sink receives the record synchronously, on this thread, before this call returns; only a record logged from inside the sink waits, for this thread's next engine call. Calling while no engine is alive (before the first Initialize or after a Shutdown) is a loud error.
//
// Caller-info stamps the site at compile time, repo-relative via PathMap. Category defaults to "cs", since C# has no module path.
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

    // Logs at Error with the full ToString: type, message, stack trace, inner exceptions.
    public static void Ex(Exception exception, string? category = null, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        Emit(LogLevel.Error, exception.ToString(), category, file, line);
    }

    // One latch per (call site, key); the optional key gives once per thing from one site. The key rides third so a positional second argument means category on every Log method. Engine.Initialize clears the latches.
    private static readonly ConcurrentDictionary<(string File, int Line, object? Key), byte> onceLatches = new ConcurrentDictionary<(string, int, object?), byte>();

    // Logs at Warn once per call site (and key) per engine cycle. Returns whether it fired, so callers can route repeats elsewhere.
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

    // Per-category max level for the buffered channel, by segment-aware longest prefix: "winit" governs "winit::event_loop" but not "winit_extras", so a subcategory can open up inside a quieted parent. Off silences; levels above the base threshold really deliver. The next Initialize clears all overrides.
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
        // FfiCall rethrows a throwing sink's exception here, at the causal call site.
        Native.Log(level, category ?? "cs", message, file, (uint)line);
    }
}

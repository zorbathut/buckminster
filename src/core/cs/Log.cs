using System;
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

    private static void Emit(LogLevel level, string message, string? category, string file, int line)
    {
        // FfiCall rethrows a throwing log sink's exception right here -- at the causal call site, which is the point of exit-drain delivery.
        Native.Log(level, category ?? "cs", message, file, (uint)line);
    }
}

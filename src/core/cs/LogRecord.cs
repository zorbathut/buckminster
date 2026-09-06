using System;

namespace Buckminster;

/// <summary>One delivered log record: severity and message plus the site and context the engine stamps at emit -- category (the log target: Rust module path or the C# caller's category), source file and line (""/0 when unknown; repo-relative paths), the engine tick, a process-relative microsecond timestamp (wall-clock time is not recoverable), the emitting thread's engine-assigned id (comparable only to other Buckminster records), and the stacktrace when one was captured.</summary>
public readonly struct LogRecord
{
    public LogLevel Level { get; }
    public string Category { get; }
    public string Message { get; }
    public string File { get; }
    public int Line { get; }
    public ulong Tick { get; }
    public ulong TimeMicros { get; }
    public ulong ThreadId { get; }
    public string? Trace { get; }

    internal LogRecord(LogLevel level, string category, string message, string file, int line, ulong tick, ulong timeMicros, ulong threadId, string? trace)
    {
        Level = level;
        Category = category;
        Message = message;
        File = file;
        Line = line;
        Tick = tick;
        TimeMicros = timeMicros;
        ThreadId = threadId;
        Trace = trace;
    }

    /// <summary>The standard one-line rendering (site fields included when known); the multi-line Trace is deliberately excluded -- a sink that wants it prints it separately.</summary>
    public string Format()
    {
        if (File.Length == 0)
        {
            // Category stays even when the site is unknown -- the records with no file (like the engine's own drop report) are the ones whose provenance most needs stating.
            return $"[{Level}] {Category} {Message}";
        }
        return $"[{Level}] {Category} {File}:{Line} {Message}";
    }
}

using System;

namespace Buckminster;

/// <summary>One delivered log record. Category is the log target (Rust module path or the C# caller's category); File is the source path in one form for both languages, such as ./src/core/cs/Engine.cs, ./src/core/rust/demesne.rs or a game project's ./File.cs (ARCHITECTURE.md "Logging"); Tick is the engine tick at emit. File and Line are ""/0 when unknown; TimeMicros is process-relative (wall-clock time is not recoverable); ThreadId is engine-assigned and comparable only to other Buckminster records; IsBackground is true for a record no engine call of the thread the sink runs on logged (a graphics driver's thread's, or another thread's leftovers at Initialize and Shutdown), so a parallel test harness can tell it isn't the current test's; Trace is null unless captured.</summary>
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
    public bool IsBackground { get; }
    public string? Trace { get; }

    internal LogRecord(LogLevel level, string category, string message, string file, int line, ulong tick, ulong timeMicros, ulong threadId, bool isBackground, string? trace)
    {
        Level = level;
        Category = category;
        Message = message;
        File = file;
        Line = line;
        Tick = tick;
        TimeMicros = timeMicros;
        ThreadId = threadId;
        IsBackground = isBackground;
        Trace = trace;
    }

    /// <summary>The standard one-line rendering, with the site when known. Trace is excluded; a sink that wants it prints it separately.</summary>
    public string Format()
    {
        if (File.Length == 0)
        {
            // Category stays: records with no file (like the engine's drop report) are the ones whose provenance most needs stating.
            return $"[{Level}] {Category} {Message}";
        }
        return $"[{Level}] {Category} {File}:{Line} {Message}";
    }
}

using System;
using System.Collections.Generic;

namespace Buckminster.Tests;

// Per-test globals cycle: Initialize in the constructor, Shutdown on dispose. Initialize/Shutdown cyclability (pinned by EngineGlobalsTests) is what makes per-test cycles safe, and NUnit runs each suite sequentially (no [Parallelizable] anywhere), so cycles never overlap WITHIN a runner -- but the per-module test runners are separate processes that dotnet test may run concurrently, so machine-shared state (files, ports, displays) is off-limits in tests; process-local engine globals are fine. The defaults are principled absences: null sink = written-down discard, null modules = none, null config = the test-standard config (stderr echo off -- the echo channel is verified by eye via the desktop host -- and stacktrace capture off: the corpus must not pay per-Error capture and first-symbolization costs; suites that assert traces opt in through their own config).
public sealed class EngineScope : IDisposable
{
    public EngineScope(Action<LogRecord>? logSink = null, IReadOnlyList<IModule>? modules = null, EngineConfig? config = null)
    {
        Engine.Initialize(config ?? new EngineConfig { LogLevelMax = LogLevelFilter.Trace, LogBufferCapacity = 1024, LogStderrLevelMax = LogLevelFilter.Off, LogStacktraceLevelMax = LogLevelFilter.Off }, logSink ?? (record => { }), modules ?? Array.Empty<IModule>());
    }

    public void Dispose()
    {
        Engine.Shutdown();
    }
}

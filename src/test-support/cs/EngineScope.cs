using System;
using System.Collections.Generic;

namespace Buckminster.Tests;

// Per-test globals cycle: Initialize on construction, Shutdown on dispose. Cycles never overlap within a runner (NUnit runs suites sequentially; no [Parallelizable] anywhere), but the per-module test runners are separate processes dotnet test may run concurrently, so machine-shared state (files, ports, displays) is off-limits in tests. Null defaults: a discarding sink, no modules, and ConfigTest.
public sealed class EngineScope : IDisposable
{
    // The test-standard config: stderr echo off (verified by eye via the desktop host) and stacktrace capture off (the corpus must not pay capture and symbolization costs). A suite that needs other settings derives from it with `with`.
    public static readonly EngineConfig ConfigTest = new EngineConfig { LogLevelMax = LogLevelFilter.Trace, LogBufferCapacity = 1024, LogStderrLevelMax = LogLevelFilter.Off, LogStacktraceLevelMax = LogLevelFilter.Off };

    public EngineScope(Action<LogRecord>? logSink = null, IReadOnlyList<IModule>? modules = null, EngineConfig? config = null)
    {
        Engine.Initialize(config ?? ConfigTest, logSink ?? (record => { }), modules ?? Array.Empty<IModule>());
    }

    public void Dispose()
    {
        Engine.Shutdown();
    }
}

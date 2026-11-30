using System;
using System.Collections.Generic;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using NUnit.Framework.Internal;

namespace Buckminster.Tests;

// Per-test globals cycle: Initialize on construction, Shutdown on dispose. Cycles never overlap within a runner (NUnit runs suites sequentially; no [Parallelizable] anywhere), but the per-module test runners are separate processes dotnet test may run concurrently, so machine-shared state (files, ports, displays) is off-limits in tests. Null defaults: the strict sink, no modules, and ConfigTest.
//
// The strict sink fails the test on any Error or Warn record and lets Info and below pass; a test that logs Error or Warn deliberately passes its own sink. In the body it throws at the emitting call, for the causal stack. Dispose also records every such record it saw as a failed assertion on the current NUnit result, because a throw can be lost on the way out (a raw export call returns it as a code, FfiCall nests it under the body's own failure) and because throwing from Dispose would mask the exception already unwinding through the using. During Shutdown it only collects: a throw there would also abort the module shutdown walk.
public sealed class EngineScope : IDisposable
{
    // The test-standard config: stderr echo off (verified by eye via the desktop host) and stacktrace capture off (the corpus must not pay capture and symbolization costs). A suite that needs other settings derives from it with `with`.
    public static readonly EngineConfig ConfigTest = new EngineConfig { LogLevelMax = LogLevelFilter.Trace, LogBufferCapacity = 1024, LogStderrLevelMax = LogLevelFilter.Off, LogStacktraceLevelMax = LogLevelFilter.Off };

    private enum Phase
    {
        Initializing,
        Body,
        Disposing,
    }

    // Volatile because drains on other threads (concurrent demesnes) read it.
    private volatile Phase phase = Phase.Initializing;
    // Locked for the same reason. Initialize's residue goes to its own list, since it fails the construction rather than the test body.
    private readonly List<LogRecord> failures = new List<LogRecord>();
    private readonly List<LogRecord> residue = new List<LogRecord>();

    public EngineScope(Action<LogRecord>? logSink = null, IReadOnlyList<IModule>? modules = null, EngineConfig? config = null)
    {
        Engine.Initialize(config ?? ConfigTest, logSink ?? SinkStrict, modules ?? Array.Empty<IModule>());
        if (residue.Count > 0)
        {
            // Collected rather than thrown one at a time, so N leaked records fail this one construction instead of the next N.
            Engine.Shutdown();
            List<string> lines = residue.ConvertAll(record => record.Format());
            throw new AssertionException($"{residue.Count} Error or Warn record(s) logged while no engine was alive reached EngineScope's strict sink at Initialize; they were most likely emitted by an earlier test:\n{string.Join("\n", lines)}");
        }
        phase = Phase.Body;
    }

    public void Dispose()
    {
        phase = Phase.Disposing;
        try
        {
            Engine.Shutdown();
        }
        finally
        {
            List<LogRecord> seen;
            lock (failures)
            {
                seen = new List<LogRecord>(failures);
                failures.Clear();
            }
            foreach (LogRecord record in seen)
            {
                string message = Describe(record);
                // NUnit's own Assert.Fail recording path, minus the throw: the result fails without replacing whatever is unwinding.
                TestExecutionContext.CurrentContext.CurrentResult.RecordAssertion(AssertionStatus.Failed, message, record.Trace);
                // The runner's summary shows only the primary failure when it is a failed Assert, so the record also goes to the console.
                TestContext.Error.WriteLine(message);
            }
        }
    }

    private void SinkStrict(LogRecord record)
    {
        if (record.Level != LogLevel.Error && record.Level != LogLevel.Warn)
        {
            return;
        }
        if (phase == Phase.Initializing)
        {
            lock (failures)
            {
                residue.Add(record);
            }
            return;
        }
        lock (failures)
        {
            failures.Add(record);
        }
        if (phase == Phase.Body)
        {
            throw new AssertionException(Describe(record));
        }
    }

    private static string Describe(LogRecord record)
    {
        return $"{record.Level} record reached EngineScope's strict sink (a test that logs Error or Warn deliberately passes its own sink): {record.Format()}";
    }
}

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using NUnit.Framework.Internal;

namespace Buckminster.Tests;

// Per-test globals cycle: Initialize on construction, Shutdown on dispose, and the one way C# tests call Engine.Initialize (a check rule in tools/lib/conventions.py bans it elsewhere in test code; the raw-FFI globals tests drive buckminster_globals_init directly). Cycles never overlap within a runner (NUnit runs suites sequentially; no [Parallelizable] anywhere), but the per-module test runners are separate processes dotnet test may run concurrently, so machine-shared state (files, ports, displays) is off-limits in tests. Null defaults: no modules, ConfigTest, and no observer.
//
// The strict sink fails the test on any Error or Warn record the test didn't declare with Expect, and lets Info and below pass. In the body it throws at the emitting call, for the causal stack. Dispose also records every such record it saw, and every unmet expectation, as a failed assertion on the current NUnit result, because a throw can be lost on the way out (a raw export call returns it as a code, FfiCall nests it under the body's own failure) and because throwing from Dispose would mask the exception already unwinding through the using. During Shutdown it only collects: a throw there would also abort the module shutdown walk.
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

    private sealed class Expectation
    {
        public readonly LogLevel Level;
        public readonly Func<LogRecord, bool> Match;
        public readonly string DeclaredAt;
        public bool Met;

        public Expectation(LogLevel level, Func<LogRecord, bool> match, string declaredAt)
        {
            Level = level;
            Match = match;
            DeclaredAt = declaredAt;
        }
    }

    // False only for CreateSinkRaw scopes, whose sink is the caller's own.
    private readonly bool strict;
    private readonly Action<LogRecord>? observe;
    // Volatile because drains on other threads (concurrent demesnes) read it.
    private volatile Phase phase = Phase.Initializing;
    private bool disposed;
    // Guards the three lists below, for the same reason. Initialize's residue goes to its own list, since it fails the construction rather than the test body.
    private readonly object gate = new object();
    private readonly List<LogRecord> failures = new List<LogRecord>();
    private readonly List<LogRecord> residue = new List<LogRecord>();
    private readonly List<Expectation> expectations = new List<Expectation>();

    // An observer sees every record that reaches the sink, at every level, after the strict check has classified it; an exception it throws propagates like a sink exception.
    public EngineScope(IReadOnlyList<IModule>? modules = null, EngineConfig? config = null, Action<LogRecord>? observe = null)
    {
        strict = true;
        this.observe = observe;
        EngineConfig effective = config ?? ConfigTest;
        if (effective.LogLevelMax == LogLevelFilter.Error || effective.LogLevelMax == LogLevelFilter.Off)
        {
            // The buffer threshold filters before the sink, so a quieter one would switch the checking off unannounced. Undeclared values pass through to the native config validation.
            throw new ArgumentOutOfRangeException(nameof(config), effective.LogLevelMax, "EngineScope's LogLevelMax must admit Warn; a threshold of Error or Off would hide records from the strict sink");
        }
        Engine.Initialize(effective, SinkStrict, modules ?? Array.Empty<IModule>());
        if (residue.Count > 0)
        {
            // Collected rather than thrown one at a time, so N leaked records fail this one construction instead of the next N.
            Engine.Shutdown();
            List<string> lines = residue.ConvertAll(record => record.Format());
            throw new AssertionException($"{residue.Count} Error or Warn record(s) logged while no engine was alive reached EngineScope's strict sink at Initialize. The current test emitted them outside any EngineScope: before its scope opened, or, when this fails in EngineScopeAfterEachTest's cycle, after its scopes closed:\n{string.Join("\n", lines)}");
        }
        phase = Phase.Body;
    }

    private EngineScope(Action<LogRecord> logSink, EngineConfig config)
    {
        strict = false;
        Engine.Initialize(config, logSink, Array.Empty<IModule>());
        phase = Phase.Body;
    }

    // No checking at all: for tests whose subject is the sink itself (a throwing sink, residue rejection, records drained between cycles). A check rule in tools/lib/conventions.py limits it to an allowlist of named tests.
    public static EngineScope CreateSinkRaw(Action<LogRecord> logSink, EngineConfig? config = null)
    {
        return new EngineScope(logSink, config ?? ConfigTest);
    }

    // Declares one Warn or Error record this test emits deliberately. Each arriving record consumes the first-declared unmet expectation it satisfies, so declare before the emitting call; one expectation absorbs one record, from now through Shutdown. Prefer matching on level plus category or file, and use the message only where those are ambiguous. Unmet expectations fail the test at Dispose.
    public void Expect(LogLevel level, Func<LogRecord, bool> match, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        if (level != LogLevel.Error && level != LogLevel.Warn)
        {
            throw new ArgumentOutOfRangeException(nameof(level), level, "Expect takes Warn or Error; records below Warn never fail a test, so there is nothing to declare");
        }
        if (!strict)
        {
            throw new InvalidOperationException("a CreateSinkRaw scope checks nothing, so it has nothing to expect");
        }
        lock (gate)
        {
            expectations.Add(new Expectation(level, match, $"{file}:{line}"));
        }
    }

    // One MainLoop iterate with the given elapsed time instead of the wall clock: deterministic frame stepping for code outside the engine assemblies, which can't reach MainLoop's internal seam.
    public void IterateWithElapsed(double elapsedSeconds)
    {
        if (phase != Phase.Body)
        {
            throw new InvalidOperationException($"IterateWithElapsed on a scope in its {phase} phase; it steps this scope's engine, so only between construction and Dispose");
        }
        MainLoop.IterateWithElapsed(elapsedSeconds);
    }

    public void Dispose()
    {
        // Idempotent, so a test can end the cycle early and still hold the scope in a using.
        if (disposed)
        {
            return;
        }
        disposed = true;
        phase = Phase.Disposing;
        try
        {
            Engine.Shutdown();
        }
        finally
        {
            List<(string Message, string? Trace)> reports = new List<(string, string?)>();
            lock (gate)
            {
                foreach (LogRecord record in failures)
                {
                    reports.Add((Describe(record), record.Trace));
                }
                foreach (Expectation expectation in expectations)
                {
                    if (!expectation.Met)
                    {
                        reports.Add(($"no {expectation.Level} record matched the EngineScope expectation declared at {expectation.DeclaredAt}", null));
                    }
                }
                failures.Clear();
                expectations.Clear();
            }
            foreach ((string message, string? trace) in reports)
            {
                // NUnit's own Assert.Fail recording path, minus the throw: the result fails without replacing whatever is unwinding.
                TestExecutionContext.CurrentContext.CurrentResult.RecordAssertion(AssertionStatus.Failed, message, trace);
                // The runner's summary shows only the primary failure when it is a failed Assert, so each failure also goes to the console.
                TestContext.Error.WriteLine(message);
            }
        }
    }

    private void SinkStrict(LogRecord record)
    {
        bool unexpected = false;
        if (record.Level == LogLevel.Error || record.Level == LogLevel.Warn)
        {
            lock (gate)
            {
                if (phase == Phase.Initializing)
                {
                    residue.Add(record);
                }
                else if (!Consume(record))
                {
                    failures.Add(record);
                    unexpected = true;
                }
            }
        }
        observe?.Invoke(record);
        if (unexpected && phase == Phase.Body)
        {
            throw new AssertionException(Describe(record));
        }
    }

    // Caller holds gate.
    private bool Consume(LogRecord record)
    {
        foreach (Expectation expectation in expectations)
        {
            if (!expectation.Met && expectation.Level == record.Level && expectation.Match(record))
            {
                expectation.Met = true;
                return true;
            }
        }
        return false;
    }

    private static string Describe(LogRecord record)
    {
        return $"{record.Level} record reached EngineScope's strict sink (a test that logs Error or Warn deliberately declares it with scope.Expect): {record.Format()}";
    }
}

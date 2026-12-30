using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using NUnit.Framework.Internal;

namespace Buckminster.Tests;

/// <summary>Fails each test that logs an Error or Warn it didn't declare, for tests that run in parallel on one engine: hand <see cref="Sink"/> to that engine's <c>Engine.Initialize</c>, and put <c>[assembly: LogFailures]</c> on the test assembly. A suite whose tests each open an engine of their own uses EngineScope instead.</summary>
// The sink throws, to stop the test where it went wrong. That isn't enough, since the code under test may catch it, and nor is recording the failure on NUnit's current result there and then, since NUnit runs an assertion's delegate (Assert.Catch, Throws) under a result it throws away. So the sink keeps each record under its test, and the attribute reports them at the test's end.
public static class LogFailures
{
    private const string NoTest = "no test";
    // The runner's own for a run with failed tests.
    private const int ExitCode = 2;

    // Statics, since a process holds one engine at a time and so one sink. Tests run on many threads, so the gate guards both.
    private static readonly object gate = new object();
    // What each running test declared and logged, by its id.
    private static readonly Dictionary<string, LogExpectations> byTest = new Dictionary<string, LogExpectations>();
    // Failures no running test logged, with the test they came from where NUnit knows it: a task that outlived its test, a thread started with its execution context suppressed, a one-time setup, or no engine call at all (LogRecord.IsBackground). The next test to end reports them, since a [OneTimeTearDown] that throws leaves `dotnet test` green (and so does that test, if [Retry] runs it again, though it still prints them). What is left when the process exits, because it came after the last test or because the assembly lacks [LogFailures], fails the run then (ReportAtExit).
    private static readonly List<(LogRecord Record, string? Origin)> strays = new List<(LogRecord, string?)>();

    static LogFailures()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => ReportAtExit();
    }

    /// <summary>The engine's log sink. Throws on an Error or Warn the test it belongs to didn't declare, at the call that logged it, and fails that test even if the exception is caught. The test is the one on whose thread the record was logged, or which awaited or started that thread's work. An Error or Warn no running test logged fails the next test to end, and says so; after the last one, it fails the run with an exit code of its own.</summary>
    public static void Sink(LogRecord record)
    {
        if (!LogExpectations.Fails(record.Level))
        {
            return;
        }
        // The engine calls the sink on the thread that logged, and NUnit's context follows a test across its awaits and onto the threads it starts.
        ITest? test = record.IsBackground ? null : CurrentTest();
        lock (gate)
        {
            if (test == null || !byTest.TryGetValue(test.Id, out LogExpectations? own))
            {
                strays.Add((record, test?.FullName));
            }
            else if (own.Consume(record))
            {
                return;
            }
        }
        // A background record isn't this thread's doing, so nothing here should stop for it.
        if (!record.IsBackground)
        {
            throw new AssertionException(Describe(record));
        }
    }

    /// <summary>Declares one Warn or Error record the current test logs deliberately, from now until its end. Each arriving record of the test's meets the first-declared unmet expectation it satisfies, so declare before the call that logs; one expectation absorbs one record, and one left unmet fails the test. A match only looks at the record: while it runs, no other test can log an Error. Prefer matching on level plus category or file, and use the message only where those are ambiguous.</summary>
    public static void Expect(LogLevel level, Func<LogRecord, bool> match, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        ITest? test = CurrentTest();
        lock (gate)
        {
            if (test == null || !byTest.TryGetValue(test.Id, out LogExpectations? own))
            {
                throw new InvalidOperationException("LogFailures.Expect outside a running test, or in an assembly without [assembly: LogFailures], which is what tells it a test is running");
            }
            own.Add(level, match, file, line);
        }
    }

    internal static void TestStarted(ITest test)
    {
        lock (gate)
        {
            byTest.Add(test.Id, new LogExpectations());
        }
    }

    internal static void TestEnded(ITest test)
    {
        List<(string Message, string? Trace)> reports = new List<(string, string?)>();
        lock (gate)
        {
            if (!byTest.Remove(test.Id, out LogExpectations? own))
            {
                throw new InvalidOperationException($"{test.FullName} ended without having started");
            }
            foreach (LogRecord record in own.Undeclared)
            {
                reports.Add((Describe(record), record.Trace));
            }
            foreach (string unmet in own.Unmet())
            {
                reports.Add((unmet, null));
            }
            foreach ((LogRecord record, string? origin) in strays)
            {
                reports.Add(($"not logged by this test, only found at its end (from {origin ?? NoTest}): {record.Format()}", record.Trace));
            }
            strays.Clear();
        }
        TestFailures.Record(true, reports);
    }

    // The one way left to fail the run: an exit code of its own, which `dotnet test` passes on, and the process's own stderr, since NUnit's console capture is over.
    private static void ReportAtExit()
    {
        lock (gate)
        {
            if (strays.Count == 0)
            {
                return;
            }
            using StreamWriter stderr = new StreamWriter(Console.OpenStandardError());
            foreach ((LogRecord record, string? origin) in strays)
            {
                stderr.WriteLine($"logged with no test left to fail for it, after the last one or in an assembly without [assembly: LogFailures] (from {origin ?? NoTest}): {record.Format()}");
            }
            Environment.ExitCode = ExitCode;
        }
    }

    // The test whose code is running here. NUnit makes up a context, and a test, for a thread it knows none for.
    private static ITest? CurrentTest()
    {
        TestExecutionContext context = TestExecutionContext.CurrentContext;
        return context is TestExecutionContext.AdhocContext ? null : context.CurrentTest;
    }

    private static string Describe(LogRecord record)
    {
        return $"{record.Level} record reached LogFailures (a test that logs Error or Warn deliberately declares it with LogFailures.Expect): {record.Format()}";
    }
}

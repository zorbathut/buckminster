using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection;
using System.Text;
using NUnit.Framework.Api;
using NUnit.Framework.Interfaces;
using NUnit.Framework.Internal;

namespace Buckminster.Tests;

// The in-host test runner for the wasm targets: the real NUnit engine (NUnitTestAssemblyRunner, inside nunit.framework) in-process, so the wasm cells get `dotnet test` semantics. RunOnMainThread (synchronous work items) and SynchronousEvents (inline listener events; the EventPump thread's Thread.Start throws on wasm) make it single-thread-safe.
//
// Known hazards, all loud: a genuinely async test (one that yields to the JS event loop) deadlocks under RunOnMainThread and is killed by the harness timeouts (tools/test-all.py for node, the CDP driver for the browser); [RequiresThread]/apartment tests throw PlatformNotSupportedException. Ceiling: the browser main thread is blocked for the whole run and the CDP driver's per-command timeout is 30s (wasmbrowser.py _ChromePipe.command), so a suite over ~30s of wasm execution fails the web cell; the escalation is per-fixture JSExport calls chained via setTimeout.
public static class RunnerWasm
{
    // Trimming would silently shrink the suite, so callers must root the test assembly (WasmHost.props sets TrimmerRootAssembly) and acknowledge with a suppression.
    [RequiresUnreferencedCode("NUnit discovery reflects over the whole test assembly; the caller must root it against trimming (TrimmerRootAssembly)")]
    public static (int Failures, string Report) Run(Assembly assembly)
    {
        NUnitTestAssemblyRunner runner = new NUnitTestAssemblyRunner(new DefaultTestAssemblyBuilder());
        Dictionary<string, object> settings = new Dictionary<string, object>
        {
            { NUnit.FrameworkPackageSettings.RunOnMainThread, true },
            { NUnit.FrameworkPackageSettings.SynchronousEvents, true },
        };
        // assembly.Location is empty on wasm (bundled assemblies aren't files), but NUnit 4.6 falls back to the assembly name.
        ITest loaded = runner.Load(assembly, settings);
        if (loaded.RunState != RunState.Runnable)
        {
            // Discovery failures don't throw: DefaultTestAssemblyBuilder returns an invalid suite with the exception text in the skip reason.
            object? reason = loaded.Properties.Get(PropertyNames.SkipReason);
            throw new InvalidOperationException($"NUnit test discovery failed for {assembly.GetName().Name} ({loaded.RunState}): {reason ?? "(no reason recorded)"}");
        }
        int expected = runner.CountTestCases(TestFilter.Empty);
        if (expected == 0)
        {
            // Zero tests means the sources didn't reach this assembly (broken source links, glob drift); success would be a silent shrink.
            throw new InvalidOperationException($"NUnit found no tests in {assembly.GetName().Name} -- the test sources didn't make it into this assembly.");
        }
        // NUnit redirects Console into per-test capture during the run; grab the real writer so progress streams past it. A wasm trap (the suite deliberately pokes panic/FFI machinery) kills everything with no C# catch, leaving the streamed START line as the only attribution of which test died. Node only: the browser driver reads just the DOM.
        TextWriter realOut = Console.Out;
        Listener listener = new Listener(realOut);
        ITestResult result = runner.Run(listener, TestFilter.Empty);
        StringBuilder report = listener.Report;
        int failures = result.FailCount;
        if (result.TotalCount != expected)
        {
            // TotalCount sums all five result buckets, so a shortfall means cases were silently dropped.
            failures += 1;
            report.AppendLine($"CROSS-CHECK FAILED: executed {result.TotalCount} cases but discovery counted {expected} -- some tests were silently dropped.");
        }
        if (failures == 0 && result.ResultState.Status == TestStatus.Failed)
        {
            // A suite-level failure with no failing cases (e.g. a throwing [OneTimeTearDown]) would otherwise vanish, since the listener reports only leaf cases. Native dotnet test is green on this shape; here loud beats parity.
            failures += 1;
            report.AppendLine($"SUITE-LEVEL FAILURE: {result.Message}");
        }
        report.AppendLine($"total: {result.TotalCount}, passed: {result.PassCount}, failed: {result.FailCount}, skipped: {result.SkipCount}, inconclusive: {result.InconclusiveCount}, warnings: {result.WarningCount}");
        return (failures, report.ToString());
    }

    // Skips and inconclusives get named lines, not just counts, so an [Ignore]d test stays visible.
    private class Listener : ITestListener
    {
        public readonly StringBuilder Report = new StringBuilder();
        private readonly TextWriter realOut;

        public Listener(TextWriter realOut)
        {
            this.realOut = realOut;
        }

        public void TestStarted(ITest test)
        {
            if (!test.IsSuite)
            {
                realOut.WriteLine($"START {test.FullName}");
            }
        }

        public void TestFinished(ITestResult result)
        {
            if (result.Test.IsSuite)
            {
                return;
            }
            switch (result.ResultState.Status)
            {
                case TestStatus.Passed:
                    Report.AppendLine($"PASS {result.FullName}");
                    break;
                case TestStatus.Failed:
                    Report.AppendLine($"FAIL {result.FullName}");
                    Report.AppendLine($"    {result.Message}");
                    if (!string.IsNullOrEmpty(result.StackTrace))
                    {
                        Report.AppendLine($"    {result.StackTrace}");
                    }
                    if (!string.IsNullOrEmpty(result.Output))
                    {
                        // The test's captured Console output; without it a failing test's diagnostics are lost.
                        Report.AppendLine($"    output: {result.Output}");
                    }
                    break;
                case TestStatus.Skipped:
                    Report.AppendLine($"SKIP {result.FullName} ({result.Message})");
                    break;
                case TestStatus.Inconclusive:
                    Report.AppendLine($"INCONCLUSIVE {result.FullName}");
                    break;
                case TestStatus.Warning:
                    Report.AppendLine($"WARN {result.FullName} ({result.Message})");
                    break;
                default:
                    throw new NotSupportedException($"unknown NUnit test status {result.ResultState.Status} from {result.FullName}");
            }
        }

        public void TestOutput(TestOutput output)
        {
        }

        public void SendMessage(TestMessage message)
        {
        }
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Buckminster.Ffi;
using NUnit.Framework.Api;
using NUnit.Framework.Interfaces;
using NUnit.Framework.Internal;

namespace Buckminster.Tests;

// The test runner inside the hosts `dotnet test` can't reach, the wasm targets and the iOS Simulator: the real NUnit engine (NUnitTestAssemblyRunner, inside nunit.framework) in-process, so their cells get `dotnet test` semantics. RunOnMainThread (synchronous work items) and SynchronousEvents (inline listener events; the EventPump thread's Thread.Start throws on wasm) make it single-thread-safe.
//
// Async tests (`async Task`, the tests that wait for work completing on a later event-loop turn: WebGPU init, buffer maps, error-scope pops) can't run inside NUnit on wasm, single-threaded or not: its async adapter blocks the only thread until the task completes, and the task can only complete once control returns to the event loop. So NUnit runs the synchronous tests, and AsyncTestExecutor below runs the async ones itself, awaiting each; it models only AsyncTestSubset, which the run checks first. Elsewhere NUnit runs them all, as `dotnet test` has it do.
//
// Known hazards, all loud: [RequiresThread]/apartment tests throw PlatformNotSupportedException. Ceiling: NUnit's synchronous part blocks the browser main thread in one go and the browser drivers' per-command timeout is 30s (tools/lib/wasmbrowser.py, wasmbrowserfirefox.py), so a synchronous suite over ~30s of wasm execution fails the web cell; the async part yields between tests.
public static class RunnerInProcess
{
    // Trimming would silently shrink the suite, so callers must not trim the test assembly (the web's WasmHost.props sets TrimmerRootAssembly; iOS publishes untrimmed) and acknowledge with a suppression.
    // A host without WebGPU leaves out [RequiresGpu] fixtures, one without a page [RequiresBrowser] fixtures (Node has neither), and one whose runtime is Mono [RequiresCoreClr] ones, reporting how many of each.
    [RequiresUnreferencedCode("NUnit discovery reflects over the whole test assembly; the caller must root it against trimming (TrimmerRootAssembly)")]
    public static async Task<(int Failures, string Report)> Run(Assembly assembly, bool hasGpu, bool hasPage)
    {
        bool wasm = OperatingSystem.IsBrowser();
        List<string> violations = wasm ? AsyncTestSubset.Violations(assembly) : new List<string>();
        if (violations.Count != 0)
        {
            throw new InvalidOperationException($"async tests outside the subset the wasm runner models (AsyncTestSubset):\n  {string.Join("\n  ", violations)}");
        }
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
        int discovered = runner.CountTestCases(TestFilter.Empty);
        if (discovered == 0)
        {
            // Zero tests means the sources didn't reach this assembly (broken source links, glob drift); success would be a silent shrink.
            throw new InvalidOperationException($"NUnit found no tests in {assembly.GetName().Name} -- the test sources didn't make it into this assembly.");
        }
        List<ITest> leaves = new List<ITest>();
        CollectLeaves(loaded, leaves);
        List<ITest> excludedGpu = hasGpu ? new List<ITest>() : leaves.Where(test => InCategory(test, RequiresGpuAttribute.Category)).ToList();
        List<ITest> excludedPage = hasPage ? new List<ITest>() : leaves.Where(test => InCategory(test, RequiresBrowserAttribute.Category)).Except(excludedGpu).ToList();
        List<ITest> excludedThreads = ThreadsAvailable(Native.TestThreadsAvailable(), ManagedThreadStarts()) ? new List<ITest>() : leaves.Where(test => InCategory(test, RequiresMultithreadingAttribute.Category)).Except(excludedGpu).Except(excludedPage).ToList();
        // The browser and Node run Mono; every other host runs CoreCLR.
        List<ITest> excludedCoreClr = !wasm ? new List<ITest>() : leaves.Where(test => InCategory(test, RequiresCoreClrAttribute.Category)).Except(excludedGpu).Except(excludedPage).Except(excludedThreads).ToList();
        List<ITest> excluded = excludedGpu.Concat(excludedPage).Concat(excludedThreads).Concat(excludedCoreClr).ToList();
        List<ITest> asyncTests = !wasm ? new List<ITest>() : leaves.Where(test => test.Method != null && AsyncTestSubset.IsAsyncTest(test.Method.MethodInfo) && !excluded.Contains(test)).OrderBy(test => test.FullName, StringComparer.Ordinal).ToList();
        TestFilter syncFilter = new LeafSetFilter(leaves.Except(asyncTests).Except(excluded).ToHashSet());
        int expectedSync = runner.CountTestCases(syncFilter);
        // NUnit redirects Console into per-test capture during the run; grab the real writer so progress streams past it. A wasm trap (the suite deliberately pokes panic/FFI machinery) kills everything with no C# catch, leaving the streamed START line as the only attribution of which test died. Node only: the browser driver reads just the DOM.
        TextWriter realOut = Console.Out;
        Listener listener = new Listener(realOut);
        ITestResult result = runner.Run(listener, syncFilter);
        AsyncTestExecutor.Totals asyncTotals = await AsyncTestExecutor.Run(assembly, asyncTests, listener);
        StringBuilder report = listener.Report;
        int failures = result.FailCount + asyncTotals.Failed;
        if (result.TotalCount != expectedSync)
        {
            // TotalCount sums all five result buckets, so a shortfall means cases were silently dropped.
            failures += 1;
            report.AppendLine($"CROSS-CHECK FAILED: NUnit executed {result.TotalCount} cases but discovery counted {expectedSync} -- some tests were silently dropped.");
        }
        if (result.TotalCount + asyncTotals.Total + excluded.Count != discovered)
        {
            failures += 1;
            report.AppendLine($"CROSS-CHECK FAILED: {result.TotalCount} synchronous, {asyncTotals.Total} async and {excluded.Count} excluded cases don't add up to the {discovered} discovered -- some tests were silently dropped.");
        }
        if (failures == 0 && result.ResultState.Status == TestStatus.Failed)
        {
            // A suite-level failure with no failing cases (e.g. a throwing [OneTimeTearDown]) would otherwise vanish, since the listener reports only leaf cases. Native dotnet test is green on this shape; here loud beats parity.
            failures += 1;
            report.AppendLine($"SUITE-LEVEL FAILURE: {result.Message}");
        }
        if (excludedGpu.Count != 0)
        {
            report.AppendLine($"EXCLUDED {excludedGpu.Count} [RequiresGpu] cases: this host has no WebGPU");
        }
        if (excludedPage.Count != 0)
        {
            report.AppendLine($"EXCLUDED {excludedPage.Count} [RequiresBrowser] cases: this host has no page");
        }
        if (excludedThreads.Count != 0)
        {
            report.AppendLine($"EXCLUDED {excludedThreads.Count} [RequiresMultithreading] cases: this build is single-threaded");
        }
        if (excludedCoreClr.Count != 0)
        {
            report.AppendLine($"EXCLUDED {excludedCoreClr.Count} [RequiresCoreClr] cases: wasm runs Mono");
        }
        report.AppendLine($"total: {result.TotalCount + asyncTotals.Total}, passed: {result.PassCount + asyncTotals.Passed}, failed: {result.FailCount + asyncTotals.Failed}, skipped: {result.SkipCount + asyncTotals.Skipped}, inconclusive: {result.InconclusiveCount + asyncTotals.Inconclusive}, warnings: {result.WarningCount + asyncTotals.Warnings}, async: {asyncTotals.Total}");
        return (failures, report.ToString());
    }

    // Whether this build runs [RequiresMultithreading] tests, asked of the build itself rather than passed in by the host like the GPU and page flags: a wasm build has threads exactly when it is the threaded variant. The tests start Rust threads and managed ones, so both runtimes must agree, and a build where they don't is broken rather than half-threaded. Internal for its tests.
    internal static bool ThreadsAvailable(bool rust, bool managed)
    {
        if (rust != managed)
        {
            throw new InvalidOperationException($"this build's runtimes disagree on threads: Rust {(rust ? "can" : "can't")} start them and .NET {(managed ? "can" : "can't")}; the Rust staticlib and the .NET runtime pack must come from the same web build variant (docs/wasm-toolchain.md)");
        }
        return rust;
    }

    // Starts a thread that does nothing and isn't joined: single-threaded wasm refuses the start, and nothing here needs to wait for it.
    private static bool ManagedThreadStarts()
    {
        try
        {
#pragma warning disable CA1416 // The analyzer knows only single-threaded browser-wasm, where Start throws; that is the case this catches.
            new Thread(() => { }).Start();
#pragma warning restore CA1416
            return true;
        }
        catch (PlatformNotSupportedException)
        {
            return false;
        }
    }

    private static void CollectLeaves(ITest test, List<ITest> leaves)
    {
        if (!test.IsSuite)
        {
            leaves.Add(test);
            return;
        }
        foreach (ITest child in test.Tests)
        {
            CollectLeaves(child, leaves);
        }
    }

    // Categories set on a fixture apply to its tests, so walk up.
    private static bool InCategory(ITest test, string category)
    {
        for (ITest? node = test; node != null; node = node.Parent)
        {
            if (node.Properties[PropertyNames.Category].Contains(category))
            {
                return true;
            }
        }
        return false;
    }

    // Exactly the given leaves, and the suites above them.
    private sealed class LeafSetFilter : TestFilter
    {
        private readonly HashSet<ITest> leaves;

        public LeafSetFilter(HashSet<ITest> leaves)
        {
            this.leaves = leaves;
        }

        public override bool Match(ITest test)
        {
            return !test.IsSuite && leaves.Contains(test);
        }

        public override TNode AddToXml(TNode parentNode, bool recursive)
        {
            return parentNode.AddElement("buckminster-leaf-set");
        }
    }

    // Skips and inconclusives get named lines, not just counts, so an [Ignore]d test stays visible.
    internal class Listener : ITestListener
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

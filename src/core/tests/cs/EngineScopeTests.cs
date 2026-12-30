using System;
using System.Collections.Generic;
using System.Linq;
using Buckminster.Ffi;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using NUnit.Framework.Internal;

namespace Buckminster.Tests;

// EngineScope's strict sink, its expectations, and the after-each-test cycle. Every case whose scope fails runs it inside an isolated NUnit context, so the failures it records land on a throwaway result instead of this test's, and the assertions run outside, on what escaped and what was recorded.
[TestFixture]
public class EngineScopeTests
{
    private sealed class PrimaryProbeException : Exception
    {
    }

    private sealed class ModuleShutdownThrows : IModule
    {
        public Type[] Dependencies
        {
            get { return Type.EmptyTypes; }
        }

        public void Initialize()
        {
        }

        // Engine.Shutdown reports this at Error and continues the walk.
        public void Shutdown()
        {
            throw new InvalidOperationException("deliberate shutdown failure");
        }

        public void PumpEvents()
        {
        }

        public void Tick(double dt)
        {
        }
    }

    // Status is the isolated result's outcome from its recorded assertions alone (an escaped exception is reported separately), as NUnit completes it after a test body.
    private static (Exception? Escaped, List<AssertionResult> Recorded, TestStatus Status) RunIsolated(Action body)
    {
        using (new TestExecutionContext.IsolatedContext())
        {
            Exception? escaped = null;
            try
            {
                body();
            }
            catch (Exception exception)
            {
                escaped = exception;
            }
            TestResult result = TestExecutionContext.CurrentContext.CurrentResult;
            result.RecordTestCompletion();
            return (escaped, result.AssertionResults.ToList(), result.ResultState.Status);
        }
    }

    [Test]
    public void AnErrorThrowsAtTheEmittingCallAndIsRecordedAtDispose()
    {
        (Exception? escaped, List<AssertionResult> recorded, TestStatus status) = RunIsolated(() =>
        {
            using EngineScope scope = new EngineScope();
            Log.Error("probe error");
        });
        Assert.That(escaped, Is.TypeOf<AssertionException>().With.Message.Contains("probe error"));
        Assert.That(status, Is.EqualTo(TestStatus.Failed));
        Assert.That(recorded, Has.Count.EqualTo(1));
        Assert.That(recorded[0].Status, Is.EqualTo(AssertionStatus.Failed));
        Assert.That(recorded[0].Message, Does.Contain("probe error"));
    }

    [Test]
    public void AWarnFailsTheTestLikeAnError()
    {
        (Exception? escaped, List<AssertionResult> recorded, TestStatus status) = RunIsolated(() =>
        {
            using EngineScope scope = new EngineScope();
            Log.Warn("probe warn");
        });
        Assert.That(escaped, Is.TypeOf<AssertionException>().With.Message.Contains("probe warn"));
        Assert.That(status, Is.EqualTo(TestStatus.Failed));
        Assert.That(recorded, Has.Count.EqualTo(1));
        Assert.That(recorded[0].Status, Is.EqualTo(AssertionStatus.Failed));
        Assert.That(recorded[0].Message, Does.Contain("probe warn"));
    }

    [Test]
    public void InfoAndBelowPass()
    {
        (Exception? escaped, List<AssertionResult> recorded, TestStatus status) = RunIsolated(() =>
        {
            using EngineScope scope = new EngineScope();
            Log.Info("probe info");
            Log.Debug("probe debug");
            Log.Trace("probe trace");
        });
        Assert.That(escaped, Is.Null);
        Assert.That(recorded, Is.Empty);
        Assert.That(status, Is.EqualTo(TestStatus.Passed));
    }

    // The probe emits from a spawned thread; the raw-call case below covers a Rust Error without threads.
    [Test]
    [RequiresMultithreading]
    public void ARustErrorThrowsThroughTheFfiCall()
    {
        (Exception? escaped, List<AssertionResult> recorded, TestStatus status) = RunIsolated(() =>
        {
            using EngineScope scope = new EngineScope();
            Native.LogTestEmitOffThread("probe rust error");
        });
        Assert.That(escaped, Is.TypeOf<AssertionException>().With.Message.Contains("probe rust error"));
        Assert.That(status, Is.EqualTo(TestStatus.Failed));
        Assert.That(recorded, Has.Count.EqualTo(1));
    }

    [Test]
    public void ErrorsWhoseThrowsARawCallDropsStillFailAtDispose()
    {
        // A raw export call surfaces the sink's throw only as a return code, and the probe's panic wins that code, so nothing throws in the body.
        FfiCode logged = FfiCode.Ok;
        FfiCode destroyed = FfiCode.Ok;
        (Exception? escaped, List<AssertionResult> recorded, TestStatus status) = RunIsolated(() =>
        {
            using EngineScope scope = new EngineScope();
            FfiCode created = NativeMethods.buckminster_demesne_create(out ulong rawDemesne);
            if (created != FfiCode.Ok)
            {
                throw new InvalidOperationException($"demesne create returned {created}");
            }
            logged = NativeMethods.buckminster_demesne_test_log_then_panic(rawDemesne);
            CallbackExceptionStash.Take();
            destroyed = NativeMethods.buckminster_demesne_destroy(rawDemesne);
        });
        Assert.That(escaped, Is.Null);
        Assert.That(status, Is.EqualTo(TestStatus.Failed));
        Assert.That(logged, Is.EqualTo(FfiCode.Panic));
        Assert.That(destroyed, Is.EqualTo(FfiCode.Ok));
        Assert.That(recorded.Select(result => result.Message).ToList(), Has.Count.EqualTo(2).And.Some.Contains("first record before the panic").And.Some.Contains("second record before the panic"));
    }

    [Test]
    public void ATeardownErrorIsRecordedWithoutThrowing()
    {
        (Exception? escaped, List<AssertionResult> recorded, TestStatus status) = RunIsolated(() =>
        {
            using EngineScope scope = new EngineScope(modules: new IModule[] { new ModuleShutdownThrows() });
            Engine.PumpEvents();
        });
        Assert.That(escaped, Is.Null);
        Assert.That(status, Is.EqualTo(TestStatus.Failed));
        Assert.That(recorded, Has.Count.EqualTo(1));
        Assert.That(recorded[0].Status, Is.EqualTo(AssertionStatus.Failed));
        Assert.That(recorded[0].Message, Does.Contain("deliberate shutdown failure"));
    }

    [Test]
    public void ATeardownErrorDoesNotMaskAThrownPrimary()
    {
        PrimaryProbeException primary = new PrimaryProbeException();
        (Exception? escaped, List<AssertionResult> recorded, TestStatus status) = RunIsolated(() =>
        {
            using EngineScope scope = new EngineScope(modules: new IModule[] { new ModuleShutdownThrows() });
            Engine.PumpEvents();
            throw primary;
        });
        Assert.That(escaped, Is.SameAs(primary));
        Assert.That(status, Is.EqualTo(TestStatus.Failed));
        Assert.That(recorded, Has.Count.EqualTo(1));
        Assert.That(recorded[0].Message, Does.Contain("deliberate shutdown failure"));
    }

    [Test]
    public void ATeardownErrorDoesNotMaskAFailedAssert()
    {
        (Exception? escaped, List<AssertionResult> recorded, TestStatus status) = RunIsolated(() =>
        {
            using EngineScope scope = new EngineScope(modules: new IModule[] { new ModuleShutdownThrows() });
            Engine.PumpEvents();
            Assert.Fail("primary probe");
        });
        Assert.That(escaped, Is.TypeOf<AssertionException>().With.Message.Contains("primary probe"));
        Assert.That(status, Is.EqualTo(TestStatus.Failed));
        Assert.That(recorded.Select(result => result.Message), Has.Some.Contains("primary probe").And.Some.Contains("deliberate shutdown failure"));
    }

    // The probe emits from a spawned thread.
    [Test]
    [RequiresMultithreading]
    public void ErrorsEmittedBetweenScopesFailTheNextScopesConstructionOnce()
    {
        // C# logging between scopes throws, but a Rust record emitted with no engine alive buffers, and the next Initialize delivers it. Both leaked records fail the one construction.
        int constructionsFailed = 0;
        (Exception? escaped, List<AssertionResult> recorded, TestStatus status) = RunIsolated(() =>
        {
            new EngineScope().Dispose();
            Native.LogTestEmitOffThread("probe residue one");
            Native.LogTestEmitOffThread("probe residue two");
            try
            {
                new EngineScope().Dispose();
            }
            catch (AssertionException)
            {
                constructionsFailed += 1;
                throw;
            }
        });
        Assert.That(escaped, Is.TypeOf<AssertionException>().With.Message.Contains("probe residue one").And.Message.Contains("probe residue two"));
        Assert.That(constructionsFailed, Is.EqualTo(1));
        Assert.That(recorded, Is.Empty);
        // The failed construction shut its engine down: the next scope starts clean.
        (Exception? after, _, TestStatus afterStatus) = RunIsolated(() =>
        {
            new EngineScope().Dispose();
        });
        Assert.That(after, Is.Null);
        Assert.That(afterStatus, Is.EqualTo(TestStatus.Passed));
    }

    private static bool IsFromThisFile(LogRecord record)
    {
        return record.File.EndsWith($"/{nameof(EngineScopeTests)}.cs", StringComparison.Ordinal);
    }

    // Strands the Rust demesne probe's two Error records between cycles: they buffer until the next Initialize. No threads, so it runs on the wasm cells too.
    private static void StrandProbeRecords()
    {
        new EngineScope().Dispose();
        Assert.That(NativeMethods.buckminster_demesne_create(out ulong rawDemesne), Is.EqualTo(FfiCode.Ok));
        Assert.That(NativeMethods.buckminster_demesne_test_log_then_panic(rawDemesne), Is.EqualTo(FfiCode.Panic));
        Assert.That(NativeMethods.buckminster_demesne_destroy(rawDemesne), Is.EqualTo(FfiCode.Ok));
    }

    [Test]
    public void Observe_DoesNotDisableChecking()
    {
        List<string> seen = new List<string>();
        (Exception? escaped, List<AssertionResult> recorded, TestStatus status) = RunIsolated(() =>
        {
            using EngineScope scope = new EngineScope(observe: record => seen.Add(record.Message));
            Log.Error("probe observed");
        });
        Assert.That(escaped, Is.TypeOf<AssertionException>().With.Message.Contains("probe observed"));
        Assert.That(status, Is.EqualTo(TestStatus.Failed));
        Assert.That(recorded, Has.Count.EqualTo(1));
        Assert.That(seen, Is.EqualTo(new[] { "probe observed" }));
    }

    [Test]
    public void Observe_Throwing_PropagatesFromTheEmittingCall()
    {
        (Exception? escaped, _, TestStatus status) = RunIsolated(() =>
        {
            using EngineScope scope = new EngineScope(observe: record => throw new InvalidOperationException("observer deliberately failing"));
            Log.Info("probe");
        });
        Assert.That(escaped, Is.TypeOf<InvalidOperationException>().With.Message.Contains("observer deliberately failing"));
        Assert.That(status, Is.EqualTo(TestStatus.Passed));
    }

    [Test]
    public void Expect_Met_Passes()
    {
        (Exception? escaped, List<AssertionResult> recorded, TestStatus status) = RunIsolated(() =>
        {
            using EngineScope scope = new EngineScope();
            scope.Expect(LogLevel.Warn, IsFromThisFile);
            scope.Expect(LogLevel.Error, IsFromThisFile);
            Log.Error("probe expected error");
            Log.Warn("probe expected warn");
        });
        Assert.That(escaped, Is.Null);
        Assert.That(recorded, Is.Empty);
        Assert.That(status, Is.EqualTo(TestStatus.Passed));
    }

    [Test]
    public void Expect_AMatchThatThrows_LeavesTheRecordAFailure()
    {
        (Exception? escaped, List<AssertionResult> recorded, TestStatus status) = RunIsolated(() =>
        {
            using EngineScope scope = new EngineScope();
            scope.Expect(LogLevel.Error, record => throw new FormatException("[match]"));
            Assert.Throws<FormatException>(() => Log.Error("probe error"));
        });
        Assert.That(escaped, Is.Null);
        Assert.That(status, Is.EqualTo(TestStatus.Failed));
        Assert.That(recorded.Select(result => result.Message).ToList(), Has.Count.EqualTo(2).And.Some.Contains("probe error"));
    }

    [Test]
    public void Expect_Unmet_FailsAtDispose()
    {
        (Exception? escaped, List<AssertionResult> recorded, TestStatus status) = RunIsolated(() =>
        {
            using EngineScope scope = new EngineScope();
            scope.Expect(LogLevel.Error, IsFromThisFile);
            Log.Info("probe not an error");
        });
        Assert.That(escaped, Is.Null);
        Assert.That(status, Is.EqualTo(TestStatus.Failed));
        Assert.That(recorded, Has.Count.EqualTo(1));
        Assert.That(recorded[0].Message, Does.Contain(nameof(EngineScopeTests) + ".cs"));
    }

    [Test]
    public void Expect_ConsumesOneRecordEach()
    {
        (Exception? escaped, List<AssertionResult> recorded, TestStatus status) = RunIsolated(() =>
        {
            using EngineScope scope = new EngineScope();
            scope.Expect(LogLevel.Warn, IsFromThisFile);
            Log.Warn("probe first");
            Log.Warn("probe second");
        });
        Assert.That(escaped, Is.TypeOf<AssertionException>().With.Message.Contains("probe second"));
        Assert.That(status, Is.EqualTo(TestStatus.Failed));
        Assert.That(recorded, Has.Count.EqualTo(1));
        Assert.That(recorded[0].Message, Does.Contain("probe second"));
    }

    [Test]
    public void Expect_MetDuringShutdown_Counts()
    {
        (Exception? escaped, List<AssertionResult> recorded, TestStatus status) = RunIsolated(() =>
        {
            using EngineScope scope = new EngineScope(modules: new IModule[] { new ModuleShutdownThrows() });
            scope.Expect(LogLevel.Error, record => record.File.EndsWith("/Engine.cs", StringComparison.Ordinal));
            Engine.PumpEvents();
        });
        Assert.That(escaped, Is.Null);
        Assert.That(recorded, Is.Empty);
        Assert.That(status, Is.EqualTo(TestStatus.Passed));
    }

    [Test]
    public void Expect_Residue_CannotSatisfyIt()
    {
        // Records stranded before the scope fail its construction; they are never held back for an expectation the body would have declared.
        bool declared = false;
        (Exception? escaped, List<AssertionResult> recorded, _) = RunIsolated(() =>
        {
            StrandProbeRecords();
            using EngineScope scope = new EngineScope();
            scope.Expect(LogLevel.Error, record => record.Category == "buckminster_core::demesne");
            scope.Expect(LogLevel.Error, record => record.Category == "buckminster_core::demesne");
            declared = true;
        });
        Assert.That(escaped, Is.TypeOf<AssertionException>().With.Message.Contains("first record before the panic").And.Message.Contains("second record before the panic"));
        Assert.That(declared, Is.False);
        Assert.That(recorded, Is.Empty);
    }

    [Test]
    public void Expect_BelowWarn_Throws()
    {
        using EngineScope scope = new EngineScope();
        Assert.Throws<ArgumentOutOfRangeException>(() => scope.Expect(LogLevel.Info, record => true));
        Assert.Throws<ArgumentOutOfRangeException>(() => scope.Expect(LogLevel.Trace, record => true));
    }

    [Test]
    public void AfterEachTest_StrandedRecord_FailsTheTestThatStrandedIt()
    {
        (Exception? escaped, List<AssertionResult> recorded, TestStatus status) = RunIsolated(() =>
        {
            StrandProbeRecords();
            new EngineScopeAfterEachTestAttribute().AfterTest(TestExecutionContext.CurrentContext.CurrentTest);
        });
        Assert.That(escaped, Is.Null);
        Assert.That(status, Is.EqualTo(TestStatus.Failed));
        Assert.That(recorded.Select(result => result.Message), Has.One.Contains("first record before the panic").And.Contains("second record before the panic"));
    }

    [Test]
    public void AfterEachTest_LeakedEngine_FailsTheTestAndShutsItDown()
    {
        (Exception? escaped, List<AssertionResult> recorded, TestStatus status) = RunIsolated(() =>
        {
            new EngineScope();
            new EngineScopeAfterEachTestAttribute().AfterTest(TestExecutionContext.CurrentContext.CurrentTest);
        });
        Assert.That(escaped, Is.Null);
        Assert.That(status, Is.EqualTo(TestStatus.Failed));
        Assert.That(recorded, Has.Count.EqualTo(1));
        // Shut down: the next cycle opens cleanly.
        new EngineScope().Dispose();
    }

    [Test]
    public void ConfigBelowWarn_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new EngineScope(config: EngineScope.ConfigTest with { LogLevelMax = LogLevelFilter.Error }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new EngineScope(config: EngineScope.ConfigTest with { LogLevelMax = LogLevelFilter.Off }));
    }

    // The props wiring is the forgettable half: the action only runs where the assembly carries it, on native and in the wasm test host alike.
    [Test]
    public void AfterEachTest_AppliedToThisAssembly()
    {
        object[] applied = typeof(EngineScopeTests).Assembly.GetCustomAttributes(typeof(EngineScopeAfterEachTestAttribute), false);
        Assert.That(applied, Has.Length.EqualTo(1));
        Assert.That(((EngineScopeAfterEachTestAttribute)applied[0]).Targets, Is.EqualTo(ActionTargets.Test));
    }
}

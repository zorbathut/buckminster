using System;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using NUnit.Framework.Internal;

namespace Buckminster.Tests;

/// <summary>Runs an empty EngineScope cycle around every test of the assembly, so that an Error or Warn logged while no engine ran, or an engine left running, fails the test that did it rather than a later one, or none. For a suite whose tests run one at a time and open their engines through EngineScope: it shuts down any engine it finds, so tests that run in parallel, or share an engine, can't have it.</summary>
// A Rust record logged while no engine is alive buffers until the next Initialize, so without the cycle after it would fail whichever scope opens next, in some later test; here it fails the test that stranded it. The cycle before installs the Rust logger, so a process's first test can't log into a logger that doesn't exist yet. The engine's own test assemblies get it from the test-project autodetect (src/Directory.Build.props) and the in-process hosts (src/InProcessTests.props); a project's tests add it themselves.
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class EngineScopeAfterEachTestAttribute : Attribute, ITestAction
{
    // Per test, not the assembly-level default of once around the whole suite.
    public ActionTargets Targets
    {
        get { return ActionTargets.Test; }
    }

    public void BeforeTest(ITest test)
    {
        Cycle(false);
    }

    public void AfterTest(ITest test)
    {
        Cycle(true);
    }

    private static void Cycle(bool resultCompleted)
    {
        try
        {
            new EngineScope().Dispose();
        }
        catch (InvalidOperationException exception)
        {
            // An engine the test left running: shut it down so the leak fails this test alone instead of cascading through every later one.
            Engine.Shutdown();
            Record(resultCompleted, $"the test left an engine initialized (open every engine through a using EngineScope), or the suite runs tests in parallel or on a shared engine, which [EngineScopeAfterEachTest] can't be used with: {exception.Message}");
        }
        catch (AssertionException exception)
        {
            Record(resultCompleted, exception.Message);
        }
    }

    // Recorded, not thrown, as EngineScope.Dispose does, so a test that already failed keeps its own failure as the primary one. After the body NUnit has already derived the result from its assertions, so a test that hadn't failed gets it derived again; one that had keeps its primary failure, and the message still reaches the console.
    private static void Record(bool resultCompleted, string message)
    {
        TestResult result = TestExecutionContext.CurrentContext.CurrentResult;
        result.RecordAssertion(AssertionStatus.Failed, message);
        if (resultCompleted && result.ResultState.Status != TestStatus.Failed)
        {
            result.RecordTestCompletion();
        }
        TestContext.Error.WriteLine(message);
    }
}

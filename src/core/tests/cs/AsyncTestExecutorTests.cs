using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using NUnit.Framework.Internal;

namespace Buckminster.Tests;

// The wasm runner's async executor, driven directly over hand-built test methods (the sample classes carry no [Test], so NUnit itself never discovers them). It runs natively here as well as inside the wasm test host, so a result-recording bug shows up without a wasm round trip.
[TestFixture]
public class AsyncTestExecutorTests
{
    private static readonly List<string> trail = new List<string>();

    public class SampleBase
    {
        [SetUp]
        public void BaseSetUp()
        {
            trail.Add("base setup");
        }
    }

    public class Sample : SampleBase
    {
        [SetUp]
        public void SetUp()
        {
            trail.Add("setup");
        }

        [TearDown]
        public void TearDown()
        {
            trail.Add("teardown");
        }

        // A real yield, not TestTurn's, which natively completes at once: the executor is tested across an actual suspension. Nothing here touches a demesne, so resuming on another thread is harmless.
        public async Task Passes()
        {
            trail.Add("body before yield");
            await Task.Yield();
            trail.Add("body after yield");
        }

        public async Task FailsAnAssert()
        {
            await Task.Yield();
            Assert.That(1, Is.EqualTo(2));
        }

        // What EngineScope.Dispose and EngineScopeAfterEachTest do: record into the current result without throwing.
        public async Task RecordsAFailure()
        {
            await Task.Yield();
            TestExecutionContext.CurrentContext.CurrentResult.RecordAssertion(AssertionStatus.Failed, "recorded after a yield");
        }

        public async Task Ignores()
        {
            await Task.Yield();
            Assert.Ignore("not today");
        }
    }

    private sealed class Collect : ITestListener
    {
        public readonly List<ITestResult> Results = new List<ITestResult>();

        public void TestStarted(ITest test)
        {
        }

        public void TestFinished(ITestResult result)
        {
            Results.Add(result);
        }

        public void TestOutput(TestOutput output)
        {
        }

        public void SendMessage(TestMessage message)
        {
        }
    }

    private static async Task<ITestResult> RunSample(string method)
    {
        trail.Clear();
        TestMethod test = new TestMethod(new MethodWrapper(typeof(Sample), method));
        Collect listener = new Collect();
        // No assembly actions: this assembly's EngineScopeAfterEachTest would cycle an engine inside the outer test's own.
        AsyncTestExecutor.Totals totals = await AsyncTestExecutor.Run(typeof(AsyncTestExecutorTests).Assembly, [test], listener, skipAssemblyActions: true);
        Assert.That(totals.Total, Is.EqualTo(1));
        return listener.Results[0];
    }

    [Test]
    public async Task Pass_RunsHooksInNUnitOrderAroundTheAwaitedBody()
    {
        ITestResult result = await RunSample(nameof(Sample.Passes));
        Assert.That(result.ResultState.Status, Is.EqualTo(TestStatus.Passed), result.Message);
        Assert.That(trail, Is.EqualTo(new[] { "base setup", "setup", "body before yield", "body after yield", "teardown" }));
    }

    [Test]
    public async Task FailedAssert_FailsThatTestAndStillTearsDown()
    {
        ITestResult result = await RunSample(nameof(Sample.FailsAnAssert));
        Assert.That(result.ResultState.Status, Is.EqualTo(TestStatus.Failed));
        Assert.That(trail, Does.Contain("teardown"));
    }

    // The point of a per-test context: a record made after an await lands on the sample, not on this test, which must still pass.
    [Test]
    public async Task RecordedFailure_LandsOnTheTestThatRecordedIt()
    {
        ITestResult result = await RunSample(nameof(Sample.RecordsAFailure));
        Assert.That(result.ResultState.Status, Is.EqualTo(TestStatus.Failed));
        Assert.That(result.Message, Does.Contain("recorded after a yield"));
        Assert.That(TestExecutionContext.CurrentContext.CurrentResult.AssertionResults, Is.Empty, "the sample's failure leaked into the outer test");
    }

    [Test]
    public async Task Ignore_ReportsSkipped()
    {
        ITestResult result = await RunSample(nameof(Sample.Ignores));
        Assert.That(result.ResultState.Status, Is.EqualTo(TestStatus.Skipped));
    }
}

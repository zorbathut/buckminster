using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using NUnit.Framework.Internal;

namespace Buckminster.Tests;

// LogFailures one test at a time, called as the engine and NUnit would. Every isolated test ends, so none leaves a record behind for another.
[TestFixture]
public class LogFailuresTests
{
    private static LogRecord Record(LogLevel level, string message, bool isBackground = false)
    {
        return new LogRecord(level, "[test]", message, "", 0, 0, 0, 1, isBackground, null);
    }

    // The failure messages of a test with this body, and whether it failed.
    private static (List<string> Messages, TestStatus Status) RunIsolated(Action body)
    {
        using (new TestExecutionContext.IsolatedContext())
        {
            TestExecutionContext context = TestExecutionContext.CurrentContext;
            LogFailuresAttribute attribute = new LogFailuresAttribute();
            attribute.BeforeTest(context.CurrentTest);
            try
            {
                body();
            }
            finally
            {
                context.CurrentResult.RecordTestCompletion();
                attribute.AfterTest(context.CurrentTest);
            }
            return (context.CurrentResult.AssertionResults.Select(assertion => assertion.Message).ToList(), context.CurrentResult.ResultState.Status);
        }
    }

    [Test]
    public void ACaughtErrorOrWarnStillFailsTheTest([Values(LogLevel.Error, LogLevel.Warn)] LogLevel level)
    {
        (List<string> messages, TestStatus status) = RunIsolated(() => Assert.Throws<AssertionException>(() => LogFailures.Sink(Record(level, "[probe]"))));
        Assert.That(status, Is.EqualTo(TestStatus.Failed));
        Assert.That(messages, Has.Count.EqualTo(1).And.All.Contains("[probe]"));
    }

    [Test]
    public void InfoAndBelowPass()
    {
        (List<string> messages, TestStatus status) = RunIsolated(() =>
        {
            LogFailures.Sink(Record(LogLevel.Info, "[probe]"));
            LogFailures.Sink(Record(LogLevel.Trace, "[probe]"));
        });
        Assert.That(status, Is.EqualTo(TestStatus.Passed));
        Assert.That(messages, Is.Empty);
    }

    // Nothing the thread was doing logged it, so it neither stops the thread nor counts as the test's own.
    [Test]
    public void ABackgroundErrorDoesntThrowAndIsReportedAsNotTheTestsOwn()
    {
        (List<string> messages, TestStatus status) = RunIsolated(() =>
        {
            LogFailures.Expect(LogLevel.Error, record => record.Message == "[declared]");
            LogFailures.Sink(Record(LogLevel.Error, "[declared]", isBackground: true));
            LogFailures.Sink(Record(LogLevel.Error, "[declared]"));
        });
        Assert.That(status, Is.EqualTo(TestStatus.Failed));
        Assert.That(messages, Has.Count.EqualTo(1));
        Assert.That(messages[0], Does.StartWith("not logged by this test").And.Contains("(from no test)").And.Contains("[declared]"));
    }

    [Test]
    public void AnExpectationAbsorbsOneMatchingRecord()
    {
        (List<string> messages, TestStatus status) = RunIsolated(() =>
        {
            LogFailures.Expect(LogLevel.Error, record => record.Message == "[declared]");
            LogFailures.Sink(Record(LogLevel.Error, "[declared]"));
        });
        Assert.That(status, Is.EqualTo(TestStatus.Passed));
        Assert.That(messages, Is.Empty);

        (messages, status) = RunIsolated(() =>
        {
            LogFailures.Expect(LogLevel.Error, record => record.Message == "[declared]");
            LogFailures.Sink(Record(LogLevel.Error, "[declared]"));
            Assert.Throws<AssertionException>(() => LogFailures.Sink(Record(LogLevel.Error, "[declared]")));
        });
        Assert.That(status, Is.EqualTo(TestStatus.Failed));
        Assert.That(messages, Has.Count.EqualTo(1));
    }

    [Test]
    public void AnUnmetExpectationFailsTheTest()
    {
        (List<string> messages, TestStatus status) = RunIsolated(() => LogFailures.Expect(LogLevel.Warn, record => true));
        Assert.That(status, Is.EqualTo(TestStatus.Failed));
        Assert.That(messages, Has.Count.EqualTo(1));
        Assert.That(messages[0], Does.Contain("LogFailuresTests.cs"));
    }

    // A task that outlived its test.
    [Test]
    public void AnErrorOfATestThatEndedFailsTheNextToEndAndNamesTheOneItCameFrom()
    {
        string origin;
        using (new TestExecutionContext.IsolatedContext())
        {
            ITest ended = TestExecutionContext.CurrentContext.CurrentTest;
            origin = ended.FullName;
            LogFailuresAttribute attribute = new LogFailuresAttribute();
            attribute.BeforeTest(ended);
            attribute.AfterTest(ended);
            Assert.Throws<AssertionException>(() => LogFailures.Sink(Record(LogLevel.Error, "[late]")));
        }
        (List<string> messages, TestStatus status) = RunIsolated(() => { });
        Assert.That(status, Is.EqualTo(TestStatus.Failed));
        Assert.That(messages, Has.Count.EqualTo(1));
        Assert.That(messages[0], Does.StartWith("not logged by this test").And.Contains($"(from {origin})").And.Contains("[late]"));
    }

    [Test]
    public void Expect_AMatchThatThrows_LeavesTheRecordAFailure()
    {
        (List<string> messages, TestStatus status) = RunIsolated(() =>
        {
            LogFailures.Expect(LogLevel.Error, record => throw new FormatException("[match]"));
            Assert.Throws<FormatException>(() => LogFailures.Sink(Record(LogLevel.Error, "[probe]")));
        });
        Assert.That(status, Is.EqualTo(TestStatus.Failed));
        Assert.That(messages, Has.Count.EqualTo(2).And.Some.Contains("[probe]"));
    }

    [Test]
    public void Expect_WithoutTheAttribute_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => LogFailures.Expect(LogLevel.Error, record => true));
    }
}

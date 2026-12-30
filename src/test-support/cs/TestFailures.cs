using System.Collections.Generic;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using NUnit.Framework.Internal;

namespace Buckminster.Tests;

// Fails the current test without throwing.
internal static class TestFailures
{
    // NUnit's own Assert.Fail recording path, minus the throw: the result fails without replacing whatever is unwinding, and a test that already failed keeps its own failure as the primary one. `resultCompleted` is whether NUnit has already derived the result from its assertions, as it has once the body and teardown are over; a test that hadn't failed then gets it derived again.
    public static void Record(bool resultCompleted, IReadOnlyList<(string Message, string? Trace)> failures)
    {
        if (failures.Count == 0)
        {
            return;
        }
        TestResult result = TestExecutionContext.CurrentContext.CurrentResult;
        foreach ((string message, string? trace) in failures)
        {
            result.RecordAssertion(AssertionStatus.Failed, message, trace);
            // The runner's summary shows only the primary failure when it is a failed Assert, and nothing of an attempt [Retry] runs again, so each failure also goes to the console.
            TestContext.Error.WriteLine(message);
        }
        if (resultCompleted && result.ResultState.Status != TestStatus.Failed)
        {
            result.RecordTestCompletion();
        }
    }
}

using System;
using NUnit.Framework;
using NUnit.Framework.Interfaces;

namespace Buckminster.Tests;

/// <summary>On a test assembly, reports what <see cref="LogFailures"/> found at the end of each test. Without it, LogFailures.Sink still throws, but can fail only the whole run, as the process exits.</summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class LogFailuresAttribute : Attribute, ITestAction
{
    // Per test, not the assembly-level default of once around the whole suite.
    public ActionTargets Targets
    {
        get { return ActionTargets.Test; }
    }

    public void BeforeTest(ITest test)
    {
        LogFailures.TestStarted(test);
    }

    public void AfterTest(ITest test)
    {
        LogFailures.TestEnded(test);
    }
}

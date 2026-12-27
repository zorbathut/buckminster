using System;
using NUnit.Framework;

namespace Buckminster.Tests;

// The in-process runner's thread gate: it runs [RequiresMultithreading] tests exactly when both runtimes can start threads, and refuses a build whose runtimes disagree.
[TestFixture]
public class RunnerInProcessTests
{
    [TestCase(true, true, true)]
    [TestCase(false, false, false)]
    public void ThreadsAvailable_WhenTheRuntimesAgree_IsTheirAnswer(bool rust, bool managed, bool expected)
    {
        Assert.That(RunnerInProcess.ThreadsAvailable(rust, managed), Is.EqualTo(expected));
    }

    [TestCase(true, false)]
    [TestCase(false, true)]
    public void ThreadsAvailable_WhenTheRuntimesDisagree_Throws(bool rust, bool managed)
    {
        Assert.Throws<InvalidOperationException>(() => RunnerInProcess.ThreadsAvailable(rust, managed));
    }
}

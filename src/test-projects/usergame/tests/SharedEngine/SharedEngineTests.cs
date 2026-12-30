using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit;
using NUnit.Framework;
using NUnit.Framework.Api;
using NUnit.Framework.Interfaces;
using NUnit.Framework.Internal;
using NUnit.Framework.Internal.Builders;

namespace Buckminster.Tests.SharedEngine;

// Each runs probes for real, in parallel, through NUnit's own runner, so their failures go the way any test's would without failing this suite. Alone, since that runner redirects the process's console while it runs, and a stray must find no other test to report it.
[TestFixture]
[NonParallelizable]
public class SharedEngineTests
{
    // The probes of one class as a test assembly of their own: each copy of each is a fixture with that one test, all parallel. The assembly's attributes, [LogFailures] included, apply as in a normal run.
    private sealed class ProbeBuilder : ITestAssemblyBuilder
    {
        private readonly Type probes;
        private readonly int copies;

        public ProbeBuilder(Type probes, int copies)
        {
            this.probes = probes;
            this.copies = copies;
        }

        public ITest Build(Assembly assembly, IDictionary<string, object> options)
        {
            TestSuite root = new TestAssembly(assembly, "probes");
            root.Properties.Set(PropertyNames.ParallelScope, ParallelScope.All);
            foreach (MethodInfo method in Methods(probes))
            {
                for (int copy = 0; copy < copies; ++copy)
                {
                    TestFixture fixture = new TestFixture(new TypeWrapper(probes), Array.Empty<object?>());
                    TestMethod test = new NUnitTestCaseBuilder().BuildTestMethod(new MethodWrapper(probes, method), fixture, null);
                    test.Name = $"{method.Name}[{copy}]";
                    fixture.Add(test);
                    root.Add(fixture);
                }
            }
            return root;
        }

        public ITest Build(string assemblyName, IDictionary<string, object> options)
        {
            throw new NotSupportedException("the probes are built from their loaded assembly");
        }
    }

    private sealed class Listener : ITestListener
    {
        public readonly ConcurrentQueue<ITestResult> Cases = new ConcurrentQueue<ITestResult>();
        public readonly ConcurrentQueue<TestOutput> Outputs = new ConcurrentQueue<TestOutput>();

        public void TestStarted(ITest test)
        {
        }

        public void TestFinished(ITestResult result)
        {
            if (!result.Test.IsSuite)
            {
                Cases.Enqueue(result);
            }
        }

        public void TestOutput(TestOutput output)
        {
            Outputs.Enqueue(output);
        }

        public void SendMessage(TestMessage message)
        {
        }
    }

    private static List<MethodInfo> Methods(Type probes)
    {
        return probes.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Where(method => !method.IsDefined(typeof(TearDownAttribute))).ToList();
    }

    private static Listener Run(Type probes, int copies)
    {
        NUnitTestAssemblyRunner runner = new NUnitTestAssemblyRunner(new ProbeBuilder(probes, copies));
        runner.Load(probes.Assembly, new Dictionary<string, object> { { FrameworkPackageSettings.NumberOfTestWorkers, 8 } });
        Listener listener = new Listener();
        runner.Run(listener, TestFilter.Empty);
        Assert.That(listener.Cases, Has.Count.EqualTo(Methods(probes).Count * copies));
        return listener;
    }

    [Test]
    [NonParallelizable]
    public void ALoggedErrorFailsTheTestThatLoggedItAndNoOther()
    {
        // Even, for ErrorsWhileAnotherRuns.
        Listener run = Run(typeof(Probes), 50);
        ILookup<string?, TestOutput> outputs = run.Outputs.ToLookup(output => output.TestId);
        Assert.Multiple(() =>
        {
            foreach (ITestResult result in run.Cases)
            {
                MustFailAttribute? mustFail = result.Test.Method!.MethodInfo.GetCustomAttribute<MustFailAttribute>();
                Assert.That(result.ResultState.Status, Is.EqualTo(mustFail == null ? TestStatus.Passed : TestStatus.Failed), $"{result.Name}: {result.Message}");
                int records = mustFail?.Records ?? 0;
                Assert.That(result.AssertionResults.Select(assertion => assertion.Message).Where(message => !message.Contains(Probes.OwnFailure)), Has.Exactly(records).Items.And.All.Contains(result.Name), result.Name);
                Assert.That(outputs[result.Test.Id].Select(output => output.Text), Has.Exactly(records).Items.And.All.Contains(result.Name), $"{result.Name}'s output");
            }
        });
    }

    [Test]
    [NonParallelizable]
    public void AnErrorOfNoTestsFailsTheNextToEndAndSaysItIsNotItsOwn()
    {
        ITestResult result = Run(typeof(ProbeStray), 1).Cases.Single();
        Assert.That(result.ResultState.Status, Is.EqualTo(TestStatus.Failed));
        Assert.That(result.AssertionResults.Single().Message, Does.StartWith("not logged by this test").And.Contains("(from no test)").And.Contains(ProbeStray.Message));
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using NUnit.Framework.Internal;

namespace Buckminster.Tests;

// Runs async tests the way NUnit would, minus NUnit's blocking async adapter, for the wasm runner (see RunnerInProcess). Each test gets its own TestExecutionContext and TestResult, so whatever records into "the current result" (EngineScope.Dispose, EngineScopeAfterEachTest, Assert.Multiple) lands on that test. The order is NUnit's: BeforeTest actions (assembly, then fixture), [SetUp] (base class first), the body, [TearDown] (derived first), AfterTest actions in reverse. Models AsyncTestSubset and nothing else; RunnerInProcess checks the subset before calling.
internal static class AsyncTestExecutor
{
    internal readonly record struct Totals(int Total, int Passed, int Failed, int Skipped, int Inconclusive, int Warnings);

    // skipAssemblyActions is for this executor's own tests, which run it inside a test that the assembly's actions already wrap.
    public static async Task<Totals> Run(Assembly assembly, IReadOnlyList<ITest> tests, ITestListener listener, bool skipAssemblyActions = false)
    {
        List<ITestAction> assemblyActions = skipAssemblyActions ? new List<ITestAction>() : assembly.GetCustomAttributes().OfType<ITestAction>().Where(ForTests).ToList();
        int passed = 0;
        int failed = 0;
        int skipped = 0;
        int inconclusive = 0;
        int warnings = 0;
        foreach (ITest test in tests)
        {
            listener.TestStarted(test);
            TestResult result = await RunOne((TestMethod)test, assemblyActions);
            listener.TestFinished(result);
            switch (result.ResultState.Status)
            {
                case TestStatus.Passed:
                    passed += 1;
                    break;
                case TestStatus.Failed:
                    failed += 1;
                    break;
                case TestStatus.Skipped:
                    skipped += 1;
                    break;
                case TestStatus.Inconclusive:
                    inconclusive += 1;
                    break;
                case TestStatus.Warning:
                    warnings += 1;
                    break;
                default:
                    throw new NotSupportedException($"unknown NUnit test status {result.ResultState.Status} from {result.FullName}");
            }
        }
        return new Totals(tests.Count, passed, failed, skipped, inconclusive, warnings);
    }

    // An ITestAction's default target on an assembly or fixture is the suite, which this executor never runs; only per-test actions apply.
    private static bool ForTests(ITestAction action)
    {
        return action.Targets.HasFlag(ActionTargets.Test);
    }

    private static async Task<TestResult> RunOne(TestMethod test, IReadOnlyList<ITestAction> assemblyActions)
    {
        TestResult result = test.MakeTestResult();
        // A skip on the fixture ([Ignore], [Explicit], [Platform]) is the fixture suite's RunState, not the method's, so walk up as NUnit's own skip does.
        for (ITest? node = test; node != null; node = node.Parent)
        {
            if (node.RunState != RunState.Runnable)
            {
                string reason = node.Properties.Get(PropertyNames.SkipReason) as string ?? node.RunState.ToString();
                result.SetResult(node.RunState == RunState.Ignored ? ResultState.Ignored : ResultState.Skipped, reason);
                return result;
            }
        }
        Type fixture = test.Method!.TypeInfo.Type;
        MethodInfo body = test.Method.MethodInfo;
        List<ITestAction> actions = assemblyActions.Concat(fixture.GetCustomAttributes(true).OfType<ITestAction>().Where(ForTests)).ToList();
        List<MethodInfo> setUps = HookMethods(fixture, typeof(SetUpAttribute));
        List<MethodInfo> tearDowns = HookMethods(fixture, typeof(TearDownAttribute));
        tearDowns.Reverse();
        TextWriter realOut = Console.Out;
        StringWriter output = new StringWriter();
        // The isolated context is current for this whole method, awaits included: NUnit keeps CurrentContext in an AsyncLocal, which flows into continuations.
        using TestExecutionContext.IsolatedContext isolated = new TestExecutionContext.IsolatedContext();
        TestExecutionContext context = TestExecutionContext.CurrentContext;
        context.CurrentTest = test;
        context.CurrentResult = result;
        Console.SetOut(output);
        bool bodyThrew = false;
        int actionsBegun = 0;
        object? instance = null;
        try
        {
            instance = Activator.CreateInstance(fixture)!;
            context.TestObject = instance;
            foreach (ITestAction action in actions)
            {
                action.BeforeTest(test);
                actionsBegun += 1;
            }
            foreach (MethodInfo setUp in setUps)
            {
                setUp.Invoke(instance, null);
            }
            await (Task)body.Invoke(instance, null)!;
        }
        catch (Exception exception)
        {
            bodyThrew = true;
            result.RecordException(Unwrap(exception));
        }
        // Teardowns and actions run even after a failure, as in NUnit; their failures are teardown failures, which keep the body's failure primary.
        if (instance != null)
        {
            foreach (MethodInfo tearDown in tearDowns)
            {
                try
                {
                    tearDown.Invoke(instance, null);
                }
                catch (Exception exception)
                {
                    result.RecordTearDownException(Unwrap(exception));
                }
            }
        }
        for (int index = actionsBegun - 1; index >= 0; index -= 1)
        {
            try
            {
                actions[index].AfterTest(test);
            }
            catch (Exception exception)
            {
                result.RecordTearDownException(Unwrap(exception));
            }
        }
        Console.SetOut(realOut);
        if (!bodyThrew && result.ResultState.Status != TestStatus.Failed)
        {
            // What NUnit's TestMethodCommand does after a body that returned: derive the result from recorded assertions (Assert.Multiple, EngineScope's reports, Assert.Warn), else pass.
            if (result.AssertionResults.Count > 0)
            {
                result.RecordTestCompletion();
            }
            else
            {
                result.SetResult(ResultState.Success);
            }
        }
        result.OutWriter.Write(output.ToString());
        return result;
    }

    // Base class first, as NUnit orders [SetUp]; the subset keeps these synchronous.
    private static List<MethodInfo> HookMethods(Type fixture, Type attribute)
    {
        List<Type> chain = new List<Type>();
        for (Type? type = fixture; type != null && type != typeof(object); type = type.BaseType)
        {
            chain.Add(type);
        }
        chain.Reverse();
        return chain.SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly).Where(method => method.IsDefined(attribute, false)).OrderBy(method => method.Name, StringComparer.Ordinal)).ToList();
    }

    private static Exception Unwrap(Exception exception)
    {
        if (exception is TargetInvocationException { InnerException: Exception inner })
        {
            return inner;
        }
        return exception;
    }
}

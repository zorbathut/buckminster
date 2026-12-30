using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Buckminster.Tests;

/// <summary>The NUnit subset an async test may use. On wasm, NUnit's own async adapter blocks the only thread, so RunnerInProcess runs async tests through an executor of its own, which models exactly this subset: a parameterless <c>async Task</c> [Test] method in a fixture with a parameterless constructor and no one-time hooks, constructed afresh for each test (so fixture state can't carry between tests, which NUnit's one shared instance would allow), with [SetUp]/[TearDown], ITestActions, and fixture- or method-level skips around it. Anything else is refused at load on wasm and natively by the meta-test the engine's own test assemblies compile in (src/test-support/meta), so a test can't pass on one target and be silently mis-run on the other.</summary>
public static class AsyncTestSubset
{
    // Attributes an async test method may carry, by full name: the compiler adds the state-machine, debugger and nullable ones, and the nullable attributes are compiler-embedded per assembly, so no single Type names them.
    private static readonly HashSet<string> allowedMethodAttributes = new HashSet<string>
    {
        typeof(TestAttribute).FullName!,
        typeof(CategoryAttribute).FullName!,
        typeof(RequiresBrowserAttribute).FullName!,
        typeof(RequiresGpuAttribute).FullName!,
        typeof(RequiresMultithreadingAttribute).FullName!,
        typeof(DescriptionAttribute).FullName!,
        typeof(AsyncStateMachineAttribute).FullName!,
        typeof(System.Diagnostics.DebuggerStepThroughAttribute).FullName!,
        "System.Runtime.CompilerServices.NullableContextAttribute",
        "System.Runtime.CompilerServices.NullableAttribute",
    };

    public static bool IsAsyncTest(MethodInfo method)
    {
        return method.IsDefined(typeof(TestAttribute), false) && typeof(Task).IsAssignableFrom(method.ReturnType);
    }

    /// <summary>Every way the assembly's async tests leave the subset, one line each, sorted; empty when they all fit.</summary>
    public static List<string> Violations(Assembly assembly)
    {
        List<string> violations = new List<string>();
        foreach (Type fixture in assembly.GetTypes())
        {
            foreach (MethodInfo method in fixture.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                bool isTestLike = method.IsDefined(typeof(TestAttribute), false) || method.IsDefined(typeof(TestCaseAttribute), false) || method.IsDefined(typeof(TestCaseSourceAttribute), false);
                if (!isTestLike || !typeof(Task).IsAssignableFrom(method.ReturnType))
                {
                    if (typeof(Task).IsAssignableFrom(method.ReturnType) && (method.IsDefined(typeof(SetUpAttribute), true) || method.IsDefined(typeof(TearDownAttribute), true) || method.IsDefined(typeof(OneTimeSetUpAttribute), true) || method.IsDefined(typeof(OneTimeTearDownAttribute), true)))
                    {
                        violations.Add($"{fixture.FullName}.{method.Name}: async setup/teardown is outside the async-test subset; keep fixture hooks synchronous");
                    }
                    continue;
                }
                string name = $"{fixture.FullName}.{method.Name}";
                if (method.ReturnType != typeof(Task))
                {
                    violations.Add($"{name}: returns {method.ReturnType.Name}; async tests return plain Task");
                }
                if (method.GetParameters().Length != 0)
                {
                    violations.Add($"{name}: takes parameters; async tests are parameterless");
                }
                if (method.IsStatic)
                {
                    violations.Add($"{name}: is static; async tests are instance methods");
                }
                foreach (Attribute attribute in method.GetCustomAttributes(false).Cast<Attribute>())
                {
                    if (!allowedMethodAttributes.Contains(attribute.GetType().FullName!))
                    {
                        violations.Add($"{name}: carries [{attribute.GetType().Name}], which the wasm async executor doesn't model");
                    }
                }
                TestAttribute test = method.GetCustomAttribute<TestAttribute>()!;
                if (test.ExpectedResult != null)
                {
                    violations.Add($"{name}: [Test(ExpectedResult)] is outside the async-test subset");
                }
                if (fixture.GetConstructor(Type.EmptyTypes) == null)
                {
                    violations.Add($"{name}: its fixture has no parameterless constructor");
                }
                if (fixture.IsDefined(typeof(TestFixtureSourceAttribute), true) || fixture.GetCustomAttributes<TestFixtureAttribute>(true).Any(attribute => attribute.Arguments.Length != 0))
                {
                    violations.Add($"{name}: its fixture is parameterized");
                }
                if (fixture.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static).Any(hook => hook.IsDefined(typeof(OneTimeSetUpAttribute), true) || hook.IsDefined(typeof(OneTimeTearDownAttribute), true)))
                {
                    violations.Add($"{name}: its fixture has [OneTimeSetUp]/[OneTimeTearDown], which the async executor doesn't run");
                }
                if (typeof(IDisposable).IsAssignableFrom(fixture))
                {
                    violations.Add($"{name}: its fixture is IDisposable, which the async executor doesn't dispose; acquire per-test resources with `using` inside the test");
                }
            }
        }
        bool hasAsyncTests = assembly.GetTypes().Any(type => type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly).Any(IsAsyncTest));
        foreach (Type setUpFixture in assembly.GetTypes().Where(type => type.IsDefined(typeof(SetUpFixtureAttribute), false)))
        {
            if (hasAsyncTests)
            {
                violations.Add($"{setUpFixture.FullName}: a [SetUpFixture] in an assembly with async tests, which the async executor doesn't run around them");
            }
        }
        violations.Sort(StringComparer.Ordinal);
        return violations;
    }
}

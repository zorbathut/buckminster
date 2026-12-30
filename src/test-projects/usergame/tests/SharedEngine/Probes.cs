using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Buckminster.Tests.SharedEngine;

// Marks a probe that must fail, with this many failures logged by itself.
[AttributeUsage(AttributeTargets.Method)]
public sealed class MustFailAttribute : Attribute
{
    public int Records { get; }

    public MustFailAttribute(int records)
    {
        Records = records;
    }
}

// Each way a test can log an Error, and two that log nothing wrong. They carry no [Test], so the suite's own run doesn't find them: SharedEngineTests runs many copies of each at once and checks which failed.
public class Probes
{
    public const string OwnFailure = "[a failure of its own]";

    // Each pair of ErrorsWhileAnotherRuns' copies, in the order they arrive, meets at a barrier of its own.
    private static readonly ConcurrentDictionary<int, Barrier> pairs = new ConcurrentDictionary<int, Barrier>();
    private static readonly TimeSpan pairTimeout = TimeSpan.FromSeconds(30);
    private static int arrivals;

    private string? teardownError;

    private static string Name
    {
        get
        {
            return TestContext.CurrentContext.Test.Name;
        }
    }

    // As a game's own error handling might.
    private static void Swallow(Action action)
    {
        try
        {
            action();
        }
        catch (AssertionException)
        {
        }
    }

    [TearDown]
    public void TearDown()
    {
        if (teardownError != null)
        {
            Swallow(() => Log.Error(teardownError));
        }
    }

    public void Quiet()
    {
        for (int i = 0; i < 20; ++i)
        {
            Log.Info(Name);
        }
    }

    // Would take any other test's Error for the one it declared, or lose its own to one of these.
    public void ExpectsItsOwn()
    {
        LogFailures.Expect(LogLevel.Error, _ => true);
        Log.Error(Name);
    }

    [MustFail(1)]
    public void ErrorsAndStopsThere()
    {
        Log.Error(Name);
        Log.Error("[past the error]");
    }

    [MustFail(1)]
    public void Warns()
    {
        Log.Warn(Name);
    }

    [MustFail(2)]
    public void ErrorsWhileAnotherRuns()
    {
        int arrival = Interlocked.Increment(ref arrivals) - 1;
        if (!pairs.GetOrAdd(arrival / 2, _ => new Barrier(2)).SignalAndWait(pairTimeout))
        {
            throw new TimeoutException("[no other probe ran meanwhile]");
        }
        Swallow(() => Log.Error(Name));
        Log.Error(Name);
    }

    [MustFail(1)]
    public void Swallows()
    {
        Swallow(() => Log.Error(Name));
    }

    [MustFail(1)]
    public void SwallowsAndFailsAnyway()
    {
        Swallow(() => Log.Error(Name));
        Assert.Fail(OwnFailure);
    }

    [MustFail(2)]
    public void ErrorsInsideAssertions()
    {
        Assert.Catch(() => Log.Error(Name));
        Assert.DoesNotThrow(() => Swallow(() => Log.Error(Name)));
    }

    [MustFail(1)]
    public async Task ErrorsAfterAnAwait()
    {
        await Task.Delay(1).ConfigureAwait(false);
        Log.Error(Name);
    }

    [MustFail(4)]
    public void ErrorsOnThreadsOfItsOwn()
    {
        Thread[] threads = new Thread[4];
        for (int i = 0; i < threads.Length; ++i)
        {
            threads[i] = new Thread(() => Swallow(() => Log.Error(Name)));
            threads[i].Start();
        }
        foreach (Thread thread in threads)
        {
            thread.Join();
        }
    }

    [MustFail(1)]
    public void ErrorsInTearDown()
    {
        teardownError = Name;
    }
}

// Logs an Error on a thread NUnit knows no test for. Run alone, so the stray can only be reported at its own end.
public class ProbeStray
{
    public const string Message = "[stray]";

    public void ErrorsOnAThreadOfNoTest()
    {
        Thread thread = new Thread(() =>
        {
            try
            {
                Log.Error(Message);
            }
            catch (AssertionException)
            {
                // The throw would otherwise end the process, which is loud enough; this is the case where something catches it.
            }
        });
        thread.UnsafeStart();
        thread.Join();
    }
}

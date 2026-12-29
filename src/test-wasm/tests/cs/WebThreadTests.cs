using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices.JavaScript;
using System.Threading;
using System.Threading.Tasks;
using Buckminster;
using Buckminster.Ffi;
using NUnit.Framework;

namespace Buckminster.Tests;

// Threads past the pool of Web Workers a threaded build preloads (src/host-web/js/library_buckminster_host_web.js install): each must start, on a worker made for it if none is free. Nothing here catches on a thread it started: in an AOT build that can abort the page (dotnet/runtime#138322).
[TestFixture]
[RequiresBrowser]
[RequiresMultithreading]
public partial class WebThreadTests
{
    private const string Module = "buckminster-web-thread-test";

    // getDotnetRuntime is the page's global access to the .NET runtimes on it.
    private const string Script = """
        const threads = globalThis.getDotnetRuntime(0).Module.PThread;
        const numbers = (workers) => workers.map((worker) => worker.info.workerNumber).join(' ');
        // Both lists at once, since a worker can move between them at any time.
        export function workers() { return numbers(threads.unusedWorkers) + '/' + numbers(Object.values(threads.pthreads)); }
        export function workersLoaded() { return threads.unusedWorkers.every((worker) => worker.info.isLoaded); }
        export function report(message) { console.error(message); }
        """;

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(45);

    [JSImport("workers", Module)]
    private static partial string WorkersRaw();

    // Whether every free worker has finished loading.
    [JSImport("workersLoaded", Module)]
    private static partial bool WorkersLoaded();

    [JSImport("report", Module)]
    private static partial void Report(string message);

    // The page's workers by number: the free ones, and those a thread runs on. A new worker always gets a new number.
    private static (HashSet<int> Free, HashSet<int> Running) Workers()
    {
        HashSet<int>[] sets = WorkersRaw().Split('/').Select(numbers => numbers.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToHashSet()).ToArray();
        return (sets[0], sets[1]);
    }

    // More threads than there are workers, busy ones included, so that these need new workers however many of the others end meanwhile.
    private static int CountPastThePool()
    {
        (HashSet<int> free, HashSet<int> running) = Workers();
        return free.Count + running.Count + 4;
    }

    private static async Task Import()
    {
        await JSHost.ImportAsync(Module, "data:text/javascript;base64," + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(Script)));
    }

#pragma warning disable CA1416 // The analyzer knows only single-threaded browser-wasm, where blocking throws; [RequiresMultithreading] keeps these tests off it.
    // Threads that stay alive until disposal, started one after another by a thread of their own, since Thread.Start itself never returns when a thread's worker doesn't run it.
    private sealed class ThreadsHeld : IDisposable
    {
        private readonly ManualResetEventSlim release = new ManualResetEventSlim();
        private int running;

        public int Running
        {
            get
            {
                return Volatile.Read(ref running);
            }
        }

        // `before` runs on the starting thread ahead of each start, `after` once all have been started.
        public void Start(int count, Action? before = null, Action? after = null)
        {
            Thread starter = new Thread(() =>
            {
                for (int index = 0; index < count; ++index)
                {
                    before?.Invoke();
                    Thread thread = new Thread(() =>
                    {
                        Interlocked.Increment(ref running);
                        release.Wait();
                    }) { IsBackground = true };
                    thread.Start();
                }
                after?.Invoke();
            }) { IsBackground = true };
            starter.Start();
        }

        public void Dispose()
        {
            // Not disposed itself: a thread that starts late still waits on it.
            release.Set();
        }
    }

    // Fails the test if `reached` doesn't come true in time. Logged at once as well: a thread that never started can hang a later test, and then this run never reports.
    private static void Await(Func<bool> reached, Func<string> missing)
    {
        if (!SpinWait.SpinUntil(reached, Patience))
        {
            Report($"WebThreadTests: {missing()}");
            Assert.Fail(missing());
        }
    }

    [Test]
    public async Task ThreadsPastThePool_AllStart()
    {
        await Import();
        using EngineScope engine = new EngineScope();
        engine.Expect(LogLevel.Error, record => record.Category == "buckminster_core::probe");
        int count = CountPastThePool();
        bool rustRan = false;
        using ThreadsHeld threads = new ThreadsHeld();
        // Then a Rust thread, which gets its worker the same way.
        threads.Start(count, after: () =>
        {
            Native.LogTestEmitOffThread("from a Rust thread past the pool");
            Volatile.Write(ref rustRan, true);
        });
        Await(() => threads.Running == count, () => $"{threads.Running} of {count} threads started");
        Await(() => Volatile.Read(ref rustRan), () => "the Rust thread never ran");
    }

    [Test]
    public async Task AThread_GetsALoadedWorker_WhileOneIsFree()
    {
        await Import();
        int count = CountPastThePool();
        SemaphoreSlim next = new SemaphoreSlim(0);
        using ThreadsHeld threads = new ThreadsHeld();
        threads.Start(count, before: next.Wait);
        for (int started = 0; started < count; ++started)
        {
            Await(() => Workers().Free.Count != 0 && WorkersLoaded(), () => "a free worker never finished loading");
            (HashSet<int> known, HashSet<int> running) = Workers();
            known.UnionWith(running);
            next.Release();
            Await(() => threads.Running == started + 1, () => $"{threads.Running} of {started + 1} threads started");
            Assert.That(Workers().Running, Is.SubsetOf(known), "a thread was given a new worker while a loaded one was free");
        }
    }
#pragma warning restore CA1416
}

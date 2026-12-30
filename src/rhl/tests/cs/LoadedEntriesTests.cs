using System;
using System.Linq;
using System.Threading;
using Buckminster.Rhl;
using NUnit.Framework;

namespace Buckminster.Tests;

// A renderer's record of what it made, over stand-ins for GPU objects that count their releases.
[TestFixture]
public class LoadedEntriesTests
{
    private sealed class GpuObject : IDisposable
    {
        private readonly bool throws;

        public int Releases { get; private set; }

        public GpuObject(bool throws)
        {
            this.throws = throws;
        }

        public void Dispose()
        {
            ++Releases;
            if (throws)
            {
                throw new InvalidOperationException("a log sink threw");
            }
        }
    }

    [Test]
    public void Drain_WhenAReleaseThrows_ReleasesTheRestAndThrows()
    {
        LoadedEntries entries = new LoadedEntries(warns: false);
        GpuObject[] objects = [new GpuObject(false), new GpuObject(true), new GpuObject(false)];
        foreach (GpuObject gpu in objects)
        {
            entries.Own(typeof(Texture), new LoadedSite(null, null, "", 0), 0, gpu);
        }
        entries.Close();
        Assert.Throws<InvalidOperationException>(entries.Drain);
        Assert.That(objects.Select(gpu => gpu.Releases), Is.All.EqualTo(1));
        Assert.That(entries.ReleasesQueued, Is.EqualTo(0));
    }

#pragma warning disable CA1416 // The analyzer knows only single-threaded browser-wasm, where blocking throws; [RequiresMultithreading] keeps this test off it.
    [Test]
    [RequiresMultithreading]
    public void ReleasedAndClosedAtOnce_ReleasesEachOnce()
    {
        if (OperatingSystem.IsBrowser())
        {
            // WAITING.md ".NET's threaded wasm runtime: finalizable objects made while another thread allocates corrupt the heap".
            Assert.Ignore("the RHL's objects have finalizers, and .NET's threaded wasm runtime corrupts its heap when such an object is made while another thread allocates");
        }
        for (int round = 0; round < 50; ++round)
        {
            LoadedEntries entries = new LoadedEntries(warns: false);
            GpuObject[] objects = Enumerable.Range(0, 200).Select(_ => new GpuObject(false)).ToArray();
            LoadedHandle[] handles = objects.Select(gpu => entries.Own(typeof(Texture), new LoadedSite(null, null, "", 0), 0, gpu)).ToArray();
            using Barrier together = new Barrier(3);
            Thread[] releasing = Enumerable.Range(0, 2).Select(_ => new Thread(() =>
            {
                together.SignalAndWait();
                foreach (LoadedHandle handle in handles)
                {
                    // Not the handle's Dispose, which has the collector skip its finalizer: doing that on several threads at once can corrupt a threaded web build's heap (dotnet/runtime#137903).
                    entries.Release(handle.Entry, fromFinalizer: false);
                }
            })).ToArray();
            foreach (Thread thread in releasing)
            {
                thread.Start();
            }
            together.SignalAndWait();
            entries.Close();
            foreach (Thread thread in releasing)
            {
                thread.Join();
            }
            entries.Drain();
            Assert.That(objects.Select(gpu => gpu.Releases), Is.All.EqualTo(1));
        }
    }
#pragma warning restore CA1416
}

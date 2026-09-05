using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Buckminster.Ffi;
using NUnit.Framework;

namespace Buckminster.Tests;

// A scripted IPlatformEventSource: buffers whole event-wire records and drains them with the same whole-records-only framing the Rust queue implements. An IModule too, so tests can boot-list it the way a real platform module is (ModuleEvents declares a by-type dependency on its source). Shared with ModuleWindowTests' end-to-end wiring test.
internal sealed class EventSourceFake : IModule, IPlatformEventSource
{
    private readonly List<byte[]> records = new List<byte[]>();
    internal int Pumps;

    public Type[] Dependencies
    {
        get { return Type.EmptyTypes; }
    }

    public void Initialize()
    {
    }

    public void Shutdown()
    {
    }

    public void PumpEvents()
    {
    }

    public void Tick(double dt)
    {
    }

    public void Push<T>(in T e) where T : unmanaged, IEventPayload
    {
        int size = System.Runtime.CompilerServices.Unsafe.SizeOf<T>();
        byte[] record = new byte[12 + size];
        MemoryMarshal.Write(record.AsSpan(0, 8), T.BuckminsterTypeId);
        MemoryMarshal.Write(record.AsSpan(8, 4), (uint)size);
        MemoryMarshal.Write(record.AsSpan(12, size), in e);
        records.Add(record);
    }

    // A raw record with a lying header, for the loud-mismatch paths.
    public void PushRaw(ulong typeId, byte[] payload)
    {
        byte[] record = new byte[12 + payload.Length];
        MemoryMarshal.Write(record.AsSpan(0, 8), typeId);
        MemoryMarshal.Write(record.AsSpan(8, 4), (uint)payload.Length);
        payload.CopyTo(record.AsSpan(12));
        records.Add(record);
    }

    public void Pump()
    {
        Pumps += 1;
    }

    public (uint Written, uint Remaining) Poll(Span<byte> buffer)
    {
        int written = 0;
        while (records.Count > 0 && records[0].Length <= buffer.Length - written)
        {
            records[0].CopyTo(buffer.Slice(written));
            written += records[0].Length;
            records.RemoveAt(0);
        }
        return ((uint)written, (uint)records.Count);
    }
}

[TestFixture]
public class ModuleEventsTests
{
    private static EventWindowResized Resized(ulong window)
    {
        return new EventWindowResized { Window = window, Width = 100, Height = 50 };
    }

    [Test]
    public void RegisteredHandlersReceiveTypedEventsIndependently()
    {
        EventSourceFake source = new EventSourceFake();
        ModuleEvents events = new ModuleEvents(source);
        List<string> journal = new List<string>();
        events.Register<EventWindowResized>((in EventWindowResized e) => journal.Add($"resized:{e.Window}:{e.Width}x{e.Height}"));
        events.Register<EventKey>((in EventKey e) => journal.Add($"key:{e.Keycode}"));

        source.Push(Resized(7));
        source.Push(new EventKey { Window = 7, Keycode = 42, Flags = 1, Modifiers = 0 });
        source.Push(Resized(9));
        events.PumpEvents();

        Assert.That(source.Pumps, Is.EqualTo(1));
        Assert.That(journal, Is.EqualTo(new[] { "resized:7:100x50", "key:42", "resized:9:100x50" }));
    }

    [Test]
    public void ManyBufferedEventsDrainInOrderAcrossPolls()
    {
        // More than one 1KB poll buffer's worth: the drain loop keeps polling until the source is empty, order intact.
        EventSourceFake source = new EventSourceFake();
        ModuleEvents events = new ModuleEvents(source);
        List<uint> seen = new List<uint>();
        events.Register<EventWindowResized>((in EventWindowResized e) => seen.Add(e.Width));
        for (uint i = 0; i < 200; i++)
        {
            source.Push(new EventWindowResized { Window = 1, Width = i, Height = 0 });
        }
        events.PumpEvents();
        Assert.That(seen.Count, Is.EqualTo(200));
        for (int i = 0; i < 200; i++)
        {
            Assert.That(seen[i], Is.EqualTo((uint)i));
        }
    }

    [Test]
    public void DuplicateRegistrationThrows()
    {
        ModuleEvents events = new ModuleEvents();
        events.Register<EventWindowResized>((in EventWindowResized e) => { });
        Assert.Throws<InvalidOperationException>(() => events.Register<EventWindowResized>((in EventWindowResized e) => { }));
    }

    [Test]
    public void UnregisteredEventsDropWithoutThrowing()
    {
        EventSourceFake source = new EventSourceFake();
        ModuleEvents events = new ModuleEvents(source);
        source.Push(Resized(1));
        Assert.DoesNotThrow(events.PumpEvents);
    }

    [Test]
    public void PayloadSizeMismatchIsLoud()
    {
        // MemoryMarshal.Read alone would silently ignore excess bytes; a size disagreement is always our own bug.
        EventSourceFake source = new EventSourceFake();
        ModuleEvents events = new ModuleEvents(source);
        events.Register<EventWindowResized>((in EventWindowResized e) => { });
        source.PushRaw(EventWindowResized.BuckminsterTypeId, new byte[3]);
        Assert.Throws<InvalidOperationException>(events.PumpEvents);
    }

    [Test]
    public void SourcelessPumpIsANoOpButDispatchStillRoutes()
    {
        ModuleEvents events = new ModuleEvents();
        Assert.That(events.Dependencies, Is.Empty);
        Assert.DoesNotThrow(events.PumpEvents);
        // Dispatch is the envelope-level entry (the future trace-replay seam) and works without any source.
        int received = 0;
        events.Register<EventWindowResized>((in EventWindowResized e) => received += 1);
        Span<byte> payload = stackalloc byte[System.Runtime.CompilerServices.Unsafe.SizeOf<EventWindowResized>()];
        EventWindowResized e = Resized(3);
        MemoryMarshal.Write(payload, in e);
        events.Dispatch(EventWindowResized.BuckminsterTypeId, payload);
        Assert.That(received, Is.EqualTo(1));
    }

    [Test]
    public void SourcedDependenciesNameTheSourceType()
    {
        ModuleEvents events = new ModuleEvents(new EventSourceFake());
        Assert.That(events.Dependencies, Is.EqualTo(new[] { typeof(EventSourceFake) }));
    }

    [Test]
    public void RegistrationSurvivesTwoEngineCycles()
    {
        // Registration happens in claimant constructors, once per instance; cycling Initialize/Shutdown with the SAME instances (a legal host composition) must not double-register or lose handlers.
        EventSourceFake source = new EventSourceFake();
        ModuleEvents events = new ModuleEvents(source);
        int received = 0;
        events.Register<EventWindowResized>((in EventWindowResized e) => received += 1);
        IModule[] modules = { source, events };
        for (int cycle = 0; cycle < 2; cycle++)
        {
            using EngineScope scope = new EngineScope(modules: modules);
            source.Push(Resized(1));
            Engine.PumpEvents();
            Engine.PumpEvents();
        }
        Assert.That(received, Is.EqualTo(2));
    }
}

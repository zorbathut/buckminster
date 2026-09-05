using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Buckminster.Ffi;
using NUnit.Framework;

namespace Buckminster.Tests;

[TestFixture]
public class ModuleEventsTests
{
    // Test-local payloads rather than any real module's event types: the dispatcher is generic and routes by id, so these pin exactly that -- the ids are arbitrary distinct values (identity honesty is the macro's contract, not the dispatcher's).
    private struct EventTestAlpha : IEventPayload
    {
        public static ulong BuckminsterTypeId
        {
            get { return 0xA1FA; }
        }

        public ulong Window;
        public uint Width;
        public uint Height;
    }

    private struct EventTestBeta : IEventPayload
    {
        public static ulong BuckminsterTypeId
        {
            get { return 0xBE7A; }
        }

        public uint Keycode;
    }

    private static EventTestAlpha Resized(ulong window)
    {
        return new EventTestAlpha { Window = window, Width = 100, Height = 50 };
    }

    [Test]
    public void RegisteredHandlersReceiveTypedEventsIndependently()
    {
        EventSourceFake source = new EventSourceFake();
        ModuleEvents events = new ModuleEvents(source);
        List<string> journal = new List<string>();
        events.Register<EventTestAlpha>((in EventTestAlpha e) => journal.Add($"resized:{e.Window}:{e.Width}x{e.Height}"));
        events.Register<EventTestBeta>((in EventTestBeta e) => journal.Add($"key:{e.Keycode}"));

        source.Push(EventTestAlpha.BuckminsterTypeId, Resized(7));
        source.Push(EventTestBeta.BuckminsterTypeId, new EventTestBeta { Keycode = 42 });
        source.Push(EventTestAlpha.BuckminsterTypeId, Resized(9));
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
        events.Register<EventTestAlpha>((in EventTestAlpha e) => seen.Add(e.Width));
        for (uint i = 0; i < 200; i++)
        {
            source.Push(EventTestAlpha.BuckminsterTypeId, new EventTestAlpha { Window = 1, Width = i, Height = 0 });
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
        events.Register<EventTestAlpha>((in EventTestAlpha e) => { });
        Assert.Throws<InvalidOperationException>(() => events.Register<EventTestAlpha>((in EventTestAlpha e) => { }));
    }

    [Test]
    public void UnregisteredEventsDropWithoutThrowing()
    {
        EventSourceFake source = new EventSourceFake();
        ModuleEvents events = new ModuleEvents(source);
        source.Push(EventTestAlpha.BuckminsterTypeId, Resized(1));
        Assert.DoesNotThrow(events.PumpEvents);
    }

    [Test]
    public void PayloadSizeMismatchIsLoud()
    {
        // MemoryMarshal.Read alone would silently ignore excess bytes; a size disagreement is always our own bug.
        EventSourceFake source = new EventSourceFake();
        ModuleEvents events = new ModuleEvents(source);
        events.Register<EventTestAlpha>((in EventTestAlpha e) => { });
        source.PushRaw(EventTestAlpha.BuckminsterTypeId, new byte[3]);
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
        events.Register<EventTestAlpha>((in EventTestAlpha e) => received += 1);
        Span<byte> payload = stackalloc byte[System.Runtime.CompilerServices.Unsafe.SizeOf<EventTestAlpha>()];
        EventTestAlpha e = Resized(3);
        MemoryMarshal.Write(payload, in e);
        events.Dispatch(EventTestAlpha.BuckminsterTypeId, payload);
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
        events.Register<EventTestAlpha>((in EventTestAlpha e) => received += 1);
        IModule[] modules = { source, events };
        for (int cycle = 0; cycle < 2; cycle++)
        {
            using EngineScope scope = new EngineScope(modules: modules);
            source.Push(EventTestAlpha.BuckminsterTypeId, Resized(1));
            Engine.PumpEvents();
            Engine.PumpEvents();
        }
        Assert.That(received, Is.EqualTo(2));
    }
}

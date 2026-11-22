using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Buckminster.Ffi;
using NUnit.Framework;

namespace Buckminster.Tests;

[TestFixture]
public class ModuleEventsTests
{
    // Test-local payloads with arbitrary distinct ids: the dispatcher routes by id, and id honesty is the macro's contract, not the dispatcher's.
    private struct EventTestAlpha : IEventPayload
    {
        public static ulong BuckminsterTypeId
        {
            get { return 0xA1FA; }
        }

        public ulong Window;
        public uint Width;
        public uint Height;

        public void BuckminsterValidate()
        {
        }
    }

    private struct EventTestBeta : IEventPayload
    {
        public static ulong BuckminsterTypeId
        {
            get { return 0xBE7A; }
        }

        public uint Keycode;

        public void BuckminsterValidate()
        {
        }
    }

    // Always throws, to check the dispatcher validates after decode and before the handler.
    private struct EventTestPoison : IEventPayload
    {
        public static ulong BuckminsterTypeId
        {
            get { return 0x9015; }
        }

        public uint Value;

        public void BuckminsterValidate()
        {
            throw new InvalidOperationException($"EventTestPoison.Value: rejected {Value}");
        }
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
    public void DispatchRunsTheValidatorBeforeTheHandler()
    {
        EventSourceFake source = new EventSourceFake();
        ModuleEvents events = new ModuleEvents(source);
        bool handled = false;
        events.Register<EventTestPoison>((in EventTestPoison e) => handled = true);
        source.Push(EventTestPoison.BuckminsterTypeId, new EventTestPoison { Value = 7 });
        Assert.That(() => events.PumpEvents(), Throws.TypeOf<InvalidOperationException>().With.Message.Contains("EventTestPoison.Value"));
        Assert.That(handled, Is.False);
    }

    [Test]
    public void GeneratedValidatorRejectsUndeclaredDiscriminantsAtAnyDepth()
    {
        // Core's nested probe event carries an enum two levels down.
        EventSourceFake source = new EventSourceFake();
        ModuleEvents events = new ModuleEvents(source);
        List<string> journal = new List<string>();
        events.Register<EventTestNested>((in EventTestNested e) => journal.Add($"{e.Tag}:{e.Inner.Level}:{e.Inner.Value}"));
        source.Push(EventTestNested.BuckminsterTypeId, new EventTestNested { Tag = 3, Inner = new TestInner { Level = LogLevel.Warn, Value = 9 } });
        events.PumpEvents();
        Assert.That(journal, Is.EqualTo(new[] { "3:Warn:9" }));

        source.Push(EventTestNested.BuckminsterTypeId, new EventTestNested { Tag = 3, Inner = new TestInner { Level = (LogLevel)99, Value = 9 } });
        Assert.That(() => events.PumpEvents(), Throws.TypeOf<InvalidOperationException>().With.Message.Contains("EventTestNested.Inner.Level").And.Message.Contains("99"));
        Assert.That(journal.Count, Is.EqualTo(1));
    }

    [Test]
    public void GeneratedValidatorRejectsUndeclaredFlagBitsAtAnyDepth()
    {
        // The same probe's flag-set field: any OR of the declared bits decodes, the empty set included.
        EventSourceFake source = new EventSourceFake();
        ModuleEvents events = new ModuleEvents(source);
        List<TestBits> seen = new List<TestBits>();
        events.Register<EventTestNested>((in EventTestNested e) => seen.Add(e.Inner.Bits));
        source.Push(EventTestNested.BuckminsterTypeId, new EventTestNested { Tag = 3, Inner = new TestInner { Level = LogLevel.Warn, Value = 9, Bits = TestBits.None } });
        source.Push(EventTestNested.BuckminsterTypeId, new EventTestNested { Tag = 3, Inner = new TestInner { Level = LogLevel.Warn, Value = 9, Bits = TestBits.A | TestBits.B } });
        events.PumpEvents();
        Assert.That(seen, Is.EqualTo(new[] { TestBits.None, TestBits.A | TestBits.B }));

        source.Push(EventTestNested.BuckminsterTypeId, new EventTestNested { Tag = 3, Inner = new TestInner { Level = LogLevel.Warn, Value = 9, Bits = TestBits.A | (TestBits)0x10 } });
        Assert.That(() => events.PumpEvents(), Throws.TypeOf<InvalidOperationException>().With.Message.Contains("EventTestNested.Inner.Bits").And.Message.Contains("TestBits"));
        Assert.That(seen.Count, Is.EqualTo(2));
    }

    [Test]
    public void ManyBufferedEventsDrainInOrderAcrossPolls()
    {
        // More than one 1KB poll buffer's worth, so the drain loop must keep polling.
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
        // Under an engine because each drop is logged: Warn for the first record of an id, then Debug for repeats.
        List<LogRecord> seen = new List<LogRecord>();
        using EngineScope scope = new EngineScope(record => seen.Add(record));
        EventSourceFake source = new EventSourceFake();
        ModuleEvents events = new ModuleEvents(source);
        source.Push(EventTestAlpha.BuckminsterTypeId, Resized(1));
        Assert.DoesNotThrow(events.PumpEvents);
        Assert.That(seen.ConvertAll(record => record.Level), Is.EqualTo(new[] { LogLevel.Warn }));
        source.Push(EventTestAlpha.BuckminsterTypeId, Resized(1));
        Assert.DoesNotThrow(events.PumpEvents);
        Assert.That(seen.ConvertAll(record => record.Level), Is.EqualTo(new[] { LogLevel.Warn, LogLevel.Debug }));
    }

    // A source whose framing lies: the declared size overruns the polled bytes.
    private sealed class SourceCorrupt : IPlatformEventSource
    {
        private bool served;

        public void Pump()
        {
        }

        public (uint Written, uint Remaining) Poll(Span<byte> buffer)
        {
            if (served)
            {
                return (0, 0);
            }
            served = true;
            MemoryMarshal.Write(buffer.Slice(0, 8), 0xF00DUL);
            MemoryMarshal.Write(buffer.Slice(8, 4), 100u);
            return (16, 0);
        }
    }

    [Test]
    public void CorruptFramingIsLoud()
    {
        ModuleEvents events = new ModuleEvents(new SourceCorrupt());
        Assert.Throws<InvalidOperationException>(events.PumpEvents);
    }

    [Test]
    public void AnOversizeSourceRecordThrowsAndTheQueueKeepsDraining()
    {
        // The fake mirrors the real queue's report-and-drop contract, which keeps the drain loop's written==0-means-transient invariant true; the record behind the dropped one still arrives.
        EventSourceFake source = new EventSourceFake();
        ModuleEvents events = new ModuleEvents(source);
        int received = 0;
        events.Register<EventTestAlpha>((in EventTestAlpha e) => received += 1);
        source.PushRaw(0xB16, new byte[2048]);
        source.Push(EventTestAlpha.BuckminsterTypeId, Resized(1));
        Assert.Throws<InvalidOperationException>(events.PumpEvents);
        events.PumpEvents();
        Assert.That(received, Is.EqualTo(1));
    }

    [Test]
    public void PayloadSizeMismatchIsLoud()
    {
        // MemoryMarshal.Read alone would silently ignore excess bytes.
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
        // Dispatch works without any source.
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
        // Cycling Initialize/Shutdown with the same instances is legal and must not double-register or lose handlers.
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

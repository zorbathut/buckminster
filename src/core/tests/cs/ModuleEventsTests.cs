using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Buckminster.Ffi;
using Buckminster.Host;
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

        public static bool BuckminsterHasTail
        {
            get { return false; }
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

        public static bool BuckminsterHasTail
        {
            get { return false; }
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

        public static bool BuckminsterHasTail
        {
            get { return false; }
        }

        public uint Value;

        public void BuckminsterValidate()
        {
            throw new EngineInternalException($"EventTestPoison.Value: rejected {Value}");
        }
    }

    private static EventTestAlpha Resized(ulong window)
    {
        return new EventTestAlpha { Window = window, Width = 100, Height = 50 };
    }

    [Test]
    public void RegisteredHandlersReceiveTypedEventsIndependently()
    {
        ModuleEventSourceFake source = new ModuleEventSourceFake();
        ModuleEvents events = new ModuleEvents(source);
        List<string> journal = new List<string>();
        events.Register<EventTestAlpha>((in EventTestAlpha e) => journal.Add($"resized:{e.Window}:{e.Width}x{e.Height}"));
        events.Register<EventTestBeta>((in EventTestBeta e) => journal.Add($"key:{e.Keycode}"));

        source.Push(Resized(7));
        source.Push(new EventTestBeta { Keycode = 42 });
        source.Push(Resized(9));
        events.PumpEvents();

        Assert.That(source.Pumps, Is.EqualTo(1));
        Assert.That(journal, Is.EqualTo(new[] { "resized:7:100x50", "key:42", "resized:9:100x50" }));
    }

    [Test]
    public void DispatchRunsTheValidatorBeforeTheHandler()
    {
        ModuleEventSourceFake source = new ModuleEventSourceFake();
        ModuleEvents events = new ModuleEvents(source);
        bool handled = false;
        events.Register<EventTestPoison>((in EventTestPoison e) => handled = true);
        source.Push(new EventTestPoison { Value = 7 });
        Assert.That(() => events.PumpEvents(), Throws.TypeOf<EngineInternalException>().With.Message.Contains("EventTestPoison.Value"));
        Assert.That(handled, Is.False);
    }

    [Test]
    public void GeneratedValidatorRejectsUndeclaredDiscriminantsAtAnyDepth()
    {
        // Core's nested probe event carries an enum two levels down.
        ModuleEventSourceFake source = new ModuleEventSourceFake();
        ModuleEvents events = new ModuleEvents(source);
        List<string> journal = new List<string>();
        events.Register<EventTestNested>((in EventTestNested e) => journal.Add($"{e.Tag}:{e.Inner.Level}:{e.Inner.Value}"));
        source.Push(new EventTestNested { Tag = 3, Inner = new TestInner { Level = LogLevel.Warn, Value = 9 } });
        events.PumpEvents();
        Assert.That(journal, Is.EqualTo(new[] { "3:Warn:9" }));

        source.Push(new EventTestNested { Tag = 3, Inner = new TestInner { Level = (LogLevel)99, Value = 9 } });
        Assert.That(() => events.PumpEvents(), Throws.TypeOf<EngineInternalException>().With.Message.Contains("EventTestNested.Inner.Level").And.Message.Contains("99"));
        Assert.That(journal.Count, Is.EqualTo(1));
    }

    [Test]
    public void GeneratedValidatorRejectsUndeclaredFlagBitsAtAnyDepth()
    {
        // The same probe's flag-set field: any OR of the declared bits decodes, the empty set included.
        ModuleEventSourceFake source = new ModuleEventSourceFake();
        ModuleEvents events = new ModuleEvents(source);
        List<TestBits> seen = new List<TestBits>();
        events.Register<EventTestNested>((in EventTestNested e) => seen.Add(e.Inner.Bits));
        source.Push(new EventTestNested { Tag = 3, Inner = new TestInner { Level = LogLevel.Warn, Value = 9, Bits = TestBits.None } });
        source.Push(new EventTestNested { Tag = 3, Inner = new TestInner { Level = LogLevel.Warn, Value = 9, Bits = TestBits.A | TestBits.B } });
        events.PumpEvents();
        Assert.That(seen, Is.EqualTo(new[] { TestBits.None, TestBits.A | TestBits.B }));

        source.Push(new EventTestNested { Tag = 3, Inner = new TestInner { Level = LogLevel.Warn, Value = 9, Bits = TestBits.A | (TestBits)0x10 } });
        Assert.That(() => events.PumpEvents(), Throws.TypeOf<EngineInternalException>().With.Message.Contains("EventTestNested.Inner.Bits").And.Message.Contains("TestBits"));
        Assert.That(seen.Count, Is.EqualTo(2));
    }

    [Test]
    public void GeneratedValidatorRejectsNonBoolBytesAtAnyDepth()
    {
        // The same probe's bool field: 0 and 1 decode, any other byte is loud at the dispatcher.
        ModuleEventSourceFake source = new ModuleEventSourceFake();
        ModuleEvents events = new ModuleEvents(source);
        List<bool> seen = new List<bool>();
        events.Register<EventTestNested>((in EventTestNested e) => seen.Add(e.Inner.Flag));
        source.Push(new EventTestNested { Tag = 3, Inner = new TestInner { Level = LogLevel.Warn, Flag = false } });
        source.Push(new EventTestNested { Tag = 3, Inner = new TestInner { Level = LogLevel.Warn, Flag = true } });
        events.PumpEvents();
        Assert.That(seen, Is.EqualTo(new[] { false, true }));

        EventTestNested invalid = new EventTestNested { Tag = 3, Inner = new TestInner { Level = LogLevel.Warn } };
        invalid.Inner.flagRaw = 2;
        byte[] payload = new byte[Marshal.SizeOf<EventTestNested>()];
        MemoryMarshal.Write(payload, in invalid);
        source.PushRaw(EventTestNested.BuckminsterTypeId, payload);
        Assert.That(() => events.PumpEvents(), Throws.TypeOf<EngineInternalException>().With.Message.Contains("EventTestNested.Inner.Flag").And.Message.Contains("2"));
        Assert.That(seen.Count, Is.EqualTo(2));
    }

    [Test]
    public void ManyBufferedEventsDrainInOrderAcrossPolls()
    {
        // More than one 1KB poll buffer's worth, so the drain loop must keep polling.
        ModuleEventSourceFake source = new ModuleEventSourceFake();
        ModuleEvents events = new ModuleEvents(source);
        List<uint> seen = new List<uint>();
        events.Register<EventTestAlpha>((in EventTestAlpha e) => seen.Add(e.Width));
        for (uint i = 0; i < 200; i++)
        {
            source.Push(new EventTestAlpha { Window = 1, Width = i, Height = 0 });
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
        // Any module may claim an event type, so a second claim is the claimant's mistake, not an engine fault.
        ModuleEvents events = new ModuleEvents(null);
        events.Register<EventTestAlpha>((in EventTestAlpha e) => { });
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => events.Register<EventTestAlpha>((in EventTestAlpha e) => { }))!;
        Assert.That(error.Message, Does.Contain(nameof(EventTestAlpha)));
    }

    // A payload type claiming EventTestAlpha's id: what a type-id collision between two crates' events looks like.
    private struct EventCollidingFake : IEventPayload
    {
        public static ulong BuckminsterTypeId
        {
            get { return EventTestAlpha.BuckminsterTypeId; }
        }

        public static bool BuckminsterHasTail
        {
            get { return false; }
        }

        public void BuckminsterValidate()
        {
        }
    }

    [Test]
    public void TypeIdCollision_ThrowsNamingBothTypes()
    {
        ModuleEvents events = new ModuleEvents(null);
        events.Register<EventTestAlpha>((in EventTestAlpha e) => { });
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => events.Register<EventCollidingFake>((in EventCollidingFake e) => { }))!;
        Assert.That(error.Message, Does.Contain(nameof(EventTestAlpha)));
        Assert.That(error.Message, Does.Contain(nameof(EventCollidingFake)));
    }

    [Test]
    public void Booted_FindsTheBootListsSourceAndDropsRegistrationsAtShutdown()
    {
        ModuleEventSourceFake source = new ModuleEventSourceFake();
        ModuleEvents events = new ModuleEvents();
        Assert.That(events.Dependencies, Is.EqualTo(new[] { typeof(IPlatformEventSource) }));
        int received = 0;
        using (EngineScope scope = new EngineScope([source, events]))
        {
            Engine.PumpEvents();
            events.Register<EventTestAlpha>((in EventTestAlpha e) => received += 1);
            source.Push(Resized(3));
            Engine.PumpEvents();
        }
        Assert.That(received, Is.EqualTo(1));
        // Shut down, so the type is free to claim again.
        Assert.DoesNotThrow(() => events.Register<EventTestAlpha>((in EventTestAlpha e) => { }));
    }

    [Test]
    public void UnregisteredEventsDropWithoutThrowing()
    {
        // Under an engine because each drop is logged: Warn for the first record of an id, then Debug for repeats.
        List<LogRecord> seen = new List<LogRecord>();
        using EngineScope scope = new EngineScope(observe: record => seen.Add(record));
        scope.Expect(LogLevel.Warn, record => record.File.EndsWith("/ModuleEvents.cs", StringComparison.Ordinal));
        ModuleEventSourceFake source = new ModuleEventSourceFake();
        ModuleEvents events = new ModuleEvents(source);
        source.Push(Resized(1));
        Assert.DoesNotThrow(events.PumpEvents);
        Assert.That(seen.ConvertAll(record => record.Level), Is.EqualTo(new[] { LogLevel.Warn }));
        source.Push(Resized(1));
        Assert.DoesNotThrow(events.PumpEvents);
        Assert.That(seen.ConvertAll(record => record.Level), Is.EqualTo(new[] { LogLevel.Warn, LogLevel.Debug }));
    }

    // A source whose framing lies: it reports `written` bytes polled behind a header declaring a 100-byte payload, so the size overruns them, or with fewer than 12 the header itself does.
    private sealed class SourceCorrupt : IPlatformEventSource
    {
        private readonly uint written;
        private bool served;

        public SourceCorrupt(uint written)
        {
            this.written = written;
        }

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
            return (written, 0);
        }
    }

    [Test]
    public void CorruptFramingIsLoud()
    {
        ModuleEvents events = new ModuleEvents(new SourceCorrupt(16));
        Assert.Throws<EngineInternalException>(events.PumpEvents);
    }

    [Test]
    public void ShortRecordHeaderIsLoud()
    {
        ModuleEvents events = new ModuleEvents(new SourceCorrupt(5));
        Assert.Throws<EngineInternalException>(events.PumpEvents);
    }

    [Test]
    public void ARecordBiggerThanThePollBufferArrivesWhole()
    {
        // A long paste: far past the 1KB poll buffer, with records before and after it.
        ModuleEventSourceFake source = new ModuleEventSourceFake();
        ModuleEvents events = new ModuleEvents(source);
        List<string> seen = new List<string>();
        events.Register<EventTestAlpha>((in EventTestAlpha e) => seen.Add($"alpha:{e.Width}"));
        events.Register<EventTestTail>((in EventTestTail e, ReadOnlySpan<byte> tail) => seen.Add($"tail:{e.Tag}:{tail.Length}:{tail[0]}:{tail[^1]}"));
        byte[] big = new byte[5000];
        big[0] = 1;
        big[^1] = 2;
        source.Push(Resized(1));
        source.PushTail(new EventTestTail { Tag = 7 }, big);
        source.Push(new EventTestAlpha { Window = 1, Width = 9, Height = 0 });
        events.PumpEvents();
        Assert.That(seen, Is.EqualTo(new[] { "alpha:100", "tail:7:5000:1:2", "alpha:9" }));
    }

    [Test]
    public void ATailArrivesAfterItsStruct()
    {
        ModuleEventSourceFake source = new ModuleEventSourceFake();
        ModuleEvents events = new ModuleEvents(source);
        List<string> seen = new List<string>();
        events.Register<EventTestTail>((in EventTestTail e, ReadOnlySpan<byte> tail) => seen.Add($"{e.Tag}:{System.Text.Encoding.UTF8.GetString(tail)}"));
        source.PushTail(new EventTestTail { Tag = 3 }, System.Text.Encoding.UTF8.GetBytes("héllo"));
        source.PushTail(new EventTestTail { Tag = 4 }, ReadOnlySpan<byte>.Empty);
        events.PumpEvents();
        Assert.That(seen, Is.EqualTo(new[] { "3:héllo", "4:" }));
    }

    [Test]
    public void ATailTypeIsClaimedOnlyWithItsTail()
    {
        ModuleEvents events = new ModuleEvents(null);
        Assert.Throws<InvalidOperationException>(() => events.Register<EventTestTail>((in EventTestTail e) => { }));
        Assert.Throws<InvalidOperationException>(() => events.Register<EventTestAlpha>((in EventTestAlpha e, ReadOnlySpan<byte> tail) => { }));
    }

    // A source that drains nothing while claiming its head record fits: what a broken poll looks like, which would otherwise spin the drain loop.
    private sealed class SourceStuck : IPlatformEventSource
    {
        public void Pump()
        {
        }

        public (uint Written, uint Remaining) Poll(Span<byte> buffer)
        {
            MemoryMarshal.Write(buffer.Slice(0, 8), 0xF00DUL);
            MemoryMarshal.Write(buffer.Slice(8, 4), 4u);
            return (0, 1);
        }
    }

    [Test]
    public void AStuckSourceIsLoud()
    {
        ModuleEvents events = new ModuleEvents(new SourceStuck());
        Assert.Throws<EngineInternalException>(events.PumpEvents);
    }

    [Test]
    public void PayloadSizeMismatchIsLoud()
    {
        // MemoryMarshal.Read alone would silently ignore excess bytes.
        ModuleEventSourceFake source = new ModuleEventSourceFake();
        ModuleEvents events = new ModuleEvents(source);
        events.Register<EventTestAlpha>((in EventTestAlpha e) => { });
        source.PushRaw(EventTestAlpha.BuckminsterTypeId, new byte[3]);
        Assert.Throws<EngineInternalException>(events.PumpEvents);
    }

    [Test]
    public void SourcelessPumpIsANoOpButDispatchStillRoutes()
    {
        ModuleEvents events = new ModuleEvents(null);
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
        ModuleEvents events = new ModuleEvents(new ModuleEventSourceFake());
        Assert.That(events.Dependencies, Is.EqualTo(new[] { typeof(ModuleEventSourceFake) }));
    }

    [Test]
    public void RegistrationsLastOneEngineCycle()
    {
        // Cycling Initialize/Shutdown with the same instances is legal: each cycle's claimants register afresh, as they do at Initialize, without colliding with the last cycle's.
        ModuleEventSourceFake source = new ModuleEventSourceFake();
        ModuleEvents events = new ModuleEvents(source);
        int received = 0;
        IModule[] modules = { source, events };
        for (int cycle = 0; cycle < 2; cycle++)
        {
            using EngineScope scope = new EngineScope(modules: modules);
            events.Register<EventTestAlpha>((in EventTestAlpha e) => received += 1);
            source.Push(Resized(1));
            Engine.PumpEvents();
            Engine.PumpEvents();
        }
        Assert.That(received, Is.EqualTo(2));
    }
}

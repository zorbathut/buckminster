using System;
using System.Text;
using Buckminster;
using Buckminster.Ffi;
using NUnit.Framework;

namespace Buckminster.Tests;

// Generated descriptors over core's permanent probes (core/rust/probe.rs), on every target: every field kind crosses the arena and Rust renders what it decoded, defaults apply, and malformed arenas are refused with the field path.
[TestFixture]
public class DescriptorBindingTests
{
    private static string Echo(TestDescriptor descriptor)
    {
        byte[] buffer = new byte[1024];
        int length = Native.TestDescriptorEcho(descriptor, buffer);
        Assert.That(length, Is.LessThanOrEqualTo(buffer.Length));
        return Encoding.UTF8.GetString(buffer, 0, length);
    }

    private static TestDescriptor Minimal(TestObject probe)
    {
        return new TestDescriptor { Count = 3, Flag = true, Bits = TestBits.A, Object = probe, Name = "n", Leaf = new TestInner { Level = LogLevel.Warn, Value = 7, Flag = true } };
    }

    [Test]
    public void EveryFieldKind_RoundTrips()
    {
        using Demesne demesne = new Demesne();
        TestObject probe = new TestRoot(demesne.Handle).CreateObject(0);
        TestDescriptor descriptor = new TestDescriptor
        {
            Count = 3,
            Flag = true,
            Bits = TestBits.A | TestBits.B,
            Object = probe,
            Name = "hé ü",
            Flat = new TestDescFlat { Level = LogLevel.Debug, Ratio = 0.5f },
            Leaf = new TestInner { Level = LogLevel.Warn, Value = 7, Flag = true },
            Items = [new TestDescItem { Label = "a" }, new TestDescItem { Label = "bé", Weight = 5 }],
            Leaves = [new TestInner { Level = LogLevel.Debug, Value = 1 }, new TestInner { Level = LogLevel.Error, Value = 2 }],
            Limit = 9,
            Extra = new TestDescItem { Label = "z" },
            Weights = [4, 5, 6],
            Slots = [null, new TestDescItem { Label = "s", Weight = 2 }, null],
        };
        Assert.That(Echo(descriptor), Is.EqualTo($"count=3 flag=true bits=3 object={probe.Handle.Raw} name=hé ü flat=Debug/0.5 leaf=Warn/7/true items=[ax1,béx5] leaves=[Debug/1,Error/2] limit=Some(9) extra=zx1 weights=[4,5,6] slots=[none,sx2,none]"));
        probe.Destroy();
    }

    [Test]
    public void Defaults_ApplyAndOptionsAreAbsent()
    {
        using Demesne demesne = new Demesne();
        TestObject probe = new TestRoot(demesne.Handle).CreateObject(0);
        string echoed = Echo(Minimal(probe));
        // The nested all-defaulted descriptor, the empty lists, and both absent options.
        Assert.That(echoed, Does.EndWith("flat=Info/2.5 leaf=Warn/7/true items=[] leaves=[] limit=None extra=none weights=[] slots=[]"));
        probe.Destroy();
    }

    private static unsafe (FfiCode Code, string? Message) EchoRaw(FfiArena arena)
    {
        byte[] output = new byte[1024];
        fixed (byte* arenaPointer = arena.Bytes)
        {
            fixed (byte* outputPointer = output)
            {
                FfiCode code = NativeMethods.buckminster_test_descriptor_echo(arenaPointer, (nuint)arena.Length, outputPointer, (nuint)output.Length, out _);
                return (code, NativeMethods.LastErrorMessage());
            }
        }
    }

    private static FfiArena ArenaWith(Func<TestDescriptorWire, FfiArena, TestDescriptorWire> corrupt, TestDescriptor descriptor)
    {
        FfiArena arena = new FfiArena();
        int root = arena.Allocate(System.Runtime.CompilerServices.Unsafe.SizeOf<TestDescriptorWire>());
        arena.Write(root, corrupt(TestDescriptorWire.Encode(descriptor, arena), arena));
        return arena;
    }

    [Test]
    public void MalformedArenas_AreRefusedWithTheFieldPath()
    {
        using Demesne demesne = new Demesne();
        TestObject probe = new TestRoot(demesne.Handle).CreateObject(0);
        TestDescriptor descriptor = Minimal(probe);

        (FfiCode code, string? message) = EchoRaw(ArenaWith((wire, arena) => { wire.Flag = 7; return wire; }, descriptor));
        Assert.That(code, Is.EqualTo(FfiCode.InvalidArgument));
        Assert.That(message, Does.Contain("flag: invalid bool byte 7"));

        (code, message) = EchoRaw(ArenaWith((wire, arena) => { wire.Name.Len = 100_000; return wire; }, descriptor));
        Assert.That(code, Is.EqualTo(FfiCode.InvalidArgument));
        Assert.That(message, Does.Contain("name: ").And.Contain("runs past"));

        (code, message) = EchoRaw(ArenaWith((wire, arena) => { wire.Leaf.Level = (LogLevel)99; return wire; }, descriptor));
        Assert.That(code, Is.EqualTo(FfiCode.InvalidArgument));
        Assert.That(message, Does.Contain("leaf: level:"));

        // A list element whose string is not UTF-8: the path names the element and its field.
        (code, message) = EchoRaw(ArenaWith((wire, arena) =>
        {
            int bad = arena.Allocate(2);
            arena.Write(bad, (ushort)0xFEFF);
            TestDescItemWire item = new TestDescItemWire { Label = new FfiWireSpan { Offset = (uint)bad, Len = 2 }, Weight = 1 };
            int items = arena.Allocate(System.Runtime.CompilerServices.Unsafe.SizeOf<TestDescItemWire>() * 2);
            arena.Write(items, item);
            arena.Write(items + System.Runtime.CompilerServices.Unsafe.SizeOf<TestDescItemWire>(), item);
            wire.Items = new FfiWireSpan { Offset = (uint)items, Len = 2 };
            return wire;
        }, descriptor));
        Assert.That(code, Is.EqualTo(FfiCode.InvalidArgument));
        Assert.That(message, Does.Contain("items[0]: label: invalid UTF-8"));

        (code, message) = EchoRaw(ArenaWith((wire, arena) => { wire.Extra = 1_000_000; return wire; }, descriptor));
        Assert.That(code, Is.EqualTo(FfiCode.InvalidArgument));
        Assert.That(message, Does.Contain("extra: ").And.Contain("runs past"));
        probe.Destroy();
    }
}

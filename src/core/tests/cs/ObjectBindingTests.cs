using System;
using System.Linq;
using System.Reflection;
using Buckminster;
using Buckminster.Ffi;
using NUnit.Framework;

namespace Buckminster.Tests;

// The generated object and root classes over core's permanent probes (core/rust/probe.rs), on every target: parameter kinds, defaults, getters, consumes, retirement, internal members, and placement.
[TestFixture]
public class ObjectBindingTests
{
    private static TestObject NewObject(Demesne demesne, ulong start)
    {
        return new TestRoot(demesne.Handle).CreateObject(start);
    }

    private static TestPart NewPart(Demesne demesne, uint value)
    {
        return new TestRoot(demesne.Handle).CreatePart(value);
    }

    [Test]
    public void ParameterKinds_ReachRust()
    {
        using Demesne demesne = new Demesne();
        TestObject probe = NewObject(demesne, 1);
        probe.Add(3, 4);
        Assert.That(probe.Value, Is.EqualTo(13));
        // "é" is two UTF-8 bytes, so the length that crossed is 3, not 2.
        probe.AddText("aé");
        Assert.That(probe.Value, Is.EqualTo(16));
        probe.AddBytes(new byte[] { 1, 2, 250 });
        Assert.That(probe.Value, Is.EqualTo(269));
        // Any unmanaged element type crosses as its bytes: 0x0102 and 0x0300 are 02 01 00 03, little-endian on every target.
        probe.AddBytes(new ushort[] { 0x0102, 0x0300 });
        Assert.That(probe.Value, Is.EqualTo(275));
        probe.AddLevel(LogLevel.Trace);
        Assert.That(probe.Value, Is.EqualTo(280));
        probe.Destroy();
    }

    [Test]
    public void Defaults_ApplyWhenOmitted()
    {
        using Demesne demesne = new Demesne();
        TestObject probe = NewObject(demesne, 0);
        probe.Add(5);
        Assert.That(probe.Value, Is.EqualTo(10), "times defaults to 2");
        probe.AddLevel();
        Assert.That(probe.Value, Is.EqualTo(10 + (ulong)LogLevel.Warn), "level defaults to Warn");
        probe.Destroy();
    }

    [Test]
    public void OptionParameters_CrossPresentAndAbsent()
    {
        using Demesne demesne = new Demesne();
        TestObject probe = NewObject(demesne, 0);
        Assert.That(probe.HasLimit, Is.False);
        probe.SetLimit(7);
        Assert.That(probe.HasLimit, Is.True);
        probe.SetLimit();
        Assert.That(probe.HasLimit, Is.False, "an omitted Option is absent");
        probe.Destroy();
        Assert.That(Native.TestOptionDigest(null, null), Is.EqualTo(0));
        Assert.That(Native.TestOptionDigest(4, null), Is.EqualTo(50));
        Assert.That(Native.TestOptionDigest(null, LogLevel.Debug), Is.EqualTo((ulong)LogLevel.Debug));
        Assert.That(Native.TestOptionDigest(0, LogLevel.Error), Is.EqualTo(10 + (ulong)LogLevel.Error));
    }

    [Test]
    public void OptionParameters_InvalidPresenceIsRefused()
    {
        Assert.That(NativeMethods.buckminster_test_option_digest(2, 0, 0, LogLevel.Info, out _), Is.EqualTo(FfiCode.InvalidArgument));
        Assert.That(NativeMethods.LastErrorMessage(), Does.Contain("value").And.Contain("presence"));
    }

    [Test]
    public void ObjectParameters_PassTheirHandle()
    {
        using Demesne demesne = new Demesne();
        TestObject probe = NewObject(demesne, 0);
        TestPart part = NewPart(demesne, 9);
        probe.AddPart(part);
        Assert.That(probe.Value, Is.EqualTo(9));
        Assert.That(part.Value, Is.EqualTo(9), "a plain object parameter leaves the object alive");
        Assert.That(part.Seal(), Is.EqualTo(9));
        probe.Destroy();
    }

    [Test]
    public void Consumes_RetiresEveryArgumentAfterSuccess()
    {
        using Demesne demesne = new Demesne();
        TestObject probe = NewObject(demesne, 0);
        TestPart a = NewPart(demesne, 1);
        TestPart b = NewPart(demesne, 2);
        probe.AbsorbParts(new[] { a, b });
        Assert.That(probe.Value, Is.EqualTo(3));
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => _ = a.Value)!;
        Assert.That(error.Message, Does.Contain("consumed by AbsorbParts"));
        // The message tells the wrapper's retirement apart from Rust refusing a stale handle, which also surfaces as InvalidOperationException.
        Assert.That(Assert.Throws<InvalidOperationException>(() => b.Seal())!.Message, Does.Contain("consumed by AbsorbParts"));
        probe.Destroy();
    }

    [Test]
    public void Consumes_IsAllOrNone()
    {
        using Demesne demesne = new Demesne();
        TestObject probe = NewObject(demesne, 0);
        TestPart first = NewPart(demesne, 1);
        TestPart stale = NewPart(demesne, 2);
        TestPart last = NewPart(demesne, 4);
        // Sealed natively but behind the wrapper's back, so the wrapper still hands out its handle and the stale element reaches Rust.
        Native.TestPartSeal(demesne.Handle, stale.Handle);
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => probe.AbsorbParts(new[] { first, stale, last }))!;
        Assert.That(error.Message, Does.Contain("parts[1]"));
        Assert.That(probe.Value, Is.Zero, "nothing was absorbed");
        Assert.That(first.Value + last.Value, Is.EqualTo(5), "the live parts were neither removed nor retired");
        Assert.That(Assert.Throws<InvalidOperationException>(() => probe.AbsorbParts(new[] { first, first }))!.Message, Does.Contain("twice"), "a repeated part is refused too");
        Assert.That(first.Value, Is.EqualTo(1));
        first.Seal();
        last.Seal();
        probe.Destroy();
    }

    [Test]
    public void Consumes_OnARootMemberRetireAfterSuccess()
    {
        using Demesne demesne = new Demesne();
        TestRoot root = new TestRoot(demesne.Handle);
        TestPart a = root.CreatePart(3);
        TestPart b = root.CreatePart(5);
        Assert.That(root.SealParts(new[] { a, b }), Is.EqualTo(8));
        Assert.That(Assert.Throws<InvalidOperationException>(() => _ = a.Value)!.Message, Does.Contain("consumed by SealParts"));
    }

    // A provider rejection after the handles validated: the consumed objects are gone, so their wrappers retire, receiver included.
    [Test]
    public void Validation_RetiresWhatTheCallConsumed()
    {
        using Demesne demesne = new Demesne();
        TestRoot root = new TestRoot(demesne.Handle);
        TestObject probe = root.CreateObject(2);
        TestPart part = root.CreatePart(1);
        Native.TestProbeFailNext(demesne.Handle, false);
        Assert.Throws<EngineValidationException>(() => probe.AbsorbParts(new[] { part }));
        Assert.That(Assert.Throws<InvalidOperationException>(() => _ = part.Value)!.Message, Does.Contain("consumed by AbsorbParts"));

        TestPart sealedByRoot = root.CreatePart(1);
        Native.TestProbeFailNext(demesne.Handle, false);
        Assert.Throws<EngineValidationException>(() => root.SealParts(new[] { sealedByRoot }));
        Assert.That(Assert.Throws<InvalidOperationException>(() => _ = sealedByRoot.Value)!.Message, Does.Contain("consumed by SealParts"));

        Native.TestProbeFailNext(demesne.Handle, false);
        Assert.Throws<EngineValidationException>(() => probe.Finish());
        Assert.That(Assert.Throws<InvalidOperationException>(() => probe.Add(1))!.Message, Does.Contain("ended by Finish"));

        TestObject harvested = root.CreateObject(4);
        Native.TestProbeFailNext(demesne.Handle, false);
        Assert.Throws<EngineValidationException>(() => harvested.Harvest());
        Assert.That(Assert.Throws<InvalidOperationException>(() => _ = harvested.Value)!.Message, Does.Contain("consumed by Harvest"));
        Assert.That(root.Child.ObjectCount(), Is.Zero);
    }

    // Only a refusal before removal (InvalidOperationException) leaves consumed wrappers live; a provider fault after the removal retires them like success.
    [Test]
    public void ExternalAfterRemoval_RetiresWhatTheCallConsumed()
    {
        using Demesne demesne = new Demesne();
        TestRoot root = new TestRoot(demesne.Handle);
        TestPart part = root.CreatePart(1);
        Native.TestProbeFailNext(demesne.Handle, true);
        Assert.Throws<EngineExternalException>(() => root.SealParts(new[] { part }));
        Assert.That(Assert.Throws<InvalidOperationException>(() => _ = part.Value)!.Message, Does.Contain("consumed by SealParts"));
    }

    [Test]
    public void Validation_OnACreateRegistersNothing()
    {
        using Demesne demesne = new Demesne();
        TestRoot root = new TestRoot(demesne.Handle);
        Native.TestProbeFailNext(demesne.Handle, false);
        Assert.Throws<EngineValidationException>(() => root.CreateObject(1));
        Assert.That(root.Child.ObjectCount(), Is.Zero);
    }

    [Test]
    public void Consume_EndsTheObjectAndReturns()
    {
        using Demesne demesne = new Demesne();
        TestObject probe = NewObject(demesne, 6);
        Assert.That(probe.Finish(), Is.EqualTo(6));
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => probe.Add(1))!;
        Assert.That(error.Message, Does.Contain("ended by Finish"));
        probe.Destroy();
    }

    [Test]
    public void Destroy_IsIdempotentAndRetires()
    {
        using Demesne demesne = new Demesne();
        TestObject probe = NewObject(demesne, 0);
        probe.Destroy();
        probe.Destroy();
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => _ = probe.Value)!;
        Assert.That(error.Message, Does.Contain("destroyed"));
    }

    [Test]
    public void InternalMethods_StayOffTheClass()
    {
        Assert.That(typeof(TestObject).GetMember("Poke", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance), Is.Empty);
        using Demesne demesne = new Demesne();
        TestObject probe = NewObject(demesne, 0);
        Native.TestObjectPoke(demesne.Handle, probe.Handle);
        Assert.That(probe.Value, Is.EqualTo(1000));
        probe.Destroy();
    }

    [Test]
    public void TransientsHaveNoDestroy()
    {
        Assert.That(typeof(TestPart).GetMethod("Destroy"), Is.Null);
        Assert.That(typeof(TestPart).IsPublic, Is.False, "probe classes stay out of the public API");
    }

    [Test]
    public void Placement_CreatesOnTheRootAndOnObjects()
    {
        using Demesne demesne = new Demesne();
        TestRoot root = new TestRoot(demesne.Handle);
        TestObject probe = root.CreateObject(5);
        Assert.That(root.Child.ObjectCount(), Is.EqualTo(1), "an export placed on the child root");
        Assert.That(root.Child.ObjectCount(10), Is.EqualTo(11), "with its parameter past the demesne");
        TestPart part = probe.MakePart(2);
        Assert.That(part.Value, Is.EqualTo(7));
        Assert.That(probe.Value, Is.EqualTo(5), "a plain placed create leaves its receiver alive");
        part.Seal();
        probe.Destroy();
    }

    [Test]
    public void Placement_ConsumingCreateRetiresItsReceiver()
    {
        using Demesne demesne = new Demesne();
        TestRoot root = new TestRoot(demesne.Handle);
        TestObject probe = root.CreateObject(8);
        TestPart part = probe.Harvest();
        Assert.That(part.Value, Is.EqualTo(8));
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => _ = probe.Value)!;
        Assert.That(error.Message, Does.Contain("consumed by Harvest"));
        Assert.That(root.Child.ObjectCount(), Is.Zero);
        part.Seal();
    }

    [Test]
    public void Placement_OptionalCreateReturnsNullForNoObject()
    {
        using Demesne demesne = new Demesne();
        TestRoot root = new TestRoot(demesne.Handle);
        Assert.That(root.MaybePart(0), Is.Null);
        TestPart? part = root.MaybePart(3);
        Assert.That(part, Is.Not.Null);
        Assert.That(part!.Value, Is.EqualTo(3));
        part.Seal();
    }

    [Test]
    public void OptionParameters_AheadOfAMandatoryOneAreNullableButNotDefaulted()
    {
        using Demesne demesne = new Demesne();
        TestObject probe = NewObject(demesne, 0);
        probe.AddFlag(true, 10);
        probe.AddFlag(false, 100);
        probe.AddFlag(null, 1000);
        Assert.That(probe.Value, Is.EqualTo(210));
        Assert.That(typeof(TestObject).GetMethod("AddFlag")!.GetParameters()[0].HasDefaultValue, Is.False);
        probe.Destroy();
    }

    [Test]
    public void Getters_ReturnEnums()
    {
        using Demesne demesne = new Demesne();
        TestObject probe = NewObject(demesne, 0);
        Assert.That(probe.Level, Is.EqualTo(LogLevel.Info));
        probe.AddLevel(LogLevel.Error);
        Assert.That(probe.Level, Is.EqualTo(LogLevel.Error));
        probe.Destroy();
    }

    [Test]
    public void WidestArity_RoundTrips()
    {
        Assert.That(Native.TestArity(1f, 2f, 3f, 4f, 5, 6f, 7f, 8.5), Is.EqualTo(1 + 4 + 9 + 16 + 25 + 36 + 49 + 68.0));
    }
}

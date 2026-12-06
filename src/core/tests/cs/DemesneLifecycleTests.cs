using System.Threading.Tasks;
using Buckminster;
using Buckminster.Ffi;
using NUnit.Framework;

namespace Buckminster.Tests;

// The demesne registry over raw FFI (create/destroy, handle staleness, per-instance poison-on-panic), plus the C# Demesne class and its dormant Current.
[TestFixture]
public class DemesneLifecycleTests
{
    [TearDown]
    public void TearDown()
    {
        // A leaked value would poison later assertions on the shared NUnit thread.
        Demesne.Current = null;
    }

    [Test]
    public void CreateDestroyRoundtrip()
    {
        FfiCode code = NativeMethods.buckminster_demesne_create(out ulong demesne);
        Assert.That(code, Is.EqualTo(FfiCode.Ok));
        Assert.That(demesne, Is.Not.Zero);
        Assert.That(NativeMethods.buckminster_demesne_destroy(demesne), Is.EqualTo(FfiCode.Ok));
    }

    // The raw layer uses ulong and the Native layer RidDemesne; crossing in both directions pins that they are the same handle.
    [Test]
    public void TypedAndRawLayersAgreeOnTheHandle()
    {
        RidDemesne typed = Native.DemesneCreate();
        Assert.That(typed.Raw, Is.Not.Zero);
        Assert.That(NativeMethods.buckminster_demesne_destroy(typed.Raw), Is.EqualTo(FfiCode.Ok));

        NativeMethods.buckminster_demesne_create(out ulong raw);
        Native.DemesneDestroy(new RidDemesne(raw));
        Assert.That(NativeMethods.buckminster_demesne_destroy(raw), Is.EqualTo(FfiCode.InvalidArgument));
    }

    // Every host holds a demesne to the thread that created it, a body-running call and destroy alike, and says so by name; the refused calls leave it working for its owner. Blocks on the other thread rather than awaiting it, since an await would resume this test on a thread-pool thread, not the owner (TestTurn).
    [Test]
    [RequiresMultithreading]
    public void CallsFromAnotherThread_AreRefused()
    {
        NativeMethods.buckminster_demesne_create(out ulong demesne);
        (FfiCode body, string? bodyMessage, FfiCode destroy, string? destroyMessage) = Task.Run(() =>
        {
            FfiCode bodyCode = NativeMethods.buckminster_test_probe_fail_next(demesne, 0);
            string? bodyText = NativeMethods.LastErrorMessage();
            FfiCode destroyCode = NativeMethods.buckminster_demesne_destroy(demesne);
            return (bodyCode, bodyText, destroyCode, NativeMethods.LastErrorMessage());
        }).GetAwaiter().GetResult();
        Assert.That(body, Is.EqualTo(FfiCode.InvalidArgument));
        Assert.That(destroy, Is.EqualTo(FfiCode.InvalidArgument));
        Assert.That(bodyMessage, Is.Not.Empty);
        Assert.That(destroyMessage, Is.Not.Empty);
        Assert.That(NativeMethods.buckminster_test_probe_fail_next(demesne, 0), Is.EqualTo(FfiCode.Ok));
        Assert.That(NativeMethods.buckminster_demesne_destroy(demesne), Is.EqualTo(FfiCode.Ok));
    }

    [Test]
    public void DestroyTwiceIsInvalidArgument()
    {
        NativeMethods.buckminster_demesne_create(out ulong demesne);
        Assert.That(NativeMethods.buckminster_demesne_destroy(demesne), Is.EqualTo(FfiCode.Ok));
        Assert.That(NativeMethods.buckminster_demesne_destroy(demesne), Is.EqualTo(FfiCode.InvalidArgument));
        Assert.That(NativeMethods.LastErrorMessage(), Is.Not.Null);
    }

    [Test]
    public void NullHandleIsInvalidArgument()
    {
        Assert.That(NativeMethods.buckminster_demesne_destroy(0), Is.EqualTo(FfiCode.InvalidArgument));
        Assert.That(NativeMethods.buckminster_demesne_test_panic(0), Is.EqualTo(FfiCode.InvalidArgument));
    }

    [Test]
    public void StaleHandleAfterSlotReuseIsInvalidArgument()
    {
        NativeMethods.buckminster_demesne_create(out ulong first);
        NativeMethods.buckminster_demesne_destroy(first);
        NativeMethods.buckminster_demesne_create(out ulong second);
        // The slot was reused but the generation moved on, so the old handle must not alias the new demesne (a live one would return Panic, not InvalidArgument).
        Assert.That(NativeMethods.buckminster_demesne_test_panic(first), Is.EqualTo(FfiCode.InvalidArgument));
        Assert.That(NativeMethods.buckminster_demesne_test_panic(second), Is.EqualTo(FfiCode.Panic));
        NativeMethods.buckminster_demesne_destroy(second);
    }

    [Test]
    public void PanicPoisonsTheDemesneButDestroyStillWorks()
    {
        NativeMethods.buckminster_demesne_create(out ulong demesne);
        Assert.That(NativeMethods.buckminster_demesne_test_panic(demesne), Is.EqualTo(FfiCode.Panic));
        // The demesne-scoped catch differs from guard's outer one; the panic text must survive it.
        Assert.That(NativeMethods.LastErrorMessage(), Does.Contain("deliberate panic"));
        Assert.That(NativeMethods.buckminster_demesne_test_panic(demesne), Is.EqualTo(FfiCode.Poisoned));
        Assert.That(NativeMethods.LastErrorMessage(), Does.Contain("poisoned"));
        Assert.That(NativeMethods.buckminster_demesne_destroy(demesne), Is.EqualTo(FfiCode.Ok));
    }

    [Test]
    public void PoisonIsPerDemesneNotProcess()
    {
        NativeMethods.buckminster_demesne_create(out ulong poisonedDemesne);
        NativeMethods.buckminster_demesne_create(out ulong healthyDemesne);
        NativeMethods.buckminster_demesne_test_panic(poisonedDemesne);
        // The panic poisons one demesne, not the registry.
        Assert.That(NativeMethods.buckminster_demesne_test_panic(healthyDemesne), Is.EqualTo(FfiCode.Panic));
        Assert.That(NativeMethods.buckminster_demesne_create(out ulong thirdDemesne), Is.EqualTo(FfiCode.Ok));
        Assert.That(NativeMethods.buckminster_demesne_destroy(poisonedDemesne), Is.EqualTo(FfiCode.Ok));
        NativeMethods.buckminster_demesne_destroy(healthyDemesne);
        NativeMethods.buckminster_demesne_destroy(thirdDemesne);
    }

    [Test]
    public void DemesneClassDisposesIdempotentlyAndCurrentIsSettable()
    {
        // Create through the ctor, idempotent Dispose, and the dormant thread-local Current.
        Demesne demesne = new Demesne();
        Assert.That(Demesne.Current, Is.Null);
        Demesne.Current = demesne;
        Assert.That(Demesne.Current, Is.SameAs(demesne));
        Demesne.Current = null;
        demesne.Dispose();
        demesne.Dispose();
    }
}

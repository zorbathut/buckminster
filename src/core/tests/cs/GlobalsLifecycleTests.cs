using Buckminster;
using Buckminster.Ffi;
using NUnit.Framework;

namespace Buckminster.Tests;

// The raw FFI globals lifecycle: init/tick/shutdown cycles and the global poison latch, recovered by re-init. No EngineScope: these tests own the Rust globals directly (the suite is sequential).
[TestFixture]
public class GlobalsLifecycleTests
{
    private static EngineConfig DefaultConfig()
    {
        return new EngineConfig { LogLevelMax = LogLevelFilter.Trace, LogBufferCapacity = 1024, LogStderrLevelMax = LogLevelFilter.Off };
    }

    [Test]
    public void InitTickShutdownCycleAndReinitResets()
    {
        Assert.That(NativeMethods.buckminster_globals_init(DefaultConfig()), Is.EqualTo(FfiCode.Ok));
        Assert.That(NativeMethods.buckminster_globals_tick(0.016, out ulong first), Is.EqualTo(FfiCode.Ok));
        Assert.That(NativeMethods.buckminster_globals_tick(0.016, out ulong second), Is.EqualTo(FfiCode.Ok));
        Assert.That(first, Is.EqualTo(1));
        Assert.That(second, Is.EqualTo(2));
        // Re-init without shutdown is a reset at this layer.
        Assert.That(NativeMethods.buckminster_globals_init(DefaultConfig()), Is.EqualTo(FfiCode.Ok));
        Assert.That(NativeMethods.buckminster_globals_tick(0.016, out ulong reset), Is.EqualTo(FfiCode.Ok));
        Assert.That(reset, Is.EqualTo(1));
        Assert.That(NativeMethods.buckminster_globals_shutdown(), Is.EqualTo(FfiCode.Ok));
        // Ticking after shutdown is a loud error; shutdown is idempotent.
        Assert.That(NativeMethods.buckminster_globals_tick(0.016, out _), Is.EqualTo(FfiCode.InvalidArgument));
        Assert.That(NativeMethods.LastErrorMessage(), Does.Contain("not initialized"));
        Assert.That(NativeMethods.buckminster_globals_shutdown(), Is.EqualTo(FfiCode.Ok));
    }

    [Test]
    public void PanicPoisonsTheGlobalsAndReinitRecovers()
    {
        Assert.That(NativeMethods.buckminster_globals_init(DefaultConfig()), Is.EqualTo(FfiCode.Ok));
        Assert.That(NativeMethods.buckminster_globals_test_panic(), Is.EqualTo(FfiCode.Panic));
        // The globals-scoped catch differs from guard's outer one; the panic text must survive it.
        Assert.That(NativeMethods.LastErrorMessage(), Does.Contain("deliberate panic"));
        Assert.That(NativeMethods.buckminster_globals_tick(0.016, out _), Is.EqualTo(FfiCode.Poisoned));
        Assert.That(NativeMethods.LastErrorMessage(), Does.Contain("poisoned"));
        // Re-init without shutdown clears the latch...
        Assert.That(NativeMethods.buckminster_globals_init(DefaultConfig()), Is.EqualTo(FfiCode.Ok));
        Assert.That(NativeMethods.buckminster_globals_test_panic(), Is.EqualTo(FfiCode.Panic));
        // ...and shutdown works on poisoned globals.
        Assert.That(NativeMethods.buckminster_globals_shutdown(), Is.EqualTo(FfiCode.Ok));
        Assert.That(NativeMethods.buckminster_globals_init(DefaultConfig()), Is.EqualTo(FfiCode.Ok));
        Assert.That(NativeMethods.buckminster_globals_tick(0.016, out ulong count), Is.EqualTo(FfiCode.Ok));
        Assert.That(count, Is.EqualTo(1));
        Assert.That(NativeMethods.buckminster_globals_shutdown(), Is.EqualTo(FfiCode.Ok));
    }

    [Test]
    public void ZeroLogBufferCapacityIsRejected()
    {
        EngineConfig config = new EngineConfig { LogLevelMax = LogLevelFilter.Trace, LogBufferCapacity = 0 };
        Assert.That(NativeMethods.buckminster_globals_init(config), Is.EqualTo(FfiCode.InvalidArgument));
        Assert.That(NativeMethods.LastErrorMessage(), Does.Contain("log_buffer_capacity"));
    }
}

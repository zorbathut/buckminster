using System;
using NUnit.Framework;

namespace Buckminster.Tests;

// The fake platform's window ops keep the real seam's stale-handle contract: an op on a handle that isn't live throws, as ModulePlatformDesktop's does through FfiCall.
[TestFixture]
public class ModulePlatformFakeTests
{
    [Test]
    public void OpsOnALiveHandleSucceed()
    {
        IPlatformWindowing platform = new ModulePlatformFake();
        ulong window = platform.CreateNativeWindow("w", 320, 240);
        Assert.DoesNotThrow(() => platform.SetNativeWindowTitle(window, "renamed"));
        Assert.DoesNotThrow(() => platform.DestroyNativeWindow(window));
    }

    [Test]
    public void OpsOnADestroyedHandleThrow()
    {
        IPlatformWindowing platform = new ModulePlatformFake();
        ulong window = platform.CreateNativeWindow("w", 320, 240);
        platform.DestroyNativeWindow(window);
        Assert.Throws<InvalidOperationException>(() => platform.DestroyNativeWindow(window));
        Assert.Throws<InvalidOperationException>(() => platform.SetNativeWindowTitle(window, "renamed"));
    }

    [Test]
    public void OpsOnANeverIssuedHandleThrow()
    {
        IPlatformWindowing platform = new ModulePlatformFake();
        ulong window = platform.CreateNativeWindow("w", 320, 240);
        Assert.Throws<InvalidOperationException>(() => platform.DestroyNativeWindow(window + 1));
        Assert.Throws<InvalidOperationException>(() => platform.SetNativeWindowTitle(0, "renamed"));
    }

    [Test]
    public void DestroyingOneHandleLeavesTheOthersLive()
    {
        IPlatformWindowing platform = new ModulePlatformFake();
        ulong first = platform.CreateNativeWindow("first", 320, 240);
        ulong second = platform.CreateNativeWindow("second", 320, 240);
        platform.DestroyNativeWindow(first);
        Assert.DoesNotThrow(() => platform.SetNativeWindowTitle(second, "renamed"));
    }
}

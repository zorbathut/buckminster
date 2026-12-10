using System;
using Buckminster.Host;
using Buckminster.Os;
using Buckminster.Os.Ffi;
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
        RidWindow window = platform.CreateNativeWindow("w", 320, 240, WindowSizeUnit.Physical).Window;
        Assert.DoesNotThrow(() => platform.SetNativeWindowTitle(window, "renamed"));
        Assert.DoesNotThrow(() => platform.DestroyNativeWindow(window));
    }

    [Test]
    public void OpsOnADestroyedHandleThrow()
    {
        IPlatformWindowing platform = new ModulePlatformFake();
        RidWindow window = platform.CreateNativeWindow("w", 320, 240, WindowSizeUnit.Physical).Window;
        platform.DestroyNativeWindow(window);
        Assert.Throws<InvalidOperationException>(() => platform.DestroyNativeWindow(window));
        Assert.Throws<InvalidOperationException>(() => platform.SetNativeWindowTitle(window, "renamed"));
    }

    [Test]
    public void OpsOnANeverIssuedHandleThrow()
    {
        IPlatformWindowing platform = new ModulePlatformFake();
        RidWindow window = platform.CreateNativeWindow("w", 320, 240, WindowSizeUnit.Physical).Window;
        Assert.Throws<InvalidOperationException>(() => platform.DestroyNativeWindow(new RidWindow(window.Raw + 1)));
        Assert.Throws<InvalidOperationException>(() => platform.SetNativeWindowTitle(default, "renamed"));
    }

    [Test]
    public void DestroyingOneHandleLeavesTheOthersLive()
    {
        IPlatformWindowing platform = new ModulePlatformFake();
        RidWindow first = platform.CreateNativeWindow("first", 320, 240, WindowSizeUnit.Physical).Window;
        RidWindow second = platform.CreateNativeWindow("second", 320, 240, WindowSizeUnit.Physical).Window;
        platform.DestroyNativeWindow(first);
        Assert.DoesNotThrow(() => platform.SetNativeWindowTitle(second, "renamed"));
    }
}

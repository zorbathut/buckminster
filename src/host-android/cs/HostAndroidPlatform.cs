using System.Collections.Generic;
using Buckminster.Ffi;
using Buckminster.Os;

namespace Buckminster.Host.Android;

// The Android platform for HostBoot.Start: the platform module, the event dispatcher it feeds, and the ModuleWindow over both.
internal sealed class HostAndroidPlatform : IHostPlatform
{
    public HostAndroidPlatform(IAndroidApp app)
    {
        Modules = new IModule[] { new ModulePlatformAndroid(app), new ModuleEvents(), new ModuleWindow() };
    }

    public IReadOnlyList<IModule> Modules { get; }
}

using System.Collections.Generic;
using Buckminster.Ffi;
using Buckminster.Os;

namespace Buckminster.Host.Ios;

// The iOS platform for HostBoot.Start: the UIKit platform module, the event dispatcher it feeds, and the ModuleWindow over both.
internal sealed class HostIosPlatform : IHostPlatform
{
    public IReadOnlyList<IModule> Modules { get; } = new IModule[] { new ModulePlatformIos(), new ModuleEvents(), new ModuleWindow() };
}

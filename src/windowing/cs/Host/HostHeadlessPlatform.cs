using System.Collections.Generic;
using Buckminster.Ffi;
using Buckminster.Os;

namespace Buckminster.Host;

/// <summary>The headless platform for HostBoot.Start: a run with no windows, no platform events and no gamepads, so display-less CI and servers run a project's package modules and game unchanged. Its windowing seam says it can't create windows (ModuleWindow.CanCreateWindows) and refuses to; every other seam is its empty case.</summary>
[ApiAudience(ApiAudiences.Host)]
public sealed class HostHeadlessPlatform : IHostPlatform
{
    /// <summary>Boot-list order, dependencies first.</summary>
    public IReadOnlyList<IModule> Modules { get; } = new IModule[] { new ModulePlatformHeadless(), new ModuleEvents(), new ModuleWindow() };
}

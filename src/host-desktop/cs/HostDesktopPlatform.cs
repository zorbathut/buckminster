using System.Collections.Generic;
using Buckminster.Ffi;
using Buckminster.Os;

namespace Buckminster.Host.Desktop;

/// <summary>The desktop platform for HostBoot.Start: the winit platform module, the event dispatcher it feeds, and the ModuleWindow over both, which find each other when the engine boots them.</summary>
public sealed class HostDesktopPlatform : IHostPlatform
{
    /// <summary>Boot-list order, dependencies first.</summary>
    public IReadOnlyList<IModule> Modules { get; } = new IModule[] { new Host.Desktop.ModulePlatformDesktop(), new ModuleEvents(), new ModuleWindow() };

    internal HostDesktopPlatform()
    {
    }

    /// <summary>A window titled with the project's name.</summary>
    public IModule NoCodeModule(string projectName)
    {
        return NoCode.Window(projectName);
    }
}

using System.Collections.Generic;
using Buckminster.Ffi;

namespace Buckminster;

/// <summary>The desktop platform's modules: the winit platform, the event dispatcher it feeds, and the ModuleWindow over both, which find each other when the engine boots them. List Modules first in the boot list; the game's modules reach windowing through ModuleWindow.</summary>
public sealed class HostDesktopPlatform
{
    /// <summary>Boot-list order, dependencies first.</summary>
    public IReadOnlyList<IModule> Modules { get; }

    /// <summary>The window module over this platform.</summary>
    public ModuleWindow ModuleWindow { get; }

    internal HostDesktopPlatform()
    {
        ModuleWindow = new ModuleWindow();
        Modules = new IModule[] { new Host.Desktop.ModulePlatformDesktop(), new ModuleEvents(), ModuleWindow };
    }
}

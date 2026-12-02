using System.Collections.Generic;

namespace Buckminster;

/// <summary>The desktop platform's host-wired modules, constructed and wired together: the winit platform, the event dispatcher it feeds, and the ModuleWindow over both. List Modules first in the boot list; the game's modules reach windowing through ModuleWindow.</summary>
public sealed class HostDesktopPlatform
{
    /// <summary>Boot-list order, dependencies first.</summary>
    public IReadOnlyList<IModule> Modules { get; }

    /// <summary>The window module wired to this platform.</summary>
    public ModuleWindow ModuleWindow { get; }

    internal HostDesktopPlatform()
    {
        Host.Desktop.ModulePlatformDesktop platform = new Host.Desktop.ModulePlatformDesktop();
        ModuleEvents events = new ModuleEvents(platform);
        ModuleWindow = new ModuleWindow(events, platform);
        Modules = new IModule[] { platform, events, ModuleWindow };
    }
}

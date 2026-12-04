using System.Collections.Generic;
using Buckminster.Ffi;
using Buckminster.Hosting;

namespace Buckminster.Host.Web;

// The web platform for HostBoot.Start: the canvas platform module, the event dispatcher it feeds, and the ModuleWindow over both.
internal sealed class HostWebPlatform : IHostPlatform
{
    public IReadOnlyList<IModule> Modules { get; } = new IModule[] { new ModulePlatformWeb(), new ModuleEvents(), new ModuleWindow() };

    public IModule NoCodeModule(string projectName)
    {
        return NoCode.Window(projectName);
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using Buckminster.Os;

namespace Buckminster.Usergame.Raymarch;

// The raymarch demo's entry, named by its project.xml. It needs a window, so a headless run is refused.
public sealed class UsergameRaymarch : IUsergame
{
    public IEnumerable<IModule> Modules(UsergameContext context)
    {
        ModuleWindow moduleWindow = context.HostModules.OfType<ModuleWindow>().SingleOrDefault() ?? throw new InvalidOperationException("The raymarch demo needs a window: run it windowed.");
        return new IModule[] { new ModuleRaymarch(moduleWindow) };
    }
}

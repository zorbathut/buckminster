using System;
using System.Collections.Generic;
using System.Linq;

namespace Buckminster.Host;

// Runs a usergame's Started and Stopping on the engine's own module lifecycle: HostBoot puts it last in the boot list, depending on every other module, so it starts once all of them have and shuts down before any. A throwing Started is then a failed start, latched as any is, with no Stopping, and a throwing Stopping is logged with the walk going on, as a module's Shutdown.
internal sealed class ModuleUsergame : IModule, IModuleStart
{
    private readonly IUsergame usergame;
    private readonly Type[] dependencies;
    private bool started;

    public ModuleUsergame(IUsergame usergame, IEnumerable<IModule> others)
    {
        this.usergame = usergame;
        // Each module's concrete type resolves to that module alone unless another module in the list derives from it, which a dependency on the base would find twice too (Engine refuses that as ambiguous). Computed from the finished list, so a module appended after this one isn't waited for.
        dependencies = others.Select(module => module.GetType()).ToArray();
    }

    public Type[] Dependencies
    {
        get { return dependencies; }
    }

    public void Initialize()
    {
    }

    public bool Start()
    {
        usergame.Started();
        started = true;
        return true;
    }

    public void Shutdown()
    {
        if (started)
        {
            usergame.Stopping();
        }
    }

    public void PumpEvents()
    {
    }

    public void Tick(double dt)
    {
    }
}

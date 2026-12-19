using System.Collections.Generic;

namespace Buckminster;

/// <summary>A game's code entry: the type a project's project.xml names as its usergame. The host constructs it with its parameterless constructor and asks it for the game's modules once, before the engine initializes.</summary>
public interface IUsergame
{
    /// <summary>The game's modules, appended to the boot list after the host's and the project's package modules. The host's modules the game builds on (windowing's ModuleWindow) are in the context's HostModules. A game composes the same modules on every run (owner call, 2026-12-16); a module whose behaviour depends on whether the run has windows asks ModuleWindow.CanCreateWindows at its Initialize. The package modules it builds on (the gamepad package's ModuleGamepad) are in its PackageModules.</summary>
    IEnumerable<IModule> Compose(UsergameContext context);
}

using System.Collections.Generic;

namespace Buckminster;

/// <summary>A game's code entry: the type a project's project.xml names as its usergame. The host constructs it with its parameterless constructor and asks it for the game's modules once, before the engine initializes.</summary>
public interface IUsergame
{
    /// <summary>The game's modules, appended to the boot list after the host's and the project's package modules. The host's modules the game builds on (windowing's ModuleWindow on a windowed run) are in the context's HostModules, so the game can choose its composition by them; one absent there is a host or mode that doesn't provide it. The package modules it builds on (the gamepad package's ModuleGamepad) are in its PackageModules.</summary>
    IEnumerable<IModule> Modules(UsergameContext context);
}

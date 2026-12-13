using System.Collections.Generic;

namespace Buckminster;

/// <summary>What the host hands a usergame when asking for its modules.</summary>
public sealed class UsergameContext
{
    /// <summary>The project's name, from its project.xml.</summary>
    public string ProjectName { get; }

    /// <summary>The modules the host's platform contributes, in boot-list order; the package modules, then the game's own, follow them. For choosing the game's modules (a windowed composition when there's a ModuleWindow); once booted, modules find their peers with Engine.Module.</summary>
    public IReadOnlyList<IModule> HostModules { get; }

    /// <summary>The package modules booted for the project, in boot-list order between the host's and the game's: each module a package in the project's closure declares (its package.xml's module), such as the gamepad package's ModuleGamepad. None on a headless run. The game takes these rather than constructing its own, which would boot a second one.</summary>
    public IReadOnlyList<IModule> PackageModules { get; }

    /// <summary>For hosts and for tests that stand in for one.</summary>
    public UsergameContext(string projectName, IReadOnlyList<IModule> hostModules, IReadOnlyList<IModule> packageModules)
    {
        ProjectName = projectName;
        HostModules = hostModules;
        PackageModules = packageModules;
    }
}

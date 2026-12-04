using System.Collections.Generic;

namespace Buckminster;

/// <summary>What the host hands a usergame when asking for its modules.</summary>
public sealed class UsergameContext
{
    /// <summary>The project's name, from its project.xml.</summary>
    public string ProjectName { get; }

    /// <summary>The modules the host's platform contributes, in boot-list order; the game's own follow them. For choosing the game's modules (a windowed composition when there's a ModuleWindow); once booted, modules find their peers with Engine.Module.</summary>
    public IReadOnlyList<IModule> HostModules { get; }

    /// <summary>For hosts and for tests that stand in for one.</summary>
    public UsergameContext(string projectName, IReadOnlyList<IModule> hostModules)
    {
        ProjectName = projectName;
        HostModules = hostModules;
    }
}

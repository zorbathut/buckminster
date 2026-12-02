using System.Collections.Generic;

namespace Buckminster;

/// <summary>What the host hands a usergame when asking for its modules.</summary>
public sealed class UsergameContext
{
    /// <summary>The project's name, from its project.xml.</summary>
    public string ProjectName { get; }

    /// <summary>The modules the host constructed and wired, in boot-list order; the game's own follow them.</summary>
    public IReadOnlyList<IModule> HostModules { get; }

    /// <summary>For hosts and for tests that stand in for one.</summary>
    public UsergameContext(string projectName, IReadOnlyList<IModule> hostModules)
    {
        ProjectName = projectName;
        HostModules = hostModules;
    }
}

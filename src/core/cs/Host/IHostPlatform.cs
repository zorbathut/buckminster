using System.Collections.Generic;
using Buckminster.Ffi;

namespace Buckminster.Host;

/// <summary>A host's platform as HostBoot.Start takes it: the modules the host constructed for it.</summary>
[ApiAudience(ApiAudiences.Host)]
public interface IHostPlatform
{
    /// <summary>The platform's modules in boot-list order, dependencies first; the project's package modules and the game's follow them. A usergame sees them in its UsergameContext when choosing its modules, and modules find their peers with Engine.Module.</summary>
    IReadOnlyList<IModule> Modules { get; }
}

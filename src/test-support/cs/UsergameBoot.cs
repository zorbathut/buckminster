using System.Collections.Generic;
using System.Linq;
using Buckminster.Host;

namespace Buckminster.Tests;

/// <summary>A game's boot list as a host composes it, for the game's tests to hand an <see cref="EngineScope"/>: the host's modules (a test harness's), then the project's package modules, then the usergame's, and the module running its Started and Stopping, so the tests run the game as the host would.</summary>
public static class UsergameBoot
{
    private sealed class Platform : IHostPlatform
    {
        public Platform(IReadOnlyList<IModule> modules)
        {
            Modules = modules;
        }

        public IReadOnlyList<IModule> Modules { get; }
    }

    /// <summary>The boot list for <paramref name="usergame"/>, as HostBoot.BootList composes it (Compose runs here, once), with the project name "test", which is what the game's context reports. Hand it to the scope whole: a module appended after it would initialize after the usergame's Started.</summary>
    public static IModule[] BootList(IUsergame usergame, IReadOnlyList<IModule> hostModules, IReadOnlyList<IModule> packageModules)
    {
        return HostBoot.BootList("test", usergame, packageModules, new Platform(hostModules)).ToArray();
    }
}

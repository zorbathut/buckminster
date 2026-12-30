using System;
using System.Collections.Generic;

namespace Buckminster.Usergame.FixtureAudience;

// The fixture's entry: it names core's host-facing IHostPlatform, which compiles only because project.xml opts into the host-facing API, then leaves the run to the stage's window.
public sealed class UsergameFixtureAudience : IUsergame
{
    public IEnumerable<IModule> Compose(UsergameContext context)
    {
        _ = typeof(Buckminster.Host.IHostPlatform);
        return Array.Empty<IModule>();
    }
}

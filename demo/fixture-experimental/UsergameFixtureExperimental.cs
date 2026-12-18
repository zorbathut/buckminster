using System;
using System.Collections.Generic;

namespace Buckminster.Usergame.FixtureExperimental;

// The fixture's entry: it calls core's experimental probe, which compiles only because project.xml opts into core/Probe, then leaves the run to the stage's window.
public sealed class UsergameFixtureExperimental : IUsergame
{
    public IEnumerable<IModule> Modules(UsergameContext context)
    {
        if (ExperimentalProbe.Twice(21) != 42)
        {
            throw new InvalidOperationException("core's experimental probe answered wrong");
        }
        return Array.Empty<IModule>();
    }
}

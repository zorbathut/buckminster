using System;
using System.Collections.Generic;

namespace Buckminster;

// The hosts' shared bootstrap: the boot list (the host's platform modules, then the usergame's, or for a project with no code the host's stand-in) and the engine configuration every host runs with. One home so the hosts can't drift apart; what stays per host is creating the platform and driving MainLoop (a sleeping loop on desktop, requestAnimationFrame on web). Not usergame loading: the host still hands over a usergame it was built with (PLAN "Usergame loading and the shippable host").
internal static class HostBootstrap
{
    public static void Initialize(string projectName, IUsergame? usergame, IReadOnlyList<IModule> platformModules, Func<IModule>? noCodeModule)
    {
        List<IModule> modules = new List<IModule>(platformModules);
        if (usergame != null)
        {
            modules.AddRange(usergame.Modules(new UsergameContext(projectName, modules.ToArray())));
        }
        else if (noCodeModule != null)
        {
            modules.Add(noCodeModule());
        }
        // Info, not Trace: the Rust log crate is process-global, so platform libraries' internal Debug/Trace records (winit's on desktop) flow through this pipeline too.
        //
        // Stderr at Warn is load-bearing beyond the console: the smokes (tools/lib/desktopsmoke.py, tools/lib/windowsmoke.py, and the web page smoke, where stderr is the console's error stream) fail on any, which is how they catch Warn and Error records.
        Engine.Initialize(new EngineConfig { LogLevelMax = LogLevelFilter.Info, LogBufferCapacity = 1024, LogStderrLevelMax = LogLevelFilter.Warn, LogStacktraceLevelMax = LogLevelFilter.Error }, record =>
        {
            Console.WriteLine(record.Format());
            if (record.Trace != null)
            {
                Console.WriteLine(record.Trace);
            }
        }, modules);
    }
}

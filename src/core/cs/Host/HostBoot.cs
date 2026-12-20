using System;
using System.Collections.Generic;
using Buckminster.Ffi;

namespace Buckminster.Host;

/// <summary>Core's half of starting a project: what a host calls once its platform is up. The host then drives the loop (MainLoop.Iterate at its platform's cadence until Engine.ExitQueued, then Engine.Shutdown).</summary>
[ApiAudience(ApiAudiences.Host)]
public static class HostBoot
{
    /// <summary>Initializes the engine for a project: the platform's modules, then the package modules (each module a package in the project's closure declares, which the project's generated executable constructs, in closure order), then the usergame's, if the project has code (those it composes, then one running its Started and Stopping around them), with the engine configuration and console log sink every host runs with. A project with no code runs on its package modules alone, one of which may open a window. Every run has a platform, a headless one included (one with no windows, no events and no pads), so every package module boots on every run. Usergame loading is not here yet: the host hands over a usergame it was built with (PLAN "Usergame loading and the shippable host").</summary>
    public static void Start(string projectName, IUsergame? usergame, IReadOnlyList<IModule> packageModules, IHostPlatform platform)
    {
        Engine.Initialize(Config, WriteToConsole, BootList(projectName, usergame, packageModules, platform));
    }

    // Info, not Trace: the Rust log crate is process-global, so platform libraries' internal Debug/Trace records (winit's on desktop) flow through this pipeline too.
    //
    // Stderr at Warn is load-bearing beyond the console: the smokes (tools/lib/desktopsmoke.py, tools/lib/windowsmoke.py, and the web page smoke, where stderr is the console's error stream) fail on any, which is how they catch Warn and Error records.
    //
    // LogLevelMax at Info is load-bearing too: the project smokes (tools/lib/projectsmoke.py) wait for an Info record, the RLL's first present, so a quieter threshold fails every one of them.
    private static EngineConfig Config
    {
        get { return new EngineConfig { LogLevelMax = LogLevelFilter.Info, LogBufferCapacity = 1024, LogStderrLevelMax = LogLevelFilter.Warn, LogStacktraceLevelMax = LogLevelFilter.Error }; }
    }

    /// <summary>The boot list Start initializes the engine with, for a host composing its own engine (its own configuration or log sink): the platform's modules, the package modules, then, with a usergame, the modules it composes (its Compose runs here, once) and one of core's running its Started and Stopping, which must stay last. Hand it to Engine.Initialize unchanged.</summary>
    public static IReadOnlyList<IModule> BootList(string projectName, IUsergame? usergame, IReadOnlyList<IModule> packageModules, IHostPlatform platform)
    {
        List<IModule> modules = new List<IModule>(platform.Modules);
        modules.AddRange(packageModules);
        if (usergame != null)
        {
            modules.AddRange(usergame.Compose(new UsergameContext(projectName, platform.Modules, packageModules)));
            modules.Add(new ModuleUsergame(usergame, modules));
        }
        return modules;
    }

    private static void WriteToConsole(LogRecord record)
    {
        Console.WriteLine(record.Format());
        if (record.Trace != null)
        {
            Console.WriteLine(record.Trace);
        }
    }
}

using System;
using System.Collections.Generic;

namespace Buckminster.Host;

/// <summary>Core's half of starting a project: what a host calls once its platform is up. The host then drives the loop (MainLoop.Iterate at its platform's cadence until Engine.ExitQueued, then Engine.Shutdown).</summary>
public static class HostBoot
{
    /// <summary>Initializes the engine for a project: the platform's modules, then the package modules (each module a package in the project's closure declares, which the project's generated executable constructs, in closure order), then the usergame's (or, for a project with no code, the platform's no-code module), with the engine configuration and console log sink every host runs with. A null platform is a headless run, which boots no package modules, since they build on the platform's seams, and where a project with no code boots no modules at all. Usergame loading is not here yet: the host hands over a usergame it was built with (PLAN "Usergame loading and the shippable host").</summary>
    public static void Start(string projectName, IUsergame? usergame, IReadOnlyList<IModule> packageModules, IHostPlatform? platform)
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

    // Separate from Start so tests can check the composition under their own engine scope.
    internal static IReadOnlyList<IModule> BootList(string projectName, IUsergame? usergame, IReadOnlyList<IModule> packageModules, IHostPlatform? platform)
    {
        IReadOnlyList<IModule> hostModules = platform?.Modules ?? Array.Empty<IModule>();
        IReadOnlyList<IModule> booted = platform != null ? packageModules : Array.Empty<IModule>();
        List<IModule> modules = new List<IModule>(hostModules);
        modules.AddRange(booted);
        if (usergame != null)
        {
            modules.AddRange(usergame.Modules(new UsergameContext(projectName, hostModules, booted)));
        }
        else if (platform != null)
        {
            modules.Add(platform.NoCodeModule(projectName));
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

using System;
using System.Collections.Generic;
using System.Threading;
using Buckminster.Host.Desktop;
using Buckminster.Host.Desktop.Ffi;

namespace Buckminster;

/// <summary>The desktop host's bootstrap: what a project's generated executable calls. Run's composition is public pieces (CreatePlatform, Engine, MainLoop) plus two host-internal extras a bootstrap of one's own can do without: a startup FFI self-check and the no-code project's default window. An executable that wants a different bootstrap composes the public pieces itself.</summary>
public static class HostDesktop
{
    /// <summary>The platform modules for a windowed run. The platform layer is a process singleton bound to the first thread that pumps it, so call this once per process, from the thread that will run the loop.</summary>
    public static HostDesktopPlatform CreatePlatform()
    {
        return new HostDesktopPlatform();
    }

    /// <summary>Runs a project to completion and returns the process exit code. Arguments: none for a windowed run, --headless for one with no platform (the usergame then finds no ModuleWindow). A null usergame is a project with no code: windowed, it opens a window titled projectName that quits on close; headless, it idles until killed.</summary>
    public static int Run(string projectName, IUsergame? usergame, string[] args)
    {
        // --headless: no platform, so display-less CI can run a usergame's headless composition. Anything else is an error, not a silent windowed run.
        bool headless = false;
        foreach (string arg in args)
        {
            if (arg == "--headless")
            {
                headless = true;
            }
            else
            {
                Console.Error.WriteLine($"unknown argument '{arg}' (the only recognized argument is --headless)");
                return 1;
            }
        }
        // Multi-crate canary: a broken FFI pipeline for non-core crates fails the run at startup instead of lurking until the first real host export.
        int probe = Native.TestHostProbe(20);
        if (probe != 41)
        {
            Console.Error.WriteLine($"host probe returned {probe}, expected 41 -- the multi-crate FFI pipeline is broken");
            return 1;
        }
        List<IModule> modules = new List<IModule>();
        HostDesktopPlatform? platform = null;
        if (!headless)
        {
            platform = CreatePlatform();
            modules.AddRange(platform.Modules);
        }
        if (usergame != null)
        {
            modules.AddRange(usergame.Modules(new UsergameContext(projectName, modules.ToArray())));
        }
        else if (platform != null)
        {
            modules.Add(new ModuleWindowDefault(platform.ModuleWindow, projectName));
        }
        // Info, not Trace: the Rust log crate is process-global, so winit's internal Debug/Trace records flow through this pipeline too.
        //
        // Stderr at Warn is load-bearing beyond the console: the desktop smokes (tools/lib/desktopsmoke.py, and tools/lib/windowsmoke.py for the windowed run) fail on any stderr, which is how they catch Warn and Error records.
        Engine.Initialize(new EngineConfig { LogLevelMax = LogLevelFilter.Info, LogBufferCapacity = 1024, LogStderrLevelMax = LogLevelFilter.Warn, LogStacktraceLevelMax = LogLevelFilter.Error }, record =>
        {
            Console.WriteLine(record.Format());
            if (record.Trace != null)
            {
                Console.WriteLine(record.Trace);
            }
        }, modules);
        // MainLoop never blocks and the platform pump is non-blocking, so an unslept loop is a 100%-CPU spin; the sleep is a placeholder until render pacing/vsync exists. A headless usergame runs unslept, so the headless smoke's 100 ticks take ~1.7s; a headless run with no usergame never exits, so it sleeps rather than spin until killed.
        bool unslept = headless && usergame != null;
        while (!Engine.ExitQueued)
        {
            MainLoop.Iterate();
            if (!unslept)
            {
                Thread.Sleep(10);
            }
        }
        Console.WriteLine($"{projectName}: finished after {Engine.TickCount} ticks, shutting down clean");
        // The desktop smokes match this line exactly. MainLoop stops a tick burst at ExitQueued, so the count can't overshoot the tick that queued exit.
        Console.WriteLine($"BUCKMINSTER-EXIT ticks={Engine.TickCount}");
        Engine.Shutdown();
        return 0;
    }
}

using System;
using System.Collections.Generic;
using Buckminster;
using Buckminster.Host.Desktop.Ffi;
using Buckminster.Usergame.Demo;

namespace Buckminster.Host.Desktop;

// The desktop host and executor. Its whole job: assemble the boot list, Engine.Initialize, drive MainLoop.Iterate at the platform's cadence, Engine.Shutdown. Pacing lives in MainLoop; the host owns only the heartbeat. The usergame arrives by static ProjectReference, the degenerate case of usergame loading.
internal static class Program
{
    private static int Main(string[] args)
    {
        // --headless: the smoke composition (100 ticks and out) that display-less CI runs. No argument: the windowed demo. Anything else is an error, not a silent windowed run.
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
        // Multi-crate canary: a broken FFI pipeline for non-core crates fails the smoke run instead of lurking until the first real host export.
        int probe = Native.TestHostProbe(20);
        if (probe != 41)
        {
            Console.Error.WriteLine($"host probe returned {probe}, expected 41 -- the multi-crate FFI pipeline is broken");
            return 1;
        }
        // The host constructs the platform plumbing and the pre-wired ModuleWindow; the usergame reaches windowing only through ModuleWindow, a windowing type, never host types.
        List<IModule> modules = new List<IModule>();
        if (headless)
        {
            modules.AddRange(UsergameDemo.Modules());
        }
        else
        {
            ModulePlatformDesktop platform = new ModulePlatformDesktop();
            ModuleEvents events = new ModuleEvents(platform);
            ModuleWindow moduleWindow = new ModuleWindow(events, platform);
            modules.Add(platform);
            modules.Add(events);
            modules.Add(moduleWindow);
            IModule[] usergame = UsergameDemo.ModulesWindowed(moduleWindow);
            modules.AddRange(usergame);
            // The demo's render half lives host-side (see ModuleDemoSurface); found by type rather than position.
            foreach (IModule module in usergame)
            {
                if (module is ModuleDemoWindowed windowed)
                {
                    modules.Add(new ModuleDemoSurface(windowed));
                }
            }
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
        while (!Engine.ExitQueued)
        {
            MainLoop.Iterate();
            if (!headless)
            {
                // MainLoop never blocks and the platform pump is non-blocking, so an unslept loop is a 100%-CPU spin. Placeholder until render pacing/vsync exists. Headless runs unslept to tick 100 (~1.7s).
                System.Threading.Thread.Sleep(10);
            }
        }
        Console.WriteLine($"Buckminster.Host.Desktop: usergame finished after {Engine.TickCount} ticks, shutting down clean");
        // The test-all smoke row matches this sentinel exactly. Exactly 100 because MainLoop stops a tick burst at ExitQueued, so a CI stall cannot overshoot.
        Console.WriteLine($"BUCKMINSTER-DEMO-EXIT ticks={Engine.TickCount}");
        Engine.Shutdown();
        return 0;
    }
}

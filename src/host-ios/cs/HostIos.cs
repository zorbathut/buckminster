using System;
using System.Collections.Generic;
using Buckminster.Host.Ios.Ffi;

namespace Buckminster.Host.Ios;

/// <summary>The iOS host's bootstrap: what a project's generated iOS executable calls. The engine starts when the app is first shown, once a process, and iterates once per display refresh while the app is shown.</summary>
public static class HostIos
{
    /// <summary>Runs a project, on the process's main thread. Once the app is up this never returns: UIKit owns the loop, and the process ends when a module queues exit. Returns an exit code only for arguments it refuses. The package modules are those of the project's closure, constructed by its generated executable (HostBoot.Start), and a null usergame is a project with no code. Arguments: none for a run in the app's window, --headless for one on the headless platform (HostHeadlessPlatform).</summary>
    public static int Run(string projectName, IUsergame? usergame, IReadOnlyList<IModule> packageModules, string[] args)
    {
        ConsoleStream.Install();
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
        bool started = false;
        HostFrames.Register(() =>
        {
            // In the first frame rather than before UIKit, so the engine starts only once the app is shown.
            if (!started)
            {
                HostBoot.Start(projectName, usergame, packageModules, headless ? new HostHeadlessPlatform() : new HostIosPlatform());
                started = true;
            }
            return Frame(projectName, headless);
        });
        Native.IosAppRun();
        throw new InvalidOperationException("UIKit returned from running the app, which it never does");
    }

    // One engine iteration per display refresh. False stops the frames, and the process with them.
    private static bool Frame(string projectName, bool headless)
    {
        MainLoop.Iterate();
        if (!Engine.ExitQueued)
        {
            return true;
        }
        // A quit ends the run as the system would, through a suspension, which is where a game saves (ARCHITECTURE.md "What a phone's host must do"); one already suspended isn't told again. The headless platform has no events to tell it by.
        if (!headless)
        {
            Native.IosAppSuspend();
            MainLoop.Iterate();
        }
        ulong ticks = Engine.TickCount;
        Console.WriteLine($"{projectName}: finished after {ticks} ticks, shutting down");
        Engine.Shutdown();
        // The smokes match this line exactly, as the desktop host's. Last, since an app's exit code reaches nobody: it alone says that the run ended well, the shutdown included.
        Console.WriteLine($"BUCKMINSTER-EXIT ticks={ticks}");
        return false;
    }
}

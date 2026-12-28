using System;
using Buckminster.Ffi;

namespace Buckminster.Host;

/// <summary>What every phone host's run shares (ARCHITECTURE.md "What a phone's host must do"): its frames, and how it ends.</summary>
[ApiAudience(ApiAudiences.Host)]
public static class HostPhone
{
    /// <summary>One frame of a phone's app, what its host's frame callback does (HostFrames.Register): an engine iteration, and once a module queued exit, the end of the run, after which it returns false, for the host to end the process. A host whose app the system closed for good queues that exit itself.</summary>
    /// <param name="projectName">Names the run in the lines that say it ended.</param>
    /// <param name="suspend">Has the host's platform queue what leaving the screen would, or nothing when the app is suspended already: a quit ends the run as the system would, through a suspension, which is where a game saves. Null on the headless platform, which has no events to tell of one.</param>
    public static bool Frame(string projectName, Action? suspend)
    {
        MainLoop.Iterate();
        if (!Engine.ExitQueued)
        {
            return true;
        }
        if (suspend != null)
        {
            suspend();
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

using System.Runtime.CompilerServices;

namespace Buckminster;

// Dec's stack limits, chosen as Dec loads, before anything can use it: browser limits everywhere (owner call, 2026-12-18), so a desktop run refuses nesting a browser's stack couldn't take, rather than a game finding out on the web. Dec refuses to work in a browser until a choice is made, so this can't wait for a module's Initialize. A game may choose again (last call wins), at the cost of saves the other limits can't read.
internal static class DecLimits
{
    // CA2255 warns libraries off module initializers, which run when the assembly loads; that's the point here, since the engine's code isn't the only caller of Dec (a game's own saves) and nothing else runs before every one of them.
#pragma warning disable CA2255
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Choose()
    {
        Dec.Config.SetEnvironmentLimits(Dec.Config.EnvironmentLimits.BrowserLimitsForced);
    }
}

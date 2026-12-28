using System;
using System.IO;

namespace Buckminster;

/// <summary>Where the running game's own files are: its project's <c>content/</c> directory, read with plain <see cref="System.IO"/> on every host. The engine names no files and resolves no paths: a game finds its files by its own paths under <see cref="Directory"/>.</summary>
public static class Content
{
    // The runtime option the generated project glue sets (tools/lib/projectgen.py), or a host as it starts (HostContent).
    internal const string Option = "Buckminster.ContentDirectory";

    /// <summary>The absolute path of the content directory. During development, the desktop executable and the game's tests read the project's <c>content/</c> in place; an export copies it beside the executable; on web it is staged into the runtime's in-memory filesystem before the game starts, where writes don't persist; on Android it is unpacked from the app at the first start, and read-only. Needs no engine. Throws <see cref="InvalidOperationException"/> in a process the tooling didn't set one for, such as a project with no <c>content/</c> directory.</summary>
    public static string Directory
    {
        get
        {
            if (AppContext.GetData(Option) is not string path || path.Length == 0)
            {
                throw new InvalidOperationException($"this process has no content directory: the tooling sets one ({Option}) for a project that has a content/ directory");
            }
            return Path.GetFullPath(path, AppContext.BaseDirectory);
        }
    }
}

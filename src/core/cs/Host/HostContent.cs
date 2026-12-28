using System;
using Buckminster.Ffi;

namespace Buckminster.Host;

/// <summary>Where a host put the game's own files, for one that knows only once it runs, as an app whose package holds them in an archive. Every other build says so in the project's runtime options (tools/lib/projectgen.py).</summary>
[ApiAudience(ApiAudiences.Host)]
public static class HostContent
{
    /// <summary>Makes `directory` what <see cref="Content.Directory"/> names, before the engine starts.</summary>
    public static void SetDirectory(string directory)
    {
        AppContext.SetData(Content.Option, directory);
    }
}

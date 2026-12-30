using System.Collections.Generic;
using System.IO;

namespace Buckminster.Host.Android;

/// <summary>What the Android host needs of the app it runs in, which Android's own framework answers (src/host-android-app). Called on the engine's thread, but for an <see cref="End"/> that comes before there is one. It may never wait for Android's UI thread, since that one waits for it: what has to happen there is posted.</summary>
public interface IAndroidApp
{
    string ProjectName { get; }

    /// <summary>The project's usergame, or null for a project with no code. Called once a process.</summary>
    IUsergame? CreateUsergame();

    /// <summary>The package modules of the project's closure, in its order. Called once a process.</summary>
    IReadOnlyList<IModule> CreateModules();

    /// <summary>A private folder of the app's that Android leaves out of the backups it makes of apps.</summary>
    string UnbackedDirectory { get; }

    /// <summary>A private folder of the app's whose files Android backs up as the app's rules say (tools/lib/projectgen.py).</summary>
    string FilesDirectory { get; }

    /// <summary>A private folder of the app's that Android empties when the device runs short of space, and the user may at any time.</summary>
    string CacheDirectory { get; }

    /// <summary>Opens a file the app's package carries, or null when it has none of the name.</summary>
    Stream? OpenPackaged(string name);

    /// <summary>Names the app where Android lists those the user may switch to.</summary>
    void SetTitle(string title);

    /// <summary>Puts the app in the background, where the user left it for another.</summary>
    void EnterBackground();

    /// <summary>The run is over, its output written: closes the app's activity, if one is left, and ends the process. An activity that missed the run (AndroidActivity.RunMissed) stays, for another process to run in.</summary>
    void End();
}

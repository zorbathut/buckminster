using System;
using System.IO;
using System.Runtime.Versioning;
using System.Threading;
using Buckminster.Host.Android.Ffi;

namespace Buckminster.Host.Android;

/// <summary>The Android host's bootstrap: what the app calls as Android makes its first activity. The engine runs on a thread of its own, once a process, whatever activities come and go: it starts when one is first on the screen with a window to draw in, and iterates once per display refresh while one is there.</summary>
[UnsupportedOSPlatform("windows")]
public static class HostAndroid
{
    // What a desktop's main thread has, so a game's recursion goes as deep.
    private const int StackSize = 8 * 1024 * 1024;
    // What the package of a project with content carries (tools/lib/androidapp.py): its files, and the digest that names them.
    private const string ContentArchive = "content.zip";
    private const string ContentDigest = "content.digest";

    /// <summary>Starts the engine's thread, which runs `app`'s project until a module queues exit or the last activity closes, then ends the app. Arguments: none for a run in the app's window, --headless for one on the headless platform (HostHeadlessPlatform).</summary>
    public static void Start(IAndroidApp app, string[] args)
    {
        Native.AndroidStreamsBegin();
        HostConsole.UseProcessStreams();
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
                Native.AndroidAppRefuse();
                End(app);
                return;
            }
        }
        new Thread(() => Run(app, headless), StackSize) { Name = "engine" }.Start();
    }

    private static void Run(IAndroidApp app, bool headless)
    {
        bool started = false;
        bool ready = false;
        HostFrames.Register(() =>
        {
            // In the first frame, so the engine starts only once the app has a window, and an app that leaves the screen meanwhile doesn't have Android's UI thread wait for the start.
            if (!started)
            {
                PrepareContent(app);
                // "saves" is the one folder the app's backup rules name (tools/lib/projectgen.py).
                HostStorage.SetDirectories(Path.Combine(app.FilesDirectory, "saves"), Path.Combine(app.UnbackedDirectory, "device"), Path.Combine(app.CacheDirectory, "game"));
                HostBoot.Start(app.ProjectName, app.CreateUsergame(), app.CreateModules(), headless ? new HostHeadlessPlatform() : new HostAndroidPlatform(app));
                started = true;
            }
            if (Native.AndroidAppEnding())
            {
                Engine.QueueExit();
            }
            bool more = HostPhone.Frame(app.ProjectName, headless ? null : Native.AndroidAppSuspend);
            if (more && !ready && Engine.IsReady)
            {
                ready = true;
                Native.AndroidAppReady();
            }
            return more;
        });
        Native.AndroidAppRun(headless);
        End(app);
    }

    private static void End(IAndroidApp app)
    {
        Native.AndroidStreamsEnd();
        app.End();
    }

    private static void PrepareContent(IAndroidApp app)
    {
        using Stream? digest = app.OpenPackaged(ContentDigest);
        if (digest == null)
        {
            // A project without content.
            return;
        }
        using StreamReader reader = new StreamReader(digest);
        Stream OpenArchive()
        {
            return app.OpenPackaged(ContentArchive) ?? throw new InvalidOperationException($"the app's package has {ContentDigest} but no {ContentArchive}");
        }
        HostContent.SetDirectory(ContentUnpacked.Prepare(Path.Combine(app.UnbackedDirectory, "content"), reader.ReadToEnd().Trim(), OpenArchive));
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using Android.App;
using Android.Content;
using Android.OS;
using Android.Runtime;
using Buckminster.Host.Android;

namespace Buckminster.Host.AndroidApp;

/// <summary>The app's process as Android knows it, which a project's generated app derives from, saying only what the project is. The game's run is its, whatever activities come and go (HostAndroid).</summary>
public abstract class GameApplication : Application, IAndroidApp
{
    private readonly Handler uiThread = new Handler(Looper.MainLooper!);
    // The newest activity, while one is left: the UI thread's.
    private GameActivity? activity;
    private bool started;
    private bool ended;

    protected GameApplication(IntPtr handle, JniHandleOwnership ownership) : base(handle, ownership)
    {
    }

    public abstract string ProjectName { get; }

    public abstract IUsergame? CreateUsergame();

    public abstract IReadOnlyList<IModule> CreateModules();

    string IAndroidApp.UnbackedDirectory
    {
        get { return NoBackupFilesDir!.AbsolutePath; }
    }

    string IAndroidApp.FilesDirectory
    {
        get { return FilesDir!.AbsolutePath; }
    }

    string IAndroidApp.CacheDirectory
    {
        get { return CacheDir!.AbsolutePath; }
    }

    Stream? IAndroidApp.OpenPackaged(string name)
    {
        try
        {
            return Assets!.Open(name);
        }
        catch (Java.IO.FileNotFoundException)
        {
            // How Android says that there is none.
            return null;
        }
    }

    // Android made an activity; the first starts the run, with the arguments it was launched with.
    internal void Created(GameActivity created, string[] args)
    {
        if (ended)
        {
            // Launched again while the last of the run's activities was closing. The process has had its run; Android, which hasn't finished this launch, makes the activity anew in another.
            Process.KillProcess(Process.MyPid());
        }
        activity = created;
        if (!started)
        {
            started = true;
            HostAndroid.Start(this, args);
        }
    }

    internal void Destroyed(GameActivity destroyed)
    {
        if (activity == destroyed)
        {
            activity = null;
        }
        EndProcess();
    }

    void IAndroidApp.SetTitle(string title)
    {
        uiThread.Post(() => activity?.SetTaskDescription(new ActivityManager.TaskDescription.Builder().SetLabel(title).Build()));
    }

    void IAndroidApp.EnterBackground()
    {
        uiThread.Post(() => activity?.MoveTaskToBack(true));
    }

    void IAndroidApp.End()
    {
        uiThread.Post(() =>
        {
            ended = true;
            if (RunAnewIfMissed())
            {
                return;
            }
            // Its end comes back as Destroyed. A process that ended under an activity on the screen would look to Android like a crash.
            activity?.FinishAndRemoveTask();
            EndProcess();
        });
    }

    // Before the run's end was heard of here, End sees to it.
    internal void LaunchedAgain()
    {
        if (ended)
        {
            RunAnewIfMissed();
        }
    }

    // For an app launched as its run was ending: ends the process, and Android makes another.
    private bool RunAnewIfMissed()
    {
        if (activity == null || !activity.RunMissed())
        {
            return false;
        }
        // Android drops an activity on the screen whose process ends, but not one it was only just asked for, which it then makes in another.
        activity.StartActivity(new Intent(activity.Intent!).AddFlags(ActivityFlags.NewTask | ActivityFlags.ClearTask));
        Process.KillProcess(Process.MyPid());
        return true;
    }

    // Statics never outlive a run, so neither does the process.
    private void EndProcess()
    {
        if (ended && activity == null)
        {
            // At once: exiting would run the native libraries' teardown under threads that still use them.
            Process.KillProcess(Process.MyPid());
        }
    }
}

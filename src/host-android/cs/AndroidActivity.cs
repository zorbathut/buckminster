using System;
using System.Threading;
using Buckminster.Host.Android.Ffi;
using Buckminster.Input;
using Buckminster.Os;

namespace Buckminster.Host.Android;

/// <summary>One of Android's activities as the engine knows it: what Android tells it, on the UI thread, goes through here to the engine's. The run goes on in the newest, so what an older one still reports changes nothing. Constructed as Android creates the activity.</summary>
public sealed class AndroidActivity
{
    private static long last;

    private readonly ulong id = (ulong)Interlocked.Increment(ref last);

    public AndroidActivity()
    {
        Native.AndroidActivityAttached(id);
    }

    /// <summary>The activity is gone, `forGood` when it was closed rather than taken back by Android, which may make it again. For good ends the run, if no newer one took it over.</summary>
    public void Detached(bool forGood)
    {
        Native.AndroidActivityDetached(id, forGood);
    }

    /// <summary>The app was launched again and Android, rather than make another activity, told this one. Ask <see cref="RunMissed"/> next, since the run may be over by now.</summary>
    public void Launched()
    {
        Native.AndroidActivityLaunched(id);
    }

    /// <summary>Whether the activity was made, or the app launched again into it, too late for the run, which was over before it could go on: it needs another process, with a run of its own.</summary>
    public bool RunMissed()
    {
        return Native.AndroidActivityRunMissed(id);
    }

    public void Shown()
    {
        Native.AndroidActivityShown(id);
    }

    /// <summary>The activity left the screen, after which Android may end the process. Waits until the game has suspended, which is when it saves, but only a few seconds.</summary>
    public void Hidden()
    {
        Native.AndroidActivityHidden(id);
    }

    public void Focused(bool focused)
    {
        Native.AndroidActivityFocused(id, focused);
    }

    /// <summary>The activity's size in physical pixels, the pixels in one of Android's density-independent ones, and what the system may cover of it: before its window is given, and whenever one changes.</summary>
    public void LaidOut(int width, int height, float scale, Insets safeArea)
    {
        Native.AndroidActivityLaidOut(id, (uint)width, (uint)height, scale, (uint)safeArea.Left, (uint)safeArea.Top, (uint)safeArea.Right, (uint)safeArea.Bottom);
    }

    /// <summary>The activity has a window to draw in: the JNI handle of its android.view.Surface, and this thread's JNI environment.</summary>
    public void WindowGiven(IntPtr jniEnvironment, IntPtr surface)
    {
        Native.AndroidActivityWindowGiven(id, (ulong)jniEnvironment, (ulong)surface);
    }

    /// <summary>Android takes the window back as soon as this returns, which it does once nothing draws there.</summary>
    public void WindowTaken()
    {
        Native.AndroidActivityWindowTaken(id);
    }

    /// <summary>A finger landed, moved or lifted, or, `cancelled`, was taken over by Android; `finger` tells it from the others down at once.</summary>
    public void Touched(TouchPhase phase, bool cancelled, int finger, float x, float y)
    {
        Native.AndroidActivityTouched(id, phase, cancelled, finger, x, y);
    }

    /// <summary>A keyboard's key went down, repeated or came up, as Android's KeyEvent has it: `character` is what it types with no modifiers. Not Back, nor a gamepad's button.</summary>
    public void Key(int scanCode, int keyCode, int character, bool pressed, bool repeat, int metaState)
    {
        Native.AndroidActivityKey(id, scanCode, keyCode, character, pressed, repeat, metaState);
    }

    /// <summary>Where the mouse is, in physical pixels, whether that is `over` the activity or it just left, and the buttons that are down, as Android's MotionEvent has them.</summary>
    public void Moused(bool over, float x, float y, int buttonState, int metaState)
    {
        Native.AndroidActivityMoused(id, over, x, y, buttonState, metaState);
    }

    /// <summary>The mouse's wheel turned, by notches: `deltaX` right, `deltaY` away from the user.</summary>
    public void Wheeled(float deltaX, float deltaY, int metaState)
    {
        Native.AndroidActivityWheeled(id, deltaX, deltaY, metaState);
    }

    public void BackRequested()
    {
        Native.AndroidActivityBackRequested(id);
    }
}

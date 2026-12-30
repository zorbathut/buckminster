using System;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Content.Res;
using Android.Graphics;
using Android.OS;
using Android.Runtime;
using Android.Views;
using Android.Window;
using Buckminster.Host.Android;
using Buckminster.Input;

namespace Buckminster.Host.AndroidApp;

/// <summary>The app's screen: a surface the game draws in, over the whole of the display, notch included, with the system's bars hidden. It tells the engine what Android tells it, on Android's UI thread, and holds nothing of the game's, so Android may drop it and make another at any time. It asks to be told of the settings that change under it rather than made anew, but for the font size, so that something a tool can change still recreates it (tools/lib/androidsmoke.py).</summary>
[Activity(Name = "buckminster.GameActivity", MainLauncher = true, Exported = true, LaunchMode = LaunchMode.SingleTask, Theme = "@android:style/Theme.DeviceDefault.NoActionBar",
    ConfigurationChanges = ConfigChanges.ColorMode | ConfigChanges.Density | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden | ConfigChanges.LayoutDirection | ConfigChanges.Locale | ConfigChanges.Navigation | ConfigChanges.Orientation | ConfigChanges.ScreenLayout | ConfigChanges.ScreenSize | ConfigChanges.SmallestScreenSize | ConfigChanges.Touchscreen | ConfigChanges.UiMode)]
public sealed class GameActivity : Activity, ISurfaceHolderCallback
{
    // The launch request's extra with the game's arguments.
    private const string ArgumentsExtra = "buckminster.args";
    // MotionEvent.FLAG_CANCELED, which the binding leaves out.
    private const MotionEventFlags FlagCanceled = (MotionEventFlags)0x20;

    private AndroidActivity engine = null!;
    private bool windowGiven;
    private (int Width, int Height) size;
    private Buckminster.Insets safeArea;

    private GameApplication App
    {
        get { return (GameApplication)Application!; }
    }

    protected override void OnCreate(Bundle? state)
    {
        base.OnCreate(state);
        engine = new AndroidActivity();
        Window window = Window!;
        // Later versions give every app the whole display.
        if (!OperatingSystem.IsAndroidVersionAtLeast(35))
        {
            window.SetDecorFitsSystemWindows(false);
        }
        window.Attributes!.LayoutInDisplayCutoutMode = LayoutInDisplayCutoutMode.Always;
        SurfaceView view = new SurfaceView(this);
        view.Holder!.AddCallback(this);
        view.SetOnApplyWindowInsetsListener(new InsetsListener(this));
        SetContentView(view);
        IWindowInsetsController bars = window.InsetsController!;
        bars.SystemBarsBehavior = (int)WindowInsetsControllerBehavior.ShowTransientBarsBySwipe;
        bars.Hide(WindowInsets.Type.SystemBars());
        OnBackInvokedDispatcher.RegisterOnBackInvokedCallback(IOnBackInvokedDispatcher.PriorityDefault, new BackCallback(this));
        App.Created(this, Arguments());
    }

    // Only a build for development takes any, since every app on the device can send a launch request.
    private string[] Arguments()
    {
        if ((ApplicationInfo!.Flags & ApplicationInfoFlags.Debuggable) == 0)
        {
            return Array.Empty<string>();
        }
        return Intent?.GetStringArrayExtra(ArgumentsExtra) ?? Array.Empty<string>();
    }

    // Launched again while it is there. As it closes too, when Android still counts it as the app's screen.
    protected override void OnNewIntent(Intent? launch)
    {
        base.OnNewIntent(launch);
        // For a run of its own to start from, if it needs one.
        Intent = launch;
        engine.Launched();
        App.LaunchedAgain();
    }

    protected override void OnStart()
    {
        base.OnStart();
        engine.Shown();
    }

    protected override void OnStop()
    {
        engine.Hidden();
        base.OnStop();
    }

    protected override void OnDestroy()
    {
        engine.Detached(IsFinishing);
        base.OnDestroy();
        App.Destroyed(this);
    }

    public override void OnWindowFocusChanged(bool focused)
    {
        base.OnWindowFocusChanged(focused);
        engine.Focused(focused);
    }

    public void SurfaceCreated(ISurfaceHolder holder)
    {
        // The window is given with its size, which comes with SurfaceChanged, always right after.
    }

    public void SurfaceChanged(ISurfaceHolder holder, [GeneratedEnum] Format format, int width, int height)
    {
        size = (width, height);
        ReportLayout();
        if (!windowGiven)
        {
            windowGiven = true;
            Surface surface = holder.Surface!;
            engine.WindowGiven(JNIEnv.Handle, surface.Handle);
            // Its handle goes with it.
            GC.KeepAlive(surface);
        }
    }

    public void SurfaceDestroyed(ISurfaceHolder holder)
    {
        windowGiven = false;
        engine.WindowTaken();
    }

    public override void OnConfigurationChanged(Configuration changed)
    {
        base.OnConfigurationChanged(changed);
        // The scale may be another while the size stays.
        ReportLayout();
    }

    /// <summary>Whether the activity, or a launch into it, came too late for the run (AndroidActivity.RunMissed).</summary>
    internal bool RunMissed()
    {
        return engine.RunMissed();
    }

    private void ReportLayout()
    {
        // None before the first surface.
        if (size.Width > 0)
        {
            engine.LaidOut(size.Width, size.Height, Resources!.DisplayMetrics!.Density, safeArea);
        }
    }

    // Before the views, which would move a focus of their own by the arrows and Tab.
    public override bool DispatchKeyEvent(KeyEvent? e)
    {
        // Back comes as BackCallback, whatever sent it. Nor are a gamepad's buttons and D-pad a keyboard's, or a mouse's Forward, which also comes as the button it is.
        if (e!.KeyCode == Keycode.Back || e.IsFromSource(InputSourceType.Gamepad) || e.IsFromSource(InputSourceType.Joystick) || e.IsFromSource(InputSourceType.Mouse))
        {
            return base.DispatchKeyEvent(e);
        }
        if (e.Action == KeyEventActions.Down || e.Action == KeyEventActions.Up)
        {
            engine.Key(e.ScanCode, (int)e.KeyCode, e.GetUnicodeChar(MetaKeyStates.None), e.Action == KeyEventActions.Down, e.RepeatCount > 0, (int)e.MetaState);
        }
        // The volume's and the like, which Android still acts on. It would go back for others left to it, Escape among them.
        return !e.IsSystem || base.DispatchKeyEvent(e);
    }

    // Before the views too: a mouse with no button down, a wheel, and each button's change. Left to them, a right click is Back.
    public override bool DispatchGenericMotionEvent(MotionEvent? e)
    {
        if (!e!.IsFromSource(InputSourceType.Mouse))
        {
            return base.DispatchGenericMotionEvent(e);
        }
        Moused(e);
        if (e.ActionMasked == MotionEventActions.Scroll)
        {
            engine.Wheeled(e.GetAxisValue(Axis.Hscroll), e.GetAxisValue(Axis.Vscroll), (int)e.MetaState);
        }
        return true;
    }

    // Each of Android's reports of the mouse says all there is to say of it.
    private void Moused(MotionEvent e)
    {
        // Android also has it leave as a button goes down, when it goes on as OnTouchEvent's.
        bool over = e.ActionMasked != MotionEventActions.HoverExit || e.ButtonState != 0;
        engine.Moused(over, e.GetX(), e.GetY(), (int)e.ButtonState, (int)e.MetaState);
    }

    public override bool OnTouchEvent(MotionEvent? e)
    {
        // With a button down.
        if (e!.IsFromSource(InputSourceType.Mouse))
        {
            Moused(e);
            return true;
        }
        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
            case MotionEventActions.PointerDown:
                Touched(e, e.ActionIndex, TouchPhase.Down, false);
                break;
            case MotionEventActions.Up:
            case MotionEventActions.PointerUp:
                // A palm Android tells from a finger as it lifts.
                Touched(e, e.ActionIndex, TouchPhase.Up, (e.Flags & FlagCanceled) != 0);
                break;
            case MotionEventActions.Move:
                for (int i = 0; i < e.PointerCount; i++)
                {
                    Touched(e, i, TouchPhase.Move, false);
                }
                break;
            case MotionEventActions.Cancel:
                for (int i = 0; i < e.PointerCount; i++)
                {
                    Touched(e, i, TouchPhase.Up, true);
                }
                break;
        }
        return true;
    }

    private void Touched(MotionEvent e, int index, TouchPhase phase, bool cancelled)
    {
        engine.Touched(phase, cancelled, e.GetPointerId(index), e.GetX(index), e.GetY(index));
    }

    private sealed class InsetsListener : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        private readonly GameActivity activity;

        public InsetsListener(GameActivity activity)
        {
            this.activity = activity;
        }

        public WindowInsets OnApplyWindowInsets(View view, WindowInsets insets)
        {
            global::Android.Graphics.Insets covered = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout());
            activity.safeArea = new Buckminster.Insets(covered.Left, covered.Top, covered.Right, covered.Bottom);
            activity.ReportLayout();
            return WindowInsets.Consumed;
        }
    }

    private sealed class BackCallback : Java.Lang.Object, IOnBackInvokedCallback
    {
        private readonly GameActivity activity;

        public BackCallback(GameActivity activity)
        {
            this.activity = activity;
        }

        public void OnBackInvoked()
        {
            activity.engine.BackRequested();
        }
    }
}

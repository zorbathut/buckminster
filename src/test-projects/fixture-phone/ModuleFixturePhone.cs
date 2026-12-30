using System;
using System.Threading;
using Buckminster.Input;
using Buckminster.Os;
using Buckminster.Stage;
using Buckminster.Ui;

namespace Buckminster.Usergame.FixturePhone;

// A UI on the stage's window, never drawn, with a dialog open that Back closes. S makes the next time the app leaves the screen take SlowSave, Q the shutdown SlowShutdown, and X quits. The phone smokes read its log lines (tools/lib/androidsmoke.py).
public sealed class ModuleFixturePhone : IModule
{
    // Longer than an Android app is waited for as it leaves the screen (src/host-android/rust/app.rs).
    private static readonly TimeSpan SlowSave = TimeSpan.FromSeconds(6);

    // Long enough for a smoke to launch the app again meanwhile, and less than Android's UI thread waits.
    private static readonly TimeSpan SlowShutdown = TimeSpan.FromSeconds(3);

    private readonly ModuleStage stage;
    private readonly UiInput input = new UiInput();
    private UiRoot? root;
    private UiWindowInput? bridge;
    private bool savesSlowly;
    private bool shutsDownSlowly;

    public ModuleFixturePhone(ModuleStage stage)
    {
        this.stage = stage;
    }

    public Type[] Dependencies
    {
        get { return new[] { typeof(ModuleStage) }; }
    }

    public void Initialize()
    {
        if (stage.Window is not Window window)
        {
            return;
        }
        root = new UiRoot(new Vector2F(window.Width, window.Height), 1, null, new Theme());
        Layer layer = root.AddLayer("main", new UiNode());
        layer.Navigation = true;
        UiNode dialog = new UiNode();
        dialog.Modal = true;
        dialog.Layout = new LayoutStack(Axis.Vertical);
        UiNode button = new UiNode();
        button.Focusable = Focusable.Navigation;
        dialog.Add(button);
        Popup? popup = null;
        dialog.Behaviors.Add(new CloseOnBack(() =>
        {
            Log.Info("ModuleFixturePhone: Back closed the dialog");
            layer.Close(popup!);
        }));
        popup = layer.Open(dialog, layer.Root, new Placement(layer.Root, PlacementSide.Bottom, Align.Start, Vector2F.Zero, false, false));
        UiSurface surface = input.AddSurface();
        input.Attach(surface, root);
        bridge = new UiWindowInput(input, surface, window);
        window.Key += (_, key) =>
        {
            if (key.Code == KeyCode.KeyS && key.Pressed)
            {
                savesSlowly = true;
                Log.Info("ModuleFixturePhone: the next save is slow");
            }
            if (key.Code == KeyCode.KeyQ && key.Pressed)
            {
                shutsDownSlowly = true;
                Log.Info("ModuleFixturePhone: the shutdown will be slow");
            }
            if (key.Code == KeyCode.KeyX && key.Pressed)
            {
                Engine.QueueExit();
            }
        };
        window.CloseRequested += _ => Log.Info("ModuleFixturePhone: close requested");
        Engine.Lifecycle += change =>
        {
            if (change == LifecycleEvent.Suspended && savesSlowly)
            {
                savesSlowly = false;
                Thread.Sleep(SlowSave);
                Log.Info("ModuleFixturePhone: the slow save is done");
            }
            if (change == LifecycleEvent.Suspended)
            {
                Log.Info("ModuleFixturePhone: suspended");
            }
        };
        Log.Info("ModuleFixturePhone: a dialog is open");
    }

    public void Shutdown()
    {
        if (shutsDownSlowly)
        {
            Log.Info("ModuleFixturePhone: a slow shutdown");
            Thread.Sleep(SlowShutdown);
        }
        bridge?.Dispose();
        bridge = null;
    }

    public void PumpEvents()
    {
    }

    public void Tick(double dt)
    {
        root?.UpdateLayout();
        input.Update(dt);
    }

    private sealed class CloseOnBack : InputBehavior
    {
        private readonly Action close;

        public CloseOnBack(Action close)
        {
            this.close = close;
        }

        public override void Navigate(NavInput nav)
        {
            if (nav.Action != NavAction.Back)
            {
                return;
            }
            nav.Use();
            if (nav.Phase == NavPhase.Released && !nav.Cancelled)
            {
                close();
            }
        }
    }
}

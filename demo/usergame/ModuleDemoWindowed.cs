using System;
using System.Globalization;
using Buckminster.Input;
using Buckminster.Os;

namespace Buckminster.Usergame.Demo;

// The windowed demo: creates one window (ModuleDemoSurface renders into it), logs every event kind it receives, and on Escape or the close button destroys the window, then queues exit. Windows still live at Engine.Shutdown are destroyed by ModuleWindow's IModule.Shutdown (ARCHITECTURE's shutdown contract); the demo models the cooperative path.
public sealed class ModuleDemoWindowed : IModule
{
    private readonly ModuleWindow moduleWindow;

    public ModuleDemoWindowed(ModuleWindow moduleWindow)
    {
        this.moduleWindow = moduleWindow;
    }

    public Type[] Dependencies
    {
        get { return new[] { typeof(ModuleWindow) }; }
    }

    // For modules that hang state on the demo's window. Null until Initialize runs; stays set after destroy.
    public Window? Window { get; private set; }

    public void Initialize()
    {
        Window window = moduleWindow.CreateWindow("Buckminster demo -- Escape or close button quits", 640, 360);
        Window = window;
        // The windowed smoke (tools/lib/windowsmoke.py) parses these lines: the window creation, and the tails of the key, mouse, focus and resize lines. Mouse moves aren't logged: they would flood an interactive run. Rewording them means updating its step table.
        Log.Info($"ModuleDemoWindowed: window {window.Id} created at {window.Width}x{window.Height}");
        window.Resized += w => Log.Info($"ModuleDemoWindowed: resized to {w.Width}x{w.Height}");
        window.FocusChanged += (w, focused) => Log.Info($"ModuleDemoWindowed: focus {(focused ? "gained" : "lost")}");
        window.CloseRequested += w =>
        {
            Log.Info("ModuleDemoWindowed: close requested");
            Finish(w);
        };
        window.Key += (w, key) =>
        {
            Log.Info($"ModuleDemoWindowed: key {key.Code} {(key.Pressed ? "down" : "up")}{(key.Repeat ? " (repeat)" : "")}{(key.Cancelled ? " (cancelled)" : "")}{(key.Character.Value != 0 ? $" char={key.Character}" : "")} modifiers={key.Modifiers}");
            if (key.Code == KeyCode.Escape && key.Pressed)
            {
                Finish(w);
            }
        };
        window.MouseInsideChanged += (w, inside) => Log.Info($"ModuleDemoWindowed: mouse {(inside ? "inside" : "outside")}");
        window.MouseButton += (w, button) => Log.Info($"ModuleDemoWindowed: mouse {button.Button} {(button.Pressed ? "down" : "up")}{(button.Cancelled ? " (cancelled)" : "")} at {Format(button.Position)} modifiers={button.Modifiers}");
        window.MouseWheel += (w, wheel) => Log.Info($"ModuleDemoWindowed: mouse wheel {Format(wheel.Delta)} at {Format(wheel.Position)} modifiers={wheel.Modifiers}");
    }

    public void Shutdown()
    {
    }

    public void PumpEvents()
    {
    }

    public void Tick(double dt)
    {
    }

    private static string Format(Vector2F value)
    {
        return string.Create(CultureInfo.InvariantCulture, $"{value.X},{value.Y}");
    }

    private static void Finish(Window window)
    {
        Log.Info("ModuleDemoWindowed: shutting down");
        window.Destroy();
        Engine.QueueExit();
    }
}

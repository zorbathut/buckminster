using System;
using System.Collections.Generic;
using System.Globalization;
using Buckminster.Host;
using Buckminster.Input;
using Buckminster.Input.Ffi;
using Buckminster.Os;
using Buckminster.Stage;

namespace Buckminster.Usergame.Demo;

// The windowed demo: logs every event kind the stage's main window receives (ModuleDemoSurface draws into it), the gamepads' included, and on Escape destroys the window, which the stage takes as the quit it also makes of the close button.
public sealed class ModuleDemoWindowed : IModule
{
    private readonly ModuleStage stage;
    private readonly ModuleGamepad gamepads;
    private ulong textSession;
    // The node F5 last moved the stand-in semantics tree's focus to (2, 3, then 4).
    private ulong semanticFocus = 2;

    public ModuleDemoWindowed(ModuleStage stage, ModuleGamepad gamepads)
    {
        this.stage = stage;
        this.gamepads = gamepads;
    }

    public Type[] Dependencies
    {
        get { return new[] { typeof(ModuleStage), typeof(ModuleGamepad) }; }
    }

    public void Initialize()
    {
        if (stage.Window is not Window window)
        {
            // A run with no windows: nothing to log.
            return;
        }
        // The windowed smoke (tools/lib/windowsmoke.py) parses these lines: the window creation, and the tails of the key, text, mouse, touch, focus, resize and scale lines. Mouse and touch moves aren't logged: they would flood an interactive run. Rewording them means updating its step table.
        Log.Info($"ModuleDemoWindowed: window {window.Id} created at {window.Width}x{window.Height} scale {window.Scale.ToString(CultureInfo.InvariantCulture)}");
        window.Resized += w => Log.Info($"ModuleDemoWindowed: resized to {w.Width}x{w.Height}");
        window.ScaleChanged += w => Log.Info($"ModuleDemoWindowed: scale {w.Scale.ToString(CultureInfo.InvariantCulture)}");
        window.SafeAreaChanged += w => Log.Info($"ModuleDemoWindowed: safe area {w.SafeArea.Left},{w.SafeArea.Top},{w.SafeArea.Right},{w.SafeArea.Bottom}");
        window.FocusChanged += (w, focused) => Log.Info($"ModuleDemoWindowed: focus {(focused ? "gained" : "lost")}");
        window.CloseRequested += w =>
        {
            // The window-lost smoke (tools/lib/windowlost.py) matches this line.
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
            // F2 pretends a text field is being edited, so the window's text input (the IME, the web page's text element) turns on; F3 ends it.
            if (key.Code == KeyCode.F2 && key.Pressed && !key.Repeat)
            {
                textSession += 1;
                w.SetTextInput(new TextInputState(textSession, "", 0, 0, new Rect2F(new Vector2F(20, 20), new Vector2F(21, 40))));
            }
            if (key.Code == KeyCode.F3 && key.Pressed)
            {
                w.SetTextInput(null);
            }
            // F4 pushes a stand-in semantics tree (a button and two text fields), and F5 moves its focus on a node, as a UI would push them; the web page smoke checks the page's accessibility mirror against them.
            if (key.Code == KeyCode.F4 && key.Pressed && !key.Repeat)
            {
                semanticFocus = 2;
                w.Semantics()?.Push(DemoSemantics(full: true));
            }
            if (key.Code == KeyCode.F5 && key.Pressed && !key.Repeat)
            {
                semanticFocus = Math.Min(semanticFocus + 1, 4);
                w.Semantics()?.Push(DemoSemantics(full: false));
            }
        };
        window.SemanticsRestarted += w => Log.Info($"ModuleDemoWindowed: semantics {(w.SemanticsActive ? "active" : "inactive")}");
        window.SemanticAction += (w, action) => Log.Info($"ModuleDemoWindowed: semantic {action.Action} on {action.Node}{(action.Text.Length > 0 ? $" '{action.Text}'" : "")}");
        window.TextInserted += (w, text) => Log.Info($"ModuleDemoWindowed: text {text.Kind} '{text.Text}'");
        window.TextPreedit += (w, preedit) => Log.Info($"ModuleDemoWindowed: preedit '{preedit.Text}'");
        window.TextDeleted += (w, delete) => Log.Info($"ModuleDemoWindowed: delete {delete.Direction}");
        window.MouseInsideChanged += (w, inside) => Log.Info($"ModuleDemoWindowed: mouse {(inside ? "inside" : "outside")}");
        window.MouseButton += (w, button) => Log.Info($"ModuleDemoWindowed: mouse {button.Button} {(button.Pressed ? "down" : "up")}{(button.Cancelled ? " (cancelled)" : "")} at {Format(button.Position)} modifiers={button.Modifiers}");
        window.MouseWheel += (w, wheel) => Log.Info($"ModuleDemoWindowed: mouse wheel {Format(wheel.Delta)} at {Format(wheel.Position)} modifiers={wheel.Modifiers}");
        window.Touch += (w, touch) =>
        {
            if (touch.Phase != TouchPhase.Move)
            {
                Log.Info($"ModuleDemoWindowed: touch {touch.Contact} {(touch.Phase == TouchPhase.Down ? "down" : "up")}{(touch.Cancelled ? " (cancelled)" : "")} at {Format(touch.Position)}");
            }
        };
        // A phone or a hidden page; no desktop run logs it.
        Engine.Lifecycle += e => Log.Info($"ModuleDemoWindowed: app {(e == LifecycleEvent.Suspended ? "suspended" : "resumed")}");
        // The pads, which address no window but log beside it so the smokes read one stream.
        gamepads.Connected += pad =>
        {
            Log.Info($"ModuleDemoWindowed: pad {pad.Id} connected '{pad.Name}' {pad.VendorId:x4}:{pad.ProductId:x4} {(pad.IsMapped ? "mapped" : "unmapped")}");
            pad.Button += (p, button) => Log.Info($"ModuleDemoWindowed: pad {p.Id} {button.Button} {(button.Pressed ? "down" : "up")}{(button.Cancelled ? " (cancelled)" : "")}");
            pad.AxisMoved += (p, axis) => Log.Info(string.Create(CultureInfo.InvariantCulture, $"ModuleDemoWindowed: pad {p.Id} {axis.Axis} {axis.Value}"));
            pad.Disconnected += p => Log.Info($"ModuleDemoWindowed: pad {p.Id} disconnected");
        };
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

    private SemanticUpdate DemoSemantics(bool full)
    {
        List<SemanticNodeDesc> nodes = new List<SemanticNodeDesc>();
        if (full)
        {
            nodes.Add(DemoNode(1, SemanticRole.Window, "", 0, 0, 640, 360, [], [2, 3, 4]));
            nodes.Add(DemoNode(2, SemanticRole.Button, "[demo button]", 20, 20, 120, 40, [SemanticAction.Focus, SemanticAction.Click], []));
            nodes.Add(DemoNode(3, SemanticRole.TextInput, "[demo field one]", 20, 80, 200, 40, [SemanticAction.Focus, SemanticAction.SetValue], []));
            nodes.Add(DemoNode(4, SemanticRole.TextInput, "[demo field two]", 20, 140, 200, 40, [SemanticAction.Focus, SemanticAction.SetValue], []));
        }
        return new SemanticUpdate { Nodes = nodes, Root = 1, Focus = semanticFocus, FocusFirst = semanticFocus == 2, FocusLast = semanticFocus == 4 };
    }

    private static SemanticNodeDesc DemoNode(ulong id, SemanticRole role, string label, float x, float y, float width, float height, SemanticAction[] actions, ulong[] children)
    {
        return new SemanticNodeDesc
        {
            Id = id,
            Role = role,
            Label = label,
            Description = "",
            Value = "",
            Selected = false,
            Disabled = false,
            Level = 0,
            TestId = "",
            Actions = actions,
            ClipsChildren = false,
            X = x,
            Y = y,
            Width = width,
            Height = height,
            Children = children,
        };
    }

    private static string Format(Vector2F value)
    {
        return string.Create(CultureInfo.InvariantCulture, $"{value.X},{value.Y}");
    }

    private static void Finish(Window window)
    {
        Log.Info("ModuleDemoWindowed: shutting down");
        window.Destroy();
    }
}

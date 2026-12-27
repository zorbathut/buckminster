using System;
using System.Collections.Generic;
using Buckminster.Host;
using Buckminster.Input;
using Buckminster.Input.Ffi;
using Buckminster.Os;
using Buckminster.Os.Ffi;

namespace Buckminster.Tests;

// A fake platform module, shaped like the desktop host's ModulePlatformDesktop (which tests can't reference: it would drag pinvoke code into the wasm publishes): one module implementing both core's IPlatformEventSource and windowing's IPlatformWindowing. Events come from the composed Source; window ops hand out handles and track which are live, so no window ever exists on screen, but they keep the real seam's stale-handle contract: an op on a handle that isn't live throws InvalidOperationException, as the desktop host's does through FfiCall. Boot-listable because ModuleEvents and ModuleWindow depend on the platform interfaces it implements.
public class ModulePlatformFake : IModule, IPlatformEventSource, IPlatformWindowing, IPlatformClipboard, IPlatformSemantics, IPlatformGamepads
{
    private ulong nextRid = 1;
    private readonly HashSet<RidWindow> live = new HashSet<RidWindow>();

    // The scripted records this platform's event seam serves. Not boot-listed itself: the platform is the provider ModuleEvents depends on.
    public ModuleEventSourceFake Source { get; } = new ModuleEventSourceFake();

    // Handles created and not yet destroyed: what a real platform would still have on screen.
    public int LiveWindowCount
    {
        get { return live.Count; }
    }

    public Type[] Dependencies
    {
        get { return Type.EmptyTypes; }
    }

    public void Initialize()
    {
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

    void IPlatformEventSource.Pump()
    {
        ((IPlatformEventSource)Source).Pump();
    }

    (uint Written, uint Remaining) IPlatformEventSource.Poll(Span<byte> buffer)
    {
        return ((IPlatformEventSource)Source).Poll(buffer);
    }

    /// <summary>Whether the gamepad module has the platform's pads started. Pad records a test pushes go out whatever this says, as a host's tracker would not let them; a test checks it to see the module's start and stop.</summary>
    public bool GamepadsStarted { get; private set; }

    void IPlatformGamepads.StartGamepads()
    {
        GamepadsStarted = true;
    }

    void IPlatformGamepads.StopGamepads()
    {
        GamepadsStarted = false;
    }

    /// <summary>The display scale windows are created at, as a monitor's would be. A test changing it later pushes the scale change itself.</summary>
    public float DisplayScale { get; set; } = 1f;

    /// <summary>The safe area windows are created with, as a phone's screen would have. A test changing it later pushes the change itself.</summary>
    public Insets SafeArea { get; set; }

    // A run with no windows is the headless platform's, which tests boot as it ships (HostHeadlessPlatform).
    bool IPlatformWindowing.CanCreateWindows
    {
        get { return true; }
    }

    /// <summary>Every creation request, in order.</summary>
    public List<(uint Width, uint Height, WindowSizeUnit Unit)> CreateRequests { get; } = new List<(uint, uint, WindowSizeUnit)>();

    NativeWindowCreated IPlatformWindowing.CreateNativeWindow(string title, uint width, uint height, WindowSizeUnit unit)
    {
        CreateRequests.Add((width, height, unit));
        // Distinct, so windows stay separately addressable.
        RidWindow window = new RidWindow(nextRid++);
        live.Add(window);
        // Rounded half away from zero, as winit and the web host round a logical size.
        return unit switch
        {
            WindowSizeUnit.Logical => new NativeWindowCreated(window, (uint)Math.Round(width * (double)DisplayScale, MidpointRounding.AwayFromZero), (uint)Math.Round(height * (double)DisplayScale, MidpointRounding.AwayFromZero), DisplayScale, SafeArea),
            WindowSizeUnit.Physical => new NativeWindowCreated(window, width, height, DisplayScale, SafeArea),
            _ => throw new ArgumentOutOfRangeException(nameof(unit), unit, "not a window size unit"),
        };
    }

    void IPlatformWindowing.DestroyNativeWindow(RidWindow window)
    {
        ThrowIfNotLive(window, "destroy");
        live.Remove(window);
    }

    void IPlatformWindowing.SetNativeWindowTitle(RidWindow window, string title)
    {
        ThrowIfNotLive(window, "set the title of");
    }

    void IPlatformWindowing.SetNativeTextInput(RidWindow window, TextInputState? state)
    {
        ThrowIfNotLive(window, "feed the text agent of");
        TextInputs.Add((window, state));
    }

    /// <summary>Every text-agent state the windows were fed, in order.</summary>
    public List<(RidWindow Window, TextInputState? State)> TextInputs { get; } = new List<(RidWindow, TextInputState?)>();

    /// <summary>Every semantics update the windows were pushed, in order.</summary>
    public List<(RidWindow Window, SemanticUpdate Update)> SemanticUpdates { get; } = new List<(RidWindow, SemanticUpdate)>();

    void IPlatformSemantics.PushSemantics(RidWindow window, SemanticUpdate update)
    {
        ThrowIfNotLive(window, "push semantics to");
        SemanticUpdates.Add((window, update));
    }

    /// <summary>What the clipboard holds, as writes left it; a paste request pastes it to the asking window.</summary>
    public string Clipboard { get; set; } = "";

    void IPlatformClipboard.WriteClipboard(string text)
    {
        Clipboard = text;
    }

    void IPlatformClipboard.RequestPaste(RidWindow window)
    {
        ThrowIfNotLive(window, "paste into");
        if (Clipboard.Length > 0)
        {
            Source.PushTail(new EventTextInsert { Window = window, Session = 0, Kind = Buckminster.Input.TextInsertKind.Pasted }, System.Text.Encoding.UTF8.GetBytes(Clipboard));
        }
    }

    // The real seam's stale-handle contract, for this fake's ops and a subclass's capabilities alike.
    protected void ThrowIfNotLive(RidWindow window, string operation)
    {
        if (!live.Contains(window))
        {
            throw new InvalidOperationException($"fake platform: cannot {operation} window handle {window.Raw:x}, which is not live");
        }
    }
}

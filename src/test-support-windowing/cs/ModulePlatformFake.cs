using System;
using System.Collections.Generic;
using Buckminster.Hosting;
using Buckminster.Windowing.Ffi;

namespace Buckminster.Tests;

// A fake platform module, shaped like the desktop host's ModulePlatformDesktop (which tests can't reference: it would drag pinvoke code into the wasm publishes): one module implementing both core's IPlatformEventSource and windowing's IPlatformWindowing. Events come from the composed Source; window ops hand out handles and track which are live, so no window ever exists on screen, but they keep the real seam's stale-handle contract: an op on a handle that isn't live throws InvalidOperationException, as the desktop host's does through FfiCall. Boot-listable because ModuleEvents and ModuleWindow depend on the platform interfaces it implements.
public sealed class ModulePlatformFake : IModule, IPlatformEventSource, IPlatformWindowing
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

    RidWindow IPlatformWindowing.CreateNativeWindow(string title, uint width, uint height)
    {
        // Distinct, so windows stay separately addressable.
        RidWindow window = new RidWindow(nextRid++);
        live.Add(window);
        return window;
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

    private void ThrowIfNotLive(RidWindow window, string operation)
    {
        if (!live.Contains(window))
        {
            throw new InvalidOperationException($"fake platform: cannot {operation} window handle {window.Raw:x}, which is not live");
        }
    }
}

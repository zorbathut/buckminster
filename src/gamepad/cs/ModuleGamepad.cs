using System;
using System.Collections.Generic;
using System.Text;
using Buckminster.Ffi;
using Buckminster.Input.Gamepads.Ffi;
using Buckminster.Host;

namespace Buckminster.Input;

/// <summary>The gamepads: every project that lists the gamepad package boots this module (a usergame finds it in UsergameContext.PackageModules), which starts the platform's pads at its Initialize and stops them at its Shutdown, and reports each connection as a <see cref="Gamepad"/>. A pad's input reaches the game only while one of its windows has focus (ARCHITECTURE "Gamepads").</summary>
public sealed class ModuleGamepad : IModule
{
    private readonly List<Gamepad> gamepads = new List<Gamepad>();
    // Live connections by the wire's number for them.
    private readonly Dictionary<ulong, Gamepad> byWire = new Dictionary<ulong, Gamepad>();
    private IPlatformGamepads? platform;
    private int nextId;

    /// <summary>A pad connected; it is in <see cref="Gamepads"/> when this fires.</summary>
    public event Action<Gamepad>? Connected;

    /// <summary>The connected pads, in the order they connected.</summary>
    public IReadOnlyList<Gamepad> Gamepads
    {
        get { return gamepads; }
    }

    Type[] IModule.Dependencies
    {
        get { return new[] { typeof(ModuleEvents), typeof(IPlatformGamepads) }; }
    }

    void IModule.Initialize()
    {
        ModuleEvents events = Engine.Module<ModuleEvents>();
        events.Register<EventGamepadConnected>(OnConnected);
        events.Register<EventGamepadDisconnected>(OnDisconnected);
        events.Register<EventGamepadButton>(OnButton);
        events.Register<EventGamepadAxis>(OnAxis);
        platform = Engine.Module<IPlatformGamepads>();
        platform.StartGamepads();
    }

    void IModule.Shutdown()
    {
        platform?.StopGamepads();
        platform = null;
        foreach (Gamepad gamepad in gamepads)
        {
            gamepad.Forget();
        }
        gamepads.Clear();
        byWire.Clear();
    }

    void IModule.PumpEvents()
    {
    }

    void IModule.Tick(double dt)
    {
    }

    private void OnConnected(in EventGamepadConnected e, ReadOnlySpan<byte> tail)
    {
        if (byWire.ContainsKey(e.Pad))
        {
            Log.Warn($"gamepad connection {e.Pad} connected twice; a host numbers each connection once (GamepadTracker)");
            return;
        }
        Gamepad gamepad = new Gamepad(nextId, Encoding.UTF8.GetString(tail), e.Vendor == 0 ? null : e.Vendor, e.Product == 0 ? null : e.Product, e.Mapped);
        nextId += 1;
        gamepads.Add(gamepad);
        byWire.Add(e.Pad, gamepad);
        Connected?.Invoke(gamepad);
    }

    private void OnDisconnected(in EventGamepadDisconnected e)
    {
        if (!byWire.Remove(e.Pad, out Gamepad? gamepad))
        {
            Log.Warn($"gamepad connection {e.Pad} disconnected without connecting; a host reports each connection's end once (GamepadTracker)");
            return;
        }
        gamepads.Remove(gamepad);
        gamepad.Disconnect();
    }

    private void OnButton(in EventGamepadButton e)
    {
        if (Find(e.Pad) is Gamepad gamepad)
        {
            gamepad.Dispatch(new GamepadButtonEventData(e.Button, e.Pressed, e.Cancelled));
        }
    }

    private void OnAxis(in EventGamepadAxis e)
    {
        if (Find(e.Pad) is Gamepad gamepad)
        {
            gamepad.Dispatch(new GamepadAxisEventData(e.Axis, e.Value));
        }
    }

    private Gamepad? Find(ulong pad)
    {
        if (byWire.TryGetValue(pad, out Gamepad? gamepad))
        {
            return gamepad;
        }
        Log.Warn($"gamepad connection {pad} reported input without being connected; a host reports input only for live connections (GamepadTracker)");
        return null;
    }
}

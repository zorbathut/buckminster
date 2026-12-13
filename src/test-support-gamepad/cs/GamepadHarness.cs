using System.Text;
using Buckminster.Input.Gamepads.Ffi;
using Buckminster.Input;

namespace Buckminster.Tests;

// Fake pads, over a fake platform's event seam: each push becomes the wire record a host's GamepadTracker would produce and travels the whole production path, delivered on the next pump. The pushes are records, not raw platform reports, so the tracker's rules (pairing, focus, hysteresis) are the tracker's own tests' business; a test pushes what a tracker could have sent.
public sealed class GamepadHarness
{
    /// <summary>Pads over <paramref name="platform"/>'s event seam, with a fresh <see cref="ModuleGamepad"/> for a test to boot-list after the platform's modules.</summary>
    public GamepadHarness(ModulePlatformFake platform)
    {
        Platform = platform;
        Module = new ModuleGamepad();
    }

    public ModulePlatformFake Platform { get; }

    public ModuleGamepad Module { get; }

    /// <summary>Connects a pad as connection <paramref name="pad"/>, a number the test picks and never reuses, as a host wouldn't. Vendor and product 0 mean unknown.</summary>
    public void PushConnected(ulong pad, string name, ushort vendor, ushort product, bool mapped)
    {
        Platform.Source.PushTail(new EventGamepadConnected { Pad = pad, Vendor = vendor, Product = product, Mapped = mapped }, Encoding.UTF8.GetBytes(name));
    }

    public void PushDisconnected(ulong pad)
    {
        Platform.Source.Push(new EventGamepadDisconnected { Pad = pad });
    }

    public void PushButton(ulong pad, GamepadButtonEventData button)
    {
        Platform.Source.Push(new EventGamepadButton { Pad = pad, Button = button.Button, Pressed = button.Pressed, Cancelled = button.Cancelled });
    }

    public void PushAxis(ulong pad, GamepadAxisEventData axis)
    {
        Platform.Source.Push(new EventGamepadAxis { Pad = pad, Axis = axis.Axis, Value = axis.Value });
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using Buckminster.Input;
using NUnit.Framework;

namespace Buckminster.Tests;

[TestFixture]
public class ModuleGamepadTests
{
    // The windowing harness's modules plus the gamepad module, booted and pumped once.
    private static (WindowingHarness Windowing, GamepadHarness Pads, EngineScope Scope) Boot()
    {
        WindowingHarness windowing = new WindowingHarness();
        GamepadHarness pads = new GamepadHarness(windowing.Platform);
        EngineScope scope = new EngineScope(windowing.Modules.Append(pads.Module).ToArray());
        Engine.PumpEvents();
        return (windowing, pads, scope);
    }

    private static GamepadButtonEventData Press(GamepadButton button)
    {
        return new GamepadButtonEventData(button, pressed: true, cancelled: false);
    }

    private static GamepadButtonEventData Release(GamepadButton button, bool cancelled)
    {
        return new GamepadButtonEventData(button, pressed: false, cancelled);
    }

    [Test]
    public void Platform_IsStartedAtInitialize_AndStoppedAtShutdown()
    {
        (WindowingHarness windowing, GamepadHarness pads, EngineScope scope) = Boot();
        using (scope)
        {
            Assert.That(windowing.Platform.GamepadsStarted, Is.True);
        }
        Assert.That(windowing.Platform.GamepadsStarted, Is.False);
    }

    [Test]
    public void Connect_ListsThePad_WithItsDescriptor_AndIdsInConnectOrder()
    {
        (WindowingHarness windowing, GamepadHarness pads, EngineScope scope) = Boot();
        using EngineScope _ = scope;
        List<Gamepad> connected = new List<Gamepad>();
        pads.Module.Connected += pad => connected.Add(pad);

        pads.PushConnected(41, "Test Pad", 0x045e, 0x028e, mapped: true);
        pads.PushConnected(7, "Unknown Pad", 0, 0, mapped: false);
        windowing.PumpEvents();

        Assert.That(connected.Select(pad => (pad.Id, pad.Name, pad.VendorId, pad.ProductId, pad.IsMapped, pad.IsConnected)), Is.EqualTo(new (int, string, ushort?, ushort?, bool, bool)[]
        {
            (0, "Test Pad", (ushort)0x045e, (ushort)0x028e, true, true),
            (1, "Unknown Pad", null, null, false, true),
        }));
        Assert.That(pads.Module.Gamepads, Is.EqualTo(connected));
    }

    // The headless platform starts and stops its pads like any other, and none ever connects.
    [Test]
    public void Headless_BootsWithNoPads()
    {
        Buckminster.Host.HostHeadlessPlatform platform = new Buckminster.Host.HostHeadlessPlatform();
        ModuleGamepad module = new ModuleGamepad();
        using EngineScope scope = new EngineScope(platform.Modules.Append(module).ToArray());
        scope.IterateWithElapsed(0);
        scope.IterateWithElapsed(MainLoop.FixedStep);
        Assert.That(module.Gamepads, Is.Empty);
    }

    [Test]
    public void Queries_RefuseUnderTheSimLockout()
    {
        (WindowingHarness windowing, GamepadHarness pads, EngineScope scope) = Boot();
        using EngineScope _ = scope;
        pads.PushConnected(1, "Pad", 0, 0, mapped: true);
        windowing.PumpEvents();
        Gamepad pad = pads.Module.Gamepads.Single();
        using (SimLockout.Enter())
        {
            Assert.That(() => pad.IsButtonHeld(GamepadButton.FaceSouth), Throws.InvalidOperationException);
            Assert.That(() => pad.AxisValue(GamepadAxis.StickLeftX), Throws.InvalidOperationException);
        }
        Assert.That(pad.IsButtonHeld(GamepadButton.FaceSouth), Is.False);
    }

    [Test]
    public void ButtonsAndAxes_AreUpdatedBeforeTheirEventsFire()
    {
        (WindowingHarness windowing, GamepadHarness pads, EngineScope scope) = Boot();
        using EngineScope _ = scope;
        pads.PushConnected(1, "Pad", 0, 0, mapped: true);
        windowing.PumpEvents();
        Gamepad pad = pads.Module.Gamepads.Single();
        List<string> seen = new List<string>();
        pad.Button += (p, button) => seen.Add($"{button.Button} {(button.Pressed ? "down" : "up")} held={p.IsButtonHeld(button.Button)}");
        pad.AxisMoved += (p, axis) => seen.Add($"{axis.Axis} {axis.Value} read={p.AxisValue(axis.Axis)}");

        pads.PushButton(1, Press(GamepadButton.FaceSouth));
        pads.PushAxis(1, new GamepadAxisEventData(GamepadAxis.StickLeftY, 0.5f));
        pads.PushButton(1, Release(GamepadButton.FaceSouth, cancelled: false));
        windowing.PumpEvents();

        Assert.That(seen, Is.EqualTo(new[] { "FaceSouth down held=True", "StickLeftY 0.5 read=0.5", "FaceSouth up held=False" }));
        Assert.That((pad.IsButtonHeld(GamepadButton.FaceSouth), pad.AxisValue(GamepadAxis.StickLeftY), pad.AxisValue(GamepadAxis.StickLeftX)), Is.EqualTo((false, 0.5f, 0f)));
    }

    [Test]
    public void Disconnect_FiresAfterTheCancelledReleases_AndThePadThenReadsReleasedAndCentred()
    {
        (WindowingHarness windowing, GamepadHarness pads, EngineScope scope) = Boot();
        using EngineScope _ = scope;
        pads.PushConnected(1, "Pad", 0, 0, mapped: true);
        pads.PushButton(1, Press(GamepadButton.DpadLeft));
        pads.PushAxis(1, new GamepadAxisEventData(GamepadAxis.TriggerRight, 0.25f));
        windowing.PumpEvents();
        Gamepad pad = pads.Module.Gamepads.Single();
        List<string> seen = new List<string>();
        pad.Button += (p, button) => seen.Add($"{button.Button} {(button.Pressed ? "down" : "up")}{(button.Cancelled ? " cancelled" : "")}");
        pad.Disconnected += p => seen.Add($"disconnected connected={p.IsConnected}");

        // What a tracker sends at a disconnect: the releases and centrings, then the disconnect.
        pads.PushButton(1, Release(GamepadButton.DpadLeft, cancelled: true));
        pads.PushAxis(1, new GamepadAxisEventData(GamepadAxis.TriggerRight, 0f));
        pads.PushDisconnected(1);
        windowing.PumpEvents();

        Assert.That(seen, Is.EqualTo(new[] { "DpadLeft up cancelled", "disconnected connected=False" }));
        Assert.That(pads.Module.Gamepads, Is.Empty);
        Assert.That((pad.IsButtonHeld(GamepadButton.DpadLeft), pad.AxisValue(GamepadAxis.TriggerRight)), Is.EqualTo((false, 0f)));
    }

    [Test]
    public void APadTheModuleForgotAtShutdown_ReadsReleasedAndCentred_WithoutThrowing()
    {
        (WindowingHarness windowing, GamepadHarness pads, EngineScope scope) = Boot();
        using EngineScope _ = scope;
        pads.PushConnected(1, "Pad", 0, 0, mapped: true);
        pads.PushButton(1, Press(GamepadButton.Start));
        pads.PushAxis(1, new GamepadAxisEventData(GamepadAxis.StickRightX, -1f));
        windowing.PumpEvents();
        Gamepad pad = pads.Module.Gamepads.Single();

        // The module shutting down forgets its pads with nothing released first; a game still holding one reads it at rest.
        scope.Dispose();
        Assert.That((pad.IsConnected, pad.IsButtonHeld(GamepadButton.Start), pad.AxisValue(GamepadAxis.StickRightX)), Is.EqualTo((false, false, 0f)));
    }

    [Test]
    public void RecordsAHostCouldNotSend_AreDroppedWithAWarning()
    {
        (WindowingHarness windowing, GamepadHarness pads, EngineScope scope) = Boot();
        using EngineScope _ = scope;
        scope.Expect(LogLevel.Warn, record => record.Message.Contains("connected twice", StringComparison.Ordinal));
        scope.Expect(LogLevel.Warn, record => record.Message.Contains("without being connected", StringComparison.Ordinal));
        scope.Expect(LogLevel.Warn, record => record.Message.Contains("disconnected without connecting", StringComparison.Ordinal));
        pads.PushConnected(1, "Pad", 0, 0, mapped: true);
        pads.PushConnected(1, "Pad again", 0, 0, mapped: true);
        pads.PushButton(9, Press(GamepadButton.FaceSouth));
        pads.PushDisconnected(9);
        windowing.PumpEvents();
        Assert.That(pads.Module.Gamepads.Select(pad => pad.Name), Is.EqualTo(new[] { "Pad" }));
    }

    [Test]
    public void Queries_RefuseAnUndeclaredButtonOrAxis()
    {
        (WindowingHarness windowing, GamepadHarness pads, EngineScope scope) = Boot();
        using EngineScope _ = scope;
        pads.PushConnected(1, "Pad", 0, 0, mapped: true);
        windowing.PumpEvents();
        Gamepad pad = pads.Module.Gamepads.Single();
        Assert.Throws<ArgumentOutOfRangeException>(() => pad.IsButtonHeld((GamepadButton)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => pad.AxisValue((GamepadAxis)99));
    }
}

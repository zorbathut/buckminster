using System;
using System.Collections.Generic;
using Buckminster.Input;
using Buckminster.Os;
using NUnit.Framework;

namespace Buckminster.Tests;

[TestFixture]
public class WindowHeldTests
{
    private static KeyEventData Key(KeyCode code, bool pressed, bool repeat = false, bool cancelled = false)
    {
        return new KeyEventData(code, default, pressed, repeat, cancelled, KeyModifiers.None);
    }

    private static MouseButtonEventData Button(MouseButton button, bool pressed, bool cancelled = false)
    {
        return new MouseButtonEventData(button, pressed, cancelled, new Vector2F(10, 10), KeyModifiers.None);
    }

    [Test]
    public void IsKeyHeld_FollowsPressesAndReleases_AndIsUpdatedBeforeTheKeyEvent()
    {
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 100, 100, WindowSizeUnit.Physical);
        List<string> seen = new List<string>();
        window.Key += (w, key) => seen.Add($"{key.Code} {(key.Pressed ? "down" : "up")} held={w.IsKeyHeld(key.Code)}");

        harness.PushKey(window, Key(KeyCode.KeyW, pressed: true));
        harness.PushKey(window, Key(KeyCode.KeyW, pressed: true, repeat: true));
        harness.PushKey(window, Key(KeyCode.KeyS, pressed: true));
        harness.PumpEvents();
        Assert.That(seen, Is.EqualTo(new[] { "KeyW down held=True", "KeyW down held=True", "KeyS down held=True" }));
        Assert.That((window.IsKeyHeld(KeyCode.KeyW), window.IsKeyHeld(KeyCode.KeyS), window.IsKeyHeld(KeyCode.KeyA)), Is.EqualTo((true, true, false)));

        seen.Clear();
        harness.PushKey(window, Key(KeyCode.KeyW, pressed: false));
        harness.PushKey(window, Key(KeyCode.KeyS, pressed: false, cancelled: true));
        harness.PumpEvents();
        Assert.That(seen, Is.EqualTo(new[] { "KeyW up held=False", "KeyS up held=False" }));
    }

    [Test]
    public void IsKeyHeld_ReadsAsOfTheLastDispatch_SoATapInsideOnePumpIsNeverHeld()
    {
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 100, 100, WindowSizeUnit.Physical);
        harness.PushKey(window, Key(KeyCode.Space, pressed: true));
        harness.PushKey(window, Key(KeyCode.Space, pressed: false));
        harness.PumpEvents();
        Assert.That(window.IsKeyHeld(KeyCode.Space), Is.False);
    }

    [Test]
    public void IsKeyHeld_RefusesUnidentified_WhichSeveralKeysShare()
    {
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 100, 100, WindowSizeUnit.Physical);
        // Unidentified keys go through as events; only asking about them is refused.
        harness.PushKey(window, Key(KeyCode.Unidentified, pressed: true));
        harness.PushKey(window, Key(KeyCode.Unidentified, pressed: false));
        harness.PumpEvents();
        Assert.Throws<ArgumentOutOfRangeException>(() => window.IsKeyHeld(KeyCode.Unidentified));
        Assert.Throws<ArgumentOutOfRangeException>(() => window.IsKeyHeld((KeyCode)uint.MaxValue));
        Assert.Throws<ArgumentOutOfRangeException>(() => window.IsMouseButtonHeld(MouseButton.Unidentified));
        Assert.Throws<ArgumentOutOfRangeException>(() => window.IsMouseButtonHeld((MouseButton)uint.MaxValue));
    }

    [Test]
    public void IsMouseButtonHeld_FollowsPressesAndReleases_AndIsUpdatedBeforeTheButtonEvent()
    {
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 100, 100, WindowSizeUnit.Physical);
        List<string> seen = new List<string>();
        window.MouseButton += (w, button) => seen.Add($"{button.Button} {(button.Pressed ? "down" : "up")} held={w.IsMouseButtonHeld(button.Button)}");

        harness.PushMouseButton(window, Button(MouseButton.Left, pressed: true));
        harness.PushMouseButton(window, Button(MouseButton.Right, pressed: true));
        harness.PushMouseButton(window, Button(MouseButton.Left, pressed: false));
        harness.PumpEvents();
        Assert.That(seen, Is.EqualTo(new[] { "Left down held=True", "Right down held=True", "Left up held=False" }));
        Assert.That((window.IsMouseButtonHeld(MouseButton.Left), window.IsMouseButtonHeld(MouseButton.Right)), Is.EqualTo((false, true)));

        harness.PushMouseButton(window, Button(MouseButton.Right, pressed: false, cancelled: true));
        harness.PumpEvents();
        Assert.That(window.IsMouseButtonHeld(MouseButton.Right), Is.False);
    }

    [Test]
    public void HeldQueries_OnADestroyedWindow_Throw()
    {
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 100, 100, WindowSizeUnit.Physical);
        window.Destroy();
        Assert.Throws<InvalidOperationException>(() => window.IsKeyHeld(KeyCode.KeyW));
        Assert.Throws<InvalidOperationException>(() => window.IsMouseButtonHeld(MouseButton.Left));
    }
}

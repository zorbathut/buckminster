using System.Collections.Generic;
using Buckminster.Input;
using Buckminster.Os;
using Buckminster.Text;
using Buckminster.Ui;
using NUnit.Framework;

namespace Buckminster.Tests;

[TestFixture]
public class UiWindowInputTests
{
    [Test]
    public void TheBridge_FeedsTheUi_AndRaisesOnlyWhatItDidntUse()
    {
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 200, 200);
        UiRoot root = new UiRoot(new Vector2F(200, 200), 1);
        Node page = root.AddLayer("main").Root;
        page.Layout = new LayoutStack(Axis.Vertical);
        Node panel = root.CreateNode();
        panel.Height = SizeSpec.Fixed(50);
        panel.Width = SizeSpec.Grow(1);
        panel.Hit = HitMode.Self;
        page.Add(panel);
        root.UpdateLayout();
        UiInput input = new UiInput();
        UiSurface surface = input.AddSurface();
        input.Attach(surface, root);
        using UiWindowInput bridge = new UiWindowInput(input, surface, window);
        List<string> game = new List<string>();
        bridge.UnusedMouseButton += (w, button) => game.Add($"button {(button.Pressed ? "down" : "up")} at {button.Position.Y}");
        bridge.UnusedMouseMoved += (w, move) => game.Add($"move at {move.Position.Y}");
        bridge.UnusedMouseWheel += (w, wheel) => game.Add($"wheel at {wheel.Position.Y}");
        bridge.UnusedKey += (w, key) => game.Add($"key {key.Code}");

        // Over the panel: the UI's. Below it: the game's, and so is the drag that starts there and crosses the panel.
        harness.PushMouseMoved(window, new MouseMoveEventData(new Vector2F(10, 10), KeyModifiers.None));
        harness.PushMouseWheel(window, new MouseWheelEventData(new Vector2F(0, 1), new Vector2F(10, 10), KeyModifiers.None));
        harness.PushMouseButton(window, new MouseButtonEventData(MouseButton.Left, pressed: true, cancelled: false, new Vector2F(10, 10), KeyModifiers.None));
        harness.PushMouseButton(window, new MouseButtonEventData(MouseButton.Left, pressed: false, cancelled: false, new Vector2F(10, 10), KeyModifiers.None));
        harness.PushMouseButton(window, new MouseButtonEventData(MouseButton.Left, pressed: true, cancelled: false, new Vector2F(10, 100), KeyModifiers.None));
        harness.PushMouseMoved(window, new MouseMoveEventData(new Vector2F(10, 20), KeyModifiers.None));
        harness.PushMouseButton(window, new MouseButtonEventData(MouseButton.Left, pressed: false, cancelled: false, new Vector2F(10, 20), KeyModifiers.None));
        harness.PushMouseWheel(window, new MouseWheelEventData(new Vector2F(0, 1), new Vector2F(10, 150), KeyModifiers.None));
        harness.PushKey(window, new KeyEventData(KeyCode.KeyW, default, pressed: true, repeat: false, cancelled: false, KeyModifiers.None));
        harness.PumpEvents();
        Assert.That(game, Is.EqualTo(new[] { "button down at 100", "move at 20", "button up at 20", "wheel at 150", "key KeyW" }));

        // Leaving the window ends hover, and the game still hears it.
        bridge.MouseInsideChanged += (w, inside) => game.Add($"inside {inside}");
        game.Clear();
        harness.PushMouseMoved(window, new MouseMoveEventData(new Vector2F(10, 10), KeyModifiers.None));
        harness.PumpEvents();
        Assert.That(panel.IsHovered, Is.True);
        harness.PushMouseInsideChanged(window, false);
        harness.PumpEvents();
        Assert.That(panel.IsHovered, Is.False);
        Assert.That(game, Is.EqualTo(new[] { "inside False" }));

        // Disposed, it forwards nothing.
        bridge.Dispose();
        game.Clear();
        harness.PushMouseButton(window, new MouseButtonEventData(MouseButton.Left, pressed: true, cancelled: false, new Vector2F(10, 100), KeyModifiers.None));
        harness.PumpEvents();
        Assert.That(game, Is.Empty);
        window.Destroy();
    }

    [Test]
    public void Text_GoesToTheEditingField_TheRestToTheGame_AndTheWindowHearsWhatIsEdited()
    {
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        using FontLibrary fonts = new FontLibrary();
        Window window = harness.ModuleWindow.CreateWindow("w", 200, 200);
        UiRoot root = new UiRoot(new Vector2F(200, 200), 1);
        Node page = root.AddLayer("main").Root;
        page.Layout = new LayoutStack(Axis.Vertical);
        Node node = root.CreateNode();
        node.Width = SizeSpec.Grow(1);
        node.Hit = HitMode.Self;
        node.Focusable = Focusable.NavigationAndPress;
        LayoutTextField field = new LayoutTextField("", fonts.Default);
        node.Layout = field;
        page.Add(node);
        root.UpdateLayout();
        UiInput input = new UiInput();
        UiSurface surface = input.AddSurface();
        input.Attach(surface, root);
        using UiWindowInput bridge = new UiWindowInput(input, surface, window);
        List<string> game = new List<string>();
        bridge.UnusedText += (w, text) => game.Add($"text {text.Text}");

        // Nothing is editing: the game's (a console it opens itself).
        harness.PushTextInsert(window, new TextInsertEventData("a", TextInsertKind.Typed, 0));
        harness.PumpEvents();
        input.Update(1);
        Assert.That(game, Is.EqualTo(new[] { "text a" }));
        Assert.That(window.TextInput, Is.Null);

        // A press edits the field: text goes to it, and each update tells the window about it.
        harness.PushMouseButton(window, new MouseButtonEventData(MouseButton.Left, pressed: true, cancelled: false, new Vector2F(10, 5), KeyModifiers.None));
        harness.PushMouseButton(window, new MouseButtonEventData(MouseButton.Left, pressed: false, cancelled: false, new Vector2F(10, 5), KeyModifiers.None));
        harness.PushTextInsert(window, new TextInsertEventData("hi", TextInsertKind.Typed, 0));
        harness.PumpEvents();
        input.Update(2);
        Assert.That(field.Shown, Is.EqualTo("hi"));
        Assert.That(window.TextInput?.Value, Is.EqualTo("hi"));
        Assert.That(window.TextInput?.SelectionStart, Is.EqualTo(2));
        // Copy and paste go through the window's clipboard.
        harness.PushKey(window, new KeyEventData(KeyCode.KeyA, new System.Text.Rune('a'), pressed: true, repeat: false, cancelled: false, KeyModifiers.Control));
        harness.PushKey(window, new KeyEventData(KeyCode.KeyC, new System.Text.Rune('c'), pressed: true, repeat: false, cancelled: false, KeyModifiers.Control));
        harness.PushKey(window, new KeyEventData(KeyCode.End, default, pressed: true, repeat: false, cancelled: false, KeyModifiers.None));
        harness.PushKey(window, new KeyEventData(KeyCode.KeyV, new System.Text.Rune('v'), pressed: true, repeat: false, cancelled: false, KeyModifiers.Control));
        harness.PumpEvents();
        Assert.That(harness.Platform.Clipboard, Is.EqualTo("hi"));
        harness.PumpEvents();
        Assert.That(field.Shown, Is.EqualTo("hihi"), "the paste arrives at the next pump");
        field.SetText("hi", TextCaretPolicy.End);
        input.Update(2.5);
        ulong session = window.TextInput!.Value.Session;
        harness.PushTextPreedit(window, new TextPreeditEventData("に", hasCursor: false, 0, 0, session));
        harness.PumpEvents();
        Assert.That(field.Preedit, Is.EqualTo("に"));

        // Editing ends: the window hears that nothing is.
        input.PrimaryUser.EndEditing(commit: true);
        input.Update(3);
        Assert.That(window.TextInput, Is.Null);
        Assert.That(field.Text.Value, Is.EqualTo("hiに"));
        Assert.That(game, Is.EqualTo(new[] { "text a" }));
        bridge.Dispose();
        window.Destroy();
    }
}

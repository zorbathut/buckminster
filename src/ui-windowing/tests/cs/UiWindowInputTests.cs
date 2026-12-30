using System;
using System.Collections.Generic;
using System.Linq;
using Buckminster.Input;
using Buckminster.Input.Ffi;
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
        Window window = harness.ModuleWindow.CreateWindow("w", 200, 200, WindowSizeUnit.Physical);
        UiRoot root = new UiRoot(new Vector2F(200, 200), 1, null, new Theme());
        UiNode page = root.AddLayer("main", new UiNode()).Root;
        page.Layout = new LayoutStack(Axis.Vertical);
        UiNode panel = new UiNode();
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
    public void EachTouch_IsAPointerOfItsOwn_AndTheGameGetsTheOnesTheUiDidntTake()
    {
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 200, 200, WindowSizeUnit.Physical);
        UiRoot root = new UiRoot(new Vector2F(200, 200), 1, null, new Theme());
        UiNode page = root.AddLayer("main", new UiNode()).Root;
        page.Layout = new LayoutStack(Axis.Vertical);
        List<string> log = new List<string>();
        List<Pointer> pointers = new List<Pointer>();
        UiNode Button(string name)
        {
            UiNode button = new UiNode();
            button.Height = SizeSpec.Fixed(50);
            button.Width = SizeSpec.Grow(1);
            button.Hit = HitMode.Self;
            button.Behaviors.Add(new TouchProbe(name, log, pointers));
            page.Add(button);
            return button;
        }
        UiNode stick = Button("stick");
        UiNode fire = Button("fire");
        root.UpdateLayout();
        UiInput input = new UiInput();
        UiSurface surface = input.AddSurface();
        input.Attach(surface, root);
        using UiWindowInput bridge = new UiWindowInput(input, surface, window);
        bridge.UnusedTouch += (w, touch) => log.Add($"game {touch.Contact} {touch.Phase}");
        void Touch(uint contact, TouchPhase phase, float y, bool cancelled = false)
        {
            harness.PushTouch(window, new TouchEventData(contact, phase, cancelled, new Vector2F(10, y)));
            harness.PumpEvents();
        }

        // One finger holds the stick while another taps the button twice.
        Touch(1, TouchPhase.Down, 10);
        Touch(2, TouchPhase.Down, 60);
        Assert.That((stick.IsPressed, fire.IsPressed), Is.EqualTo((true, true)));
        Touch(2, TouchPhase.Up, 60);
        Assert.That((stick.IsPressed, fire.IsPressed, fire.IsHovered), Is.EqualTo((true, false, false)), "a lifted finger hovers over nothing");
        Touch(3, TouchPhase.Down, 60);
        Touch(3, TouchPhase.Up, 60);
        // A finger that starts on neither is the game's, wherever it goes.
        Touch(4, TouchPhase.Down, 150);
        Touch(4, TouchPhase.Move, 10);
        Touch(4, TouchPhase.Up, 10);
        Touch(1, TouchPhase.Up, 10, cancelled: true);
        Assert.That(log, Is.EqualTo(new[] { "stick press 1", "fire press 1", "fire end Released", "fire press 2", "fire end Released", "game 4 Down", "game 4 Move", "game 4 Up", "stick end PointerCancelled" }));
        // Three taps later, still the two pointers that were ever down at once.
        Assert.That(pointers.Distinct().Count(), Is.EqualTo(2));
        Assert.That(pointers, Has.All.Matches<Pointer>(pointer => pointer.Kind == PointerKind.Touch && pointer.User == input.PrimaryUser));
        window.Destroy();
    }

    [Test]
    public void ARefusedTouch_LeavesNoContactBehind()
    {
        using EngineScope scope = new EngineScope();
        UiInput input = new UiInput();
        UiSurface surface = input.AddSurface();
        Assert.Throws<ArgumentOutOfRangeException>(() => input.Touch(surface, input.PrimaryUser, new TouchEventData(1, TouchPhase.Down, false, new Vector2F(float.NaN, 0))));
        Assert.That(input.Touch(surface, input.PrimaryUser, new TouchEventData(1, TouchPhase.Down, false, new Vector2F(1, 1))), Is.EqualTo(InputResult.Unused));
        Assert.Throws<ArgumentException>(() => input.Touch(surface, input.PrimaryUser, new TouchEventData(1, TouchPhase.Down, false, new Vector2F(1, 1))));
    }

    // A screen closed by its own button while another finger holds a control on it, and the next screen's bridge.
    [Test]
    public void DisposingTheBridge_EndsItsTouches_EvenFromInsideOne()
    {
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 200, 200, WindowSizeUnit.Physical);
        UiRoot root = new UiRoot(new Vector2F(200, 200), 1, null, new Theme());
        UiNode page = root.AddLayer("main", new UiNode()).Root;
        page.Layout = new LayoutStack(Axis.Vertical);
        List<string> log = new List<string>();
        List<Pointer> pointers = new List<Pointer>();
        UiInput input = new UiInput();
        UiSurface surface = input.AddSurface();
        input.Attach(surface, root);
        UiWindowInput? bridge = new UiWindowInput(input, surface, window);
        UiNode Button(string name, Action? ended = null)
        {
            UiNode button = new UiNode();
            button.Height = SizeSpec.Fixed(50);
            button.Width = SizeSpec.Grow(1);
            button.Hit = HitMode.Self;
            button.Behaviors.Add(new TouchProbe(name, log, pointers, ended));
            page.Add(button);
            return button;
        }
        UiNode stick = Button("stick");
        Button("close", () => bridge?.Dispose());
        root.UpdateLayout();
        harness.PushTouch(window, new TouchEventData(1, TouchPhase.Down, false, new Vector2F(10, 10)));
        harness.PushTouch(window, new TouchEventData(2, TouchPhase.Down, false, new Vector2F(10, 60)));
        harness.PushTouch(window, new TouchEventData(2, TouchPhase.Up, false, new Vector2F(10, 60)));
        harness.PumpEvents();
        Assert.That(log, Is.EqualTo(new[] { "stick press 1", "close press 1", "close end Released", "stick end PointerCancelled" }));
        Assert.That((stick.IsPressed, stick.IsHovered), Is.EqualTo((false, false)));

        bridge = null;
        log.Clear();
        using UiWindowInput next = new UiWindowInput(input, surface, window);
        next.UnusedTouch += (w, touch) => log.Add($"game {touch.Contact} {touch.Phase}");
        // Late enough to be no double tap.
        input.Update(10);
        // The held finger lifts at last, which is nothing of the new screen's, and touches again.
        harness.PushTouch(window, new TouchEventData(1, TouchPhase.Up, false, new Vector2F(10, 10)));
        harness.PushTouch(window, new TouchEventData(3, TouchPhase.Down, false, new Vector2F(10, 10)));
        harness.PumpEvents();
        Assert.That(log, Is.EqualTo(new[] { "game 1 Up", "stick press 1" }));
        Assert.That(pointers.Distinct().Count(), Is.EqualTo(2), "the next bridge uses the pointers there are");
        window.Destroy();
    }

    [Test]
    public void Back_ClosesTheUisDialogFirst_ThenGoesToTheGame_ThenClosesTheWindow()
    {
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 200, 200, WindowSizeUnit.Physical);
        UiRoot root = new UiRoot(new Vector2F(200, 200), 1, null, new Theme());
        Layer layer = root.AddLayer("main", new UiNode());
        layer.Navigation = true;
        UiNode page = layer.Root;
        page.Layout = new LayoutStack(Axis.Vertical);
        UiNode dialog = new UiNode();
        dialog.Height = SizeSpec.Fixed(50);
        dialog.Width = SizeSpec.Fixed(50);
        dialog.Modal = true;
        dialog.Layout = new LayoutStack(Axis.Vertical);
        Popup? popup = null;
        dialog.Behaviors.Add(new CloseOnBack(() => layer.Close(popup!)));
        UiNode ok = new UiNode();
        ok.Width = SizeSpec.Fixed(20);
        ok.Height = SizeSpec.Fixed(20);
        ok.Focusable = Focusable.Navigation;
        dialog.Add(ok);
        UiNode opener = new UiNode();
        page.Add(opener);
        popup = layer.Open(dialog, opener, new Placement(opener, PlacementSide.Bottom, Align.Start, Vector2F.Zero, false, false));
        root.UpdateLayout();
        UiInput input = new UiInput();
        UiSurface surface = input.AddSurface();
        input.Attach(surface, root);
        List<string> log = new List<string>();
        window.CloseRequested += w => log.Add("close");
        using UiWindowInput bridge = new UiWindowInput(input, surface, window);
        bool paused = false;
        bridge.UnusedBackRequested += (w, back) =>
        {
            log.Add("game");
            if (!paused)
            {
                paused = true;
                back.Use();
            }
        };
        void Back()
        {
            harness.PushBackRequested(window);
            harness.PumpEvents();
            root.UpdateLayout();
            input.Update(0);
        }

        input.Update(0);
        Back();
        Assert.That(popup.IsOpen, Is.False);
        Assert.That(log, Is.Empty);
        Back();
        Assert.That(log, Is.EqualTo(new[] { "game" }));
        Back();
        Assert.That(log, Is.EqualTo(new[] { "game", "game", "close" }));
        window.Destroy();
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

    private sealed class TouchProbe : InputBehavior
    {
        private readonly string name;
        private readonly List<string> log;
        private readonly List<Pointer> pointers;
        private readonly Action? ended;

        public TouchProbe(string name, List<string> log, List<Pointer> pointers, Action? ended = null)
        {
            this.ended = ended;
            this.name = name;
            this.log = log;
            this.pointers = pointers;
        }

        public override void Press(PointerPress press)
        {
            pointers.Add(press.Pointer);
            log.Add($"{name} press {press.ClickCount}");
            press.Track();
        }

        public override void Ended(PointerEnd end)
        {
            log.Add($"{name} end {end.Reason}");
            ended?.Invoke();
        }
    }

    // A panel over the top 50 pixels, and a focusable node for navigation to move to.
    private static (UiInput Input, UiSurface Surface) HeldRig()
    {
        UiRoot root = new UiRoot(new Vector2F(200, 200), 1, null, new Theme());
        Layer layer = root.AddLayer("main", new UiNode());
        layer.Navigation = true;
        UiNode page = layer.Root;
        page.Layout = new LayoutStack(Axis.Vertical);
        UiNode panel = new UiNode();
        panel.Height = SizeSpec.Fixed(50);
        panel.Width = SizeSpec.Grow(1);
        panel.Hit = HitMode.Self;
        panel.Focusable = Focusable.Navigation;
        page.Add(panel);
        root.UpdateLayout();
        UiInput input = new UiInput();
        UiSurface surface = input.AddSurface();
        input.Attach(surface, root);
        return (input, surface);
    }

    [Test]
    public void HeldQueries_AgreeWithWhatTheUnusedEventsDelivered()
    {
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 200, 200, WindowSizeUnit.Physical);
        (UiInput input, UiSurface surface) = HeldRig();
        using UiWindowInput bridge = new UiWindowInput(input, surface, window);
        HashSet<KeyCode> gameKeys = new HashSet<KeyCode>();
        HashSet<MouseButton> gameButtons = new HashSet<MouseButton>();
        bridge.UnusedKey += (w, key) =>
        {
            // Inside the handler, the query already agrees with the event it is handling.
            Assert.That(bridge.IsKeyHeld(key.Code), Is.EqualTo(key.Pressed), $"inside UnusedKey for {key.Code}");
            if (key.Pressed)
            {
                gameKeys.Add(key.Code);
            }
            else
            {
                gameKeys.Remove(key.Code);
            }
        };
        bridge.UnusedMouseButton += (w, button) =>
        {
            Assert.That(bridge.IsMouseButtonHeld(button.Button), Is.EqualTo(button.Pressed), $"inside UnusedMouseButton for {button.Button}");
            if (button.Pressed)
            {
                gameButtons.Add(button.Button);
            }
            else
            {
                gameButtons.Remove(button.Button);
            }
        };
        KeyCode[] keys = { KeyCode.KeyW, KeyCode.ArrowDown, KeyCode.Escape };
        MouseButton[] buttons = { MouseButton.Left, MouseButton.Right };
        List<string> steps = new List<string>();
        void Step(string name)
        {
            harness.PumpEvents();
            foreach (KeyCode code in keys)
            {
                Assert.That(bridge.IsKeyHeld(code), Is.EqualTo(gameKeys.Contains(code)), $"{name}: {code}");
            }
            foreach (MouseButton button in buttons)
            {
                Assert.That(bridge.IsMouseButtonHeld(button), Is.EqualTo(gameButtons.Contains(button)), $"{name}: {button}");
            }
            steps.Add($"{name}: keys {string.Join(",", gameKeys.Order())} buttons {string.Join(",", gameButtons.Order())} window W={window.IsKeyHeld(KeyCode.KeyW)} Down={window.IsKeyHeld(KeyCode.ArrowDown)} Left={window.IsMouseButtonHeld(MouseButton.Left)}");
        }
        KeyEventData Key(KeyCode code, bool pressed, bool cancelled = false)
        {
            return new KeyEventData(code, default, pressed, repeat: false, cancelled, KeyModifiers.None);
        }
        MouseButtonEventData Button(MouseButton button, bool pressed, float y)
        {
            return new MouseButtonEventData(button, pressed, cancelled: false, new Vector2F(10, y), KeyModifiers.None);
        }

        harness.PushKey(window, Key(KeyCode.KeyW, true));
        Step("W down, nothing focused");
        harness.PushKey(window, Key(KeyCode.ArrowDown, true));
        Step("Down moves focus to the panel");
        harness.PushKey(window, Key(KeyCode.ArrowDown, false));
        harness.PushKey(window, Key(KeyCode.Escape, true));
        Step("Escape, which nothing uses");
        harness.PushKey(window, Key(KeyCode.Escape, false, cancelled: true));
        harness.PushMouseMoved(window, new MouseMoveEventData(new Vector2F(10, 10), KeyModifiers.None));
        harness.PushMouseButton(window, Button(MouseButton.Left, true, 10));
        harness.PushMouseButton(window, Button(MouseButton.Right, true, 10));
        Step("buttons over the panel");
        harness.PushMouseButton(window, Button(MouseButton.Left, false, 10));
        harness.PushMouseButton(window, Button(MouseButton.Right, false, 10));
        harness.PushMouseButton(window, Button(MouseButton.Left, true, 100));
        Step("left below the panel");
        harness.PushMouseButton(window, Button(MouseButton.Left, false, 100));
        harness.PushKey(window, Key(KeyCode.KeyW, false));
        Step("all up");
        Assert.That(steps, Is.EqualTo(new[]
        {
            "W down, nothing focused: keys KeyW buttons  window W=True Down=False Left=False",
            "Down moves focus to the panel: keys KeyW buttons  window W=True Down=True Left=False",
            "Escape, which nothing uses: keys KeyW,Escape buttons  window W=True Down=False Left=False",
            "buttons over the panel: keys KeyW buttons  window W=True Down=False Left=True",
            "left below the panel: keys KeyW buttons Left window W=True Down=False Left=True",
            "all up: keys  buttons  window W=False Down=False Left=False",
        }));
        window.Destroy();
    }

    [Test]
    public void HeldQueries_CountAKeyHeldBeforeTheBridge_AndRefuseOnceDisposed()
    {
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 200, 200, WindowSizeUnit.Physical);
        harness.PushKey(window, new KeyEventData(KeyCode.KeyW, default, pressed: true, repeat: false, cancelled: false, KeyModifiers.None));
        harness.PumpEvents();
        (UiInput input, UiSurface surface) = HeldRig();
        UiWindowInput bridge = new UiWindowInput(input, surface, window);
        // Its release will be the game's, as UnusedKey, so the press is too.
        Assert.That(bridge.IsKeyHeld(KeyCode.KeyW), Is.True);
        harness.PushKey(window, new KeyEventData(KeyCode.KeyW, default, pressed: false, repeat: false, cancelled: false, KeyModifiers.None));
        harness.PumpEvents();
        Assert.That(bridge.IsKeyHeld(KeyCode.KeyW), Is.False);
        bridge.Dispose();
        Assert.Throws<ObjectDisposedException>(() => bridge.IsKeyHeld(KeyCode.KeyW));
        Assert.Throws<ObjectDisposedException>(() => bridge.IsMouseButtonHeld(MouseButton.Left));
        window.Destroy();
    }

    [Test]
    public void Text_GoesToTheEditingField_TheRestToTheGame_AndTheWindowHearsWhatIsEdited()
    {
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        using FontLibrary fonts = new FontLibrary();
        Window window = harness.ModuleWindow.CreateWindow("w", 200, 200, WindowSizeUnit.Physical);
        UiRoot root = new UiRoot(new Vector2F(200, 200), 1, null, new Theme());
        UiNode page = root.AddLayer("main", new UiNode()).Root;
        page.Layout = new LayoutStack(Axis.Vertical);
        UiNode node = new UiNode();
        node.Width = SizeSpec.Grow(1);
        node.Hit = HitMode.Self;
        node.Focusable = Focusable.NavigationAndPress;
        LayoutTextField field = new LayoutTextField("") { Families = [fonts.Default] };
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

    [Test]
    public void Semantics_ArePushedWhileActive_AsWhatChanged_AndRequestsReachTheirNodes()
    {
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 200, 200, WindowSizeUnit.Physical);
        UiRoot root = new UiRoot(new Vector2F(200, 200), 1, null, new Theme());
        UiNode page = root.AddLayer("main", new UiNode()).Root;
        page.Layout = new LayoutStack(Axis.Vertical);
        UiNode spacer = new UiNode();
        spacer.Height = SizeSpec.Fixed(10);
        page.Add(spacer);
        UiNode group = new UiNode();
        group.Layout = new LayoutStack(Axis.Vertical);
        group.Semantics = new Semantics { Role = SemanticRole.Group, Label = "options" };
        page.Add(group);
        List<string> log = new List<string>();
        UiNode Button(string name)
        {
            UiNode button = new UiNode();
            button.Height = SizeSpec.Fixed(20);
            button.Focusable = Focusable.Navigation;
            button.Semantics = new Semantics { Role = SemanticRole.Button, Label = name };
            button.Behaviors.Add(new InputSlots
            {
                Navigating = nav =>
                {
                    nav.Use();
                    if (nav.Action == NavAction.Accept && nav.Phase == NavPhase.Released)
                    {
                        log.Add($"{name} accept");
                    }
                },
            });
            group.Add(button);
            return button;
        }
        UiNode ok = Button("OK");
        UiNode cancel = Button("Cancel");
        root.UpdateLayout();
        UiInput input = new UiInput();
        UiSurface surface = input.AddSurface();
        input.Attach(surface, root);
        using UiWindowInput bridge = new UiWindowInput(input, surface, window);
        List<(Buckminster.Os.Ffi.RidWindow Window, SemanticUpdate Update)> pushed = harness.Platform.SemanticUpdates;

        // Inactive, nothing is pushed; activated, the whole tree, once.
        input.Update(0);
        Assert.That(pushed, Is.Empty);
        harness.PushSemanticsActive(window, true);
        harness.PumpEvents();
        Assert.That(window.SemanticsActive, Is.True);
        input.Update(1);
        Assert.That(pushed, Has.Count.EqualTo(1));
        SemanticUpdate full = pushed[0].Update;
        Assert.That(full.Nodes.Select(node => node.Label), Is.EquivalentTo(new[] { "", "options", "OK", "Cancel" }));
        Assert.That(full.Focus, Is.EqualTo(full.Root));
        SemanticNodeDesc groupDesc = full.Nodes.Single(node => node.Label == "options");
        SemanticNodeDesc okDesc = full.Nodes.Single(node => node.Label == "OK");
        Assert.That((groupDesc.Y, okDesc.Y), Is.EqualTo((10f, 0f)), "bounds are relative to the parent");
        input.Update(2);
        Assert.That(pushed, Has.Count.EqualTo(1), "nothing changed, nothing pushed");

        // Moving the group changes its record alone; removing a button lists its parent without it.
        spacer.Height = SizeSpec.Fixed(30);
        root.UpdateLayout();
        input.Update(3);
        Assert.That(pushed[^1].Update.Nodes.Select(node => node.Label), Is.EqualTo(new[] { "options" }));
        group.Remove(cancel);
        root.UpdateLayout();
        input.Update(4);
        SemanticUpdate removal = pushed[^1].Update;
        Assert.That(removal.Nodes.Select(node => node.Label), Is.EqualTo(new[] { "options" }));
        Assert.That(removal.Nodes[0].Children, Is.EqualTo(new[] { okDesc.Id }));

        // A request reaches the node it names; one for a node that has left is dropped.
        ulong cancelId = full.Nodes.Single(node => node.Label == "Cancel").Id;
        harness.PushSemanticAction(window, new SemanticActionEventData(okDesc.Id, SemanticAction.Click, 0, ""));
        harness.PushSemanticAction(window, new SemanticActionEventData(cancelId, SemanticAction.Click, 0, ""));
        harness.PumpEvents();
        Assert.That(log, Is.EqualTo(new[] { "OK accept" }));
        input.Update(5);
        Assert.That(pushed[^1].Update.Focus, Is.EqualTo(okDesc.Id), "the click focused it, and the focus comes with the update");
        Assert.That(pushed[^1].Update.Nodes, Is.Empty);

        // Deactivated, nothing; reactivated, the whole tree again.
        int count = pushed.Count;
        harness.PushSemanticsActive(window, false);
        harness.PumpEvents();
        input.Update(6);
        ok.Semantics = ok.Semantics! with { Label = "Okay" };
        input.Update(7);
        Assert.That(pushed, Has.Count.EqualTo(count));
        harness.PushSemanticsActive(window, true);
        harness.PumpEvents();
        input.Update(8);
        Assert.That(pushed[^1].Update.Nodes.Select(node => node.Label), Is.EquivalentTo(new[] { "", "options", "Okay" }));

        // Asked for the tree again while active (an adapter starting over), the whole tree again.
        harness.PushSemanticsActive(window, true);
        harness.PumpEvents();
        input.Update(9);
        Assert.That(pushed[^1].Update.Nodes, Has.Count.EqualTo(3));

        // A request for a node whose root has left the input was in flight: dropped, not thrown.
        input.Detach(surface, root);
        harness.PushSemanticAction(window, new SemanticActionEventData(okDesc.Id, SemanticAction.Click, 0, ""));
        harness.PumpEvents();
        Assert.That(log, Is.EqualTo(new[] { "OK accept" }));

        // Going, the bridge leaves the window an empty tree.
        bridge.Dispose();
        SemanticUpdate last = pushed[^1].Update;
        Assert.That(last.Nodes.Single().Id, Is.EqualTo(last.Root));
        Assert.That(last.Nodes.Single().Children, Is.Empty);
        window.Destroy();
    }
}

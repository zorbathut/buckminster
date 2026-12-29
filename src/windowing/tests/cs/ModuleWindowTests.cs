using System;
using System.Collections.Generic;
using Buckminster.Ffi;
using Buckminster.Host;
using Buckminster.Input;
using Buckminster.Os;
using Buckminster.Os.Ffi;
using NUnit.Framework;

namespace Buckminster.Tests;

// ModuleWindow booted by the shared WindowingHarness, so modules find each other and every event travels the path production takes.
[TestFixture]
public class ModuleWindowTests
{
    [Test]
    public void WindowCarriesTitleSizeAndCreationOrderIds()
    {
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        ModuleWindow module = harness.ModuleWindow;
        Window first = module.CreateWindow("first", 320, 240, WindowSizeUnit.Physical);
        Window second = module.CreateWindow("second", 640, 480, WindowSizeUnit.Physical);
        Assert.That(first.Id, Is.EqualTo(1u));
        Assert.That(second.Id, Is.EqualTo(2u));
        Assert.That(first.Title, Is.EqualTo("first"));
        Assert.That(first.Width, Is.EqualTo(320u));
        Assert.That(first.Height, Is.EqualTo(240u));
    }

    [Test]
    public void DestroyFromInsideACloseRequestedHandlerWorks()
    {
        // The most natural consumer line, window.CloseRequested += destroy, must work.
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 320, 240, WindowSizeUnit.Physical);
        window.CloseRequested += w => w.Destroy();
        harness.PushCloseRequested(window);
        harness.PumpEvents();
        Assert.That(window.IsDestroyed, Is.True);
    }

    [Test]
    public void Lost_RaisesCloseRequestedThenDestroys_WhateverTheHandlerDid([Values] bool handlerDestroys)
    {
        // The native window is already gone, so declining the close can't keep it: the close path runs, then the window goes.
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 320, 240, WindowSizeUnit.Physical);
        List<string> journal = new List<string>();
        window.CloseRequested += w =>
        {
            journal.Add($"close-requested:{w.IsDestroyed}");
            if (handlerDestroys)
            {
                w.Destroy();
            }
        };
        window.Destroyed += w => journal.Add("destroyed");
        harness.PushLost(window);
        harness.PumpEvents();
        Assert.That(journal, Is.EqualTo(new[] { "close-requested:False", "destroyed" }));
        Assert.That(window.IsDestroyed, Is.True);
        Assert.That(harness.Platform.LiveWindowCount, Is.Zero);
    }

    [Test]
    public void Lost_AThrowingCloseHandlerStillDestroysTheWindow()
    {
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 320, 240, WindowSizeUnit.Physical);
        window.CloseRequested += w => throw new InvalidOperationException("test: a close handler that throws");
        harness.PushLost(window);
        Assert.Throws<InvalidOperationException>(harness.PumpEvents);
        Assert.That(window.IsDestroyed, Is.True);
        Assert.That(harness.Platform.LiveWindowCount, Is.Zero);
    }

    [Test]
    public void DestroyIsIdempotentAndTheDestroyedWindowRejectsUse()
    {
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        ModuleWindow module = harness.ModuleWindow;
        Window window = module.CreateWindow("w", 320, 240, WindowSizeUnit.Physical);
        window.Destroy();
        window.Destroy();
        Assert.That(window.IsDestroyed, Is.True);
        // Using a destroyed window is a caller bug, and loud.
        Assert.Throws<InvalidOperationException>(() => window.SetTitle("x"));
    }

    [Test]
    public void DependsOnTheDispatcherAndThePlatformInterface()
    {
        // Interfaces, not the provider's type: the platform is whatever module the host boot-lists, found at Initialize.
        Assert.That(((IModule)new ModuleWindow()).Dependencies, Is.EqualTo(new[] { typeof(ModuleEvents), typeof(IPlatformWindowing) }));
    }

    [Test]
    public void CreateWindow_BeforeBoot_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => new ModuleWindow().CreateWindow("w", 320, 240, WindowSizeUnit.Physical));
    }

    [Test]
    public void ReusedAcrossCycles_DeliversEventsInEach()
    {
        // The same instances booted twice: the dispatcher drops registrations at Shutdown and ModuleWindow registers again at Initialize, so the second cycle neither double-registers nor goes deaf.
        WindowingHarness harness = new WindowingHarness();
        for (int cycle = 0; cycle < 2; cycle++)
        {
            using EngineScope scope = harness.Boot();
            Window window = harness.ModuleWindow.CreateWindow("w", 320, 240, WindowSizeUnit.Physical);
            int resized = 0;
            window.Resized += w => resized += 1;
            harness.PushResized(window, 800, 600);
            harness.PumpEvents();
            Assert.That(resized, Is.EqualTo(1), $"cycle {cycle}");
        }
    }

    [Test]
    public void WireEventsFlowThroughModuleEventsToTheWindow()
    {
        // The live event path minus the pinvoke: scripted source, real ModuleEvents, ModuleWindow's handlers, public Window events. Under an engine because the dropped record below is logged.
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 320, 240, WindowSizeUnit.Physical);
        List<string> journal = new List<string>();
        // The window's own size has already updated when the event fires.
        window.Resized += w => journal.Add($"resized:{w.Width}x{w.Height}");
        window.Key += (w, key) => journal.Add($"key:{key.Code}:{(key.Pressed ? "down" : "up")}:{(key.Repeat ? "repeat" : "fresh")}:{(key.Cancelled ? "cancelled" : "real")}:{(int)key.Modifiers}");
        window.FocusChanged += (w, focused) => journal.Add($"focus:{focused}");
        window.CloseRequested += w => journal.Add("close-requested");

        harness.PushResized(window, 800, 600);
        harness.PushKey(window, new KeyEventData(KeyCode.Escape, default, pressed: true, repeat: false, cancelled: false, KeyModifiers.Control));
        harness.PushKey(window, new KeyEventData(KeyCode.Escape, default, pressed: false, repeat: false, cancelled: true, KeyModifiers.None));
        harness.PushFocusChanged(window, true);
        harness.PushCloseRequested(window);
        // An event for a window nobody knows: dropped with a debug line, never a throw.
        harness.Platform.Source.Push(new EventWindowResized { Window = new RidWindow(0xDEAD), Width = 1, Height = 1 });
        // Pushed is not delivered: like the real queue, records wait for the pump.
        Assert.That(journal, Is.Empty);
        harness.PumpEvents();

        Assert.That(journal, Is.EqualTo(new[] { "resized:800x600", "key:Escape:down:fresh:real:2", "key:Escape:up:fresh:cancelled:0", "focus:True", "close-requested" }));
        Assert.That(window.Width, Is.EqualTo(800u));
        Assert.That(window.Height, Is.EqualTo(600u));
    }

    [Test]
    public void TextEventsReachTheirWindow_WithThePreeditCursorInStringIndices()
    {
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 320, 240, WindowSizeUnit.Physical);
        List<string> journal = new List<string>();
        window.TextInserted += (w, insert) => journal.Add($"insert:{insert.Text}:{insert.Kind}:{insert.Session}");
        window.TextPreedit += (w, preedit) => journal.Add($"preedit:{preedit.Text}:{preedit.HasCursor}:{preedit.CursorStart}..{preedit.CursorEnd}:{preedit.Session}");
        window.TextDeleted += (w, delete) => journal.Add($"delete:{delete.Direction}");
        harness.PushTextPreedit(window, new TextPreeditEventData("日本ご", hasCursor: true, cursorStart: 2, cursorEnd: 3, session: 5));
        harness.PushTextInsert(window, new TextInsertEventData("日本語", TextInsertKind.Composed, session: 5));
        harness.PushTextInsert(window, new TextInsertEventData("👍", TextInsertKind.Typed, session: 5));
        harness.PushTextDelete(window, new TextDeleteEventData(TextDeleteDirection.Backward));
        harness.PumpEvents();
        Assert.That(journal, Is.EqualTo(new[] { "preedit:日本ご:True:2..3:5", "insert:日本語:Composed:5", "insert:👍:Typed:5", "delete:Backward" }));
    }

    [Test]
    public void SetTextInput_FeedsThePlatformOnlyWhatChanged()
    {
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 320, 240, WindowSizeUnit.Physical);
        TextInputState state = new TextInputState(1, "abc", 1, 2, new Rect2F(new Vector2F(10, 20), new Vector2F(11, 40)));
        window.SetTextInput(state);
        window.SetTextInput(state);
        window.SetTextInput(state with { SelectionStart = 2 });
        window.SetTextInput(null);
        window.SetTextInput(null);
        Assert.That(harness.Platform.TextInputs.ConvertAll(entry => entry.State), Is.EqualTo(new TextInputState?[] { state, state with { SelectionStart = 2 }, null }));
        Assert.That(window.TextInput, Is.Null);
        Assert.Throws<ArgumentOutOfRangeException>(() => window.SetTextInput(state with { Session = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => window.SetTextInput(state with { SelectionEnd = 4 }));
    }

    [Test]
    public void WireEventsForADestroyedWindowAreDropped()
    {
        // Records queued when a window dies address an unmapped handle: dropped at resolution, never delivered and never a throw. Under an engine because each drop is logged.
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 320, 240, WindowSizeUnit.Physical);
        List<string> journal = new List<string>();
        window.Resized += w => journal.Add("resized");
        window.ScaleChanged += w => journal.Add("scale-changed");
        window.SafeAreaChanged += w => journal.Add("safe-area-changed");
        window.Key += (w, key) => journal.Add("key");
        window.FocusChanged += (w, focused) => journal.Add("focus");
        window.CloseRequested += w => journal.Add("close-requested");
        window.Touch += (w, touch) => journal.Add("touch");
        window.MouseMoved += (w, move) => journal.Add("mouse-moved");
        window.MouseButton += (w, button) => journal.Add("mouse-button");
        window.MouseWheel += (w, wheel) => journal.Add("mouse-wheel");
        window.MouseInsideChanged += (w, inside) => journal.Add("mouse-inside");
        harness.PushResized(window, 800, 600);
        harness.PushScaleChanged(window, 2f);
        harness.PushSafeAreaChanged(window, new Insets(0, 1, 0, 0));
        harness.PushKey(window, new KeyEventData(KeyCode.Space, default, pressed: true, repeat: false, cancelled: false, KeyModifiers.None));
        harness.PushFocusChanged(window, true);
        harness.PushCloseRequested(window);
        harness.PushTouch(window, new TouchEventData(1, TouchPhase.Down, false, new Vector2F(1, 2)));
        harness.PushMouseInsideChanged(window, true);
        harness.PushMouseMoved(window, new MouseMoveEventData(new Vector2F(1, 2), KeyModifiers.None));
        harness.PushMouseButton(window, new MouseButtonEventData(MouseButton.Left, pressed: true, cancelled: false, new Vector2F(1, 2), KeyModifiers.None));
        harness.PushMouseWheel(window, new MouseWheelEventData(new Vector2F(0, 1), new Vector2F(1, 2), KeyModifiers.None));
        window.Destroy();
        harness.PumpEvents();
        Assert.That(journal, Is.Empty);
        Assert.That((window.Width, window.Scale), Is.EqualTo((320u, 1f)));

        // The same inside one pump: the close handler destroys the window, and the key record queued behind it is dropped rather than delivered.
        Window second = harness.ModuleWindow.CreateWindow("second", 320, 240, WindowSizeUnit.Physical);
        second.CloseRequested += w =>
        {
            journal.Add("second:close-requested");
            w.Destroy();
        };
        second.Key += (w, key) => journal.Add("second:key");
        harness.PushCloseRequested(second);
        harness.PushKey(second, new KeyEventData(KeyCode.Space, default, pressed: true, repeat: false, cancelled: false, KeyModifiers.None));
        harness.PumpEvents();
        Assert.That(journal, Is.EqualTo(new[] { "second:close-requested" }));
    }

    [Test]
    public void APumpFromInsideADestroyedHandlerCannotReachTheDyingWindow()
    {
        // Teardown code in Destroyed may pump; the window is already latched dead, so a record still queued for it must be dropped. Under an engine because the drop is logged.
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 320, 240, WindowSizeUnit.Physical);
        bool resized = false;
        window.Resized += w => resized = true;
        window.Destroyed += w => harness.PumpEvents();
        harness.PushResized(window, 800, 600);
        window.Destroy();
        Assert.That(resized, Is.False);
        Assert.That(window.Width, Is.EqualTo(320u));
    }

    [Test]
    public void WireResizeDecodesWidthAndHeightIndependently()
    {
        // A raw record rather than the harness's typed push, so a width/height transposition there could not cancel one in the decoder.
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 320, 240, WindowSizeUnit.Physical);
        harness.Platform.Source.Push(new EventWindowResized { Window = window.NativeRid, Width = 800, Height = 600 });
        harness.PumpEvents();
        Assert.That(window.Width, Is.EqualTo(800u));
        Assert.That(window.Height, Is.EqualTo(600u));
    }

    [Test]
    public void Back_BecomesACloseRequest_UnlessAHandlerTakesItOrTheWindow()
    {
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 320, 240, WindowSizeUnit.Physical);
        List<string> journal = new List<string>();
        window.CloseRequested += w => journal.Add("close");
        harness.PushBackRequested(window);
        harness.PumpEvents();
        Assert.That(journal, Is.EqualTo(new[] { "close" }), "nobody listens");

        Action<Window, BackRequest>? answer = null;
        window.BackRequested += (w, back) => answer!(w, back);
        window.BackRequested += (w, back) => journal.Add($"back used: {back.IsUsed}");
        journal.Clear();
        answer = (w, back) => { };
        harness.PushBackRequested(window);
        harness.PumpEvents();
        answer = (w, back) => back.Use();
        harness.PushBackRequested(window);
        harness.PumpEvents();
        answer = (w, back) => w.Destroy();
        harness.PushBackRequested(window);
        harness.PumpEvents();
        Assert.That(journal, Is.EqualTo(new[] { "back used: False", "close", "back used: True", "back used: False" }));
    }

    [Test]
    public void Back_PutsTheAppInTheBackground_WhereThePlatformCan()
    {
        PlatformWithBackground platform = new PlatformWithBackground();
        WindowingHarness harness = new WindowingHarness(platform);
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 320, 240, WindowSizeUnit.Physical);
        List<string> journal = new List<string>();
        window.CloseRequested += w => journal.Add("close");
        bool uses = true;
        window.BackRequested += (w, back) =>
        {
            if (uses)
            {
                back.Use();
            }
        };
        harness.PushBackRequested(window);
        harness.PumpEvents();
        Assert.That(platform.Entered, Is.EqualTo(0), "a Back the game took");
        uses = false;
        harness.PushBackRequested(window);
        harness.PumpEvents();
        Assert.That(platform.Entered, Is.EqualTo(1));
        Assert.That(journal, Is.Empty);
    }

    private sealed class PlatformWithBackground : ModulePlatformFake, IPlatformBackground
    {
        public int Entered { get; private set; }

        public void EnterBackground()
        {
            Entered += 1;
        }
    }

    [Test]
    public void SafeArea_StartsAsCreationReportedIt_AndUpdatesBeforeItsEventFires()
    {
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 320, 240, WindowSizeUnit.Physical);
        Assert.That(window.SafeArea, Is.EqualTo(new Insets(0, 0, 0, 0)));
        harness.Platform.SafeArea = new Insets(0, 90, 0, 40);
        Assert.That(harness.ModuleWindow.CreateWindow("notched", 320, 240, WindowSizeUnit.Physical).SafeArea, Is.EqualTo(new Insets(0, 90, 0, 40)));
        Insets? seen = null;
        window.SafeAreaChanged += w => seen = w.SafeArea;
        harness.PushSafeAreaChanged(window, new Insets(1, 2, 3, 4));
        harness.PumpEvents();
        Assert.That(seen, Is.EqualTo(new Insets(1, 2, 3, 4)));
    }

    [Test]
    public void Scale_StartsAsCreationReportedIt_AndUpdatesBeforeScaleChangedFires()
    {
        WindowingHarness harness = new WindowingHarness();
        harness.Platform.DisplayScale = 1.5f;
        using EngineScope scope = harness.Boot();
        // 303 x 1.5 is 454.5, which rounds half away from zero to 455, as winit does, where rounding half to even would give 454.
        Window logical = harness.ModuleWindow.CreateWindow("logical", 303, 201, WindowSizeUnit.Logical);
        Window physical = harness.ModuleWindow.CreateWindow("physical", 303, 201, WindowSizeUnit.Physical);
        Assert.Multiple(() =>
        {
            Assert.That(harness.Platform.CreateRequests, Is.EqualTo(new[] { (303u, 201u, WindowSizeUnit.Logical), (303u, 201u, WindowSizeUnit.Physical) }));
            Assert.That((logical.Width, logical.Height, logical.Scale), Is.EqualTo((455u, 302u, 1.5f)));
            Assert.That((physical.Width, physical.Height, physical.Scale), Is.EqualTo((303u, 201u, 1.5f)));
        });
        float seen = 0;
        logical.ScaleChanged += w => seen = w.Scale;
        harness.Platform.Source.Push(new EventWindowScaleChanged { Window = logical.NativeRid, Scale = 2.25f });
        harness.PumpEvents();
        Assert.Multiple(() =>
        {
            Assert.That(seen, Is.EqualTo(2.25f));
            Assert.That(physical.Scale, Is.EqualTo(1.5f));
        });
    }

    [Test]
    public void WireKeyEventDecodesPressedAndRepeatIndependently()
    {
        // Deliberately lopsided records (no real keyboard sends a repeating "up"): with the two fields differing, a decoder that transposed them cannot pass. Raw records, so a transposition in the harness's typed push could not cancel one here.
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        ModuleEventSourceFake source = harness.Platform.Source;
        Window window = harness.ModuleWindow.CreateWindow("w", 320, 240, WindowSizeUnit.Physical);
        List<string> journal = new List<string>();
        window.Key += (w, key) => journal.Add($"{(key.Pressed ? "down" : "up")}:{(key.Repeat ? "repeat" : "fresh")}");
        source.Push(new EventKey { Window = window.NativeRid, Keycode = KeyCode.KeyA, Pressed = true, Repeat = false, Modifiers = 0 });
        source.Push(new EventKey { Window = window.NativeRid, Keycode = KeyCode.KeyA, Pressed = false, Repeat = true, Modifiers = 0 });
        harness.PumpEvents();
        Assert.That(journal, Is.EqualTo(new[] { "down:fresh", "up:repeat" }));
    }

    [Test]
    public void WireKeyEventCarriesItsModifierSetAndRejectsUndeclaredBits()
    {
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        ModuleEventSourceFake source = harness.Platform.Source;
        Window window = harness.ModuleWindow.CreateWindow("w", 320, 240, WindowSizeUnit.Physical);
        List<KeyModifiers> seen = new List<KeyModifiers>();
        window.Key += (w, key) => seen.Add(key.Modifiers);
        source.Push(new EventKey { Window = window.NativeRid, Keycode = KeyCode.KeyA, Pressed = true, Repeat = false, Modifiers = KeyModifiers.None });
        source.Push(new EventKey { Window = window.NativeRid, Keycode = KeyCode.KeyA, Pressed = true, Repeat = false, Modifiers = KeyModifiers.Shift | KeyModifiers.Meta });
        harness.PumpEvents();
        Assert.That(seen, Is.EqualTo(new[] { KeyModifiers.None, KeyModifiers.Shift | KeyModifiers.Meta }));

        // A bit the Rust vocabulary does not declare is an exception at the dispatcher, never a mystery modifier in a Key handler.
        source.Push(new EventKey { Window = window.NativeRid, Keycode = KeyCode.KeyA, Pressed = true, Repeat = false, Modifiers = KeyModifiers.Shift | (KeyModifiers)0x10 });
        Assert.That(() => harness.PumpEvents(), Throws.TypeOf<EngineInternalException>().With.Message.Contains("KeyModifiers"));
        Assert.That(seen.Count, Is.EqualTo(2));
    }

    [Test]
    public void KeyModifiersIsAGeneratedFlagsEnum()
    {
        // The api-dump gate renders no attributes, so [Flags] is checked here.
        Assert.That(typeof(KeyModifiers).IsDefined(typeof(FlagsAttribute), false), Is.True);
        Assert.That(KeyModifiers.Shift | KeyModifiers.Control, Is.EqualTo((KeyModifiers)3));
    }

    [Test]
    public void WireKeyEventWithAnUndeclaredKeycodeIsRejectedLoudly()
    {
        // The generated validator runs on decode: an undeclared keycode is an exception at the dispatcher, never a garbage KeyCode in a Key handler.
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        ModuleEventSourceFake source = harness.Platform.Source;
        Window window = harness.ModuleWindow.CreateWindow("w", 320, 240, WindowSizeUnit.Physical);
        bool handled = false;
        window.Key += (w, key) => handled = true;
        source.Push(new EventKey { Window = window.NativeRid, Keycode = (KeyCode)9999, Pressed = true, Repeat = false, Modifiers = 0 });
        Assert.That(() => harness.PumpEvents(), Throws.TypeOf<EngineInternalException>().With.Message.Contains("KeyCode"));
        Assert.That(handled, Is.False);
    }

    [Test]
    public void WireMouseEventsReachTheirWindowWithTheirPayloads()
    {
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 320, 240, WindowSizeUnit.Physical);
        Window other = harness.ModuleWindow.CreateWindow("other", 320, 240, WindowSizeUnit.Physical);
        List<string> journal = new List<string>();
        window.MouseInsideChanged += (w, inside) => journal.Add($"inside:{inside}");
        window.MouseMoved += (w, move) => journal.Add($"move:{move.Position.X},{move.Position.Y}:{(int)move.Modifiers}");
        window.MouseButton += (w, button) => journal.Add($"button:{button.Button}:{(button.Pressed ? "down" : "up")}{(button.Cancelled ? ":cancelled" : "")}:{button.Position.X},{button.Position.Y}:{(int)button.Modifiers}");
        window.MouseWheel += (w, wheel) => journal.Add($"wheel:{wheel.Delta.X},{wheel.Delta.Y}:{wheel.Position.X},{wheel.Position.Y}:{(int)wheel.Modifiers}");
        other.MouseButton += (w, button) => journal.Add("other:button");

        harness.PushMouseInsideChanged(window, true);
        harness.PushMouseMoved(window, new MouseMoveEventData(new Vector2F(10.5f, 20), KeyModifiers.Shift));
        harness.PushMouseButton(window, new MouseButtonEventData(MouseButton.Right, pressed: true, cancelled: false, new Vector2F(10.5f, 20), KeyModifiers.Control));
        harness.PushMouseButton(window, new MouseButtonEventData(MouseButton.Right, pressed: false, cancelled: false, new Vector2F(-3, 400), KeyModifiers.None));
        harness.PushMouseButton(window, new MouseButtonEventData(MouseButton.Left, pressed: true, cancelled: false, new Vector2F(1, 1), KeyModifiers.None));
        harness.PushMouseButton(window, new MouseButtonEventData(MouseButton.Left, pressed: false, cancelled: true, new Vector2F(1, 1), KeyModifiers.None));
        harness.PushMouseWheel(window, new MouseWheelEventData(new Vector2F(-1, 0.25f), new Vector2F(7, 8), KeyModifiers.Alt));
        harness.PushMouseInsideChanged(window, false);
        harness.PumpEvents();

        Assert.That(journal, Is.EqualTo(new[] { "inside:True", "move:10.5,20:1", "button:Right:down:10.5,20:2", "button:Right:up:-3,400:0", "button:Left:down:1,1:0", "button:Left:up:cancelled:1,1:0", "wheel:-1,0.25:7,8:4", "inside:False" }));
    }

    [Test]
    public void WireTouchesReachTheirWindowWithTheirPayloads_AndMakeNoMouseEvents()
    {
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 320, 240, WindowSizeUnit.Physical);
        Window other = harness.ModuleWindow.CreateWindow("other", 320, 240, WindowSizeUnit.Physical);
        List<string> journal = new List<string>();
        window.Touch += (w, touch) => journal.Add($"touch:{touch.Contact}:{touch.Phase}{(touch.Cancelled ? ":cancelled" : "")}:{touch.Position.X},{touch.Position.Y}");
        window.MouseMoved += (w, move) => journal.Add("mouse");
        window.MouseButton += (w, button) => journal.Add("mouse");
        window.MouseInsideChanged += (w, inside) => journal.Add("mouse");
        other.Touch += (w, touch) => journal.Add("other");
        harness.PushTouch(window, new TouchEventData(7, TouchPhase.Down, false, new Vector2F(10.5f, 20)));
        harness.PushTouch(window, new TouchEventData(7, TouchPhase.Move, false, new Vector2F(-3, 400)));
        harness.PushTouch(window, new TouchEventData(7, TouchPhase.Up, true, new Vector2F(-3, 400)));
        harness.PumpEvents();
        Assert.That(journal, Is.EqualTo(new[] { "touch:7:Down:10.5,20", "touch:7:Move:-3,400", "touch:7:Up:cancelled:-3,400" }));
    }

    [Test]
    public void WireMouseButtonEventWithAnUndeclaredButtonIsRejectedLoudly()
    {
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        ModuleEventSourceFake source = harness.Platform.Source;
        Window window = harness.ModuleWindow.CreateWindow("w", 320, 240, WindowSizeUnit.Physical);
        bool handled = false;
        window.MouseButton += (w, button) => handled = true;
        source.Push(new EventMouseButton { Window = window.NativeRid, Button = (MouseButton)9999, Pressed = true, X = 0, Y = 0, Modifiers = 0 });
        Assert.That(() => harness.PumpEvents(), Throws.TypeOf<EngineInternalException>().With.Message.Contains("MouseButton"));
        Assert.That(handled, Is.False);
    }

    [Test]
    public void ShutdownDestroysRemainingLiveWindows()
    {
        // An exit without a cooperative close leaves live windows, and module teardown must destroy them, native windows included.
        WindowingHarness harness = new WindowingHarness();
        ModuleWindow module = harness.ModuleWindow;
        Window destroyed;
        Window survivorOne;
        Window survivorTwo;
        using (EngineScope scope = harness.Boot())
        {
            destroyed = module.CreateWindow("already gone", 320, 240, WindowSizeUnit.Physical);
            survivorOne = module.CreateWindow("one", 320, 240, WindowSizeUnit.Physical);
            survivorTwo = module.CreateWindow("two", 320, 240, WindowSizeUnit.Physical);
            destroyed.Destroy();
            Assert.That(harness.Platform.LiveWindowCount, Is.EqualTo(2));
        }
        Assert.That(survivorOne.IsDestroyed, Is.True);
        Assert.That(survivorTwo.IsDestroyed, Is.True);
        Assert.That(destroyed.IsDestroyed, Is.True);
        Assert.That(harness.Platform.LiveWindowCount, Is.Zero);
    }

    [Test]
    public void DestroyedFiresOnceAfterTheLatchAndBeforeModuleTeardown()
    {
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        ModuleWindow module = harness.ModuleWindow;
        Window window = module.CreateWindow("w", 320, 240, WindowSizeUnit.Physical);
        int fired = 0;
        window.Destroyed += w =>
        {
            fired += 1;
            // The latch is already set, so the re-entrant Destroy below must be a no-op.
            Assert.That(w.IsDestroyed, Is.True);
            w.Destroy();
        };
        window.Destroy();
        Assert.That(fired, Is.EqualTo(1));
        window.Destroy();
        Assert.That(fired, Is.EqualTo(1), "an already-destroyed window must not re-fire Destroyed");
    }
}

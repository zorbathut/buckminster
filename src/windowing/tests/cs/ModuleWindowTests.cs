using System;
using System.Collections.Generic;
using NUnit.Framework;

namespace Buckminster.Tests;

// ModuleWindow in its two compositions. With no platform module, windows are virtual: no native backing, the create/title/size/destroy surface and the module lifecycle, headless on every cell. Event tests wire the shared WindowingHarness instead -- a scripted source, a real ModuleEvents, a fake platform -- so every event travels the path production takes. Window.Id (per-module creation-order index) is run-stable where native RIDs are not -- the identity a future recorded trace would key on; native RIDs are a platform detail virtual windows don't have.
[TestFixture]
public class ModuleWindowTests
{
    [Test]
    public void VirtualWindowCarriesTitleSizeAndCreationOrderIds()
    {
        ModuleWindow module = new ModuleWindow();
        Window first = module.CreateWindow("first", 320, 240);
        Window second = module.CreateWindow("second", 640, 480);
        Assert.That(first.Id, Is.EqualTo(1u));
        Assert.That(second.Id, Is.EqualTo(2u));
        Assert.That(first.Title, Is.EqualTo("first"));
        Assert.That(first.Width, Is.EqualTo(320u));
        Assert.That(first.Height, Is.EqualTo(240u));
    }

    [Test]
    public void DestroyFromInsideACloseRequestedHandlerWorks()
    {
        // The single most natural consumer line -- window.CloseRequested += destroy -- must work, not be prohibited in prose.
        WindowingHarness harness = new WindowingHarness();
        Window window = harness.ModuleWindow.CreateWindow("w", 320, 240);
        window.CloseRequested += w => w.Destroy();
        harness.PushCloseRequested(window);
        harness.PumpEvents();
        Assert.That(window.IsDestroyed, Is.True);
    }

    [Test]
    public void DestroyIsIdempotentAndTheDestroyedWindowRejectsUse()
    {
        ModuleWindow module = new ModuleWindow();
        Window window = module.CreateWindow("w", 320, 240);
        window.Destroy();
        window.Destroy();
        Assert.That(window.IsDestroyed, Is.True);
        // Using a destroyed window is a caller bug, and loud.
        Assert.Throws<InvalidOperationException>(() => window.SetTitle("x"));
    }

    [Test]
    public void DependenciesFollowThePlatformWiring()
    {
        // The registry's topo behavior itself is pinned by ModuleRegistryTests; this pins that the wiring drives the dependency declaration -- by the provider's concrete type, plus the dispatcher the handlers registered on.
        ModuleWindow headless = new ModuleWindow();
        Assert.That(headless.Dependencies, Is.Empty);
        WindowingHarness harness = new WindowingHarness();
        Assert.That(harness.ModuleWindow.Dependencies, Is.EqualTo(new[] { typeof(ModuleEvents), typeof(PlatformWindowingFake) }));
    }

    [Test]
    public void WireEventsFlowThroughModuleEventsToTheWindow()
    {
        // The path live platform events take, minus the pinvoke: a scripted source feeding a REAL ModuleEvents, fanning out to ModuleWindow's typed handlers, landing on the public Window events. Under an engine because the dropped record below is logged, and logging needs one.
        using EngineScope scope = new EngineScope();
        WindowingHarness harness = new WindowingHarness();
        Window window = harness.ModuleWindow.CreateWindow("w", 320, 240);
        List<string> journal = new List<string>();
        window.Resized += (w, width, height) =>
        {
            // The contract a handler relies on: the window's own size has ALREADY updated when the event fires.
            Assert.That(w.Width, Is.EqualTo(width));
            Assert.That(w.Height, Is.EqualTo(height));
            journal.Add($"resized:{width}x{height}");
        };
        window.Key += (w, key) => journal.Add($"key:{key.Code}:{(key.Pressed ? "down" : "up")}:{(key.Repeat ? "repeat" : "fresh")}:{(int)key.Modifiers}");
        window.FocusChanged += (w, focused) => journal.Add($"focus:{focused}");
        window.CloseRequested += w => journal.Add("close-requested");

        harness.PushResized(window, 800, 600);
        harness.PushKey(window, new KeyEventData(KeyCode.Escape, pressed: true, repeat: false, KeyModifiers.Control));
        harness.PushFocusChanged(window, true);
        harness.PushCloseRequested(window);
        // An event for a window nobody knows: dropped with a debug line, never a throw.
        harness.Source.Push(Buckminster.Windowing.Ffi.EventWindowResized.BuckminsterTypeId, new Buckminster.Windowing.Ffi.EventWindowResized { Window = 0xDEAD, Width = 1, Height = 1 });
        // Pushed is not delivered: like the real queue, records wait for the pump.
        Assert.That(journal, Is.Empty);
        harness.PumpEvents();

        Assert.That(journal, Is.EqualTo(new[] { "resized:800x600", "key:Escape:down:fresh:2", "focus:True", "close-requested" }));
        Assert.That(window.Width, Is.EqualTo(800u));
        Assert.That(window.Height, Is.EqualTo(600u));
    }

    [Test]
    public void WireEventsForADestroyedWindowAreDropped()
    {
        // Records already queued when a window dies address a handle nobody maps any more: dropped at resolution, never delivered to the dead window and never a throw. Under an engine because each drop is logged, and logging needs one.
        using EngineScope scope = new EngineScope();
        WindowingHarness harness = new WindowingHarness();
        Window window = harness.ModuleWindow.CreateWindow("w", 320, 240);
        List<string> journal = new List<string>();
        window.Resized += (w, width, height) => journal.Add("resized");
        window.Key += (w, key) => journal.Add("key");
        window.FocusChanged += (w, focused) => journal.Add("focus");
        window.CloseRequested += w => journal.Add("close-requested");
        harness.PushResized(window, 800, 600);
        harness.PushKey(window, new KeyEventData(KeyCode.Space, pressed: true, repeat: false, KeyModifiers.None));
        harness.PushFocusChanged(window, true);
        harness.PushCloseRequested(window);
        window.Destroy();
        harness.PumpEvents();
        Assert.That(journal, Is.Empty);
        Assert.That(window.Width, Is.EqualTo(320u));

        // The same inside one pump: the close handler destroys the window, and the key record queued behind it is dropped rather than delivered.
        Window second = harness.ModuleWindow.CreateWindow("second", 320, 240);
        second.CloseRequested += w =>
        {
            journal.Add("second:close-requested");
            w.Destroy();
        };
        second.Key += (w, key) => journal.Add("second:key");
        harness.PushCloseRequested(second);
        harness.PushKey(second, new KeyEventData(KeyCode.Space, pressed: true, repeat: false, KeyModifiers.None));
        harness.PumpEvents();
        Assert.That(journal, Is.EqualTo(new[] { "second:close-requested" }));
    }

    [Test]
    public void APumpFromInsideADestroyedHandlerCannotReachTheDyingWindow()
    {
        // Destroyed is the attachment-teardown hook, and teardown code may pump. The window is latched dead by then, so a record still queued for it must be dropped, not applied to a destroyed window. Under an engine because the drop is logged, and logging needs one.
        using EngineScope scope = new EngineScope();
        WindowingHarness harness = new WindowingHarness();
        Window window = harness.ModuleWindow.CreateWindow("w", 320, 240);
        bool resized = false;
        window.Resized += (w, width, height) => resized = true;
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
        Window window = harness.ModuleWindow.CreateWindow("w", 320, 240);
        harness.Source.Push(Buckminster.Windowing.Ffi.EventWindowResized.BuckminsterTypeId, new Buckminster.Windowing.Ffi.EventWindowResized { Window = window.NativeRid, Width = 800, Height = 600 });
        harness.PumpEvents();
        Assert.That(window.Width, Is.EqualTo(800u));
        Assert.That(window.Height, Is.EqualTo(600u));
    }

    [Test]
    public void WireKeyEventDecodesPressedAndRepeatIndependently()
    {
        // Deliberately lopsided records (an "up" that claims repeat never comes off a real keyboard): with the two bytes set differently, a decoder that transposed them cannot pass. Raw records rather than the harness's typed push, so a transposition there could not cancel one here.
        WindowingHarness harness = new WindowingHarness();
        EventSourceFake source = harness.Source;
        Window window = harness.ModuleWindow.CreateWindow("w", 320, 240);
        List<string> journal = new List<string>();
        window.Key += (w, key) => journal.Add($"{(key.Pressed ? "down" : "up")}:{(key.Repeat ? "repeat" : "fresh")}");
        source.Push(Buckminster.Input.Ffi.EventKey.BuckminsterTypeId, new Buckminster.Input.Ffi.EventKey { Window = window.NativeRid, Keycode = KeyCode.KeyA, Pressed = 1, Repeat = 0, Modifiers = 0 });
        source.Push(Buckminster.Input.Ffi.EventKey.BuckminsterTypeId, new Buckminster.Input.Ffi.EventKey { Window = window.NativeRid, Keycode = KeyCode.KeyA, Pressed = 0, Repeat = 1, Modifiers = 0 });
        harness.PumpEvents();
        Assert.That(journal, Is.EqualTo(new[] { "down:fresh", "up:repeat" }));
    }

    [Test]
    public void WireKeyEventCarriesItsModifierSetAndRejectsUndeclaredBits()
    {
        WindowingHarness harness = new WindowingHarness();
        EventSourceFake source = harness.Source;
        Window window = harness.ModuleWindow.CreateWindow("w", 320, 240);
        List<KeyModifiers> seen = new List<KeyModifiers>();
        window.Key += (w, key) => seen.Add(key.Modifiers);
        source.Push(Buckminster.Input.Ffi.EventKey.BuckminsterTypeId, new Buckminster.Input.Ffi.EventKey { Window = window.NativeRid, Keycode = KeyCode.KeyA, Pressed = 1, Repeat = 0, Modifiers = KeyModifiers.None });
        source.Push(Buckminster.Input.Ffi.EventKey.BuckminsterTypeId, new Buckminster.Input.Ffi.EventKey { Window = window.NativeRid, Keycode = KeyCode.KeyA, Pressed = 1, Repeat = 0, Modifiers = KeyModifiers.Shift | KeyModifiers.Meta });
        harness.PumpEvents();
        Assert.That(seen, Is.EqualTo(new[] { KeyModifiers.None, KeyModifiers.Shift | KeyModifiers.Meta }));

        // A bit the Rust vocabulary does not declare is an exception at the dispatcher, never a mystery modifier in a Key handler.
        source.Push(Buckminster.Input.Ffi.EventKey.BuckminsterTypeId, new Buckminster.Input.Ffi.EventKey { Window = window.NativeRid, Keycode = KeyCode.KeyA, Pressed = 1, Repeat = 0, Modifiers = KeyModifiers.Shift | (KeyModifiers)0x10 });
        Assert.That(() => harness.PumpEvents(), Throws.TypeOf<InvalidOperationException>().With.Message.Contains("KeyModifiers"));
        Assert.That(seen.Count, Is.EqualTo(2));
    }

    [Test]
    public void KeyModifiersIsAGeneratedFlagsEnum()
    {
        // Public game-facing surface, generated from the Rust bit vocabulary; the api-dump gate renders no attributes, so [Flags] is held here.
        Assert.That(typeof(KeyModifiers).IsDefined(typeof(FlagsAttribute), false), Is.True);
        Assert.That(KeyModifiers.Shift | KeyModifiers.Control, Is.EqualTo((KeyModifiers)3));
    }

    [Test]
    public void WireKeyEventWithAnUndeclaredKeycodeIsRejectedLoudly()
    {
        // The generated validator runs on decode, so a producer emitting a keycode the Rust list does not declare is an exception at the dispatcher -- never a garbage KeyCode handed to a Key handler.
        WindowingHarness harness = new WindowingHarness();
        EventSourceFake source = harness.Source;
        Window window = harness.ModuleWindow.CreateWindow("w", 320, 240);
        bool handled = false;
        window.Key += (w, key) => handled = true;
        source.Push(Buckminster.Input.Ffi.EventKey.BuckminsterTypeId, new Buckminster.Input.Ffi.EventKey { Window = window.NativeRid, Keycode = (KeyCode)9999, Pressed = 1, Repeat = 0, Modifiers = 0 });
        Assert.That(() => harness.PumpEvents(), Throws.TypeOf<InvalidOperationException>().With.Message.Contains("KeyCode"));
        Assert.That(handled, Is.False);
    }

    [Test]
    public void ShutdownDestroysRemainingLiveWindows()
    {
        // An exit queued by anything other than a cooperative close leaves live windows; module teardown must destroy them (native windows would otherwise leak until process exit -- virtual ones prove the walk).
        ModuleWindow module = new ModuleWindow();
        Window destroyed;
        Window survivorOne;
        Window survivorTwo;
        using (EngineScope scope = new EngineScope(modules: new IModule[] { module }))
        {
            Engine.PumpEvents();
            destroyed = module.CreateWindow("already gone", 320, 240);
            survivorOne = module.CreateWindow("one", 320, 240);
            survivorTwo = module.CreateWindow("two", 320, 240);
            destroyed.Destroy();
        }
        Assert.That(survivorOne.IsDestroyed, Is.True);
        Assert.That(survivorTwo.IsDestroyed, Is.True);
        Assert.That(destroyed.IsDestroyed, Is.True);
    }

    [Test]
    public void DestroyedFiresOnceAfterTheLatchAndBeforeModuleTeardown()
    {
        ModuleWindow module = new ModuleWindow();
        Window window = module.CreateWindow("w", 320, 240);
        int fired = 0;
        window.Destroyed += w =>
        {
            fired += 1;
            // The latch is already set when handlers run (a handler calling Destroy again must be a no-op, not a recursion) -- attachment owners tear down their state here, before the native window goes.
            Assert.That(w.IsDestroyed, Is.True);
            w.Destroy();
        };
        window.Destroy();
        Assert.That(fired, Is.EqualTo(1));
        window.Destroy();
        Assert.That(fired, Is.EqualTo(1), "an already-destroyed window must not re-fire Destroyed");
    }

    [Test]
    public void ModuleWindowRegistersAndPumpsHeadlessly()
    {
        // As an engine module with no platform, PumpEvents is a no-op -- the platform-less composition, on every cell.
        using EngineScope scope = new EngineScope(modules: new IModule[] { new ModuleWindow() });
        Engine.PumpEvents();
        Engine.PumpEvents();
        Engine.Tick(0.016);
        Assert.That(Engine.TickCount, Is.EqualTo(1ul));
    }
}

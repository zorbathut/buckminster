using System;
using System.Collections.Generic;
using NUnit.Framework;

namespace Buckminster.Tests;

// ModuleWindow with no platform module: windows are virtual (no native backing) and events arrive only by injection -- which is exactly what makes the event plumbing testable headlessly on every cell. (The future recorded-input trace is a separate concern: it taps and replays through ModuleEvents.Dispatch, and injection is outside it.) Window.Id (per-module creation-order index) is run-stable where native RIDs are not -- the identity a future recorded trace would key on; native RIDs are a platform detail virtual windows don't have.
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
    public void InjectedEventsFireThePerWindowEvents()
    {
        ModuleWindow module = new ModuleWindow();
        Window window = module.CreateWindow("w", 320, 240);
        List<string> journal = new List<string>();
        window.Resized += (w, width, height) =>
        {
            // The contract a handler relies on: the window's own size has ALREADY updated when the event fires.
            Assert.That(w.Width, Is.EqualTo(width));
            Assert.That(w.Height, Is.EqualTo(height));
            journal.Add($"resized:{width}x{height}");
        };
        window.CloseRequested += w => journal.Add("close-requested");
        window.Key += (w, key) => journal.Add($"key:{key.Code}:{(key.Pressed ? "down" : "up")}:{(key.Repeat ? "repeat" : "fresh")}:{(int)key.Modifiers}");
        window.FocusChanged += (w, focused) => journal.Add($"focus:{focused}");

        window.InjectResized(800, 600);
        Assert.That(window.Width, Is.EqualTo(800u));
        Assert.That(window.Height, Is.EqualTo(600u));
        window.InjectKey(new KeyEventData(KeyCode.Escape, pressed: true, repeat: false, KeyModifiers.Control));
        window.InjectFocusChanged(true);
        window.InjectCloseRequested();
        Assert.That(journal, Is.EqualTo(new[] { "resized:800x600", "key:Escape:down:fresh:2", "focus:True", "close-requested" }));
    }

    [Test]
    public void DestroyFromInsideACloseRequestedHandlerWorks()
    {
        // The single most natural consumer line -- window.CloseRequested += destroy -- must work, not be prohibited in prose.
        ModuleWindow module = new ModuleWindow();
        Window window = module.CreateWindow("w", 320, 240);
        window.CloseRequested += w => w.Destroy();
        window.InjectCloseRequested();
        Assert.That(window.IsDestroyed, Is.True);
    }

    [Test]
    public void DestroyIsIdempotentAndInjectingIntoADestroyedWindowThrows()
    {
        ModuleWindow module = new ModuleWindow();
        Window window = module.CreateWindow("w", 320, 240);
        window.Destroy();
        window.Destroy();
        Assert.That(window.IsDestroyed, Is.True);
        // Injecting into a destroyed window is a caller bug (the platform producer resolves-and-drops unknown windows BEFORE injecting, so it can never hit this). Every inject method guards -- the convention each future event family's method must follow, so all four are pinned.
        Assert.Throws<InvalidOperationException>(() => window.InjectResized(1, 1));
        Assert.Throws<InvalidOperationException>(() => window.InjectCloseRequested());
        Assert.Throws<InvalidOperationException>(() => window.InjectFocusChanged(true));
        Assert.Throws<InvalidOperationException>(() => window.InjectKey(new KeyEventData(KeyCode.Space, pressed: true, repeat: false, KeyModifiers.None)));
    }

    // A fake window-ops provider for the seam (the real one lives in the host-desktop assembly, which tests can't reference -- it would drag pinvoke-bearing code into the wasm publishes, the exact thing the hoist removed). These tests only exercise wiring, never a live platform.
    private sealed class PlatformFake : IPlatformWindowing
    {
        private ulong nextRid = 1;

        public ulong CreateNativeWindow(string title, uint width, uint height)
        {
            // Distinct nonzero rids: nonzero marks the window native-backed, distinct keeps ModuleWindow's byNativeRid map from a confusing duplicate-key blowup if a test ever creates two.
            return nextRid++;
        }

        public void DestroyNativeWindow(ulong window)
        {
        }

        public void SetNativeWindowTitle(ulong window, string title)
        {
        }
    }

    [Test]
    public void DependenciesFollowThePlatformWiring()
    {
        // The registry's topo behavior itself is pinned by ModuleRegistryTests; this pins that the wiring drives the dependency declaration -- by the provider's concrete type, plus the dispatcher the handlers registered on.
        ModuleWindow headless = new ModuleWindow();
        Assert.That(headless.Dependencies, Is.Empty);
        ModuleWindow windowed = new ModuleWindow(new ModuleEvents(), new PlatformFake());
        Assert.That(windowed.Dependencies, Is.EqualTo(new[] { typeof(ModuleEvents), typeof(PlatformFake) }));
    }

    [Test]
    public void WireEventsFlowThroughModuleEventsToTheWindow()
    {
        // The path live platform events take, minus the pinvoke: a scripted source feeding a REAL ModuleEvents, fanning out to ModuleWindow's typed handlers, landing on the public Window events.
        EventSourceFake source = new EventSourceFake();
        ModuleEvents events = new ModuleEvents(source);
        ModuleWindow module = new ModuleWindow(events, new PlatformFake());
        Window window = module.CreateWindow("w", 320, 240);
        List<string> journal = new List<string>();
        window.Resized += (w, width, height) => journal.Add($"resized:{width}x{height}");
        window.Key += (w, key) => journal.Add($"key:{key.Code}:{(key.Pressed ? "down" : "up")}");
        window.FocusChanged += (w, focused) => journal.Add($"focus:{focused}");
        window.CloseRequested += w => journal.Add("close-requested");

        source.Push(Buckminster.Windowing.Ffi.EventWindowResized.BuckminsterTypeId, new Buckminster.Windowing.Ffi.EventWindowResized { Window = window.NativeRid, Width = 800, Height = 600 });
        source.Push(Buckminster.Input.Ffi.EventKey.BuckminsterTypeId, new Buckminster.Input.Ffi.EventKey { Window = window.NativeRid, Keycode = KeyCode.Escape, Pressed = 1, Repeat = 0, Modifiers = 0 });
        source.Push(Buckminster.Windowing.Ffi.EventWindowFocusChanged.BuckminsterTypeId, new Buckminster.Windowing.Ffi.EventWindowFocusChanged { Window = window.NativeRid, Focused = 1 });
        source.Push(Buckminster.Windowing.Ffi.EventWindowCloseRequested.BuckminsterTypeId, new Buckminster.Windowing.Ffi.EventWindowCloseRequested { Window = window.NativeRid });
        // An event for a window nobody knows: dropped with a debug line, never a throw.
        source.Push(Buckminster.Windowing.Ffi.EventWindowResized.BuckminsterTypeId, new Buckminster.Windowing.Ffi.EventWindowResized { Window = 0xDEAD, Width = 1, Height = 1 });
        events.PumpEvents();

        Assert.That(journal, Is.EqualTo(new[] { "resized:800x600", "key:Escape:down", "focus:True", "close-requested" }));
        Assert.That(window.Width, Is.EqualTo(800u));
    }

    [Test]
    public void WireKeyEventDecodesPressedAndRepeatIndependently()
    {
        // Deliberately lopsided records (an "up" that claims repeat never comes off a real keyboard): with the two bytes set differently, a decoder that transposed them cannot pass.
        EventSourceFake source = new EventSourceFake();
        ModuleEvents events = new ModuleEvents(source);
        ModuleWindow module = new ModuleWindow(events, new PlatformFake());
        Window window = module.CreateWindow("w", 320, 240);
        List<string> journal = new List<string>();
        window.Key += (w, key) => journal.Add($"{(key.Pressed ? "down" : "up")}:{(key.Repeat ? "repeat" : "fresh")}");
        source.Push(Buckminster.Input.Ffi.EventKey.BuckminsterTypeId, new Buckminster.Input.Ffi.EventKey { Window = window.NativeRid, Keycode = KeyCode.KeyA, Pressed = 1, Repeat = 0, Modifiers = 0 });
        source.Push(Buckminster.Input.Ffi.EventKey.BuckminsterTypeId, new Buckminster.Input.Ffi.EventKey { Window = window.NativeRid, Keycode = KeyCode.KeyA, Pressed = 0, Repeat = 1, Modifiers = 0 });
        events.PumpEvents();
        Assert.That(journal, Is.EqualTo(new[] { "down:fresh", "up:repeat" }));
    }

    [Test]
    public void WireKeyEventCarriesItsModifierSetAndRejectsUndeclaredBits()
    {
        EventSourceFake source = new EventSourceFake();
        ModuleEvents events = new ModuleEvents(source);
        ModuleWindow module = new ModuleWindow(events, new PlatformFake());
        Window window = module.CreateWindow("w", 320, 240);
        List<KeyModifiers> seen = new List<KeyModifiers>();
        window.Key += (w, key) => seen.Add(key.Modifiers);
        source.Push(Buckminster.Input.Ffi.EventKey.BuckminsterTypeId, new Buckminster.Input.Ffi.EventKey { Window = window.NativeRid, Keycode = KeyCode.KeyA, Pressed = 1, Repeat = 0, Modifiers = KeyModifiers.None });
        source.Push(Buckminster.Input.Ffi.EventKey.BuckminsterTypeId, new Buckminster.Input.Ffi.EventKey { Window = window.NativeRid, Keycode = KeyCode.KeyA, Pressed = 1, Repeat = 0, Modifiers = KeyModifiers.Shift | KeyModifiers.Meta });
        events.PumpEvents();
        Assert.That(seen, Is.EqualTo(new[] { KeyModifiers.None, KeyModifiers.Shift | KeyModifiers.Meta }));

        // A bit the Rust vocabulary does not declare is an exception at the dispatcher, never a mystery modifier in a Key handler.
        source.Push(Buckminster.Input.Ffi.EventKey.BuckminsterTypeId, new Buckminster.Input.Ffi.EventKey { Window = window.NativeRid, Keycode = KeyCode.KeyA, Pressed = 1, Repeat = 0, Modifiers = KeyModifiers.Shift | (KeyModifiers)0x10 });
        Assert.That(() => events.PumpEvents(), Throws.TypeOf<InvalidOperationException>().With.Message.Contains("KeyModifiers"));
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
        EventSourceFake source = new EventSourceFake();
        ModuleEvents events = new ModuleEvents(source);
        ModuleWindow module = new ModuleWindow(events, new PlatformFake());
        Window window = module.CreateWindow("w", 320, 240);
        bool handled = false;
        window.Key += (w, key) => handled = true;
        source.Push(Buckminster.Input.Ffi.EventKey.BuckminsterTypeId, new Buckminster.Input.Ffi.EventKey { Window = window.NativeRid, Keycode = (KeyCode)9999, Pressed = 1, Repeat = 0, Modifiers = 0 });
        Assert.That(() => events.PumpEvents(), Throws.TypeOf<InvalidOperationException>().With.Message.Contains("KeyCode"));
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
        // As an engine module with no platform, PumpEvents is a no-op -- the composition the smoke row and every wasm cell run.
        using EngineScope scope = new EngineScope(modules: new IModule[] { new ModuleWindow() });
        Engine.PumpEvents();
        Engine.PumpEvents();
        Engine.Tick(0.016);
        Assert.That(Engine.TickCount, Is.EqualTo(1ul));
    }
}

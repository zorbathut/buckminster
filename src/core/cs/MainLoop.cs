using System;
using System.Diagnostics;

namespace Buckminster;

// Core-provided frame composition: each host calls Iterate() at its platform's cadence (owned loop, rAF, display link), and pacing lives here, not in hosts. Iterate turns elapsed time into 0..N fixed-step ticks plus one render, or, while the app is suspended, only pumps events; the Engine primitives stay public for tests and the future replay harness. It never blocks: sleeping between iterates is the host's job.
public static class MainLoop
{
    // Reset by Engine.Initialize, so a host wanting a different step sets it after Initialize, before the first Iterate. Guarded because a nonpositive step would silently mean zero ticks forever.
    public static double FixedStep
    {
        get
        {
            return fixedStep;
        }
        set
        {
            if (!(value > 0.0))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "FixedStep must be positive");
            }
            fixedStep = value;
        }
    }

    private static double fixedStep = FixedStepDefault;

    private const double FixedStepDefault = 1.0 / 60.0;

    // Spiral-of-death clamp: the excess beyond this many steps is dropped, so a stall becomes slowed sim time rather than an unbounded catch-up burst.
    internal const int MaxStepsPerIterate = 8;

    private static readonly Stopwatch clock = new Stopwatch();
    private static readonly Func<double> readClock = () => clock.Elapsed.TotalSeconds;
    private static double lastIterateSeconds;
    private static double accumulator;
    // The app resumed during this iterate's pump, so the elapsed time it was given includes the time away.
    private static bool dropElapsed;

    // Reads the monotonic clock and runs one frame.
    public static void Iterate()
    {
        if (!clock.IsRunning)
        {
            clock.Start();
        }
        IterateWithClock(readClock);
    }

    // Iterate with the clock as an argument, for a test of what it reads when.
    internal static void IterateWithClock(Func<double> readSeconds)
    {
        double now = readSeconds();
        double elapsed = now - lastIterateSeconds;
        lastIterateSeconds = now;
        bool wasReady = Engine.IsReady;
        IterateCore(elapsed);
        if (Engine.IsReady && !wasReady)
        {
            // This iterate did the engine's start, which may have taken seconds: game time counts from its end.
            lastIterateSeconds = readSeconds();
        }
    }

    // Iterate minus the clock read.
    internal static void IterateWithElapsed(double elapsedSeconds)
    {
        IterateCore(elapsedSeconds);
    }

    private static void IterateCore(double elapsed)
    {
        if (!Engine.IsReady)
        {
            // The pump that initializes delivers no events, and one that starts a module may take as long as a game's load. What came meanwhile is delivered after either: this may be the one frame a host runs to suspend an app that left the screen as it started.
            bool again = true;
            while (again)
            {
                (bool, bool) before = (Engine.IsInitialized, Engine.IsReady);
                Engine.PumpEvents();
                again = (Engine.IsInitialized, Engine.IsReady) != before;
            }
            // Tick 0 is pinned to Ready (PLAN.md determinism), so the time it took must never become a tick burst: the accumulator starts at Ready. No Render either; the first real frame is one heartbeat away.
            accumulator = 0.0;
            return;
        }
        Engine.PumpEvents();
        if (Engine.IsSuspended)
        {
            return;
        }
        if (dropElapsed)
        {
            dropElapsed = false;
            elapsed = 0.0;
        }
        accumulator += elapsed;
        // Clamp before dividing, so the int cast can never overflow however absurd the elapsed value.
        int steps;
        if (accumulator >= FixedStep * MaxStepsPerIterate)
        {
            steps = MaxStepsPerIterate;
            // Clamped: drop the excess entirely (see MaxStepsPerIterate).
            accumulator = 0.0;
        }
        else
        {
            steps = (int)(accumulator / FixedStep);
            accumulator -= steps * FixedStep;
        }
        for (int i = 0; i < steps; i++)
        {
            if (Engine.ExitQueued)
            {
                // The host's loop condition is about to see the flag; ticking past the exit point would make the final tick count timing-dependent.
                break;
            }
            Engine.Tick(FixedStep);
        }
        Engine.Render();
    }

    // Keeps the time the app was suspended from the sim: the iterate that delivers the resume counts no time at all, however much of it the app was running for.
    internal static void DropElapsed()
    {
        dropElapsed = true;
    }

    // Cycle-state reset, called by Engine.Initialize.
    internal static void ResetPacing()
    {
        FixedStep = FixedStepDefault;
        clock.Reset();
        lastIterateSeconds = 0.0;
        accumulator = 0.0;
        dropElapsed = false;
    }
}

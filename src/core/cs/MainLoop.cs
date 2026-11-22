using System;
using System.Diagnostics;

namespace Buckminster;

// Core-provided frame composition: each host calls Iterate() at its platform's cadence (owned loop, rAF, display link), and pacing lives here, not in hosts. Iterate turns elapsed time into 0..N fixed-step ticks plus one render; the Engine primitives stay public for tests and the future replay harness. It never blocks: sleeping between iterates is the host's job.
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
    private static double lastIterateSeconds;
    private static double accumulator;

    // Reads the monotonic clock and runs one frame.
    public static void Iterate()
    {
        if (!clock.IsRunning)
        {
            clock.Start();
        }
        double now = clock.Elapsed.TotalSeconds;
        double elapsed = now - lastIterateSeconds;
        lastIterateSeconds = now;
        IterateCore(elapsed);
    }

    // Iterate minus the clock read.
    internal static void IterateWithElapsed(double elapsedSeconds)
    {
        IterateCore(elapsedSeconds);
    }

    private static void IterateCore(double elapsed)
    {
        bool wasReady = Engine.IsReady;
        Engine.PumpEvents();
        if (!Engine.IsReady)
        {
            // Still initializing: nothing to pace or render.
            return;
        }
        if (!wasReady)
        {
            // Tick 0 is pinned to Ready (PLAN.md determinism), so init time must never become a tick burst: the accumulator starts here. No Render either; the first real frame is one heartbeat away.
            accumulator = 0.0;
            return;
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

    // Cycle-state reset, called by Engine.Initialize.
    internal static void ResetPacing()
    {
        FixedStep = FixedStepDefault;
        clock.Reset();
        lastIterateSeconds = 0.0;
        accumulator = 0.0;
    }
}

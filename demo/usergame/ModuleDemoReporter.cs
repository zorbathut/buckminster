using System;

namespace Buckminster.Usergame.Demo;

// The demo's dependent module: on a run with no windows it queues exit after TicksToRun ticks, the headless smoke's run; windowed, the window's close does. Declares the Clock dependency and holds the instance by constructor -- explicit boot-list assembly means the usergame wires its own instances; the parameterless-ctor convention belongs to the future discovery model, not this.
public sealed class ModuleDemoReporter : IModule
{
    private const ulong TicksToRun = 100;

    private readonly ModuleDemoClock clock;
    private bool exits;

    public ModuleDemoReporter(ModuleDemoClock clock)
    {
        this.clock = clock;
    }

    public Type[] Dependencies
    {
        get { return new[] { typeof(ModuleDemoClock), typeof(Buckminster.Os.ModuleWindow) }; }
    }

    public void Initialize()
    {
        exits = !Engine.Module<Buckminster.Os.ModuleWindow>().CanCreateWindows;
        Log.Info(exits ? $"ModuleDemoReporter initialized; running to {TicksToRun} ticks" : "ModuleDemoReporter initialized; running until the window closes");
    }

    public void Shutdown()
    {
    }

    public void PumpEvents()
    {
    }

    public void Tick(double dt)
    {
        if (clock.Ticks % 25 == 0)
        {
            Log.Info($"ModuleDemoReporter: {clock.Ticks} ticks");
        }
        if (exits && clock.Ticks >= TicksToRun)
        {
            Log.Info("ModuleDemoReporter: done, queueing exit");
            Engine.QueueExit();
        }
    }
}

using System;

namespace Buckminster.Usergame.Demo;

// The demo's root module. Its own counter rather than a read of Engine.TickCount, so the Reporter's dependency on it carries real data. Also the demo's demesne owner: the usergame sets up its own environment for now -- create in Initialize, publish as the ambient Current, tear down in Shutdown.
public sealed class ModuleDemoClock : IModule
{
    public ulong Ticks { get; private set; }

    private Demesne? demesne;

    public Type[] Dependencies
    {
        get { return Type.EmptyTypes; }
    }

    public void Initialize()
    {
        demesne = new Demesne();
        Demesne.Current = demesne;
        Log.Info("ModuleDemoClock initialized");
    }

    public void Shutdown()
    {
        Demesne.Current = null;
        demesne!.Dispose();
    }

    public void PumpEvents()
    {
    }

    public void Tick(double dt)
    {
        Ticks += 1;
    }
}

using System;
using System.Collections.Generic;
using System.Threading;
using Buckminster.Stage;

namespace Buckminster.Usergame.FixturePhone;

// The fixture's entry.
public sealed class UsergameFixturePhone : IUsergame
{
    // Long enough for a smoke to stop the app before the engine is up.
    private static readonly TimeSpan SlowStart = TimeSpan.FromSeconds(2);

    public IEnumerable<IModule> Compose(UsergameContext context)
    {
        // The engine's log isn't up yet.
        Console.WriteLine("UsergameFixturePhone: a slow start");
        Thread.Sleep(SlowStart);
        return new IModule[] { new ModuleFixturePhone(ModuleStage.From(context)) };
    }
}

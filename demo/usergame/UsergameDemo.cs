using System.Collections.Generic;
using System.Linq;
using Buckminster.Input;
using Buckminster.Stage;

namespace Buckminster.Usergame.Demo;

// The demo's entry, named by its project.xml. Headless it runs the clock-and-reporter composition (100 ticks and out), which the headless smoke runs; windowed it opens one window and clears it, and reads the pads.
public sealed class UsergameDemo : IUsergame
{
    public IEnumerable<IModule> Modules(UsergameContext context)
    {
        // The project lists the stage, which a windowed run boots; its absence is the headless run.
        ModuleStage? stage = context.PackageModules.OfType<ModuleStage>().SingleOrDefault();
        if (stage == null)
        {
            // Clock first: Reporter depends on it and follows it in tick order, so both registry orderings (init topo-sort, tick list-order) are exercised.
            ModuleDemoClock clock = new ModuleDemoClock();
            return new IModule[] { clock, new ModuleDemoReporter(clock) };
        }
        // The project lists the gamepad package, so the host boots its module ahead of the game's.
        ModuleGamepad gamepads = context.PackageModules.OfType<ModuleGamepad>().Single();
        stage.Settings.Title = "Buckminster demo -- Escape or close button quits";
        stage.Settings.Width = 640;
        stage.Settings.Height = 360;
        return new IModule[] { new ModuleDemoWindowed(stage, gamepads), new ModuleDemoSurface(stage) };
    }
}

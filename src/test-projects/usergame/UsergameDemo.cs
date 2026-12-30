using System.Collections.Generic;
using System.Linq;
using Buckminster.Input;
using Buckminster.Stage;

namespace Buckminster.Usergame.Demo;

// The demo's entry, named by its project.xml: one module set for every run. On a run with no windows the clock and reporter run 100 ticks and out, which the headless smoke runs; windowed the demo opens one window and clears it, and reads the pads.
public sealed class UsergameDemo : IUsergame
{
    private ModuleStage? stage;
    private ModuleDemoSurface? surface;

    public IEnumerable<IModule> Compose(UsergameContext context)
    {
        stage = ModuleStage.From(context);
        // The project lists the gamepad package, so the host boots its module ahead of the game's.
        ModuleGamepad gamepads = context.PackageModules.OfType<ModuleGamepad>().Single();
        stage.Settings.Title = "Buckminster demo -- Escape or close button quits";
        stage.Settings.Width = 640;
        stage.Settings.Height = 360;
        stage.Settings.LoadingPicture = ModuleDemoSurface.Checker;
        surface = new ModuleDemoSurface(stage);
        // Clock first: Reporter depends on it and follows it in tick order, so both registry orderings (init topo-sort, tick list-order) are exercised.
        ModuleDemoClock clock = new ModuleDemoClock();
        return new IModule[] { clock, new ModuleDemoReporter(clock), new ModuleDemoWindowed(stage, gamepads), surface };
    }

    // On every run, the headless one included, whose renderer has no GPU.
    public void Started()
    {
        surface!.Load(stage!.Renderer);
    }
}

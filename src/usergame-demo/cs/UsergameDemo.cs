namespace Buckminster.Usergame.Demo;

// The usergame's entry convention for now: module-list factories the host folds into its boot list (the HOST assembles the list and constructs any platform modules; the usergame receives engine-module types (core, windowing) and never touches host types). A richer entry type (IUsergame or similar) waits for something that needs it -- config ownership, lifecycle hooks, dynamic loading.
public static class UsergameDemo
{
    // The headless composition (100 ticks and out), which the smoke row runs.
    public static IModule[] Modules()
    {
        // Clock first: Reporter depends on it and follows it in tick order, so both registry orderings (init topo-sort, tick list-order) are exercised.
        ModuleDemoClock clock = new ModuleDemoClock();
        return new IModule[] { clock, new ModuleDemoReporter(clock) };
    }

    // The windowed composition's usergame half. The host supplies the ModuleWindow it wired to its platform module: window plumbing is host territory, window use is game setup.
    public static IModule[] ModulesWindowed(ModuleWindow moduleWindow)
    {
        return new IModule[] { new ModuleDemoWindowed(moduleWindow) };
    }
}

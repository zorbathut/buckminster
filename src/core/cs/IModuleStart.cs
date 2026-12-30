namespace Buckminster;

/// <summary>Opt-in for a module whose start takes longer than its <see cref="IModule.Initialize"/>, such as one that waits for a GPU: the engine isn't ready, so nothing ticks or renders and the usergame's Started hasn't run, until the module says it has started. Every module's events are pumped meanwhile.</summary>
public interface IModuleStart
{
    /// <summary>Goes on with the module's start; true once it's done, after which it isn't called again. Modules start one at a time, in the order they initialized, once all have: one that isn't done is called again next pump, after the events, and holds back those after it. Not called while the app is suspended or once exit is queued. A throw stops the engine, as one from Initialize does, and the module still shuts down.</summary>
    bool Start();
}

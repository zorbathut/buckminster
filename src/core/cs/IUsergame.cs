using System;
using System.Collections.Generic;

namespace Buckminster;

/// <summary>A game's code entry: the type a project's project.xml names as its usergame, for a game whose setup needs code. The host constructs it with its parameterless constructor, asks it to <see cref="Compose"/> the game once, before the engine initializes, then calls <see cref="Started"/> once every module has started and <see cref="Stopping"/> before any shuts down. Each hook defaults to doing nothing, so a game writes only those it uses; a misspelled or non-public one compiles and never runs. An instance serves one run, so it may keep what it composes and starts until it stops. A project without one runs on its packages' modules alone.</summary>
public interface IUsergame
{
    /// <summary>Before the engine exists: the game's settings for the modules it builds on (the stage's window, through ModuleStage.From) and its own modules, appended to the boot list after the host's and the project's package modules. Engine services aren't up yet, so setup that uses them (logging, loading, building scenes) belongs in <see cref="Started"/>. The host's modules the game builds on (windowing's ModuleWindow) are in the context's HostModules, and the package modules (the gamepad package's ModuleGamepad) in its PackageModules. A game composes the same modules on every run (owner call, 2026-12-16); a module whose behaviour depends on whether the run has windows asks ModuleWindow.CanCreateWindows at its Initialize. None by default.</summary>
    IEnumerable<IModule> Compose(UsergameContext context)
    {
        return Array.Empty<IModule>();
    }

    /// <summary>Once every module has started, before any ticks or renders and before Engine.IsReady: the game's setup and its loading, which may take as long as it needs, though the system may call an app that takes seconds unresponsive. If a module took several pumps to start (<see cref="IModuleStart"/>), modules have pumped events before it, <see cref="Engine.Lifecycle"/>'s Suspended possibly among them. It never runs when the run ends before that. A throw stops the engine as a module's failed initialization would, and then <see cref="Stopping"/> isn't called, so fallible work goes first, before anything needs releasing.</summary>
    void Started()
    {
    }

    /// <summary>As the engine shuts down, before any module does, when <see cref="Started"/> completed: the game's last chance to use the modules, such as to save. What it loaded through the stage's renderer goes with the renderer, so it needs no releasing here. The engine is shutting down, so Engine.Module no longer finds modules: keep what's needed from <see cref="Compose"/> or <see cref="Started"/>. A throw is logged and shutdown goes on. Never guaranteed: a closed browser tab or a killed process runs no shutdown at all.</summary>
    void Stopping()
    {
    }
}

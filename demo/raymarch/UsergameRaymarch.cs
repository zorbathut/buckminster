using System.Collections.Generic;
using Buckminster.Stage;

namespace Buckminster.Usergame.Raymarch;

// The raymarch demo's entry, named by its project.xml. It needs the stage's window, so a headless run is refused.
public sealed class UsergameRaymarch : IUsergame
{
    public IEnumerable<IModule> Modules(UsergameContext context)
    {
        ModuleStage stage = ModuleStage.From(context);
        stage.Settings.Title = "Buckminster raymarch -- drag, wheel, click, Space";
        stage.Settings.Width = 960;
        stage.Settings.Height = 540;
        return new IModule[] { new ModuleRaymarch(stage) };
    }
}

using System.Collections.Generic;
using Buckminster.Stage;

namespace Buckminster.Usergame.Raymarch;

// The raymarch demo's entry, named by its project.xml. It is all drawing, so on a run with no windows its module hooks nothing and the windowless stage idles until killed.
public sealed class UsergameRaymarch : IUsergame
{
    public IEnumerable<IModule> Compose(UsergameContext context)
    {
        ModuleStage stage = ModuleStage.From(context);
        stage.Settings.Title = "Buckminster raymarch -- drag, wheel, click, Space";
        stage.Settings.Width = 960;
        stage.Settings.Height = 540;
        return new IModule[] { new ModuleRaymarch(stage) };
    }
}

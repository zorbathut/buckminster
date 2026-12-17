using System.Collections.Generic;
using Buckminster.Stage;

namespace Buckminster.Usergame.Pong;

// The pong port's entry, named by its project.xml: the stage's window at the canvas's size, and the module that runs the scene.
public sealed class UsergamePong : IUsergame
{
    public IEnumerable<IModule> Modules(UsergameContext context)
    {
        ModuleStage stage = ModuleStage.From(context);
        stage.Settings.Width = (uint)PongScene.FieldSize.X;
        stage.Settings.Height = (uint)PongScene.FieldSize.Y;
        return new IModule[] { new ModulePong(stage) };
    }
}

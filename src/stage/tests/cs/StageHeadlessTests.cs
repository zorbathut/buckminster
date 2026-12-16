using System;
using System.Linq;
using Buckminster.Host;
using Buckminster.Os;
using Buckminster.Stage;
using NUnit.Framework;

namespace Buckminster.Tests.StageT;

// The stage on a run with no windows: it boots, but has no window, render residency or frame.
[TestFixture]
public class StageHeadlessTests
{
    // Records each draw, which a windowless stage never asks for.
    private sealed class LayerFake : IStageLayer
    {
        public int Draws { get; private set; }

        public void Draw(in StageFrame frame)
        {
            Draws += 1;
        }
    }

    [Test]
    public void Headless_TheStageIsWindowless()
    {
        HostHeadlessPlatform platform = new HostHeadlessPlatform();
        ModuleStage stage = new ModuleStage();
        UsergameContext context = new UsergameContext("proj", platform.Modules, new IModule[] { stage });
        Assert.That(ModuleStage.From(context), Is.SameAs(stage));
        LayerFake layer = new LayerFake();
        stage.AddLayer(layer, 0);
        using EngineScope scope = new EngineScope(modules: platform.Modules.Append(stage).ToArray());
        scope.IterateWithElapsed(0);
        scope.IterateWithElapsed(MainLoop.FixedStep);
        Assert.That((stage.Window, stage.Context, layer.Draws), Is.EqualTo(((Window?)null, (Rll.RenderContext?)null, 0)));
        Assert.That(Engine.ExitQueued, Is.False);
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using Buckminster.Host;
using Buckminster.Input;
using Buckminster.Os;
using Buckminster.Scene;
using Buckminster.Stage;
using NUnit.Framework;

namespace Buckminster.Tests.StageT;

// The stage on a run with no windows: still the game shell, with its trees, but no window, render residency or frame.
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

    // Journals its hooks and ticks, and the input each tick read.
    public class Ticker : Node2D
    {
        public List<string> Seen = new List<string>();

        protected override void Ready()
        {
            Seen.Add("ready");
        }

        protected override void Tick(double dt)
        {
            Seen.Add($"tick empty={Input.Equals(InputFrame.Empty)}");
        }
    }

    [Test]
    public void Headless_TheStageIsWindowless_AndTicksItsTrees()
    {
        HostHeadlessPlatform platform = new HostHeadlessPlatform();
        ModuleStage stage = new ModuleStage();
        UsergameContext context = new UsergameContext("proj", platform.Modules, new IModule[] { stage });
        Assert.That(ModuleStage.From(context), Is.SameAs(stage));
        LayerFake layer = new LayerFake();
        stage.AddLayer(layer, 0);
        Ticker ticker = new Ticker();
        stage.Scene.Add(ticker, 0);
        Assert.That(ticker.Seen, Is.Empty);
        using EngineScope scope = new EngineScope(modules: platform.Modules.Append(stage).ToArray());
        scope.IterateWithElapsed(0);
        Assert.That(ticker.Seen, Is.EqualTo(new[] { "ready" }));
        scope.IterateWithElapsed(MainLoop.FixedStep);
        scope.IterateWithElapsed(MainLoop.FixedStep);
        Assert.That(ticker.Seen, Is.EqualTo(new[] { "ready", "tick empty=True", "tick empty=True" }));
        Assert.That((stage.Window, stage.Context, layer.Draws), Is.EqualTo(((Window?)null, (Rll.RenderContext?)null, 0)));
        Assert.That(Engine.ExitQueued, Is.False);
        // A game loads here as anywhere.
        Assert.That(stage.Renderer.CanDraw, Is.False);
        using Rhl.Sampler sampler = stage.Renderer.CreateSampler(Rll.RenderFilterMode.Nearest, Rll.RenderAddressMode.Repeat);
    }
}

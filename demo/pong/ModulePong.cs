using System;
using System.IO;
using Buckminster.Format.Png.Read;
using Buckminster.Rll;
using Buckminster.Scene;
using Buckminster.Stage;

namespace Buckminster.Usergame.Pong;

// Puts the scene on the stage as its one tree, and draws it: the content images and the tree's layer. The stage ticks the tree; this does no sim work.
public sealed class ModulePong : IModule
{
    // project.godot's default_clear_color fills the viewport; outside it the stage's black shows.
    private static readonly Color ViewportColor = Color.FromSrgb(27, 27, 32, 255);

    private readonly ModuleStage stage;
    private SceneImages? images;
    private SceneLayer2D? layer;

    public ModulePong(ModuleStage stage)
    {
        this.stage = stage;
    }

    public Type[] Dependencies
    {
        get { return new[] { typeof(ModuleStage) }; }
    }

    public void Initialize()
    {
        // Godot seeds randf() differently every run. The seed is read here, outside the sim, at the cost of replay (PLAN "Determinism"), and logged so a test can play a run's rally again.
        ulong seed = (ulong)Random.Shared.NextInt64(long.MinValue, long.MaxValue);
        Log.Info($"pong's seed: {seed}");
        // The stage has started its trees, so this one is built at once.
        TreeId tree = stage.Scene.Add(PongScene.Create(), seed);
        images = new SceneImages();
        foreach ((string key, string file) in PongScene.Images)
        {
            images.Add(key, PngRead.Decode(File.ReadAllBytes(Path.Combine(Content.Directory, file))));
        }
        // project.godot's default_texture_filter is nearest, and its snap_2d_transforms_to_pixel is on.
        layer = new SceneLayer2D(stage, tree, images, new SceneLayer2DSettings(ViewportColor, SnapToPixel: true, RenderFilterMode.Nearest));
        stage.AddLayer(layer, 0);
    }

    public void PumpEvents()
    {
    }

    public void Tick(double dt)
    {
    }

    public void Shutdown()
    {
        // Before the stage's renderer goes: the stage shuts down after the modules depending on it.
        layer?.Dispose();
        layer = null;
        images?.Dispose();
        images = null;
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using Buckminster.Format.Png.Read;
using Buckminster.Rll;
using Buckminster.Scene;
using Buckminster.Stage;

namespace Buckminster.Usergame.Pong;

// The pong port's entry, named by its project.xml: the stage's window at the canvas's size, then once the engine is up the scene as the stage's one tree and the layer drawing it. The stage ticks the tree, so the game has no module of its own.
public sealed class UsergamePong : IUsergame
{
    // project.godot's default_clear_color fills the viewport; outside it the stage's black shows.
    private static readonly Color ViewportColor = Color.FromSrgb(27, 27, 32, 255);

    private ModuleStage? stage;
    private SceneImages? images;
    private SceneLayer2D? layer;

    public IEnumerable<IModule> Compose(UsergameContext context)
    {
        ModuleStage found = ModuleStage.From(context);
        found.Settings.Width = (uint)PongScene.FieldSize.X;
        found.Settings.Height = (uint)PongScene.FieldSize.Y;
        stage = found;
        return Array.Empty<IModule>();
    }

    public void Started()
    {
        ModuleStage on = stage!;
        // Decoded first, so a bad file fails before the tree and the layer are added.
        SceneImages decoded = new SceneImages();
        foreach ((string key, string file) in PongScene.Images)
        {
            decoded.Add(key, PngRead.Decode(File.ReadAllBytes(Path.Combine(Content.Directory, file))));
        }
        images = decoded;
        // Godot seeds randf() differently every run. The seed is read here, outside the sim, at the cost of replay (PLAN "Determinism"), and logged so a test can play a run's rally again.
        ulong seed = (ulong)Random.Shared.NextInt64(long.MinValue, long.MaxValue);
        Log.Info($"pong's seed: {seed}");
        // The stage has started its trees, so this one is built at once.
        TreeId tree = on.Scene.Add(PongScene.Build(), seed);
        // project.godot's default_texture_filter is nearest, and its snap_2d_transforms_to_pixel is on.
        layer = new SceneLayer2D(on, tree, decoded, new SceneLayer2DSettings(ViewportColor, SnapToPixel: true, RenderFilterMode.Nearest));
        on.AddLayer(layer, 0);
    }

    public void Stopping()
    {
        // Before the stage's renderer goes, which the stage disposes at its own shutdown, after this.
        layer?.Dispose();
        layer = null;
        images?.Dispose();
        images = null;
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using Buckminster.Input;
using Buckminster.Os;
using Buckminster.Rll;
using Buckminster.Scene;
using Buckminster.Stage;

namespace Buckminster.Usergame.FixtureApp;

// The fixture's entry: a window filled with the color its content says, and a count of its runs, which on Android it keeps. X quits.
public sealed class UsergameFixtureApp : IUsergame
{
    private ModuleStage? stage;
    private SceneImages? images;
    private SceneLayer2D? layer;

    public IEnumerable<IModule> Compose(UsergameContext context)
    {
        stage = ModuleStage.From(context);
        return Array.Empty<IModule>();
    }

    public void Started()
    {
        ModuleStage on = stage!;
        TreeId tree = on.Scene.Add(new Node2D { Name = "Root" }, 1);
        Dec.Parser parser = new Dec.Parser();
        parser.AddDirectory(Path.Combine(Content.Directory, "decs"));
        parser.Finish();
        FillDec fill = Dec.Database<FillDec>.Get("Fill");
        images = new SceneImages();
        layer = new SceneLayer2D(on, tree, images, new SceneLayer2DSettings(Color.FromSrgb(fill.red, fill.green, fill.blue, 255), SnapToPixel: false, RenderFilterMode.Nearest));
        on.AddLayer(layer, 0);
        if (on.Window is Window window)
        {
            window.Key += (_, key) =>
            {
                if (key.Code == KeyCode.KeyX && key.Pressed)
                {
                    Engine.QueueExit();
                }
            };
        }
        CountRun();
    }

    public void Stopping()
    {
        layer?.Dispose();
        layer = null;
        images?.Dispose();
        images = null;
    }

    private static void CountRun()
    {
        // Every other platform's runs would leave a file in the home folder of whoever tests.
        string? save = OperatingSystem.IsAndroid() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "runs.xml") : null;
        string written = save != null && File.Exists(save) ? File.ReadAllText(save) : new SceneTree(new TreeId(1), new RunCounter { Name = "Counter" }, 1).Write();
        SceneTree tree = SceneTree.Read(written);
        RunCounter counter = (RunCounter)tree.Root!;
        using (tree.Activate())
        {
            counter.Begin();
        }
        if (save != null)
        {
            File.WriteAllText(save, tree.Write());
        }
        Log.Info($"UsergameFixtureApp: run {counter.Runs}, steps {counter.Steps}");
    }
}

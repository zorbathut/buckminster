using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Buckminster.Input;
using Buckminster.Os;
using Buckminster.Rll;
using Buckminster.Scene;
using Buckminster.Stage;

namespace Buckminster.Usergame.FixtureApp;

// The fixture's entry: a window filled with the color its content says, and a count of its runs, which it saves. X quits.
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
        Engine.Lifecycle += Lifecycled;
    }

    public void Stopping()
    {
        Engine.Lifecycle -= Lifecycled;
        layer?.Dispose();
        layer = null;
        images?.Dispose();
        images = null;
    }

    private static void CountRun()
    {
        string save = Path.Combine(Storage.SavesDirectory, "runs.xml");
        string written = File.Exists(save) ? File.ReadAllText(save) : new SceneTree(new TreeId(1), new RunCounter { Name = "Counter" }, 1).Write();
        SceneTree tree = SceneTree.Read(written);
        RunCounter counter = (RunCounter)tree.Root!;
        using (tree.Activate())
        {
            counter.Begin();
        }
        Storage.Write(save, Encoding.UTF8.GetBytes(tree.Write()));
        // The folders that never leave the device, counting apart from the saves: after a restore on a new one these start again.
        Log.Info($"UsergameFixtureApp: run {counter.Runs}, steps {counter.Steps}, on this device {Count(Path.Combine(Storage.DeviceDirectory, "runs"))}, cached {Count(Path.Combine(Storage.CacheDirectory, "runs"))}, kept {Storage.AreKept}, suspended {Suspensions()} times");
    }

    private static string SuspensionsFile
    {
        get { return Path.Combine(Storage.SavesDirectory, "suspensions"); }
    }

    private static int Suspensions()
    {
        return File.Exists(SuspensionsFile) ? int.Parse(File.ReadAllText(SuspensionsFile)) : 0;
    }

    // As a game saves when it may not run again.
    private static void Lifecycled(LifecycleEvent change)
    {
        if (change == LifecycleEvent.Suspended)
        {
            Storage.Write(SuspensionsFile, Encoding.UTF8.GetBytes((Suspensions() + 1).ToString()));
        }
    }

    private static int Count(string file)
    {
        int count = File.Exists(file) ? int.Parse(File.ReadAllText(file)) + 1 : 1;
        File.WriteAllText(file, count.ToString());
        return count;
    }
}

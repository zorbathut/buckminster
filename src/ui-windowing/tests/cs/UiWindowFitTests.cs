using Buckminster.Os;
using Buckminster.Ui;
using NUnit.Framework;

namespace Buckminster.Tests;

[TestFixture]
public class UiWindowFitTests
{
    [Test]
    public void TheFit_FollowsTheWindowsScaleAndSize_UntilDisposed()
    {
        WindowingHarness harness = new WindowingHarness();
        harness.Platform.DisplayScale = 2f;
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 300, 200, WindowSizeUnit.Logical);
        UiRoot root = new UiRoot(new Vector2F(1, 1), 1, null, new Theme());
        UiWindowFit fit = new UiWindowFit(root, window);
        Assert.Multiple(() =>
        {
            Assert.That(root.Scale, Is.EqualTo(2f));
            Assert.That(root.SurfaceSize, Is.EqualTo(new Vector2F(300, 200)));
        });

        // A scale-only change, as zooming a full-page canvas makes: the window keeps its pixels, and the UI gets fewer, larger logical units.
        harness.PushScaleChanged(window, 2.5f);
        harness.PumpEvents();
        Assert.Multiple(() =>
        {
            Assert.That(root.Scale, Is.EqualTo(2.5f));
            Assert.That(root.SurfaceSize, Is.EqualTo(new Vector2F(240, 160)));
        });

        harness.PushResized(window, 1000, 500);
        harness.PumpEvents();
        Assert.That(root.SurfaceSize, Is.EqualTo(new Vector2F(400, 200)));

        fit.Dispose();
        harness.PushScaleChanged(window, 1f);
        harness.PushResized(window, 10, 10);
        harness.PumpEvents();
        Assert.Multiple(() =>
        {
            Assert.That(root.Scale, Is.EqualTo(2.5f));
            Assert.That(root.SurfaceSize, Is.EqualTo(new Vector2F(400, 200)));
        });
        window.Destroy();
    }
}

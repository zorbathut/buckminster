using System;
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

    [Test]
    public void TheFit_WritesTheRootsSafeArea_FromWhatReachesIntoIt()
    {
        WindowingHarness harness = new WindowingHarness();
        harness.Platform.DisplayScale = 2f;
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 400, 200, WindowSizeUnit.Physical);
        UiRoot root = new UiRoot(new Vector2F(1, 1), 1, null, new Theme());
        UiWindowFit fit = new UiWindowFit(root, window);
        harness.PushSafeAreaChanged(window, new Insets(120, 10, 40, 0));
        harness.PumpEvents();
        Assert.That(root.SafeArea, Is.EqualTo(new Thickness(60, 5, 20, 0)));

        // A square design centred in the wide window: its bars, 100 pixels a side, keep all of the right inset clear and most of the left.
        fit.Policy = new FitPolicy(new Vector2F(100, 100), FitAspect.Keep, FitScale.Fractional);
        Assert.That((root.Scale, root.Origin), Is.EqualTo((2f, new Vector2I(100, 0))));
        Assert.That(root.SafeArea, Is.EqualTo(new Thickness(10, 5, 0, 0)));

        fit.Dispose();
        harness.PushSafeAreaChanged(window, new Insets(0, 0, 0, 0));
        harness.PumpEvents();
        Assert.That(root.SafeArea, Is.EqualTo(new Thickness(10, 5, 0, 0)));
        window.Destroy();
    }

    [Test]
    public void UserScale_WithoutAPolicy_MultipliesTheDisplayScale()
    {
        WindowingHarness harness = new WindowingHarness();
        harness.Platform.DisplayScale = 2f;
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 300, 200, WindowSizeUnit.Logical);
        UiRoot root = new UiRoot(new Vector2F(1, 1), 1, null, new Theme());
        using UiWindowFit fit = new UiWindowFit(root, window);
        fit.UserScale = 1.5f;
        Assert.Multiple(() =>
        {
            Assert.That(root.Scale, Is.EqualTo(3f));
            Assert.That(root.SurfaceSize, Is.EqualTo(new Vector2F(200, 400f / 3f)));
            Assert.That(root.Origin, Is.EqualTo(new Vector2I(0, 0)));
        });
        Assert.Throws<ArgumentOutOfRangeException>(() => fit.UserScale = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => fit.UserScale = float.NaN);
        window.Destroy();
    }

    [Test]
    public void Policy_FitsTheDesign_TheUserScaleShrinkingIt_AndClearingItRestoresTheDisplayFit()
    {
        WindowingHarness harness = new WindowingHarness();
        harness.Platform.DisplayScale = 2f;
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 300, 200, WindowSizeUnit.Logical);
        UiRoot root = new UiRoot(new Vector2F(1, 1), 1, null, new Theme());
        using UiWindowFit fit = new UiWindowFit(root, window);
        // 600x400 pixels: 400x300 fits at 1.33, whole steps make it 1, centred.
        fit.Policy = new FitPolicy(new Vector2F(400, 300), FitAspect.Keep, FitScale.WholeOrShrink);
        Assert.Multiple(() =>
        {
            Assert.That(root.Scale, Is.EqualTo(1f));
            Assert.That(root.SurfaceSize, Is.EqualTo(new Vector2F(400, 300)));
            Assert.That(root.Origin, Is.EqualTo(new Vector2I(100, 50)));
        });
        // Half the UI size fits an 800x600 design, below 1, so fractionally: 533x400 pixels, 34 in.
        fit.UserScale = 0.5f;
        Assert.Multiple(() =>
        {
            Assert.That(root.Scale, Is.EqualTo(400f / 600f));
            Assert.That(root.SurfaceSize, Is.EqualTo(new Vector2F(800, 600)));
            Assert.That(root.Origin, Is.EqualTo(new Vector2I(34, 0)));
        });
        fit.Policy = null;
        Assert.Multiple(() =>
        {
            Assert.That(root.Scale, Is.EqualTo(1f));
            Assert.That(root.SurfaceSize, Is.EqualTo(new Vector2F(600, 400)));
            Assert.That(root.Origin, Is.EqualTo(new Vector2I(0, 0)));
        });
        window.Destroy();
    }

    [Test]
    public void Policy_FollowsTheWindowsResizes_AndALargerUserScaleKeepsWholeSteps()
    {
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 300, 200, WindowSizeUnit.Physical);
        UiRoot root = new UiRoot(new Vector2F(1, 1), 1, null, new Theme());
        using UiWindowFit fit = new UiWindowFit(root, window);
        fit.Policy = new FitPolicy(new Vector2F(100, 50), FitAspect.Keep, FitScale.WholeOrShrink);
        Assert.That((root.Scale, root.Origin), Is.EqualTo((3f, new Vector2I(0, 25))));
        harness.PushResized(window, 450, 200);
        harness.PumpEvents();
        Assert.That((root.Scale, root.Origin), Is.EqualTo((4f, new Vector2I(25, 0))));
        // Twice the UI size fits a 50x25 design: 8, a whole step still.
        fit.UserScale = 2;
        Assert.Multiple(() =>
        {
            Assert.That(root.Scale, Is.EqualTo(8f));
            Assert.That(root.SurfaceSize, Is.EqualTo(new Vector2F(50, 25)));
            Assert.That(root.Origin, Is.EqualTo(new Vector2I(25, 0)));
        });
        window.Destroy();
    }

    [Test]
    public void APolicyOrUserScaleTheFitRefuses_LeavesTheFitAsItWas_AndADisposedFitTakesNeither()
    {
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 300, 200, WindowSizeUnit.Physical);
        UiRoot root = new UiRoot(new Vector2F(1, 1), 1, null, new Theme());
        UiWindowFit fit = new UiWindowFit(root, window);
        Assert.Throws<ArgumentOutOfRangeException>(() => fit.Policy = new FitPolicy(new Vector2F(0, 50), FitAspect.Keep, FitScale.Fractional));
        Assert.That(fit.Policy, Is.Null);
        harness.PushResized(window, 400, 200);
        harness.PumpEvents();
        Assert.That(root.SurfaceSize, Is.EqualTo(new Vector2F(400, 200)), "resizes still fit");
        fit.Dispose();
        Assert.Throws<ObjectDisposedException>(() => fit.UserScale = 2);
        Assert.Throws<ObjectDisposedException>(() => fit.Policy = null);
        window.Destroy();
    }

    [Test]
    public void Policy_ThatWouldHangOffTheWindow_IsRefused()
    {
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 300, 200, WindowSizeUnit.Logical);
        UiRoot root = new UiRoot(new Vector2F(1, 1), 1, null, new Theme());
        using UiWindowFit fit = new UiWindowFit(root, window);
        Assert.Throws<ArgumentException>(() => fit.Policy = new FitPolicy(new Vector2F(400, 300), FitAspect.Keep, FitScale.Whole));
        window.Destroy();
    }

    [Test]
    public void AWindowWithNoArea_FitsToNothing_WithOrWithoutAPolicy()
    {
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 300, 200, WindowSizeUnit.Logical);
        UiRoot root = new UiRoot(new Vector2F(1, 1), 1, null, new Theme());
        using UiWindowFit fit = new UiWindowFit(root, window);
        harness.PushResized(window, 0, 0);
        harness.PumpEvents();
        Assert.That(root.SurfaceSize, Is.EqualTo(Vector2F.Zero));
        fit.Policy = new FitPolicy(new Vector2F(400, 300), FitAspect.Expand, FitScale.Fractional);
        Assert.Multiple(() =>
        {
            Assert.That(root.SurfaceSize, Is.EqualTo(Vector2F.Zero));
            Assert.That(root.Origin, Is.EqualTo(new Vector2I(0, 0)));
        });
        window.Destroy();
    }
}

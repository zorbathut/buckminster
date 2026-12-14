using System;
using NUnit.Framework;

namespace Buckminster.Tests;

// FitResult.FromSurface. The Expand + Whole cases are demo Pong's, worked by hand from Godot's Window::_update_viewport_size (canvas_items, expand, integer) and Camera2D's centring; the rest follow the same rules for the other aspects and scale modes.
[TestFixture]
public class FitTests
{
    private static readonly Vector2F Design = new Vector2F(640, 400);

    private static FitResult Fit(int width, int height, FitAspect aspect, FitScale scale)
    {
        return FitResult.FromSurface(new FitPolicy(Design, aspect, scale), new Vector2I(width, height));
    }

    private static void AssertFit(FitResult fit, float scale, Vector2F viewport, Rect2I pixels, Vector2I designOrigin)
    {
        Assert.That(fit.Scale, Is.EqualTo(scale), "scale");
        Assert.That(fit.Viewport, Is.EqualTo(viewport), "viewport");
        Assert.That(fit.Pixels, Is.EqualTo(pixels), "pixels");
        Assert.That(fit.DesignOrigin, Is.EqualTo(designOrigin), "design origin");
    }

    private static Rect2I Pixels(int x, int y, int width, int height)
    {
        return Rect2I.FromMinSize(new Vector2I(x, y), new Vector2I(width, height));
    }

    [Test]
    public void FromSurface_TheDesignsOwnShape_FillsTheSurface()
    {
        AssertFit(Fit(640, 400, FitAspect.Expand, FitScale.Whole), 1, Design, Pixels(0, 0, 640, 400), new Vector2I(0, 0));
        AssertFit(Fit(1280, 800, FitAspect.Expand, FitScale.Whole), 2, Design, Pixels(0, 0, 1280, 800), new Vector2I(0, 0));
    }

    [Test]
    public void FromSurface_Expand_AWiderSurface_GrowsTheViewportBothWays()
    {
        // 700 design units across: 30 either side of the design, at 2x.
        AssertFit(Fit(1400, 800, FitAspect.Expand, FitScale.Whole), 2, new Vector2F(700, 400), Pixels(0, 0, 1400, 800), new Vector2I(60, 0));
    }

    [Test]
    public void FromSurface_Expand_ATallerSurface_GrowsTheViewport_AndWholeStepsLeaveMargins()
    {
        // 640x512 at 1x (1000/640 and 800/512 both floor to 1), centred: 180 and 144 device pixels of margin, then 56 design units above the design and 56 below.
        AssertFit(Fit(1000, 800, FitAspect.Expand, FitScale.Whole), 1, new Vector2F(640, 512), Pixels(180, 144, 640, 512), new Vector2I(180, 200));
    }

    [Test]
    public void FromSurface_AnOddExpansion_RoundsTheHalfPixelUp()
    {
        AssertFit(Fit(641, 400, FitAspect.Expand, FitScale.Whole), 1, new Vector2F(641, 400), Pixels(0, 0, 641, 400), new Vector2I(1, 0));
        AssertFit(Fit(1923, 1200, FitAspect.Expand, FitScale.Whole), 3, new Vector2F(641, 400), Pixels(0, 0, 1923, 1200), new Vector2I(2, 0));
    }

    [Test]
    public void FromSurface_Whole_ASurfaceSmallerThanTheDesign_StaysAtOne_HangingOffTheFarEdges()
    {
        // 500/300 expands the viewport to 666 across; bigger than the surface, so no margin, and the design sits 13 pixels in.
        AssertFit(Fit(500, 300, FitAspect.Expand, FitScale.Whole), 1, new Vector2F(666, 400), Pixels(0, 0, 666, 400), new Vector2I(13, 0));
    }

    [Test]
    public void FromSurface_Keep_LetterboxesEitherWay()
    {
        AssertFit(Fit(1400, 800, FitAspect.Keep, FitScale.Whole), 2, Design, Pixels(60, 0, 1280, 800), new Vector2I(60, 0));
        // 1000/640 = 1.5625 fits the width; 625 tall leaves 175, 88 above after rounding half up.
        AssertFit(Fit(1000, 800, FitAspect.Keep, FitScale.Fractional), 1.5625f, Design, Pixels(0, 88, 1000, 625), new Vector2I(0, 88));
    }

    [Test]
    public void FromSurface_KeepWidth_GrowsOnlyDownward_AndPillarboxesAWiderSurface()
    {
        AssertFit(Fit(640, 800, FitAspect.KeepWidth, FitScale.Fractional), 1, new Vector2F(640, 800), Pixels(0, 0, 640, 800), new Vector2I(0, 200));
        AssertFit(Fit(1400, 800, FitAspect.KeepWidth, FitScale.Fractional), 2, Design, Pixels(60, 0, 1280, 800), new Vector2I(60, 0));
    }

    [Test]
    public void FromSurface_KeepHeight_GrowsOnlyAcross_AndLetterboxesATallerSurface()
    {
        AssertFit(Fit(1400, 800, FitAspect.KeepHeight, FitScale.Fractional), 2, new Vector2F(700, 400), Pixels(0, 0, 1400, 800), new Vector2I(60, 0));
        AssertFit(Fit(640, 800, FitAspect.KeepHeight, FitScale.Fractional), 1, Design, Pixels(0, 200, 640, 400), new Vector2I(0, 200));
    }

    [Test]
    public void FromSurface_Fractional_FloorsTheShownSize_AndAGrownAxisFillsTheSurface()
    {
        // 1001/640 fits the width; 625.6 tall floors to 625, as Godot's does.
        AssertFit(Fit(1001, 800, FitAspect.Keep, FitScale.Fractional), 1001f / 640f, Design, Pixels(0, 88, 1001, 625), new Vector2I(0, 88));
        FitResult expanded = Fit(1001, 800, FitAspect.Expand, FitScale.Fractional);
        Assert.That(expanded.Pixels, Is.EqualTo(Pixels(0, 0, 1001, 800)), "no sliver of bar on the grown axis");
        Assert.That(expanded.Viewport.Y, Is.EqualTo(640f * 800f / 1001f).Within(1e-3f), "a fractional viewport isn't floored");
    }

    [Test]
    public void FromSurface_AFractionalDesignSize_UnderWholeSteps_KeepsTheViewportAtLeastTheDesign()
    {
        FitResult fit = FitResult.FromSurface(new FitPolicy(new Vector2F(800f / 3f, 200), FitAspect.Keep, FitScale.WholeOrShrink), new Vector2I(600, 400));
        Assert.That(fit.Viewport, Is.EqualTo(new Vector2F(800f / 3f, 200)));
        Assert.That(fit.Scale, Is.EqualTo(2f));
        Assert.That(fit.Pixels, Is.EqualTo(Pixels(34, 0, 533, 400)));
    }

    [Test]
    public void FromSurface_WholeOrShrink_IsWholeFromOneUp_AndFractionalBelow_SoItNeverOverhangs()
    {
        AssertFit(Fit(1000, 800, FitAspect.Keep, FitScale.WholeOrShrink), 1, Design, Pixels(180, 200, 640, 400), new Vector2I(180, 200));
        AssertFit(Fit(320, 200, FitAspect.Keep, FitScale.WholeOrShrink), 0.5f, Design, Pixels(0, 0, 320, 200), new Vector2I(0, 0));
        AssertFit(Fit(320, 200, FitAspect.Keep, FitScale.Whole), 1, Design, Pixels(0, 0, 640, 400), new Vector2I(0, 0));
    }

    [Test]
    public void FromSurface_AnEmptySurface_IsScaleOne_WithNothingShown()
    {
        foreach (FitAspect aspect in Enum.GetValues<FitAspect>())
        {
            foreach (FitScale scale in Enum.GetValues<FitScale>())
            {
                foreach (Vector2I surface in new[] { new Vector2I(0, 0), new Vector2I(0, 400), new Vector2I(640, 0) })
                {
                    FitResult fit = FitResult.FromSurface(new FitPolicy(Design, aspect, scale), surface);
                    AssertFit(fit, 1, Design, default, default);
                }
            }
        }
    }

    [Test]
    public void FromSurface_AOnePixelSurface_GivesAFinitePositiveScale_InsideTheSurfaceUnlessWhole()
    {
        foreach (FitAspect aspect in Enum.GetValues<FitAspect>())
        {
            foreach (FitScale scale in Enum.GetValues<FitScale>())
            {
                FitResult fit = FitResult.FromSurface(new FitPolicy(Design, aspect, scale), new Vector2I(1, 1));
                Assert.That(float.IsFinite(fit.Scale) && fit.Scale > 0, Is.True, $"{aspect} {scale}: scale {fit.Scale}");
                Assert.That(float.IsFinite(fit.Viewport.X) && float.IsFinite(fit.Viewport.Y) && fit.Viewport.X >= 1 && fit.Viewport.Y >= 1, Is.True, $"{aspect} {scale}: viewport {fit.Viewport}");
                if (scale != FitScale.Whole)
                {
                    Assert.That(fit.Pixels.Min.X >= 0 && fit.Pixels.Min.Y >= 0 && fit.Pixels.Max.X <= 1 && fit.Pixels.Max.Y <= 1, Is.True, $"{aspect} {scale}: pixels {fit.Pixels}");
                }
            }
        }
    }

    [Test]
    public void FromSurface_RefusesADesignSizeThatIsntFinitePositive_AndANegativeSurface()
    {
        foreach (Vector2F design in new[] { new Vector2F(0, 400), new Vector2F(640, -1), new Vector2F(float.NaN, 400), new Vector2F(640, float.PositiveInfinity) })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => FitResult.FromSurface(new FitPolicy(design, FitAspect.Keep, FitScale.Fractional), new Vector2I(640, 400)));
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => FitResult.FromSurface(new FitPolicy(Design, FitAspect.Keep, FitScale.Fractional), new Vector2I(-1, 400)));
    }
}

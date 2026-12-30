using System;
using System.Collections.Generic;
using System.Linq;
using Buckminster.Text;
using Buckminster.Ui;
using NUnit.Framework;

namespace Buckminster.Tests;

// LayoutText headless: how text measures, wraps, invalidates and paints, and how its glyphs reach the vertices. Device-free, so it runs on every host.
[TestFixture]
public class TextLayoutTests
{
    private const string Paragraph = "The quick brown fox jumps over the lazy dog, and then it naps in the warm afternoon sun while the dog watches.";

    private static (UiNode Node, LayoutText Text) Text(UiRoot root, FontLibrary fonts, string text)
    {
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        LayoutText layout = new LayoutText(text) { Families = [fonts.Default] };
        UiNode node = UiTest.Add(column, layout);
        return (node, layout);
    }

    [Test]
    public void Measure_MinimumIsTheWidestWord_AndNaturalIsCappedAtTheWrapWidth()
    {
        using EngineScope scope = new EngineScope();
        using FontLibrary fonts = new FontLibrary();
        UiRoot root = UiTest.Root(2000, 400);
        (UiNode node, LayoutText text) = Text(root, fonts, Paragraph);
        (float min, float max) = fonts.Measure(Paragraph, [fonts.Default], new TextStyle(16, 400));
        root.UpdateLayout();
        Assert.That(node.MeasureWidthOuter(), Is.EqualTo(new Extent(min, 35 * 16)), "a paragraph longer than 35 ems asks for 35");
        text.WrapWidth = null;
        root.UpdateLayout();
        Assert.That(node.MeasureWidthOuter().Natural, Is.EqualTo(max));
        text.WrapWidth = 1;
        root.UpdateLayout();
        Assert.That(node.MeasureWidthOuter().Natural, Is.EqualTo(min), "the cap never goes below the widest word");
    }

    [Test]
    public void Measure_HeightGrowsAsWidthShrinks_AndTheBaselineIsTheFirstLines()
    {
        using EngineScope scope = new EngineScope();
        using FontLibrary fonts = new FontLibrary();
        UiRoot root = UiTest.Root(2000, 400);
        (UiNode node, _) = Text(root, fonts, Paragraph);
        root.UpdateLayout();
        ExtentHeight wide = node.MeasureHeightOuter(2000);
        ExtentHeight narrow = node.MeasureHeightOuter(200);
        Assert.That(narrow.Min, Is.GreaterThan(wide.Min));
        Assert.That(wide.Baseline, Is.GreaterThan(0).And.LessThan(wide.Min));
        Assert.That(narrow.Baseline, Is.EqualTo(wide.Baseline));
    }

    // Layout is in logical units and never depends on the scale text is drawn at (UiRoot.Scale): only the drawn glyphs change.
    [Test]
    public void Measure_IsTheSameAtEveryScale()
    {
        using EngineScope scope = new EngineScope();
        using FontLibrary fonts = new FontLibrary();
        UiRoot root = UiTest.Root(300, 400);
        (UiNode node, _) = Text(root, fonts, Paragraph);
        root.UpdateLayout();
        Rect2F atOne = node.Bounds;
        root.Scale = 1.25f;
        root.UpdateLayout();
        Assert.That(node.Bounds, Is.EqualTo(atOne));
    }

    [Test]
    public void Invalidation_TextAndShapingMeasure_ColourAndAlignmentOnlyRepaint()
    {
        using EngineScope scope = new EngineScope();
        using FontLibrary fonts = new FontLibrary();
        FontFamily hebrew = fonts.Register(TestFonts.Hebrew);
        UiRoot root = UiTest.Root(300, 400);
        (UiNode node, LayoutText text) = Text(root, fonts, Paragraph);
        root.Paint();
        text.Color = Color.White;
        text.Align = TextAlign.Center;
        Assert.That(node.IsWidthMeasured, "colour and alignment only repaint");
        Action[] measureChanges = [() => text.Text = "short", () => text.Size = 24, () => text.Weight = 700, () => text.WrapWidth = 10, () => text.Families = [hebrew]];
        foreach (Action change in measureChanges)
        {
            root.Paint();
            change();
            Assert.That(node.IsWidthMeasured, Is.False, "text and shaping style remeasure");
        }
    }

    // A width that comes back from measuring a hair short still holds its line: padding added to the natural width and taken off again at arrange can lose the last float bit.
    [Test]
    public void Measure_TheNaturalWidthKeepsTextOnOneLine()
    {
        using EngineScope scope = new EngineScope();
        using FontLibrary fonts = new FontLibrary();
        int wrapped = 0;
        foreach (string words in new[] { "one line of text", "Wrap me not", "a b", "Settings", "Quit game" })
        {
            float oneLine = fonts.Break(words, [fonts.Default], new TextStyle(16, 400), 10000).Height;
            for (int step = 1; step <= 40; step++)
            {
                float padding = step * 0.37f;
                UiRoot root = UiTest.Root(2000, 400);
                (UiNode node, LayoutText text) = Text(root, fonts, words);
                text.WrapWidth = null;
                node.Padding = new Thickness(padding, 0, padding, 0);
                root.UpdateLayout();
                if (node.Bounds.Size.Y != oneLine)
                {
                    wrapped++;
                    TestContext.Out.WriteLine($"'{words}' wrapped at padding {padding}");
                }
            }
        }
        Assert.That(wrapped, Is.Zero);
    }

    [Test]
    public void Paint_GlyphsSitInsideThePaddingAndRightToLeftTextHugsTheRight()
    {
        using EngineScope scope = new EngineScope();
        using FontLibrary fonts = new FontLibrary();
        FontFamily hebrew = fonts.Register(TestFonts.Hebrew);
        UiRoot root = UiTest.Root(300, 100);
        (UiNode node, LayoutText text) = Text(root, fonts, "שלום");
        text.Families = [hebrew];
        node.Width = SizeSpec.Fixed(200);
        node.Padding = new Thickness(10, 5, 10, 5);
        node.Direction = Direction.Rtl;
        root.Paint();
        List<VertexUi> vertices = Quads(root);
        Assert.That(vertices, Has.Count.EqualTo(16), "four glyphs, four vertices each");
        Assert.That(vertices.Min(vertex => vertex.Position.X), Is.GreaterThan(100), "right-to-left text starts at the right");
        Assert.That(vertices.Max(vertex => vertex.Position.X), Is.LessThanOrEqualTo(191));
        Assert.That(vertices, Has.All.Matches<VertexUi>(vertex => vertex.Shape.Z == 1), "glyphs draw in coverage mode");
    }

    // Glyph origins map through the node's logical-to-physical mapping like any paint, but masks draw 1:1 at the size times the scale, and each line's glyphs share one baseline row.
    [Test]
    public void Paint_GlyphsDrawAtTheScaledSizeOnAPixelBaseline()
    {
        using EngineScope scope = new EngineScope();
        using FontLibrary fonts = new FontLibrary();
        UiRoot root = UiTest.Root(300, 100);
        root.Scale = 1.25f;
        (UiNode node, _) = Text(root, fonts, "HHH");
        node.Padding = new Thickness(0.3f, 0.3f, 0, 0);
        root.Paint();
        List<VertexUi> vertices = Quads(root);
        float[] tops = vertices.Where((_, index) => index % 4 == 0).Select(vertex => vertex.Position.Y).ToArray();
        Assert.That(tops.Distinct().Count(), Is.EqualTo(1), "same glyphs on one line share their top row");
        Assert.That(tops[0], Is.EqualTo(MathF.Floor(tops[0])), "on a whole pixel");
        _ = fonts.Rasterize(fonts.Glyphs("H", [fonts.Default], new TextStyle(16, 400), 100, TextAlign.Start, false)[0], 16 * 1.25f, 0, out TextRaster raster);
        Assert.That(vertices[2].Position.Y - vertices[0].Position.Y, Is.EqualTo(raster.Height), "an H mask is rasterized at 20 pixels per em");
    }

    [Test]
    public void Atlas_PagesFillThenResetBetweenFramesNeverWithinOne()
    {
        using EngineScope scope = new EngineScope();
        using FontLibrary fonts = new FontLibrary();
        GlyphAtlas atlas = new GlyphAtlas();
        TextGlyph h = fonts.Glyphs("H", [fonts.Default], new TextStyle(16, 400), 100, TextAlign.Start, false)[0];
        atlas.BeginFrame();
        GlyphSlot first = atlas.Find(fonts, h, 20, 0)!.Value;
        Assert.That(atlas.Find(fonts, h, 20, 0), Is.EqualTo(first), "a glyph is placed once");
        Assert.That(atlas.Find(fonts, h, 20, 1)!.Value.Texels, Is.Not.EqualTo(first.Texels), "each subpixel offset is its own mask");
        // Big masks fill pages quickly: keep placing until the atlas is past its page limit, all within one frame.
        float pixelsPerEm = 800;
        while (atlas.Pages.Count <= 4)
        {
            atlas.Find(fonts, h, pixelsPerEm, 0);
            pixelsPerEm += 1;
        }
        int pages = atlas.Pages.Count;
        Assert.That(atlas.TakeRetired(), Is.Empty, "nothing is dropped mid-frame");
        Assert.That(first.Page!.Pending, Is.Not.Empty, "placed texels wait for the renderer to upload them");
        scope.Expect(LogLevel.Warn, record => record.Category == "ui" && record.Message.Contains("one frame's glyphs filled"));
        atlas.BeginFrame();
        Assert.That(atlas.Pages, Is.Empty);
        Assert.That(atlas.TakeRetired(), Has.Count.EqualTo(pages), "a reset hands every old page back for release");
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("isn't drawn"));
        Assert.That(atlas.Find(fonts, h, FontLibrary.MaxPixelsPerEm * 2, 0), Is.Null, "text past the rasterizing limit is skipped, and reported once");
        Assert.That(atlas.Find(fonts, h, FontLibrary.MaxPixelsPerEm * 3, 0), Is.Null);
    }

    // A glyph origin at a fraction of a pixel draws a mask rasterized at that quarter-pixel offset, rounded to the nearest.
    [Test]
    public void Paint_AFractionalOriginPicksItsSubpixelMask()
    {
        using EngineScope scope = new EngineScope();
        using FontLibrary fonts = new FontLibrary();
        UiRoot root = UiTest.Root(300, 100);
        (UiNode node, _) = Text(root, fonts, "H");
        node.Padding = new Thickness(10.5f, 0, 0, 0);
        root.Paint();
        TextGlyph h = fonts.Glyphs("H", [fonts.Default], new TextStyle(16, 400), 100, TextAlign.Start, false)[0];
        fonts.Rasterize(h, 16, 2, out TextRaster half);
        VertexUi topLeft = Quads(root)[0];
        Assert.That(topLeft.Position.X, Is.EqualTo(MathF.Floor(10.5f + h.X) + half.Left), "a half-pixel origin draws the half-pixel mask from the pixel below it");
    }

    private static List<VertexUi> Quads(UiRoot root)
    {
        List<VertexUi> vertices = new List<VertexUi>();
        foreach (UiBatch batch in UiGeometry.Build(root, root.SurfaceSize * root.Scale, new GlyphAtlas()))
        {
            vertices.AddRange(batch.Vertices);
        }
        return vertices;
    }
}

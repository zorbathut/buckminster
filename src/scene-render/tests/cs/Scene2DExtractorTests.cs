using System;
using System.Collections.Generic;
using System.Linq;
using Buckminster.Scene;
using NUnit.Framework;

namespace Buckminster.Tests.SceneRenderT;

// What a 2D tree draws, worked out without a GPU: visibility, tint, order, placement, the camera and its fit, and Godot's pixel snap.
[TestFixture]
public class Scene2DExtractorTests
{
    private static uint nextTree = 5000;

    private static readonly Dictionary<string, Vector2I> Sizes = new Dictionary<string, Vector2I>
    {
        ["a"] = new Vector2I(4, 2),
        ["b"] = new Vector2I(1, 1),
        ["c"] = new Vector2I(2, 2),
    };

    private static SceneTree Tree(Node2D root)
    {
        return new SceneTree(new TreeId(System.Threading.Interlocked.Increment(ref nextTree)), root, 0);
    }

    private static Sprite2D Sprite(string image, float x, float y, bool centered = false)
    {
        return new Sprite2D { Image = image, Position = new Vector2F(x, y), Centered = centered };
    }

    private static Node2D With(Node2D parent, params Node2D[] children)
    {
        foreach (Node2D child in children)
        {
            parent.Add(Slot.Children, child);
        }
        return parent;
    }

    // Where the unit square's corners (0, 0) and (1, 1) land.
    private static (Vector2F Min, Vector2F Max) Corners(Draw2D draw)
    {
        return (draw.Device.Apply(Vector2F.Zero), draw.Device.Apply(new Vector2F(1, 1)));
    }

    private static Scene2DFrame Extract(Node2D root, int width = 100, int height = 100, bool snap = false)
    {
        return new Scene2DExtractor().Extract(Tree(root), new Vector2I(width, height), Sizes, snap);
    }

    private static void AssertNear(Vector2F actual, Vector2F expected)
    {
        Assert.That(actual.X, Is.EqualTo(expected.X).Within(1e-4), $"x of {actual}");
        Assert.That(actual.Y, Is.EqualTo(expected.Y).Within(1e-4), $"y of {actual}");
    }

    [Test]
    public void AHiddenNode_HidesItsSubtree()
    {
        Node2D hidden = With(new Node2D { Visible = false }, Sprite("a", 0, 0));
        Scene2DFrame frame = Extract(With(new Node2D(), hidden, Sprite("b", 0, 0)));
        Assert.That(frame.Draws.Select(draw => draw.Image), Is.EqualTo(new[] { "b" }));
    }

    [Test]
    public void Modulates_MultiplyDown_AndTheTintIsPremultiplied()
    {
        Sprite2D sprite = Sprite("a", 0, 0);
        sprite.Modulate = Color.Linear(0.5f, 1f, 1f, 1f);
        Node2D root = With(new Node2D { Modulate = Color.Linear(1f, 0.5f, 1f, 0.5f) }, sprite);
        Color tint = Extract(root).Draws.Single().Tint;
        Assert.That((tint.R, tint.G, tint.B, tint.A), Is.EqualTo((0.25f, 0.25f, 0.5f, 0.5f)));
    }

    [Test]
    public void Draws_GoInTreeOrder()
    {
        Node2D root = With(new Node2D(), With(Sprite("c", 0, 0), Sprite("a", 0, 0)), Sprite("b", 0, 0));
        Assert.That(Extract(root).Draws.Select(draw => draw.Image), Is.EqualTo(new[] { "c", "a", "b" }));
    }

    [Test]
    public void ASprite_IsItsImagesSize_CentredOrCornered_AndOffset()
    {
        Sprite2D centred = Sprite("a", 10, 10, centered: true);
        Sprite2D cornered = Sprite("a", 10, 10);
        cornered.Offset = new Vector2F(1, 1);
        IReadOnlyList<Draw2D> draws = Extract(With(new Node2D(), centred, cornered)).Draws;
        Assert.That(Corners(draws[0]), Is.EqualTo((new Vector2F(8, 9), new Vector2F(12, 11))));
        Assert.That(Corners(draws[1]), Is.EqualTo((new Vector2F(11, 11), new Vector2F(15, 13))));
    }

    // 2D space is y-down, so a quarter turn takes +x to +y: the image's right edge points down the screen.
    [Test]
    public void ARotatedSprite_TurnsClockwiseOnScreen()
    {
        Sprite2D sprite = Sprite("a", 10, 10);
        sprite.Rotation = MathF.PI / 2;
        Draw2D draw = Extract(With(new Node2D(), sprite)).Draws.Single();
        AssertNear(draw.Device.Apply(new Vector2F(1, 0)), new Vector2F(10, 14));
        AssertNear(draw.Device.Apply(new Vector2F(0, 1)), new Vector2F(8, 10));
    }

    [Test]
    public void ANegativelyScaledSprite_IsFlipped()
    {
        Sprite2D sprite = Sprite("a", 10, 10);
        sprite.Scale = new Vector2F(-1, 1);
        Draw2D draw = Extract(With(new Node2D(), sprite)).Draws.Single();
        Assert.That(draw.Device.Apply(new Vector2F(1, 0)), Is.EqualTo(new Vector2F(6, 10)));
    }

    [Test]
    public void AColorRect_CoversItsSize_InItsColour()
    {
        ColorRect rect = new ColorRect { Position = new Vector2F(2, 3), Size = new Vector2F(5, 6), Color = Color.Linear(1f, 0f, 0f, 0.5f) };
        Draw2D draw = Extract(With(new Node2D(), rect)).Draws.Single();
        Assert.That(draw.Image, Is.Null);
        Assert.That(Corners(draw), Is.EqualTo((new Vector2F(2, 3), new Vector2F(7, 9))));
        Assert.That((draw.Tint.R, draw.Tint.A), Is.EqualTo((0.5f, 0.5f)));
    }

    // Pong's fit: a 640x400 design, expanded, in whole steps, its camera at the field's centre.
    private static Camera2D PongCamera()
    {
        return new Camera2D { Position = new Vector2F(320, 200), Fit = new FitPolicy(new Vector2F(640, 400), FitAspect.Expand, FitScale.Whole) };
    }

    // Worked as Godot lays it out: at 1000x700 the viewport expands to 640x448 at scale 1, margins (180, 126), and the camera centres the field in it, putting (0, 0) at (180, 150).
    [TestCase(1280, 800, 0f, 0f, 2f)]
    [TestCase(1000, 700, 180f, 150f, 1f)]
    public void TheCamera_CentresItsFitsViewportOnItsPosition(int width, int height, float originX, float originY, float scale)
    {
        Node2D root = With(new Node2D(), PongCamera(), Sprite("b", 0, 0), Sprite("b", 10, 0));
        IReadOnlyList<Draw2D> draws = Extract(root, width, height).Draws;
        Assert.That(draws[0].Device.Origin, Is.EqualTo(new Vector2F(originX, originY)));
        Assert.That(draws[1].Device.Origin, Is.EqualTo(new Vector2F(originX + 10 * scale, originY)));
    }

    [Test]
    public void Zoom_MagnifiesAboutTheViewsCentre()
    {
        Camera2D camera = PongCamera();
        camera.Zoom = 2;
        Draw2D draw = Extract(With(new Node2D(), camera, Sprite("b", 330, 200)), 1280, 800).Draws.Single();
        // Scale 2, zoom 2: 10 units right of the centre is 40 pixels right of the surface's centre.
        Assert.That(draw.Device.Origin, Is.EqualTo(new Vector2F(680, 400)));
    }

    [Test]
    public void AWholeStepFitOnASmallerSurface_HangsOffItsFarEdges()
    {
        Camera2D camera = new Camera2D { Position = new Vector2F(320, 200), Fit = new FitPolicy(new Vector2F(640, 400), FitAspect.Keep, FitScale.Whole) };
        Scene2DFrame frame = Extract(With(new Node2D(), camera, Sprite("b", 0, 0)), 320, 200);
        Assert.That(frame.Fit.Pixels, Is.EqualTo(new Rect2I(new Vector2I(0, 0), new Vector2I(640, 400))));
        Assert.That(frame.Draws.Single().Device.Origin, Is.EqualTo(Vector2F.Zero));
    }

    [Test]
    public void NoCamera_DrawsUnscaled_FromTheTopLeft()
    {
        Scene2DFrame frame = Extract(With(new Node2D(), Sprite("b", 5, 7)), 50, 40);
        Assert.That(frame.Fit, Is.EqualTo(FitResult.Unscaled(new Vector2I(50, 40))));
        Assert.That(frame.Draws.Single().Device.Origin, Is.EqualTo(new Vector2F(5, 7)));
    }

    [Test]
    public void ADisabledCamera_IsSkipped_AndTheFitIsTheCamerasOwn()
    {
        Camera2D off = new Camera2D { Enabled = false, Position = new Vector2F(1000, 1000) };
        Camera2D on = PongCamera();
        Scene2DFrame frame = Extract(With(new Node2D(), off, on), 1000, 700);
        Assert.That(frame.Fit, Is.EqualTo(on.FitFor(new Vector2I(1000, 700))));
    }

    // One warning per extractor: the scope's two expectations each absorb one, and a third would fail it.
    [Test]
    public void TwoEnabledCameras_WarnOncePerExtractor()
    {
        Scene2DExtractor first = new Scene2DExtractor();
        Scene2DExtractor second = new Scene2DExtractor();
        SceneTree tree = Tree(With(new Node2D(), PongCamera(), PongCamera()));
        using EngineScope scope = new EngineScope();
        scope.Expect(LogLevel.Warn, record => record.Message.Contains("Camera2D", StringComparison.Ordinal));
        scope.Expect(LogLevel.Warn, record => record.Message.Contains("Camera2D", StringComparison.Ordinal));
        first.Extract(tree, new Vector2I(10, 10), Sizes, false);
        first.Extract(tree, new Vector2I(10, 10), Sizes, false);
        second.Extract(tree, new Vector2I(10, 10), Sizes, false);
    }

    // One error per extractor, absorbed as above.
    [Test]
    public void AnUnregisteredImage_LogsOncePerExtractor_AndDrawsOnceRegistered()
    {
        Scene2DExtractor first = new Scene2DExtractor();
        Scene2DExtractor second = new Scene2DExtractor();
        SceneTree tree = Tree(With(new Node2D(), Sprite("late", 0, 0)));
        Dictionary<string, Vector2I> sizes = new Dictionary<string, Vector2I>();
        using EngineScope scope = new EngineScope();
        scope.Expect(LogLevel.Error, record => record.Message.Contains("'late'", StringComparison.Ordinal));
        scope.Expect(LogLevel.Error, record => record.Message.Contains("'late'", StringComparison.Ordinal));
        Assert.That(first.Extract(tree, new Vector2I(10, 10), sizes, false).Draws, Is.Empty);
        Assert.That(first.Extract(tree, new Vector2I(10, 10), sizes, false).Draws, Is.Empty);
        Assert.That(second.Extract(tree, new Vector2I(10, 10), sizes, false).Draws, Is.Empty);
        sizes["late"] = new Vector2I(1, 1);
        Assert.That(first.Extract(tree, new Vector2I(10, 10), sizes, false).Draws, Has.Count.EqualTo(1));
    }

    // Godot's renderer rounds each node's own origin half up in its parent's units, -0.5 up to 0 included.
    [Test]
    public void Snap_RoundsANodesOriginHalfUp_InItsParentsUnits()
    {
        Scene2DFrame frame = Extract(With(new Node2D(), Sprite("b", 10.5f, -0.5f)), snap: true);
        Assert.That(frame.Draws.Single().Device.Origin, Is.EqualTo(new Vector2F(11, 0)));
    }

    // And the parent's composed origin to whole device pixels: at scale 1.5 a holder at x = 1 lands at device 1.5, which its child rounds to 2.
    [Test]
    public void Snap_RoundsTheParentsOriginInDevicePixels()
    {
        Camera2D camera = new Camera2D { Position = new Vector2F(50, 50), Fit = new FitPolicy(new Vector2F(100, 100), FitAspect.Keep, FitScale.Fractional) };
        Node2D holder = With(new Node2D { Position = new Vector2F(1, 0) }, Sprite("b", 0, 0));
        Draw2D snapped = Extract(With(new Node2D(), camera, holder), 150, 150, snap: true).Draws.Single();
        Draw2D unsnapped = Extract(With(new Node2D(), new Camera2D { Position = camera.Position, Fit = camera.Fit }, With(new Node2D { Position = new Vector2F(1, 0) }, Sprite("b", 0, 0))), 150, 150).Draws.Single();
        Assert.That(unsnapped.Device.Origin.X, Is.EqualTo(1.5f));
        Assert.That(snapped.Device.Origin.X, Is.EqualTo(2f));
    }

    // A centred sprite's corner rounds half up in its own units, as Sprite2D::_get_rects does: a 1x1 image centred sits at -0.5, which rounds to 0.
    [Test]
    public void Snap_RoundsACentredSpritesCorner()
    {
        Draw2D draw = Extract(With(new Node2D(), Sprite("b", 3, 3, centered: true)), snap: true).Draws.Single();
        Assert.That(draw.Device.Origin, Is.EqualTo(new Vector2F(3, 3)));
    }

    [Test]
    public void Extracting_LeavesTheTreeUnchanged()
    {
        Node2D root = With(new Node2D(), PongCamera(), Sprite("a", 1.5f, 2.5f, centered: true), new ColorRect { Size = new Vector2F(3, 3) });
        SceneTree tree = Tree(root);
        ulong before = tree.Checksum();
        new Scene2DExtractor().Extract(tree, new Vector2I(1000, 700), Sizes, true);
        Assert.That(tree.Checksum(), Is.EqualTo(before));
    }

    // The view is centred on the camera's global position, but its ancestors' rotation and scale don't turn or scale it.
    [Test]
    public void TheView_IgnoresTheCamerasAncestorsRotationAndScale()
    {
        Node2D holder = With(new Node2D { Position = new Vector2F(10, 0), Rotation = 1f, Scale = new Vector2F(3, 3) }, new Camera2D());
        Draw2D draw = Extract(With(new Node2D(), holder, Sprite("b", 10, 0)), 100, 100).Draws.Single();
        Assert.That((draw.Device.Origin, draw.Device.X, draw.Device.Y), Is.EqualTo((new Vector2F(50, 50), new Vector2F(1, 0), new Vector2F(0, 1))));
    }

    [Test]
    public void ADestroyedRoot_DrawsNothing()
    {
        Node2D root = new Node2D();
        SceneTree tree = Tree(root);
        root.Destroy();
        Assert.That(new Scene2DExtractor().Extract(tree, new Vector2I(10, 10), Sizes, false).Draws, Is.Empty);
    }

    [Test]
    public void ANonSpatialRoot_IsRefused()
    {
        SceneTree tree = new SceneTree(new TreeId(System.Threading.Interlocked.Increment(ref nextTree)), new Group(), 0);
        Assert.That(() => new Scene2DExtractor().Extract(tree, new Vector2I(10, 10), Sizes, false), Throws.InvalidOperationException.With.Message.Contains("Node2D"));
    }
}

// The images sprites name: registered once each, by copy, and sized at once.
[TestFixture]
public class SceneImagesTests
{
    [Test]
    public void Add_SizesAtOnce_AndRefusesAKeyTwice()
    {
        using SceneImages images = new SceneImages();
        images.Add("a", new Image<Rgba8>(3, 2));
        Assert.That(images.Sizes["a"], Is.EqualTo(new Vector2I(3, 2)));
        Assert.That(() => images.Add("a", new Image<Rgba8>(1, 1)), Throws.ArgumentException);
    }

    [Test]
    public void Dispose_LeavesNothingToDraw()
    {
        SceneImages images = new SceneImages();
        images.Add("a", new Image<Rgba8>(1, 1));
        images.Dispose();
        Assert.That(images.Sizes, Is.Empty);
    }
}

using System;
using Buckminster.Scene;
using NUnit.Framework;

namespace Buckminster.Tests.SceneT;

// The drawing kinds refuse what they can't draw, and a camera's fit is the one sim and drawing share.
[TestFixture]
public class SceneDrawingKindTests
{
    [Test]
    public void ColorRect_RefusesANegativeSize()
    {
        Assert.That(() => new ColorRect { Size = new Vector2F(-1, 2) }, Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    [Test]
    public void Camera2D_RefusesAZoomThatIsntPositive_AndAFitThatCantBeComputed()
    {
        Assert.That(() => new Camera2D { Zoom = 0 }, Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => new Camera2D { Fit = new FitPolicy(new Vector2F(0, 10), FitAspect.Keep, FitScale.Whole) }, Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    [Test]
    public void Camera2D_FitsByItsPolicy_OrUnscaledWithNone()
    {
        FitPolicy policy = new FitPolicy(new Vector2F(640, 400), FitAspect.Expand, FitScale.Whole);
        Camera2D fitted = new Camera2D { Fit = policy };
        Assert.That(fitted.FitFor(new Vector2I(1000, 700)), Is.EqualTo(FitResult.FromSurface(policy, new Vector2I(1000, 700))));
        Assert.That(new Camera2D().FitFor(new Vector2I(50, 40)), Is.EqualTo(FitResult.Unscaled(new Vector2I(50, 40))));
    }

    // The fit is tree state: a clone views the same way.
    [Test]
    public void Camera2D_ItsFitAndZoom_SurviveAClone()
    {
        Node2D root = new Node2D();
        root.Add(Slot.Children, new Camera2D { Zoom = 2, Fit = new FitPolicy(new Vector2F(640, 400), FitAspect.Expand, FitScale.Whole) });
        SceneTree tree = new SceneTree(Trees.Fresh(), root, 0);
        Camera2D copy = (Camera2D)tree.Clone().Root!.Children(Slot.Children)[0];
        Assert.That((copy.Zoom, copy.Fit), Is.EqualTo((2f, (FitPolicy?)new FitPolicy(new Vector2F(640, 400), FitAspect.Expand, FitScale.Whole))));
    }

    // A save is refused at load for what the setters refuse, rather than failing every frame that draws it.
    [TestCase("<zoom>2</zoom>", "<zoom>0</zoom>")]
    [TestCase("<sizeX>3</sizeX>", "<sizeX>-3</sizeX>")]
    public void Read_RefusesWhatTheSettersRefuse(string written, string edited)
    {
        Node2D root = new Node2D();
        root.Add(Slot.Children, new Camera2D { Zoom = 2 });
        root.Add(Slot.Children, new ColorRect { Size = new Vector2F(3, 3) });
        string xml = new SceneTree(Trees.Fresh(), root, 0).Write();
        Assert.That(xml, Does.Contain(written));
        Assert.That(() => SceneTree.Read(xml.Replace(written, edited)), Throws.InstanceOf<Exception>());
    }

    [Test]
    public void Camera2D_AClearedFit_RecordsAsOneNeverSet()
    {
        Camera2D cleared = new Camera2D { Fit = new FitPolicy(new Vector2F(640, 400), FitAspect.Expand, FitScale.Whole) };
        cleared.Fit = null;
        // One lineage for both, since the tree's id is state too.
        TreeId id = Trees.Fresh();
        Assert.That(new SceneTree(id, cleared, 0).Checksum(), Is.EqualTo(new SceneTree(id, new Camera2D(), 0).Checksum()));
    }
}

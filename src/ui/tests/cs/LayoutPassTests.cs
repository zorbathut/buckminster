using System;
using System.Collections.Generic;
using Buckminster.Ui;
using NUnit.Framework;

namespace Buckminster.Tests;

[TestFixture]
public class UiLayoutCacheTests
{
    [Test]
    public void CleanRelayout_MeasuresAndArrangesNothing()
    {
        UiRoot root = UiTest.Root(300, 100);
        UiNode row = UiTest.Layer(root, Axis.Horizontal);
        UiBox box = new UiBox(0, 10, 0, 10);
        UiTest.Add(row, box);
        root.UpdateLayout();
        int calls = box.Calls;
        int arranges = box.ArrangeCalls;
        root.UpdateLayout();
        Assert.That(box.Calls, Is.EqualTo(calls));
        Assert.That(box.ArrangeCalls, Is.EqualTo(arranges));
    }

    [TestCase("fixed")]
    [TestCase("pin")]
    public void Invalidation_StopsAtABoundary(string boundary)
    {
        UiRoot root = UiTest.Root(300, 300);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        UiBox sibling = new UiBox(0, 10, 0, 10);
        UiTest.Add(column, sibling);
        UiNode panel = UiTest.Add(column, boundary == "pin" ? new LayoutPin() : new LayoutStack(Axis.Vertical));
        panel.Width = SizeSpec.Fixed(100);
        panel.Height = SizeSpec.Fixed(100);
        UiBox inner = new UiBox(0, 10, 0, 10);
        UiNode innerNode = UiTest.Add(panel, inner);
        root.UpdateLayout();
        int siblingCalls = sibling.Calls;
        int siblingArranges = sibling.ArrangeCalls;
        inner.WidthExtent = new Extent(0, 40);
        root.UpdateLayout();
        Assert.That(innerNode.Bounds.Size.X, Is.EqualTo(40));
        Assert.That(sibling.Calls, Is.EqualTo(siblingCalls), "the boundary's sibling was measured again");
        Assert.That(sibling.ArrangeCalls, Is.EqualTo(siblingArranges), "the boundary's sibling was arranged again");
    }

    // A layout that measures without its children stops changes from below, not its own: its size may change, so its parent measures again.
    [Test]
    public void Invalidation_ALeafsOwnMeasureChangeReachesItsParent()
    {
        UiRoot root = UiTest.Root(300, 100);
        UiNode row = UiTest.Layer(root, Axis.Horizontal);
        UiBox box = new UiBox(0, 20, 0, 10) { Leaf = true };
        UiNode node = UiTest.Add(row, box);
        UiBox after = new UiBox(0, 10, 0, 10);
        UiNode afterNode = UiTest.Add(row, after);
        root.UpdateLayout();
        Assert.That(node.Bounds.Size.X, Is.EqualTo(20));
        box.WidthExtent = new Extent(0, 50);
        root.UpdateLayout();
        Assert.That(node.Bounds.Size.X, Is.EqualTo(50));
        Assert.That(afterNode.Bounds.Min.X, Is.EqualTo(50), "the row placed its next child after the new width");
    }

    [Test]
    public void HeightCache_StaysCorrectPastItsCapacity()
    {
        UiRoot root = UiTest.Root(300, 300);
        UiMonoText text = new UiMonoText("aa bb cc dd ee ff");
        UiNode node = UiTest.Leaf(root, text);
        float[] widths = { 20, 50, 80, 110, 140, 170, 20, 50 };
        foreach (float width in widths)
        {
            Assert.That(node.MeasureHeightOuter(width).Natural, Is.EqualTo(text.Lines(width) * UiMonoText.LineHeight), $"at {width}");
        }
    }
}

[TestFixture]
public class UiLayoutScopeTests
{
    private static (UiRoot Root, UiNode Page, UiNode Probe, UiProbeLayout Layout, UiNode Child, UiNode Sibling) Setup()
    {
        UiRoot root = UiTest.Root(300, 300);
        UiNode page = UiTest.Layer(root, Axis.Vertical);
        UiProbeLayout layout = new UiProbeLayout();
        UiNode probe = UiTest.Add(page, layout);
        UiNode child = UiTest.Add(probe, new UiBox(0, 10, 0, 10));
        UiNode sibling = UiTest.Add(page, new UiBox(0, 30, 0, 10));
        return (root, page, probe, layout, child, sibling);
    }

    private static void ExpectFailure(EngineScope scope, UiNode node, string fragment)
    {
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains($"node {node.Id}'s layout") && record.Message.Contains(fragment));
    }

    [Test]
    public void WriteDuringMeasure_IsReported()
    {
        using EngineScope scope = new EngineScope();
        (UiRoot root, UiNode _, UiNode probe, UiProbeLayout layout, UiNode child, UiNode sibling) = Setup();
        layout.OnMeasure = _ => child.AlignInline = Align.End;
        ExpectFailure(scope, probe, "measure must not change anything");
        root.UpdateLayout();
        // Isolated: the sibling still lays out below the failed node's fallback size (0 on a first failure).
        Assert.That(sibling.Bounds.Size.X, Is.EqualTo(30));
    }

    [Test]
    public void OutOfSubtreeWriteDuringArrange_IsReported()
    {
        using EngineScope scope = new EngineScope();
        (UiRoot root, UiNode _, UiNode probe, UiProbeLayout layout, UiNode _, UiNode sibling) = Setup();
        layout.OnArrange = _ => sibling.AlignInline = Align.End;
        ExpectFailure(scope, probe, "was arranging");
        root.UpdateLayout();
        Assert.That(probe.Children[0].IsPlaced, Is.False);
    }

    [Test]
    public void ChildMeasureWriteDuringArrange_IsReported()
    {
        using EngineScope scope = new EngineScope();
        (UiRoot root, UiNode _, UiNode probe, UiProbeLayout layout, UiNode child, UiNode _) = Setup();
        layout.OnArrange = _ => child.MinWidth = 5;
        ExpectFailure(scope, probe, "was arranging");
        root.UpdateLayout();
    }

    [Test]
    public void ChildArrangeWriteDuringArrange_IsAllowedAndApplied()
    {
        (UiRoot root, UiNode _, UiNode probe, UiProbeLayout layout, UiNode child, UiNode _) = Setup();
        probe.Width = SizeSpec.Grow(1);
        layout.OnArrange = _ => child.AlignInline = Align.End;
        root.UpdateLayout();
        // The probe fills the 300-wide page and gives the 10-wide child all of it; the alignment set during the arrange takes effect in the same pass.
        Assert.That(child.Bounds.Min.X, Is.EqualTo(290));
    }

    [Test]
    public void RefusedLayoutPropertyChange_DoesNotApply()
    {
        using EngineScope scope = new EngineScope();
        (UiRoot root, UiNode _, UiNode probe, UiProbeLayout layout, UiNode child, UiNode _) = Setup();
        LayoutStack stack = new LayoutStack(Axis.Vertical);
        child.Layout = stack;
        layout.OnArrange = _ => stack.Gap = 5;
        ExpectFailure(scope, probe, "Gap changed on node");
        root.UpdateLayout();
        Assert.That(stack.Gap, Is.EqualTo(0));
    }

    [Test]
    public void ArrangeContextUsedAfterItsArrange_IsRefused()
    {
        (UiRoot root, UiNode _, UiNode _, UiProbeLayout layout, UiNode _, UiNode _) = Setup();
        ArrangeContext? stashed = null;
        layout.OnArrange = context => stashed = context;
        root.UpdateLayout();
        Assert.Throws<InvalidOperationException>(() => stashed!.Realize(Slot.Children, new UiNode()));
    }

    [Test]
    public void MeasureReadingANonMeasureInheritedValue_IsReported()
    {
        using EngineScope scope = new EngineScope();
        InheritedProperty<float> arrangeClass = new InheritedProperty<float>("UiTestArrangeValue", 10, Invalidation.Arrange);
        UiRoot root = UiTest.Root(100, 100);
        UiNode page = UiTest.Layer(root, Axis.Vertical);
        UiNode reader = UiTest.Add(page, new UiInheritReader(arrangeClass));
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("isn't measure-class"));
        root.UpdateLayout();
        Assert.That(reader.IsPlaced, Is.True);
    }

    [Test]
    public void UnplacedChild_IsReported()
    {
        using EngineScope scope = new EngineScope();
        (UiRoot root, UiNode _, UiNode probe, UiProbeLayout layout, UiNode child, UiNode _) = Setup();
        layout.PlaceChildren = false;
        ExpectFailure(scope, probe, $"neither placed nor skipped child {child.Id}");
        root.UpdateLayout();
    }

    [Test]
    public void ChildPlacedTwice_IsReported()
    {
        using EngineScope scope = new EngineScope();
        (UiRoot root, UiNode _, UiNode probe, UiProbeLayout layout, UiNode child, UiNode _) = Setup();
        layout.OnArrange = context => context.Children(Slot.Children)[0].Place(0, 0, 1, 1);
        ExpectFailure(scope, probe, $"placed or skipped child {child.Id} twice");
        root.UpdateLayout();
    }

    [Test]
    public void UpdateLayoutAndGeometryReadsInsideMeasure_AreReported()
    {
        using EngineScope scope = new EngineScope();
        (UiRoot root, UiNode _, UiNode probe, UiProbeLayout layout, UiNode child, UiNode _) = Setup();
        layout.OnMeasure = _ => root.UpdateLayout();
        ExpectFailure(scope, probe, "UpdateLayout called while");
        root.UpdateLayout();
        layout.OnMeasure = _ => child.Bounds.ToString();
        probe.Padding = new Thickness(1, 0, 0, 0);
        ExpectFailure(scope, probe, "geometry was read while");
        root.UpdateLayout();
    }

    [Test]
    public void ThrowingLayout_KeepsItsLastGoodSize()
    {
        using EngineScope scope = new EngineScope();
        (UiRoot root, UiNode _, UiNode probe, UiProbeLayout layout, UiNode _, UiNode sibling) = Setup();
        root.UpdateLayout();
        Assert.That(probe.Bounds.Size.X, Is.EqualTo(10));
        layout.OnMeasure = _ => throw new InvalidOperationException("probe failure");
        probe.Padding = new Thickness(0, 0, 0, 0.5f);
        ExpectFailure(scope, probe, "probe failure");
        root.UpdateLayout();
        Assert.That(probe.Bounds.Size.X, Is.EqualTo(10));
        Assert.That(sibling.Bounds.Min.Y, Is.EqualTo(probe.Bounds.Size.Y));
    }

}

[TestFixture]
public class UiRealizeTests
{
    private static (UiRoot Root, UiNode List, UiVirtualList Layout) Setup()
    {
        UiRoot root = UiTest.Root(300, 300);
        UiNode page = UiTest.Layer(root, Axis.Vertical);
        UiVirtualList layout = new UiVirtualList(100);
        UiNode list = UiTest.Add(page, layout);
        list.Width = SizeSpec.Fixed(100);
        list.Height = SizeSpec.Fixed(50);
        return (root, list, layout);
    }

    [Test]
    public void VirtualList_RealizesOnlyVisibleRows_AndReleasesOnScroll()
    {
        (UiRoot root, UiNode list, UiVirtualList layout) = Setup();
        root.UpdateLayout();
        Assert.That(layout.RealizedRows, Is.EquivalentTo(new[] { 0, 1, 2 }));
        UiNode row2 = layout.NodeFor(2)!;
        layout.Offset = 45;
        root.UpdateLayout();
        Assert.That(layout.RealizedRows, Is.EquivalentTo(new[] { 2, 3, 4 }));
        Assert.That(layout.NodeFor(2), Is.SameAs(row2), "a row still in view keeps its node");
        Assert.That(layout.Created, Is.EqualTo(5));
        Assert.That(list.Children.Count, Is.EqualTo(3));
        Assert.That(layout.NodeFor(3)!.Bounds, Is.EqualTo(UiTest.R(0, 15, 100, 20)));
        Assert.That(row2.IsRealized, Is.True);
    }

    [Test]
    public void RealizedChildren_OnlyTheirLayoutCanRelease()
    {
        (UiRoot root, UiNode list, UiVirtualList layout) = Setup();
        root.UpdateLayout();
        Assert.Throws<InvalidOperationException>(() => list.Remove(layout.NodeFor(0)!));
    }

    [Test]
    public void ReleasingATreeOwnedChild_IsReported()
    {
        using EngineScope scope = new EngineScope();
        UiRoot root = UiTest.Root(300, 300);
        UiNode page = UiTest.Layer(root, Axis.Vertical);
        UiProbeLayout layout = new UiProbeLayout();
        UiNode probe = UiTest.Add(page, layout);
        UiNode child = UiTest.Add(probe, new UiBox(0, 10, 0, 10));
        layout.OnArrange = context => context.Release(child);
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("can only release children it realized"));
        root.UpdateLayout();
        Assert.That(child.Parent, Is.SameAs(probe));
    }
}

[TestFixture]
public class UiDirectionTests
{
    [Test]
    public void Rtl_MirrorsAStackExactly()
    {
        UiRoot root = UiTest.Root(300, 100);
        UiNode row = UiTest.Layer(root, Axis.Horizontal);
        row.Direction = Direction.Rtl;
        row.Padding = new Thickness(5, 0, 0, 0);
        UiNode a = UiTest.Add(row, new UiBox(0, 50, 0, 10));
        UiNode b = UiTest.Add(row, new UiBox(0, 70, 0, 10));
        root.UpdateLayout();
        // Start padding sits on the right in right-to-left content.
        Assert.That(a.Bounds.Min.X, Is.EqualTo(245));
        Assert.That(b.Bounds.Min.X, Is.EqualTo(175));
    }

    [Test]
    public void Rtl_MirrorsPins_AndLtrOptsOut()
    {
        UiRoot root = UiTest.Root(300, 100);
        Layer layer = root.AddLayer("main", new UiNode { Layout = new LayoutPin() });
        layer.Root.Direction = Direction.Rtl;
        UiNode pinned = UiTest.Add(layer.Root, new UiBox(0, 50, 0, 10));
        pinned.LayoutParams = new ParamsPin(new[] { new Pin(0, null, 0, 10) }, Array.Empty<Pin>());
        UiNode panel = UiTest.Add(layer.Root, new LayoutStack(Axis.Horizontal));
        panel.Direction = Direction.Ltr;
        panel.Width = SizeSpec.Fixed(100);
        panel.LayoutParams = new ParamsPin(new[] { new Pin(0, null, 0, 0) }, new[] { new Pin(0, null, 0, 50) });
        UiNode inside = UiTest.Add(panel, new UiBox(0, 20, 0, 10));
        root.UpdateLayout();
        Assert.That(pinned.Bounds.Min.X, Is.EqualTo(240));
        Assert.That(panel.Bounds.Min.X, Is.EqualTo(200));
        Assert.That(inside.Bounds.Min.X, Is.EqualTo(0));
    }

    [Test]
    public void DirectionChange_RearrangesWithoutMeasuring()
    {
        UiRoot root = UiTest.Root(300, 100);
        UiNode row = UiTest.Layer(root, Axis.Horizontal);
        UiBox box = new UiBox(0, 50, 0, 10);
        UiNode node = UiTest.Add(row, box);
        root.UpdateLayout();
        int calls = box.Calls;
        row.Direction = Direction.Rtl;
        root.UpdateLayout();
        Assert.That(node.Bounds.Min.X, Is.EqualTo(250));
        Assert.That(box.Calls, Is.EqualTo(calls));
    }

    [Test]
    public void MeasureClassInheritedValue_RemeasuresExactlyItsInheritors()
    {
        InheritedProperty<float> property = new InheritedProperty<float>("UiTestWidth", 10, Invalidation.Measure);
        UiRoot root = UiTest.Root(300, 300);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        column.SetInherited(property, 100f);
        UiInheritReader inheriting = new UiInheritReader(property);
        UiNode inheritingNode = UiTest.Add(column, inheriting);
        UiNode shielded = UiTest.Add(column, new LayoutStack(Axis.Vertical));
        shielded.SetInherited(property, 50f);
        UiInheritReader own = new UiInheritReader(property);
        UiNode ownNode = UiTest.Add(shielded, own);
        root.UpdateLayout();
        Assert.That(inheritingNode.Bounds.Size.X, Is.EqualTo(100));
        Assert.That(ownNode.Bounds.Size.X, Is.EqualTo(50));
        int ownCalls = own.Calls;
        column.SetInherited(property, 80f);
        root.UpdateLayout();
        Assert.That(inheritingNode.Bounds.Size.X, Is.EqualTo(80));
        Assert.That(own.Calls, Is.EqualTo(ownCalls));
    }

    [Test]
    [RequiresCoreClr]
    public void InheritedValue_EqualWrite_AllocatesNothing()
    {
        UiRoot root = UiTest.Root(100, 100);
        UiNode column = UiTest.Layer(root, Axis.Vertical);
        column.Direction = Direction.Rtl;
        // A first equal write warms up what the comparison uses once per process.
        column.Direction = Direction.Rtl;
        long before = GC.GetAllocatedBytesForCurrentThread();
        column.Direction = Direction.Rtl;
        Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero);
    }
}

[TestFixture]
public class UiSnappingTests
{
    [Test]
    public void SnappedEdges_LandOnPixels_AndSiblingsShareEdges()
    {
        UiRoot root = new UiRoot(new Vector2F(300, 100), 1.25f, null, new Theme());
        UiNode row = UiTest.Layer(root, Axis.Horizontal);
        UiNode a = UiTest.Add(row, new UiBox(0, 10.3f, 0, 10.3f));
        UiNode b = UiTest.Add(row, new UiBox(0, 10.3f, 0, 10.3f));
        root.UpdateLayout();
        Rect2F sa = a.SnappedRect;
        Rect2F sb = b.SnappedRect;
        Assert.That(sa.Max.X, Is.EqualTo(sb.Min.X));
        foreach (float edge in new[] { sa.Min.X, sa.Max.X, sb.Max.X, sa.Max.Y })
        {
            Assert.That(edge * 1.25f, Is.EqualTo(MathF.Round(edge * 1.25f)).Within(1e-4f));
        }
    }

    [Test]
    public void SubPixelParentMove_SnapsTheUnchangedChildAtItsNewPosition()
    {
        UiRoot root = new UiRoot(new Vector2F(300, 100), 1.25f, null, new Theme());
        UiNode row = UiTest.Layer(root, Axis.Horizontal);
        UiBox lead = new UiBox(0, 10.3f, 0, 10);
        UiTest.Add(row, lead);
        UiNode panel = UiTest.Add(row, new LayoutStack(Axis.Horizontal));
        UiNode inner = UiTest.Add(panel, new UiBox(0, 20, 0, 10));
        root.UpdateLayout();
        lead.WidthExtent = new Extent(0, 10.7f);
        root.UpdateLayout();
        Assert.That(inner.SnappedRect.Min.X, Is.EqualTo(MathF.Floor(10.7f * 1.25f + 0.5f) / 1.25f));
    }
}

[TestFixture]
public class UiPopupTests
{
    // A main layer whose root is a pin container, with a 50x20 button pinned at (x, y), and a popup layer above it.
    private static (UiRoot Root, UiNode Button, Layer Popups) Setup(float x, float y)
    {
        UiRoot root = UiTest.Root(200, 100);
        Layer main = root.AddLayer("main", new UiNode { Layout = new LayoutPin() });
        UiNode button = UiTest.Add(main.Root, null);
        button.Width = SizeSpec.Fixed(50);
        button.Height = SizeSpec.Fixed(20);
        button.LayoutParams = new ParamsPin(new[] { new Pin(0, null, 0, x) }, new[] { new Pin(0, null, 0, y) });
        return (root, button, root.AddLayer("popup", new UiNode()));
    }

    private static UiNode Content(UiRoot root)
    {
        return UiTest.Leaf(root, new UiBox(0, 80, 0, 40));
    }

    private static Placement Below(UiNode target)
    {
        return new Placement(target, PlacementSide.Bottom, Align.Start, Vector2F.Zero, true, true);
    }

    [Test]
    public void Placed_BelowItsTarget()
    {
        (UiRoot root, UiNode button, Layer popups) = Setup(10, 10);
        Popup popup = popups.Open(Content(root), button, Below(button));
        root.UpdateLayout();
        Assert.That(popup.Content.AbsoluteRect, Is.EqualTo(UiTest.R(10, 30, 80, 40)));
    }

    [Test]
    public void IsOpen_FromOpeningUntilClosed()
    {
        (UiRoot root, UiNode button, Layer popups) = Setup(10, 10);
        Popup popup = popups.Open(Content(root), button, Below(button));
        Assert.That(popup.IsOpen, Is.True);
        popups.Close(popup);
        Assert.That(popup.IsOpen, Is.False);
    }

    [Test]
    public void Flips_WhenTheOtherSideOverflowsLess()
    {
        (UiRoot root, UiNode button, Layer popups) = Setup(10, 80);
        Popup popup = popups.Open(Content(root), button, Below(button));
        root.UpdateLayout();
        Assert.That(popup.Content.AbsoluteRect.Min, Is.EqualTo(new Vector2F(10, 40)));
    }

    [Test]
    public void Clamps_IntoTheSafeArea()
    {
        (UiRoot root, UiNode button, Layer popups) = Setup(150, 10);
        root.SafeArea = new Thickness(0, 0, 10, 0);
        Popup popup = popups.Open(Content(root), button, Below(button));
        root.UpdateLayout();
        Assert.That(popup.Content.AbsoluteRect.Min.X, Is.EqualTo(110));
    }

    [Test]
    public void Submenu_TargetsAnEarlierPopupInTheSameLayer()
    {
        (UiRoot root, UiNode button, Layer popups) = Setup(10, 10);
        Popup menu = popups.Open(Content(root), button, Below(button));
        Popup submenu = popups.Open(Content(root), menu.Content, new Placement(menu.Content, PlacementSide.End, Align.Start, Vector2F.Zero, false, false));
        root.UpdateLayout();
        Assert.That(submenu.Content.AbsoluteRect.Min, Is.EqualTo(new Vector2F(90, 30)));
    }

    [Test]
    public void TargetInALaterLayer_IsRefused()
    {
        (UiRoot root, UiNode button, Layer popups) = Setup(10, 10);
        popups.Root.Layout = new LayoutStack(Axis.Vertical);
        UiNode above = UiTest.Add(popups.Root, null);
        Assert.Throws<InvalidOperationException>(() => root.Layers[0].Open(Content(root), button, Below(above)));
    }

    [Test]
    public void FollowsItsTarget_AndHidesWhenTheTargetLeaves()
    {
        (UiRoot root, UiNode button, Layer popups) = Setup(10, 10);
        Popup popup = popups.Open(Content(root), button, Below(button));
        root.UpdateLayout();
        button.LayoutParams = new ParamsPin(new[] { new Pin(0, null, 0, 30) }, new[] { new Pin(0, null, 0, 10) });
        root.UpdateLayout();
        Assert.That(popup.Content.AbsoluteRect.Min.X, Is.EqualTo(30));
        root.Layers[0].Root.Remove(button);
        root.UpdateLayout();
        Assert.That(popup.Content.IsPlaced, Is.False);
    }
}

[TestFixture]
public class UiStaticStateTests
{
    // UI state is per UiRoot: a static field in Buckminster.Ui would be shared by every tree. Readonly statics are allowed only for types whose instances can't change.
    [Test]
    public void BuckminsterUi_HasNoMutableStaticState()
    {
        List<string> offenders = new List<string>();
        foreach (Type type in typeof(UiRoot).Assembly.GetTypes())
        {
            if (type.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false))
            {
                continue;
            }
            foreach (System.Reflection.FieldInfo field in type.GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly))
            {
                if (field.IsLiteral)
                {
                    continue;
                }
                if (!field.IsInitOnly || !IsImmutable(field.FieldType))
                {
                    offenders.Add($"{type.FullName}.{field.Name}");
                }
            }
        }
        Assert.That(offenders, Is.Empty);
    }

    // Immutable all the way down: primitives, enums and strings, or sealed/value types whose fields are all readonly and themselves immutable.
    private static bool IsImmutable(Type type)
    {
        return IsImmutable(type, new HashSet<Type>());
    }

    private static bool IsImmutable(Type type, HashSet<Type> seen)
    {
        if (type.IsPrimitive || type.IsEnum || type == typeof(string))
        {
            return true;
        }
        if (!seen.Add(type))
        {
            return true;
        }
        if (!type.IsValueType && !type.IsSealed)
        {
            return false;
        }
        foreach (System.Reflection.FieldInfo field in type.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
        {
            if (!field.IsInitOnly || !IsImmutable(field.FieldType, seen))
            {
                return false;
            }
        }
        return true;
    }
}

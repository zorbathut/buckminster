using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Buckminster.Text;
using Buckminster.Ui;
using NUnit.Framework;

namespace Buckminster.Tests;

[TestFixture]
public class UiNodeValueTests
{
    [Test]
    public void SizeSpecs_RefuseNonFiniteNegativeAndZeroWeights()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => SizeSpec.Fixed(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => SizeSpec.Fixed(float.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => SizeSpec.Fixed(float.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => SizeSpec.Grow(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => SizeSpec.Grow(float.NaN));
    }

    [Test]
    public void Bounds_RefuseBadValuesAndMinAboveMax()
    {
        UiRoot root = UiTest.Root(100, 100);
        UiBlank node = new UiBlank();
        Assert.Throws<ArgumentOutOfRangeException>(() => node.MinWidth = -1);
        Assert.Throws<ArgumentOutOfRangeException>(() => node.MinWidth = float.PositiveInfinity);
        Assert.Throws<ArgumentOutOfRangeException>(() => node.MaxHeight = float.NaN);
        Assert.Throws<ArgumentOutOfRangeException>(() => node.Padding = new Thickness(0, -1, 0, 0));
        node.MaxWidth = 10;
        Assert.Throws<ArgumentOutOfRangeException>(() => node.MinWidth = 20);
        node.MinHeight = 10;
        Assert.Throws<ArgumentOutOfRangeException>(() => node.MaxHeight = 5);
    }

    [Test]
    public void SettingEqualValues_InvalidatesNothing()
    {
        UiRoot root = UiTest.Root(100, 100);
        UiNode page = UiTest.Layer(root, Axis.Vertical);
        UiBox box = new UiBox(0, 10, 0, 10);
        UiNode node = UiTest.Add(page, box);
        node.Width = SizeSpec.Grow(1);
        root.UpdateLayout();
        int calls = box.Calls;
        int arranges = box.ArrangeCalls;
        node.Width = SizeSpec.Grow(1);
        node.Height = SizeSpec.Fit;
        node.Padding = default;
        node.AlignInline = Align.Start;
        node.MaxWidth = float.PositiveInfinity;
        node.Direction = Direction.Inherit;
        root.UpdateLayout();
        Assert.That(box.Calls, Is.EqualTo(calls));
        Assert.That(box.ArrangeCalls, Is.EqualTo(arranges));
    }

    [Test]
    public void LayoutReturningMinAboveNatural_IsReported()
    {
        using EngineScope scope = new EngineScope();
        UiRoot root = UiTest.Root(100, 100);
        UiNode page = UiTest.Layer(root, Axis.Vertical);
        UiTest.Add(page, new UiBox(50, 10, 0, 10));
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("returned Min 50, Natural 10"));
        root.UpdateLayout();
    }
}

[TestFixture]
public class UiTreeTests
{
    [Test]
    public void InsertReorderAndRemove_ReorderLayout()
    {
        UiRoot root = UiTest.Root(300, 100);
        UiNode row = UiTest.Layer(root, Axis.Horizontal);
        UiBox a = UiTest.Add(row, new UiBox(0, 10, 0, 10));
        UiBox b = UiTest.Add(row, new UiBox(0, 20, 0, 10));
        UiBox c = UiTest.Leaf(root, new UiBox(0, 30, 0, 10));
        row.Insert(Slot.Children, 0, c);
        root.UpdateLayout();
        Assert.That(a.Bounds.Min.X, Is.EqualTo(30));
        row.Reorder(c, 2);
        root.UpdateLayout();
        Assert.That(c.Bounds.Min.X, Is.EqualTo(30));
        row.Remove(a);
        root.UpdateLayout();
        Assert.That(a.IsPlaced, Is.False);
        Assert.That(b.Bounds.Min.X, Is.EqualTo(0));
        Assert.That(row.AllChildren, Is.EqualTo(new[] { b, c }));
    }

    [Test]
    public void Reparenting_LaysOutUnderTheNewParent()
    {
        UiRoot root = UiTest.Root(300, 100);
        UiNode row = UiTest.Layer(root, Axis.Horizontal);
        UiStack first = UiTest.Add(row, new UiStack(Axis.Vertical));
        UiTest.Add(row, new UiBox(0, 50, 0, 10));
        UiStack second = UiTest.Add(row, new UiStack(Axis.Vertical));
        UiBox moving = UiTest.Add(first, new UiBox(0, 40, 0, 10));
        root.UpdateLayout();
        first.Remove(moving);
        second.Add(moving);
        root.UpdateLayout();
        Assert.That(first.Bounds.Size.X, Is.EqualTo(0));
        Assert.That(moving.AbsoluteRect.Min.X, Is.EqualTo(50));
    }

    [Test]
    public void BadAttachments_AreRefused()
    {
        UiRoot root = UiTest.Root(100, 100);
        UiNode page = UiTest.Layer(root, Axis.Vertical);
        UiStack child = UiTest.Add(page, new UiStack(Axis.Vertical));
        UiNode grandchild = UiTest.Add(child, new UiBlank());
        // Already parented, an ancestor under its descendant, a node of another root, and a layer root.
        Assert.Throws<InvalidOperationException>(() => page.Add(grandchild));
        child.Remove(grandchild);
        Assert.Throws<InvalidOperationException>(() => grandchild.Add(grandchild));
        UiStack detached = new UiStack(Axis.Vertical);
        detached.Add(grandchild);
        Assert.Throws<InvalidOperationException>(() => grandchild.Add(detached));
        UiBlank foreign = new UiBlank();
        UiTest.Root(10, 10).Join(foreign);
        Assert.Throws<InvalidOperationException>(() => page.Add(foreign));
        Assert.Throws<InvalidOperationException>(() => child.Add(page));
        Assert.Throws<InvalidOperationException>(() => page.Remove(grandchild));
    }

    [Test]
    public void NodeIds_AreNeverReused()
    {
        UiRoot root = UiTest.Root(100, 100);
        UiNode page = UiTest.Layer(root, Axis.Vertical);
        UiNode first = UiTest.Add(page, new UiBlank());
        page.Remove(first);
        UiBlank second = new UiBlank();
        root.Join(second);
        Assert.That(second.Id, Is.Not.EqualTo(first.Id));
        Assert.That(second.Id.Value, Is.GreaterThan(first.Id.Value));
    }
}

// A node made with new, before it has a root and as it joins one.
[TestFixture]
public class UiJoinTests
{
    [Test]
    public void ANodeWithNoRoot_TakesItsSettingsAndChildren_AndKeepsThemAsItJoins()
    {
        UiStack box = new UiStack(Axis.Vertical);
        box.StyleSlot = StyleSlot.Panel;
        box.Direction = Direction.Rtl;
        box.Enabled = false;
        box.Padding = new Thickness(1, 2, 3, 4);
        UiBlank child = new UiBlank { Width = SizeSpec.Fixed(20), Height = SizeSpec.Fixed(10) };
        box.Add(child);
        Assert.That((box.Root, child.Root, box.EffectiveStyle, child.EffectiveDirection, child.IsEnabled), Is.EqualTo(((UiRoot?)null, (UiRoot?)null, (StyleBox?)null, Direction.Rtl, false)));
        UiRoot root = UiTest.Root(100, 100);
        UiTest.Layer(root, Axis.Vertical).Add(box);
        root.UpdateLayout();
        Assert.That((box.Root, child.Root), Is.EqualTo(((UiRoot?)root, (UiRoot?)root)));
        Assert.That(box.Id, Is.Not.EqualTo(child.Id));
        Assert.That(box.EffectiveStyle, Is.SameAs(root.Theme.Panel));
        Assert.That(child.Bounds, Is.EqualTo(Rect2F.FromMinSize(new Vector2F(3, 2), new Vector2F(20, 10))), "right to left, the end padding is on the left");
    }

    [Test]
    public void WhatNeedsARoot_IsRefusedWithoutOne()
    {
        UiBlank node = new UiBlank();
        Assert.That(() => node.SnappedRect, Throws.InvalidOperationException.With.Message.Contains("no UiRoot"));
        Assert.That(() => node.InheritedTextStyle, Throws.InvalidOperationException.With.Message.Contains("no UiRoot"));
        Assert.That(() => node.Style = new StyleBox { Padding = new Thickness(-1, 0, 0, 0) }, Throws.ArgumentException, "a style wrong for any root is refused as it's set");
    }

    [Test]
    public void AStyleTheRootCantShow_IsRefusedAsItJoins_AndNothingChanges()
    {
        using FontLibrary fonts = new FontLibrary();
        UiRoot root = UiTest.Root(100, 100);
        root.Fonts = fonts;
        UiNode page = UiTest.Layer(root, Axis.Vertical);
        UiNode box = new UiStack(Axis.Vertical);
        UiBlank sound = new UiBlank();
        UiBlank bad = new UiBlank { TextStyle = new StyleText { Family = "Nowhere Sans" } };
        box.Add(sound);
        box.Add(bad);
        Assert.That(() => page.Add(box), Throws.ArgumentException.With.Message.Contains("Nowhere Sans"));
        Assert.That(() => root.Join(box), Throws.ArgumentException.With.Message.Contains("Nowhere Sans"));
        Assert.That((box.Parent, box.Root, sound.Root, page.AllChildren.Count), Is.EqualTo(((UiNode?)null, (UiRoot?)null, (UiRoot?)null, 0)));
        bad.TextStyle = null;
        page.Add(box);
        Assert.That(sound.Root, Is.SameAs(root));
    }

    private static IEnumerable<TestCaseData> KindsWithAStyleOfTheirOwn()
    {
        StyleText text = new StyleText { Family = "Nowhere Sans" };
        StyleBox box = new StyleBox { Text = text };
        yield return new TestCaseData(new Func<UiNode>(() => new UiLabel("") { LabelStyle = text })).SetName("{m}(label)");
        yield return new TestCaseData(new Func<UiNode>(() => new UiTextField("") { FieldStyle = text })).SetName("{m}(text field)");
        yield return new TestCaseData(new Func<UiNode>(() => new UiScroll { PartsStyle = new StyleScrollBar { Track = box } })).SetName("{m}(scroll view)");
        yield return new TestCaseData(new Func<UiNode>(() => new UiCheckBox { PartsStyle = new StyleIndicator { Off = box } })).SetName("{m}(check box)");
        yield return new TestCaseData(new Func<UiNode>(() => new UiRadio<int>(null, 0) { PartsStyle = new StyleIndicator { Off = box } })).SetName("{m}(radio button)");
        yield return new TestCaseData(new Func<UiNode>(() => new UiSlider { PartsStyle = new StyleSlider { Track = box } })).SetName("{m}(slider)");
        yield return new TestCaseData(new Func<UiNode>(() => new UiProgress { PartsStyle = new StyleProgress { Track = box } })).SetName("{m}(progress bar)");
    }

    [TestCaseSource(nameof(KindsWithAStyleOfTheirOwn))]
    public void AKindsOwnStyle_IsCheckedAsItJoins(Func<UiNode> make)
    {
        using FontLibrary fonts = new FontLibrary();
        UiRoot root = UiTest.Root(100, 100);
        root.Fonts = fonts;
        UiNode node = make();
        Assert.That(() => root.Join(node), Throws.ArgumentException.With.Message.Contains("Nowhere Sans"));
        Assert.That(node.Root, Is.Null);
    }

    [Test]
    public void ANode_JoinsOneRootForLife()
    {
        UiRoot root = UiTest.Root(100, 100);
        UiRoot other = UiTest.Root(100, 100);
        UiBlank node = new UiBlank();
        root.Join(node);
        NodeId id = node.Id;
        root.Join(node);
        Assert.That(node.Id, Is.EqualTo(id), "joining its own root again does nothing");
        UiStack holder = new UiStack(Axis.Vertical);
        UiStack within = new UiStack(Axis.Vertical);
        holder.Add(within);
        within.Add(node);
        Assert.That((within.Root, holder.Root), Is.EqualTo(((UiRoot?)root, (UiRoot?)root)), "taking in a node of a root joins the whole subtree to it");
        Assert.That(() => other.Join(holder), Throws.InvalidOperationException.With.Message.Contains("another UiRoot"));
        UiStack elsewhere = new UiStack(Axis.Vertical);
        other.Join(elsewhere);
        Assert.That(() => elsewhere.Add(holder), Throws.InvalidOperationException.With.Message.Contains("another UiRoot"));
        within.Remove(node);
        Assert.That(node.Root, Is.SameAs(root), "a removed node keeps its root");
    }

    [Test]
    public void AChildRefusedForAnotherReason_JoinsNothing()
    {
        UiRoot root = UiTest.Root(100, 100);
        UiNode page = UiTest.Layer(root, Axis.Vertical);
        UiBlank child = new UiBlank { LayoutParams = new ParamsPin([], []) };
        Assert.That(() => page.Add(child), Throws.InvalidOperationException);
        Assert.That(child.Root, Is.Null);
    }

    [Test]
    public void ALayersRoot_ThatWasShownBefore_LaysOutUnderTodaysTheme()
    {
        UiRoot root = UiTest.Root(200, 100);
        UiNode page = UiTest.Layer(root, Axis.Vertical);
        UiProgress bar = new UiProgress();
        UiStack content = new UiStack(Axis.Vertical);
        content.Add(bar);
        Layer popups = root.AddLayer("popups", new UiBlank());
        Popup popup = popups.Open(content, page, new Placement(page, PlacementSide.Bottom, Align.Start, Vector2F.Zero, false, false));
        root.Theme = new Theme { Progress = new StyleProgress { Width = 30, Thickness = 5 } };
        root.Paint();
        Assert.That(bar.Bounds.Size.X, Is.EqualTo(30));
        popups.Close(popup);
        root.Theme = new Theme { Progress = new StyleProgress { Width = 70, Thickness = 5 } };
        root.AddLayer("bar", content);
        root.Paint();
        Assert.That(bar.Bounds.Size.X, Is.EqualTo(70));
    }

    // A kind that makes a new behaviour each time it's asked, which would lose the interaction it's in.
    private sealed class ForgetfulKind : UiPlace
    {
        public int Made { get; private set; }

        protected internal override InputBehavior? OwnBehavior
        {
            get
            {
                Made++;
                return new InputButton();
            }
        }
    }

    [Test]
    public void AKindsOwnBehaviour_IsAskedForOnce()
    {
        UiInputRig rig = new UiInputRig();
        ForgetfulKind node = rig.Box(rig.Page, new ForgetfulKind(), 0, 0, 50, 50);
        rig.Layout();
        rig.Press(10, 10);
        Assert.That(node.IsPressed, Is.True);
        rig.Release(10, 10);
        Assert.That(node.IsPressed, Is.False);
        Assert.That(node.Made, Is.EqualTo(1));
    }

    [Test]
    public void ALayersRoot_IsTheNodeItWasGiven_UnlessThatCantBeOne()
    {
        UiRoot root = UiTest.Root(100, 100);
        UiNode page = new UiStack(Axis.Vertical) { Padding = new Thickness(1, 1, 1, 1) };
        Layer layer = root.AddLayer("main", page);
        Assert.That((layer.Root, page.Root), Is.EqualTo((page, (UiRoot?)root)));
        UiBlank child = new UiBlank();
        page.Add(child);
        Assert.That(() => root.AddLayer("child", child), Throws.InvalidOperationException.With.Message.Contains("has a parent"));
        Assert.That(() => root.AddLayer("again", page), Throws.InvalidOperationException.With.Message.Contains("already"));
        foreach (UiNode sized in new[]
        {
            new UiBlank { Width = SizeSpec.Fixed(5) }, new UiBlank { Height = SizeSpec.Grow(1) }, new UiBlank { MinWidth = 1 }, new UiBlank { MaxWidth = 1 }, new UiBlank { MinHeight = 1 }, new UiBlank { MaxHeight = 1 },
            new UiBlank { AlignInline = Align.End }, new UiBlank { AlignBlock = Align.End }, new UiBlank { Zoom = 2 }, new UiBlank { LayoutParams = new ParamsPin([], []) },
        })
        {
            Assert.That(() => root.AddLayer("sized", sized), Throws.InvalidOperationException.With.Message.Contains("whole surface"));
            Assert.That(sized.Root, Is.Null);
        }
        Assert.That(root.Layers, Has.Count.EqualTo(1));
    }
}

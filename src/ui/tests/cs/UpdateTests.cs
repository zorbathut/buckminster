using System;
using System.Collections.Generic;
using Buckminster.Input;
using Buckminster.Ui;
using NUnit.Framework;

namespace Buckminster.Tests;

[TestFixture]
public class UiUpdateTests : UiInputFixture
{
    // A root at `scale` whose layer stacks fixed-size boxes left to right.
    private static (UiRoot Root, UiNode Row) Rig(float scale = 1)
    {
        UiRoot root = new UiRoot(new Vector2F(400, 100), scale, null, new Theme());
        UiNode row = UiTest.Layer(root, Axis.Horizontal);
        return (root, row);
    }

    private static UiNode Box(UiNode parent, float width, float height)
    {
        UiNode node = UiTest.Add(parent, new UiBlank());
        node.Width = SizeSpec.Fixed(width);
        node.Height = SizeSpec.Fixed(height);
        return node;
    }

    [Test]
    public void SizeObserver_FiresOnFirstLayoutAndWhenItsRoundedPixelSizeChanges_NotOnAMove()
    {
        (UiRoot root, UiNode row) = Rig(scale: 2);
        UiNode before = Box(row, 10, 10);
        UiNode node = Box(row, 20, 10);
        List<SizeChange> heard = new List<SizeChange>();
        node.SizeChanged = change => heard.Add(change);
        root.Update();
        Assert.That(heard, Is.EqualTo(new[] { new SizeChange(null, new Vector2F(20, 10)) }));

        before.Width = SizeSpec.Fixed(30);
        node.Width = SizeSpec.Fixed(20.1f);
        root.Update();
        Assert.That(heard, Has.Count.EqualTo(1), "a move and a change under half a physical pixel are not size changes");

        node.Width = SizeSpec.Fixed(21);
        root.Update();
        Assert.That(heard[^1], Is.EqualTo(new SizeChange(new Vector2F(20, 10), new Vector2F(21, 10))));
    }

    [Test]
    public void SizeObserver_ReassigningKeepsWhatWasDelivered_ButSettingFromNullStartsOver()
    {
        (UiRoot root, UiNode row) = Rig();
        UiNode node = Box(row, 20, 10);
        int calls = 0;
        node.SizeChanged = change => calls++;
        root.Update();
        node.SizeChanged = change => calls++;
        root.Update();
        Assert.That(calls, Is.EqualTo(1), "a fresh delegate every run must not hear the same size again");

        node.SizeChanged = null;
        node.SizeChanged = change => calls++;
        root.Update();
        Assert.That(calls, Is.EqualTo(2));
    }

    [Test]
    public void SizeObserver_WritesAreLaidOutInTheSameUpdate()
    {
        (UiRoot root, UiNode row) = Rig();
        UiNode watched = Box(row, 50, 10);
        UiNode follower = Box(row, 10, 10);
        watched.SizeChanged = change => follower.Width = SizeSpec.Fixed(change.Current.X * 2);
        root.Update();
        Assert.That(follower.Bounds.Size.X, Is.EqualTo(100));
    }

    [Test]
    public void Rebuild_RequestedByAnObserver_RunsInTheSameUpdate()
    {
        (UiRoot root, UiNode row) = Rig();
        UiNode watched = Box(row, 50, 10);
        bool wide = false;
        UiNode? added = null;
        root.Rebuild = () =>
        {
            if (wide && added == null)
            {
                added = Box(row, 5, 5);
            }
        };
        watched.SizeChanged = change =>
        {
            wide = change.Current.X > 40;
            root.RequestRebuild();
        };
        root.Update();
        Assert.That(added, Is.Not.Null);
        Assert.That(added!.IsPlaced, Is.True, "the rebuild's node was laid out before Update returned");
    }

    [Test]
    public void Rebuild_RunsOnlyWhenRequested()
    {
        (UiRoot root, _) = Rig();
        int runs = 0;
        root.Rebuild = () => runs++;
        root.Update();
        Assert.That(runs, Is.Zero);
        root.RequestRebuild();
        root.Update();
        root.Update();
        Assert.That(runs, Is.EqualTo(1));
    }

    [Test]
    public void Rebuild_AskingForAnotherDuringItself_GetsItNextFrame()
    {
        (UiRoot root, _) = Rig();
        int runs = 0;
        root.Rebuild = () =>
        {
            runs++;
            root.RequestRebuild();
        };
        root.RequestRebuild();
        root.Update();
        Assert.That(runs, Is.EqualTo(1));
        root.Update();
        Assert.That(runs, Is.EqualTo(2));
    }

    [Test]
    public void Update_ThatNeverSettles_ReportsOnceAndFinishes()
    {
        (UiRoot root, UiNode row) = Rig();
        UiNode node = Box(row, 20, 10);
        int calls = 0;
        node.SizeChanged = change =>
        {
            calls++;
            node.Width = SizeSpec.Fixed(change.Current.X == 20 ? 30 : 20);
        };
        Scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("still had work after") && record.Message.Contains(node.Id.ToString()));
        root.Update();
        Assert.That(calls, Is.EqualTo(UiRoot.UpdateExtraPasses + 1));
    }

    [Test]
    public void SizeObserver_ThatThrows_IsReportedAndTheOthersStillHear()
    {
        (UiRoot root, UiNode row) = Rig();
        UiNode first = Box(row, 20, 10);
        UiNode second = Box(row, 30, 10);
        bool heard = false;
        first.SizeChanged = change => throw new InvalidOperationException("observer boom");
        second.SizeChanged = change => heard = true;
        Scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("observer boom"));
        root.Update();
        Assert.That(heard, Is.True);
    }

    [Test]
    public void SizeObserver_OpeningAPopup_IsLaidOutInTheSameUpdate()
    {
        (UiRoot root, UiNode row) = Rig();
        Layer popups = root.AddLayer("popups", new UiBlank());
        UiNode anchor = Box(row, 20, 10);
        UiBlank menu = new UiBlank();
        menu.Width = SizeSpec.Fixed(40);
        menu.Height = SizeSpec.Fixed(40);
        UiBlank submenu = new UiBlank();
        submenu.Width = SizeSpec.Fixed(30);
        submenu.Height = SizeSpec.Fixed(30);
        popups.Open(menu, anchor, new Placement(anchor, PlacementSide.Bottom, Align.Start, Vector2F.Zero, true, true));
        menu.SizeChanged = change => popups.Open(submenu, menu, new Placement(menu, PlacementSide.End, Align.Start, Vector2F.Zero, true, true));
        root.Update();
        Assert.That(submenu.IsPlaced, Is.True);
    }

    [Test]
    public void LayoutAndPaint_NeverRunObserversOrRebuilds()
    {
        (UiRoot root, UiNode row) = Rig();
        UiNode node = Box(row, 20, 10);
        int calls = 0;
        node.SizeChanged = change => calls++;
        root.Rebuild = () => calls++;
        root.RequestRebuild();
        root.UpdateLayout();
        root.Paint();
        Assert.That(calls, Is.Zero);
    }

    [Test]
    public void Update_IsRefusedFromARebuildAnObserverOrAnInputCall()
    {
        (UiRoot root, UiNode row) = Rig();
        root.Rebuild = () => root.Update();
        root.RequestRebuild();
        Assert.Throws<InvalidOperationException>(() => root.Update());

        root.Rebuild = null;
        UiNode node = Box(row, 20, 10);
        node.SizeChanged = change => root.Update();
        Scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("size observer threw") && record.Message.Contains("from inside Update"));
        root.Update();

        UiInputRig rig = new UiInputRig();
        UiNode target = rig.Box(rig.Page, 0, 0, 50, 50);
        target.Behaviors.Add(new InputSlots { Pressed = press => rig.Root.Update() });
        rig.Root.Update();
        Scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("from inside an input call"));
        rig.Press(10, 10);
    }
}

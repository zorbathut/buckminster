using System;
using System.Linq;
using System.Text;
using Buckminster.Input;
using Buckminster.Scene;
using NUnit.Framework;

namespace Buckminster.Tests.SceneT;

// A run's trees as their owner holds them: lineage ids, when trees are built, and how their ticks interleave.
[TestFixture]
public class SceneTreesTests
{
    [Test]
    public void Add_MintsLineageIdsFromOneInAddOrder()
    {
        SceneTrees trees = new SceneTrees();
        TreeId first = trees.Add(new Node2D(), 0);
        trees.Start();
        TreeId second = trees.Add(new Node2D(), 0);
        Assert.That((first, second), Is.EqualTo((new TreeId(1), new TreeId(2))));
        Assert.That(trees.Trees.Select(tree => tree.Id), Is.EqualTo(new[] { first, second }));
    }

    [Test]
    public void ATreeAddedBeforeStart_IsBuiltAtStart()
    {
        SceneTrees trees = new SceneTrees();
        JournalRoot root = new JournalRoot();
        root.Add(Slot.Children, new Probe("p"));
        trees.Add(root, 0);
        Assert.That((root.Tree, root.Journal.Count, trees.Trees.Count), Is.EqualTo(((SceneTree?)null, 0, 0)));
        trees.Start();
        Assert.That(root.Journal, Is.EqualTo(new[] { "p.entered", "p.ready" }));
        Assert.That(trees.Trees.Single().Root, Is.SameAs(root));
    }

    [Test]
    public void ATreeAddedMidTick_TicksFromTheNextTick()
    {
        SceneTrees trees = new SceneTrees();
        trees.Start();
        Probe late = new Probe("late");
        TreeTicker adder = new TreeTicker("adder", new System.Collections.Generic.List<string>()) { AddsTo = trees, Adds = late };
        trees.Add(adder, 0);
        trees.Tick(0, InputFrame.Empty);
        Assert.That((trees.Trees.Count, late.Ticks), Is.EqualTo((2, 0)));
        trees.Tick(0, InputFrame.Empty);
        Assert.That(late.Ticks, Is.EqualTo(1));
    }

    [Test]
    public void Trees_TickTreeMajor()
    {
        System.Collections.Generic.List<string> shared = new System.Collections.Generic.List<string>();
        SceneTrees trees = new SceneTrees();
        trees.Add(new TreeTicker("one", shared), 0);
        trees.Add(new TreeTicker("two", shared), 0);
        trees.Start();
        trees.Tick(0, InputFrame.Empty);
        Assert.That(shared, Is.EqualTo(new[] { "one.tick", "one.ping", "two.tick", "two.ping" }));
    }

    [Test]
    public void Add_RefusesARootAlreadyAdded()
    {
        SceneTrees trees = new SceneTrees();
        Node2D root = new Node2D();
        trees.Add(root, 0);
        Assert.That(() => trees.Add(root, 0), Throws.ArgumentException.With.Message.Contains("already"));
    }
}

// What sim code reads its input from, and the lockout it runs under.
[TestFixture]
public class SceneInputTests
{
    private static InputFrame SpacePressed()
    {
        InputSampler sampler = new InputSampler();
        sampler.AddKey(new KeyEventData(KeyCode.Space, new Rune(' '), true, false, false, default));
        sampler.EndPump();
        return sampler.NextTick();
    }

    [Test]
    public void Input_IsTheTicksFrame_InTickAndInTheDrain_UnderTheLockout()
    {
        InputReader reader = new InputReader();
        SceneTree tree = new SceneTree(Trees.Fresh(), reader, 0);
        tree.Tick(0, SpacePressed());
        tree.Tick(0, InputFrame.Empty);
        Assert.That(reader.Seen, Is.EqualTo(new[]
        {
            "tick pressed=True held=True locked=True",
            "ping pressed=True locked=True",
            "tick pressed=False held=False locked=True",
            "ping pressed=False locked=True",
        }));
        Assert.That(SimLockout.IsHeld, Is.False);
    }

    [Test]
    public void Input_OutsideATick_Throws()
    {
        Assert.That(() => new SceneTree(Trees.Fresh(), new InputReader { ReadInReady = true }, 0), Throws.InvalidOperationException.With.Message.Contains("outside a tick"));
        Assert.That(SimLockout.IsHeld, Is.False);
    }
}

// Areas: overlaps found after each tick, reported on both areas in pair order, kept as tree state.
[TestFixture]
public class SceneAreaTests
{
    // a overlaps b and b overlaps c; a and c don't, and c only touches d, which half-open rects don't count.
    private static (SceneTree Tree, JournalRoot Root, AreaWatcher B) Strip()
    {
        JournalRoot root = new JournalRoot();
        AreaWatcher b = new AreaWatcher("b", 1, 2);
        root.Add(Slot.Children, new AreaWatcher("a", 0, 2));
        root.Add(Slot.Children, b);
        root.Add(Slot.Children, new AreaWatcher("c", 2.5f, 2));
        root.Add(Slot.Children, new AreaWatcher("d", 4.5f, 2));
        return (new SceneTree(Trees.Fresh(), root, 0), root, b);
    }

    [Test]
    public void Overlaps_EnterAndExitOnce_OnBothSides_InPairOrder()
    {
        (SceneTree tree, JournalRoot root, AreaWatcher b) = Strip();
        tree.Tick(0, InputFrame.Empty);
        tree.Tick(0, InputFrame.Empty);
        Assert.That(root.Journal, Is.EqualTo(new[] { "a.entered:b", "b.entered:a", "b.entered:c", "c.entered:b" }));
        root.Journal.Clear();
        b.Position = new Vector2F(100, 0);
        tree.Tick(0, InputFrame.Empty);
        tree.Tick(0, InputFrame.Empty);
        Assert.That(root.Journal, Is.EqualTo(new[] { "a.exited:b", "b.exited:a", "b.exited:c", "c.exited:b" }));
    }

    // Exits go in the order the pairs began, not tree order: (b, c) began a tick before (a, b), so it exits first.
    [Test]
    public void Exits_GoInTheOrderThePairsBegan()
    {
        (SceneTree tree, JournalRoot root, AreaWatcher b) = Strip();
        AreaWatcher a = (AreaWatcher)root.Children(Slot.Children)[0];
        a.Position = new Vector2F(-100, 0);
        tree.Tick(0, InputFrame.Empty);
        a.Position = new Vector2F(0, 0);
        tree.Tick(0, InputFrame.Empty);
        root.Journal.Clear();
        b.Position = new Vector2F(100, 0);
        tree.Tick(0, InputFrame.Empty);
        Assert.That(root.Journal, Is.EqualTo(new[] { "b.exited:c", "c.exited:b", "a.exited:b", "b.exited:a" }));
    }

    [Test]
    public void AnInvertedRect_IsRefused()
    {
        Assert.That(() => new Area2D { Rect = new Rect2F(new Vector2F(1, 0), new Vector2F(0, 1)) }, Throws.ArgumentException.With.Message.Contains("inverted"));
    }

    [Test]
    public void AClone_MidOverlap_ContinuesIdentically()
    {
        (SceneTree tree, JournalRoot root, AreaWatcher b) = Strip();
        tree.Tick(0, InputFrame.Empty);
        SceneTree clone = tree.Clone();
        AreaWatcher cloneB = (AreaWatcher)clone.Root!.Children(Slot.Children)[1];
        b.Position = new Vector2F(100, 0);
        cloneB.Position = new Vector2F(100, 0);
        tree.Tick(0, InputFrame.Empty);
        clone.Tick(0, InputFrame.Empty);
        Assert.That(((JournalRoot)clone.Root).Journal, Is.EqualTo(root.Journal));
        Assert.That(root.Journal, Does.Contain("a.exited:b"));
        Assert.That(clone.Checksum(), Is.EqualTo(tree.Checksum()));
    }

    [Test]
    public void ADestroyedArea_ExitsNothing_AndLeavesNoPair()
    {
        (SceneTree tree, JournalRoot root, AreaWatcher b) = Strip();
        tree.Tick(0, InputFrame.Empty);
        root.Journal.Clear();
        b.Destroy();
        tree.Tick(0, InputFrame.Empty);
        Assert.That(root.Journal, Is.Empty);
        Assert.That(tree.Write(), Does.Not.Contain("<First"));
    }

    [Test]
    public void AFlippedArea_StillOverlaps()
    {
        JournalRoot root = new JournalRoot();
        root.Add(Slot.Children, new AreaWatcher("a", 0, 2));
        // Flipped about its origin, so it covers [-0.5, 0.5) along x.
        root.Add(Slot.Children, new AreaWatcher("b", 0.5f, 1) { Scale = new Vector2F(-1, 1) });
        SceneTree tree = new SceneTree(Trees.Fresh(), root, 0);
        tree.Tick(0, InputFrame.Empty);
        Assert.That(root.Journal, Is.EqualTo(new[] { "a.entered:b", "b.entered:a" }));
    }

    [Test]
    public void ARotatedArea_IsRefused()
    {
        JournalRoot root = new JournalRoot();
        root.Add(Slot.Children, new AreaWatcher("a", 0, 2) { Rotation = 0.5f });
        SceneTree tree = new SceneTree(Trees.Fresh(), root, 0);
        Assert.That(() => tree.Tick(0, InputFrame.Empty), Throws.InvalidOperationException.With.Message.Contains("axis-aligned"));
    }
}

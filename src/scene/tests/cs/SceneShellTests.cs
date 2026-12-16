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
        TreeId first = trees.Add(new Node2D());
        trees.Start();
        TreeId second = trees.Add(new Node2D());
        Assert.That((first, second), Is.EqualTo((new TreeId(1), new TreeId(2))));
        Assert.That(trees.Trees.Select(tree => tree.Id), Is.EqualTo(new[] { first, second }));
    }

    [Test]
    public void ATreeAddedBeforeStart_IsBuiltAtStart()
    {
        SceneTrees trees = new SceneTrees();
        JournalRoot root = new JournalRoot();
        root.Add(Slot.Children, new Probe("p"));
        trees.Add(root);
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
        trees.Add(adder);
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
        trees.Add(new TreeTicker("one", shared));
        trees.Add(new TreeTicker("two", shared));
        trees.Start();
        trees.Tick(0, InputFrame.Empty);
        Assert.That(shared, Is.EqualTo(new[] { "one.tick", "one.ping", "two.tick", "two.ping" }));
    }

    [Test]
    public void Add_RefusesARootAlreadyAdded()
    {
        SceneTrees trees = new SceneTrees();
        Node2D root = new Node2D();
        trees.Add(root);
        Assert.That(() => trees.Add(root), Throws.ArgumentException.With.Message.Contains("already"));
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
        SceneTree tree = new SceneTree(Trees.Fresh(), reader);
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
        Assert.That(() => new SceneTree(Trees.Fresh(), new InputReader { ReadInReady = true }), Throws.InvalidOperationException.With.Message.Contains("outside a tick"));
        Assert.That(SimLockout.IsHeld, Is.False);
    }
}

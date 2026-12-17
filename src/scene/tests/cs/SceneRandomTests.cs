using System.Linq;
using Buckminster.Input;
using Buckminster.Scene;
using NUnit.Framework;

namespace Buckminster.Tests.SceneT;

// A tree's random stream: seeded where the tree is made, shared by its nodes, and tree state.
[TestFixture]
public class SceneRandomTests
{
    private static uint[] Expected(ulong seed, int count)
    {
        RngStream stream = new RngStream(seed);
        return Enumerable.Range(0, count).Select(_ => stream.NextUInt32()).ToArray();
    }

    private static void Ticks(SceneTree tree, int count)
    {
        for (int tick = 0; tick < count; ++tick)
        {
            tree.Tick(1.0 / 60, InputFrame.Empty);
        }
    }

    [Test]
    public void ATreesDraws_FollowItsSeed_FromReadyOn()
    {
        Dice dice = new Dice { RollInReady = true };
        SceneTree tree = new SceneTree(Trees.Fresh(), dice, 42);
        Ticks(tree, 2);
        Assert.That(dice.Rolls, Is.EqualTo(Expected(42, 3)));
    }

    [Test]
    public void SceneTreesAdd_SeedsEachTree()
    {
        SceneTrees trees = new SceneTrees();
        Dice first = new Dice();
        Dice second = new Dice();
        trees.Add(first, 7);
        trees.Start();
        trees.Add(second, 8);
        trees.Tick(1.0 / 60, InputFrame.Empty);
        Assert.That((first.Rolls.Single(), second.Rolls.Single()), Is.EqualTo((Expected(7, 1)[0], Expected(8, 1)[0])));
    }

    [Test]
    public void NodesOfATree_ShareOneStream()
    {
        Dice first = new Dice { Name = "first" };
        Dice second = new Dice { Name = "second" };
        first.Add(Slot.Children, second);
        SceneTree tree = new SceneTree(Trees.Fresh(), first, 5);
        Ticks(tree, 1);
        uint[] expected = Expected(5, 2);
        Assert.That((first.Rolls.Single(), second.Rolls.Single()), Is.EqualTo((expected[0], expected[1])));
    }

    [Test]
    public void AClone_AndARead_ContinueTheSequence()
    {
        Dice dice = new Dice();
        SceneTree tree = new SceneTree(Trees.Fresh(), dice, 11);
        Ticks(tree, 3);
        SceneTree clone = tree.Clone();
        SceneTree read = SceneTree.Read(tree.Write());
        Assert.That(clone.Checksum(), Is.EqualTo(tree.Checksum()));
        Assert.That(read.Checksum(), Is.EqualTo(tree.Checksum()));
        Ticks(tree, 2);
        Ticks(clone, 2);
        Ticks(read, 2);
        Assert.That(dice.Rolls, Is.EqualTo(Expected(11, 5)));
        Assert.That(((Dice)clone.Root!).Rolls, Is.EqualTo(dice.Rolls));
        Assert.That(((Dice)read.Root!).Rolls, Is.EqualTo(dice.Rolls));
    }

    // Trees alike but for their seeds checksum apart: the stream's state is recorded.
    [Test]
    public void TheStream_IsTreeState()
    {
        TreeId id = Trees.Fresh();
        SceneTree a = new SceneTree(id, new Dice(), 9);
        SceneTree b = new SceneTree(id, new Dice(), 9);
        SceneTree c = new SceneTree(id, new Dice(), 10);
        Assert.That(a.Checksum(), Is.EqualTo(b.Checksum()));
        Assert.That(c.Checksum(), Is.Not.EqualTo(a.Checksum()));
    }

    [Test]
    public void Random_OutsideSimCode_Throws()
    {
        Dice dice = new Dice();
        Assert.That(() => dice.RollNow(), Throws.InvalidOperationException.With.Message.Contains("outside its tree's sim code"));
        _ = new SceneTree(Trees.Fresh(), dice, 1);
        Assert.That(() => dice.RollNow(), Throws.InvalidOperationException.With.Message.Contains("outside its tree's sim code"));
    }
}

using System.Linq;
using Buckminster.Input;
using Buckminster.Scene;
using NUnit.Framework;

namespace Buckminster.Tests.SceneT;

// Connections made before a tree exists: drafts on the emitter, checked before anything changes and resolved to ids as the emitter's subtree enters its tree.
[TestFixture]
public class SceneDraftConnectionTests
{
    private static string[] Delivered(JournalRoot root)
    {
        return root.Journal.Where(entry => !entry.EndsWith(".entered") && !entry.EndsWith(".ready") && !entry.EndsWith(".tick")).ToArray();
    }

    [Test]
    public void DetachedToDetached_ResolvesAsTheSubtreeEnters_InTheOrderMade()
    {
        JournalRoot root = new JournalRoot { Name = "root" };
        Probe emitter = new Probe("emitter");
        Probe x = new Probe("x");
        Probe y = new Probe("y");
        root.Add(Slot.Children, emitter);
        root.Add(Slot.Children, x);
        root.Add(Slot.Children, y);
        emitter.Connect(Probe.Ping, y, nameof(Probe.OnPing));
        emitter.Connect(Probe.Ping, x, nameof(Probe.OnPing));
        SceneTree tree = new SceneTree(Trees.Fresh(), root, 0);
        Probe z = new Probe("z");
        root.Add(Slot.Children, z);
        emitter.Connect(Probe.Ping, z, nameof(Probe.OnPing));
        emitter.Emit(Probe.Ping);
        tree.Tick(0, InputFrame.Empty);
        Assert.That(Delivered(root), Is.EqualTo(new[] { "y.ping", "x.ping", "z.ping" }));
    }

    [Test]
    public void ADraftDeepInTheSubtree_ToAnotherBranch_Resolves()
    {
        JournalRoot root = new JournalRoot { Name = "root" };
        Probe left = new Probe("left");
        Probe right = new Probe("right");
        Probe deep = new Probe("deep");
        Probe target = new Probe("target");
        root.Add(Slot.Children, left);
        root.Add(Slot.Children, right);
        left.Add(Slot.Children, deep);
        right.Add(Slot.Children, target);
        deep.Connect(Probe.Ping, target, nameof(Probe.OnPing));
        SceneTree tree = new SceneTree(Trees.Fresh(), root, 0);
        deep.Emit(Probe.Ping);
        tree.Tick(0, InputFrame.Empty);
        Assert.That(Delivered(root), Is.EqualTo(new[] { "target.ping" }));
    }

    [Test]
    public void ADetachedEmitter_ToATargetInTheTree_ResolvesAtItsAdd()
    {
        (SceneTree tree, JournalRoot root) = Trees.Journaled();
        Probe target = new Probe("target");
        root.Add(Slot.Children, target);
        Probe emitter = new Probe("emitter");
        emitter.Connect(Probe.Ping, target, nameof(Probe.OnPing));
        root.Add(Slot.Children, emitter);
        emitter.Emit(Probe.Ping);
        tree.Tick(0, InputFrame.Empty);
        Assert.That(Delivered(root), Is.EqualTo(new[] { "target.ping" }));
    }

    [Test]
    public void ADetachedEmitter_IsStillCheckedAtConnect()
    {
        Receiver emitter = new Receiver();
        Receiver target = new Receiver();
        Assert.That(() => emitter.Connect(Receiver.Text, target, nameof(Receiver.OnInt)), Throws.InvalidOperationException.With.Message.Contains("Int32"));
        target.Destroy();
        Assert.That(() => emitter.Connect(Receiver.Bare, target, nameof(Receiver.OnBare)), Throws.InvalidOperationException);
    }

    [Test]
    public void ADraftDeepInTheAddedSubtree_ToANodeOfAnotherTree_RefusesNodeAdd_LeavingItUnlinked()
    {
        (SceneTree _, JournalRoot otherRoot) = Trees.Journaled();
        Probe elsewhere = new Probe("elsewhere");
        otherRoot.Add(Slot.Children, elsewhere);
        (SceneTree _, JournalRoot root) = Trees.Journaled();
        Probe branch = new Probe("branch");
        Probe deep = new Probe("deep");
        branch.Add(Slot.Children, deep);
        deep.Connect(Probe.Ping, elsewhere, nameof(Probe.OnPing));
        Assert.That(() => root.Add(Slot.Children, branch), Throws.InvalidOperationException.With.Message.Contains("elsewhere"));
        Assert.That((branch.Parent, branch.Tree, deep.Tree, root.Children(Slot.Children).Count), Is.EqualTo(((Node?)null, (SceneTree?)null, (SceneTree?)null, 0)));
    }

    [Test]
    public void SceneTreesAdd_BeforeStart_RefusesADraftIntoABuiltTree_AtOnce()
    {
        (SceneTree _, JournalRoot otherRoot) = Trees.Journaled();
        Probe elsewhere = new Probe("elsewhere");
        otherRoot.Add(Slot.Children, elsewhere);
        SceneTrees trees = new SceneTrees();
        JournalRoot root = new JournalRoot { Name = "root" };
        root.Connect(Probe.Ping, elsewhere, nameof(Probe.OnPing));
        Assert.That(() => trees.Add(root, 0), Throws.InvalidOperationException.With.Message.Contains("elsewhere"));
    }

    [Test]
    public void SceneTreesStart_RefusingOneTree_BuildsNone()
    {
        SceneTrees trees = new SceneTrees();
        JournalRoot good = new JournalRoot { Name = "good" };
        JournalRoot bad = new JournalRoot { Name = "bad" };
        Probe never = new Probe("never");
        bad.Connect(Probe.Ping, never, nameof(Probe.OnPing));
        trees.Add(good, 0);
        trees.Add(bad, 0);
        Assert.That(() => trees.Start(), Throws.InvalidOperationException.With.Message.Contains("never"));
        Assert.That((trees.Trees.Count, good.Tree), Is.EqualTo((0, (SceneTree?)null)));
    }

    [Test]
    public void ADraftToANodeNeverAdded_RefusesNodeAdd_LeavingTheChildUnlinked()
    {
        (SceneTree tree, JournalRoot root) = Trees.Journaled();
        Probe emitter = new Probe("emitter");
        emitter.Connect(Probe.Ping, new Probe("nowhere"), nameof(Probe.OnPing));
        Assert.That(() => root.Add(Slot.Children, emitter), Throws.InvalidOperationException.With.Message.Contains("nowhere"));
        Assert.That((emitter.Parent, emitter.Tree, root.Children(Slot.Children).Count), Is.EqualTo(((Node?)null, (SceneTree?)null, 0)));
    }

    [Test]
    public void ADraftToANodeOfAnotherTree_RefusesTheTree_LeavingTheRootReusable()
    {
        (SceneTree _, JournalRoot otherRoot) = Trees.Journaled();
        Probe elsewhere = new Probe("elsewhere");
        otherRoot.Add(Slot.Children, elsewhere);
        JournalRoot root = new JournalRoot { Name = "root" };
        root.Connect(Probe.Ping, elsewhere, nameof(Probe.OnPing));
        Assert.That(() => new SceneTree(Trees.Fresh(), root, 0), Throws.InvalidOperationException.With.Message.Contains("elsewhere"));
        Assert.That(root.Tree, Is.Null);
        Assert.That(root.Disconnect(Probe.Ping, elsewhere, nameof(Probe.OnPing)), Is.True, "the refused draft is still there to take back");
        Assert.That(() => new SceneTree(Trees.Fresh(), root, 0), Throws.Nothing);
    }

    [Test]
    public void ADraftToADestroyedNode_RefusesTheAdd()
    {
        (SceneTree _, JournalRoot root) = Trees.Journaled();
        Probe target = new Probe("target");
        root.Add(Slot.Children, target);
        Probe emitter = new Probe("emitter");
        emitter.Connect(Probe.Ping, target, nameof(Probe.OnPing));
        target.Destroy();
        // The destroyed target's slot goes to a newcomer, which the draft must never reach.
        root.Add(Slot.Children, new Probe("newcomer"));
        Assert.That(() => root.Add(Slot.Children, emitter), Throws.InvalidOperationException.With.Message.Contains("destroyed"));
        Assert.That(emitter.Parent, Is.Null);
    }

    [Test]
    public void SceneTreesAdd_LetsARootGrowUntilStart()
    {
        SceneTrees trees = new SceneTrees();
        JournalRoot root = new JournalRoot { Name = "root" };
        Probe late = new Probe("late");
        root.Connect(Probe.Ping, late, nameof(Probe.OnPing));
        trees.Add(root, 0);
        root.Add(Slot.Children, late);
        trees.Start();
        Assert.That(late.Tree, Is.Not.Null);
    }

    [Test]
    public void SceneTreesAdd_RefusesADraftIntoABuiltTree_AtOnce_UsingNoLineage()
    {
        SceneTrees trees = new SceneTrees();
        trees.Start();
        Probe built = new Probe("built");
        JournalRoot first = new JournalRoot { Name = "first" };
        first.Add(Slot.Children, built);
        trees.Add(first, 0);
        JournalRoot second = new JournalRoot { Name = "second" };
        second.Connect(Probe.Ping, built, nameof(Probe.OnPing));
        Assert.That(() => trees.Add(second, 0), Throws.InvalidOperationException.With.Message.Contains("built"));
        Assert.That(trees.Add(new JournalRoot(), 0), Is.EqualTo(new TreeId(2)), "the refused tree took no lineage id");
    }

    [Test]
    public void AHookBuildingAWiredChild_ResolvesAgainstTheEnteringSubtree()
    {
        JournalRoot root = new JournalRoot { Name = "root" };
        Probe target = new Probe("target");
        WiresAChildInEnteredTree builder = new WiresAChildInEnteredTree("builder") { Target = target };
        root.Add(Slot.Children, builder);
        root.Add(Slot.Children, target);
        SceneTree tree = new SceneTree(Trees.Fresh(), root, 0);
        tree.Tick(0, InputFrame.Empty);
        Assert.That(Delivered(root), Is.EqualTo(new[] { "target.ping" }));
    }

    [Test]
    public void AnEmitFromReady_ReachesADraftMadeConnection_AtTheNextDrain()
    {
        JournalRoot root = new JournalRoot { Name = "root" };
        PingsInReady emitter = new PingsInReady("emitter");
        Probe target = new Probe("target");
        root.Add(Slot.Children, emitter);
        root.Add(Slot.Children, target);
        emitter.Connect(Probe.Ping, target, nameof(Probe.OnPing));
        SceneTree tree = new SceneTree(Trees.Fresh(), root, 0);
        Assert.That(Delivered(root), Is.Empty, "a deferred delivery waits for a drain");
        tree.Tick(0, InputFrame.Empty);
        Assert.That(Delivered(root), Is.EqualTo(new[] { "target.ping" }));
    }

    [Test]
    public void DisconnectBeforeTheTree_TakesTheDraftBack()
    {
        JournalRoot root = new JournalRoot { Name = "root" };
        Probe x = new Probe("x");
        Probe y = new Probe("y");
        root.Add(Slot.Children, x);
        root.Add(Slot.Children, y);
        root.Connect(Probe.Ping, x, nameof(Probe.OnPing));
        root.Connect(Probe.Ping, y, nameof(Probe.OnPing));
        Assert.That(root.Disconnect(Probe.Ping, x, nameof(Probe.OnPing)), Is.True);
        Assert.That(root.Disconnect(Probe.Ping, x, nameof(Probe.OnPing)), Is.False);
        SceneTree tree = new SceneTree(Trees.Fresh(), root, 0);
        root.Emit(Probe.Ping);
        tree.Tick(0, InputFrame.Empty);
        Assert.That(Delivered(root), Is.EqualTo(new[] { "y.ping" }));
    }

    [Test]
    public void ADraftToItself_Works()
    {
        JournalRoot root = new JournalRoot { Name = "root" };
        Probe looped = new Probe("looped");
        root.Add(Slot.Children, looped);
        looped.Connect(Probe.Ping, looped, nameof(Probe.OnPing));
        SceneTree tree = new SceneTree(Trees.Fresh(), root, 0);
        looped.Emit(Probe.Ping);
        tree.Tick(0, InputFrame.Empty);
        Assert.That(Delivered(root), Is.EqualTo(new[] { "looped.ping" }));
    }

    [Test]
    public void ADestroyedDetachedEmitter_TakesItsDraftsWithIt()
    {
        JournalRoot root = new JournalRoot { Name = "root" };
        Probe doomed = new Probe("doomed");
        Probe target = new Probe("target");
        root.Add(Slot.Children, doomed);
        root.Add(Slot.Children, target);
        doomed.Connect(Probe.Ping, new Probe("nowhere"), nameof(Probe.OnPing));
        doomed.Destroy();
        Assert.That(() => new SceneTree(Trees.Fresh(), root, 0), Throws.Nothing, "the destroyed emitter's draft doesn't refuse the tree");
    }

    [Test]
    public void ATreeBuiltFromDrafts_ClonesAndRoundTrips()
    {
        JournalRoot root = new JournalRoot { Name = "root" };
        Probe emitter = new Probe("emitter");
        Probe target = new Probe("target");
        root.Add(Slot.Children, emitter);
        root.Add(Slot.Children, target);
        emitter.Connect(Probe.Ping, target, nameof(Probe.OnPing));
        SceneTree tree = new SceneTree(Trees.Fresh(), root, 0);
        SceneTree clone = tree.Clone();
        SceneTree read = SceneTree.Read(tree.Write());
        Assert.That((clone.Checksum(), read.Checksum()), Is.EqualTo((tree.Checksum(), tree.Checksum())));
        foreach (SceneTree copy in new[] { clone, read })
        {
            JournalRoot copyRoot = (JournalRoot)copy.Root!;
            copyRoot.Children(Slot.Children)[0].Emit(Probe.Ping);
            copy.Tick(0, InputFrame.Empty);
            Assert.That(Delivered(copyRoot), Is.EqualTo(new[] { "target.ping" }));
        }
    }
}

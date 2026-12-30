using System;
using System.Collections.Generic;
using System.Linq;
using Buckminster.Input;
using Buckminster.Scene;
using NUnit.Framework;

namespace Buckminster.Tests.SceneT;

[TestFixture]
public class SceneSlotTests
{
    [Test]
    public void Add_RefusesAnUnknownSlotAWrongTypeAndAFullOneSlot()
    {
        (SceneTree _, JournalRoot root) = Trees.Journaled();
        Paddle paddle = new Paddle();
        root.Add(Slot.Children, paddle);
        Assert.That(() => paddle.Add(Slot.Many("nope"), new Probe()), Throws.InvalidOperationException.With.Message.Contains("has no slot"));
        Assert.That(() => paddle.Add(Paddle.BodySlot, new Node2D()), Throws.InvalidOperationException.With.Message.Contains("accepts Probe"));
        Assert.That(() => paddle.Add(Paddle.BodySlot, new Probe()), Throws.InvalidOperationException.With.Message.Contains("is full"));
        paddle.Add(Paddle.WeaponSlot, new Node2D());
        Assert.That(() => paddle.Add(Paddle.WeaponSlot, new Node2D()), Throws.InvalidOperationException.With.Message.Contains("is full"));
        Assert.That(paddle.Children(Paddle.BodySlot), Has.Count.EqualTo(1));
    }

    [Test]
    public void Narrow_AcceptsOnlyTheNarrowerTypeAndWideningIsRefused()
    {
        ProbeShelf shelf = new ProbeShelf();
        shelf.Add(Slot.Children, new Probe());
        Assert.That(() => shelf.Add(Slot.Children, new Node2D()), Throws.InvalidOperationException.With.Message.Contains("accepts Probe"));
        Assert.That(() => new WideningShelf().Slots, Throws.InvalidOperationException.With.Message.Contains("widen"));
    }

    [Test]
    public void Slots_ANonSpatialKindRefusesSpatialChildrenAndSpatialSlots()
    {
        Group group = new Group();
        Assert.That(() => group.Add(Slot.Children, new Node2D()), Throws.InvalidOperationException.With.Message.Contains("space"));
        group.Add(Slot.Children, new Group());
        Assert.That(() => new SpatialSlotGroup().Slots, Throws.InvalidOperationException.With.Message.Contains("space"));
    }

    [Test]
    public void Add_RefusesAnAttachedNodeAndACycle()
    {
        (SceneTree _, JournalRoot root) = Trees.Journaled();
        Probe a = new Probe("a");
        root.Add(Slot.Children, a);
        Assert.That(() => root.Add(Slot.Children, a), Throws.InvalidOperationException.With.Message.Contains("already attached"));
        Probe fresh = new Probe("fresh");
        Probe inner = new Probe("inner");
        fresh.Add(Slot.Children, inner);
        Assert.That(() => inner.Add(Slot.Children, fresh), Throws.InvalidOperationException.With.Message.Contains("own subtree"));
    }

    [Test]
    public void Clone_KeepsRequiredChildrenOnce()
    {
        (SceneTree tree, JournalRoot root) = Trees.Journaled();
        root.Add(Slot.Children, new Paddle());
        SceneTree clone = tree.Clone();
        Paddle paddle = (Paddle)clone.Root!.Children(Slot.Children)[0];
        Assert.That(paddle.Children(Paddle.BodySlot), Has.Count.EqualTo(1));
        Assert.That(paddle.Child(Paddle.BodySlot)!.Parent, Is.SameAs(paddle));
        Assert.That(paddle.Child(Paddle.BodySlot)!.Tree, Is.SameAs(clone));
    }
}

[TestFixture]
public class SceneHandleTests
{
    [Test]
    public void Get_AStaleGenerationResolvesToNothing()
    {
        (SceneTree tree, JournalRoot root) = Trees.Journaled();
        Probe first = new Probe("first");
        root.Add(Slot.Children, first);
        Handle<Probe> stale = first.ToHandle();
        first.Destroy();
        Probe second = new Probe("second");
        root.Add(Slot.Children, second);
        Assert.That(second.Id.Index, Is.EqualTo(stale.Id.Index), "the freed slot is reused");
        using (tree.Activate())
        {
            Assert.That(stale.TryGet(), Is.Null);
            Assert.That(() => stale.Get(), Throws.InvalidOperationException.With.Message.Contains("destroyed node"));
            Assert.That(second.ToHandle().Get(), Is.SameAs(second));
        }
    }

    [Test]
    public void Get_ResolvesInTheActiveCloneOfItsLineage()
    {
        (SceneTree tree, JournalRoot root) = Trees.Journaled();
        Probe probe = new Probe("p");
        root.Add(Slot.Children, probe);
        Handle<Probe> handle = probe.ToHandle();
        SceneTree clone = tree.Clone();
        (SceneTree other, JournalRoot _) = Trees.Journaled();
        using (clone.Activate())
        {
            using (other.Activate())
            {
                Probe found = handle.Get();
                Assert.That(found, Is.Not.SameAs(probe));
                Assert.That(found.Tree, Is.SameAs(clone));
            }
        }
        using (tree.Activate())
        {
            Assert.That(handle.Get(), Is.SameAs(probe));
        }
    }

    [Test]
    public void Get_WithNoActiveCloneThrows()
    {
        (SceneTree _, JournalRoot root) = Trees.Journaled();
        Probe probe = new Probe("p");
        root.Add(Slot.Children, probe);
        Handle<Probe> handle = probe.ToHandle();
        Assert.That(() => handle.TryGet(), Throws.InvalidOperationException.With.Message.Contains("no clone"));
    }

    [Test]
    public void ToHandle_RefusesANeverAttachedNode()
    {
        Assert.That(() => new Probe().ToHandle(), Throws.InvalidOperationException.With.Message.Contains("never been attached"));
    }

    [Test]
    public void Handle_InStateClonesAndResolvesInTheClone()
    {
        (SceneTree tree, JournalRoot root) = Trees.Journaled();
        Probe probe = new Probe("p");
        Holder holder = new Holder();
        root.Add(Slot.Children, probe);
        root.Add(Slot.Children, holder);
        holder.Held = probe.ToHandle();
        SceneTree clone = tree.Clone();
        Holder cloned = (Holder)clone.Root!.Children(Slot.Children)[1];
        using (clone.Activate())
        {
            Assert.That(cloned.Held.Get().Tree, Is.SameAs(clone));
        }
    }
}

[TestFixture]
public class SceneOrderTests
{
    [Test]
    public void Tick_ByPriorityThenTreeOrder()
    {
        (SceneTree tree, JournalRoot root) = Trees.Journaled();
        Probe a = new Probe("a");
        Probe b = new Probe("b") { TickPriority = -1 };
        Probe c = new Probe("c");
        Probe d = new Probe("d") { TickPriority = -1 };
        root.Add(Slot.Children, a);
        a.Add(Slot.Children, b);
        root.Add(Slot.Children, c);
        c.Add(Slot.Children, d);
        root.Journal.Clear();
        tree.Tick(1, InputFrame.Empty);
        Assert.That(root.Journal, Is.EqualTo(new[] { "b.tick", "d.tick", "a.tick", "c.tick" }));
    }

    [Test]
    public void Tick_NodesAddedDuringATickStartNextTickAndDestroyedOnesStop()
    {
        (SceneTree tree, JournalRoot root) = Trees.Journaled();
        Probe killer = new Probe("killer") { DestroyOn = "tick", Victim = ProbeVictim.Self };
        Probe spawner = new SpawningProbe("spawner");
        root.Add(Slot.Children, spawner);
        root.Add(Slot.Children, killer);
        root.Journal.Clear();
        tree.Tick(1, InputFrame.Empty);
        Assert.That(root.Journal, Is.EqualTo(new[] { "spawner.tick", "spawned.entered", "spawned.ready", "killer.tick", "killer.exiting" }));
        root.Journal.Clear();
        tree.Tick(1, InputFrame.Empty);
        Assert.That(root.Journal, Is.EqualTo(new[] { "spawner.tick", "spawned.tick" }));
    }

    [Test]
    public void Signals_DrainInOrderAfterTheTickIncludingReEmits()
    {
        (SceneTree tree, JournalRoot root) = Trees.Journaled();
        Probe emitter = new Probe("emitter");
        Probe x = new Probe("x");
        Probe y = new Probe("y");
        root.Add(Slot.Children, emitter);
        root.Add(Slot.Children, x);
        root.Add(Slot.Children, y);
        emitter.Connect(Probe.Ping, x, nameof(Probe.OnPing));
        emitter.Connect(Probe.Ping, y, nameof(Probe.OnPing));
        emitter.Connect(Probe.Value, y, nameof(Probe.OnValue));
        x.Connect(Probe.Echo, x, nameof(Probe.OnEcho));
        emitter.Emit(Probe.Ping);
        emitter.Emit(Probe.Value, 7);
        x.Emit(Probe.Echo, 2);
        emitter.Emit(Probe.Ping);
        Assert.That(root.Journal.Where(entry => !entry.EndsWith(".entered") && !entry.EndsWith(".ready")), Is.Empty, "nothing is delivered at the emit");
        root.Journal.Clear();
        tree.Tick(0, InputFrame.Empty);
        List<string> delivered = root.Journal.Where(entry => !entry.EndsWith(".tick")).ToList();
        Assert.That(delivered, Is.EqualTo(new[] { "x.ping", "y.ping", "y.value7", "x.echo2", "x.ping", "y.ping", "x.echo1", "x.echo0" }));
    }

    [Test]
    public void Signals_ToADestroyedNodeDropAndItsConnectionsGo()
    {
        (SceneTree tree, JournalRoot root) = Trees.Journaled();
        Probe emitter = new Probe("emitter");
        Probe target = new Probe("target");
        root.Add(Slot.Children, emitter);
        root.Add(Slot.Children, target);
        emitter.Connect(Probe.Ping, target, nameof(Probe.OnPing));
        emitter.Emit(Probe.Ping);
        target.Destroy();
        root.Journal.Clear();
        tree.Tick(0, InputFrame.Empty);
        Assert.That(root.Journal, Does.Not.Contain("target.ping"));
        Assert.That(emitter.Disconnect(Probe.Ping, target, nameof(Probe.OnPing)), Is.False, "the connection went with its target");
    }

    [Test]
    public void Signals_ALoopIsCappedLoudly()
    {
        (SceneTree tree, JournalRoot root) = Trees.Journaled();
        Probe looper = new Probe("looper");
        root.Add(Slot.Children, looper);
        looper.Connect(Probe.Forever, looper, nameof(Probe.OnForever));
        looper.Emit(Probe.Forever);
        Assert.That(() => tree.Tick(0, InputFrame.Empty), Throws.InvalidOperationException.With.Message.Contains("loop"));
    }

    [Test]
    public void Connect_RefusesAHandlerThatCantTakeTheSignal()
    {
        (SceneTree _, JournalRoot root) = Trees.Journaled();
        Receiver r = new Receiver();
        root.Add(Slot.Children, r);
        Assert.That(() => r.Connect(Receiver.Bare, r, "NoSuchMethod"), Throws.InvalidOperationException.With.Message.Contains("no method"));
        Assert.That(() => r.Connect(Receiver.Bare, r, nameof(Receiver.Overloaded)), Throws.InvalidOperationException.With.Message.Contains("overloaded"));
        Assert.That(() => r.Connect(Receiver.Number, r, nameof(Receiver.TwoParameters)), Throws.InvalidOperationException.With.Message.Contains("one argument"));
        Assert.That(() => r.Connect(Receiver.Bare, r, nameof(Receiver.OnInt)), Throws.InvalidOperationException.With.Message.Contains("no argument"));
        Assert.That(() => r.Connect(Receiver.Text, r, nameof(Receiver.OnInt)), Throws.InvalidOperationException.With.Message.Contains("takes a Int32"));
        Assert.That(() => r.Connect(Receiver.Number, r, nameof(Receiver.OnBare)), Throws.Nothing, "a handler taking nothing ignores the argument");
    }

    [Test]
    public void Connect_RefusesATargetOutsideTheEmittersTree()
    {
        (SceneTree _, JournalRoot root) = Trees.Journaled();
        (SceneTree _, JournalRoot otherRoot) = Trees.Journaled();
        Receiver here = new Receiver();
        Receiver there = new Receiver();
        root.Add(Slot.Children, here);
        otherRoot.Add(Slot.Children, there);
        Assert.That(() => here.Connect(Receiver.Bare, there, nameof(Receiver.OnBare)), Throws.InvalidOperationException.With.Message.Contains("same tree"));
        Assert.That(() => here.Connect(Receiver.Bare, new Receiver(), nameof(Receiver.OnBare)), Throws.InvalidOperationException.With.Message.Contains("same tree"));
    }

    [Test]
    public void Emit_DeliversNullOnlyWhereTheParameterHoldsIt()
    {
        (SceneTree tree, JournalRoot root) = Trees.Journaled();
        Receiver r = new Receiver();
        root.Add(Slot.Children, r);
        r.Connect(Receiver.Text, r, nameof(Receiver.OnText));
        r.Emit(Receiver.Text, null!);
        tree.Tick(0, InputFrame.Empty);
        Assert.That(r.Got, Is.EqualTo(new[] { "textnull" }));
    }

    [Test]
    public void Drain_AThrowingHandlerDeliversNothingTwice()
    {
        (SceneTree tree, JournalRoot root) = Trees.Journaled();
        Receiver r = new Receiver();
        root.Add(Slot.Children, r);
        Signal fails = new Signal("fails");
        r.Connect(Receiver.Bare, r, nameof(Receiver.OnBare));
        r.Connect(fails, r, nameof(Receiver.OnThrow));
        r.Emit(Receiver.Bare);
        r.Emit(fails);
        r.Emit(Receiver.Bare);
        Assert.That(() => tree.Tick(0, InputFrame.Empty), Throws.TypeOf<ApplicationException>());
        Assert.That(r.Got, Is.EqualTo(new[] { "bare", "threw" }));
        tree.Tick(0, InputFrame.Empty);
        Assert.That(r.Got, Is.EqualTo(new[] { "bare", "threw", "bare" }), "what was left queued delivers next drain, once");
    }

    [Test]
    public void Signals_ANodeArgumentSavesAndClonesAsTheTreesOwnNode()
    {
        (SceneTree tree, JournalRoot root) = Trees.Journaled();
        Receiver r = new Receiver();
        root.Add(Slot.Children, r);
        r.Connect(Receiver.Pointer, r, nameof(Receiver.OnNode));
        r.Emit<Node>(Receiver.Pointer, root);
        SceneTree read = SceneTree.Read(tree.Write());
        SceneTree clone = tree.Clone();
        foreach (SceneTree copy in new[] { read, clone })
        {
            copy.Tick(0, InputFrame.Empty);
            Receiver copied = (Receiver)copy.Root!.Children(Slot.Children)[0];
            Assert.That(copied.LastNode, Is.SameAs(copy.Root));
        }
    }

    [Test]
    public void Signals_QueuedToADestroyedNodeDontStopASave()
    {
        (SceneTree tree, JournalRoot root) = Trees.Journaled();
        Receiver emitter = new Receiver();
        Receiver target = new Receiver();
        root.Add(Slot.Children, emitter);
        root.Add(Slot.Children, target);
        emitter.Connect(Receiver.Bare, target, nameof(Receiver.OnBare));
        emitter.Emit(Receiver.Bare);
        target.Destroy();
        Assert.That(() => tree.Write(), Throws.Nothing);
        Assert.That(() => tree.Checksum(), Throws.Nothing);
    }

    [Test]
    public void Clone_WithSignalsQueuedDeliversThemAlike()
    {
        (SceneTree tree, JournalRoot root) = Trees.Journaled();
        Receiver r = new Receiver();
        root.Add(Slot.Children, r);
        r.Connect(Receiver.Number, r, nameof(Receiver.OnInt));
        r.Emit(Receiver.Number, 4);
        r.Emit(Receiver.Number, 5);
        SceneTree clone = tree.Clone();
        tree.Tick(0, InputFrame.Empty);
        clone.Tick(0, InputFrame.Empty);
        Assert.That(((Receiver)clone.Root!.Children(Slot.Children)[0]).Got, Is.EqualTo(new[] { "int4", "int5" }));
        Assert.That(clone.Checksum(), Is.EqualTo(tree.Checksum()));
    }
}

// Adds a probe under the root on its first tick.
public class SpawningProbe : Probe
{
    public bool Spawned;

    public SpawningProbe()
    {
    }

    public SpawningProbe(string name) : base(name)
    {
    }

    protected override void Tick(double dt)
    {
        base.Tick(dt);
        if (!Spawned)
        {
            Spawned = true;
            Parent!.Add(Slot.Children, new Probe("spawned"));
        }
    }

    protected override void RecordState(Dec.Recorder recorder)
    {
        base.RecordState(recorder);
        recorder.Record(ref Spawned, "Spawned");
    }
}

[TestFixture]
public class SceneLifecycleTests
{
    [Test]
    public void Add_EntersTopDownThenReadiesBottomUp()
    {
        (SceneTree tree, JournalRoot root) = Trees.Journaled();
        Probe a = new Probe("a");
        Probe b = new Probe("b");
        Probe c = new Probe("c");
        a.Add(Slot.Children, b);
        a.Add(Slot.Children, c);
        Assert.That(root.Journal, Is.Empty, "building outside a tree runs no hooks");
        root.Add(Slot.Children, a);
        Assert.That(root.Journal, Is.EqualTo(new[] { "a.entered", "b.entered", "c.entered", "b.ready", "c.ready", "a.ready" }));
        Assert.That(b.Id.IsValid, Is.True);
        Assert.That(b.Tree, Is.SameAs(tree));
    }

    [Test]
    public void Clone_RunsNoHooks()
    {
        (SceneTree tree, JournalRoot root) = Trees.Journaled();
        root.Add(Slot.Children, new Probe("a"));
        int before = root.Journal.Count;
        SceneTree clone = tree.Clone();
        SceneTree read = SceneTree.Read(tree.Write());
        Assert.That(root.Journal, Has.Count.EqualTo(before));
        Assert.That(((JournalRoot)clone.Root!).Journal, Has.Count.EqualTo(before));
        Assert.That(((JournalRoot)read.Root!).Journal, Has.Count.EqualTo(before));
    }

    [Test]
    public void Move_KeepsIdsAndRunsNoHooks()
    {
        (SceneTree _, JournalRoot root) = Trees.Journaled();
        Probe a = new Probe("a");
        Probe b = new Probe("b");
        Probe c = new Probe("c");
        root.Add(Slot.Children, a);
        root.Add(Slot.Children, b);
        a.Add(Slot.Children, c);
        NodeId id = c.Id;
        root.Journal.Clear();
        c.Move(b, Slot.Children);
        Assert.That(c.Parent, Is.SameAs(b));
        Assert.That(c.Id, Is.EqualTo(id));
        Assert.That(a.Children(Slot.Children), Is.Empty);
        Assert.That(root.Journal, Is.Empty);
    }

    [Test]
    public void Move_RefusedAcrossTreesIntoItsOwnSubtreeAndForTheRoot()
    {
        (SceneTree _, JournalRoot root) = Trees.Journaled();
        (SceneTree _, JournalRoot otherRoot) = Trees.Journaled();
        Probe a = new Probe("a");
        Probe b = new Probe("b");
        root.Add(Slot.Children, a);
        a.Add(Slot.Children, b);
        Assert.That(() => a.Move(otherRoot, Slot.Children), Throws.InvalidOperationException.With.Message.Contains("isn't in its tree"));
        Assert.That(() => a.Move(b, Slot.Children), Throws.InvalidOperationException.With.Message.Contains("own subtree"));
        Assert.That(() => root.Move(a, Slot.Children), Throws.InvalidOperationException.With.Message.Contains("root"));
    }

    [Test]
    public void Destroy_RunsExitingBottomUpAndKillsTheSubtree()
    {
        (SceneTree _, JournalRoot root) = Trees.Journaled();
        Probe a = new Probe("a");
        Probe b = new Probe("b");
        Probe c = new Probe("c");
        root.Add(Slot.Children, a);
        a.Add(Slot.Children, b);
        a.Add(Slot.Children, c);
        root.Journal.Clear();
        a.Destroy();
        Assert.That(root.Journal, Is.EqualTo(new[] { "b.exiting", "c.exiting", "a.exiting" }));
        Assert.That(new[] { a, b, c }.All(node => node.IsDestroyed && node.Tree == null), Is.True);
        Assert.That(root.Children(Slot.Children), Is.Empty);
        Assert.That(() => a.Add(Slot.Children, new Probe()), Throws.InvalidOperationException.With.Message.Contains("destroyed"));
        Assert.DoesNotThrow(() => a.Destroy(), "destroying twice does nothing");
    }

    private static IEnumerable<TestCaseData> DestroyFromHooks()
    {
        foreach (string hook in new[] { "entered", "ready", "tick", "exiting" })
        {
            foreach (ProbeVictim victim in new[] { ProbeVictim.Self, ProbeVictim.Parent, ProbeVictim.Root })
            {
                yield return new TestCaseData(hook, victim).SetName($"Destroy_FromHook({hook},{victim})");
            }
        }
    }

    [TestCaseSource(nameof(DestroyFromHooks))]
    public void Destroy_FromAHookLeavesTheTreeConsistent(string hook, ProbeVictim victim)
    {
        (SceneTree tree, JournalRoot root) = Trees.Journaled();
        Probe parent = new Probe("parent");
        Probe child = new Probe("child") { DestroyOn = hook, Victim = victim };
        Probe sibling = new Probe("sibling");
        parent.Add(Slot.Children, child);
        parent.Add(Slot.Children, sibling);
        root.Add(Slot.Children, parent);
        tree.Tick(0, InputFrame.Empty);
        if (hook == "exiting")
        {
            parent.Destroy();
        }
        tree.Tick(0, InputFrame.Empty);
        Assert.That(child.IsDestroyed, Is.True);
        Node expectedGone = victim switch
        {
            ProbeVictim.Self => child,
            ProbeVictim.Parent => parent,
            _ => root,
        };
        Assert.That(expectedGone.IsDestroyed, Is.True);
        Assert.That(root.Journal.Count(entry => entry == "child.exiting"), Is.EqualTo(1), "ExitingTree runs once");
        Assert.That(root.Journal.Count(entry => entry == "child.ready"), Is.LessThanOrEqualTo(1), "Ready runs at most once");
        // Every live node is reachable from the root and resolves by its id; every dead one is out of the table.
        HashSet<Node> live = tree.Root == null ? new HashSet<Node>() : new HashSet<Node>(Reachable(tree.Root));
        foreach (Node node in new Node[] { root, parent, child, sibling })
        {
            Assert.That(node.IsDestroyed, Is.EqualTo(!live.Contains(node)), node.Name);
            Assert.That(node.Tree, node.IsDestroyed ? Is.Null : Is.SameAs(tree), node.Name);
        }
        Assert.That(tree.Clone().Checksum(), Is.EqualTo(tree.Checksum()), "the state still clones");
    }

    private static IEnumerable<Node> Reachable(Node node)
    {
        yield return node;
        foreach (SlotDeclaration slot in node.Slots)
        {
            foreach (Node child in node.Children(slot.Slot))
            {
                foreach (Node below in Reachable(child))
                {
                    yield return below;
                }
            }
        }
    }
}

[TestFixture]
public class SceneStateTests
{
    private static (SceneTree Tree, JournalRoot Root) Sample()
    {
        (SceneTree tree, JournalRoot root) = Trees.Journaled();
        Probe a = new Probe("a") { Position = new Vector2F(1, 2), Rotation = 0.5f };
        Probe b = new Probe("b") { Scale = new Vector2F(2, 3) };
        root.Add(Slot.Children, a);
        a.Add(Slot.Children, b);
        root.Add(Slot.Children, new Paddle());
        a.Connect(Probe.Ping, b, nameof(Probe.OnPing));
        b.SetAttachment(new Health { Points = 3 });
        return (tree, root);
    }

    [Test]
    public void Clone_ChecksumsEqualAndDivergesIndependently()
    {
        (SceneTree tree, JournalRoot root) = Sample();
        SceneTree clone = tree.Clone();
        Assert.That(clone.Checksum(), Is.EqualTo(tree.Checksum()));
        ulong before = tree.Checksum();
        tree.Tick(1, InputFrame.Empty);
        clone.Tick(1, InputFrame.Empty);
        Assert.That(clone.Checksum(), Is.EqualTo(tree.Checksum()), "the same tick from the same state");
        Assert.That(tree.Checksum(), Is.Not.EqualTo(before));
        ((Node2D)clone.Root!.Children(Slot.Children)[0]).Position = new Vector2F(9, 9);
        Assert.That(clone.Checksum(), Is.Not.EqualTo(tree.Checksum()));
        Assert.That(((Node2D)root.Children(Slot.Children)[0]).Position, Is.EqualTo(new Vector2F(1, 2)));
    }

    [Test]
    public void Write_RoundTripsTheState()
    {
        (SceneTree tree, JournalRoot _) = Sample();
        SceneTree read = SceneTree.Read(tree.Write());
        Assert.That(read.Checksum(), Is.EqualTo(tree.Checksum()));
        Assert.That(read.Id, Is.EqualTo(tree.Id));
    }

    [Test]
    public void Clone_RefusesStateReachingOutsideTheTree()
    {
        (SceneTree tree, JournalRoot root) = Trees.Journaled();
        (SceneTree _, JournalRoot otherRoot) = Trees.Journaled();
        Probe stranger = new Probe("stranger");
        otherRoot.Add(Slot.Children, stranger);
        Pointer pointer = new Pointer { Target = stranger };
        root.Add(Slot.Children, pointer);
        Assert.That(() => tree.Clone(), Throws.InvalidOperationException.With.Message.Contains("but in tree"));
        Assert.That(() => tree.Checksum(), Throws.InvalidOperationException.With.Message.Contains("but in tree"));
        pointer.Target = new Probe("never attached");
        Assert.That(() => tree.Clone(), Throws.InvalidOperationException.With.Message.Contains("in no tree"));
        Probe dead = new Probe("dead");
        root.Add(Slot.Children, dead);
        dead.Destroy();
        pointer.Target = dead;
        Assert.That(() => tree.Checksum(), Throws.InvalidOperationException.With.Message.Contains("but destroyed"));
        pointer.Target = root;
        Assert.That(() => tree.Clone(), Throws.Nothing);
    }

    [Test]
    public void Checksum_IgnoresTheOrderAttachmentsWereSetIn()
    {
        (SceneTree first, JournalRoot firstRoot) = Trees.Journaled();
        firstRoot.SetAttachment(new Health { Points = 1 });
        firstRoot.SetAttachment(new Enemy());
        SceneTree second = first.Clone();
        second.Root!.RemoveAttachment<Health>();
        second.Root.RemoveAttachment<Enemy>();
        second.Root.SetAttachment(new Enemy());
        second.Root.SetAttachment(new Health { Points = 1 });
        Assert.That(second.Checksum(), Is.EqualTo(first.Checksum()));
        Assert.That(firstRoot.GetAttachment<Health>().Points, Is.EqualTo(1));
        Assert.That(firstRoot.TryGetAttachment<Health>(), Is.Not.Null);
        Assert.That(() => firstRoot.SetAttachment<IAttachment>(new Health()), Throws.ArgumentException);
    }

    [Test]
    public void Checksum_RefusesNaN()
    {
        (SceneTree tree, JournalRoot root) = Trees.Journaled();
        root.Position = new Vector2F(float.NaN, 0);
        Assert.That(() => tree.Checksum(), Throws.InvalidOperationException.With.Message.Contains("checksummed"));
        Assert.That(() => tree.Clone(), Throws.Nothing, "a clone copies the bits faithfully");
    }

    // Deeper than Mono's interpreter, every web build's runtime, could record before Dec split deep records onto a shallow stack (it overflowed between 160 and 220 levels of Node2D, measured 2026-12-14): recording no longer recurses as deep as the tree (CLAUDE-scene.md "Depth").
    [Test]
    public void Record_ADeepTree()
    {
        (SceneTree tree, JournalRoot root) = Trees.Journaled();
        Node2D parent = root;
        for (int depth = 0; depth < 300; ++depth)
        {
            Node2D child = new Node2D();
            parent.Add(Slot.Children, child);
            parent = child;
        }
        Assert.That(tree.Clone().Checksum(), Is.EqualTo(tree.Checksum()));
        Assert.That(SceneTree.Read(tree.Write()).Checksum(), Is.EqualTo(tree.Checksum()));
    }
}

[TestFixture]
public class SceneTransformTests
{
    [Test]
    public void GlobalTransform_ComposesThroughSpatialAncestors()
    {
        Node2D outer = new Node2D { Position = new Vector2F(10, 0), Rotation = MathF.PI / 2, Scale = new Vector2F(2, 2) };
        Node2D inner = new Node2D { Position = new Vector2F(1, 0) };
        outer.Add(Slot.Children, inner);
        Vector2F point = inner.GlobalTransform.Apply(new Vector2F(1, 0));
        // (1,0) in inner is (2,0) in outer, which scales to (4,0), rotates to (0,4) and moves to (10,4).
        Assert.That(point.X, Is.EqualTo(10).Within(1e-4));
        Assert.That(point.Y, Is.EqualTo(4).Within(1e-4));
        Assert.That(outer.GlobalTransform, Is.EqualTo(outer.Transform));
    }
}

// Every field of the scene's own recorded types is state a clone, save or checksum must see, unless it's marked transient: a field left out of Record silently drops out of all three.
[TestFixture]
public class SceneRecordCoverageTests
{
    private static IEnumerable<Type> EngineKinds()
    {
        return typeof(Node).Assembly.GetTypes().Where(type => typeof(Node).IsAssignableFrom(type) && !type.IsAbstract).OrderBy(type => type.FullName, StringComparer.Ordinal);
    }

    // Every class the scene records, nodes and their internal records alike, which the tree's XML must name each field of.
    private static IEnumerable<Type> RecordedTypes()
    {
        return typeof(Node).Assembly.GetTypes().Where(type => typeof(Dec.IRecordable).IsAssignableFrom(type) && !type.IsInterface && !type.IsValueType).OrderBy(type => type.FullName, StringComparer.Ordinal);
    }

    private static readonly string[] notStateInTheBase = { "declared", "bySlot", "declaring" };

    private static IEnumerable<System.Reflection.FieldInfo> StateFields(Type type)
    {
        for (Type? level = type; level != null && level != typeof(object); level = level.BaseType)
        {
            foreach (System.Reflection.FieldInfo field in level.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly))
            {
                // The shared base knows nothing of SceneTransient, so what it works out from its children, and its reentrancy guard, are named here; anything else it grows must be recorded.
                bool notState = level == typeof(NodeBase<Node>) && notStateInTheBase.Contains(field.Name);
                if (!notState && field.GetCustomAttributes(typeof(SceneTransientAttribute), false).Length == 0)
                {
                    yield return field;
                }
            }
        }
    }

    // A tree holding the kind, under a Node2D root when it isn't one.
    private static (SceneTree Tree, Node Node) Holding(Type kind)
    {
        Node node = (Node)Activator.CreateInstance(kind)!;
        if (node is Node2D)
        {
            return (new SceneTree(Trees.Fresh(), node, 0), node);
        }
        Node2D root = new Node2D();
        root.Add(Slot.Children, node);
        return (new SceneTree(Trees.Fresh(), root, 0), node);
    }

    // A tree whose XML holds every recorded type: every engine kind, a connection, an overlap and a queued signal.
    private static string FullXml()
    {
        Node2D root = new Node2D();
        SceneTree tree = new SceneTree(Trees.Fresh(), root, 0);
        foreach (Type kind in EngineKinds())
        {
            Node node = (Node)Activator.CreateInstance(kind)!;
            if (node is Node2D)
            {
                root.Add(Slot.Children, node);
            }
            else
            {
                Group holder = new Group();
                root.Add(Slot.Children, new Node2D());
                ((Node2D)root.Children(Slot.Children)[^1]).Add(Slot.Children, holder);
                holder.Add(Slot.Children, node);
            }
        }
        // Two areas overlapping, ticked once, so the tree holds an overlap.
        root.Add(Slot.Children, new Area2D { Rect = new Rect2F(new Vector2F(0, 0), new Vector2F(1, 1)) });
        root.Add(Slot.Children, new Area2D { Rect = new Rect2F(new Vector2F(0, 0), new Vector2F(1, 1)) });
        tree.Tick(0, InputFrame.Empty);
        Receiver receiver = new Receiver();
        root.Add(Slot.Children, receiver);
        receiver.Connect(Receiver.Number, receiver, nameof(Receiver.OnInt));
        receiver.Emit(Receiver.Number, 1);
        return tree.Write();
    }

    [Test]
    public void EveryFieldIsRecordedUnderItsName()
    {
        string xml = FullXml();
        Assert.That(RecordedTypes(), Is.Not.Empty);
        foreach (Type type in RecordedTypes())
        {
            foreach (System.Reflection.FieldInfo field in StateFields(type))
            {
                Assert.That(System.Text.RegularExpressions.Regex.IsMatch(xml, $"<{field.Name}[ >/]"), Is.True, $"{type.Name}.{field.Name} isn't recorded under its own name");
            }
        }
    }

    [Test]
    public void EveryPlainFieldChangesTheChecksum()
    {
        foreach (Type kind in EngineKinds())
        {
            (SceneTree tree, Node node) = Holding(kind);
            foreach (System.Reflection.FieldInfo field in StateFields(kind))
            {
                object? original = field.GetValue(node);
                object? changed = field.FieldType == typeof(int) ? (int)original! + 1
                    : field.FieldType == typeof(float) ? (float)original! + 1
                    : field.FieldType == typeof(bool) ? !(bool)original!
                    : field.FieldType == typeof(string) ? (string)original! + "x"
                    : field.FieldType.IsEnum ? Enum.ToObject(field.FieldType, Convert.ToInt32(original) + 1)
                    : null;
                if (changed == null)
                {
                    continue;
                }
                ulong before = tree.Checksum();
                field.SetValue(node, changed);
                ulong after = tree.Checksum();
                field.SetValue(node, original);
                Assert.That(after, Is.Not.EqualTo(before), $"{kind.Name}.{field.Name} doesn't reach the checksum");
            }
        }
    }
}

[TestFixture]
public class SceneGuardTests
{
    private static IEnumerable<TestCaseData> Meddling()
    {
        yield return new TestCaseData(ExitAction.AddToParent).SetName("Destroy_RefusesAnAddToTheDyingSubtree");
        yield return new TestCaseData(ExitAction.MoveChildToRoot).SetName("Destroy_RefusesAMoveOutOfTheDyingSubtree");
        yield return new TestCaseData(ExitAction.MoveRootChildIn).SetName("Destroy_RefusesAMoveIntoTheDyingSubtree");
    }

    [TestCaseSource(nameof(Meddling))]
    public void Destroy_KeepsTheDyingSubtreeClosed(ExitAction action)
    {
        (SceneTree tree, JournalRoot root) = Trees.Journaled();
        Node2D parent = new Node2D();
        ExitMeddler meddler = new ExitMeddler { Action = action };
        Node2D grandchild = new Node2D();
        Node2D bystander = new Node2D();
        root.Add(Slot.Children, parent);
        parent.Add(Slot.Children, meddler);
        meddler.Add(Slot.Children, grandchild);
        root.Add(Slot.Children, bystander);
        parent.Destroy();
        Assert.That(meddler.Outcome, Does.Contain("being destroyed"));
        Assert.That(new Node[] { parent, meddler, grandchild }.All(node => node.IsDestroyed), Is.True);
        Assert.That(bystander.IsDestroyed, Is.False);
        Assert.That(root.Children(Slot.Children), Is.EqualTo(new Node[] { bystander }));
        Assert.That(() => tree.Write(), Throws.Nothing);
    }

    [Test]
    public void Destroy_CompletesWhenAHookThrows()
    {
        (SceneTree tree, JournalRoot root) = Trees.Journaled();
        Node2D parent = new Node2D();
        Probe sibling = new Probe("sibling");
        root.Add(Slot.Children, parent);
        parent.Add(Slot.Children, new ExitMeddler { Action = ExitAction.Throw });
        parent.Add(Slot.Children, sibling);
        Assert.That(() => parent.Destroy(), Throws.TypeOf<ApplicationException>());
        Assert.That(parent.IsDestroyed, Is.True);
        Assert.That(sibling.IsDestroyed, Is.True);
        Assert.That(root.Children(Slot.Children), Is.Empty);
        root.Add(Slot.Children, new Node2D());
        Assert.That(() => tree.Write(), Throws.Nothing);
    }

    [Test]
    public void Tree_RefusesToTickOrRecordFromInsideItself()
    {
        (SceneTree tree, JournalRoot root) = Trees.Journaled();
        Meddler meddler = new Meddler();
        root.Add(Slot.Children, meddler);
        tree.Tick(0, InputFrame.Empty);
        Assert.That(meddler.Outcomes, Has.Count.EqualTo(3));
        Assert.That(meddler.Outcomes, Has.All.Contains("from inside its own tick"));
    }

    [Test]
    public void Read_ThenTickingOnMatchesTickingOn()
    {
        (SceneTree tree, JournalRoot root) = Trees.Journaled();
        Probe doomed = new Probe("doomed");
        root.Add(Slot.Children, doomed);
        root.Add(Slot.Children, new SpawningProbe("spawner"));
        doomed.Destroy();
        SceneTree read = SceneTree.Read(tree.Write());
        foreach (SceneTree copy in new[] { tree, read })
        {
            copy.Tick(1, InputFrame.Empty);
            copy.Root!.Add(Slot.Children, new Probe("late"));
        }
        Assert.That(read.Checksum(), Is.EqualTo(tree.Checksum()));
        Node late = tree.Root!.Children(Slot.Children)[^1];
        Node readLate = read.Root!.Children(Slot.Children)[^1];
        Assert.That(readLate.Id, Is.EqualTo(late.Id), "the free list and generations carried over");
    }

    [Test]
    public void Handle_OfTheWrongKindThrows()
    {
        (SceneTree tree, JournalRoot root) = Trees.Journaled();
        Probe probe = new Probe();
        root.Add(Slot.Children, probe);
        Handle<Probe> handle = probe.ToHandle();
        probe.Destroy();
        Node2D other = new Node2D();
        root.Add(Slot.Children, other);
        using (tree.Activate())
        {
            Assert.That(handle.TryGet(), Is.Null, "a reused slot is a new generation");
        }
        Assert.That(other.Id.Index, Is.EqualTo(handle.Id.Index));
    }

    [Test]
    public void Add_DuringEnteredTreeEntersAndReadiesTheNewChildFirst()
    {
        (SceneTree _, JournalRoot root) = Trees.Journaled();
        AddingProbe x = new AddingProbe("x");
        Probe sibling = new Probe("sibling");
        Node2D group = new Node2D();
        group.Add(Slot.Children, x);
        group.Add(Slot.Children, sibling);
        root.Journal.Clear();
        root.Add(Slot.Children, group);
        Assert.That(root.Journal, Is.EqualTo(new[] { "x.entered", "added.entered", "added.ready", "sibling.entered", "x.ready", "sibling.ready" }));
    }

    [Test]
    public void Children_IsLive_SoDestroyingWhileWalkingItThrows()
    {
        (SceneTree _, JournalRoot root) = Trees.Journaled();
        IReadOnlyList<Node> children = root.Children(Slot.Children);
        root.Add(Slot.Children, new Probe("a"));
        root.Add(Slot.Children, new Probe("b"));
        Assert.That(children, Has.Count.EqualTo(2), "a view taken before the adds shows them");
        Assert.That(() =>
        {
            foreach (Node child in children)
            {
                child.Destroy();
            }
        }, Throws.InvalidOperationException);
        foreach (Node child in children.ToArray())
        {
            child.Destroy();
        }
        Assert.That(children, Is.Empty);
    }

    [Test]
    public void ReadingSlots_NeverChangesWhatTheTreeRecords()
    {
        (SceneTree tree, JournalRoot root) = Trees.Journaled();
        Paddle paddle = new Paddle();
        root.Add(Slot.Children, paddle);
        ulong before = tree.Checksum();
        string written = tree.Write();
        Assert.That(paddle.Child(Paddle.WeaponSlot), Is.Null);
        Assert.That(paddle.Children(Paddle.BodySlot)[0].AllChildren, Is.Empty);
        Assert.That(tree.Checksum(), Is.EqualTo(before));
        Assert.That(tree.Write(), Is.EqualTo(written));
    }

    // Paddle builds its body in its constructor, which Dec runs before recording puts the real one in its place.
    [Test]
    public void ChildrenOfACopy_AreItsOwn_AndTakeMore()
    {
        (SceneTree tree, JournalRoot root) = Trees.Journaled();
        Paddle paddle = new Paddle();
        root.Add(Slot.Children, paddle);
        foreach (SceneTree copy in new[] { tree.Clone(), SceneTree.Read(tree.Write()), tree.Clone().Clone() })
        {
            Paddle copied = (Paddle)copy.Root!.Children(Slot.Children)[0];
            Node body = copied.Children(Paddle.BodySlot).Single();
            Assert.That(body, Is.Not.SameAs(paddle.Children(Paddle.BodySlot)[0]));
            Assert.That((body.Parent, body.ParentSlot, body.Tree), Is.EqualTo(((Node?)copied, (Slot?)Paddle.BodySlot, (SceneTree?)copy)));
            Assert.That(copied.Slots.Select(slot => slot.Slot), Is.EqualTo(paddle.Slots.Select(slot => slot.Slot)));
            Node2D weapon = new Node2D();
            copied.Add(Paddle.WeaponSlot, weapon);
            Assert.That(copied.Child(Paddle.WeaponSlot), Is.SameAs(weapon));
            Assert.That(copied.AllChildren, Is.EqualTo(new[] { body, weapon }), "slots stay in the order they're declared");
        }
    }
}

// Tries, from its tick, to tick, clone and write its own tree.
public class Meddler : Node2D
{
    public List<string> Outcomes = new List<string>();

    protected override void Tick(double dt)
    {
        foreach (Action attempt in new Action[] { () => Tree!.Tick(0, InputFrame.Empty), () => Tree!.Clone(), () => Tree!.Write() })
        {
            try
            {
                attempt();
                Outcomes.Add("allowed");
            }
            catch (InvalidOperationException exception)
            {
                Outcomes.Add(exception.Message);
            }
        }
    }

    protected override void RecordState(Dec.Recorder recorder)
    {
        base.RecordState(recorder);
        recorder.Record(ref Outcomes, "Outcomes");
    }
}

// Adds a probe under itself as it enters the tree.
public class AddingProbe : Probe
{
    public AddingProbe()
    {
    }

    public AddingProbe(string name) : base(name)
    {
    }

    protected override void EnteredTree()
    {
        base.EnteredTree();
        Add(Slot.Children, new Probe("added"));
    }
}

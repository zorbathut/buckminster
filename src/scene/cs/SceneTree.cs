using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Buckminster.Input;

namespace Buckminster.Scene;

/// <summary>A tree of nodes that is an environment: the unit that ticks, clones, saves and checksums. Its state is its nodes and what they record, its node table, its signal queue and its random stream (<see cref="Node.Random"/>); other state with no node home (a score) lives on its root's kind. A clone keeps the tree's <see cref="Id"/>, so handles resolve in whichever clone is active.</summary>
public sealed class SceneTree : Dec.IRecordable
{
    // The trees activated on this thread, innermost last: handles resolve against the innermost of their lineage. Pushed and popped within one call (Activate's scope, a tick, a hook), never carried from one top-level call into the next.
    [ThreadStatic]
    private static List<SceneTree>? active;

    // Deliveries one drain may make before it's called a loop.
    private const int DrainCap = 100_000;

    private TreeId id;
    private Node? root;
    // The node table: a node's id is its index here plus the index's generation. Freed indexes are reused last-freed first.
    private List<Node?>? table;
    private List<uint> generations = new List<uint>();
    private List<int> free = new List<int>();
    private List<PendingSignal> queue = new List<PendingSignal>();
    private long ticks;
    // The pairs of areas overlapping as of the last Areas phase, each ordered by tree order then, the pairs in the order they began.
    private List<AreaOverlap> overlaps = new List<AreaOverlap>();
    // Recorded as its state (RecordState).
    private RngStream random = new RngStream(0);
    // The input of the tick running now, null outside one.
    [SceneTransient]
    private InputFrame? input;
    // How many ticks, hooks and drains of this tree are running; zero between calls. A tree is recorded and ticked only at zero.
    [SceneTransient]
    private int busy;

    static SceneTree()
    {
        SceneDec.SetUp();
    }

    // For Dec, which builds a tree it reads or clones and then records into it.
    private SceneTree()
    {
    }

    /// <summary>A tree of lineage <paramref name="id"/> rooted at <paramref name="root"/>, a node never attached before, whose subtree enters the tree now, with its random stream (<see cref="Node.Random"/>) seeded by <paramref name="seed"/>.</summary>
    public SceneTree(TreeId id, Node root, ulong seed)
    {
        if (!id.IsValid)
        {
            throw new ArgumentException("a tree needs a valid id", nameof(id));
        }
        if (root.Tree != null || root.Parent != null || root.IsDestroyed)
        {
            throw new ArgumentException($"{root.Describe()} is already attached or destroyed; a tree's root is a new node", nameof(root));
        }
        Node.CheckDrafts(root, null);
        this.id = id;
        random = new RngStream(seed);
        table = new List<Node?>();
        this.root = root;
        Attach(root);
    }

    /// <summary>The tree's lineage, shared by its clones.</summary>
    public TreeId Id
    {
        get
        {
            return id;
        }
    }

    /// <summary>The root node, or null once it's destroyed.</summary>
    public Node? Root
    {
        get
        {
            return root;
        }
    }

    /// <summary>How many times the tree has ticked.</summary>
    public long Ticks
    {
        get
        {
            return ticks;
        }
    }

    /// <summary>Makes this tree the one its lineage's handles resolve in on this thread until the scope is disposed. Ticks and hooks activate their tree themselves.</summary>
    public ActiveScope Activate()
    {
        active ??= new List<SceneTree>();
        active.Add(this);
        return new ActiveScope(this, active.Count);
    }

    /// <summary>Ticks the tree once with <paramref name="frame"/> as its input (<see cref="Node.Input"/>), in phases, each followed by delivering the signals it queued: every node in it ticks, by <see cref="Node.TickPriority"/> then tree order, from the list of nodes as the tick starts (a node added during the tick starts next tick; a node destroyed during it doesn't tick again); then the areas' overlaps update (<see cref="Area2D"/>). Sim code runs throughout, so the live-input services refuse (<see cref="SimLockout"/>).</summary>
    public void Tick(double dt, InputFrame frame)
    {
        RefuseBusy("tick");
        using ActiveScope scope = Activate();
        using Busy work = new Busy(this);
        input = frame;
        try
        {
            TickPhases(dt);
        }
        finally
        {
            input = null;
        }
    }

    private void TickPhases(double dt)
    {
        ++ticks;
        List<Node> order = root == null ? new List<Node>() : root.PreOrder();
        List<(Node Node, int Index)> ranked = new List<(Node, int)>(order.Count);
        for (int index = 0; index < order.Count; ++index)
        {
            ranked.Add((order[index], index));
        }
        ranked.Sort((a, b) =>
        {
            int byPriority = a.Node.TickPriority.CompareTo(b.Node.TickPriority);
            return byPriority != 0 ? byPriority : a.Index.CompareTo(b.Index);
        });
        foreach ((Node node, int _) in ranked)
        {
            if (node.Tree == this && node.IsReady)
            {
                node.RunTick(dt);
            }
        }
        DrainSignals();
        UpdateAreas();
        DrainSignals();
    }

    /// <summary>A copy of the tree, sharing nothing with it, with the same lineage. Throws when the tree's state reaches outside it.</summary>
    public SceneTree Clone()
    {
        RefuseBusy("clone");
        return Dec.Recorder.Clone(this, new SceneRecording(this, SceneRecording.Use.Clone));
    }

    /// <summary>A checksum of the tree's state, equal for equal state. Throws when the state reaches outside the tree, or an engine kind holds a NaN.</summary>
    public ulong Checksum()
    {
        RefuseBusy("checksum");
        return Dec.Recorder.Checksum(this, new SceneRecording(this, SceneRecording.Use.Checksum));
    }

    /// <summary>The tree's state as Dec XML. A save holding recorded delegates or coroutines loads only in the build that wrote it.</summary>
    public string Write()
    {
        RefuseBusy("write");
        return Dec.Recorder.Write(this, false, new SceneRecording(this, SceneRecording.Use.Write));
    }

    /// <summary>A tree read back from <see cref="Write"/>'s XML. No hooks run: the state is complete.</summary>
    public static SceneTree Read(string xml)
    {
        return Dec.Recorder.Read<SceneTree>(xml, "scene", new SceneRecording(null, SceneRecording.Use.Read));
    }

    void Dec.IRecordable.Record(Dec.Recorder recorder)
    {
        if (recorder.Mode == Dec.Recorder.Direction.Write && recorder.UserSettings is SceneRecording recording && recording.Tree != this)
        {
            throw new InvalidOperationException($"{this} is reachable from {recording.Tree}: a tree's state may not reference another tree (use a handle)");
        }
        recorder.Record(ref id, "id");
        recorder.Shared().Record(ref root, "root");
        recorder.Shared().Record(ref table, "table");
        recorder.Record(ref generations, "generations");
        recorder.Record(ref free, "free");
        recorder.Record(ref queue, "queue");
        recorder.Record(ref ticks, "ticks");
        recorder.Record(ref overlaps, "overlaps");
        ulong randomState = random.State;
        recorder.Record(ref randomState, "random");
        if (recorder.Mode == Dec.Recorder.Direction.Read)
        {
            random = RngStream.FromState(randomState);
        }
    }

    public override string ToString()
    {
        return id.ToString();
    }

    // The node an id names in this tree, or null when it's dead.
    internal Node? Lookup(NodeId node)
    {
        int index = node.Index;
        if (index < 0 || index >= table!.Count || generations[index] != node.Generation)
        {
            return null;
        }
        return table[index];
    }

    // Whether the tree is in a tick, hook or drain: running its sim code.
    internal bool IsBusy
    {
        get
        {
            return busy > 0;
        }
    }

    // The tree's random stream, which its nodes draw from.
    internal RngStream Random
    {
        get
        {
            return random;
        }
    }

    // The input of the tick running now, which hooks and handlers it runs read too.
    internal InputFrame? TickInput
    {
        get
        {
            return input;
        }
    }

    internal static SceneTree ActiveOf(TreeId lineage)
    {
        if (active != null)
        {
            for (int index = active.Count - 1; index >= 0; --index)
            {
                if (active[index].id == lineage)
                {
                    return active[index];
                }
            }
        }
        throw new InvalidOperationException($"no clone of {lineage} is active on this thread; resolve handles inside a tick or hook, or under SceneTree.Activate");
    }

    // Gives a newly added subtree its ids, then runs EnteredTree top-down and Ready bottom-up, skipping any node a hook destroyed.
    internal void Attach(Node subtree)
    {
        List<Node> order = subtree.PreOrder();
        foreach (Node node in order)
        {
            node.SetTree(this);
            node.SetId(Allocate(node));
        }
        // Before any hook, so a hook's Emit reaches them.
        foreach (Node node in order)
        {
            node.ResolveDrafts();
        }
        using ActiveScope scope = Activate();
        using Busy work = new Busy(this);
        foreach (Node node in order)
        {
            if (node.Tree == this)
            {
                node.RunEnteredTree();
            }
        }
        foreach (Node node in PostOrder(subtree))
        {
            if (node.Tree == this && !node.IsReady)
            {
                node.RunReady();
            }
        }
    }

    // Destroys a subtree: ExitingTree bottom-up, then the subtree leaves its parent and its ids die. The whole subtree is marked first, so no hook can add to it or move nodes in or out, and the destruction completes even when a hook throws. A hook may destroy more, inside or outside the subtree; whatever it destroyed first is skipped here.
    internal void Detach(Node subtree)
    {
        List<Node> order = subtree.PreOrder();
        foreach (Node node in order)
        {
            node.MarkExiting();
        }
        try
        {
            using ActiveScope scope = Activate();
            using Busy work = new Busy(this);
            foreach (Node node in PostOrder(subtree))
            {
                if (node.Tree == this)
                {
                    node.RunExitingTree();
                }
            }
        }
        finally
        {
            // Unless a hook destroyed an ancestor, which took this subtree with it.
            if (subtree.Tree == this)
            {
                if (subtree == root)
                {
                    root = null;
                }
                else
                {
                    subtree.Parent!.Unlink(subtree);
                }
                foreach (Node node in order)
                {
                    if (node.Tree == this)
                    {
                        Release(node.Id);
                        node.MarkDestroyed();
                    }
                }
            }
        }
    }

    internal void Enqueue(NodeId target, string method, object? argument)
    {
        queue.Add(new PendingSignal { Target = target, Method = method, Argument = argument });
    }

    // Delivers queued signals first in, first out, including those the deliveries emit, until the queue is empty. A delivery to a node destroyed since the emit is dropped. What was delivered leaves the queue even when a handler throws, so a throw never delivers anything twice.
    internal void DrainSignals()
    {
        using ActiveScope scope = Activate();
        using Busy work = new Busy(this);
        int index = 0;
        int delivered = 0;
        try
        {
            for (; index < queue.Count; ++index)
            {
                PendingSignal pending = queue[index];
                Node? target = Lookup(pending.Target);
                if (target == null)
                {
                    // Expected: the target was destroyed after the emit.
                    continue;
                }
                if (++delivered > DrainCap)
                {
                    throw new InvalidOperationException($"{this} delivered {DrainCap} signals in one drain; a handler is re-emitting in a loop (next: {target.Describe()}.{pending.Method})");
                }
                MethodInfo handler = Connection.Handler(target.GetType(), pending.Method);
                object?[] arguments = handler.GetParameters().Length == 0 ? Array.Empty<object?>() : new[] { pending.Argument };
                try
                {
                    handler.Invoke(target, arguments);
                }
                catch (TargetInvocationException exception) when (exception.InnerException != null)
                {
                    ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
                }
            }
        }
        finally
        {
            queue.RemoveRange(0, Math.Min(index + 1, queue.Count));
        }
    }

    // The Areas phase: finds which areas overlap now, in tree order, and emits Exited for each pair that stopped (in the order the pairs began), then Entered for each that started, on both of its areas. A pair losing an area to destruction ends without a signal. Compares every pair, so it's quadratic in the tree's areas.
    private void UpdateAreas()
    {
        List<Area2D> areas = new List<Area2D>();
        if (root != null)
        {
            foreach (Node node in root.PreOrder())
            {
                if (node is Area2D area && node.IsReady)
                {
                    areas.Add(area);
                }
            }
        }
        List<Rect2F> rects = areas.ConvertAll(area => area.GlobalRect());
        List<AreaOverlap> now = new List<AreaOverlap>();
        for (int first = 0; first < areas.Count; ++first)
        {
            for (int second = first + 1; second < areas.Count; ++second)
            {
                if (Area2D.Overlap(rects[first], rects[second]))
                {
                    now.Add(new AreaOverlap { First = areas[first].Id, Second = areas[second].Id });
                }
            }
        }
        List<AreaOverlap> was = overlaps;
        List<AreaOverlap> kept = new List<AreaOverlap>();
        foreach (AreaOverlap pair in was)
        {
            if (now.Exists(other => other.Same(pair)))
            {
                kept.Add(pair);
            }
            else if (Lookup(pair.First) is Area2D first && Lookup(pair.Second) is Area2D second)
            {
                first.Emit(Area2D.Exited, second);
                second.Emit(Area2D.Exited, first);
            }
        }
        foreach (AreaOverlap pair in now)
        {
            if (!was.Exists(other => other.Same(pair)))
            {
                kept.Add(pair);
                Area2D first = (Area2D)Lookup(pair.First)!;
                Area2D second = (Area2D)Lookup(pair.Second)!;
                first.Emit(Area2D.Entered, second);
                second.Emit(Area2D.Entered, first);
            }
        }
        overlaps = kept;
    }

    private NodeId Allocate(Node node)
    {
        int index;
        if (free.Count > 0)
        {
            index = free[^1];
            free.RemoveAt(free.Count - 1);
            table![index] = node;
        }
        else
        {
            index = table!.Count;
            table.Add(node);
            generations.Add(0);
        }
        return new NodeId(index, generations[index]);
    }

    private void Release(NodeId node)
    {
        table![node.Index] = null;
        ++generations[node.Index];
        free.Add(node.Index);
    }

    private static List<Node> PostOrder(Node subtree)
    {
        List<Node> nodes = new List<Node>();
        AppendPostOrder(subtree, nodes);
        return nodes;
    }

    private static void AppendPostOrder(Node node, List<Node> nodes)
    {
        foreach (Node child in node.DirectChildren())
        {
            AppendPostOrder(child, nodes);
        }
        nodes.Add(node);
    }

    private void RefuseBusy(string verb)
    {
        if (busy > 0)
        {
            throw new InvalidOperationException($"can't {verb} {this} from inside its own tick, hook or signal drain, where its state is partway through a change");
        }
    }

    // Counts a running tick, hook pass or drain for the length of a using, and holds the sim lockout for it.
    private sealed class Busy : IDisposable
    {
        private readonly SceneTree tree;
        private readonly SimLockout.Scope lockout;

        public Busy(SceneTree tree)
        {
            this.tree = tree;
            ++tree.busy;
            lockout = SimLockout.Enter();
        }

        public void Dispose()
        {
            lockout.Dispose();
            --tree.busy;
        }
    }

    /// <summary>The scope <see cref="Activate"/> returns; disposing it deactivates the tree. Activations nest, and each is disposed once, innermost first.</summary>
    public sealed class ActiveScope : IDisposable
    {
        private readonly SceneTree tree;
        private readonly int depth;
        private bool disposed;

        internal ActiveScope(SceneTree tree, int depth)
        {
            this.tree = tree;
            this.depth = depth;
        }

        public void Dispose()
        {
            if (disposed)
            {
                throw new InvalidOperationException($"{tree}'s activation was disposed twice");
            }
            if (active == null || active.Count != depth || active[^1] != tree)
            {
                throw new InvalidOperationException($"{tree}'s activation was disposed out of order; activations nest");
            }
            disposed = true;
            active.RemoveAt(active.Count - 1);
        }
    }
}

// A signal delivery waiting for the tree's next drain.
internal sealed class PendingSignal : Dec.IRecordable
{
    public NodeId Target;
    public string Method = "";
    // Shared, so a node passed as the argument records as a reference to the tree's own node.
    public object? Argument;

    public void Record(Dec.Recorder recorder)
    {
        recorder.Record(ref Target, "Target");
        recorder.Record(ref Method, "Method");
        recorder.Shared().Record(ref Argument, "Argument");
    }
}

// Two areas overlapping, each named by its id, the earlier in tree order first as the overlap began.
internal sealed class AreaOverlap : Dec.IRecordable
{
    public NodeId First;
    public NodeId Second;

    // The same two areas, whichever came first in tree order.
    public bool Same(AreaOverlap other)
    {
        return (First == other.First && Second == other.Second) || (First == other.Second && Second == other.First);
    }

    public void Record(Dec.Recorder recorder)
    {
        recorder.Record(ref First, "First");
        recorder.Record(ref Second, "Second");
    }
}

using System;
using System.Collections.Generic;
using Buckminster.Scene;

namespace Buckminster.Tests.SceneT;

// A root that keeps the tree's journal: what the probes beneath it saw, in order. State, so clones carry it.
public class JournalRoot : Node2D
{
    public List<string> Journal = new List<string>();

    protected override void RecordState(Dec.Recorder recorder)
    {
        base.RecordState(recorder);
        recorder.Record(ref Journal, "Journal");
    }
}

// Which node a probe destroys from one of its hooks.
public enum ProbeVictim
{
    None,
    Self,
    Parent,
    Root,
}

// A node that journals its hooks, ticks and signals into the root's journal, and can destroy a node from a hook.
public class Probe : Node2D
{
    public static readonly Signal Ping = new Signal("ping");
    public static readonly Signal<int> Value = new Signal<int>("value");
    public static readonly Signal<int> Echo = new Signal<int>("echo");
    public static readonly Signal Forever = new Signal("forever");

    public string DestroyOn = "";
    public ProbeVictim Victim;
    public int Ticks;

    public Probe()
    {
    }

    public Probe(string name)
    {
        Name = name;
    }

    private void Note(string what)
    {
        Node? top = this;
        while (top!.Parent != null)
        {
            top = top.Parent;
        }
        if (top is JournalRoot root)
        {
            root.Journal.Add($"{Name}.{what}");
        }
    }

    private void MaybeDestroy(string hook)
    {
        if (DestroyOn != hook)
        {
            return;
        }
        Node? victim = Victim switch
        {
            ProbeVictim.Self => this,
            ProbeVictim.Parent => Parent,
            ProbeVictim.Root => Tree!.Root,
            _ => null,
        };
        victim?.Destroy();
    }

    protected override void EnteredTree()
    {
        Note("entered");
        MaybeDestroy("entered");
    }

    protected override void Ready()
    {
        Note("ready");
        MaybeDestroy("ready");
    }

    protected override void ExitingTree()
    {
        Note("exiting");
        MaybeDestroy("exiting");
    }

    protected override void Tick(double dt)
    {
        ++Ticks;
        Note("tick");
        MaybeDestroy("tick");
    }

    public void OnPing()
    {
        Note("ping");
    }

    public void OnValue(int value)
    {
        Note($"value{value}");
    }

    public void OnEcho(int remaining)
    {
        Note($"echo{remaining}");
        if (remaining > 0)
        {
            Emit(Echo, remaining - 1);
        }
    }

    public void OnForever()
    {
        Emit(Forever);
    }

    protected override void RecordState(Dec.Recorder recorder)
    {
        base.RecordState(recorder);
        recorder.Record(ref DestroyOn, "DestroyOn");
        recorder.Record(ref Victim, "Victim");
        recorder.Record(ref Ticks, "Ticks");
    }
}

// A kind with a required child, built in its constructor, and a one-child slot.
public class Paddle : Node2D
{
    public static readonly Slot BodySlot = Slot.One("body");
    public static readonly Slot WeaponSlot = Slot.One("weapon");

    public Paddle()
    {
        Add(BodySlot, new Probe("body"));
    }

    protected override void DeclareSlots(SlotDeclarations<Node> slots)
    {
        base.DeclareSlots(slots);
        slots.Declare<Probe>(BodySlot);
        slots.Declare<Node2D>(WeaponSlot);
    }
}

// A kind narrowing its inherited children slot to probes.
public class ProbeShelf : Node2D
{
    protected override void DeclareSlots(SlotDeclarations<Node> slots)
    {
        base.DeclareSlots(slots);
        slots.Narrow<Probe>(Slot.Children);
    }
}

// A kind that tries to widen its inherited slot back out.
public class WideningShelf : ProbeShelf
{
    protected override void DeclareSlots(SlotDeclarations<Node> slots)
    {
        base.DeclareSlots(slots);
        slots.Narrow<Node2D>(Slot.Children);
    }
}

// What an ExitingTree tries to do to the tree around it.
public enum ExitAction
{
    AddToParent,
    MoveChildToRoot,
    MoveRootChildIn,
    Throw,
}

// A node that, as it's destroyed, tries to change the tree around the dying subtree.
public class ExitMeddler : Node2D
{
    public ExitAction Action;
    public string Outcome = "";

    protected override void ExitingTree()
    {
        Node top = this;
        while (top.Parent != null)
        {
            top = top.Parent;
        }
        try
        {
            switch (Action)
            {
                case ExitAction.AddToParent:
                    Parent!.Add(Slot.Children, new Node2D());
                    break;
                case ExitAction.MoveChildToRoot:
                    Children(Slot.Children)[0].Move(top, Slot.Children);
                    break;
                case ExitAction.MoveRootChildIn:
                    top.Children(Slot.Children)[^1].Move(this, Slot.Children);
                    break;
                case ExitAction.Throw:
                    throw new ApplicationException("exiting hook failed");
            }
            Outcome = "allowed";
        }
        catch (InvalidOperationException exception)
        {
            Outcome = exception.Message;
        }
    }

    protected override void RecordState(Dec.Recorder recorder)
    {
        base.RecordState(recorder);
        recorder.Record(ref Action, "Action");
        recorder.Record(ref Outcome, "Outcome");
    }
}

// Receivers for argument checks.
public class Receiver : Node2D
{
    public static readonly Signal<string> Text = new Signal<string>("text");
    public static readonly Signal<int> Number = new Signal<int>("number");
    public static readonly Signal<Node> Pointer = new Signal<Node>("pointer");
    public static readonly Signal Bare = new Signal("bare");
    public List<string> Got = new List<string>();
    public Node? LastNode;

    public void OnInt(int value)
    {
        Got.Add($"int{value}");
    }

    public void OnText(string? value)
    {
        Got.Add($"text{value ?? "null"}");
    }

    public void OnNode(Node value)
    {
        LastNode = value;
    }

    public void OnBare()
    {
        Got.Add("bare");
    }

    public void OnThrow()
    {
        Got.Add("threw");
        throw new ApplicationException("handler failed");
    }

    public void Overloaded()
    {
    }

    public void Overloaded(int value)
    {
        _ = value;
    }

    public void TwoParameters(int a, int b)
    {
        _ = (a, b);
    }

    protected override void RecordState(Dec.Recorder recorder)
    {
        base.RecordState(recorder);
        recorder.Record(ref Got, "Got");
        recorder.Shared().Record(ref LastNode, "LastNode");
    }
}

// A non-spatial kind that declares a spatial slot.
public class SpatialSlotGroup : Group
{
    protected override void DeclareSlots(SlotDeclarations<Node> slots)
    {
        base.DeclareSlots(slots);
        slots.Declare<Node2D>(Slot.Many("things"));
    }
}

public sealed class Health : IAttachment
{
    public int Points;

    public void Record(Dec.Recorder recorder)
    {
        recorder.Record(ref Points, "Points");
    }
}

public sealed class Enemy : IAttachment
{
    public void Record(Dec.Recorder recorder)
    {
    }
}

// A node holding a raw reference to a node, wherever it lives.
public class Pointer : Node2D
{
    public Node? Target;

    protected override void RecordState(Dec.Recorder recorder)
    {
        base.RecordState(recorder);
        recorder.Shared().Record(ref Target, "Target");
    }
}

// A node holding a handle.
public class Holder : Node2D
{
    public Handle<Probe> Held;

    protected override void RecordState(Dec.Recorder recorder)
    {
        base.RecordState(recorder);
        recorder.Record(ref Held, "Held");
    }
}

internal static class Trees
{
    private static uint next = 1000;

    // A fresh lineage per tree, so trees in one test never share one by accident.
    public static TreeId Fresh()
    {
        return new TreeId(System.Threading.Interlocked.Increment(ref next));
    }

    public static (SceneTree Tree, JournalRoot Root) Journaled()
    {
        JournalRoot root = new JournalRoot { Name = "root" };
        return (new SceneTree(Fresh(), root, 0), root);
    }
}

// Journals what a tick's input says about Space, in its tick and in a signal handler the tick's drain runs, and whether the sim lockout is held there; can read input in Ready, where there's none.
public class InputReader : Node2D
{
    public static readonly Signal Ping = new Signal("ping");
    public bool ReadInReady;
    public List<string> Seen = new List<string>();

    protected override void Ready()
    {
        Connect(Ping, this, nameof(OnPing));
        if (ReadInReady)
        {
            _ = Input;
        }
    }

    protected override void Tick(double dt)
    {
        Seen.Add($"tick pressed={Input.IsKeyPressed(Buckminster.Input.KeyCode.Space)} held={Input.IsKeyHeld(Buckminster.Input.KeyCode.Space)} locked={SimLockout.IsHeld}");
        Emit(Ping);
    }

    public void OnPing()
    {
        Seen.Add($"ping pressed={Input.IsKeyPressed(Buckminster.Input.KeyCode.Space)} locked={SimLockout.IsHeld}");
    }

    protected override void RecordState(Dec.Recorder recorder)
    {
        base.RecordState(recorder);
        recorder.Record(ref ReadInReady, "ReadInReady");
        recorder.Record(ref Seen, "Seen");
    }
}

// An area that journals its own overlaps into the root's journal as "<name>.<entered|exited>:<other>".
public class AreaWatcher : Area2D
{
    public AreaWatcher()
    {
    }

    public AreaWatcher(string name, float x, float width)
    {
        Name = name;
        Position = new Vector2F(x, 0);
        Rect = new Rect2F(new Vector2F(0, 0), new Vector2F(width, 1));
    }

    protected override void Ready()
    {
        Connect(Entered, this, nameof(OnEntered));
        Connect(Exited, this, nameof(OnExited));
    }

    public void OnEntered(Area2D other)
    {
        ((JournalRoot)Tree!.Root!).Journal.Add($"{Name}.entered:{other.Name}");
    }

    public void OnExited(Area2D other)
    {
        ((JournalRoot)Tree!.Root!).Journal.Add($"{Name}.exited:{other.Name}");
    }
}

// Ticks into a journal shared across trees, then pings itself, so the journal shows how trees' phases interleave; on its first tick it can add a tree. Test plumbing, not tree state: nothing here is recorded.
public class TreeTicker : Node2D
{
    public static readonly Signal Ping = new Signal("ping");
    public List<string> Shared = new List<string>();
    public SceneTrees? AddsTo;
    public Node? Adds;

    public TreeTicker()
    {
    }

    public TreeTicker(string name, List<string> shared)
    {
        Name = name;
        Shared = shared;
    }

    protected override void Ready()
    {
        Connect(Ping, this, nameof(OnPing));
    }

    protected override void Tick(double dt)
    {
        Shared.Add($"{Name}.tick");
        Emit(Ping);
        if (AddsTo != null && Adds != null)
        {
            AddsTo.Add(Adds, 0);
            Adds = null;
        }
    }

    public void OnPing()
    {
        Shared.Add($"{Name}.ping");
    }
}

// Rolls its tree's random stream once per tick, and once in Ready when asked, journaling the draws.
public class Dice : Node2D
{
    public bool RollInReady;
    public List<uint> Rolls = new List<uint>();

    protected override void Ready()
    {
        if (RollInReady)
        {
            Rolls.Add(Random.NextUInt32());
        }
    }

    protected override void Tick(double dt)
    {
        Rolls.Add(Random.NextUInt32());
    }

    public uint RollNow()
    {
        return Random.NextUInt32();
    }

    protected override void RecordState(Dec.Recorder recorder)
    {
        base.RecordState(recorder);
        recorder.Record(ref RollInReady, "RollInReady");
        recorder.Record(ref Rolls, "Rolls");
    }
}

// Emits Ping from its Ready, so a test sees whether connections made before the tree reach a hook's emit.
public class PingsInReady : Probe
{
    public PingsInReady(string name) : base(name)
    {
    }

    public PingsInReady()
    {
    }

    protected override void Ready()
    {
        base.Ready();
        Emit(Ping);
    }
}

// Builds a child in its EnteredTree, connected before it's added to a node of the subtree entering with this one.
public class WiresAChildInEnteredTree : Probe
{
    public Node? Target;

    public WiresAChildInEnteredTree(string name) : base(name)
    {
    }

    public WiresAChildInEnteredTree()
    {
    }

    protected override void EnteredTree()
    {
        base.EnteredTree();
        if (Target == null)
        {
            return;
        }
        Probe built = new Probe("built");
        built.Connect(Ping, Target, nameof(OnPing));
        Add(Slot.Children, built);
        built.Emit(Ping);
    }

    protected override void RecordState(Dec.Recorder recorder)
    {
        base.RecordState(recorder);
        recorder.Shared().Record(ref Target, "Target");
    }
}

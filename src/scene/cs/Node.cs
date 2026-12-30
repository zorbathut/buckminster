using System;
using System.Collections.Generic;
using System.Reflection;
using Buckminster.Input;

namespace Buckminster.Scene;

/// <summary>Data an attachment carries: a record on a node, one per exact type, which doesn't tick. A tag is an attachment with no fields.</summary>
public interface IAttachment : Dec.IRecordable
{
}

/// <summary>A node of a scene tree. Abstract: a tree is built from kinds (<see cref="Group"/>, <see cref="Node2D"/>, a game's own), each declaring the child slots it holds (<see cref="DeclareSlots"/>), and a script is a subclass of one. A kind records its own fields in <see cref="RecordState"/>.</summary>
/// <remarks>Create a node with its constructor, which sets defaults and may build the kind's required children with <see cref="Add"/>, then add it under a node in a tree: it gets its id there, <see cref="EnteredTree"/> runs top-down over the added subtree and <see cref="Ready"/> bottom-up, and it ticks from the tree's next tick. <see cref="Destroy"/> is immediate. A node is never removed but alive: <see cref="Move"/> reparents within a tree, and removing is destroying. See CLAUDE-scene.md.</remarks>
public abstract class Node : Dec.IRecordable
{
    private SceneTree? tree;
    private Node? parent;
    private string parentSlot = "";
    private NodeId id;
    private string name = "";
    private int tickPriority;
    private bool ready;
    private bool destroyed;
    private List<SlotChildren> slots = new List<SlotChildren>();
    private List<IAttachment> attachments = new List<IAttachment>();
    private List<Connection> connections = new List<Connection>();
    // Connections made while the node was in no tree, resolved into connections as it enters one; always empty in a tree, which recording enforces.
    private List<ConnectionDraft> drafts = new List<ConnectionDraft>();
    // Set on a whole subtree while Destroy runs over it, and the node destroyed before Destroy returns, so never set on a live node between calls.
    [SceneTransient]
    private bool exiting;
    // Whether ExitingTree has run, so a hook destroying its own subtree again doesn't run it twice. Same lifetime as exiting.
    [SceneTransient]
    private bool exited;

    /// <summary>A free-text label for debugging: not unique, not identity.</summary>
    public string Name
    {
        get
        {
            return name;
        }
        set
        {
            name = value;
        }
    }

    /// <summary>The tree the node is in, or null before its first attach and once destroyed.</summary>
    public SceneTree? Tree
    {
        get
        {
            return tree;
        }
    }

    /// <summary>The node it's a child of, or null for a tree's root and a node never added anywhere.</summary>
    public Node? Parent
    {
        get
        {
            return parent;
        }
    }

    /// <summary>The slot of its parent it sits in, or null without a parent.</summary>
    public Slot? ParentSlot
    {
        get
        {
            if (parent == null)
            {
                return null;
            }
            return parent.Declared(parent.Slots(), parentSlot).Slot;
        }
    }

    /// <summary>The node's id in its tree; invalid before its first attach.</summary>
    public NodeId Id
    {
        get
        {
            return id;
        }
    }

    /// <summary>Whether <see cref="Destroy"/> has run on it or an ancestor.</summary>
    public bool IsDestroyed
    {
        get
        {
            return destroyed;
        }
    }

    /// <summary>The node's place in its tree's tick: lower ticks first, and ties go in tree order (parent before children, slot order, then list order).</summary>
    public int TickPriority
    {
        get
        {
            return tickPriority;
        }
        set
        {
            tickPriority = value;
        }
    }

    /// <summary>The input of the tree tick running now: what sim code reads instead of a window's live input, the same in every hook and signal handler the tick runs. Throws outside a tick of the node's tree, Ready and the other hooks of a tree being built included.</summary>
    protected InputFrame Input
    {
        get
        {
            InputFrame? frame = tree?.TickInput;
            if (frame == null)
            {
                throw new InvalidOperationException($"{Describe()} read Input outside a tick of its tree: input is only the tick's, so read it in Tick or what a tick runs");
            }
            return frame;
        }
    }

    /// <summary>The tree's random stream: one per tree, seeded when the tree is made (<see cref="SceneTrees.Add"/>), and tree state, so a clone or a read continues the same sequence. Every node of the tree draws from the same stream, so a draw anywhere shifts every later one. Only sim code draws, so the draws come in the same order every run: it throws outside a tick, hook or signal delivery of the node's tree. Draw from it there and don't keep it, since a kept reference escapes that check.</summary>
    protected RngStream Random
    {
        get
        {
            if (tree == null || !tree.IsBusy)
            {
                throw new InvalidOperationException($"{Describe()} read Random outside its tree's sim code: the stream is the tree's sim state, so draw in Tick, a hook or a signal handler");
            }
            return tree.Random;
        }
    }

    /// <summary>Declares the kind's child slots, in the order its children tick and traverse. An override calls the base first, then declares or narrows slots.</summary>
    protected virtual void DeclareSlots(SlotDeclarations<Node> slots)
    {
    }

    /// <summary>Runs when the node enters a tree, parents before children. Children it adds here enter and ready at once, before the rest of the subtree it entered with.</summary>
    protected virtual void EnteredTree()
    {
    }

    /// <summary>Runs once in the node's life, after its whole added subtree entered the tree, children before parents.</summary>
    protected virtual void Ready()
    {
    }

    /// <summary>Runs as the node is destroyed, children before parents, while the subtree is still in the tree. Nothing can be added to, or moved into or out of, the dying subtree.</summary>
    protected virtual void ExitingTree()
    {
    }

    /// <summary>Runs once per tree tick, from the first tick that starts after the node entered the tree.</summary>
    protected virtual void Tick(double dt)
    {
    }

    /// <summary>Records the kind's own state; an override calls the base first. Every field that's state is recorded under its own name, or marked <see cref="SceneTransientAttribute"/>: a clone, save or checksum sees only what's recorded.</summary>
    protected virtual void RecordState(Dec.Recorder recorder)
    {
    }

    void Dec.IRecordable.Record(Dec.Recorder recorder)
    {
        if (recorder.UserSettings is SceneRecording recording && recorder.Mode == Dec.Recorder.Direction.Write && tree != recording.Tree)
        {
            throw new InvalidOperationException($"{Describe()} is reachable from {recording.Tree} but {(tree == null ? (destroyed ? "destroyed" : "in no tree") : $"in {tree}")}: a tree's state may reference only its own live nodes (use a handle across trees)");
        }
        if (recorder.Mode == Dec.Recorder.Direction.Write && drafts.Count > 0)
        {
            throw new InvalidOperationException($"{Describe()} is in a tree but holds a connection made before it entered, which entering should have resolved");
        }
        recorder.Shared().Record(ref tree, "tree");
        recorder.Shared().Record(ref parent, "parent");
        recorder.Record(ref parentSlot, "parentSlot");
        recorder.Record(ref id, "id");
        recorder.Record(ref name, "name");
        recorder.Record(ref tickPriority, "tickPriority");
        recorder.Record(ref ready, "ready");
        recorder.Record(ref destroyed, "destroyed");
        recorder.Record(ref slots, "slots");
        recorder.Record(ref attachments, "attachments");
        recorder.Record(ref connections, "connections");
        recorder.Record(ref drafts, "drafts");
        RecordState(recorder);
    }

    // --- Slots and children ---

    /// <summary>The kind's slots, as <see cref="DeclareSlots"/> declares them.</summary>
    public IReadOnlyList<SlotDeclaration> Slots()
    {
        SlotDeclarations<Node> declarations = new SlotDeclarations<Node>();
        DeclareSlots(declarations);
        foreach (SlotDeclaration declaration in declarations.All)
        {
            NodeSpace accepted = NodeSpaces.Of(declaration.Accepts);
            if (accepted != NodeSpace.None && accepted != Space)
            {
                throw new InvalidOperationException($"slot '{declaration.Slot}' accepts {declaration.Accepts.Name}, which is placed in {accepted} space, but its node is in {Space}: a child lives in its parent's space");
            }
        }
        return declarations.All;
    }

    /// <summary>A snapshot of the children in <paramref name="slot"/>, in order: destroying or adding children while walking it is safe.</summary>
    public IReadOnlyList<Node> Children(Slot slot)
    {
        Declared(Slots(), slot.Name);
        SlotChildren? stored = Stored(slot.Name);
        return stored == null ? Array.Empty<Node>() : stored.Nodes!.ToArray();
    }

    /// <summary>The child in the one-child slot <paramref name="slot"/>, or null when it's empty.</summary>
    public Node? Child(Slot slot)
    {
        if (Declared(Slots(), slot.Name).Slot.IsMany)
        {
            throw new InvalidOperationException($"slot '{slot}' of {Describe()} holds many children; read it with Children");
        }
        SlotChildren? stored = Stored(slot.Name);
        return stored == null || stored.Nodes!.Count == 0 ? null : stored.Nodes[0];
    }

    /// <summary>Adds a node that has never been attached, with its subtree, to <paramref name="slot"/>. In a tree, the subtree gets its ids and its hooks run; outside one (a kind building its required children) it's only linked.</summary>
    public void Add(Slot slot, Node child)
    {
        RefuseDestroyed("add to");
        RefuseExiting("add to");
        if (child.destroyed)
        {
            throw new InvalidOperationException($"{child.Describe()} is destroyed and can't be added");
        }
        if (child.parent != null || child.id.IsValid || child.tree != null)
        {
            throw new InvalidOperationException($"{child.Describe()} is already attached; Move reparents a node within its tree");
        }
        for (Node? ancestor = this; ancestor != null; ancestor = ancestor.parent)
        {
            if (ancestor == child)
            {
                throw new InvalidOperationException($"{child.Describe()} can't be added under itself");
            }
        }
        IReadOnlyList<SlotDeclaration> declared = Slots();
        Accept(declared, slot, child);
        if (tree != null)
        {
            // Before linking, so a refusal leaves the child as it was.
            CheckDrafts(child, tree);
        }
        Link(declared, slot, child);
        tree?.Attach(child);
    }

    /// <summary>Moves the node, with its subtree, to <paramref name="slot"/> of <paramref name="newParent"/> in the same tree. Ids are kept and no hooks run.</summary>
    public void Move(Node newParent, Slot slot)
    {
        RefuseDestroyed("move");
        RefuseExiting("move");
        newParent.RefuseExiting("move a node into");
        if (tree == null)
        {
            throw new InvalidOperationException($"{Describe()} isn't in a tree; Add attaches a new node");
        }
        if (newParent.tree != tree)
        {
            throw new InvalidOperationException($"{Describe()} can't move to {newParent.Describe()}, which isn't in its tree");
        }
        if (parent == null)
        {
            throw new InvalidOperationException($"{Describe()} is its tree's root and can't move");
        }
        for (Node? ancestor = newParent; ancestor != null; ancestor = ancestor.parent)
        {
            if (ancestor == this)
            {
                throw new InvalidOperationException($"{Describe()} can't move into its own subtree");
            }
        }
        IReadOnlyList<SlotDeclaration> declared = newParent.Slots();
        newParent.Accept(declared, slot, this);
        parent.Unlink(this);
        newParent.Link(declared, slot, this);
    }

    /// <summary>Destroys the node and its subtree now: <see cref="ExitingTree"/> runs bottom-up, then the subtree leaves its parent and its ids die, so handles, connections and queued signals naming it resolve to nothing. Destroying a destroyed node does nothing.</summary>
    public void Destroy()
    {
        if (destroyed)
        {
            // Expected: a hook destroying an ancestor that's already being destroyed, or a second destroy of the same node.
            return;
        }
        if (tree == null)
        {
            foreach (Node node in PreOrder())
            {
                node.destroyed = true;
            }
            parent?.Unlink(this);
            return;
        }
        tree.Detach(this);
    }

    // --- Attachments ---

    /// <summary>Sets the node's attachment of type <typeparamref name="T"/>, replacing any it had.</summary>
    public void SetAttachment<T>(T attachment) where T : class, IAttachment
    {
        if (attachment.GetType() != typeof(T))
        {
            throw new ArgumentException($"an attachment is stored under its exact type: pass it as {attachment.GetType().Name}, not {typeof(T).Name}", nameof(attachment));
        }
        int index = AttachmentIndex(typeof(T));
        if (index >= 0)
        {
            attachments[index] = attachment;
            return;
        }
        string key = AttachmentKey(typeof(T));
        int at = 0;
        while (at < attachments.Count && string.CompareOrdinal(AttachmentKey(attachments[at].GetType()), key) < 0)
        {
            ++at;
        }
        attachments.Insert(at, attachment);
    }

    /// <summary>The node's attachment of type <typeparamref name="T"/>; throws when it has none.</summary>
    public T GetAttachment<T>() where T : class, IAttachment
    {
        return TryGetAttachment<T>() ?? throw new InvalidOperationException($"{Describe()} has no {typeof(T).Name} attachment");
    }

    /// <summary>The node's attachment of type <typeparamref name="T"/>, or null.</summary>
    public T? TryGetAttachment<T>() where T : class, IAttachment
    {
        int index = AttachmentIndex(typeof(T));
        return index < 0 ? null : (T)attachments[index];
    }

    /// <summary>Removes the node's attachment of type <typeparamref name="T"/>; returns whether it had one.</summary>
    public bool RemoveAttachment<T>() where T : class, IAttachment
    {
        int index = AttachmentIndex(typeof(T));
        if (index < 0)
        {
            return false;
        }
        attachments.RemoveAt(index);
        return true;
    }

    /// <summary>The node's attachments, sorted by type name.</summary>
    public IReadOnlyList<IAttachment> Attachments
    {
        get
        {
            return attachments;
        }
    }

    // --- Signals ---

    /// <summary>Connects <paramref name="signal"/> to <paramref name="target"/>'s method <paramref name="method"/>, which takes no parameters. Either both nodes are in the same tree, or the emitter is in none yet (a tree being built): then the connection resolves as the emitter enters a tree, whose add refuses one whose target isn't entering with it or already alive in that tree (a tree added to SceneTrees before its Start is checked there). Connections deliver in the order they were made, and one to a destroyed node goes with it.</summary>
    public void Connect(Signal signal, Node target, string method)
    {
        ConnectChecked(signal.Name, false, null, target, method);
    }

    /// <summary>Connects <paramref name="signal"/> to <paramref name="target"/>'s method <paramref name="method"/>, which takes no parameters or one a <typeparamref name="T"/> can be passed as. Either both nodes are in the same tree, or the emitter is in none yet (a tree being built): then the connection resolves as the emitter enters a tree, whose add refuses one whose target isn't entering with it or already alive in that tree (a tree added to SceneTrees before its Start is checked there). Connections deliver in the order they were made, and one to a destroyed node goes with it.</summary>
    public void Connect<T>(Signal<T> signal, Node target, string method)
    {
        ConnectChecked(signal.Name, true, typeof(T), target, method);
    }

    /// <summary>Removes the connection of <paramref name="signal"/> to <paramref name="target"/>'s <paramref name="method"/>; returns whether there was one.</summary>
    public bool Disconnect(Signal signal, Node target, string method)
    {
        return DisconnectNamed(signal.Name, target, method);
    }

    /// <summary>Removes the connection of <paramref name="signal"/> to <paramref name="target"/>'s <paramref name="method"/>; returns whether there was one.</summary>
    public bool Disconnect<T>(Signal<T> signal, Node target, string method)
    {
        return DisconnectNamed(signal.Name, target, method);
    }

    /// <summary>Emits <paramref name="signal"/>: each connection's delivery is queued in the tree, and runs when the tree drains its signals after the current phase.</summary>
    public void Emit(Signal signal)
    {
        EmitNamed(signal.Name, false, null);
    }

    /// <summary>Emits <paramref name="signal"/> with <paramref name="argument"/>, which is recorded while the delivery waits: each connection's delivery is queued in the tree, and runs when the tree drains its signals after the current phase.</summary>
    public void Emit<T>(Signal<T> signal, T argument)
    {
        EmitNamed(signal.Name, true, argument);
    }

    // --- Internals the tree drives ---

    internal NodeSpace Space
    {
        get
        {
            return NodeSpaces.Of(GetType());
        }
    }

    internal void SetTree(SceneTree? value)
    {
        tree = value;
    }

    internal void SetId(NodeId value)
    {
        id = value;
    }

    internal bool IsReady
    {
        get
        {
            return ready;
        }
    }

    internal void MarkExiting()
    {
        exiting = true;
    }

    internal void RunEnteredTree()
    {
        EnteredTree();
    }

    internal void RunReady()
    {
        ready = true;
        Ready();
    }

    // Runs ExitingTree unless it already ran.
    internal void RunExitingTree()
    {
        if (exited)
        {
            return;
        }
        exited = true;
        ExitingTree();
    }

    internal void RunTick(double dt)
    {
        Tick(dt);
    }

    internal void MarkDestroyed()
    {
        destroyed = true;
        tree = null;
        id = default;
    }

    internal void Unlink(Node child)
    {
        foreach (SlotChildren stored in slots)
        {
            if (stored.Nodes!.Remove(child))
            {
                child.parent = null;
                child.parentSlot = "";
                return;
            }
        }
        throw new InvalidOperationException($"{child.Describe()} isn't a child of {Describe()}");
    }

    // Every child, in slot order then list order.
    internal IEnumerable<Node> DirectChildren()
    {
        foreach (SlotChildren stored in slots)
        {
            foreach (Node child in stored.Nodes!)
            {
                yield return child;
            }
        }
    }

    // The node and its subtree, parents first, in slot order then list order.
    internal List<Node> PreOrder()
    {
        List<Node> nodes = new List<Node>();
        AppendPreOrder(nodes);
        return nodes;
    }

    internal string Describe()
    {
        string label = name.Length > 0 ? $" '{name}'" : "";
        return $"{GetType().Name}{label}{(id.IsValid ? $" ({id})" : "")}";
    }

    private void AppendPreOrder(List<Node> nodes)
    {
        nodes.Add(this);
        foreach (SlotChildren stored in slots)
        {
            foreach (Node child in stored.Nodes!)
            {
                child.AppendPreOrder(nodes);
            }
        }
    }

    private void RefuseDestroyed(string verb)
    {
        if (destroyed)
        {
            throw new InvalidOperationException($"can't {verb} {Describe()}: it's destroyed");
        }
    }

    private void RefuseExiting(string verb)
    {
        if (exiting)
        {
            throw new InvalidOperationException($"can't {verb} {Describe()}: it's being destroyed");
        }
    }

    private SlotDeclaration Declared(IReadOnlyList<SlotDeclaration> declared, string slot)
    {
        foreach (SlotDeclaration declaration in declared)
        {
            if (declaration.Slot.Name == slot)
            {
                return declaration;
            }
        }
        throw new InvalidOperationException($"{Describe()} has no slot '{slot}'");
    }

    private SlotChildren? Stored(string slot)
    {
        foreach (SlotChildren stored in slots)
        {
            if (stored.Name == slot)
            {
                return stored;
            }
        }
        return null;
    }

    private void Accept(IReadOnlyList<SlotDeclaration> declared, Slot slot, Node child)
    {
        SlotDeclaration declaration = Declared(declared, slot.Name);
        if (!declaration.Accepts.IsInstanceOfType(child))
        {
            throw new InvalidOperationException($"slot '{slot}' of {Describe()} accepts {declaration.Accepts.Name}, and {child.Describe()} isn't one");
        }
        if (child.Space != NodeSpace.None && child.Space != Space)
        {
            throw new InvalidOperationException($"{child.Describe()} is placed in {child.Space} space and {Describe()} is in {Space}: a child lives in its parent's space");
        }
        if (!declaration.Slot.IsMany && Stored(slot.Name)?.Nodes!.Count > 0)
        {
            throw new InvalidOperationException($"slot '{slot}' of {Describe()} holds one child and is full");
        }
    }

    // Stores the child in its slot, keeping the stored slots in declaration order.
    private void Link(IReadOnlyList<SlotDeclaration> declared, Slot slot, Node child)
    {
        SlotChildren? stored = Stored(slot.Name);
        if (stored == null)
        {
            stored = SlotChildren.Empty(slot.Name);
            int at = 0;
            while (at < slots.Count && Rank(declared, slots[at].Name) < Rank(declared, slot.Name))
            {
                ++at;
            }
            slots.Insert(at, stored);
        }
        stored.Nodes!.Add(child);
        child.parent = this;
        child.parentSlot = slot.Name;
    }

    private int Rank(IReadOnlyList<SlotDeclaration> declared, string slot)
    {
        for (int index = 0; index < declared.Count; ++index)
        {
            if (declared[index].Slot.Name == slot)
            {
                return index;
            }
        }
        throw new InvalidOperationException($"{Describe()} holds children in slot '{slot}', which its kind no longer declares");
    }

    private void ConnectChecked(string signal, bool carries, Type? argument, Node target, string method)
    {
        RefuseDestroyed("connect");
        if (tree == null)
        {
            target.RefuseDestroyed("connect to");
            Connection.Check(target.GetType(), method, carries, argument);
            drafts.Add(new ConnectionDraft { Signal = signal, Target = target, Method = method });
            return;
        }
        if (target.tree != tree)
        {
            throw new InvalidOperationException($"{Describe()} can't connect to {target.Describe()}: an emitter in a tree connects only to a node in the same tree, so add the target first");
        }
        Connection.Check(target.GetType(), method, carries, argument);
        connections.Add(new Connection { Signal = signal, Target = target.id, Method = method });
    }

    // Refuses, before anything changes, a subtree entering the tree joining, or a new tree when that's null, whose drafts name a node that won't be in it then: one never added, destroyed, or in another tree. A draft's target must be in the subtree itself or already in joining.
    internal static void CheckDrafts(Node subtree, SceneTree? joining)
    {
        foreach (Node node in subtree.PreOrder())
        {
            foreach (ConnectionDraft draft in node.drafts)
            {
                Node target = draft.Target!;
                if (target.destroyed)
                {
                    throw new InvalidOperationException($"{node.Describe()} was connected to {target.Describe()}, which is destroyed; it can't enter a tree with that connection (Disconnect it)");
                }
                bool inJoining = joining != null && target.tree == joining;
                if (!inJoining && (target.tree != null || target.Top() != subtree))
                {
                    throw new InvalidOperationException($"{node.Describe()} was connected to {target.Describe()}, which {(target.tree != null ? $"is in another tree, {target.tree}" : "isn't entering the tree with it")}: add a connection's target with its emitter or before it");
                }
            }
        }
    }

    // What SceneTrees.Add can refuse of a root it builds later: a draft that can never become valid, its target destroyed or already in a tree (any tree is another one). A detached target may still be added under the root before Start, which checks the rest.
    internal static void CheckDraftsEarly(Node root)
    {
        foreach (Node node in root.PreOrder())
        {
            foreach (ConnectionDraft draft in node.drafts)
            {
                Node target = draft.Target!;
                if (target.destroyed || target.tree != null)
                {
                    throw new InvalidOperationException($"{node.Describe()} was connected to {target.Describe()}, which {(target.destroyed ? "is destroyed" : $"is in another tree, {target.tree}")}: its tree can't be built with that connection");
                }
            }
        }
    }

    // Turns the drafts into connections by the targets' ids, in the order they were made; the node and every target have ids by now (CheckDrafts saw to it).
    internal void ResolveDrafts()
    {
        foreach (ConnectionDraft draft in drafts)
        {
            connections.Add(new Connection { Signal = draft.Signal, Target = draft.Target!.id, Method = draft.Method });
        }
        drafts.Clear();
    }

    private Node Top()
    {
        Node top = this;
        while (top.parent != null)
        {
            top = top.parent;
        }
        return top;
    }

    private bool DisconnectNamed(string signal, Node target, string method)
    {
        if (tree == null)
        {
            int draftIndex = drafts.FindIndex(draft => draft.Signal == signal && draft.Target == target && draft.Method == method);
            if (draftIndex < 0)
            {
                return false;
            }
            drafts.RemoveAt(draftIndex);
            return true;
        }
        int index = connections.FindIndex(connection => connection.Signal == signal && connection.Target == target.id && connection.Method == method);
        if (index < 0)
        {
            return false;
        }
        connections.RemoveAt(index);
        return true;
    }

    private void EmitNamed(string signal, bool carries, object? argument)
    {
        RefuseDestroyed("emit from");
        SceneTree home = tree ?? throw new InvalidOperationException($"{Describe()} isn't in a tree, so it has no signal queue to emit into");
        // A connection whose target died goes now: the id's generation says so, and never names a later node.
        connections.RemoveAll(connection => home.Lookup(connection.Target) == null);
        foreach (Connection connection in connections)
        {
            if (connection.Signal == signal)
            {
                Node target = home.Lookup(connection.Target)!;
                Connection.Check(target.GetType(), connection.Method, carries, argument?.GetType());
                home.Enqueue(connection.Target, connection.Method, argument);
            }
        }
    }

    private int AttachmentIndex(Type type)
    {
        for (int index = 0; index < attachments.Count; ++index)
        {
            if (attachments[index].GetType() == type)
            {
                return index;
            }
        }
        return -1;
    }

    private static string AttachmentKey(Type type)
    {
        return type.FullName ?? type.Name;
    }
}

// A connection made before its emitter entered a tree, stored on the emitter: the target itself, which has no id yet (or an id in the tree the emitter will join), resolved into a Connection as the emitter enters. Never recorded non-empty (Node.Record refuses).
internal sealed class ConnectionDraft : Dec.IRecordable
{
    public string Signal = "";
    public Node? Target;
    public string Method = "";

    public void Record(Dec.Recorder recorder)
    {
        recorder.Record(ref Signal, "Signal");
        recorder.Shared().Record(ref Target, "Target");
        recorder.Record(ref Method, "Method");
    }
}

// A signal connection, stored on its emitter: the target's id in the emitter's tree and the name of the method that receives it.
internal sealed class Connection : Dec.IRecordable
{
    public string Signal = "";
    public NodeId Target;
    public string Method = "";

    public void Record(Dec.Recorder recorder)
    {
        recorder.Record(ref Signal, "Signal");
        recorder.Record(ref Target, "Target");
        recorder.Record(ref Method, "Method");
    }

    // The receiving method: an instance method of the target's type or a base, public or not, not overloaded, taking nothing or one parameter. A cache whose key determines its value.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(Type, string), MethodInfo> handlers = new System.Collections.Concurrent.ConcurrentDictionary<(Type, string), MethodInfo>();

    public static MethodInfo Handler(Type type, string method)
    {
        return handlers.GetOrAdd((type, method), key =>
        {
            for (Type? search = key.Item1; search != null; search = search.BaseType)
            {
                MethodInfo[] found = Array.FindAll(search.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly), candidate => candidate.Name == key.Item2);
                if (found.Length > 1)
                {
                    throw new InvalidOperationException($"{search.Name}.{key.Item2} is overloaded, so a connection naming it is ambiguous");
                }
                if (found.Length == 1)
                {
                    if (found[0].GetParameters().Length > 1 || found[0].IsGenericMethodDefinition)
                    {
                        throw new InvalidOperationException($"{key.Item1.Name}.{key.Item2} can't receive a signal: a receiver takes no parameters or the signal's one argument");
                    }
                    return found[0];
                }
            }
            throw new InvalidOperationException($"{key.Item1.Name} has no method {key.Item2} to receive a signal");
        });
    }

    // Refuses a handler that can't take what the signal carries. Without an argument (carries false) it must take nothing; with one, its parameter must hold the argument's type, or null when argument is null. A handler taking nothing ignores an argument.
    public static void Check(Type type, string method, bool carries, Type? argument)
    {
        ParameterInfo[] parameters = Handler(type, method).GetParameters();
        if (parameters.Length == 0)
        {
            return;
        }
        Type wanted = parameters[0].ParameterType;
        if (!carries)
        {
            throw new InvalidOperationException($"{type.Name}.{method} takes a {wanted.Name}, and the signal carries no argument");
        }
        bool fits = argument == null ? !wanted.IsValueType || Nullable.GetUnderlyingType(wanted) != null : wanted.IsAssignableFrom(argument);
        if (!fits)
        {
            throw new InvalidOperationException($"{type.Name}.{method} takes a {wanted.Name}, and the signal carries {(argument == null ? "null" : $"a {argument.Name}")}");
        }
    }
}

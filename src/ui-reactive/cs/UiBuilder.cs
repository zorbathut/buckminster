using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Buckminster.Ui;

/// <summary>A leaf the builder made this run (a label, a slider): takes modifiers (<see cref="UiModifiers"/>), and gives its node for reading. It lasts only for the run.</summary>
public readonly ref struct UiLeaf : IUiModifiable
{
    private readonly UiBuilder builder;
    private readonly UiTarget target;

    internal UiLeaf(UiBuilder builder, UiTarget target)
    {
        this.builder = builder;
        this.target = target;
    }

    /// <summary>The node, for reading, and for naming it to a later call (a popup's owner). Set the properties modifiers cover through modifiers, never on it; a property they don't cover, written here, stays as written.</summary>
    public UiNode Node
    {
        get
        {
            return target.Node;
        }
    }

    UiTarget IUiModifiable.Mark(UiModifier which)
    {
        return builder.Mark(target, which);
    }

    void IUiModifiable.ObserveSize(Action<SizeChange> handler)
    {
        builder.ObserveSize(target, handler);
    }
}

/// <summary>An open container's content, or a popup's: the calls made before it is disposed go inside <see cref="UiNode"/>. Open it with <c>using</c>. It takes modifiers (<see cref="UiModifiers"/>) for the container's node.</summary>
public readonly ref struct UiScope : IUiModifiable
{
    private readonly UiBuilder builder;
    private readonly int depth;
    private readonly UiTarget target;

    internal UiScope(UiBuilder builder, int depth, UiTarget target)
    {
        this.builder = builder;
        this.depth = depth;
        this.target = target;
    }

    /// <summary>The node of the widget that opened the scope, for reading; a composite's content may go into a node beneath it. Set the properties modifiers cover through modifiers, never on it; a property they don't cover, written here, stays as written.</summary>
    public UiNode Node
    {
        get
        {
            return target.Node;
        }
    }

    /// <summary>Closes the scope.</summary>
    public void Dispose()
    {
        builder.Close(depth);
    }

    UiTarget IUiModifiable.Mark(UiModifier which)
    {
        return builder.Mark(target, which);
    }

    void IUiModifiable.ObserveSize(Action<SizeChange> handler)
    {
        builder.ObserveSize(target, handler);
    }
}

/// <summary>A layer's content (<see cref="UiBuilder.Layer"/>): the calls made before it is disposed go inside the layer's root. Open it with <c>using</c>.</summary>
public readonly ref struct UiLayerScope
{
    private readonly UiBuilder builder;
    private readonly int depth;

    internal UiLayerScope(UiBuilder builder, int depth, UiNode node)
    {
        this.builder = builder;
        this.depth = depth;
        Node = node;
    }

    /// <summary>The layer's root, whose layout is the app's.</summary>
    public UiNode Node { get; }

    /// <summary>Closes the scope.</summary>
    public void Dispose()
    {
        builder.Close(depth);
    }
}

/// <summary>A keyed scope (<see cref="UiBuilder.Key{TKey}"/>). Open it with <c>using</c>.</summary>
public readonly ref struct UiKeyScope
{
    private readonly UiBuilder builder;
    private readonly int depth;

    internal UiKeyScope(UiBuilder builder, int depth)
    {
        this.builder = builder;
        this.depth = depth;
    }

    /// <summary>Closes the scope.</summary>
    public void Dispose()
    {
        builder.Close(depth);
    }
}

/// <summary>What build code builds with, given to the body of a <see cref="UiReactive"/> and of every component. Each call is matched to what the same call made last run by where it is: its scope (a component, a key, a container's content), and its place in the source (file and line, which the compiler fills in). So:
/// <list type="bullet">
/// <item>A call appearing or going under an <c>if</c> never disturbs its neighbours.</item>
/// <item>A call that runs more than once in one scope (in a loop, or a helper called twice) is an error: give each run a key (<c>using (ui.Key(item.Id))</c>), and make UI that's reused in several places a component (<see cref="Component{TArgs}"/>), not a helper method. Two builder calls on one line are the same place, so put them on lines of their own.</item>
/// <item>A builder call sets every property it takes, each run, defaults included, and so do the modifiers chained on what it returns (<see cref="UiModifiers"/>): a property a run stops setting goes back to unset.</item>
/// </list></summary>
public sealed partial class UiBuilder
{
    private readonly UiReactive reactive;
    private readonly List<UiGroup> groups = new List<UiGroup>();
    // The frames calls currently emit into, innermost last; null outside every layer.
    private readonly List<UiFrame?> frames = new List<UiFrame?>();
    private readonly List<Scope> scopes = new List<Scope>();
    private int run;
    // The component (or the reactive layer's body) whose code is running, which owns the modifiers it sets.
    private UiGroup? boundary;

    // An open scope: whether it pushed a frame, and the group it entered, if any.
    private readonly record struct Scope(bool Frame, UiGroup? Group);

    internal UiBuilder(UiReactive reactive)
    {
        this.reactive = reactive;
    }

    /// <summary>The tree being built.</summary>
    public UiRoot Root
    {
        get
        {
            return reactive.Root;
        }
    }

    internal void RunTop(UiGroup top, Action<UiBuilder> body)
    {
        run = reactive.RunNumber;
        groups.Clear();
        frames.Clear();
        scopes.Clear();
        frames.Add(null);
        top.Site = new UiSite("(the reactive layer's body)", 0);
        Enter(top);
        boundary = top;
        try
        {
            body(this);
        }
        catch (Exception exception) when (MarkFailing(0))
        {
            Report(top, exception);
        }
        FinishBoundary(top, 0);
        boundary = null;
    }

    /// <summary>Runs <paramref name="body"/> as a component: its calls are a scope of their own, its state lives as long as this call keeps happening, and if it throws, the error is reported (once while it keeps failing the same way), it keeps what it showed last run, and it tries again next run. The nodes it builds go where the call is, any number of them. A different body at the same place is a different component.</summary>
    public void Component<TArgs>(in TArgs args, ComponentBody<TArgs> body, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiSite site = new UiSite(file, line);
        UiEntry? entry = Visit(site);
        UiComponentGroup<TArgs>? group = entry as UiComponentGroup<TArgs>;
        if (group == null || group.Body.Method != body.Method)
        {
            CheckStatic(body, "a component's body");
            group = new UiComponentGroup<TArgs>(body) { Site = site };
            Place(entry, group);
        }
        group.Body = body;
        group.Args = args;
        int scopeDepth = scopes.Count;
        Enter(group);
        int index = groups.Count - 1;
        UiGroup? outer = boundary;
        boundary = group;
        try
        {
            body(this, in args);
        }
        catch (Exception exception) when (MarkFailing(index))
        {
            Report(group, exception);
        }
        FinishBoundary(group, scopeDepth);
        boundary = outer;
    }

    /// <summary>A scope keyed by <paramref name="key"/>: calls inside it are matched by the key rather than by how often this call ran, so a list's rows keep their nodes and state as the list changes. Keys at one place must differ within one run.</summary>
    public UiKeyScope Key<TKey>(TKey key, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) where TKey : IEquatable<TKey>
    {
        CheckRunning();
        UiSite site = new UiSite(file, line);
        UiKeyTable<TKey> table = groups[^1].Keys<TKey>(reactive, site);
        UiGroup? group = table.Find(key);
        if (group != null && group.Run == run)
        {
            throw new InvalidOperationException($"UI reactive: key '{key}' was used twice at {site} in one run; keys at one place must differ.");
        }
        if (group == null)
        {
            group = new UiGroup { Site = site };
            table.Add(key, group);
        }
        Enter(group);
        scopes.Add(new Scope(false, group));
        return new UiKeyScope(this, scopes.Count - 1);
    }

    /// <summary>A value the UI owns, starting at <paramref name="initial"/> and kept from run to run while this call keeps happening. Write it from handlers and observers, never during a run.</summary>
    public UiState<T> State<T>(T initial, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiSite site = new UiSite(file, line);
        UiEntry? entry = Visit(site);
        if (entry is UiStateEntry existing && existing.State is UiState<T> state)
        {
            existing.Run = run;
            return state;
        }
        UiState<T> made = new UiState<T>(reactive, initial);
        Place(entry, new UiStateEntry(made) { Site = site, Run = run });
        return made;
    }

    /// <summary>Builds into <paramref name="layer"/>'s root, whose children the layer then owns; the root's layout is the app's, and must have one slot.</summary>
    public UiLayerScope Layer(Layer layer, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        if (layer.Root.Root != reactive.Root)
        {
            throw new ArgumentException("UI reactive: that layer belongs to another root.", nameof(layer));
        }
        UiSite site = new UiSite(file, line);
        UiEntry? entry = Visit(site);
        UiLayerGroup? group = entry as UiLayerGroup;
        if (group == null || group.Layer != layer)
        {
            group = new UiLayerGroup(layer) { Site = site };
            Place(entry, group);
        }
        return new UiLayerScope(this, OpenFrame(layer.Root, OnlySlot(layer.Root, null), group), layer.Root);
    }

    /// <summary>A popup in <paramref name="layer"/>, belonging to <paramref name="owner"/> and placed by <paramref name="placement"/>: open while this call keeps happening, closed when it stops. Its content (a panel stacking what's built inside) is made with it. It opens, and takes a new placement, once the run is done, so its owner and target may be built in the same run. <paramref name="outsidePress"/> hears presses outside it (<see cref="Popup.OutsidePress"/>), where an app usually closes it by no longer building it.</summary>
    public UiScope Popup(Layer layer, UiNode owner, Placement placement, Func<Pointer, bool>? outsidePress = null, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiSite site = new UiSite(file, line);
        UiEntry? entry = Visit(site);
        UiPopupGroup? group = entry as UiPopupGroup;
        if (group == null)
        {
            UiNode content = Widgets.Panel();
            Root.Join(content);
            content.Layout = new LayoutStack(Axis.Vertical);
            reactive.Made(content);
            group = new UiPopupGroup(content) { Site = site };
            Place(entry, group);
        }
        group.Target.Boundary = boundary;
        group.Layer = layer;
        group.Owner = owner;
        group.Placement = placement;
        group.OutsidePress = outsidePress;
        reactive.PopupBuilt(group);
        return new UiScope(this, OpenFrame(group.Content, OnlySlot(group.Content, site), group), group.Target);
    }

    internal void Close(int depth)
    {
        if (depth != scopes.Count - 1)
        {
            throw new InvalidOperationException("UI reactive: scopes were closed out of order; open each with using.");
        }
        PopScope();
    }

    // ---------- Widgets

    /// <summary>A widget: the node <paramref name="create"/> makes from <paramref name="args"/> the first time this call happens, found again by later runs, with the state kept beside it, for the widget's own code to set this run's values on through the handle it returns. This is what every widget call is built on, the builder's own included: a custom widget is an extension method on <see cref="UiBuilder"/> that calls this, forwarding its own caller's <paramref name="file"/> and <paramref name="line"/> (a widget's place is where it is called), sets everything it takes on the state each run, defaults included, and returns <see cref="UiWidget{TState}.Leaf"/> or a scope from <see cref="UiWidget{TState}.Open(object?)"/> (or, for a composite, <see cref="UiWidget{TState}.Open(object?, UiNode, Slot)"/>); it builds nothing else, and UI made of several builder calls is a component. A different <paramref name="create"/> at the same place makes a new node. If the state is <see cref="IDisposable"/>, it is disposed when the node leaves the build.</summary>
    public UiWidget<TState> Widget<TArgs, TState>(scoped in TArgs args, UiCreate<TArgs, TState> create, string file, int line) where TState : class
    {
        ArgumentNullException.ThrowIfNull(create);
        return MakeWidget(create.Method, in args, create, create, new UiSite(file, line));
    }

    /// <summary>A widget whose create function needs no arguments, as <see cref="Widget{TArgs, TState}"/>.</summary>
    public UiWidget<TState> Widget<TState>(UiCreate<TState> create, string file, int line) where TState : class
    {
        ArgumentNullException.ThrowIfNull(create);
        return MakeWidget(create.Method, in create, Argless<TState>.Create, create, new UiSite(file, line));
    }

    // Runs an argument-free create function as one taking it as its argument, so both forms share one path.
    private static class Argless<TState> where TState : class
    {
        public static readonly UiCreate<UiCreate<TState>, TState> Create = static (UiWidgetContext context, in UiCreate<TState> create) =>
        {
            return create(context);
        };
    }

    /// <summary>The innermost widget object of type <typeparamref name="T"/> that encloses this call, given by a widget's <see cref="UiWidget{TState}.Open(object?)"/> (a radio button's group, say); refused if none does.</summary>
    public T Enclosing<T>() where T : class
    {
        CheckRunning();
        for (int i = frames.Count - 1; i >= 0; i--)
        {
            if (frames[i]?.Enclosing is T found)
            {
                return found;
            }
        }
        throw new InvalidOperationException($"UI reactive: this call needs to be inside a widget that gives a {NameOf(typeof(T))}, and none encloses it.");
    }

    // A type's name as code spells it, for messages: RadioGroup<Int32>, not RadioGroup`1.
    private static string NameOf(Type type)
    {
        if (!type.IsGenericType)
        {
            return type.Name;
        }
        string name = type.Name.Substring(0, type.Name.IndexOf('`'));
        return name + "<" + string.Join(", ", Array.ConvertAll(type.GetGenericArguments(), NameOf)) + ">";
    }

    // A widget of `kind` at site: found, or made by create and placed once it returns. A static-only create function (`mustBeStatic`, the app's) is checked when it first runs, so a call never allocates a closure unnoticed.
    internal UiWidget<TState> MakeWidget<TArgs, TState>(object kind, scoped in TArgs args, UiCreate<TArgs, TState> create, Delegate? mustBeStatic, UiSite site) where TState : class
    {
        CheckRoom(site);
        UiNodeEntry? entry = FindNode(site, kind, out UiEntry? old);
        if (entry == null)
        {
            if (mustBeStatic != null)
            {
                CheckStatic(mustBeStatic, "a widget's create function");
            }
            UiWidgetContext context = new UiWidgetContext(this);
            (UiNode node, TState state) = create(context, in args);
            if (node == null || state == null)
            {
                throw new InvalidOperationException($"UI reactive: the create function of the widget at {site} returned no node or no state.");
            }
            if (node.Parent != null || (node.Root != null && node.Root != Root))
            {
                throw new InvalidOperationException($"UI reactive: the create function of the widget at {site} must return a new detached node, of this root or of none yet.");
            }
            // Now rather than as the run's nodes are placed, so a style this root can't show fails here, inside the component that builds the widget.
            Root.Join(node);
            entry = AddNode(site, old, kind, node, state);
            entry.Target.Boundary = boundary;
            context.Adopt(entry.Target);
        }
        Emit(entry.Node);
        return new UiWidget<TState>(this, entry);
    }

    // A widget's cell was set this run: its node is settled with its component.
    internal void Touch(IUiCell cell)
    {
        CheckRunning();
        UiTarget target = cell.Owner ?? throw new InvalidOperationException("UI reactive: a widget's cells are set each run, after its create function returns, never in it.");
        if (!reactive.IsMade(target.Node))
        {
            throw new InvalidOperationException("UI reactive: a widget's cell was set after its node left the build.");
        }
        if (target.Boundary != boundary)
        {
            throw new InvalidOperationException("UI reactive: a widget's cells are set by the component that builds the widget, never by another (such as one that found it through Enclosing).");
        }
        TrackTarget(target);
        cell.Now = true;
    }

    // A widget that is a leaf this run has no content: any it had goes.
    internal UiLeaf LeafOf(UiNodeEntry entry)
    {
        entry.DisposeContents(reactive);
        return new UiLeaf(this, entry.Target);
    }

    internal void AfterHandler()
    {
        reactive.Request();
    }

    internal void PendingSeen()
    {
        reactive.PendingSeen = true;
    }

    private void TrackTarget(UiTarget target)
    {
        if (!target.Listed)
        {
            target.Listed = true;
            (boundary!.Targets ??= new List<UiTarget>()).Add(target);
        }
    }

    // ---------- Modifiers

    internal UiTarget Mark(UiTarget target, UiModifier which)
    {
        CheckRunning();
        ulong bit = UiModifiers.Bit(which);
        if (((target.Last | target.Now) & bit) == 0 && !UiModifiers.IsUnset(target.Node, which))
        {
            // Unset is what a run that stops setting it puts back, so a value from elsewhere would be lost then.
            Log.Error($"UI reactive: node {target.Node.Id}'s {which} was already set when a modifier first set it (by a widget's create function, or a direct write); a property modifiers set must be left unset otherwise.", "ui");
        }
        TrackTarget(target);
        target.Now |= bit;
        return target;
    }

    internal void ObserveSize(UiTarget target, Action<SizeChange> handler)
    {
        Mark(target, UiModifier.SizeChanged);
        if (target.SizeCell == null)
        {
            target.SizeCell = new UiHandler<SizeChange>(this);
            ((IUiCell)target.SizeCell).Owner = target;
        }
        target.SizeCell.Set(handler);
        target.Node.SizeChanged = target.SizeCell.Invoke;
    }

    // ---------- Matching calls to what they made

    // The entry made at site last run, if any, refusing a second visit in one run.
    private UiEntry? Visit(UiSite site)
    {
        CheckRunning();
        UiEntry? entry = groups[^1].Find(site);
        if (entry != null && entry.Run == run)
        {
            throw new InvalidOperationException($"UI reactive: the builder call at {site} ran twice in one scope. Each call needs a place of its own: give repeated ones a key (using (ui.Key(...))), put builder calls on lines of their own, and make UI reused in several places a component (ui.Component), not a helper method.");
        }
        return entry;
    }

    private void CheckRunning()
    {
        reactive.CheckThread();
        if (!reactive.IsRunning)
        {
            throw new InvalidOperationException("UI reactive: the builder was used outside a run, such as from a handler that kept it; build only in a run, and have handlers change the model or state instead.");
        }
    }

    // Puts a new entry at its site, taking down what a different kind left there.
    private void Place(UiEntry? old, UiEntry entry)
    {
        UiGroup group = groups[^1];
        if (old != null)
        {
            group.Replace(reactive, old, entry);
        }
        else
        {
            group.Add(entry);
        }
    }

    // The node entry of `kind` at site, stamped for this run, or null to make one.
    private UiNodeEntry? FindNode(UiSite site, object kind, out UiEntry? old)
    {
        old = Visit(site);
        if (old is UiNodeEntry entry && entry.Kind.Equals(kind))
        {
            entry.Run = run;
            return entry;
        }
        return null;
    }

    private UiNodeEntry AddNode(UiSite site, UiEntry? old, object kind, UiNode node, object state)
    {
        UiNodeEntry entry = new UiNodeEntry(kind, node, state) { Site = site, Run = run };
        Place(old, entry);
        reactive.Made(node);
        return entry;
    }

    // Puts node next in the current frame, and among the top-level nodes of every group entered at that frame.
    private void Emit(UiNode node)
    {
        UiFrame frame = frames[^1] ?? throw new InvalidOperationException("UI reactive: a node was built outside every layer; open one first (using (ui.Layer(layer))).");
        frame.Children.Add(node);
        for (int i = groups.Count - 1; i >= 0 && groups[i].EntryFrame == frame; i--)
        {
            groups[i].Emitting.Add(node);
        }
    }

    // Opens entry's node as a container: its content is a scope of its own, built into the node's one slot.
    internal UiScope OpenContent(UiNodeEntry entry, object? enclosing)
    {
        return OpenContent(entry, enclosing, entry.Node, OnlySlot(entry.Node, entry.Site));
    }

    // Opens a scope of entry's content built into slot of into, entry's node or a node beneath it, once a run.
    internal UiScope OpenContent(UiNodeEntry entry, object? enclosing, UiNode into, Slot slot)
    {
        CheckRunning();
        ArgumentNullException.ThrowIfNull(into);
        ArgumentNullException.ThrowIfNull(slot);
        UiNode? walk = into;
        while (walk != null && walk != entry.Node)
        {
            walk = walk.Parent;
        }
        if (walk == null || (into != entry.Node && reactive.IsMade(into)))
        {
            throw new InvalidOperationException($"UI reactive: the widget at {entry.Site} opened node {into.Id}, which isn't its node or a node beneath it that its create function made.");
        }
        slot = DeclaredSlot(into, slot);
        UiContentGroup? content = null;
        if (entry.Contents != null)
        {
            foreach (UiContentGroup candidate in entry.Contents)
            {
                if (candidate.Into == into && candidate.Slot == slot)
                {
                    content = candidate;
                }
            }
        }
        if (content == null)
        {
            content = new UiContentGroup(into, slot) { Site = entry.Site };
            (entry.Contents ??= new List<UiContentGroup>()).Add(content);
        }
        else if (content.Run == run)
        {
            throw new InvalidOperationException($"UI reactive: the widget at {entry.Site} opened node {into.Id}'s {slot.Name} slot twice in one run.");
        }
        int depth = OpenFrame(into, slot, content);
        frames[^1]!.Enclosing = enclosing;
        return new UiScope(this, depth, entry.Target);
    }

    // Opens the frame of parent's slot with group as its scope, returning the scope's depth.
    private int OpenFrame(UiNode parent, Slot slot, UiGroup group)
    {
        frames.Add(reactive.FrameFor(parent, slot));
        Enter(group);
        scopes.Add(new Scope(true, group));
        return scopes.Count - 1;
    }

    // The one slot of node's layout, which what's built inside goes into: a node opened at site, or a layer's root.
    private static Slot OnlySlot(UiNode node, UiSite? site)
    {
        IReadOnlyList<Slot> slots = node.Slots;
        if (slots.Count != 1)
        {
            throw new InvalidOperationException($"UI reactive: node {node.Id} ({(site == null ? "a layer's root" : $"opened at {site}")}) is built into, so its layout must have one slot, but it has {(node.Layout == null ? "no layout" : $"{slots.Count} ({node.Layout.GetType().Name})")}. Give it a layout with one slot, or build it with a widget that opens each slot by name (UiWidget.Open(enclosing, into, slot)).");
        }
        return slots[0];
    }

    // The slot of into's layout named as `slot` is, which says whether it holds a list; refused here, rather than when the run reconciles, if it has none.
    private static Slot DeclaredSlot(UiNode into, Slot slot)
    {
        IReadOnlyList<Slot> slots = into.Slots;
        for (int i = 0; i < slots.Count; i++)
        {
            if (slots[i] == slot)
            {
                return slots[i];
            }
        }
        throw new InvalidOperationException($"UI reactive: node {into.Id}'s layout ({into.Layout?.GetType().Name ?? "none"}) has no {slot.Name} slot.");
    }

    // Refuses a second node built into a slot that holds one, at the call that builds it.
    private void CheckRoom(UiSite site)
    {
        if (frames.Count > 0 && frames[^1] is UiFrame frame && !frame.Slot.IsMany && frame.Children.Count > 0)
        {
            throw new InvalidOperationException($"UI reactive: the widget at {site} was built into node {frame.Parent.Id}'s {frame.Slot.Name} slot, which holds one node and already has node {frame.Children[0].Id} this run.");
        }
    }

    private void Enter(UiGroup group)
    {
        group.Run = run;
        group.Failing = false;
        group.EntryFrame = frames[^1];
        group.FrameDepth = frames.Count;
        group.Emitting.Clear();
        groups.Add(group);
    }

    private void PopScope()
    {
        Scope scope = scopes[^1];
        scopes.RemoveAt(scopes.Count - 1);
        if (scope.Group != null)
        {
            FinishGroup(scope.Group);
            groups.RemoveAt(groups.Count - 1);
        }
        if (scope.Frame)
        {
            frames.RemoveAt(frames.Count - 1);
        }
    }

    // Ends a component's (or the body's) scope, closing any scope its code left open.
    private void FinishBoundary(UiGroup group, int scopeDepth)
    {
        if (scopes.Count > scopeDepth)
        {
            if (!group.Failing)
            {
                MarkFailing(groups.IndexOf(group));
                Report(group, new InvalidOperationException("a scope was left open; open every builder call returning a scope with using."));
            }
            while (scopes.Count > scopeDepth)
            {
                PopScope();
            }
        }
        FinishGroup(group);
        groups.RemoveAt(groups.Count - 1);
        if (group.Targets != null)
        {
            reactive.Settle(group.Targets, group.Failing);
        }
    }

    // A group that ran through takes down what it didn't build this run; a failing one keeps what it built last time, where it was.
    private void FinishGroup(UiGroup group)
    {
        if (group.Failing)
        {
            foreach (UiNode kept in group.Fragment)
            {
                // A node taken down earlier in this run (a nested scope that finished, a different call at its place) is gone, not kept.
                if (reactive.IsMade(kept) && !group.Emitting.Contains(kept))
                {
                    Emit(kept);
                }
            }
        }
        else
        {
            group.Sweep(reactive, run);
            group.LastError = null;
        }
        (group.Fragment, group.Emitting) = (group.Emitting, group.Fragment);
    }

    // The exception filter of a component's boundary: runs before the scopes inside unwind, so they know to keep what they had.
    private bool MarkFailing(int index)
    {
        UiGroup failing = groups[index];
        for (int i = index; i < groups.Count; i++)
        {
            groups[i].Failing = true;
        }
        for (int i = failing.FrameDepth; i < frames.Count; i++)
        {
            if (frames[i] is UiFrame frame)
            {
                frame.Incomplete = true;
            }
        }
        return true;
    }

    private static void Report(UiGroup group, Exception exception)
    {
        string key = exception.GetType().FullName + ": " + exception.Message;
        if (group.LastError == key)
        {
            return;
        }
        group.LastError = key;
        Log.Error($"UI reactive: the component at {group.Site} failed; it keeps what it showed last and tries again next run. {exception}", "ui");
    }

    // `what` (a component's body, a widget's create function) must capture nothing: given what it needs as arguments, it runs again on its own, and calling it allocates nothing.
    private static void CheckStatic(Delegate body, string what)
    {
        object? target = body.Target;
        if (target != null && target.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Length > 0)
        {
            throw new ArgumentException($"UI reactive: {what} must be a static lambda or a static method, but {body.Method.Name} holds state ({target.GetType().Name}); pass what it needs as arguments.", nameof(body));
        }
    }
}

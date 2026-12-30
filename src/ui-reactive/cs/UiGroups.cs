using System;
using System.Collections.Generic;

namespace Buckminster.Ui;

// Where a builder call is in the source: its file and line, the call's identity within its group. Compared by reference first and ordinally after, so nothing depends on the path strings being interned.
internal readonly struct UiSite : IEquatable<UiSite>
{
    public UiSite(string file, int line)
    {
        File = file;
        Line = line;
    }

    public string File { get; }

    public int Line { get; }

    public bool Equals(UiSite other)
    {
        return Line == other.Line && (ReferenceEquals(File, other.File) || string.Equals(File, other.File, StringComparison.Ordinal));
    }

    public override bool Equals(object? obj)
    {
        return obj is UiSite other && Equals(other);
    }

    // The path's length rather than its hash: cheap, and only sites on one line of equally long paths share it.
    public override int GetHashCode()
    {
        return HashCode.Combine(Line, File.Length);
    }

    public override string ToString()
    {
        return $"{File}:{Line}";
    }
}

// Something a builder call made at a site, kept from run to run while the call keeps happening.
internal abstract class UiEntry
{
    public UiSite Site;

    // The run that last visited it: a second visit in one run is a repeated site.
    public int Run;

    // Takes down what it made: called once, when its call stops happening or its group goes.
    public abstract void Dispose(UiReactive reactive);
}

// A node a widget call made (UiBuilder.Widget), with the state its create function keeps beside it.
internal sealed class UiNodeEntry : UiEntry
{
    public UiNodeEntry(object kind, UiNode node, object state)
    {
        Kind = kind;
        Node = node;
        State = state;
        Target = new UiTarget(node);
    }

    // What made it, a create function's method, so a different kind at the same site replaces the node.
    public object Kind { get; }

    public UiNode Node { get; }

    public object State { get; }

    public UiTarget Target { get; }

    // The identity scopes of the content it opened, one per node and slot built into.
    public List<UiContentGroup>? Contents;

    // Takes down the content this run didn't open.
    public void SweepContents(UiReactive reactive, int run)
    {
        if (Contents == null)
        {
            return;
        }
        for (int i = 0; i < Contents.Count; i++)
        {
            if (Contents[i].Run != run)
            {
                Contents[i].Dispose(reactive);
                Contents.RemoveAt(i);
                i--;
            }
        }
    }

    public void DisposeContents(UiReactive reactive)
    {
        if (Contents == null)
        {
            return;
        }
        foreach (UiContentGroup content in Contents)
        {
            content.Dispose(reactive);
        }
        Contents = null;
    }

    public override void Dispose(UiReactive reactive)
    {
        DisposeContents(reactive);
        Node.Parent?.Remove(Node);
        reactive.Forget(Node);
        // A create function may hand out a node the app keeps, so it leaves with nothing the layer set, and its handlers fire nothing.
        UiModifiers.Reset(Target, Target.Last | Target.Now);
        Target.Last = 0;
        Target.Now = 0;
        if (Target.Cells != null)
        {
            foreach (IUiCell cell in Target.Cells)
            {
                cell.Clear();
            }
        }
        if (State is IDisposable disposable)
        {
            reactive.Retire(disposable);
        }
    }
}

internal sealed class UiStateEntry : UiEntry
{
    public UiStateEntry(object state)
    {
        State = state;
    }

    public object State { get; }

    public override void Dispose(UiReactive reactive)
    {
    }
}

// The children a run gave one slot of one node, in order; reconciled against the node's children once the run is done.
internal sealed class UiFrame
{
    public UiFrame(UiNode parent, Slot slot)
    {
        Parent = parent;
        Slot = slot;
    }

    public UiNode Parent { get; }

    // The slot as its node's layout declares it this run: a swap may keep the name but change whether it holds a list.
    public Slot Slot;

    public List<UiNode> Children { get; } = new List<UiNode>();

    public int Run;

    // A component failed while this frame was open, so its list is cut short: the node's children stay as they were.
    public bool Incomplete;

    // What its content finds with UiBuilder.Enclosing, such as the radio group radio buttons join.
    public object? Enclosing;
}

// An identity scope: a component's body, a key, a container's content, a layer or a popup. Its calls are matched by site (and keys by value) against what it made last run.
internal class UiGroup : UiEntry
{
    private readonly Dictionary<UiSite, UiEntry> entries = new Dictionary<UiSite, UiEntry>();
    // Creation order, so taking things down never depends on dictionary order.
    private readonly List<UiEntry> order = new List<UiEntry>();
    private Dictionary<UiSite, UiKeyTable>? keys;
    private List<UiKeyTable>? keyOrder;

    // The nodes this group put straight into the frame it was entered in, last successful run and this one: what a failing run keeps.
    public List<UiNode> Fragment = new List<UiNode>();
    public List<UiNode> Emitting = new List<UiNode>();

    // The frame its top-level nodes go into (null at the very top), and how deep the frame stack was when it was entered.
    public UiFrame? EntryFrame;
    public int FrameDepth;

    public bool Failing;

    // For a component (or the reactive layer's body): the nodes whose modifiers its code set this run or the last, settled when it finishes.
    public List<UiTarget>? Targets;

    // The last error reported for it, so a failure repeating every run is reported once.
    public string? LastError;

    public UiEntry? Find(UiSite site)
    {
        return entries.TryGetValue(site, out UiEntry? entry) ? entry : null;
    }

    public void Add(UiEntry entry)
    {
        entries.Add(entry.Site, entry);
        order.Add(entry);
    }

    public void Replace(UiReactive reactive, UiEntry old, UiEntry entry)
    {
        old.Dispose(reactive);
        order.Remove(old);
        entries[entry.Site] = entry;
        order.Add(entry);
    }

    public UiKeyTable<TKey> Keys<TKey>(UiReactive reactive, UiSite site) where TKey : IEquatable<TKey>
    {
        keys ??= new Dictionary<UiSite, UiKeyTable>();
        keyOrder ??= new List<UiKeyTable>();
        if (keys.TryGetValue(site, out UiKeyTable? table) && table is UiKeyTable<TKey> typed)
        {
            return typed;
        }
        UiKeyTable<TKey> made = new UiKeyTable<TKey>(site);
        if (table != null)
        {
            table.Dispose(reactive);
            keyOrder.Remove(table);
        }
        keys[site] = made;
        keyOrder.Add(made);
        return made;
    }

    // Takes down everything this run didn't visit.
    public void Sweep(UiReactive reactive, int run)
    {
        for (int i = 0; i < order.Count; i++)
        {
            UiEntry entry = order[i];
            if (entry.Run != run)
            {
                entry.Dispose(reactive);
                entries.Remove(entry.Site);
                order.RemoveAt(i);
                i--;
            }
            else if (entry is UiNodeEntry node)
            {
                node.SweepContents(reactive, run);
            }
        }
        if (keyOrder != null)
        {
            for (int i = 0; i < keyOrder.Count; i++)
            {
                UiKeyTable table = keyOrder[i];
                table.Sweep(reactive, run);
                if (table.IsEmpty)
                {
                    keys!.Remove(table.Site);
                    keyOrder.RemoveAt(i);
                    i--;
                }
            }
        }
    }

    public override void Dispose(UiReactive reactive)
    {
        foreach (UiEntry entry in order)
        {
            entry.Dispose(reactive);
        }
        order.Clear();
        entries.Clear();
        if (keyOrder != null)
        {
            foreach (UiKeyTable table in keyOrder)
            {
                table.Dispose(reactive);
            }
            keyOrder.Clear();
            keys!.Clear();
        }
    }
}

// A widget's content in one slot of its node or of a node beneath it (UiWidget.Open).
internal sealed class UiContentGroup : UiGroup
{
    public UiContentGroup(UiNode into, Slot slot)
    {
        Into = into;
        Slot = slot;
    }

    public UiNode Into { get; }

    public Slot Slot { get; }
}

// A component's group: its body, whose method is its kind, and the arguments it last ran with.
internal sealed class UiComponentGroup<TArgs> : UiGroup
{
    public UiComponentGroup(ComponentBody<TArgs> body)
    {
        Body = body;
    }

    public ComponentBody<TArgs> Body;

    public TArgs? Args;
}

internal sealed class UiLayerGroup : UiGroup
{
    public UiLayerGroup(Layer layer)
    {
        Layer = layer;
    }

    public Layer Layer { get; }
}

internal sealed class UiPopupGroup : UiGroup
{
    public UiPopupGroup(UiNode content)
    {
        Content = content;
        Target = new UiTarget(content);
    }

    public UiNode Content { get; }

    public UiTarget Target { get; }

    public Popup? Popup;

    // What the last run asked for, applied once it is done.
    public Layer? Layer;
    public UiNode? Owner;
    public Placement Placement;

    // The app's outside-press handler as of the last run, and the delegate given to the popup once.
    public Func<Pointer, bool>? OutsidePress;
    public Func<Pointer, bool>? OutsideWrapper;

    public bool Disposed;

    // The last reason it couldn't open or move, so one that lasts is reported once.
    public string? ApplyError;

    // Opens the popup as the run asked, or moves it there; a handler given asks for a run after it.
    public void Apply(UiReactive reactive)
    {
        if (Popup != null && (!Popup.IsOpen || Popup.Layer != Layer || Popup.Owner != Owner))
        {
            if (Popup.IsOpen)
            {
                Popup.Layer.Close(Popup);
            }
            Popup = null;
        }
        if (Popup == null)
        {
            Popup = Layer!.Open(Content, Owner!, Placement);
        }
        Popup.Placement = Placement;
        if (OutsidePress == null)
        {
            Popup.OutsidePress = null;
            return;
        }
        OutsideWrapper ??= Wrap(reactive);
        Popup.OutsidePress = OutsideWrapper;
    }

    // Apart from Apply, whose every run would otherwise allocate this closure.
    private Func<Pointer, bool> Wrap(UiReactive reactive)
    {
        return pointer =>
        {
            try
            {
                return OutsidePress!(pointer);
            }
            finally
            {
                reactive.Request();
            }
        };
    }

    public override void Dispose(UiReactive reactive)
    {
        base.Dispose(reactive);
        if (Popup != null && Popup.IsOpen)
        {
            Popup.Layer.Close(Popup);
        }
        Popup = null;
        Disposed = true;
        reactive.Forget(Content);
    }
}

// The groups one key site made, by key value: generic, so keys don't box.
internal abstract class UiKeyTable
{
    protected UiKeyTable(UiSite site)
    {
        Site = site;
    }

    public UiSite Site { get; }

    public abstract bool IsEmpty { get; }

    public abstract void Sweep(UiReactive reactive, int run);

    public abstract void Dispose(UiReactive reactive);
}

internal sealed class UiKeyTable<TKey> : UiKeyTable where TKey : IEquatable<TKey>
{
    private readonly Dictionary<TKey, UiGroup> groups = new Dictionary<TKey, UiGroup>();
    private readonly List<(TKey Key, UiGroup Group)> order = new List<(TKey, UiGroup)>();

    public UiKeyTable(UiSite site) : base(site)
    {
    }

    public override bool IsEmpty
    {
        get
        {
            return order.Count == 0;
        }
    }

    public UiGroup? Find(TKey key)
    {
        return groups.TryGetValue(key, out UiGroup? group) ? group : null;
    }

    public void Add(TKey key, UiGroup group)
    {
        groups.Add(key, group);
        order.Add((key, group));
    }

    public override void Sweep(UiReactive reactive, int run)
    {
        for (int i = 0; i < order.Count; i++)
        {
            (TKey key, UiGroup group) = order[i];
            if (group.Run != run)
            {
                group.Dispose(reactive);
                groups.Remove(key);
                order.RemoveAt(i);
                i--;
            }
        }
    }

    public override void Dispose(UiReactive reactive)
    {
        foreach ((TKey _, UiGroup group) in order)
        {
            group.Dispose(reactive);
        }
        order.Clear();
        groups.Clear();
    }
}

// The modifiers a node took (UiModifiers): the ones this run has set, and the ones the last finished run set, so one that stops being set goes back to unset when the run ends.
internal sealed class UiTarget
{
    public UiTarget(UiNode node)
    {
        Node = node;
    }

    public UiNode Node { get; }

    // Bits by UiModifier.
    public ulong Now;
    public ulong Last;

    // Whether its component's list of nodes with modifiers holds it.
    public bool Listed;

    // The widget's handler and value cells (UiWidgetContext), settled with the modifiers.
    public List<IUiCell>? Cells;

    // The component (or the reactive layer's body) whose code builds the node, the only one that may set its cells.
    public UiGroup? Boundary;

    // The size observer the SizeChanged modifier gives the node, made the first time it's set.
    public UiHandler<SizeChange>? SizeCell;

    public bool Has(UiModifier which)
    {
        return (Now & UiModifiers.Bit(which)) != 0;
    }
}

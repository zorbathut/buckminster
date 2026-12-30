using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Buckminster.Host;
using Buckminster.Input;
using Buckminster.Input.Ffi;
using Buckminster.Os;

namespace Buckminster.Ui;

// A window's one semantics writer: while assistive tech reads the window, it turns the surface's semantics tree into updates, each node that changed since the last push (all of them, the first time), and carries assistive tech's requests back to the nodes they name.
internal sealed class UiSemanticsWriter
{
    private const ulong RootId = 1;

    private readonly UiInput input;
    private readonly UiSurface surface;
    private readonly Window window;
    // Ids are minted per writer, once per node, and never reused by it, so a request in flight never lands on another node. A writer leaves the window an empty tree when it goes (Clear), so the next one's ids can't collide with nodes still shown.
    private readonly ConditionalWeakTable<UiNode, IdBox> ids = new ConditionalWeakTable<UiNode, IdBox>();
    private ulong nextId = RootId + 1;
    // What the platform holds: each node's last pushed record, and the nodes requests may name.
    private Dictionary<ulong, NodeRecord> pushed = new Dictionary<ulong, NodeRecord>();
    private Dictionary<ulong, UiNode> nodes = new Dictionary<ulong, UiNode>();
    private (ulong Focus, bool First, bool Last)? pushedFocus;

    public UiSemanticsWriter(UiInput input, UiSurface surface, Window window)
    {
        this.input = input;
        this.surface = surface;
        this.window = window;
    }

    private sealed class IdBox
    {
        public ulong Id;
    }

    // Assistive tech came, went or asked for the whole tree again: either way the platform's tree starts over, so the next push lists everything.
    public void Restarted()
    {
        pushed = new Dictionary<ulong, NodeRecord>();
        nodes = new Dictionary<ulong, UiNode>();
        pushedFocus = null;
    }

    public void Update()
    {
        if (!window.SemanticsActive || window.Semantics() is not WindowSemantics platform)
        {
            return;
        }
        SemanticTree tree = input.SemanticsOf(surface);
        Dictionary<ulong, NodeRecord> records = new Dictionary<ulong, NodeRecord>();
        // Tree order, so what crosses the wire never depends on a dictionary's.
        List<ulong> order = new List<ulong>();
        Dictionary<ulong, UiNode> named = new Dictionary<ulong, UiNode>();
        Record(tree.Root, RootId, Vector2F.Zero, records, order, named);
        List<SemanticNodeDesc> changed = new List<SemanticNodeDesc>();
        foreach (ulong id in order)
        {
            NodeRecord record = records[id];
            if (!pushed.TryGetValue(id, out NodeRecord? old) || !old.Equals(record))
            {
                changed.Add(record.ToDesc(id));
            }
        }
        ulong focus = tree.Focus?.Node is UiNode focused ? IdOf(focused) : RootId;
        (ulong, bool, bool) focusState = (focus, tree.FocusFirst, tree.FocusLast);
        pushed = records;
        nodes = named;
        if (changed.Count == 0 && pushedFocus == focusState)
        {
            return;
        }
        pushedFocus = focusState;
        platform.Push(new SemanticUpdate
        {
            Nodes = changed,
            Root = RootId,
            Focus = focus,
            FocusFirst = tree.FocusFirst,
            FocusLast = tree.FocusLast,
        });
    }

    // A request names a node by the id it was last pushed with; one that has left the tree since, or whose root has left this surface, was in flight when it did, and is dropped.
    public void Act(SemanticActionEventData action)
    {
        if (!nodes.TryGetValue(action.Node, out UiNode? node) || input.SurfaceOf(node.Root!) != surface)
        {
            return;
        }
        input.Perform(node, action.Action, action.Number, action.Text);
    }

    // The writer is going: the window is left a root with nothing under it, rather than a tree no one answers for.
    public void Clear()
    {
        if (!window.SemanticsActive || pushed.Count == 0 || window.Semantics() is not WindowSemantics platform)
        {
            return;
        }
        platform.Push(new SemanticUpdate
        {
            Nodes = [new SemanticNodeDesc { Id = RootId, Role = SemanticRole.Window, Label = "", Description = "", Value = "", Selected = false, Disabled = false, Level = 0, TestId = "", ClipsChildren = false, X = 0, Y = 0, Width = 0, Height = 0 }],
            Root = RootId,
            Focus = RootId,
            FocusFirst = true,
            FocusLast = true,
        });
        Restarted();
    }

    private ulong IdOf(UiNode node)
    {
        IdBox box = ids.GetValue(node, _ => new IdBox { Id = nextId++ });
        return box.Id;
    }

    // Bounds go relative to the parent's, so a scroll or a move changes one record, not every one beneath it.
    private void Record(SemanticNode node, ulong id, Vector2F parentOrigin, Dictionary<ulong, NodeRecord> records, List<ulong> order, Dictionary<ulong, UiNode> named)
    {
        order.Add(id);
        List<ulong> children = new List<ulong>(node.Children.Count);
        foreach (SemanticNode child in node.Children)
        {
            ulong childId = IdOf(child.Node!);
            children.Add(childId);
            named[childId] = child.Node!;
            Record(child, childId, node.Bounds.Min, records, order, named);
        }
        records[id] = new NodeRecord(node, node.Bounds.Min - parentOrigin, children);
    }

    // One node as pushed, compared by value to find what changed.
    private sealed class NodeRecord : IEquatable<NodeRecord>
    {
        private readonly SemanticNode node;
        private readonly Vector2F offset;
        private readonly List<ulong> children;

        public NodeRecord(SemanticNode node, Vector2F offset, List<ulong> children)
        {
            this.node = node;
            this.offset = offset;
            this.children = children;
        }

        public bool Equals(NodeRecord? other)
        {
            if (other == null)
            {
                return false;
            }
            SemanticNode a = node;
            SemanticNode b = other.node;
            return a.Role == b.Role && a.Name == b.Name && a.Description == b.Description && a.Value == b.Value && a.Range == b.Range && a.Toggled == b.Toggled && a.Expanded == b.Expanded && a.Selected == b.Selected && a.Disabled == b.Disabled && a.Level == b.Level && a.TestId == b.TestId && a.Selection == b.Selection && a.ClipsChildren == b.ClipsChildren && a.Bounds.Size == b.Bounds.Size && offset == other.offset && a.Actions.SequenceEqual(b.Actions) && children.SequenceEqual(other.children);
        }

        public override bool Equals(object? obj)
        {
            return Equals(obj as NodeRecord);
        }

        public override int GetHashCode()
        {
            return HashCode.Combine(node.Role, node.Name, offset, children.Count);
        }

        public SemanticNodeDesc ToDesc(ulong id)
        {
            return new SemanticNodeDesc
            {
                Id = id,
                Role = node.Role,
                Label = node.Name,
                Description = node.Description,
                Value = node.Value,
                Range = node.Range is SemanticRange range ? new SemanticRangeDesc { Value = range.Value, Min = range.Min, Max = range.Max, Step = range.Step } : null,
                Toggled = node.Toggled,
                Expanded = node.Expanded,
                Selected = node.Selected,
                Disabled = node.Disabled,
                Level = (uint)node.Level,
                TestId = node.TestId,
                Actions = node.Actions.ToList(),
                ClipsChildren = node.ClipsChildren,
                X = offset.X,
                Y = offset.Y,
                Width = node.Bounds.Size.X,
                Height = node.Bounds.Size.Y,
                Selection = node.Selection is SemanticSelection selection ? new SemanticSelectionDesc { Anchor = (uint)selection.Anchor, Focus = (uint)selection.Focus } : null,
                Children = children,
            };
        }
    }
}

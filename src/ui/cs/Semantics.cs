using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Buckminster.Input;

namespace Buckminster.Ui;

/// <summary>What a node is to assistive tech and to tests that find nodes by role and name: set on <see cref="UiNode.Semantics"/>, over what the node's layout says of itself (<see cref="UiNode.Describe"/>), field by field. Null fields are unset, so the layout's show through. Immutable and comparable by value, so one instance can be shared.</summary>
public sealed record Semantics
{
    /// <summary>The node's role; unset, the layout's, else <see cref="SemanticRole.Group"/>.</summary>
    public SemanticRole? Role { get; init; }

    /// <summary>The accessible name. Unset, a role named from its content (a button, a tab) takes its descendants' text.</summary>
    public string? Label { get; init; }

    public string? Description { get; init; }

    /// <summary>The text of a label or text field, or a range's value as text ("38%").</summary>
    public string? Value { get; init; }

    /// <summary>A slider's or progress indicator's value and bounds.</summary>
    public SemanticRange? Range { get; init; }

    public SemanticToggled? Toggled { get; init; }

    /// <summary>Whether an expandable node is open; unset for one that doesn't expand.</summary>
    public bool? Expanded { get; init; }

    public bool? Selected { get; init; }

    /// <summary>A heading's level, from 1.</summary>
    public int? Level { get; init; }

    /// <summary>An identifier for tests and automation, which users never see.</summary>
    public string? TestId { get; init; }

    /// <summary>A text field's selection, in UTF-16 indices of its value; a layout that edits text supplies it.</summary>
    public SemanticSelection? Selection { get; init; }

    // Values no platform could show: refused where they're set.
    internal void Validate()
    {
        if (Level is int level && level < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(Level), level, "Semantics: a heading level counts from 1.");
        }
        if (Range is SemanticRange range && (!double.IsFinite(range.Value) || !double.IsFinite(range.Min) || !double.IsFinite(range.Max) || !double.IsFinite(range.Step) || range.Min > range.Max || range.Step < 0))
        {
            throw new ArgumentOutOfRangeException(nameof(Range), range, "Semantics: a range's numbers must be finite, its minimum at most its maximum, and its step non-negative.");
        }
        if (Selection is SemanticSelection selection && (selection.Anchor < 0 || selection.Focus < 0))
        {
            throw new ArgumentOutOfRangeException(nameof(Selection), selection, "Semantics: a selection's indices must be non-negative.");
        }
    }

    // Field by field: what this sets, else what `under` does.
    internal Semantics Over(Semantics? under)
    {
        if (under == null)
        {
            return this;
        }
        return new Semantics
        {
            Role = Role ?? under.Role,
            Label = Label ?? under.Label,
            Description = Description ?? under.Description,
            Value = Value ?? under.Value,
            Range = Range ?? under.Range,
            Toggled = Toggled ?? under.Toggled,
            Expanded = Expanded ?? under.Expanded,
            Selected = Selected ?? under.Selected,
            Level = Level ?? under.Level,
            TestId = TestId ?? under.TestId,
            Selection = Selection ?? under.Selection,
        };
    }
}

/// <summary>A range's current value and bounds; <see cref="Step"/> is what Increment and Decrement move by, 0 for neither.</summary>
public readonly record struct SemanticRange(double Value, double Min, double Max, double Step);

/// <summary>A text selection in UTF-16 indices: where it started and where it extends to, equal for a caret.</summary>
public readonly record struct SemanticSelection(int Anchor, int Focus);

/// <summary>An action assistive tech asked of a node, for its behaviours (<see cref="InputBehavior.Assist"/>): SetValue, Increment, Decrement, Expand or Collapse. Focus, ScrollIntoView and Click never arrive here; the input does the first two itself, and Click arrives as Accept.</summary>
public sealed class SemanticRequest
{
    internal SemanticRequest(UiUser user, UiNode node, SemanticAction action, double number, string text)
    {
        User = user;
        Node = node;
        Action = action;
        Number = number;
        Text = text;
    }

    /// <summary>The user assistive tech acts as: <see cref="UiInput.PrimaryUser"/>.</summary>
    public UiUser User { get; }

    public UiNode Node { get; }

    public SemanticAction Action { get; }

    /// <summary>A range's new value, for SetValue on a range.</summary>
    public double Number { get; }

    /// <summary>The new text, for SetValue on a text field; empty otherwise.</summary>
    public string Text { get; }

    public bool IsUsed { get; private set; }

    /// <summary>Takes the request.</summary>
    public void Use()
    {
        IsUsed = true;
    }
}

/// <summary>One node of a <see cref="SemanticTree"/>: a UI node's semantics as assistive tech sees them, after merging, naming and pruning.</summary>
public sealed class SemanticNode
{
    private readonly List<SemanticNode> children = new List<SemanticNode>();

    internal SemanticNode(UiNode? node, SemanticNode? parent)
    {
        Node = node;
        Parent = parent;
    }

    /// <summary>The UI node, or null for the tree's root, which stands for the surface.</summary>
    public UiNode? Node { get; }

    public SemanticNode? Parent { get; }

    public IReadOnlyList<SemanticNode> Children
    {
        get
        {
            return children;
        }
    }

    public SemanticRole Role { get; internal set; }

    /// <summary>The accessible name; empty for none.</summary>
    public string Name { get; internal set; } = "";

    public string Description { get; internal set; } = "";

    public string Value { get; internal set; } = "";

    public SemanticRange? Range { get; internal set; }

    public SemanticToggled? Toggled { get; internal set; }

    public bool? Expanded { get; internal set; }

    public bool Selected { get; internal set; }

    public bool Disabled { get; internal set; }

    /// <summary>A heading's level from 1, or 0.</summary>
    public int Level { get; internal set; }

    public string TestId { get; internal set; } = "";

    public SemanticSelection? Selection { get; internal set; }

    /// <summary>What assistive tech may ask of it.</summary>
    public IReadOnlyList<SemanticAction> Actions { get; internal set; } = [];

    /// <summary>Whether its descendants are clipped to its bounds: by its own node, or by one between it and them that isn't in the tree.</summary>
    public bool ClipsChildren { get; internal set; }

    /// <summary>Its rectangle in the surface's physical pixels.</summary>
    public Rect2F Bounds { get; internal set; }

    /// <summary>Whether it holds the primary user's focus.</summary>
    public bool Focused { get; internal set; }

    internal void Add(SemanticNode child)
    {
        children.Add(child);
    }

    /// <inheritdoc/>
    public override string ToString()
    {
        StringBuilder text = new StringBuilder();
        text.Append(Role);
        if (Name.Length > 0)
        {
            text.Append($" \"{Name}\"");
        }
        if (Value.Length > 0)
        {
            text.Append($" value=\"{Value}\"");
        }
        if (TestId.Length > 0)
        {
            text.Append($" test-id={TestId}");
        }
        if (Toggled != null)
        {
            text.Append($" toggled={Toggled}");
        }
        if (Expanded != null)
        {
            text.Append($" expanded={Expanded}");
        }
        if (Disabled)
        {
            text.Append(" disabled");
        }
        if (Focused)
        {
            text.Append(" focused");
        }
        if (Node != null)
        {
            text.Append($" (node {Node.Id})");
        }
        return text.ToString();
    }
}

/// <summary>A snapshot of one surface's semantics (<see cref="UiInput.SemanticsOf"/>): what assistive tech is shown, and what tests query by role and name. Queries are strict: <see cref="Get"/> wants exactly one match, as a user would find exactly one "OK" button.</summary>
public sealed class SemanticTree
{
    internal SemanticTree(SemanticNode root)
    {
        Root = root;
    }

    /// <summary>The surface's node, a <see cref="SemanticRole.Window"/>, holding each attached root's nodes in attach order.</summary>
    public SemanticNode Root { get; }

    /// <summary>The node with the primary user's focus, or null.</summary>
    public SemanticNode? Focus { get; internal set; }

    /// <summary>Whether the focus is on the first, or last, focusable node of the topmost navigation scope, and its edge doesn't wrap: Previous, or Next, would find nothing.</summary>
    public bool FocusFirst { get; internal set; }

    public bool FocusLast { get; internal set; }

    /// <summary>Every node, the root first, in reading order.</summary>
    public IEnumerable<SemanticNode> Nodes
    {
        get
        {
            Stack<SemanticNode> pending = new Stack<SemanticNode>();
            pending.Push(Root);
            while (pending.Count > 0)
            {
                SemanticNode node = pending.Pop();
                yield return node;
                for (int index = node.Children.Count - 1; index >= 0; index--)
                {
                    pending.Push(node.Children[index]);
                }
            }
        }
    }

    /// <summary>Every node matching all the filters given: a role, a name (exactly, or containing a substring), a value, a test id.</summary>
    public List<SemanticNode> All(SemanticRole? role = null, string? name = null, string? nameContains = null, string? value = null, string? testId = null)
    {
        return Nodes.Where(node => (role == null || node.Role == role) && (name == null || node.Name == name) && (nameContains == null || node.Name.Contains(nameContains, StringComparison.Ordinal)) && (value == null || node.Value == value) && (testId == null || node.TestId == testId)).ToList();
    }

    /// <summary>The one node matching the filters; throws, printing the tree, if none or several do.</summary>
    public SemanticNode Get(SemanticRole? role = null, string? name = null, string? nameContains = null, string? value = null, string? testId = null)
    {
        List<SemanticNode> found = All(role, name, nameContains, value, testId);
        if (found.Count != 1)
        {
            throw new InvalidOperationException($"Semantics: expected one node matching {Describe(role, name, nameContains, value, testId)}, found {found.Count}.\n{Dump()}");
        }
        return found[0];
    }

    /// <summary>The one node matching the filters, or null if none does; throws, printing the tree, if several do.</summary>
    public SemanticNode? Query(SemanticRole? role = null, string? name = null, string? nameContains = null, string? value = null, string? testId = null)
    {
        List<SemanticNode> found = All(role, name, nameContains, value, testId);
        if (found.Count > 1)
        {
            throw new InvalidOperationException($"Semantics: expected at most one node matching {Describe(role, name, nameContains, value, testId)}, found {found.Count}; to find several, use All.\n{Dump()}");
        }
        return found.Count == 1 ? found[0] : null;
    }

    /// <summary>The tree, one node a line, indented by depth.</summary>
    public string Dump()
    {
        StringBuilder text = new StringBuilder();
        DumpNode(Root, 0, text);
        return text.ToString();
    }

    private static void DumpNode(SemanticNode node, int depth, StringBuilder text)
    {
        text.Append(' ', depth * 2).Append(node).Append('\n');
        foreach (SemanticNode child in node.Children)
        {
            DumpNode(child, depth + 1, text);
        }
    }

    private static string Describe(SemanticRole? role, string? name, string? nameContains, string? value, string? testId)
    {
        List<string> parts = new List<string>();
        if (role != null)
        {
            parts.Add($"role {role}");
        }
        if (name != null)
        {
            parts.Add($"name \"{name}\"");
        }
        if (nameContains != null)
        {
            parts.Add($"name containing \"{nameContains}\"");
        }
        if (value != null)
        {
            parts.Add($"value \"{value}\"");
        }
        if (testId != null)
        {
            parts.Add($"test id {testId}");
        }
        return parts.Count == 0 ? "anything" : string.Join(", ", parts);
    }
}

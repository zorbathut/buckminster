using System;
using System.Collections.Generic;
using System.Linq;
using Buckminster.Input;

namespace Buckminster.Ui;

// Semantics: the tree assistive tech and tests see, derived from the node tree whenever it's asked for, and the actions assistive tech takes on it.
public sealed partial class UiInput
{
    // ARIA's rules, in one place. Roles named from their content take their descendants' text when unlabelled.
    private static bool NamedFromContent(SemanticRole role)
    {
        return role is SemanticRole.Button or SemanticRole.CheckBox or SemanticRole.Switch or SemanticRole.RadioButton or SemanticRole.Tab or SemanticRole.MenuItem or SemanticRole.ListItem or SemanticRole.Heading or SemanticRole.Tooltip;
    }

    // Roles whose range the user adjusts; a progress bar's range is only reported.
    private static bool Adjustable(SemanticRole role)
    {
        return role is SemanticRole.Slider;
    }

    // Roles whose children are presentational: their descendants are left out, except focusable ones, which stay reachable.
    private static bool PresentationalChildren(SemanticRole role)
    {
        return role is SemanticRole.Button or SemanticRole.CheckBox or SemanticRole.Switch or SemanticRole.RadioButton or SemanticRole.Slider or SemanticRole.Image or SemanticRole.ProgressIndicator or SemanticRole.Tab;
    }

    // Roles assistive tech may click, which arrives as Accept.
    private static bool Clickable(SemanticRole role)
    {
        return role is SemanticRole.Button or SemanticRole.CheckBox or SemanticRole.Switch or SemanticRole.RadioButton or SemanticRole.Tab or SemanticRole.MenuItem or SemanticRole.ListItem;
    }

    /// <summary>The semantics of everything on <paramref name="surface"/>, as of now: each attached root's nodes in attach order under one <see cref="SemanticRole.Window"/> node. A node is in it if it has semantics (its own <see cref="UiNode.Semantics"/> or its layout's <see cref="Layout.Describe"/>) or is focusable; other nodes are passed over and their children taken up by the nearest node that is in it. Unplaced nodes and anything under a modal are left out, and a popup sits right after the node that owns it, among that node's siblings, so it neither takes its owner's role as presentational nor sits inside its clip. Call between frames, after layout, as for drawing.</summary>
    public SemanticTree SemanticsOf(UiSurface surface)
    {
        ArgumentNullException.ThrowIfNull(surface);
        if (!surfaces.Contains(surface))
        {
            throw new ArgumentException("UI input: that surface isn't one of this input's.", nameof(surface));
        }
        CheckIdle(surface, "semantics");
        // Modality is cached per dispatch; the tree may have changed since the last one.
        modalities.Clear();
        SemanticNode window = new SemanticNode(null, null) { Role = SemanticRole.Window };
        SemanticTree tree = new SemanticTree(window);
        Dictionary<UiNode, List<UiNode>> popups = new Dictionary<UiNode, List<UiNode>>();
        List<UiNode> layerRoots = new List<UiNode>();
        foreach (UiRoot root in surface.RootList)
        {
            foreach (UiNode top in root.TopsInOrder())
            {
                if (top.RootInfo?.Popup is Popup popup)
                {
                    if (!popups.TryGetValue(popup.Owner, out List<UiNode>? owned))
                    {
                        owned = new List<UiNode>();
                        popups[popup.Owner] = owned;
                    }
                    owned.Add(top);
                }
                else
                {
                    layerRoots.Add(top);
                }
            }
        }
        Rect2F? bounds = null;
        foreach (UiNode top in layerRoots)
        {
            if (top.IsPlacedSelf)
            {
                Rect2F edges = top.PhysicalEdges();
                bounds = bounds is Rect2F so ? new Rect2F(Vector2F.Min(so.Min, edges.Min), Vector2F.Max(so.Max, edges.Max)) : edges;
            }
            Describe(top, window, popups, presentational: false, tree);
        }
        window.Bounds = bounds ?? default;
        window.Actions = [];
        (tree.FocusFirst, tree.FocusLast) = AtScopeEdges(tree.Focus?.Node);
        modalities.Clear();
        return tree;
    }

    // One node and what's beneath it: the node joins the tree if it has semantics or is focusable, else its children go to `parent`. Under a presentational role only focusable nodes join.
    private void Describe(UiNode node, SemanticNode parent, Dictionary<UiNode, List<UiNode>> popups, bool presentational, SemanticTree tree)
    {
        // A tooltip's box is left out: its text is the described node's description.
        if (!node.IsPlacedSelf || node.RootInfo?.Popup?.Transient == true)
        {
            return;
        }
        bool inert = IsInert(node);
        Semantics? merged = MergedSemantics(node);
        bool focusable = node.Focusable != Focusable.None;
        SemanticNode container = parent;
        bool childrenPresentational = presentational;
        if (!inert && (merged != null || focusable) && (!presentational || focusable))
        {
            SemanticNode described = Described(node, parent, merged);
            parent.Add(described);
            if (described.Focused)
            {
                tree.Focus = described;
            }
            container = described;
            childrenPresentational = PresentationalChildren(described.Role);
        }
        else if (!inert && node.ClipsDescendants)
        {
            // A clip on a node left out still clips what's beneath it; the nearest node in the tree carries it.
            parent.ClipsChildren = true;
        }
        foreach (UiNode child in node.ChildrenInPaintOrder)
        {
            Describe(child, container, popups, childrenPresentational, tree);
        }
        if (popups.TryGetValue(node, out List<UiNode>? owned))
        {
            // A popup is a place of its own, beside its owner: a button's menu isn't the button's presentational content, nor clipped by the list the button scrolls in.
            foreach (UiNode content in owned)
            {
                Describe(content, parent, popups, presentational: false, tree);
            }
        }
    }

    private static Semantics? MergedSemantics(UiNode node)
    {
        Semantics? described = node.Layout?.Describe();
        Semantics? merged = node.Semantics != null ? node.Semantics.Over(described) : described;
        if (node.Tooltip?.Text is string tip && merged?.Description == null)
        {
            merged = (merged ?? new Semantics()) with { Description = tip };
        }
        return merged;
    }

    private SemanticNode Described(UiNode node, SemanticNode parent, Semantics? merged)
    {
        SemanticRole role = merged?.Role ?? SemanticRole.Group;
        bool disabled = !node.IsEnabled;
        SemanticNode described = new SemanticNode(node, parent)
        {
            Role = role,
            // A focusable node with no semantics of its own is a group named for what it holds, so it's never read as nothing.
            Name = merged?.Label ?? (merged == null || NamedFromContent(role) ? ContentText(node, merged) : ""),
            Description = merged?.Description ?? "",
            Value = merged?.Value ?? "",
            Range = merged?.Range,
            Toggled = merged?.Toggled,
            Expanded = merged?.Expanded,
            Selected = merged?.Selected ?? false,
            Disabled = disabled,
            Level = merged?.Level ?? 0,
            TestId = merged?.TestId ?? "",
            Selection = merged?.Selection,
            ClipsChildren = node.ClipsDescendants,
            Bounds = node.PhysicalEdges(),
            Focused = PrimaryUser.Focused == node,
        };
        List<SemanticAction> actions = new List<SemanticAction>();
        if (node.Focusable != Focusable.None && CanFocus(node))
        {
            actions.Add(SemanticAction.Focus);
        }
        if (!disabled && Clickable(role))
        {
            actions.Add(SemanticAction.Click);
        }
        actions.Add(SemanticAction.ScrollIntoView);
        if (!disabled && (role == SemanticRole.TextInput || role == SemanticRole.MultilineTextInput || (described.Range != null && Adjustable(role))))
        {
            actions.Add(SemanticAction.SetValue);
        }
        if (!disabled && Adjustable(role) && described.Range is SemanticRange range && range.Step > 0)
        {
            actions.Add(SemanticAction.Increment);
            actions.Add(SemanticAction.Decrement);
        }
        if (!disabled && described.Expanded is bool expanded)
        {
            actions.Add(expanded ? SemanticAction.Collapse : SemanticAction.Expand);
        }
        described.Actions = actions;
        return described;
    }

    // The text a node's descendants show, for a name from content: a labelled descendant gives its label, a text its text, anything else what it holds. A focusable descendant is a control of its own (a tab's close button), so it gives nothing.
    private static string ContentText(UiNode node, Semantics? merged)
    {
        List<string> parts = new List<string>();
        // A node's own text comes first: a text given the role of a button is named by what it says.
        if (node.Layout?.Describe() is Semantics own && own.Role == SemanticRole.Label && !string.IsNullOrEmpty(own.Value))
        {
            parts.Add(own.Value);
        }
        foreach (UiNode child in node.ChildrenInPaintOrder)
        {
            CollectText(child, parts);
        }
        return string.Join(" ", parts);
    }

    private static void CollectText(UiNode node, List<string> parts)
    {
        if (!node.IsPlacedSelf || node.Focusable != Focusable.None)
        {
            return;
        }
        Semantics? merged = MergedSemantics(node);
        if (merged?.Label is string label)
        {
            if (label.Length > 0)
            {
                parts.Add(label);
            }
            return;
        }
        if (merged?.Role == SemanticRole.Label && merged.Value is string text)
        {
            if (text.Length > 0)
            {
                parts.Add(text);
            }
            return;
        }
        foreach (UiNode child in node.ChildrenInPaintOrder)
        {
            CollectText(child, parts);
        }
    }

    // Whether Previous, or Next, would find nowhere to go: nothing to navigate, or focus on the first, or last, focusable of the topmost navigation scope, whose edge doesn't wrap. Accepted limitation: nested scopes that wrap or stop inside it, and bindings that put Next on another key, aren't seen.
    private (bool First, bool Last) AtScopeEdges(UiNode? focused)
    {
        UiNode? top = TopNavigationScope(AllTops());
        if (top == null)
        {
            return (true, true);
        }
        if (top.NavEdge == NavEdge.Wrap || focused == null)
        {
            return (false, false);
        }
        List<UiNode> focusables = FocusablesIn(top);
        return (focusables.Count > 0 && focusables[0] == focused, focusables.Count > 0 && focusables[^1] == focused);
    }

    /// <summary>Does what assistive tech asks of <paramref name="node"/>, as the primary user: what a platform reports, and what tests use to act as a screen reader would. Focus moves focus there (<see cref="FocusCause.Assistive"/>); ScrollIntoView scrolls it into view; Click is Accept, focusing the node first if it can take focus, then pressed and released on the way Accept goes from a focused node, so a handler on an ancestor hears it, without disturbing a key the user holds; the rest go to the node's behaviours (<see cref="InputBehavior.Assist"/>), with <paramref name="number"/> or <paramref name="text"/> for SetValue. A request for a node that has gone, been disabled or gone under a modal is dropped, since assistive tech acts on a tree a frame old.</summary>
    public void Perform(UiNode node, SemanticAction action, double? number = null, string? text = null)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (!Enum.IsDefined(action))
        {
            throw new ArgumentOutOfRangeException(nameof(action), action, "Not a SemanticAction.");
        }
        if (node.Root?.Input != this)
        {
            throw new ArgumentException($"UI input: node {node.Id} is in a root this input doesn't serve.", nameof(node));
        }
        Run(() =>
        {
            // Expected: assistive tech saw the node a frame ago.
            if (!Reachable(node))
            {
                return 0;
            }
            UiUser user = PrimaryUser;
            switch (action)
            {
                case SemanticAction.Focus:
                    AssistFocus(user, node);
                    break;
                case SemanticAction.ScrollIntoView:
                    Reveal(node);
                    break;
                case SemanticAction.Click:
                    AssistFocus(user, node);
                    AssistClick(user, node);
                    break;
                default:
                    AssistRequest(new SemanticRequest(user, node, action, number ?? 0, text ?? ""));
                    break;
            }
            return 0;
        });
    }

    // Focus where it can go; a node that can't take it (not focusable, or under the navigation scope holding focus) is acted on without it.
    private void AssistFocus(UiUser user, UiNode node)
    {
        if (!CanFocus(node))
        {
            return;
        }
        UiNode? top = TopNavigationScope(AllTops());
        if (top != null && Below(node, top))
        {
            return;
        }
        Focus(user, node, reveal: true, keepCross: false, FocusCause.Assistive);
    }

    // Accept, pressed then released, from `node` as if it were focused: previews from the outside in, then up from the node. Neither press nor release goes through the key-ownership tables, so a key the user holds keeps its owner.
    private void AssistClick(UiUser user, UiNode node)
    {
        List<UiNode> path = new List<UiNode>();
        for (UiNode? walk = node; walk != null && !IsInert(walk); walk = walk.InputParent)
        {
            path.Add(walk);
        }
        NavInput input = new NavInput(user, NavAction.Accept, NavPhase.Pressed, false, node);
        NavOwner? taken = null;
        for (int index = path.Count - 1; index >= 0 && taken == null; index--)
        {
            taken = OfferNav(path[index], input, preview: true);
        }
        for (int index = 0; index < path.Count && taken == null; index++)
        {
            taken = OfferNav(path[index], input, preview: false);
        }
        if (taken == null)
        {
            // Only a node whose role says it can be clicked is offered as clickable; a click on another was asked of a tree a frame old.
            if (MergedSemantics(node)?.Role is SemanticRole role && Clickable(role))
            {
                Log.Warn($"UI: assistive tech clicked node {node.Id} ({role}), and nothing took Accept; a node that says it can be clicked should activate on Accept.", "ui");
            }
            return;
        }
        NavFollow(user, taken, NavPhase.Released, cancelled: false);
    }

    private void AssistRequest(SemanticRequest request)
    {
        foreach (InputBehavior behavior in BehaviorsOf(request.Node))
        {
            if (!Reachable(request.Node))
            {
                return;
            }
            Call(request.Node, "semantic request", () => behavior.Assist(request));
            if (request.IsUsed)
            {
                return;
            }
        }
        // Expected: assistive tech asks of a tree a frame old (Expand on a node that has just expanded, Increment at the bound), so what nothing takes is dropped.
    }
}

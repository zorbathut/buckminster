using System;
using System.Collections.Generic;
using Buckminster.Input;

namespace Buckminster.Ui;

// Keys, navigation and focus: the half of UiInput a user drives without a pointer.
public sealed partial class UiInput
{
    // A real pointer move this far (surface pixels) since focus was last shown hides it again.
    internal const float FocusVisibleSlop = 8;

    // How many rounds a step's tail may take settling focus requests and the callbacks they cause, before it gives up as a loop.
    private const int SettleRounds = 8;

    // Programmatic focus asked for during a step, applied when the step's dispatch is done.
    private readonly List<(UiUser User, UiNode? Node)> focusRequests = new List<(UiUser, UiNode?)>();
    // The nodes a held Accept presses (UiNode.IsPressed), as EnsureAcceptPressed last settled them.
    private HashSet<UiNode> acceptPressed = new HashSet<UiNode>();
    private HashSet<UiNode> acceptSpare = new HashSet<UiNode>();

    /// <summary>A key went down, repeated or came up for <paramref name="user"/>. A fresh press goes to the focused node's behaviours (preview from the outermost node in, then up from the focused node; with nothing focused, from the topmost navigation scope's root); unused, the user's <see cref="UiUser.Bindings"/> may turn it into a <see cref="NavAction"/>, routed the same way, whose default (directions, Next, Previous) moves focus. Whoever took the press takes its repeats and release, and a press the UI didn't use is the game's until its release, whatever opens meanwhile.</summary>
    public InputResult Key(UiUser user, KeyEventData key)
    {
        CheckUser(user);
        return Run(() =>
        {
            if (key.Pressed && !key.Repeat && user.Bindings.TryGet(key.Code, key.Modifiers, out NavAction bound) && bound == NavAction.Back)
            {
                DismissTooltips(user);
            }
            user.KeyOwners.TryGetValue(key.Code, out KeyOwner? owner);
            if (key.Pressed && !key.Repeat && owner == null)
            {
                return KeyDown(user, key);
            }
            if (owner == null)
            {
                // Expected: the press came before this context saw the key, so it is the game's.
                return InputResult.Unused;
            }
            if (!key.Pressed)
            {
                user.KeyOwners.Remove(key.Code);
            }
            // A fresh press of a key still held (a lost release, a platform repeating it) is that press's repeat.
            KeyEventData follow = key.Pressed ? new KeyEventData(key.Code, key.Character, true, true, false, key.Modifiers) : key;
            return KeyFollow(user, follow, owner);
        });
    }

    /// <summary>Whether the UI took the press of <paramref name="code"/>, still held, for <paramref name="user"/>: a behaviour or a navigation action used it, or a modal blocked it. False for a key not held and for one whose press was the game's, which stays the game's until its release.</summary>
    public bool IsKeyTaken(UiUser user, KeyCode code)
    {
        CheckUser(user);
        return user.KeyOwners.TryGetValue(code, out KeyOwner? owner) && owner.Result != InputResult.Unused;
    }

    /// <summary>A navigation action for <paramref name="user"/> from a source other than keys (a gamepad), with its phase: a press is routed like a key's, and its repeats and release follow whoever took the press. <paramref name="cancelled"/> marks a release the user didn't make.</summary>
    public InputResult Navigate(UiUser user, NavAction action, NavPhase phase, bool cancelled)
    {
        CheckUser(user);
        if (!Enum.IsDefined(action))
        {
            throw new ArgumentOutOfRangeException(nameof(action), action, "Not a NavAction.");
        }
        if (!Enum.IsDefined(phase))
        {
            throw new ArgumentOutOfRangeException(nameof(phase), phase, "Not a NavPhase.");
        }
        if (cancelled && phase != NavPhase.Released)
        {
            throw new ArgumentException("UI input: only a release can be cancelled.", nameof(cancelled));
        }
        return Run(() =>
        {
            if (action == NavAction.Back && phase == NavPhase.Pressed)
            {
                DismissTooltips(user);
            }
            user.NavOwners.TryGetValue(action, out NavOwner? held);
            if (phase == NavPhase.Pressed && held == null)
            {
                NavOwner owner = NavPress(user, action);
                user.NavOwners[action] = owner;
                return owner.Result;
            }
            if (held == null)
            {
                // Expected: the press came before this context saw it.
                return InputResult.Unused;
            }
            if (phase == NavPhase.Released)
            {
                user.NavOwners.Remove(action);
            }
            // A second press with the first still held is its repeat.
            return NavFollow(user, held, phase == NavPhase.Pressed ? NavPhase.Repeat : phase, cancelled);
        });
    }

    // ---------- Keys

    private InputResult KeyDown(UiUser user, KeyEventData key)
    {
        List<UiNode> path = FocusPath(user);
        if (path.Count > 0)
        {
            KeyInput input = new KeyInput(user, key, path[0]);
            for (int index = path.Count - 1; index >= 0; index--)
            {
                if (OfferKey(user, path[index], input, preview: true))
                {
                    return InputResult.Used;
                }
            }
            for (int index = 0; index < path.Count; index++)
            {
                if (OfferKey(user, path[index], input, preview: false))
                {
                    return InputResult.Used;
                }
            }
        }
        if (user.Bindings.TryGet(key.Code, key.Modifiers, out NavAction action))
        {
            NavOwner nav = NavPress(user, action);
            if (nav.Result != InputResult.Unused)
            {
                user.KeyOwners[key.Code] = KeyOwner.ForNav(nav);
                return nav.Result;
            }
        }
        KeyOwner rest = AnyModal() ? KeyOwner.Blocked : KeyOwner.Game;
        user.KeyOwners[key.Code] = rest;
        return rest.Result;
    }

    private bool OfferKey(UiUser user, UiNode node, KeyInput input, bool preview)
    {
        foreach (InputBehavior behavior in BehaviorsOf(node))
        {
            if (!Reachable(node))
            {
                return false;
            }
            input.Node = node;
            Call(node, preview ? "preview key" : "key", () =>
            {
                if (preview)
                {
                    behavior.PreviewKey(input);
                }
                else
                {
                    behavior.Key(input);
                }
            });
            if (input.IsUsed)
            {
                user.KeyOwners[input.Key.Code] = KeyOwner.Of(node, behavior);
                ShowFocus(user, true);
                return true;
            }
        }
        return false;
    }

    private InputResult KeyFollow(UiUser user, KeyEventData key, KeyOwner owner)
    {
        if (owner.Nav != null)
        {
            return NavFollow(user, owner.Nav, key.Pressed ? NavPhase.Repeat : NavPhase.Released, key.Cancelled);
        }
        if (owner.Behavior is InputBehavior behavior && owner.Node is UiNode node && Reachable(node))
        {
            KeyInput input = new KeyInput(user, key, node);
            Call(node, "key", () => behavior.Key(input));
        }
        // A key whose owner has gone is swallowed: it was the UI's.
        return owner.Result;
    }

    // ---------- Navigation

    private NavOwner NavPress(UiUser user, NavAction action)
    {
        List<UiNode> path = FocusPath(user);
        if (path.Count > 0)
        {
            NavInput input = new NavInput(user, action, NavPhase.Pressed, false, path[0]);
            for (int index = path.Count - 1; index >= 0; index--)
            {
                NavOwner? taken = OfferNav(path[index], input, preview: true);
                if (taken != null)
                {
                    ShowFocus(user, true);
                    return taken;
                }
            }
            for (int index = 0; index < path.Count; index++)
            {
                NavOwner? taken = OfferNav(path[index], input, preview: false);
                if (taken != null)
                {
                    ShowFocus(user, true);
                    return taken;
                }
            }
        }
        if (IsMove(action) && user.Focused != null && IsNavigable(user.Focused))
        {
            ShowFocus(user, true);
            MoveFocus(user, action);
            return NavOwner.Default(action);
        }
        return AnyModal() ? NavOwner.Blocked : NavOwner.Game;
    }

    private NavOwner? OfferNav(UiNode node, NavInput input, bool preview)
    {
        foreach (InputBehavior behavior in BehaviorsOf(node))
        {
            if (!Reachable(node))
            {
                return null;
            }
            input.Node = node;
            Call(node, preview ? "preview navigate" : "navigate", () =>
            {
                if (preview)
                {
                    behavior.PreviewNavigate(input);
                }
                else
                {
                    behavior.Navigate(input);
                }
            });
            if (input.IsUsed)
            {
                return NavOwner.Of(node, behavior, input.Action);
            }
        }
        return null;
    }

    private InputResult NavFollow(UiUser user, NavOwner owner, NavPhase phase, bool cancelled)
    {
        if (owner.Behavior is InputBehavior behavior && owner.Node is UiNode node && owner.Action is NavAction action)
        {
            if (Reachable(node))
            {
                NavInput input = new NavInput(user, action, phase, cancelled, node);
                Call(node, "navigate", () => behavior.Navigate(input));
            }
        }
        else if (owner.MovesFocus && owner.Action is NavAction move && phase == NavPhase.Repeat && user.Focused != null && IsNavigable(user.Focused))
        {
            MoveFocus(user, move);
        }
        return owner.Result;
    }

    private static bool IsMove(NavAction action)
    {
        return action != NavAction.Accept && action != NavAction.Back;
    }

    // From the focused node up, through popup owners, stopping at anything a modal covers; with nothing focused, the topmost navigation scope's root, so Back still reaches a dialog with nothing focusable in it.
    private List<UiNode> FocusPath(UiUser user)
    {
        List<UiNode> path = new List<UiNode>();
        UiNode? start = user.Focused ?? TopNavigationRoot(AllTops());
        for (UiNode? walk = start; walk != null && !IsInert(walk); walk = walk.InputParent)
        {
            path.Add(walk);
        }
        return path;
    }

    // Directional and sequential moves, inside the focused node's scope and out through edges that let it.
    private void MoveFocus(UiUser user, NavAction action)
    {
        UiNode current = user.Focused!;
        bool sequential = action == NavAction.Next || action == NavAction.Previous;
        if (!sequential)
        {
            NavNeighbor neighbor = current.Neighbor(action);
            if (neighbor.Blocked)
            {
                FailNavigation(user, ScopeOf(current), action);
                return;
            }
            if (neighbor.Target is UiNode target)
            {
                if (CanFocus(target) && target.IsPlaced)
                {
                    FocusMoved(user, current, target, keepCross: false, FocusCause.Directional);
                    return;
                }
                if (!IsAttached(target))
                {
                    Log.ErrorOnce($"UI input: node {current.Id}'s {action} neighbour, node {target.Id}, isn't placed in a root this input serves; navigation searches instead.", "ui", (current, action));
                }
            }
        }
        UiNode innermost = ScopeOf(current);
        Rect2F from = current.AbsoluteRect;
        float cross = CrossPosition(user, current, action);
        for (UiNode? scope = innermost; scope != null; scope = EnclosingScope(scope))
        {
            UiNode? found = Search(scope, current, from, cross, action, wrap: false);
            if (found == null && scope.NavEdge == NavEdge.Wrap)
            {
                found = Search(scope, current, from, cross, action, wrap: true);
            }
            if (found != null)
            {
                FocusMoved(user, current, found, keepCross: !sequential, sequential ? FocusCause.Sequential : FocusCause.Directional);
                if (!sequential && user.PreferredFor == user.Focused)
                {
                    user.PreferredCross = cross;
                }
                return;
            }
            if (scope.NavEdge != NavEdge.Exit)
            {
                break;
            }
        }
        FailNavigation(user, innermost, action);
    }

    // Focus arriving by navigation: entering a scope that remembers a focus, or has a default, goes there instead.
    private void FocusMoved(UiUser user, UiNode from, UiNode target, bool keepCross, FocusCause cause)
    {
        UiNode landing = target;
        UiNode? entered = null;
        for (UiNode scope = ScopeOf(target); !Contains(scope, from) && scope.Parent != null; scope = ScopeOf(scope))
        {
            entered = scope;
        }
        if (entered != null && Restore(user, entered) is UiNode restored)
        {
            landing = restored;
            keepCross = false;
        }
        Focus(user, landing, reveal: true, keepCross, cause);
    }

    private static bool Contains(UiNode ancestor, UiNode node)
    {
        for (UiNode? walk = node; walk != null; walk = walk.Parent)
        {
            if (walk == ancestor)
            {
                return true;
            }
        }
        return false;
    }

    private void FailNavigation(UiUser user, UiNode scope, NavAction action)
    {
        NavFailure failure = new NavFailure(user, action, scope);
        foreach (InputBehavior behavior in BehaviorsOf(scope))
        {
            Queue(scope, "navigation failed", () => behavior.NavigationFailed(failure));
        }
    }

    // The position across the move's axis that a run of moves along one axis keeps (a caret's preferred column).
    private static float CrossPosition(UiUser user, UiNode current, NavAction action)
    {
        Rect2F rect = current.AbsoluteRect;
        bool vertical = action == NavAction.Up || action == NavAction.Down;
        if (user.PreferredFor == current && user.PreferredVertical == vertical)
        {
            return user.PreferredCross;
        }
        user.PreferredVertical = vertical;
        return vertical ? (rect.Min.X + rect.Max.X) / 2 : (rect.Min.Y + rect.Max.Y) / 2;
    }

    private UiNode? Search(UiNode scope, UiNode current, Rect2F from, float cross, NavAction action, bool wrap)
    {
        List<UiNode> candidates = FocusablesIn(scope);
        if (action == NavAction.Next || action == NavAction.Previous)
        {
            int index = candidates.IndexOf(current);
            int next = wrap ? (action == NavAction.Next ? 0 : candidates.Count - 1) : index < 0 ? -1 : index + (action == NavAction.Next ? 1 : -1);
            return next >= 0 && next < candidates.Count && candidates[next] != current ? candidates[next] : null;
        }
        if (wrap)
        {
            // Search again from just outside the scope's opposite edge.
            Rect2F bounds = scope.AbsoluteRect;
            Vector2F size = from.Size;
            from = action switch
            {
                NavAction.Down => Rect2F.FromMinSize(new Vector2F(from.Min.X, bounds.Min.Y - size.Y - 1), size),
                NavAction.Up => Rect2F.FromMinSize(new Vector2F(from.Min.X, bounds.Max.Y + 1), size),
                NavAction.Right => Rect2F.FromMinSize(new Vector2F(bounds.Min.X - size.X - 1, from.Min.Y), size),
                _ => Rect2F.FromMinSize(new Vector2F(bounds.Max.X + 1, from.Min.Y), size),
            };
        }
        bool vertical = action == NavAction.Up || action == NavAction.Down;
        UiNode? best = null;
        (float Along, float Far, float Off) bestFit = default;
        foreach (UiNode candidate in candidates)
        {
            if (candidate == current)
            {
                continue;
            }
            Rect2F rect = candidate.AbsoluteRect;
            if (!Beyond(from, rect, action, out float along, out float far))
            {
                continue;
            }
            float min = vertical ? rect.Min.X : rect.Min.Y;
            float max = vertical ? rect.Max.X : rect.Max.Y;
            float off = cross < min ? min - cross : cross >= max ? cross - max : 0;
            (float, float, float) fit = (along, far, off);
            if (best == null || Better(fit, bestFit))
            {
                best = candidate;
                bestFit = fit;
            }
        }
        return best;
    }

    // Android's beam rule: a candidate the preferred position runs through beats one it misses, unless it starts beyond the other's far edge; otherwise the nearest along the move wins, distance across it counting double.
    private static bool Better((float Along, float Far, float Off) a, (float Along, float Far, float Off) b)
    {
        bool aIn = a.Off == 0;
        bool bIn = b.Off == 0;
        if (aIn && !bIn && a.Along < b.Far)
        {
            return true;
        }
        if (bIn && !aIn && b.Along < a.Far)
        {
            return false;
        }
        return a.Along + 2 * a.Off < b.Along + 2 * b.Off;
    }

    // Whether `rect` lies past `from` in the direction, how far its near edge is, and how far its far edge.
    private static bool Beyond(Rect2F from, Rect2F rect, NavAction action, out float along, out float far)
    {
        Vector2F fromCenter = (from.Min + from.Max) * 0.5f;
        Vector2F center = (rect.Min + rect.Max) * 0.5f;
        switch (action)
        {
            case NavAction.Down:
                along = Math.Max(0, rect.Min.Y - from.Max.Y);
                far = rect.Max.Y - from.Max.Y;
                return center.Y > fromCenter.Y && rect.Min.Y > from.Min.Y;
            case NavAction.Up:
                along = Math.Max(0, from.Min.Y - rect.Max.Y);
                far = from.Min.Y - rect.Min.Y;
                return center.Y < fromCenter.Y && rect.Max.Y < from.Max.Y;
            case NavAction.Right:
                along = Math.Max(0, rect.Min.X - from.Max.X);
                far = rect.Max.X - from.Max.X;
                return center.X > fromCenter.X && rect.Min.X > from.Min.X;
            default:
                along = Math.Max(0, from.Min.X - rect.Max.X);
                far = from.Min.X - rect.Min.X;
                return center.X < fromCenter.X && rect.Max.X < from.Max.X;
        }
    }

    // ---------- Focus

    // Checked now as far as it can be (the node is one this input serves and is focusable); the rest when it applies, after the step's dispatch, once a node made in the same handler may be laid out.
    internal void RequestFocus(UiUser user, UiNode? node)
    {
        CheckUser(user);
        if (node != null && (node.Focusable == Focusable.None || node.Root?.Input != this))
        {
            throw new ArgumentException($"UI input: node {node.Id} can't take focus: it {(node.Focusable == Focusable.None ? "isn't focusable" : "is in a root this input doesn't serve")}.", nameof(node));
        }
        if (busy)
        {
            focusRequests.Add((user, node));
            return;
        }
        Run(() =>
        {
            focusRequests.Add((user, node));
            return 0;
        });
    }

    // Applies programmatic focus. One that can't apply is reported, never dropped quietly.
    private void ApplyFocusRequests()
    {
        while (focusRequests.Count > 0)
        {
            (UiUser user, UiNode? node) = focusRequests[0];
            focusRequests.RemoveAt(0);
            if (node == null)
            {
                Focus(user, null, reveal: false, keepCross: false, FocusCause.Code);
                continue;
            }
            if (!CanFocus(node))
            {
                Log.Error($"UI input: focus on node {node.Id} was dropped: when it applied, the node wasn't in an attached tree, enabled and clear of any modal.", "ui");
                continue;
            }
            UiNode? top = TopNavigationScope(AllTops());
            if (top != null && Below(node, top))
            {
                Log.Error($"UI input: focus on node {node.Id} was dropped: it is under navigation scope node {top.Id}, which holds focus while it has anything focusable.", "ui");
                continue;
            }
            Focus(user, node, reveal: true, keepCross: false, FocusCause.Code);
        }
    }

    private void Focus(UiUser user, UiNode? node, bool reveal, bool keepCross, FocusCause cause)
    {
        UiNode? old = user.Focused;
        if (old == node)
        {
            return;
        }
        user.Focused = node;
        user.PreferredFor = keepCross ? node : null;
        RepaintFocusChain(old);
        RepaintFocusChain(node);
        if (old != null)
        {
            FocusChange lost = new FocusChange(user, old, false, cause);
            foreach (InputBehavior behavior in BehaviorsOf(old))
            {
                Queue(old, "focus change", () => behavior.FocusChanged(lost));
            }
        }
        user.FocusTrail.Clear();
        if (node == null)
        {
            return;
        }
        // Memory stays within the node's own tree: focusing a popup's item never overwrites what its owner's scopes remember.
        for (UiNode scope = ScopeOf(node); ; scope = ScopeOf(scope))
        {
            user.Remembered[scope] = node;
            if (scope.Parent == null)
            {
                break;
            }
        }
        // Where to come back to: the node's scopes inside out, then, from popup content, its opener and the opener's scopes.
        UiNode? place = node;
        while (place != null)
        {
            UiNode scope = ScopeOf(place);
            user.FocusTrail.Add((scope, false));
            if (scope.Parent != null)
            {
                place = scope;
            }
            else if (scope.RootInfo?.Popup is Popup popup)
            {
                user.FocusTrail.Add((popup.Owner, true));
                place = popup.Owner;
            }
            else
            {
                place = null;
            }
        }
        FocusChange gained = new FocusChange(user, node, true, cause);
        foreach (InputBehavior behavior in BehaviorsOf(node))
        {
            Queue(node, "focus change", () => behavior.FocusChanged(gained));
        }
        if (reveal && node.IsPlaced)
        {
            Reveal(node);
        }
    }

    // Whether any user focuses node with focus visible, so its look draws its focus ring.
    internal bool ShowsFocus(UiNode node)
    {
        foreach (UiUser user in users)
        {
            if (user.Focused == node && user.FocusVisible)
            {
                return true;
            }
        }
        return false;
    }

    // The invariant on held Accepts, settled at the end of every call: a node is pressed by Accept while a user holds an Accept whose press its behaviour took and it could still hear it (placed, enabled, not inert).
    private void EnsureAcceptPressed()
    {
        HashSet<UiNode> held = acceptSpare;
        held.Clear();
        foreach (UiUser user in users)
        {
            if (user.NavOwners.TryGetValue(NavAction.Accept, out NavOwner? nav))
            {
                AddAcceptHolder(nav, held);
            }
            foreach (KeyOwner key in user.KeyOwners.Values)
            {
                if (key.Nav != null)
                {
                    AddAcceptHolder(key.Nav, held);
                }
            }
        }
        foreach (UiNode node in acceptPressed)
        {
            if (!held.Contains(node))
            {
                node.AcceptHeld = false;
                node.InputStateChanged();
            }
        }
        foreach (UiNode node in held)
        {
            if (!node.AcceptHeld)
            {
                node.AcceptHeld = true;
                node.InputStateChanged();
            }
        }
        acceptSpare = acceptPressed;
        acceptPressed = held;
    }

    private void AddAcceptHolder(NavOwner owner, HashSet<UiNode> held)
    {
        if (owner.Action == NavAction.Accept && owner.Behavior != null && owner.Node is UiNode node && Reachable(node))
        {
            held.Add(node);
        }
    }

    private static void RepaintFocusChain(UiNode? node)
    {
        for (UiNode? walk = node; walk != null; walk = walk.InputParent)
        {
            walk.InputStateChanged();
        }
    }

    // Asks every layout above the node to bring it into view, each told where it will be after the ones inside it moved their content.
    private static void Reveal(UiNode node)
    {
        Reveal(node, new Rect2F(Vector2F.Zero, node.Size));
    }

    // The same for a rect inside the node (a text field's caret), in its own units from its top-left. The rect is carried in the root's units, and each layout sees it in its own node's.
    internal static void Reveal(UiNode node, Rect2F local)
    {
        (Vector2F at, float unit) = node.Frame();
        Rect2F rect = new Rect2F(at + local.Min * unit, at + local.Max * unit);
        for (UiNode? ancestor = node.Parent; ancestor != null; ancestor = ancestor.Parent)
        {
            if (ancestor.Layout == null)
            {
                continue;
            }
            (Vector2F origin, float ancestorUnit) = ancestor.Frame();
            Vector2F shift = ancestor.Layout.Reveal(new Rect2F((rect.Min - origin) / ancestorUnit, (rect.Max - origin) / ancestorUnit)) * ancestorUnit;
            rect = new Rect2F(rect.Min + shift, rect.Max + shift);
        }
    }

    private void ShowFocus(UiUser user, bool visible)
    {
        if (user.FocusVisible == visible)
        {
            return;
        }
        user.FocusVisible = visible;
        user.FocusShownAt = null;
        RepaintFocusChain(user.Focused);
    }

    // A real pointer hides the focus once it has moved a little (or pressed): the user is pointing, not navigating.
    private void PointerUsed(Pointer pointer, Vector2F position, bool press)
    {
        UiUser user = pointer.User;
        if (!user.FocusVisible)
        {
            return;
        }
        if (press)
        {
            ShowFocus(user, false);
            return;
        }
        user.FocusShownAt ??= position;
        Vector2F moved = position - user.FocusShownAt.Value;
        if (MathF.Abs(moved.X) > FocusVisibleSlop || MathF.Abs(moved.Y) > FocusVisibleSlop)
        {
            ShowFocus(user, false);
        }
    }

    // A UI press gives focus to the nearest press-focusable node on its path (one under a navigation scope that holds focus can't take it); a press the game took ends focus a press had given in a layer without navigation (a HUD text field), so the keys go back to the game.
    private void PressFocus(Pointer pointer, HitPath path, bool ui)
    {
        UiUser user = pointer.User;
        if (!ui)
        {
            if (user.Focused != null && !IsNavigable(user.Focused))
            {
                Focus(user, null, reveal: false, keepCross: false, FocusCause.Press);
            }
            return;
        }
        UiNode? top = TopNavigationScope(AllTops());
        foreach (UiNode node in path.Nodes)
        {
            if (node.Focusable == Focusable.NavigationAndPress && CanFocus(node) && (top == null || !Below(node, top)))
            {
                Focus(user, node, reveal: false, keepCross: false, FocusCause.Press);
                return;
            }
        }
    }

    // The invariant, at every step: a focused node that can't hold focus gives way to the nearest place it can come back to (its scopes' remembered nodes, defaults and first focusables, inside out, then a popup's opener); and the topmost navigation scope with anything focusable holds each user's focus, unless it is in something above that scope.
    private void EnsureFocus()
    {
        List<UiNode> tops = AllTops();
        UiNode? topScope = TopNavigationScope(tops);
        foreach (UiUser user in users)
        {
            PruneRemembered(user);
            if (user.Focused != null && !CanFocus(user.Focused))
            {
                UiNode? back = null;
                foreach ((UiNode place, bool opener) in user.FocusTrail)
                {
                    if (opener)
                    {
                        back = CanFocus(place) && place.IsPlaced ? place : null;
                    }
                    else if (TopOf(place).RootInfo != null && place.IsPlaced)
                    {
                        back = Restore(user, place);
                    }
                    if (back != null)
                    {
                        break;
                    }
                }
                Focus(user, back, reveal: true, keepCross: false, FocusCause.Restore);
            }
            if (topScope == null)
            {
                continue;
            }
            UiNode? focused = user.Focused;
            if (focused != null && tops.IndexOf(TopOf(focused)) >= tops.IndexOf(topScope))
            {
                continue;
            }
            Focus(user, Restore(user, topScope), reveal: true, keepCross: false, FocusCause.Restore);
        }
    }

    // Where focus goes on entering or coming back to a scope: what it last held there, its default, its first focusable.
    private UiNode? Restore(UiUser user, UiNode scope)
    {
        if (user.Remembered.TryGetValue(scope, out UiNode? remembered) && CanFocus(remembered) && remembered.IsPlaced && Contains(scope, remembered))
        {
            return remembered;
        }
        if (scope.DefaultFocus is UiNode fallback)
        {
            if (!Contains(scope, fallback))
            {
                Log.ErrorOnce($"UI input: node {scope.Id}'s DefaultFocus, node {fallback.Id}, isn't inside it; it is ignored.", "ui", (scope, fallback));
            }
            else if (CanFocus(fallback) && fallback.IsPlaced)
            {
                return fallback;
            }
        }
        return FirstFocusable(scope);
    }

    // Closed popups and dropped subtrees: their memory goes, so it holds nothing alive.
    private static void PruneRemembered(UiUser user)
    {
        List<UiNode>? gone = null;
        foreach (UiNode scope in user.Remembered.Keys)
        {
            if (TopOf(scope).RootInfo == null)
            {
                (gone ??= new List<UiNode>()).Add(scope);
            }
        }
        if (gone != null)
        {
            foreach (UiNode scope in gone)
            {
                user.Remembered.Remove(scope);
            }
        }
    }

    // The topmost navigation scope with anything focusable: a layer root with navigation, or modal popup content.
    private UiNode? TopNavigationScope(List<UiNode> tops)
    {
        for (int index = tops.Count - 1; index >= 0; index--)
        {
            UiNode top = tops[index];
            if (IsNavigableTop(top) && top.IsPlaced && !IsInert(top) && FirstFocusable(top) != null)
            {
                return top;
            }
        }
        return null;
    }

    // The topmost navigation scope, focusable or not: where keys go with nothing focused.
    private UiNode? TopNavigationRoot(List<UiNode> tops)
    {
        for (int index = tops.Count - 1; index >= 0; index--)
        {
            UiNode top = tops[index];
            if (IsNavigableTop(top) && top.IsPlaced && !IsInert(top))
            {
                return top;
            }
        }
        return null;
    }

    private bool Below(UiNode node, UiNode topScope)
    {
        List<UiNode> tops = AllTops();
        return tops.IndexOf(TopOf(node)) < tops.IndexOf(topScope);
    }

    private List<UiNode> AllTops()
    {
        List<UiNode> tops = new List<UiNode>();
        foreach (UiSurface surface in surfaces)
        {
            foreach (UiRoot root in surface.RootList)
            {
                foreach (UiNode top in root.TopsInOrder())
                {
                    // A tooltip is no place for focus or keys to go.
                    if (top.RootInfo?.Popup?.Transient != true)
                    {
                        tops.Add(top);
                    }
                }
            }
        }
        return tops;
    }

    private static UiNode TopOf(UiNode node)
    {
        UiNode walk = node;
        while (walk.Parent != null)
        {
            walk = walk.Parent;
        }
        return walk;
    }

    // A layer root whose layer has navigation, or popup content in such a layer or marked modal.
    private static bool IsNavigableTop(UiNode top)
    {
        RootInfo? info = top.RootInfo;
        if (info == null)
        {
            return false;
        }
        return info.Layer.Navigation || (info.Popup != null && top.Modal);
    }

    private static bool IsNavigable(UiNode node)
    {
        return IsNavigableTop(TopOf(node));
    }

    // A node that can hold focus right now: focusable, in a tree attached here, enabled and clear of any modal. It needn't be placed (a node made this frame); navigation only goes to placed ones.
    private bool CanFocus(UiNode node)
    {
        return node.Focusable != Focusable.None && TopOf(node).RootInfo != null && rootSurfaces.ContainsKey(node.Root!) && node.IsEnabled && !IsInert(node);
    }

    // The placed focusable nodes inside a scope, in tree order (popups opened from inside it are scopes of their own).
    private List<UiNode> FocusablesIn(UiNode scope)
    {
        List<UiNode> found = new List<UiNode>();
        Collect(scope, found, firstOnly: false);
        return found;
    }

    private UiNode? FirstFocusable(UiNode scope)
    {
        List<UiNode> found = new List<UiNode>();
        Collect(scope, found, firstOnly: true);
        return found.Count > 0 ? found[0] : null;
    }

    private void Collect(UiNode node, List<UiNode> found, bool firstOnly)
    {
        if (!node.IsPlacedSelf || (firstOnly && found.Count > 0))
        {
            return;
        }
        if (CanFocus(node))
        {
            found.Add(node);
        }
        foreach (UiNode child in node.ChildrenInPaintOrder)
        {
            Collect(child, found, firstOnly);
        }
    }

    // The scope a node's focus moves within: its nearest scope ancestor, or its top (a layer root or popup content).
    private static UiNode ScopeOf(UiNode node)
    {
        for (UiNode? walk = node.Parent; walk != null; walk = walk.Parent)
        {
            if (walk.FocusScope || walk.Parent == null)
            {
                return walk;
            }
        }
        return node;
    }

    // The scope around a scope, for navigation leaving it: a popup's is its owner's, a layer root has none.
    private static UiNode? EnclosingScope(UiNode scope)
    {
        if (scope.Parent != null)
        {
            return ScopeOf(scope);
        }
        Popup? popup = scope.RootInfo?.Popup;
        return popup != null ? ScopeOf(popup.Owner) : null;
    }

    private bool AnyModal()
    {
        foreach (UiSurface surface in surfaces)
        {
            if (ModalityOf(surface).Any)
            {
                return true;
            }
        }
        return false;
    }

    private void CheckUser(UiUser user)
    {
        if (!users.Contains(user))
        {
            throw new ArgumentException("UI input: that user belongs to another UiInput.", nameof(user));
        }
    }

    // Who took a key's press: a behaviour, a navigation action it became, the game, or a modal.
    internal sealed class KeyOwner
    {
        private KeyOwner(InputResult result, UiNode? node, InputBehavior? behavior, NavOwner? nav)
        {
            Result = result;
            Node = node;
            Behavior = behavior;
            Nav = nav;
        }

        public static KeyOwner Game
        {
            get
            {
                return new KeyOwner(InputResult.Unused, null, null, null);
            }
        }

        public static KeyOwner Blocked
        {
            get
            {
                return new KeyOwner(InputResult.Blocked, null, null, null);
            }
        }

        public InputResult Result { get; }

        public UiNode? Node { get; }

        public InputBehavior? Behavior { get; }

        public NavOwner? Nav { get; }

        public static KeyOwner Of(UiNode node, InputBehavior behavior)
        {
            return new KeyOwner(InputResult.Used, node, behavior, null);
        }

        public static KeyOwner ForNav(NavOwner nav)
        {
            return new KeyOwner(nav.Result, null, null, nav);
        }
    }

    // Who took a navigation action's press: a behaviour, the default focus move, the game, or a modal.
    internal sealed class NavOwner
    {
        private NavOwner(InputResult result, NavAction? action, UiNode? node, InputBehavior? behavior, bool movesFocus)
        {
            Result = result;
            Action = action;
            Node = node;
            Behavior = behavior;
            MovesFocus = movesFocus;
        }

        public static NavOwner Game
        {
            get
            {
                return new NavOwner(InputResult.Unused, null, null, null, false);
            }
        }

        public static NavOwner Blocked
        {
            get
            {
                return new NavOwner(InputResult.Blocked, null, null, null, false);
            }
        }

        public InputResult Result { get; }

        public NavAction? Action { get; }

        public UiNode? Node { get; }

        public InputBehavior? Behavior { get; }

        public bool MovesFocus { get; }

        public static NavOwner Of(UiNode node, InputBehavior behavior, NavAction action)
        {
            return new NavOwner(InputResult.Used, action, node, behavior, false);
        }

        public static NavOwner Default(NavAction action)
        {
            return new NavOwner(InputResult.Used, action, null, null, true);
        }
    }
}

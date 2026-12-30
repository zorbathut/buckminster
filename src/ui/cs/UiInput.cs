using System;
using System.Collections.Generic;
using System.Linq;
using Buckminster.Input;

namespace Buckminster.Ui;

/// <summary>What kind of device a pointer is.</summary>
public enum PointerKind
{
    Mouse,
    Touch,
    Pen,
}

/// <summary>One pointing device, belonging to one user for its whole life. Interactions and hover are per pointer.</summary>
public sealed class Pointer
{
    internal Pointer(UiUser user, PointerKind kind, int id)
    {
        User = user;
        Kind = kind;
        Id = id;
    }

    public UiUser User { get; }

    public PointerKind Kind { get; }

    /// <summary>Unique within its <see cref="UiInput"/>.</summary>
    public int Id { get; }

    /// <inheritdoc/>
    public override string ToString()
    {
        return $"{Kind} pointer {Id}";
    }
}

/// <summary>One person using the UI: a local player. The context makes the first (<see cref="UiInput.PrimaryUser"/>), which owns the mouse.</summary>
public sealed class UiUser
{
    private readonly UiInput input;

    internal UiUser(UiInput input, int index)
    {
        this.input = input;
        Index = index;
    }

    /// <summary>0 for the primary user, then in the order users were added.</summary>
    public int Index { get; }

    /// <summary>A new pointer of this user's: a touch contact, a pen, or a second mouse.</summary>
    public Pointer AddPointer(PointerKind kind)
    {
        return input.MintPointer(this, kind);
    }

    /// <summary>The node this user's keys and navigation go to; null for none. Input repairs it at every call: a focused node that leaves, is disabled or goes under a modal loses focus, and a navigation layer with anything focusable always holds it (its scope's remembered node, then its <see cref="UiNode.DefaultFocus"/>, then its first focusable).</summary>
    public UiNode? Focused { get; internal set; }

    /// <summary>Whether this user's focus should be shown: set by keys and navigation, cleared by a pointer press or a pointer moving a little. Styles draw the focus ring only while it is.</summary>
    public bool FocusVisible { get; internal set; }

    /// <summary>This user's keys to navigation actions.</summary>
    public KeyBindings Bindings { get; } = new KeyBindings();

    /// <summary>The node this user is editing text in, or null. Editing needs focus, but focus doesn't mean editing: a text field a gamepad user arrows onto is focused, and starts editing on Accept. Input ends a session the user can't go on with (the node lost the user's focus, left, was disabled or went under a modal), keeping the user's work.</summary>
    public UiNode? Editing { get; internal set; }

    /// <summary>Whether this user has a text source to edit with: the keyboard a host bridge feeds, which is the primary user's. True for the primary user, false for those added, who can't start editing until an on-screen keyboard exists.</summary>
    public bool TypesText { get; set; }

    /// <summary>Starts this user editing <paramref name="node"/>, focusing it (ending any other editing this user had, kept). The user must have a text source (<see cref="TypesText"/>), and the node must be able to take focus and not be another user's to edit. A text field calls it itself on a press, Accept, Tab or typing.</summary>
    public void BeginEditing(UiNode node)
    {
        input.BeginEditing(this, node);
    }

    /// <summary>Ends this user's editing, if any: <paramref name="commit"/> keeps their work, false withdraws it.</summary>
    public void EndEditing(bool commit)
    {
        input.RequestEndEditing(this, commit);
    }

    /// <summary>Tells the platform's text input that the edited text was replaced from code, which resets its IME, so a composition in flight never lands in the new text. A text field calls it when the app sets its text while it is being edited.</summary>
    public void RestartTextInput()
    {
        input.RenewEditSession(this);
    }

    // The pointers of touches that lifted, for the next ones.
    internal Stack<Pointer> TouchPointersFree { get; } = new Stack<Pointer>();

    // The session the platform's text input is told about, which composition is stamped with.
    internal ulong EditSession { get; set; }

    /// <summary>Moves this user's focus to <paramref name="node"/>, or clears it (null). The node must be placed in a root attached to this context, enabled, focusable and not under a modal. Called from a behaviour, it applies when the input call is done.</summary>
    public void Focus(UiNode? node)
    {
        input.RequestFocus(this, node);
    }

    // Each scope's last focus, for coming back to it.
    internal Dictionary<UiNode, UiNode> Remembered { get; } = new Dictionary<UiNode, UiNode>();

    // Who took each key and navigation action still held.
    internal Dictionary<KeyCode, UiInput.KeyOwner> KeyOwners { get; } = new Dictionary<KeyCode, UiInput.KeyOwner>();

    internal Dictionary<NavAction, UiInput.NavOwner> NavOwners { get; } = new Dictionary<NavAction, UiInput.NavOwner>();

    // The preferred position across a run of moves along one axis, and the node it was last true for.
    internal float PreferredCross { get; set; }

    internal bool PreferredVertical { get; set; }

    internal UiNode? PreferredFor { get; set; }

    // Where a pointer was when focus was last shown, for hiding it once the pointer moves on.
    internal Vector2F? FocusShownAt { get; set; }

    // Where to come back to if the focused node can't keep focus: its scopes inside out, and after popup content its opener (tried as a node) and the opener's scopes.
    internal List<(UiNode Place, bool Opener)> FocusTrail { get; } = new List<(UiNode, bool)>();
}

/// <summary>Something input arrives on in pixels: a window, or a render target. Roots attached to it are hit in reverse attach order (the last attached is topmost), each drawn at its own origin (<see cref="UiRoot.Origin"/>).</summary>
public sealed class UiSurface
{
    internal List<UiRoot> RootList { get; } = new List<UiRoot>();

    public IReadOnlyList<UiRoot> Roots
    {
        get
        {
            return RootList;
        }
    }
}

/// <summary>Where a point lands: the node it hits (<see cref="Target"/>) and the nodes input bubbles through from there, target first, continuing from popup content to the popup's owner and stopping at anything under a modal.</summary>
public sealed class HitPath
{
    internal HitPath(InputResult result, UiNode? target, IReadOnlyList<UiNode> nodes)
    {
        Result = result;
        Target = target;
        Nodes = nodes;
    }

    internal static HitPath Miss
    {
        get
        {
            return new HitPath(InputResult.Unused, null, Array.Empty<UiNode>());
        }
    }

    internal static HitPath Blocked
    {
        get
        {
            return new HitPath(InputResult.Blocked, null, Array.Empty<UiNode>());
        }
    }

    /// <summary><see cref="InputResult.Used"/> when a node was hit, <see cref="InputResult.Blocked"/> when a modal node blocks the point, and <see cref="InputResult.Unused"/> when nothing is there.</summary>
    public InputResult Result { get; }

    public UiNode? Target { get; }

    public IReadOnlyList<UiNode> Nodes { get; }
}

/// <summary>The input context for a set of UI roots: its users and their pointers, the interactions under way, and hover. Input arrives through its calls, synchronously, against the roots' current arranged geometry, and each says whether the UI used the event; whatever it didn't use belongs to the game. Ownership is per press: a press the UI didn't take is the game's until its last button comes up, whatever it passes over. The wheel isn't a press: it goes by where it is, whatever press is under way. App code (behaviours) runs only inside these calls, never during layout, paint or drawing. Nothing is static, so contexts never interfere; a root is in one context at a time.</summary>
public sealed partial class UiInput
{
    // A second press on the same target within this long and this close (logical units, at the target's root scale) counts as a multi-click.
    internal const double ClickTime = 0.5;
    internal const float ClickSlop = 4;

    private readonly List<UiUser> users = new List<UiUser>();
    private readonly List<UiSurface> surfaces = new List<UiSurface>();
    private readonly Dictionary<UiRoot, UiSurface> rootSurfaces = new Dictionary<UiRoot, UiSurface>();
    private readonly Dictionary<Pointer, PointerState> pointers = new Dictionary<Pointer, PointerState>();
    private readonly List<Pointer> pointerOrder = new List<Pointer>();
    // Each touch contact down, by the surface it went down on and its number, and its pointer. A pointer is never forgotten, so a lifted contact's waits in its user's TouchPointersFree for the next one.
    private readonly Dictionary<(UiSurface Surface, uint Contact), Pointer> touches = new Dictionary<(UiSurface, uint), Pointer>();
    // The surfaces whose touches were cancelled from inside a call, ended as it settles.
    private readonly List<UiSurface> touchCancels = new List<UiSurface>();
    // Behaviour calls queued by a step (enters, leaves, ends), run once the step is done, so a behaviour never runs inside another's call.
    private readonly List<(UiNode? Node, string What, Action Call)> pending = new List<(UiNode?, string, Action)>();
    // Each surface's modality, computed once per stretch in which the tree can't change: cleared at every step's edges and after every behaviour call.
    private readonly Dictionary<UiSurface, Modality> modalities = new Dictionary<UiSurface, Modality>();
    private double now;
    private bool busy;

    // Whether an input call is under way, so the frame step can refuse to run inside one.
    internal bool IsDispatching
    {
        get
        {
            return busy;
        }
    }
    private int nextPointerId;

    /// <summary>A context with one user, who owns the mouse.</summary>
    public UiInput()
    {
        PrimaryUser = AddUser();
        Mouse = PrimaryUser.AddPointer(PointerKind.Mouse);
    }

    public UiUser PrimaryUser { get; }

    /// <summary>The system mouse, the primary user's.</summary>
    public Pointer Mouse { get; }

    public IReadOnlyList<UiUser> Users
    {
        get
        {
            return users;
        }
    }

    /// <summary>The surface <paramref name="root"/> is attached to here, or null.</summary>
    public UiSurface? SurfaceOf(UiRoot root)
    {
        return rootSurfaces.TryGetValue(root, out UiSurface? surface) ? surface : null;
    }

    /// <summary>The context's clock, in seconds, as <see cref="Update"/> last set it.</summary>
    public double Time
    {
        get
        {
            return now;
        }
    }

    public UiUser AddUser()
    {
        UiUser user = new UiUser(this, users.Count);
        user.TypesText = users.Count == 0;
        users.Add(user);
        return user;
    }

    public UiSurface AddSurface()
    {
        UiSurface surface = new UiSurface();
        surfaces.Add(surface);
        return surface;
    }

    /// <summary>Puts <paramref name="root"/> on <paramref name="surface"/>, above every root attached before it. A root is on one surface of one context at a time, since its nodes' hover state is that context's.</summary>
    public void Attach(UiSurface surface, UiRoot root)
    {
        CheckSurface(surface);
        if (root.Input != null)
        {
            throw new InvalidOperationException(root.Input == this ? "UI input: this root is already attached to a surface; detach it first." : "UI input: this root is attached to another UiInput; detach it there first.");
        }
        root.Input = this;
        rootSurfaces[root] = surface;
        surface.RootList.Add(root);
    }

    /// <summary>Takes <paramref name="root"/> off <paramref name="surface"/>: its nodes stop being hovered, and interactions on them end at the next call.</summary>
    public void Detach(UiSurface surface, UiRoot root)
    {
        CheckSurface(surface);
        if (!rootSurfaces.TryGetValue(root, out UiSurface? on) || on != surface)
        {
            throw new InvalidOperationException("UI input: this root isn't attached to that surface.");
        }
        Run(() =>
        {
            rootSurfaces.Remove(root);
            surface.RootList.Remove(root);
            root.Input = null;
            foreach (Pointer pointer in pointerOrder)
            {
                PointerState state = pointers[pointer];
                if (state.Surface == surface)
                {
                    RefreshHover(pointer, state, Hit(surface, state.Position));
                }
            }
            return 0;
        });
    }

    /// <summary>Advances the clock to <paramref name="time"/> seconds, then brings hover up to date with the current geometry (so it follows a scene that moved under a still pointer) and ends what can't go on (an interaction whose node left, was disabled, or went under a modal). Call once a frame, after the frame's layout and before drawing, so hover matches what is drawn.</summary>
    public void Update(double time)
    {
        if (!double.IsFinite(time))
        {
            throw new ArgumentOutOfRangeException(nameof(time), time, "UI input: the time must be finite.");
        }
        Run(() =>
        {
            now = time;
            foreach (Pointer pointer in pointerOrder)
            {
                PointerState state = pointers[pointer];
                Validate(pointer, state);
                if (state.Surface != null)
                {
                    RefreshHover(pointer, state, Hit(state.Surface, state.Position));
                }
            }
            return 0;
        });
        RaiseUpdated();
    }

    /// <summary>The pointer moved to <paramref name="position"/>, in <paramref name="surface"/>'s pixels.</summary>
    public InputResult PointerMove(UiSurface surface, Pointer pointer, Vector2F position, KeyModifiers modifiers)
    {
        CheckPointer(surface, pointer, position);
        return Run(() =>
        {
            PointerState state = pointers[pointer];
            Validate(pointer, state);
            state.Surface = surface;
            state.Position = position;
            PointerUsed(pointer, position, press: false);
            HitPath path = Hit(surface, position);
            RefreshHover(pointer, state, path);
            Flush();
            Sequence? sequence = state.Sequence;
            if (sequence != null)
            {
                if (sequence.Owner == SequenceOwner.Ui)
                {
                    foreach (Participant participant in sequence.Live())
                    {
                        // Ended by a claim, or by a throw, earlier in this same move.
                        if (participant.Ended)
                        {
                            continue;
                        }
                        Func<PointerCapture>? claim = sequence.Claimant == null && !participant.Detached ? () => Claim(pointer, sequence, participant, position) : null;
                        Deliver(participant, "move", detached => new PointerMotion(pointer, detached ? null : participant.Node, position, modifiers, true, detached ? null : claim), (behavior, motion) => behavior.Moved(motion));
                    }
                    // A claim made in this move ends others, so the pressed state catches up.
                    RefreshHover(pointer, state, Hit(surface, position));
                }
                return sequence.Result;
            }
            // A move with no interaction goes to the nodes the pointer is over, in their own tree.
            for (UiNode? node = path.Target; node != null; node = node.Parent)
            {
                UiNode over = node;
                foreach (InputBehavior behavior in BehaviorsOf(over))
                {
                    if (!Reachable(over))
                    {
                        break;
                    }
                    Call(over, "move", () => behavior.Moved(new PointerMotion(pointer, over, position, modifiers, false, null)));
                }
            }
            return path.Result;
        });
    }

    /// <summary>A button went down or up at <paramref name="position"/>. <paramref name="cancelled"/> marks a release the user didn't make (focus loss), which ends the interaction for everyone in it without activating anything.</summary>
    public InputResult PointerButton(UiSurface surface, Pointer pointer, MouseButton button, bool pressed, bool cancelled, Vector2F position, KeyModifiers modifiers)
    {
        CheckPointer(surface, pointer, position);
        if (pressed && cancelled)
        {
            throw new ArgumentException("UI input: only a release can be cancelled.", nameof(cancelled));
        }
        return Run(() =>
        {
            PointerState state = pointers[pointer];
            Validate(pointer, state);
            state.Surface = surface;
            state.Position = position;
            if (pressed)
            {
                state.TooltipDismissed = true;
            }
            return pressed ? Press(surface, pointer, state, button, position, modifiers) : Release(surface, pointer, state, button, cancelled, position, modifiers);
        });
    }

    /// <summary>Whether the UI took <paramref name="button"/>, still held, from <paramref name="pointer"/>: it is part of an interaction the UI owns or a modal blocked. False for a button not held and for one in an interaction that is the game's.</summary>
    public bool IsButtonTaken(Pointer pointer, MouseButton button)
    {
        CheckPointerKnown(pointer);
        return pointers[pointer].Sequence is Sequence sequence && sequence.Held.Contains(button) && sequence.Result != InputResult.Unused;
    }

    /// <summary>The wheel turned <paramref name="delta"/> notches over <paramref name="position"/>: it bubbles up the hit path until a behaviour uses it (a scroll view that can still scroll that way). Over the UI it is the UI's whether or not anything used it, so a list's end never scrolls the world behind it.</summary>
    public InputResult Wheel(UiSurface surface, Pointer pointer, Vector2F delta, Vector2F position, KeyModifiers modifiers)
    {
        CheckPointer(surface, pointer, position);
        return Run(() =>
        {
            PointerState state = pointers[pointer];
            Validate(pointer, state);
            state.Surface = surface;
            state.Position = position;
            HitPath path = Hit(surface, position);
            RefreshHover(pointer, state, path);
            Flush();
            if (path.Target == null)
            {
                return path.Result;
            }
            WheelTurn turn = new WheelTurn(pointer, path.Target, delta, position, modifiers);
            foreach (UiNode node in path.Nodes)
            {
                foreach (InputBehavior behavior in BehaviorsOf(node))
                {
                    if (!Reachable(node))
                    {
                        break;
                    }
                    turn.Node = node;
                    Call(node, "wheel", () => behavior.Wheel(turn));
                    if (turn.IsUsed)
                    {
                        return path.Result;
                    }
                }
            }
            return path.Result;
        });
    }

    /// <summary>The pointer left <paramref name="surface"/> (the mouse left the window, a finger lifted): nothing is hovered by it until it moves again. An interaction under way carries on.</summary>
    public void PointerExited(UiSurface surface, Pointer pointer)
    {
        CheckSurface(surface);
        CheckPointerKnown(pointer);
        Run(() =>
        {
            PointerState state = pointers[pointer];
            if (state.Surface == surface)
            {
                state.Surface = null;
                RefreshHover(pointer, state, HitPath.Miss);
            }
            return 0;
        });
    }

    /// <summary>A finger of <paramref name="user"/>'s touched <paramref name="surface"/>, moved on it or lifted. Each contact is a <see cref="PointerKind.Touch"/> pointer of its own whose one button is down, so one finger can hold a control while another presses a button; a contact the UI didn't take as it went down is the game's until it comes up. A contact that went down before this context was told of any is the game's too.</summary>
    public InputResult Touch(UiSurface surface, UiUser user, TouchEventData touch)
    {
        CheckSurface(surface);
        CheckUser(user);
        if (touch.Phase == TouchPhase.Down)
        {
            if (touches.ContainsKey((surface, touch.Contact)))
            {
                throw new ArgumentException($"UI input: touch contact {touch.Contact} went down twice; each touch has a number of its own.", nameof(touch));
            }
            // The last to be free goes first, so the taps of a double tap are one pointer's, and count as one's clicks do.
            if (!user.TouchPointersFree.TryPop(out Pointer? fresh))
            {
                fresh = user.AddPointer(PointerKind.Touch);
            }
            touches.Add((surface, touch.Contact), fresh);
            bool taken = false;
            try
            {
                InputResult result = PointerButton(surface, fresh, MouseButton.Left, pressed: true, cancelled: false, touch.Position, KeyModifiers.None);
                taken = true;
                return result;
            }
            finally
            {
                // A refused call (a position that isn't finite, one from inside a behaviour) leaves no contact behind.
                if (!taken && touches.Remove((surface, touch.Contact)))
                {
                    user.TouchPointersFree.Push(fresh);
                }
            }
        }
        if (!touches.TryGetValue((surface, touch.Contact), out Pointer? pointer))
        {
            return InputResult.Unused;
        }
        if (touch.Phase == TouchPhase.Move)
        {
            return PointerMove(surface, pointer, touch.Position, KeyModifiers.None);
        }
        CheckPointer(surface, pointer, touch.Position);
        return Run(() => EndTouch(surface, touch.Contact, touch.Position, touch.Cancelled));
    }

    /// <summary>Ends every touch still down on <paramref name="surface"/>, cancelled where it was last: whoever fed them is going away, so their lifts will never come. Called from a behaviour, it applies when the input call is done.</summary>
    public void CancelTouches(UiSurface surface)
    {
        CheckSurface(surface);
        touchCancels.Add(surface);
        if (!busy)
        {
            Run(() => 0);
        }
    }

    private void ApplyTouchCancels()
    {
        foreach (UiSurface surface in touchCancels)
        {
            foreach ((UiSurface on, uint contact) in touches.Keys.Where(key => key.Surface == surface).OrderBy(key => key.Contact).ToList())
            {
                EndTouch(on, contact, pointers[touches[(on, contact)]].Position, cancelled: true);
            }
        }
        touchCancels.Clear();
    }

    private InputResult EndTouch(UiSurface surface, uint contact, Vector2F position, bool cancelled)
    {
        touches.Remove((surface, contact), out Pointer? pointer);
        PointerState state = pointers[pointer!];
        Validate(pointer!, state);
        state.Surface = surface;
        state.Position = position;
        InputResult result = Release(surface, pointer!, state, MouseButton.Left, cancelled, position, KeyModifiers.None);
        // A lifted finger hovers over nothing.
        state.Surface = null;
        RefreshHover(pointer!, state, HitPath.Miss);
        pointer!.User.TouchPointersFree.Push(pointer);
        return result;
    }

    /// <summary>What <paramref name="position"/> hits on <paramref name="surface"/>, as a press there would see it.</summary>
    public HitPath HitTest(UiSurface surface, Vector2F position)
    {
        CheckSurface(surface);
        CheckIdle(surface, nameof(HitTest));
        modalities.Clear();
        return Hit(surface, position);
    }

    // ---------- Pointer sequences

    private InputResult Press(UiSurface surface, Pointer pointer, PointerState state, MouseButton button, Vector2F position, KeyModifiers modifiers)
    {
        Sequence? sequence = state.Sequence;
        if (sequence != null)
        {
            // A further button joins the interaction under way, whoever owns it.
            if (!sequence.Held.Add(button))
            {
                // Expected: the platform repeated a press it had already reported.
                return sequence.Result;
            }
            DeliverButton(pointer, sequence, button, true, false, modifiers);
            return sequence.Result;
        }
        HitPath path = Hit(surface, position);
        // Hover catches up with where the press is before the interaction starts.
        RefreshHover(pointer, state, path);
        Flush();
        // Open popups hear a press outside them first, wherever it landed: on the UI, the game or a modal's backdrop.
        if (!OutsidePressGoesOn(surface, pointer, path))
        {
            PointerUsed(pointer, position, press: true);
            state.LastClickNode = null;
            state.Sequence = new Sequence(SequenceOwner.Ui, button, new List<UiNode>());
            RefreshHover(pointer, state, path);
            return InputResult.Used;
        }
        if (path.Result != InputResult.Used)
        {
            PointerUsed(pointer, position, press: true);
            PressFocus(pointer, path, ui: false);
            state.LastClickNode = null;
            state.Sequence = new Sequence(path.Result == InputResult.Blocked ? SequenceOwner.Blocked : SequenceOwner.Game, button, new List<UiNode>());
            RefreshHover(pointer, state, path);
            return state.Sequence.Result;
        }
        sequence = new Sequence(SequenceOwner.Ui, button, Geometric(path));
        state.Sequence = sequence;
        UiNode target = path.Target!;
        int clickCount = ClickCount(state, target, position);
        PressDispatch dispatch = new PressDispatch(this, pointer, sequence, path, button, position, modifiers, clickCount);
        // Preview from the outermost node in, then the press from the target out; a claim stops it where it happens, and a node a handler took out of reach is skipped.
        for (int index = path.Nodes.Count - 1; index >= 0 && !dispatch.Claimed; index--)
        {
            DispatchPress(dispatch, path.Nodes[index], preview: true);
        }
        for (int index = 0; index < path.Nodes.Count && !dispatch.Claimed; index++)
        {
            DispatchPress(dispatch, path.Nodes[index], preview: false);
        }
        dispatch.Done = true;
        PointerUsed(pointer, position, press: true);
        PressFocus(pointer, path, ui: true);
        // Who joined is now known, so the pressed state can show.
        RefreshHover(pointer, state, Hit(surface, position));
        return InputResult.Used;
    }

    private void DispatchPress(PressDispatch dispatch, UiNode node, bool preview)
    {
        foreach (InputBehavior behavior in BehaviorsOf(node))
        {
            if (dispatch.Claimed || !Reachable(node))
            {
                return;
            }
            bool ok = Call(node, preview ? "preview press" : "press", () =>
            {
                PointerPress press = new PointerPress(dispatch, behavior, node);
                if (preview)
                {
                    behavior.PreviewPress(press);
                }
                else
                {
                    behavior.Press(press);
                }
            });
            if (!ok)
            {
                // A behaviour that threw leaves the interaction, whatever it joined before throwing.
                dispatch.Drop(behavior, node);
            }
        }
    }

    private InputResult Release(UiSurface surface, Pointer pointer, PointerState state, MouseButton button, bool cancelled, Vector2F position, KeyModifiers modifiers)
    {
        Sequence? sequence = state.Sequence;
        if (sequence == null || !sequence.Held.Remove(button))
        {
            // Expected: the press came before this context saw the pointer (or before the UI existed), so it is the game's.
            return InputResult.Unused;
        }
        if (cancelled)
        {
            foreach (Participant participant in sequence.Live())
            {
                End(pointer, participant, PointerEndReason.PointerCancelled, position, false);
            }
        }
        if (sequence.Held.Count > 0)
        {
            DeliverButton(pointer, sequence, button, false, cancelled, modifiers);
            return sequence.Result;
        }
        InputResult result = sequence.Result;
        // The claimant wins; otherwise the tracker nearest the target, the one that joined first on a tie.
        Participant? winner = sequence.Claimant;
        if (winner == null || winner.Ended)
        {
            winner = null;
            foreach (Participant participant in sequence.Live())
            {
                if (winner == null || participant.PathIndex < winner.PathIndex)
                {
                    winner = participant;
                }
            }
        }
        HitPath path = Hit(surface, position);
        List<UiNode> over = Geometric(path);
        foreach (Participant participant in sequence.Live())
        {
            End(pointer, participant, participant == winner ? PointerEndReason.Released : PointerEndReason.Claimed, position, !participant.Detached && over.Contains(participant.Node));
        }
        state.Sequence = null;
        RefreshHover(pointer, state, path);
        return result;
    }

    private void DeliverButton(Pointer pointer, Sequence sequence, MouseButton button, bool pressed, bool cancelled, KeyModifiers modifiers)
    {
        PointerButtonChange change = new PointerButtonChange(pointer, button, pressed, cancelled, modifiers);
        foreach (Participant participant in sequence.Live())
        {
            if (!participant.Ended)
            {
                Deliver(participant, "button", detached => change, (behavior, args) => behavior.ButtonChanged(args));
            }
        }
    }

    // A tracker taking the interaction partway through.
    private PointerCapture Claim(Pointer pointer, Sequence sequence, Participant participant, Vector2F position)
    {
        if (sequence.Claimant != null || participant.Ended)
        {
            throw new InvalidOperationException("UI input: this interaction was already claimed.");
        }
        participant.Capture = new PointerCapture(pointer, participant.Node);
        sequence.Claimant = participant;
        foreach (Participant other in sequence.Live())
        {
            if (other != participant)
            {
                End(pointer, other, PointerEndReason.Claimed, position, false);
            }
        }
        return participant.Capture;
    }

    // A popup's OutsidePress hears a press whose bubble path doesn't pass through its content, topmost popup first; any that says no takes the press.
    private bool OutsidePressGoesOn(UiSurface surface, Pointer pointer, HitPath path)
    {
        HashSet<UiNode> onPath = new HashSet<UiNode>(path.Nodes);
        for (int rootIndex = surface.RootList.Count - 1; rootIndex >= 0; rootIndex--)
        {
            UiRoot root = surface.RootList[rootIndex];
            for (int layerIndex = root.Layers.Count - 1; layerIndex >= 0; layerIndex--)
            {
                List<Popup> popups = new List<Popup>(root.Layers[layerIndex].PopupList);
                for (int popupIndex = popups.Count - 1; popupIndex >= 0; popupIndex--)
                {
                    Popup popup = popups[popupIndex];
                    // A popup closed by an earlier handler, hidden (its target left), or under a modal hears nothing.
                    if (popup.OutsidePress == null || onPath.Contains(popup.Content) || !popup.Content.IsPlaced || IsInert(popup.Content))
                    {
                        continue;
                    }
                    bool goesOn = true;
                    Call(popup.Content, "outside press", () => goesOn = popup.OutsidePress(pointer));
                    if (!goesOn)
                    {
                        return false;
                    }
                }
            }
        }
        return true;
    }

    private int ClickCount(PointerState state, UiNode target, Vector2F position)
    {
        float slop = ClickSlop * target.Root!.Scale;
        Vector2F moved = position - state.LastClickPosition;
        bool again = state.LastClickNode == target && now - state.LastClickTime <= ClickTime && MathF.Abs(moved.X) <= slop && MathF.Abs(moved.Y) <= slop;
        state.LastClickCount = again ? state.LastClickCount + 1 : 1;
        state.LastClickNode = target;
        state.LastClickTime = now;
        state.LastClickPosition = position;
        return state.LastClickCount;
    }

    // Ends participants that can't go on: a node that left or a behaviour taken off it (unless its capture outlives that), or a node disabled or gone under a modal.
    private void Validate(Pointer pointer, PointerState state)
    {
        Sequence? sequence = state.Sequence;
        if (sequence == null || sequence.Owner != SequenceOwner.Ui)
        {
            return;
        }
        foreach (Participant participant in sequence.Live())
        {
            if (participant.Detached)
            {
                continue;
            }
            UiNode node = participant.Node;
            if (!IsAttached(node) || !BehaviorsOf(node).Contains(participant.Behavior))
            {
                if (participant.Capture != null && participant.Capture.OutlivesNode)
                {
                    participant.Detached = true;
                    continue;
                }
                End(pointer, participant, PointerEndReason.Removed, state.Position, false);
            }
            else if (!node.IsEnabled)
            {
                End(pointer, participant, PointerEndReason.Disabled, state.Position, false);
            }
            else if (IsInert(node))
            {
                End(pointer, participant, PointerEndReason.Inert, state.Position, false);
            }
        }
    }

    private void End(Pointer pointer, Participant participant, PointerEndReason reason, Vector2F position, bool inside)
    {
        participant.Ended = true;
        PointerEnd end = new PointerEnd(pointer, participant.Detached ? null : participant.Node, reason, inside, position);
        if (participant.Detached)
        {
            InputBehavior? fallback = participant.Capture!.Fallback;
            if (fallback != null)
            {
                Queue(null, "end", () => fallback.Ended(end));
            }
        }
        else
        {
            Queue(participant.Node, "end", () => participant.Behavior.Ended(end));
        }
    }

    // Calls a participant's behaviour, or its capture's fallback once detached; a throw takes it out of the interaction.
    private void Deliver<T>(Participant participant, string what, Func<bool, T> make, Action<InputBehavior, T> call)
    {
        InputBehavior? target = participant.Detached ? participant.Capture!.Fallback : participant.Behavior;
        if (target == null)
        {
            return;
        }
        T args = make(participant.Detached);
        if (!Call(participant.Detached ? null : participant.Node, what, () => call(target, args)))
        {
            participant.Ended = true;
        }
    }

    // ---------- Hover

    // Hover is the hit path's nodes in their own tree (not through a popup's owner), except while an interaction is under way: the game's or a blocked one hovers nothing, and the UI's only the nodes its press hit. Pressed is a participant's node while the pointer is over it, and a claimant's throughout. Enter and leave reach the node's behaviours whether or not it is enabled, so they always pair.
    private void RefreshHover(Pointer pointer, PointerState state, HitPath path)
    {
        List<UiNode> geometric = Geometric(path);
        List<UiNode> hovered = new List<UiNode>();
        List<UiNode> pressed = new List<UiNode>();
        Sequence? sequence = state.Sequence;
        if (sequence == null)
        {
            hovered.AddRange(geometric);
        }
        else if (sequence.Owner == SequenceOwner.Ui)
        {
            foreach (UiNode node in geometric)
            {
                if (sequence.PressNodes.Contains(node))
                {
                    hovered.Add(node);
                }
            }
            foreach (Participant participant in sequence.Live())
            {
                if (!participant.Detached && (geometric.Contains(participant.Node) || participant == sequence.Claimant) && !pressed.Contains(participant.Node))
                {
                    pressed.Add(participant.Node);
                }
            }
        }
        foreach (UiNode node in state.Hovered)
        {
            if (!hovered.Contains(node))
            {
                node.HoverCount--;
                node.InputStateChanged();
                foreach (InputBehavior behavior in BehaviorsOf(node))
                {
                    Queue(node, "leave", () => behavior.Left(pointer));
                }
            }
        }
        for (int index = hovered.Count - 1; index >= 0; index--)
        {
            UiNode node = hovered[index];
            if (!state.Hovered.Contains(node))
            {
                node.HoverCount++;
                node.InputStateChanged();
                foreach (InputBehavior behavior in BehaviorsOf(node))
                {
                    Queue(node, "enter", () => behavior.Entered(pointer));
                }
            }
        }
        foreach (UiNode node in state.Pressed)
        {
            if (!pressed.Contains(node))
            {
                node.PressCount--;
                node.InputStateChanged();
            }
        }
        foreach (UiNode node in pressed)
        {
            if (!state.Pressed.Contains(node))
            {
                node.PressCount++;
                node.InputStateChanged();
            }
        }
        state.Hovered = hovered;
        state.Pressed = pressed;
    }

    // ---------- Hit-testing and inertness

    // Roots topmost first, each one's tops topmost first, each subtree children before the node: the paint order reversed, within the same clips and at the same snapped edges as drawing. Then modality, from the paint order: under a modal, a point that hits nothing above it is blocked, and the bubble path stops before the first inert node (a modal popup's owner).
    private HitPath Hit(UiSurface surface, Vector2F position)
    {
        UiNode? target = null;
        for (int rootIndex = surface.RootList.Count - 1; rootIndex >= 0 && target == null; rootIndex--)
        {
            UiRoot root = surface.RootList[rootIndex];
            List<UiNode> tops = new List<UiNode>(root.TopsInOrder());
            // Hit only inside the root's rect, where it draws.
            Rect2F rootRect = root.PixelRect;
            for (int topIndex = tops.Count - 1; topIndex >= 0 && target == null; topIndex--)
            {
                target = HitNode(tops[topIndex], position, rootRect);
            }
        }
        Modality modality = ModalityOf(surface);
        if (modality.Any && (target == null || modality.IsInert(target)))
        {
            return HitPath.Blocked;
        }
        if (target == null)
        {
            return HitPath.Miss;
        }
        List<UiNode> nodes = new List<UiNode>();
        for (UiNode? walk = target; walk != null && !modality.IsInert(walk); walk = walk.InputParent)
        {
            nodes.Add(walk);
        }
        return new HitPath(InputResult.Used, target, nodes);
    }

    private static UiNode? HitNode(UiNode node, Vector2F position, Rect2F clip)
    {
        if (!node.IsPlacedSelf || node.Hit == HitMode.None)
        {
            return null;
        }
        Rect2F edges = node.PhysicalEdges();
        Rect2F childClip = node.ClipsDescendants ? Intersect(clip, edges) : clip;
        if (Inside(childClip, position))
        {
            IReadOnlyList<UiNode> children = node.ChildrenInPaintOrder;
            for (int index = children.Count - 1; index >= 0; index--)
            {
                UiNode? target = HitNode(children[index], position, childClip);
                if (target != null)
                {
                    return target;
                }
            }
        }
        if (Inside(Intersect(clip, edges), position) && (node.Hit == HitMode.Self || node.LayoutHits(Local(node, position))))
        {
            return node;
        }
        return null;
    }

    private static Rect2F Intersect(Rect2F a, Rect2F b)
    {
        return new Rect2F(Vector2F.Max(a.Min, b.Min), Vector2F.Min(a.Max, b.Max));
    }

    private static bool Inside(Rect2F rect, Vector2F point)
    {
        return point.X >= rect.Min.X && point.X < rect.Max.X && point.Y >= rect.Min.Y && point.Y < rect.Max.Y;
    }

    private static List<UiNode> Geometric(HitPath path)
    {
        List<UiNode> nodes = new List<UiNode>();
        for (UiNode? walk = path.Target; walk != null; walk = walk.Parent)
        {
            nodes.Add(walk);
        }
        return nodes;
    }

    // A node input can reach: placed, in a root attached to a surface of this context.
    private bool IsAttached(UiNode node)
    {
        return node.IsPlaced && rootSurfaces.ContainsKey(node.Root!);
    }

    private bool IsInert(UiNode node)
    {
        return node.Root != null && rootSurfaces.TryGetValue(node.Root, out UiSurface? surface) && ModalityOf(surface).IsInert(node);
    }

    private Modality ModalityOf(UiSurface surface)
    {
        if (!modalities.TryGetValue(surface, out Modality? modality))
        {
            modality = new Modality(surface);
            modalities[surface] = modality;
        }
        return modality;
    }

    // Whether a dispatch may still call this node's behaviours: a handler earlier in the same dispatch may have removed it, disabled it, or opened a modal over it.
    private bool Reachable(UiNode node)
    {
        return IsAttached(node) && node.IsEnabled && !IsInert(node);
    }

    // Modality on one surface, from its paint order: everything painted before the topmost placed modal node is inert. The one source both hit-testing and the inertness of participants read.
    private sealed class Modality
    {
        private readonly Dictionary<UiNode, int> order = new Dictionary<UiNode, int>();
        private readonly int modal = -1;

        public Modality(UiSurface surface)
        {
            foreach (UiRoot root in surface.RootList)
            {
                foreach (UiNode top in root.TopsInOrder())
                {
                    Number(top, ref modal);
                }
            }
        }

        public bool Any
        {
            get
            {
                return modal >= 0;
            }
        }

        public bool IsInert(UiNode node)
        {
            return modal >= 0 && order.TryGetValue(node, out int index) && index < modal;
        }

        private void Number(UiNode node, ref int topmost)
        {
            if (!node.IsPlacedSelf)
            {
                return;
            }
            int index = order.Count;
            order[node] = index;
            if (node.Modal)
            {
                topmost = index;
            }
            foreach (UiNode child in node.ChildrenInPaintOrder)
            {
                Number(child, ref topmost);
            }
        }
    }

    // ---------- Calls into behaviours

    // The layout's own behaviour (as it was when the layout was set), then the node's list.
    private static List<InputBehavior> BehaviorsOf(UiNode node)
    {
        List<InputBehavior> list = new List<InputBehavior>();
        if (node.LayoutBehavior is InputBehavior own)
        {
            list.Add(own);
        }
        list.AddRange(node.Behaviors);
        return list;
    }

    private void Queue(UiNode? node, string what, Action call)
    {
        pending.Add((node, what, call));
    }

    private void Flush()
    {
        while (pending.Count > 0)
        {
            (UiNode? node, string what, Action call) = pending[0];
            pending.RemoveAt(0);
            Call(node, what, call);
        }
    }

    // A behaviour that throws is logged and treated as not having used the event; false tells the caller to take that one participant out. Whatever it did to the tree, modality is computed afresh after it.
    private bool Call(UiNode? node, string what, Action call)
    {
        try
        {
            call();
            return true;
        }
        catch (Exception exception)
        {
            string where = node != null ? $"node {node.Id}'s behaviour" : "a capture's fallback, its node gone";
            Log.Error($"UI input: {where} threw handling a {what}: {exception}", "ui");
            return false;
        }
        finally
        {
            modalities.Clear();
        }
    }

    // Every public step: refused while one is running or a root lays out or paints; queued callbacks run when it finishes, unless it threw.
    private T Run<T>(Func<T> step)
    {
        if (busy)
        {
            throw new InvalidOperationException("UI input: a behaviour called back into UiInput; input calls don't nest.");
        }
        foreach (UiSurface surface in surfaces)
        {
            CheckIdle(surface, "input");
        }
        busy = true;
        modalities.Clear();
        try
        {
            EnsureFocus();
            EnsureEditing();
            T result = step();
            // Callbacks may ask for focus or change the tree, which may call for more callbacks: settle until nothing is left.
            for (int round = 0; ; round++)
            {
                ApplyTouchCancels();
                ApplyFocusRequests();
                EnsureFocus();
                EnsureEditing();
                if (pending.Count == 0)
                {
                    break;
                }
                if (round == SettleRounds)
                {
                    Log.Error($"UI input: focus callbacks kept asking for more after {SettleRounds} rounds; the rest wait for the next input call.", "ui");
                    break;
                }
                Flush();
            }
            EnsureAcceptPressed();
            EnsureTooltips();
            return result;
        }
        catch
        {
            pending.Clear();
            focusRequests.Clear();
            throw;
        }
        finally
        {
            busy = false;
            modalities.Clear();
        }
    }

    private static void CheckIdle(UiSurface surface, string what)
    {
        foreach (UiRoot root in surface.RootList)
        {
            root.CheckIdle($"UI {what}");
        }
    }

    // ---------- Checks and minting

    internal Pointer MintPointer(UiUser user, PointerKind kind)
    {
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not a PointerKind.");
        }
        Pointer pointer = new Pointer(user, kind, nextPointerId++);
        pointers[pointer] = new PointerState();
        pointerOrder.Add(pointer);
        return pointer;
    }

    private void CheckSurface(UiSurface surface)
    {
        if (!surfaces.Contains(surface))
        {
            throw new ArgumentException("UI input: that surface belongs to another UiInput.", nameof(surface));
        }
    }

    private void CheckPointerKnown(Pointer pointer)
    {
        if (!pointers.ContainsKey(pointer))
        {
            throw new ArgumentException("UI input: that pointer belongs to another UiInput.", nameof(pointer));
        }
    }

    private void CheckPointer(UiSurface surface, Pointer pointer, Vector2F position)
    {
        CheckSurface(surface);
        CheckPointerKnown(pointer);
        if (!float.IsFinite(position.X) || !float.IsFinite(position.Y))
        {
            throw new ArgumentOutOfRangeException(nameof(position), position, "UI input: a pointer position must be finite.");
        }
    }

    // A surface position in the node's logical coordinates, from the snapped top-left it is drawn and hit at.
    internal static Vector2F Local(UiNode node, Vector2F surfacePosition)
    {
        return (surfacePosition - node.PhysicalEdges().Min) / node.EffectiveScale;
    }

    // ---------- State

    internal enum SequenceOwner
    {
        Ui,
        Game,
        Blocked,
    }

    private sealed class PointerState
    {
        public UiSurface? Surface;
        public Vector2F Position;
        public Sequence? Sequence;
        public List<UiNode> Hovered = new List<UiNode>();
        public List<UiNode> Pressed = new List<UiNode>();
        public UiNode? LastClickNode;
        public double LastClickTime;
        public Vector2F LastClickPosition;
        public int LastClickCount;
        // The tooltip under way: the node the pointer rests on that has one, since when, and the box shown for it, if any.
        public UiNode? TooltipNode;
        // The text of the tooltip under way, so a changed text shows anew; null for built content, whose builder may be a fresh closure every frame.
        public string? TooltipText;
        public double TooltipSince;
        public Popup? TooltipPopup;
        // A press or Escape put the tooltip away; it stays away until the pointer moves to another node.
        public bool TooltipDismissed;
    }

    // One interaction: from its first button down to its last up, owned by whoever took the first press.
    internal sealed class Sequence
    {
        public Sequence(SequenceOwner owner, MouseButton first, List<UiNode> pressNodes)
        {
            Owner = owner;
            Held.Add(first);
            PressNodes = pressNodes;
        }

        public SequenceOwner Owner { get; }

        public HashSet<MouseButton> Held { get; } = new HashSet<MouseButton>();

        // The press's hit path in the target's own tree: while the UI owns the interaction, only these can be hovered.
        public List<UiNode> PressNodes { get; }

        public List<Participant> Participants { get; } = new List<Participant>();

        public Participant? Claimant { get; set; }

        public InputResult Result
        {
            get
            {
                return Owner switch
                {
                    SequenceOwner.Ui => InputResult.Used,
                    SequenceOwner.Blocked => InputResult.Blocked,
                    _ => InputResult.Unused,
                };
            }
        }

        public List<Participant> Live()
        {
            List<Participant> live = new List<Participant>();
            foreach (Participant participant in Participants)
            {
                if (!participant.Ended)
                {
                    live.Add(participant);
                }
            }
            return live;
        }
    }

    internal sealed class Participant
    {
        public Participant(InputBehavior behavior, UiNode node, int pathIndex)
        {
            Behavior = behavior;
            Node = node;
            PathIndex = pathIndex;
        }

        public InputBehavior Behavior { get; }

        public UiNode Node { get; }

        // The node's place on the press's hit path, target 0; the tracker nearest the target wins an unclaimed release.
        public int PathIndex { get; }

        public PointerCapture? Capture { get; set; }

        public bool Ended { get; set; }

        // Its node or behaviour has gone, and its capture outlives that: events go to the capture's fallback.
        public bool Detached { get; set; }
    }

    // A press being dispatched: what its PointerPress copies read, and where their Track and Claim land.
    internal sealed class PressDispatch
    {
        private readonly UiInput input;
        private readonly Sequence sequence;
        private readonly HitPath path;

        internal PressDispatch(UiInput input, Pointer pointer, Sequence sequence, HitPath path, MouseButton button, Vector2F position, KeyModifiers modifiers, int clickCount)
        {
            this.input = input;
            this.sequence = sequence;
            this.path = path;
            Pointer = pointer;
            Button = button;
            Position = position;
            Modifiers = modifiers;
            ClickCount = clickCount;
        }

        public Pointer Pointer { get; }

        public MouseButton Button { get; }

        public UiNode Target
        {
            get
            {
                return path.Target!;
            }
        }

        public Vector2F Position { get; }

        public KeyModifiers Modifiers { get; }

        public int ClickCount { get; }

        public bool Claimed { get; private set; }

        // Set once the press has gone by: who takes part is settled.
        public bool Done { get; set; }

        public PointerCapture? Join(InputBehavior behavior, UiNode node, bool claim)
        {
            if (Done)
            {
                throw new InvalidOperationException("UI input: a press can only be tracked or claimed while it is being dispatched.");
            }
            if (Claimed)
            {
                throw new InvalidOperationException("UI input: the press was already claimed.");
            }
            Participant participant = Find(behavior, node) ?? Add(behavior, node);
            if (!claim)
            {
                return null;
            }
            Claimed = true;
            return input.Claim(Pointer, sequence, participant, Position);
        }

        // A behaviour that threw leaves without hearing an end; a claim it made stands, so the interaction stays the UI's with no one in it.
        public void Drop(InputBehavior behavior, UiNode node)
        {
            Participant? participant = Find(behavior, node);
            if (participant != null)
            {
                participant.Ended = true;
            }
        }

        private Participant? Find(InputBehavior behavior, UiNode node)
        {
            foreach (Participant existing in sequence.Participants)
            {
                if (existing.Behavior == behavior && existing.Node == node)
                {
                    return existing;
                }
            }
            return null;
        }

        private Participant Add(InputBehavior behavior, UiNode node)
        {
            int index = 0;
            while (index < path.Nodes.Count && path.Nodes[index] != node)
            {
                index++;
            }
            Participant participant = new Participant(behavior, node, index);
            sequence.Participants.Add(participant);
            return participant;
        }
    }
}

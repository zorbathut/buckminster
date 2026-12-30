using System;
using Buckminster.Input;

namespace Buckminster.Ui;

/// <summary>How a node takes part in hit-testing; see <see cref="UiNode.Hit"/>.</summary>
public enum HitMode
{
    /// <summary>Not a target itself, but its children are tested. The default, so layout and decoration never swallow the pointer.</summary>
    Children,
    /// <summary>A target where it is drawn, blocking whatever is beneath.</summary>
    Self,
    /// <summary>The node and its whole subtree are skipped.</summary>
    None,
}

/// <summary>Whether the UI used an input event. What it didn't use is the game's.</summary>
public enum InputResult
{
    /// <summary>Nothing in the UI took it: the game's.</summary>
    Unused,
    /// <summary>The UI took it.</summary>
    Used,
    /// <summary>A modal node took it: it landed outside the modal and what paints above it.</summary>
    Blocked,
}

/// <summary>Why a pointer interaction ended for one participant.</summary>
public enum PointerEndReason
{
    /// <summary>Every button came up, and this participant won the interaction.</summary>
    Released,
    /// <summary>Another participant claimed the interaction, or it ended with no claim and another tracker won.</summary>
    Claimed,
    /// <summary>The participant's node left the tree.</summary>
    Removed,
    /// <summary>The participant's node was disabled.</summary>
    Disabled,
    /// <summary>A modal node opened over the participant's node.</summary>
    Inert,
    /// <summary>The platform took the pointer away: a release the user didn't make (focus loss, a cancelled pointer).</summary>
    PointerCancelled,
}

/// <summary>Input behaviour attached to a node (<see cref="UiNode.Behaviors"/>, or a layout's own <see cref="UiNode.OwnBehavior"/>). Every override is optional. A behaviour hears input only while its node is in the tree, <see cref="UiNode.IsEnabled"/> and not under a modal (enter and leave excepted), and only inside <see cref="UiInput"/>'s calls, never during layout, paint or drawing. One that throws is logged and treated as not having used the event, and leaves any interaction it was part of without hearing its end.</summary>
public abstract class InputBehavior
{
    /// <summary>A press on the hit path, on its way down from the outermost node, before any <see cref="Press"/>. Claiming here takes the interaction before descendants see it.</summary>
    public virtual void PreviewPress(PointerPress press)
    {
    }

    /// <summary>A press on the hit path, on its way up from the target. Call <see cref="PointerPress.Track"/> or <see cref="PointerPress.Claim"/> to take part in the interaction it starts.</summary>
    public virtual void Press(PointerPress press)
    {
    }

    /// <summary>The pointer moved: during an interaction this behaviour takes part in, or otherwise while its node is on the pointer's hit path.</summary>
    public virtual void Moved(PointerMotion motion)
    {
    }

    /// <summary>Another button went down or up during an interaction this behaviour takes part in.</summary>
    public virtual void ButtonChanged(PointerButtonChange change)
    {
    }

    /// <summary>The interaction this behaviour took part in ended for it, exactly once.</summary>
    public virtual void Ended(PointerEnd end)
    {
    }

    /// <summary>The wheel turned over this node's subtree; call <see cref="WheelTurn.Use"/> to stop it going further up.</summary>
    public virtual void Wheel(WheelTurn turn)
    {
    }

    /// <summary>A pointer started hovering this node. Enter and leave reach the behaviours attached when hover changes, enabled or not; <see cref="UiNode.IsHovered"/> is the state itself.</summary>
    public virtual void Entered(Pointer pointer)
    {
    }

    /// <summary>A pointer stopped hovering this node.</summary>
    public virtual void Left(Pointer pointer)
    {
    }

    /// <summary>A key, on its way down from the outermost node to the focused one, before any <see cref="Key"/>.</summary>
    public virtual void PreviewKey(KeyInput key)
    {
    }

    /// <summary>A key, on its way up from the focused node; call <see cref="KeyInput.Use"/> to take it. A behaviour that took a key's press hears its repeats and release here too.</summary>
    public virtual void Key(KeyInput key)
    {
    }

    /// <summary>A navigation action, on its way down from the outermost node to the focused one.</summary>
    public virtual void PreviewNavigate(NavInput nav)
    {
    }

    /// <summary>A navigation action, on its way up from the focused node; call <see cref="NavInput.Use"/> to take it (a slider taking Left and Right). A behaviour that took its press hears its repeats and release here too.</summary>
    public virtual void Navigate(NavInput nav)
    {
    }

    /// <summary>This node gained or lost a user's focus.</summary>
    public virtual void FocusChanged(FocusChange change)
    {
    }

    /// <summary>Text for this node, which a user is editing: an insert at the caret, the IME's composition, or a deletion.</summary>
    public virtual void Text(TextEntry input)
    {
    }

    /// <summary>A user started or stopped editing this node (<see cref="UiUser.BeginEditing"/>).</summary>
    public virtual void EditingChanged(EditingChange change)
    {
    }

    /// <summary>What this behaviour's editing shows the platform's text input while <paramref name="user"/> edits its node: the text, selection and caret. Null, the default, for a behaviour that edits nothing.</summary>
    public virtual TextEditView? EditView(UiUser user)
    {
        return null;
    }

    /// <summary>Assistive tech asked this node to set its value, step it, or expand or collapse (<see cref="SemanticRequest"/>); call <see cref="SemanticRequest.Use"/> when it's done. Asked only of the node itself. A click arrives as Accept, through <see cref="Navigate"/>.</summary>
    public virtual void Assist(SemanticRequest request)
    {
    }

    /// <summary>Navigation found nothing to go to inside this focus scope, whose edge rule kept focus where it was: the place for a bump sound, or for handing focus elsewhere.</summary>
    public virtual void NavigationFailed(NavFailure failure)
    {
    }
}

/// <summary>A behaviour made of replaceable delegates, for an app or a reactive layer to reassign as often as it likes: each is read when the event arrives, so an interaction always reaches the current one.</summary>
public sealed class InputSlots : InputBehavior
{
    public Action<PointerPress>? PreviewPressed { get; set; }

    public Action<PointerPress>? Pressed { get; set; }

    public Action<PointerMotion>? Moving { get; set; }

    public Action<PointerButtonChange>? ButtonChanging { get; set; }

    public Action<PointerEnd>? Ending { get; set; }

    public Action<WheelTurn>? Wheeled { get; set; }

    public Action<Pointer>? Entering { get; set; }

    public Action<Pointer>? Leaving { get; set; }

    public Action<KeyInput>? PreviewKeying { get; set; }

    public Action<KeyInput>? Keying { get; set; }

    public Action<NavInput>? PreviewNavigating { get; set; }

    public Action<NavInput>? Navigating { get; set; }

    public Action<FocusChange>? FocusChanging { get; set; }

    public Action<NavFailure>? NavigationFailing { get; set; }

    public Action<TextEntry>? Texting { get; set; }

    public Action<EditingChange>? EditingChanging { get; set; }

    public Func<UiUser, TextEditView?>? EditViewing { get; set; }

    public Action<SemanticRequest>? Assisting { get; set; }

    /// <inheritdoc/>
    public override void Assist(SemanticRequest request)
    {
        Assisting?.Invoke(request);
    }

    /// <inheritdoc/>
    public override TextEditView? EditView(UiUser user)
    {
        return EditViewing?.Invoke(user);
    }

    /// <inheritdoc/>
    public override void Text(TextEntry input)
    {
        Texting?.Invoke(input);
    }

    /// <inheritdoc/>
    public override void EditingChanged(EditingChange change)
    {
        EditingChanging?.Invoke(change);
    }

    /// <inheritdoc/>
    public override void PreviewPress(PointerPress press)
    {
        PreviewPressed?.Invoke(press);
    }

    /// <inheritdoc/>
    public override void Press(PointerPress press)
    {
        Pressed?.Invoke(press);
    }

    /// <inheritdoc/>
    public override void Moved(PointerMotion motion)
    {
        Moving?.Invoke(motion);
    }

    /// <inheritdoc/>
    public override void ButtonChanged(PointerButtonChange change)
    {
        ButtonChanging?.Invoke(change);
    }

    /// <inheritdoc/>
    public override void Ended(PointerEnd end)
    {
        Ending?.Invoke(end);
    }

    /// <inheritdoc/>
    public override void Wheel(WheelTurn turn)
    {
        Wheeled?.Invoke(turn);
    }

    /// <inheritdoc/>
    public override void Entered(Pointer pointer)
    {
        Entering?.Invoke(pointer);
    }

    /// <inheritdoc/>
    public override void Left(Pointer pointer)
    {
        Leaving?.Invoke(pointer);
    }

    /// <inheritdoc/>
    public override void PreviewKey(KeyInput key)
    {
        PreviewKeying?.Invoke(key);
    }

    /// <inheritdoc/>
    public override void Key(KeyInput key)
    {
        Keying?.Invoke(key);
    }

    /// <inheritdoc/>
    public override void PreviewNavigate(NavInput nav)
    {
        PreviewNavigating?.Invoke(nav);
    }

    /// <inheritdoc/>
    public override void Navigate(NavInput nav)
    {
        Navigating?.Invoke(nav);
    }

    /// <inheritdoc/>
    public override void FocusChanged(FocusChange change)
    {
        FocusChanging?.Invoke(change);
    }

    /// <inheritdoc/>
    public override void NavigationFailed(NavFailure failure)
    {
        NavigationFailing?.Invoke(failure);
    }
}

/// <summary>A button going down with no interaction under way: the start of one. Seen by each behaviour on the hit path in turn, each with its own copy.</summary>
public sealed class PointerPress
{
    private readonly UiInput.PressDispatch dispatch;
    private readonly InputBehavior behavior;

    internal PointerPress(UiInput.PressDispatch dispatch, InputBehavior behavior, UiNode node)
    {
        this.dispatch = dispatch;
        this.behavior = behavior;
        Node = node;
        LocalPosition = UiInput.Local(node, dispatch.Position);
    }

    public Pointer Pointer
    {
        get
        {
            return dispatch.Pointer;
        }
    }

    public MouseButton Button
    {
        get
        {
            return dispatch.Button;
        }
    }

    /// <summary>The node whose behaviour this copy is for.</summary>
    public UiNode Node { get; }

    /// <summary>The node the press hit.</summary>
    public UiNode Target
    {
        get
        {
            return dispatch.Target;
        }
    }

    /// <summary>Where the pointer is, in surface pixels.</summary>
    public Vector2F Position
    {
        get
        {
            return dispatch.Position;
        }
    }

    /// <summary>Where the pointer is in <see cref="UiNode"/>'s logical coordinates, from the top-left it is drawn at.</summary>
    public Vector2F LocalPosition { get; }

    public KeyModifiers Modifiers
    {
        get
        {
            return dispatch.Modifiers;
        }
    }

    /// <summary>1 for a single press; 2, 3 and on for presses on the same target in quick succession, close together.</summary>
    public int ClickCount
    {
        get
        {
            return dispatch.ClickCount;
        }
    }

    /// <summary>Takes part in the interaction: this behaviour hears its moves, other buttons and its end. If nothing claims it by the release, the tracker nearest the target wins it (on one node, the one that joined first). Only during the press's own dispatch.</summary>
    public void Track()
    {
        dispatch.Join(behavior, Node, claim: false);
    }

    // Track and Claim are refused once the press has gone by: they decide who takes part, which is settled when its dispatch ends.

    /// <summary>Takes the interaction outright: every other participant ends with <see cref="PointerEndReason.Claimed"/>, and no later behaviour sees this press. Only during the press's own dispatch.</summary>
    public PointerCapture Claim()
    {
        return dispatch.Join(behavior, Node, claim: true)!;
    }
}

/// <summary>The pointer moving.</summary>
public sealed class PointerMotion
{
    private readonly Func<PointerCapture>? claim;

    internal PointerMotion(Pointer pointer, UiNode? node, Vector2F position, KeyModifiers modifiers, bool interaction, Func<PointerCapture>? claim)
    {
        this.claim = claim;
        Pointer = pointer;
        Node = node;
        Position = position;
        LocalPosition = node != null ? UiInput.Local(node, position) : position;
        Modifiers = modifiers;
        Interaction = interaction;
    }

    public Pointer Pointer { get; }

    /// <summary>The node whose behaviour this is for; null once an <see cref="PointerCapture.OutlivesNode"/> capture's node has gone.</summary>
    public UiNode? Node { get; }

    /// <summary>Surface pixels.</summary>
    public Vector2F Position { get; }

    /// <summary>In <see cref="UiNode"/>'s logical coordinates from the top-left it is drawn at; surface pixels once the node has gone.</summary>
    public Vector2F LocalPosition { get; }

    public KeyModifiers Modifiers { get; }

    /// <summary>True when this is a move within an interaction the behaviour takes part in; false for a move merely over its node.</summary>
    public bool Interaction { get; }

    /// <summary>Takes the interaction this tracking behaviour is part of (a drag passing its slop): every other participant ends with <see cref="PointerEndReason.Claimed"/>. Refused outside an interaction, and once something has claimed it.</summary>
    public PointerCapture Claim()
    {
        if (claim == null)
        {
            throw new InvalidOperationException("UI input: only a behaviour tracking an unclaimed interaction can claim it.");
        }
        return claim();
    }
}

/// <summary>Another button changing during an interaction.</summary>
public sealed class PointerButtonChange
{
    internal PointerButtonChange(Pointer pointer, MouseButton button, bool pressed, bool cancelled, KeyModifiers modifiers)
    {
        Pointer = pointer;
        Button = button;
        Pressed = pressed;
        Cancelled = cancelled;
        Modifiers = modifiers;
    }

    public Pointer Pointer { get; }

    public MouseButton Button { get; }

    public bool Pressed { get; }

    /// <summary>A release the user didn't make.</summary>
    public bool Cancelled { get; }

    public KeyModifiers Modifiers { get; }
}

/// <summary>An interaction ending for one participant.</summary>
public sealed class PointerEnd
{
    internal PointerEnd(Pointer pointer, UiNode? node, PointerEndReason reason, bool inside, Vector2F position)
    {
        Pointer = pointer;
        Node = node;
        Reason = reason;
        Inside = inside;
        Position = position;
    }

    public Pointer Pointer { get; }

    /// <summary>The participant's node; null once an <see cref="PointerCapture.OutlivesNode"/> capture's node has gone.</summary>
    public UiNode? Node { get; }

    public PointerEndReason Reason { get; }

    /// <summary>Whether the pointer was over <see cref="UiNode"/> at the end (on its hit path). A button activates on a <see cref="PointerEndReason.Released"/> end that is inside.</summary>
    public bool Inside { get; }

    /// <summary>The pointer's last position, in surface pixels.</summary>
    public Vector2F Position { get; }
}

/// <summary>A wheel turn over the hit path, bubbling up from the target until something uses it.</summary>
public sealed class WheelTurn
{
    internal WheelTurn(Pointer pointer, UiNode node, Vector2F delta, Vector2F position, KeyModifiers modifiers)
    {
        Pointer = pointer;
        Node = node;
        Delta = delta;
        Position = position;
        Modifiers = modifiers;
    }

    public Pointer Pointer { get; }

    /// <summary>The node whose behaviour this is for.</summary>
    public UiNode Node { get; internal set; }

    /// <summary>Notches, as <see cref="MouseWheelEventData"/> counts them: a positive Y rolls away from the user.</summary>
    public Vector2F Delta { get; }

    /// <summary>Surface pixels.</summary>
    public Vector2F Position { get; }

    public KeyModifiers Modifiers { get; }

    public bool IsUsed { get; private set; }

    /// <summary>Stops the turn here: no behaviour further up sees it.</summary>
    public void Use()
    {
        IsUsed = true;
    }
}

/// <summary>An interaction a behaviour claimed. Its events go to the claiming behaviour while that behaviour is on its node and the node is in the tree. A capture that <see cref="OutlivesNode"/> keeps going when either leaves (a dragged item whose source was rebuilt), delivering to <see cref="Fallback"/> instead; any other ends with <see cref="PointerEndReason.Removed"/>.</summary>
public sealed class PointerCapture
{
    internal PointerCapture(Pointer pointer, UiNode node)
    {
        Pointer = pointer;
        Node = node;
    }

    public Pointer Pointer { get; }

    /// <summary>The node that claimed.</summary>
    public UiNode Node { get; }

    /// <summary>Whether the interaction survives its node or behaviour leaving. Default false.</summary>
    public bool OutlivesNode { get; set; }

    /// <summary>Hears the interaction's moves, buttons and end once its node or behaviour has gone, for a capture that outlives it; usually an <see cref="InputSlots"/>. Null hears nothing.</summary>
    public InputBehavior? Fallback { get; set; }
}

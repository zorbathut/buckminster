using System;
using System.Collections.Generic;
using Buckminster.Input;

namespace Buckminster.Ui;

/// <summary>What a key, a gamepad button or anything else the game binds asks of the focused UI.</summary>
public enum NavAction
{
    Up,
    Down,
    Left,
    Right,
    /// <summary>The next focusable in tree order (Tab).</summary>
    Next,
    /// <summary>The previous focusable in tree order (Shift+Tab).</summary>
    Previous,
    /// <summary>Activate what has focus (Enter, Space, a gamepad's confirm button). Activates on release.</summary>
    Accept,
    /// <summary>Go back or close (Escape, a gamepad's cancel button). Activates on release.</summary>
    Back,
}

/// <summary>Where a held navigation input is.</summary>
public enum NavPhase
{
    Pressed,
    /// <summary>Held: an auto-repeat. Moves focus again; never activates.</summary>
    Repeat,
    Released,
}

/// <summary>Whether a node can take focus, and how. Default <see cref="None"/>.</summary>
public enum Focusable
{
    None,
    /// <summary>Navigation (keys, a gamepad) and code can focus it; a pointer press can't, so clicking a button never takes the keyboard from the game.</summary>
    Navigation,
    /// <summary>A pointer press focuses it too: a text field.</summary>
    NavigationAndPress,
}

/// <summary>What directional or sequential navigation does at the edge of a focus scope. Default <see cref="Stop"/>.</summary>
public enum NavEdge
{
    /// <summary>Focus stays; the scope hears <see cref="InputBehavior.NavigationFailed"/>.</summary>
    Stop,
    /// <summary>Focus wraps to the far side of the scope.</summary>
    Wrap,
    /// <summary>The search goes on in the enclosing scope.</summary>
    Exit,
}

/// <summary>An authored override of where navigation in one direction goes from a node: <see cref="Auto"/> (the default, a spatial search), <see cref="To"/> a node, or <see cref="Block"/>.</summary>
public readonly record struct NavNeighbor
{
    private NavNeighbor(UiNode? target, bool blocked)
    {
        Target = target;
        Blocked = blocked;
    }

    public UiNode? Target { get; }

    public bool Blocked { get; }

    public static NavNeighbor Auto
    {
        get
        {
            return default;
        }
    }

    public static NavNeighbor Block
    {
        get
        {
            return new NavNeighbor(null, true);
        }
    }

    public static NavNeighbor To(UiNode target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return new NavNeighbor(target, false);
    }
}

/// <summary>A user's table from keys to navigation actions, consulted for a key nothing focused used. Starts with the arrows, Tab and Shift+Tab, Enter, Space and Escape; gamepad buttons join the same table when the engine has gamepad input.</summary>
public sealed class KeyBindings
{
    private readonly Dictionary<(KeyCode, KeyModifiers), NavAction> bindings = new Dictionary<(KeyCode, KeyModifiers), NavAction>();

    internal KeyBindings()
    {
        Set(KeyCode.ArrowUp, KeyModifiers.None, NavAction.Up);
        Set(KeyCode.ArrowDown, KeyModifiers.None, NavAction.Down);
        Set(KeyCode.ArrowLeft, KeyModifiers.None, NavAction.Left);
        Set(KeyCode.ArrowRight, KeyModifiers.None, NavAction.Right);
        Set(KeyCode.Tab, KeyModifiers.None, NavAction.Next);
        Set(KeyCode.Tab, KeyModifiers.Shift, NavAction.Previous);
        Set(KeyCode.Enter, KeyModifiers.None, NavAction.Accept);
        Set(KeyCode.NumpadEnter, KeyModifiers.None, NavAction.Accept);
        Set(KeyCode.Space, KeyModifiers.None, NavAction.Accept);
        Set(KeyCode.Escape, KeyModifiers.None, NavAction.Back);
    }

    /// <summary>Binds <paramref name="key"/> held with exactly <paramref name="modifiers"/> to <paramref name="action"/>, replacing any binding it had.</summary>
    public void Set(KeyCode key, KeyModifiers modifiers, NavAction action)
    {
        if (!Enum.IsDefined(action))
        {
            throw new ArgumentOutOfRangeException(nameof(action), action, "Not a NavAction.");
        }
        bindings[(key, modifiers)] = action;
    }

    public bool Remove(KeyCode key, KeyModifiers modifiers)
    {
        return bindings.Remove((key, modifiers));
    }

    public bool TryGet(KeyCode key, KeyModifiers modifiers, out NavAction action)
    {
        return bindings.TryGetValue((key, modifiers), out action);
    }
}

/// <summary>A key, routed from the focused node up, preview first from the outermost node in.</summary>
public sealed class KeyInput
{
    internal KeyInput(UiUser user, KeyEventData key, UiNode node)
    {
        User = user;
        Key = key;
        Node = node;
    }

    public UiUser User { get; }

    public KeyEventData Key { get; }

    /// <summary>The node whose behaviour this is for.</summary>
    public UiNode Node { get; internal set; }

    public bool IsUsed { get; private set; }

    /// <summary>Takes the key: nothing further hears it, its repeats and release come to this behaviour alone, and the key bindings never see it.</summary>
    public void Use()
    {
        IsUsed = true;
    }
}

/// <summary>A navigation action, routed from the focused node up like a key. A behaviour that uses its press hears its repeats and release; Accept and Back activate on a release that isn't cancelled.</summary>
public sealed class NavInput
{
    internal NavInput(UiUser user, NavAction action, NavPhase phase, bool cancelled, UiNode node)
    {
        User = user;
        Action = action;
        Phase = phase;
        Cancelled = cancelled;
        Node = node;
    }

    public UiUser User { get; }

    public NavAction Action { get; }

    public NavPhase Phase { get; }

    /// <summary>A release the user didn't make (focus loss): don't activate.</summary>
    public bool Cancelled { get; }

    /// <summary>The node whose behaviour this is for.</summary>
    public UiNode Node { get; internal set; }

    public bool IsUsed { get; private set; }

    /// <summary>Takes the action: nothing further hears it, and no default (moving focus) runs.</summary>
    public void Use()
    {
        IsUsed = true;
    }
}

/// <summary>Navigation that found nowhere to go: nothing in <see cref="Action"/>'s direction inside <see cref="Scope"/>, whose edge rule kept focus where it was.</summary>
public sealed class NavFailure
{
    internal NavFailure(UiUser user, NavAction action, UiNode scope)
    {
        User = user;
        Action = action;
        Scope = scope;
    }

    public UiUser User { get; }

    public NavAction Action { get; }

    /// <summary>The innermost scope the move started in, which hears the failure.</summary>
    public UiNode Scope { get; }
}

/// <summary>What moved a user's focus.</summary>
public enum FocusCause
{
    /// <summary>Directional navigation: arrows, a stick.</summary>
    Directional,
    /// <summary>Sequential navigation: Tab or Shift+Tab (<see cref="NavAction.Next"/>, <see cref="NavAction.Previous"/>).</summary>
    Sequential,
    /// <summary>A pointer press on a node focusable by press, or one the game took ending a press-given focus.</summary>
    Press,
    /// <summary>The app: <see cref="UiUser.Focus"/>, or editing beginning on a node.</summary>
    Code,
    /// <summary>The input repairing focus: the focused node left, was disabled or went under a modal, or a navigation scope came to the top.</summary>
    Restore,
    /// <summary>Assistive tech, such as a screen reader moving to a node (<see cref="UiInput.Perform"/>). A text field starts editing, as it does for Tab.</summary>
    Assistive,
}

/// <summary>A node gaining or losing a user's focus.</summary>
public sealed class FocusChange
{
    internal FocusChange(UiUser user, UiNode node, bool gained, FocusCause cause)
    {
        User = user;
        Node = node;
        Gained = gained;
        Cause = cause;
    }

    /// <summary>What moved the focus, as the node gaining it sees it: a text field starts editing when Tab brings it focus, never when arrows do.</summary>
    public FocusCause Cause { get; }

    public UiUser User { get; }

    public UiNode Node { get; }

    public bool Gained { get; }
}

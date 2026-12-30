using System;
using Buckminster.Input;

namespace Buckminster.Ui;

/// <summary>A button's input: it activates on a primary press released over its node (a press dragged off and released elsewhere doesn't), and on Accept released while it or something inside it is focused, never on a cancelled release. While a pointer holds it down, or Accept, its node is pressed (<see cref="UiNode.IsPressed"/>), which its look shows. Attach it with <see cref="Widgets.Button"/>, or to a node set up as you like.</summary>
public sealed class InputButton : InputBehavior
{
    /// <summary>Called when the button activates, with the user who activated it (a pointer's user, or the user whose Accept it was). Reassigning it is free, so a reactive layer can set it every frame.</summary>
    public Action<UiUser>? Activated { get; set; }

    /// <inheritdoc/>
    public override void Press(PointerPress press)
    {
        if (press.Button == MouseButton.Left)
        {
            press.Track();
        }
    }

    /// <inheritdoc/>
    public override void Ended(PointerEnd end)
    {
        if (end.Reason == PointerEndReason.Released && end.Inside)
        {
            Activated?.Invoke(end.Pointer.User);
        }
    }

    /// <inheritdoc/>
    public override void Navigate(NavInput nav)
    {
        if (nav.Action != NavAction.Accept)
        {
            return;
        }
        // Taking the press makes its repeats and release ours, and its hold presses the node.
        nav.Use();
        if (nav.Phase == NavPhase.Released && !nav.Cancelled)
        {
            Activated?.Invoke(nav.User);
        }
    }
}

/// <summary>The widgets that are a setup for a container of any kind, rather than a kind of their own: its look (a <see cref="StyleSlot"/>, so it follows the root's theme unless given a <see cref="UiNode.Style"/>), its hit-testing, focus and semantics, and a behaviour that the caller makes and keeps (such as <see cref="InputButton"/>).  Sizing, placement and look overrides are the caller's, and nothing here sets them, so a caller that stops setting one (a reactive layer, say) can put it back without knowing the widget.</summary>
public static class Widgets
{
    /// <summary>Makes <paramref name="container"/>, a node of any kind, a button: in the theme's button look, hit by a pointer, focusable by navigation (a click doesn't take focus from the game), a button named from its content to assistive tech, and activated by <paramref name="input"/>. Its kind arranges its content (a label, an icon, anything), as it would otherwise.</summary>
    public static void Button(UiNode container, InputButton input)
    {
        container.StyleSlot = StyleSlot.Button;
        container.Hit = HitMode.Self;
        container.Focusable = Focusable.Navigation;
        container.Semantics = new Semantics { Role = SemanticRole.Button };
        container.Behaviors.Add(input);
    }

    /// <summary>Makes <paramref name="container"/>, a node of any kind, a radio group: <paramref name="group"/> is bound to it (a group binds to one node), and the radio buttons (<see cref="UiRadio{T}"/>) go inside it, arranged by its kind. It is a focus scope that navigation leaves at its edges, and assistive tech sees a radio group.</summary>
    public static void RadioGroup<T>(UiNode container, RadioGroup<T> group)
    {
        group.Bind(container);
        container.FocusScope = true;
        container.NavEdge = NavEdge.Exit;
        container.Semantics = new Semantics { Role = SemanticRole.RadioGroup };
        container.Behaviors.Add(new RadioGroupInput<T>(group));
    }

    // A radio group's arrows: its node hears them from the focused button on their way up.
    private sealed class RadioGroupInput<T> : InputBehavior
    {
        private readonly RadioGroup<T> group;

        public RadioGroupInput(RadioGroup<T> group)
        {
            this.group = group;
        }

        public override void Navigate(NavInput nav)
        {
            group.Navigate(nav);
        }
    }
}

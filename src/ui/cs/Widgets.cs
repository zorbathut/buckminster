using System;
using Buckminster.Input;

namespace Buckminster.Ui;

/// <summary>A button's input: it activates on a primary press released over its node (a press dragged off and released elsewhere doesn't), and on Accept released while it or something inside it is focused, never on a cancelled release. While a pointer holds it down, or Accept, its node is pressed (<see cref="Node.IsPressed"/>), which its look shows. Attach it with <see cref="Widgets.Button"/>, or to a node set up as you like.</summary>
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

/// <summary>Factories for the basic widgets. A widget is a plain <see cref="Node"/> set up for its part: its look (a <see cref="StyleSlot"/>, so it follows the root's theme unless given a <see cref="Node.Style"/>), its hit-testing, focus and semantics, and for an interactive one, a behaviour that the caller makes and keeps (such as <see cref="InputButton"/>). Content is the caller's: give the node a layout, then add children to its slots, as for any node. Sizing, placement and look overrides are the caller's too, and a factory leaves them at the bare node's defaults, so a caller that stops setting one (a reactive layer, say) can put it back without knowing the widget.</summary>
public static class Widgets
{
    /// <summary>A panel: a node in the theme's panel look, which a pointer passes through.</summary>
    public static Node Panel(UiRoot root)
    {
        Node node = root.CreateNode();
        node.StyleSlot = StyleSlot.Panel;
        return node;
    }

    /// <summary>A label: <paramref name="text"/> in the text style it inherits (its parent's, such as its button's, else the theme's).</summary>
    public static Node Label(UiRoot root, string text)
    {
        Node node = root.CreateNode();
        node.Layout = new LayoutText(text);
        return node;
    }

    /// <summary>A button: a node in the theme's button look that a pointer hits, that navigation can focus (a click doesn't take focus from the game), that assistive tech sees as a button named from its content, and that <paramref name="input"/> makes activate. Give it a layout, then content as children (a label, an icon, anything).</summary>
    public static Node Button(UiRoot root, InputButton input)
    {
        Node node = root.CreateNode();
        node.StyleSlot = StyleSlot.Button;
        node.Hit = HitMode.Self;
        node.Focusable = Focusable.Navigation;
        node.Semantics = new Semantics { Role = SemanticRole.Button };
        node.Behaviors.Add(input);
        return node;
    }

    /// <summary>A check box: a node laid out by <paramref name="check"/> (an indicator, then the node's one child as its label) in the theme's check box look, that a pointer hits, navigation can focus, and assistive tech sees as a check box named from its content.</summary>
    public static Node CheckBox(UiRoot root, LayoutCheck check)
    {
        return Interactive(root, StyleSlot.CheckBox, check);
    }

    /// <summary>A radio group: a node <paramref name="group"/> is bound to (a group binds to one node), whose radio buttons (<see cref="Radio{T}"/>) go inside it, laid out as the caller likes. It is a focus scope that navigation leaves at its edges, and assistive tech sees a radio group.</summary>
    public static Node RadioGroup<T>(UiRoot root, RadioGroup<T> group)
    {
        Node node = root.CreateNode();
        node.FocusScope = true;
        node.NavEdge = NavEdge.Exit;
        node.Semantics = new Semantics { Role = SemanticRole.RadioGroup };
        node.Behaviors.Add(new RadioGroupInput<T>(group));
        group.Bind(node);
        return node;
    }

    /// <summary>A radio button: a node laid out by <paramref name="radio"/> (an indicator, then the node's one child as its label) in the theme's radio look, that a pointer hits, navigation can focus, and assistive tech sees as a radio button named from its content. Put it inside its group's node.</summary>
    public static Node Radio<T>(UiRoot root, LayoutRadio<T> radio)
    {
        return Interactive(root, StyleSlot.Radio, radio);
    }

    /// <summary>A slider: a node laid out by <paramref name="slider"/> in the theme's slider look, that a pointer hits, navigation can focus, and assistive tech sees as a slider.</summary>
    public static Node Slider(UiRoot root, LayoutSlider slider)
    {
        return Interactive(root, StyleSlot.Slider, slider);
    }

    /// <summary>A progress bar: a node laid out by <paramref name="progress"/>, which a pointer passes through.</summary>
    public static Node Progress(UiRoot root, LayoutProgress progress)
    {
        Node node = root.CreateNode();
        node.Layout = progress;
        return node;
    }

    /// <summary>A dropdown: a node laid out by <paramref name="dropdown"/> in the theme's dropdown look, that a pointer hits and navigation can focus.</summary>
    public static Node Dropdown<T>(UiRoot root, LayoutDropdown<T> dropdown)
    {
        return Interactive(root, StyleSlot.Dropdown, dropdown);
    }

    // A widget whose layout holds its value and input: hit by a pointer, focusable by navigation (a click doesn't take focus from the game).
    private static Node Interactive(UiRoot root, StyleSlot slot, Layout layout)
    {
        Node node = root.CreateNode();
        node.StyleSlot = slot;
        node.Hit = HitMode.Self;
        node.Focusable = Focusable.Navigation;
        node.Layout = layout;
        return node;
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

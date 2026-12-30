using System;
using System.Collections.Generic;
using Buckminster.Input;

namespace Buckminster.Ui;

/// <summary>A set of radio buttons that one value chooses between: the group holds the value, and each button (<see cref="LayoutRadio{T}"/>) is checked while it equals the button's own. Bind it to the node its buttons sit inside with <see cref="Widgets.RadioGroup"/>; that node becomes a focus scope assistive tech sees as a radio group, and while focus is on one of its buttons, an arrow along <see cref="Axis"/> moves focus to the next button and chooses it. At the last button, or across the axis, arrows navigate out as usual, and focus arriving from outside chooses nothing.</summary>
public sealed class RadioGroup<T>
{
    // The value as the group's node publishes it to the buttons inside, which repaints them (and whatever else inside inherits it) when it changes. A per-group descriptor, so groups never see each other's values.
    private readonly InheritedProperty<Selection?> selection = new InheritedProperty<Selection?>("RadioGroup", null, Invalidation.Paint);
    private UiNode? node;
    private Axis axis = Axis.Vertical;

    /// <summary>A group choosing <paramref name="initial"/>, which may match none of its buttons.</summary>
    public RadioGroup(T initial)
    {
        Value = new UserValue<T>(initial, () => node?.Root?.Input?.Time, value => value, apply =>
        {
            apply();
            Publish();
        });
    }

    /// <summary>The value chosen, which the user changes by choosing a button and the app may set too. A value no button has checks none.</summary>
    public UserValue<T> Value { get; }

    /// <summary>The axis its buttons are laid out along, which its arrows follow. Default vertical.</summary>
    public Axis Axis
    {
        get
        {
            return axis;
        }
        set
        {
            if (!Enum.IsDefined(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "Not an Axis.");
            }
            axis = value;
        }
    }

    /// <summary>The node the group is bound to, once <see cref="Widgets.RadioGroup"/> has bound it.</summary>
    public UiNode? Node
    {
        get
        {
            return node;
        }
    }

    internal void Bind(UiNode groupNode)
    {
        if (node != null)
        {
            throw new InvalidOperationException($"UI radio group: already bound to node {node.Id}; a group has one node.");
        }
        node = groupNode;
        Publish();
    }

    // Whether `button` (a node inside the group's) shows the group's value `value`.
    internal bool Shows(UiNode button, T value)
    {
        return button.GetInherited(selection) is Selection shown && EqualityComparer<T>.Default.Equals(shown.Value, value);
    }

    private void Publish()
    {
        node?.SetInherited(selection, new Selection(Value.Value));
    }

    // An arrow along the axis, while focus is on one of the group's buttons: the next button takes focus and is chosen.
    internal void Navigate(NavInput nav)
    {
        if (node == null || nav.Phase == NavPhase.Released || nav.User.Focused is not UiNode focused)
        {
            return;
        }
        int step = Step(nav.Action);
        if (step == 0)
        {
            return;
        }
        List<(UiNode Button, LayoutRadio<T> Layout)> buttons = new List<(UiNode, LayoutRadio<T>)>();
        Collect(node, buttons);
        int at = buttons.FindIndex(button => Contains(button.Button, focused));
        if (at < 0)
        {
            return;
        }
        // At either end the arrow isn't the group's, so navigation carries it out.
        for (int index = at + step; index >= 0 && index < buttons.Count; index += step)
        {
            (UiNode button, LayoutRadio<T> layout) = buttons[index];
            if (button.IsPlaced && button.IsEnabled && button.Focusable != Focusable.None)
            {
                nav.Use();
                nav.User.Focus(button);
                Value.Propose(layout.Value);
                return;
            }
        }
    }

    private int Step(NavAction action)
    {
        if (axis == Axis.Vertical)
        {
            return action == NavAction.Down ? 1 : action == NavAction.Up ? -1 : 0;
        }
        int forward = node!.EffectiveDirection == Direction.Rtl ? -1 : 1;
        return action == NavAction.Right ? forward : action == NavAction.Left ? -forward : 0;
    }

    // The group's own buttons in tree order (a nested group's are its own).
    private void Collect(UiNode at, List<(UiNode, LayoutRadio<T>)> buttons)
    {
        foreach (UiNode child in at.Children)
        {
            if (child.Layout is LayoutRadio<T> radio && radio.Group == this)
            {
                buttons.Add((child, radio));
            }
            Collect(child, buttons);
        }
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

    private sealed record class Selection(T Value);
}

/// <summary>A radio button: an indicator at the inline start, then at most one content child (its label, or anything). It is checked while its <see cref="Group"/>'s value equals its <see cref="Value"/>, as long as it sits inside the group's node, and activating anywhere on it (a primary press released over it, or Accept) chooses its value. It paints the indicator from <see cref="Style"/> in its node's interaction state. Set a node up as one with <see cref="Widgets.Radio"/>.</summary>
public sealed class LayoutRadio<T> : Layout
{
    private readonly InputButton behavior;
    private RadioGroup<T>? group;
    private T value;
    private StyleIndicator? style;

    /// <summary>A radio button choosing <paramref name="value"/> in <paramref name="group"/>.</summary>
    public LayoutRadio(RadioGroup<T>? group, T value)
    {
        this.group = group;
        this.value = value;
        behavior = new InputButton { Activated = Choose };
    }

    /// <summary>The group it chooses in; null for none, which leaves it unchecked and inert.</summary>
    public RadioGroup<T>? Group
    {
        get
        {
            return group;
        }
        set
        {
            Set(ref group, value, Invalidation.Paint, nameof(Group));
        }
    }

    /// <summary>The value it chooses.</summary>
    public T Value
    {
        get
        {
            return value;
        }
        set
        {
            Set(ref this.value, value, Invalidation.Paint, nameof(Value));
        }
    }

    /// <summary>The indicator's look, or null (the default) for the theme's (<see cref="Theme.RadioParts"/>).</summary>
    public StyleIndicator? Style
    {
        get
        {
            return style;
        }
        set
        {
            if (Equals(style, value))
            {
                return;
            }
            value?.Validate("a radio button's Style", Owner?.Root);
            Set(ref style, value, Invalidation.Measure, nameof(Style));
        }
    }

    /// <summary>Whether it shows as checked: inside its group's node, with the group's value its own.</summary>
    public bool IsChecked
    {
        get
        {
            return group != null && Owner is UiNode node && group.Shows(node, value);
        }
    }

    /// <inheritdoc/>
    public override InputBehavior? Behavior
    {
        get
        {
            return behavior;
        }
    }

    /// <inheritdoc/>
    public override Type? ParamsType
    {
        get
        {
            return null;
        }
    }

    /// <inheritdoc/>
    public override IReadOnlyList<Slot> Slots
    {
        get
        {
            return [Slot.Content];
        }
    }

    /// <inheritdoc/>
    public override Extent MeasureWidth(MeasureContext context)
    {
        return IndicatorRow.MeasureWidth(context, EffectiveStyle);
    }

    /// <inheritdoc/>
    public override ExtentHeight MeasureHeight(MeasureContext context, float width)
    {
        return IndicatorRow.MeasureHeight(context, width, EffectiveStyle);
    }

    /// <inheritdoc/>
    public override void Arrange(ArrangeContext context, Vector2F size)
    {
        IndicatorRow.Arrange(context, size, EffectiveStyle);
    }

    /// <inheritdoc/>
    public override void Paint(PaintContext context, Vector2F size)
    {
        IndicatorRow.Paint(context, size, EffectiveStyle, IsChecked);
    }

    /// <inheritdoc/>
    public override Semantics? Describe()
    {
        return new Semantics { Role = SemanticRole.RadioButton, Toggled = IsChecked ? SemanticToggled.True : SemanticToggled.False };
    }

    private StyleIndicator EffectiveStyle
    {
        get
        {
            UiNode node = Owner ?? throw new InvalidOperationException("UI radio button: measured or painted with no node.");
            return style ?? node.Root!.Theme.RadioParts;
        }
    }

    private void Choose(UiUser user)
    {
        if (group == null || Owner is not UiNode node)
        {
            return;
        }
        if (group.Node == null || !Contains(group.Node, node))
        {
            Log.ErrorOnce($"UI radio button: node {node.Id} isn't inside its group's node, so it shows unchecked and chooses nothing; put it inside the node its RadioGroup is bound to.", "ui", this);
            return;
        }
        if (!EqualityComparer<T>.Default.Equals(group.Value.Value, value))
        {
            group.Value.Propose(value);
        }
    }

    private static bool Contains(UiNode ancestor, UiNode node)
    {
        for (UiNode? walk = node; walk != null; walk = walk.InputParent)
        {
            if (walk == ancestor)
            {
                return true;
            }
        }
        return false;
    }
}

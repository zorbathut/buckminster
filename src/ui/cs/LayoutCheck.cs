using System;
using System.Collections.Generic;
using Buckminster.Input;

namespace Buckminster.Ui;

/// <summary>A check box: an indicator at the inline start, checked or not, then at most one content child (its label, or anything), which activating anywhere on the node toggles: a primary press released over it, or Accept. It paints the indicator from <see cref="Style"/> in its node's interaction state, so the whole row's hover, press and disabled reach it. Set a node up as one with <see cref="Widgets.CheckBox"/>.</summary>
public sealed class LayoutCheck : Layout
{
    private readonly InputButton behavior;
    private StyleIndicator? style;

    /// <summary>An unchecked check box.</summary>
    public LayoutCheck()
    {
        behavior = new InputButton { Activated = Toggle };
        Checked = new UserValue<bool>(false, () => Owner?.Root.Input?.Time, value => value, apply => Change(nameof(Checked), Invalidation.Paint, apply));
    }

    /// <summary>Whether it is checked, which the user toggles and the app may set too.</summary>
    public UserValue<bool> Checked { get; }

    /// <summary>The indicator's look, or null (the default) for the theme's (<see cref="Theme.CheckBoxParts"/>).</summary>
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
            value?.Validate("a check box's Style", Owner?.Root);
            Set(ref style, value, Invalidation.Measure, nameof(Style));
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
    public override IReadOnlyList<NodeSlot> Slots
    {
        get
        {
            return [NodeSlot.Content];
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
        IndicatorRow.Paint(context, size, EffectiveStyle, Checked.Value);
    }

    /// <inheritdoc/>
    public override Semantics? Describe()
    {
        return new Semantics { Role = SemanticRole.CheckBox, Toggled = Checked.Value ? SemanticToggled.True : SemanticToggled.False };
    }

    private StyleIndicator EffectiveStyle
    {
        get
        {
            Node node = Owner ?? throw new InvalidOperationException("UI check box: measured or painted with no node.");
            return style ?? node.Root.Theme.CheckBoxParts;
        }
    }

    private void Toggle(UiUser user)
    {
        Checked.Propose(!Checked.Value);
    }
}

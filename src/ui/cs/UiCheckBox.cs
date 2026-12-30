using System;
using System.Collections.Generic;
using Buckminster.Input;

namespace Buckminster.Ui;

/// <summary>A check box: an indicator at the inline start, checked or not, then at most one content child (its label, or anything), which activating anywhere on the node toggles: a primary press released over it, or Accept. It paints the indicator from <see cref="PartsStyle"/> in its node's interaction state, so the whole row's hover, press and disabled reach it.</summary>
public class UiCheckBox : UiNode
{
    private readonly InputButton behavior;
    private StyleIndicator? style;

    /// <summary>An unchecked check box.</summary>
    public UiCheckBox()
    {
        StyleSlot = StyleSlot.CheckBox;
        Hit = HitMode.Self;
        Focusable = Focusable.Navigation;
        behavior = new InputButton { Activated = Toggle };
        Checked = new UserValue<bool>(false, () => Root?.Input?.Time, value => value, apply => Change(nameof(Checked), Invalidation.Paint, apply));
    }

    /// <summary>Whether it is checked, which the user toggles and the app may set too.</summary>
    public UserValue<bool> Checked { get; }

    /// <summary>The indicator's look, or null (the default) for the theme's (<see cref="Theme.CheckBoxParts"/>).</summary>
    public StyleIndicator? PartsStyle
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
            value?.Validate("a check box's PartsStyle", Root);
            Set(ref style, value, Invalidation.Measure, nameof(PartsStyle));
        }
    }

    /// <inheritdoc/>
    protected override void ValidateRoot(UiRoot root)
    {
        base.ValidateRoot(root);
        style?.Validate("a check box's PartsStyle", root);
    }

    /// <inheritdoc/>
    protected internal override InputBehavior? OwnBehavior
    {
        get
        {
            return behavior;
        }
    }

    /// <inheritdoc/>
    protected override void DeclareSlots(SlotDeclarations<UiNode> slots)
    {
        base.DeclareSlots(slots);
        slots.Declare<UiNode>(Slot.Content);
    }

    /// <inheritdoc/>
    protected override Extent MeasureWidth(MeasureContext context)
    {
        return IndicatorRow.MeasureWidth(context, EffectiveParts);
    }

    /// <inheritdoc/>
    protected override ExtentHeight MeasureHeight(MeasureContext context, float width)
    {
        return IndicatorRow.MeasureHeight(context, width, EffectiveParts);
    }

    /// <inheritdoc/>
    protected override void Arrange(ArrangeContext context, Vector2F size)
    {
        IndicatorRow.Arrange(context, size, EffectiveParts);
    }

    /// <inheritdoc/>
    protected override void Paint(PaintContext context, Vector2F size)
    {
        IndicatorRow.Paint(context, size, EffectiveParts, Checked.Value);
    }

    /// <inheritdoc/>
    protected internal override Semantics? Describe()
    {
        return new Semantics { Role = SemanticRole.CheckBox, Toggled = Checked.Value ? SemanticToggled.True : SemanticToggled.False };
    }

    private StyleIndicator EffectiveParts
    {
        get
        {
            return style ?? Root!.Theme.CheckBoxParts;
        }
    }

    private void Toggle(UiUser user)
    {
        Checked.Propose(!Checked.Value);
    }
}

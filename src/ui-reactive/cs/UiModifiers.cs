using System;
using System.Numerics;

namespace Buckminster.Ui;

/// <summary>What a builder call returns that takes modifiers (<see cref="UiModifiers"/>): a leaf's <see cref="UiLeaf"/>, and a container's or popup's <see cref="UiScope"/>. Only this package implements it.</summary>
public interface IUiModifiable
{
    // Marks `which` as set this run on the node, refusing use outside a run, and returns the node's record.
    internal UiTarget Mark(UiModifier which);

    // Makes `handler` the node's size observer for this run, wrapped to ask for a run after it.
    internal void ObserveSize(Action<SizeChange> handler);
}

// The node properties build code sets through modifiers, one bit each in a node's masks (UiTarget); named as the UiNode property each sets.
internal enum UiModifier
{
    Width,
    Height,
    MinWidth,
    MaxWidth,
    MinHeight,
    MaxHeight,
    AlignInline,
    AlignBlock,
    Padding,
    Style,
    TextStyle,
    Tooltip,
    Enabled,
    ClipChildren,
    Zoom,
    Direction,
    LayoutParams,
    SizeChanged,
}

/// <summary>The node properties build code sets on what a builder call returns, beyond what the call takes: <c>ui.Label(text).Width(SizeSpec.Fill)</c>, or <c>using (ui.Stack(Axis.Vertical).Padding(new Thickness(8)))</c>. Like the call's own arguments, a modifier holds for the run that says it: one a run stops setting (under an <c>if</c> that turned false, say) goes back to unset when the run ends, and setting one to its current value costs nothing. Set these properties only through modifiers on nodes the layer builds: a direct write to the node sticks, and the next modifier or reset overwrites it.</summary>
public static class UiModifiers
{
    internal static ulong Bit(UiModifier which)
    {
        return 1UL << (int)which;
    }

    /// <summary>The width rule (<see cref="UiNode.Width"/>); unset, <see cref="SizeSpec.Fit"/>.</summary>
    public static T Width<T>(this T target, SizeSpec width) where T : IUiModifiable, allows ref struct
    {
        target.Mark(UiModifier.Width).Node.Width = width;
        return target;
    }

    /// <summary>The height rule (<see cref="UiNode.Height"/>); unset, <see cref="SizeSpec.Fit"/>.</summary>
    public static T Height<T>(this T target, SizeSpec height) where T : IUiModifiable, allows ref struct
    {
        target.Mark(UiModifier.Height).Node.Height = height;
        return target;
    }

    /// <summary>The smallest width (<see cref="UiNode.MinWidth"/>); unset, 0. A maximum below it that this run hasn't set is lifted first, so a minimum and a maximum set by turns in different runs never clash.</summary>
    public static T MinWidth<T>(this T target, float width) where T : IUiModifiable, allows ref struct
    {
        UiTarget made = target.Mark(UiModifier.MinWidth);
        if (float.IsFinite(width) && width > made.Node.MaxWidth && !made.Has(UiModifier.MaxWidth))
        {
            made.Node.MaxWidth = float.PositiveInfinity;
        }
        made.Node.MinWidth = width;
        return target;
    }

    /// <summary>The largest width (<see cref="UiNode.MaxWidth"/>); unset, unbounded. A minimum above it that this run hasn't set is dropped first, as for <see cref="MinWidth"/>.</summary>
    public static T MaxWidth<T>(this T target, float width) where T : IUiModifiable, allows ref struct
    {
        UiTarget made = target.Mark(UiModifier.MaxWidth);
        if (IsBound(width) && width < made.Node.MinWidth && !made.Has(UiModifier.MinWidth))
        {
            made.Node.MinWidth = 0;
        }
        made.Node.MaxWidth = width;
        return target;
    }

    /// <summary>The smallest height (<see cref="UiNode.MinHeight"/>); unset, 0. A maximum below it that this run hasn't set is lifted first, as for <see cref="MinWidth"/>.</summary>
    public static T MinHeight<T>(this T target, float height) where T : IUiModifiable, allows ref struct
    {
        UiTarget made = target.Mark(UiModifier.MinHeight);
        if (float.IsFinite(height) && height > made.Node.MaxHeight && !made.Has(UiModifier.MaxHeight))
        {
            made.Node.MaxHeight = float.PositiveInfinity;
        }
        made.Node.MinHeight = height;
        return target;
    }

    /// <summary>The largest height (<see cref="UiNode.MaxHeight"/>); unset, unbounded. A minimum above it that this run hasn't set is dropped first, as for <see cref="MinWidth"/>.</summary>
    public static T MaxHeight<T>(this T target, float height) where T : IUiModifiable, allows ref struct
    {
        UiTarget made = target.Mark(UiModifier.MaxHeight);
        if (IsBound(height) && height < made.Node.MinHeight && !made.Has(UiModifier.MinHeight))
        {
            made.Node.MinHeight = 0;
        }
        made.Node.MaxHeight = height;
        return target;
    }

    /// <summary>Where the node sits in the space its parent gives it on the inline axis (<see cref="UiNode.AlignInline"/>); unset, <see cref="Align.Start"/>.</summary>
    public static T AlignInline<T>(this T target, Align align) where T : IUiModifiable, allows ref struct
    {
        target.Mark(UiModifier.AlignInline).Node.AlignInline = align;
        return target;
    }

    /// <summary>Where the node sits in the space its parent gives it on the block axis (<see cref="UiNode.AlignBlock"/>); unset, <see cref="Align.Start"/>.</summary>
    public static T AlignBlock<T>(this T target, Align align) where T : IUiModifiable, allows ref struct
    {
        target.Mark(UiModifier.AlignBlock).Node.AlignBlock = align;
        return target;
    }

    /// <summary>The node's padding (<see cref="UiNode.Padding"/>); unset, its look's.</summary>
    public static T Padding<T>(this T target, Thickness padding) where T : IUiModifiable, allows ref struct
    {
        target.Mark(UiModifier.Padding).Node.Padding = padding;
        return target;
    }

    /// <summary>The node's look (<see cref="UiNode.Style"/>); unset, the theme's look for the node's kind.</summary>
    public static T Style<T>(this T target, StyleBox style) where T : IUiModifiable, allows ref struct
    {
        ArgumentNullException.ThrowIfNull(style);
        target.Mark(UiModifier.Style).Node.Style = style;
        return target;
    }

    /// <summary>The text style the node's subtree takes (<see cref="UiNode.TextStyle"/>); unset, its look's or its ancestors'.</summary>
    public static T TextStyle<T>(this T target, StyleText style) where T : IUiModifiable, allows ref struct
    {
        ArgumentNullException.ThrowIfNull(style);
        target.Mark(UiModifier.TextStyle).Node.TextStyle = style;
        return target;
    }

    /// <summary>A text tooltip (<see cref="UiNode.Tooltip"/>); unset, none. The same text each run costs nothing.</summary>
    public static T Tooltip<T>(this T target, string text) where T : IUiModifiable, allows ref struct
    {
        ArgumentNullException.ThrowIfNull(text);
        UiNode node = target.Mark(UiModifier.Tooltip).Node;
        if (node.Tooltip?.Text != text)
        {
            node.Tooltip = new Tooltip(text);
        }
        return target;
    }

    /// <summary>The node's own enabled switch (<see cref="UiNode.Enabled"/>); unset, true.</summary>
    public static T Enabled<T>(this T target, bool enabled) where T : IUiModifiable, allows ref struct
    {
        target.Mark(UiModifier.Enabled).Node.Enabled = enabled;
        return target;
    }

    /// <summary>Whether the node clips its descendants (<see cref="UiNode.ClipChildren"/>); unset, false.</summary>
    public static T ClipChildren<T>(this T target, bool clip) where T : IUiModifiable, allows ref struct
    {
        target.Mark(UiModifier.ClipChildren).Node.ClipChildren = clip;
        return target;
    }

    /// <summary>The node's zoom, it and its subtree in units this many times its parent's (<see cref="UiNode.Zoom"/>); unset, 1.</summary>
    public static T Zoom<T>(this T target, float zoom) where T : IUiModifiable, allows ref struct
    {
        target.Mark(UiModifier.Zoom).Node.Zoom = zoom;
        return target;
    }

    /// <summary>The node's own inline direction (<see cref="UiNode.Direction"/>); unset, its parent's.</summary>
    public static T Direction<T>(this T target, Direction direction) where T : IUiModifiable, allows ref struct
    {
        target.Mark(UiModifier.Direction).Node.Direction = direction;
        return target;
    }

    /// <summary>What the node's parent's layout places it by (<see cref="UiNode.LayoutParams"/>), such as a grid's cell; unset, none.</summary>
    public static T LayoutParams<T>(this T target, ILayoutParams parameters) where T : IUiModifiable, allows ref struct
    {
        ArgumentNullException.ThrowIfNull(parameters);
        target.Mark(UiModifier.LayoutParams).Node.LayoutParams = parameters;
        return target;
    }

    /// <summary>The node's size observer (<see cref="UiNode.SizeChanged"/>), asking for a run after each call as the builder's handlers do; unset, none. A fresh delegate each run doesn't call it again: it hears only size changes.</summary>
    public static T SizeChanged<T>(this T target, Action<SizeChange> observer) where T : IUiModifiable, allows ref struct
    {
        ArgumentNullException.ThrowIfNull(observer);
        target.ObserveSize(observer);
        return target;
    }

    // What each modifier's property is when unset, and how to put it back: one home per property, indexed by UiModifier.
    private static readonly UiModifierProperty[] Properties = MakeProperties();

    private static UiModifierProperty[] MakeProperties()
    {
        UiModifier[] all = Enum.GetValues<UiModifier>();
        UiModifierProperty[] properties = new UiModifierProperty[all.Length];
        foreach (UiModifier which in all)
        {
            properties[(int)which] = PropertyOf(which);
        }
        return properties;
    }

    private static UiModifierProperty PropertyOf(UiModifier which)
    {
        switch (which)
        {
            case UiModifier.Width:
                return new UiModifierProperty(static node => node.Width == SizeSpec.Fit, static target => target.Node.Width = SizeSpec.Fit);
            case UiModifier.Height:
                return new UiModifierProperty(static node => node.Height == SizeSpec.Fit, static target => target.Node.Height = SizeSpec.Fit);
            case UiModifier.MinWidth:
                return new UiModifierProperty(static node => node.MinWidth == 0, static target => target.Node.MinWidth = 0);
            case UiModifier.MaxWidth:
                return new UiModifierProperty(static node => node.MaxWidth == float.PositiveInfinity, static target => target.Node.MaxWidth = float.PositiveInfinity);
            case UiModifier.MinHeight:
                return new UiModifierProperty(static node => node.MinHeight == 0, static target => target.Node.MinHeight = 0);
            case UiModifier.MaxHeight:
                return new UiModifierProperty(static node => node.MaxHeight == float.PositiveInfinity, static target => target.Node.MaxHeight = float.PositiveInfinity);
            case UiModifier.AlignInline:
                return new UiModifierProperty(static node => node.AlignInline == Align.Start, static target => target.Node.AlignInline = Align.Start);
            case UiModifier.AlignBlock:
                return new UiModifierProperty(static node => node.AlignBlock == Align.Start, static target => target.Node.AlignBlock = Align.Start);
            case UiModifier.Padding:
                return new UiModifierProperty(static node => node.Padding == null, static target => target.Node.Padding = null);
            case UiModifier.Style:
                return new UiModifierProperty(static node => node.Style == null, static target => target.Node.Style = null);
            case UiModifier.TextStyle:
                return new UiModifierProperty(static node => node.TextStyle == null, static target => target.Node.TextStyle = null);
            case UiModifier.Tooltip:
                return new UiModifierProperty(static node => node.Tooltip == null, static target => target.Node.Tooltip = null);
            case UiModifier.Enabled:
                return new UiModifierProperty(static node => node.Enabled, static target => target.Node.Enabled = true);
            case UiModifier.ClipChildren:
                return new UiModifierProperty(static node => !node.ClipChildren, static target => target.Node.ClipChildren = false);
            case UiModifier.Zoom:
                return new UiModifierProperty(static node => node.Zoom == 1, static target => target.Node.Zoom = 1);
            case UiModifier.Direction:
                return new UiModifierProperty(static node => node.Direction == Ui.Direction.Inherit, static target => target.Node.Direction = Ui.Direction.Inherit);
            case UiModifier.LayoutParams:
                return new UiModifierProperty(static node => node.LayoutParams == null, static target => target.Node.LayoutParams = null);
            case UiModifier.SizeChanged:
                return new UiModifierProperty(static node => node.SizeChanged == null, static target =>
                {
                    target.Node.SizeChanged = null;
                    ((IUiCell?)target.SizeCell)?.Clear();
                });
            default:
                throw new InvalidOperationException($"UI reactive: no unset value for modifier {which}.");
        }
    }

    internal static bool IsUnset(UiNode node, UiModifier which)
    {
        return Properties[(int)which].IsUnset(node);
    }

    // Puts every property in `stale` back to unset.
    internal static void Reset(UiTarget target, ulong stale)
    {
        while (stale != 0)
        {
            int index = BitOperations.TrailingZeroCount(stale);
            stale &= stale - 1;
            Properties[index].Reset(target);
        }
    }

    // A size bound a modifier may write: one the setter refuses is left to refuse, before anything else changes.
    private static bool IsBound(float value)
    {
        return !float.IsNaN(value) && value >= 0;
    }
}

internal readonly record struct UiModifierProperty(Func<UiNode, bool> IsUnset, Action<UiTarget> Reset);

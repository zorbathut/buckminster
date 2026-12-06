using System;
using System.Collections.Generic;
using System.Numerics;

namespace Buckminster.Ui;

/// <summary>One of a <see cref="UiRoot"/>'s ordered layers (for example HUD, windows, modal, tooltip): a root node the size of the surface, plus popups. Later layers draw over earlier ones; the layers are the game's to choose.</summary>
public sealed class Layer
{
    private readonly UiRoot root;
    private readonly List<Popup> popups = new List<Popup>();

    internal Layer(UiRoot root, string name, int index)
    {
        this.root = root;
        Name = name;
        Index = index;
        Root = root.CreateNode();
        Root.RootInfo = new RootInfo(this, null);
    }

    /// <summary>The layer's name, for diagnostics.</summary>
    public string Name { get; }

    /// <summary>The layer's position among its root's layers, bottom first.</summary>
    public int Index { get; }

    /// <summary>The layer's root node, which always takes the whole surface whatever its own size rules say.</summary>
    public Node Root { get; }

    /// <summary>The open popups, in the order they opened.</summary>
    public IReadOnlyList<Popup> Popups
    {
        get
        {
            return popups;
        }
    }

    internal List<Popup> PopupList
    {
        get
        {
            return popups;
        }
    }

    /// <summary>Opens a popup showing <paramref name="content"/>, a detached node, in this layer, placed by <paramref name="placement"/>. <paramref name="owner"/> is the node it logically belongs to. The target must be in an earlier layer, or in this layer's root or an earlier popup, so it is laid out first.</summary>
    public Popup Open(Node content, Node owner, Placement placement)
    {
        root.CheckIdle(nameof(Open));
        if (content.Root != root || owner.Root != root || placement.Target.Root != root)
        {
            throw new InvalidOperationException("UI: a popup's content, owner and target must all belong to the layer's UiRoot.");
        }
        if (content.Parent != null || content.RootInfo != null)
        {
            throw new InvalidOperationException($"UI: popup content (node {content.Id}) must be detached.");
        }
        if (owner.Top() == content)
        {
            throw new InvalidOperationException($"UI: a popup's owner (node {owner.Id}) can't be inside its own content.");
        }
        Popup popup = new Popup(this, content, owner, placement);
        CheckTarget(placement, popup, popups.Count);
        content.RootInfo = new RootInfo(this, popup);
        popups.Add(popup);
        return popup;
    }

    // A popup's target must belong to this tree and lay out before the popup: in an earlier layer, or in this layer's root or an earlier popup. `order` is the popup's position among this layer's popups.
    internal void CheckTarget(Placement placement, Popup popup, int order)
    {
        Node target = placement.Target;
        if (target.Root != root)
        {
            throw new InvalidOperationException($"UI: popup target (node {target.Id}) belongs to another UiRoot.");
        }
        RootInfo? targetRoot = target.Top().RootInfo;
        if (targetRoot == null)
        {
            throw new InvalidOperationException($"UI: popup target (node {target.Id}) isn't in any layer.");
        }
        bool earlier = targetRoot.Layer.Index < Index || (targetRoot.Layer.Index == Index && (targetRoot.Popup == null || (targetRoot.Popup != popup && popups.IndexOf(targetRoot.Popup) < order)));
        if (!earlier)
        {
            throw new InvalidOperationException($"UI: popup target (node {target.Id}) lays out after the popup (it's in layer '{targetRoot.Layer.Name}'{(targetRoot.Popup == null ? "" : ", in a later popup")}); a popup's target must be in an earlier layer, or in its own layer's root or an earlier popup.");
        }
    }

    /// <summary>Closes <paramref name="popup"/>; its content becomes a detached node again.</summary>
    public void Close(Popup popup)
    {
        root.CheckIdle(nameof(Close));
        if (popup.Layer != this || !popups.Remove(popup))
        {
            throw new InvalidOperationException($"UI: that popup isn't open in layer '{Name}'.");
        }
        popup.Content.RootInfo = null;
        popup.Content.Unplace();
    }
}

/// <summary>An open popup: content mounted in a layer, placed against a target node laid out earlier, and logically owned by <see cref="Owner"/>.</summary>
public sealed class Popup
{
    private Placement placement;

    internal Popup(Layer layer, Node content, Node owner, Placement placement)
    {
        Layer = layer;
        Content = content;
        Owner = owner;
        this.placement = placement;
    }

    /// <summary>The layer it's open in.</summary>
    public Layer Layer { get; }

    /// <summary>The popup's content node, whose size is measured from its rules and capped by the safe area.</summary>
    public Node Content { get; }

    /// <summary>The node the popup logically belongs to.</summary>
    public Node Owner { get; }

    /// <summary>How the popup is placed; resolved again on every layout, so it follows its target.</summary>
    public Placement Placement
    {
        get
        {
            return placement;
        }
        set
        {
            Content.Root.CheckIdle(nameof(Placement));
            Layer.CheckTarget(value, this, Layer.PopupList.IndexOf(this));
            placement = value;
        }
    }
}

/// <summary>Which side of its target a popup goes on. Start and End are logical, following the target's direction.</summary>
public enum PlacementSide
{
    /// <summary>Above the target.</summary>
    Top,
    /// <summary>Below the target.</summary>
    Bottom,
    /// <summary>Before the target inline (left in left-to-right content).</summary>
    Start,
    /// <summary>After the target inline (right in left-to-right content).</summary>
    End,
}

/// <summary>Where a popup goes: on <see cref="Side"/> of <see cref="Target"/>, aligned along that side by <see cref="Align"/>. <see cref="Offset"/> is the gap from the target and a shift along it: for Top and Bottom, y is the gap and x shifts inline (toward the target's end); for Start and End, x is the gap and y shifts down. With <see cref="Flip"/>, it moves to the opposite side when that overflows the safe area less; with <see cref="Clamp"/>, it is then pushed inside the safe area.</summary>
public readonly record struct Placement(Node Target, PlacementSide Side, Align Align, Vector2 Offset, bool Flip, bool Clamp);

internal static class PlacementGeometry
{
    // Positions a popup of `size` against `anchor` (both in surface coordinates), returning its top-left corner.
    internal static Vector2 Place(Rect anchor, Vector2 size, Placement placement, bool rtl, Rect safe)
    {
        PlacementSide side = Physical(placement.Side, rtl);
        Vector2 at = At(anchor, size, side, placement.Align, rtl, placement.Offset);
        if (placement.Flip)
        {
            PlacementSide opposite = Opposite(side);
            Vector2 flipped = At(anchor, size, opposite, placement.Align, rtl, placement.Offset);
            if (Overflow(flipped, size, safe) < Overflow(at, size, safe))
            {
                at = flipped;
            }
        }
        if (placement.Clamp)
        {
            at = new Vector2(ClampInto(at.X, size.X, safe.Left, safe.Right), ClampInto(at.Y, size.Y, safe.Top, safe.Bottom));
        }
        return at;
    }

    // Top/Bottom stay; Start/End become physical left (Start) / right (End).
    private static PlacementSide Physical(PlacementSide side, bool rtl)
    {
        if (rtl && side == PlacementSide.Start)
        {
            return PlacementSide.End;
        }
        if (rtl && side == PlacementSide.End)
        {
            return PlacementSide.Start;
        }
        return side;
    }

    private static PlacementSide Opposite(PlacementSide side)
    {
        switch (side)
        {
            case PlacementSide.Top:
                return PlacementSide.Bottom;
            case PlacementSide.Bottom:
                return PlacementSide.Top;
            case PlacementSide.Start:
                return PlacementSide.End;
            case PlacementSide.End:
                return PlacementSide.Start;
            default:
                throw new ArgumentOutOfRangeException(nameof(side), side, "Unknown placement side.");
        }
    }

    // side is physical here; offset follows Placement's convention.
    private static Vector2 At(Rect anchor, Vector2 size, PlacementSide side, Align align, bool rtl, Vector2 offset)
    {
        float shiftX = rtl ? -offset.X : offset.X;
        switch (side)
        {
            case PlacementSide.Top:
                return new Vector2(AlongX(anchor, size.X, align, rtl) + shiftX, anchor.Top - size.Y - offset.Y);
            case PlacementSide.Bottom:
                return new Vector2(AlongX(anchor, size.X, align, rtl) + shiftX, anchor.Bottom + offset.Y);
            case PlacementSide.Start:
                return new Vector2(anchor.Left - size.X - offset.X, AlongY(anchor, size.Y, align) + offset.Y);
            case PlacementSide.End:
                return new Vector2(anchor.Right + offset.X, AlongY(anchor, size.Y, align) + offset.Y);
            default:
                throw new ArgumentOutOfRangeException(nameof(side), side, "Unknown placement side.");
        }
    }

    // Inline alignment along the anchor: Start lines up the starting edges, which is the right edge under RTL.
    private static float AlongX(Rect anchor, float width, Align align, bool rtl)
    {
        switch (align)
        {
            case Align.Start:
                return rtl ? anchor.Right - width : anchor.Left;
            case Align.Center:
                return anchor.Left + (anchor.Size.X - width) / 2;
            case Align.End:
                return rtl ? anchor.Left : anchor.Right - width;
            default:
                throw new ArgumentOutOfRangeException(nameof(align), align, "Unknown alignment.");
        }
    }

    private static float AlongY(Rect anchor, float height, Align align)
    {
        switch (align)
        {
            case Align.Start:
                return anchor.Top;
            case Align.Center:
                return anchor.Top + (anchor.Size.Y - height) / 2;
            case Align.End:
                return anchor.Bottom - height;
            default:
                throw new ArgumentOutOfRangeException(nameof(align), align, "Unknown alignment.");
        }
    }

    private static float Overflow(Vector2 at, Vector2 size, Rect safe)
    {
        return Math.Max(0, safe.Left - at.X) + Math.Max(0, at.X + size.X - safe.Right) + Math.Max(0, safe.Top - at.Y) + Math.Max(0, at.Y + size.Y - safe.Bottom);
    }

    private static float ClampInto(float start, float length, float low, float high)
    {
        return Math.Max(low, Math.Min(start, high - length));
    }
}

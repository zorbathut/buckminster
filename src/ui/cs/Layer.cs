using System;
using System.Collections.Generic;

namespace Buckminster.Ui;

/// <summary>One of a <see cref="UiRoot"/>'s ordered layers (for example HUD, windows, modal, tooltip): a root node the size of the surface, plus popups. Later layers draw over earlier ones; the layers are the game's to choose.</summary>
public sealed class Layer
{
    private readonly UiRoot root;
    private readonly List<Popup> popups = new List<Popup>();

    internal Layer(UiRoot root, string name, int index, UiNode node)
    {
        this.root = root;
        Name = name;
        Index = index;
        Root = node;
        Root.RootInfo = new RootInfo(this, null);
    }

    /// <summary>The layer's name, for diagnostics.</summary>
    public string Name { get; }

    /// <summary>The layer's position among its root's layers, bottom first.</summary>
    public int Index { get; }

    /// <summary>Whether navigation (keys, a gamepad) works in this layer: its focus scope then holds a user's focus whenever it has anything focusable. Off by default, so a HUD's buttons never take the arrows or Space from the game; a press can still focus a <see cref="Focusable.NavigationAndPress"/> node in it, which then takes keys.</summary>
    public bool Navigation
    {
        get
        {
            return navigation;
        }
        set
        {
            root.CheckIdle(nameof(Navigation));
            navigation = value;
        }
    }

    private bool navigation;

    /// <summary>The layer's root node, as it was given (<see cref="UiRoot.AddLayer"/>), which always takes the whole surface.</summary>
    public UiNode Root { get; }

    /// <summary>The open popups, in the order they opened; tooltips input shows are the framework's and left out.</summary>
    public IReadOnlyList<Popup> Popups
    {
        get
        {
            return popups.FindAll(popup => !popup.Transient);
        }
    }

    internal List<Popup> PopupList
    {
        get
        {
            return popups;
        }
    }

    /// <summary>Opens a popup showing <paramref name="content"/>, a detached node of this tree or of none yet, in this layer, placed by <paramref name="placement"/>. <paramref name="owner"/> is the node it logically belongs to. The target must be in an earlier layer, or in this layer's root or an earlier popup, so it is laid out first.</summary>
    public Popup Open(UiNode content, UiNode owner, Placement placement)
    {
        root.CheckIdle(nameof(Open));
        if ((content.Root != null && content.Root != root) || owner.Root != root || placement.Target.Root != root)
        {
            throw new InvalidOperationException("UI: a popup's content, owner and target must all belong to the layer's UiRoot.");
        }
        if (content.Parent != null || content.RootInfo != null)
        {
            throw new InvalidOperationException($"UI: popup content ({content}) must be detached.");
        }
        if (owner.Top() == content)
        {
            throw new InvalidOperationException($"UI: a popup's owner ({owner}) can't be inside its own content.");
        }
        return Mount(new Popup(this, content, owner, placement, transient: false));
    }

    // A tooltip input shows: laid out, painted and hit-tested like any popup, but out of the app's Popups, focus and keys (UiInput's tops).
    internal Popup OpenTransient(UiNode content, UiNode owner, Placement placement)
    {
        root.CheckIdle(nameof(Open));
        return Mount(new Popup(this, content, owner, placement, transient: true));
    }

    private Popup Mount(Popup popup)
    {
        CheckTarget(popup.Placement, popup, popups.Count);
        root.Join(popup.Content);
        popup.Content.RootInfo = new RootInfo(this, popup);
        // Laid out and painted while unmounted, perhaps under another theme or fonts.
        popup.Content.MarkSubtreeDirty();
        popups.Add(popup);
        root.TopsChanged();
        popup.IsOpen = true;
        return popup;
    }

    // A popup's target must belong to this tree and lay out before the popup: in an earlier layer, or in this layer's root or an earlier popup. `order` is the popup's position among this layer's popups.
    internal void CheckTarget(Placement placement, Popup popup, int order)
    {
        UiNode target = placement.Target;
        if (target.Root != root)
        {
            throw new InvalidOperationException($"UI: popup target ({target}) belongs to another UiRoot.");
        }
        RootInfo? targetRoot = target.Top().RootInfo;
        if (targetRoot == null)
        {
            throw new InvalidOperationException($"UI: popup target ({target}) isn't in any layer.");
        }
        bool earlier = targetRoot.Layer.Index < Index || (targetRoot.Layer.Index == Index && (targetRoot.Popup == null || (targetRoot.Popup != popup && popups.IndexOf(targetRoot.Popup) < order)));
        if (!earlier)
        {
            throw new InvalidOperationException($"UI: popup target ({target}) lays out after the popup (it's in layer '{targetRoot.Layer.Name}'{(targetRoot.Popup == null ? "" : ", in a later popup")}); a popup's target must be in an earlier layer, or in its own layer's root or an earlier popup.");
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
        root.TopsChanged();
        popup.IsOpen = false;
        popup.Content.RootInfo = null;
        popup.Content.Unplace();
    }
}

/// <summary>An open popup: content mounted in a layer, placed against a target node laid out earlier, and logically owned by <see cref="Owner"/>.</summary>
public sealed class Popup
{
    private Placement placement;

    internal Popup(Layer layer, UiNode content, UiNode owner, Placement placement, bool transient)
    {
        Transient = transient;
        Layer = layer;
        Content = content;
        Owner = owner;
        this.placement = placement;
    }

    /// <summary>The layer it's open in.</summary>
    public Layer Layer { get; }

    /// <summary>Whether it is open: true from <see cref="Layer.Open"/> until <see cref="Layer.Close"/>, after which this popup never opens again.</summary>
    public bool IsOpen { get; internal set; }

    // A tooltip input shows, which the app's Popups, focus and keys pass over.
    internal bool Transient { get; }

    // How many root units one of the target's own units was when the popup was last placed: the zoom the content starts from. Kept rather than read from the target live, since a target moved under the popup's own content would make that read go round forever; placement then hides the popup, and this keeps its last good value.
    internal float TargetUnit { get; set; } = 1;

    /// <summary>The popup's content node, whose size is measured from its rules and capped by the safe area.</summary>
    public UiNode Content { get; }

    /// <summary>The node the popup logically belongs to.</summary>
    public UiNode Owner { get; }

    /// <summary>How the popup is placed; resolved again on every layout, so it follows its target.</summary>
    public Placement Placement
    {
        get
        {
            return placement;
        }
        set
        {
            Content.Root!.CheckIdle(nameof(Placement));
            Layer.CheckTarget(value, this, Layer.PopupList.IndexOf(this));
            placement = value;
        }
    }

    /// <summary>Hears a press whose hit path doesn't pass through this popup's content (a click outside a menu), before the press goes anywhere, topmost popup first. Return true to let the press go on to what it hit, false to take it. Usually closes the popup. Null, the default, hears nothing.</summary>
    public Func<Pointer, bool>? OutsidePress { get; set; }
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
public readonly record struct Placement(UiNode Target, PlacementSide Side, Align Align, Vector2F Offset, bool Flip, bool Clamp);

internal static class PlacementGeometry
{
    // Positions a popup of `size` against `anchor` (both in surface coordinates), returning its top-left corner.
    internal static Vector2F Place(Rect2F anchor, Vector2F size, Placement placement, bool rtl, Rect2F safe)
    {
        PlacementSide side = Physical(placement.Side, rtl);
        Vector2F at = At(anchor, size, side, placement.Align, rtl, placement.Offset);
        if (placement.Flip)
        {
            PlacementSide opposite = Opposite(side);
            Vector2F flipped = At(anchor, size, opposite, placement.Align, rtl, placement.Offset);
            if (Overflow(flipped, size, safe) < Overflow(at, size, safe))
            {
                at = flipped;
            }
        }
        if (placement.Clamp)
        {
            at = new Vector2F(ClampInto(at.X, size.X, safe.Min.X, safe.Max.X), ClampInto(at.Y, size.Y, safe.Min.Y, safe.Max.Y));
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
    private static Vector2F At(Rect2F anchor, Vector2F size, PlacementSide side, Align align, bool rtl, Vector2F offset)
    {
        float shiftX = rtl ? -offset.X : offset.X;
        switch (side)
        {
            case PlacementSide.Top:
                return new Vector2F(AlongX(anchor, size.X, align, rtl) + shiftX, anchor.Min.Y - size.Y - offset.Y);
            case PlacementSide.Bottom:
                return new Vector2F(AlongX(anchor, size.X, align, rtl) + shiftX, anchor.Max.Y + offset.Y);
            case PlacementSide.Start:
                return new Vector2F(anchor.Min.X - size.X - offset.X, AlongY(anchor, size.Y, align) + offset.Y);
            case PlacementSide.End:
                return new Vector2F(anchor.Max.X + offset.X, AlongY(anchor, size.Y, align) + offset.Y);
            default:
                throw new ArgumentOutOfRangeException(nameof(side), side, "Unknown placement side.");
        }
    }

    // Inline alignment along the anchor: Start lines up the starting edges, which is the right edge under RTL.
    private static float AlongX(Rect2F anchor, float width, Align align, bool rtl)
    {
        switch (align)
        {
            case Align.Start:
                return rtl ? anchor.Max.X - width : anchor.Min.X;
            case Align.Center:
                return anchor.Min.X + (anchor.Size.X - width) / 2;
            case Align.End:
                return rtl ? anchor.Min.X : anchor.Max.X - width;
            default:
                throw new ArgumentOutOfRangeException(nameof(align), align, "Unknown alignment.");
        }
    }

    private static float AlongY(Rect2F anchor, float height, Align align)
    {
        switch (align)
        {
            case Align.Start:
                return anchor.Min.Y;
            case Align.Center:
                return anchor.Min.Y + (anchor.Size.Y - height) / 2;
            case Align.End:
                return anchor.Max.Y - height;
            default:
                throw new ArgumentOutOfRangeException(nameof(align), align, "Unknown alignment.");
        }
    }

    private static float Overflow(Vector2F at, Vector2F size, Rect2F safe)
    {
        return Math.Max(0, safe.Min.X - at.X) + Math.Max(0, at.X + size.X - safe.Max.X) + Math.Max(0, safe.Min.Y - at.Y) + Math.Max(0, at.Y + size.Y - safe.Max.Y);
    }

    private static float ClampInto(float start, float length, float low, float high)
    {
        return Math.Max(low, Math.Min(start, high - length));
    }
}

using System;
using System.Collections.Generic;
using Buckminster.Text;

namespace Buckminster.Ui;

/// <summary>One UI tree for one surface: its layers, its nodes, and the layout pass. Everything layout keeps lives here or on nodes, so independent roots never interfere.</summary>
/// <remarks>The caller drives layout with <see cref="UpdateLayout"/>, then paint with <see cref="Paint"/> (which <see cref="UiRenderer"/> also runs). Layers lay out in order, each layer's root first and then its popups in the order they opened, so a popup can be placed against anything laid out before it.</remarks>
public sealed class UiRoot
{
    private readonly List<Layer> layers = new List<Layer>();
    private readonly List<Frame> frames = new List<Frame>();
    private int nextNodeId = 1;
    private Vector2F surfaceSize;
    private float scale;
    private Thickness safeArea;
    private Theme theme;
    private FontLibrary? fonts;
    // Families by name from fonts; a cache whose key (with the library) fully determines its value, cleared when the library changes.
    private readonly Dictionary<string, FontFamily> families = new Dictionary<string, FontFamily>();

    // The last surface/target size mismatch UiRenderer warned about for this root (UiRenderer.Draw), or null while they match.
    internal (Vector2F Expected, Vector2F Target)? DrawSizeWarned { get; set; }

    // The input context this root is attached to, if any: its nodes' hover state is that context's alone.
    internal UiInput? Input { get; set; }

    // A measure frame has neither an arrange context nor Paint set.
    private readonly record struct Frame(Node Node, ArrangeContext? Arrange, bool Paint);

    /// <summary>Creates an empty tree for a surface of <paramref name="surfaceSize"/> logical units, at <paramref name="scale"/> physical pixels per logical unit, setting text in <paramref name="fonts"/> (null for a tree that shows no text) and showing <paramref name="theme"/>'s looks.</summary>
    public UiRoot(Vector2F surfaceSize, float scale, FontLibrary? fonts, Theme theme)
    {
        CheckSurface(surfaceSize);
        CheckScale(scale);
        this.surfaceSize = surfaceSize;
        this.scale = scale;
        this.fonts = CheckFonts(fonts);
        theme.Validate(this);
        this.theme = theme;
    }

    /// <summary>The fonts text is set in: text styles name families registered here. Null for a tree that shows no text (layout only): text under it fails to lay out, reported, and a style naming a family is refused. A change lays out and repaints the whole tree; styles already set that name a family the new library lacks fail their text's layout, reported.</summary>
    public FontLibrary? Fonts
    {
        get
        {
            return fonts;
        }
        set
        {
            if (ReferenceEquals(fonts, value))
            {
                return;
            }
            CheckIdle(nameof(Fonts));
            FontLibrary? old = fonts;
            fonts = CheckFonts(value);
            families.Clear();
            try
            {
                theme.Validate(this);
            }
            catch
            {
                fonts = old;
                families.Clear();
                throw;
            }
            foreach (Node top in TopsInOrder())
            {
                top.ThemeChanged();
            }
        }
    }

    private static FontLibrary? CheckFonts(FontLibrary? fonts)
    {
        if (fonts != null && fonts.IsDisposed)
        {
            throw new ArgumentException("UI: that font library was disposed.", nameof(fonts));
        }
        return fonts;
    }

    // The family a style names, from this root's fonts.
    internal FontFamily FamilyOf(string name, string where)
    {
        if (families.TryGetValue(name, out FontFamily family))
        {
            return family;
        }
        if (fonts == null)
        {
            throw new ArgumentException($"UI style: {where} names font family '{name}', but the root has no fonts.");
        }
        if (fonts.Find(name) is not FontFamily found)
        {
            throw new ArgumentException($"UI style: {where} names font family '{name}', which isn't registered in the root's font library.");
        }
        families[name] = found;
        return found;
    }

    internal FontFamily FamilyOf(StyleText style)
    {
        if (fonts == null)
        {
            throw new InvalidOperationException("UI text: the root has no fonts (UiRoot.Fonts), so it can't show text.");
        }
        return style.Family == null ? fonts.Default : FamilyOf(style.Family, "a text style");
    }

    /// <summary>The looks nodes take when they name none of their own (<see cref="Node.StyleSlot"/>), and the text style at the top of every chain. Assigning a theme checks every style it holds, refusing one that fails; a different theme lays out and repaints the whole tree.</summary>
    public Theme Theme
    {
        get
        {
            return theme;
        }
        set
        {
            if (ReferenceEquals(theme, value))
            {
                return;
            }
            CheckIdle(nameof(Theme));
            value.Validate(this);
            theme = value;
            foreach (Node top in TopsInOrder())
            {
                top.ThemeChanged();
            }
        }
    }

    /// <summary>The surface's size in logical units; every layer's root takes it.</summary>
    public Vector2F SurfaceSize
    {
        get
        {
            return surfaceSize;
        }
        set
        {
            if (surfaceSize == value)
            {
                return;
            }
            CheckIdle(nameof(SurfaceSize));
            CheckSurface(value);
            surfaceSize = value;
        }
    }

    /// <summary>Physical pixels per logical unit, used by <see cref="Node.SnappedRect"/> and when drawing. Layout itself doesn't depend on it; a change repaints every node at the next <see cref="Paint"/>.</summary>
    public float Scale
    {
        get
        {
            return scale;
        }
        set
        {
            if (scale == value)
            {
                return;
            }
            CheckIdle(nameof(Scale));
            CheckScale(value);
            scale = value;
        }
    }

    /// <summary>Insets from the surface's edges that popups are kept within when clamped (notches, TV overscan). Unlike layout thicknesses these are physical: Start is the left edge and End the right, whatever the content's direction. Each side must be finite and non-negative.</summary>
    public Thickness SafeArea
    {
        get
        {
            return safeArea;
        }
        set
        {
            if (safeArea == value)
            {
                return;
            }
            CheckIdle(nameof(SafeArea));
            Lengths.Check(value.Start, nameof(SafeArea));
            Lengths.Check(value.Top, nameof(SafeArea));
            Lengths.Check(value.End, nameof(SafeArea));
            Lengths.Check(value.Bottom, nameof(SafeArea));
            safeArea = value;
        }
    }

    /// <summary>The layers, bottom first.</summary>
    public IReadOnlyList<Layer> Layers
    {
        get
        {
            return layers;
        }
    }

    /// <summary>Creates a detached node of this tree.</summary>
    public Node CreateNode()
    {
        CheckNotMeasuring("CreateNode");
        Node node = new Node(this, new NodeId(nextNodeId));
        nextNodeId++;
        return node;
    }

    /// <summary>Adds a layer on top of the existing ones. Names are for diagnostics and must be unique.</summary>
    public Layer AddLayer(string name)
    {
        CheckIdle(nameof(AddLayer));
        foreach (Layer existing in layers)
        {
            if (existing.Name == name)
            {
                throw new ArgumentException($"UI: a layer named '{name}' already exists.", nameof(name));
            }
        }
        Layer layer = new Layer(this, name, layers.Count);
        layers.Add(layer);
        return layer;
    }

    /// <summary>Lays out everything that changed since the last call. Refused from inside a layout.</summary>
    public void UpdateLayout()
    {
        CheckIdle(nameof(UpdateLayout));
        foreach (Node top in TopsInOrder())
        {
            if (top.RootInfo!.Popup is Popup popup)
            {
                PlacePopup(popup);
            }
            else
            {
                top.SetPosition(Vector2F.Zero);
                top.ArrangeAt(surfaceSize);
            }
        }
    }

    /// <summary>Brings layout up to date (<see cref="UpdateLayout"/>), then repaints every node whose draw list is stale (see <see cref="Node.Painter"/> and <see cref="Layout.Paint"/>). Nodes the layout left unplaced aren't painted. Refused from inside a layout or a paint.</summary>
    public void Paint()
    {
        CheckIdle(nameof(Paint));
        UpdateLayout();
        foreach (Node top in TopsInOrder())
        {
            top.PaintSubtree();
        }
    }

    // Every top-level node in the order layout, paint and drawing visit them: layers bottom first, each layer's root and then its popups in the order they opened.
    internal IEnumerable<Node> TopsInOrder()
    {
        foreach (Layer layer in layers)
        {
            yield return layer.Root;
            foreach (Popup popup in layer.PopupList)
            {
                yield return popup.Content;
            }
        }
    }

    private void PlacePopup(Popup popup)
    {
        Node content = popup.Content;
        Placement placement = popup.Placement;
        Node target = placement.Target;
        RootInfo? targetRoot = target.Top().RootInfo;

        // A target that left the tree or went unplaced is an expected race (the app hasn't closed the popup yet): the popup stays hidden.
        if (targetRoot == null || !target.IsPlaced)
        {
            content.Unplace();
            return;
        }
        if (!IsEarlier(targetRoot, popup))
        {
            Log.ErrorOnce($"UI: popup {content.Id} in layer '{popup.Layer.Name}' targets node {target.Id}, which now lays out after it; a popup's target must be in an earlier layer, or earlier in the same layer. It stays hidden.", "ui", popup);
            content.Unplace();
            return;
        }

        Rect2F anchor = target.AbsoluteRect;
        Vector2F safeSize = new Vector2F(Math.Max(0, surfaceSize.X - safeArea.Inline), Math.Max(0, surfaceSize.Y - safeArea.Block));
        Rect2F safe = Rect2F.FromMinSize(new Vector2F(safeArea.Start, safeArea.Top), safeSize);
        float width = content.WidthIn(safeSize.X);
        float height = content.HeightIn(width, safeSize.Y);
        bool rtl = target.EffectiveDirection == Direction.Rtl;
        Vector2F at = PlacementGeometry.Place(anchor, new Vector2F(width, height), placement, rtl, safe);
        content.SetPosition(at);
        content.ArrangeAt(new Vector2F(width, height));
    }

    internal static bool IsEarlier(RootInfo info, Popup popup)
    {
        if (info.Layer.Index != popup.Layer.Index)
        {
            return info.Layer.Index < popup.Layer.Index;
        }
        if (info.Popup == null)
        {
            return true;
        }
        return popup.Layer.PopupList.IndexOf(info.Popup) < popup.Layer.PopupList.IndexOf(popup);
    }

    // ---------- Phase tracking

    internal void PushMeasure(Node node)
    {
        frames.Add(new Frame(node, null, false));
    }

    internal void PushArrange(ArrangeContext context)
    {
        frames.Add(new Frame(context.Node, context, false));
    }

    internal void PushPaint(Node node)
    {
        frames.Add(new Frame(node, null, true));
    }

    internal void PopFrame()
    {
        frames[^1].Arrange?.Close();
        frames.RemoveAt(frames.Count - 1);
    }

    // Measure is read-only. An arrange may change its own fresh (realized this arrange) subtrees freely, and its children's properties that don't change their measure; anything else would invalidate a result already handed upward.
    internal void CheckMutation(Node target, Invalidation invalidation, string what)
    {
        if (frames.Count == 0)
        {
            return;
        }
        // A node outside every layer affects no layout in progress.
        if (target.Top().RootInfo == null)
        {
            return;
        }
        Frame top = frames[^1];
        if (top.Paint)
        {
            throw new InvalidOperationException($"UI paint: {what} changed on node {target.Id} while node {top.Node.Id} was painting; paint must not change anything.");
        }
        if (top.Arrange == null)
        {
            throw new InvalidOperationException($"UI layout: {what} changed on node {target.Id} while node {top.Node.Id} ({top.Node.LayoutTypeName}) was measuring; measure must not change anything.");
        }
        if (top.Arrange.IsFresh(target))
        {
            return;
        }
        if (invalidation != Invalidation.Measure && target.Parent == top.Node)
        {
            return;
        }
        throw new InvalidOperationException($"UI layout: {what} changed on node {target.Id} while node {top.Node.Id} ({top.Node.LayoutTypeName}) was arranging; an arrange may only change its children's non-measure properties and realize or release children of its own.");
    }

    // The node a measure change on `target` must stop at: the arranging node, if target is inside a subtree it realized during this arrange.
    internal Node? FreshStop(Node target)
    {
        if (frames.Count > 0 && frames[^1].Arrange is ArrangeContext arrange && arrange.IsFresh(target))
        {
            return arrange.Node;
        }
        return null;
    }

    internal void CheckGeometryRead(Node node)
    {
        if (frames.Count > 0 && frames[^1].Arrange == null && !frames[^1].Paint)
        {
            throw new InvalidOperationException($"UI layout: node {node.Id}'s geometry was read while node {frames[^1].Node.Id} was measuring; measure may only use its children's measurements.");
        }
    }

    internal void CheckIdle(string what)
    {
        if (frames.Count > 0)
        {
            throw new InvalidOperationException($"UI: {what} called while node {frames[^1].Node.Id} was {(frames[^1].Paint ? "painting" : "laying out")}.");
        }
    }

    private void CheckNotMeasuring(string what)
    {
        if (frames.Count > 0 && frames[^1].Arrange == null)
        {
            throw new InvalidOperationException($"UI layout: {what} called while node {frames[^1].Node.Id} was {(frames[^1].Paint ? "painting" : "measuring")}.");
        }
    }

    private static void CheckSurface(Vector2F value)
    {
        if (!float.IsFinite(value.X) || !float.IsFinite(value.Y) || value.X < 0 || value.Y < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, "A surface size must be finite and non-negative.");
        }
    }

    private static void CheckScale(float value)
    {
        if (!float.IsFinite(value) || value <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, "A scale must be finite and positive.");
        }
    }
}

// What a top-level node is: a layer's root, or a popup's content.
internal sealed record RootInfo(Layer Layer, Popup? Popup);

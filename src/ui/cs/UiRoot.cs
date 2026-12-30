using System;
using System.Collections.Generic;
using Buckminster.Text;

namespace Buckminster.Ui;

/// <summary>One UI tree for one surface: its layers, its nodes, and the layout pass. Everything layout keeps lives here or on nodes, so independent roots never interfere.</summary>
/// <remarks>The caller drives each frame with <see cref="Update"/> (rebuilds, layout and size observers), then paint with <see cref="Paint"/> (which <see cref="UiRenderer"/> also runs); <see cref="UpdateLayout"/> alone lays out with no app code. Layers lay out in order, each layer's root first and then its popups in the order they opened, so a popup can be placed against anything laid out before it.</remarks>
public sealed class UiRoot
{
    private readonly List<Layer> layers = new List<Layer>();
    private List<UiNode>? tops;
    private readonly List<Frame> frames = new List<Frame>();
    private int nextNodeNumber = 1;
    private bool rebuildRequested;
    private bool updating;
    private bool rebuilding;
    private bool rebuildNextFrame;
    // Update's scratch, kept so a frame step allocates no list.
    private readonly List<UiNode> updateCalled = new List<UiNode>();
    private Vector2F surfaceSize;
    private float scale;
    private Vector2I origin;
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
    private readonly record struct Frame(UiNode Node, ArrangeContext? Arrange, bool Paint);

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
            foreach (UiNode top in TopsInOrder())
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

    /// <summary>The looks nodes take when they name none of their own (<see cref="UiNode.StyleSlot"/>), and the text style at the top of every chain. Assigning a theme checks every style it holds, refusing one that fails; a different theme lays out and repaints the whole tree.</summary>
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
            foreach (UiNode top in TopsInOrder())
            {
                top.ThemeChanged();
            }
        }
    }

    /// <summary>The root's size in logical units; every layer's root takes it. The root draws and is hit only inside it, at <see cref="Scale"/>, so content beyond it (an unclamped popup, overflow) is cut off.</summary>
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

    /// <summary>The surface pixel where the root's top-left lands, zero by default: a root can sit anywhere in its surface, such as letterboxed in a window. The root's own geometry (<see cref="UiNode.AbsoluteRect"/>, <see cref="SafeArea"/>) is measured from it; what crosses to the surface (drawing, hits, the text input's caret, assistive tech's bounds) lands past it.</summary>
    public Vector2I Origin
    {
        get
        {
            return origin;
        }
        set
        {
            if (origin == value)
            {
                return;
            }
            CheckIdle(nameof(Origin));
            origin = value;
        }
    }

    // The surface pixels the root covers, which it draws and is hit only inside: [Origin, Origin + SurfaceSize × Scale).
    internal Rect2F PixelRect
    {
        get
        {
            Vector2F min = new Vector2F(origin.X, origin.Y);
            return new Rect2F(min, min + surfaceSize * scale);
        }
    }

    /// <summary>Physical pixels per logical unit, used by <see cref="UiNode.SnappedRect"/> and when drawing. Layout itself doesn't depend on it; a change repaints every node at the next <see cref="Paint"/>.</summary>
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

    /// <summary>Insets from the root's edges that popups are kept within when clamped (notches, TV overscan). Nothing else is moved for it. A <c>UiWindowFit</c> writes it from the window's. Unlike layout thicknesses these are physical: Start is the left edge and End the right, whatever the content's direction. Each side must be finite and non-negative.</summary>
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

    /// <summary>Makes <paramref name="node"/> and its subtree this tree's, for life, without adding it anywhere: from then on it shows this root's theme, and a style naming a font family this root lacks is refused as it's set. Adding a node, opening it as a popup or giving it to a layer does this itself. A subtree holding a node of another root, or a style this root can't show, is refused, joining none of it. A node already this tree's stays as it is.</summary>
    public void Join(UiNode node)
    {
        CheckNotMeasuring("Join");
        node.CheckJoin(this);
        node.Join(this);
    }

    internal int NextNodeNumber()
    {
        return nextNodeNumber++;
    }

    /// <summary>Adds a layer on top of the existing ones, showing <paramref name="node"/>, a new node of the app's choosing, as its root (<see cref="Layer.Root"/>) for as long as the layer lasts. The root always takes the whole surface, so one that sizes, aligns or zooms itself, or carries layout parameters, is refused, as is one that has a parent or is already a layer's root or a popup's content. Names are for diagnostics and must be unique.</summary>
    public Layer AddLayer(string name, UiNode node)
    {
        CheckIdle(nameof(AddLayer));
        foreach (Layer existing in layers)
        {
            if (existing.Name == name)
            {
                throw new ArgumentException($"UI: a layer named '{name}' already exists.", nameof(name));
            }
        }
        node.CheckLayerRoot(name);
        Join(node);
        // It may have been laid out and painted before, under another theme or fonts.
        node.MarkSubtreeDirty();
        Layer layer = new Layer(this, name, layers.Count, node);
        layers.Add(layer);
        TopsChanged();
        return layer;
    }

    /// <summary>The most passes <see cref="Update"/> makes after its first, when rebuilds and size observers keep asking for more.</summary>
    public const int UpdateExtraPasses = 4;

    /// <summary>The reactive layer's rebuild, run by <see cref="Update"/> when one was requested (<see cref="RequestRebuild"/>): the one slot through which a layer that builds this tree from app state takes part in the frame. Null, the default, for a tree built by hand.</summary>
    public Action? Rebuild { get; set; }

    /// <summary>Asks the next <see cref="Update"/> (or, from a size observer, the current one's next pass) to run <see cref="Rebuild"/>. Asked during <see cref="Rebuild"/> itself, it is for the next frame's <see cref="Update"/>, so a rebuild that wants another can't spin.</summary>
    public void RequestRebuild()
    {
        if (rebuilding)
        {
            rebuildNextFrame = true;
            return;
        }
        rebuildRequested = true;
    }

    /// <summary>The frame step: runs a requested <see cref="Rebuild"/>, lays out (<see cref="UpdateLayout"/>), and calls the size observers whose size changed (<see cref="UiNode.SizeChanged"/>), repeating while either asks for more, up to <see cref="UpdateExtraPasses"/> passes after the first; past that, the error is reported and what is left waits for the next frame. Call it once a frame, after input and before <see cref="UiInput.Update"/> and drawing: it is where app code runs besides input, while layout, paint and drawing never run any. Refused from inside itself, a layout, a paint, or an input call.</summary>
    public void Update()
    {
        CheckIdle(nameof(Update));
        if (updating)
        {
            throw new InvalidOperationException("UI: Update called from inside Update (a rebuild or a size observer).");
        }
        if (Input != null && Input.IsDispatching)
        {
            throw new InvalidOperationException("UI: Update called from inside an input call; call it once a frame, after input.");
        }
        updating = true;
        if (rebuildNextFrame)
        {
            rebuildNextFrame = false;
            rebuildRequested = true;
        }
        try
        {
            List<UiNode> called = updateCalled;
            for (int pass = 0; ; pass++)
            {
                if (rebuildRequested)
                {
                    rebuildRequested = false;
                    rebuilding = true;
                    try
                    {
                        Rebuild?.Invoke();
                    }
                    finally
                    {
                        rebuilding = false;
                    }
                }
                UpdateLayout();
                called.Clear();
                bool delivered = false;
                // An observer may open or close popups, which leaves this walk's list as it is.
                foreach (UiNode top in TopsInOrder())
                {
                    delivered |= top.DeliverSizes(top.EffectiveScale, called);
                }
                if (!delivered && !rebuildRequested)
                {
                    return;
                }
                if (pass == UpdateExtraPasses)
                {
                    string observers = called.Count == 0 ? "none" : string.Join(", ", called.ConvertAll(node => node.ToString()));
                    Log.Error($"UI: Update still had work after {UpdateExtraPasses + 1} passes (size observers called in the last: {observers}; rebuild requested: {rebuildRequested}); the rest waits for the next frame. Observers and rebuilds that keep changing what the other reads never settle.", "ui");
                    return;
                }
            }
        }
        finally
        {
            updating = false;
        }
    }

    /// <summary>Lays out everything that changed since the last call. Refused from inside a layout.</summary>
    public void UpdateLayout()
    {
        CheckIdle(nameof(UpdateLayout));
        foreach (UiNode top in TopsInOrder())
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

    /// <summary>Brings layout up to date (<see cref="UpdateLayout"/>), then repaints every node whose draw list is stale (see <see cref="UiNode.Painter"/> and <see cref="UiNode.Paint"/>). Nodes the layout left unplaced aren't painted. Refused from inside a layout or a paint.</summary>
    public void Paint()
    {
        CheckIdle(nameof(Paint));
        UpdateLayout();
        foreach (UiNode top in TopsInOrder())
        {
            top.PaintSubtree(top.EffectiveScale);
        }
    }

    // Every top-level node in the order layout, paint and drawing visit them: layers bottom first, each layer's root and then its popups in the order they opened. Kept from one change to the next, since every frame walks it several times.
    internal List<UiNode> TopsInOrder()
    {
        if (tops == null)
        {
            tops = new List<UiNode>();
            foreach (Layer layer in layers)
            {
                tops.Add(layer.Root);
                foreach (Popup popup in layer.PopupList)
                {
                    tops.Add(popup.Content);
                }
            }
        }
        return tops;
    }

    // A layer or a popup came or went. The old list is left as it is, for a walk under way.
    internal void TopsChanged()
    {
        tops = null;
    }

    private void PlacePopup(Popup popup)
    {
        UiNode content = popup.Content;
        Placement placement = popup.Placement;
        UiNode target = placement.Target;
        RootInfo? targetRoot = target.Top().RootInfo;

        // A target that left the tree or went unplaced is an expected race (the app hasn't closed the popup yet): the popup stays hidden.
        if (targetRoot == null || !target.IsPlaced)
        {
            content.Unplace();
            return;
        }
        if (!IsEarlier(targetRoot, popup))
        {
            Log.ErrorOnce($"UI: popup content {content} in layer '{popup.Layer.Name}' targets {target}, which now lays out after it; a popup's target must be in an earlier layer, or earlier in the same layer. It stays hidden.", "ui", popup);
            content.Unplace();
            return;
        }

        Rect2F anchor = target.AbsoluteRect;
        Vector2F safeSize = new Vector2F(Math.Max(0, surfaceSize.X - safeArea.Inline), Math.Max(0, surfaceSize.Y - safeArea.Block));
        Rect2F safe = Rect2F.FromMinSize(new Vector2F(safeArea.Start, safeArea.Top), safeSize);
        // The content measures in its target's units (it takes the target's zoom), and is placed in the root's.
        float below = target.Frame().Unit;
        popup.TargetUnit = below;
        float width = content.WidthIn(safeSize.X / below);
        float height = content.HeightIn(width, safeSize.Y / below);
        bool rtl = target.EffectiveDirection == Direction.Rtl;
        Vector2F at = PlacementGeometry.Place(anchor, new Vector2F(width, height) * below, placement, rtl, safe);
        content.SetPosition(at);
        content.ArrangeAt(content.OwnSize(new Vector2F(width, height)));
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

    internal void PushMeasure(UiNode node)
    {
        frames.Add(new Frame(node, null, false));
    }

    internal void PushArrange(ArrangeContext context)
    {
        frames.Add(new Frame(context.Node, context, false));
    }

    internal void PushPaint(UiNode node)
    {
        frames.Add(new Frame(node, null, true));
    }

    internal void PopFrame()
    {
        frames[^1].Arrange?.Close();
        frames.RemoveAt(frames.Count - 1);
    }

    // Measure is read-only. An arrange may change its own fresh (realized this arrange) subtrees freely, and its children's properties that don't change their measure; anything else would invalidate a result already handed upward.
    internal void CheckMutation(UiNode target, Invalidation invalidation, string what)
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
            throw new InvalidOperationException($"UI paint: {what} changed on {target} while {top.Node} was painting; paint must not change anything.");
        }
        if (top.Arrange == null)
        {
            throw new InvalidOperationException($"UI layout: {what} changed on {target} while {top.Node} was measuring; measure must not change anything.");
        }
        if (top.Arrange.IsFresh(target))
        {
            return;
        }
        if (invalidation != Invalidation.Measure && target.Parent == top.Node)
        {
            return;
        }
        throw new InvalidOperationException($"UI layout: {what} changed on {target} while {top.Node} was arranging; an arrange may only change its children's non-measure properties and realize or release children of its own.");
    }

    // The node a measure change on `target` must stop at: the arranging node, if target is inside a subtree it realized during this arrange.
    internal UiNode? FreshStop(UiNode target)
    {
        if (frames.Count > 0 && frames[^1].Arrange is ArrangeContext arrange && arrange.IsFresh(target))
        {
            return arrange.Node;
        }
        return null;
    }

    internal void CheckGeometryRead(UiNode node)
    {
        if (frames.Count > 0 && frames[^1].Arrange == null && !frames[^1].Paint)
        {
            throw new InvalidOperationException($"UI layout: {node}'s geometry was read while {frames[^1].Node} was measuring; measure may only use its children's measurements.");
        }
    }

    internal void CheckIdle(string what)
    {
        if (frames.Count > 0)
        {
            throw new InvalidOperationException($"UI: {what} called while {frames[^1].Node} was {(frames[^1].Paint ? "painting" : "laying out")}.");
        }
    }

    private void CheckNotMeasuring(string what)
    {
        if (frames.Count > 0 && frames[^1].Arrange == null)
        {
            throw new InvalidOperationException($"UI layout: {what} called while {frames[^1].Node} was {(frames[^1].Paint ? "painting" : "measuring")}.");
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

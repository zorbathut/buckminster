using System;
using System.Collections.Generic;
using System.Text;

namespace Buckminster.Ui;

/// <summary>A node's id: allocated by its <see cref="UiRoot"/> and never reused within it.</summary>
public readonly record struct NodeId(int Value)
{
    /// <inheritdoc/>
    public override string ToString()
    {
        return "#" + Value;
    }
}

/// <summary>A node's size as last delivered to its observer (<see cref="UiNode.SizeChanged"/>), null on the first delivery, and its size now; both in the node's own logical units, before its <see cref="UiNode.Zoom"/>.</summary>
public readonly record struct SizeChange(Vector2F? Previous, Vector2F Current);

/// <summary>An element of the retained UI tree. A kind of node subclasses this: it declares the slots it holds children in (<see cref="DeclareSlots"/>), and measures, places and paints them and itself. A new node is in no tree: it joins a <see cref="UiRoot"/> (<see cref="Root"/>) as it first goes into one, and belongs to it for life.</summary>
/// <remarks>Sizes are in logical units: a node's own, which its <see cref="Zoom"/> and its ancestors' scale to the root's. A node's size on each axis follows its <see cref="Width"/>/<see cref="Height"/> rule, clamped by its min and max: an authored max beats a measured minimum, and a container never gives a child less than its minimum (content overflows instead). Setting a property to its current value does nothing.</remarks>
public class UiNode
{
    private const int HeightCacheSize = 4;

    internal static readonly InheritedProperty<Direction> DirectionProperty = new InheritedProperty<Direction>("Direction", Direction.Ltr, Invalidation.Arrange);

    private UiRoot? root;
    // Every slot's children, slot after slot: derived from slots on each change, and what the tree's walks read.
    private readonly List<UiNode> children = new List<UiNode>();
    private readonly System.Collections.ObjectModel.ReadOnlyCollection<UiNode> childrenView;
    // The node's slots in order: its kind's, worked out the first time they're needed, or its layout's, as read when that was set.
    private ChildSlot[]? slots;
    private IReadOnlyList<Slot>? slotList;
    private Slot? parentSlot;
    private UiNode? parent;
    private UiNode? realizedBy;
    private Layout? layout;
    private ILayoutParams? layoutParams;
    private SizeSpec width;
    private float zoom = 1;
    private SizeSpec height;
    private float minWidth;
    private float maxWidth = float.PositiveInfinity;
    private float minHeight;
    private float maxHeight = float.PositiveInfinity;
    private Align alignInline;
    private Align alignBlock;
    private Thickness? padding;
    private StyleBox? style;
    private StyleSlot styleSlot;
    private StyleText? textStyle;
    private Tooltip? tooltip;
    private Dictionary<object, object?>? inheritedLocal;
    private Action<SizeChange>? sizeChanged;
    private Vector2F? sizeDelivered;

    // Input: hit participation, the enabled switch and modality, and the attached behaviours.
    private static readonly EnabledMarker EnabledKey = new EnabledMarker();
    private HitMode hit;
    private bool enabled = true;
    private bool modal;
    private readonly BehaviorList behaviors = new BehaviorList();
    private Focusable focusable;
    private bool focusScope;
    private NavEdge navEdge;
    private UiNode? defaultFocus;
    private Dictionary<NavAction, NavNeighbor>? neighbors;

    // Measure caches, cleared by any measure-class change; results of a failing layout fall back to its last good content size.
    private bool widthValid;
    private Extent widthCache;
    private readonly (float Width, ExtentHeight Extent)[] heightCache = new (float, ExtentHeight)[HeightCacheSize];
    private int heightCount;
    private int heightNext;
    private Extent lastGoodWidth;
    private ExtentHeight lastGoodHeight;
    private bool failed;

    // Arrange state: arrangeDirty means this node's own arrange must run; spine means some descendant's must.
    private bool arrangeDirty = true;
    private bool spine;
    private Vector2F position;
    private Vector2F size;
    private bool hasSize;
    private bool placed;

    // Paint state: the retained draw list, and what it was painted at; a change to either, or paintDirty, repaints.
    private Painter? painter;
    private Semantics? semantics;
    private bool clipChildren;
    private readonly List<DrawCommand> drawList = new List<DrawCommand>();
    // Drawn after the children: the focus ring.
    private readonly List<DrawCommand> overlayList = new List<DrawCommand>();
    private bool paintDirty = true;
    private Vector2F paintedSize;
    private float paintedScale;
    // Whether the content was left out because the layout had failed; recovering (or failing) at the same size must repaint.
    private bool paintedFailed;

    /// <summary>A node in no tree yet, with every property at its default.</summary>
    public UiNode()
    {
        childrenView = children.AsReadOnly();
    }

    /// <summary>This node's id, unique within its root, which gives it out as the node joins.</summary>
    public NodeId Id { get; private set; }

    /// <summary>The tree this node belongs to, for life, or null until it joins one: as it is added, with its subtree, under a node of that tree, takes in a node of that tree itself, is opened there as a popup or given to a layer, or by <see cref="UiRoot.Join"/>. A subtree is always of one root, or none.</summary>
    public UiRoot? Root
    {
        get
        {
            return root;
        }
    }

    /// <summary>The parent, or null for a detached node, a layer root, or a popup's content.</summary>
    public UiNode? Parent
    {
        get
        {
            return parent;
        }
    }

    /// <summary>Every child, including any the layout realized: each of the layout's slots in its order (<see cref="Layout.Slots"/>), and each slot's children in theirs. Children paint in this order and are hit in reverse.</summary>
    public IReadOnlyList<UiNode> Children
    {
        get
        {
            return childrenView;
        }
    }

    /// <summary>The slots this node keeps its children in, as its kind declares them (<see cref="DeclareSlots"/>).</summary>
    public IReadOnlyList<Slot> Slots
    {
        get
        {
            return slotList ??= Array.AsReadOnly(Array.ConvertAll(ChildSlots(), slot => slot.Slot));
        }
    }

    /// <summary>The children in <paramref name="slot"/>, one of this node's layout's slots.</summary>
    public IReadOnlyList<UiNode> ChildrenIn(Slot slot)
    {
        return SlotFor(slot).View;
    }

    /// <summary>Which of its parent's slots this node sits in, or null while it has no parent.</summary>
    public Slot? ParentSlot
    {
        get
        {
            return parentSlot;
        }
    }

    internal List<UiNode> ChildList(Slot slot)
    {
        return SlotFor(slot).Nodes;
    }

    /// <summary>Whether this node was added by its parent's layout (<see cref="ArrangeContext.Realize"/>) rather than through the tree API.</summary>
    public bool IsRealized
    {
        get
        {
            return realizedBy != null;
        }
    }

    internal RootInfo? RootInfo { get; set; }

    internal string LayoutTypeName
    {
        get
        {
            return layout?.GetType().Name ?? (IsPlain ? "none" : GetType().Name);
        }
    }

    // The node's tree, for what means nothing without one.
    private UiRoot Joined()
    {
        return root ?? throw new InvalidOperationException("UI: this node is in no UiRoot yet, so it has no scale, theme or place on a surface; add it to one, or join it to one (UiRoot.Join), first.");
    }

    // Refuses, before anything changes, a subtree that can't join `joining`: one with a node of another tree, or a style that names what this tree doesn't have. Nodes already of this tree were checked when they joined.
    internal void CheckJoin(UiRoot joining)
    {
        if (root == null)
        {
            style?.Validate("a joining node's Style", joining);
            textStyle?.Validate("a joining node's TextStyle", joining);
            ValidateRoot(joining);
        }
        else if (root != joining)
        {
            throw new InvalidOperationException($"UI tree: node {Id} belongs to another UiRoot.");
        }
        foreach (UiNode child in children)
        {
            child.CheckJoin(joining);
        }
    }

    internal void Join(UiRoot joining)
    {
        if (root == null)
        {
            root = joining;
            Id = joining.NextNodeId();
        }
        foreach (UiNode child in children)
        {
            child.Join(joining);
        }
    }

    // Whether this is a bare node, which takes a layout object, rather than a kind that lays itself out.
    private bool IsPlain
    {
        get
        {
            return GetType() == typeof(UiNode);
        }
    }

    // ---------- What a kind overrides

    /// <summary>Declares the slots the kind keeps children in (<see cref="ChildrenIn"/>), in the order they paint and navigate; none, the default, for one that takes no children. An override calls the base first, then declares or narrows slots. It runs once per node, the first time its slots are needed, which for a kind adding children in its constructor is before a subclass's own constructor has run.</summary>
    protected virtual void DeclareSlots(SlotDeclarations<UiNode> slots)
    {
    }

    /// <summary>The type of per-child parameters the kind reads from its children (<see cref="LayoutParams"/>), or null, the default, if it reads none. A child carrying parameters of any other type is refused when they are set or it is added, so this must not change.</summary>
    protected virtual Type? ParamsType
    {
        get
        {
            return layout?.ParamsType;
        }
    }

    /// <summary>Whether the kind's measured size never depends on its children; false by default. If so, changes below the node stop there instead of remeasuring its ancestors.</summary>
    protected virtual bool MeasuresWithoutChildren
    {
        get
        {
            return layout != null && layout.MeasuresWithoutChildren;
        }
    }

    /// <summary>The content's minimum and natural width.</summary>
    protected virtual Extent MeasureWidth(MeasureContext context)
    {
        return layout == null ? default : layout.MeasureWidth(context);
    }

    /// <summary>The content's minimum and natural height at content width <paramref name="width"/>.</summary>
    protected virtual ExtentHeight MeasureHeight(MeasureContext context, float width)
    {
        return layout == null ? default : layout.MeasureHeight(context, width);
    }

    /// <summary>Places every child within a content box of <paramref name="size"/>, in logical coordinates (inline start, block start).</summary>
    protected virtual void Arrange(ArrangeContext context, Vector2F size)
    {
        layout?.Arrange(context, size);
    }

    /// <summary>Paints the node's content, such as an image or text, into <paramref name="context"/>, within a content box of <paramref name="size"/> whose top-left is (0, 0). Coordinates are physical (x rightward) whatever the content's direction. Runs after layout, only when the node needs repainting; like measure it must change nothing. The default paints nothing.</summary>
    protected virtual void Paint(PaintContext context, Vector2F size)
    {
        layout?.Paint(context, size);
    }

    /// <summary>Whether the node's children are clipped to its rectangle when drawn, whatever <see cref="ClipChildren"/> says; false by default. Scroll viewports clip.</summary>
    protected virtual bool ClipsChildren
    {
        get
        {
            return layout != null && layout.ClipsChildren;
        }
    }

    /// <summary>Whether what the kind paints itself (<see cref="Paint"/>) is clipped to the node's rectangle when drawn: a single-line text field scrolling its text. Default false. Children are clipped by <see cref="ClipsChildren"/> instead.</summary>
    protected internal virtual bool ClipsContent
    {
        get
        {
            return layout != null && layout.ClipsContent;
        }
    }

    /// <summary>The kind's own input behaviour (a scroll view's wheel and drag), which runs before the node's <see cref="Behaviors"/>; null, the default, for none. Input keeps track of it, so it must always be the same one.</summary>
    protected internal virtual InputBehavior? OwnBehavior
    {
        get
        {
            return layoutBehavior;
        }
    }

    /// <summary>Brings <paramref name="rect"/> (in this node's logical coordinates, from its top-left) into view, when focus moves to something inside it: a scroll view scrolls. Returns how far the content moved, so enclosing nodes reveal where it will be. The default does nothing.</summary>
    protected internal virtual Vector2F Reveal(Rect2F rect)
    {
        return layout == null ? Vector2F.Zero : layout.Reveal(rect);
    }

    /// <summary>What the node is to assistive tech, from what its kind knows (a text's text, a field's value and selection), read each time the semantics tree is built; the node's own <see cref="Semantics"/> overrides it field by field. Null, the default, for nothing. Like measure it must change nothing.</summary>
    protected internal virtual Semantics? Describe()
    {
        return layout?.Describe();
    }

    /// <summary>Whether a pointer at <paramref name="point"/> hits the node itself, in the coordinates <see cref="Paint"/> draws in (physical, from the content box's top-left), for a kind that passes hits through to its children (<see cref="HitMode.Children"/>) but paints something of its own that takes input: a scroll view's bar. Asked only where no child is hit. Like measure it must change nothing. The default hits nothing.</summary>
    protected virtual bool HitsContent(Vector2F point)
    {
        return layout != null && layout.HitsContent(point);
    }

    /// <summary>Checks <paramref name="child"/>'s parameters, of the type the kind reads (<see cref="ParamsType"/>), when they are set on a child and when a child carrying some is added; throw to refuse them. What it accepts must not change. The default accepts anything.</summary>
    protected virtual void ValidateChildParams(UiNode child, ILayoutParams parameters)
    {
        layout?.ValidateChildParams(child, parameters);
    }

    /// <summary>Checks, before anything changes, what the kind holds that only a root can check, such as a style naming a font family, as the node joins <paramref name="root"/> (<see cref="Root"/>); throw to refuse it. The default checks nothing.</summary>
    protected virtual void ValidateRoot(UiRoot root)
    {
    }

    /// <summary>Sets a property's backing field, for a kind's own properties: nothing happens if the value is equal; otherwise the change is checked, applied, and marks the node with <paramref name="invalidation"/>. <paramref name="property"/> names it in errors. Returns whether it changed, for a setter with more to do (a cache to drop).</summary>
    protected bool Set<T>(ref T field, T value, Invalidation invalidation, string property)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }
        LayoutPropertyChecking(property, invalidation);
        field = value;
        LayoutPropertyChanged(invalidation);
        return true;
    }

    /// <summary>For changes <see cref="Set{T}"/> can't express: checks the change, runs <paramref name="apply"/>, and marks the node with <paramref name="invalidation"/>. The caller skips equal values itself, outside any method building <paramref name="apply"/>'s closure, which C# allocates on entry to that method, equal value or not.</summary>
    protected void Change(string property, Invalidation invalidation, Action apply)
    {
        LayoutPropertyChecking(property, invalidation);
        apply();
        LayoutPropertyChanged(invalidation);
    }

    private ChildSlot[] ChildSlots()
    {
        if (slots == null)
        {
            SlotDeclarations<UiNode> declarations = new SlotDeclarations<UiNode>();
            DeclareSlots(declarations);
            ChildSlot[] declared = new ChildSlot[declarations.All.Count];
            for (int i = 0; i < declared.Length; i++)
            {
                declared[i] = new ChildSlot(declarations.All[i].Slot, declarations.All[i].Accepts);
            }
            slots = declared;
        }
        return slots;
    }

    // ---------- Layout properties

    /// <summary>How this node measures and places its children, and the slots it keeps them in (<see cref="Layout.Slots"/>); null for a leaf, which takes no children. A layout is refused while the node has children it has no slot for, or whose <see cref="LayoutParams"/> it doesn't read: children are never moved between slots. Children the old layout realized are released with it.</summary>
    public Layout? Layout
    {
        get
        {
            return layout;
        }
        set
        {
            if (ReferenceEquals(layout, value))
            {
                return;
            }
            if (!IsPlain)
            {
                throw new InvalidOperationException($"UI layout: node {Id} is a {GetType().Name}, which lays itself out, so it takes no layout.");
            }
            root?.CheckMutation(this, Invalidation.Measure, nameof(Layout));
            if (value != null && value.Owner != null)
            {
                throw new InvalidOperationException($"UI layout: a {value.GetType().Name} is already attached to node {value.Owner.Id}; a layout belongs to one node.");
            }
            ChildSlot[] next = SlotsFor(value);
            // Children the old layout realized are its own, so they go with it.
            foreach (UiNode child in children.ToArray())
            {
                if (child.realizedBy != null)
                {
                    DetachRealized(child);
                }
            }
            if (layout != null)
            {
                layout.Owner = null;
            }
            layout = value;
            slots = next;
            foreach (ChildSlot slot in next)
            {
                foreach (UiNode child in slot.Nodes)
                {
                    child.parentSlot = slot.Slot;
                }
            }
            slotList = null;
            RebuildChildren();
            // Read once: it is the participant input keeps track of, so it must not change under an interaction.
            layoutBehavior = value?.Behavior;
            if (value != null)
            {
                value.Owner = this;
            }
            paintDirty = true;
            SizingChanged();
        }
    }

    /// <summary>Parameters this node's parent's layout reads, such as a <see cref="ParamsPin"/>; null if the parent needs none. Parameters of a type the parent's layout doesn't read (<see cref="Layout.ParamsType"/>), or that it refuses, are refused when they are set on a child, when a child carrying them is added, and when the parent takes a layout that doesn't read them; a detached node takes any.</summary>
    public ILayoutParams? LayoutParams
    {
        get
        {
            return layoutParams;
        }
        set
        {
            if (Equals(layoutParams, value))
            {
                return;
            }
            root?.CheckMutation(this, Invalidation.Measure, nameof(LayoutParams));
            CheckNotLayerRoot(nameof(LayoutParams));
            if (value != null && parent != null)
            {
                parent.CheckParams(parent.ParamsType, parent.LayoutTypeName, this, value);
                parent.ValidateChildParams(this, value);
            }
            layoutParams = value;
            SizingChanged();
        }
    }

    /// <summary>The width rule. Default <see cref="SizeSpec.Fit"/>.</summary>
    public SizeSpec Width
    {
        get
        {
            return width;
        }
        set
        {
            if (width == value)
            {
                return;
            }
            root?.CheckMutation(this, Invalidation.Measure, nameof(Width));
            CheckNotLayerRoot(nameof(Width));
            width = value;
            SizingChanged();
        }
    }

    /// <summary>The height rule. Default <see cref="SizeSpec.Fit"/>.</summary>
    public SizeSpec Height
    {
        get
        {
            return height;
        }
        set
        {
            if (height == value)
            {
                return;
            }
            root?.CheckMutation(this, Invalidation.Measure, nameof(Height));
            CheckNotLayerRoot(nameof(Height));
            height = value;
            SizingChanged();
        }
    }

    /// <summary>How many of its parent's units one of this node's units is, 1 by default: CSS zoom. The node itself (its fixed sizes, min and max, padding, style box, painter and text) and its whole subtree lay out in units this many times the parent's, and are drawn, rasterized and hit at that scale, so text stays crisp at any zoom. Its <see cref="Bounds"/> are in the parent's units, its size observers hear its own; nested zooms multiply, and a popup takes its target's. Not for animation: each change lays out, and text is rasterized again at the new size. Refused on a layer's root. Finite and positive.</summary>
    public float Zoom
    {
        get
        {
            return zoom;
        }
        set
        {
            if (zoom == value)
            {
                return;
            }
            if (!float.IsFinite(value) || value <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "A zoom must be finite and positive.");
            }
            root?.CheckMutation(this, Invalidation.Measure, nameof(Zoom));
            CheckNotLayerRoot(nameof(Zoom));
            zoom = value;
            SizingChanged();
        }
    }

    /// <summary>The smallest width this node takes, padding included. Default 0.</summary>
    public float MinWidth
    {
        get
        {
            return minWidth;
        }
        set
        {
            SetMin(ref minWidth, value, maxWidth, nameof(MinWidth));
        }
    }

    /// <summary>The largest width this node takes, padding included; it beats a measured minimum, and the content clips. Default unbounded.</summary>
    public float MaxWidth
    {
        get
        {
            return maxWidth;
        }
        set
        {
            SetMax(ref maxWidth, value, minWidth, nameof(MaxWidth));
        }
    }

    /// <summary>The smallest height this node takes, padding included. Default 0.</summary>
    public float MinHeight
    {
        get
        {
            return minHeight;
        }
        set
        {
            SetMin(ref minHeight, value, maxHeight, nameof(MinHeight));
        }
    }

    /// <summary>The largest height this node takes, padding included; it beats a measured minimum, and the content clips. Default unbounded.</summary>
    public float MaxHeight
    {
        get
        {
            return maxHeight;
        }
        set
        {
            SetMax(ref maxHeight, value, minHeight, nameof(MaxHeight));
        }
    }

    /// <summary>Where this node sits within the space its parent gives it on the inline axis, when it doesn't fill it. Default <see cref="Align.Start"/>.</summary>
    public Align AlignInline
    {
        get
        {
            return alignInline;
        }
        set
        {
            if (alignInline == value)
            {
                return;
            }
            root?.CheckMutation(this, Invalidation.Arrange, nameof(AlignInline));
            CheckNotLayerRoot(nameof(AlignInline));
            alignInline = value;
            PlacementChanged();
        }
    }

    /// <summary>Where this node sits within the space its parent gives it on the block axis, when it doesn't fill it. Default <see cref="Align.Start"/>.</summary>
    public Align AlignBlock
    {
        get
        {
            return alignBlock;
        }
        set
        {
            if (alignBlock == value)
            {
                return;
            }
            root?.CheckMutation(this, Invalidation.Arrange, nameof(AlignBlock));
            CheckNotLayerRoot(nameof(AlignBlock));
            alignBlock = value;
            PlacementChanged();
        }
    }

    /// <summary>Space between this node's edges and its content, or null (the default) for its look's (<see cref="StyleBox.Padding"/>), or none. Each side must be finite and non-negative.</summary>
    public Thickness? Padding
    {
        get
        {
            return padding;
        }
        set
        {
            if (padding == value)
            {
                return;
            }
            if (value is Thickness given && !Lengths.IsThickness(given))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "Padding must be finite and non-negative on every side.");
            }
            root?.CheckMutation(this, Invalidation.Measure, nameof(Padding));
            padding = value;
            // The content paints inside the padding.
            paintDirty = true;
            SizingChanged();
        }
    }

    /// <summary>The padding this node lays out with: its own <see cref="Padding"/>, else its look's, else none.</summary>
    public Thickness EffectivePadding
    {
        get
        {
            return padding ?? EffectiveStyle?.Padding ?? default;
        }
    }

    // ---------- Style

    /// <summary>This node's look, or null (the default) for the theme's look its <see cref="StyleSlot"/> names. A look is never inherited: each node shows its own. It paints beneath <see cref="Painter"/>, and gives the node's padding unless <see cref="Padding"/> is set.</summary>
    public StyleBox? Style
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
            value?.Validate($"node {Id}'s Style", root);
            root?.CheckMutation(this, Invalidation.Measure, nameof(Style));
            StyleBox? before = EffectiveStyle;
            style = value;
            StyleChanged(before);
        }
    }

    /// <summary>Which of the theme's looks this node shows while <see cref="Style"/> is null. Default <see cref="Ui.StyleSlot.None"/>.</summary>
    public StyleSlot StyleSlot
    {
        get
        {
            return styleSlot;
        }
        set
        {
            if (!Enum.IsDefined(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "Not a StyleSlot.");
            }
            if (styleSlot == value)
            {
                return;
            }
            root?.CheckMutation(this, Invalidation.Measure, nameof(StyleSlot));
            StyleBox? before = EffectiveStyle;
            styleSlot = value;
            StyleChanged(before);
        }
    }

    /// <summary>The look this node shows: its own <see cref="Style"/>, else the theme's for its <see cref="StyleSlot"/>, else none. In no tree yet (<see cref="Root"/>) it has no theme, so only its own.</summary>
    public StyleBox? EffectiveStyle
    {
        get
        {
            return style ?? root?.Theme.Slot(styleSlot);
        }
    }

    /// <summary>The text style this node's subtree takes (text that sets none of its own), over its look's <see cref="StyleBox.Text"/>; null (the default) to take that, or its ancestors'.</summary>
    public StyleText? TextStyle
    {
        get
        {
            return textStyle;
        }
        set
        {
            if (Equals(textStyle, value))
            {
                return;
            }
            value?.Validate($"node {Id}'s TextStyle", root);
            root?.CheckMutation(this, Invalidation.Measure, nameof(TextStyle));
            textStyle = value;
            TextChanged(this);
        }
    }

    // The text style this node sets for its subtree, if any.
    private StyleText? LocalText
    {
        get
        {
            return textStyle ?? EffectiveStyle?.Text;
        }
    }

    /// <summary>The text style text in this node takes when it sets none of its own: the nearest up the parent chain, this node included (<see cref="TextStyle"/>, or a look's <see cref="StyleBox.Text"/>), else the theme's. Popup content doesn't take its owner's. Refused in no tree yet, which has no theme.</summary>
    public StyleText InheritedTextStyle
    {
        get
        {
            for (UiNode? walk = this; walk != null; walk = walk.parent)
            {
                if (walk.LocalText is StyleText text)
                {
                    return text;
                }
            }
            return Joined().Theme.Text;
        }
    }

    /// <summary>The ink text in this node takes when it sets no colour of its own: from the nearest node up the parent chain, this node included, whose look gives ink (<see cref="StyleLook.Ink"/>), in that node's current state; null if none does, so the text's style colour applies. Popup content doesn't take its owner's.</summary>
    public Color? InheritedInk
    {
        get
        {
            for (UiNode? walk = this; walk != null; walk = walk.parent)
            {
                if (walk.EffectiveStyle is StyleBox look && look.HasInk)
                {
                    return look.InkFor(walk.State);
                }
            }
            return null;
        }
    }

    // The interaction state a look shows: the first that applies, in priority order.
    internal BoxState State
    {
        get
        {
            if (!IsEnabled)
            {
                return BoxState.Disabled;
            }
            if (IsPressed)
            {
                return BoxState.Pressed;
            }
            return IsHovered ? BoxState.Hovered : BoxState.Normal;
        }
    }

    // The node shows another look: it repaints, lays out again if its padding changed, and its subtree's text follows if the look's text or ink changed.
    private void StyleChanged(StyleBox? before)
    {
        StyleBox? after = EffectiveStyle;
        paintDirty = true;
        if (padding == null && before?.Padding != after?.Padding)
        {
            SizingChanged();
        }
        if (!Equals(before?.Text, after?.Text))
        {
            TextChanged(this);
        }
        else if ((before?.HasInk ?? false) || (after?.HasInk ?? false))
        {
            InkChanged(this);
        }
    }

    // Text and ink below `node` may have changed: every descendant (popups aside, which don't inherit them) that doesn't set its own remeasures and repaints.
    private static void TextChanged(UiNode node)
    {
        node.paintDirty = true;
        node.SizingChanged();
        foreach (UiNode child in node.children)
        {
            if (child.LocalText == null || !(child.EffectiveStyle?.HasInk ?? false))
            {
                TextChanged(child);
            }
        }
    }

    // `node`'s state changed, and its look gives ink: the descendants that take it repaint.
    private static void InkChanged(UiNode node)
    {
        foreach (UiNode child in node.children)
        {
            if (child.EffectiveStyle?.HasInk ?? false)
            {
                continue;
            }
            child.paintDirty = true;
            InkChanged(child);
        }
    }

    // The theme changed: every look a slot names may have, so the whole tree remeasures and repaints.
    internal void ThemeChanged()
    {
        ClearMeasure();
        paintDirty = true;
        foreach (UiNode child in children)
        {
            child.ThemeChanged();
        }
    }

    // ---------- Semantics

    /// <summary>What this node is to assistive tech and to tests that find nodes by role and name, over what its layout says (<see cref="Layout.Describe"/>); null for nothing of its own. A node with semantics, from either, or a focusable one, is in the surface's semantics tree (<see cref="UiInput.SemanticsOf"/>). Changing it lays nothing out or paints nothing.</summary>
    public Semantics? Semantics
    {
        get
        {
            return semantics;
        }
        set
        {
            if (Equals(semantics, value))
            {
                return;
            }
            value?.Validate();
            root?.CheckMutation(this, Invalidation.None, nameof(Semantics));
            semantics = value;
        }
    }

    /// <summary>What this node shows when a pointer rests on it, or null for nothing. A text tooltip is also its description to assistive tech, unless <see cref="Semantics"/> gives one. A tooltip shown when it changes goes, and the new one waits out the delay again. Touch shows no tooltips.</summary>
    public Tooltip? Tooltip
    {
        get
        {
            return tooltip;
        }
        set
        {
            if (Equals(tooltip, value))
            {
                return;
            }
            root?.CheckMutation(this, Invalidation.None, nameof(Tooltip));
            tooltip = value;
        }
    }

    /// <summary>Called by <see cref="UiRoot.Update"/> after layout, in tree order: on this node's first layout once set, and whenever its size, rounded to physical pixels, differs from the size last delivered. Writes made here (to nodes, or state a reactive layer rebuilds from) are laid out within the same <see cref="UiRoot.Update"/>. Reassigning it keeps what was last delivered, so a reactive layer setting a fresh delegate every run doesn't call it again; setting it from null starts over. An exception it throws is reported, and the rest are still called.</summary>
    public Action<SizeChange>? SizeChanged
    {
        get
        {
            return sizeChanged;
        }
        set
        {
            if (sizeChanged == null)
            {
                sizeDelivered = null;
            }
            sizeChanged = value;
        }
    }

    // Calls this subtree's size observers whose size changed since they last heard, in tree order; returns whether any was called. Unplaced nodes are skipped with their subtrees: they have no current size. `scale` is this node's effective scale.
    internal bool DeliverSizes(float scale, List<UiNode> called)
    {
        if (!placed)
        {
            return false;
        }
        bool any = false;
        if (sizeChanged != null && (sizeDelivered is not Vector2F last || PixelSize(last, scale) != PixelSize(size, scale)))
        {
            Vector2F? previous = sizeDelivered;
            sizeDelivered = size;
            any = true;
            called.Add(this);
            try
            {
                sizeChanged(new SizeChange(previous, size));
            }
            catch (Exception exception)
            {
                Log.Error($"UI: node {Id}'s size observer threw: {exception}", "ui");
            }
        }
        // By index: an observer may change the children, and the ones it adds are laid out next pass.
        for (int i = 0; i < children.Count; i++)
        {
            any |= children[i].DeliverSizes(scale * children[i].zoom, called);
        }
        return any;
    }

    private static (float, float) PixelSize(Vector2F value, float scale)
    {
        return (MathF.Round(value.X * scale), MathF.Round(value.Y * scale));
    }

    // ---------- Paint properties

    /// <summary>The decoration painted behind this node's content and children, or null for none.</summary>
    public Painter? Painter
    {
        get
        {
            return painter;
        }
        set
        {
            if (Equals(painter, value))
            {
                return;
            }
            root?.CheckMutation(this, Invalidation.Paint, nameof(Painter));
            painter = value;
            paintDirty = true;
        }
    }

    /// <summary>Whether this node's descendants are clipped to its rectangle when drawn. Scroll viewports clip whatever this says (<see cref="Layout.ClipsChildren"/>). Popups, which draw in their own layer, are never clipped by their owner.</summary>
    public bool ClipChildren
    {
        get
        {
            return clipChildren;
        }
        set
        {
            if (clipChildren == value)
            {
                return;
            }
            // Clips are applied when draws are gathered, every frame, so nothing needs repainting.
            root?.CheckMutation(this, Invalidation.Paint, nameof(ClipChildren));
            clipChildren = value;
        }
    }

    internal bool ClipsDescendants
    {
        get
        {
            return clipChildren || ClipsChildren;
        }
    }

    /// <summary>This node's own inline direction, or <see cref="Direction.Inherit"/> (the default) to take its parent's.</summary>
    public Direction Direction
    {
        get
        {
            if (inheritedLocal != null && inheritedLocal.TryGetValue(DirectionProperty, out object? value))
            {
                return (Direction)value!;
            }
            return Direction.Inherit;
        }
        set
        {
            if (value == Direction.Inherit)
            {
                ClearInherited(DirectionProperty);
            }
            else
            {
                SetInherited(DirectionProperty, value);
            }
        }
    }

    /// <summary>The inline direction this node lays out in: its own, or the nearest ancestor's, or left to right.</summary>
    public Direction EffectiveDirection
    {
        get
        {
            return GetInherited(DirectionProperty);
        }
    }

    // ---------- Inherited values

    /// <summary>Sets <paramref name="property"/> on this node, for it and every descendant that doesn't set its own.</summary>
    public void SetInherited<T>(InheritedProperty<T> property, T value)
    {
        // Compared as T, so an equal write of a value type doesn't box.
        if (inheritedLocal != null && inheritedLocal.TryGetValue(property, out object? current) && (current is T same ? EqualityComparer<T>.Default.Equals(same, value) : current == null && value == null))
        {
            return;
        }
        root?.CheckMutation(this, property.Invalidation, property.Name);
        inheritedLocal ??= new Dictionary<object, object?>();
        inheritedLocal[property] = value;
        InheritedChangedWithPopups(property.Invalidation, property);
    }

    /// <summary>Removes this node's own value of <paramref name="property"/>, so it inherits again.</summary>
    public void ClearInherited<T>(InheritedProperty<T> property)
    {
        if (inheritedLocal == null || !inheritedLocal.ContainsKey(property))
        {
            return;
        }
        root?.CheckMutation(this, property.Invalidation, property.Name);
        inheritedLocal.Remove(property);
        InheritedChangedWithPopups(property.Invalidation, property);
    }

    /// <summary>This node's value of <paramref name="property"/>: its own, the nearest ancestor's, or the default.</summary>
    public T GetInherited<T>(InheritedProperty<T> property)
    {
        for (UiNode? walk = this; walk != null; walk = walk.InheritsFrom)
        {
            if (walk.inheritedLocal != null && walk.inheritedLocal.TryGetValue(property, out object? value))
            {
                return (T)value!;
            }
        }
        return property.DefaultValue;
    }

    // The node this one inherits from: its parent, or for popup content, the popup's owner.
    private UiNode? InheritsFrom
    {
        get
        {
            return parent ?? RootInfo?.Popup?.Owner;
        }
    }

    // Popup content inherits through its owner, outside the parent chain, so it is reached separately.
    private void InheritedChangedWithPopups(Invalidation invalidation, object property)
    {
        InheritedChanged(this, invalidation, property);
        if (root == null)
        {
            return;
        }
        foreach (Layer layer in root.Layers)
        {
            foreach (Popup popup in layer.PopupList)
            {
                if (!SetsLocally(popup.Content, property) && InheritsThrough(popup.Owner, property))
                {
                    InheritedChanged(popup.Content, invalidation, property);
                }
            }
        }
    }

    // Whether `from` takes `property` from this node: this node is on its inheritance path, with no node in between setting its own value.
    private bool InheritsThrough(UiNode from, object property)
    {
        for (UiNode? walk = from; walk != null; walk = walk.InheritsFrom)
        {
            if (walk == this)
            {
                return true;
            }
            if (SetsLocally(walk, property))
            {
                return false;
            }
        }
        return false;
    }

    private static bool SetsLocally(UiNode node, object property)
    {
        return node.inheritedLocal != null && node.inheritedLocal.ContainsKey(property);
    }

    private static void InheritedChanged(UiNode node, Invalidation invalidation, object property)
    {
        // An inherited value may be read by the node's own paint, whatever its class.
        if (invalidation != Invalidation.None)
        {
            node.paintDirty = true;
        }
        if (invalidation == Invalidation.Measure)
        {
            node.SizingChanged();
        }
        else if (invalidation == Invalidation.Arrange)
        {
            node.MarkArrangeDirty();
        }
        foreach (UiNode child in node.children)
        {
            if (child.inheritedLocal == null || !child.inheritedLocal.ContainsKey(property))
            {
                InheritedChanged(child, invalidation, property);
            }
        }
    }

    // ---------- Tree

    /// <summary>Appends <paramref name="child"/>, a detached node of the same tree or of none yet, to the one slot this node's layout has. Refused if it has none or several: name the slot with <see cref="Add(Slot, UiNode)"/> then.</summary>
    public void Add(UiNode child)
    {
        ChildSlot[] slots = ChildSlots();
        if (slots.Length != 1)
        {
            throw new InvalidOperationException(slots.Length == 0 ? $"UI tree: node {Id} {NoSlots()}." : $"UI tree: node {Id}'s layout ({LayoutTypeName}) has the slots {SlotNames()}; name the one to add node {child.Id} to.");
        }
        Insert(slots[0].Slot, slots[0].Nodes.Count, child);
    }

    /// <summary>Appends <paramref name="child"/>, a detached node of the same tree or of none yet, to <paramref name="slot"/>, one of this node's layout's slots.</summary>
    public void Add(Slot slot, UiNode child)
    {
        ArgumentNullException.ThrowIfNull(slot);
        Insert(slot, SlotFor(slot).Nodes.Count, child);
    }

    /// <summary>Inserts <paramref name="child"/>, a detached node of the same tree or of none yet, at <paramref name="index"/> among the children in <paramref name="slot"/>, one of this node's layout's slots. A slot that holds one child refuses a second.</summary>
    public void Insert(Slot slot, int index, UiNode child)
    {
        ArgumentNullException.ThrowIfNull(slot);
        root?.CheckMutation(this, Invalidation.Measure, "Add");
        CheckAttachable(child);
        ChildSlot target = SlotFor(slot);
        CheckRoom(target, child);
        if (index < 0 || index > target.Nodes.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, $"Node {Id}'s {slot.Name} slot has {target.Nodes.Count} children.");
        }
        CheckAttachedParams(child);
        JoinWith(child);
        target.Nodes.Insert(index, child);
        children.Insert(Offset(target) + index, child);
        child.parent = this;
        child.parentSlot = target.Slot;
        child.MarkSubtreeDirty();
        MeasureChanged(this, root?.FreshStop(this));
    }

    /// <summary>Removes <paramref name="child"/>, which becomes detached and is out of layout at once. A child the layout realized can only be released by it.</summary>
    public void Remove(UiNode child)
    {
        root?.CheckMutation(this, Invalidation.Measure, "Remove");
        if (child.parent != this)
        {
            throw new InvalidOperationException($"UI tree: node {child.Id} isn't a child of node {Id}.");
        }
        if (child.realizedBy != null)
        {
            throw new InvalidOperationException($"UI tree: node {child.Id} was realized by node {Id}'s layout; only that layout can release it.");
        }
        Detach(child);
        MeasureChanged(this, root?.FreshStop(this));
    }

    /// <summary>Moves <paramref name="child"/> to <paramref name="index"/> among the children in its slot.</summary>
    public void Move(UiNode child, int index)
    {
        root?.CheckMutation(this, Invalidation.Measure, "Move");
        if (child.parent != this)
        {
            throw new InvalidOperationException($"UI tree: node {child.Id} isn't a child of node {Id}.");
        }
        ChildSlot slot = SlotFor(child.parentSlot!);
        List<UiNode> siblings = slot.Nodes;
        if (index < 0 || index >= siblings.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, $"Node {Id}'s {child.parentSlot!.Name} slot has {siblings.Count} children.");
        }
        int from = siblings.IndexOf(child);
        if (from == index)
        {
            return;
        }
        siblings.RemoveAt(from);
        siblings.Insert(index, child);
        int offset = Offset(slot);
        children.RemoveAt(offset + from);
        children.Insert(offset + index, child);
        MeasureChanged(this, root?.FreshStop(this));
    }

    // The arranging layout's own paint follows from what it just decided (ArrangeContext.Repaint).
    internal void ArrangeRepaints()
    {
        paintDirty = true;
    }

    internal void AttachRealized(Slot slot, UiNode child)
    {
        CheckAttachable(child);
        ChildSlot target = SlotFor(slot);
        if (!target.Slot.IsMany)
        {
            throw new InvalidOperationException($"UI layout: node {Id}'s layout can only realize children into a slot that holds a list, and {slot.Name} holds one child.");
        }
        CheckRoom(target, child);
        CheckAttachedParams(child);
        JoinWith(child);
        children.Insert(Offset(target) + target.Nodes.Count, child);
        target.Nodes.Add(child);
        child.parent = this;
        child.parentSlot = target.Slot;
        child.realizedBy = this;
        child.MarkSubtreeDirty();
    }

    internal void DetachRealized(UiNode child)
    {
        if (child.parent != this || child.realizedBy != this)
        {
            throw new InvalidOperationException($"UI layout: node {Id}'s layout can only release children it realized, and node {child.Id} isn't one.");
        }
        Detach(child);
        child.realizedBy = null;
    }

    private void Detach(UiNode child)
    {
        ChildSlot slot = SlotFor(child.parentSlot!);
        int index = slot.Nodes.IndexOf(child);
        slot.Nodes.RemoveAt(index);
        children.RemoveAt(Offset(slot) + index);
        child.parent = null;
        child.parentSlot = null;
        child.placed = false;
    }

    private void CheckRoom(ChildSlot target, UiNode child)
    {
        if (!target.Accepts.IsInstanceOfType(child))
        {
            throw new InvalidOperationException($"UI tree: node {Id}'s {target.Slot.Name} slot accepts {target.Accepts.Name}, and node {child.Id} is a {child.GetType().Name}.");
        }
        if (!target.Slot.IsMany && target.Nodes.Count > 0)
        {
            throw new InvalidOperationException($"UI tree: node {Id}'s {target.Slot.Name} slot holds one child, node {target.Nodes[0].Id}, so it can't take node {child.Id} as well.");
        }
    }

    // Refuses a child about to be attached whose parameters this node's layout doesn't read or refuses; its parent is set while the layout looks, as it will be.
    private void CheckAttachedParams(UiNode child)
    {
        if (child.layoutParams == null)
        {
            return;
        }
        child.parent = this;
        try
        {
            CheckParams(ParamsType, LayoutTypeName, child, child.layoutParams);
            ValidateChildParams(child, child.layoutParams);
        }
        finally
        {
            child.parent = null;
        }
    }

    // Refuses parameters of a type this node (or `kind`, a layout it's about to take) doesn't read.
    private void CheckParams(Type? expected, string kind, UiNode child, ILayoutParams parameters)
    {
        if (expected == null || !expected.IsInstanceOfType(parameters))
        {
            throw new InvalidOperationException($"UI tree: node {child.Id} carries a {parameters.GetType().Name}, which a {kind} (on node {Id}) doesn't read{(expected == null ? "" : $" (it reads {expected.Name})")}.");
        }
    }

    private ChildSlot SlotFor(Slot slot)
    {
        ChildSlot[] slots = ChildSlots();
        foreach (ChildSlot candidate in slots)
        {
            if (candidate.Slot == slot)
            {
                return candidate;
            }
        }
        throw new InvalidOperationException(slots.Length == 0 ? $"UI tree: node {Id} {NoSlots()}." : $"UI tree: node {Id}'s layout ({LayoutTypeName}) has no {slot.Name} slot; its slots are {SlotNames()}.");
    }

    private string NoSlots()
    {
        return layout == null && IsPlain ? "has no layout, so it takes no children; set its layout first" : $"takes no children: its layout ({LayoutTypeName}) has no slots";
    }

    private string SlotNames()
    {
        StringBuilder names = new StringBuilder();
        foreach (ChildSlot slot in ChildSlots())
        {
            names.Append(names.Length == 0 ? "" : ", ").Append(slot.Slot.Name);
        }
        return names.ToString();
    }

    // The slots a node with `next` as its layout keeps its children in, carrying over the lists of those it keeps. Refuses a layout with malformed slots, and one that would strand a child: no slot for it, or parameters it doesn't read.
    private ChildSlot[] SlotsFor(Layout? next)
    {
        IReadOnlyList<Slot> declared = next == null ? Array.Empty<Slot>() : next.Slots;
        string nextName = next == null ? "no layout" : $"a {next.GetType().Name}";
        ChildSlot[] result = new ChildSlot[declared.Count];
        for (int i = 0; i < declared.Count; i++)
        {
            Slot? slot = declared[i];
            if (slot == null)
            {
                throw new InvalidOperationException($"UI layout: {nextName}'s slots include null.");
            }
            for (int j = 0; j < i; j++)
            {
                if (declared[j].Name == slot.Name)
                {
                    throw new InvalidOperationException($"UI layout: {nextName} has two slots named {slot.Name}.");
                }
            }
            ChildSlot? kept = null;
            foreach (ChildSlot current in ChildSlots())
            {
                if (current.Slot == slot)
                {
                    kept = current;
                }
            }
            if (kept != null && !slot.IsMany && Authored(kept) > 1)
            {
                throw new InvalidOperationException($"UI tree: node {Id} can't take {nextName}, whose {slot.Name} slot holds one child, while the node has {Authored(kept)} there; remove all but one first.");
            }
            result[i] = kept == null ? new ChildSlot(slot, typeof(UiNode)) : kept.Declared(slot);
        }
        foreach (ChildSlot current in ChildSlots())
        {
            if (current.Nodes.Exists(child => child.realizedBy == null) && Array.FindIndex(result, kept => kept.Slot == current.Slot) < 0)
            {
                throw new InvalidOperationException($"UI tree: node {Id} can't take {nextName}, which has no {current.Slot.Name} slot for its children there; remove them first.");
            }
        }
        if (next != null)
        {
            foreach (UiNode child in children)
            {
                if (child.layoutParams != null && child.realizedBy == null)
                {
                    CheckParams(next.ParamsType, next.GetType().Name, child, child.layoutParams);
                    next.ValidateChildParams(child, child.layoutParams);
                }
            }
        }
        return result;
    }

    // How many of slot's children were added through the tree API rather than realized.
    private static int Authored(ChildSlot slot)
    {
        int count = 0;
        foreach (UiNode child in slot.Nodes)
        {
            if (child.realizedBy == null)
            {
                count++;
            }
        }
        return count;
    }

    // Where slot's children start among all the children.
    private int Offset(ChildSlot slot)
    {
        int offset = 0;
        foreach (ChildSlot before in ChildSlots())
        {
            if (before == slot)
            {
                return offset;
            }
            offset += before.Nodes.Count;
        }
        throw new InvalidOperationException($"UI tree: node {Id} has no {slot.Slot.Name} slot.");
    }

    private void RebuildChildren()
    {
        children.Clear();
        foreach (ChildSlot slot in ChildSlots())
        {
            children.AddRange(slot.Nodes);
        }
    }

    // One slot's children, kept across a layout swap to one with a slot of the same name.
    private sealed class ChildSlot
    {
        public ChildSlot(Slot slot, Type accepts)
        {
            Slot = slot;
            Accepts = accepts;
            Nodes = new List<UiNode>();
            View = Nodes.AsReadOnly();
        }

        private ChildSlot(Slot slot, ChildSlot kept)
        {
            Slot = slot;
            Accepts = kept.Accepts;
            Nodes = kept.Nodes;
            View = kept.View;
        }

        // The new layout's slot of this name, holding these children.
        public Slot Slot { get; }

        // The type a child must be.
        public Type Accepts { get; }

        public List<UiNode> Nodes { get; }

        public System.Collections.ObjectModel.ReadOnlyCollection<UiNode> View { get; }

        // This slot's children, under the slot of the same name a new layout declares.
        public ChildSlot Declared(Slot slot)
        {
            return new ChildSlot(slot, this);
        }
    }

    // Brings this node's subtree and the child's into one root, if either has one, refusing it before anything changes if they can't be. The last check before linking, so a child refused for anything else has joined nothing.
    private void JoinWith(UiNode child)
    {
        if (root != null)
        {
            root.Join(child);
        }
        else
        {
            child.root?.Join(Top());
        }
    }

    private void CheckAttachable(UiNode child)
    {
        if (child.parent != null)
        {
            throw new InvalidOperationException($"UI tree: node {child.Id} already has a parent (node {child.parent.Id}); remove it first.");
        }
        if (child.RootInfo != null)
        {
            throw new InvalidOperationException($"UI tree: node {child.Id} is a layer root or popup content and can't be a child.");
        }
        for (UiNode? walk = this; walk != null; walk = walk.parent)
        {
            if (walk == child)
            {
                throw new InvalidOperationException($"UI tree: node {child.Id} can't be added under its own descendant {Id}.");
            }
        }
    }

    // ---------- Input

    /// <summary>Whether a pointer can hit this node: <see cref="HitMode.Children"/> (the default) tests its children but never the node itself, <see cref="HitMode.Self"/> makes it a target that blocks whatever is beneath, and <see cref="HitMode.None"/> skips the whole subtree. Independent of paint and of <see cref="Enabled"/>; input reaches every ancestor of a target whatever theirs says.</summary>
    public HitMode Hit
    {
        get
        {
            return hit;
        }
        set
        {
            if (!Enum.IsDefined(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "Not a HitMode.");
            }
            if (hit == value)
            {
                return;
            }
            root?.CheckMutation(this, Invalidation.None, nameof(Hit));
            hit = value;
        }
    }

    /// <summary>This node's own enabled switch; default true. A node is enabled (<see cref="IsEnabled"/>) only if it and every ancestor (through a popup's owner, for popup content) are: a disabled subtree still blocks the pointer where its <see cref="Hit"/> says, but none of its behaviours hears anything.</summary>
    public bool Enabled
    {
        get
        {
            return enabled;
        }
        set
        {
            if (enabled == value)
            {
                return;
            }
            root?.CheckMutation(this, Invalidation.Paint, nameof(Enabled));
            enabled = value;
            // Paint may show the disabled state, so the subtree and any popups it owns repaint.
            InheritedChangedWithPopups(Invalidation.Paint, EnabledKey);
        }
    }

    /// <summary>Whether this node and every ancestor are <see cref="Enabled"/>.</summary>
    public bool IsEnabled
    {
        get
        {
            for (UiNode? walk = this; walk != null; walk = walk.InheritsFrom)
            {
                if (!walk.enabled)
                {
                    return false;
                }
            }
            return true;
        }
    }

    /// <summary>While this node is placed, everything painted beneath it on its surface is inert: no pointer reaches it, and a pointer anywhere outside this node's subtree (and whatever paints above it) is blocked. Usually set on a popup's content, for a dialog.</summary>
    public bool Modal
    {
        get
        {
            return modal;
        }
        set
        {
            if (modal == value)
            {
                return;
            }
            root?.CheckMutation(this, Invalidation.None, nameof(Modal));
            modal = value;
        }
    }

    /// <summary>The input behaviours attached to this node, each its own participant, run in list order after its kind's own (<see cref="OwnBehavior"/>). Null is refused. Removing a behaviour ends any interaction it is in (<see cref="PointerEndReason.Removed"/>).</summary>
    public IList<InputBehavior> Behaviors
    {
        get
        {
            return behaviors;
        }
    }

    /// <summary>Whether a pointer is over this node, as input last resolved it: it is on the pointer's hit path, and no pointer interaction owned by something else is under way.</summary>
    public bool IsHovered
    {
        get
        {
            return HoverCount > 0;
        }
    }

    /// <summary>Whether this node is pressed: a pointer interaction it takes part in is under way with its pointer over the node, or a user holds Accept (a key or a gamepad's button) whose press one of its behaviours took. An assistive tech's click presses nothing.</summary>
    public bool IsPressed
    {
        get
        {
            return PressCount > 0 || AcceptHeld;
        }
    }

    // The layout's behaviour, as it was when the layout was set.
    private InputBehavior? layoutBehavior;

    /// <summary>Whether this node can take focus, and whether a pointer press gives it focus. Default <see cref="Ui.Focusable.None"/>.</summary>
    public Focusable Focusable
    {
        get
        {
            return focusable;
        }
        set
        {
            if (!Enum.IsDefined(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "Not a Focusable.");
            }
            if (focusable == value)
            {
                return;
            }
            root?.CheckMutation(this, Invalidation.None, nameof(Focusable));
            focusable = value;
        }
    }

    /// <summary>Whether this node is a focus scope: navigation searches inside it first, it remembers each user's last focus inside it, and <see cref="NavEdge"/> says what happens at its edge. Layer roots and popup content are scopes whatever this says.</summary>
    public bool FocusScope
    {
        get
        {
            return focusScope;
        }
        set
        {
            if (focusScope == value)
            {
                return;
            }
            root?.CheckMutation(this, Invalidation.None, nameof(FocusScope));
            focusScope = value;
        }
    }

    /// <summary>What navigation does at this scope's edge. Default <see cref="Ui.NavEdge.Stop"/>.</summary>
    public NavEdge NavEdge
    {
        get
        {
            return navEdge;
        }
        set
        {
            if (!Enum.IsDefined(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "Not a NavEdge.");
            }
            if (navEdge == value)
            {
                return;
            }
            root?.CheckMutation(this, Invalidation.None, nameof(NavEdge));
            navEdge = value;
        }
    }

    /// <summary>Where focus goes when it enters this scope (by navigation, or coming back to it) with nothing remembered: a descendant, or null (the default) for the first focusable in tree order. One that isn't a descendant is reported and ignored.</summary>
    public UiNode? DefaultFocus
    {
        get
        {
            return defaultFocus;
        }
        set
        {
            if (defaultFocus == value)
            {
                return;
            }
            root?.CheckMutation(this, Invalidation.None, nameof(DefaultFocus));
            defaultFocus = value;
        }
    }

    /// <summary>Where navigation in <paramref name="direction"/> (Up, Down, Left or Right) goes from this node.</summary>
    public NavNeighbor Neighbor(NavAction direction)
    {
        CheckDirection(direction);
        return neighbors != null && neighbors.TryGetValue(direction, out NavNeighbor neighbor) ? neighbor : NavNeighbor.Auto;
    }

    /// <summary>Overrides where navigation in <paramref name="direction"/> goes from this node; <see cref="NavNeighbor.Auto"/> restores the spatial search.</summary>
    public void SetNeighbor(NavAction direction, NavNeighbor neighbor)
    {
        CheckDirection(direction);
        root?.CheckMutation(this, Invalidation.None, nameof(SetNeighbor));
        neighbors ??= new Dictionary<NavAction, NavNeighbor>();
        neighbors[direction] = neighbor;
    }

    /// <summary>Whether <paramref name="user"/>'s focus is on this node.</summary>
    public bool IsFocused(UiUser user)
    {
        return user.Focused == this;
    }

    /// <summary>Whether <paramref name="user"/>'s focus is on this node or inside it (through popup owners).</summary>
    public bool IsFocusWithin(UiUser user)
    {
        for (UiNode? walk = user.Focused; walk != null; walk = walk.InputParent)
        {
            if (walk == this)
            {
                return true;
            }
        }
        return false;
    }

    private static void CheckDirection(NavAction direction)
    {
        if (direction != NavAction.Up && direction != NavAction.Down && direction != NavAction.Left && direction != NavAction.Right)
        {
            throw new ArgumentOutOfRangeException(nameof(direction), direction, "A neighbour is for Up, Down, Left or Right.");
        }
    }

    // How many pointers hover this node, and press it; kept by UiInput, which repaints the node when either changes.
    internal int HoverCount { get; set; }

    internal int PressCount { get; set; }

    // The node input bubbles to after this one: its parent, or for popup content, the popup's owner.
    internal UiNode? InputParent
    {
        get
        {
            return InheritsFrom;
        }
    }

    internal void InputStateChanged()
    {
        paintDirty = true;
        if (EffectiveStyle?.HasInk ?? false)
        {
            InkChanged(this);
        }
    }

    // Whether a held Accept this node's behaviour took is pressing it; kept by UiInput, which repaints the node when it changes.
    internal bool AcceptHeld { get; set; }

    private sealed class BehaviorList : System.Collections.ObjectModel.Collection<InputBehavior>
    {
        protected override void InsertItem(int index, InputBehavior item)
        {
            ArgumentNullException.ThrowIfNull(item);
            base.InsertItem(index, item);
        }

        protected override void SetItem(int index, InputBehavior item)
        {
            ArgumentNullException.ThrowIfNull(item);
            base.SetItem(index, item);
        }
    }

    // The key Enabled's repaint walk passes as its property: no node sets it, so the walk reaches every descendant.
    private sealed class EnabledMarker
    {
    }

    // ---------- Geometry

    /// <summary>This node's rectangle relative to its parent's top-left corner, in the parent's units (so its size is this node's own times its <see cref="Zoom"/>), as of the last layout. Refused while a layout is measuring.</summary>
    public Rect2F Bounds
    {
        get
        {
            root?.CheckGeometryRead(this);
            return Rect2F.FromMinSize(position, size * zoom);
        }
    }

    /// <summary>This node's rectangle relative to the root's top-left corner (its <see cref="UiRoot.Origin"/> on the surface), in the root's logical units whatever the zooms between, as of the last layout. Refused while a layout is measuring.</summary>
    public Rect2F AbsoluteRect
    {
        get
        {
            root?.CheckGeometryRead(this);
            (Vector2F at, float unit) = Frame();
            return Rect2F.FromMinSize(at, size * unit);
        }
    }

    /// <summary><see cref="AbsoluteRect"/> with each edge rounded to the nearest physical pixel at <see cref="UiRoot.Scale"/>, so adjacent nodes share edges exactly. Still in the root's logical units.</summary>
    public Rect2F SnappedRect
    {
        get
        {
            root?.CheckGeometryRead(this);
            float scale = Joined().Scale;
            Rect2F edges = PhysicalEdges();
            Vector2F origin = new Vector2F(root!.Origin.X, root.Origin.Y);
            return new Rect2F((edges.Min - origin) / scale, (edges.Max - origin) / scale);
        }
    }

    /// <summary>Whether this node and all its ancestors were placed by the last layout, so its rectangles are current.</summary>
    public bool IsPlaced
    {
        get
        {
            for (UiNode walk = this; ; walk = walk.parent)
            {
                if (!walk.placed)
                {
                    return false;
                }
                if (walk.parent == null)
                {
                    return walk.RootInfo != null;
                }
            }
        }
    }

    // Physical pixels per one of this node's own units: what its draw list, text and local positions are measured against.
    internal float EffectiveScale
    {
        get
        {
            return Joined().Scale * Frame().Unit;
        }
    }

    // Where this node's top-left is, in the root's units, and how many root units one of its own units is: the zooms down its chain, a popup's content starting from its target's.
    internal (Vector2F Position, float Unit) Frame()
    {
        if (parent == null)
        {
            float below = RootInfo?.Popup is Popup popup ? popup.TargetUnit : 1;
            return (position, below * zoom);
        }
        (Vector2F at, float unit) = parent.Frame();
        return (at + position * unit, unit * zoom);
    }

    // A distance in the root's logical units (a gesture's slop, which measures the pointer, not content) in this node's own units.
    internal float OwnLength(float rootLength)
    {
        return rootLength * Joined().Scale / EffectiveScale;
    }

    internal Vector2F AbsolutePosition()
    {
        return Frame().Position;
    }

    internal UiNode Top()
    {
        UiNode walk = this;
        while (walk.parent != null)
        {
            walk = walk.parent;
        }
        return walk;
    }

    // This node's rect in the surface's physical pixels, past the root's origin, each edge rounded to the nearest pixel: what it is drawn and hit at, and what SnappedRect reports in logical units.
    internal Rect2F PhysicalEdges()
    {
        (Vector2F topLeft, float unit) = Frame();
        Vector2F extent = size * unit;
        float scale = Joined().Scale;
        Vector2F origin = new Vector2F(root!.Origin.X, root.Origin.Y);
        return new Rect2F(origin + new Vector2F(MathF.Floor(topLeft.X * scale + 0.5f), MathF.Floor(topLeft.Y * scale + 0.5f)), origin + new Vector2F(MathF.Floor((topLeft.X + extent.X) * scale + 0.5f), MathF.Floor((topLeft.Y + extent.Y) * scale + 0.5f)));
    }

    // ---------- Invalidation

    internal bool IsBoundary
    {
        get
        {
            return RootInfo != null || MeasuresWithoutChildren || (width.Kind == SizeKind.Fixed && height.Kind == SizeKind.Fixed);
        }
    }

    // A layout property change, checked before the layout applies it.
    internal void LayoutPropertyChecking(string property, Invalidation invalidation)
    {
        root?.CheckMutation(this, invalidation, property);
    }

    // Whatever class, the layout's own paint may read the property.
    internal void LayoutPropertyChanged(Invalidation invalidation)
    {
        paintDirty = true;
        if (invalidation == Invalidation.Measure && MeasuresWithoutChildren)
        {
            // Measuring without children makes this node a boundary for changes below it, not for its layout's own: its size may have changed, so its parent measures again.
            SizingChanged();
        }
        else if (invalidation == Invalidation.Measure)
        {
            MeasureChanged(this, root?.FreshStop(this));
        }
        else if (invalidation == Invalidation.Arrange)
        {
            MarkArrangeDirty();
        }
    }

    // This node's own size may have changed: its parent must measure again.
    private void SizingChanged()
    {
        ClearMeasure();
        if (parent != null)
        {
            MeasureChanged(parent, root?.FreshStop(this));
        }
    }

    // A parent's alignment input changed: only it rearranges.
    private void PlacementChanged()
    {
        if (parent != null)
        {
            parent.MarkArrangeDirty();
        }
        else
        {
            MarkArrangeDirty();
        }
    }

    // Something under start changed its measure: clear caches upward until a node whose size can't depend on its children, then mark the path to the root for arrange. A change inside a subtree realized during the current arrange stops at the realizing node, whose measure doesn't depend on what it realizes and whose arrange places the subtree next.
    private static void MeasureChanged(UiNode start, UiNode? stop)
    {
        UiNode walk = start;
        while (true)
        {
            if (walk == stop)
            {
                return;
            }
            walk.ClearMeasure();
            if (walk.parent == null || walk.IsBoundary)
            {
                break;
            }
            walk = walk.parent;
        }
        MarkSpine(walk.parent);
    }

    private void MarkArrangeDirty()
    {
        arrangeDirty = true;
        MarkSpine(parent);
    }

    private static void MarkSpine(UiNode? from)
    {
        for (UiNode? walk = from; walk != null && !walk.spine; walk = walk.parent)
        {
            walk.spine = true;
        }
    }

    // Whether the width measurement is cached: false once a measure-class change cleared it. For the invalidation tests.
    internal bool IsWidthMeasured
    {
        get
        {
            return widthValid;
        }
    }

    private void ClearMeasure()
    {
        failed = false;
        widthValid = false;
        heightCount = 0;
        heightNext = 0;
        arrangeDirty = true;
    }

    internal void MarkSubtreeDirty()
    {
        ClearMeasure();
        // Painted while detached, perhaps under another theme.
        paintDirty = true;
        foreach (UiNode child in children)
        {
            child.MarkSubtreeDirty();
        }
    }

    // ---------- Measure

    // The parent-facing measures (outer, WidthIn, HeightIn, EffectiveMax) are in the parent's units, this node's own times its zoom; everything else here is in its own.
    internal Extent MeasureWidthOuter()
    {
        Extent own = MeasureWidthOwn();
        return zoom == 1 ? own : new Extent(own.Min * zoom, own.Natural * zoom);
    }

    internal ExtentHeight MeasureHeightOuter(float outerWidth)
    {
        if (zoom == 1)
        {
            return MeasureHeightOwn(outerWidth);
        }
        ExtentHeight own = MeasureHeightOwn(outerWidth / zoom);
        return new ExtentHeight(own.Min * zoom, own.Natural * zoom, own.Baseline * zoom);
    }

    private Extent MeasureWidthOwn()
    {
        if (widthValid)
        {
            return widthCache;
        }
        float min;
        float natural;
        if (width.Kind == SizeKind.Fixed)
        {
            min = width.Value;
            natural = width.Value;
        }
        else
        {
            Extent content = MeasureWidthContent();
            min = content.Min + EffectivePadding.Inline;
            natural = content.Natural + EffectivePadding.Inline;
        }
        widthCache = Clamp(min, natural, minWidth, maxWidth);
        widthValid = true;
        return widthCache;
    }

    private ExtentHeight MeasureHeightOwn(float outerWidth)
    {
        for (int i = 0; i < heightCount; i++)
        {
            if (heightCache[i].Width == outerWidth)
            {
                return heightCache[i].Extent;
            }
        }
        ExtentHeight result;
        if (height.Kind == SizeKind.Fixed)
        {
            Extent fixedExtent = Clamp(height.Value, height.Value, minHeight, maxHeight);
            result = new ExtentHeight(fixedExtent.Min, fixedExtent.Natural, null);
        }
        else
        {
            ExtentHeight content = MeasureHeightContent(Math.Max(0, outerWidth - EffectivePadding.Inline));
            Extent clamped = Clamp(content.Min + EffectivePadding.Block, content.Natural + EffectivePadding.Block, minHeight, maxHeight);
            result = new ExtentHeight(clamped.Min, clamped.Natural, content.Baseline + EffectivePadding.Top);
        }
        heightCache[heightNext] = (outerWidth, result);
        heightNext = (heightNext + 1) % HeightCacheSize;
        heightCount = Math.Min(heightCount + 1, HeightCacheSize);
        return result;
    }

    internal float WidthIn(float spaceWidth)
    {
        Extent extent = MeasureWidthOuter();
        if (width.Kind == SizeKind.Grow)
        {
            return ClampTo(spaceWidth, extent.Min, EffectiveMax(Axis.Horizontal));
        }
        return Math.Max(extent.Min, Math.Min(extent.Natural, spaceWidth));
    }

    internal float HeightIn(float outerWidth, float spaceHeight)
    {
        ExtentHeight extent = MeasureHeightOuter(outerWidth);
        if (height.Kind == SizeKind.Grow)
        {
            return ClampTo(spaceHeight, extent.Min, EffectiveMax(Axis.Vertical));
        }
        return Math.Max(extent.Min, Math.Min(extent.Natural, spaceHeight));
    }

    internal float EffectiveMax(Axis axis)
    {
        SizeSpec spec = axis == Axis.Horizontal ? width : height;
        float max = axis == Axis.Horizontal ? maxWidth : maxHeight;
        if (spec.Kind == SizeKind.Fixed)
        {
            max = Math.Min(spec.Value, max);
        }
        return max * zoom;
    }

    private Extent MeasureWidthContent()
    {
        root!.PushMeasure(this);
        try
        {
            Extent extent = MeasureWidth(new MeasureContext(this));
            Validate(extent.Min, extent.Natural, "MeasureWidth");
            lastGoodWidth = extent;
            return extent;
        }
        catch (Exception exception)
        {
            ReportFailure("measuring its width", exception);
            failed = true;
            return lastGoodWidth;
        }
        finally
        {
            root!.PopFrame();
        }
    }

    private ExtentHeight MeasureHeightContent(float contentWidth)
    {
        root!.PushMeasure(this);
        try
        {
            ExtentHeight extent = MeasureHeight(new MeasureContext(this), contentWidth);
            Validate(extent.Min, extent.Natural, "MeasureHeight");
            if (extent.Baseline is float baseline && !float.IsFinite(baseline))
            {
                throw new InvalidOperationException($"{LayoutTypeName}.MeasureHeight returned a non-finite baseline ({baseline}).");
            }
            lastGoodHeight = extent;
            return extent;
        }
        catch (Exception exception)
        {
            ReportFailure("measuring its height", exception);
            failed = true;
            return lastGoodHeight;
        }
        finally
        {
            root!.PopFrame();
        }
    }

    private void Validate(float min, float natural, string call)
    {
        if (!float.IsFinite(min) || !float.IsFinite(natural) || min < 0 || min > natural)
        {
            throw new InvalidOperationException($"{LayoutTypeName}.{call} returned Min {min}, Natural {natural}; both must be finite with 0 <= Min <= Natural.");
        }
    }

    private void ReportFailure(string what, Exception exception)
    {
        Log.Error($"UI layout: node {Id}'s layout ({LayoutTypeName}) failed {what}; it keeps its last good size and its children go unplaced until it is next invalidated. {exception}", "ui");
    }

    private static Extent Clamp(float min, float natural, float lower, float upper)
    {
        min = Math.Max(min, lower);
        natural = Math.Max(natural, min);
        min = Math.Min(min, upper);
        natural = Math.Min(natural, upper);
        return new Extent(min, natural);
    }

    private static float ClampTo(float value, float lower, float upper)
    {
        return Math.Min(Math.Max(value, lower), Math.Max(upper, lower));
    }

    // ---------- Arrange

    internal void SetPosition(Vector2F value)
    {
        position = value;
    }

    internal void Unplace()
    {
        placed = false;
    }

    // An outer size the parent gave, in this node's own units. The round trip through the zoom can leave a length a hair short of what was measured, which the layouts that break lines absorb (Lengths.FitSlack).
    internal Vector2F OwnSize(Vector2F outer)
    {
        return zoom == 1 ? outer : outer / zoom;
    }

    // Takes this node's own units.
    internal void ArrangeAt(Vector2F newSize)
    {
        bool sizeChanged = !hasSize || newSize != size;
        size = newSize;
        hasSize = true;
        placed = true;
        if (!sizeChanged && !arrangeDirty)
        {
            if (spine)
            {
                spine = false;
                foreach (UiNode child in children.ToArray())
                {
                    if (child.placed && (child.arrangeDirty || child.spine))
                    {
                        child.ArrangeAt(child.size);
                    }
                }
            }
            return;
        }
        arrangeDirty = false;
        spine = false;
        RunArrange();
    }

    private void RunArrange()
    {
        if (failed)
        {
            foreach (UiNode child in children)
            {
                child.placed = false;
            }
            return;
        }
        Vector2F content = new Vector2F(Math.Max(0, size.X - EffectivePadding.Inline), Math.Max(0, size.Y - EffectivePadding.Block));
        ArrangeContext context = new ArrangeContext(this);
        bool ok = false;
        root!.PushArrange(context);
        try
        {
            Arrange(context, content);
            // Changes the layout made to its children's placement inputs take effect below, in this pass.
            arrangeDirty = false;
            foreach (UiNode child in children)
            {
                context.DecisionFor(child);
            }
            ok = true;
        }
        catch (Exception exception)
        {
            ReportFailure("arranging", exception);
            failed = true;
        }
        finally
        {
            root!.PopFrame();
        }
        if (!ok)
        {
            foreach (UiNode child in children)
            {
                child.placed = false;
            }
            return;
        }

        bool rtl = EffectiveDirection == Direction.Rtl;
        float physicalStart = rtl ? EffectivePadding.End : EffectivePadding.Start;
        foreach (UiNode child in children.ToArray())
        {
            ArrangeContext.ChildRect? decision = context.DecisionFor(child);
            if (decision is not ArrangeContext.ChildRect given)
            {
                child.placed = false;
                continue;
            }
            float childWidth;
            float childHeight;
            float inline;
            float block;
            if (given.Exact)
            {
                childWidth = ClampTo(given.Width, child.MeasureWidthOuter().Min, child.EffectiveMax(Axis.Horizontal));
                childHeight = ClampTo(given.Height, child.MeasureHeightOuter(childWidth).Min, child.EffectiveMax(Axis.Vertical));
                inline = given.InlineStart;
                block = given.BlockStart;
            }
            else
            {
                childWidth = child.WidthIn(given.Width);
                childHeight = child.HeightIn(childWidth, given.Height);
                inline = given.InlineStart + (given.Width - childWidth) * AlignFactor(child.alignInline);
                block = given.BlockStart + (given.Height - childHeight) * AlignFactor(child.alignBlock);
            }
            float x = rtl ? physicalStart + content.X - inline - childWidth : physicalStart + inline;
            child.position = new Vector2F(x, EffectivePadding.Top + block);
            child.ArrangeAt(child.OwnSize(new Vector2F(childWidth, childHeight)));
        }
    }

    private static float AlignFactor(Align align)
    {
        switch (align)
        {
            case Align.Start:
                return 0;
            case Align.Center:
                return 0.5f;
            case Align.End:
                return 1;
            default:
                throw new ArgumentOutOfRangeException(nameof(align), align, "Unknown alignment.");
        }
    }

    // ---------- Paint

    internal IReadOnlyList<DrawCommand> DrawList
    {
        get
        {
            return drawList;
        }
    }

    // What this node draws over its children.
    internal IReadOnlyList<DrawCommand> OverlayList
    {
        get
        {
            return overlayList;
        }
    }

    internal bool IsPlacedSelf
    {
        get
        {
            return placed;
        }
    }

    internal Vector2F Position
    {
        get
        {
            return position;
        }
    }

    internal Vector2F Size
    {
        get
        {
            return size;
        }
    }

    // The children in the order they paint, back to front.
    internal IReadOnlyList<UiNode> ChildrenInPaintOrder
    {
        get
        {
            return children;
        }
    }

    // Repaints every placed node in this subtree whose draw list is stale. `scale` is this node's effective scale, carried down rather than walked up for every node.
    internal void PaintSubtree(float scale)
    {
        if (!placed)
        {
            return;
        }
        PaintIfStale(scale);
        foreach (UiNode child in ChildrenInPaintOrder)
        {
            child.PaintSubtree(scale * child.zoom);
        }
    }

    private void PaintIfStale(float scale)
    {
        if (!paintDirty && paintedSize == size && paintedScale == scale && paintedFailed == failed)
        {
            return;
        }
        // A failure leaves the list empty and the node clean, so it is reported once and retried only when next invalidated.
        paintDirty = false;
        paintedSize = size;
        paintedScale = scale;
        paintedFailed = failed;
        drawList.Clear();
        overlayList.Clear();
        StyleBox? look = EffectiveStyle;
        if (painter == null && layout == null && IsPlain && look == null)
        {
            return;
        }
        root!.PushPaint(this);
        PaintContext? context = null;
        try
        {
            if (look != null)
            {
                BoxState state = State;
                PaintBox(drawList, look.Resolve(state));
                if (look.Focus != null && root!.Input != null && root.Input.ShowsFocus(this))
                {
                    PaintBox(overlayList, look.ResolveFocus(state));
                }
            }
            if (painter != null)
            {
                context = new PaintContext(this, drawList, Vector2F.Zero);
                painter.Paint(context, size);
                context.Close();
            }
            if (!failed)
            {
                Vector2F origin = ContentOrigin;
                Vector2F content = new Vector2F(Math.Max(0, size.X - EffectivePadding.Inline), Math.Max(0, size.Y - EffectivePadding.Block));
                context = new PaintContext(this, drawList, origin);
                Paint(context, content);
                context.Close();
            }
        }
        catch (Exception exception)
        {
            context?.Close();
            drawList.Clear();
            overlayList.Clear();
            Log.Error($"UI paint: node {Id} failed to paint ({(painter == null ? "" : painter.GetType().Name + ", ")}{LayoutTypeName}); it draws nothing until it is next invalidated. {exception}", "ui");
        }
        finally
        {
            root!.PopFrame();
        }
    }

    // Where the layout paints from, in the node's physical coordinates: its content box's top-left.
    internal Vector2F ContentOrigin
    {
        get
        {
            return new Vector2F(EffectiveDirection == Direction.Rtl ? EffectivePadding.End : EffectivePadding.Start, EffectivePadding.Top);
        }
    }

    // Whether the node's layout takes a pointer at `local` (the node's logical coordinates from its top-left) as a hit on the node itself.
    internal bool LayoutHits(Vector2F local)
    {
        return !failed && HitsContent(local - ContentOrigin);
    }

    private void PaintBox(List<DrawCommand> list, ResolvedBox box)
    {
        if (box.IsVisible)
        {
            list.Add(new DrawCommand(DrawCommandKind.Box, new Rect2F(Vector2F.Zero, size), box.Fill, box.Border, box.CornerRadius, box.BorderWidth, null, default, null));
        }
    }

    // ---------- Helpers

    private void SetMin(ref float field, float value, float max, string name)
    {
        if (field == value)
        {
            return;
        }
        if (!Lengths.IsLength(value))
        {
            throw new ArgumentOutOfRangeException(name, value, "A minimum must be finite and non-negative.");
        }
        if (value > max)
        {
            throw new ArgumentOutOfRangeException(name, value, $"Node {Id}'s minimum would exceed its maximum ({value} > {max}).");
        }
        SetBound(ref field, value, name);
    }

    private void SetMax(ref float field, float value, float min, string name)
    {
        if (field == value)
        {
            return;
        }
        if (float.IsNaN(value) || value < 0)
        {
            throw new ArgumentOutOfRangeException(name, value, "A maximum must be non-negative, or positive infinity for none.");
        }
        if (value < min)
        {
            throw new ArgumentOutOfRangeException(name, value, $"Node {Id}'s maximum would fall below its minimum ({value} < {min}).");
        }
        SetBound(ref field, value, name);
    }

    private void SetBound(ref float field, float value, string name)
    {
        root?.CheckMutation(this, Invalidation.Measure, name);
        CheckNotLayerRoot(name);
        field = value;
        SizingChanged();
    }

    // Refuses a node that can't be the root of the new layer `name`: one that's somewhere else, or sets what a layer's root can't (CheckNotLayerRoot).
    internal void CheckLayerRoot(string name)
    {
        if (parent != null || RootInfo != null)
        {
            throw new InvalidOperationException($"UI: layer '{name}' needs a detached node for its root, and node {Id} {(parent != null ? $"has a parent (node {parent.Id})" : "is already a layer's root or a popup's content")}.");
        }
        string? set = width != SizeSpec.Fit ? nameof(Width)
            : height != SizeSpec.Fit ? nameof(Height)
            : minWidth != 0 ? nameof(MinWidth)
            : !float.IsPositiveInfinity(maxWidth) ? nameof(MaxWidth)
            : minHeight != 0 ? nameof(MinHeight)
            : !float.IsPositiveInfinity(maxHeight) ? nameof(MaxHeight)
            : alignInline != Align.Start ? nameof(AlignInline)
            : alignBlock != Align.Start ? nameof(AlignBlock)
            : zoom != 1 ? nameof(Zoom)
            : layoutParams != null ? nameof(LayoutParams)
            : null;
        if (set != null)
        {
            throw new InvalidOperationException($"UI: the node given to layer '{name}' as its root sets {set}, but a layer's root always takes the whole surface.");
        }
    }

    // A layer root always takes the whole surface, so size rules and layout parameters on it would be silently ignored.
    private void CheckNotLayerRoot(string name)
    {
        if (RootInfo != null && RootInfo.Popup == null)
        {
            throw new InvalidOperationException($"UI: {name} can't be set on layer '{RootInfo.Layer.Name}''s root, which always takes the whole surface.");
        }
    }


    /// <summary>A text dump of this subtree's layout state, for debugging.</summary>
    public string DebugDump()
    {
        StringBuilder builder = new StringBuilder();
        Dump(builder, 0);
        return builder.ToString();
    }

    private void Dump(StringBuilder builder, int depth)
    {
        builder.Append(' ', depth * 2);
        builder.Append($"{Id} {LayoutTypeName} w={width} h={height} at {position} size {size}{(placed ? "" : " (unplaced)")}{(IsRealized ? " (realized)" : "")}\n");
        foreach (UiNode child in children)
        {
            child.Dump(builder, depth + 1);
        }
    }
}

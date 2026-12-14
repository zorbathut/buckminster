using System;
using System.Collections.Generic;
using Buckminster.Input;

namespace Buckminster.Ui;

/// <summary>A vertical scroll viewport over at most one child. The content is laid out at the viewport's width; if it is then taller than the viewport, the scroll bar's width (<see cref="BarThickness"/>, else its style's) is reserved at the inline end and the content is laid out again at the narrower width. That decision is made once per arrange, so a bar can't flicker on and off. The content is placed at -<see cref="Offset"/>, clamped to the scrollable range, and clipped to the viewport when drawn. The bar is painted from <see cref="Style"/>: a track, and a thumb as long as the share of the content in view.</summary>
public sealed class LayoutScroll : Layout
{
    // A touch or pen drag scrolls once it has moved this far (the root's logical units, whatever the node's zoom: it measures the pointer), so a tap on content still reaches it.
    internal const float DragSlop = 8;

    private float? barThickness;
    private StyleScrollBar? style;
    private float wheelStep = 48;
    // The offset the content was last placed at, which reveal needs while a newer offset waits for the next arrange.
    private float placedOffset;
    private float viewportHeight;
    private float viewportWidth;
    private readonly ScrollBehavior behavior;

    public LayoutScroll()
    {
        behavior = new ScrollBehavior(this);
        Offset = new UserValue<float>(0, () => Owner?.Root.Input?.Time, value =>
        {
            if (!float.IsFinite(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "A scroll offset must be finite.");
            }
            return value;
        }, apply => Change(nameof(Offset), Invalidation.Arrange, apply));
    }

    /// <summary>The width reserved for the scroll bar when the content overflows, over its style's (<see cref="StyleScrollBar.Thickness"/>); null (the default) for the style's. Finite and non-negative.</summary>
    public float? BarThickness
    {
        get
        {
            return barThickness;
        }
        set
        {
            Set(ref barThickness, value is float given ? Lengths.Check(given, nameof(BarThickness)) : null, Invalidation.Measure, nameof(BarThickness));
        }
    }

    /// <summary>The bar's look, or null (the default) for the theme's (<see cref="Theme.ScrollBar"/>).</summary>
    public StyleScrollBar? Style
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
            value?.Validate("a scroll view's Style", Owner?.Root);
            Set(ref style, value, Invalidation.Measure, nameof(Style));
        }
    }

    // The width reserved for the bar: BarThickness, else its style's.
    private float EffectiveBarThickness
    {
        get
        {
            return barThickness ?? EffectiveStyle.Thickness;
        }
    }

    private StyleScrollBar EffectiveStyle
    {
        get
        {
            Node node = Owner ?? throw new InvalidOperationException("UI scroll view: measured or painted with no node.");
            return style ?? node.Root.Theme.ScrollBar;
        }
    }

    /// <summary>How far the content is scrolled, from its top, which the user changes by scrolling and the app may set too. Applied clamped to the scrollable range; the stored value is kept as set.</summary>
    public UserValue<float> Offset { get; }

    /// <summary>How far one wheel notch scrolls, in logical units. Finite and non-negative; default 48 (three lines of 16-unit text).</summary>
    public float WheelStep
    {
        get
        {
            return wheelStep;
        }
        set
        {
            Set(ref wheelStep, Lengths.Check(value, nameof(WheelStep)), Invalidation.None, nameof(WheelStep));
        }
    }

    /// <summary>The offset the content is placed at: <see cref="Offset"/> clamped to the scrollable range of the last arrange.</summary>
    public float AppliedOffset
    {
        get
        {
            return Math.Clamp(Offset.Value, 0, MaxOffset);
        }
    }

    /// <inheritdoc/>
    public override Semantics? Describe()
    {
        return new Semantics { Role = SemanticRole.ScrollView };
    }

    /// <summary>Scrolling: the wheel over the viewport, dragging the content with touch or a pen, and the bar: its thumb dragged, its track pressed to move a page. A mouse drag on the content never scrolls, so dragging an item out of a scrolling list is never taken from it.</summary>
    public override InputBehavior? Behavior
    {
        get
        {
            return behavior;
        }
    }

    private float MaxOffset
    {
        get
        {
            return Math.Max(0, ContentHeight - viewportHeight);
        }
    }

    // Scrolls by `delta` from where the content is, within the range; false when it is already at that end.
    private bool ScrollBy(float delta)
    {
        float from = AppliedOffset;
        float to = Math.Clamp(from + delta, 0, MaxOffset);
        if (to == from)
        {
            return false;
        }
        // A user change, from where the content is shown (clamped), so an app offset past the end doesn't swallow the first notches.
        Offset.Propose(to);
        return true;
    }

    /// <summary>Whether the last arrange reserved the scrollbar.</summary>
    public bool BarShown { get; private set; }

    /// <summary>The content's height in the last arrange.</summary>
    public float ContentHeight { get; private set; }

    /// <inheritdoc/>
    public override bool ClipsChildren
    {
        get
        {
            return true;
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
        LayoutChildren slot = context.Children(NodeSlot.Content);
        if (slot.Count == 0)
        {
            return default;
        }
        // The minimum leaves room for the bar; the natural width assumes the content fits without one.
        float barThickness = EffectiveBarThickness;
        Extent content = slot[0].MeasureWidth();
        return new Extent(content.Min + barThickness, Math.Max(content.Natural, content.Min + barThickness));
    }

    /// <inheritdoc/>
    public override ExtentHeight MeasureHeight(MeasureContext context, float width)
    {
        LayoutChildren slot = context.Children(NodeSlot.Content);
        if (slot.Count == 0)
        {
            return default;
        }
        LayoutChild content = slot[0];
        return new ExtentHeight(0, content.MeasureHeight(content.WidthIn(width)).Natural, null);
    }

    /// <inheritdoc/>
    public override void Arrange(ArrangeContext context, Vector2F size)
    {
        LayoutChildren slot = context.Children(NodeSlot.Content);
        if (slot.Count == 0)
        {
            viewportWidth = size.X;
            BarShown = false;
            ContentHeight = 0;
            viewportHeight = size.Y;
            return;
        }
        LayoutChild content = slot[0];
        float width = content.WidthIn(size.X);
        float height = content.MeasureHeight(width).Natural;
        bool bar = height > size.Y + Lengths.FitSlack;
        if (bar)
        {
            width = content.WidthIn(Math.Max(0, size.X - EffectiveBarThickness));
            height = content.MeasureHeight(width).Natural;
        }
        if (bar != BarShown || height != ContentHeight || size.Y != viewportHeight || size.X != viewportWidth)
        {
            // The bar paints from these.
            context.Repaint();
        }
        BarShown = bar;
        ContentHeight = height;
        viewportHeight = size.Y;
        float scrolled = Math.Clamp(Offset.Value, 0, Math.Max(0, height - size.Y));
        placedOffset = scrolled;
        viewportWidth = size.X;
        content.PlaceExact(0, -scrolled, width, Math.Max(height, size.Y));
    }

    /// <inheritdoc/>
    public override Vector2F Reveal(Rect2F rect)
    {
        // The rect is where the content was last placed; if the offset changed since (several moves between layouts), it is where the content now will be.
        float moved = placedOffset - AppliedOffset;
        rect = new Rect2F(rect.Min + new Vector2F(0, moved), rect.Max + new Vector2F(0, moved));
        // The viewport's content box is the node less its padding; a rect above it scrolls up to its top, one below scrolls down to its bottom, and one taller than the viewport shows its top.
        float top = Owner?.EffectivePadding.Top ?? 0;
        float delta = rect.Min.Y < top || rect.Size.Y > viewportHeight ? rect.Min.Y - top : rect.Max.Y > top + viewportHeight ? rect.Max.Y - (top + viewportHeight) : 0;
        if (delta != 0)
        {
            ScrollBy(delta);
        }
        // How far the content will sit from where it was last placed.
        return new Vector2F(0, placedOffset - AppliedOffset);
    }

    /// <inheritdoc/>
    public override void Paint(PaintContext context, Vector2F size)
    {
        if (!BarShown)
        {
            return;
        }
        StyleScrollBar look = EffectiveStyle;
        Node node = context.Node;
        BarGeometry bar = Bar(node);
        BoxState state = node.IsEnabled ? BoxState.Normal : BoxState.Disabled;
        WidgetParts.Paint(context, bar.Track, look.Track, state);
        WidgetParts.Paint(context, bar.Thumb, look.Thumb, WidgetParts.PartState(node, behavior.Dragging, behavior.Hover.Over(bar.Thumb)));
    }

    /// <inheritdoc/>
    public override bool HitsContent(Vector2F point)
    {
        return BarShown && Owner is Node node && Inside(Bar(node).Track, point);
    }

    // The bar as last arranged, in paint coordinates: its track at the inline end, and the thumb along it.
    private readonly record struct BarGeometry(Rect2F Track, Rect2F Thumb, float Travel);

    private BarGeometry Bar(Node node)
    {
        float thickness = Math.Min(EffectiveBarThickness, viewportWidth);
        bool rtl = node.EffectiveDirection == Direction.Rtl;
        Rect2F track = Rect2F.FromMinSize(new Vector2F(rtl ? 0 : viewportWidth - thickness, 0), new Vector2F(thickness, viewportHeight));
        float length = ContentHeight > 0 ? viewportHeight * Math.Min(1, viewportHeight / ContentHeight) : viewportHeight;
        length = Math.Clamp(length, Math.Min(EffectiveStyle.MinThumb, viewportHeight), viewportHeight);
        float travel = viewportHeight - length;
        float max = MaxOffset;
        float top = max > 0 ? travel * AppliedOffset / max : 0;
        return new BarGeometry(track, Rect2F.FromMinSize(new Vector2F(track.Min.X, top), new Vector2F(thickness, length)), travel);
    }

    private static bool Inside(Rect2F rect, Vector2F point)
    {
        return point.X >= rect.Min.X && point.X < rect.Max.X && point.Y >= rect.Min.Y && point.Y < rect.Max.Y;
    }

    private void Repaint()
    {
        Change("bar", Invalidation.Paint, () => { });
    }

    private sealed class ScrollBehavior : InputBehavior
    {
        private readonly LayoutScroll scroll;
        // Each touch or pen drag in progress, by pointer: where it last was, and whether it has passed the slop and claimed.
        private readonly Dictionary<Pointer, (Vector2F From, bool Dragging)> drags = new Dictionary<Pointer, (Vector2F, bool)>();
        // The pointer dragging the bar's thumb, and how far below the thumb's top it took it.
        private Pointer? thumbDragger;
        private float grab;

        public ScrollBehavior(LayoutScroll scroll)
        {
            this.scroll = scroll;
        }

        public PartHover Hover { get; } = new PartHover();

        public bool Dragging
        {
            get
            {
                return thumbDragger != null;
            }
        }

        public override void Wheel(WheelTurn turn)
        {
            // A positive Y rolls away from the user, which scrolls back toward the top.
            if (turn.Delta.Y != 0 && scroll.ScrollBy(-turn.Delta.Y * scroll.wheelStep))
            {
                turn.Use();
            }
        }

        public override void Press(PointerPress press)
        {
            Vector2F at = press.LocalPosition - press.Node.ContentOrigin;
            // Only a press that hit the view itself: one bubbling up from its content, or from a popup its content owns, isn't the bar's wherever it lies.
            if (press.Target == press.Node && scroll.HitsContent(at))
            {
                PressBar(press, at);
                return;
            }
            if (press.Pointer.Kind == PointerKind.Mouse)
            {
                return;
            }
            drags[press.Pointer] = (press.LocalPosition, false);
            press.Track();
        }

        public override void Moved(PointerMotion motion)
        {
            if (motion.Node != null && !motion.Interaction)
            {
                Vector2F over = motion.LocalPosition - motion.Node.ContentOrigin;
                Rehover(motion.Node, () => Hover.Moved(motion.Pointer, over));
                return;
            }
            if (motion.Node != null && motion.Pointer == thumbDragger)
            {
                BarGeometry bar = scroll.Bar(motion.Node);
                float top = motion.LocalPosition.Y - motion.Node.ContentOrigin.Y - grab;
                float to = bar.Travel > 0 ? Math.Clamp(top / bar.Travel, 0, 1) * scroll.MaxOffset : 0;
                if (to != scroll.AppliedOffset)
                {
                    scroll.Offset.Propose(to);
                }
                return;
            }
            if (!motion.Interaction || motion.Node == null || !drags.TryGetValue(motion.Pointer, out (Vector2F From, bool Dragging) drag))
            {
                return;
            }
            Vector2F at = motion.LocalPosition;
            if (!drag.Dragging)
            {
                if (MathF.Abs(at.Y - drag.From.Y) < motion.Node.OwnLength(DragSlop))
                {
                    return;
                }
                motion.Claim();
            }
            // The content follows the finger.
            scroll.ScrollBy(drag.From.Y - at.Y);
            drags[motion.Pointer] = (at, true);
        }

        public override void ButtonChanged(PointerButtonChange change)
        {
            // Another button during a thumb drag calls it off.
            if (change.Pointer == thumbDragger && change.Pressed)
            {
                EndThumb(false);
            }
        }

        public override void Ended(PointerEnd end)
        {
            drags.Remove(end.Pointer);
            if (end.Pointer == thumbDragger)
            {
                EndThumb(end.Reason == PointerEndReason.Released);
            }
        }

        public override void Entered(Pointer pointer)
        {
            Hover.Entered(pointer);
        }

        public override void Left(Pointer pointer)
        {
            if (scroll.Owner is Node node)
            {
                Rehover(node, () => Hover.Left(pointer));
            }
        }

        // A primary press on the bar: on the thumb it drags it, on the track it moves a page toward the press.
        private void PressBar(PointerPress press, Vector2F at)
        {
            if (press.Button != MouseButton.Left || thumbDragger != null)
            {
                return;
            }
            press.Claim();
            BarGeometry bar = scroll.Bar(press.Node);
            if (at.Y >= bar.Thumb.Min.Y && at.Y < bar.Thumb.Max.Y)
            {
                thumbDragger = press.Pointer;
                grab = at.Y - bar.Thumb.Min.Y;
                scroll.Offset.Begin();
                scroll.Repaint();
                return;
            }
            scroll.ScrollBy(at.Y < bar.Thumb.Min.Y ? -scroll.viewportHeight : scroll.viewportHeight);
        }

        private void EndThumb(bool keep)
        {
            thumbDragger = null;
            if (keep)
            {
                scroll.Offset.Commit();
            }
            else
            {
                scroll.Offset.Cancel();
            }
            scroll.Repaint();
        }

        // Runs a hover change, repainting if it moved the thumb in or out of hover.
        private void Rehover(Node node, Action change)
        {
            if (!scroll.BarShown)
            {
                change();
                return;
            }
            Rect2F thumb = scroll.Bar(node).Thumb;
            bool before = Hover.Over(thumb);
            change();
            if (Hover.Over(thumb) != before)
            {
                scroll.Repaint();
            }
        }
    }
}

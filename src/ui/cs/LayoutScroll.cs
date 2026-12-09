using System;
using System.Collections.Generic;
using Buckminster.Input;

namespace Buckminster.Ui;

/// <summary>A vertical scroll viewport over at most one child. The content is laid out at the viewport's width; if it is then taller than the viewport, <see cref="BarThickness"/> is reserved for a scrollbar and the content is laid out again at the narrower width. That decision is made once per arrange, so a bar can't flicker on and off. The content is placed at -<see cref="Offset"/>, clamped to the scrollable range, and clipped to the viewport when drawn.</summary>
public sealed class LayoutScroll : Layout
{
    // A touch or pen drag scrolls once it has moved this far (logical units), so a tap on content still reaches it.
    internal const float DragSlop = 8;

    private float barThickness;
    private float wheelStep = 48;
    // The offset the content was last placed at, which reveal needs while a newer offset waits for the next arrange.
    private float placedOffset;
    private float viewportHeight;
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

    /// <summary>The width reserved for a vertical scrollbar when the content overflows. Finite and non-negative.</summary>
    public float BarThickness
    {
        get
        {
            return barThickness;
        }
        set
        {
            Set(ref barThickness, Lengths.Check(value, nameof(BarThickness)), Invalidation.Measure, nameof(BarThickness));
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

    /// <summary>Scrolling: the wheel over the viewport, and dragging with touch or a pen. A mouse drag never scrolls, so dragging an item out of a scrolling list is never taken from it.</summary>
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
    public override Type? SlotType
    {
        get
        {
            return null;
        }
    }

    /// <inheritdoc/>
    public override Extent MeasureWidth(MeasureContext context)
    {
        if (context.ChildCount == 0)
        {
            return default;
        }
        CheckSingle(context.ChildCount);
        // The minimum leaves room for the bar; the natural width assumes the content fits without one.
        Extent content = context.Child(0).MeasureWidth();
        return new Extent(content.Min + barThickness, Math.Max(content.Natural, content.Min + barThickness));
    }

    /// <inheritdoc/>
    public override ExtentHeight MeasureHeight(MeasureContext context, float width)
    {
        if (context.ChildCount == 0)
        {
            return default;
        }
        CheckSingle(context.ChildCount);
        LayoutChild content = context.Child(0);
        return new ExtentHeight(0, content.MeasureHeight(content.WidthIn(width)).Natural, null);
    }

    /// <inheritdoc/>
    public override void Arrange(ArrangeContext context, Vector2F size)
    {
        if (context.ChildCount == 0)
        {
            BarShown = false;
            ContentHeight = 0;
            viewportHeight = size.Y;
            return;
        }
        CheckSingle(context.ChildCount);
        LayoutChild content = context.Child(0);
        float width = content.WidthIn(size.X);
        float height = content.MeasureHeight(width).Natural;
        bool bar = height > size.Y + Lengths.FitSlack;
        if (bar)
        {
            width = content.WidthIn(Math.Max(0, size.X - barThickness));
            height = content.MeasureHeight(width).Natural;
        }
        BarShown = bar;
        ContentHeight = height;
        viewportHeight = size.Y;
        float scrolled = Math.Clamp(Offset.Value, 0, Math.Max(0, height - size.Y));
        placedOffset = scrolled;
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

    private sealed class ScrollBehavior : InputBehavior
    {
        private readonly LayoutScroll scroll;
        // Each touch or pen drag in progress, by pointer: where it last was, and whether it has passed the slop and claimed.
        private readonly Dictionary<Pointer, (Vector2F From, bool Dragging)> drags = new Dictionary<Pointer, (Vector2F, bool)>();

        public ScrollBehavior(LayoutScroll scroll)
        {
            this.scroll = scroll;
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
            if (press.Pointer.Kind == PointerKind.Mouse)
            {
                return;
            }
            drags[press.Pointer] = (press.LocalPosition, false);
            press.Track();
        }

        public override void Moved(PointerMotion motion)
        {
            if (!motion.Interaction || motion.Node == null || !drags.TryGetValue(motion.Pointer, out (Vector2F From, bool Dragging) drag))
            {
                return;
            }
            Vector2F at = motion.LocalPosition;
            if (!drag.Dragging)
            {
                if (MathF.Abs(at.Y - drag.From.Y) < DragSlop)
                {
                    return;
                }
                motion.Claim();
            }
            // The content follows the finger.
            scroll.ScrollBy(drag.From.Y - at.Y);
            drags[motion.Pointer] = (at, true);
        }

        public override void Ended(PointerEnd end)
        {
            drags.Remove(end.Pointer);
        }
    }

    private static void CheckSingle(int count)
    {
        if (count > 1)
        {
            throw new InvalidOperationException($"a scroll viewport holds one content node, not {count}.");
        }
    }
}

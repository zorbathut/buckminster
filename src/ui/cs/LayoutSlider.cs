using System;
using System.Collections.Generic;
using Buckminster.Input;

namespace Buckminster.Ui;

/// <summary>A slider's bounds and step: values run from <see cref="Min"/> to <see cref="Max"/>, both included (on purpose: closed, since both ends are values a user picks), in steps of <see cref="Step"/> counted from Min, or continuously when it is 0. Max may fall between steps, and is still reachable.</summary>
public readonly record struct SliderRange(double Min, double Max, double Step);

/// <summary>A horizontal slider: a thumb along a track, filled from the inline start to the thumb, choosing a number in <see cref="Range"/>. It has no children.
/// <list type="bullet">
/// <item>A press on the thumb drags it from where it was taken; a press on the track moves the thumb there first. A mouse drags at once; touch and pen drag only once they move along the track, so a vertical swipe still scrolls what the slider sits in. A drag commits when released, and reverts if anything else ends it (another button, or something else taking the pointer).</item>
/// <item>Left and Right step it (mirrored in right-to-left), Up and Down navigate on as usual; Home and End go to the ends, Page Up and Page Down by <see cref="PageStep"/>.</item>
/// <item>Assistive tech can set it, and step it when it has a step.</item>
/// </list>
/// It paints from <see cref="Style"/>: the track and fill in its node's interaction state, the thumb in its own, pressed while dragged and hovered while a pointer is over it. Set a node up as one with <see cref="Widgets.Slider"/>.</summary>
public sealed class LayoutSlider : Layout
{
    private readonly SliderBehavior behavior;
    private SliderRange range = new SliderRange(0, 1, 0);
    private double? pageStep;
    private StyleSlider? style;
    // The content box at the last arrange, which input maps pointer positions against.
    private Vector2F arranged;

    /// <summary>A slider from 0 to 1, continuous, at 0.</summary>
    public LayoutSlider()
    {
        behavior = new SliderBehavior(this);
        Value = new UserValue<double>(0, () => Owner?.Root.Input?.Time, value =>
        {
            if (!double.IsFinite(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "A slider's value must be finite.");
            }
            return value;
        }, apply => Change(nameof(Value), Invalidation.Paint, apply));
    }

    /// <summary>The value, which the user changes by dragging or stepping and the app may set too. Kept as set; what shows is <see cref="AppliedValue"/>. The user's changes are always in range and on a step.</summary>
    public UserValue<double> Value { get; }

    /// <summary>The value shown: <see cref="Value"/> clamped to <see cref="Range"/> and snapped to its step.</summary>
    public double AppliedValue
    {
        get
        {
            return Coerce(Value.Value);
        }
    }

    /// <summary>The bounds and step. Min and Max finite with Min no more than Max; Step finite and non-negative. Default 0 to 1, continuous. Changing it never changes <see cref="Value"/>, only what it applies as.</summary>
    public SliderRange Range
    {
        get
        {
            return range;
        }
        set
        {
            if (!double.IsFinite(value.Min) || !double.IsFinite(value.Max) || value.Min > value.Max || !double.IsFinite(value.Step) || value.Step < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "A slider's range needs finite bounds, Min no more than Max, and a finite, non-negative step.");
            }
            Set(ref range, value, Invalidation.Paint, nameof(Range));
        }
    }

    /// <summary>How far Page Up and Page Down move it; null (the default) for a tenth of the range, but at least a step. Finite and positive.</summary>
    public double? PageStep
    {
        get
        {
            return pageStep;
        }
        set
        {
            if (value is double given && (!double.IsFinite(given) || given <= 0))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "A page step must be finite and positive.");
            }
            Set(ref pageStep, value, Invalidation.None, nameof(PageStep));
        }
    }

    /// <summary>The parts' look, or null (the default) for the theme's (<see cref="Theme.SliderParts"/>).</summary>
    public StyleSlider? Style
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
            value?.Validate("a slider's Style", Owner?.Root);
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
    public override bool MeasuresWithoutChildren
    {
        get
        {
            return true;
        }
    }

    /// <inheritdoc/>
    public override Extent MeasureWidth(MeasureContext context)
    {
        StyleSlider look = EffectiveStyle;
        return new Extent(look.ThumbSize, Math.Max(look.ThumbSize, look.Width));
    }

    /// <inheritdoc/>
    public override ExtentHeight MeasureHeight(MeasureContext context, float width)
    {
        StyleSlider look = EffectiveStyle;
        float height = Math.Max(look.Thickness, look.ThumbSize);
        return new ExtentHeight(height, height, null);
    }

    /// <inheritdoc/>
    public override void Arrange(ArrangeContext context, Vector2F size)
    {
        if (context.ChildCount > 0)
        {
            Log.ErrorOnce($"UI layout: node {context.NodeId} is a slider, which has no place for children; they stay unplaced.", "ui", this);
        }
        for (int index = 0; index < context.ChildCount; index++)
        {
            context.Child(index).Skip();
        }
        arranged = size;
    }

    /// <inheritdoc/>
    public override void Paint(PaintContext context, Vector2F size)
    {
        StyleSlider look = EffectiveStyle;
        Node node = context.Node;
        bool rtl = node.EffectiveDirection == Direction.Rtl;
        BoxState state = node.State;
        Geometry geometry = Measure(look, size, rtl);
        float track = Math.Min(look.Thickness, size.Y);
        float top = (size.Y - track) / 2;
        WidgetParts.Paint(context, Rect2F.FromMinSize(new Vector2F(0, top), new Vector2F(size.X, track)), look.Track, state);
        float filled = geometry.ThumbStart + geometry.Thumb.Size.X / 2;
        WidgetParts.Paint(context, Rect2F.FromMinSize(new Vector2F(WidgetParts.PhysicalX(0, filled, size.X, rtl), top), new Vector2F(filled, track)), look.Fill, state);
        WidgetParts.Paint(context, geometry.Thumb, look.Thumb, WidgetParts.PartState(node, behavior.Dragging, behavior.Hover.Over(geometry.Thumb)));
    }

    /// <inheritdoc/>
    public override Semantics? Describe()
    {
        return new Semantics { Role = SemanticRole.Slider, Range = new SemanticRange(AppliedValue, range.Min, range.Max, range.Step) };
    }

    private StyleSlider EffectiveStyle
    {
        get
        {
            Node node = Owner ?? throw new InvalidOperationException("UI slider: measured or painted with no node.");
            return style ?? node.Root.Theme.SliderParts;
        }
    }

    // Where the thumb is in a content box of `size`: its logical start, and its rect in paint coordinates.
    private readonly record struct Geometry(float ThumbStart, float Travel, Rect2F Thumb);

    private Geometry Measure(StyleSlider look, Vector2F size, bool rtl)
    {
        float thumb = Math.Min(look.ThumbSize, size.X);
        float height = Math.Min(look.ThumbSize, size.Y);
        float travel = Math.Max(0, size.X - thumb);
        float start = (float)(Fraction(AppliedValue) * travel);
        Rect2F rect = Rect2F.FromMinSize(new Vector2F(WidgetParts.PhysicalX(start, thumb, size.X, rtl), (size.Y - height) / 2), new Vector2F(thumb, height));
        return new Geometry(start, travel, rect);
    }

    private double Fraction(double value)
    {
        double span = range.Max - range.Min;
        return span > 0 ? (value - range.Min) / span : 0;
    }

    private double Coerce(double value)
    {
        double clamped = Math.Clamp(value, range.Min, range.Max);
        if (range.Step <= 0)
        {
            return clamped;
        }
        return Math.Min(range.Max, range.Min + Math.Round((clamped - range.Min) / range.Step, MidpointRounding.AwayFromZero) * range.Step);
    }

    // What one key or assistive step moves it by: its step, or a hundredth of a continuous range.
    private double KeyStep
    {
        get
        {
            return range.Step > 0 ? range.Step : (range.Max - range.Min) / 100;
        }
    }

    private double EffectivePageStep
    {
        get
        {
            return pageStep ?? Math.Max(KeyStep, (range.Max - range.Min) / 10);
        }
    }

    // A user change: always in range and on a step, and only a change (a drag within one step proposes nothing).
    private void Propose(double value)
    {
        double coerced = Coerce(value);
        if (coerced != Value.Value)
        {
            Value.Propose(coerced);
        }
    }

    // The value whose thumb centre sits at physical x `at` in the content box, with the thumb taken `grab` from its centre.
    private double ValueAt(float at, float grab, bool rtl)
    {
        Geometry geometry = Measure(EffectiveStyle, arranged, rtl);
        float logical = rtl ? arranged.X - at : at;
        float start = logical - grab - geometry.Thumb.Size.X / 2;
        double fraction = geometry.Travel > 0 ? Math.Clamp(start / geometry.Travel, 0, 1) : 0;
        return range.Min + fraction * (range.Max - range.Min);
    }

    private void Repaint()
    {
        Change("thumb", Invalidation.Paint, () => { });
    }

    private sealed class SliderBehavior : InputBehavior
    {
        private readonly LayoutSlider slider;
        // A press that hasn't become a drag yet (touch or pen within the slop), by pointer: where it went down, and its grab if it was on the thumb.
        private readonly Dictionary<Pointer, (Vector2F At, float? Grab)> pending = new Dictionary<Pointer, (Vector2F, float?)>();
        private Pointer? dragger;
        private float grab;

        public SliderBehavior(LayoutSlider slider)
        {
            this.slider = slider;
        }

        public PartHover Hover { get; } = new PartHover();

        public bool Dragging
        {
            get
            {
                return dragger != null;
            }
        }

        public override void Press(PointerPress press)
        {
            if (press.Button != MouseButton.Left || dragger != null)
            {
                return;
            }
            Vector2F at = press.LocalPosition - press.Node.ContentOrigin;
            float? onThumb = Grab(press.Node, at);
            if (press.Pointer.Kind == PointerKind.Mouse)
            {
                press.Claim();
                Start(press.Pointer, press.Node, at, onThumb);
                return;
            }
            pending[press.Pointer] = (at, onThumb);
            press.Track();
        }

        public override void Moved(PointerMotion motion)
        {
            if (motion.Node == null)
            {
                return;
            }
            Vector2F at = motion.LocalPosition - motion.Node.ContentOrigin;
            if (!motion.Interaction)
            {
                Rehover(motion.Node, () => Hover.Moved(motion.Pointer, at));
                return;
            }
            if (motion.Pointer == dragger)
            {
                slider.Propose(slider.ValueAt(at.X, grab, Rtl(motion.Node)));
                return;
            }
            // A second pointer's press waits out the first's drag rather than starting another.
            if (dragger == null && pending.TryGetValue(motion.Pointer, out (Vector2F At, float? Grab) press) && MathF.Abs(at.X - press.At.X) >= LayoutScroll.DragSlop)
            {
                pending.Remove(motion.Pointer);
                motion.Claim();
                Start(motion.Pointer, motion.Node, press.At, press.Grab);
                // The move that passed the slop drags it too.
                slider.Propose(slider.ValueAt(at.X, grab, Rtl(motion.Node)));
            }
        }

        public override void ButtonChanged(PointerButtonChange change)
        {
            // Another button during a drag calls it off.
            if (change.Pointer == dragger && change.Pressed)
            {
                End(false);
            }
        }

        public override void Ended(PointerEnd end)
        {
            pending.Remove(end.Pointer);
            if (end.Pointer == dragger)
            {
                End(end.Reason == PointerEndReason.Released);
            }
        }

        public override void Entered(Pointer pointer)
        {
            Hover.Entered(pointer);
        }

        public override void Left(Pointer pointer)
        {
            if (slider.Owner is Node node)
            {
                Rehover(node, () => Hover.Left(pointer));
            }
        }

        public override void Navigate(NavInput nav)
        {
            if (nav.Action != NavAction.Left && nav.Action != NavAction.Right)
            {
                return;
            }
            nav.Use();
            if (nav.Phase == NavPhase.Released)
            {
                return;
            }
            int forward = Rtl(nav.Node) ? -1 : 1;
            int step = nav.Action == NavAction.Right ? forward : -forward;
            slider.Propose(slider.AppliedValue + step * slider.KeyStep);
        }

        public override void Key(KeyInput key)
        {
            double? to = key.Key.Code switch
            {
                KeyCode.Home => slider.range.Min,
                KeyCode.End => slider.range.Max,
                KeyCode.PageUp => slider.AppliedValue + slider.EffectivePageStep,
                KeyCode.PageDown => slider.AppliedValue - slider.EffectivePageStep,
                _ => null,
            };
            if (to == null || key.Key.Modifiers != KeyModifiers.None)
            {
                return;
            }
            key.Use();
            if (key.Key.Pressed)
            {
                slider.Propose(to.Value);
            }
        }

        public override void Assist(SemanticRequest request)
        {
            switch (request.Action)
            {
                case SemanticAction.SetValue:
                    slider.Propose(request.Number);
                    request.Use();
                    break;
                case SemanticAction.Increment:
                    slider.Propose(slider.AppliedValue + slider.KeyStep);
                    request.Use();
                    break;
                case SemanticAction.Decrement:
                    slider.Propose(slider.AppliedValue - slider.KeyStep);
                    request.Use();
                    break;
            }
        }

        // Where on the thumb a press at `at` took it, from its centre; null off the thumb.
        private float? Grab(Node node, Vector2F at)
        {
            Rect2F thumb = slider.Measure(slider.EffectiveStyle, slider.arranged, Rtl(node)).Thumb;
            if (at.X < thumb.Min.X || at.X >= thumb.Max.X || at.Y < thumb.Min.Y || at.Y >= thumb.Max.Y)
            {
                return null;
            }
            float centre = (thumb.Min.X + thumb.Max.X) / 2;
            return Rtl(node) ? centre - at.X : at.X - centre;
        }

        // A drag begins: the thumb keeps where it was taken, or jumps to a press on the track.
        private void Start(Pointer pointer, Node node, Vector2F at, float? onThumb)
        {
            dragger = pointer;
            grab = onThumb ?? 0;
            slider.Value.Begin();
            slider.Repaint();
            if (onThumb == null)
            {
                slider.Propose(slider.ValueAt(at.X, 0, Rtl(node)));
            }
        }

        private void End(bool keep)
        {
            dragger = null;
            if (keep)
            {
                slider.Value.Commit();
            }
            else
            {
                slider.Value.Cancel();
            }
            slider.Repaint();
        }

        // Runs a hover change, repainting if it moved the thumb in or out of hover.
        private void Rehover(Node node, Action change)
        {
            Rect2F thumb = slider.Measure(slider.EffectiveStyle, slider.arranged, Rtl(node)).Thumb;
            bool before = Hover.Over(thumb);
            change();
            if (Hover.Over(thumb) != before)
            {
                slider.Repaint();
            }
        }

        private static bool Rtl(Node node)
        {
            return node.EffectiveDirection == Direction.Rtl;
        }
    }
}

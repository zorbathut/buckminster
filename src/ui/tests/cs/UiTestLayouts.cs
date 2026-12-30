using System;
using System.Collections.Generic;
using Buckminster.Ui;

namespace Buckminster.Tests;

// Test-only leaves and probes for the layout tests. Names carry a Ui prefix: the wasm host compiles every module's tests into one assembly.

// Stands in for text: every character (spaces included) is 10 wide, lines are 20 tall, and words wrap greedily. Min width is the longest word, natural is one line, and the height at a width is its line count (min equals natural, as for real text).
internal sealed class UiMonoText : Layout
{
    public const float Advance = 10;
    public const float LineHeight = 20;
    private readonly string text;

    public UiMonoText(string text)
    {
        this.text = text;
    }

    public int WidthCalls { get; private set; }

    public int HeightCalls { get; private set; }

    public override Type? ParamsType
    {
        get
        {
            return null;
        }
    }

    public override Extent MeasureWidth(MeasureContext context)
    {
        WidthCalls++;
        float longest = 0;
        foreach (string word in Words())
        {
            longest = Math.Max(longest, word.Length * Advance);
        }
        return new Extent(longest, text.Length * Advance);
    }

    public override ExtentHeight MeasureHeight(MeasureContext context, float width)
    {
        HeightCalls++;
        float lines = Lines(width);
        return new ExtentHeight(lines * LineHeight, lines * LineHeight, 16);
    }

    public override void Arrange(ArrangeContext context, Vector2F size)
    {
    }

    public int Lines(float width)
    {
        string[] words = Words();
        if (words.Length == 0)
        {
            return 1;
        }
        int lines = 1;
        float used = words[0].Length * Advance;
        for (int i = 1; i < words.Length; i++)
        {
            float next = (words[i].Length + 1) * Advance;
            if (used + next > width)
            {
                lines++;
                used = words[i].Length * Advance;
            }
            else
            {
                used += next;
            }
        }
        return lines;
    }

    private string[] Words()
    {
        return text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }
}

// A leaf with fixed extents whose height doesn't depend on its width; counts its calls.
internal sealed class UiBox : Layout
{
    private Extent width;
    private ExtentHeight height;

    public UiBox(float minWidth, float naturalWidth, float minHeight, float naturalHeight)
    {
        width = new Extent(minWidth, naturalWidth);
        height = new ExtentHeight(minHeight, naturalHeight, null);
    }

    public int Calls { get; private set; }

    public int ArrangeCalls { get; private set; }

    // Declares it measures without children, as leaves like LayoutImage do.
    public bool Leaf { get; init; }

    public override bool MeasuresWithoutChildren
    {
        get
        {
            return Leaf;
        }
    }

    public Extent WidthExtent
    {
        get
        {
            return width;
        }
        set
        {
            Set(ref width, value, Invalidation.Measure, nameof(WidthExtent));
        }
    }

    public override Type? ParamsType
    {
        get
        {
            return null;
        }
    }

    public override Extent MeasureWidth(MeasureContext context)
    {
        Calls++;
        return width;
    }

    public override ExtentHeight MeasureHeight(MeasureContext context, float width)
    {
        Calls++;
        return height;
    }

    public override void Arrange(ArrangeContext context, Vector2F size)
    {
        ArrangeCalls++;
    }
}

// Runs arbitrary code in each phase, for the scope-rule tests; places every child at the full content size.
internal sealed class UiProbeLayout : Layout
{
    public Action<MeasureContext>? OnMeasure { get; set; }

    public Action<ArrangeContext>? OnArrange { get; set; }

    public bool PlaceChildren { get; set; } = true;

    public IReadOnlyList<Slot> SlotList { get; init; } = UiTest.ItemsOnly;

    // The parameters it reads, and whether it refuses every one it's shown.
    public Type? ParamsOf { get; init; }

    public bool RefuseParams { get; init; }

    protected internal override void ValidateChildParams(UiNode child, ILayoutParams parameters)
    {
        if (RefuseParams)
        {
            throw new InvalidOperationException($"UiProbeLayout refuses node {child.Id}'s parameters.");
        }
    }

    public override IReadOnlyList<Slot> Slots
    {
        get
        {
            return SlotList;
        }
    }

    public override Type? ParamsType
    {
        get
        {
            return ParamsOf;
        }
    }

    public override Extent MeasureWidth(MeasureContext context)
    {
        OnMeasure?.Invoke(context);
        return new Extent(10, 10);
    }

    public override ExtentHeight MeasureHeight(MeasureContext context, float width)
    {
        return new ExtentHeight(10, 10, null);
    }

    public override void Arrange(ArrangeContext context, Vector2F size)
    {
        OnArrange?.Invoke(context);
        if (PlaceChildren)
        {
            foreach (Slot slot in SlotList)
            {
                LayoutChildren children = context.Children(slot);
                for (int i = 0; i < children.Count; i++)
                {
                    children[i].Place(0, 0, size.X, size.Y);
                }
            }
        }
    }
}

// A virtualized list probe: rows of fixed height realized only while visible at Offset, keyed by row index, and released when they scroll away.
internal sealed class UiVirtualList : Layout
{
    public const float RowHeight = 20;
    private readonly Dictionary<int, UiNode> realized = new Dictionary<int, UiNode>();
    private float offset;

    public UiVirtualList(int count)
    {
        Count = count;
    }

    public int Count { get; }

    public int Created { get; private set; }

    public IReadOnlyCollection<int> RealizedRows
    {
        get
        {
            return realized.Keys;
        }
    }

    public float Offset
    {
        get
        {
            return offset;
        }
        set
        {
            Set(ref offset, value, Invalidation.Arrange, nameof(Offset));
        }
    }

    public override IReadOnlyList<Slot> Slots
    {
        get
        {
            return UiTest.ItemsOnly;
        }
    }

    public override Type? ParamsType
    {
        get
        {
            return null;
        }
    }

    public override Extent MeasureWidth(MeasureContext context)
    {
        return new Extent(0, 100);
    }

    public override ExtentHeight MeasureHeight(MeasureContext context, float width)
    {
        return new ExtentHeight(0, Count * RowHeight, null);
    }

    public override void Arrange(ArrangeContext context, Vector2F size)
    {
        int first = Math.Max(0, (int)MathF.Floor(offset / RowHeight));
        int last = Math.Min(Count - 1, (int)MathF.Floor((offset + size.Y) / RowHeight));
        foreach (int row in new List<int>(realized.Keys))
        {
            if (row < first || row > last)
            {
                context.Release(realized[row]);
                realized.Remove(row);
            }
        }
        for (int row = first; row <= last; row++)
        {
            if (!realized.ContainsKey(row))
            {
                UiNode node = new UiNode();
                context.Realize(Slot.Children, node);
                // A fresh row may be configured freely during this arrange.
                node.Layout = new UiBox(0, 100, RowHeight, RowHeight);
                node.Width = SizeSpec.Grow(1);
                realized[row] = node;
                Created++;
            }
        }
        for (int i = 0; i < context.Children(Slot.Children).Count; i++)
        {
            LayoutChild child = context.Children(Slot.Children)[i];
            int row = RowOf(child);
            if (row < 0)
            {
                child.Skip();
                continue;
            }
            child.Place(0, row * RowHeight - offset, size.X, RowHeight);
        }
    }

    public UiNode? NodeFor(int row)
    {
        realized.TryGetValue(row, out UiNode? node);
        return node;
    }

    private int RowOf(LayoutChild child)
    {
        foreach (KeyValuePair<int, UiNode> entry in realized)
        {
            if (child.Is(entry.Value))
            {
                return entry.Key;
            }
        }
        return -1;
    }
}

// Reports an inherited value as its width, to test measure-class inheritance; counts its measures.
internal sealed class UiInheritReader : Layout
{
    private readonly InheritedProperty<float> property;

    public UiInheritReader(InheritedProperty<float> property)
    {
        this.property = property;
    }

    public int Calls { get; private set; }

    public override Type? ParamsType
    {
        get
        {
            return null;
        }
    }

    public override Extent MeasureWidth(MeasureContext context)
    {
        Calls++;
        float value = context.GetInherited(property);
        return new Extent(value, value);
    }

    public override ExtentHeight MeasureHeight(MeasureContext context, float width)
    {
        return new ExtentHeight(10, 10, null);
    }

    public override void Arrange(ArrangeContext context, Vector2F size)
    {
    }
}

// Counts the paints of every painter or layout sharing it.
internal sealed class UiPaintCounter
{
    public int Paints { get; set; }
}

// A box painter that counts its paints; equal when its colour and counter are, so setting an equal one is a no-op.
internal sealed record class UiCountingPainter(UiPaintCounter Counter, Color Fill) : Painter
{
    public override void Paint(PaintContext context, Vector2F size)
    {
        Counter.Paints++;
        context.Box(new Rect2F(Vector2F.Zero, size), Fill, 0, 0, Fill);
    }
}

// A fixed-extent leaf that paints a box over its content and counts measures, arranges and paints; OnPaint runs arbitrary code first, for the scope tests. Shade is a paint-class property.
internal sealed class UiPaintProbe : Layout
{
    private readonly Extent width;
    private readonly ExtentHeight height;
    private float shade;

    public UiPaintProbe(float width, float height)
    {
        this.width = new Extent(width, width);
        this.height = new ExtentHeight(height, height, null);
    }

    public Action<PaintContext>? OnPaint { get; set; }

    // Read by Arrange without invalidating anything, so a test can make the layout fail or recover without touching the node.
    public bool ThrowInArrange { get; set; }

    public int Measures { get; private set; }

    public int Arranges { get; private set; }

    public int Paints { get; private set; }

    public float Shade
    {
        get
        {
            return shade;
        }
        set
        {
            Set(ref shade, value, Invalidation.Paint, nameof(Shade));
        }
    }

    public override IReadOnlyList<Slot> Slots
    {
        get
        {
            return UiTest.ItemsOnly;
        }
    }

    public override Type? ParamsType
    {
        get
        {
            return null;
        }
    }

    public override Extent MeasureWidth(MeasureContext context)
    {
        Measures++;
        return width;
    }

    public override ExtentHeight MeasureHeight(MeasureContext context, float width)
    {
        Measures++;
        return height;
    }

    public override void Arrange(ArrangeContext context, Vector2F size)
    {
        Arranges++;
        if (ThrowInArrange)
        {
            throw new InvalidOperationException("UiPaintProbe told to throw");
        }
        for (int index = 0; index < context.Children(Slot.Children).Count; index++)
        {
            context.Children(Slot.Children)[index].Skip();
        }
    }

    public override void Paint(PaintContext context, Vector2F size)
    {
        Paints++;
        OnPaint?.Invoke(context);
        context.Box(new Rect2F(Vector2F.Zero, size), Color.Linear(shade, shade, shade, 1), 0, 0, Color.Black);
    }
}

internal static class UiTest
{
    // The slot list of a test layout that places a list of children.
    public static IReadOnlyList<Slot> ItemsOnly { get; } = new[] { Slot.Children };

    public static UiRoot Root(float width, float height)
    {
        return new UiRoot(new Vector2F(width, height), 1, null, new Theme());
    }

    // A layer whose root is a stack along `axis`.
    public static UiNode Layer(UiRoot root, Axis axis)
    {
        Layer layer = root.AddLayer("main", new UiStack(axis));
        return layer.Root;
    }

    public static UiNode Leaf(UiRoot root, Layout layout)
    {
        UiNode node = new UiNode();
        node.Layout = layout;
        root.Join(node);
        return node;
    }

    public static UiNode Add(UiNode parent, Layout? layout)
    {
        UiNode node = new UiNode();
        node.Layout = layout;
        parent.Add(node);
        return node;
    }

    // The same for a kind, which is the node itself.
    public static T Leaf<T>(UiRoot root, T node) where T : UiNode
    {
        root.Join(node);
        return node;
    }

    public static T Add<T>(UiNode parent, T node) where T : UiNode
    {
        parent.Add(node);
        return node;
    }

    public static Rect2F R(float x, float y, float width, float height)
    {
        return Rect2F.FromMinSize(new Vector2F(x, y), new Vector2F(width, height));
    }
}

// Where a UiPlaceLayout puts a child: exactly this rectangle, in the parent's content box.
internal sealed record UiPlaceParams(Rect2F Rect) : ILayoutParams;

// Places each child exactly at its UiPlaceParams, so input tests can lay out overlapping and nested rectangles directly; its own size is the space it gets.
internal sealed class UiPlaceLayout : Layout
{
    public override IReadOnlyList<Slot> Slots
    {
        get
        {
            return UiTest.ItemsOnly;
        }
    }

    public override Type? ParamsType
    {
        get
        {
            return typeof(UiPlaceParams);
        }
    }

    public override Extent MeasureWidth(MeasureContext context)
    {
        return new Extent(0, 0);
    }

    public override ExtentHeight MeasureHeight(MeasureContext context, float width)
    {
        return new ExtentHeight(0, 0, null);
    }

    public override void Arrange(ArrangeContext context, Vector2F size)
    {
        for (int i = 0; i < context.Children(Slot.Children).Count; i++)
        {
            LayoutChild child = context.Children(Slot.Children)[i];
            Rect2F rect = child.Params<UiPlaceParams>().Rect;
            child.PlaceExact(rect.Min.X, rect.Min.Y, rect.Size.X, rect.Size.Y);
        }
    }
}

// Two slots: a single Lead and a list of Rest, laid in a row lead first, each child at its natural width and the row's height; Duplicate names its slots alike, to be refused.
internal sealed class UiTwoSlots : Layout
{
    public static Slot Lead { get; } = Slot.One("Lead");

    public static Slot Rest { get; } = Slot.Many("Rest");

    public bool Duplicate { get; init; }

    public override IReadOnlyList<Slot> Slots
    {
        get
        {
            return Duplicate ? new[] { Lead, Slot.Many("Lead") } : new[] { Lead, Rest };
        }
    }

    public override Type? ParamsType
    {
        get
        {
            return null;
        }
    }

    public override Extent MeasureWidth(MeasureContext context)
    {
        float natural = 0;
        foreach (Slot slot in Slots)
        {
            LayoutChildren children = context.Children(slot);
            for (int i = 0; i < children.Count; i++)
            {
                natural += children[i].MeasureWidth().Natural;
            }
        }
        return new Extent(natural, natural);
    }

    public override ExtentHeight MeasureHeight(MeasureContext context, float width)
    {
        return new ExtentHeight(10, 10, null);
    }

    public override void Arrange(ArrangeContext context, Vector2F size)
    {
        float inline = 0;
        foreach (Slot slot in Slots)
        {
            LayoutChildren children = context.Children(slot);
            for (int i = 0; i < children.Count; i++)
            {
                float width = children[i].MeasureWidth().Natural;
                children[i].Place(inline, 0, width, size.Y);
                inline += width;
            }
        }
    }
}

using System;
using System.Collections.Generic;

namespace Buckminster.Ui;

/// <summary>Where a child sits in a <see cref="UiGrid"/>: its first row and column, and how many of each it spans (at least 1).</summary>
public sealed record ParamsGrid : ILayoutParams
{
    /// <summary>A cell at <paramref name="row"/>, <paramref name="column"/> spanning <paramref name="rowSpan"/> rows and <paramref name="columnSpan"/> columns.</summary>
    public ParamsGrid(int row, int column, int rowSpan = 1, int columnSpan = 1)
    {
        if (row < 0 || column < 0)
        {
            throw new ArgumentOutOfRangeException(row < 0 ? nameof(row) : nameof(column), "Grid rows and columns start at 0.");
        }
        if (rowSpan < 1 || columnSpan < 1)
        {
            throw new ArgumentOutOfRangeException(rowSpan < 1 ? nameof(rowSpan) : nameof(columnSpan), "A grid span is at least 1.");
        }
        Row = row;
        Column = column;
        RowSpan = rowSpan;
        ColumnSpan = columnSpan;
    }

    /// <summary>The first row.</summary>
    public int Row { get; }

    /// <summary>The first column.</summary>
    public int Column { get; }

    /// <summary>The number of rows covered.</summary>
    public int RowSpan { get; }

    /// <summary>The number of columns covered.</summary>
    public int ColumnSpan { get; }
}

/// <summary>Lays children out in cells given by their <see cref="ParamsGrid"/>s. Columns are sized first, from the children's widths; rows then from the children's heights at their cells' widths. A track's rule is <see cref="SizeSpec.Fit"/> (by content), <see cref="SizeSpec.Fixed"/>, or <see cref="SizeSpec.Grow"/> (content, plus a weighted share of spare space). A child spanning several tracks spreads whatever its size exceeds the tracks' total over the non-fixed tracks it spans, equally.</summary>
public class UiGrid : UiNode
{
    private SizeSpec[] columns;
    private SizeSpec[] rows = Array.Empty<SizeSpec>();
    private float columnGap;
    private float rowGap;

    /// <summary>A grid with one column per entry of <paramref name="columns"/>.</summary>
    public UiGrid(IReadOnlyList<SizeSpec> columns)
    {
        this.columns = CopyTracks(columns, nameof(columns));
    }

    /// <summary>The column rules; children may not reach past the last column.</summary>
    public IReadOnlyList<SizeSpec> Columns
    {
        get
        {
            return columns;
        }
        set
        {
            // Compared before copying, so tracks re-asserted every frame allocate nothing; equal tracks were checked when set.
            ArgumentNullException.ThrowIfNull(value);
            if (SameTracks(value, columns))
            {
                return;
            }
            SizeSpec[] copy = CopyTracks(value, nameof(value));
            Set(ref columns, copy, Invalidation.Measure, nameof(Columns));
        }
    }

    /// <summary>Rules for the first rows; rows past the list, and all rows by default, are <see cref="SizeSpec.Fit"/>.</summary>
    public IReadOnlyList<SizeSpec> Rows
    {
        get
        {
            return rows;
        }
        set
        {
            // Compared before copying, so tracks re-asserted every frame allocate nothing; equal tracks were checked when set.
            ArgumentNullException.ThrowIfNull(value);
            if (SameTracks(value, rows))
            {
                return;
            }
            SizeSpec[] copy = CopyTracks(value, nameof(value));
            Set(ref rows, copy, Invalidation.Measure, nameof(Rows));
        }
    }

    /// <summary>The space between columns. Finite and non-negative.</summary>
    public float ColumnGap
    {
        get
        {
            return columnGap;
        }
        set
        {
            Set(ref columnGap, Lengths.Check(value, nameof(ColumnGap)), Invalidation.Measure, nameof(ColumnGap));
        }
    }

    /// <summary>The space between rows. Finite and non-negative.</summary>
    public float RowGap
    {
        get
        {
            return rowGap;
        }
        set
        {
            Set(ref rowGap, Lengths.Check(value, nameof(RowGap)), Invalidation.Measure, nameof(RowGap));
        }
    }

    /// <inheritdoc/>
    protected override Type? ParamsType
    {
        get
        {
            return typeof(ParamsGrid);
        }
    }

    /// <inheritdoc/>
    protected override void DeclareSlots(SlotDeclarations<UiNode> slots)
    {
        base.DeclareSlots(slots);
        slots.Declare<UiNode>(Slot.Children);
    }

    /// <inheritdoc/>
    protected override Extent MeasureWidth(MeasureContext context)
    {
        Track[] tracks = ColumnTracks(context.Children(Slot.Children));
        return Sum(tracks, columnGap);
    }

    /// <inheritdoc/>
    protected override ExtentHeight MeasureHeight(MeasureContext context, float width)
    {
        float[] columnSizes = Distribute(ColumnTracks(context.Children(Slot.Children)), width, columnGap);
        Track[] rowTracks = RowTracks(context.Children(Slot.Children), columnSizes);
        Extent sum = Sum(rowTracks, rowGap);
        return new ExtentHeight(sum.Min, sum.Natural, null);
    }

    /// <inheritdoc/>
    protected override void Arrange(ArrangeContext context, Vector2F size)
    {
        float[] columnSizes = Distribute(ColumnTracks(context.Children(Slot.Children)), size.X, columnGap);
        float[] rowSizes = Distribute(RowTracks(context.Children(Slot.Children), columnSizes), size.Y, rowGap);
        LayoutChildren children = context.Children(Slot.Children);
        for (int i = 0; i < children.Count; i++)
        {
            LayoutChild child = children[i];
            ParamsGrid cell = child.Params<ParamsGrid>();
            child.Place(Start(columnSizes, cell.Column, columnGap), Start(rowSizes, cell.Row, rowGap), Span(columnSizes, cell.Column, cell.ColumnSpan, columnGap), Span(rowSizes, cell.Row, cell.RowSpan, rowGap));
        }
    }

    private struct Track
    {
        public SizeSpec Spec;
        public float Min;
        public float Natural;
    }

    private Track[] ColumnTracks(LayoutChildren children)
    {
        Track[] tracks = NewTracks(columns, columns.Length);
        List<(ParamsGrid Cell, Extent Extent)> spanning = new List<(ParamsGrid, Extent)>();
        for (int i = 0; i < children.Count; i++)
        {
            LayoutChild item = children[i];
            ParamsGrid cell = item.Params<ParamsGrid>();
            if (cell.Column + cell.ColumnSpan > columns.Length)
            {
                throw new InvalidOperationException($"child {item.Id} spans columns {cell.Column}..{cell.Column + cell.ColumnSpan - 1}, but the grid has {columns.Length}.");
            }
            Extent extent = item.MeasureWidth();
            if (cell.ColumnSpan == 1)
            {
                Absorb(ref tracks[cell.Column], extent.Min, extent.Natural);
            }
            else
            {
                spanning.Add((cell, extent));
            }
        }
        foreach ((ParamsGrid cell, Extent extent) in spanning)
        {
            Spread(tracks, cell.Column, cell.ColumnSpan, extent.Min, extent.Natural, columnGap);
        }
        return tracks;
    }

    private Track[] RowTracks(LayoutChildren children, float[] columnSizes)
    {
        int rowCount = rows.Length;
        for (int i = 0; i < children.Count; i++)
        {
            ParamsGrid cell = children[i].Params<ParamsGrid>();
            rowCount = Math.Max(rowCount, cell.Row + cell.RowSpan);
        }
        Track[] tracks = NewTracks(rows, rowCount);
        List<(ParamsGrid Cell, ExtentHeight Extent)> spanning = new List<(ParamsGrid, ExtentHeight)>();
        for (int i = 0; i < children.Count; i++)
        {
            LayoutChild item = children[i];
            ParamsGrid cell = item.Params<ParamsGrid>();
            float cellWidth = Span(columnSizes, cell.Column, cell.ColumnSpan, columnGap);
            ExtentHeight extent = item.MeasureHeight(item.WidthIn(cellWidth));
            if (cell.RowSpan == 1)
            {
                Absorb(ref tracks[cell.Row], extent.Min, extent.Natural);
            }
            else
            {
                spanning.Add((cell, extent));
            }
        }
        foreach ((ParamsGrid cell, ExtentHeight extent) in spanning)
        {
            Spread(tracks, cell.Row, cell.RowSpan, extent.Min, extent.Natural, rowGap);
        }
        return tracks;
    }

    private static Track[] NewTracks(SizeSpec[] specs, int count)
    {
        Track[] tracks = new Track[count];
        for (int i = 0; i < count; i++)
        {
            SizeSpec spec = i < specs.Length ? specs[i] : SizeSpec.Fit;
            tracks[i].Spec = spec;
            if (spec.Kind == SizeKind.Fixed)
            {
                tracks[i].Min = spec.Value;
                tracks[i].Natural = spec.Value;
            }
        }
        return tracks;
    }

    private static void Absorb(ref Track track, float min, float natural)
    {
        if (track.Spec.Kind == SizeKind.Fixed)
        {
            return;
        }
        track.Min = Math.Max(track.Min, min);
        track.Natural = Math.Max(track.Natural, Math.Max(natural, track.Min));
    }

    // A spanning child's excess over its tracks' total goes equally to the non-fixed tracks it covers.
    private static void Spread(Track[] tracks, int first, int span, float min, float natural, float gap)
    {
        int flexible = 0;
        float haveMin = gap * (span - 1);
        float haveNatural = gap * (span - 1);
        for (int i = first; i < first + span; i++)
        {
            haveMin += tracks[i].Min;
            haveNatural += tracks[i].Natural;
            if (tracks[i].Spec.Kind != SizeKind.Fixed)
            {
                flexible++;
            }
        }
        if (flexible == 0)
        {
            return;
        }
        float extraMin = Math.Max(0, min - haveMin) / flexible;
        float extraNatural = Math.Max(0, natural - haveNatural) / flexible;
        for (int i = first; i < first + span; i++)
        {
            if (tracks[i].Spec.Kind != SizeKind.Fixed)
            {
                tracks[i].Min += extraMin;
                tracks[i].Natural = Math.Max(tracks[i].Natural + extraNatural, tracks[i].Min);
            }
        }
    }

    private static Extent Sum(Track[] tracks, float gap)
    {
        float min = 0;
        float natural = 0;
        foreach (Track track in tracks)
        {
            min += track.Min;
            natural += track.Natural;
        }
        float gaps = tracks.Length > 1 ? gap * (tracks.Length - 1) : 0;
        return new Extent(min + gaps, natural + gaps);
    }

    private static float[] Distribute(Track[] tracks, float available, float gap)
    {
        DistributionItem[] items = new DistributionItem[tracks.Length];
        for (int i = 0; i < tracks.Length; i++)
        {
            SizeSpec spec = tracks[i].Spec;
            float max = spec.Kind == SizeKind.Fixed ? spec.Value : float.PositiveInfinity;
            float grow = spec.Kind == SizeKind.Grow ? spec.Value : 0;
            items[i] = new DistributionItem(tracks[i].Min, tracks[i].Natural, max, grow);
        }
        float[] sizes = new float[tracks.Length];
        float gaps = tracks.Length > 1 ? gap * (tracks.Length - 1) : 0;
        Ui.Distribution.Distribute(items, available - gaps, sizes);
        return sizes;
    }

    private static float Start(float[] sizes, int index, float gap)
    {
        float start = 0;
        for (int i = 0; i < index; i++)
        {
            start += sizes[i] + gap;
        }
        return start;
    }

    private static float Span(float[] sizes, int first, int span, float gap)
    {
        float total = gap * (span - 1);
        for (int i = first; i < first + span; i++)
        {
            total += sizes[i];
        }
        return total;
    }

    private static bool SameTracks(IReadOnlyList<SizeSpec> tracks, SizeSpec[] current)
    {
        if (tracks.Count != current.Length)
        {
            return false;
        }
        for (int i = 0; i < current.Length; i++)
        {
            if (tracks[i] != current[i])
            {
                return false;
            }
        }
        return true;
    }

    private static SizeSpec[] CopyTracks(IReadOnlyList<SizeSpec> tracks, string name)
    {
        ArgumentNullException.ThrowIfNull(tracks, name);
        SizeSpec[] copy = new SizeSpec[tracks.Count];
        for (int i = 0; i < tracks.Count; i++)
        {
            copy[i] = tracks[i];
        }
        return copy;
    }
}

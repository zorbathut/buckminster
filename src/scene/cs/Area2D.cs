using System;

namespace Buckminster.Scene;

/// <summary>A region that reports overlaps: an axis-aligned rectangle in its own space, which its tree checks against every other area's after each tick (the Areas phase), emitting <see cref="Entered"/> and <see cref="Exited"/> on both areas of a pair. Its global transform may scale, flip and translate it, but not rotate or skew it: the Areas phase refuses one that does. Rectangles are half-open, so areas that only touch don't overlap.</summary>
public class Area2D : Node2D
{
    /// <summary>Emitted when another area starts overlapping this one, with that area.</summary>
    public static readonly Signal<Area2D> Entered = new Signal<Area2D>("Area2D.Entered");

    /// <summary>Emitted when another area stops overlapping this one, with that area. Not emitted when either is destroyed.</summary>
    public static readonly Signal<Area2D> Exited = new Signal<Area2D>("Area2D.Exited");

    private float rectMinX;
    private float rectMinY;
    private float rectMaxX;
    private float rectMaxY;

    /// <summary>The region in the area's own space; empty by default, which overlaps nothing.</summary>
    /// <exception cref="ArgumentException">The rect's min exceeds its max on an axis.</exception>
    public Rect2F Rect
    {
        get
        {
            return new Rect2F(new Vector2F(rectMinX, rectMinY), new Vector2F(rectMaxX, rectMaxY));
        }
        set
        {
            if (!(value.Min.X <= value.Max.X && value.Min.Y <= value.Max.Y))
            {
                throw new ArgumentException($"{Describe()}'s rect {value.Min}..{value.Max} is inverted: its min must not exceed its max", nameof(value));
            }
            rectMinX = value.Min.X;
            rectMinY = value.Min.Y;
            rectMaxX = value.Max.X;
            rectMaxY = value.Max.Y;
        }
    }

    protected override void RecordState(Dec.Recorder recorder)
    {
        base.RecordState(recorder);
        SceneRecording.CheckFinite(recorder, rectMinX, $"{Describe()}'s rect");
        SceneRecording.CheckFinite(recorder, rectMinY, $"{Describe()}'s rect");
        SceneRecording.CheckFinite(recorder, rectMaxX, $"{Describe()}'s rect");
        SceneRecording.CheckFinite(recorder, rectMaxY, $"{Describe()}'s rect");
        recorder.Record(ref rectMinX, "rectMinX");
        recorder.Record(ref rectMinY, "rectMinY");
        recorder.Record(ref rectMaxX, "rectMaxX");
        recorder.Record(ref rectMaxY, "rectMaxY");
    }

    // The rect in the tree's space.
    internal Rect2F GlobalRect()
    {
        Transform2F global = GlobalTransform;
        if (global.X.Y != 0 || global.Y.X != 0)
        {
            throw new InvalidOperationException($"{Describe()} is rotated or skewed in the tree's space, and an area's rect must stay axis-aligned there: any rotation is refused, a half turn or ancestors' rotations cancelling out included (flip with a negative scale instead)");
        }
        Vector2F a = global.Apply(Rect.Min);
        Vector2F b = global.Apply(Rect.Max);
        return new Rect2F(new Vector2F(MathF.Min(a.X, b.X), MathF.Min(a.Y, b.Y)), new Vector2F(MathF.Max(a.X, b.X), MathF.Max(a.Y, b.Y)));
    }

    // Half-open: shared edges don't overlap, and an empty rect overlaps nothing.
    internal static bool Overlap(Rect2F a, Rect2F b)
    {
        return a.Min.X < b.Max.X && b.Min.X < a.Max.X && a.Min.Y < b.Max.Y && b.Min.Y < a.Max.Y && a.Min.X < a.Max.X && a.Min.Y < a.Max.Y && b.Min.X < b.Max.X && b.Min.Y < b.Max.Y;
    }
}

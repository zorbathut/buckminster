using System.Numerics;

namespace Buckminster.Ui;

/// <summary>An axis-aligned rectangle in logical UI units: <see cref="Position"/> is its top-left corner, <see cref="Size"/> its extent.</summary>
public readonly record struct Rect(Vector2 Position, Vector2 Size)
{
    /// <summary>The x coordinate of the left edge.</summary>
    public float Left
    {
        get
        {
            return Position.X;
        }
    }

    /// <summary>The y coordinate of the top edge.</summary>
    public float Top
    {
        get
        {
            return Position.Y;
        }
    }

    /// <summary>The x coordinate of the right edge.</summary>
    public float Right
    {
        get
        {
            return Position.X + Size.X;
        }
    }

    /// <summary>The y coordinate of the bottom edge.</summary>
    public float Bottom
    {
        get
        {
            return Position.Y + Size.Y;
        }
    }
}

/// <summary>Space on each side of a box, in logical UI units. Start and End are the inline edges, which are left and right in left-to-right content and swap in right-to-left content.</summary>
public readonly record struct Thickness(float Start, float Top, float End, float Bottom)
{
    /// <summary>Start plus End.</summary>
    public float Inline
    {
        get
        {
            return Start + End;
        }
    }

    /// <summary>Top plus Bottom.</summary>
    public float Block
    {
        get
        {
            return Top + Bottom;
        }
    }
}

/// <summary>A layout axis.</summary>
public enum Axis
{
    /// <summary>The horizontal axis.</summary>
    Horizontal,
    /// <summary>The vertical axis.</summary>
    Vertical,
}

/// <summary>Where a node sits within the slot its parent gives it, on one axis. Inline alignment is logical: Start is the left in left-to-right content and the right in right-to-left content.</summary>
public enum Align
{
    /// <summary>At the slot's start.</summary>
    Start,
    /// <summary>Centered in the slot.</summary>
    Center,
    /// <summary>At the slot's end.</summary>
    End,
}

/// <summary>The inline direction of a node's content. Inherited down the tree; the root's default is left to right.</summary>
public enum Direction
{
    /// <summary>Takes the parent's direction.</summary>
    Inherit,
    /// <summary>Left to right.</summary>
    Ltr,
    /// <summary>Right to left: layouts' logical coordinates are mirrored.</summary>
    Rtl,
}

/// <summary>What a change to a property makes stale. Each class includes the ones before it: a change that affects placement also repaints.</summary>
public enum Invalidation
{
    /// <summary>Nothing.</summary>
    None,
    /// <summary>How the node paints, but not where anything is.</summary>
    Paint,
    /// <summary>Where children are placed, but no node's size.</summary>
    Arrange,
    /// <summary>Measured sizes, and so placement too.</summary>
    Measure,
}

// The one check for authored lengths (gaps, thicknesses): finite and non-negative.
internal static class Lengths
{
    // Slack for fit decisions taken at a measured size: a sum measured in one order and refitted in another, or padding added and taken off again, can differ in the last float bit, which must not wrap a line or show a scrollbar. Far below a pixel.
    internal const float FitSlack = 0.01f;

    internal static float Check(float value, string name)
    {
        if (!float.IsFinite(value) || value < 0)
        {
            throw new System.ArgumentOutOfRangeException(name, value, $"{name} must be finite and non-negative.");
        }
        return value;
    }
}

using System;

namespace Buckminster;

/// <summary>How far in from each edge of a window or surface something reaches, in whole pixels, never negative: a safe area is what lies inside all four.</summary>
public readonly record struct Insets
{
    public int Left { get; }
    public int Top { get; }
    public int Right { get; }
    public int Bottom { get; }

    /// <exception cref="ArgumentOutOfRangeException">A negative inset.</exception>
    public Insets(int left, int top, int right, int bottom)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(left);
        ArgumentOutOfRangeException.ThrowIfNegative(top);
        ArgumentOutOfRangeException.ThrowIfNegative(right);
        ArgumentOutOfRangeException.ThrowIfNegative(bottom);
        Left = left;
        Top = top;
        Right = right;
        Bottom = bottom;
    }
}

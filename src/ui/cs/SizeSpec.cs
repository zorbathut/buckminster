using System;

namespace Buckminster.Ui;

/// <summary>How a node's size on one axis is chosen.</summary>
public enum SizeKind
{
    /// <summary>The node's content decides, within the space its parent gives it.</summary>
    Fit,
    /// <summary>A fixed size, padding included.</summary>
    Fixed,
    /// <summary>The node takes a weighted share of its parent's spare space along a distributing axis, and fills the space it is given on any other.</summary>
    Grow,
}

/// <summary>A node's size rule on one axis: <see cref="Fit"/>, <see cref="Fixed"/>(size) or <see cref="Grow"/>(weight).</summary>
public readonly record struct SizeSpec
{
    private SizeSpec(SizeKind kind, float value)
    {
        Kind = kind;
        Value = value;
    }

    /// <summary>The rule.</summary>
    public SizeKind Kind { get; }

    /// <summary>The size for Fixed, the weight for Grow, and 0 for Fit.</summary>
    public float Value { get; }

    /// <summary>Sized by content.</summary>
    public static SizeSpec Fit
    {
        get
        {
            return default;
        }
    }

    /// <summary>A fixed size in logical units, padding included. Must be finite and non-negative.</summary>
    public static SizeSpec Fixed(float size)
    {
        if (!float.IsFinite(size) || size < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(size), size, "A fixed size must be finite and non-negative.");
        }
        return new SizeSpec(SizeKind.Fixed, size);
    }

    /// <summary>A share of spare space in proportion to <paramref name="weight"/> among growing siblings. Must be finite and positive.</summary>
    public static SizeSpec Grow(float weight)
    {
        if (!float.IsFinite(weight) || weight <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(weight), weight, "A grow weight must be finite and positive.");
        }
        return new SizeSpec(SizeKind.Grow, weight);
    }

    /// <inheritdoc/>
    public override string ToString()
    {
        switch (Kind)
        {
            case SizeKind.Fit:
                return "Fit";
            case SizeKind.Fixed:
                return $"Fixed({Value})";
            case SizeKind.Grow:
                return $"Grow({Value})";
            default:
                throw new InvalidOperationException($"Unknown size kind {Kind}.");
        }
    }
}

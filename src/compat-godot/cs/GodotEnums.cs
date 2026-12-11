namespace Godot;

// Godot's generated bindings emit these from core/math/math_defs.h, so GodotSharp's sources (../vendor) use them without declaring them. Hand-written here with Godot's names, values and backing type (its bindings generator gives every global enum a long), which ported code may cast to and from integers.

/// <summary>A side of a rectangle (Godot's <c>Side</c>).</summary>
public enum Side : long
{
    /// <summary>The left side.</summary>
    Left = 0,

    /// <summary>The top side.</summary>
    Top = 1,

    /// <summary>The right side.</summary>
    Right = 2,

    /// <summary>The bottom side.</summary>
    Bottom = 3,
}

/// <summary>The order Euler angles are applied in (Godot's <c>EulerOrder</c>).</summary>
public enum EulerOrder : long
{
    /// <summary>X, then Y, then Z.</summary>
    Xyz = 0,

    /// <summary>X, then Z, then Y.</summary>
    Xzy = 1,

    /// <summary>Y, then X, then Z.</summary>
    Yxz = 2,

    /// <summary>Y, then Z, then X.</summary>
    Yzx = 3,

    /// <summary>Z, then X, then Y.</summary>
    Zxy = 4,

    /// <summary>Z, then Y, then X.</summary>
    Zyx = 5,
}

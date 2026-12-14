using System;

namespace Buckminster;

/// <summary>A 2D affine transform: the images of the unit axes and of the origin. Applying it to a point gives <c>X * p.X + Y * p.Y + Origin</c>.</summary>
public readonly record struct Transform2F
{
    /// <summary>A transform from its axes and origin.</summary>
    public Transform2F(Vector2F x, Vector2F y, Vector2F origin)
    {
        X = x;
        Y = y;
        Origin = origin;
    }

    /// <summary>Where the unit X axis goes.</summary>
    public Vector2F X { get; }

    /// <summary>Where the unit Y axis goes.</summary>
    public Vector2F Y { get; }

    /// <summary>Where the origin goes.</summary>
    public Vector2F Origin { get; }

    /// <summary>The transform that changes nothing.</summary>
    public static Transform2F Identity
    {
        get
        {
            return new Transform2F(Vector2F.UnitX, Vector2F.UnitY, Vector2F.Zero);
        }
    }

    /// <summary>Scales, then rotates by <paramref name="rotation"/> radians, then translates by <paramref name="position"/>.</summary>
    public static Transform2F FromParts(Vector2F position, float rotation, Vector2F scale)
    {
        float cos = MathF.Cos(rotation);
        float sin = MathF.Sin(rotation);
        return new Transform2F(new Vector2F(cos * scale.X, sin * scale.X), new Vector2F(-sin * scale.Y, cos * scale.Y), position);
    }

    /// <summary>Where the point <paramref name="point"/> goes.</summary>
    public Vector2F Apply(Vector2F point)
    {
        return X * point.X + Y * point.Y + Origin;
    }

    /// <summary>The transform applying <paramref name="inner"/> first, then <paramref name="outer"/>.</summary>
    public static Transform2F operator *(Transform2F outer, Transform2F inner)
    {
        return new Transform2F(outer.X * inner.X.X + outer.Y * inner.X.Y, outer.X * inner.Y.X + outer.Y * inner.Y.Y, outer.Apply(inner.Origin));
    }
}

namespace Buckminster.Compat;

// In this namespace a bare name Godot shares with Buckminster is Buckminster's, by the enclosing namespace, so Godot's types are spelled out.

/// <summary>Conversions between Godot's value types and Buckminster's, one per pair. Vectors and rects convert component by component, with no change of axes (no Y flip: Godot's 2D is Y-down, and so are the numbers after conversion). Colours name the space their numbers are in.</summary>
public static class GodotConversions
{
    /// <summary>The same components as a <see cref="Vector2F"/>.</summary>
    public static Vector2F ToBuckminster(this Godot.Vector2 vector)
    {
        return new Vector2F(vector.X, vector.Y);
    }

    /// <summary>The same components as a Godot <c>Vector2</c>.</summary>
    public static Godot.Vector2 ToGodot(this Vector2F vector)
    {
        return new Godot.Vector2(vector.X, vector.Y);
    }

    /// <summary>The same components as a <see cref="Vector3F"/>.</summary>
    public static Vector3F ToBuckminster(this Godot.Vector3 vector)
    {
        return new Vector3F(vector.X, vector.Y, vector.Z);
    }

    /// <summary>The same components as a Godot <c>Vector3</c>.</summary>
    public static Godot.Vector3 ToGodot(this Vector3F vector)
    {
        return new Godot.Vector3(vector.X, vector.Y, vector.Z);
    }

    /// <summary>The same components as a <see cref="Vector4F"/>.</summary>
    public static Vector4F ToBuckminster(this Godot.Vector4 vector)
    {
        return new Vector4F(vector.X, vector.Y, vector.Z, vector.W);
    }

    /// <summary>The same components as a Godot <c>Vector4</c>.</summary>
    public static Godot.Vector4 ToGodot(this Vector4F vector)
    {
        return new Godot.Vector4(vector.X, vector.Y, vector.Z, vector.W);
    }

    /// <summary>The same components as a Buckminster <see cref="Vector2I"/>.</summary>
    public static Vector2I ToBuckminster(this Godot.Vector2I vector)
    {
        return new Vector2I(vector.X, vector.Y);
    }

    /// <summary>The same components as a Godot <c>Vector2I</c>.</summary>
    public static Godot.Vector2I ToGodot(this Vector2I vector)
    {
        return new Godot.Vector2I(vector.X, vector.Y);
    }

    /// <summary>The same components as a Buckminster <see cref="Vector3I"/>.</summary>
    public static Vector3I ToBuckminster(this Godot.Vector3I vector)
    {
        return new Vector3I(vector.X, vector.Y, vector.Z);
    }

    /// <summary>The same components as a Godot <c>Vector3I</c>.</summary>
    public static Godot.Vector3I ToGodot(this Vector3I vector)
    {
        return new Godot.Vector3I(vector.X, vector.Y, vector.Z);
    }

    /// <summary>The same components as a Buckminster <see cref="Vector4I"/>.</summary>
    public static Vector4I ToBuckminster(this Godot.Vector4I vector)
    {
        return new Vector4I(vector.X, vector.Y, vector.Z, vector.W);
    }

    /// <summary>The same components as a Godot <c>Vector4I</c>.</summary>
    public static Godot.Vector4I ToGodot(this Vector4I vector)
    {
        return new Godot.Vector4I(vector.X, vector.Y, vector.Z, vector.W);
    }

    /// <summary>The same rect as a <see cref="Rect2F"/>: Min is the position and Max the position plus the size, rounded as Godot's <c>End</c> rounds it; both are half-open, so it covers the same points. A negative size gives an inverted rect.</summary>
    public static Rect2F ToBuckminster(this Godot.Rect2 rect)
    {
        return Rect2F.FromMinSize(rect.Position.ToBuckminster(), rect.Size.ToBuckminster());
    }

    /// <summary>The same rect as a Godot <c>Rect2</c>: the position is Min and the size Max minus Min, negative on an axis where the rect is inverted. In floats, the result's <c>End</c> (position plus size) can differ from Max in the last bit, since Max minus Min rounds.</summary>
    public static Godot.Rect2 ToGodot(this Rect2F rect)
    {
        return new Godot.Rect2(rect.Min.ToGodot(), rect.Size.ToGodot());
    }

    /// <summary>The same rect as a Buckminster <see cref="Rect2I"/>: Min is the position and Max the position plus the size (Godot's <c>End</c>); both are half-open, so it covers the same cells. A negative size gives an inverted rect.</summary>
    public static Rect2I ToBuckminster(this Godot.Rect2I rect)
    {
        return Rect2I.FromMinSize(rect.Position.ToBuckminster(), rect.Size.ToBuckminster());
    }

    /// <summary>The same rect as a Godot <c>Rect2I</c>: the position is Min and the size Max minus Min, negative on an axis where the rect is inverted.</summary>
    public static Godot.Rect2I ToGodot(this Rect2I rect)
    {
        return new Godot.Rect2I(rect.Min.ToGodot(), rect.Size.ToGodot());
    }

    /// <summary>A Godot colour whose channels are sRGB-encoded, as Godot's 2D colours, inspector colours and <c>Colors</c> are, as a linear <see cref="Color"/>. Decoded with Godot's own curve, which also takes channels above 1 (overbright modulates, which stay above 1) and below 0, which follow its linear segment rather than scRGB's mirrored extension of the curve; alpha is unchanged. Every channel must decode to a finite value.</summary>
    public static Color ToBuckminsterFromSrgb(this Godot.Color color)
    {
        Godot.Color linear = color.SrgbToLinear();
        return Color.Linear(linear.R, linear.G, linear.B, linear.A);
    }

    /// <summary>A Godot colour whose channels are already linear (Godot's HDR 2D and 3D lighting colours) as a <see cref="Color"/>, channel for channel. Every channel must be finite.</summary>
    public static Color ToBuckminsterFromLinear(this Godot.Color color)
    {
        return Color.Linear(color.R, color.G, color.B, color.A);
    }

    /// <summary>This colour as a Godot colour with sRGB-encoded channels, the inverse of <see cref="ToBuckminsterFromSrgb"/>, encoded with Godot's own curve, whose linear segment also takes channels below 0 (not scRGB's mirrored extension); alpha is unchanged.</summary>
    public static Godot.Color ToGodotSrgb(this Color color)
    {
        return new Godot.Color(color.R, color.G, color.B, color.A).LinearToSrgb();
    }

    /// <summary>This colour as a Godot colour with linear channels, channel for channel, the inverse of <see cref="ToBuckminsterFromLinear"/>.</summary>
    public static Godot.Color ToGodotLinear(this Color color)
    {
        return new Godot.Color(color.R, color.G, color.B, color.A);
    }
}

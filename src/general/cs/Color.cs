using System;
using System.Numerics;

namespace Buckminster;

/// <summary>A colour: linear RGBA on sRGB (Rec.709) primaries, as four finite floats. Values are unbounded in the scRGB convention: a channel above 1 is brighter than reference white (HDR), and a negative channel is a colour outside the sRGB gamut, so wide-gamut and HDR colours are exact; alpha is unbounded too, for data targets. Whether alpha is straight or premultiplied is up to the API taking the colour, which says which it expects; <see cref="Premultiply"/> converts. Build one with <see cref="Linear"/> or <see cref="FromSrgb(byte, byte, byte, byte)"/>, which say which space the numbers are in.</summary>
public readonly record struct Color
{
    private Color(float r, float g, float b, float a)
    {
        R = r;
        G = g;
        B = b;
        A = a;
    }

    /// <summary>Red, linear.</summary>
    public float R { get; }

    /// <summary>Green, linear.</summary>
    public float G { get; }

    /// <summary>Blue, linear.</summary>
    public float B { get; }

    /// <summary>Alpha: coverage from 0 to 1 for colour, anything for data.</summary>
    public float A { get; }

    /// <summary>Opaque black.</summary>
    public static Color Black
    {
        get
        {
            return new Color(0, 0, 0, 1);
        }
    }

    /// <summary>Opaque reference white.</summary>
    public static Color White
    {
        get
        {
            return new Color(1, 1, 1, 1);
        }
    }

    /// <summary>Fully transparent.</summary>
    public static Color Transparent
    {
        get
        {
            return new Color(0, 0, 0, 0);
        }
    }

    /// <summary>A colour from linear channels, unclamped: values above 1 and below 0 are kept (see the type). Every value must be finite.</summary>
    public static Color Linear(float r, float g, float b, float a)
    {
        CheckFinite(r, nameof(r));
        CheckFinite(g, nameof(g));
        CheckFinite(b, nameof(b));
        CheckFinite(a, nameof(a));
        return new Color(r, g, b, a);
    }

    /// <summary>A colour from 8-bit sRGB-encoded channels, as a colour picker or a hex code gives them; alpha is linear coverage, as in CSS.</summary>
    public static Color FromSrgb(byte r, byte g, byte b, byte a)
    {
        return new Color(SrgbToLinear(r / 255f), SrgbToLinear(g / 255f), SrgbToLinear(b / 255f), a / 255f);
    }

    /// <summary>A colour from a hex code 0xRRGGBBAA of sRGB-encoded channels.</summary>
    public static Color FromSrgb(uint rgba)
    {
        return FromSrgb((byte)(rgba >> 24), (byte)(rgba >> 16), (byte)(rgba >> 8), (byte)rgba);
    }

    /// <summary>This colour with its channels multiplied by its alpha, (R·A, G·A, B·A, A), unclamped: the form the engine's own GPU data takes. Nothing records that it was applied, so apply it once.</summary>
    public Color Premultiply()
    {
        // Through Linear, so a product that overflows to infinity is refused rather than kept.
        return Linear(R * A, G * A, B * A, A);
    }

    /// <summary>The channels as a vector (R, G, B, A), for APIs that take colours as vectors, such as shader-set parameters.</summary>
    public Vector4 ToVector4()
    {
        return new Vector4(R, G, B, A);
    }

    /// <summary>This colour with alpha <paramref name="a"/>, which must be finite.</summary>
    public Color WithAlpha(float a)
    {
        return Linear(R, G, B, a);
    }

    private static void CheckUnit(float value, string name)
    {
        if (!(value >= 0 && value <= 1))
        {
            throw new ArgumentOutOfRangeException(name, value, "The sRGB transfer functions are defined from 0 to 1.");
        }
    }

    private static void CheckFinite(float channel, string name)
    {
        if (!float.IsFinite(channel))
        {
            throw new ArgumentOutOfRangeException(name, channel, "Colour channels must be finite.");
        }
    }

    /// <summary>The sRGB transfer function's decode (IEC 61966-2-1): an encoded channel to its linear value. Defined from 0 to 1 only (not the extended curve for scRGB values outside it); anything else is refused.</summary>
    public static float SrgbToLinear(float encoded)
    {
        CheckUnit(encoded, nameof(encoded));
        if (encoded <= 0.04045f)
        {
            return encoded / 12.92f;
        }
        return MathF.Pow((encoded + 0.055f) / 1.055f, 2.4f);
    }

    /// <summary>The sRGB transfer function's encode (IEC 61966-2-1): a linear channel to its encoded value. Defined from 0 to 1 only (not the extended curve for scRGB values outside it); anything else is refused.</summary>
    public static float LinearToSrgb(float linear)
    {
        CheckUnit(linear, nameof(linear));
        if (linear <= 0.0031308f)
        {
            return linear * 12.92f;
        }
        return 1.055f * MathF.Pow(linear, 1f / 2.4f) - 0.055f;
    }

    /// <inheritdoc/>
    public override string ToString()
    {
        return $"Color.Linear({R}, {G}, {B}, {A})";
    }
}

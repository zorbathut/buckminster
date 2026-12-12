using System;
using System.Runtime.InteropServices;

namespace Buckminster.Rhl;

/// <summary>Conversions of texel data on the CPU, before upload.</summary>
public static class Texels
{
    /// <summary>Premultiplies straight-alpha RGBA8 texels whose colour is sRGB-encoded (<see cref="Buckminster.Rll.RenderTextureFormat.Rgba8UnormSrgb"/>), in place, so they can be created as <see cref="TextureContents.ColorPremultiplied"/>. Each channel becomes the largest encoded byte whose linear value doesn't exceed the channel's linear value times alpha: multiplied in linear, not in the encoding, and rounded down so a premultiplied colour never exceeds its alpha.</summary>
    public static void PremultiplyRgba8Srgb(Span<byte> texels)
    {
        if (texels.Length % 4 != 0)
        {
            throw new ArgumentException($"RGBA8 texels come in fours, but {texels.Length} bytes were given", nameof(texels));
        }
        // Every byte's linear value, so a texel costs table lookups rather than transfer-function calls; built per call, since it is cheap beside any texture.
        Span<float> linear = stackalloc float[256];
        for (int value = 0; value < 256; value++)
        {
            linear[value] = Color.LinearFromSrgb(value / 255f);
        }
        for (int at = 0; at < texels.Length; at += 4)
        {
            byte alpha = texels[at + 3];
            if (alpha == 255)
            {
                continue;
            }
            float coverage = alpha / 255f;
            for (int channel = 0; channel < 3; channel++)
            {
                texels[at + channel] = LargestAtMost(linear, linear[texels[at + channel]] * coverage);
            }
        }
    }

    /// <summary>Premultiplies straight-alpha pixels whose colour is sRGB-encoded, in place, as the byte overload does: for an image decoded from a file, before it is created as <see cref="TextureContents.ColorPremultiplied"/>.</summary>
    public static void PremultiplyRgba8Srgb(Span<Rgba8> pixels)
    {
        PremultiplyRgba8Srgb(MemoryMarshal.AsBytes(pixels));
    }

    // The largest byte whose linear value is at most `target`; the table is increasing and starts at 0, so one always exists.
    private static byte LargestAtMost(ReadOnlySpan<float> linear, float target)
    {
        int low = 0;
        int high = 255;
        while (low < high)
        {
            int middle = (low + high + 1) / 2;
            if (linear[middle] <= target)
            {
                low = middle;
            }
            else
            {
                high = middle - 1;
            }
        }
        return (byte)low;
    }
}

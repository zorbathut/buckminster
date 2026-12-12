using System;
using System.Collections.Generic;
using Buckminster.Rhl;
using NUnit.Framework;

namespace Buckminster.Tests;

[TestFixture]
public class TexelsTests
{
    [Test]
    public void PremultiplyRgba8Srgb_LeavesOpaqueTexelsAndZeroesTransparentOnes()
    {
        byte[] texels = [200, 100, 50, 255, 200, 100, 50, 0];
        Texels.PremultiplyRgba8Srgb(texels);
        Assert.That(texels, Is.EqualTo(new byte[] { 200, 100, 50, 255, 0, 0, 0, 0 }));
    }

    // Multiplied in linear, not in the encoding: sRGB 255 at alpha 128 is linear 0.50196, which lies between bytes 187 (0.4969) and 188 (0.5029), so it rounds down to 187; a naive byte multiply would give 128.
    [Test]
    public void PremultiplyRgba8Srgb_MultipliesInLinear_RoundingDown()
    {
        byte[] texels = [255, 128, 0, 128];
        Texels.PremultiplyRgba8Srgb(texels);
        Assert.That(texels, Is.EqualTo(new byte[] { 187, 92, 0, 128 }));
    }

    // Over every channel and alpha: the result never exceeds the channel's linear value times alpha (so colour never exceeds alpha), and the next byte up would.
    [Test]
    public void PremultiplyRgba8Srgb_IsTheLargestByteAtOrBelowTheProduct()
    {
        List<string> failures = new List<string>();
        for (int channel = 0; channel < 256; channel++)
        {
            for (int alpha = 0; alpha < 255; alpha++)
            {
                byte[] texel = [(byte)channel, 0, 0, (byte)alpha];
                Texels.PremultiplyRgba8Srgb(texel);
                float target = Color.LinearFromSrgb(channel / 255f) * (alpha / 255f);
                bool atOrBelow = Color.LinearFromSrgb(texel[0] / 255f) <= target;
                bool largest = texel[0] == 255 || Color.LinearFromSrgb((texel[0] + 1) / 255f) > target;
                if (!atOrBelow || !largest)
                {
                    failures.Add($"({channel}, {alpha}) -> {texel[0]}");
                }
            }
        }
        Assert.That(failures, Is.Empty);
    }

    [Test]
    public void PremultiplyRgba8Srgb_RefusesAPartialTexel()
    {
        Assert.Throws<ArgumentException>(() => Texels.PremultiplyRgba8Srgb(new byte[6]));
    }
}

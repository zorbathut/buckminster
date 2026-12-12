using System;
using System.Numerics;
using NUnit.Framework;

namespace Buckminster.Tests;

[TestFixture]
public class ColorTests
{
    // Reference decodes of the sRGB transfer function (IEC 61966-2-1); the tolerance absorbs a float pow's last bit, which may differ between hosts.
    [TestCase((byte)0, 0.0f)]
    [TestCase((byte)10, 0.003035270f)]
    [TestCase((byte)11, 0.003346536f)]
    [TestCase((byte)128, 0.215860500f)]
    [TestCase((byte)188, 0.502886458f)]
    [TestCase((byte)255, 1.0f)]
    public void FromSrgb_DecodesTheTransferFunction(byte encoded, float linear)
    {
        Color color = Color.FromSrgb(encoded, encoded, encoded, 255);
        Assert.That(color.R, Is.EqualTo(linear).Within(1e-6f));
        Assert.That(color.G, Is.EqualTo(color.R));
        Assert.That(color.B, Is.EqualTo(color.R));
        Assert.That(color.A, Is.EqualTo(1.0f));
    }

    [Test]
    public void FromSrgb_HexIsRgbaOrderWithLinearAlpha()
    {
        Color color = Color.FromSrgb(0xFF000080);
        Assert.That(color, Is.EqualTo(Color.FromSrgb(255, 0, 0, 128)));
        Assert.That(color.R, Is.EqualTo(1.0f));
        Assert.That(color.G, Is.EqualTo(0.0f));
        Assert.That(color.A, Is.EqualTo(128 / 255f));
    }

    [Test]
    public void Linear_KeepsHdrAndOutOfGamutValues()
    {
        Color color = Color.Linear(4.5f, -0.25f, 1.0f, 0.5f);
        Assert.That(color.R, Is.EqualTo(4.5f));
        Assert.That(color.G, Is.EqualTo(-0.25f));
    }

    [Test]
    public void Linear_RefusesNonFiniteChannels()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Color.Linear(float.NaN, 0, 0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Color.Linear(0, float.PositiveInfinity, 0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Color.Linear(0, 0, float.NegativeInfinity, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Color.Linear(0, 0, 0, float.NaN));
    }

    // Alpha is data on data targets (a G-buffer's alpha of -1, say), so it is unbounded like the other channels.
    [Test]
    public void Linear_KeepsAlphaOutsideUnit()
    {
        Assert.That(Color.Linear(0, 0, 0, -1).A, Is.EqualTo(-1f));
        Assert.That(Color.Linear(0, 0, 0, 5).A, Is.EqualTo(5f));
    }

    [Test]
    public void Premultiply_ScalesColourByAlpha_KeepingHdrAndNegativeChannels()
    {
        Assert.That(Color.Linear(4f, -0.5f, 1f, 0.5f).Premultiply(), Is.EqualTo(Color.Linear(2f, -0.25f, 0.5f, 0.5f)));
    }

    [Test]
    public void Premultiply_RefusesAProductThatOverflows()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Color.Linear(3e38f, 0, 0, 3e38f).Premultiply());
    }

    [Test]
    public void TransferFunctions_RoundTripEveryByte()
    {
        for (int value = 0; value < 256; value++)
        {
            float encoded = value / 255f;
            Assert.That(MathF.Round(Color.SrgbFromLinear(Color.LinearFromSrgb(encoded)) * 255f), Is.EqualTo(value));
        }
    }
}

using System;
using NUnit.Framework;

namespace Buckminster.Tests;

[TestFixture]
public class ImageTests
{
    [Test]
    public void Construct_IsZeroed()
    {
        Image<Rgba8> image = new Image<Rgba8>(3, 2);
        Assert.That(image.Width, Is.EqualTo(3u));
        Assert.That(image.Height, Is.EqualTo(2u));
        Assert.That(image.Pixels.Length, Is.EqualTo(6));
        Assert.That(image.Pixels.ToArray(), Is.All.EqualTo(new Rgba8(0, 0, 0, 0)));
    }

    [Test]
    public void PixelSet_LandsRowMajorFromTopLeft()
    {
        Image<Rgba8> image = new Image<Rgba8>(3, 2);
        image.PixelSet(2, 1, new Rgba8(1, 2, 3, 4));
        Assert.That(image.PixelGet(2, 1), Is.EqualTo(new Rgba8(1, 2, 3, 4)));
        Assert.That(image.Pixels[1 * 3 + 2], Is.EqualTo(new Rgba8(1, 2, 3, 4)));
        Assert.That(image.PixelGet(1, 1), Is.EqualTo(new Rgba8(0, 0, 0, 0)));
    }

    [Test]
    public void Construct_FromPixels_Copies()
    {
        Rgba8[] source = { new Rgba8(1, 0, 0, 255), new Rgba8(0, 1, 0, 255) };
        Image<Rgba8> image = new Image<Rgba8>(2, 1, source);
        source[0] = new Rgba8(9, 9, 9, 9);
        Assert.That(image.PixelGet(0, 0), Is.EqualTo(new Rgba8(1, 0, 0, 255)));
        Assert.That(image.PixelGet(1, 0), Is.EqualTo(new Rgba8(0, 1, 0, 255)));
    }

    [Test]
    public void Construct_FromPixels_WrongCount_Throws()
    {
        Assert.Throws<ArgumentException>(() => new Image<Rgba8>(2, 2, new Rgba8[3]));
    }

    [TestCase(3u, 0u)]
    [TestCase(0u, 2u)]
    public void PixelGet_Outside_Throws(uint x, uint y)
    {
        Image<Rgba8> image = new Image<Rgba8>(3, 2);
        Assert.Throws<ArgumentOutOfRangeException>(() => image.PixelGet(x, y));
        Assert.Throws<ArgumentOutOfRangeException>(() => image.PixelSet(x, y, default));
    }

    [Test]
    public void Construct_TooManyPixels_Throws()
    {
        Assert.Throws<ArgumentException>(() => new Image<Rgba8>(uint.MaxValue, 2));
    }

    [Test]
    public void Rgba8_IsItsFourBytesInOrder()
    {
        Rgba8[] pixel = { new Rgba8(1, 2, 3, 4) };
        Assert.That(System.Runtime.InteropServices.MemoryMarshal.AsBytes(pixel.AsSpan()).ToArray(), Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
    }
}

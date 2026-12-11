using System;

namespace Buckminster;

/// <summary>A CPU image: <see cref="Width"/> by <see cref="Height"/> pixels of type <typeparamref name="TPixel"/> (such as <see cref="Rgba8"/>), stored as given and never converted. Plain managed data: it needs no engine and may be used from any thread, but writing it from two threads at once is the caller's to prevent.</summary>
public sealed class Image<TPixel> where TPixel : unmanaged
{
    private readonly TPixel[] pixels;

    /// <summary>The width in pixels.</summary>
    public uint Width { get; }

    /// <summary>The height in pixels.</summary>
    public uint Height { get; }

    /// <summary>Every pixel, rows top to bottom, each row left to right, tightly packed: the pixel at (x, y) is at <c>y * Width + x</c>.</summary>
    public Span<TPixel> Pixels
    {
        get { return pixels; }
    }

    /// <summary>An image whose pixels are all zero (for <see cref="Rgba8"/>, transparent black).</summary>
    public Image(uint width, uint height)
    {
        Width = width;
        Height = height;
        pixels = new TPixel[PixelCount(width, height)];
    }

    /// <summary>An image holding a copy of <paramref name="pixels"/>, laid out as <see cref="Pixels"/> is; it must hold exactly <paramref name="width"/> times <paramref name="height"/> pixels.</summary>
    public Image(uint width, uint height, ReadOnlySpan<TPixel> pixels)
    {
        int count = PixelCount(width, height);
        if (pixels.Length != count)
        {
            throw new ArgumentException($"a {width}x{height} image has {count} pixels, but {pixels.Length} were given", nameof(pixels));
        }
        Width = width;
        Height = height;
        this.pixels = pixels.ToArray();
    }

    /// <summary>The pixel at column <paramref name="x"/> and row <paramref name="y"/>, counted from the top left.</summary>
    public TPixel PixelGet(uint x, uint y)
    {
        return pixels[Index(x, y)];
    }

    /// <summary>Sets the pixel at column <paramref name="x"/> and row <paramref name="y"/>, counted from the top left.</summary>
    public void PixelSet(uint x, uint y, TPixel value)
    {
        pixels[Index(x, y)] = value;
    }

    private int Index(uint x, uint y)
    {
        if (x >= Width || y >= Height)
        {
            throw new ArgumentOutOfRangeException(x >= Width ? nameof(x) : nameof(y), $"({x}, {y}) lies outside the {Width}x{Height} image");
        }
        return (int)(y * Width + x);
    }

    private static int PixelCount(uint width, uint height)
    {
        ulong count = (ulong)width * height;
        if (count > (ulong)Array.MaxLength)
        {
            throw new ArgumentException($"a {width}x{height} image has {count} pixels, more than one image can hold ({Array.MaxLength})");
        }
        return (int)count;
    }
}

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Buckminster.Format.Png.Read;
using NUnit.Framework;

namespace Buckminster.Tests.FormatPngReadT;

// The decoder's variants are covered by the crate's own tests; these pin the C# path through the FFI, on every target, with files from real encoders (Pillow and ImageMagick), inlined so the wasm hosts need no files.
[TestFixture]
public class PngReadTests
{
    // 4x1, a 2-bit palette whose transparency chunk covers two of its four entries, as Godot's pong ball is.
    private static readonly byte[] PaletteTwoBit = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAQAAAABAgMAAACEUudeAAAADFBMVEUAAAD/AAAA/wAJCAfvrth1AAAAAnRSTlMAgJsrThgAAAAKSURBVHicY5AGAAAdAByO9PUhAAAAAElFTkSuQmCC");

    // 2x1 grey+alpha, as Godot's pong paddle is.
    private static readonly byte[] GreyAlpha = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAIAAAABCAQAAABeK7cBAAAADUlEQVR4nGOI+s+uCAAEmQGCy6Vm5gAAAABJRU5ErkJggg==");

    // 3x3, Adam7-interlaced, a 4-bit palette with an alpha per entry: pixel i is (20i, 255-20i, i, 100+i).
    private static readonly byte[] Interlaced = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAMAAAADBAMAAAHTAZgaAAAAG1BMVEUA/wAU6wEo1wI8wwNQrwRkmwV4hwaMcwegXwgK6k4OAAAACXRSTlNkZWZnaGlqa2x/VvYHAAAAFUlEQVQI12NgYFBgyGAQYChgMAkAAAdlAY1zOp3OAAAAAElFTkSuQmCC");

    // 1x1, 16-bit RGB.
    private static readonly byte[] SixteenBit = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABEAIAAADA54+dAAAAD0lEQVQI12OQnGVs7HMWAAZpAjOCWyryAAAAAElFTkSuQmCC");

    // 1x1, two frames.
    private static readonly byte[] Animated = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAACGFjVEwAAAACAAAAAPONk3AAAAAaZmNUTAAAAAAAAAABAAAAAQAAAAAAAAAAAAAAAQAAa0r2gQAAAA1JREFUeJxjYGRiZgEAABkAC+daRqQAAAAaZmNUTAAAAAEAAAABAAAAAQAAAAAAAAAAAAAAAQAA8DkcVQAAABFmZEFUAAAAAnicY2BlY+cAAABBABu1oqGPAAAAAElFTkSuQmCC");

    [Test]
    public void Decode_PaletteTwoBit_WidensWithTransparency()
    {
        Image<Rgba8> image = PngRead.Decode(PaletteTwoBit);
        Assert.That((image.Width, image.Height), Is.EqualTo((4u, 1u)));
        Assert.That(image.Pixels.ToArray(), Is.EqualTo(new[] { new Rgba8(0, 0, 0, 0), new Rgba8(255, 0, 0, 128), new Rgba8(0, 255, 0, 255), new Rgba8(9, 8, 7, 255) }));
    }

    [Test]
    public void Decode_GreyAlpha_WidensToRgba()
    {
        Image<Rgba8> image = PngRead.Decode(GreyAlpha);
        Assert.That(image.Pixels.ToArray(), Is.EqualTo(new[] { new Rgba8(90, 90, 90, 255), new Rgba8(7, 7, 7, 33) }));
    }

    [Test]
    public void Decode_WithNoEngine()
    {
        Assert.That(Engine.IsReady, Is.False);
        Assert.That(PngRead.Decode(GreyAlpha).Width, Is.EqualTo(2u));
    }

    [Test]
    public void Decode_Interlaced_DeinterlacesTopDown()
    {
        Image<Rgba8> image = PngRead.Decode(Interlaced);
        Assert.That((image.Width, image.Height), Is.EqualTo((3u, 3u)));
        Rgba8[] expected = Enumerable.Range(0, 9).Select(i => new Rgba8((byte)(i * 20), (byte)(255 - i * 20), (byte)i, (byte)(100 + i))).ToArray();
        Assert.That(image.Pixels.ToArray(), Is.EqualTo(expected));
        Assert.That(image.PixelGet(2, 1), Is.EqualTo(expected[5]));
    }

    [Test]
    public void Decode_Refusals_ThrowWithTheirReasons()
    {
        byte[] truncated = GreyAlpha.AsSpan(0, GreyAlpha.Length - 30).ToArray();
        // Byte 29 is the IHDR chunk's CRC.
        byte[] corrupt = GreyAlpha.ToArray();
        corrupt[29] ^= 0xFF;
        (string Name, byte[] File)[] cases = { ("sixteen-bit", SixteenBit), ("animated", Animated), ("truncated", truncated), ("corrupt", corrupt), ("not a PNG", new byte[] { 1, 2, 3 }), ("empty", Array.Empty<byte>()) };
        string[] messages = cases.Select(@case => Assert.Throws<InvalidDataException>(() => PngRead.Decode(@case.File), @case.Name)!.Message).ToArray();
        Assert.That(messages, Is.All.Not.Empty);
        Assert.That(messages[0], Does.Contain("16-bit"));
        Assert.That(messages[1], Does.Contain("animated"));
    }

    // A complete header with damaged image data passes the size check and fails in the decode itself, the second FFI call.
    [Test]
    public void Decode_DamagedImageData_ThrowsFromTheDecode()
    {
        byte[] damaged = Interlaced.ToArray();
        int data = damaged.AsSpan().IndexOf("IDAT"u8) + 4;
        damaged[data + 4] ^= 0xFF;
        InvalidDataException refused = Assert.Throws<InvalidDataException>(() => PngRead.Decode(damaged))!;
        Assert.That(refused.Message, Is.Not.Empty);
    }

    // Data loading decodes with no engine, on worker threads, concurrently.
    [Test]
    [RequiresMultithreading]
    public void Decode_WithNoEngine_OnManyThreads()
    {
        Assert.That(Engine.IsReady, Is.False);
        Rgba8[][] results = Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => PngRead.Decode(Interlaced).Pixels.ToArray()))).GetAwaiter().GetResult();
        Assert.That(results, Is.All.EqualTo(PngRead.Decode(Interlaced).Pixels.ToArray()));
    }
}

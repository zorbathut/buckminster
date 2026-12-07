using System;
using System.Threading.Tasks;
using Buckminster.Text;
using NUnit.Framework;

namespace Buckminster.Tests.TextT;

// FontLibrary across the FFI, on every host: the default font, registration, measuring, breaking, glyphs and rasterizing. The text crate's own tests cover the layout rules; these pin that they reach C# intact and agree across hosts.
[TestFixture]
public class FontLibraryTests
{
    private static readonly TextStyle Body = new TextStyle(16, 400);
    private const string Paragraph = "The quick brown fox jumps over the lazy dog";

    [Test]
    public void Measure_TheDefaultFontLaysOutAParagraph()
    {
        using EngineScope scope = new EngineScope();
        using FontLibrary fonts = new FontLibrary();
        (float min, float max) = fonts.Measure(Paragraph, ReadOnlySpan<FontFamily>.Empty, Body);
        Assert.That(min, Is.GreaterThan(0).And.LessThan(max));
        TextMetrics one = fonts.Break(Paragraph, ReadOnlySpan<FontFamily>.Empty, Body, max);
        TextMetrics wrapped = fonts.Break(Paragraph, ReadOnlySpan<FontFamily>.Empty, Body, min);
        Assert.That(one.Lines, Is.EqualTo(1));
        Assert.That(wrapped.Lines, Is.GreaterThan(1));
        Assert.That(wrapped.Height, Is.GreaterThan(one.Height));
    }

    // The default font is bundled and nothing reads the platform's fonts, so every host measures to the bit; this pins the value the hosts must share. A change of font, size or shaping library moves it deliberately.
    [Test]
    public void Measure_IsTheSameOnEveryHost()
    {
        using EngineScope scope = new EngineScope();
        using FontLibrary fonts = new FontLibrary();
        (float min, float max) = fonts.Measure(Paragraph, ReadOnlySpan<FontFamily>.Empty, Body);
        Assert.That(BitConverter.SingleToInt32Bits(max), Is.EqualTo(MaxWidthBits), $"max-content width {max:R}");
        Assert.That(min, Is.LessThan(max));
    }

    // 339.8203: the paragraph's max-content width in Inter at 16 units.
    private const int MaxWidthBits = 1135208704;

    [Test]
    public void Glyphs_ARegisteredFamilyCoversRightToLeftText()
    {
        using EngineScope scope = new EngineScope();
        using FontLibrary fonts = new FontLibrary();
        FontFamily hebrew = fonts.Register(TestFonts.Hebrew);
        Assert.That(hebrew, Is.Not.EqualTo(fonts.Default));
        Assert.That(fonts.Register(TestFonts.Hebrew), Is.EqualTo(hebrew), "registering a family again returns it");
        TextGlyph[] glyphs = fonts.Glyphs("שלום", [hebrew], Body, 1000, TextAlign.Start, rtl: true);
        Assert.That(glyphs, Has.Length.EqualTo(4));
        Assert.That(glyphs, Has.All.Matches<TextGlyph>(glyph => glyph.Glyph != 0));
        Assert.That(glyphs[3].X, Is.GreaterThan(900), "start-aligned right-to-left text sits at the right");
    }

    [Test]
    public void Rasterize_GivesACoverageMaskOfTheReportedSize()
    {
        using EngineScope scope = new EngineScope();
        using FontLibrary fonts = new FontLibrary();
        TextGlyph h = fonts.Glyphs("H", ReadOnlySpan<FontFamily>.Empty, Body, 100, TextAlign.Start, rtl: false)[0];
        byte[] pixels = fonts.Rasterize(h, 20, 0, out TextRaster raster);
        Assert.That(raster.Width, Is.GreaterThan(0));
        Assert.That(pixels, Has.Length.EqualTo(raster.Width * raster.Height));
        Assert.That(pixels, Has.Some.EqualTo(255), "an H's stems are fully covered");
        Assert.That(raster.Top, Is.LessThan(0), "the mask sits above the baseline");
    }

    // A library has no thread of its own: one made here measures on another thread, and is disposed from it.
    [Test]
    [RequiresMultithreading]
    public void Threads_AnyThreadMayUseAndDisposeALibrary()
    {
        using EngineScope scope = new EngineScope();
        FontLibrary fonts = new FontLibrary();
        (float min, float max) here = fonts.Measure(Paragraph, ReadOnlySpan<FontFamily>.Empty, Body);
        (float min, float max) there = Task.Run(() =>
        {
            (float Min, float Max) measured = fonts.Measure(Paragraph, ReadOnlySpan<FontFamily>.Empty, Body);
            fonts.Dispose();
            return measured;
        }).GetAwaiter().GetResult();
        Assert.That(there, Is.EqualTo(here));
        Assert.That(fonts.IsDisposed);
    }

    [Test]
    public void Refusals_GarbageAForeignFamilyAndADisposedLibrary()
    {
        using EngineScope scope = new EngineScope();
        using FontLibrary fonts = new FontLibrary();
        using FontLibrary other = new FontLibrary();
        Assert.Throws<InvalidOperationException>(() => fonts.Register(new byte[] { 1, 2, 3, 4 }));
        Assert.Throws<ArgumentException>(() => fonts.Measure("x", [other.Default], Body));
        Assert.Throws<ArgumentException>(() => fonts.Measure("x", [default(FontFamily)], Body));
        Assert.Throws<InvalidOperationException>(() => fonts.Measure("x", ReadOnlySpan<FontFamily>.Empty, new TextStyle(0, 400)));
        other.Dispose();
        Assert.Throws<ObjectDisposedException>(() => other.Measure("x", ReadOnlySpan<FontFamily>.Empty, Body));
    }
}

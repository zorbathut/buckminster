using System;
using Buckminster.Text.Ffi;

namespace Buckminster.Text;

/// <summary>A set of fonts, and text measured, broken into lines and positioned against them. It starts with the bundled default font, Inter (SIL Open Font License 1.1), and never uses the operating system's fonts, so text lays out the same on every platform. Layout is in logical units and never depends on the scale text is drawn at. Any thread may use a library, and calls on one library from several threads take turns (a thread that measures a lot can have a library of its own). It holds native state until disposed; disposing it while another thread is using it is a bug in the caller, which that thread sees as a refused call.</summary>
public sealed class FontLibrary : IDisposable
{
    private RidFontLibrary handle;
    private bool disposed;

    public FontLibrary()
    {
        handle = Native.TextLibraryCreate();
        Default = new FontFamily(this, 0);
    }

    /// <summary>Whether the library was disposed, so it can no longer lay out or rasterize anything.</summary>
    public bool IsDisposed
    {
        get
        {
            return disposed;
        }
    }

    /// <summary>The bundled default font, which every paragraph falls back to after its own families.</summary>
    public FontFamily Default { get; }

    /// <summary>Registers a TrueType or OpenType font file holding one family and returns that family. A file of an already-registered family (a bold face after the regular) joins it and returns it. Anything that isn't such a file is refused. Register a family's faces before laying text out in it: text already measured and painted isn't redone when a face joins its family.</summary>
    public FontFamily Register(ReadOnlySpan<byte> fontFile)
    {
        return new FontFamily(this, Native.TextLibraryRegister(Handle, fontFile));
    }

    /// <summary>The registered family named <paramref name="name"/> (the font's own family name, matched exactly, such as "Inter" for the default), or null if none is.</summary>
    public FontFamily? Find(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        (bool found, uint family) = Native.TextLibraryFind(Handle, name);
        return found ? new FontFamily(this, family) : null;
    }

    /// <summary>A paragraph's min-content width (its widest unbreakable run) and max-content width (unwrapped), in logical units. Its characters are set in the first of <paramref name="families"/> that covers them, then the default.</summary>
    public (float Min, float Max) Measure(string text, ReadOnlySpan<FontFamily> families, TextStyle style)
    {
        return Native.TextMeasure(Handle, text, Ids(families), in style);
    }

    /// <summary>A paragraph broken into lines at <paramref name="width"/> logical units.</summary>
    public TextMetrics Break(string text, ReadOnlySpan<FontFamily> families, TextStyle style, float width)
    {
        return Native.TextBreak(Handle, text, Ids(families), in style, width);
    }

    /// <summary>A paragraph broken at <paramref name="width"/>, its lines aligned within it, as glyphs in visual order with their baseline origins in logical units from the paragraph's top-left. <paramref name="rtl"/> is the paragraph's base direction.</summary>
    public TextGlyph[] Glyphs(string text, ReadOnlySpan<FontFamily> families, TextStyle style, float width, TextAlign align, bool rtl)
    {
        uint[] ids = Ids(families);
        uint count = Native.TextGlyphs(Handle, text, ids, in style, width, align, rtl, Span<TextGlyph>.Empty);
        TextGlyph[] glyphs = new TextGlyph[count];
        if (count > 0)
        {
            Native.TextGlyphs(Handle, text, ids, in style, width, align, rtl, glyphs);
        }
        return glyphs;
    }

    // The editing queries measure a paragraph exactly as Glyphs places it (the same text, families, style, width, alignment and direction), so their positions are where it drew. Indices are UTF-16, as strings count them.

    /// <summary>The caret nearest a point, in logical units from the placed paragraph's top-left.</summary>
    public TextCaret Hit(string text, ReadOnlySpan<FontFamily> families, TextStyle style, float width, TextAlign align, bool rtl, float x, float y)
    {
        return Native.TextHit(Handle, text, Ids(families), in style, Placed(width, align, rtl), x, y);
    }

    /// <summary>Where a caret draws in the placed paragraph, zero wide.</summary>
    public TextBox CaretBox(string text, ReadOnlySpan<FontFamily> families, TextStyle style, float width, TextAlign align, bool rtl, TextCaret caret)
    {
        return Native.TextCaretBox(Handle, text, Ids(families), in style, Placed(width, align, rtl), in caret);
    }

    /// <summary>The boxes a selection from <paramref name="start"/> to <paramref name="end"/> draws as in the placed paragraph: one or more per line it touches.</summary>
    public TextBox[] SelectionBoxes(string text, ReadOnlySpan<FontFamily> families, TextStyle style, float width, TextAlign align, bool rtl, int start, int end)
    {
        uint[] ids = Ids(families);
        TextSpan selection = new TextSpan((uint)start, (uint)end);
        Placement placement = Placed(width, align, rtl);
        uint count = Native.TextSelectionBoxes(Handle, text, ids, in style, in placement, in selection, Span<TextBox>.Empty);
        TextBox[] boxes = new TextBox[count];
        if (count > 0)
        {
            Native.TextSelectionBoxes(Handle, text, ids, in style, in placement, in selection, boxes);
        }
        return boxes;
    }

    /// <summary>Where <paramref name="motion"/> takes <paramref name="caret"/> in the placed paragraph. <paramref name="preferredX"/> is where Up and Down aim: the x the caret had when vertical movement began.</summary>
    public TextCaret Move(string text, ReadOnlySpan<FontFamily> families, TextStyle style, float width, TextAlign align, bool rtl, TextCaret caret, TextMotion motion, float preferredX)
    {
        return Native.TextMove(Handle, text, Ids(families), in style, Placed(width, align, rtl), in caret, motion, preferredX);
    }

    /// <summary>The word under a point in the placed paragraph, for a double click; a run of spaces or punctuation counts as one.</summary>
    public TextSpan WordAt(string text, ReadOnlySpan<FontFamily> families, TextStyle style, float width, TextAlign align, bool rtl, float x, float y)
    {
        return Native.TextSpanAt(Handle, text, Ids(families), in style, Placed(width, align, rtl), x, y, false);
    }

    /// <summary>The laid-out line under a point in the placed paragraph, for a triple click.</summary>
    public TextSpan LineAt(string text, ReadOnlySpan<FontFamily> families, TextStyle style, float width, TextAlign align, bool rtl, float x, float y)
    {
        return Native.TextSpanAt(Handle, text, Ids(families), in style, Placed(width, align, rtl), x, y, true);
    }

    private static Placement Placed(float width, TextAlign align, bool rtl)
    {
        return new Placement { Width = width, Align = align, Rtl = rtl };
    }

    /// <summary>The largest size a glyph rasterizes at, in pixels per em.</summary>
    public const float MaxPixelsPerEm = 2048;

    /// <summary>A glyph's coverage mask at <paramref name="pixelsPerEm"/> (at most <see cref="MaxPixelsPerEm"/>), its origin shifted right by <paramref name="subpixel"/> quarter pixels (0 to 3): one byte per pixel, row-major, <see cref="TextRaster.Width"/> by <see cref="TextRaster.Height"/>.</summary>
    public byte[] Rasterize(TextGlyph glyph, float pixelsPerEm, uint subpixel, out TextRaster raster)
    {
        raster = Native.TextRasterize(Handle, glyph.Instance, glyph.Glyph, pixelsPerEm, subpixel, Span<byte>.Empty);
        byte[] pixels = new byte[checked((int)((ulong)raster.Width * raster.Height))];
        if (pixels.Length > 0)
        {
            Native.TextRasterize(Handle, glyph.Instance, glyph.Glyph, pixelsPerEm, subpixel, pixels);
        }
        return pixels;
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;
        Native.TextLibraryDestroy(handle);
        handle = default;
    }

    private RidFontLibrary Handle
    {
        get
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return handle;
        }
    }

    private uint[] Ids(ReadOnlySpan<FontFamily> families)
    {
        uint[] ids = new uint[families.Length];
        for (int i = 0; i < families.Length; i++)
        {
            if (families[i].Library == null)
            {
                throw new ArgumentException($"Font family {i} is default(FontFamily), which no library registered.", nameof(families));
            }
            if (families[i].Library != this)
            {
                throw new ArgumentException($"Font family {i} belongs to another font library; a paragraph's families come from the library laying it out.", nameof(families));
            }
            ids[i] = families[i].Id;
        }
        return ids;
    }
}

/// <summary>A font family registered in a <see cref="FontLibrary"/>, usable only with that library.</summary>
public readonly record struct FontFamily
{
    internal FontFamily(FontLibrary library, uint id)
    {
        Library = library;
        Id = id;
    }

    /// <summary>The library the family belongs to.</summary>
    public FontLibrary Library { get; }

    internal uint Id { get; }
}

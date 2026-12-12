using System;
using System.Collections.Generic;
using Buckminster.Rhl;
using Buckminster.Text;

namespace Buckminster.Ui;

// A page of the glyph atlas: one R8 coverage texture, filled shelf by shelf and never rewritten, so a draw recorded against it stays right. Device-free: the texels to upload queue here, and UiRenderer creates the texture and writes them.
internal sealed class AtlasPage
{
    internal const uint Size = 1024;

    private uint shelfX;
    private uint shelfY;
    private uint shelfHeight;

    internal List<(Rect2U Region, byte[] Texels)> Pending { get; } = new List<(Rect2U, byte[])>();

    // The page's texture, once UiRenderer made it.
    internal Texture? Texture { get; set; }

    // A place for a width x height raster, or null when this page is full. A one-texel gap keeps linear sampling from bleeding a neighbour in.
    internal Vector2U? Place(uint width, uint height)
    {
        if (shelfX + width + 1 > Size)
        {
            shelfY += shelfHeight + 1;
            shelfX = 0;
            shelfHeight = 0;
        }
        if (shelfY + height + 1 > Size)
        {
            return null;
        }
        Vector2U at = new Vector2U(shelfX, shelfY);
        shelfX += width + 1;
        shelfHeight = Math.Max(shelfHeight, height);
        return at;
    }
}

// Where a rasterized glyph sits: its page and texels, and its mask's offset from the glyph origin in pixels (y down). An empty mask (a space) has no page.
internal readonly record struct GlyphSlot(AtlasPage? Page, Rect2U Texels, Vector2I Offset);

// The glyphs a UiRenderer has rasterized, at their physical pixel sizes. Pages are append-only; when the atlas needs more than PageLimit, it is reset at the start of the next frame, so a frame's draws never see texels change under them. The pages a reset drops are handed back (TakeRetired) for the renderer to release.
internal sealed class GlyphAtlas
{
    // 4 MB of coverage at most between resets: a UI's worth of text at a couple of sizes and scales.
    private const int PageLimit = 4;

    private readonly record struct Key(FontLibrary Fonts, uint Instance, uint Glyph, float PixelsPerEm, uint Subpixel);

    private readonly Dictionary<Key, GlyphSlot> slots = new Dictionary<Key, GlyphSlot>();
    private List<AtlasPage> pages = new List<AtlasPage>();
    private readonly List<AtlasPage> retired = new List<AtlasPage>();
    private bool reportedTooBig;
    private bool reportedThrashing;
    private int pagesAtFrameStart;

    internal IReadOnlyList<AtlasPage> Pages
    {
        get
        {
            return pages;
        }
    }

    // Called once a frame, before any lookup: past the page limit, everything is dropped and rasterized again as it is next drawn.
    internal void BeginFrame()
    {
        if (pages.Count - pagesAtFrameStart > PageLimit && !reportedThrashing)
        {
            reportedThrashing = true;
            Log.Warn($"UI text: one frame's glyphs filled {pages.Count - pagesAtFrameStart} atlas pages, more than the {PageLimit} the atlas keeps, so every frame rasterizes its text again. Draw less text at once, or at fewer sizes, or increase the page limit, or come pester the engine developers to change things.", "ui");
        }
        if (pages.Count <= PageLimit)
        {
            pagesAtFrameStart = pages.Count;
            return;
        }
        pagesAtFrameStart = 0;
        retired.AddRange(pages);
        pages = new List<AtlasPage>();
        slots.Clear();
    }

    private void ReportTooBig(string what)
    {
        if (!reportedTooBig)
        {
            reportedTooBig = true;
            Log.Error($"UI text: {what}, so it isn't drawn. Text this large isn't supported yet; come pester the Buckminster devs if you need it.", "ui");
        }
    }

    internal List<AtlasPage> TakeRetired()
    {
        List<AtlasPage> taken = new List<AtlasPage>(retired);
        retired.Clear();
        return taken;
    }

    // The glyph's slot, rasterizing and placing it on first use; null for a glyph too big for a page, reported once.
    internal GlyphSlot? Find(FontLibrary fonts, TextGlyph glyph, float pixelsPerEm, uint subpixel)
    {
        Key key = new Key(fonts, glyph.Instance, glyph.Glyph, pixelsPerEm, subpixel);
        if (slots.TryGetValue(key, out GlyphSlot found))
        {
            return found;
        }
        if (pixelsPerEm > FontLibrary.MaxPixelsPerEm)
        {
            ReportTooBig($"text at {pixelsPerEm} pixels per em is past the {FontLibrary.MaxPixelsPerEm} glyphs rasterize at");
            return null;
        }
        byte[] texels = fonts.Rasterize(glyph, pixelsPerEm, subpixel, out TextRaster raster);
        Vector2I offset = new Vector2I(raster.Left, raster.Top);
        if (raster.Width == 0 || raster.Height == 0)
        {
            GlyphSlot empty = new GlyphSlot(null, default, offset);
            slots[key] = empty;
            return empty;
        }
        if (raster.Width + 1 > AtlasPage.Size || raster.Height + 1 > AtlasPage.Size)
        {
            ReportTooBig($"a glyph at {pixelsPerEm} pixels per em is {raster.Width}x{raster.Height} pixels, larger than a {AtlasPage.Size}-pixel atlas page");
            return null;
        }
        Vector2U? at = pages.Count > 0 ? pages[^1].Place(raster.Width, raster.Height) : null;
        if (at == null)
        {
            pages.Add(new AtlasPage());
            at = pages[^1].Place(raster.Width, raster.Height);
        }
        Rect2U region = Rect2U.FromMinSize(at!.Value, new Vector2U(raster.Width, raster.Height));
        pages[^1].Pending.Add((region, texels));
        GlyphSlot slot = new GlyphSlot(pages[^1], region, offset);
        slots[key] = slot;
        return slot;
    }
}

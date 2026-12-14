using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Buckminster.Rhl;
using Buckminster.Rll;

namespace Buckminster.Ui;

/// <summary>Draws <see cref="UiRoot"/>s with an RHL <see cref="Renderer"/>. Each <see cref="Draw"/> is a pass of its own over what the target already holds, so the caller orders the UI among its own passes (usually last) and must have ended its own pass first. Dispose it before its renderer: that releases its own GPU objects and every image material it made. Like everything that draws, it runs on its renderer's demesne thread, and it rasterizes text there into its glyph atlas, calling each text's FontLibrary, which other threads may be using too.</summary>
public sealed class UiRenderer : IDisposable
{
    private readonly Renderer renderer;
    private readonly Texture white;
    private readonly Sampler sampler;
    private readonly VertexLayout layout = VertexUi.CreateLayout();
    private readonly ShaderSetUi.Material whiteMaterial;
    // One material per image texture; weak, so the cache never keeps a texture (or its material) alive.
    private readonly ConditionalWeakTable<Texture, ShaderSetUi.Material> materials = new ConditionalWeakTable<Texture, ShaderSetUi.Material>();
    private readonly GlyphAtlas atlas = new GlyphAtlas();
    private bool disposed;

    /// <summary>A UI renderer drawing with <paramref name="renderer"/>.</summary>
    public UiRenderer(Renderer renderer)
    {
        this.renderer = renderer;
        white = renderer.CreateTexture<byte>(1, 1, RenderTextureFormat.Rgba8UnormSrgb, new byte[] { 255, 255, 255, 255 }, TextureContents.ColorPremultiplied);
        sampler = renderer.CreateSampler(RenderFilterMode.Linear, RenderAddressMode.ClampToEdge);
        whiteMaterial = MaterialFor(white);
    }

    /// <summary>Brings <paramref name="root"/>'s layout and paint up to date (<see cref="UiRoot.Paint"/>), then draws it over <paramref name="target"/>, a view in <paramref name="format"/> of a surface <paramref name="width"/> by <paramref name="height"/> pixels, recorded into <paramref name="encoder"/> as a pass of its own; the caller submits the encoder. The root draws only inside its own rect, <see cref="UiRoot.SurfaceSize"/> times <see cref="UiRoot.Scale"/>, which must fit the surface: one reaching past it is warned about once per root and size, since it means a resize the root wasn't told about.</summary>
    public void Draw(UiRoot root, RenderCommandEncoder encoder, RenderTextureView target, RenderTextureFormat format, uint width, uint height)
    {
        if (disposed)
        {
            throw new ObjectDisposedException(nameof(UiRenderer));
        }
        root.Paint();
        Vector2F pixels = new Vector2F(width, height);
        CheckSize(root, pixels);
        List<UiBatch> batches = UiGeometry.Build(root, pixels, atlas);
        UploadAtlas();
        ShaderSetUi.DrawParameters parameters = new ShaderSetUi.DrawParameters { Viewport = new Vector4(2f / pixels.X, -2f / pixels.Y, -1f, 1f) };
        using Pass pass = renderer.BeginPass(encoder, target, format, null, null, ModeRequest.None);
        foreach (UiBatch batch in batches)
        {
            Mesh mesh = pass.CreateMeshTransient<VertexUi>(CollectionsMarshal.AsSpan(batch.Vertices), layout, CollectionsMarshal.AsSpan(batch.Indices));
            Texture? texture = batch.Page != null ? batch.Page.Texture : batch.Texture;
            ShaderSetUi.Material material = texture == null ? whiteMaterial : MaterialFor(texture);
            new Drawable(mesh, material).Draw(pass, parameters);
        }
        pass.End();
    }

    /// <summary>Releases the UI renderer's GPU objects: its own, and the material it made for each image texture.</summary>
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;
        foreach (KeyValuePair<Texture, ShaderSetUi.Material> entry in materials)
        {
            entry.Value.Dispose();
        }
        materials.Clear();
        foreach (AtlasPage page in atlas.Pages)
        {
            page.Texture?.Dispose();
        }
        foreach (AtlasPage page in atlas.TakeRetired())
        {
            page.Texture?.Dispose();
        }
        sampler.Dispose();
        white.Dispose();
    }

    // Gives each atlas page its texture and writes the glyphs placed on it since, and releases the pages a reset dropped. The draws already recorded against a dropped page keep its texture alive until they are done.
    private void UploadAtlas()
    {
        foreach (AtlasPage page in atlas.TakeRetired())
        {
            if (page.Texture != null && materials.TryGetValue(page.Texture, out ShaderSetUi.Material? material))
            {
                material.Dispose();
                materials.Remove(page.Texture);
            }
            page.Texture?.Dispose();
        }
        foreach (AtlasPage page in atlas.Pages)
        {
            // Coverage is data, not colour, so the atlas is linear unorm rather than sRGB.
            page.Texture ??= renderer.CreateTexture<byte>(AtlasPage.Size, AtlasPage.Size, RenderTextureFormat.R8Unorm, new byte[AtlasPage.Size * AtlasPage.Size], TextureContents.Data);
            foreach ((Rect2U region, byte[] texels) in page.Pending)
            {
                page.Texture.Write<byte>(region, texels);
            }
            page.Pending.Clear();
        }
    }

    private ShaderSetUi.Material MaterialFor(Texture texture)
    {
        return materials.GetValue(texture, key =>
        {
            ShaderSetUi.Material material = new ShaderSetUi.Material(renderer);
            material.SetImage(key);
            material.SetImageSampler(sampler);
            return material;
        });
    }

    private void CheckSize(UiRoot root, Vector2F pixels)
    {
        // A root smaller than its target is fine (one letterboxed or placed in part of it); one bigger means a resize it wasn't told about.
        Vector2F expected = root.PixelRect.Max;
        if (expected.X - pixels.X < 1 && expected.Y - pixels.Y < 1)
        {
            root.DrawSizeWarned = null;
            return;
        }
        // Once per root and mismatch, so a caller that forgot a resize hears it without a warning every frame.
        if (root.DrawSizeWarned == (expected, pixels))
        {
            return;
        }
        root.DrawSizeWarned = (expected, pixels);
        Log.Warn($"UI: drawing a root whose surface is {root.SurfaceSize} at scale {root.Scale} (reaching {expected} pixels) into a smaller {pixels.X}x{pixels.Y} target; set UiRoot.SurfaceSize when the surface resizes.", "ui");
    }
}

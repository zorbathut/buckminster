using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Buckminster.Rhl;
using Buckminster.Rll;

namespace Buckminster.Ui;

/// <summary>Draws <see cref="UiRoot"/>s with an RHL <see cref="Renderer"/>. Each <see cref="Draw"/> is a pass of its own over what the target already holds, so the caller orders the UI among its own passes (usually last) and must have ended its own pass first. Dispose it before its renderer: that releases its own GPU objects and every image material it made.</summary>
public sealed class UiRenderer : IDisposable
{
    private readonly Renderer renderer;
    private readonly Texture white;
    private readonly Sampler sampler;
    private readonly VertexLayout layout = VertexUi.CreateLayout();
    private readonly ShaderSetUi.Material whiteMaterial;
    // One material per image texture; weak, so the cache never keeps a texture (or its material) alive.
    private readonly ConditionalWeakTable<Texture, ShaderSetUi.Material> materials = new ConditionalWeakTable<Texture, ShaderSetUi.Material>();
    private bool disposed;

    /// <summary>A UI renderer drawing with <paramref name="renderer"/>.</summary>
    public UiRenderer(Renderer renderer)
    {
        this.renderer = renderer;
        white = renderer.CreateTexture<byte>(1, 1, RenderTextureFormat.Rgba8UnormSrgb, new byte[] { 255, 255, 255, 255 }, TextureContents.ColorPremultiplied);
        sampler = renderer.CreateSampler(RenderFilterMode.Linear, RenderAddressMode.ClampToEdge);
        whiteMaterial = MaterialFor(white);
    }

    /// <summary>Brings <paramref name="root"/>'s layout and paint up to date (<see cref="UiRoot.Paint"/>), then draws it over <paramref name="target"/>, a view in <paramref name="format"/> of a surface <paramref name="width"/> by <paramref name="height"/> pixels, recorded into <paramref name="encoder"/> as a pass of its own; the caller submits the encoder. The surface should be the root's: <see cref="UiRoot.SurfaceSize"/> times <see cref="UiRoot.Scale"/>. A mismatch is warned about once per root and size, since it means a resize the root wasn't told about.</summary>
    public void Draw(UiRoot root, RenderCommandEncoder encoder, RenderTextureView target, RenderTextureFormat format, uint width, uint height)
    {
        if (disposed)
        {
            throw new ObjectDisposedException(nameof(UiRenderer));
        }
        root.Paint();
        Vector2F pixels = new Vector2F(width, height);
        CheckSize(root, pixels);
        List<UiBatch> batches = UiGeometry.Build(root, pixels);
        ShaderSetUi.DrawParameters parameters = new ShaderSetUi.DrawParameters { Viewport = new Vector4(2f / pixels.X, -2f / pixels.Y, -1f, 1f) };
        using Pass pass = renderer.BeginPass(encoder, target, format, null, null, ModeRequest.None);
        foreach (UiBatch batch in batches)
        {
            Mesh mesh = pass.CreateMeshTransient<VertexUi>(CollectionsMarshal.AsSpan(batch.Vertices), layout, CollectionsMarshal.AsSpan(batch.Indices));
            ShaderSetUi.Material material = batch.Texture == null ? whiteMaterial : MaterialFor(batch.Texture);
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
        sampler.Dispose();
        white.Dispose();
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
        Vector2F expected = root.SurfaceSize * root.Scale;
        if (MathF.Abs(expected.X - pixels.X) < 1 && MathF.Abs(expected.Y - pixels.Y) < 1)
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
        Log.Warn($"UI: drawing a root whose surface is {root.SurfaceSize} at scale {root.Scale} ({expected} pixels) into a {pixels.X}x{pixels.Y} target; set UiRoot.SurfaceSize when the surface resizes.", "ui");
    }
}

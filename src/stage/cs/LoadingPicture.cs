using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Buckminster.Rhl;
using Buckminster.Rll;

namespace Buckminster.Stage;

// The game's loading picture on the GPU, drawn whole, centered and as large as the frame allows.
internal sealed class LoadingPicture : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Vertex
    {
        public Vector2 Position;
        public Vector2 Uv;
    }

    private static readonly VertexLayout Layout = new VertexLayout(16, [new VertexElement("POSITION", 0, RenderVertexFormat.Float32x2, 0), new VertexElement("TEXCOORD", 0, RenderVertexFormat.Float32x2, 8)]);

    private readonly Renderer renderer;
    private readonly Vector2F size;
    private readonly Texture texture;
    private readonly Sampler sampler;
    private readonly ShaderSetPicture.Material material;

    // The game's image stays as it is: it may keep it for more than this.
    public LoadingPicture(Renderer renderer, Image<Rgba8> straight)
    {
        this.renderer = renderer;
        size = new Vector2F(straight.Width, straight.Height);
        Image<Rgba8> premultiplied = new Image<Rgba8>(straight.Width, straight.Height, straight.Pixels);
        Texels.PremultiplyRgba8Srgb(premultiplied.Pixels);
        texture = renderer.CreateTexture(premultiplied, TextureContents.ColorPremultiplied, "loading picture", nameof(ModuleStage));
        sampler = renderer.CreateSampler(RenderFilterMode.Linear, RenderAddressMode.ClampToEdge, null, nameof(ModuleStage));
        material = new ShaderSetPicture.Material(renderer, "loading picture", nameof(ModuleStage));
        material.SetImage(texture);
        material.SetImageSampler(sampler);
    }

    public void Draw(RenderCommandEncoder encoder, RenderFrame frame)
    {
        Vector2I surface = new Vector2I((int)frame.Texture.Width, (int)frame.Texture.Height);
        Rect2I place = FitResult.FromSurface(new FitPolicy(size, FitAspect.Keep, FitScale.Fractional), surface).Pixels;
        float left = place.Min.X * 2f / surface.X - 1f;
        float right = place.Max.X * 2f / surface.X - 1f;
        float top = 1f - place.Min.Y * 2f / surface.Y;
        float bottom = 1f - place.Max.Y * 2f / surface.Y;
        Vertex[] vertices =
        [
            new Vertex { Position = new Vector2(left, top), Uv = new Vector2(0f, 0f) },
            new Vertex { Position = new Vector2(right, top), Uv = new Vector2(1f, 0f) },
            new Vertex { Position = new Vector2(left, bottom), Uv = new Vector2(0f, 1f) },
            new Vertex { Position = new Vector2(right, bottom), Uv = new Vector2(1f, 1f) },
        ];
        using Pass pass = renderer.BeginPass(encoder, frame.View, frame.Format, null, null, ModeRequest.None);
        Mesh quad = pass.CreateMeshTransient<Vertex>(vertices, Layout, new ushort[] { 0, 1, 2, 1, 3, 2 });
        new Drawable(quad, material).Draw(pass);
        pass.End();
    }

    public void Dispose()
    {
        material.Dispose();
        sampler.Dispose();
        texture.Dispose();
    }
}

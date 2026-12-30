using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Buckminster.Rhl;
using Buckminster.Rll;
using Buckminster.Scene.Render;
using Buckminster.Stage;

namespace Buckminster.Scene;

/// <summary>How a <see cref="SceneLayer2D"/> presents its tree: the colour it fills the tree's viewport with first (null fills nothing, so a layer stacks over another's drawing), whether it snaps to whole pixels as Godot's snap_2d_transforms_to_pixel does, and how images are filtered. The fit is the tree's own, on its <see cref="Camera2D"/>.</summary>
public sealed record SceneLayer2DSettings(Color? Fill, bool SnapToPixel, RenderFilterMode Filter);

/// <summary>Draws one of the stage's 2D trees into each frame of its main window, clipped to the tree's viewport: a stage layer (<see cref="ModuleStage.AddLayer"/>). It finds the tree by its lineage in the stage's trees each frame, reads it without changing it (<see cref="Scene2DExtractor"/>), and draws its sprites from <see cref="SceneImages"/>. The stage's renderer releases what the layer made when it goes, so disposing the layer is for letting that go sooner, once it's off the stage.</summary>
public sealed class SceneLayer2D : IStageLayer, IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Vertex
    {
        public Vector2 Position;
        public Vector2 Uv;
    }

    private readonly ModuleStage stage;
    private readonly TreeId tree;
    private readonly SceneImages images;
    private readonly SceneLayer2DSettings settings;
    // The game's call that made the layer, which the renderer's list names for what the layer makes.
    private readonly string file;
    private readonly int line;
    private readonly Scene2DExtractor extractor = new Scene2DExtractor();
    // Made with the renderer of the first frame drawn.
    private Renderer? renderer;
    private Sampler? sampler;
    private Mesh? quad;
    private Texture? white;
    private ShaderSetSprite.Material? flat;
    private readonly Dictionary<string, ShaderSetSprite.Material> materials = new Dictionary<string, ShaderSetSprite.Material>(StringComparer.Ordinal);
    private bool disposed;

    /// <summary>A layer drawing <paramref name="tree"/>, a lineage among <paramref name="stage"/>'s trees, with <paramref name="images"/>.</summary>
    public SceneLayer2D(ModuleStage stage, TreeId tree, SceneImages images, SceneLayer2DSettings settings, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        this.stage = stage;
        this.tree = tree;
        this.images = images;
        this.settings = settings;
        this.file = file;
        this.line = line;
    }

    /// <summary>Draws the tree into the frame.</summary>
    /// <exception cref="InvalidOperationException">The stage holds no tree of the layer's lineage, or the tree's root isn't a <see cref="Node2D"/>.</exception>
    public void Draw(in StageFrame frame)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        SceneTree live = Find();
        Vector2I surface = new Vector2I((int)frame.Width, (int)frame.Height);
        Scene2DFrame drawn = extractor.Extract(live, surface, images.Sizes, settings.SnapToPixel);
        Prepare(frame.Renderer);
        Rect2I clip = Clip(drawn.Fit.Pixels, surface);
        // Clipped by the pass's scissor, where the UI clips in its shader: a tree clips once, to its viewport.
        using Pass pass = frame.Renderer.BeginPass(frame.Encoder, frame.View, frame.Format, null, null, ModeRequest.None);
        if (clip.Max.X > clip.Min.X && clip.Max.Y > clip.Min.Y)
        {
            pass.SetScissor(clip);
            if (settings.Fill is Color fill)
            {
                Vector2F corner = new Vector2F(clip.Min.X, clip.Min.Y);
                Vector2F size = new Vector2F(clip.Max.X - clip.Min.X, clip.Max.Y - clip.Min.Y);
                DrawQuad(pass, flat!, new Transform2F(new Vector2F(size.X, 0), new Vector2F(0, size.Y), corner), fill.Premultiply(), surface);
            }
            foreach (Draw2D draw in drawn.Draws)
            {
                ShaderSetSprite.Material material = draw.Image == null ? flat! : Material(draw.Image);
                DrawQuad(pass, material, draw.Device, draw.Tint, surface);
            }
        }
        pass.End();
    }

    /// <summary>Releases what the layer made with the stage's renderer; the images stay with their registry.</summary>
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;
        foreach (ShaderSetSprite.Material material in materials.Values)
        {
            material.Dispose();
        }
        materials.Clear();
        flat?.Dispose();
        white?.Dispose();
        quad?.Dispose();
        sampler?.Dispose();
    }

    private SceneTree Find()
    {
        foreach (SceneTree candidate in stage.Scene.Trees)
        {
            if (candidate.Id == tree)
            {
                return candidate;
            }
        }
        throw new InvalidOperationException($"the stage holds no tree {tree} for its 2D layer to draw; add the tree to stage.Scene and draw the id it returns");
    }

    // The viewport's pixels within the surface: under whole steps a viewport bigger than the surface hangs off it.
    private static Rect2I Clip(Rect2I viewport, Vector2I surface)
    {
        Vector2I min = new Vector2I(Math.Clamp(viewport.Min.X, 0, surface.X), Math.Clamp(viewport.Min.Y, 0, surface.Y));
        Vector2I max = new Vector2I(Math.Clamp(viewport.Max.X, min.X, surface.X), Math.Clamp(viewport.Max.Y, min.Y, surface.Y));
        return new Rect2I(min, max);
    }

    private void Prepare(Renderer with)
    {
        if (renderer != null)
        {
            if (renderer != with)
            {
                throw new InvalidOperationException("a SceneLayer2D draws with one renderer, the stage's");
            }
            return;
        }
        renderer = with;
        sampler = with.CreateSampler(settings.Filter, RenderAddressMode.ClampToEdge, null, nameof(SceneLayer2D), file, line);
        Vertex[] vertices =
        [
            new Vertex { Position = new Vector2(0f, 0f), Uv = new Vector2(0f, 0f) },
            new Vertex { Position = new Vector2(1f, 0f), Uv = new Vector2(1f, 0f) },
            new Vertex { Position = new Vector2(0f, 1f), Uv = new Vector2(0f, 1f) },
            new Vertex { Position = new Vector2(1f, 1f), Uv = new Vector2(1f, 1f) },
        ];
        quad = with.CreateMesh<Vertex>(vertices, new VertexLayout(16, [new VertexElement("POSITION", 0, RenderVertexFormat.Float32x2, 0), new VertexElement("TEXCOORD", 0, RenderVertexFormat.Float32x2, 8)]), new ushort[] { 0, 1, 2, 1, 3, 2 }, "quad", nameof(SceneLayer2D), file, line);
        // One white texel, tinted, for flat rects and the viewport fill.
        white = with.CreateTexture<byte>(1, 1, RenderTextureFormat.Rgba8UnormSrgb, new byte[] { 255, 255, 255, 255 }, TextureContents.ColorPremultiplied, "white", nameof(SceneLayer2D), file, line);
        flat = MakeMaterial(white, "white");
    }

    private ShaderSetSprite.Material Material(string key)
    {
        if (!materials.TryGetValue(key, out ShaderSetSprite.Material? material))
        {
            material = MakeMaterial(images.Texture(renderer!, key), key);
            materials.Add(key, material);
        }
        return material;
    }

    private ShaderSetSprite.Material MakeMaterial(Texture texture, string name)
    {
        ShaderSetSprite.Material material = new ShaderSetSprite.Material(renderer!, name, nameof(SceneLayer2D), file, line);
        material.SetImage(texture);
        material.SetImageSampler(sampler!);
        return material;
    }

    // The unit square through device, into clip space.
    private void DrawQuad(Pass pass, ShaderSetSprite.Material material, Transform2F device, Color tint, Vector2I surface)
    {
        float sx = 2f / surface.X;
        float sy = -2f / surface.Y;
        Matrix4x4 transform = new Matrix4x4(
            device.X.X * sx, device.X.Y * sy, 0f, 0f,
            device.Y.X * sx, device.Y.Y * sy, 0f, 0f,
            0f, 0f, 1f, 0f,
            device.Origin.X * sx - 1f, device.Origin.Y * sy + 1f, 0f, 1f);
        new Drawable(quad!, material).Draw(pass, new ShaderSetSprite.DrawParameters { Transform = transform, Tint = tint.ToVector4() });
    }
}

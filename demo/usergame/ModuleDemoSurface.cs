using System;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using Buckminster.Format.Png.Read;
using Buckminster.Os;
using Buckminster.Rhl;
using Buckminster.Rll;

namespace Buckminster.Usergame.Demo;

// The windowed demo's render half: every frame, through the RHL, a spinning cube and a ring of tinted, alpha-blended quads over a fixed clear color in ModuleDemoWindowed's window, and a checker of single device pixels in its bottom-left margin. Owns the windowed composition's demesne and publishes Demesne.Current.
internal sealed class ModuleDemoSurface : IModule, IModuleRender
{
    // tools/lib/windowsmoke.py's CLEAR_COLOR_LINEAR repeats this color, and the windowed smoke fails when the two disagree.
    private const float ClearRed = 0.25f;
    private const float ClearGreen = 0.55f;
    private const float ClearBlue = 0.35f;

    // Everything drawn stays inside a 0.8 half-extent in normalized device coordinates, which windowsmoke.py's CONTENT_EXTENT repeats: outside it the window is clear color, the cube covers its center, and the quads lie on the ring (windowsmoke.py's RING_RADIUS repeats QuadRingRadius). The sizes below keep to it on a square or landscape window, and Render shrinks everything on a portrait one.
    private const int QuadCount = 12;
    private const float QuadRingRadius = 0.6f;
    private const float QuadHalfSize = 0.08f;
    // A black and white checker of single texels, drawn texel for device pixel at a fixed device-pixel offset from the window's bottom-left corner (the bottom, since a browser draws its toolbar's shadow over a page's top rows), so a screenshot shows whether the surface is one texel per display pixel: anything that resamples it shows grays or doubled pixels there. windowsmoke.py's PIXEL_CHECKER_ORIGIN and PIXEL_CHECKER_SIZE repeat these; the checker sits inside the margin the content leaves on any window the smokes use.
    private const int PixelCheckerOrigin = 8;
    private const int PixelCheckerSize = 16;
    // Radians per second of simulated time.
    private const float SpinRate = 0.9f;

    [StructLayout(LayoutKind.Sequential)]
    private struct QuadVertex
    {
        public Vector2 Position;
        public Vector2 Uv;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CubeVertex
    {
        public Vector3 Position;
        public uint Color;
    }

    private readonly ModuleDemoWindowed windowed;
    private Demesne? demesne;
    private RenderContext? context;
    private RenderSurface? surface;
    private Renderer? renderer;
    private DepthTarget? depth;
    private Texture? checker;
    private Texture? pixelChecker;
    private ShaderSetQuad.Material? pixelMaterial;
    private Drawable? pixels;
    private Sampler? sampler;
    private ShaderSetQuad.Material? quadMaterial;
    private Material? cubeMaterial;
    private Mesh? quad;
    private Mesh? cube;
    private Drawable? quads;
    private Drawable? cubeDrawable;
    // A null from CreateSurface (already logged) must not retry per frame.
    private bool surfaceAttempted;
    // Advanced by simulated time in Tick, read by Render; kept within one turn.
    private float angle;

    public ModuleDemoSurface(ModuleDemoWindowed windowed)
    {
        this.windowed = windowed;
    }

    public Type[] Dependencies
    {
        get { return new[] { typeof(ModuleDemoWindowed) }; }
    }

    public void Initialize()
    {
        demesne = new Demesne();
        Demesne.Current = demesne;
        context = new RenderContext(demesne);
        Window window = windowed.Window ?? throw new InvalidOperationException("ModuleDemoWindowed initialized without a window");
        window.Resized += Configure;
        // Cooperative close destroys the window from inside its own handlers; releasing the surface here keeps teardown surface-then-window.
        window.Destroyed += w =>
        {
            surface?.Destroy();
            surface = null;
        };
    }

    public void PumpEvents()
    {
        if (context == null || context.Status == RenderInitStatus.Failed)
        {
            return;
        }
        context.Pump();
        if (context.Status == RenderInitStatus.Ready && !surfaceAttempted)
        {
            surfaceAttempted = true;
            AttachSurface();
        }
    }

    public void Render()
    {
        if (surface == null || context == null || renderer == null || quads == null || cubeDrawable == null || pixels == null)
        {
            return;
        }
        renderer.Pump();
        using RenderFrame? frame = RenderFrame.Acquire(surface);
        if (frame == null)
        {
            // No frame to render (minimized, occluded, mid-resize).
            return;
        }
        RenderDevice device = context.Device;
        // The depth target matches the frame it's drawn with, whatever resized the surface.
        if (depth == null || depth.Width != frame.Texture.Width || depth.Height != frame.Texture.Height)
        {
            depth?.Dispose();
            depth = renderer.CreateDepthTarget(frame.Texture.Width, frame.Texture.Height);
        }
        float aspect = (float)frame.Texture.Width / frame.Texture.Height;
        // On a portrait window everything shrinks with the width, so it stays inside the extent horizontally.
        float fit = MathF.Min(1f, aspect);
        // Every frame object in a using, so an exception mid-frame releases them all; each Dispose is a no-op once its normal end (End, Finish, Present) ran.
        using RenderCommandEncoder encoder = device.CreateCommandEncoder();
        using (Pass pass = renderer.BeginPass(encoder, frame.View, frame.Format, Color.Linear(ClearRed, ClearGreen, ClearBlue, 1.0f), depth, ModeRequest.None))
        {
            Matrix4x4 model = Matrix4x4.CreateScale(0.7f * fit) * Matrix4x4.CreateRotationY(angle) * Matrix4x4.CreateRotationX(angle * 0.6f);
            Matrix4x4 view = Matrix4x4.CreateLookAt(new Vector3(0f, 0f, 3f), Vector3.Zero, Vector3.UnitY);
            Matrix4x4 projection = Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, aspect, 0.5f, 10f);
            cubeDrawable.Draw(pass, new ShaderSetCube.DrawParameters { Transform = model * view * projection });
            for (int index = 0; index < QuadCount; index++)
            {
                float around = MathF.Tau * index / QuadCount - angle * 0.5f;
                // Round in pixels: x is divided by the aspect.
                float radius = QuadRingRadius * fit;
                float half = QuadHalfSize * fit;
                Vector2 center = new Vector2(radius * MathF.Cos(around) / aspect, radius * MathF.Sin(around));
                Matrix4x4 transform = Matrix4x4.CreateScale(2f * half / aspect, 2f * half, 1f) * Matrix4x4.CreateTranslation(center.X - half / aspect, center.Y - half, 0f);
                Vector4 tint = Color.Linear(0.5f + 0.5f * MathF.Cos(around), 0.5f + 0.5f * MathF.Cos(around + 2.1f), 0.5f + 0.5f * MathF.Cos(around + 4.2f), 0.75f).Premultiply().ToVector4();
                quads.Draw(pass, new ShaderSetQuad.DrawParameters { Transform = transform, DrawTint = tint });
            }
            // Device pixels to normalized device coordinates: the quad's unit square becomes the checker's pixel-aligned box, up from the bottom edge.
            float width = frame.Texture.Width;
            float height = frame.Texture.Height;
            Matrix4x4 patch = Matrix4x4.CreateScale(2f * PixelCheckerSize / width, 2f * PixelCheckerSize / height, 1f) * Matrix4x4.CreateTranslation(-1f + 2f * PixelCheckerOrigin / width, -1f + 2f * PixelCheckerOrigin / height, 0f);
            pixels.Draw(pass, new ShaderSetQuad.DrawParameters { Transform = patch, DrawTint = Vector4.One });
            pass.End();
        }
        device.Queue.Submit([encoder.Finish()]);
        frame.Present();
    }

    public void Tick(double dt)
    {
        angle = (angle + (float)dt * SpinRate) % MathF.Tau;
    }

    public void Shutdown()
    {
        surface?.Destroy();
        surface = null;
        // The RHL objects before their renderer, which releases what they hand it.
        quads = null;
        cubeDrawable = null;
        pixels = null;
        pixelMaterial?.Dispose();
        pixelMaterial = null;
        pixelChecker?.Dispose();
        pixelChecker = null;
        quad?.Dispose();
        quad = null;
        cube?.Dispose();
        cube = null;
        quadMaterial?.Dispose();
        quadMaterial = null;
        cubeMaterial?.Dispose();
        cubeMaterial = null;
        checker?.Dispose();
        checker = null;
        sampler?.Dispose();
        sampler = null;
        depth?.Dispose();
        depth = null;
        renderer?.Dispose();
        renderer = null;
        Demesne.Current = null;
        demesne?.Dispose();
        demesne = null;
        context = null;
    }

    private void AttachSurface()
    {
        Window window = windowed.Window!;
        if (window.IsDestroyed)
        {
            return;
        }
        surface = context!.CreateSurface(window);
        if (surface == null)
        {
            return;
        }
        renderer = new Renderer(context);
        Configure(window);
        // A 2x2 checker, white and a light gray, from the project's content: every host reads it there with plain file IO. A file holds straight colour, premultiplied before upload.
        Image<Rgba8> checkerImage = PngRead.Decode(File.ReadAllBytes(Path.Combine(Content.Directory, "checker.png")));
        Texels.PremultiplyRgba8Srgb(checkerImage.Pixels);
        checker = renderer.CreateTexture(checkerImage, TextureContents.ColorPremultiplied);
        sampler = renderer.CreateSampler(RenderFilterMode.Nearest, RenderAddressMode.ClampToEdge);
        quadMaterial = new ShaderSetQuad.Material(renderer);
        quadMaterial.SetImage(checker);
        quadMaterial.SetImageSampler(sampler);
        quadMaterial.SetTint(Vector4.One);
        cubeMaterial = ShaderSetCube.Load(renderer).CreateMaterial();
        byte[] pixelTexels = new byte[PixelCheckerSize * PixelCheckerSize * 4];
        for (int texel = 0; texel < PixelCheckerSize * PixelCheckerSize; texel++)
        {
            byte value = (texel / PixelCheckerSize + texel % PixelCheckerSize) % 2 == 0 ? (byte)255 : (byte)0;
            pixelTexels[texel * 4] = value;
            pixelTexels[texel * 4 + 1] = value;
            pixelTexels[texel * 4 + 2] = value;
            pixelTexels[texel * 4 + 3] = 255;
        }
        pixelChecker = renderer.CreateTexture<byte>(PixelCheckerSize, PixelCheckerSize, RenderTextureFormat.Rgba8UnormSrgb, pixelTexels, TextureContents.ColorPremultiplied);
        pixelMaterial = new ShaderSetQuad.Material(renderer);
        pixelMaterial.SetImage(pixelChecker);
        pixelMaterial.SetImageSampler(sampler);
        pixelMaterial.SetTint(Vector4.One);
        QuadVertex[] quadVertices =
        [
            new QuadVertex { Position = new Vector2(0f, 0f), Uv = new Vector2(0f, 1f) },
            new QuadVertex { Position = new Vector2(1f, 0f), Uv = new Vector2(1f, 1f) },
            new QuadVertex { Position = new Vector2(0f, 1f), Uv = new Vector2(0f, 0f) },
            new QuadVertex { Position = new Vector2(1f, 1f), Uv = new Vector2(1f, 0f) },
        ];
        quad = renderer.CreateMesh<QuadVertex>(quadVertices, new VertexLayout(16, [new VertexElement("POSITION", 0, RenderVertexFormat.Float32x2, 0), new VertexElement("TEXCOORD", 0, RenderVertexFormat.Float32x2, 8)]), new ushort[] { 0, 1, 2, 1, 3, 2 });
        cube = Cube(renderer);
        quads = new Drawable(quad, quadMaterial);
        cubeDrawable = new Drawable(cube, cubeMaterial);
        pixels = new Drawable(quad, pixelMaterial);
    }

    // Six faces of a cube from -0.5 to 0.5, each in one packed color (RGBA bytes, read as Unorm8x4).
    private static Mesh Cube(Renderer renderer)
    {
        Vector3[] normals = [Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ];
        uint[] colors = [0xff3030e0u, 0xff30a0f0u, 0xff40d040u, 0xffd0d040u, 0xffe04040u, 0xffd040d0u];
        CubeVertex[] vertices = new CubeVertex[24];
        ushort[] indices = new ushort[36];
        for (int face = 0; face < 6; face++)
        {
            Vector3 normal = normals[face];
            Vector3 side = MathF.Abs(normal.Y) > 0.5f ? Vector3.UnitX : Vector3.UnitY;
            Vector3 up = Vector3.Cross(normal, side);
            for (int corner = 0; corner < 4; corner++)
            {
                float u = (corner & 1) == 0 ? -0.5f : 0.5f;
                float v = (corner & 2) == 0 ? -0.5f : 0.5f;
                vertices[face * 4 + corner] = new CubeVertex { Position = normal * 0.5f + side * u + up * v, Color = colors[face] };
            }
            ushort first = (ushort)(face * 4);
            ushort[] two = [first, (ushort)(first + 1), (ushort)(first + 2), (ushort)(first + 1), (ushort)(first + 3), (ushort)(first + 2)];
            two.CopyTo(indices, face * 6);
        }
        VertexLayout layout = new VertexLayout(16, [new VertexElement("POSITION", 0, RenderVertexFormat.Float32x3, 0), new VertexElement("COLOR", 0, RenderVertexFormat.Unorm8x4, 12)]);
        return renderer.CreateMesh<CubeVertex>(vertices, layout, indices);
    }

    private void Configure(Window window)
    {
        surface?.Configure(new RenderSurfaceConfiguration { Format = surface.PreferredFormat, Usage = RenderTextureUsage.RenderAttachment, Width = window.Width, Height = window.Height });
    }
}

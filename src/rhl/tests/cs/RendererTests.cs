using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Buckminster.Rhl;
using Buckminster.Rll;
using NUnit.Framework;

namespace Buckminster.Tests;

// The RHL end to end: shader sets from their documents, materials, meshes, passes with mode selection, and releasing what was disposed or collected. Draws land in an offscreen sRGB target that is read back; colors are 0 or 1 per channel, or a known blend, so they survive the encode.
[TestFixture]
[RequiresGpu]
public class RendererTests
{
    private const RenderTextureFormat TargetFormat = RenderTextureFormat.Rgba8UnormSrgb;

    [StructLayout(LayoutKind.Sequential)]
    private struct QuadVertex
    {
        public Vector2 Position;
        public Vector2 Uv;

        public QuadVertex(float x, float y)
        {
            Position = new Vector2(x, y);
            Uv = new Vector2(x, y);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CubeVertex
    {
        public Vector3 Position;
        public uint Color;
    }

    private static readonly VertexLayout QuadLayout = new VertexLayout(16, [new VertexElement("POSITION", 0, RenderVertexFormat.Float32x2, 0), new VertexElement("TEXCOORD", 0, RenderVertexFormat.Float32x2, 8)]);

    // A unit square from (0, 0) to (1, 1), its UVs the same, so a transform places and sizes it.
    private static Mesh UnitQuad(Renderer renderer)
    {
        QuadVertex[] vertices = [new QuadVertex(0, 0), new QuadVertex(1, 0), new QuadVertex(0, 1), new QuadVertex(1, 1)];
        return renderer.CreateMesh<QuadVertex>(vertices, QuadLayout, new ushort[] { 0, 2, 1, 1, 2, 3 });
    }

    // Places the unit quad at pixel rectangle (x, y, width, height) of a target, y down; edges on pixel boundaries, so coverage is exact on every rasterizer.
    private static Matrix4x4 PixelRect(float x, float y, float width, float height, uint targetWidth, uint targetHeight)
    {
        return Matrix4x4.CreateScale(2f * width / targetWidth, -2f * height / targetHeight, 1f) * Matrix4x4.CreateTranslation(-1f + 2f * x / targetWidth, 1f - 2f * y / targetHeight, 0f);
    }

    // Sets whether renderers made within it warn about what was collected, over what the test run sets.
    private sealed class WarnCollected : IDisposable
    {
        private readonly bool before;

        public WarnCollected(bool on)
        {
            Assert.That(AppContext.TryGetSwitch(Renderer.OptionWarnCollected, out before), Is.True, "the engine's test projects set the option");
            AppContext.SetSwitch(Renderer.OptionWarnCollected, on);
        }

        public void Dispose()
        {
            AppContext.SetSwitch(Renderer.OptionWarnCollected, before);
        }
    }

    private sealed class Target : IDisposable
    {
        public RenderTexture Texture { get; }
        public RenderTextureView View { get; }

        public Target(RenderDevice device, uint width, uint height)
        {
            Texture = device.CreateTexture(new RenderTextureDescriptor { Width = width, Height = height, Format = TargetFormat, Usage = RenderTextureUsage.RenderAttachment | RenderTextureUsage.CopySrc });
            View = Texture.CreateView();
        }

        public void Dispose()
        {
            View.Destroy();
            Texture.Destroy();
        }
    }

    // One pass into the target, cleared to opaque black (or loading it, when `clear` is false), submitted.
    private static void Render(Renderer renderer, RenderDevice device, Target target, DepthTarget? depth, ModeRequest modes, Action<Pass> draw, bool clear = true)
    {
        using RenderCommandEncoder encoder = device.CreateCommandEncoder();
        using (Pass pass = renderer.BeginPass(encoder, target.View, TargetFormat, clear ? Color.Linear(0f, 0f, 0f, 1.0f) : null, depth, modes))
        {
            draw(pass);
            pass.End();
        }
        device.Queue.Submit([encoder.Finish()]);
    }

    private static byte[] Pixel(byte[] pixels, uint width, uint x, uint y)
    {
        int at = (int)((y * width + x) * 4);
        return [pixels[at], pixels[at + 1], pixels[at + 2]];
    }

    private static Texture White(Renderer renderer)
    {
        return renderer.CreateTexture<byte>(1, 1, RenderTextureFormat.Rgba8UnormSrgb, new byte[] { 255, 255, 255, 255 }, TextureContents.ColorPremultiplied);
    }

    // A few hundred textured, tinted, alpha-blended quads from two materials in one pass, overlapping, so a golden pins each draw's place, texture, tints and the draw order.
    [Test]
    public async Task Quads_Golden()
    {
        const uint size = 64;
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        byte[] pixels;
        {
            using Renderer renderer = new Renderer(context);
            using Target target = new Target(context.Device, size, size);
            // A 2x2 checker each: white and gray, white and green. sRGB-encoded texels, as color textures are.
            using Texture gray = renderer.CreateTexture<byte>(2, 2, RenderTextureFormat.Rgba8UnormSrgb, new byte[] { 255, 255, 255, 255, 128, 128, 128, 255, 128, 128, 128, 255, 255, 255, 255, 255 }, TextureContents.ColorPremultiplied);
            using Texture green = renderer.CreateTexture<byte>(2, 2, RenderTextureFormat.Rgba8UnormSrgb, new byte[] { 255, 255, 255, 255, 0, 255, 0, 255, 0, 255, 0, 255, 255, 255, 255, 255 }, TextureContents.ColorPremultiplied);
            using Sampler nearest = renderer.CreateSampler(RenderFilterMode.Nearest, RenderAddressMode.ClampToEdge);
            // Through the generated typed accessors.
            using ShaderSetQuad.Material grayMaterial = new ShaderSetQuad.Material(renderer);
            grayMaterial.SetImage(gray);
            grayMaterial.SetImageSampler(nearest);
            grayMaterial.SetTint(new Vector4(1f, 1f, 1f, 1f));
            using ShaderSetQuad.Material greenMaterial = new ShaderSetQuad.Material(renderer);
            greenMaterial.SetImage(green);
            greenMaterial.SetImageSampler(nearest);
            greenMaterial.SetTint(new Vector4(1f, 0.5f, 1f, 1f));
            using Mesh quad = UnitQuad(renderer);
            Drawable[] drawables = [new Drawable(quad, grayMaterial), new Drawable(quad, greenMaterial)];
            // Premultiplied, as colour GPU data is.
            Vector4[] tints = [Color.Linear(1f, 0f, 0f, 0.5f).Premultiply().ToVector4(), Color.Linear(0f, 0f, 1f, 1f).Premultiply().ToVector4(), Color.Linear(1f, 1f, 1f, 0.5f).Premultiply().ToVector4(), Color.Linear(1f, 1f, 0f, 1f).Premultiply().ToVector4()];
            // A fixed LCG rather than System.Random, whose sequence a runtime update may change.
            uint state = 12345;
            uint Next(uint bound)
            {
                state = state * 1664525u + 1013904223u;
                return (state >> 8) % bound;
            }
            Render(renderer, context.Device, target, null, ModeRequest.None, pass =>
            {
                for (int index = 0; index < 300; index++)
                {
                    // Even sizes, so each checker texel covers whole pixels.
                    uint width = 2 * (1 + Next(6));
                    uint height = 2 * (1 + Next(6));
                    ShaderSetQuad.DrawParameters draw = new ShaderSetQuad.DrawParameters { Transform = PixelRect(Next(size - width + 1), Next(size - height + 1), width, height, size, size), DrawTint = tints[Next((uint)tints.Length)] };
                    drawables[Next(2)].Draw(pass, draw);
                }
            });
            pixels = await RenderTest.ReadRgba8(context, demesne, target.Texture);
        }
        await RenderTest.Settle(context, demesne);
        Golden.Check("quads", pixels, (int)size, (int)size, tolerance: 2);
    }

    // A write into part of a texture replaces exactly that region: a 2x2 white texture with its top-right texel rewritten red, drawn over a 4x4 target with nearest sampling, so each texel covers a 2x2 block.
    [Test]
    public async Task Texture_WriteReplacesARegion()
    {
        const uint size = 4;
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        byte[] pixels;
        {
            using Renderer renderer = new Renderer(context);
            using Target target = new Target(context.Device, size, size);
            using Texture texture = renderer.CreateTexture<byte>(2, 2, RenderTextureFormat.Rgba8UnormSrgb, new byte[] { 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255 }, TextureContents.ColorPremultiplied);
            texture.Write<byte>(new Rect2U(new Vector2U(1, 0), new Vector2U(2, 1)), new byte[] { 255, 0, 0, 255 });
            Assert.Throws<ArgumentOutOfRangeException>(() => texture.Write<byte>(new Rect2U(new Vector2U(1, 1), new Vector2U(3, 2)), new byte[8]));
            // Short of a texel: refused at the call on every host, rather than by WebGPU validation that reaches the browser only later.
            Assert.Throws<ArgumentException>(() => texture.Write<byte>(new Rect2U(new Vector2U(0, 0), new Vector2U(1, 1)), new byte[3]));
            using Sampler nearest = renderer.CreateSampler(RenderFilterMode.Nearest, RenderAddressMode.ClampToEdge);
            using ShaderSetQuad.Material material = new ShaderSetQuad.Material(renderer);
            material.SetImage(texture);
            material.SetImageSampler(nearest);
            material.SetTint(new Vector4(1f, 1f, 1f, 1f));
            using Mesh quad = UnitQuad(renderer);
            Drawable drawable = new Drawable(quad, material);
            Render(renderer, context.Device, target, null, ModeRequest.None, pass =>
            {
                drawable.Draw(pass, new ShaderSetQuad.DrawParameters { Transform = PixelRect(0, 0, size, size, size, size), DrawTint = new Vector4(1f, 1f, 1f, 1f) });
            });
            pixels = await RenderTest.ReadRgba8(context, demesne, target.Texture);
        }
        await RenderTest.Settle(context, demesne);
        // The quad's UV origin is its top-left corner, so the texture lands upright.
        byte[] red = [255, 0, 0];
        byte[] white = [255, 255, 255];
        byte[][] expected = [white, red, white, white];
        uint[][] probes = [[0, 0], [3, 0], [0, 3], [3, 3]];
        for (int index = 0; index < probes.Length; index++)
        {
            Assert.That(Pixel(pixels, size, probes[index][0], probes[index][1]), Is.EqualTo(expected[index]), $"pixel ({probes[index][0]}, {probes[index][1]})");
        }
    }

    // An image is uploaded unchanged, in the format its contents pick. Drawn with premultiplied blending into an sRGB target, nearest sampling, one texel per pixel: an opaque mid-grey (128) comes back as 128 from either colour upload, which samples it as sRGB, and as the encoding of 128/255 from a Data upload, which samples the byte unconverted; a half-transparent white comes back as Texels.PremultiplyRgba8Srgb makes it when premultiplied first, and as full white when uploaded straight, since nothing premultiplied it.
    [Test]
    public async Task CreateTexture_FromImage_UploadsUnchanged()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        Rgba8[] straight = [new Rgba8(128, 128, 128, 255), new Rgba8(255, 255, 255, 128)];
        Image<Rgba8> premultipliedImage = new Image<Rgba8>(2, 1, straight);
        Texels.PremultiplyRgba8Srgb(premultipliedImage.Pixels);
        (Image<Rgba8> Image, TextureContents Contents)[] uploads = [(premultipliedImage, TextureContents.ColorPremultiplied), (new Image<Rgba8>(2, 1, straight), TextureContents.ColorStraight), (new Image<Rgba8>(2, 1, straight), TextureContents.Data)];
        List<byte[]> drawn = new List<byte[]>();
        {
            using Renderer renderer = new Renderer(context);
            using Sampler nearest = renderer.CreateSampler(RenderFilterMode.Nearest, RenderAddressMode.ClampToEdge);
            using Mesh quad = UnitQuad(renderer);
            foreach ((Image<Rgba8> image, TextureContents contents) in uploads)
            {
                Rgba8[] before = image.Pixels.ToArray();
                using Target target = new Target(context.Device, 2, 1);
                using Texture texture = renderer.CreateTexture(image, contents);
                Assert.That(texture.Contents, Is.EqualTo(contents));
                Assert.That(image.Pixels.ToArray(), Is.EqualTo(before), "the image is left unchanged");
                using ShaderSetQuad.Material material = new ShaderSetQuad.Material(renderer);
                material.SetImage(texture);
                material.SetImageSampler(nearest);
                material.SetTint(Vector4.One);
                Drawable drawable = new Drawable(quad, material);
                Render(renderer, context.Device, target, null, ModeRequest.None, pass =>
                {
                    drawable.Draw(pass, new ShaderSetQuad.DrawParameters { Transform = PixelRect(0, 0, 2, 1, 2, 1), DrawTint = Vector4.One });
                });
                drawn.Add(await RenderTest.ReadRgba8(context, demesne, target.Texture));
            }
        }
        await RenderTest.Settle(context, demesne);
        Rgba8 half = premultipliedImage.PixelGet(1, 0);
        byte dataGrey = (byte)Math.Round(Color.SrgbFromLinear(128 / 255f) * 255);
        Assert.That(Pixel(drawn[0], 2, 0, 0), Is.EqualTo(new byte[] { 128, 128, 128 }).Within(1), "premultiplied, opaque");
        Assert.That(Pixel(drawn[0], 2, 1, 0), Is.EqualTo(new[] { half.R, half.G, half.B }).Within(1), "premultiplied, half-transparent");
        Assert.That(half.R, Is.LessThan(250), "premultiplying darkened the half-transparent white");
        Assert.That(Pixel(drawn[1], 2, 0, 0), Is.EqualTo(new byte[] { 128, 128, 128 }).Within(1), "straight, opaque");
        Assert.That(Pixel(drawn[1], 2, 1, 0), Is.EqualTo(new byte[] { 255, 255, 255 }).Within(1), "straight, half-transparent: uploaded unpremultiplied");
        Assert.That(Pixel(drawn[2], 2, 0, 0), Is.EqualTo(new[] { dataGrey, dataGrey, dataGrey }).Within(1), "data, opaque");
    }

    // Three bytes for one RGBA8 texel are refused by the write, once the GPU texture exists.
    [Test]
    public async Task Texture_RefusedByItsWrite_IsReleased()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        {
            using Renderer renderer = new Renderer(context);
            Assert.Throws<ArgumentException>(() => renderer.CreateTexture<byte>(1, 1, RenderTextureFormat.Rgba8UnormSrgb, new byte[3], TextureContents.ColorPremultiplied));
            Assert.That(renderer.Entries.ReleasesQueued, Is.EqualTo(2), "the refused texture and its view");
        }
        await RenderTest.Settle(context, demesne);
    }

    private static Image<Rgba8> Solid(uint width, uint height, Rgba8 color)
    {
        Image<Rgba8> image = new Image<Rgba8>(width, height);
        image.Pixels.Fill(color);
        return image;
    }

    private static readonly Rgba8 Red = new Rgba8(255, 0, 0, 255);
    private static readonly Rgba8 Green = new Rgba8(0, 255, 0, 255);
    private static readonly Rgba8 Blue = new Rgba8(0, 0, 255, 255);

    // The pixels of a `size` by `size` target that the whole of `texture` is drawn over, through `sampler`.
    private static async Task<byte[]> DrawnAt(Renderer renderer, RenderContext context, Demesne demesne, Texture texture, Sampler sampler, uint size)
    {
        using Target target = new Target(context.Device, size, size);
        using ShaderSetQuad.Material material = new ShaderSetQuad.Material(renderer);
        material.SetImage(texture);
        material.SetImageSampler(sampler);
        material.SetTint(Vector4.One);
        using Mesh quad = UnitQuad(renderer);
        Render(renderer, context.Device, target, null, ModeRequest.None, pass =>
        {
            new Drawable(quad, material).Draw(pass, new ShaderSetQuad.DrawParameters { Transform = PixelRect(0, 0, size, size, size, size), DrawTint = Vector4.One });
        });
        return await RenderTest.ReadRgba8(context, demesne, target.Texture);
    }

    // Each level a colour of its own, so the pixel drawn says which level it came from. The second texture's levels stop at 2x2, and drawn smaller it keeps showing that one.
    [Test]
    public async Task Texture_Levels_ShowAtTheirOwnSizes()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        List<(uint Size, string Texture, Rgba8 Expected, byte[] Drawn)> cases = new List<(uint, string, Rgba8, byte[])>();
        {
            using Renderer renderer = new Renderer(context);
            // The nearer level alone, so a GPU that rounds between levels a little differently shows the same one.
            using Sampler sampler = renderer.CreateSampler(RenderFilterMode.Linear, RenderFilterMode.Linear, RenderMipmapFilterMode.Nearest, RenderAddressMode.ClampToEdge);
            using Texture whole = renderer.CreateTexture([Solid(4, 4, Red), Solid(2, 2, Green), Solid(1, 1, Blue)], TextureContents.ColorPremultiplied);
            using Texture shorter = renderer.CreateTexture([Solid(4, 4, Red), Solid(2, 2, Green)], TextureContents.ColorPremultiplied);
            Assert.That(whole.MipLevelCount, Is.EqualTo(3));
            Assert.That(shorter.MipLevelCount, Is.EqualTo(2));
            foreach ((uint size, Rgba8 wholeShows, Rgba8 shorterShows) in new[] { (8u, Red, Red), (4u, Red, Red), (2u, Green, Green), (1u, Blue, Green) })
            {
                cases.Add((size, "whole", wholeShows, await DrawnAt(renderer, context, demesne, whole, sampler, size)));
                cases.Add((size, "shorter", shorterShows, await DrawnAt(renderer, context, demesne, shorter, sampler, size)));
            }
        }
        await RenderTest.Settle(context, demesne);
        foreach ((uint size, string texture, Rgba8 expected, byte[] drawn) in cases)
        {
            Assert.That(Pixel(drawn, size, 0, 0), Is.EqualTo(new[] { expected.R, expected.G, expected.B }).Within(2), $"the {texture} chain drawn at {size}x{size}");
        }
    }

    // Every combination of the three filters, and the one-filter form, told apart by three drawings: a checker of single texels enlarged, which only a linear magnify filter blurs; the checker halved, each pixel's centre on a corner of four texels, which only a linear minify filter averages; and two solid levels between their sizes, which only a linear mip filter blends.
    [Test]
    public async Task Sampler_EachFilterActsInItsOwnCase()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        List<(string Sampler, (bool, bool, bool) Expected, (bool, bool, bool) Seen)> cases = new List<(string, (bool, bool, bool), (bool, bool, bool))>();
        // Whether a pixel is a mix of what the texels hold, whose channels are all 0 or 1.
        static bool Mixed(byte[] pixels)
        {
            return Array.Exists(pixels, channel => channel is > 20 and < 235);
        }
        {
            using Renderer renderer = new Renderer(context);
            Image<Rgba8> checkerImage = new Image<Rgba8>(4, 4);
            for (uint y = 0; y < 4; y++)
            {
                for (uint x = 0; x < 4; x++)
                {
                    checkerImage.PixelSet(x, y, (x + y) % 2 == 0 ? new Rgba8(255, 255, 255, 255) : new Rgba8(0, 0, 0, 255));
                }
            }
            using Texture checker = renderer.CreateTexture(checkerImage, TextureContents.ColorPremultiplied);
            using Texture levels = renderer.CreateTexture([Solid(4, 4, Red), Solid(2, 2, Green), Solid(1, 1, Blue)], TextureContents.ColorPremultiplied);
            async Task Check(string name, Sampler sampler, (bool, bool, bool) expected)
            {
                bool magnified = Mixed(await DrawnAt(renderer, context, demesne, checker, sampler, 16));
                bool minified = Mixed(await DrawnAt(renderer, context, demesne, checker, sampler, 2));
                bool betweenLevels = Mixed(await DrawnAt(renderer, context, demesne, levels, sampler, 3));
                cases.Add((name, expected, (magnified, minified, betweenLevels)));
            }
            foreach (RenderFilterMode magnify in Enum.GetValues<RenderFilterMode>())
            {
                foreach (RenderFilterMode minify in Enum.GetValues<RenderFilterMode>())
                {
                    foreach (RenderMipmapFilterMode mip in Enum.GetValues<RenderMipmapFilterMode>())
                    {
                        using Sampler sampler = renderer.CreateSampler(magnify, minify, mip, RenderAddressMode.ClampToEdge);
                        await Check($"magnify {magnify}, minify {minify}, mip {mip}", sampler, (magnify == RenderFilterMode.Linear, minify == RenderFilterMode.Linear, mip == RenderMipmapFilterMode.Linear));
                    }
                }
                using Sampler one = renderer.CreateSampler(magnify, RenderAddressMode.ClampToEdge);
                bool linear = magnify == RenderFilterMode.Linear;
                await Check($"{magnify} throughout", one, (linear, linear, linear));
            }
        }
        await RenderTest.Settle(context, demesne);
        foreach ((string sampler, (bool, bool, bool) expected, (bool, bool, bool) seen) in cases)
        {
            Assert.That(seen, Is.EqualTo(expected), $"{sampler}: whether magnifying, minifying and going between levels mixed texels");
        }
    }

    // One image at twice its size, its own, half and a quarter, crisp close up and smooth far away. Its cells are checkers of single texels, so the first two show those with hard edges, and the smaller ones their average, which the levels hold, with no texel standing out.
    [Test]
    public async Task Levels_Golden()
    {
        const uint width = 64;
        const uint height = 32;
        const uint cells = 4;
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        byte[] pixels;
        {
            using Renderer renderer = new Renderer(context);
            using Target target = new Target(context.Device, width, height);
            byte half = (byte)MathF.Round(Color.SrgbFromLinear(0.5f) * 255f);
            Image<Rgba8>[] levels = new Image<Rgba8>[3];
            for (int level = 0; level < levels.Length; level++)
            {
                uint size = 16u >> level;
                levels[level] = new Image<Rgba8>(size, size);
                for (uint y = 0; y < size; y++)
                {
                    for (uint x = 0; x < size; x++)
                    {
                        uint column = x * cells / size;
                        uint row = y * cells / size;
                        // Half the texels lit at full size, all of them half as bright below it.
                        byte lit = level > 0 ? half : (byte)((x + y) % 2 == 0 ? 255 : 0);
                        // Cells differ from their neighbours in which channels light up.
                        uint color = 1 + (column + 3 * row) % 7;
                        levels[level].PixelSet(x, y, new Rgba8((color & 1) != 0 ? lit : (byte)0, (color & 2) != 0 ? lit : (byte)0, (color & 4) != 0 ? lit : (byte)0, 255));
                    }
                }
            }
            using Texture texture = renderer.CreateTexture(levels, TextureContents.ColorPremultiplied);
            using Sampler sampler = renderer.CreateSampler(magnify: RenderFilterMode.Nearest, minify: RenderFilterMode.Linear, mip: RenderMipmapFilterMode.Linear, RenderAddressMode.ClampToEdge);
            using ShaderSetQuad.Material material = new ShaderSetQuad.Material(renderer);
            material.SetImage(texture);
            material.SetImageSampler(sampler);
            material.SetTint(Vector4.One);
            using Mesh quad = UnitQuad(renderer);
            Drawable drawable = new Drawable(quad, material);
            Render(renderer, context.Device, target, null, ModeRequest.None, pass =>
            {
                float x = 0;
                foreach (float size in new[] { 32f, 16f, 8f, 4f })
                {
                    drawable.Draw(pass, new ShaderSetQuad.DrawParameters { Transform = PixelRect(x, 0, size, size, width, height), DrawTint = Vector4.One });
                    x += size;
                }
            });
            pixels = await RenderTest.ReadRgba8(context, demesne, target.Texture);
        }
        await RenderTest.Settle(context, demesne);
        Golden.Check("levels", pixels, (int)width, (int)height, tolerance: 2);
    }

    [Test]
    public async Task Texture_LevelsThatDontFitTogether_AreRefusedBeforeAnythingIsMade()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        {
            using Renderer renderer = new Renderer(context);
            // Odd sizes round down, and the shorter side stays at 1.
            using (Texture odd = renderer.CreateTexture([Solid(5, 3, Red), Solid(2, 1, Red), Solid(1, 1, Red)], TextureContents.ColorPremultiplied))
            {
                Assert.That((odd.Width, odd.Height, odd.MipLevelCount), Is.EqualTo((5u, 3u, 3u)));
            }
            renderer.Pump();
            string Refused(params Image<Rgba8>[] levels)
            {
                return Assert.Throws<ArgumentException>(() => renderer.CreateTexture(levels, TextureContents.ColorPremultiplied))!.Message;
            }
            Assert.That(Refused(), Does.Contain("no levels"));
            Assert.That(Refused(new Image<Rgba8>(0, 4)), Does.Contain("0x4"));
            Assert.That(Refused(Solid(5, 3, Red), Solid(3, 1, Red)), Does.Contain("levels[1]").And.Contain("3x1").And.Contain("2x1"));
            Assert.That(Refused(Solid(5, 3, Red), Solid(2, 1, Red), Solid(1, 0, Red)), Does.Contain("levels[2]").And.Contain("1x0").And.Contain("1x1"));
            Assert.That(Refused(Solid(5, 3, Red), Solid(2, 1, Red), Solid(1, 1, Red), Solid(1, 1, Red)), Does.Contain("at most 3").And.Contain("4 were given"));
            Assert.That(renderer.Entries.ReleasesQueued, Is.EqualTo(0), "nothing was made, so nothing awaits release");
        }
        await RenderTest.Settle(context, demesne);
    }

    [Test]
    public async Task Texture_WriteWithSeveralLevels_IsRefused()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        {
            using Renderer renderer = new Renderer(context);
            using Texture texture = renderer.CreateTexture([Solid(2, 2, Red), Solid(1, 1, Red)], TextureContents.ColorPremultiplied);
            InvalidOperationException refused = Assert.Throws<InvalidOperationException>(() => texture.Write<Rgba8>(new Rect2U(new Vector2U(0, 0), new Vector2U(1, 1)), [Green]))!;
            Assert.That(refused.Message, Does.Contain("2 mip levels"));
        }
        await RenderTest.Settle(context, demesne);
    }

    // A cube turned toward the camera under a perspective projection, its faces in solid colors, drawn with the depth test, so a golden pins the transform's convention and that near faces hide far ones.
    [Test]
    public async Task Cube_Golden()
    {
        const uint size = 64;
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        byte[] pixels;
        {
            using Renderer renderer = new Renderer(context);
            using Target target = new Target(context.Device, size, size);
            using DepthTarget depth = renderer.CreateDepthTarget(size, size);
            ShaderSet set = renderer.LoadShaderSet(ShaderSetCube.Document);
            using Material material = set.CreateMaterial();
            using Mesh cube = Cube(renderer);
            Drawable drawable = new Drawable(cube, material);
            Matrix4x4 model = Matrix4x4.CreateRotationY(0.6f) * Matrix4x4.CreateRotationX(0.45f);
            Matrix4x4 view = Matrix4x4.CreateLookAt(new Vector3(0f, 0f, 3f), Vector3.Zero, Vector3.UnitY);
            Matrix4x4 projection = Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.5f, 10f);
            Render(renderer, context.Device, target, depth, ModeRequest.None, pass =>
            {
                drawable.Draw(pass, new ShaderSetCube.DrawParameters { Transform = model * view * projection });
            });
            pixels = await RenderTest.ReadRgba8(context, demesne, target.Texture);
        }
        await RenderTest.Settle(context, demesne);
        Golden.Check("cube", pixels, (int)size, (int)size, tolerance: 2);
    }

    // Six faces of a cube from -0.5 to 0.5, each four vertices of one packed color (RGBA bytes, read as Unorm8x4). Each face is inset from the cube's edges, so no two faces share an edge: on a shared edge both faces cover a pixel at the same depth, and which wins is the rasterizer's rounding, which differs between lavapipe and SwiftShader.
    private static Mesh Cube(Renderer renderer)
    {
        Vector3[] normals = [Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ];
        uint[] colors = [0xff0000ffu, 0xff00ffffu, 0xff00ff00u, 0xffffff00u, 0xffff0000u, 0xffff00ffu];
        CubeVertex[] vertices = new CubeVertex[24];
        ushort[] indices = new ushort[36];
        for (int face = 0; face < 6; face++)
        {
            Vector3 normal = normals[face];
            Vector3 side = MathF.Abs(normal.Y) > 0.5f ? Vector3.UnitX : Vector3.UnitY;
            Vector3 up = Vector3.Cross(normal, side);
            for (int corner = 0; corner < 4; corner++)
            {
                float u = (corner & 1) == 0 ? -0.45f : 0.45f;
                float v = (corner & 2) == 0 ? -0.45f : 0.45f;
                vertices[face * 4 + corner] = new CubeVertex { Position = normal * 0.5f + side * u + up * v, Color = colors[face] };
            }
            ushort first = (ushort)(face * 4);
            ushort[] quad = [first, (ushort)(first + 1), (ushort)(first + 2), (ushort)(first + 1), (ushort)(first + 3), (ushort)(first + 2)];
            quad.CopyTo(indices, face * 6);
        }
        VertexLayout layout = new VertexLayout(16, [new VertexElement("POSITION", 0, RenderVertexFormat.Float32x3, 0), new VertexElement("COLOR", 0, RenderVertexFormat.Unorm8x4, 12)]);
        return renderer.CreateMesh<CubeVertex>(vertices, layout, indices);
    }

    // A draw takes the material as it is: a tint changed between two draws of one pass gives two colors.
    [Test]
    public async Task Material_ChangedBetweenDraws_EachDrawKeepsItsValues()
    {
        const uint width = 8;
        const uint height = 4;
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        byte[] pixels;
        {
            using Renderer renderer = new Renderer(context);
            using Target target = new Target(context.Device, width, height);
            ShaderSet set = renderer.LoadShaderSet(ShaderSetQuad.Document);
            using Texture white = White(renderer);
            using Sampler sampler = renderer.CreateSampler(RenderFilterMode.Nearest, RenderAddressMode.ClampToEdge);
            using Material material = set.CreateMaterial();
            material.SetTexture("image", white);
            material.SetSampler("imageSampler", sampler);
            using Mesh quad = UnitQuad(renderer);
            Drawable drawable = new Drawable(quad, material);
            Render(renderer, context.Device, target, null, ModeRequest.None, pass =>
            {
                material.Set("tint", new Vector4(1f, 0f, 0f, 1f));
                drawable.Draw(pass, new ShaderSetQuad.DrawParameters { Transform = PixelRect(0, 0, 4, 4, width, height), DrawTint = Vector4.One });
                material.Set("tint", new Vector4(0f, 0f, 1f, 1f));
                drawable.Draw(pass, new ShaderSetQuad.DrawParameters { Transform = PixelRect(4, 0, 4, 4, width, height), DrawTint = Vector4.One });
            });
            pixels = await RenderTest.ReadRgba8(context, demesne, target.Texture);
        }
        await RenderTest.Settle(context, demesne);
        Assert.That(Pixel(pixels, width, 1, 1), Is.EqualTo(new byte[] { 255, 0, 0 }));
        Assert.That(Pixel(pixels, width, 6, 2), Is.EqualTo(new byte[] { 0, 0, 255 }));
    }

    // A quad's two triangles over (x0, y0)-(x1, y1) in the unit square, as transient data drawn with the unit-square-to-target transform; three triangles' worth of indices for the first, so the next mesh's 16-bit indices start unaligned unless the arena pads them.
    private static Mesh TransientQuad(Pass pass, float x0, float y0, float x1, float y1, bool oddIndexCount)
    {
        QuadVertex[] vertices = [new QuadVertex(x0, y0), new QuadVertex(x1, y0), new QuadVertex(x0, y1), new QuadVertex(x1, y1)];
        ushort[] indices = oddIndexCount ? [0, 2, 1, 1, 2, 3, 3, 3, 3] : [0, 2, 1, 1, 2, 3];
        return pass.CreateMeshTransient<QuadVertex>(vertices, QuadLayout, indices);
    }

    // Transient meshes of one pass share its arenas, each at its own offset, and draw interleaved with a regular mesh.
    [Test]
    public async Task MeshTransient_ManyInOnePass_EachLandsBesideARegularMesh()
    {
        const uint width = 16;
        const uint height = 4;
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        byte[] pixels;
        {
            using Renderer renderer = new Renderer(context);
            using Target target = new Target(context.Device, width, height);
            ShaderSet set = renderer.LoadShaderSet(ShaderSetQuad.Document);
            using Texture white = White(renderer);
            using Sampler sampler = renderer.CreateSampler(RenderFilterMode.Nearest, RenderAddressMode.ClampToEdge);
            using Material material = set.CreateMaterial();
            material.SetTexture("image", white);
            material.SetSampler("imageSampler", sampler);
            material.Set("tint", Vector4.One);
            using Mesh quad = UnitQuad(renderer);
            Matrix4x4 whole = PixelRect(0, 0, width, height, width, height);
            Vector4[] colors = [new Vector4(1f, 0f, 0f, 1f), new Vector4(0f, 1f, 0f, 1f), new Vector4(0f, 0f, 1f, 1f), new Vector4(1f, 1f, 0f, 1f)];
            Render(renderer, context.Device, target, null, ModeRequest.None, pass =>
            {
                for (int index = 0; index < 4; index++)
                {
                    Mesh mesh = TransientQuad(pass, index / 4f, 0f, (index + 1) / 4f, 1f, index % 2 == 0);
                    new Drawable(mesh, material).Draw(pass, new ShaderSetQuad.DrawParameters { Transform = whole, DrawTint = colors[index] });
                    if (index == 1)
                    {
                        // The regular mesh over the first quarter's top row, between transient draws.
                        new Drawable(quad, material).Draw(pass, new ShaderSetQuad.DrawParameters { Transform = PixelRect(0, 0, 4, 1, width, height), DrawTint = Vector4.One });
                    }
                }
            });
            pixels = await RenderTest.ReadRgba8(context, demesne, target.Texture);
        }
        await RenderTest.Settle(context, demesne);
        Assert.That(Pixel(pixels, width, 1, 0), Is.EqualTo(new byte[] { 255, 255, 255 }), "the regular mesh");
        Assert.That(Pixel(pixels, width, 1, 2), Is.EqualTo(new byte[] { 255, 0, 0 }));
        Assert.That(Pixel(pixels, width, 5, 2), Is.EqualTo(new byte[] { 0, 255, 0 }));
        Assert.That(Pixel(pixels, width, 9, 2), Is.EqualTo(new byte[] { 0, 0, 255 }));
        Assert.That(Pixel(pixels, width, 13, 2), Is.EqualTo(new byte[] { 255, 255, 0 }));
    }

    // Queue writes all run before the submit, so each pass's transient data must live in buffers of its own: two passes in one encoder, one submit, each drawing its own data.
    [Test]
    public async Task MeshTransient_TwoPassesOneSubmit_EachDrawsItsOwnData()
    {
        const uint width = 8;
        const uint height = 4;
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        byte[] pixels;
        {
            using Renderer renderer = new Renderer(context);
            using Target target = new Target(context.Device, width, height);
            ShaderSet set = renderer.LoadShaderSet(ShaderSetQuad.Document);
            using Texture white = White(renderer);
            using Sampler sampler = renderer.CreateSampler(RenderFilterMode.Nearest, RenderAddressMode.ClampToEdge);
            using Material material = set.CreateMaterial();
            material.SetTexture("image", white);
            material.SetSampler("imageSampler", sampler);
            material.Set("tint", Vector4.One);
            Matrix4x4 whole = PixelRect(0, 0, width, height, width, height);
            using RenderCommandEncoder encoder = context.Device.CreateCommandEncoder();
            using (Pass first = renderer.BeginPass(encoder, target.View, TargetFormat, Color.Linear(0f, 0f, 0f, 1.0f), null, ModeRequest.None))
            {
                new Drawable(TransientQuad(first, 0f, 0f, 0.5f, 1f, false), material).Draw(first, new ShaderSetQuad.DrawParameters { Transform = whole, DrawTint = new Vector4(1f, 0f, 0f, 1f) });
                first.End();
            }
            using (Pass second = renderer.BeginPass(encoder, target.View, TargetFormat, null, null, ModeRequest.None))
            {
                new Drawable(TransientQuad(second, 0.5f, 0f, 1f, 1f, false), material).Draw(second, new ShaderSetQuad.DrawParameters { Transform = whole, DrawTint = new Vector4(0f, 1f, 0f, 1f) });
                second.End();
            }
            context.Device.Queue.Submit([encoder.Finish()]);
            pixels = await RenderTest.ReadRgba8(context, demesne, target.Texture);
        }
        await RenderTest.Settle(context, demesne);
        Assert.That(Pixel(pixels, width, 1, 1), Is.EqualTo(new byte[] { 255, 0, 0 }));
        Assert.That(Pixel(pixels, width, 6, 1), Is.EqualTo(new byte[] { 0, 255, 0 }));
    }

    [Test]
    public async Task MeshTransient_DrawnInAnotherPassOrAfterEnd_Throws()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        {
            using Renderer renderer = new Renderer(context);
            using Target target = new Target(context.Device, 4, 4);
            ShaderSet set = renderer.LoadShaderSet(ShaderSetQuad.Document);
            using Material material = set.CreateMaterial();
            using RenderCommandEncoder encoder = context.Device.CreateCommandEncoder();
            Mesh mesh;
            using (Pass first = renderer.BeginPass(encoder, target.View, TargetFormat, null, null, ModeRequest.None))
            {
                mesh = TransientQuad(first, 0f, 0f, 1f, 1f, false);
                first.End();
                Assert.Throws<InvalidOperationException>(() => TransientQuad(first, 0f, 0f, 1f, 1f, false));
            }
            using (Pass second = renderer.BeginPass(encoder, target.View, TargetFormat, null, null, ModeRequest.None))
            {
                Assert.Throws<InvalidOperationException>(() => new Drawable(mesh, material).Draw(second, new ShaderSetQuad.DrawParameters { Transform = Matrix4x4.Identity, DrawTint = Vector4.One }));
            }
        }
        await RenderTest.Settle(context, demesne);
    }

    // A material drawn once keeps a snapshot of its bind group; a texture disposed after that must still be refused, not bound destroyed.
    [Test]
    public async Task Material_TextureDisposedAfterADraw_IsRefusedAtTheNextDraw()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        {
            using Renderer renderer = new Renderer(context);
            using Target target = new Target(context.Device, 4, 4);
            ShaderSet set = renderer.LoadShaderSet(ShaderSetQuad.Document);
            Texture texture = White(renderer);
            using Sampler sampler = renderer.CreateSampler(RenderFilterMode.Nearest, RenderAddressMode.ClampToEdge);
            using Material material = set.CreateMaterial();
            material.SetTexture("image", texture);
            material.SetSampler("imageSampler", sampler);
            using Mesh quad = UnitQuad(renderer);
            Drawable drawable = new Drawable(quad, material);
            ShaderSetQuad.DrawParameters parameters = new ShaderSetQuad.DrawParameters { Transform = Matrix4x4.Identity, DrawTint = Vector4.One };
            Render(renderer, context.Device, target, null, ModeRequest.None, pass => drawable.Draw(pass, parameters));
            texture.Dispose();
            Render(renderer, context.Device, target, null, ModeRequest.None, pass =>
            {
                InvalidOperationException refused = Assert.Throws<InvalidOperationException>(() => drawable.Draw(pass, parameters))!;
                Assert.That(refused.Message, Does.Contain("'image' was disposed"));
            });
        }
        await RenderTest.Settle(context, demesne);
    }

    // A translucent texel (straight red at alpha 128, premultiplied for upload to byte 187, linear 0.4969) times a translucent premultiplied tint (white at 0.5), over opaque blue: colour GPU data is premultiplied and the shader only multiplies, so red is 0.4969 · 0.5 over blue kept at 0.75. Premultiplying twice anywhere would land near half that red.
    [Test]
    public async Task Blend_PremultipliedTexelTimesPremultipliedTint_LandsOnTheHandComputedPixel()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        byte[] pixels;
        {
            using Renderer renderer = new Renderer(context);
            using Target target = new Target(context.Device, 4, 4);
            byte[] texel = [255, 0, 0, 128];
            Texels.PremultiplyRgba8Srgb(texel);
            using Texture texture = renderer.CreateTexture<byte>(1, 1, RenderTextureFormat.Rgba8UnormSrgb, texel, TextureContents.ColorPremultiplied);
            using Sampler sampler = renderer.CreateSampler(RenderFilterMode.Nearest, RenderAddressMode.ClampToEdge);
            using ShaderSetQuad.Material material = new ShaderSetQuad.Material(renderer);
            material.SetImage(texture);
            material.SetImageSampler(sampler);
            material.SetTint(Color.Linear(1f, 1f, 1f, 0.5f).Premultiply().ToVector4());
            using Mesh quad = UnitQuad(renderer);
            using RenderCommandEncoder encoder = context.Device.CreateCommandEncoder();
            using (Pass pass = renderer.BeginPass(encoder, target.View, TargetFormat, Color.Linear(0f, 0f, 1.0f, 1.0f), null, ModeRequest.None))
            {
                new Drawable(quad, material).Draw(pass, new ShaderSetQuad.DrawParameters { Transform = PixelRect(0, 0, 4, 4, 4, 4), DrawTint = Vector4.One });
                pass.End();
            }
            context.Device.Queue.Submit([encoder.Finish()]);
            pixels = await RenderTest.ReadRgba8(context, demesne, target.Texture);
        }
        await RenderTest.Settle(context, demesne);
        byte[] pixel = Pixel(pixels, 4, 1, 1);
        Assert.That((int)pixel[0], Is.InRange(136, 138), "red: linear 0.2485, encoded 137");
        Assert.That((int)pixel[1], Is.Zero);
        Assert.That((int)pixel[2], Is.InRange(224, 226), "blue: linear 0.75, encoded");
    }

    // The dark fringe premultiplied alpha exists to prevent: opaque red beside a fully transparent texel, filtered linearly over black. Premultiplied, a pixel a quarter of the way across blends 0.75 red at alpha 0.75, landing at 0.75 red; filtering straight texels would drag the colour toward the transparent texel's black, landing at 0.5625.
    [Test]
    public async Task Blend_FilteredBesideATransparentTexel_HasNoDarkFringe()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        byte[] pixels;
        {
            using Renderer renderer = new Renderer(context);
            using Target target = new Target(context.Device, 4, 1);
            using Texture texture = renderer.CreateTexture<byte>(2, 1, RenderTextureFormat.Rgba8UnormSrgb, new byte[] { 255, 0, 0, 255, 0, 0, 0, 0 }, TextureContents.ColorPremultiplied);
            using Sampler linear = renderer.CreateSampler(RenderFilterMode.Linear, RenderAddressMode.ClampToEdge);
            using ShaderSetQuad.Material material = new ShaderSetQuad.Material(renderer);
            material.SetImage(texture);
            material.SetImageSampler(linear);
            material.SetTint(Vector4.One);
            using Mesh quad = UnitQuad(renderer);
            Render(renderer, context.Device, target, null, ModeRequest.None, pass =>
            {
                new Drawable(quad, material).Draw(pass, new ShaderSetQuad.DrawParameters { Transform = PixelRect(0, 0, 4, 1, 4, 1), DrawTint = Vector4.One });
            });
            pixels = await RenderTest.ReadRgba8(context, demesne, target.Texture);
        }
        await RenderTest.Settle(context, demesne);
        Assert.That((int)Pixel(pixels, 4, 1, 0)[0], Is.InRange(224, 226), "linear 0.75, not straight filtering's 0.5625 (198)");
        Assert.That((int)Pixel(pixels, 4, 2, 0)[0], Is.InRange(136, 138), "linear 0.25, not straight filtering's 0.0625 (70)");
    }

    // The same half-transparent red over blue, as straight colour through a straight set and as premultiplied colour through a premultiplied one, lands on the same pixel: the two blend modes' factors.
    [Test]
    public async Task Blend_StraightAndPremultiplied_AgreeOnEquivalentColour()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        byte[] pixels;
        {
            using Renderer renderer = new Renderer(context);
            using Target target = new Target(context.Device, 8, 4);
            using Texture white = White(renderer);
            using Sampler sampler = renderer.CreateSampler(RenderFilterMode.Nearest, RenderAddressMode.ClampToEdge);
            using ShaderSetQuad.Material premultiplied = new ShaderSetQuad.Material(renderer);
            using ShaderSetStraight.Material straight = new ShaderSetStraight.Material(renderer);
            premultiplied.SetImage(white);
            premultiplied.SetImageSampler(sampler);
            premultiplied.SetTint(Color.Linear(1f, 0f, 0f, 0.5f).Premultiply().ToVector4());
            straight.SetImage(white);
            straight.SetImageSampler(sampler);
            straight.SetTint(new Vector4(1f, 0f, 0f, 0.5f));
            using Mesh quad = UnitQuad(renderer);
            using RenderCommandEncoder encoder = context.Device.CreateCommandEncoder();
            using (Pass pass = renderer.BeginPass(encoder, target.View, TargetFormat, Color.Linear(0f, 0f, 1.0f, 1.0f), null, ModeRequest.None))
            {
                new Drawable(quad, premultiplied).Draw(pass, new ShaderSetQuad.DrawParameters { Transform = PixelRect(0, 0, 4, 4, 8, 4), DrawTint = Vector4.One });
                new Drawable(quad, straight).Draw(pass, new ShaderSetStraight.DrawParameters { Transform = PixelRect(4, 0, 4, 4, 8, 4), DrawTint = Vector4.One });
                pass.End();
            }
            context.Device.Queue.Submit([encoder.Finish()]);
            pixels = await RenderTest.ReadRgba8(context, demesne, target.Texture);
        }
        await RenderTest.Settle(context, demesne);
        // Linear 0.5 encodes to 187.5, which rasterizers round either way.
        byte[] pixel = Pixel(pixels, 8, 1, 1);
        Assert.That((int)pixel[0], Is.InRange(187, 188));
        Assert.That((int)pixel[1], Is.Zero);
        Assert.That((int)pixel[2], Is.InRange(187, 188));
        Assert.That(Pixel(pixels, 8, 5, 1), Is.EqualTo(pixel), "both blend modes land on the same pixel");
    }

    // The pass's modes pick each draw's shader; a set with no qualifying shader logs one error however often it's drawn, and draws nothing.
    [Test]
    public async Task Modes_PickTheShader_AndAnUnservedRequestErrsOnceAndSkips()
    {
        const uint size = 4;
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        byte[] chosen;
        byte[] skipped;
        {
            using Renderer renderer = new Renderer(context);
            using Target target = new Target(context.Device, size, size);
            ShaderSet set = renderer.LoadShaderSet(ShaderSetSolid.Document);
            using Material material = set.CreateMaterial();
            using Mesh triangle = FullTarget(renderer);
            Drawable drawable = new Drawable(triangle, material);
            Render(renderer, context.Device, target, null, new ModeRequest([ShaderModes.Shadow], [ShaderModes.Lowdetail]), pass =>
            {
                drawable.Draw(pass);
            });
            chosen = await RenderTest.ReadRgba8(context, demesne, target.Texture);
            // portrait is served by no shader and undeclared in the tree: one error for each, each logged once however often the set is drawn.
            scope.Expect(LogLevel.Error, record => record.Message.Contains("solid.shaderset", StringComparison.Ordinal) && record.Message.Contains("portrait", StringComparison.Ordinal));
            scope.Expect(LogLevel.Error, record => record.Message.Contains("solid.shaderset", StringComparison.Ordinal) && record.Message.Contains("portrait", StringComparison.Ordinal));
            Render(renderer, context.Device, target, null, new ModeRequest(["portrait"], []), pass =>
            {
                drawable.Draw(pass);
                drawable.Draw(pass);
            });
            Render(renderer, context.Device, target, null, new ModeRequest(["portrait"], []), pass =>
            {
                drawable.Draw(pass);
            });
            skipped = await RenderTest.ReadRgba8(context, demesne, target.Texture);
        }
        await RenderTest.Settle(context, demesne);
        Assert.That(Pixel(chosen, size, 1, 1), Is.EqualTo(new byte[] { 255, 255, 0 }), "shadow with lowdetail served is the yellow shader");
        Assert.That(Pixel(skipped, size, 1, 1), Is.EqualTo(new byte[] { 0, 0, 0 }), "a skipped draw leaves the clear color");
    }

    // A mesh lacking an input the shader reads is refused at the draw, naming the input.
    [Test]
    public async Task Draw_MeshLackingAShaderInput_IsRefused()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        {
            using Renderer renderer = new Renderer(context);
            using Target target = new Target(context.Device, 4, 4);
            ShaderSet set = renderer.LoadShaderSet(ShaderSetQuad.Document);
            using Texture white = White(renderer);
            using Sampler sampler = renderer.CreateSampler(RenderFilterMode.Nearest, RenderAddressMode.ClampToEdge);
            using Material material = set.CreateMaterial();
            material.SetTexture("image", white);
            material.SetSampler("imageSampler", sampler);
            using Mesh positionsOnly = renderer.CreateMesh<Vector2>(new Vector2[] { Vector2.Zero, Vector2.UnitX, Vector2.UnitY }, new VertexLayout(8, [new VertexElement("POSITION", 0, RenderVertexFormat.Float32x2, 0)]), new ushort[] { 0, 1, 2 });
            Drawable drawable = new Drawable(positionsOnly, material);
            Assert.Throws<ArgumentException>(() => Render(renderer, context.Device, target, null, ModeRequest.None, pass => drawable.Draw(pass, new ShaderSetCube.DrawParameters { Transform = Matrix4x4.Identity })), "another set's per-draw parameters are refused");
            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => Render(renderer, context.Device, target, null, ModeRequest.None, pass => drawable.Draw(pass, new ShaderSetQuad.DrawParameters { Transform = Matrix4x4.Identity, DrawTint = Vector4.One })))!;
            Assert.That(error.Message, Does.Contain("TEXCOORD0"));
        }
        await RenderTest.Settle(context, demesne);
    }

    // An RHL object collected without Dispose hands its GPU objects to the renderer, which releases them at its next Pump: the demesne's teardown then finds nothing leaked. With the option on, as in all of the engine's tests, that Pump also warns, against the line that made the object; without it, nothing is said. In the browser, finalizers run on a later event-loop turn rather than in WaitForPendingFinalizers, and an AOT build scans wasm memory conservatively, so a dropped object can survive the first collections; the wait collects on every turn until it goes.
    [Test]
    public Task Collected_UndisposedMesh_IsReleased_AndWarnedAbout()
    {
        return CollectAMesh(warn: true);
    }

    [Test]
    public Task Collected_UndisposedMesh_WithTheOptionOff_IsReleasedSilently()
    {
        return CollectAMesh(warn: false);
    }

    private static async Task CollectAMesh(bool warn)
    {
        using EngineScope scope = new EngineScope();
        using WarnCollected option = new WarnCollected(warn);
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        {
            using Renderer renderer = new Renderer(context);
            MakeAndDrop(renderer);
            await RenderTest.PumpUntil(context, () =>
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                return renderer.Entries.ReleasesQueued >= 2;
            }, "the collected mesh's finalizer never queued its buffers");
            Assert.That(renderer.Entries.ReleasesQueued, Is.EqualTo(2), "the collected mesh's vertex and index buffers");
            if (warn)
            {
                scope.Expect(LogLevel.Warn, record => record.Category == "rhl" && record.Message.Contains("Mesh", StringComparison.Ordinal) && record.File.EndsWith("RendererTests.cs", StringComparison.Ordinal));
            }
            renderer.Pump();
            Assert.That(renderer.Entries.ReleasesQueued, Is.EqualTo(0));
        }
        await RenderTest.Settle(context, demesne);
    }

    // What a game never disposed goes with its renderer: the demesne's teardown would log a warning for any GPU object left, which would fail the test.
    [Test]
    public async Task Dispose_ReleasesWhateverIsStillAlive()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        {
            Renderer renderer = new Renderer(context);
            using Target target = new Target(context.Device, 4, 4);
            Texture texture = White(renderer);
            Sampler sampler = renderer.CreateSampler(RenderFilterMode.Nearest, RenderAddressMode.ClampToEdge);
            DepthTarget depth = renderer.CreateDepthTarget(4, 4);
            Mesh quad = UnitQuad(renderer);
            ShaderSetQuad.Material material = new ShaderSetQuad.Material(renderer);
            material.SetImage(texture);
            material.SetImageSampler(sampler);
            Action<Pass> draw = pass => new Drawable(quad, material).Draw(pass, new ShaderSetQuad.DrawParameters { Transform = Matrix4x4.Identity, DrawTint = Vector4.One });
            material.SetTint(Vector4.One);
            Render(renderer, context.Device, target, depth, ModeRequest.None, draw);
            // Changed since, so one bind group waits for release while its successor is in use.
            material.SetTint(Vector4.Zero);
            Render(renderer, context.Device, target, depth, ModeRequest.None, draw);
            material.SetTint(Vector4.One);
            Render(renderer, context.Device, target, depth, ModeRequest.None, draw);

            renderer.Dispose();
            Assert.That(renderer.Entries.ReleasesQueued, Is.EqualTo(0));
            Assert.That(texture.IsDisposed, Is.True);
            Assert.Throws<ObjectDisposedException>(() => texture.Write<byte>(new Rect2U(Vector2U.Zero, new Vector2U(1, 1)), new byte[4]));
            Assert.Throws<ObjectDisposedException>(() => material.SetTint(Vector4.One));
            Assert.Throws<ObjectDisposedException>(() => material.SetImage(texture));
            Assert.Throws<ObjectDisposedException>(() => material.SetImageSampler(sampler));
            Assert.Throws<ObjectDisposedException>(() => ShaderSetQuad.Load(renderer));
            foreach (IDisposable late in new IDisposable[] { texture, sampler, depth, quad, material, renderer })
            {
                Assert.DoesNotThrow(late.Dispose);
            }
            Assert.That(renderer.Entries.ReleasesQueued, Is.EqualTo(0));
        }
        await RenderTest.Settle(context, demesne);
    }

    // Finalizers keep arriving from their own thread while the renderer goes, and each object is released by one side or the other: one missed is the demesne's warning. On single-threaded web builds finalizers run on a later turn, so nothing races there.
    [Test]
    public async Task Dispose_WhileFinalizersRun_MissesNothing()
    {
        using EngineScope scope = new EngineScope();
        // How many the collector reaches first is up to it.
        using WarnCollected option = new WarnCollected(false);
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        for (int round = 0; round < 20; ++round)
        {
            Renderer renderer = new Renderer(context);
            for (int i = 0; i < 20; ++i)
            {
                MakeAndDrop(renderer);
            }
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false);
            renderer.Dispose();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Assert.That(renderer.Entries.ReleasesQueued, Is.EqualTo(0));
        }
        await RenderTest.Settle(context, demesne);
    }

    // A material that goes with its texture is released by the texture's Dispose, by its own whichever comes first, and by its texture's collection, when nobody holds either.
    [Test]
    public async Task Material_DisposeWith_GoesWithItsTexture()
    {
        using EngineScope scope = new EngineScope();
        // For the texture dropped at the end; its material isn't warned about.
        scope.Expect(LogLevel.Warn, record => record.Category == "rhl" && record.Message.Contains("Texture", StringComparison.Ordinal));
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        {
            using Renderer renderer = new Renderer(context);
            using Renderer other = new Renderer(context);
            ShaderSet set = ShaderSetQuad.Load(renderer);
            int before = renderer.Loaded().Items.Count;
            Texture texture = White(renderer);
            Material first = set.CreateMaterial();
            Material second = set.CreateMaterial();
            first.DisposeWith(texture);
            second.DisposeWith(texture);
            using (Texture foreign = White(other))
            {
                Assert.Throws<ArgumentException>(() => first.DisposeWith(foreign));
            }
            Assert.Throws<InvalidOperationException>(() => first.DisposeWith(texture));
            first.Dispose();
            Assert.That((first.Released, second.Released), Is.EqualTo((true, false)));
            texture.Dispose();
            Assert.That(second.Released, Is.True);
            Assert.Throws<ObjectDisposedException>(() => second.DisposeWith(texture));
            second.Dispose();
            Assert.That(renderer.Loaded().Items.Count, Is.EqualTo(before));

            MakeTiedAndDrop(renderer, set);
            await RenderTest.PumpUntil(context, () =>
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                return renderer.Loaded().Items.Count == before;
            }, "the texture's collection never released its material");
        }
        await RenderTest.Settle(context, demesne);
    }

    // Its own frame, so no local of the test's keeps them from being collected.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void MakeTiedAndDrop(Renderer renderer, ShaderSet set)
    {
        Texture texture = White(renderer);
        Material material = set.CreateMaterial();
        material.SetTexture("image", texture);
        material.DisposeWith(texture);
    }

    // What holds the engine's own code to its rules in every test: an engine part's leftovers are reported when their renderer goes, all of them, and a game's aren't.
    [Test]
    public async Task Dispose_WarnsOfWhatAnEnginePartLeft()
    {
        using EngineScope scope = new EngineScope();
        scope.Expect(LogLevel.Warn, record => record.Message.Contains("\"first\"", StringComparison.Ordinal));
        scope.Expect(LogLevel.Warn, record => record.Message.Contains("\"second\"", StringComparison.Ordinal));
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        {
            using Renderer renderer = new Renderer(context);
            Sampler first = renderer.CreateSampler(RenderFilterMode.Nearest, RenderAddressMode.ClampToEdge, "first", "TestPart");
            Sampler second = renderer.CreateSampler(RenderFilterMode.Nearest, RenderAddressMode.ClampToEdge, "second", "TestPart");
            Sampler game = renderer.CreateSampler(RenderFilterMode.Nearest, RenderAddressMode.ClampToEdge, "game");
            renderer.Dispose();
            GC.KeepAlive((first, second, game));
        }
        await RenderTest.Settle(context, demesne);
    }

    // Draws are recorded at End, so a mesh or material disposed after its draw but before End still draws: the release waits for a moment no pass is open.
    [Test]
    public async Task Dispose_AfterDrawBeforeEnd_StillDraws()
    {
        const uint size = 4;
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        byte[] pixels;
        {
            using Renderer renderer = new Renderer(context);
            using Target target = new Target(context.Device, size, size);
            ShaderSet set = renderer.LoadShaderSet(ShaderSetSolid.Document);
            Material material = set.CreateMaterial();
            Mesh triangle = FullTarget(renderer);
            Drawable drawable = new Drawable(triangle, material);
            Render(renderer, context.Device, target, null, ModeRequest.None, pass =>
            {
                drawable.Draw(pass);
                triangle.Dispose();
                material.Dispose();
                Assert.Throws<InvalidOperationException>(() => renderer.Pump(), "nothing is released while a pass is open");
            });
            pixels = await RenderTest.ReadRgba8(context, demesne, target.Texture);
        }
        await RenderTest.Settle(context, demesne);
        Assert.That(Pixel(pixels, size, 1, 1), Is.EqualTo(new byte[] { 255, 0, 0 }));
    }

    // A pass disposed without End is abandoned: nothing it drew is recorded, so an exception mid-pass leaves the target as it was.
    [Test]
    public async Task Pass_DisposedWithoutEnd_RecordsNothing()
    {
        const uint size = 4;
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        byte[] pixels;
        {
            using Renderer renderer = new Renderer(context);
            using Target target = new Target(context.Device, size, size);
            ShaderSet set = renderer.LoadShaderSet(ShaderSetSolid.Document);
            using Material material = set.CreateMaterial();
            using Mesh triangle = FullTarget(renderer);
            Drawable drawable = new Drawable(triangle, material);
            using (RenderCommandEncoder encoder = context.Device.CreateCommandEncoder())
            {
                try
                {
                    using Pass pass = renderer.BeginPass(encoder, target.View, TargetFormat, Color.Linear(0f, 1.0f, 0f, 1.0f), null, ModeRequest.None);
                    drawable.Draw(pass);
                    throw new InvalidOperationException("mid-pass");
                }
                catch (InvalidOperationException error) when (error.Message == "mid-pass")
                {
                    // The abandoned pass recorded neither its clear nor its draw; submitting the encoder submits nothing of it.
                }
                context.Device.Queue.Submit([encoder.Finish()]);
            }
            pixels = await RenderTest.ReadRgba8(context, demesne, target.Texture);
        }
        await RenderTest.Settle(context, demesne);
        Assert.That(Pixel(pixels, size, 1, 1), Is.EqualTo(new byte[] { 0, 0, 0 }), "a fresh target reads as zero; neither the clear to green nor the red draw happened");
    }

    // Draws from two sets interleave in one pass, one set with per-draw parameters and one without, each landing where it was drawn.
    [Test]
    public async Task Pass_TwoSetsInterleaved_EachDrawLands()
    {
        const uint width = 8;
        const uint height = 4;
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        byte[] pixels;
        {
            using Renderer renderer = new Renderer(context);
            using Target target = new Target(context.Device, width, height);
            ShaderSet quads = renderer.LoadShaderSet(ShaderSetQuad.Document);
            ShaderSet solid = renderer.LoadShaderSet(ShaderSetSolid.Document);
            Assert.That(renderer.LoadShaderSet(ShaderSetQuad.Document), Is.SameAs(quads), "a document already loaded gives its set");
            using Texture white = White(renderer);
            using Sampler sampler = renderer.CreateSampler(RenderFilterMode.Nearest, RenderAddressMode.ClampToEdge);
            using Material blue = quads.CreateMaterial();
            blue.SetTexture("image", white);
            blue.SetSampler("imageSampler", sampler);
            blue.Set("tint", new Vector4(0f, 0f, 1f, 1f));
            using Material red = solid.CreateMaterial();
            using Mesh quad = UnitQuad(renderer);
            using Mesh full = FullTarget(renderer);
            Render(renderer, context.Device, target, null, ModeRequest.None, pass =>
            {
                new Drawable(quad, blue).Draw(pass, new ShaderSetQuad.DrawParameters { Transform = PixelRect(0, 0, 2, 4, width, height), DrawTint = Vector4.One });
                new Drawable(full, red).Draw(pass);
                new Drawable(quad, blue).Draw(pass, new ShaderSetQuad.DrawParameters { Transform = PixelRect(6, 0, 2, 4, width, height), DrawTint = Vector4.One });
            });
            pixels = await RenderTest.ReadRgba8(context, demesne, target.Texture);
        }
        await RenderTest.Settle(context, demesne);
        Assert.That(Pixel(pixels, width, 0, 1), Is.EqualTo(new byte[] { 255, 0, 0 }), "the full-target draw came after the first quad");
        Assert.That(Pixel(pixels, width, 4, 1), Is.EqualTo(new byte[] { 255, 0, 0 }));
        Assert.That(Pixel(pixels, width, 7, 1), Is.EqualTo(new byte[] { 0, 0, 255 }), "the second quad came after it");
    }

    // A scissor clips the draws made after it, each to the rect set when it was made; draws before the first scissor are unclipped.
    [Test]
    public async Task Scissor_ClipsTheDrawsAfterIt()
    {
        const uint width = 8;
        const uint height = 4;
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        byte[] pixels;
        {
            using Renderer renderer = new Renderer(context);
            using Target target = new Target(context.Device, width, height);
            ShaderSet quads = renderer.LoadShaderSet(ShaderSetQuad.Document);
            ShaderSet solid = renderer.LoadShaderSet(ShaderSetSolid.Document);
            using Texture white = White(renderer);
            using Sampler sampler = renderer.CreateSampler(RenderFilterMode.Nearest, RenderAddressMode.ClampToEdge);
            using Material blue = quads.CreateMaterial();
            blue.SetTexture("image", white);
            blue.SetSampler("imageSampler", sampler);
            blue.Set("tint", new Vector4(0f, 0f, 1f, 1f));
            using Material red = solid.CreateMaterial();
            using Mesh quad = UnitQuad(renderer);
            using Mesh full = FullTarget(renderer);
            Render(renderer, context.Device, target, null, ModeRequest.None, pass =>
            {
                new Drawable(full, red).Draw(pass);
                pass.SetScissor(new Rect2I(new Vector2I(2, 0), new Vector2I(4, 4)));
                new Drawable(quad, blue).Draw(pass, new ShaderSetQuad.DrawParameters { Transform = PixelRect(0, 0, 8, 2, width, height), DrawTint = Vector4.One });
                pass.SetScissor(new Rect2I(new Vector2I(6, 0), new Vector2I(8, 4)));
                new Drawable(quad, blue).Draw(pass, new ShaderSetQuad.DrawParameters { Transform = PixelRect(0, 2, 8, 2, width, height), DrawTint = Vector4.One });
            });
            pixels = await RenderTest.ReadRgba8(context, demesne, target.Texture);
        }
        await RenderTest.Settle(context, demesne);
        Assert.That(Pixel(pixels, width, 0, 0), Is.EqualTo(new byte[] { 255, 0, 0 }), "the unclipped full-target draw, outside the first scissor");
        Assert.That(Pixel(pixels, width, 3, 0), Is.EqualTo(new byte[] { 0, 0, 255 }), "the first quad, inside its scissor");
        Assert.That(Pixel(pixels, width, 5, 0), Is.EqualTo(new byte[] { 255, 0, 0 }), "the first quad, outside its scissor");
        Assert.That(Pixel(pixels, width, 3, 3), Is.EqualTo(new byte[] { 255, 0, 0 }), "the second quad, outside its scissor");
        Assert.That(Pixel(pixels, width, 7, 3), Is.EqualTo(new byte[] { 0, 0, 255 }), "the second quad, inside its scissor");
    }

    [Test]
    public async Task Scissor_PastTheOriginOrInverted_IsRefused()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        {
            using Renderer renderer = new Renderer(context);
            using Target target = new Target(context.Device, 4, 4);
            Render(renderer, context.Device, target, null, ModeRequest.None, pass =>
            {
                Assert.Throws<ArgumentOutOfRangeException>(() => pass.SetScissor(new Rect2I(new Vector2I(-1, 0), new Vector2I(2, 2))));
                Assert.Throws<ArgumentOutOfRangeException>(() => pass.SetScissor(new Rect2I(new Vector2I(2, 0), new Vector2I(1, 2))));
            });
        }
        await RenderTest.Settle(context, demesne);
    }

    // Meshes whose layouts are equal but separately built share one pipeline.
    [Test]
    public async Task Pipelines_EqualLayouts_ShareOne()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        {
            using Renderer renderer = new Renderer(context);
            using Target target = new Target(context.Device, 4, 4);
            ShaderSet set = renderer.LoadShaderSet(ShaderSetSolid.Document);
            using Material material = set.CreateMaterial();
            using Mesh first = FullTarget(renderer);
            using Mesh second = FullTarget(renderer);
            Assert.That(first.Layout, Is.Not.SameAs(second.Layout));
            Render(renderer, context.Device, target, null, ModeRequest.None, pass =>
            {
                new Drawable(first, material).Draw(pass);
                new Drawable(second, material).Draw(pass);
            });
            Assert.That(set.PipelineCount, Is.EqualTo(1));
        }
        await RenderTest.Settle(context, demesne);
    }

    // A triangle covering the whole target, with a layout built fresh each call.
    private static Mesh FullTarget(Renderer renderer)
    {
        return renderer.CreateMesh<Vector2>(new Vector2[] { new Vector2(-1f, -1f), new Vector2(3f, -1f), new Vector2(-1f, 3f) }, new VertexLayout(8, [new VertexElement("POSITION", 0, RenderVertexFormat.Float32x2, 0)]), new ushort[] { 0, 1, 2 });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void MakeAndDrop(Renderer renderer)
    {
        UnitQuad(renderer);
    }
}

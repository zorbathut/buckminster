using System;
using System.Linq;
using System.Threading.Tasks;
using Buckminster;
using Buckminster.Os;
using Buckminster.Rll;
using NUnit.Framework;

namespace Buckminster.Tests;

// Offscreen surfaces through the fake platform a project's tests use: the path a game takes (RenderContext.CreateSurface, Configure, RenderFrame) with the capture a test reads it by.
[TestFixture]
[RequiresGpu]
public class RenderSurfaceOffscreenTests
{
    private const uint Width = 5;
    private const uint Height = 3;

    private sealed class Rig
    {
        public required WindowingHarness Harness { get; init; }
        public required ModulePlatformFakeRendering Platform { get; init; }
        public required RenderContext Context { get; init; }
        public required Window Window { get; init; }
        public required RenderSurface Surface { get; init; }
    }

    // Booted before the demesne is made, so the demesne tears down inside the engine cycle, as every render test's does.
    private static (WindowingHarness Harness, ModulePlatformFakeRendering Platform) Rendering()
    {
        ModulePlatformFakeRendering platform = new ModulePlatformFakeRendering();
        return (new WindowingHarness(platform), platform);
    }

    private static async Task<Rig> Ready(WindowingHarness harness, ModulePlatformFakeRendering platform, Demesne demesne)
    {
        Window window = harness.ModuleWindow.CreateWindow("offscreen", Width, Height, WindowSizeUnit.Physical);
        RenderContext context = await RenderTest.ReadyContext(demesne);
        RenderSurface surface = context.CreateSurface(window) ?? throw new AssertionException("the rendering fake made no surface");
        return new Rig { Harness = harness, Platform = platform, Context = context, Window = window, Surface = surface };
    }

    private static void Configure(RenderSurface surface, uint width, uint height)
    {
        Configure(surface, surface.PreferredFormat, width, height);
    }

    private static void Configure(RenderSurface surface, RenderTextureFormat format, uint width, uint height)
    {
        surface.Configure(new RenderSurfaceConfiguration { Format = format, Usage = RenderTextureUsage.RenderAttachment, Width = width, Height = height });
    }

    // Each frame's pixels, all of one colour: what a clear presents.
    private static void AssertEveryPixel(Image<Rgba8> image, Func<Rgba8, bool> expected, string what)
    {
        foreach (Rgba8 pixel in image.Pixels)
        {
            Assert.That(expected(pixel), Is.True, $"{pixel} isn't {what}");
        }
    }

    private static void DrawAndPresent(RenderContext context, RenderSurface surface, Color clear, bool loading = false)
    {
        using RenderFrame frame = RenderFrame.Acquire(surface) ?? throw new AssertionException("a configured offscreen surface skipped its frame");
        using RenderCommandEncoder encoder = context.Device.CreateCommandEncoder();
        using (RenderPassEncoder pass = encoder.BeginRenderPass(new RenderPassDescriptor
        {
            ColorAttachments = [new RenderPassColorAttachment { View = frame.View, LoadOp = RenderLoadOp.Clear, StoreOp = RenderStoreOp.Store, ClearValue = clear }],
        }))
        {
            pass.End();
        }
        context.Device.Queue.Submit([encoder.Finish()]);
        if (loading)
        {
            frame.PresentLoading();
        }
        else
        {
            frame.Present();
        }
    }

    [Test]
    public async Task PreferredFormat_IsSrgbRgba8()
    {
        (WindowingHarness harness, ModulePlatformFakeRendering platform) = Rendering();
        using EngineScope scope = harness.Boot();
        using Demesne demesne = new Demesne();
        Rig rig = await Ready(harness, platform, demesne);
        Assert.That(rig.Surface.PreferredFormat, Is.EqualTo(RenderTextureFormat.Rgba8UnormSrgb));
        rig.Surface.Destroy();
        await RenderTest.Settle(rig.Context, demesne);
    }

    [Test]
    public async Task Capture_ReadsThePresentedFrame_SrgbEncodedAtTheConfiguredSize()
    {
        (WindowingHarness harness, ModulePlatformFakeRendering platform) = Rendering();
        using EngineScope scope = harness.Boot();
        using Demesne demesne = new Demesne();
        Rig rig = await Ready(harness, platform, demesne);
        Configure(rig.Surface, Width, Height);
        Assert.That(rig.Platform.HasPresented(rig.Window), Is.False);
        // Linear 0.5 encodes to sRGB 187.5, a rounding either way from a GPU's encode, so a frame that skipped the encode reads 128 and one that didn't 187 or 188.
        DrawAndPresent(rig.Context, rig.Surface, Color.Linear(1f, 0.5f, 0f, 1f));
        Assert.That(rig.Platform.HasPresented(rig.Window), Is.True);
        Image<Rgba8> image = await rig.Platform.Capture(rig.Window);
        Assert.That((image.Width, image.Height), Is.EqualTo((Width, Height)));
        AssertEveryPixel(image, pixel => pixel.R == 255 && pixel.G is 187 or 188 && pixel.B == 0 && pixel.A == 255, "sRGB-encoded orange");

        // Configured unorm, the same frame reads back unencoded, at the new size.
        Configure(rig.Surface, RenderTextureFormat.Rgba8Unorm, Width + 1, Height);
        DrawAndPresent(rig.Context, rig.Surface, Color.Linear(1f, 0.5f, 0f, 1f));
        Image<Rgba8> unorm = await rig.Platform.Capture(rig.Window);
        Assert.That((unorm.Width, unorm.Height), Is.EqualTo((Width + 1, Height)));
        AssertEveryPixel(unorm, pixel => pixel.R == 255 && pixel.G is 127 or 128 && pixel.B == 0 && pixel.A == 255, "unencoded orange");
        rig.Surface.Destroy();
        await RenderTest.Settle(rig.Context, demesne);
    }

    [Test]
    public async Task ALoadingFrame_IsShown_ButIsntTheGamesFirst()
    {
        (WindowingHarness harness, ModulePlatformFakeRendering platform) = Rendering();
        int firsts = 0;
        using EngineScope scope = new EngineScope(modules: harness.Modules.ToArray(), observe: record => firsts += record.Message.Contains("presented its first frame", StringComparison.Ordinal) ? 1 : 0);
        scope.IterateWithElapsed(0);
        using Demesne demesne = new Demesne();
        Rig rig = await Ready(harness, platform, demesne);
        Configure(rig.Surface, Width, Height);
        DrawAndPresent(rig.Context, rig.Surface, Color.Linear(1f, 0f, 0f, 1f), loading: true);
        Assert.That((platform.HasPresented(rig.Window), platform.HasPresentedLoading(rig.Window), firsts), Is.EqualTo((false, true, 0)));
        Image<Rgba8> image = await platform.Capture(rig.Window);
        AssertEveryPixel(image, pixel => pixel is { R: 255, G: 0, B: 0, A: 255 }, "red");

        DrawAndPresent(rig.Context, rig.Surface, Color.Linear(0f, 1f, 0f, 1f));
        Assert.That((platform.HasPresented(rig.Window), platform.HasPresentedLoading(rig.Window), firsts), Is.EqualTo((true, false, 1)));
        rig.Surface.Destroy();
        await RenderTest.Settle(rig.Context, demesne);
    }

    // A phone's app going to the background and back.
    [Test]
    public async Task ASurfaceWhoseWindowIsGone_SkipsFrames_ThenDrawsAsConfiguredInTheNextWindow()
    {
        (WindowingHarness harness, ModulePlatformFakeRendering platform) = Rendering();
        using EngineScope scope = harness.Boot();
        using Demesne demesne = new Demesne();
        Rig rig = await Ready(harness, platform, demesne);
        Configure(rig.Surface, Width, Height);
        DrawAndPresent(rig.Context, rig.Surface, Color.Linear(1f, 0f, 0f, 1f));
        rig.Platform.ReleaseNativeWindow(rig.Window);
        Assert.That(RenderFrame.Acquire(rig.Surface), Is.Null);
        Assert.That(rig.Surface.PreferredFormat, Is.EqualTo(RenderTextureFormat.Rgba8UnormSrgb), "the format is still known");

        rig.Platform.ReturnNativeWindow(rig.Window);
        Assert.That(rig.Platform.HasPresented(rig.Window), Is.False);
        DrawAndPresent(rig.Context, rig.Surface, Color.Linear(0f, 1f, 0f, 1f));
        Image<Rgba8> image = await rig.Platform.Capture(rig.Window);
        Assert.That((image.Width, image.Height), Is.EqualTo((Width, Height)));
        AssertEveryPixel(image, pixel => pixel is { R: 0, G: 255, B: 0, A: 255 }, "green");

        // Configured while the window is gone, as by a rotation: the next window gets that.
        rig.Platform.ReleaseNativeWindow(rig.Window);
        Configure(rig.Surface, Height, Width);
        rig.Platform.ReturnNativeWindow(rig.Window);
        DrawAndPresent(rig.Context, rig.Surface, Color.Linear(0f, 0f, 1f, 1f));
        Image<Rgba8> turned = await rig.Platform.Capture(rig.Window);
        Assert.That((turned.Width, turned.Height), Is.EqualTo((Height, Width)));
        rig.Surface.Destroy();
        await RenderTest.Settle(rig.Context, demesne);
    }

    [Test]
    public async Task ASurfaceParkedOrNeverConfiguredAsItsWindowGoes_IsStillSoInTheNext()
    {
        (WindowingHarness harness, ModulePlatformFakeRendering platform) = Rendering();
        using EngineScope scope = harness.Boot();
        using Demesne demesne = new Demesne();
        Rig rig = await Ready(harness, platform, demesne);
        rig.Platform.ReleaseNativeWindow(rig.Window);
        rig.Platform.ReturnNativeWindow(rig.Window);
        Assert.Throws<InvalidOperationException>(() => rig.Surface.GetCurrentTexture());
        Configure(rig.Surface, Width, Height);
        rig.Platform.ReleaseNativeWindow(rig.Window);
        Configure(rig.Surface, 0, 0);
        rig.Platform.ReturnNativeWindow(rig.Window);
        Assert.That(RenderFrame.Acquire(rig.Surface), Is.Null);
        rig.Surface.Destroy();
        // As a host does, not knowing the game destroyed the surface.
        rig.Platform.ReleaseNativeWindow(rig.Window);
        await RenderTest.Settle(rig.Context, demesne);
    }

    // The app left the screen before the game got to making its surface.
    [Test]
    public async Task ASurfaceMadeWhileTheWindowIsGone_DrawsInTheNextWindow()
    {
        (WindowingHarness harness, ModulePlatformFakeRendering platform) = Rendering();
        using EngineScope scope = harness.Boot();
        using Demesne demesne = new Demesne();
        Window window = harness.ModuleWindow.CreateWindow("offscreen", Width, Height, WindowSizeUnit.Physical);
        platform.ReleaseNativeWindow(window);
        RenderContext context = await RenderTest.ReadyContext(demesne);
        RenderSurface surface = context.CreateSurface(window) ?? throw new AssertionException("no surface without a native window");
        bool metal = OperatingSystem.IsMacOS() || OperatingSystem.IsIOS();
        // Every platform offers an sRGB-encoding format before it is asked, Metal's another than the rest's.
        Assert.That(surface.PreferredFormat, Is.EqualTo(metal ? RenderTextureFormat.Bgra8UnormSrgb : RenderTextureFormat.Rgba8UnormSrgb));
        Assert.That(platform.HasPresented(window), Is.False);
        if (!metal)
        {
            Configure(surface, Width, Height);
            Assert.That(RenderFrame.Acquire(surface), Is.Null);
        }
        platform.ReturnNativeWindow(window);
        Configure(surface, Width, Height);
        DrawAndPresent(context, surface, Color.Linear(0f, 1f, 0f, 1f));
        AssertEveryPixel(await platform.Capture(window), pixel => pixel is { R: 0, G: 255, B: 0, A: 255 }, "green");
        surface.Destroy();
        await RenderTest.Settle(context, demesne);
    }

    [Test]
    public async Task AFrameStillOutAsTheWindowGoes_IsReported_AndCantBePresented()
    {
        (WindowingHarness harness, ModulePlatformFakeRendering platform) = Rendering();
        using EngineScope scope = harness.Boot();
        using Demesne demesne = new Demesne();
        Rig rig = await Ready(harness, platform, demesne);
        Configure(rig.Surface, Width, Height);
        using (RenderTexture frame = rig.Surface.GetCurrentTexture()!)
        {
            scope.Expect(LogLevel.Error, record => record.Message.Contains("has a frame out", StringComparison.Ordinal));
            rig.Platform.ReleaseNativeWindow(rig.Window);
            Assert.Throws<InvalidOperationException>(rig.Surface.Present);
        }
        rig.Platform.ReturnNativeWindow(rig.Window);
        // One the game destroyed unpresented is reported as the next acquire would have.
        rig.Surface.GetCurrentTexture()!.Dispose();
        scope.Expect(LogLevel.Error, record => record.Message.Contains("destroyed without Present", StringComparison.Ordinal));
        rig.Platform.ReleaseNativeWindow(rig.Window);
        rig.Platform.ReturnNativeWindow(rig.Window);
        DrawAndPresent(rig.Context, rig.Surface, Color.Linear(0f, 1f, 0f, 1f));
        rig.Surface.Destroy();
        await RenderTest.Settle(rig.Context, demesne);
    }

    [Test]
    public async Task Capture_RefusesWithoutAPresentedFrame()
    {
        (WindowingHarness harness, ModulePlatformFakeRendering platform) = Rendering();
        using EngineScope scope = harness.Boot();
        using Demesne demesne = new Demesne();
        Rig rig = await Ready(harness, platform, demesne);
        Configure(rig.Surface, Width, Height);
        // Nothing presented yet.
        Assert.ThrowsAsync<InvalidOperationException>(() => rig.Platform.Capture(rig.Window));

        DrawAndPresent(rig.Context, rig.Surface, Color.Black);
        // A reconfigure makes a new image, so the frame presented before it is gone.
        Configure(rig.Surface, Width + 1, Height);
        Assert.That(rig.Platform.HasPresented(rig.Window), Is.False);
        Assert.ThrowsAsync<InvalidOperationException>(() => rig.Platform.Capture(rig.Window));

        DrawAndPresent(rig.Context, rig.Surface, Color.Black);
        // A frame acquired and not yet presented isn't what the screen shows.
        using (RenderFrame drawing = RenderFrame.Acquire(rig.Surface) ?? throw new AssertionException("a configured offscreen surface skipped its frame"))
        {
            Assert.That(rig.Platform.HasPresented(rig.Window), Is.False);
            Assert.ThrowsAsync<InvalidOperationException>(() => rig.Platform.Capture(rig.Window));
            drawing.Present();
        }
        Assert.That(rig.Platform.HasPresented(rig.Window), Is.True);
        rig.Surface.Destroy();
        await RenderTest.Settle(rig.Context, demesne);
    }

    [Test]
    public async Task FrameProtocol_HoldsOffscreen()
    {
        (WindowingHarness harness, ModulePlatformFakeRendering platform) = Rendering();
        using EngineScope scope = harness.Boot();
        using Demesne demesne = new Demesne();
        Rig rig = await Ready(harness, platform, demesne);
        Assert.Throws<InvalidOperationException>(() => rig.Surface.GetCurrentTexture(), "an unconfigured surface has no frame");
        Configure(rig.Surface, Width, Height);
        using (RenderFrame frame = RenderFrame.Acquire(rig.Surface) ?? throw new AssertionException("a configured offscreen surface skipped its frame"))
        {
            Assert.Throws<InvalidOperationException>(() => rig.Surface.GetCurrentTexture(), "a second frame while one is out");
            frame.Present();
        }
        // Parked at zero size, as a minimized window is: no frame, quietly.
        Configure(rig.Surface, 0, 0);
        Assert.That(RenderFrame.Acquire(rig.Surface), Is.Null);
        rig.Surface.Destroy();
        await RenderTest.Settle(rig.Context, demesne);
    }

    [Test]
    public async Task Capture_RefusesASurfaceTheGameDestroyed()
    {
        (WindowingHarness harness, ModulePlatformFakeRendering platform) = Rendering();
        using EngineScope scope = harness.Boot();
        using Demesne demesne = new Demesne();
        Rig rig = await Ready(harness, platform, demesne);
        Configure(rig.Surface, Width, Height);
        DrawAndPresent(rig.Context, rig.Surface, Color.Black);
        rig.Surface.Destroy();
        Assert.ThrowsAsync<InvalidOperationException>(() => rig.Platform.Capture(rig.Window));
        await RenderTest.Settle(rig.Context, demesne);
    }

    [Test]
    public void Capture_RefusesAWindowWithNoSurface()
    {
        (WindowingHarness harness, ModulePlatformFakeRendering platform) = Rendering();
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("bare", Width, Height, WindowSizeUnit.Physical);
        Assert.That(platform.HasPresented(window), Is.False);
        Assert.ThrowsAsync<InvalidOperationException>(() => platform.Capture(window));
        Assert.That(harness.Windows, Is.EqualTo(new[] { window }));
    }
}

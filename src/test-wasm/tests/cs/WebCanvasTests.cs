using System;
using System.Threading;
using System.Threading.Tasks;
using Buckminster;
using Buckminster.Ffi;
using Buckminster.Host.Web;
using Buckminster.Os;
using Buckminster.Rll;
using NUnit.Framework;

namespace Buckminster.Tests;

// The web platform end to end, browser only (this directory compiles into the wasm test host alone): a window is a page canvas, the RLL makes a surface from it, and the frame protocol runs on it. Needs a headed browser: headless Chrome loses the device when a canvas frame is acquired (tools/lib/wasmbrowser.py). The pixels are the page smoke's to check, since only a screenshot sees a canvas.
[TestFixture]
[RequiresGpu]
public class WebCanvasTests
{
    // A configured surface on a fresh 64x32 canvas window.
    private static async Task<(RenderContext Context, Window Window, RenderSurface Surface)> CanvasSurface(ModuleWindow moduleWindow, Demesne demesne)
    {
        // Boots the modules, so ModuleWindow has found its platform.
        Engine.PumpEvents();
        Window window = moduleWindow.CreateWindow("canvas test", 64, 32, WindowSizeUnit.Physical);
        RenderContext context = await RenderTest.ReadyContext(demesne);
        RenderSurface? surface = context.CreateSurface(window);
        Assert.That(surface, Is.Not.Null, "the web platform makes surfaces for its canvases");
        surface!.Configure(new RenderSurfaceConfiguration { Format = surface.PreferredFormat, Usage = RenderTextureUsage.RenderAttachment, Width = window.Width, Height = window.Height });
        return (context, window, surface);
    }

    private static void Clear(RenderDevice device, RenderTextureView view)
    {
        RenderCommandEncoder encoder = device.CreateCommandEncoder();
        RenderPassEncoder pass = encoder.BeginRenderPass(new RenderPassDescriptor
        {
            ColorAttachments = [new RenderPassColorAttachment { View = view, LoadOp = RenderLoadOp.Clear, StoreOp = RenderStoreOp.Store, ClearValue = Color.Linear(0.25f, 0.55f, 0.35f, 1.0f) }],
        });
        pass.End();
        device.Queue.Submit([encoder.Finish()]);
    }

    // The raw protocol, kept off RenderFrame: this is its one test against a real presentable surface.
    [Test]
    public async Task CanvasWindow_TakesASurfaceAndRunsTheFrameProtocol()
    {
        await HostWeb.ImportHostScript();
        ModuleWindow moduleWindow = new ModuleWindow();
        using EngineScope scope = new EngineScope([new ModulePlatformWeb(), new ModuleEvents(), moduleWindow]);
        using Demesne demesne = new Demesne();
        (RenderContext context, Window window, RenderSurface surface) = await CanvasSurface(moduleWindow, demesne);
        // Canvases offer only unorm formats; the RLL presents through their sRGB view so color stays linear until the display (rll/rust/surface.rs, srgb_sibling).
        Assert.That(surface.PreferredFormat, Is.AnyOf(RenderTextureFormat.Rgba8UnormSrgb, RenderTextureFormat.Bgra8UnormSrgb));
        RenderTexture? frame = surface.GetCurrentTexture();
        Assert.That(frame, Is.Not.Null);
        Assert.That(frame!.Width, Is.EqualTo(64));
        Assert.That(frame.Height, Is.EqualTo(32));
        Assert.That(frame.Format, Is.EqualTo(surface.PreferredFormat));
        RenderTextureView view = frame.CreateView();
        Clear(context.Device, view);
        surface.Present();
        view.Destroy();
        frame.Destroy();
        surface.Destroy();
        window.Destroy();
        await RenderTest.Settle(context, demesne);
    }

    // The record of a surface's first present (src/rll/rust/surface.rs FIRST_PRESENT).
    private const string FirstPresent = "presented its first frame";

    // A surface's first present is logged once, a sentinel tooling waits for; later ones aren't. Counted after the scope closes, since Shutdown drains the last records.
    [Test]
    public async Task Present_LogsTheSurfacesFirstFrameOnce()
    {
        await HostWeb.ImportHostScript();
        int firstPresents = 0;
        ModuleWindow moduleWindow = new ModuleWindow();
        using (new EngineScope([new ModulePlatformWeb(), new ModuleEvents(), moduleWindow], observe: record =>
        {
            if (record.Level == LogLevel.Info && record.Message.Contains(FirstPresent))
            {
                Interlocked.Increment(ref firstPresents);
            }
        }))
        {
            using Demesne demesne = new Demesne();
            (RenderContext context, Window window, RenderSurface surface) = await CanvasSurface(moduleWindow, demesne);
            for (int i = 0; i < 2; i++)
            {
                RenderTexture? frame = surface.GetCurrentTexture();
                Assert.That(frame, Is.Not.Null);
                RenderTextureView view = frame!.CreateView();
                Clear(context.Device, view);
                surface.Present();
                view.Destroy();
                frame.Destroy();
            }
            surface.Destroy();
            window.Destroy();
            await RenderTest.Settle(context, demesne);
        }
        Assert.That(firstPresents, Is.EqualTo(1));
    }

    // The backing store Configure sets must never feed back into the window's size: the default style gives the canvas a definite CSS size, so a surface configured at any size leaves the displayed size, and so the window, alone. An auto-sized canvas would take the configured size and report it as a resize.
    [Test]
    public async Task Configure_AtAnotherSize_BringsNoResize()
    {
        await WebPage.Import();
        ModuleWindow moduleWindow = new ModuleWindow();
        using EngineScope scope = new EngineScope([new ModulePlatformWeb(), new ModuleEvents(), moduleWindow]);
        using Demesne demesne = new Demesne();
        (RenderContext context, Window window, RenderSurface surface) = await CanvasSurface(moduleWindow, demesne);
        int resizes = 0;
        window.Resized += _ => resizes += 1;
        surface.Configure(new RenderSurfaceConfiguration { Format = surface.PreferredFormat, Usage = RenderTextureUsage.RenderAttachment, Width = window.Width * 2, Height = window.Height * 3 });
        await WebPage.Frames();
        Engine.PumpEvents();
        Assert.That(resizes, Is.Zero);
        surface.Destroy();
        window.Destroy();
        await RenderTest.Settle(context, demesne);
    }

    [Test]
    public async Task RenderFrame_PresentsAndReleasesTheFrame()
    {
        await HostWeb.ImportHostScript();
        ModuleWindow moduleWindow = new ModuleWindow();
        using EngineScope scope = new EngineScope([new ModulePlatformWeb(), new ModuleEvents(), moduleWindow]);
        using Demesne demesne = new Demesne();
        (RenderContext context, Window window, RenderSurface surface) = await CanvasSurface(moduleWindow, demesne);
        RenderTexture texture;
        using (RenderFrame? frame = RenderFrame.Acquire(surface))
        {
            Assert.That(frame, Is.Not.Null);
            texture = frame!.Texture;
            Assert.That(texture.Width, Is.EqualTo(64));
            Clear(context.Device, frame.View);
            frame.Present();
        }
        Assert.That(Assert.Throws<InvalidOperationException>(() => _ = texture.Width)!.Message, Does.Contain("destroyed"));
        // Released, so neither a frame out nor a leaked texture stands in the next acquire's way.
        using (RenderFrame? next = RenderFrame.Acquire(surface))
        {
            Assert.That(next, Is.Not.Null);
            Clear(context.Device, next!.View);
            next.Present();
        }
        surface.Destroy();
        window.Destroy();
        await RenderTest.Settle(context, demesne);
    }

    // An exception mid-frame disposes the frame unpresented: an error the next acquire reports, which leaves the surface working.
    [Test]
    public async Task RenderFrame_DisposedUnpresented_IsReportedAndTheSurfaceRecovers()
    {
        await HostWeb.ImportHostScript();
        ModuleWindow moduleWindow = new ModuleWindow();
        using EngineScope scope = new EngineScope([new ModulePlatformWeb(), new ModuleEvents(), moduleWindow]);
        using Demesne demesne = new Demesne();
        (RenderContext context, Window window, RenderSurface surface) = await CanvasSurface(moduleWindow, demesne);
        Assert.Throws<InvalidOperationException>(() =>
        {
            using RenderFrame? frame = RenderFrame.Acquire(surface);
            throw new InvalidOperationException("the frame's recording failed");
        });
        scope.Expect(LogLevel.Error, record => record.Message.Contains("destroyed without Present", StringComparison.Ordinal));
        using (RenderFrame? next = RenderFrame.Acquire(surface))
        {
            Assert.That(next, Is.Not.Null);
            Clear(context.Device, next!.View);
            next.Present();
        }
        surface.Destroy();
        window.Destroy();
        await RenderTest.Settle(context, demesne);
    }

    // Present after the frame's texture was destroyed is the abandon's report, so the next acquire recovers without a second one.
    [Test]
    public async Task Present_AfterTheFrameWasDestroyed_FailsAndTheNextAcquireRecovers()
    {
        await HostWeb.ImportHostScript();
        ModuleWindow moduleWindow = new ModuleWindow();
        using EngineScope scope = new EngineScope([new ModulePlatformWeb(), new ModuleEvents(), moduleWindow]);
        using Demesne demesne = new Demesne();
        (RenderContext context, Window window, RenderSurface surface) = await CanvasSurface(moduleWindow, demesne);
        RenderTexture? frame = surface.GetCurrentTexture();
        Assert.That(frame, Is.Not.Null);
        frame!.Destroy();
        Assert.That(Assert.Throws<InvalidOperationException>(() => surface.Present())!.Message, Does.Contain("destroyed before Present"));
        RenderTexture? next = surface.GetCurrentTexture();
        Assert.That(next, Is.Not.Null);
        surface.Present();
        next!.Destroy();
        surface.Destroy();
        window.Destroy();
        await RenderTest.Settle(context, demesne);
    }

    // A threaded build hands a window's canvas to the render thread an event-loop turn after the window is made, so a surface made in that turn has no canvas yet: it still answers and checks as any surface does, and skips frames until the canvas arrives. Single-threaded, the canvas never leaves the page, and the first frame comes at once.
    [Test]
    public async Task ASurfaceMadeWithItsWindow_PresentsOnceItsCanvasArrives()
    {
        await HostWeb.ImportHostScript();
        ModuleWindow moduleWindow = new ModuleWindow();
        using EngineScope scope = new EngineScope([new ModulePlatformWeb(), new ModuleEvents(), moduleWindow]);
        using Demesne demesne = new Demesne();
        Engine.PumpEvents();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        Window window = moduleWindow.CreateWindow("late canvas", 64, 32, WindowSizeUnit.Physical);
        RenderSurface surface = context.CreateSurface(window)!;
        Assert.That(surface.PreferredFormat, Is.AnyOf(RenderTextureFormat.Rgba8UnormSrgb, RenderTextureFormat.Bgra8UnormSrgb));
        Assert.Throws<InvalidOperationException>(() => surface.Configure(new RenderSurfaceConfiguration { Format = RenderTextureFormat.R8Unorm, Usage = RenderTextureUsage.RenderAttachment, Width = 64, Height = 32 }), "a format no canvas offers is refused at Configure, canvas or no canvas");
        surface.Configure(new RenderSurfaceConfiguration { Format = surface.PreferredFormat, Usage = RenderTextureUsage.RenderAttachment, Width = window.Width, Height = window.Height });
        RenderTexture? frame = null;
        await RenderTest.PumpUntil(context, () => (frame = surface.GetCurrentTexture()) != null, "the surface's canvas never arrived");
        Assert.That(frame!.Width, Is.EqualTo(64), "the arrived surface took the stored configuration");
        RenderTextureView view = frame.CreateView();
        Clear(context.Device, view);
        surface.Present();
        view.Destroy();
        frame.Destroy();
        surface.Destroy();
        window.Destroy();
        await RenderTest.Settle(context, demesne);
    }

    // On a threaded build the canvas is still on its way when the window goes; arriving for no window, it is dropped without a word.
    [Test]
    public async Task AWindowDestroyedBeforeItsCanvasArrives_ReportsNothing()
    {
        await HostWeb.ImportHostScript();
        ModuleWindow moduleWindow = new ModuleWindow();
        using EngineScope scope = new EngineScope([new ModulePlatformWeb(), new ModuleEvents(), moduleWindow]);
        Engine.PumpEvents();
        moduleWindow.CreateWindow("gone at once", 16, 16, WindowSizeUnit.Physical).Destroy();
        await WebPage.Import();
        await WebPage.Frames();
        Engine.PumpEvents();
    }

    // The web platform is bound to the thread that used it first, the one the page hands canvases to.
    [Test]
    [RequiresMultithreading]
    public async Task ThePlatform_CalledFromAnotherThread_IsRefused()
    {
        await HostWeb.ImportHostScript();
        ModuleWindow moduleWindow = new ModuleWindow();
        using EngineScope scope = new EngineScope([new ModulePlatformWeb(), new ModuleEvents(), moduleWindow]);
        Engine.PumpEvents();
        InvalidOperationException? refused = await Task.Run(() =>
        {
            try
            {
                moduleWindow.CreateWindow("wrong thread", 16, 16, WindowSizeUnit.Physical);
                return null;
            }
            catch (InvalidOperationException exception)
            {
                return exception;
            }
        });
        Assert.That(refused, Is.Not.Null, "a window made from another thread is refused");
    }
}

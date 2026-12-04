using System.Threading.Tasks;
using Buckminster;
using Buckminster.Host.Web;
using NUnit.Framework;

namespace Buckminster.Tests;

// The web platform end to end, browser only (this directory compiles into the wasm test host alone): a window is a page canvas, the RLL makes a surface from it, and the frame protocol runs on it. Needs a headed browser: headless Chrome loses the device when a canvas frame is acquired (tools/lib/wasmbrowser.py). The pixels are the page smoke's to check, since only a screenshot sees a canvas.
[TestFixture]
[RequiresGpu]
public class WebCanvasTests
{
    [Test]
    public async Task CanvasWindow_TakesASurfaceAndRunsTheFrameProtocol()
    {
        await HostWeb.ImportHostScript();
        ModulePlatformWeb platform = new ModulePlatformWeb();
        ModuleEvents events = new ModuleEvents(platform);
        ModuleWindow moduleWindow = new ModuleWindow(events, platform);
        using EngineScope scope = new EngineScope([platform, events, moduleWindow]);
        using Demesne demesne = new Demesne();
        Window window = moduleWindow.CreateWindow("canvas test", 64, 32);
        RenderContext context = await RenderTest.ReadyContext(demesne);
        RenderSurface? surface = context.CreateSurface(window);
        Assert.That(surface, Is.Not.Null, "the web platform makes surfaces for its canvases");
        // Canvases offer only unorm formats; the RLL presents through their sRGB view so color stays linear until the display (rll/rust/surface.rs, srgb_sibling).
        Assert.That(surface!.PreferredFormat, Is.AnyOf(RenderTextureFormat.Rgba8UnormSrgb, RenderTextureFormat.Bgra8UnormSrgb));
        surface.Configure(new RenderSurfaceConfiguration { Format = surface.PreferredFormat, Usage = RenderTextureUsage.RenderAttachment, Width = window.Width, Height = window.Height });
        RenderTexture? frame = surface.GetCurrentTexture();
        Assert.That(frame, Is.Not.Null);
        Assert.That(frame!.Width, Is.EqualTo(64));
        Assert.That(frame.Height, Is.EqualTo(32));
        Assert.That(frame.Format, Is.EqualTo(surface.PreferredFormat));
        RenderDevice device = context.Device;
        RenderTextureView view = frame.CreateView();
        RenderCommandEncoder encoder = device.CreateCommandEncoder();
        RenderPassEncoder pass = encoder.BeginRenderPass(new RenderPassDescriptor
        {
            ColorAttachments = [new RenderPassColorAttachment { View = view, LoadOp = RenderLoadOp.Clear, StoreOp = RenderStoreOp.Store, ClearValue = new RenderColor { R = 0.25, G = 0.55, B = 0.35, A = 1.0 } }],
        });
        pass.End();
        device.Queue.Submit([encoder.Finish()]);
        surface.Present();
        view.Destroy();
        frame.Destroy();
        surface.Destroy();
        window.Destroy();
        await RenderTest.Settle(context, demesne);
    }
}

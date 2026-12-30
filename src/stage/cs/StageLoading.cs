using System;
using System.Diagnostics;
using Buckminster.Rhl;
using Buckminster.Rll;

namespace Buckminster.Stage;

// What the main window shows from the GPU's start until the engine is ready: the settings' picture over their background.
internal sealed class StageLoading : IDisposable
{
    // How long the load waits for a window that shows no frames (minimized, or a web canvas on its way), or that is being resized, to show one.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(0.5);

    private readonly StageSettings settings;
    // Since the load first waited for a frame.
    private readonly Stopwatch wait = new Stopwatch();
    private Image<Rgba8>? image;
    private bool asked;
    // The image on the GPU, from the first frame that could show it.
    private LoadingPicture? picture;
    // Whether the window still shows the last frame presented.
    private bool current;

    public StageLoading(StageSettings settings)
    {
        this.settings = settings;
    }

    // The window's new size cost it what it showed, so a load waits for the next frame.
    public void Resized()
    {
        current = false;
    }

    // The app is in the background, where the window shows nothing and no time counts.
    public void Suspended()
    {
        current = false;
        wait.Reset();
    }

    // Draws the frame again, and returns whether the game may load now, which takes the host's thread and with it any further frame: once an earlier pump's frame is up, since a browser shows one only when the host's frame returns, or once a window that shows none, or whose size won't settle, had its chance.
    public bool Show(RenderSurface surface, Renderer renderer, RenderDevice device)
    {
        if (!asked)
        {
            // Not before the GPU has started, which is never in the host's first frame: there the time it takes would hold up the window on every platform that shows one only when that frame returns.
            asked = true;
            image = settings.LoadingPicture?.Invoke();
        }
        bool shown = current;
        current = Present(surface, renderer, device);
        if (shown)
        {
            return true;
        }
        wait.Start();
        return wait.Elapsed >= Patience;
    }

    public void Dispose()
    {
        picture?.Dispose();
        picture = null;
        image = null;
    }

    // False when there's no frame to draw now.
    private bool Present(RenderSurface surface, Renderer renderer, RenderDevice device)
    {
        using RenderFrame? frame = RenderFrame.Acquire(surface);
        if (frame == null)
        {
            return false;
        }
        using RenderCommandEncoder encoder = device.CreateCommandEncoder();
        ModuleStage.Clear(encoder, frame, settings.LoadingBackground);
        if (picture == null && image != null)
        {
            picture = new LoadingPicture(renderer, image);
            image = null;
        }
        picture?.Draw(encoder, frame);
        device.Queue.Submit([encoder.Finish()]);
        frame.PresentLoading();
        return true;
    }
}

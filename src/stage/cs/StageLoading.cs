using System;
using System.Diagnostics;
using Buckminster.Rll;

namespace Buckminster.Stage;

// What the main window shows from the GPU's start until the engine is ready: black.
internal sealed class StageLoading
{
    // How long the load waits for a window that shows no frames (minimized, or a web canvas on its way), or that is being resized, to show one.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(0.5);

    // Since the load first waited for a frame.
    private readonly Stopwatch wait = new Stopwatch();
    // Whether the window still shows the last frame presented.
    private bool current;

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
    public bool Show(RenderSurface surface, RenderDevice device)
    {
        bool shown = current;
        current = Present(surface, device);
        if (shown)
        {
            return true;
        }
        wait.Start();
        return wait.Elapsed >= Patience;
    }

    // False when there's no frame to draw now.
    private bool Present(RenderSurface surface, RenderDevice device)
    {
        using RenderFrame? frame = RenderFrame.Acquire(surface);
        if (frame == null)
        {
            return false;
        }
        using RenderCommandEncoder encoder = device.CreateCommandEncoder();
        ModuleStage.Clear(encoder, frame, Color.Linear(0f, 0f, 0f, 1f));
        device.Queue.Submit([encoder.Finish()]);
        frame.PresentLoading();
        return true;
    }
}

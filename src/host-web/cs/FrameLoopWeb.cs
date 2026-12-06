using System;
using Buckminster.Host.Web.Ffi;

namespace Buckminster.Host.Web;

// The browser's animation frames calling a frame function, on the thread that starts them (the frame loop is Rust's: src/host-web/rust/frames.rs). A frame has no C# caller to throw to, so an exception ends the frames here, reported through the log. Internal for the frame-loop tests.
internal sealed class FrameLoopWeb : IWebFrames
{
    private readonly Func<bool> frame;

    private FrameLoopWeb(Func<bool> frame)
    {
        this.frame = frame;
    }

    // Calls frame once per animation frame until it returns false or throws.
    internal static void Start(Func<bool> frame)
    {
        Native.WebFramesStart(WebFramesThunks.Create(new FrameLoopWeb(frame)));
    }

    bool IWebFrames.Frame()
    {
        try
        {
            return frame();
        }
        catch (Exception exception)
        {
            Report(exception);
            return false;
        }
    }

    private static void Report(Exception exception)
    {
        try
        {
            Log.Error($"the frame threw; stopping the frames: {exception}");
        }
        catch (Exception logFailure)
        {
            // The frame may have thrown with no engine running to log through, which throws too; stderr is the console on the web.
            Console.Error.WriteLine($"the frame threw, with no engine to log it ({logFailure.Message}); stopping the frames: {exception}");
        }
    }
}

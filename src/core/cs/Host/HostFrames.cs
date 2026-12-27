using System;
using Buckminster.Ffi;

namespace Buckminster.Host;

/// <summary>The frames of a host that doesn't own its loop: one whose platform calls it for each frame (a browser's animation frames, a phone's display link). The host registers what one frame does, and its Rust half runs one whenever the platform wants it (<c>buckminster_core::frames::run</c>), on the thread that registered it. When frames run is the host's decision: it can leave them out, as while its app is suspended, and start again without registering again.</summary>
[ApiAudience(ApiAudiences.Host)]
public static class HostFrames
{
    /// <summary>Makes `frame` what each of this thread's frames calls, until it returns false or throws. A frame has no C# caller to throw to, so an exception is reported through the log and stops the frames. Registering a second before the first's frames stopped is refused.</summary>
    public static void Register(Func<bool> frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        Native.FrameCallbackRegister(FrameCallbackThunks.Create(new Callback(frame)));
    }

    private sealed class Callback : IFrameCallback
    {
        private readonly Func<bool> frame;

        internal Callback(Func<bool> frame)
        {
            this.frame = frame;
        }

        public bool Frame()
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

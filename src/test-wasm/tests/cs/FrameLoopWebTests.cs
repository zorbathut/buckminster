using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Buckminster;
using Buckminster.Ffi;
using Buckminster.Host.Web;
using NUnit.Framework;

namespace Buckminster.Tests;

// The web host's frame loop (src/host-web/rust/frames.rs), browser only (this directory compiles into the wasm test host alone): the browser's animation frames calling a frame function on the thread that started them. Frames fire on the browser's schedule, so each test waits on wall-clock time, never on a count of turns.
[TestFixture]
[RequiresBrowser]
public class FrameLoopWebTests
{
    // Long enough for several frames at any display rate the test browser runs at.
    private static readonly TimeSpan settle = TimeSpan.FromMilliseconds(250);

    private static async Task Until(Func<bool> done)
    {
        Stopwatch watch = Stopwatch.StartNew();
        while (!done())
        {
            Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(10)), "the frames never got there");
            await TestTurn.Next();
        }
    }

    private static async Task Settle()
    {
        Stopwatch watch = Stopwatch.StartNew();
        while (watch.Elapsed < settle)
        {
            await TestTurn.Next();
        }
    }

    [Test]
    public async Task Frames_RunUntilTheFrameReturnsFalse()
    {
        using EngineScope scope = new EngineScope();
        int frames = 0;
        HostWeb.StartFrames(() =>
        {
            frames += 1;
            return frames < 3;
        });
        await Until(() => frames >= 3);
        await Settle();
        Assert.That(frames, Is.EqualTo(3));
    }

    // A frame has no C# caller to throw to, so the loop reports the exception and stops.
    [Test]
    public async Task AThrowingFrame_StopsTheFramesWithOneError()
    {
        using EngineScope scope = new EngineScope();
        scope.Expect(LogLevel.Error, record => record.File.EndsWith("HostFrames.cs", StringComparison.Ordinal));
        int frames = 0;
        HostWeb.StartFrames(() =>
        {
            frames += 1;
            if (frames == 2)
            {
                throw new InvalidOperationException("deliberate frame failure");
            }
            return true;
        });
        await Until(() => frames >= 2);
        await Settle();
        Assert.That(frames, Is.EqualTo(2));
    }

    // A hidden page gets no animation frames, so hiding it runs one by itself. With the page's own held, as a hidden page's are, nothing else can have run it. A threaded build's frames are its worker's, which the page can't hold, so there this shows only that the last frame ends the loop; the page smoke hides a real page on that build.
    [Test]
    public async Task HidingThePage_RunsAFrame_WhichCanBeTheLast()
    {
        await WebPage.Import();
        using EngineScope scope = new EngineScope();
        bool pageFrames = !Native.TestThreadsAvailable();
        int frames = 0;
        bool hidden = false;
        HostWeb.StartFrames(() =>
        {
            frames += 1;
            return !hidden;
        });
        await Until(() => frames >= 1);
        try
        {
            WebPage.HoldFrames(true);
            await Settle();
            int before = frames;
            if (pageFrames)
            {
                await Settle();
                Assert.That(frames, Is.EqualTo(before), "the page's frames are held");
            }
            before = frames;
            hidden = true;
            WebPage.SetHidden(true);
            await Until(() => frames > before);
            WebPage.HoldFrames(false);
            // Its loop has an animation frame still to come, which finds it ended.
            await Settle();
            Assert.That(frames, Is.EqualTo(before + 1));
        }
        finally
        {
            WebPage.HoldFrames(false);
            WebPage.SetHidden(false);
        }
    }

    [Test]
    public async Task ASecondStart_WhileFramesRun_IsRefused()
    {
        using EngineScope scope = new EngineScope();
        bool stop = false;
        int frames = 0;
        HostWeb.StartFrames(() =>
        {
            frames += 1;
            return !stop;
        });
        InvalidOperationException? refused = null;
        int stoppedAt;
        // Stopped however the test goes, or the loop would outlive it and refuse every later test's start.
        try
        {
            try
            {
                HostWeb.StartFrames(() => false);
            }
            catch (InvalidOperationException exception)
            {
                refused = exception;
            }
            await Until(() => frames >= 1);
        }
        finally
        {
            stop = true;
            stoppedAt = frames + 1;
        }
        // The frame that sees stop returns false and ends the loop; a loaded browser can space frames past Settle, and a loop still running refuses the next test's start.
        await Until(() => frames >= stoppedAt);
        await Settle();
        Assert.That(refused, Is.Not.Null, "a second loop on one thread is refused");
        Assert.That(frames, Is.LessThanOrEqualTo(stoppedAt));
    }
}

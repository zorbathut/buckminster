using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Buckminster;
using Buckminster.Rll;
using Buckminster.Rll.Ffi;
using NUnit.Framework;
using RllNative = Buckminster.Rll.Ffi.Native;

namespace Buckminster.Tests;

// The render tests' turn-spanning steps. Everything the provider completes asynchronously (init, buffer maps) arrives only on a later event-loop turn in the browser, so each wait pumps and yields (TestTurn) rather than spinning; natively the same loop is a busy pump. Bounded by wall time, not turns, since a slow software rasterizer needs many turns.
internal static class RenderTest
{
    private static readonly TimeSpan bound = TimeSpan.FromSeconds(30);

    public static async Task<RenderContext> ReadyContext(Demesne demesne)
    {
        RenderContext context = new RenderContext(demesne);
        Stopwatch clock = Stopwatch.StartNew();
        while (context.Status != RenderInitStatus.Ready)
        {
            Assert.That(clock.Elapsed, Is.LessThan(bound), "render init never became ready");
            await TestTurn.Next();
            context.Pump();
            Assert.That(context.Status, Is.Not.EqualTo(RenderInitStatus.Failed), "render init reported failure (EngineScope reports the provider's record)");
        }
        return context;
    }

    // Copy, map, and wait for the map through the pump: the readback path both targets share.
    public static async Task<byte[]> ReadRgba8(RenderContext context, Demesne demesne, RenderTexture texture)
    {
        RllNative.RenderTextureReadbackStart(demesne.Handle, texture.Handle);
        Stopwatch clock = Stopwatch.StartNew();
        while (RllNative.RenderTextureReadbackStatus(demesne.Handle, texture.Handle) == RenderReadbackStatus.Pending)
        {
            Assert.That(clock.Elapsed, Is.LessThan(bound), "the readback never completed");
            await TestTurn.Next();
            context.Pump();
        }
        byte[] pixels = new byte[texture.Width * texture.Height * 4];
        RllNative.RenderTextureReadbackTake(demesne.Handle, texture.Handle, pixels);
        return pixels;
    }

    // Pumps until `done` holds, for a report that arrives outside any call's error scope (an uncaptured error).
    public static async Task PumpUntil(RenderContext context, Func<bool> done, string failure)
    {
        Stopwatch clock = Stopwatch.StartNew();
        while (!done())
        {
            Assert.That(clock.Elapsed, Is.LessThan(bound), failure);
            await TestTurn.Next();
            context.Pump();
        }
    }

    // Every render test ends here. On web each call's error-scope pops resolve on later turns, and a demesne torn down with some still in flight discards them with a warning, which would fail the test; natively there are never any.
    public static async Task Settle(RenderContext context, Demesne demesne)
    {
        Stopwatch clock = Stopwatch.StartNew();
        while (RllNative.RenderReportsPending(demesne.Handle) != 0)
        {
            Assert.That(clock.Elapsed, Is.LessThan(bound), "the provider's error reports never resolved");
            await TestTurn.Next();
            context.Pump();
        }
    }

    // A call the provider rejects. Natively it throws from the call itself; on web the call succeeds, and once its error-scope pops resolve the pump logs an error naming it (DeviceScope in rll/rust/render.rs).
    public static async Task ExpectRejected(EngineScope scope, RenderContext context, Demesne demesne, string call, Action action)
    {
        if (OperatingSystem.IsBrowser())
        {
            scope.Expect(LogLevel.Error, record => record.Category == "buckminster_rll::render" && record.Message.StartsWith(call + " on demesne", StringComparison.Ordinal));
            action();
            await Settle(context, demesne);
            return;
        }
        EngineValidationException error = Assert.Throws<EngineValidationException>(() => action())!;
        Assert.That(error.Message, Does.Contain(call + ": "));
    }
}

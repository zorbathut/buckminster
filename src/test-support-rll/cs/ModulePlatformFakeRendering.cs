using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Buckminster.Ffi;
using Buckminster.Host;
using Buckminster.Os;
using Buckminster.Os.Ffi;
using Buckminster.Rll.Ffi;
using RllNative = Buckminster.Rll.Ffi.Native;

namespace Buckminster.Tests;

// A subclass rather than a wrapper around the fake: RenderContext finds the render capability by testing the platform object itself with `is`, and adding one interface beats forwarding every other seam.
/// <summary>A <see cref="ModulePlatformFake"/> whose windows render offscreen, for a test that runs a game's own render code with no window and no display: pass it to <see cref="WindowingHarness"/>, and a game's <c>RenderContext.CreateSurface</c> gets a surface whose frames render into a texture, which <see cref="Capture"/> reads back. An offscreen surface offers only RGBA8 formats (<c>Rgba8UnormSrgb</c> first) and differs from a window's in more ways a game could notice; ARCHITECTURE.md "Hosts behave alike" lists them. Its frames come from a GPU, so tests using it are <see cref="RequiresGpuAttribute"/> tests.</summary>
public sealed class ModulePlatformFakeRendering : ModulePlatformFake, IPlatformRenderSurfaces
{
    private static readonly TimeSpan bound = TimeSpan.FromSeconds(30);

    // The surface made for each window, with the demesne it lives in, so a test can address the window it knows rather than the game's surface it can't see.
    private readonly Dictionary<RidWindow, (RidDemesne Demesne, RidSurface Surface)> surfaces = new Dictionary<RidWindow, (RidDemesne, RidSurface)>();

    // The windows whose native window is taken away for now.
    private readonly HashSet<RidWindow> windowless = new HashSet<RidWindow>();

    RidSurface IPlatformRenderSurfaces.CreateRenderSurface(RidWindow window, RidDemesne demesne)
    {
        ThrowIfNotLive(window, "make a render surface for");
        RidSurface surface = windowless.Contains(window) ? RllNative.RenderSurfaceCreateWindowless(demesne) : RllNative.RenderSurfaceCreateOffscreen(demesne);
        if (surface.Raw != 0)
        {
            surfaces[window] = (demesne, surface);
        }
        return surface;
    }

    /// <summary>Whether the window's surface holds a presented frame of the game's, not one shown while it loads (<see cref="HasPresentedLoading"/>): one presented since the surface was last configured, with no frame acquired since. False while its native window is gone, and while the game has made no surface for it, as it can't until its render device is ready, so a test can iterate until this holds. Throws once the game has destroyed the surface.</summary>
    public bool HasPresented(Window window)
    {
        return HoldsFrame(window, false);
    }

    /// <summary>As <see cref="HasPresented(Window)"/>, for a frame shown while the game loads (<see cref="Rll.RenderFrame.PresentLoading"/>), such as the stage's loading picture.</summary>
    public bool HasPresentedLoading(Window window)
    {
        return HoldsFrame(window, true);
    }

    private bool HoldsFrame(Window window, bool loading)
    {
        if (windowless.Contains(window.NativeRid()) || !surfaces.TryGetValue(window.NativeRid(), out (RidDemesne Demesne, RidSurface Surface) found))
        {
            return false;
        }
        return RllNative.RenderSurfaceHasPresented(found.Demesne, found.Surface, loading);
    }

    /// <summary>The last frame presented to the window's surface, as the screen would show it: RGBA8 rows from the top, sRGB-encoded where the surface was configured with an sRGB format. Waits for the GPU by pumping the surface's render device and yielding between turns, never by running the engine, so game time stands still meanwhile. Throws when no surface was made for the window, when the game destroyed it, or when it has no presented frame (see <see cref="HasPresented"/>).</summary>
    public async Task<Image<Rgba8>> Capture(Window window)
    {
        (RidDemesne demesne, RidSurface surface) = SurfaceOf(window);
        RllNative.RenderSurfaceCaptureStart(demesne, surface);
        Stopwatch clock = Stopwatch.StartNew();
        while (RllNative.RenderSurfaceCaptureStatus(demesne, surface) == RenderReadbackStatus.Pending)
        {
            if (clock.Elapsed > bound)
            {
                throw new TimeoutException($"window {window.Id}'s capture was still pending after {bound.TotalSeconds}s");
            }
            await TestTurn.Next();
            RllNative.RenderPump(demesne);
        }
        uint width = RllNative.RenderSurfaceCaptureWidth(demesne, surface);
        uint height = RllNative.RenderSurfaceCaptureHeight(demesne, surface);
        byte[] bytes = new byte[width * height * 4];
        RllNative.RenderSurfaceCaptureTake(demesne, surface, bytes);
        return new Image<Rgba8>(width, height, MemoryMarshal.Cast<byte, Rgba8>(bytes));
    }

    /// <summary>Takes the window's native window away, as a phone's system does when the app goes to the background: the game's Window stays, its surface skips frames until <see cref="ReturnNativeWindow"/>, and one it makes meanwhile starts out skipping them. It suspends nothing by itself.</summary>
    public void ReleaseNativeWindow(Window window)
    {
        ThrowIfNotLive(window.NativeRid(), "take the native window of");
        if (!windowless.Add(window.NativeRid()))
        {
            throw new InvalidOperationException($"window {window.Id}'s native window is already gone");
        }
        if (surfaces.TryGetValue(window.NativeRid(), out (RidDemesne Demesne, RidSurface Surface) found))
        {
            // False when the game destroyed the surface, which a host can't know either.
            RllNative.RenderSurfaceOffscreenWindowRelease(found.Demesne, found.Surface);
        }
    }

    /// <summary>Gives the window a native window again after <see cref="ReleaseNativeWindow"/>: a new one, with nothing presented yet, which its surface draws to as the game last configured it.</summary>
    public void ReturnNativeWindow(Window window)
    {
        ThrowIfNotLive(window.NativeRid(), "give a native window to");
        if (!windowless.Remove(window.NativeRid()))
        {
            throw new InvalidOperationException($"window {window.Id} still has its native window");
        }
        if (surfaces.TryGetValue(window.NativeRid(), out (RidDemesne Demesne, RidSurface Surface) found))
        {
            RllNative.RenderSurfaceOffscreenWindowReturn(found.Demesne, found.Surface);
        }
    }

    private (RidDemesne Demesne, RidSurface Surface) SurfaceOf(Window window)
    {
        if (!surfaces.TryGetValue(window.NativeRid(), out (RidDemesne Demesne, RidSurface Surface) found))
        {
            throw new InvalidOperationException($"no render surface was made for window {window.Id}: the game hasn't called CreateSurface for it, or its render device isn't ready yet");
        }
        return found;
    }
}

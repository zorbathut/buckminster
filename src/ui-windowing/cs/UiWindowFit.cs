using System;
using Buckminster.Os;

namespace Buckminster.Ui;

/// <summary>Keeps a UI root fitted to a window, refitting when the fit is made, when the window's size, scale or safe area changes, and when <see cref="Policy"/> or <see cref="UserScale"/> is set. With no policy the root's <see cref="UiRoot.Scale"/> is the window's display scale times the user scale and it covers the whole window, so the UI stays the same size on screen wherever the window is shown and draws one texel per physical pixel. With a policy the root is a design of that size fitted to the window, and placed in it (<see cref="UiRoot.Origin"/>). Either way the root's <see cref="UiRoot.SafeArea"/> is what of the window's reaches into it, which keeps popups clear; the rest of the UI covers the window's edges, so a game keeps its own controls inside. While it lives, the fit is the root's one writer of its scale, size, origin and safe area: a game with a scale policy of its own sets them itself and makes no fit.</summary>
public sealed class UiWindowFit : IDisposable
{
    private bool disposed;
    private FitPolicy? policy;
    private float userScale = 1;

    /// <summary>Fits <paramref name="root"/> to <paramref name="window"/> now, and keeps it fitted until disposed.</summary>
    public UiWindowFit(UiRoot root, Window window)
    {
        Root = root;
        Window = window;
        window.Resized += OnChanged;
        window.ScaleChanged += OnChanged;
        window.SafeAreaChanged += OnChanged;
        Fit(policy, userScale);
    }

    public UiRoot Root { get; }

    public Window Window { get; }

    /// <summary>The design the root is fitted as, in logical units, or null to follow the window's display scale. A design fit ignores the display scale: it fills what it can of the window, whatever the window's DPI. A policy that can hang off a small window (<see cref="FitScale.Whole"/>) is refused, since a UI cut off at the window's edge can't be used; <see cref="FitScale.WholeOrShrink"/> keeps whole steps without that.</summary>
    public FitPolicy? Policy
    {
        get
        {
            return policy;
        }
        set
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (value is FitPolicy given && given.Scale == FitScale.Whole)
            {
                throw new ArgumentException("A UI window fit can't use FitScale.Whole, which hangs the UI off a window smaller than the design; use FitScale.WholeOrShrink for whole steps that shrink below 1.", nameof(value));
            }
            // Fitted before it's kept, so a policy the fit refuses (a design size that isn't finite and positive) leaves the fit as it was rather than throwing at every resize.
            Fit(value, userScale);
            policy = value;
        }
    }

    /// <summary>The player's UI size, 1 by default: larger makes the whole UI larger. It multiplies the display scale, or, with a <see cref="Policy"/>, divides the design size, so whole steps stay whole. Finite and positive.</summary>
    public float UserScale
    {
        get
        {
            return userScale;
        }
        set
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!float.IsFinite(value) || value <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "A UI's user scale must be finite and positive.");
            }
            Fit(policy, value);
            userScale = value;
        }
    }

    /// <summary>Stops following the window, leaving the root as last fitted.</summary>
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;
        Window.Resized -= OnChanged;
        Window.ScaleChanged -= OnChanged;
        Window.SafeAreaChanged -= OnChanged;
    }

    private void OnChanged(Window window)
    {
        Fit(policy, userScale);
    }

    private void Fit(FitPolicy? policy, float userScale)
    {
        Vector2I window = new Vector2I((int)Window.Width, (int)Window.Height);
        if (policy is not FitPolicy given)
        {
            float scale = Window.Scale * userScale;
            Root.Scale = scale;
            Root.SurfaceSize = new Vector2F(Window.Width / scale, Window.Height / scale);
            Root.Origin = new Vector2I(0, 0);
            Root.SafeArea = SafeAreaIn(new Rect2I(new Vector2I(0, 0), window), scale);
            return;
        }
        FitResult fit = FitResult.FromSurface(given with { DesignSize = given.DesignSize / userScale }, window);
        Root.Scale = fit.Scale;
        // The viewport in design units, not the pixels it rounds to, so a panel the design's size fits it exactly. A window with no area shows nothing.
        Root.SurfaceSize = fit.Pixels.Size == new Vector2I(0, 0) ? Vector2F.Zero : fit.Viewport;
        Root.Origin = fit.Pixels.Min;
        Root.SafeArea = SafeAreaIn(fit.Pixels, fit.Scale);
    }

    // How far the window's safe area lies in from the edges of `root`, the window's pixels the root covers, in the root's units: nothing at an edge the letterboxing already keeps clear.
    private Thickness SafeAreaIn(Rect2I root, float scale)
    {
        Insets safe = Window.SafeArea;
        float left = safe.Left - root.Min.X;
        float top = safe.Top - root.Min.Y;
        float right = root.Max.X - ((int)Window.Width - safe.Right);
        float bottom = root.Max.Y - ((int)Window.Height - safe.Bottom);
        return new Thickness(MathF.Max(0, left) / scale, MathF.Max(0, top) / scale, MathF.Max(0, right) / scale, MathF.Max(0, bottom) / scale);
    }
}

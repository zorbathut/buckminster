using System;
using Buckminster.Os;

namespace Buckminster.Ui;

/// <summary>Keeps a UI root fitted to a window: its <see cref="UiRoot.Scale"/> is the window's display scale and its <see cref="UiRoot.SurfaceSize"/> the window's size in logical units, set when the fit is made and again whenever the window's size or scale changes, so the UI stays the same size on screen wherever the window is shown and draws one texel per physical pixel. While it lives, the fit is the root's one writer of both: a game with its own scale policy (a pixel-art HUD at a whole scale, a UI-size setting) sets them itself and makes no fit.</summary>
public sealed class UiWindowFit : IDisposable
{
    private bool disposed;

    /// <summary>Fits <paramref name="root"/> to <paramref name="window"/> now, and keeps it fitted until disposed.</summary>
    public UiWindowFit(UiRoot root, Window window)
    {
        Root = root;
        Window = window;
        window.Resized += OnChanged;
        window.ScaleChanged += OnChanged;
        Fit();
    }

    public UiRoot Root { get; }

    public Window Window { get; }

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
    }

    private void OnChanged(Window window)
    {
        Fit();
    }

    private void Fit()
    {
        Root.Scale = Window.Scale;
        Root.SurfaceSize = new Vector2F(Window.Width / Window.Scale, Window.Height / Window.Scale);
    }
}

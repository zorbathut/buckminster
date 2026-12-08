using Buckminster.Host;

namespace Buckminster.Os;

/// <summary>The platform's clipboard for text, as a window uses it (<see cref="Window.Clipboard"/>).</summary>
public sealed class WindowClipboard
{
    private readonly IPlatformClipboard platform;
    private readonly Window window;

    internal WindowClipboard(IPlatformClipboard platform, Window window)
    {
        this.platform = platform;
        this.window = window;
    }

    /// <summary>Puts <paramref name="text"/> on the clipboard.</summary>
    public void Write(string text)
    {
        window.ThrowIfDestroyed();
        platform.WriteClipboard(text);
    }

    /// <summary>Asks for the clipboard's text, which arrives as the window's <see cref="Window.TextInserted"/> (<c>Pasted</c>) at a later pump, or not at all when there is none. On the web the browser's own paste chord delivers it instead, and this does nothing.</summary>
    public void RequestPaste()
    {
        window.ThrowIfDestroyed();
        platform.RequestPaste(window.NativeRid);
    }
}

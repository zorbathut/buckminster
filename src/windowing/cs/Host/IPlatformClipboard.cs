using Buckminster.Ffi;
using Buckminster.Os.Ffi;

namespace Buckminster.Host;

/// <summary>A platform's clipboard, for text. A platform module implements it beside <see cref="IPlatformWindowing"/> when it has one; <c>Window.Clipboard</c> finds it.</summary>
[ApiAudience(ApiAudiences.Host)]
public interface IPlatformClipboard
{
    /// <summary>Puts text on the clipboard.</summary>
    void WriteClipboard(string text);

    /// <summary>Asks for the clipboard's text, which arrives as a paste to <paramref name="window"/> (EventTextInsert, Pasted) at a later pump, or not at all when there is none. A web page can't read the clipboard outside a paste gesture without a permission prompt, so there the browser's own paste chord delivers it, and this does nothing.</summary>
    void RequestPaste(RidWindow window);
}

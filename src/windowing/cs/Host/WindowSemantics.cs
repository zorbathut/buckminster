using Buckminster.Ffi;
using Buckminster.Input.Ffi;
using Buckminster.Os;

namespace Buckminster.Host;

/// <summary>A window's assistive-tech bridge, as its one semantics writer uses it (<see cref="WindowHost.Semantics"/>): a UI bridge pushes what assistive tech is shown, while <see cref="Window.SemanticsActive"/>.</summary>
[ApiAudience(ApiAudiences.Host)]
public sealed class WindowSemantics
{
    private readonly IPlatformSemantics platform;
    private readonly Window window;

    internal WindowSemantics(IPlatformSemantics platform, Window window)
    {
        this.platform = platform;
        this.window = window;
    }

    /// <summary>Applies a change to the window's semantics tree: each listed node replaces its old self, a node leaves by its parent being listed without it, and the focus comes with every update. Push only while <see cref="Window.SemanticsActive"/>, the first time after it turns on with the whole tree.</summary>
    public void Push(SemanticUpdate update)
    {
        window.ThrowIfDestroyed();
        platform.PushSemantics(window.NativeRid, update);
    }
}

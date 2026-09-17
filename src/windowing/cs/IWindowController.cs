namespace Buckminster;

// The write side of a Window: the only way to change its size or raise its events. Window.Create hands out exactly one, to the ModuleWindow that owns the window, so a window is written by its owner and by nobody else. The methods carry no destroyed-window check, and an event family added here adds none: ModuleWindow.Resolve is where an event for a dead window is dropped.
internal interface IWindowController
{
    void RaiseResized(uint width, uint height);

    void RaiseCloseRequested();

    void RaiseFocusChanged(bool focused);

    void RaiseKey(KeyEventData key);
}

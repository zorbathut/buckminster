using Buckminster.Input;

namespace Buckminster.Os;

// The write side of a Window. Window.Create hands exactly one to the owning ModuleWindow, so only the owner writes a window. No destroyed-window checks here, including for new event families: ModuleWindow.Resolve drops events for dead windows.
internal interface IWindowController
{
    void RaiseResized(uint width, uint height);

    void RaiseCloseRequested();

    void RaiseFocusChanged(bool focused);

    void RaiseKey(KeyEventData key);
}

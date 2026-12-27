using Buckminster.Input;

namespace Buckminster.Os;

// The write side of a Window. Window.Create hands exactly one to the owning ModuleWindow, so only the owner writes a window. No destroyed-window checks here, including for new event families: ModuleWindow.Resolve drops events for dead windows.
internal interface IWindowController
{
    void RaiseResized(uint width, uint height);

    void RaiseScaleChanged(float scale);

    void RaiseSafeAreaChanged(Insets safeArea);

    void RaiseCloseRequested();

    void RaiseBackRequested();

    void Lose();

    void RaiseFocusChanged(bool focused);

    void RaiseKey(KeyEventData key);

    void RaiseTextInserted(TextInsertEventData insert);

    void RaiseTextPreedit(TextPreeditEventData preedit);

    void RaiseTextDeleted(TextDeleteEventData delete);

    void RaiseMouseMoved(MouseMoveEventData move);

    void RaiseMouseButton(MouseButtonEventData button);

    void RaiseMouseWheel(MouseWheelEventData wheel);

    void RaiseMouseInsideChanged(bool inside);

    void RaiseTouch(TouchEventData touch);

    void RaiseSemanticsActive(bool active);

    void RaiseSemanticAction(SemanticActionEventData action);
}

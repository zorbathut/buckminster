namespace Buckminster;

// Process-level app lifecycle (console suspend, web tab backgrounding, focus): hosts call Engine.NotifyLifecycle; modules and the game subscribe to Engine.Lifecycle. Per-window focus stays in the window event stream.
public enum LifecycleEvent
{
    Suspended,
    Resumed,
    FocusGained,
    FocusLost,
}

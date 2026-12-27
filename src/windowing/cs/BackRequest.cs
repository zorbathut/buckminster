namespace Buckminster.Os;

/// <summary>The system's Back, on its way through whoever may want it (<see cref="Window.BackRequested"/>).</summary>
public sealed class BackRequest
{
    internal BackRequest()
    {
    }

    /// <summary>Whether something took it, so a later handler leaves it alone and it asks nothing of the window.</summary>
    public bool IsUsed { get; private set; }

    /// <summary>Takes it: something was closed or stepped back from.</summary>
    public void Use()
    {
        IsUsed = true;
    }
}

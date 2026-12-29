using Buckminster.Ffi;

namespace Buckminster.Host;

/// <summary>A platform on which leaving an app isn't ending it: it goes to the background, and coming back finds it as it was. A platform module implements it beside <see cref="IPlatformWindowing"/> when that is what the system's Back does there; elsewhere a Back that nothing used asks the window to close.</summary>
[ApiAudience(ApiAudiences.Host)]
public interface IPlatformBackground
{
    /// <summary>Puts the app in the background, as the user going to another one does. It is suspended by the platform's own word of it, later.</summary>
    void EnterBackground();
}

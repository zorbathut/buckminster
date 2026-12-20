using Buckminster.Ffi;

namespace Buckminster.Host;

/// <summary>A platform's gamepads. A platform module implements it when it can read pads; the gamepad package's module starts it at its Initialize and stops it at its Shutdown. Between the two the platform reports pads on its event stream, and outside them it reports none, so a game without the gamepad module never sees a pad record. Here rather than in the gamepad package, which a host referencing would ship in every game.</summary>
[ApiAudience(ApiAudiences.Host)]
public interface IPlatformGamepads
{
    /// <summary>Starts reporting pads: one connect for every pad already present, then their input and their comings and goings.</summary>
    void StartGamepads();

    /// <summary>Stops reporting pads, forgetting them; a later start reports those still present as new connections.</summary>
    void StopGamepads();
}

namespace Buckminster.Ffi;

/// <summary>binding-facing access to a demesne.</summary>
[ApiAudience(ApiAudiences.Binding)]
public static class DemesneFfi
{
    /// <summary>The demesne's native handle, which exports acting in it take.</summary>
    public static RidDemesne Handle(this Demesne demesne)
    {
        return demesne.Handle;
    }
}

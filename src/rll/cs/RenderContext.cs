using Native = Buckminster.Rll.Ffi.Native;

namespace Buckminster;

/// <summary>A demesne's render initialization: construction starts the async device requests, and Pump, called every frame for the context's lifetime, advances them; Status settles once it leaves Pending. Init never blocks, and failure is queryable through Status, never an exception; the log carries the diagnosis. Owns nothing and needs no Dispose: render state tears down with the demesne.</summary>
public sealed class RenderContext
{
    private readonly Demesne demesne;

    /// <summary>Where initialization stands as of the last Pump; Pending before the first.</summary>
    public RenderInitStatus Status { get; private set; } = RenderInitStatus.Pending;

    /// <summary>Starts render initialization on the demesne.</summary>
    public RenderContext(Demesne demesne)
    {
        this.demesne = demesne;
        Native.RenderInitStart(demesne.Handle);
    }

    /// <summary>Advances initialization and updates Status. Call it every frame: it is cheap once Ready or Failed, and future async completions ride the same pump.</summary>
    public void Pump()
    {
        Status = Native.RenderPump(demesne.Handle);
    }
}

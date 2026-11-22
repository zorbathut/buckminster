using Native = Buckminster.Rll.Ffi.Native;

namespace Buckminster;

// Per-demesne render initialization: construction starts the async requests and Pump advances them once per frame; init never blocks. Failure is queryable (IsFailed), never an exception; the log carries the diagnosis. Owns nothing and needs no Dispose: render state tears down with the demesne.
public sealed class RenderContext
{
    private readonly Demesne demesne;

    public bool IsReady { get; private set; }
    public bool IsFailed { get; private set; }

    public RenderContext(Demesne demesne)
    {
        this.demesne = demesne;
        Native.RenderInitStart(demesne.Handle);
    }

    // Cheap and harmless after Ready; future async completions ride the same pump.
    public void Pump()
    {
        (bool ready, bool failed) = Native.RenderPump(demesne.Handle);
        IsReady = ready;
        IsFailed = failed;
    }
}

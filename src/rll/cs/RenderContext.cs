using Native = Buckminster.Rll.Ffi.Native;

namespace Buckminster;

// The per-demesne render initialization handle: construction kicks off the async adapter/device requests (init never blocks -- the browser can't, so desktop doesn't either), Pump advances them once per frame, readiness is polled state. Init failure is queryable (IsFailed), never an exception: errors are bugs and the log record carries the diagnosis. A facade over demesne-resident state -- it owns nothing and needs no Dispose; render state tears down with the demesne.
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

    // Advances the demesne's async render work one step. Cheap and harmless after Ready -- future async completions ride the same pump.
    public void Pump()
    {
        (bool ready, bool failed) = Native.RenderPump(demesne.Handle);
        IsReady = ready;
        IsFailed = failed;
    }
}

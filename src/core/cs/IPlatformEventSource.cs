using System;

namespace Buckminster;

// The core-owned seam between ModuleEvents and a host's platform module: one pump, one bulk poll of whole event-wire records (the record format contract lives on src/core/rust/event.rs). Internal + InternalsVisibleTo by decision, same fence as the windowing seam: platform providers are host assemblies, which are IVT'd; a future non-IVT'd provider is a named fence, not an accident.
internal interface IPlatformEventSource
{
    void Pump();

    (uint Written, uint Remaining) Poll(Span<byte> buffer);
}

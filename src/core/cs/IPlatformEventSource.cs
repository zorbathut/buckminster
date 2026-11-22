using System;

namespace Buckminster;

// The seam between ModuleEvents and a host's platform module: one pump, one bulk poll of whole event-wire records (format on src/core/rust/event.rs). Internal by decision: platform providers are IVT'd host assemblies, so a non-IVT'd provider would be a deliberate fence.
internal interface IPlatformEventSource
{
    void Pump();

    (uint Written, uint Remaining) Poll(Span<byte> buffer);
}

using System;

namespace Buckminster.Hosting;

/// <summary>A platform's event feed, which the boot list's ModuleEvents drains: one pump, then bulk polls of whole event-wire records (format on src/core/rust/event.rs). A host's platform module implements it.</summary>
public interface IPlatformEventSource
{
    /// <summary>Gathers the platform's pending events, once per frame before polling.</summary>
    void Pump();

    /// <summary>Copies whole records into `buffer`: the bytes written, and how many records are still waiting.</summary>
    (uint Written, uint Remaining) Poll(Span<byte> buffer);
}

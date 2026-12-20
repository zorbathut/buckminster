using System;
using Buckminster.Ffi;

namespace Buckminster.Host;

/// <summary>A platform's event feed, which the boot list's ModuleEvents drains: one pump, then bulk polls of whole event-wire records (format on src/core/rust/event.rs). A host's platform module implements it.</summary>
[ApiAudience(ApiAudiences.Host)]
public interface IPlatformEventSource
{
    /// <summary>Gathers the platform's pending events, once per frame before polling.</summary>
    void Pump();

    /// <summary>Copies whole records into `buffer`: the bytes written, and how many records are still waiting. When not even the first waiting record fits, it copies nothing, writes that record's 12-byte header into `buffer` and returns 0 written with the records still waiting, so the dispatcher can grow its buffer to the size the header gives (the Rust half's <c>EventQueue::poll</c> does this).</summary>
    (uint Written, uint Remaining) Poll(Span<byte> buffer);
}

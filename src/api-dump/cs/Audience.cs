using System;

namespace Buckminster.ApiDump;

// The one home of the API audience rule (ARCHITECTURE "API audiences"): which namespaces are the binding-facing and host-facing APIs rather than game-facing. The dump records each namespace's audience for tools/lib/apigen.py, whose audience keys these values are (each renders as a section of its module's page), and AudienceFenceTests fences on it.
internal static class Audience
{
    // The binding-facing API: core's Buckminster.Ffi and every module's <namespace>.Ffi.
    internal const string Binding = "ffi";
    // The host-facing API: Buckminster.Host exactly, so the concrete hosts' own namespaces under it (Buckminster.Host.Desktop) stay game-facing.
    internal const string Host = "host";

    // Null for a game-facing namespace.
    internal static string? Of(string? ns)
    {
        if (ns == null)
        {
            return null;
        }
        if (ns == "Buckminster.Ffi" || (ns.StartsWith("Buckminster.", StringComparison.Ordinal) && ns.EndsWith(".Ffi", StringComparison.Ordinal)))
        {
            return Binding;
        }
        if (ns == "Buckminster.Host")
        {
            return Host;
        }
        return null;
    }
}

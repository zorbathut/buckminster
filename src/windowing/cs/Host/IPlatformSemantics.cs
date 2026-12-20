using Buckminster.Ffi;
using Buckminster.Input.Ffi;
using Buckminster.Os.Ffi;

namespace Buckminster.Host;

/// <summary>A platform's assistive-tech bridge: AccessKit on desktop, the page's accessibility mirror on the web. A platform module implements it beside <see cref="IPlatformWindowing"/> when it has one; <see cref="WindowHost.Semantics"/> finds it. Activation and assistive tech's requests come back as events (EventSemanticsActive, EventSemanticAction).</summary>
[ApiAudience(ApiAudiences.Host)]
public interface IPlatformSemantics
{
    /// <summary>Applies a change to <paramref name="window"/>'s semantics tree, in AccessKit's shape (<see cref="SemanticUpdate"/>). Called only while the window's semantics are active, the first time with the whole tree.</summary>
    void PushSemantics(RidWindow window, SemanticUpdate update);
}

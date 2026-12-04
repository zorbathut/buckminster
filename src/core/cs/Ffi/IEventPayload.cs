namespace Buckminster.Ffi;

// The type id is a static abstract, so ModuleEvents.Register<T> needs no reflection or per-call-site id; the validator runs after decode, throwing on any enum discriminant (at any depth) the Rust definition doesn't declare.
/// <summary>An event payload's wire contract, implemented by generated event mirrors.</summary>
public interface IEventPayload
{
    /// <summary>The event type's id on the wire.</summary>
    static abstract ulong BuckminsterTypeId { get; }

    /// <summary>Throws on a value the Rust definition doesn't allow.</summary>
    void BuckminsterValidate();
}

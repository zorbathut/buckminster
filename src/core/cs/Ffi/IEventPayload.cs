namespace Buckminster.Ffi;

// Implemented by generated event mirrors: the type id as a static abstract, so ModuleEvents.Register<T> needs no reflection or per-call-site id; and a validator the dispatcher runs after decode, throwing on any enum discriminant (at any depth) the Rust definition doesn't declare. Internal; cross-assembly mirrors use the generated plumbing's InternalsVisibleTo.
internal interface IEventPayload
{
    static abstract ulong BuckminsterTypeId { get; }

    void BuckminsterValidate();
}

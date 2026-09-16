namespace Buckminster.Ffi;

// The registration contract generated event mirrors implement: the macro-derived type id as a static abstract member, so ModuleEvents.Register<T> reads it generically with no reflection and no per-call-site id argument to get wrong, and the generated per-record validator the dispatcher runs after decode (it throws if any enum field, at any nesting depth, holds a discriminant the Rust definition does not declare -- the record's bytes are whatever the producer wrote). Internal like the mirrors themselves; cross-assembly implementations ride the same InternalsVisibleTo the generated plumbing does.
internal interface IEventPayload
{
    static abstract ulong BuckminsterTypeId { get; }

    void BuckminsterValidate();
}

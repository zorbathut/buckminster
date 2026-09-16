using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Buckminster.Ffi;

namespace Buckminster;

// The generic event dispatcher: drains the platform source's record stream and routes each record to the handler registered for its type id, itself knowing no event type at all -- modules register the types they own (windowing claims the window-addressed families; a windowless family like gamepad registers from its own module later). Dispatch is the envelope-level determinism seam: every live platform event flows through it, and the future recorded-input trace taps and replays there, covering every family at once.
internal sealed class ModuleEvents : IModule
{
    internal delegate void HandlerEvent<T>(in T e) where T : unmanaged, IEventPayload;

    private delegate void Decoder(ReadOnlySpan<byte> payload);

    private readonly IPlatformEventSource? source;
    private readonly Dictionary<ulong, Decoder> handlers = new Dictionary<ulong, Decoder>();

    // Sourceless: nothing pumps, but Dispatch still routes -- composition tests and the future trace replay enter there.
    internal ModuleEvents()
    {
    }

    internal ModuleEvents(IPlatformEventSource source)
    {
        this.source = source;
    }

    // Same known edge as the windowing seam: validated by TYPE, so forgetting to boot-list the platform module fails loudly here.
    public Type[] Dependencies
    {
        get { return source != null ? new[] { source.GetType() } : Type.EmptyTypes; }
    }

    public void Initialize()
    {
    }

    public void Shutdown()
    {
    }

    public void PumpEvents()
    {
        if (source == null)
        {
            return;
        }
        source.Pump();
        Span<byte> buffer = stackalloc byte[1024];
        while (true)
        {
            (uint written, uint remaining) = source.Poll(buffer);
            int cursor = 0;
            while (cursor < (int)written)
            {
                ulong typeId = MemoryMarshal.Read<ulong>(buffer.Slice(cursor, 8));
                uint size = MemoryMarshal.Read<uint>(buffer.Slice(cursor + 8, 4));
                // Framing validation, same stance as the per-type size check below: a declared size overrunning the polled bytes can only be our own producer's bug, and walking it would misdecode everything after it.
                if ((uint)cursor + 12u + size > written)
                {
                    throw new InvalidOperationException($"event record at offset {cursor} declares {size} payload bytes, overrunning the {written} bytes polled: producer framing is corrupt");
                }
                Dispatch(typeId, buffer.Slice(cursor + 12, (int)size));
                cursor += 12 + (int)size;
            }
            if (remaining == 0)
            {
                break;
            }
        }
    }

    public void Tick(double dt)
    {
    }

    // Registration is per-instance and happens in claimant constructors, so it survives Initialize/Shutdown cycling without re-registering.
    internal void Register<T>(HandlerEvent<T> handler) where T : unmanaged, IEventPayload
    {
        ulong typeId = T.BuckminsterTypeId;
        if (handlers.ContainsKey(typeId))
        {
            throw new InvalidOperationException($"event type id {typeId:x16} is already registered: a double registration, or a type-id collision the dump-time validation should have caught");
        }
        handlers.Add(typeId, payload =>
        {
            // MemoryMarshal.Read alone would silently ignore EXCESS bytes; a size disagreement between producer and consumer is always our own bug and must be loud.
            if (payload.Length != Unsafe.SizeOf<T>())
            {
                throw new InvalidOperationException($"event record for type id {typeId:x16} carries {payload.Length} payload bytes but {typeof(T).Name} is {Unsafe.SizeOf<T>()}: producer and consumer disagree on the type's layout");
            }
            T e = MemoryMarshal.Read<T>(payload);
            // Enum fields decoded by copy hold whatever bytes the producer wrote; the generated validator makes an undeclared discriminant loud here, before a handler ever sees a garbage enum.
            e.BuckminsterValidate();
            handler(in e);
        });
    }

    internal void Dispatch(ulong typeId, ReadOnlySpan<byte> payload)
    {
        if (handlers.TryGetValue(typeId, out Decoder? decoder))
        {
            decoder(payload);
            return;
        }
        // An unregistered id is legitimate composition (a producer emitting a family nothing consumes) but also the exact symptom of an id drift bug: keyed by type id, the first sighting is loud and the rest stay out of the per-frame log.
        if (!Log.WarnOnce($"event type id {typeId:x16} has no registered handler; dropping it (and logging later drops of this id at Debug)", key: typeId))
        {
            Log.Debug($"event type id {typeId:x16} has no registered handler; dropped");
        }
    }
}

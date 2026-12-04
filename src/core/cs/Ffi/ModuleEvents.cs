using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Buckminster.Hosting;

namespace Buckminster.Ffi;

// The generic event dispatcher: drains the platform source's records and routes each to the handler registered for its type id, knowing no event type itself; modules register the types they own. Dispatch is the determinism seam: every live platform event flows through it, so the future input trace records and replays there for every family at once.
/// <summary>The engine's platform event dispatcher, which a host boot-lists beside its platform module: it drains the boot list's one IPlatformEventSource and hands each record to the module that registered its event type.</summary>
public sealed class ModuleEvents : IModule
{
    /// <summary>A registered handler, given each decoded event of its type.</summary>
    public delegate void HandlerEvent<T>(in T e) where T : unmanaged, IEventPayload;

    private delegate void Decoder(ReadOnlySpan<byte> payload);

    // Found at Initialize when resolveSource; otherwise wired by hand.
    private IPlatformEventSource? source;
    private readonly bool resolveSource;
    // Each type id's decoder, with the payload type that claimed it, which names a collision.
    private readonly Dictionary<ulong, (Type Payload, Decoder Decode)> handlers = new Dictionary<ulong, (Type, Decoder)>();

    /// <summary>The dispatcher for the boot list's event source, which it finds at Initialize.</summary>
    public ModuleEvents()
    {
        resolveSource = true;
    }

    // Wired by hand, for the dispatcher's own tests: a null source pumps nothing, but Dispatch still routes (the future trace replay enters there).
    internal ModuleEvents(IPlatformEventSource? source)
    {
        this.source = source;
    }

    /// <summary>The boot list's event source, so forgetting to boot-list one fails loudly.</summary>
    public Type[] Dependencies
    {
        get
        {
            if (resolveSource)
            {
                return new[] { typeof(IPlatformEventSource) };
            }
            return source != null ? new[] { source.GetType() } : Type.EmptyTypes;
        }
    }

    /// <summary>Finds the event source.</summary>
    public void Initialize()
    {
        if (resolveSource)
        {
            source = Engine.Module<IPlatformEventSource>();
        }
    }

    /// <summary>Drops every registration: claimants register again at their next Initialize.</summary>
    public void Shutdown()
    {
        handlers.Clear();
        if (resolveSource)
        {
            source = null;
        }
    }

    /// <summary>Pumps the source and dispatches every record it has.</summary>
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
                // Overrunning framing can only be our own producer's bug, and walking it would misdecode everything after it.
                if ((uint)cursor + 12u > written)
                {
                    throw new EngineInternalException($"event record at offset {cursor} has no room for its 12-byte header in the {written} bytes polled: producer framing is corrupt");
                }
                ulong typeId = MemoryMarshal.Read<ulong>(buffer.Slice(cursor, 8));
                uint size = MemoryMarshal.Read<uint>(buffer.Slice(cursor + 8, 4));
                if ((uint)cursor + 12u + size > written)
                {
                    throw new EngineInternalException($"event record at offset {cursor} declares {size} payload bytes, overrunning the {written} bytes polled: producer framing is corrupt");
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

    /// <summary>Nothing per tick.</summary>
    public void Tick(double dt)
    {
    }

    /// <summary>Claims event type T: each of its records is decoded, validated and handed to `handler`. Claimants register in their Initialize, which runs after this module's because they depend on it; registrations last until this module shuts down. One handler per type: a second registration of a type is refused.</summary>
    public void Register<T>(HandlerEvent<T> handler) where T : unmanaged, IEventPayload
    {
        ulong typeId = T.BuckminsterTypeId;
        if (handlers.TryGetValue(typeId, out (Type Payload, Decoder Decode) claimed))
        {
            if (claimed.Payload == typeof(T))
            {
                throw new InvalidOperationException($"event type {typeof(T).Name} (id {typeId:x16}) is already registered: one module claims each event type, once per engine cycle");
            }
            throw new InvalidOperationException($"event types {typeof(T).Name} and {claimed.Payload.Name} share type id {typeId:x16}, so their records can't be told apart; one of them needs a different id");
        }
        Decoder decode = payload =>
        {
            // MemoryMarshal.Read would silently ignore excess bytes; a size disagreement is always our own bug.
            if (payload.Length != Unsafe.SizeOf<T>())
            {
                throw new EngineInternalException($"event record for type id {typeId:x16} carries {payload.Length} payload bytes but {typeof(T).Name} is {Unsafe.SizeOf<T>()}: producer and consumer disagree on the type's layout");
            }
            T e = MemoryMarshal.Read<T>(payload);
            // Enum fields hold whatever bytes the producer wrote; reject undeclared discriminants before a handler sees them.
            e.BuckminsterValidate();
            handler(in e);
        };
        handlers.Add(typeId, (typeof(T), decode));
    }

    internal void Dispatch(ulong typeId, ReadOnlySpan<byte> payload)
    {
        if (handlers.TryGetValue(typeId, out (Type Payload, Decoder Decode) claimed))
        {
            claimed.Decode(payload);
            return;
        }
        // An unregistered id is legitimate (a family nothing consumes) but is also the symptom of id drift: warn once per id, then keep it out of the per-frame log.
        if (!Log.WarnOnce($"event type id {typeId:x16} has no registered handler; dropping it (and logging later drops of this id at Debug)", key: typeId))
        {
            Log.Debug($"event type id {typeId:x16} has no registered handler; dropped");
        }
    }
}

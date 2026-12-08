using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Buckminster.Ffi;
using Buckminster.Host;

namespace Buckminster.Tests;

// A scripted IPlatformEventSource that drains whole records only, like the Rust queue; boot-listable because ModuleEvents depends on its source by type. Push reads the type id from the payload type, so a record's id cannot disagree with its payload; PushRaw is the escape for deliberately malformed records.
public sealed class ModuleEventSourceFake : IModule, IPlatformEventSource
{
    private readonly List<byte[]> records = new List<byte[]>();

    public int Pumps { get; private set; }

    public Type[] Dependencies
    {
        get { return Type.EmptyTypes; }
    }

    public void Initialize()
    {
    }

    public void Shutdown()
    {
    }

    public void PumpEvents()
    {
    }

    public void Tick(double dt)
    {
    }

    // Internal because its constraint names core's internal IEventPayload.
    internal void Push<T>(in T e) where T : unmanaged, IEventPayload
    {
        if (T.BuckminsterHasTail)
        {
            throw new InvalidOperationException($"{typeof(T).Name} carries a tail; push it with PushTail");
        }
        PushRecord(in e, ReadOnlySpan<byte>.Empty);
    }

    internal void PushTail<T>(in T e, ReadOnlySpan<byte> tail) where T : unmanaged, IEventPayload
    {
        if (!T.BuckminsterHasTail)
        {
            throw new InvalidOperationException($"{typeof(T).Name} carries no tail; push it with Push");
        }
        PushRecord(in e, tail);
    }

    private void PushRecord<T>(in T e, ReadOnlySpan<byte> tail) where T : unmanaged, IEventPayload
    {
        int size = System.Runtime.CompilerServices.Unsafe.SizeOf<T>();
        byte[] record = new byte[12 + size + tail.Length];
        MemoryMarshal.Write(record.AsSpan(0, 8), T.BuckminsterTypeId);
        MemoryMarshal.Write(record.AsSpan(8, 4), (uint)(size + tail.Length));
        MemoryMarshal.Write(record.AsSpan(12, size), in e);
        tail.CopyTo(record.AsSpan(12 + size));
        records.Add(record);
    }

    // A raw record with an arbitrary payload, for the loud-mismatch paths.
    public void PushRaw(ulong typeId, byte[] payload)
    {
        byte[] record = new byte[12 + payload.Length];
        MemoryMarshal.Write(record.AsSpan(0, 8), typeId);
        MemoryMarshal.Write(record.AsSpan(8, 4), (uint)payload.Length);
        payload.CopyTo(record.AsSpan(12));
        records.Add(record);
    }

    void IPlatformEventSource.Pump()
    {
        Pumps += 1;
    }

    (uint Written, uint Remaining) IPlatformEventSource.Poll(Span<byte> buffer)
    {
        // The real queue's contract: whole records only; a head record too big for the buffer stays queued, and its header is written so the caller can grow.
        if (records.Count > 0 && records[0].Length > buffer.Length)
        {
            if (buffer.Length >= 12)
            {
                records[0].AsSpan(0, 12).CopyTo(buffer);
            }
            return (0, (uint)records.Count);
        }
        int written = 0;
        while (records.Count > 0 && records[0].Length <= buffer.Length - written)
        {
            records[0].CopyTo(buffer.Slice(written));
            written += records[0].Length;
            records.RemoveAt(0);
        }
        return ((uint)written, (uint)records.Count);
    }
}

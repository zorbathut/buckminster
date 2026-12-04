using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Buckminster.Ffi;
using Buckminster.Hosting;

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
        ulong typeId = T.BuckminsterTypeId;
        int size = System.Runtime.CompilerServices.Unsafe.SizeOf<T>();
        byte[] record = new byte[12 + size];
        MemoryMarshal.Write(record.AsSpan(0, 8), typeId);
        MemoryMarshal.Write(record.AsSpan(8, 4), (uint)size);
        MemoryMarshal.Write(record.AsSpan(12, size), in e);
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
        // The real queue's contract: whole records only, and an oversize head record is dropped and reported as an internal fault (the poll buffer is ModuleEvents' own); returning (0, N) forever would hang the drain loop instead of failing the test.
        if (records.Count > 0 && records[0].Length > buffer.Length && buffer.Length > 0)
        {
            int length = records[0].Length;
            records.RemoveAt(0);
            throw new EngineInternalException($"event record of {length} bytes cannot fit the {buffer.Length}-byte poll buffer and was dropped");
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

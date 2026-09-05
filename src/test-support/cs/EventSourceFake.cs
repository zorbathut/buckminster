using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Buckminster.Tests;

// A scripted IPlatformEventSource: buffers whole event-wire records and drains them with the same whole-records-only framing the Rust queue implements, and doubles as a boot-listable IModule the way a real platform module is (ModuleEvents declares a by-type dependency on its source). Push takes the type id explicitly rather than constraining on core's internal IEventPayload -- a public member cannot name an internal interface in its constraints; call sites pass the generated BuckminsterTypeId constant.
public sealed class EventSourceFake : IModule, IPlatformEventSource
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

    public void Push<T>(ulong typeId, in T e) where T : unmanaged
    {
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
        // Both halves of the real queue's contract: whole records only, and an oversize head record is reported loudly AND dropped -- returning (0, N) forever would wedge the caller's drain loop, turning a bad test into a hung suite instead of a failed one.
        if (records.Count > 0 && records[0].Length > buffer.Length && buffer.Length > 0)
        {
            int length = records[0].Length;
            records.RemoveAt(0);
            throw new InvalidOperationException($"event record of {length} bytes cannot fit the {buffer.Length}-byte poll buffer and was dropped");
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

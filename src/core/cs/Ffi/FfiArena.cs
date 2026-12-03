using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace Buckminster.Ffi;

/// <summary>A string or list on a descriptor's wire: an arena offset and a length (bytes for a string, elements for a list). Mirrors core's Rust WireSpan.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct FfiWireSpan
{
    internal uint Offset;
    internal uint Len;
}

/// <summary>The byte arena one descriptor crosses the FFI in (wire rules: ARCHITECTURE.md, FFI, "Descriptors"). The generated wrapper reserves the root first, so it sits at offset 0, and encoding appends everything the root references. One arena per call, a local of the generated wrapper; never pooled or shared.</summary>
internal sealed class FfiArena
{
    private byte[] buffer = new byte[256];

    internal int Length { get; private set; }

    /// <summary>The backing array, which a caller pins; only the first Length bytes are the arena.</summary>
    internal byte[] Bytes
    {
        get { return buffer; }
    }

    /// <summary>Appends size bytes and returns their offset. Never returns 0 except for the first allocation (the root), and a zero-size node still takes a byte, so offset 0 stays unambiguous as "absent".</summary>
    internal int Allocate(int size)
    {
        int offset = Length;
        int needed = offset + Math.Max(size, 1);
        if (needed > buffer.Length)
        {
            Array.Resize(ref buffer, Math.Max(needed, buffer.Length * 2));
        }
        Length = needed;
        return offset;
    }

    internal void Write<T>(int offset, T value) where T : unmanaged
    {
        MemoryMarshal.Write(buffer.AsSpan(offset), in value);
    }

    /// <summary>Appends a node and returns its offset, for an optional field.</summary>
    internal unsafe uint Node<T>(T value) where T : unmanaged
    {
        int offset = Allocate(sizeof(T));
        Write(offset, value);
        return (uint)offset;
    }

    internal FfiWireSpan String(string value)
    {
        int length = Encoding.UTF8.GetByteCount(value);
        int offset = Allocate(length);
        Encoding.UTF8.GetBytes(value, buffer.AsSpan(offset, length));
        return new FfiWireSpan { Offset = (uint)offset, Len = (uint)length };
    }

    /// <summary>Appends a list's wire nodes contiguously, encoding each item after its slot is reserved, so an item's own strings and lists land after the list.</summary>
    internal unsafe FfiWireSpan List<T, TWire>(IReadOnlyList<T> items, Func<T, FfiArena, TWire> encode) where TWire : unmanaged
    {
        int offset = Allocate(sizeof(TWire) * items.Count);
        for (int index = 0; index < items.Count; index++)
        {
            Write(offset + index * sizeof(TWire), encode(items[index], this));
        }
        return new FfiWireSpan { Offset = (uint)offset, Len = (uint)items.Count };
    }
}

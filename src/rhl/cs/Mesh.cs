using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Buckminster.Rll;

namespace Buckminster.Rhl;

/// <summary>Vertices and the triangle indices into them, with the layout naming each vertex attribute's semantic. Released by Dispose, or once collected (Renderer).</summary>
public sealed class Mesh : IDisposable
{

    internal Renderer Renderer { get; }
    internal RenderBuffer Vertices { get; }
    internal RenderBuffer Indices { get; }
    internal RenderIndexFormat IndexFormat { get; }
    internal uint IndexCount { get; }
    internal bool Released { get; private set; }

    /// <summary>How the vertices are laid out.</summary>
    public VertexLayout Layout { get; }

    private Mesh(Renderer renderer, RenderBuffer vertices, RenderBuffer indices, RenderIndexFormat indexFormat, uint indexCount, VertexLayout layout)
    {
        Renderer = renderer;
        Vertices = vertices;
        Indices = indices;
        IndexFormat = indexFormat;
        IndexCount = indexCount;
        Layout = layout;
    }

    internal static Mesh Create<TVertex, TIndex>(Renderer renderer, ReadOnlySpan<TVertex> vertices, VertexLayout layout, ReadOnlySpan<TIndex> indices, RenderIndexFormat indexFormat) where TVertex : unmanaged where TIndex : unmanaged
    {
        if (layout.Stride != (uint)Unsafe.SizeOf<TVertex>())
        {
            throw new ArgumentException($"the layout's stride is {layout.Stride} bytes, but a {typeof(TVertex).Name} is {Unsafe.SizeOf<TVertex>()}", nameof(layout));
        }
        if (vertices.IsEmpty || indices.IsEmpty)
        {
            throw new ArgumentException("a mesh needs vertices and indices");
        }
        RenderBuffer vertexBuffer = Upload(renderer, vertices, RenderBufferUsage.Vertex);
        RenderBuffer indexBuffer;
        try
        {
            indexBuffer = Upload(renderer, indices, RenderBufferUsage.Index);
        }
        catch (Exception)
        {
            vertexBuffer.Destroy();
            throw;
        }
        return new Mesh(renderer, vertexBuffer, indexBuffer, indexFormat, (uint)indices.Length, layout);
    }

    private static RenderBuffer Upload<T>(Renderer renderer, ReadOnlySpan<T> data, RenderBufferUsage usage) where T : unmanaged
    {
        ulong bytes = (ulong)data.Length * (ulong)Unsafe.SizeOf<T>();
        // WriteBuffer copies whole 4-byte words, so a buffer of an odd number of 16-bit indices is rounded up.
        RenderBuffer buffer = renderer.Device.CreateBuffer(new RenderBufferDescriptor { Size = (bytes + 3) & ~3ul, Usage = usage | RenderBufferUsage.CopyDst });
        if (bytes % 4 == 0)
        {
            renderer.Device.Queue.WriteBuffer(buffer, 0, data);
        }
        else
        {
            byte[] padded = new byte[(bytes + 3) & ~3ul];
            MemoryMarshal.AsBytes(data).CopyTo(padded);
            renderer.Device.Queue.WriteBuffer(buffer, 0, (ReadOnlySpan<byte>)padded);
        }
        return buffer;
    }

    /// <summary>Hands the mesh's buffers to its renderer for release.</summary>
    public void Dispose()
    {
        Release();
        GC.SuppressFinalize(this);
    }

    ~Mesh()
    {
        Release();
    }

    private void Release()
    {
        if (Released)
        {
            return;
        }
        Released = true;
        Renderer.QueueRelease(Vertices);
        Renderer.QueueRelease(Indices);
    }
}

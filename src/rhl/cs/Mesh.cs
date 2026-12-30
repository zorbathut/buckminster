using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Buckminster.Rll;

namespace Buckminster.Rhl;

/// <summary>Vertices and the triangle indices into them, with the layout naming each vertex attribute's semantic. Released by Dispose, or once collected (Renderer). A transient mesh, made by a <see cref="Pass"/>, belongs to that pass instead: it can be drawn only in that pass, and its data goes when the pass ends.</summary>
public sealed class Mesh : IDisposable
{
    internal Renderer Renderer { get; }
    // Null for a transient mesh, whose data lives in its pass's arenas until the pass records, and without a GPU (Renderer.WithoutGpu).
    internal RenderBuffer? Vertices { get; }
    internal RenderBuffer? Indices { get; }
    internal RenderIndexFormat IndexFormat { get; }
    internal uint IndexCount { get; }
    // Null for a transient mesh, which its pass owns; `ended` is whether that one was disposed.
    private readonly LoadedHandle? loaded;
    private bool ended;

    internal bool Released
    {
        get
        {
            return loaded?.Released ?? ended;
        }
    }

    // A transient mesh's pass, and where its data starts in that pass's arenas (bytes).
    internal Pass? TransientPass { get; }
    internal ulong VertexOffset { get; }
    internal ulong VertexBytes { get; }
    internal ulong IndexOffset { get; }
    internal ulong IndexBytes { get; }

    /// <summary>How the vertices are laid out.</summary>
    public VertexLayout Layout { get; }

    private Mesh(Renderer renderer, LoadedHandle loaded, RenderBuffer? vertices, RenderBuffer? indices, RenderIndexFormat indexFormat, uint indexCount, VertexLayout layout)
    {
        Renderer = renderer;
        this.loaded = loaded;
        Vertices = vertices;
        Indices = indices;
        IndexFormat = indexFormat;
        IndexCount = indexCount;
        Layout = layout;
    }

    private Mesh(Renderer renderer, Pass pass, ulong vertexOffset, ulong vertexBytes, ulong indexOffset, ulong indexBytes, RenderIndexFormat indexFormat, uint indexCount, VertexLayout layout)
    {
        Renderer = renderer;
        TransientPass = pass;
        VertexOffset = vertexOffset;
        VertexBytes = vertexBytes;
        IndexOffset = indexOffset;
        IndexBytes = indexBytes;
        IndexFormat = indexFormat;
        IndexCount = indexCount;
        Layout = layout;
    }

    internal static Mesh Create<TVertex, TIndex>(Renderer renderer, ReadOnlySpan<TVertex> vertices, VertexLayout layout, ReadOnlySpan<TIndex> indices, RenderIndexFormat indexFormat, LoadedSite site) where TVertex : unmanaged where TIndex : unmanaged
    {
        Check(vertices, layout, indices);
        ulong bytes = (ulong)vertices.Length * (ulong)Unsafe.SizeOf<TVertex>() + (ulong)indices.Length * (ulong)Unsafe.SizeOf<TIndex>();
        if (!renderer.CanDraw)
        {
            return new Mesh(renderer, renderer.Entries.Own(typeof(Mesh), site, bytes), null, null, indexFormat, (uint)indices.Length, layout);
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
        return new Mesh(renderer, renderer.Entries.Own(typeof(Mesh), site, bytes, vertexBuffer, indexBuffer), vertexBuffer, indexBuffer, indexFormat, (uint)indices.Length, layout);
    }

    internal static Mesh CreateTransient<TVertex, TIndex>(Renderer renderer, Pass pass, ReadOnlySpan<TVertex> vertices, VertexLayout layout, ReadOnlySpan<TIndex> indices, RenderIndexFormat indexFormat, ulong vertexOffset, ulong indexOffset) where TVertex : unmanaged where TIndex : unmanaged
    {
        return new Mesh(renderer, pass, vertexOffset, (ulong)vertices.Length * (ulong)Unsafe.SizeOf<TVertex>(), indexOffset, (ulong)indices.Length * (ulong)Unsafe.SizeOf<TIndex>(), indexFormat, (uint)indices.Length, layout);
    }

    internal static void Check<TVertex, TIndex>(ReadOnlySpan<TVertex> vertices, VertexLayout layout, ReadOnlySpan<TIndex> indices) where TVertex : unmanaged where TIndex : unmanaged
    {
        if (layout.Stride != (uint)Unsafe.SizeOf<TVertex>())
        {
            throw new ArgumentException($"the layout's stride is {layout.Stride} bytes, but a {typeof(TVertex).Name} is {Unsafe.SizeOf<TVertex>()}", nameof(layout));
        }
        if (vertices.IsEmpty || indices.IsEmpty)
        {
            throw new ArgumentException("a mesh needs vertices and indices");
        }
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
        if (loaded == null)
        {
            ended = true;
            return;
        }
        loaded.Dispose();
    }
}

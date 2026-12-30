using System;
using System.Collections.Generic;

namespace Buckminster.Rhl;

/// <summary>What a renderer keeps for one RHL object it made: the object's GPU side, and whether that was released. The renderer holds the entry and the object points at it, never the other way, so the renderer keeps no object from being collected. Only <see cref="LoadedEntries"/> changes one, under its lock.</summary>
internal sealed class LoadedEntry
{
    // Never reused within the renderer, and rising, so entries sort by age.
    public ulong Id { get; }

    // What the object has on the GPU now: a material's changes with its values. Empty without a GPU (Renderer.WithoutGpu).
    public IReadOnlyList<IDisposable> Gpu { get; set; }

    // Volatile, since a renderer without a GPU is shared between threads.
    private volatile bool released;

    /// <summary>Whether the object was disposed or its renderer released it, so nothing can use it any more.</summary>
    public bool Released
    {
        get
        {
            return released;
        }
        set
        {
            released = value;
        }
    }

    public LoadedEntry(ulong id, IReadOnlyList<IDisposable> gpu)
    {
        Id = id;
        Gpu = gpu;
    }
}

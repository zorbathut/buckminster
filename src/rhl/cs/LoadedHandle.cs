using System;

namespace Buckminster.Rhl;

/// <summary>An RHL object's hold on its entry, which releases it when the object is disposed or, by being collected along with it, when it's dropped. Each object has one and no finalizer of its own, so one that failed to be made leaves nothing to finalize.</summary>
internal sealed class LoadedHandle : IDisposable
{
    private readonly LoadedEntries entries;

    public LoadedEntry Entry { get; }

    /// <summary>Whether the object was disposed or its renderer released it, so nothing can use it any more.</summary>
    public bool Released
    {
        get
        {
            return Entry.Released;
        }
    }

    public LoadedHandle(LoadedEntries entries, LoadedEntry entry)
    {
        this.entries = entries;
        Entry = entry;
    }

    /// <summary>Puts `gpu` in place of what the object has on the GPU, which is released once no pass is open.</summary>
    public void Replace(params ReadOnlySpan<IDisposable?> gpu)
    {
        entries.Replace(Entry, gpu);
    }

    /// <summary>Adds `gpu` to what the object has on the GPU.</summary>
    public void Attach(IDisposable gpu)
    {
        entries.Attach(Entry, gpu);
    }

    public void Dispose()
    {
        entries.Release(Entry, fromFinalizer: false);
        GC.SuppressFinalize(this);
    }

    ~LoadedHandle()
    {
        entries.Release(Entry, fromFinalizer: true);
    }
}

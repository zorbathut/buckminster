using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;

namespace Buckminster.Rhl;

/// <summary>What a renderer made and hasn't released: an entry for each RHL object, and the GPU objects of those disposed or collected, waiting for a moment no pass is open. Any thread may call in: finalizers have one of their own, and a renderer without a GPU is shared. GPU objects are only ever released by <see cref="Drain"/>, on the thread driving the renderer.</summary>
internal sealed class LoadedEntries
{
    // The runtime option the engine's own test projects set, to hold engine code to disposing what it makes and to saying it made it (LoadedItem.Owner). Unlike what the collector reclaims, both show every time.
    private const string OptionCheckEngine = "Buckminster.CheckEngineLoads";

    private readonly bool warnCollected;
    private readonly bool warnLeft;
    private readonly bool checkOwners;

    // Guards everything below, and what's in the entries. Nothing is called under it that takes another lock.
    private readonly object gate = new object();
    private readonly Dictionary<ulong, LoadedEntry> entries = new Dictionary<ulong, LoadedEntry>();
    private readonly Queue<IDisposable> releases = new Queue<IDisposable>();
    private ulong nextId = 1;
    private bool closed;
    // How many objects the garbage collector reclaimed that were never disposed.
    private ulong collected;
    // What to warn about at the next Warn: a finalizer can't, being on no thread of the engine's.
    private readonly List<(string Why, LoadedItem Item)> unwarned = new List<(string Why, LoadedItem Item)>();
    // What tells these snapshots from another renderer's.
    private readonly object identity = new object();

    /// <summary>`warns` is whether there is an engine to log to, which a renderer without a GPU can't rely on.</summary>
    public LoadedEntries(bool warns)
    {
        checkOwners = IsOn(OptionCheckEngine);
        warnLeft = warns && checkOwners;
        warnCollected = warns && IsOn(Renderer.OptionWarnCollected);
    }

    /// <summary>How many GPU objects wait to be released.</summary>
    public int ReleasesQueued
    {
        get
        {
            lock (gate)
            {
                return releases.Count;
            }
        }
    }

    /// <summary>Takes over a new RHL object's GPU side (nulls, without a GPU, are left out) and gives the object its hold on it. `type`, `site` and `bytes` are what the list says of it (<see cref="LoadedItem"/>).</summary>
    public LoadedHandle Own(Type type, LoadedSite site, ulong bytes, params ReadOnlySpan<IDisposable?> gpu)
    {
        lock (gate)
        {
            // Another thread sharing a renderer without a GPU can dispose it at any time.
            ObjectDisposedException.ThrowIf(closed, typeof(Renderer));
            if (checkOwners && site.Owner == null && IsEngineCode(site.File))
            {
                throw new InvalidOperationException($"engine code made a {type.Name} for a game without naming itself as its owner, so the game's list would call it the game's ({site.File}:{site.Line})");
            }
            LoadedEntry entry = new LoadedEntry(nextId++, type, site, bytes, Present(gpu));
            entries.Add(entry.Id, entry);
            return new LoadedHandle(this, entry);
        }
    }

    /// <summary>Queues what the entry has on the GPU for release and gives it `gpu` instead.</summary>
    public void Replace(LoadedEntry entry, ReadOnlySpan<IDisposable?> gpu)
    {
        lock (gate)
        {
            QueueRelease(entry);
            entry.Gpu = Present(gpu);
        }
    }

    /// <summary>Adds `gpu` to what the entry has on the GPU, released ahead of what was there.</summary>
    public void Attach(LoadedEntry entry, IDisposable gpu)
    {
        lock (gate)
        {
            entry.Gpu = [gpu, .. entry.Gpu];
        }
    }

    /// <summary>Queues the entry's GPU objects for release, once: a second call does nothing. `fromFinalizer` says nobody disposed the object, which is counted, unless it goes with another, being then nobody's to dispose.</summary>
    public void Release(LoadedEntry entry, bool fromFinalizer)
    {
        lock (gate)
        {
            if (entry.Released)
            {
                return;
            }
            entry.Released = true;
            entries.Remove(entry.Id);
            if (fromFinalizer && entry.With == null)
            {
                ++collected;
                if (warnCollected)
                {
                    unwarned.Add(("garbage collected without being disposed, so its memory was held until then", entry.Describe()));
                }
            }
            QueueRelease(entry);
            entry.With?.Dependents?.Remove(entry);
            // Taken off first: each dependent's own release would change the set being walked.
            HashSet<LoadedEntry>? dependents = entry.Dependents;
            entry.Dependents = null;
            foreach (LoadedEntry dependent in dependents ?? [])
            {
                Release(dependent, fromFinalizer);
            }
        }
    }

    /// <summary>Releases `material` when `texture` is released, if it wasn't by then.</summary>
    public void Tie(LoadedEntry material, LoadedEntry texture)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(material.Released, typeof(Material));
            ObjectDisposedException.ThrowIf(texture.Released, typeof(Texture));
            if (material.With != null)
            {
                throw new InvalidOperationException("the material already goes with a texture");
            }
            material.With = texture;
            (texture.Dependents ??= new HashSet<LoadedEntry>()).Add(material);
        }
    }

    /// <summary>Releases every entry left, newest first, since objects are built on earlier ones, and refuses new ones. A handle disposed or finalized after this finds its entry released.</summary>
    public void Close()
    {
        lock (gate)
        {
            closed = true;
            foreach (LoadedEntry entry in entries.Values.OrderByDescending(entry => entry.Id).ToArray())
            {
                LoadedItem item = entry.Describe();
                if (warnLeft && item.Owner != null && item.Type != typeof(ShaderSet))
                {
                    unwarned.Add(("made by the engine and still loaded when its renderer was disposed", item));
                }
                Release(entry, fromFinalizer: false);
            }
        }
    }

    /// <summary>Logs what there is to warn about, against the lines that made it. Called with everything waiting released, since the log's sink may throw.</summary>
    public void Warn()
    {
        (string Why, LoadedItem Item)[] waiting;
        lock (gate)
        {
            waiting = unwarned.ToArray();
            unwarned.Clear();
        }
        Every(waiting, static warning => Log.Warn($"{warning.Why}: {warning.Item}", "rhl", warning.Item.File, warning.Item.Line));
    }

    /// <summary>Everything alive now, oldest first.</summary>
    public LoadedSnapshot Snapshot()
    {
        lock (gate)
        {
            return new LoadedSnapshot(identity, entries.Values.OrderBy(entry => entry.Id).Select(entry => entry.Describe()).ToArray(), collected);
        }
    }

    /// <summary>Releases every GPU object waiting. Called on the thread driving the renderer, with no pass open.</summary>
    public void Drain()
    {
        IDisposable[] waiting;
        lock (gate)
        {
            waiting = releases.ToArray();
            releases.Clear();
        }
        Every(waiting, static gpuObject => gpuObject.Dispose());
    }

    // Acts on every item even when some throw, then throws what they threw: releasing a GPU object calls the engine, which delivers waiting log records to a sink that may.
    public static void Every<T>(IEnumerable<T> items, Action<T> act)
    {
        List<Exception>? thrown = null;
        foreach (T item in items)
        {
            try
            {
                act(item);
            }
            catch (Exception exception)
            {
                (thrown ??= new List<Exception>()).Add(exception);
            }
        }
        if (thrown != null)
        {
            if (thrown.Count > 1)
            {
                throw new AggregateException(thrown);
            }
            ExceptionDispatchInfo.Throw(thrown[0]);
        }
    }

    private static bool IsOn(string option)
    {
        return AppContext.TryGetSwitch(option, out bool on) && on;
    }

    // Engine sources are under src/ (the build maps paths to the repository's), its tests under a tests/ or test-support there.
    private static bool IsEngineCode(string file)
    {
        string path = file.Replace('\\', '/');
        return path.StartsWith("./src/", StringComparison.Ordinal) && !path.Contains("/tests/", StringComparison.Ordinal) && !path.StartsWith("./src/test-", StringComparison.Ordinal);
    }

    private void QueueRelease(LoadedEntry entry)
    {
        foreach (IDisposable gpuObject in entry.Gpu)
        {
            releases.Enqueue(gpuObject);
        }
        entry.Gpu = [];
    }

    private static List<IDisposable> Present(ReadOnlySpan<IDisposable?> gpu)
    {
        List<IDisposable> present = new List<IDisposable>(gpu.Length);
        foreach (IDisposable? gpuObject in gpu)
        {
            if (gpuObject != null)
            {
                present.Add(gpuObject);
            }
        }
        return present;
    }
}

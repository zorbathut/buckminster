using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Buckminster.Rhl;

/// <summary>One thing a renderer has loaded, as <see cref="Renderer.Loaded"/> lists it.</summary>
/// <param name="Id">Which one it is, never reused by its renderer, and higher the later it was made.</param>
/// <param name="Type">What it is: <see cref="Texture"/>, <see cref="Material"/>, <see cref="Mesh"/>, <see cref="Sampler"/>, <see cref="DepthTarget"/> or <see cref="ShaderSet"/>.</param>
/// <param name="Name">The name it was given when made, or null. A shader set's is its file.</param>
/// <param name="Owner">The part of the engine that made it for the game, such as "UiRenderer", or null when the game made it itself.</param>
/// <param name="Bytes">How much was asked for: a texture's or depth target's texels, a mesh's vertices and indices, a material's parameters, a shader set's code. A sampler has none. A driver may use more.</param>
/// <param name="File">The source file of the call that made it, or, under an <paramref name="Owner"/>, of the game's call that led to it.</param>
/// <param name="Line">The line in <paramref name="File"/>.</param>
public sealed record LoadedItem(ulong Id, Type Type, string? Name, string? Owner, ulong Bytes, string File, int Line)
{
    /// <summary>The item on one line, for a log: what it is, its size, who made it and where.</summary>
    public override string ToString()
    {
        string name = Name == null ? "" : $" \"{Name}\"";
        string owner = Owner == null ? "" : $" {Owner},";
        return $"{Type.Name}{name} {Size(Bytes)},{owner} {File}:{Line}";
    }

    private static string Size(ulong bytes)
    {
        return bytes switch
        {
            < 1024 => $"{bytes} B",
            < 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.#} KB"),
            _ => string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):0.#} MB"),
        };
    }
}

/// <summary>What a renderer had loaded at one moment (<see cref="Renderer.Loaded"/>). It keeps nothing loaded: an item describes something, and holds no reference to it.</summary>
public sealed class LoadedSnapshot
{
    // Whose list it is, without keeping the renderer itself alive.
    private readonly object identity;

    /// <summary>Everything loaded, oldest first.</summary>
    public IReadOnlyList<LoadedItem> Items { get; }

    /// <summary>The items' sizes, added up.</summary>
    public ulong Bytes { get; }

    /// <summary>How many things the garbage collector has reclaimed so far that were never disposed. Each was dropped by whatever held it, and held its memory until the collector got to it. A material that goes with a texture (<see cref="Material.DisposeWith"/>) isn't counted, being nobody's to dispose.</summary>
    public ulong Collected { get; }

    internal LoadedSnapshot(object identity, IReadOnlyList<LoadedItem> items, ulong collected)
    {
        this.identity = identity;
        Items = items;
        Collected = collected;
        foreach (LoadedItem item in items)
        {
            Bytes += item.Bytes;
        }
    }

    /// <summary>What changed between <paramref name="before"/>, an earlier snapshot of the same renderer, and this one. Something disposed and made again shows as both removed and added.</summary>
    public LoadedDiff Since(LoadedSnapshot before)
    {
        if (before.identity != identity)
        {
            throw new ArgumentException("the snapshot is another renderer's, whose ids mean nothing here", nameof(before));
        }
        HashSet<ulong> then = before.Items.Select(item => item.Id).ToHashSet();
        HashSet<ulong> now = Items.Select(item => item.Id).ToHashSet();
        return new LoadedDiff(Items.Where(item => !then.Contains(item.Id)).ToArray(), before.Items.Where(item => !now.Contains(item.Id)).ToArray());
    }
}

/// <summary>What changed between two snapshots of a renderer (<see cref="LoadedSnapshot.Since"/>).</summary>
/// <param name="Added">What was made since and is still loaded, oldest first.</param>
/// <param name="Removed">What has gone since, oldest first.</param>
public sealed record LoadedDiff(IReadOnlyList<LoadedItem> Added, IReadOnlyList<LoadedItem> Removed);

/// <summary>What the call that made an RHL object said about it.</summary>
internal readonly record struct LoadedSite(string? Name, string? Owner, string File, int Line);

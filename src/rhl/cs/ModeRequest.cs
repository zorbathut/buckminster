using System;
using System.Collections.Generic;
using System.Linq;

namespace Buckminster.Render;

/// <summary>The render modes a pass asks its draws to be drawn in, which picks one shader out of each material's shader set. A shader qualifies when it serves every mandatory mode and serves nothing the request doesn't name; among those, the one serving the earlier optional modes wins, compared in order. A draw whose set has no qualifying shader is skipped, and the skip is logged as an error once per set and request.</summary>
public sealed class ModeRequest : IEquatable<ModeRequest>
{
    /// <summary>The request naming no modes: it selects each set's shader that serves none.</summary>
    public static readonly ModeRequest None = new ModeRequest([], []);

    /// <summary>The modes a shader must serve to be drawn at all.</summary>
    public IReadOnlyList<string> Mandatory { get; }

    /// <summary>The modes a shader may serve, most wanted first.</summary>
    public IReadOnlyList<string> Optional { get; }

    /// <summary>A request: a mode named in both lists, or twice in one, is refused.</summary>
    public ModeRequest(IReadOnlyList<string> mandatory, IReadOnlyList<string> optional)
    {
        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string mode in mandatory.Concat(optional))
        {
            if (!seen.Add(mode))
            {
                throw new ArgumentException($"mode '{mode}' is named twice in one request");
            }
        }
        Mandatory = mandatory.ToArray();
        Optional = optional.ToArray();
    }

    /// <summary>Requests are equal when they name the same modes in the same roles and optional order.</summary>
    public bool Equals(ModeRequest? other)
    {
        if (other is null)
        {
            return false;
        }
        return Mandatory.OrderBy(mode => mode, StringComparer.Ordinal).SequenceEqual(other.Mandatory.OrderBy(mode => mode, StringComparer.Ordinal)) && Optional.SequenceEqual(other.Optional);
    }

    public override bool Equals(object? obj)
    {
        return Equals(obj as ModeRequest);
    }

    public override int GetHashCode()
    {
        HashCode hash = new HashCode();
        foreach (string mode in Mandatory.OrderBy(mode => mode, StringComparer.Ordinal))
        {
            hash.Add(mode, StringComparer.Ordinal);
        }
        hash.Add('|');
        foreach (string mode in Optional)
        {
            hash.Add(mode, StringComparer.Ordinal);
        }
        return hash.ToHashCode();
    }

    public override string ToString()
    {
        return $"mandatory [{string.Join(", ", Mandatory)}], optional [{string.Join(", ", Optional)}]";
    }

    // The index of the shader the request selects among shaders serving `shaderModes`, or -1 when none qualifies. Mode sets within a set are unique (the build refuses duplicates), so the winner is too.
    internal int Select(IReadOnlyList<IReadOnlyList<string>> shaderModes)
    {
        int best = -1;
        bool[]? bestServes = null;
        for (int index = 0; index < shaderModes.Count; index++)
        {
            IReadOnlyList<string> modes = shaderModes[index];
            if (!Mandatory.All(modes.Contains) || !modes.All(mode => Mandatory.Contains(mode) || Optional.Contains(mode)))
            {
                continue;
            }
            bool[] serves = Optional.Select(modes.Contains).ToArray();
            if (bestServes == null || Prefers(serves, bestServes))
            {
                best = index;
                bestServes = serves;
            }
        }
        return best;
    }

    private static bool Prefers(bool[] candidate, bool[] incumbent)
    {
        for (int index = 0; index < candidate.Length; index++)
        {
            if (candidate[index] != incumbent[index])
            {
                return candidate[index];
            }
        }
        return false;
    }
}

using System;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Buckminster.Ffi;

namespace Buckminster.ApiDump;

// The API audiences beside games (ARCHITECTURE "API audiences"): an item's is the [ApiAudience] tag on it, and the namespaces they live in follow a convention, from the generated AudienceTable (tools/lib/audiences.py is its home). The dump records each namespace's audience, read off its types' tags, for tools/lib/apigen.py, whose sections are keyed by these names, and AudienceFenceTests holds tags and namespaces together.
internal static class Audience
{
    private static readonly (string Name, Regex Namespace)[] Conventions = AudienceTable.All.Select(entry => (entry.Name, new Regex(entry.Namespace, RegexOptions.CultureInvariant))).ToArray();

    // The audience a type's tag, or its nearest declaring type's, gives it: a tag on a type covers what it declares. Null for game-facing.
    internal static string? Of(Type type)
    {
        return type.GetCustomAttribute<ApiAudienceAttribute>(inherit: false)?.Name ?? (type.DeclaringType == null ? null : Of(type.DeclaringType));
    }

    // The audience a namespace's types follow by convention; null for a game-facing namespace.
    internal static string? ConventionOf(string? ns)
    {
        if (ns == null)
        {
            return null;
        }
        foreach ((string name, Regex convention) in Conventions)
        {
            if (convention.IsMatch(ns))
            {
                return name;
            }
        }
        return null;
    }
}

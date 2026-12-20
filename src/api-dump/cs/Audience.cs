using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace Buckminster.ApiDump;

// The namespace convention of the API audiences beside games (ARCHITECTURE "API audiences"), from the generated AudienceTable (tools/lib/audiences.py is its home). The dump records each namespace's audience for tools/lib/apigen.py, whose sections are keyed by these names, and AudienceFenceTests fences on it.
internal static class Audience
{
    private static readonly (string Name, Regex Namespace)[] Conventions = AudienceTable.All.Select(entry => (entry.Name, new Regex(entry.Namespace, RegexOptions.CultureInvariant))).ToArray();

    // Null for a game-facing namespace.
    internal static string? Of(string? ns)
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

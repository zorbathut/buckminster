using System;
using System.Collections.Generic;
using System.Linq;
using Buckminster.ApiDump;
using NUnit.Framework;

namespace Buckminster.Tests;

// Each engine assembly has at most one game-facing namespace, its public home (ARCHITECTURE "Repo layout", src/core): generated public types land in their crate's declared namespace, so a hand-written type left elsewhere shows up here as a second one. Audience namespaces (Audience.Of) don't count, so an assembly whose public surface is all binding- or host-facing has none. Swept over every engine assembly the API dump covers, less the namespaces it skips (Program.SkippedNamespaces), whose types aren't the assembly's own API.
[TestFixture]
public class AssemblyNamespaceTests
{
    private static IEnumerable<(string Assembly, string[] Namespaces)> GameFacingNamespaces()
    {
        foreach ((string assemblyName, Type anchor) in Program.Assemblies)
        {
            if (assemblyName.StartsWith("Buckminster.Tests", StringComparison.Ordinal))
            {
                continue;
            }
            string[] namespaces = anchor.Assembly.GetExportedTypes().Where(type => Audience.Of(type.Namespace) == null && !Program.IsSkipped(assemblyName, type.Namespace)).Select(type => type.Namespace ?? "(global)").Distinct().OrderBy(ns => ns, StringComparer.Ordinal).ToArray();
            yield return (assemblyName, namespaces);
        }
    }

    [Test]
    public void EachEngineAssembly_HasAtMostOneGameFacingNamespace()
    {
        List<string> problems = new List<string>();
        foreach ((string assembly, string[] namespaces) in GameFacingNamespaces())
        {
            if (namespaces.Length > 1)
            {
                problems.Add($"{assembly}: {string.Join(", ", namespaces)}");
            }
        }
        Assert.That(problems, Is.Empty, "an engine assembly's game-facing types must share one namespace, its topic's (an exporting crate's is its namespace in ffigen's _CRATES); move the stray types there, or into an audience namespace");
    }

    [Test]
    public void TheSweepSeesTheModuleNamespaces()
    {
        // Guards the sweep itself: were the assembly list or the audience filter wrong, the test above would pass vacuously.
        Dictionary<string, string[]> found = GameFacingNamespaces().ToDictionary(entry => entry.Assembly, entry => entry.Namespaces);
        Assert.That(found["Buckminster.Rll"], Is.EqualTo(new[] { "Buckminster.Rll" }));
        Assert.That(found["Buckminster.Windowing"], Is.EqualTo(new[] { "Buckminster.Os" }));
        Assert.That(found["Buckminster.Core"], Is.EqualTo(new[] { "Buckminster" }));
        Assert.That(found["Buckminster.Compat.Godot"], Is.EqualTo(new[] { "Buckminster.Compat" }));
    }
}

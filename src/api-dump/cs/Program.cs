// The C# half of ./tool.bat api: reflects over the built engine assemblies and emits their public surface as JSON for tools/lib/apigen.py. Reflection because it sees the gitignored Generated/ types that are public API, and excludes internal FFI plumbing without name-based guessing.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Buckminster.ApiDump;

internal sealed class ApiDumpException : Exception
{
    public ApiDumpException(string message)
        : base(message)
    {
    }
}

// Rendered strings only, so the Python side never grows a semantic model of C#.
internal sealed class DumpRoot
{
    [JsonPropertyName("assemblies")]
    public List<DumpAssembly> Assemblies { get; set; } = new List<DumpAssembly>();
}

internal sealed class DumpAssembly
{
    [JsonPropertyName("assembly")]
    public string Assembly { get; set; } = "";

    [JsonPropertyName("internals_visible_to")]
    public List<string> InternalsVisibleTo { get; set; } = new List<string>();

    [JsonPropertyName("namespaces")]
    public List<DumpNamespace> Namespaces { get; set; } = new List<DumpNamespace>();
}

internal sealed class DumpNamespace
{
    [JsonPropertyName("namespace")]
    public string Namespace { get; set; } = "";

    [JsonPropertyName("types")]
    public List<DumpType> Types { get; set; } = new List<DumpType>();
}

internal sealed class DumpType
{
    [JsonPropertyName("declaration")]
    public string Declaration { get; set; } = "";

    [JsonPropertyName("members")]
    public List<string> Members { get; set; } = new List<string>();
}

internal static class Program
{
    // A dropped ProjectReference becomes a compile error here, not a silently thinner dump.
    private static readonly (string Name, Type Anchor)[] Assemblies = new (string, Type)[]
    {
        ("Buckminster.Core", typeof(Buckminster.Engine)),
        ("Buckminster.General", typeof(Buckminster.RngStream)),
        ("Buckminster.Input", typeof(Buckminster.KeyEventData)),
        ("Buckminster.Rll", typeof(Buckminster.RenderContext)),
        ("Buckminster.Windowing", typeof(Buckminster.Window)),
        ("Buckminster.Usergame.Demo", typeof(Buckminster.Usergame.Demo.UsergameDemo)),
        ("Buckminster.Tests.Support", typeof(Buckminster.Tests.EngineScope)),
        ("Buckminster.Tests.Support.Windowing", typeof(Buckminster.Tests.WindowingHarness)),
    };

    // Assemblies with no public type to anchor on, loaded by name from the ProjectReference's copy; a dropped reference fails the load loudly. tools/lib/apigen.py asserts their dump stays empty.
    private static readonly string[] AssembliesWithoutPublicTypes = new string[]
    {
        "Buckminster.Host.Desktop",
    };

    private static int Main(string[] args)
    {
        if (args.Length != 1)
        {
            Console.Error.WriteLine("usage: Buckminster.ApiDump <output-path>");
            return 1;
        }
        try
        {
            DumpRoot root = BuildDump();
            JsonSerializerOptions options = new JsonSerializerOptions
            {
                WriteIndented = true,
                // LF on every platform, and unescaped angle brackets in signatures.
                NewLine = "\n",
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            };
            string json = JsonSerializer.Serialize(root, options);
            File.WriteAllText(args[0], json + "\n", new UTF8Encoding(false));
            return 0;
        }
        catch (ApiDumpException error)
        {
            Console.Error.WriteLine($"Error: api-dump: {error.Message}");
            return 1;
        }
    }

    private static DumpRoot BuildDump()
    {
        DumpRoot root = new DumpRoot();
        foreach ((string name, Type anchor) in Assemblies)
        {
            Assembly assembly = anchor.Assembly;
            string actual = assembly.GetName().Name ?? "";
            if (actual != name)
            {
                throw new ApiDumpException($"anchor type {anchor.FullName} lives in assembly {actual}, not the declared {name}; fix the anchor table");
            }
            root.Assemblies.Add(DumpOneAssembly(name, assembly));
        }
        foreach (string name in AssembliesWithoutPublicTypes)
        {
            root.Assemblies.Add(DumpOneAssembly(name, Assembly.Load(new AssemblyName(name))));
        }
        root.Assemblies.Sort((a, b) => string.CompareOrdinal(a.Assembly, b.Assembly));
        return root;
    }

    private static DumpAssembly DumpOneAssembly(string name, Assembly assembly)
    {
        // A missing XML doc file means the build ran without GenerateDocumentationFile, which src/Directory.Build.props turns on for every non-test project.
        string xmlPath = Path.ChangeExtension(assembly.Location, ".xml");
        if (!File.Exists(xmlPath))
        {
            throw new ApiDumpException($"no XML doc file next to {assembly.Location}; rebuild -- GenerateDocumentationFile is set for all non-test projects in src/Directory.Build.props");
        }
        DocXml docs = DocXml.Load(xmlPath);
        docs.ValidateAgainst(DocIds.AllIds(assembly), name);

        DumpAssembly dump = new DumpAssembly { Assembly = name };
        foreach (System.Runtime.CompilerServices.InternalsVisibleToAttribute ivt in assembly.GetCustomAttributes<System.Runtime.CompilerServices.InternalsVisibleToAttribute>())
        {
            dump.InternalsVisibleTo.Add(ivt.AssemblyName);
        }
        dump.InternalsVisibleTo.Sort(StringComparer.Ordinal);

        foreach (IGrouping<string, Type> group in assembly.GetExportedTypes().GroupBy(type => type.Namespace ?? "").OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            DumpNamespace ns = new DumpNamespace { Namespace = group.Key };
            foreach (Type type in group.OrderBy(SignatureFormat.TypeDisplayName, StringComparer.Ordinal))
            {
                ns.Types.Add(new DumpType
                {
                    Declaration = SignatureFormat.TypeDeclaration(type, docs),
                    Members = SignatureFormat.TypeMembers(type, docs),
                });
            }
            dump.Namespaces.Add(ns);
        }
        return dump;
    }
}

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

    // Recorded so a reader can tell a deliberate absence from a bug.
    [JsonPropertyName("skippedNamespaces")]
    public List<DumpSkippedNamespace> SkippedNamespaces { get; set; } = new List<DumpSkippedNamespace>();
}

internal sealed class DumpSkippedNamespace
{
    [JsonPropertyName("assembly")]
    public string Assembly { get; set; } = "";

    [JsonPropertyName("namespace")]
    public string Namespace { get; set; } = "";

    [JsonPropertyName("reason")]
    public string Reason { get; set; } = "";
}

internal sealed class DumpAssembly
{
    [JsonPropertyName("assembly")]
    public string Assembly { get; set; } = "";

    [JsonPropertyName("namespaces")]
    public List<DumpNamespace> Namespaces { get; set; } = new List<DumpNamespace>();
}

internal sealed class DumpNamespace
{
    [JsonPropertyName("namespace")]
    public string Namespace { get; set; } = "";

    // Null for game-facing; otherwise its audience (Audience), whose section of the module's page it renders in.
    [JsonPropertyName("audience")]
    public string? Audience { get; set; }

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
    internal static readonly (string Name, Type Anchor)[] Assemblies = new (string, Type)[]
    {
        ("Buckminster.Core", typeof(Buckminster.Engine)),
        ("Buckminster.General", typeof(Buckminster.RngStream)),
        ("Buckminster.Format.Png.Read", typeof(Buckminster.Format.Png.Read.PngRead)),
        ("Buckminster.Gamepad", typeof(Buckminster.Input.ModuleGamepad)),
        ("Buckminster.Input", typeof(Buckminster.Input.KeyEventData)),
        ("Buckminster.Rll", typeof(Buckminster.Rll.RenderContext)),
        ("Buckminster.Rhl", typeof(Buckminster.Rhl.Renderer)),
        ("Buckminster.Stage", typeof(Buckminster.Stage.ModuleStage)),
        ("Buckminster.Text", typeof(Buckminster.Text.FontLibrary)),
        ("Buckminster.Ui", typeof(Buckminster.Ui.Distribution)),
        ("Buckminster.Ui.Reactive", typeof(Buckminster.Ui.UiReactive)),
        ("Buckminster.Ui.Windowing", typeof(Buckminster.Ui.UiWindowInput)),
        ("Buckminster.Windowing", typeof(Buckminster.Os.Window)),
        ("Buckminster.Host.Android", typeof(Buckminster.Host.Android.HostAndroid)),
        ("Buckminster.Host.Desktop", typeof(Buckminster.Host.Desktop.HostDesktop)),
        ("Buckminster.Host.Ios", typeof(Buckminster.Host.Ios.HostIos)),
        ("Buckminster.Host.Web", typeof(Buckminster.Host.Web.HostWeb)),
        ("Buckminster.Tests.Support", typeof(Buckminster.Tests.EngineScope)),
        ("Buckminster.Tests.Support.Windowing", typeof(Buckminster.Tests.WindowingHarness)),
        ("Buckminster.Tests.Support.Gamepad", typeof(Buckminster.Tests.GamepadHarness)),
        ("Buckminster.Tests.Support.Rll", typeof(Buckminster.Tests.ModulePlatformFakeRendering)),
        ("Buckminster.Compat.Godot", typeof(Buckminster.Compat.GodotConversions)),
        ("Buckminster.Dec", typeof(Dec.Recorder)),
        ("Buckminster.Scene", typeof(Buckminster.Scene.SceneTree)),
        ("Buckminster.Scene.Render", typeof(Buckminster.Scene.SceneLayer2D)),
    };

    // Namespaces of a dumped assembly the dump leaves out, each with its reason, which coverage.md lists. A skip whose namespace the assembly doesn't export fails the dump, so none goes stale.
    internal static readonly (string Assembly, string Namespace, string Reason)[] SkippedNamespaces = new (string, string, string)[]
    {
        ("Buckminster.Compat.Godot", "Godot", "Godot's value types and Mathf, vendored from GodotSharp (src/compat-godot/vendor/VERSION.txt); Godot's documentation is their reference, and dumping ~1100 upstream members would drown the reviewable files"),
        ("Buckminster.Dec", "Dec", "Dec, vendored (src/dec/vendor/VERSION.txt); Dec's own documentation is its reference"),
        ("Buckminster.Dec", "Dec.RecorderEnumerator", "Dec's recorder_enumerator extra, vendored (src/dec/vendor/VERSION.txt); Dec's own documentation is its reference"),
    };

    internal static bool IsSkipped(string assembly, string? ns)
    {
        return SkippedNamespaces.Any(skip => skip.Assembly == assembly && skip.Namespace == ns);
    }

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
        root.Assemblies.Sort((a, b) => string.CompareOrdinal(a.Assembly, b.Assembly));
        foreach ((string assembly, string ns, string reason) in SkippedNamespaces)
        {
            (string Name, Type Anchor) dumped = Assemblies.FirstOrDefault(entry => entry.Name == assembly);
            if (dumped.Anchor == null || !dumped.Anchor.Assembly.GetExportedTypes().Any(type => type.Namespace == ns))
            {
                throw new ApiDumpException($"skipped namespace {ns} of {assembly} isn't exported by a dumped assembly; remove the stale skip");
            }
            root.SkippedNamespaces.Add(new DumpSkippedNamespace { Assembly = assembly, Namespace = ns, Reason = reason });
        }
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

        foreach (IGrouping<string, Type> group in assembly.GetExportedTypes().Where(type => !IsSkipped(name, type.Namespace)).GroupBy(type => type.Namespace ?? "").OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            string?[] tagged = group.Select(Audience.Of).Distinct().ToArray();
            if (tagged.Length > 1)
            {
                throw new ApiDumpException($"{name}: namespace {group.Key} mixes API audiences ({string.Join(", ", tagged.Select(audience => audience ?? "game"))}), but its docs/api section is one audience's; move the types so each namespace holds one");
            }
            DumpNamespace ns = new DumpNamespace { Namespace = group.Key, Audience = tagged[0] };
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

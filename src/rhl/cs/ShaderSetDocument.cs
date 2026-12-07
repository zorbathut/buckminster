using System;
using System.Collections.Generic;
using System.Text.Json;
using Buckminster.Rll;

namespace Buckminster.Rhl;

// A shader set's document as tools/lib/shaderset.py writes it (ShaderSet<Stem>.Document): the WGSL modules, every resource the set declares with its reflected layout and the stages using it, and each shader's stages, vertex inputs, modes and render state. The build and this reader ship together, so the document has no version; a shape this reader doesn't expect is a bug in one of them, and throws.
internal sealed class ShaderSetDocument
{
    // The document's own text, which identifies the set.
    public required string Text { get; init; }
    // The set's source path, which names it in the RHL's messages.
    public required string Name { get; init; }
    // The modes the set's tree declares: a request naming another is a mistake.
    public required IReadOnlyList<string> Vocabulary { get; init; }
    public required IReadOnlyList<string> Modules { get; init; }
    public required IReadOnlyList<ResourceInfo> Resources { get; init; }
    public required IReadOnlyList<ShaderInfo> Shaders { get; init; }

    internal sealed class MemberInfo
    {
        public required string Name { get; init; }
        public required uint Offset { get; init; }
        public required uint Size { get; init; }
        public required string Type { get; init; }
        public required IReadOnlyList<MemberInfo> Members { get; init; }
    }

    internal sealed class ResourceInfo
    {
        public required string Name { get; init; }
        public required uint Group { get; init; }
        public required uint Binding { get; init; }
        // uniform, texture or sampler: the build refuses every other kind in a set.
        public required string Kind { get; init; }
        public required RenderShaderStage Visibility { get; init; }
        // A uniform's.
        public uint Size { get; init; }
        public IReadOnlyList<MemberInfo> Members { get; init; } = [];
        // A texture's.
        public string SampleType { get; init; } = "";
        public string ViewDimension { get; init; } = "";
        public bool Multisampled { get; init; }
        // A sampler's.
        public bool Comparison { get; init; }
    }

    internal sealed class InputInfo
    {
        public required string Semantic { get; init; }
        public required uint Index { get; init; }
        public required uint Location { get; init; }
        public required string Type { get; init; }
    }

    internal sealed class StageInfo
    {
        public required int Module { get; init; }
        public required string Entry { get; init; }
    }

    internal sealed class ShaderInfo
    {
        public required IReadOnlyList<string> Modes { get; init; }
        public required string Blend { get; init; }
        public required string Depth { get; init; }
        public required StageInfo Vertex { get; init; }
        public required StageInfo Fragment { get; init; }
        public required IReadOnlyList<InputInfo> Inputs { get; init; }
    }

    public static ShaderSetDocument Parse(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        List<string> modules = Strings(root.GetProperty("modules"));
        List<ResourceInfo> resources = new List<ResourceInfo>();
        foreach (JsonElement resource in root.GetProperty("resources").EnumerateArray())
        {
            resources.Add(ParseResource(resource));
        }
        List<ShaderInfo> shaders = new List<ShaderInfo>();
        foreach (JsonElement shader in root.GetProperty("shaders").EnumerateArray())
        {
            shaders.Add(ParseShader(shader));
        }
        return new ShaderSetDocument { Text = json, Name = root.GetProperty("name").GetString()!, Vocabulary = Strings(root.GetProperty("vocabulary")), Modules = modules, Resources = resources, Shaders = shaders };
    }

    private static List<string> Strings(JsonElement array)
    {
        List<string> result = new List<string>();
        foreach (JsonElement item in array.EnumerateArray())
        {
            result.Add(item.GetString()!);
        }
        return result;
    }

    // The render-state vocabularies tools/lib/shaderset.py writes (BLENDS, DEPTHS), checked here so a document from a newer build fails at load rather than at its first draw.
    internal static readonly string[] Blends = ["none", "premultiplied", "straight"];
    internal static readonly string[] Depths = ["none", "test", "test-write"];

    private static ResourceInfo ParseResource(JsonElement resource)
    {
        string kind = resource.GetProperty("kind").GetString()!;
        RenderShaderStage visibility = RenderShaderStage.None;
        foreach (JsonElement stage in resource.GetProperty("visibility").EnumerateArray())
        {
            visibility |= stage.GetString() switch
            {
                "vertex" => RenderShaderStage.Vertex,
                "fragment" => RenderShaderStage.Fragment,
                string other => throw new InvalidOperationException($"shader set document: unknown stage '{other}'"),
                null => throw new InvalidOperationException("shader set document: null stage"),
            };
        }
        return kind switch
        {
            "uniform" => new ResourceInfo
            {
                Name = resource.GetProperty("name").GetString()!,
                Group = resource.GetProperty("group").GetUInt32(),
                Binding = resource.GetProperty("binding").GetUInt32(),
                Kind = kind,
                Visibility = visibility,
                Size = resource.GetProperty("size").GetUInt32(),
                Members = ParseMembers(resource.GetProperty("members")),
            },
            "texture" => new ResourceInfo
            {
                Name = resource.GetProperty("name").GetString()!,
                Group = resource.GetProperty("group").GetUInt32(),
                Binding = resource.GetProperty("binding").GetUInt32(),
                Kind = kind,
                Visibility = visibility,
                SampleType = resource.GetProperty("sample_type").GetString()!,
                ViewDimension = resource.GetProperty("view_dimension").GetString()!,
                Multisampled = resource.GetProperty("multisampled").GetBoolean(),
            },
            "sampler" => new ResourceInfo
            {
                Name = resource.GetProperty("name").GetString()!,
                Group = resource.GetProperty("group").GetUInt32(),
                Binding = resource.GetProperty("binding").GetUInt32(),
                Kind = kind,
                Visibility = visibility,
                Comparison = resource.GetProperty("comparison").GetBoolean(),
            },
            _ => throw new InvalidOperationException($"shader set document: resource kind '{kind}', which shader sets don't take"),
        };
    }

    private static IReadOnlyList<MemberInfo> ParseMembers(JsonElement members)
    {
        List<MemberInfo> result = new List<MemberInfo>();
        foreach (JsonElement member in members.EnumerateArray())
        {
            result.Add(new MemberInfo
            {
                Name = member.GetProperty("name").GetString()!,
                Offset = member.GetProperty("offset").GetUInt32(),
                Size = member.GetProperty("size").GetUInt32(),
                Type = member.GetProperty("type").GetString()!,
                Members = ParseMembers(member.GetProperty("members")),
            });
        }
        return result;
    }

    private static StageInfo ParseStage(JsonElement stage)
    {
        return new StageInfo { Module = stage.GetProperty("module").GetInt32(), Entry = stage.GetProperty("entry").GetString()! };
    }

    private static ShaderInfo ParseShader(JsonElement shader)
    {
        List<string> modes = Strings(shader.GetProperty("modes"));
        string blend = shader.GetProperty("blend").GetString()!;
        string depth = shader.GetProperty("depth").GetString()!;
        if (Array.IndexOf(Blends, blend) < 0 || Array.IndexOf(Depths, depth) < 0)
        {
            throw new InvalidOperationException($"shader set document: blend '{blend}' or depth '{depth}' is not one this RHL knows; the build and the RHL disagree");
        }
        List<InputInfo> inputs = new List<InputInfo>();
        foreach (JsonElement input in shader.GetProperty("inputs").EnumerateArray())
        {
            inputs.Add(new InputInfo
            {
                Semantic = input.GetProperty("semantic").GetString()!,
                Index = input.GetProperty("index").GetUInt32(),
                Location = input.GetProperty("location").GetUInt32(),
                Type = input.GetProperty("type").GetString()!,
            });
        }
        return new ShaderInfo
        {
            Modes = modes,
            Blend = blend,
            Depth = depth,
            Vertex = ParseStage(shader.GetProperty("vertex")),
            Fragment = ParseStage(shader.GetProperty("fragment")),
            Inputs = inputs,
        };
    }
}

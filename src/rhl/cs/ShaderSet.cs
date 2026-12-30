using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using Buckminster.Rll;

namespace Buckminster.Rhl;

/// <summary>A shader set loaded into a renderer: its shaders compiled, and the layouts its materials and draws bind through. Materials are made from it, and each draw's shader is picked from it by the pass's modes. Lives as long as its renderer.</summary>
public sealed class ShaderSet
{
    // The binding convention the build enforces for sets (tools/lib/shaderset.py): space0 is the material, space1 the per-draw parameters.
    internal const uint GroupMaterial = 0;
    internal const uint GroupDraw = 1;

    // Null without a GPU (Renderer.WithoutGpu).
    private readonly Compiled? compiled;
    private readonly IReadOnlyList<IReadOnlyList<string>> shaderModes;
    private readonly Dictionary<ModeRequest, int> selections = new Dictionary<ModeRequest, int>();
    private readonly Dictionary<PipelineKey, RenderPipeline> pipelines = new Dictionary<PipelineKey, RenderPipeline>();

    // Held only to stay on the renderer's list.
    private readonly LoadedHandle loaded;

    internal Renderer Renderer { get; }
    internal ShaderSetDocument Document { get; }
    // What a draw binds through, which only a renderer with a GPU gets to.
    internal RenderBindGroupLayout MaterialLayout
    {
        get { return compiled!.MaterialLayout; }
    }

    internal RenderBindGroupLayout DrawLayout
    {
        get { return compiled!.DrawLayout; }
    }

    // The set's material and per-draw cbuffers, each at most one (the build's rule).
    internal ShaderSetDocument.ResourceInfo? MaterialParameters { get; }
    internal ShaderSetDocument.ResourceInfo? DrawParameters { get; }

    internal ShaderSet(Renderer renderer, ShaderSetDocument document, LoadedHandle loaded)
    {
        this.loaded = loaded;
        Renderer = renderer;
        Document = document;
        shaderModes = document.Shaders.Select(shader => shader.Modes).ToArray();
        MaterialParameters = document.Resources.SingleOrDefault(resource => resource.Group == GroupMaterial && resource.Kind == "uniform");
        DrawParameters = document.Resources.SingleOrDefault(resource => resource.Group == GroupDraw && resource.Kind == "uniform");
        // Made without a GPU too, since a resource they can't take is refused here.
        RenderBindGroupLayoutEntry[] materialEntries = document.Resources.Where(resource => resource.Group == GroupMaterial).Select(resource => LayoutEntry(resource, dynamicOffset: false)).ToArray();
        RenderBindGroupLayoutEntry[] drawEntries = document.Resources.Where(resource => resource.Group == GroupDraw).Select(resource => LayoutEntry(resource, dynamicOffset: true)).ToArray();
        if (!renderer.CanDraw)
        {
            return;
        }
        RenderShaderModule[] modules = document.Modules.Select(code => renderer.Device.CreateShaderModule(new RenderShaderModuleDescriptor { Code = code })).ToArray();
        RenderBindGroupLayout materialLayout = renderer.Device.CreateBindGroupLayout(new RenderBindGroupLayoutDescriptor { Entries = materialEntries });
        RenderBindGroupLayout drawLayout = renderer.Device.CreateBindGroupLayout(new RenderBindGroupLayoutDescriptor { Entries = drawEntries });
        RenderPipelineLayout pipelineLayout = renderer.Device.CreatePipelineLayout(new RenderPipelineLayoutDescriptor { BindGroupLayouts = [materialLayout, drawLayout] });
        compiled = new Compiled(modules, materialLayout, drawLayout, pipelineLayout);
    }

    // How much shader code the document holds, for the renderer's list.
    internal static ulong CodeBytes(ShaderSetDocument document)
    {
        return (ulong)document.Modules.Sum(code => (long)Encoding.UTF8.GetByteCount(code));
    }

    /// <summary>A material of this set, its parameters zeroed and its textures and samplers unset.</summary>
    public Material CreateMaterial(string? name = null, string? owner = null, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        Renderer.CheckUsable();
        return new Material(Renderer, Renderer.Entries.Own(typeof(Material), new LoadedSite(name, owner, file, line), MaterialParameters?.Size ?? 0), this);
    }

    private static RenderBindGroupLayoutEntry LayoutEntry(ShaderSetDocument.ResourceInfo resource, bool dynamicOffset)
    {
        // A resource no shader stage uses still keeps its binding, so every shader of the set shares one layout; a layout entry must be visible somewhere, so it is given the fragment stage.
        RenderShaderStage visibility = resource.Visibility == RenderShaderStage.None ? RenderShaderStage.Fragment : resource.Visibility;
        return resource.Kind switch
        {
            "uniform" => new RenderBindGroupLayoutEntry { Binding = resource.Binding, Visibility = visibility, Buffer = new RenderBufferBindingLayout { Type = RenderBufferBindingType.Uniform, HasDynamicOffset = dynamicOffset, MinBindingSize = resource.Size } },
            "texture" => new RenderBindGroupLayoutEntry { Binding = resource.Binding, Visibility = visibility, Texture = new RenderTextureBindingLayout { SampleType = TextureSampleType(resource) } },
            "sampler" => new RenderBindGroupLayoutEntry { Binding = resource.Binding, Visibility = visibility, Sampler = new RenderSamplerBindingLayout { Type = SamplerType(resource) } },
            _ => throw new InvalidOperationException($"resource '{resource.Name}' is a {resource.Kind}, which shader sets don't take"),
        };
    }

    private static RenderTextureSampleType TextureSampleType(ShaderSetDocument.ResourceInfo resource)
    {
        if (resource.ViewDimension != "2d" || resource.Multisampled)
        {
            // The build refuses these (tools/lib/shaderset.py), so reaching here means the two disagree.
            throw new InvalidOperationException($"texture '{resource.Name}' is a {(resource.Multisampled ? "multisampled " : "")}{resource.ViewDimension} texture, which the build should have refused");
        }
        return resource.SampleType switch
        {
            "float" => RenderTextureSampleType.Float,
            _ => throw new InvalidOperationException($"texture '{resource.Name}' has sample type '{resource.SampleType}', which the build should have refused"),
        };
    }

    private static RenderSamplerBindingType SamplerType(ShaderSetDocument.ResourceInfo resource)
    {
        if (resource.Comparison)
        {
            throw new InvalidOperationException($"sampler '{resource.Name}' is a comparison sampler, which the build should have refused");
        }
        return RenderSamplerBindingType.Filtering;
    }

    // The shader a request picks, or -1 after logging, once per request, that there is none: the draw is skipped.
    internal int Select(ModeRequest request)
    {
        if (selections.TryGetValue(request, out int chosen))
        {
            return chosen;
        }
        chosen = request.Select(shaderModes);
        selections[request] = chosen;
        string[] undeclared = request.Mandatory.Concat(request.Optional).Where(mode => !Document.Vocabulary.Contains(mode)).ToArray();
        if (undeclared.Length > 0)
        {
            // Typically a misspelling, which would otherwise quietly change which shader wins.
            Log.Error($"{Document.Name}: the modes {request} name {string.Join(", ", undeclared)}, which its shader tree's shadermodes.xml doesn't declare (it declares: {string.Join(", ", Document.Vocabulary)})");
        }
        if (chosen < 0)
        {
            string offered = string.Join("; ", shaderModes.Select(modes => modes.Count == 0 ? "(none)" : string.Join(" ", modes)));
            Log.Error($"{Document.Name}: no shader of the set qualifies for the modes {request}, so its draws are skipped; its shaders serve: {offered}");
        }
        return chosen;
    }

    internal RenderPipeline Pipeline(int shader, RenderTextureFormat colorFormat, bool depthAttached, Mesh mesh)
    {
        PipelineKey key = new PipelineKey(shader, colorFormat, depthAttached, mesh.Layout);
        if (pipelines.TryGetValue(key, out RenderPipeline? pipeline))
        {
            return pipeline;
        }
        ShaderSetDocument.ShaderInfo info = Document.Shaders[shader];
        List<RenderVertexAttribute> attributes = new List<RenderVertexAttribute>();
        foreach (ShaderSetDocument.InputInfo input in info.Inputs)
        {
            VertexElement element = mesh.Layout.Find(input.Semantic, input.Index) ?? throw new InvalidOperationException($"{Document.Name}: the mesh has no {input.Semantic}{input.Index} attribute, which the shader {info.Vertex.Entry} reads");
            string type = VertexLayout.ShaderType(element.Format);
            if (type != input.Type)
            {
                throw new InvalidOperationException($"{Document.Name}: the mesh's {input.Semantic}{input.Index} is {element.Format}, which reads as {type}, but the shader {info.Vertex.Entry} takes {input.Type}");
            }
            attributes.Add(new RenderVertexAttribute { Format = element.Format, Offset = element.Offset, ShaderLocation = input.Location });
        }
        if (info.Depth != "none" && !depthAttached)
        {
            throw new InvalidOperationException($"{Document.Name}: the shader {info.Vertex.Entry}/{info.Fragment.Entry} tests depth ({info.Depth}), but the pass has no depth target");
        }
        Compiled gpu = compiled!;
        pipeline = Renderer.Device.CreateRenderPipeline(new RenderPipelineDescriptor
        {
            Layout = gpu.PipelineLayout,
            Vertex = new RenderVertexState { Module = gpu.Modules[info.Vertex.Module], EntryPoint = info.Vertex.Entry, Buffers = [new RenderVertexBufferLayout { ArrayStride = mesh.Layout.Stride, StepMode = RenderVertexStepMode.Vertex, Attributes = attributes }] },
            Primitive = new RenderPrimitiveState { Topology = RenderPrimitiveTopology.TriangleList },
            DepthStencil = depthAttached ? DepthState(info.Depth) : null,
            Fragment = new RenderFragmentState { Module = gpu.Modules[info.Fragment.Module], EntryPoint = info.Fragment.Entry, Targets = [new RenderColorTargetState { Format = colorFormat, Blend = BlendState(info.Blend) }] },
        });
        pipelines[key] = pipeline;
        return pipeline;
    }

    internal int PipelineCount
    {
        get
        {
            return pipelines.Count;
        }
    }

    private static RenderDepthStencilState DepthState(string depth)
    {
        return depth switch
        {
            // A pipeline drawn into a pass with a depth target must name its format even when it doesn't test.
            "none" => new RenderDepthStencilState { Format = DepthTarget.Format, DepthCompare = RenderCompareFunction.Always, DepthWriteEnabled = false },
            "test" => new RenderDepthStencilState { Format = DepthTarget.Format, DepthCompare = RenderCompareFunction.Less, DepthWriteEnabled = false },
            "test-write" => new RenderDepthStencilState { Format = DepthTarget.Format, DepthCompare = RenderCompareFunction.Less, DepthWriteEnabled = true },
            _ => throw new InvalidOperationException($"depth mode '{depth}'"),
        };
    }

    internal static RenderBlendState? BlendState(string blend)
    {
        return blend switch
        {
            "none" => null,
            // The engine's default: the shader returns premultiplied color, so color adds over the destination as it is; alpha accumulates toward opaque.
            "premultiplied" => new RenderBlendState
            {
                Color = new RenderBlendComponent { Operation = RenderBlendOperation.Add, SrcFactor = RenderBlendFactor.One, DstFactor = RenderBlendFactor.OneMinusSrcAlpha },
                Alpha = new RenderBlendComponent { Operation = RenderBlendOperation.Add, SrcFactor = RenderBlendFactor.One, DstFactor = RenderBlendFactor.OneMinusSrcAlpha },
            },
            // Straight (not premultiplied) alpha: color by the source's alpha, and alpha accumulating toward opaque.
            "straight" => new RenderBlendState
            {
                Color = new RenderBlendComponent { Operation = RenderBlendOperation.Add, SrcFactor = RenderBlendFactor.SrcAlpha, DstFactor = RenderBlendFactor.OneMinusSrcAlpha },
                Alpha = new RenderBlendComponent { Operation = RenderBlendOperation.Add, SrcFactor = RenderBlendFactor.One, DstFactor = RenderBlendFactor.OneMinusSrcAlpha },
            },
            _ => throw new InvalidOperationException($"blend mode '{blend}'"),
        };
    }

    internal void Release()
    {
        foreach (RenderPipeline pipeline in pipelines.Values)
        {
            pipeline.Destroy();
        }
        pipelines.Clear();
        if (compiled == null)
        {
            return;
        }
        compiled.PipelineLayout.Destroy();
        compiled.DrawLayout.Destroy();
        compiled.MaterialLayout.Destroy();
        foreach (RenderShaderModule module in compiled.Modules)
        {
            module.Destroy();
        }
    }

    // The set's objects on the GPU.
    private sealed record Compiled(RenderShaderModule[] Modules, RenderBindGroupLayout MaterialLayout, RenderBindGroupLayout DrawLayout, RenderPipelineLayout PipelineLayout);

    // Layouts compare by value, so meshes with equal layouts share pipelines.
    private readonly record struct PipelineKey(int Shader, RenderTextureFormat ColorFormat, bool DepthAttached, VertexLayout Layout);
}

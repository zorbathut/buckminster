using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Buckminster.Rll;

namespace Buckminster.Rhl;

/// <summary>A shader set plus the values its shaders read: the material cbuffer's parameters, and its textures and samplers, all addressed by their HLSL names. A draw takes the material as it is at that moment, so changing it mid-pass affects only later draws. Released by Dispose, or once collected (Renderer).</summary>
public sealed class Material : IDisposable
{
    private readonly Renderer renderer;
    private readonly byte[] parameters;
    private readonly Dictionary<string, Texture> textures = new Dictionary<string, Texture>(StringComparer.Ordinal);
    private readonly Dictionary<string, Sampler> samplers = new Dictionary<string, Sampler>(StringComparer.Ordinal);
    // The GPU side of the material's current values, built at the first draw after a change; each change retires it, since draws already recorded may still read it.
    private RenderBindGroup? current;

    private readonly LoadedHandle loaded;

    internal bool Released
    {
        get
        {
            return loaded.Released;
        }
    }

    /// <summary>The set the material's shaders come from.</summary>
    public ShaderSet ShaderSet { get; }

    internal Material(Renderer renderer, LoadedHandle loaded, ShaderSet shaderSet)
    {
        this.renderer = renderer;
        this.loaded = loaded;
        ShaderSet = shaderSet;
        parameters = new byte[shaderSet.MaterialParameters?.Size ?? 0];
    }

    /// <summary>Sets the material parameter `name` (a member of the set's material cbuffer, nested members as `outer.inner`) to `value`, whose size must be the member's: a float for a float, a Vector4 for a float4, a Matrix4x4 written as is for a float4x4.</summary>
    public void Set<T>(string name, T value) where T : unmanaged
    {
        ObjectDisposedException.ThrowIf(Released, this);
        ShaderSetDocument.ResourceInfo block = ShaderSet.MaterialParameters ?? throw new ArgumentException($"{ShaderSet.Document.Name} has no material parameters, so it has no '{name}'", nameof(name));
        (uint offset, uint size) = Locate(block, name);
        if (size != (uint)Unsafe.SizeOf<T>())
        {
            throw new ArgumentException($"{ShaderSet.Document.Name}: material parameter '{name}' is {size} bytes, but a {typeof(T).Name} is {Unsafe.SizeOf<T>()}", nameof(value));
        }
        MemoryMarshal.Write(parameters.AsSpan((int)offset), in value);
        Retire();
    }

    /// <summary>Sets the texture `name` (a Texture2D of the set) to `texture`.</summary>
    public void SetTexture(string name, Texture texture)
    {
        ObjectDisposedException.ThrowIf(Released, this);
        Require(name, "texture");
        textures[name] = texture;
        Retire();
    }

    /// <summary>Sets the sampler `name` (a SamplerState of the set) to `sampler`.</summary>
    public void SetSampler(string name, Sampler sampler)
    {
        ObjectDisposedException.ThrowIf(Released, this);
        Require(name, "sampler");
        samplers[name] = sampler;
        Retire();
    }

    /// <summary>Disposes the material when <paramref name="texture"/> goes, whether disposed or collected, for a material made to draw that one texture and kept as long as it lasts. A material goes with one texture; disposing it sooner is fine.</summary>
    public void DisposeWith(Texture texture)
    {
        texture.Tie(renderer, loaded);
    }

    internal static (uint Offset, uint Size) Locate(ShaderSetDocument.ResourceInfo block, string name)
    {
        IReadOnlyList<ShaderSetDocument.MemberInfo> members = block.Members;
        uint offset = 0;
        string[] path = name.Split('.');
        for (int depth = 0; depth < path.Length; depth++)
        {
            ShaderSetDocument.MemberInfo? member = null;
            foreach (ShaderSetDocument.MemberInfo candidate in members)
            {
                if (candidate.Name == path[depth])
                {
                    member = candidate;
                }
            }
            if (member == null)
            {
                throw new ArgumentException($"'{block.Name}' has no member '{string.Join(".", path[..(depth + 1)])}'", nameof(name));
            }
            offset += member.Offset;
            if (depth == path.Length - 1)
            {
                return (offset, member.Size);
            }
            members = member.Members;
        }
        throw new ArgumentException("a parameter name can't be empty", nameof(name));
    }

    private void Require(string name, string kind)
    {
        foreach (ShaderSetDocument.ResourceInfo resource in ShaderSet.Document.Resources)
        {
            if (resource.Name == name && resource.Group == ShaderSet.GroupMaterial)
            {
                if (resource.Kind != kind)
                {
                    throw new ArgumentException($"'{name}' is a {resource.Kind} of {ShaderSet.Document.Name}, not a {kind}", nameof(name));
                }
                return;
            }
        }
        throw new ArgumentException($"{ShaderSet.Document.Name} has no {kind} '{name}'", nameof(name));
    }

    private void Retire()
    {
        if (current != null)
        {
            current = null;
            loaded.Replace();
        }
    }

    // The bind group a draw records, built from the values as they are now.
    internal RenderBindGroup BindGroup()
    {
        // Every slot is checked before anything is created, so a refusal leaves nothing behind; checked even when a snapshot exists, since a texture or sampler disposed since it was built would leave the snapshot binding a destroyed object.
        foreach (ShaderSetDocument.ResourceInfo resource in ShaderSet.Document.Resources)
        {
            if (resource.Group != ShaderSet.GroupMaterial)
            {
                continue;
            }
            bool released = resource.Kind switch
            {
                "texture" => (textures.GetValueOrDefault(resource.Name) ?? throw new InvalidOperationException($"{ShaderSet.Document.Name}: the material's texture '{resource.Name}' was never set")).Released,
                "sampler" => (samplers.GetValueOrDefault(resource.Name) ?? throw new InvalidOperationException($"{ShaderSet.Document.Name}: the material's sampler '{resource.Name}' was never set")).Released,
                _ => false,
            };
            if (released)
            {
                throw new InvalidOperationException($"{ShaderSet.Document.Name}: the material's {resource.Kind} '{resource.Name}' was disposed; set a live one");
            }
        }
        if (current != null)
        {
            return current;
        }
        RenderBuffer? buffer = null;
        List<RenderBindGroupEntry> entries = new List<RenderBindGroupEntry>();
        foreach (ShaderSetDocument.ResourceInfo resource in ShaderSet.Document.Resources)
        {
            if (resource.Group != ShaderSet.GroupMaterial)
            {
                continue;
            }
            switch (resource.Kind)
            {
                case "uniform":
                    buffer = renderer.Device.CreateBuffer(new RenderBufferDescriptor { Size = resource.Size, Usage = RenderBufferUsage.Uniform | RenderBufferUsage.CopyDst });
                    renderer.Device.Queue.WriteBuffer(buffer, 0, (ReadOnlySpan<byte>)parameters);
                    entries.Add(new RenderBindGroupEntry { Binding = resource.Binding, Buffer = buffer, Size = resource.Size });
                    break;
                case "texture":
                    entries.Add(new RenderBindGroupEntry { Binding = resource.Binding, TextureView = textures[resource.Name].View });
                    break;
                case "sampler":
                    entries.Add(new RenderBindGroupEntry { Binding = resource.Binding, Sampler = samplers[resource.Name].GpuSampler });
                    break;
            }
        }
        // Owned before the group is made, so a refused one leaves nothing behind.
        loaded.Replace(buffer);
        RenderBindGroup group = renderer.Device.CreateBindGroup(new RenderBindGroupDescriptor { Layout = ShaderSet.MaterialLayout, Entries = entries });
        loaded.Attach(group);
        current = group;
        return group;
    }

    /// <summary>Hands the material's GPU objects to its renderer for release.</summary>
    public void Dispose()
    {
        loaded.Dispose();
    }
}

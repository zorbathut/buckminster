using System;
using System.Collections.Generic;
using System.Linq;
using Buckminster.Rll;

namespace Buckminster.Rhl;

/// <summary>One attribute of a vertex: the HLSL semantic it feeds (name and index, as HLSL reads them: POSITION 0, TEXCOORD 1), its format, and its byte offset in the vertex.</summary>
public readonly record struct VertexElement(string Semantic, uint Index, RenderVertexFormat Format, uint Offset);

/// <summary>How a mesh's vertices are laid out: the stride between vertices and each attribute by semantic. A shader is matched to a mesh by semantic, so one mesh feeds any shader whose inputs it carries. Layouts are equal when their stride and attributes are, so meshes built with equal layouts share pipelines.</summary>
public sealed class VertexLayout : IEquatable<VertexLayout>
{
    /// <summary>The bytes from one vertex to the next.</summary>
    public uint Stride { get; }

    /// <summary>The attributes, in the order given.</summary>
    public IReadOnlyList<VertexElement> Elements { get; }

    /// <summary>A layout; a semantic given twice is refused. Semantic names are case-insensitive, as in HLSL.</summary>
    public VertexLayout(uint stride, IReadOnlyList<VertexElement> elements)
    {
        List<VertexElement> normalized = new List<VertexElement>();
        foreach (VertexElement element in elements)
        {
            VertexElement upper = element with { Semantic = element.Semantic.ToUpperInvariant() };
            if (normalized.Any(other => other.Semantic == upper.Semantic && other.Index == upper.Index))
            {
                throw new ArgumentException($"semantic {upper.Semantic}{upper.Index} is in the layout twice", nameof(elements));
            }
            normalized.Add(upper);
        }
        Stride = stride;
        Elements = normalized;
    }

    /// <summary>Equal stride and the same attributes in the same order.</summary>
    public bool Equals(VertexLayout? other)
    {
        return other is not null && Stride == other.Stride && Elements.SequenceEqual(other.Elements);
    }

    public override bool Equals(object? obj)
    {
        return Equals(obj as VertexLayout);
    }

    public override int GetHashCode()
    {
        HashCode hash = new HashCode();
        hash.Add(Stride);
        foreach (VertexElement element in Elements)
        {
            hash.Add(element);
        }
        return hash.ToHashCode();
    }

    internal VertexElement? Find(string semantic, uint index)
    {
        foreach (VertexElement element in Elements)
        {
            if (element.Semantic == semantic && element.Index == index)
            {
                return element;
            }
        }
        return null;
    }

    // The WGSL type a vertex format reads as in a shader, for matching a mesh's attribute to a shader input.
    internal static string ShaderType(RenderVertexFormat format)
    {
        return format switch
        {
            RenderVertexFormat.Float32 or RenderVertexFormat.Float16 or RenderVertexFormat.Unorm8 or RenderVertexFormat.Snorm8 or RenderVertexFormat.Unorm16 or RenderVertexFormat.Snorm16 => "f32",
            RenderVertexFormat.Float32x2 or RenderVertexFormat.Float16x2 or RenderVertexFormat.Unorm8x2 or RenderVertexFormat.Snorm8x2 or RenderVertexFormat.Unorm16x2 or RenderVertexFormat.Snorm16x2 => "vec2<f32>",
            RenderVertexFormat.Float32x3 => "vec3<f32>",
            RenderVertexFormat.Float32x4 or RenderVertexFormat.Float16x4 or RenderVertexFormat.Unorm8x4 or RenderVertexFormat.Snorm8x4 or RenderVertexFormat.Unorm16x4 or RenderVertexFormat.Snorm16x4 or RenderVertexFormat.Unorm10_10_10_2 or RenderVertexFormat.Unorm8x4Bgra => "vec4<f32>",
            RenderVertexFormat.Uint32 or RenderVertexFormat.Uint8 or RenderVertexFormat.Uint16 => "u32",
            RenderVertexFormat.Uint32x2 or RenderVertexFormat.Uint8x2 or RenderVertexFormat.Uint16x2 => "vec2<u32>",
            RenderVertexFormat.Uint32x3 => "vec3<u32>",
            RenderVertexFormat.Uint32x4 or RenderVertexFormat.Uint8x4 or RenderVertexFormat.Uint16x4 => "vec4<u32>",
            RenderVertexFormat.Sint32 or RenderVertexFormat.Sint8 or RenderVertexFormat.Sint16 => "i32",
            RenderVertexFormat.Sint32x2 or RenderVertexFormat.Sint8x2 or RenderVertexFormat.Sint16x2 => "vec2<i32>",
            RenderVertexFormat.Sint32x3 => "vec3<i32>",
            RenderVertexFormat.Sint32x4 or RenderVertexFormat.Sint8x4 or RenderVertexFormat.Sint16x4 => "vec4<i32>",
            _ => throw new ArgumentException($"vertex format {format} has no shader type the RHL knows", nameof(format)),
        };
    }
}

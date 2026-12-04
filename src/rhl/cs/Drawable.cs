using System;
using System.Runtime.InteropServices;

namespace Buckminster.Render;

/// <summary>Something to draw: a mesh with a material. It holds the draw's persistent state; drawing it is the caller's, every frame, through Draw.</summary>
public sealed class Drawable
{
    /// <summary>The vertices drawn.</summary>
    public Mesh Mesh { get; set; }

    /// <summary>The material drawn with, whose set supplies the shader.</summary>
    public Material Material { get; set; }

    /// <summary>A drawable of `mesh` in `material`.</summary>
    public Drawable(Mesh mesh, Material material)
    {
        Mesh = mesh;
        Material = material;
    }

    /// <summary>Draws into `pass` with `parameters`, the per-draw parameters of the material's set (its generated DrawParameters).</summary>
    public void Draw<T>(Pass pass, in T parameters) where T : unmanaged, IDrawParameters
    {
        // Documents are compile-time constants, so the same set's are the same string.
        if (T.ShaderSetDocument != Material.ShaderSet.Document.Text)
        {
            throw new ArgumentException($"{typeof(T).FullName} are the per-draw parameters of another shader set than the material's, {Material.ShaderSet.Document.Name}", nameof(parameters));
        }
        pass.Record(this, MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in parameters)));
    }

    /// <summary>Draws into `pass`, for a set without per-draw parameters.</summary>
    public void Draw(Pass pass)
    {
        pass.Record(this, ReadOnlySpan<byte>.Empty);
    }
}

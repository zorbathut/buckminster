namespace Buckminster.Render;

/// <summary>A shader set's per-draw parameters, as its generated DrawParameters struct lays them out: the struct names the set it belongs to, so a draw with another set's parameters is refused.</summary>
public interface IDrawParameters
{
    /// <summary>The document of the set the parameters belong to.</summary>
    static abstract string ShaderSetDocument { get; }
}

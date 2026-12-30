using Buckminster.Os;
using Buckminster.Rhl;
using Buckminster.Rll;

namespace Buckminster.Stage;

/// <summary>Something that draws into the stage's main window each frame: added with <see cref="ModuleStage.AddLayer"/>, called in order inside the frame the stage owns, after the stage has cleared it to black.</summary>
public interface IStageLayer
{
    /// <summary>Records this layer's drawing into <paramref name="frame"/>'s encoder, in as many passes as it likes; the stage submits and presents once every layer has drawn.</summary>
    void Draw(in StageFrame frame);
}

/// <summary>One frame of the stage's main window, as a layer draws into it. Valid only during <see cref="IStageLayer.Draw"/>.</summary>
public readonly ref struct StageFrame
{
    internal StageFrame(Renderer renderer, RenderCommandEncoder encoder, RenderTextureView view, RenderTextureFormat format, uint width, uint height, Window window)
    {
        Renderer = renderer;
        Encoder = encoder;
        View = view;
        Format = format;
        Width = width;
        Height = height;
        Window = window;
    }

    /// <summary>The stage's renderer, which every layer shares: a layer creates its resources through it, and disposes those it's done with mid-run; the rest go with the renderer when the stage shuts down.</summary>
    public Renderer Renderer { get; }

    /// <summary>The frame's encoder, for the layer's passes.</summary>
    public RenderCommandEncoder Encoder { get; }

    /// <summary>The frame's color target.</summary>
    public RenderTextureView View { get; }

    /// <summary>The format of <see cref="View"/>.</summary>
    public RenderTextureFormat Format { get; }

    /// <summary>The frame's width in device pixels.</summary>
    public uint Width { get; }

    /// <summary>The frame's height in device pixels.</summary>
    public uint Height { get; }

    /// <summary>The window the frame presents to: the stage's main window.</summary>
    public Window Window { get; }
}

using System;

namespace Buckminster.Usergame.Demo;

// The windowed demo's render half: draws a triangle over a fixed clear color in ModuleDemoWindowed's window every frame. Owns the windowed composition's demesne and publishes Demesne.Current.
internal sealed class ModuleDemoSurface : IModule, IModuleRender
{
    // tools/lib/windowsmoke.py's CLEAR_COLOR_LINEAR repeats this color, and the windowed smoke fails when the two disagree.
    private const double ClearRed = 0.25;
    private const double ClearGreen = 0.55;
    private const double ClearBlue = 0.35;

    // Position (x, y) then color (r, g, b) per vertex, counter-clockwise. windowsmoke.py's TRIANGLE_EXTENT repeats the 0.8 extent: outside it the window is clear color.
    private static readonly float[] Vertices =
    {
        0.0f, 0.8f, 1.0f, 0.0f, 0.0f,
        -0.8f, -0.8f, 0.0f, 1.0f, 0.0f,
        0.8f, -0.8f, 0.0f, 0.0f, 1.0f,
    };

    private readonly ModuleDemoWindowed windowed;
    private Demesne? demesne;
    private RenderContext? context;
    private RenderSurface? surface;
    private RenderBuffer? vertexBuffer;
    private RenderShaderModule? shader;
    private RenderPipeline? pipeline;
    // A null from CreateSurface (already logged) must not retry per frame.
    private bool surfaceAttempted;

    public ModuleDemoSurface(ModuleDemoWindowed windowed)
    {
        this.windowed = windowed;
    }

    public Type[] Dependencies
    {
        get { return new[] { typeof(ModuleDemoWindowed) }; }
    }

    public void Initialize()
    {
        demesne = new Demesne();
        Demesne.Current = demesne;
        context = new RenderContext(demesne);
        Window window = windowed.Window ?? throw new InvalidOperationException("ModuleDemoWindowed initialized without a window");
        window.Resized += Configure;
        // Cooperative close destroys the window from inside its own handlers; releasing the surface here keeps teardown surface-then-window.
        window.Destroyed += w =>
        {
            surface?.Destroy();
            surface = null;
        };
    }

    public void PumpEvents()
    {
        if (context == null || context.Status == RenderInitStatus.Failed)
        {
            return;
        }
        context.Pump();
        if (context.Status == RenderInitStatus.Ready && !surfaceAttempted)
        {
            surfaceAttempted = true;
            AttachSurface();
        }
    }

    public void Render()
    {
        if (surface == null || context == null || pipeline == null || vertexBuffer == null)
        {
            return;
        }
        using RenderFrame? frame = RenderFrame.Acquire(surface);
        if (frame == null)
        {
            // No frame to render (minimized, occluded, mid-resize).
            return;
        }
        RenderDevice device = context.Device;
        // Every frame object in a using, so an exception mid-frame releases them all; each Dispose is a no-op once its normal end (End, Finish, Present) ran.
        using RenderCommandEncoder encoder = device.CreateCommandEncoder();
        using RenderPassEncoder pass = encoder.BeginRenderPass(new RenderPassDescriptor
        {
            ColorAttachments = [new RenderPassColorAttachment { View = frame.View, LoadOp = RenderLoadOp.Clear, StoreOp = RenderStoreOp.Store, ClearValue = new RenderColor { R = ClearRed, G = ClearGreen, B = ClearBlue, A = 1.0 } }],
        });
        pass.SetPipeline(pipeline);
        pass.SetVertexBuffer(0, vertexBuffer);
        pass.Draw(3);
        pass.End();
        device.Queue.Submit([encoder.Finish()]);
        frame.Present();
    }

    public void Tick(double dt)
    {
    }

    public void Shutdown()
    {
        surface?.Destroy();
        surface = null;
        pipeline?.Destroy();
        pipeline = null;
        shader?.Destroy();
        shader = null;
        vertexBuffer?.Destroy();
        vertexBuffer = null;
        Demesne.Current = null;
        demesne?.Dispose();
        demesne = null;
        context = null;
    }

    private void AttachSurface()
    {
        Window window = windowed.Window!;
        if (window.IsDestroyed)
        {
            return;
        }
        surface = context!.CreateSurface(window);
        if (surface == null)
        {
            return;
        }
        Configure(window);
        RenderDevice device = context.Device;
        vertexBuffer = device.CreateBuffer(new RenderBufferDescriptor { Size = (ulong)(Vertices.Length * sizeof(float)), Usage = RenderBufferUsage.Vertex | RenderBufferUsage.CopyDst });
        device.Queue.WriteBuffer(vertexBuffer, 0, Vertices);
        shader = device.CreateShaderModule(new RenderShaderModuleDescriptor { Code = ShaderTriangle.Wgsl });
        pipeline = device.CreateRenderPipeline(new RenderPipelineDescriptor
        {
            Vertex = new RenderVertexState
            {
                Module = shader,
                EntryPoint = ShaderTriangle.VsMain,
                Buffers =
                [
                    new RenderVertexBufferLayout
                    {
                        ArrayStride = 5 * sizeof(float),
                        Attributes =
                        [
                            new RenderVertexAttribute { Format = RenderVertexFormat.Float32x2, Offset = 0, ShaderLocation = 0 },
                            new RenderVertexAttribute { Format = RenderVertexFormat.Float32x3, Offset = 2 * sizeof(float), ShaderLocation = 1 },
                        ],
                    },
                ],
            },
            Fragment = new RenderFragmentState { Module = shader, EntryPoint = ShaderTriangle.FsMain, Targets = [new RenderColorTargetState { Format = surface.PreferredFormat }] },
        });
    }

    private void Configure(Window window)
    {
        surface?.Configure(new RenderSurfaceConfiguration { Format = surface.PreferredFormat, Usage = RenderTextureUsage.RenderAttachment, Width = window.Width, Height = window.Height });
    }
}

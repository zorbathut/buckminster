using System;
using System.Numerics;
using Buckminster.Input;
using Buckminster.Os;
using Buckminster.Rhl;
using Buckminster.Rll;

namespace Buckminster.Usergame.Raymarch;

// The whole demo: one window, one full-screen triangle, and raymarch.hlsl doing the work. Left-drag orbits the camera, the wheel zooms, a click without a drag sends a pulse across the floor from where it lands, Space cycles the scene, Escape or the close button quits.
internal sealed class ModuleRaymarch : IModule, IModuleRender
{
    private const int SceneCount = 3;
    // A press that moves less than this many pixels before release is a click, not a drag.
    private const float ClickSlop = 4f;
    // The camera aims here; raymarch.hlsl's fs_main repeats it.
    private static readonly Vector3 CameraTarget = new Vector3(0f, 1.4f, 0f);

    private readonly ModuleWindow moduleWindow;
    private Window? window;
    private Demesne? demesne;
    private RenderContext? context;
    private RenderSurface? surface;
    private Renderer? renderer;
    private Material? material;
    private Mesh? triangle;
    private Drawable? scene;
    private bool surfaceAttempted;

    private double seconds;
    private int sceneIndex;
    private float yaw = 0.6f;
    private float pitch = 0.35f;
    private float distance = 7f;
    // Starts long ago, so no pulse shows until the first click.
    private double pulseSeconds = -1000;
    private Vector3 pulseOrigin;
    private bool dragging;
    private float dragTravel;
    private Vector2F lastMouse;

    public ModuleRaymarch(ModuleWindow moduleWindow)
    {
        this.moduleWindow = moduleWindow;
    }

    public Type[] Dependencies
    {
        get { return new[] { typeof(ModuleWindow) }; }
    }

    public void Initialize()
    {
        demesne = new Demesne();
        Demesne.Current = demesne;
        context = new RenderContext(demesne);
        Window created = moduleWindow.CreateWindow("Buckminster raymarch -- drag, wheel, click, Space", 960, 540, WindowSizeUnit.Logical);
        window = created;
        created.Resized += Configure;
        created.Destroyed += w =>
        {
            surface?.Destroy();
            surface = null;
        };
        created.CloseRequested += Finish;
        created.Key += (w, key) =>
        {
            if (!key.Pressed || key.Repeat)
            {
                return;
            }
            if (key.Code == KeyCode.Escape)
            {
                Finish(w);
            }
            else if (key.Code == KeyCode.Space)
            {
                sceneIndex = (sceneIndex + 1) % SceneCount;
            }
        };
        created.MouseButton += (w, button) =>
        {
            if (button.Button != MouseButton.Left)
            {
                return;
            }
            if (button.Pressed)
            {
                dragging = true;
                dragTravel = 0f;
                lastMouse = button.Position;
                return;
            }
            if (dragging && !button.Cancelled && dragTravel < ClickSlop)
            {
                Pulse(w, button.Position);
            }
            dragging = false;
        };
        created.MouseMoved += (w, move) =>
        {
            if (!dragging)
            {
                return;
            }
            float dx = move.Position.X - lastMouse.X;
            float dy = move.Position.Y - lastMouse.Y;
            dragTravel += MathF.Abs(dx) + MathF.Abs(dy);
            lastMouse = move.Position;
            float perPixel = 3f / MathF.Max(1f, w.Height);
            yaw -= dx * perPixel;
            pitch = Math.Clamp(pitch + dy * perPixel, 0.05f, 1.45f);
        };
        created.MouseWheel += (w, wheel) =>
        {
            distance = Math.Clamp(distance * MathF.Pow(0.9f, wheel.Delta.Y), 2.5f, 25f);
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

    public void Tick(double dt)
    {
        seconds += dt;
    }

    public void Render()
    {
        if (surface == null || context == null || renderer == null || scene == null)
        {
            return;
        }
        renderer.Pump();
        using RenderFrame? frame = RenderFrame.Acquire(surface);
        if (frame == null)
        {
            return;
        }
        using RenderCommandEncoder encoder = context.Device.CreateCommandEncoder();
        using (Pass pass = renderer.BeginPass(encoder, frame.View, frame.Format, null, null, ModeRequest.None))
        {
            ShaderSetRaymarch.DrawParameters parameters = new ShaderSetRaymarch.DrawParameters
            {
                // Seconds wrap every ten minutes, so the shader's float time keeps its precision.
                Frame = new Vector4(frame.Texture.Width, frame.Texture.Height, (float)(seconds % 600.0), sceneIndex),
                Camera = new Vector4(yaw, pitch, distance, (float)(seconds - pulseSeconds)),
                Pulse = new Vector4(pulseOrigin, 0f),
            };
            scene.Draw(pass, parameters);
            pass.End();
        }
        context.Device.Queue.Submit([encoder.Finish()]);
        frame.Present();
    }

    public void Shutdown()
    {
        surface?.Destroy();
        surface = null;
        scene = null;
        triangle?.Dispose();
        triangle = null;
        material?.Dispose();
        material = null;
        renderer?.Dispose();
        renderer = null;
        Demesne.Current = null;
        demesne?.Dispose();
        demesne = null;
        context = null;
    }

    private void AttachSurface()
    {
        if (window == null || window.IsDestroyed)
        {
            return;
        }
        surface = context!.CreateSurface(window);
        if (surface == null)
        {
            return;
        }
        renderer = new Renderer(context);
        Configure(window);
        material = ShaderSetRaymarch.Load(renderer).CreateMaterial();
        // One triangle covering the whole screen, clipped to it.
        Vector2[] vertices = [new Vector2(-1f, -1f), new Vector2(3f, -1f), new Vector2(-1f, 3f)];
        triangle = renderer.CreateMesh<Vector2>(vertices, new VertexLayout(8, [new VertexElement("POSITION", 0, RenderVertexFormat.Float32x2, 0)]), new ushort[] { 0, 1, 2 });
        scene = new Drawable(triangle, material);
    }

    private void Configure(Window target)
    {
        surface?.Configure(new RenderSurfaceConfiguration { Format = surface.PreferredFormat, Usage = RenderTextureUsage.RenderAttachment, Width = target.Width, Height = target.Height });
    }

    // Starts a pulse where the ray under position meets the floor, or at the centre when it misses.
    private void Pulse(Window target, Vector2F position)
    {
        float width = MathF.Max(1f, target.Width);
        float height = MathF.Max(1f, target.Height);
        float shorter = MathF.Min(width, height);
        Vector2 uv = new Vector2((position.X * 2f - width) / shorter, ((height - position.Y) * 2f - height) / shorter);
        Vector3 origin = CameraTarget + distance * new Vector3(MathF.Cos(pitch) * MathF.Sin(yaw), MathF.Sin(pitch), MathF.Cos(pitch) * MathF.Cos(yaw));
        Vector3 forward = Vector3.Normalize(CameraTarget - origin);
        Vector3 right = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, forward));
        Vector3 up = Vector3.Cross(forward, right);
        Vector3 direction = Vector3.Normalize(forward * 1.8f + right * uv.X + up * uv.Y);
        pulseOrigin = direction.Y < -0.001f ? origin + direction * (-origin.Y / direction.Y) : Vector3.Zero;
        pulseSeconds = seconds;
    }

    private void Finish(Window target)
    {
        target.Destroy();
        Engine.QueueExit();
    }
}

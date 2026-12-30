using System;
using System.Collections.Generic;
using Buckminster.Rhl;

namespace Buckminster.Scene;

/// <summary>The images 2D trees' sprites name by key (<see cref="Sprite2D.Image"/>), which the game reads and decodes itself and registers here: the engine names no files. Each is premultiplied and uploaded the first time a layer draws it, then its pixels are let go. One registry may serve several layers drawing with one renderer. The stage's renderer releases the uploaded images when it goes, so disposing the registry is for letting them go sooner, once nothing draws them.</summary>
public sealed class SceneImages : IDisposable
{
    // Registered and not yet uploaded.
    private readonly Dictionary<string, Image<Rgba8>> waiting = new Dictionary<string, Image<Rgba8>>(StringComparer.Ordinal);
    private readonly Dictionary<string, Texture> uploaded = new Dictionary<string, Texture>(StringComparer.Ordinal);
    private readonly Dictionary<string, Vector2I> sizes = new Dictionary<string, Vector2I>(StringComparer.Ordinal);
    private Renderer? renderer;
    private bool disposed;

    /// <summary>Each registered image's size in pixels, by key.</summary>
    public IReadOnlyDictionary<string, Vector2I> Sizes
    {
        get
        {
            return sizes;
        }
    }

    /// <summary>Registers <paramref name="straight"/>, straight-alpha sRGB pixels, under <paramref name="key"/>. The registry takes a copy, so the caller may reuse the image. A key is registered once.</summary>
    public void Add(string key, Image<Rgba8> straight)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentException.ThrowIfNullOrEmpty(key);
        if (sizes.ContainsKey(key))
        {
            throw new ArgumentException($"image '{key}' is already registered", nameof(key));
        }
        waiting.Add(key, new Image<Rgba8>(straight.Width, straight.Height, straight.Pixels));
        sizes.Add(key, new Vector2I((int)straight.Width, (int)straight.Height));
    }

    /// <summary>Releases the uploaded images.</summary>
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;
        foreach (Texture texture in uploaded.Values)
        {
            texture.Dispose();
        }
        uploaded.Clear();
        waiting.Clear();
        sizes.Clear();
    }

    // The key's texture for drawing with renderer, uploading it on first use. A registry serves one renderer.
    internal Texture Texture(Renderer with, string key)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (renderer != null && renderer != with)
        {
            throw new InvalidOperationException("a SceneImages serves one renderer, and this one is already uploaded to another");
        }
        renderer = with;
        if (uploaded.TryGetValue(key, out Texture? texture))
        {
            return texture;
        }
        Image<Rgba8> image = waiting[key];
        Texels.PremultiplyRgba8Srgb(image.Pixels);
        texture = with.CreateTexture(image, TextureContents.ColorPremultiplied);
        uploaded.Add(key, texture);
        waiting.Remove(key);
        return texture;
    }
}

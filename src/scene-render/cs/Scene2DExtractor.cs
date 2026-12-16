using System;
using System.Collections.Generic;

namespace Buckminster.Scene;

/// <summary>One thing a 2D tree draws: an image by its key, or a flat rect when <see cref="Image"/> is null, placed by <see cref="Device"/>, which maps the unit square (0..1 on both axes, y down) to the surface's device pixels, and tinted by <see cref="Tint"/>, premultiplied.</summary>
public readonly record struct Draw2D(string? Image, Transform2F Device, Color Tint);

/// <summary>What a 2D tree draws into one surface: its fit, and its draws in the scene's total order.</summary>
public sealed class Scene2DFrame
{
    internal Scene2DFrame(FitResult fit, IReadOnlyList<Draw2D> draws)
    {
        Fit = fit;
        Draws = draws;
    }

    /// <summary>The tree's fit to the surface: its camera's, or unscaled with none.</summary>
    public FitResult Fit { get; }

    /// <summary>The draws, in the scene's total order.</summary>
    public IReadOnlyList<Draw2D> Draws { get; }
}

/// <summary>Turns a 2D tree into what it draws (<see cref="Scene2DFrame"/>), reading the tree and never changing it, with no GPU involved. A layer holds one, which reports each of its problems once.</summary>
/// <remarks>Rules (CLAUDE-scene.md "Drawing"): a hidden node hides its subtree; modulates multiply down the tree; the view is the first enabled <see cref="Camera2D"/> in tree order, centred on its global position, with its fit, or the unscaled fit with the tree's (0, 0) at the top-left when there is none; with snapping, each node's own origin rounds half up in its parent's units and its parent's composed origin to whole device pixels before they compose, and a sprite's corner rounds half up in its own units, as Godot's renderer_canvas_cull.cpp and Sprite2D::_get_rects do.</remarks>
public sealed class Scene2DExtractor
{
    // Keys already reported missing, so each logs once.
    private readonly HashSet<string> missing = new HashSet<string>(StringComparer.Ordinal);
    private bool camerasReported;

    /// <summary>The tree's draws into a surface of <paramref name="surface"/> device pixels; <paramref name="imageSizes"/> gives each registered image's size in pixels. A sprite whose image isn't registered draws nothing, reported once per key.</summary>
    /// <exception cref="InvalidOperationException">The tree's root isn't a <see cref="Node2D"/>, which a drawable tree's is.</exception>
    public Scene2DFrame Extract(SceneTree tree, Vector2I surface, IReadOnlyDictionary<string, Vector2I> imageSizes, bool snap)
    {
        List<Draw2D> draws = new List<Draw2D>();
        Node? top = tree.Root;
        if (top == null)
        {
            // Expected: a destroyed root leaves an empty tree, which draws nothing.
            return new Scene2DFrame(FitResult.Unscaled(surface), draws);
        }
        if (top is not Node2D root)
        {
            throw new InvalidOperationException($"{tree}'s root is a {top.GetType().Name}, and a tree draws in 2D only from a Node2D root");
        }
        Camera2D? camera = View(root);
        FitResult fit = camera?.FitFor(surface) ?? FitResult.Unscaled(surface);
        Transform2F canvas = Canvas(fit, camera);
        Walk(root, canvas, Color.White, imageSizes, snap, draws);
        return new Scene2DFrame(fit, draws);
    }

    // Tree units to device pixels: the camera's view centred in the fit's viewport, or the tree's (0, 0) at its top-left.
    private static Transform2F Canvas(FitResult fit, Camera2D? camera)
    {
        Vector2F corner = new Vector2F(fit.Pixels.Min.X, fit.Pixels.Min.Y);
        if (camera == null)
        {
            return new Transform2F(new Vector2F(fit.Scale, 0), new Vector2F(0, fit.Scale), corner);
        }
        float scale = fit.Scale * camera.Zoom;
        Vector2F centre = camera.GlobalTransform.Origin;
        return new Transform2F(new Vector2F(scale, 0), new Vector2F(0, scale), corner + fit.Viewport * (fit.Scale * 0.5f) - centre * scale);
    }

    private Camera2D? View(Node2D root)
    {
        Camera2D? found = null;
        foreach (Node node in PreOrder(root))
        {
            if (node is Camera2D { Enabled: true } camera)
            {
                if (found == null)
                {
                    found = camera;
                }
                else if (!camerasReported)
                {
                    camerasReported = true;
                    Log.Warn($"{root.Tree} has more than one enabled Camera2D; the first in tree order is its view");
                }
            }
        }
        return found;
    }

    private void Walk(Node2D node, Transform2F parent, Color parentTint, IReadOnlyDictionary<string, Vector2I> imageSizes, bool snap, List<Draw2D> draws)
    {
        if (!node.Visible)
        {
            return;
        }
        Transform2F self = node.Transform;
        if (snap)
        {
            self = WithOrigin(self, Snapped(self.Origin));
            parent = WithOrigin(parent, Snapped(parent.Origin));
        }
        Transform2F final = parent * self;
        Color tint = Multiply(parentTint, node.Modulate);
        if (node is Sprite2D sprite)
        {
            DrawSprite(sprite, final, tint, imageSizes, snap, draws);
        }
        else if (node is ColorRect rect && rect.Size.X > 0 && rect.Size.Y > 0)
        {
            draws.Add(new Draw2D(null, final * Quad(Vector2F.Zero, rect.Size), Multiply(tint, rect.Color).Premultiply()));
        }
        foreach (SlotDeclaration slot in node.Slots())
        {
            foreach (Node child in node.Children(slot.Slot))
            {
                // A non-spatial child (a Group) holds only non-spatial nodes, which draw nothing.
                if (child is Node2D spatial)
                {
                    Walk(spatial, final, tint, imageSizes, snap, draws);
                }
            }
        }
    }

    private void DrawSprite(Sprite2D sprite, Transform2F final, Color tint, IReadOnlyDictionary<string, Vector2I> imageSizes, bool snap, List<Draw2D> draws)
    {
        if (sprite.Image.Length == 0)
        {
            return;
        }
        if (!imageSizes.TryGetValue(sprite.Image, out Vector2I pixels))
        {
            if (missing.Add(sprite.Image))
            {
                Log.Error($"{sprite.Tree}'s sprite draws image '{sprite.Image}', which isn't registered with its layer's SceneImages; it draws nothing until it is");
            }
            return;
        }
        Vector2F size = new Vector2F(pixels.X, pixels.Y);
        Vector2F corner = sprite.Offset - (sprite.Centered ? size * 0.5f : Vector2F.Zero);
        if (snap)
        {
            corner = Snapped(corner);
        }
        draws.Add(new Draw2D(sprite.Image, final * Quad(corner, size), tint.Premultiply()));
    }

    // The unit square scaled to size and moved to corner.
    private static Transform2F Quad(Vector2F corner, Vector2F size)
    {
        return new Transform2F(new Vector2F(size.X, 0), new Vector2F(0, size.Y), corner);
    }

    private static Color Multiply(Color a, Color b)
    {
        return Color.Linear(a.R * b.R, a.G * b.G, a.B * b.B, a.A * b.A);
    }

    private static Transform2F WithOrigin(Transform2F transform, Vector2F origin)
    {
        return new Transform2F(transform.X, transform.Y, origin);
    }

    // Godot's snap: floor(x + 0.5), so halves round up, -0.5 included.
    private static Vector2F Snapped(Vector2F value)
    {
        return new Vector2F(MathF.Floor(value.X + 0.5f), MathF.Floor(value.Y + 0.5f));
    }

    private static IEnumerable<Node> PreOrder(Node node)
    {
        yield return node;
        foreach (SlotDeclaration slot in node.Slots())
        {
            foreach (Node child in node.Children(slot.Slot))
            {
                foreach (Node below in PreOrder(child))
                {
                    yield return below;
                }
            }
        }
    }
}

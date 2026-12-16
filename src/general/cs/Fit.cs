using System;

namespace Buckminster;

/// <summary>How a design of one shape fits a surface of another (<see cref="FitPolicy"/>).</summary>
public enum FitAspect
{
    /// <summary>The design keeps its shape, with bars along whichever axis the surface has to spare.</summary>
    Keep,
    /// <summary>The design's width is kept: a taller surface shows more of the design's space vertically, a wider one gets bars at the sides.</summary>
    KeepWidth,
    /// <summary>The design's height is kept: a wider surface shows more of the design's space across, a taller one gets bars above and below.</summary>
    KeepHeight,
    /// <summary>The surface shows more of the design's space along whichever axis it has to spare, with no bars but the margins whole steps leave.</summary>
    Expand,
}

/// <summary>How a fit's scale steps (<see cref="FitPolicy"/>).</summary>
public enum FitScale
{
    /// <summary>Any scale: the fit fills the surface along one axis.</summary>
    Fractional,
    /// <summary>Whole scales only, and never below 1, so a surface smaller than the design shows only part of it, the design hanging off the far edges. Pixel art's choice.</summary>
    Whole,
    /// <summary>Whole scales from 1 up, and the fractional fit below 1, so the design is never cut off. A pixel-crisp UI's choice.</summary>
    WholeOrShrink,
}

/// <summary>What a design-resolution fit is for: the size the design is made at, in design units, and how it fits surfaces of other shapes and sizes. Godot's stretch settings, as canvas_items mode sees them, except that a fractional fit scales both axes alike and fills a grown axis exactly, where Godot floors the viewport to whole units and stretches each axis a hair to fill.</summary>
public readonly record struct FitPolicy(Vector2F DesignSize, FitAspect Aspect, FitScale Scale);

/// <summary>A design fitted to one surface (<see cref="FromSurface"/>).</summary>
/// <param name="Scale">Device pixels per design unit.</param>
/// <param name="Viewport">The design units shown: the design size, grown along an axis the aspect lets it grow, never smaller than the design. Under whole steps a grown axis is floored to whole units, as Godot does, so a pixel-art viewport stays whole.</param>
/// <param name="Pixels">Where the viewport lands on the surface, in device pixels. Inside the surface, centred, except under <see cref="FitScale.Whole"/> on a surface smaller than the design, where it hangs off the right and bottom.</param>
/// <param name="DesignOrigin">The device pixel where the design's (0, 0) lands when the design is centred in the viewport, as a camera centring it does (demo Pong's), rounded half up to a whole pixel. A consumer that anchors the design at the viewport's top-left, as a UI does, uses <see cref="Pixels"/>' corner instead.</param>
public readonly record struct FitResult(float Scale, Vector2F Viewport, Rect2I Pixels, Vector2I DesignOrigin)
{
    /// <summary>No fit: one design unit per device pixel, the viewport the whole surface, the design's (0, 0) at its top-left. What a design with no fit policy draws at.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A negative surface size.</exception>
    public static FitResult Unscaled(Vector2I surfacePixels)
    {
        if (surfacePixels.X < 0 || surfacePixels.Y < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(surfacePixels), surfacePixels, "A surface's size can't be negative.");
        }
        return new FitResult(1, new Vector2F(surfacePixels.X, surfacePixels.Y), new Rect2I(new Vector2I(0, 0), surfacePixels), new Vector2I(0, 0));
    }

    /// <summary>The fit of <paramref name="policy"/> to a surface of <paramref name="surfacePixels"/> device pixels. A surface with no area (a minimized window) fits at scale 1 with nothing shown.</summary>
    public static FitResult FromSurface(FitPolicy policy, Vector2I surfacePixels)
    {
        Vector2F design = policy.DesignSize;
        if (!float.IsFinite(design.X) || !float.IsFinite(design.Y) || design.X <= 0 || design.Y <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(policy), design, "A fit's design size must be finite and positive.");
        }
        if (surfacePixels.X < 0 || surfacePixels.Y < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(surfacePixels), surfacePixels, "A surface's size can't be negative.");
        }
        if (surfacePixels.X == 0 || surfacePixels.Y == 0)
        {
            return new FitResult(1, design, default, default);
        }
        int width = surfacePixels.X;
        int height = surfacePixels.Y;
        // Godot's Window::_update_viewport_size: grow the viewport along the axis the surface has to spare, where the aspect allows it, then floor it to whole units.
        float designAspect = design.X / design.Y;
        float surfaceAspect = (float)width / height;
        Vector2F viewport = design;
        if (!IsEqualApprox(designAspect, surfaceAspect))
        {
            bool wider = designAspect < surfaceAspect;
            if (wider && (policy.Aspect == FitAspect.KeepHeight || policy.Aspect == FitAspect.Expand))
            {
                viewport = new Vector2F(design.Y * surfaceAspect, design.Y);
            }
            else if (!wider && (policy.Aspect == FitAspect.KeepWidth || policy.Aspect == FitAspect.Expand))
            {
                viewport = new Vector2F(design.X, design.X / surfaceAspect);
            }
        }
        if (policy.Scale != FitScale.Fractional)
        {
            // Whole units, so whole steps keep every design unit a whole number of pixels; never below the design, which a user scale can make fractional.
            viewport = new Vector2F(MathF.Max(design.X, MathF.Floor(viewport.X)), MathF.Max(design.Y, MathF.Floor(viewport.Y)));
        }
        float contained = MathF.Min(width / viewport.X, height / viewport.Y);
        float scale;
        switch (policy.Scale)
        {
            case FitScale.Fractional:
                scale = contained;
                break;
            case FitScale.Whole:
                scale = MathF.Max(1, MathF.Floor(contained));
                break;
            case FitScale.WholeOrShrink:
                scale = contained >= 1 ? MathF.Floor(contained) : contained;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(policy), policy.Scale, "Unknown fit scale.");
        }
        // Floored, as Godot floors the shown size; the slack absorbs a product that lands a hair under a whole pixel.
        int shownWidth = (int)MathF.Floor(viewport.X * scale + PixelSlack);
        int shownHeight = (int)MathF.Floor(viewport.Y * scale + PixelSlack);
        if (policy.Scale != FitScale.Whole)
        {
            shownWidth = Math.Min(shownWidth, width);
            shownHeight = Math.Min(shownHeight, height);
        }
        // A margin only where the viewport is smaller than the surface; a bigger one hangs off the right and bottom, as Godot crops it.
        int marginX = shownWidth < width ? RoundHalfUp((width - shownWidth) / 2f) : 0;
        int marginY = shownHeight < height ? RoundHalfUp((height - shownHeight) / 2f) : 0;
        Vector2I designOrigin = new Vector2I(marginX + RoundHalfUp(scale * (viewport.X - design.X) / 2f), marginY + RoundHalfUp(scale * (viewport.Y - design.Y) / 2f));
        return new FitResult(scale, viewport, Rect2I.FromMinSize(new Vector2I(marginX, marginY), new Vector2I(shownWidth, shownHeight)), designOrigin);
    }

    private const float PixelSlack = 1e-3f;

    // Godot's pixel snap: floor(x + 0.5), not Math.Round's halves to even.
    private static int RoundHalfUp(float value)
    {
        return (int)MathF.Floor(value + 0.5f);
    }

    // Godot's Math::is_equal_approx: a relative tolerance of 1e-5, never below 1e-5 itself.
    private static bool IsEqualApprox(float a, float b)
    {
        float tolerance = MathF.Max(1e-5f, 1e-5f * MathF.Abs(a));
        return MathF.Abs(a - b) < tolerance;
    }
}

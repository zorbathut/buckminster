using System;

namespace Buckminster.Scene;

/// <summary>Where a tree is viewed from, and how its design fits a surface: the view's centre is the camera's global position, <see cref="Zoom"/> above 1 zooms in, and ancestors' rotation and scale don't turn or scale the view. The first enabled camera in tree order is the tree's view. Its <see cref="Fit"/> is sim state, so sim code reads the same fit the drawing uses (<see cref="FitFor"/> with the tick's input view).</summary>
public class Camera2D : Node2D
{
    private bool enabled = true;
    private float zoom = 1;
    private bool fitted;
    private float fitDesignX = 1;
    private float fitDesignY = 1;
    private FitAspect fitAspect;
    private FitScale fitScale;

    /// <summary>Whether the camera can be the tree's view; true by default.</summary>
    public bool Enabled
    {
        get
        {
            return enabled;
        }
        set
        {
            enabled = value;
        }
    }

    /// <summary>How much the view is magnified: above 1 zooms in. 1 by default.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Not finite and positive.</exception>
    public float Zoom
    {
        get
        {
            return zoom;
        }
        set
        {
            if (!(value > 0 && float.IsFinite(value)))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, $"{Describe()}'s zoom must be finite and positive");
            }
            zoom = value;
        }
    }

    /// <summary>How the tree's design fits a surface, or null (the default) for none: one tree unit per device pixel, the view as big as the surface.</summary>
    public FitPolicy? Fit
    {
        get
        {
            return fitted ? new FitPolicy(new Vector2F(fitDesignX, fitDesignY), fitAspect, fitScale) : null;
        }
        set
        {
            // A cleared fit resets its fields, so cameras alike record alike whatever they held before.
            FitPolicy policy = value ?? new FitPolicy(new Vector2F(1, 1), default, default);
            // FitResult refuses a bad design size; asked now, so a camera never holds a fit that can't be computed.
            FitResult.FromSurface(policy, new Vector2I(1, 1));
            fitDesignX = policy.DesignSize.X;
            fitDesignY = policy.DesignSize.Y;
            fitAspect = policy.Aspect;
            fitScale = policy.Scale;
            fitted = value != null;
        }
    }

    /// <summary>The fit of the tree's design to a surface of <paramref name="view"/> device pixels, as the drawing computes it: the sim passes its tick's input view.</summary>
    public FitResult FitFor(Vector2I view)
    {
        if (Fit is FitPolicy policy)
        {
            return FitResult.FromSurface(policy, view);
        }
        return FitResult.Unscaled(view);
    }

    protected override void RecordState(Dec.Recorder recorder)
    {
        base.RecordState(recorder);
        SceneRecording.CheckFinite(recorder, zoom, $"{Describe()}'s zoom");
        SceneRecording.CheckFinite(recorder, fitDesignX, $"{Describe()}'s fit");
        SceneRecording.CheckFinite(recorder, fitDesignY, $"{Describe()}'s fit");
        recorder.Record(ref enabled, "enabled");
        recorder.Record(ref zoom, "zoom");
        recorder.Record(ref fitted, "fitted");
        recorder.Record(ref fitDesignX, "fitDesignX");
        recorder.Record(ref fitDesignY, "fitDesignY");
        recorder.Record(ref fitAspect, "fitAspect");
        recorder.Record(ref fitScale, "fitScale");
        if (recorder.Mode == Dec.Recorder.Direction.Read)
        {
            // What the setters refuse, a read refuses too, rather than every frame drawing the tree failing.
            Zoom = zoom;
            Fit = Fit;
        }
    }
}

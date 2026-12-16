using System;

namespace Buckminster.Scene;

/// <summary>A flat-coloured rectangle drawn at the node: <see cref="Size"/> from the node's origin, toward +x and +y (down on screen), in <see cref="Color"/> tinted by the modulates down to it. A scene kind, not UI: it's sim state like any node.</summary>
public class ColorRect : Node2D
{
    private float sizeX;
    private float sizeY;
    private float colorR = 1;
    private float colorG = 1;
    private float colorB = 1;
    private float colorA = 1;

    /// <summary>The rectangle's size in the node's units; zero by default, which draws nothing.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A negative or non-finite size.</exception>
    public Vector2F Size
    {
        get
        {
            return new Vector2F(sizeX, sizeY);
        }
        set
        {
            if (!(value.X >= 0 && value.Y >= 0 && float.IsFinite(value.X) && float.IsFinite(value.Y)))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, $"{Describe()}'s size must be finite and not negative");
            }
            sizeX = value.X;
            sizeY = value.Y;
        }
    }

    /// <summary>The rectangle's colour, linear with straight alpha; white by default.</summary>
    public Color Color
    {
        get
        {
            return Color.Linear(colorR, colorG, colorB, colorA);
        }
        set
        {
            colorR = value.R;
            colorG = value.G;
            colorB = value.B;
            colorA = value.A;
        }
    }

    protected override void RecordState(Dec.Recorder recorder)
    {
        base.RecordState(recorder);
        SceneRecording.CheckFinite(recorder, sizeX, $"{Describe()}'s size");
        SceneRecording.CheckFinite(recorder, sizeY, $"{Describe()}'s size");
        SceneRecording.CheckFinite(recorder, colorR, $"{Describe()}'s color");
        SceneRecording.CheckFinite(recorder, colorG, $"{Describe()}'s color");
        SceneRecording.CheckFinite(recorder, colorB, $"{Describe()}'s color");
        SceneRecording.CheckFinite(recorder, colorA, $"{Describe()}'s color");
        recorder.Record(ref sizeX, "sizeX");
        recorder.Record(ref sizeY, "sizeY");
        recorder.Record(ref colorR, "colorR");
        recorder.Record(ref colorG, "colorG");
        recorder.Record(ref colorB, "colorB");
        recorder.Record(ref colorA, "colorA");
        if (recorder.Mode == Dec.Recorder.Direction.Read)
        {
            // What the setter refuses, a read refuses too.
            Size = Size;
        }
    }
}

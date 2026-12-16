namespace Buckminster.Scene;

/// <summary>An image drawn at the node: its image's size in tree units, centred on the node's origin or with its top-left there, shifted by <see cref="Offset"/>, tinted by the modulates down to it. The image is named by a key the drawing side resolves (src/scene-render's SceneImages); the node never holds the image itself, which isn't sim state.</summary>
public class Sprite2D : Node2D
{
    private string image = "";
    private bool centered = true;
    private float offsetX;
    private float offsetY;

    /// <summary>The key of the image to draw; empty draws nothing.</summary>
    public string Image
    {
        get
        {
            return image;
        }
        set
        {
            image = value;
        }
    }

    /// <summary>Whether the image is centred on the node's origin (the default) or has its top-left there.</summary>
    public bool Centered
    {
        get
        {
            return centered;
        }
        set
        {
            centered = value;
        }
    }

    /// <summary>A shift of the image from where <see cref="Centered"/> puts it, in the node's units.</summary>
    public Vector2F Offset
    {
        get
        {
            return new Vector2F(offsetX, offsetY);
        }
        set
        {
            offsetX = value.X;
            offsetY = value.Y;
        }
    }

    protected override void RecordState(Dec.Recorder recorder)
    {
        base.RecordState(recorder);
        SceneRecording.CheckFinite(recorder, offsetX, $"{Describe()}'s offset");
        SceneRecording.CheckFinite(recorder, offsetY, $"{Describe()}'s offset");
        recorder.Record(ref image, "image");
        recorder.Record(ref centered, "centered");
        recorder.Record(ref offsetX, "offsetX");
        recorder.Record(ref offsetY, "offsetY");
    }
}

namespace Buckminster.Scene;

/// <summary>The positioned holder, and the base of every 2D kind: a local transform (position, rotation, scale) relative to its parent, and any number of children. Only a spatial node holds spatial children.</summary>
public class Node2D : Node
{
    private float positionX;
    private float positionY;
    private float rotation;
    private float scaleX = 1;
    private float scaleY = 1;

    /// <summary>The position in the parent's space.</summary>
    public Vector2F Position
    {
        get
        {
            return new Vector2F(positionX, positionY);
        }
        set
        {
            positionX = value.X;
            positionY = value.Y;
        }
    }

    /// <summary>The rotation in radians, counterclockwise in a y-up space.</summary>
    public float Rotation
    {
        get
        {
            return rotation;
        }
        set
        {
            rotation = value;
        }
    }

    /// <summary>The scale along the node's own axes.</summary>
    public Vector2F Scale
    {
        get
        {
            return new Vector2F(scaleX, scaleY);
        }
        set
        {
            scaleX = value.X;
            scaleY = value.Y;
        }
    }

    /// <summary>The transform from the node's space to its parent's.</summary>
    public Transform2F Transform
    {
        get
        {
            return Transform2F.FromParts(Position, rotation, Scale);
        }
    }

    /// <summary>The transform from the node's space to the tree's, composed through its spatial ancestors; computed on each read.</summary>
    public Transform2F GlobalTransform
    {
        get
        {
            Transform2F global = Transform;
            for (Node? ancestor = Parent; ancestor is Node2D spatial; ancestor = ancestor.Parent)
            {
                global = spatial.Transform * global;
            }
            return global;
        }
    }

    protected override void DeclareSlots(SlotDeclarations slots)
    {
        base.DeclareSlots(slots);
        slots.Declare<Node>(Slot.Children);
    }

    protected override void RecordState(Dec.Recorder recorder)
    {
        base.RecordState(recorder);
        SceneRecording.CheckFinite(recorder, positionX, $"{Describe()}'s position");
        SceneRecording.CheckFinite(recorder, positionY, $"{Describe()}'s position");
        SceneRecording.CheckFinite(recorder, rotation, $"{Describe()}'s rotation");
        SceneRecording.CheckFinite(recorder, scaleX, $"{Describe()}'s scale");
        SceneRecording.CheckFinite(recorder, scaleY, $"{Describe()}'s scale");
        recorder.Record(ref positionX, "positionX");
        recorder.Record(ref positionY, "positionY");
        recorder.Record(ref rotation, "rotation");
        recorder.Record(ref scaleX, "scaleX");
        recorder.Record(ref scaleY, "scaleY");
    }
}

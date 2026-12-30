namespace Buckminster.Scene;

/// <summary>The positioned holder, and the base of every 2D kind: a local transform (position, rotation, scale) relative to its parent, whether it and its subtree draw, their tint, and any number of children. Only a spatial node holds spatial children. 2D space is y-down on screen, (0, 0) at the top-left (CLAUDE-scene.md "Space").</summary>
public class Node2D : Node
{
    private float positionX;
    private float positionY;
    private float rotation;
    private float scaleX = 1;
    private float scaleY = 1;
    private bool visible = true;
    private float modulateR = 1;
    private float modulateG = 1;
    private float modulateB = 1;
    private float modulateA = 1;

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

    /// <summary>The rotation in radians: from +x toward +y, which is clockwise on screen, since 2D space is y-down.</summary>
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

    /// <summary>Whether the node and its subtree draw; a hidden node hides its whole subtree.</summary>
    public bool Visible
    {
        get
        {
            return visible;
        }
        set
        {
            visible = value;
        }
    }

    /// <summary>The tint the node and its subtree draw with, in linear colour with straight alpha: modulates multiply down the tree. White by default.</summary>
    public Color Modulate
    {
        get
        {
            return Color.Linear(modulateR, modulateG, modulateB, modulateA);
        }
        set
        {
            modulateR = value.R;
            modulateG = value.G;
            modulateB = value.B;
            modulateA = value.A;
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

    protected override void DeclareSlots(SlotDeclarations<Node> slots)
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
        SceneRecording.CheckFinite(recorder, modulateR, $"{Describe()}'s modulate");
        SceneRecording.CheckFinite(recorder, modulateG, $"{Describe()}'s modulate");
        SceneRecording.CheckFinite(recorder, modulateB, $"{Describe()}'s modulate");
        SceneRecording.CheckFinite(recorder, modulateA, $"{Describe()}'s modulate");
        recorder.Record(ref visible, "visible");
        recorder.Record(ref modulateR, "modulateR");
        recorder.Record(ref modulateG, "modulateG");
        recorder.Record(ref modulateB, "modulateB");
        recorder.Record(ref modulateA, "modulateA");
    }
}

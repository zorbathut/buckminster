using Buckminster.Scene;

namespace Buckminster.Usergame.Pong;

/// <summary>Godot's ceiling_floor.gd: bends a ball entering it back toward the field.</summary>
public sealed class CeilingFloor : Area2D
{
    private static readonly Vector2F Size = new Vector2F(640, 20);

    private float bounceDirection;

    /// <summary>A strip with its shape; with no bounce direction set, it doesn't bend the ball.</summary>
    public CeilingFloor()
    {
        Rect = Rect2F.FromMinSize(Size * -0.5f, Size);
    }

    /// <summary>Which way it bends the ball: 1 down (the ceiling), -1 up (the floor).</summary>
    public float BounceDirection
    {
        get
        {
            return bounceDirection;
        }
        set
        {
            bounceDirection = value;
        }
    }

    public void OnAreaEntered(Area2D area)
    {
        if (area is Ball ball)
        {
            ball.Direction = (ball.Direction + new Vector2F(0, bounceDirection)).Normalized();
        }
    }

    protected override void RecordState(Dec.Recorder recorder)
    {
        base.RecordState(recorder);
        recorder.Record(ref bounceDirection, "bounceDirection");
    }
}

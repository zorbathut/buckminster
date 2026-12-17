using Buckminster.Scene;

namespace Buckminster.Usergame.Pong;

/// <summary>Godot's ceiling_floor.gd: bends a ball entering it back toward the field.</summary>
public sealed class CeilingFloor : Area2D
{
    private static readonly Vector2F Size = new Vector2F(640, 20);

    // 1 bends the ball down (the ceiling), -1 up (the floor).
    private float bounceDirection;

    public static CeilingFloor Create(string name, Vector2F position, float bounceDirection)
    {
        CeilingFloor area = new CeilingFloor { Name = name, Position = position, Rect = Rect2F.FromMinSize(Size * -0.5f, Size) };
        area.bounceDirection = bounceDirection;
        return area;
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

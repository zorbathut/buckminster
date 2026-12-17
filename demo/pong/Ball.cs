using Buckminster.Scene;

namespace Buckminster.Usergame.Pong;

/// <summary>Godot's ball.gd: flies along its direction, gaining speed, and goes back to where it started when reset.</summary>
public sealed class Ball : Area2D
{
    public const double StartSpeed = 100;
    // Pixels per second the ball gains every second.
    public const double Acceleration = 2;
    private static readonly Vector2F Size = new Vector2F(8, 8);

    // Separate floats, as Node2D records its position: General's vectors have no Dec recording.
    private float directionX = -1;
    private float directionY;
    private double speed = StartSpeed;
    // ball.gd's @onready _initial_pos: where the ball was as it entered the tree.
    private float startX;
    private float startY;

    /// <summary>A unit vector.</summary>
    public Vector2F Direction
    {
        get
        {
            return new Vector2F(directionX, directionY);
        }
        set
        {
            directionX = value.X;
            directionY = value.Y;
        }
    }

    public double Speed
    {
        get
        {
            return speed;
        }
    }

    public static Ball Create(Vector2F position)
    {
        Ball ball = new Ball { Name = "Ball", Position = position, Rect = Rect2F.FromMinSize(Size * -0.5f, Size) };
        ball.Add(Slot.Children, new Sprite2D { Name = "Sprite2D", Image = PongScene.BallImage });
        return ball;
    }

    /// <summary>Back to the start, heading left at the start speed.</summary>
    public void Reset()
    {
        Direction = new Vector2F(-1, 0);
        Position = new Vector2F(startX, startY);
        speed = StartSpeed;
    }

    protected override void Ready()
    {
        startX = Position.X;
        startY = Position.Y;
    }

    protected override void Tick(double dt)
    {
        speed += dt * Acceleration;
        Position += Direction * (float)(speed * dt);
    }

    protected override void RecordState(Dec.Recorder recorder)
    {
        base.RecordState(recorder);
        recorder.Record(ref directionX, "directionX");
        recorder.Record(ref directionY, "directionY");
        recorder.Record(ref speed, "speed");
        recorder.Record(ref startX, "startX");
        recorder.Record(ref startY, "startY");
    }
}

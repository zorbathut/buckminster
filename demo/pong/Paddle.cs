using System;
using Buckminster.Input;
using Buckminster.Scene;

namespace Buckminster.Usergame.Pong;

/// <summary>Godot's paddle.gd: moves on its held keys, clamped to the field, and sends the ball back the way it came, at a random slope.</summary>
public sealed class Paddle : Area2D
{
    public const float MoveSpeed = 100;
    // paddle.gd clamps to [16, viewport height - 16], measured from y = 0, so under expand a paddle could leave the field at the bottom but never at the top; the port clamps to the field.
    public const float Top = 16;
    public const float Bottom = 384;
    private static readonly Vector2F Size = new Vector2F(8, 32);

    private KeyCode up;
    private KeyCode down;
    // The x the ball leaves at: 1 for the left paddle, -1 for the right. paddle.gd derives it, and its keys, from its name.
    private float ballDirection;

    public static Paddle Create(string name, Vector2F position, Color modulate, KeyCode up, KeyCode down, float ballDirection)
    {
        Paddle paddle = new Paddle { Name = name, Position = position, Modulate = modulate, Rect = Rect2F.FromMinSize(Size * -0.5f, Size) };
        paddle.up = up;
        paddle.down = down;
        paddle.ballDirection = ballDirection;
        paddle.Add(Slot.Children, new Sprite2D { Name = "Sprite2D", Image = PongScene.PaddleImage });
        return paddle;
    }

    protected override void Tick(double dt)
    {
        float axis = (Input.IsKeyHeld(down) ? 1f : 0f) - (Input.IsKeyHeld(up) ? 1f : 0f);
        Position = new Vector2F(Position.X, Math.Clamp(Position.Y + axis * MoveSpeed * (float)dt, Top, Bottom));
    }

    public void OnAreaEntered(Area2D area)
    {
        if (area is Ball ball)
        {
            // Godot's randf() * 2 - 1.
            float slope = (float)(Random.NextDouble() * 2.0 - 1.0);
            ball.Direction = new Vector2F(ballDirection, slope).Normalized();
        }
    }

    protected override void RecordState(Dec.Recorder recorder)
    {
        base.RecordState(recorder);
        recorder.Record(ref up, "up");
        recorder.Record(ref down, "down");
        recorder.Record(ref ballDirection, "ballDirection");
    }
}

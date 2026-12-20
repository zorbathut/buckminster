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
    // paddle.gd derives this, and its keys, from its name.
    private float ballDirection = 1;

    /// <summary>A paddle with its shape and sprite, no keys (so it stays put) and the ball leaving it rightward.</summary>
    public Paddle()
    {
        Rect = Rect2F.FromMinSize(Size * -0.5f, Size);
        Add(Slot.Children, new Sprite2D { Name = "Sprite2D", Image = PongScene.PaddleImage });
    }

    /// <summary>The key moving it up; Unidentified, the default, for none.</summary>
    public KeyCode Up
    {
        get
        {
            return up;
        }
        set
        {
            up = value;
        }
    }

    /// <summary>The key moving it down; Unidentified, the default, for none.</summary>
    public KeyCode Down
    {
        get
        {
            return down;
        }
        set
        {
            down = value;
        }
    }

    /// <summary>The x the ball leaves it at: 1 (the default) sends it right, -1 left.</summary>
    public float BallDirection
    {
        get
        {
            return ballDirection;
        }
        set
        {
            ballDirection = value;
        }
    }

    protected override void Tick(double dt)
    {
        float axis = (Held(down) ? 1f : 0f) - (Held(up) ? 1f : 0f);
        Position = new Vector2F(Position.X, Math.Clamp(Position.Y + axis * MoveSpeed * (float)dt, Top, Bottom));
    }

    // No key set is never held; the input frame refuses to be asked about Unidentified.
    private bool Held(KeyCode key)
    {
        return key != KeyCode.Unidentified && Input.IsKeyHeld(key);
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

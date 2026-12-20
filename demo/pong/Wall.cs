using Buckminster.Scene;

namespace Buckminster.Usergame.Pong;

/// <summary>Godot's wall.gd: a ball entering it, past a paddle, is reset.</summary>
public sealed class Wall : Area2D
{
    private static readonly Vector2F Size = new Vector2F(20, 400);

    /// <summary>A wall with its shape.</summary>
    public Wall()
    {
        Rect = Rect2F.FromMinSize(Size * -0.5f, Size);
    }

    public void OnAreaEntered(Area2D area)
    {
        if (area is Ball ball)
        {
            ball.Reset();
        }
    }
}

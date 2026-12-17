using Buckminster.Scene;

namespace Buckminster.Usergame.Pong;

/// <summary>Godot's wall.gd: a ball entering it, past a paddle, is reset.</summary>
public sealed class Wall : Area2D
{
    private static readonly Vector2F Size = new Vector2F(20, 400);

    public static Wall Create(string name, Vector2F position)
    {
        return new Wall { Name = name, Position = position, Rect = Rect2F.FromMinSize(Size * -0.5f, Size) };
    }

    public void OnAreaEntered(Area2D area)
    {
        if (area is Ball ball)
        {
            ball.Reset();
        }
    }
}

using System.Collections.Generic;
using Buckminster.Input;
using Buckminster.Scene;

namespace Buckminster.Usergame.Pong;

/// <summary>The game's scene, Godot's pong.tscn: <see cref="Create"/> lays it out, and its <see cref="Ready"/> makes the scene's connections, each area's Entered to its own handler. Children go in the scene's order, which is its draw order and the order same-tick overlaps resolve in, except that the walls follow the ceiling and floor: a ball reaching a corner is bent, then reset, so it respawns heading left.</summary>
public sealed class PongScene : Node2D
{
    /// <summary>The canvas the scene is laid out on, in canvas pixels; y grows downward.</summary>
    public static readonly Vector2F FieldSize = new Vector2F(640, 400);

    // The images the sprites name, by key, and the content file each is read from.
    public const string PaddleImage = "paddle";
    public const string BallImage = "ball";
    public const string SeparatorImage = "separator";
    public static readonly IReadOnlyList<(string Key, string File)> Images = new[] { (PaddleImage, "paddle.png"), (BallImage, "ball.png"), (SeparatorImage, "separator.png") };

    // The scene's own start positions, fractional as Godot's editor left them.
    public static readonly Vector2F LeftStart = new Vector2F(67.6285f, 192.594f);
    public static readonly Vector2F RightStart = new Vector2F(563.815f, 188.919f);
    public static readonly Vector2F BallStart = new Vector2F(320.5f, 191.124f);

    private static readonly Color BackgroundColor = Color.FromSrgb(36, 39, 42, 255);

    /// <summary>The scene, laid out and not yet in a tree.</summary>
    public static PongScene Create()
    {
        PongScene pong = new PongScene { Name = "Pong" };
        pong.Add(Slot.Children, new ColorRect { Name = "Background", Size = FieldSize, Color = BackgroundColor });
        pong.Add(Slot.Children, Paddle.Create("Left", LeftStart, Color.FromSrgb(0, 255, 255, 255), KeyCode.KeyW, KeyCode.KeyS, 1));
        pong.Add(Slot.Children, Paddle.Create("Right", RightStart, Color.FromSrgb(255, 0, 255, 255), KeyCode.ArrowUp, KeyCode.ArrowDown, -1));
        pong.Add(Slot.Children, Ball.Create(BallStart));
        pong.Add(Slot.Children, new Sprite2D { Name = "Separator", Position = new Vector2F(320, 200), Image = SeparatorImage });
        pong.Add(Slot.Children, CeilingFloor.Create("Ceiling", new Vector2F(320, -10), 1));
        pong.Add(Slot.Children, CeilingFloor.Create("Floor", new Vector2F(320, 410), -1));
        pong.Add(Slot.Children, Wall.Create("LeftWall", new Vector2F(-10, 200)));
        pong.Add(Slot.Children, Wall.Create("RightWall", new Vector2F(650, 200)));
        // pong.tscn's camera sits at the origin with an offset of (320, 200); a Camera2D has no offset, so this one sits there instead.
        pong.Add(Slot.Children, new Camera2D { Name = "Camera2D", Position = FieldSize * 0.5f, Fit = new FitPolicy(FieldSize, FitAspect.Expand, FitScale.Whole) });
        return pong;
    }

    // pong.tscn's [connection] lines: every area's Entered to its own handler. Connections are tree state, so this runs once, as the scene enters its tree; Connect needs both ends in a tree, so a builder can't make them before.
    protected override void Ready()
    {
        foreach (Node child in Children(Slot.Children))
        {
            switch (child)
            {
                case Paddle paddle:
                    paddle.Connect(Area2D.Entered, paddle, nameof(Paddle.OnAreaEntered));
                    break;
                case CeilingFloor bounce:
                    bounce.Connect(Area2D.Entered, bounce, nameof(CeilingFloor.OnAreaEntered));
                    break;
                case Wall wall:
                    wall.Connect(Area2D.Entered, wall, nameof(Wall.OnAreaEntered));
                    break;
            }
        }
    }
}

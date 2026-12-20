using System.Collections.Generic;
using Buckminster.Input;
using Buckminster.Scene;

namespace Buckminster.Usergame.Pong;

/// <summary>The game's scene, Godot's pong.tscn, built in code: <see cref="Build"/> makes its nodes, adds them, and connects each area's Entered to its handler, as the .tscn's [connection] lines do. Children go in the scene's order, which is its draw order and the order same-tick overlaps resolve in, except that the walls follow the ceiling and floor: a ball reaching a corner is bent, then reset, so it respawns heading left.</summary>
public static class PongScene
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

    /// <summary>The scene, built and wired, not yet in a tree.</summary>
    public static Node2D Build()
    {
        Node2D pong = new Node2D { Name = "Pong" };
        Paddle left = new Paddle { Name = "Left", Position = LeftStart, Modulate = Color.FromSrgb(0, 255, 255, 255), Up = KeyCode.KeyW, Down = KeyCode.KeyS, BallDirection = 1 };
        Paddle right = new Paddle { Name = "Right", Position = RightStart, Modulate = Color.FromSrgb(255, 0, 255, 255), Up = KeyCode.ArrowUp, Down = KeyCode.ArrowDown, BallDirection = -1 };
        CeilingFloor ceiling = new CeilingFloor { Name = "Ceiling", Position = new Vector2F(320, -10), BounceDirection = 1 };
        CeilingFloor floor = new CeilingFloor { Name = "Floor", Position = new Vector2F(320, 410), BounceDirection = -1 };
        Wall leftWall = new Wall { Name = "LeftWall", Position = new Vector2F(-10, 200) };
        Wall rightWall = new Wall { Name = "RightWall", Position = new Vector2F(650, 200) };
        pong.Add(Slot.Children, new ColorRect { Name = "Background", Size = FieldSize, Color = BackgroundColor });
        pong.Add(Slot.Children, left);
        pong.Add(Slot.Children, right);
        pong.Add(Slot.Children, new Ball { Name = "Ball", Position = BallStart });
        pong.Add(Slot.Children, new Sprite2D { Name = "Separator", Position = new Vector2F(320, 200), Image = SeparatorImage });
        pong.Add(Slot.Children, ceiling);
        pong.Add(Slot.Children, floor);
        pong.Add(Slot.Children, leftWall);
        pong.Add(Slot.Children, rightWall);
        // pong.tscn's camera sits at the origin with an offset of (320, 200); a Camera2D has no offset, so this one sits there instead.
        pong.Add(Slot.Children, new Camera2D { Name = "Camera2D", Position = FieldSize * 0.5f, Fit = new FitPolicy(FieldSize, FitAspect.Expand, FitScale.Whole) });
        left.Connect(Area2D.Entered, left, nameof(Paddle.OnAreaEntered));
        right.Connect(Area2D.Entered, right, nameof(Paddle.OnAreaEntered));
        leftWall.Connect(Area2D.Entered, leftWall, nameof(Wall.OnAreaEntered));
        rightWall.Connect(Area2D.Entered, rightWall, nameof(Wall.OnAreaEntered));
        ceiling.Connect(Area2D.Entered, ceiling, nameof(CeilingFloor.OnAreaEntered));
        floor.Connect(Area2D.Entered, floor, nameof(CeilingFloor.OnAreaEntered));
        return pong;
    }
}

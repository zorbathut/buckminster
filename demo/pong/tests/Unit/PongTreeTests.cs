using System;
using System.Linq;
using Buckminster.Input;
using Buckminster.Scene;
using Buckminster.Usergame.Pong;
using NUnit.Framework;

namespace Buckminster.Tests;

// The game as its scene tree, ticked directly with input frames: the rules of Godot's four scripts, and the tree being sim state.
[TestFixture]
public class PongTreeTests
{
    private const double Step = 1.0 / 60;
    private const ulong Seed = 0x5EED;

    private sealed class Rig
    {
        private readonly InputSampler sampler = new InputSampler();

        public Rig(ulong seed)
        {
            Tree = new SceneTree(new TreeId(1), PongScene.Build(), seed);
        }

        public Rig(SceneTree tree)
        {
            Tree = tree;
        }

        public SceneTree Tree { get; }

        public Paddle Left
        {
            get { return Find<Paddle>(Tree, "Left"); }
        }

        public Paddle Right
        {
            get { return Find<Paddle>(Tree, "Right"); }
        }

        public Ball Ball
        {
            get { return Find<Ball>(Tree, "Ball"); }
        }

        // Holds or releases keys from the next tick on.
        public void Key(KeyCode code, bool pressed)
        {
            sampler.AddKey(new KeyEventData(code, default, pressed, repeat: false, cancelled: false, KeyModifiers.None));
        }

        public void Ticks(int count)
        {
            sampler.EndPump();
            for (int tick = 0; tick < count; tick++)
            {
                Tree.Tick(Step, sampler.NextTick());
            }
        }
    }

    private static T Find<T>(SceneTree tree, string name) where T : Node
    {
        return tree.Root!.Children(Slot.Children).OfType<T>().Single(node => node.Name == name);
    }

    // Sets the ball off from a position of the test's choosing, as dragging it in Godot's editor would.
    private static void Place(Ball ball, Vector2F position, Vector2F direction)
    {
        ball.Position = position;
        ball.Direction = direction;
    }

    [Test]
    public void HeldS_MovesTheLeftPaddleDown_UntilReleased()
    {
        Rig rig = new Rig(Seed);
        rig.Key(KeyCode.KeyS, pressed: true);
        rig.Ticks(30);
        Assert.That(rig.Left.Position.Y, Is.EqualTo(PongScene.LeftStart.Y + 50f).Within(1e-3f));
        Assert.That(rig.Right.Position.Y, Is.EqualTo(PongScene.RightStart.Y));
        rig.Key(KeyCode.KeyS, pressed: false);
        rig.Ticks(30);
        Assert.That(rig.Left.Position.Y, Is.EqualTo(PongScene.LeftStart.Y + 50f).Within(1e-3f));
    }

    [Test]
    public void UpAndDown_DriveTheRightPaddle_AndCancelWhenBothAreHeld()
    {
        Rig rig = new Rig(Seed);
        rig.Key(KeyCode.ArrowUp, pressed: true);
        rig.Ticks(30);
        float moved = rig.Right.Position.Y;
        Assert.That(moved, Is.EqualTo(PongScene.RightStart.Y - 50f).Within(1e-3f));
        rig.Key(KeyCode.ArrowDown, pressed: true);
        rig.Ticks(30);
        Assert.That(rig.Right.Position.Y, Is.EqualTo(moved));
        Assert.That(rig.Left.Position.Y, Is.EqualTo(PongScene.LeftStart.Y));
    }

    [Test]
    public void APaddle_StaysOnTheField()
    {
        Rig rig = new Rig(Seed);
        rig.Key(KeyCode.KeyW, pressed: true);
        rig.Key(KeyCode.ArrowDown, pressed: true);
        rig.Ticks(300);
        Assert.That((rig.Left.Position.Y, rig.Right.Position.Y), Is.EqualTo((Paddle.Top, Paddle.Bottom)));
    }

    [Test]
    public void TheBall_SpeedsUpAsItFlies()
    {
        Rig rig = new Rig(Seed);
        rig.Ticks(60);
        Assert.That(rig.Ball.Speed, Is.EqualTo(Ball.StartSpeed + Ball.Acceleration).Within(1e-9));
        Assert.That(rig.Ball.Position.X, Is.LessThan(PongScene.BallStart.X - 100f));
    }

    // A paddle as its constructor leaves it is a working paddle: no keys, so it stays put, and it sends the ball rightward.
    [Test]
    public void ADefaultPaddle_StaysPut_AndSendsTheBallRight()
    {
        Node2D root = new Node2D();
        Paddle paddle = new Paddle { Position = new Vector2F(100, 100) };
        Ball ball = new Ball { Position = new Vector2F(109, 100) };
        root.Add(Slot.Children, paddle);
        root.Add(Slot.Children, ball);
        paddle.Connect(Area2D.Entered, paddle, nameof(Paddle.OnAreaEntered));
        SceneTree tree = new SceneTree(new TreeId(1), root, Seed);
        InputSampler sampler = new InputSampler();
        sampler.AddKey(new KeyEventData(KeyCode.KeyS, default, true, false, false, KeyModifiers.None));
        sampler.EndPump();
        tree.Tick(Step, sampler.NextTick());
        Assert.That(paddle.Position, Is.EqualTo(new Vector2F(100, 100)));
        Assert.That(ball.Direction.X, Is.GreaterThan(0f));
    }

    [Test]
    public void AWall_ResetsTheBall()
    {
        Rig rig = new Rig(Seed);
        rig.Ticks(60);
        Place(rig.Ball, new Vector2F(5, 100), new Vector2F(-1, 0));
        rig.Ticks(1);
        Assert.That((rig.Ball.Position, rig.Ball.Direction, rig.Ball.Speed), Is.EqualTo((PongScene.BallStart, new Vector2F(-1, 0), Ball.StartSpeed)));
    }

    [Test]
    public void APaddle_SendsTheBallBack_AtARandomSlope()
    {
        Rig rig = new Rig(Seed);
        Place(rig.Ball, rig.Left.Position + new Vector2F(9, 0), new Vector2F(-1, 0));
        rig.Ticks(1);
        Vector2F left = rig.Ball.Direction;
        Assert.That(left.X, Is.GreaterThan(0f));
        Assert.That(left.Length, Is.EqualTo(1f).Within(1e-6f));

        Place(rig.Ball, rig.Right.Position - new Vector2F(9, 0), new Vector2F(1, 0));
        rig.Ticks(1);
        Assert.That(rig.Ball.Direction.X, Is.LessThan(0f));

        Rig other = new Rig(Seed + 1);
        Place(other.Ball, other.Left.Position + new Vector2F(9, 0), new Vector2F(-1, 0));
        other.Ticks(1);
        Assert.That(other.Ball.Direction, Is.Not.EqualTo(left), "another seed drew the same slope");
    }

    // The ceiling bends a ball down once as it enters, not on every tick it stays inside, which would turn it vertical.
    [Test]
    public void TheCeiling_BendsTheBallDown_OnceAsItEnters()
    {
        Rig rig = new Rig(Seed);
        Place(rig.Ball, new Vector2F(320, -10), new Vector2F(-1, 0));
        rig.Ticks(1);
        Vector2F bent = rig.Ball.Direction;
        Assert.That(bent.X, Is.EqualTo(-MathF.Sqrt(0.5f)).Within(1e-6f));
        Assert.That(bent.Y, Is.EqualTo(MathF.Sqrt(0.5f)).Within(1e-6f));
        rig.Ticks(4);
        Assert.That(rig.Ball.Position.Y, Is.LessThan(4f), "the ball left the ceiling");
        Assert.That(rig.Ball.Direction, Is.EqualTo(bent));
    }

    [Test]
    public void TheFloor_BendsTheBallUp()
    {
        Rig rig = new Rig(Seed);
        Place(rig.Ball, new Vector2F(320, 397), new Vector2F(1, 0));
        rig.Ticks(1);
        Assert.That(rig.Ball.Direction.X, Is.EqualTo(MathF.Sqrt(0.5f)).Within(1e-6f));
        Assert.That(rig.Ball.Direction.Y, Is.EqualTo(-MathF.Sqrt(0.5f)).Within(1e-6f));
    }

    // A ball entering a wall and the ceiling on one tick is bent and then reset, so it respawns heading left, not bent off its fresh start.
    [Test]
    public void ABallReachingACorner_RespawnsHeadingLeft()
    {
        Rig rig = new Rig(Seed);
        Place(rig.Ball, new Vector2F(5, 5), new Vector2F(-1, -1).Normalized());
        rig.Ticks(1);
        Assert.That((rig.Ball.Position, rig.Ball.Direction), Is.EqualTo((PongScene.BallStart, new Vector2F(-1, 0))));
    }

    // A rally with paddle bounces and resets, both paddles' keys held part of the way, played by every rig in lockstep.
    private static void Rally(Rig[] rigs, Action<int> afterTick)
    {
        for (int tick = 0; tick < 1200; tick++)
        {
            foreach (Rig rig in rigs)
            {
                if (tick == 200 || tick == 260)
                {
                    rig.Key(KeyCode.KeyS, pressed: tick == 200);
                    rig.Key(KeyCode.ArrowUp, pressed: tick == 200);
                }
                rig.Ticks(1);
            }
            afterTick(tick);
        }
    }

    // A clone, taken before any bounce or reset, plays the same rally: everything the rules read is tree state, the random stream and the ball's start included.
    [Test]
    public void AClone_PlaysTheSameRally()
    {
        Rig rig = new Rig(Seed);
        rig.Ticks(1);
        Rig clone = new Rig(rig.Tree.Clone());
        bool bounced = false;
        bool reset = false;
        double lastSpeed = rig.Ball.Speed;
        Rally(new[] { rig, clone }, tick =>
        {
            bounced |= rig.Ball.Direction.X > 0;
            reset |= rig.Ball.Speed < lastSpeed;
            lastSpeed = rig.Ball.Speed;
            Assert.That(clone.Tree.Checksum(), Is.EqualTo(rig.Tree.Checksum()), $"tick {tick}");
        });
        Assert.That((bounced, reset), Is.EqualTo((true, true)), "the rally never bounced off a paddle and reset");
    }

    [Test]
    public void TheSameSeed_PlaysTheSameRally_AndAnotherDoesNot()
    {
        Rig a = new Rig(Seed);
        Rig b = new Rig(Seed);
        Rig c = new Rig(Seed + 1);
        Rally(new[] { a, b, c }, tick => { });
        Assert.That(b.Tree.Checksum(), Is.EqualTo(a.Tree.Checksum()));
        Assert.That(c.Tree.Checksum(), Is.Not.EqualTo(a.Tree.Checksum()));
    }

    // A tree written mid-rally reads back equal and plays on equal.
    [Test]
    public void AWrittenTree_ReadsBackAndPlaysOn()
    {
        Rig a = new Rig(Seed);
        Rig b = new Rig(Seed);
        a.Ticks(400);
        b.Ticks(400);
        SceneTree read = SceneTree.Read(a.Tree.Write());
        Assert.That(read.Checksum(), Is.EqualTo(a.Tree.Checksum()));
        for (int tick = 0; tick < 800; tick++)
        {
            b.Ticks(1);
            read.Tick(Step, InputFrame.Empty);
        }
        Assert.That(read.Checksum(), Is.EqualTo(b.Tree.Checksum()));
    }
}

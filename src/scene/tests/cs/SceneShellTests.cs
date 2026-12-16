using System;
using System.Linq;
using System.Text;
using Buckminster.Input;
using Buckminster.Scene;
using NUnit.Framework;

namespace Buckminster.Tests.SceneT;

// What sim code reads its input from, and the lockout it runs under.
[TestFixture]
public class SceneInputTests
{
    private static InputFrame SpacePressed()
    {
        InputSampler sampler = new InputSampler();
        sampler.AddKey(new KeyEventData(KeyCode.Space, new Rune(' '), true, false, false, default));
        sampler.EndPump();
        return sampler.NextTick();
    }

    [Test]
    public void Input_IsTheTicksFrame_InTickAndInTheDrain_UnderTheLockout()
    {
        InputReader reader = new InputReader();
        SceneTree tree = new SceneTree(Trees.Fresh(), reader);
        tree.Tick(0, SpacePressed());
        tree.Tick(0, InputFrame.Empty);
        Assert.That(reader.Seen, Is.EqualTo(new[]
        {
            "tick pressed=True held=True locked=True",
            "ping pressed=True locked=True",
            "tick pressed=False held=False locked=True",
            "ping pressed=False locked=True",
        }));
        Assert.That(SimLockout.IsHeld, Is.False);
    }

    [Test]
    public void Input_OutsideATick_Throws()
    {
        Assert.That(() => new SceneTree(Trees.Fresh(), new InputReader { ReadInReady = true }), Throws.InvalidOperationException.With.Message.Contains("outside a tick"));
        Assert.That(SimLockout.IsHeld, Is.False);
    }
}

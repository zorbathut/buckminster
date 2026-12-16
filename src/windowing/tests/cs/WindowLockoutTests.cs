using Buckminster.Input;
using Buckminster.Os;
using NUnit.Framework;

namespace Buckminster.Tests;

// The live-input queries refuse from sim code, which reads its tick's input frame instead.
[TestFixture]
public class WindowLockoutTests
{
    [Test]
    public void HeldQueries_RefuseUnderTheSimLockout_AndAnswerOutsideIt()
    {
        WindowingHarness harness = new WindowingHarness();
        using EngineScope scope = harness.Boot();
        Window window = harness.ModuleWindow.CreateWindow("w", 100, 100, WindowSizeUnit.Physical);
        using (SimLockout.Enter())
        {
            Assert.That(() => window.IsKeyHeld(KeyCode.KeyW), Throws.InvalidOperationException.With.Message.Contains("Node.Input"));
            Assert.That(() => window.IsMouseButtonHeld(MouseButton.Left), Throws.InvalidOperationException.With.Message.Contains("Node.Input"));
        }
        Assert.That(window.IsKeyHeld(KeyCode.KeyW), Is.False);
    }
}

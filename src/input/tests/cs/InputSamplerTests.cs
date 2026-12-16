using Buckminster.Input;
using NUnit.Framework;

namespace Buckminster.Tests;

// The sim's raw input: what each tick's frame holds, given the events that arrived and the pumps and ticks between them.
[TestFixture]
public class InputSamplerTests
{
    private static KeyEventData Key(KeyCode code, bool pressed, bool repeat = false, bool cancelled = false)
    {
        return new KeyEventData(code, default, pressed, repeat, cancelled, KeyModifiers.None);
    }

    private static MouseButtonEventData Button(MouseButton button, bool pressed)
    {
        return new MouseButtonEventData(button, pressed, false, new Vector2F(3, 4), KeyModifiers.None);
    }

    [Test]
    public void AHeldKey_IsHeldEveryTick_AndPressedOnTheFirstOnly()
    {
        InputSampler sampler = new InputSampler();
        sampler.AddKey(Key(KeyCode.KeyW, true));
        sampler.EndPump();
        InputFrame first = sampler.NextTick();
        InputFrame second = sampler.NextTick();
        sampler.EndPump();
        InputFrame third = sampler.NextTick();
        Assert.That((first.IsKeyHeld(KeyCode.KeyW), first.IsKeyPressed(KeyCode.KeyW)), Is.EqualTo((true, true)));
        Assert.That((second.IsKeyHeld(KeyCode.KeyW), second.IsKeyPressed(KeyCode.KeyW)), Is.EqualTo((true, false)));
        Assert.That((third.IsKeyHeld(KeyCode.KeyW), third.IsKeyPressed(KeyCode.KeyW)), Is.EqualTo((true, false)));
    }

    [Test]
    public void Edges_CarryAcrossAPumpWithNoTick()
    {
        InputSampler sampler = new InputSampler();
        sampler.AddKey(Key(KeyCode.KeyW, true));
        sampler.AddMouseButton(Button(MouseButton.Left, true));
        sampler.EndPump();
        sampler.AddKey(Key(KeyCode.KeyW, false));
        sampler.AddMouseWheel(new MouseWheelEventData(new Vector2F(0, 1), new Vector2F(5, 6), KeyModifiers.None));
        sampler.EndPump();
        InputFrame frame = sampler.NextTick();
        Assert.That((frame.IsKeyPressed(KeyCode.KeyW), frame.IsKeyReleased(KeyCode.KeyW), frame.IsKeyHeld(KeyCode.KeyW)), Is.EqualTo((true, true, false)));
        Assert.That((frame.IsMouseButtonPressed(MouseButton.Left), frame.IsMouseButtonHeld(MouseButton.Left)), Is.EqualTo((true, true)));
        Assert.That((frame.Wheel, frame.Pointer), Is.EqualTo((new Vector2F(0, 1), (Vector2F?)new Vector2F(5, 6))));
        InputFrame next = sampler.NextTick();
        Assert.That((next.IsKeyPressed(KeyCode.KeyW), next.IsKeyReleased(KeyCode.KeyW), next.Wheel), Is.EqualTo((false, false, Vector2F.Zero)));
    }

    [Test]
    public void ATapWithinOnePump_IsPressedAndReleased()
    {
        InputSampler sampler = new InputSampler();
        sampler.AddKey(Key(KeyCode.Space, true));
        sampler.AddKey(Key(KeyCode.Space, false));
        sampler.EndPump();
        InputFrame frame = sampler.NextTick();
        Assert.That((frame.IsKeyPressed(KeyCode.Space), frame.IsKeyReleased(KeyCode.Space), frame.IsKeyHeld(KeyCode.Space)), Is.EqualTo((true, true, false)));
    }

    [Test]
    public void EventsAfterThePump_WaitForTheNextPump()
    {
        InputSampler sampler = new InputSampler();
        sampler.EndPump();
        sampler.AddKey(Key(KeyCode.KeyA, true));
        Assert.That(sampler.NextTick().IsKeyHeld(KeyCode.KeyA), Is.False);
        sampler.EndPump();
        Assert.That(sampler.NextTick().IsKeyPressed(KeyCode.KeyA), Is.True);
    }

    [Test]
    public void RepeatsAndUnidentifiedKeys_ChangeNothing()
    {
        InputSampler sampler = new InputSampler();
        sampler.AddKey(Key(KeyCode.KeyA, true, repeat: true));
        sampler.AddKey(Key(KeyCode.Unidentified, true));
        sampler.EndPump();
        Assert.That(sampler.NextTick(), Is.EqualTo(InputFrame.Empty));
    }

    [Test]
    public void ThePointer_IsGoneOnceItLeaves_AndTheViewFollowsTheWindow()
    {
        InputSampler sampler = new InputSampler();
        sampler.SetView(640, 360);
        sampler.AddMouseMove(new MouseMoveEventData(new Vector2F(1, 2), KeyModifiers.None));
        sampler.EndPump();
        InputFrame inside = sampler.NextTick();
        sampler.SetMouseInside(false);
        sampler.EndPump();
        Assert.That((inside.Pointer, inside.View), Is.EqualTo(((Vector2F?)new Vector2F(1, 2), new Vector2I(640, 360))));
        Assert.That(sampler.NextTick().Pointer, Is.Null);
    }

    [Test]
    public void Frames_CompareByValue()
    {
        InputSampler one = new InputSampler();
        InputSampler two = new InputSampler();
        // The same keys, arriving in another order.
        one.AddKey(Key(KeyCode.KeyA, true));
        one.AddKey(Key(KeyCode.KeyB, true));
        two.AddKey(Key(KeyCode.KeyB, true));
        two.AddKey(Key(KeyCode.KeyA, true));
        one.EndPump();
        two.EndPump();
        InputFrame a = one.NextTick();
        InputFrame b = two.NextTick();
        Assert.That(a, Is.EqualTo(b));
        Assert.That(a.GetHashCode(), Is.EqualTo(b.GetHashCode()));
        Assert.That(a, Is.Not.EqualTo(one.NextTick()));
    }

    [Test]
    public void AFrame_RefusesKeysAndButtonsItCantAnswerFor()
    {
        Assert.That(() => InputFrame.Empty.IsKeyHeld(KeyCode.Unidentified), Throws.TypeOf<System.ArgumentOutOfRangeException>());
        Assert.That(() => InputFrame.Empty.IsMouseButtonPressed(MouseButton.Unidentified), Throws.TypeOf<System.ArgumentOutOfRangeException>());
    }
}

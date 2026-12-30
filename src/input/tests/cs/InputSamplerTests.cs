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
    public void DroppedEdges_AreNeverSeen_AndWhatIsHeldStays()
    {
        InputSampler sampler = new InputSampler();
        sampler.AddKey(new KeyEventData(KeyCode.Space, default, true, false, false, KeyModifiers.None));
        sampler.AddMouseButton(new MouseButtonEventData(MouseButton.Left, true, false, new Vector2F(1, 2), KeyModifiers.None));
        sampler.EndPump();
        sampler.AddMouseButton(new MouseButtonEventData(MouseButton.Left, false, false, new Vector2F(1, 2), KeyModifiers.None));
        sampler.DropEdges();
        sampler.EndPump();
        InputFrame frame = sampler.NextTick();
        Assert.That((frame.IsKeyPressed(KeyCode.Space), frame.IsKeyHeld(KeyCode.Space)), Is.EqualTo((false, true)));
        Assert.That((frame.IsMouseButtonPressed(MouseButton.Left), frame.IsMouseButtonReleased(MouseButton.Left), frame.IsMouseButtonHeld(MouseButton.Left)), Is.EqualTo((false, false, false)));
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

    private static TouchEventData Touch(uint contact, TouchPhase phase, float x, bool cancelled = false)
    {
        return new TouchEventData(contact, phase, cancelled, new Vector2F(x, 1));
    }

    [Test]
    public void Touches_AreThereWhileDown_AndOnceMoreAsTheyLift()
    {
        InputSampler sampler = new InputSampler();
        sampler.AddTouch(Touch(2, TouchPhase.Down, 20));
        sampler.AddTouch(Touch(3, TouchPhase.Down, 30));
        sampler.EndPump();
        Assert.That(sampler.NextTick().Touches, Is.EqualTo(new[] { new TouchContact(2, new Vector2F(20, 1), true, false, false), new TouchContact(3, new Vector2F(30, 1), true, false, false) }));
        sampler.AddTouch(Touch(3, TouchPhase.Move, 35));
        sampler.AddTouch(Touch(2, TouchPhase.Up, 25, cancelled: true));
        sampler.EndPump();
        Assert.That(sampler.NextTick().Touches, Is.EqualTo(new[] { new TouchContact(2, new Vector2F(25, 1), false, true, true), new TouchContact(3, new Vector2F(35, 1), false, false, false) }));
        InputFrame after = sampler.NextTick();
        Assert.That(after.Touches, Is.EqualTo(new[] { new TouchContact(3, new Vector2F(35, 1), false, false, false) }));
        Assert.That((after.Pointer, after.IsMouseButtonHeld(MouseButton.Left)), Is.EqualTo(((Vector2F?)null, false)), "touch is no mouse");
    }

    [Test]
    public void ATouchTap_IsNotLost_WithinAPumpOrAcrossOneWithNoTick()
    {
        InputSampler sampler = new InputSampler();
        sampler.AddTouch(Touch(1, TouchPhase.Down, 10));
        sampler.AddTouch(Touch(1, TouchPhase.Up, 11));
        sampler.AddTouch(Touch(2, TouchPhase.Down, 20));
        sampler.EndPump();
        sampler.AddTouch(Touch(2, TouchPhase.Up, 21));
        sampler.EndPump();
        Assert.That(sampler.NextTick().Touches, Is.EqualTo(new[] { new TouchContact(1, new Vector2F(11, 1), true, true, false), new TouchContact(2, new Vector2F(21, 1), true, true, false) }));
        Assert.That(sampler.NextTick().Touches, Is.Empty);
    }

    [Test]
    public void FramesDifferByTheirTouches()
    {
        InputFrame Frame(params TouchEventData[] touches)
        {
            InputSampler sampler = new InputSampler();
            foreach (TouchEventData touch in touches)
            {
                sampler.AddTouch(touch);
            }
            sampler.EndPump();
            return sampler.NextTick();
        }
        InputFrame one = Frame(Touch(1, TouchPhase.Down, 10));
        Assert.That(one, Is.EqualTo(Frame(Touch(1, TouchPhase.Down, 10))));
        Assert.That(one.GetHashCode(), Is.EqualTo(Frame(Touch(1, TouchPhase.Down, 10)).GetHashCode()));
        Assert.That(one, Is.Not.EqualTo(Frame(Touch(1, TouchPhase.Down, 11))));
        Assert.That(one, Is.Not.EqualTo(InputFrame.Empty));
    }

    [Test]
    public void TheSafeArea_IsAsOfThePump_AndTellsFramesApart()
    {
        InputSampler sampler = new InputSampler();
        sampler.EndPump();
        InputFrame none = sampler.NextTick();
        sampler.SetSafeArea(new Insets(0, 90, 0, 40));
        Assert.That(sampler.NextTick(), Is.EqualTo(none));
        sampler.EndPump();
        InputFrame notched = sampler.NextTick();
        Assert.That(notched.SafeArea, Is.EqualTo(new Insets(0, 90, 0, 40)));
        Assert.That(notched, Is.Not.EqualTo(none));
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

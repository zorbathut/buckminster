using System.Text;
using Buckminster.Input;
using NUnit.Framework;

namespace Buckminster.Tests;

[TestFixture]
public class KeyEventDataTests
{
    private static KeyEventData Key(KeyCode code, char character)
    {
        return new KeyEventData(code, new Rune(character), pressed: true, repeat: false, cancelled: false, KeyModifiers.Control);
    }

    [Test]
    public void ShortcutCode_FollowsTheLetterOnALatinLayout()
    {
        // AZERTY types Z where a US layout has W.
        Assert.That(Key(KeyCode.KeyW, 'z').ShortcutCode, Is.EqualTo(KeyCode.KeyZ));
        Assert.That(Key(KeyCode.KeyQ, 'A').ShortcutCode, Is.EqualTo(KeyCode.KeyA));
        Assert.That(Key(KeyCode.Digit1, '7').ShortcutCode, Is.EqualTo(KeyCode.Digit7));
    }

    [Test]
    public void ShortcutCode_FallsBackToThePhysicalKeyWithoutALatinCharacter()
    {
        Assert.That(Key(KeyCode.KeyZ, 'я').ShortcutCode, Is.EqualTo(KeyCode.KeyZ));
        Assert.That(new KeyEventData(KeyCode.Enter, default, pressed: true, repeat: false, cancelled: false, KeyModifiers.None).ShortcutCode, Is.EqualTo(KeyCode.Enter));
    }

    // ShortcutCode counts from KeyA and Digit0, which holds only while the generated vocabulary keeps them in order.
    [Test]
    public void LettersAndDigitsAreContiguousInKeyCode()
    {
        for (int i = 0; i < 26; i++)
        {
            Assert.That(((KeyCode)((uint)KeyCode.KeyA + (uint)i)).ToString(), Is.EqualTo($"Key{(char)('A' + i)}"));
        }
        for (int i = 0; i < 10; i++)
        {
            Assert.That(((KeyCode)((uint)KeyCode.Digit0 + (uint)i)).ToString(), Is.EqualTo($"Digit{i}"));
        }
    }

    // The same cases as buckminster_input::modifiers' is_command test, so the two copies of the rule agree.
    [TestCase(KeyModifiers.None, false)]
    [TestCase(KeyModifiers.Shift, false)]
    [TestCase(KeyModifiers.Control, true)]
    [TestCase(KeyModifiers.Control | KeyModifiers.Shift, true)]
    [TestCase(KeyModifiers.Control | KeyModifiers.Alt, false)]
    [TestCase(KeyModifiers.Alt, false)]
    [TestCase(KeyModifiers.Meta, true)]
    [TestCase(KeyModifiers.Meta | KeyModifiers.Alt, true)]
    public void IsCommand_IsControlWithoutAlt_OrMeta(KeyModifiers modifiers, bool command)
    {
        Assert.That(new KeyEventData(KeyCode.KeyZ, new Rune('z'), pressed: true, repeat: false, cancelled: false, modifiers).IsCommand, Is.EqualTo(command));
    }
}

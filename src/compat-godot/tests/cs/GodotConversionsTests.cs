using System;
using Buckminster.Compat;
using NUnit.Framework;

namespace Buckminster.Tests.CompatGodotT;

// Inside the namespace, so Godot's types win over Buckminster's same-named ones here; Buckminster's are spelled out.
using Godot;

[TestFixture]
public class GodotConversionsTests
{
    [Test]
    public void Vectors_RoundTripExactly()
    {
        Vector2 vector2 = new Vector2(1.5f, -0.1f);
        Assert.That(vector2.ToBuckminster(), Is.EqualTo(new Buckminster.Vector2F(1.5f, -0.1f)));
        Assert.That(vector2.ToBuckminster().ToGodot(), Is.EqualTo(vector2));
        Vector3 vector3 = new Vector3(1e-30f, float.MaxValue, -7f);
        Assert.That(vector3.ToBuckminster(), Is.EqualTo(new Buckminster.Vector3F(1e-30f, float.MaxValue, -7f)));
        Assert.That(vector3.ToBuckminster().ToGodot(), Is.EqualTo(vector3));
        Vector4 vector4 = new Vector4(1, 2, 3, 4);
        Assert.That(vector4.ToBuckminster(), Is.EqualTo(new Buckminster.Vector4F(1, 2, 3, 4)));
        Assert.That(vector4.ToBuckminster().ToGodot(), Is.EqualTo(vector4));
    }

    [Test]
    public void IntegerVectors_RoundTripExactly()
    {
        Vector2I vector2 = new Vector2I(int.MinValue, int.MaxValue);
        Assert.That(vector2.ToBuckminster(), Is.EqualTo(new Buckminster.Vector2I(int.MinValue, int.MaxValue)));
        Assert.That(vector2.ToBuckminster().ToGodot(), Is.EqualTo(vector2));
        Vector3I vector3 = new Vector3I(1, -2, 3);
        Assert.That(vector3.ToBuckminster(), Is.EqualTo(new Buckminster.Vector3I(1, -2, 3)));
        Assert.That(vector3.ToBuckminster().ToGodot(), Is.EqualTo(vector3));
        Vector4I vector4 = new Vector4I(4, 3, -2, 1);
        Assert.That(vector4.ToBuckminster(), Is.EqualTo(new Buckminster.Vector4I(4, 3, -2, 1)));
        Assert.That(vector4.ToBuckminster().ToGodot(), Is.EqualTo(vector4));
    }

    [Test]
    public void Rect2_MinIsThePositionAndMaxTheEnd()
    {
        Rect2 rect = new Rect2(new Vector2(1.5f, -2f), new Vector2(3f, 4.25f));
        Buckminster.Rect2F converted = rect.ToBuckminster();
        Assert.That(converted.Min, Is.EqualTo(new Buckminster.Vector2F(1.5f, -2f)));
        Assert.That(converted.Max, Is.EqualTo(new Buckminster.Vector2F(4.5f, 2.25f)));
        Assert.That(converted.ToGodot(), Is.EqualTo(rect));
    }

    [Test]
    public void Rect2_NegativeSizeIsAnInvertedRect()
    {
        Rect2 rect = new Rect2(new Vector2(4f, 4f), new Vector2(-1f, 2f));
        Buckminster.Rect2F converted = rect.ToBuckminster();
        Assert.That(converted.Min, Is.EqualTo(new Buckminster.Vector2F(4f, 4f)));
        Assert.That(converted.Max, Is.EqualTo(new Buckminster.Vector2F(3f, 6f)));
        Assert.That(converted.ToGodot(), Is.EqualTo(rect));
    }

    [Test]
    public void Rect2I_MinIsThePositionAndMaxTheEnd()
    {
        Rect2I rect = new Rect2I(new Vector2I(-3, 2), new Vector2I(5, 7));
        Buckminster.Rect2I converted = rect.ToBuckminster();
        Assert.That(converted.Min, Is.EqualTo(new Buckminster.Vector2I(-3, 2)));
        Assert.That(converted.Max, Is.EqualTo(new Buckminster.Vector2I(2, 9)));
        Assert.That(converted.ToGodot(), Is.EqualTo(rect));
    }

    [Test]
    public void Rect2I_NegativeSizeIsAnInvertedRect()
    {
        Rect2I rect = new Rect2I(new Vector2I(10, 0), new Vector2I(-4, -1));
        Buckminster.Rect2I converted = rect.ToBuckminster();
        Assert.That(converted.Min, Is.EqualTo(new Buckminster.Vector2I(10, 0)));
        Assert.That(converted.Max, Is.EqualTo(new Buckminster.Vector2I(6, -1)));
        Assert.That(converted.ToGodot(), Is.EqualTo(rect));
    }

    [Test]
    public void ColorFromSrgb_MatchesGeneralsDecodeAtEveryByte()
    {
        for (int value = 0; value < 256; value++)
        {
            float encoded = value / 255f;
            Buckminster.Color converted = new Color(encoded, encoded, encoded, 1f).ToBuckminsterFromSrgb();
            Buckminster.Color expected = Buckminster.Color.FromSrgb((byte)value, (byte)value, (byte)value, 255);
            Assert.That(converted.R, Is.EqualTo(expected.R).Within(1e-6f), $"byte {value}");
            Assert.That(converted.G, Is.EqualTo(converted.R));
            Assert.That(converted.B, Is.EqualTo(converted.R));
        }
    }

    [Test]
    public void ColorFromSrgb_KeepsOverbrightFinite()
    {
        Buckminster.Color converted = new Color(2f, 1.5f, 1f, 1f).ToBuckminsterFromSrgb();
        Assert.That(float.IsFinite(converted.R) && float.IsFinite(converted.G), Is.True);
        Assert.That(converted.R, Is.GreaterThan(converted.G));
        Assert.That(converted.G, Is.GreaterThan(1f));
    }

    [Test]
    public void ColorSrgb_RoundTrips()
    {
        foreach (Color color in new[] { new Color(0.141176f, 0.152941f, 0.164706f, 1f), new Color(0f, 0.5f, 1f, 0.25f), new Color(2f, 0.01f, 1.25f, 1f) })
        {
            Color back = color.ToBuckminsterFromSrgb().ToGodotSrgb();
            Assert.That(back.R, Is.EqualTo(color.R).Within(1e-5f));
            Assert.That(back.G, Is.EqualTo(color.G).Within(1e-5f));
            Assert.That(back.B, Is.EqualTo(color.B).Within(1e-5f));
            Assert.That(back.A, Is.EqualTo(color.A));
        }
    }

    [Test]
    public void ColorSrgb_LeavesAlphaUntouched()
    {
        Assert.That(new Color(0.5f, 0.5f, 0.5f, 0.3f).ToBuckminsterFromSrgb().A, Is.EqualTo(0.3f));
        Assert.That(Buckminster.Color.Linear(0.5f, 0.5f, 0.5f, 0.3f).ToGodotSrgb().A, Is.EqualTo(0.3f));
    }

    [Test]
    public void ColorLinear_CopiesChannels()
    {
        Color color = new Color(0.25f, 3f, -0.5f, 0.75f);
        Assert.That(color.ToBuckminsterFromLinear(), Is.EqualTo(Buckminster.Color.Linear(0.25f, 3f, -0.5f, 0.75f)));
        Assert.That(color.ToBuckminsterFromLinear().ToGodotLinear(), Is.EqualTo(color));
    }

    [Test]
    public void Color_NonFiniteIsRefused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Color(float.NaN, 0f, 0f, 1f).ToBuckminsterFromSrgb());
        Assert.Throws<ArgumentOutOfRangeException>(() => new Color(0f, float.PositiveInfinity, 0f, 1f).ToBuckminsterFromLinear());
    }
}

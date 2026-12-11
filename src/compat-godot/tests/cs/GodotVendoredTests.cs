using System;
using NUnit.Framework;

namespace Buckminster.Tests.CompatGodotT;

// Inside the namespace, so Godot's types win over Buckminster's same-named ones here.
using Godot;

// What compat-godot changed or added around the vendored GodotSharp sources (src/compat-godot/vendor/VERSION.txt); the unpatched upstream maths is Godot's to test.
[TestFixture]
public class GodotVendoredTests
{
    [Test]
    public void ColorToHtml_EncodesLowercaseHex()
    {
        Color color = new Color(1f, 0.5f, 0f, 0.25f);
        Assert.That(color.ToHtml(), Is.EqualTo("ff800040"));
        Assert.That(color.ToHtml(false), Is.EqualTo("ff8000"));
        Assert.That(Color.FromHtml("#ff800040").ToHtml(), Is.EqualTo("ff800040"));
    }

    // The literals are core/math/math_defs.h's enum Side and enum class EulerOrder, in declaration order; the long backing type is what Godot's bindings generator (modules/mono/editor/bindings_generator.cpp) gives every global enum.
    [Test]
    public void GeneratedEnums_MatchGodotsValuesAndBackingType()
    {
        Assert.That(Enum.GetUnderlyingType(typeof(Side)), Is.EqualTo(typeof(long)));
        Assert.That(new[] { (long)Side.Left, (long)Side.Top, (long)Side.Right, (long)Side.Bottom }, Is.EqualTo(new long[] { 0, 1, 2, 3 }));
        Assert.That(Enum.GetValues<Side>(), Has.Length.EqualTo(4));
        Assert.That(Enum.GetUnderlyingType(typeof(EulerOrder)), Is.EqualTo(typeof(long)));
        Assert.That(new[] { (long)EulerOrder.Xyz, (long)EulerOrder.Xzy, (long)EulerOrder.Yxz, (long)EulerOrder.Yzx, (long)EulerOrder.Zxy, (long)EulerOrder.Zyx }, Is.EqualTo(new long[] { 0, 1, 2, 3, 4, 5 }));
        Assert.That(Enum.GetValues<EulerOrder>(), Has.Length.EqualTo(6));
    }

    [Test]
    public void RealT_IsFloat()
    {
        Assert.That(typeof(Vector2).GetField(nameof(Vector2.X))!.FieldType, Is.EqualTo(typeof(float)));
    }
}

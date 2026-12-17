using System;
using NUnit.Framework;

namespace Buckminster.Tests;

// The generated arithmetic (tools/lib/vectorgen.py), on the 4-component members so the emitter's last component is exercised, with 3-component spot checks.
[TestFixture]
public class VectorTests
{
    [Test]
    public void Constants_AreEveryComponentOrOneAxis()
    {
        Assert.That(Vector4F.Zero, Is.EqualTo(new Vector4F(0, 0, 0, 0)));
        Assert.That(Vector4D.One, Is.EqualTo(new Vector4D(1, 1, 1, 1)));
        Assert.That(Vector4I.UnitZ, Is.EqualTo(new Vector4I(0, 0, 1, 0)));
        Assert.That(Vector4U.UnitW, Is.EqualTo(new Vector4U(0, 0, 0, 1)));
        Assert.That(Vector3F.UnitX, Is.EqualTo(new Vector3F(1, 0, 0)));
    }

    [Test]
    public void Float_OperatorsAreComponentwise()
    {
        Vector4F a = new Vector4F(1, 2, 3, 4);
        Vector4F b = new Vector4F(8, 6, 4, 2);
        Assert.That(a + b, Is.EqualTo(new Vector4F(9, 8, 7, 6)));
        Assert.That(a - b, Is.EqualTo(new Vector4F(-7, -4, -1, 2)));
        Assert.That(a * b, Is.EqualTo(new Vector4F(8, 12, 12, 8)));
        Assert.That(b / a, Is.EqualTo(new Vector4F(8, 3, 4f / 3f, 0.5f)));
        Assert.That(a * 2, Is.EqualTo(new Vector4F(2, 4, 6, 8)));
        Assert.That(3 * a, Is.EqualTo(new Vector4F(3, 6, 9, 12)));
        Assert.That(b / 2, Is.EqualTo(new Vector4F(4, 3, 2, 1)));
        Assert.That(-a, Is.EqualTo(new Vector4F(-1, -2, -3, -4)));
    }

    [Test]
    public void Double_OperatorsAreComponentwise()
    {
        Vector4D a = new Vector4D(1, 2, 3, 4);
        Vector4D b = new Vector4D(0.5, 0.25, 2, 8);
        Assert.That(a + b, Is.EqualTo(new Vector4D(1.5, 2.25, 5, 12)));
        Assert.That(a - b, Is.EqualTo(new Vector4D(0.5, 1.75, 1, -4)));
        Assert.That(a * b, Is.EqualTo(new Vector4D(0.5, 0.5, 6, 32)));
        Assert.That(a / b, Is.EqualTo(new Vector4D(2, 8, 1.5, 0.5)));
        Assert.That(-b * 2, Is.EqualTo(new Vector4D(-1, -0.5, -4, -16)));
        Assert.That(new Vector3D(1, 0, -1) / 0, Is.EqualTo(new Vector3D(double.PositiveInfinity, double.NaN, double.NegativeInfinity)));
    }

    [Test]
    public void Signed_OperatorsWrapAndTruncate()
    {
        Vector4I a = new Vector4I(7, -7, int.MaxValue, int.MinValue);
        Assert.That(a / 2, Is.EqualTo(new Vector4I(3, -3, int.MaxValue / 2, int.MinValue / 2)));
        Assert.That(a + Vector4I.One, Is.EqualTo(new Vector4I(8, -6, int.MinValue, int.MinValue + 1)));
        Assert.That(a * new Vector4I(1, 1, 2, 1), Is.EqualTo(new Vector4I(7, -7, -2, int.MinValue)));
        Assert.That(-a, Is.EqualTo(new Vector4I(-7, 7, -int.MaxValue, int.MinValue)));
        Assert.That(a - new Vector4I(0, 0, 0, 1), Is.EqualTo(new Vector4I(7, -7, int.MaxValue, int.MaxValue)));
        Assert.That(new Vector4I(9, -9, 1, 0) / new Vector4I(4, 4, 2, 1), Is.EqualTo(new Vector4I(2, -2, 0, 0)));
        Assert.Throws<DivideByZeroException>(() => { _ = a / Vector4I.Zero; });
        Assert.Throws<OverflowException>(() => { _ = a / -1; });
    }

    [Test]
    public void Unsigned_OperatorsWrapAndTruncate()
    {
        Vector4U a = new Vector4U(1, 2, 3, uint.MaxValue);
        Assert.That(a - new Vector4U(2, 2, 0, 0), Is.EqualTo(new Vector4U(uint.MaxValue, 0, 3, uint.MaxValue)));
        Assert.That(a + Vector4U.One, Is.EqualTo(new Vector4U(2, 3, 4, 0)));
        Assert.That(2 * a, Is.EqualTo(new Vector4U(2, 4, 6, uint.MaxValue - 1)));
        Assert.That(a / 2, Is.EqualTo(new Vector4U(0, 1, 1, uint.MaxValue / 2)));
        Assert.That(new Vector3U(7, 8, 9) * new Vector3U(1, 2, 3), Is.EqualTo(new Vector3U(7, 16, 27)));
    }

    [Test]
    public void MinMax_AreComponentwise()
    {
        Assert.That(Vector4F.Min(new Vector4F(1, 5, -2, 0), new Vector4F(3, 4, -1, 0)), Is.EqualTo(new Vector4F(1, 4, -2, 0)));
        Assert.That(Vector4D.Max(new Vector4D(1, 5, -2, 0), new Vector4D(3, 4, -1, 0)), Is.EqualTo(new Vector4D(3, 5, -1, 0)));
        Assert.That(Vector4I.Min(new Vector4I(1, 5, -2, 9), new Vector4I(3, 4, -1, 8)), Is.EqualTo(new Vector4I(1, 4, -2, 8)));
        Assert.That(Vector4U.Max(new Vector4U(1, 5, 2, 9), new Vector4U(3, 4, 1, 8)), Is.EqualTo(new Vector4U(3, 5, 2, 9)));
    }

    [Test]
    public void Length_IsEuclidean()
    {
        Assert.That(new Vector4F(1, 2, 2, 4).Length, Is.EqualTo(5f));
        Assert.That(new Vector4D(-2, 4, -4, 0).Length, Is.EqualTo(6.0));
        Assert.That(new Vector2F(3, -4).Length, Is.EqualTo(5f));
        Assert.That(Vector3D.Zero.Length, Is.EqualTo(0.0));
    }

    [Test]
    public void Normalized_HasLengthOne_AndKeepsDirection()
    {
        Assert.That(new Vector4F(0, 0, -3, 4).Normalized(), Is.EqualTo(new Vector4F(0, 0, -0.6f, 0.8f)));
        Assert.That(new Vector2D(0, -7).Normalized(), Is.EqualTo(new Vector2D(0, -1)));
        Vector2F diagonal = new Vector2F(1, 1).Normalized();
        Assert.That(diagonal.X, Is.EqualTo(diagonal.Y));
        Assert.That(diagonal.Length, Is.EqualTo(1f).Within(1e-6f));
    }

    [Test]
    public void Normalized_RefusesAVectorWithNoDirection()
    {
        Assert.Throws<InvalidOperationException>(() => Vector4F.Zero.Normalized());
        Assert.Throws<InvalidOperationException>(() => new Vector2D(double.NaN, 1).Normalized());
        Assert.Throws<InvalidOperationException>(() => new Vector3F(float.PositiveInfinity, 0, 0).Normalized());
    }

    [Test]
    public void Rect_FromMinSize_RoundTripsSize()
    {
        Rect3F f = Rect3F.FromMinSize(new Vector3F(1, 2, 3), new Vector3F(4, 5, 6));
        Assert.That(f.Max, Is.EqualTo(new Vector3F(5, 7, 9)));
        Assert.That(f.Size, Is.EqualTo(new Vector3F(4, 5, 6)));
        Assert.That(Rect3D.FromMinSize(new Vector3D(-1, 0, 1), new Vector3D(2, 2, 2)).Size, Is.EqualTo(new Vector3D(2, 2, 2)));
        Assert.That(Rect3I.FromMinSize(new Vector3I(-4, 0, 4), new Vector3I(1, 2, 3)).Max, Is.EqualTo(new Vector3I(-3, 2, 7)));
        Assert.That(Rect3U.FromMinSize(new Vector3U(1, 2, 3), new Vector3U(4, 5, 6)).Size, Is.EqualTo(new Vector3U(4, 5, 6)));
        Assert.That(Rect2F.FromMinSize(new Vector2F(3, 4), new Vector2F(-1, 2)).Size, Is.EqualTo(new Vector2F(-1, 2)));
    }
}

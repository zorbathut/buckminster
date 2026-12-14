using System;
using NUnit.Framework;

namespace Buckminster.Tests;

[TestFixture]
public class Transform2FTests
{
    [Test]
    public void FromParts_ScalesThenRotatesThenTranslates()
    {
        Transform2F transform = Transform2F.FromParts(new Vector2F(10, 0), MathF.PI / 2, new Vector2F(2, 3));
        // (1,1) scales to (2,3), rotates a quarter turn to (-3,2) and moves to (7,2).
        Vector2F point = transform.Apply(new Vector2F(1, 1));
        Assert.That(point.X, Is.EqualTo(7).Within(1e-4));
        Assert.That(point.Y, Is.EqualTo(2).Within(1e-4));
    }

    [Test]
    public void Multiply_AppliesTheInnerTransformFirst()
    {
        Transform2F outer = Transform2F.FromParts(new Vector2F(5, 5), 0.3f, new Vector2F(2, 2));
        Transform2F inner = Transform2F.FromParts(new Vector2F(-1, 4), -1.1f, new Vector2F(0.5f, 3));
        Vector2F point = new Vector2F(2, -7);
        Vector2F composed = (outer * inner).Apply(point);
        Vector2F stepwise = outer.Apply(inner.Apply(point));
        Assert.That(composed.X, Is.EqualTo(stepwise.X).Within(1e-4));
        Assert.That(composed.Y, Is.EqualTo(stepwise.Y).Within(1e-4));
        Assert.That(Transform2F.Identity * inner, Is.EqualTo(inner));
    }
}

using System;
using Buckminster.Ui;
using NUnit.Framework;

namespace Buckminster.Tests;

[TestFixture]
public class UiDistributionTests
{
    private static float[] Run(float available, params DistributionItem[] items)
    {
        float[] sizes = new float[items.Length];
        Distribution.Distribute(items, available, sizes);
        return sizes;
    }

    private static DistributionItem Item(float min, float natural, float grow = 0, float max = float.PositiveInfinity)
    {
        return new DistributionItem(min, natural, max, grow);
    }

    [Test]
    public void BelowNatural_FillsSmallestGapsFirst()
    {
        // Gaps 10 and 100 with 40 spare: the small gap fills, the rest goes to the big one.
        float[] sizes = Run(40, Item(0, 10), Item(0, 100));
        Assert.That(sizes, Is.EqualTo(new[] { 10f, 30f }));
    }

    [Test]
    public void BelowNatural_SharesEquallyAmongUnfilledGaps()
    {
        float[] sizes = Run(60, Item(0, 100), Item(0, 100), Item(0, 10));
        Assert.That(sizes, Is.EqualTo(new[] { 25f, 25f, 10f }));
    }

    [Test]
    public void Overflow_KeepsMinimumsAndReportsTheShortfall()
    {
        DistributionItem[] items = { Item(30, 40), Item(50, 60) };
        float[] sizes = new float[2];
        float left = Distribution.Distribute(items, 60, sizes);
        Assert.That(sizes, Is.EqualTo(new[] { 30f, 50f }));
        Assert.That(left, Is.EqualTo(-20f));
    }

    [Test]
    public void AboveNatural_GrowsByWeight()
    {
        float[] sizes = Run(100, Item(0, 10, grow: 1), Item(0, 10, grow: 3), Item(0, 20));
        Assert.That(sizes, Is.EqualTo(new[] { 25f, 55f, 20f }));
    }

    [Test]
    public void AboveNatural_FreezesAtMaxAndRedistributes()
    {
        float[] sizes = Run(100, Item(0, 0, grow: 1, max: 20), Item(0, 0, grow: 1), Item(0, 0, grow: 1, max: 10));
        Assert.That(sizes, Is.EqualTo(new[] { 20f, 70f, 10f }));
    }

    [Test]
    public void AllFrozen_LeavesTheSurplus()
    {
        DistributionItem[] items = { Item(0, 0, grow: 1, max: 10), Item(0, 5) };
        float[] sizes = new float[2];
        float left = Distribution.Distribute(items, 100, sizes);
        Assert.That(sizes, Is.EqualTo(new[] { 10f, 5f }));
        Assert.That(left, Is.EqualTo(85f));
    }

    [Test]
    public void NoGrowers_LeavesTheSurplus()
    {
        DistributionItem[] items = { Item(0, 10), Item(0, 10) };
        float[] sizes = new float[2];
        Assert.That(Distribution.Distribute(items, 50, sizes), Is.EqualTo(30f));
    }

    [Test]
    public void MismatchedSpans_AreRefused()
    {
        DistributionItem[] items = { Item(0, 10) };
        Assert.Throws<ArgumentException>(() => Distribution.Distribute(items, 10, new float[2]));
    }

    // The invariants every container relies on, over random inputs: never below min, never above max, never past natural unless growing, the total uses all the room it can, and one more unit of space moves no item by more than one unit.
    [Test]
    public void RandomInputs_KeepTheInvariants()
    {
        Random rng = new Random(7);
        for (int trial = 0; trial < 500; trial++)
        {
            int count = 1 + (int)((uint)rng.Next() % 6);
            DistributionItem[] items = new DistributionItem[count];
            for (int i = 0; i < count; i++)
            {
                float min = (uint)rng.Next() % 50;
                float natural = min + (uint)rng.Next() % 50;
                float max = (uint)rng.Next() % 3 == 0 ? natural + (uint)rng.Next() % 50 : float.PositiveInfinity;
                float grow = (uint)rng.Next() % 2 == 0 ? 1 + (uint)rng.Next() % 3 : 0;
                items[i] = new DistributionItem(min, natural, max, grow);
            }
            float available = (uint)rng.Next() % 400;
            float[] sizes = new float[count];
            float[] more = new float[count];
            float left = Distribution.Distribute(items, available, sizes);
            Distribution.Distribute(items, available + 1, more);
            float total = 0;
            for (int i = 0; i < count; i++)
            {
                Assert.That(sizes[i], Is.GreaterThanOrEqualTo(items[i].Min - 1e-3f), $"trial {trial}: below min");
                Assert.That(sizes[i], Is.LessThanOrEqualTo(Math.Max(items[i].Min, items[i].Max) + 1e-3f), $"trial {trial}: above max");
                if (items[i].Grow == 0)
                {
                    Assert.That(sizes[i], Is.LessThanOrEqualTo(Math.Max(items[i].Min, items[i].Natural) + 1e-3f), $"trial {trial}: past natural without growing");
                }
                Assert.That(more[i] - sizes[i], Is.InRange(-1e-3f, 1 + 1e-3f), $"trial {trial}: not continuous");
                total += sizes[i];
            }
            Assert.That(total + left, Is.EqualTo(available).Within(1e-2f), $"trial {trial}: space unaccounted for");
        }
    }
}

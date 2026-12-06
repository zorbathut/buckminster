using System;

namespace Buckminster.Ui;

/// <summary>One item competing for space along an axis: its measured minimum and natural sizes, its maximum, and its grow weight (0 for an item that doesn't grow).</summary>
public readonly record struct DistributionItem(float Min, float Natural, float Max, float Grow);

/// <summary>Shares space along an axis between items. Every built-in container uses this one function, in both measure and arrange, so the two agree by construction; custom layouts may use it too.</summary>
public static class Distribution
{
    /// <summary>Writes each item's size into <paramref name="sizes"/> and returns the space left over, which is negative when the items' minimums don't fit.</summary>
    /// <remarks>Every item gets at least its minimum, even when that overflows. Space above the minimums goes first toward natural sizes, smallest shortfall first (water-filling), so as many items as possible reach their natural size and one more unit of space never moves any item by more than one unit. Space beyond every natural size goes to growing items in proportion to their weights; an item that would pass its maximum is frozen there and the rest is shared again.</remarks>
    public static float Distribute(ReadOnlySpan<DistributionItem> items, float available, Span<float> sizes)
    {
        int count = items.Length;
        if (sizes.Length != count)
        {
            throw new ArgumentException($"sizes has {sizes.Length} slots for {count} items.", nameof(sizes));
        }

        // Everyone gets their minimum.
        float remaining = available;
        for (int i = 0; i < count; i++)
        {
            sizes[i] = items[i].Min;
            remaining -= items[i].Min;
        }
        if (remaining <= 0 || count == 0)
        {
            return remaining;
        }

        // Water-fill toward natural sizes, smallest gap first; ties keep item order so the result is stable.
        int[] order = new int[count];
        float[] gaps = new float[count];
        for (int i = 0; i < count; i++)
        {
            order[i] = i;
            gaps[i] = Gap(items[i]);
        }
        Array.Sort(order, (a, b) =>
        {
            int byGap = gaps[a].CompareTo(gaps[b]);
            if (byGap != 0)
            {
                return byGap;
            }
            return a.CompareTo(b);
        });
        int left = count;
        foreach (int index in order)
        {
            float give = Math.Min(gaps[index], remaining / left);
            sizes[index] += give;
            remaining -= give;
            left--;
        }
        if (remaining <= 0)
        {
            return 0;
        }

        // Grow by weight, freezing every item that would pass its maximum and sharing the rest again.
        bool[] frozen = new bool[count];
        while (remaining > 0)
        {
            float totalWeight = 0;
            for (int i = 0; i < count; i++)
            {
                if (!frozen[i] && items[i].Grow > 0 && sizes[i] < items[i].Max)
                {
                    totalWeight += items[i].Grow;
                }
                else
                {
                    frozen[i] = true;
                }
            }
            if (totalWeight <= 0)
            {
                break;
            }
            bool anyFrozen = false;
            float share = remaining / totalWeight;
            for (int i = 0; i < count; i++)
            {
                if (!frozen[i] && sizes[i] + share * items[i].Grow > items[i].Max)
                {
                    remaining -= items[i].Max - sizes[i];
                    sizes[i] = items[i].Max;
                    frozen[i] = true;
                    anyFrozen = true;
                }
            }
            if (!anyFrozen)
            {
                for (int i = 0; i < count; i++)
                {
                    if (!frozen[i])
                    {
                        sizes[i] += share * items[i].Grow;
                    }
                }
                remaining = 0;
            }
        }
        return remaining;
    }

    private static float Gap(DistributionItem item)
    {
        return Math.Max(0, Math.Min(item.Natural, item.Max) - item.Min);
    }
}

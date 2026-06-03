// SPDX-License-Identifier: MIT

namespace ImgSmush.Internal;

/// <summary>
/// Executes variance-weighted median cut and returns one <see cref="ColorBox"/>
/// per palette entry.
/// </summary>
internal static class MedianCut
{
    /// <summary>
    /// Partitions <paramref name="items"/> in-place and returns the resulting
    /// boxes. The caller must not modify <paramref name="items"/> while
    /// iterating the returned list.
    /// </summary>
    /// <param name="items">Histogram entries; reordered in place.</param>
    /// <param name="maxColors">Target palette size, 1..256.</param>
    /// <returns>
    /// List of boxes, length in <c>[1, maxColors]</c>. Order is unspecified.
    /// </returns>
    public static List<ColorBox> Cut(HistItem[] items, int maxColors)
    {
        var boxes = new List<ColorBox>(Math.Max(1, Math.Min(maxColors, 256)));

        // Degenerate input: no histogram entries.
        if (items.Length == 0)
        {
            return boxes;
        }

        var targetColors = Math.Clamp(maxColors, 1, items.Length);

        // §7.1 / §7.2: fewer (or equal) unique colors than the target — each
        // histogram item becomes its own single-item box (centroid == its color).
        if (items.Length <= targetColors)
        {
            for (var i = 0; i < items.Length; i++)
            {
                boxes.Add(ColorBox.Compute(items, i, 1));
            }

            return boxes;
        }

        // Start with one box covering the whole array (§6 step 1).
        boxes.Add(ColorBox.Compute(items, 0, items.Length));

        // Main loop: repeatedly split the highest-priority splittable box until
        // we reach the target color count or run out of splittable boxes (§6).
        while (boxes.Count < targetColors)
        {
            var bestIndex = SelectMaxPriorityBox(boxes);
            if (bestIndex < 0)
            {
                // All remaining boxes are unsplittable (§6 step 4b).
                break;
            }

            var parent = boxes[bestIndex];
            var channel = parent.BestSplitChannel;

            var splitOffset = FindWeightedMedianSplit(
                items, parent.Start, parent.Length, channel, parent.TotalWeight);

            // §5.3: a split that would leave a child empty cannot be emitted;
            // mark the box unsplittable (priority 0) and continue.
            if (splitOffset <= 0 || splitOffset >= parent.Length)
            {
                parent.SplitPriority = 0f;
                boxes[bestIndex] = parent;
                continue;
            }

            // §5.4: recompute statistics for both children from scratch.
            var left = ColorBox.Compute(items, parent.Start, splitOffset);
            var right = ColorBox.Compute(
                items, parent.Start + splitOffset, parent.Length - splitOffset);

            // Replace the parent with the left child in place; append the right.
            boxes[bestIndex] = left;
            boxes.Add(right);
        }

        return boxes;
    }

    /// <summary>
    /// Returns the index of the splittable box with the highest
    /// <see cref="ColorBox.SplitPriority"/>, or <c>-1</c> when none can be split.
    /// </summary>
    private static int SelectMaxPriorityBox(List<ColorBox> boxes)
    {
        var best = -1;
        var bestPriority = 0f;
        for (var i = 0; i < boxes.Count; i++)
        {
            var b = boxes[i];
            if (b.IsSplittable && b.SplitPriority > bestPriority)
            {
                bestPriority = b.SplitPriority;
                best = i;
            }
        }

        return best;
    }

    /// <summary>
    /// Sorts the slice <c>[start, start+length)</c> in place by the chosen
    /// channel, then returns the offset (relative to <paramref name="start"/>)
    /// at which cumulative weight first reaches half of <paramref name="totalWeight"/>.
    /// The returned offset is the exclusive end of the left child.
    /// </summary>
    private static int FindWeightedMedianSplit(
        HistItem[] items, int start, int length, int channel, float totalWeight)
    {
        var slice = items.AsSpan(start, length);

        // Sort the slice by the chosen channel value (ascending). The sort only
        // touches the current box's slice.
        switch (channel)
        {
            case 0:
                slice.Sort(static (a, b) => a.Color.R.CompareTo(b.Color.R));
                break;
            case 1:
                slice.Sort(static (a, b) => a.Color.G.CompareTo(b.Color.G));
                break;
            case 2:
                slice.Sort(static (a, b) => a.Color.B.CompareTo(b.Color.B));
                break;
            default:
                slice.Sort(static (a, b) => a.Color.A.CompareTo(b.Color.A));
                break;
        }

        var half = totalWeight * 0.5f;
        var accumulated = 0f;
        for (var k = 0; k < length - 1; k++)
        {
            accumulated += slice[k].Weight;
            if (accumulated >= half)
            {
                return k + 1; // exclusive end of the left child
            }
        }

        // Degenerate: essentially all weight sits in the final item.
        return length - 1;
    }
}
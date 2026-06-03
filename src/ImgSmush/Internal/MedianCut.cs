// SPDX-License-Identifier: MIT
// Part of ImgSmush - a clean-room, pure-C# image color quantizer with no code
// derived from the GPL libimagequant/imagequant sources; written solely from the
// specs in docs/port-spec. See LICENSE.

namespace ImgSmush.Internal;

/// <summary>
/// Executes variance-weighted median cut and returns one <see cref="ColorBox"/>
/// per palette entry. See Spec 03.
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

        // Degenerate input: no histogram entries (Spec 03 §7 / Group A note 3).
        if (items.Length == 0)
        {
            return boxes;
        }

        int targetColors = Math.Clamp(maxColors, 1, items.Length);

        // §7.1 / §7.2: fewer (or equal) unique colors than the target — each
        // histogram item becomes its own single-item box (centroid == its color).
        if (items.Length <= targetColors)
        {
            for (int i = 0; i < items.Length; i++)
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
            int bestIndex = SelectMaxPriorityBox(boxes);
            if (bestIndex < 0)
            {
                // All remaining boxes are unsplittable (§6 step 4b).
                break;
            }

            ColorBox parent = boxes[bestIndex];
            int channel = parent.BestSplitChannel;

            int splitOffset = FindWeightedMedianSplit(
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
            ColorBox left = ColorBox.Compute(items, parent.Start, splitOffset);
            ColorBox right = ColorBox.Compute(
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
        int best = -1;
        float bestPriority = 0f;
        for (int i = 0; i < boxes.Count; i++)
        {
            ColorBox b = boxes[i];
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
    /// The returned offset is the exclusive end of the left child. See Spec 03 §5.2.
    /// </summary>
    private static int FindWeightedMedianSplit(
        HistItem[] items, int start, int length, int channel, float totalWeight)
    {
        Span<HistItem> slice = items.AsSpan(start, length);

        // Sort the slice by the chosen channel value (ascending). The sort only
        // touches the current box's slice (Spec 03 §5.2).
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

        float half = totalWeight * 0.5f;
        float accumulated = 0f;
        for (int k = 0; k < length - 1; k++)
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

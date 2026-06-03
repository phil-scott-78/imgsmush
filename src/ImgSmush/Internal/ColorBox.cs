// SPDX-License-Identifier: MIT

using System.Numerics;

namespace ImgSmush.Internal;

/// <summary>
/// One bucket in the median-cut tree: a slice <c>[Start, Start+Length)</c> of a
/// shared <see cref="HistItem"/> array. All fields are derived from the slice
/// content via <see cref="Compute(HistItem[], int, int)"/>.
/// </summary>
internal struct ColorBox
{
    /// <summary>Inclusive start index into the shared array.</summary>
    public int Start;

    /// <summary>Number of <see cref="HistItem"/>s in this box.</summary>
    public int Length;

    /// <summary>Weighted mean color (premultiplied linear).</summary>
    public FPixel Centroid;

    /// <summary>Per-channel weighted variance, red.</summary>
    public float WeightedVarR;

    /// <summary>Per-channel weighted variance, green.</summary>
    public float WeightedVarG;

    /// <summary>Per-channel weighted variance, blue.</summary>
    public float WeightedVarB;

    /// <summary>Per-channel weighted variance, alpha.</summary>
    public float WeightedVarA;

    /// <summary>Sum of <see cref="HistItem.Weight"/> over the slice.</summary>
    public float TotalWeight;

    /// <summary>
    /// Scalar used to select the next box to split:
    /// <c>maxChannelWeightedVariance * TotalWeight</c>.
    /// </summary>
    public float SplitPriority;

    /// <summary>
    /// (Re)computes all derived fields from the slice of
    /// <paramref name="items"/>. Must be called after every partition.
    /// </summary>
    /// <param name="items">Shared histogram array.</param>
    /// <param name="start">Inclusive slice start.</param>
    /// <param name="length">Slice length.</param>
    /// <returns>The fully-populated box.</returns>
    public static ColorBox Compute(HistItem[] items, int start, int length)
    {
        var box = new ColorBox
        {
            Start = start,
            Length = length,
        };

        if (length <= 0)
        {
            // Empty/degenerate slice: nothing to split, zero priority.
            box.Centroid = new FPixel(Vector4.Zero);
            return box;
        }

        var end = start + length;

        // First pass: weighted centroid (double accumulators for precision).
        double wR = 0, wG = 0, wB = 0, wA = 0, tw = 0;
        for (var i = start; i < end; i++)
        {
            ref readonly var item = ref items[i];
            double w = item.Weight;
            var c = item.Color.Value;
            tw += w;
            wR += w * c.X;
            wG += w * c.Y;
            wB += w * c.Z;
            wA += w * c.W;
        }

        if (tw <= 0.0)
        {
            // Pathological: zero total weight. Treat as unsplittable.
            box.TotalWeight = 0f;
            box.Centroid = new FPixel(Vector4.Zero);
            return box;
        }

        var cR = (float)(wR / tw);
        var cG = (float)(wG / tw);
        var cB = (float)(wB / tw);
        var cA = (float)(wA / tw);

        // Second pass: per-channel population weighted variance.
        double vR = 0, vG = 0, vB = 0, vA = 0;
        for (var i = start; i < end; i++)
        {
            ref readonly var item = ref items[i];
            double w = item.Weight;
            var c = item.Color.Value;
            double dR = c.X - cR;
            double dG = c.Y - cG;
            double dB = c.Z - cB;
            double dA = c.W - cA;
            vR += w * dR * dR;
            vG += w * dG * dG;
            vB += w * dB * dB;
            vA += w * dA * dA;
        }

        box.TotalWeight = (float)tw;
        box.Centroid = new FPixel(cR, cG, cB, cA);
        box.WeightedVarR = (float)(vR / tw);
        box.WeightedVarG = (float)(vG / tw);
        box.WeightedVarB = (float)(vB / tw);
        box.WeightedVarA = (float)(vA / tw);

        // SplitPriority = maxChannelWeightedVariance * TotalWeight (exponent 1.0
        // on weight, our tunable choice).
        var maxVar = box.WeightedVarR;
        if (box.WeightedVarG > maxVar)
        {
            maxVar = box.WeightedVarG;
        }

        if (box.WeightedVarB > maxVar)
        {
            maxVar = box.WeightedVarB;
        }

        if (box.WeightedVarA > maxVar)
        {
            maxVar = box.WeightedVarA;
        }

        box.SplitPriority = length > 1 ? maxVar * box.TotalWeight : 0f;
        return box;
    }

    /// <summary>
    /// True when this box can be split further
    /// (<see cref="SplitPriority"/> &gt; 0 and <see cref="Length"/> &gt; 1).
    /// </summary>
    public readonly bool IsSplittable => Length > 1 && SplitPriority > 0f;

    /// <summary>
    /// Index of the channel (0=R, 1=G, 2=B, 3=A) with greatest weighted
    /// variance.
    /// </summary>
    public readonly int BestSplitChannel
    {
        get
        {
            var best = 0;
            var bestVar = WeightedVarR;
            if (WeightedVarG > bestVar) { bestVar = WeightedVarG; best = 1; }
            if (WeightedVarB > bestVar) { bestVar = WeightedVarB; best = 2; }
            if (WeightedVarA > bestVar) { bestVar = WeightedVarA; best = 3; }
            return best;
        }
    }
}
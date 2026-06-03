// SPDX-License-Identifier: MIT
// Part of ImgSmush - a clean-room, pure-C# image color quantizer with no code
// derived from the GPL libimagequant/imagequant sources; written solely from the
// specs in docs/port-spec. See LICENSE.

using System.Numerics;

namespace ImgSmush.Internal;

/// <summary>
/// One bucket in the median-cut tree: a slice <c>[Start, Start+Length)</c> of a
/// shared <see cref="HistItem"/> array. All fields are derived from the slice
/// content via <see cref="Compute(HistItem[], int, int)"/>. See Spec 03 §2.2.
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
    /// <c>maxChannelWeightedVariance * TotalWeight</c>. See Spec 03 §3.4.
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

        int end = start + length;

        // First pass: weighted centroid (double accumulators for precision, per
        // Spec 03 §3.2).
        double wR = 0, wG = 0, wB = 0, wA = 0, tw = 0;
        for (int i = start; i < end; i++)
        {
            ref readonly HistItem item = ref items[i];
            double w = item.Weight;
            Vector4 c = item.Color.Value;
            tw += w;
            wR += w * c.X;
            wG += w * c.Y;
            wB += w * c.Z;
            wA += w * c.W;
        }

        if (tw <= 0.0)
        {
            // Pathological: zero total weight. Treat as unsplittable (Spec 03 §3.1).
            box.TotalWeight = 0f;
            box.Centroid = new FPixel(Vector4.Zero);
            return box;
        }

        float cR = (float)(wR / tw);
        float cG = (float)(wG / tw);
        float cB = (float)(wB / tw);
        float cA = (float)(wA / tw);

        // Second pass: per-channel population weighted variance (Spec 03 §3.3).
        double vR = 0, vG = 0, vB = 0, vA = 0;
        for (int i = start; i < end; i++)
        {
            ref readonly HistItem item = ref items[i];
            double w = item.Weight;
            Vector4 c = item.Color.Value;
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
        // on weight, our tunable choice per Spec 03 §3.4).
        float maxVar = box.WeightedVarR;
        if (box.WeightedVarG > maxVar) maxVar = box.WeightedVarG;
        if (box.WeightedVarB > maxVar) maxVar = box.WeightedVarB;
        if (box.WeightedVarA > maxVar) maxVar = box.WeightedVarA;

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
            int best = 0;
            float bestVar = WeightedVarR;
            if (WeightedVarG > bestVar) { bestVar = WeightedVarG; best = 1; }
            if (WeightedVarB > bestVar) { bestVar = WeightedVarB; best = 2; }
            if (WeightedVarA > bestVar) { bestVar = WeightedVarA; best = 3; }
            return best;
        }
    }
}

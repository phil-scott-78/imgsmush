// SPDX-License-Identifier: MIT

namespace ImgSmush.Internal.Resize;

/// <summary>
/// The contributing source window for one output sample: a contiguous run of
/// <see cref="Count"/> source indices starting at <see cref="Start"/>, whose
/// weights live at <see cref="Offset"/> in the owning <see cref="WeightTable.Weights"/>.
/// </summary>
internal readonly struct WeightWindow
{
    public WeightWindow(int start, int count, int offset)
    {
        Start = start;
        Count = count;
        Offset = offset;
    }

    /// <summary>First source index that contributes.</summary>
    public int Start { get; }

    /// <summary>Number of contiguous source taps.</summary>
    public int Count { get; }

    /// <summary>Index into <see cref="WeightTable.Weights"/> of the first tap weight.</summary>
    public int Offset { get; }
}

/// <summary>
/// Precomputed per-output-sample filter weights for one axis of a 1-D resample.
/// Built once per axis and reused for every line, so kernel evaluation cost is
/// <c>O(dst * taps)</c> total rather than once per pixel.
/// </summary>
/// <remarks>
/// Uses pixel-center mapping (<c>center = (d+0.5)*scale - 0.5</c>) and
/// downscale-aware support widening: when shrinking by <c>scale &gt; 1</c> the
/// kernel is dilated by <c>scale</c> so it low-pass filters enough to avoid
/// aliasing. Edges are handled by CLAMP (replicate): out-of-range source taps fold
/// their weight onto the nearest in-range index, and each window is normalized to
/// sum to 1 so brightness/energy is preserved everywhere, including the border.
/// When <c>srcExtent == dstExtent</c> the table is the identity (each output sample
/// copies its source sample exactly), so an unresized axis is bit-exact.
/// </remarks>
internal sealed class WeightTable
{
    private WeightTable(WeightWindow[] windows, float[] weights, int maxCount)
    {
        Windows = windows;
        Weights = weights;
        MaxCount = maxCount;
    }

    /// <summary>One window per destination sample (length == destination extent).</summary>
    public WeightWindow[] Windows { get; }

    /// <summary>Flat tap weights; each window's run sums to 1.</summary>
    public float[] Weights { get; }

    /// <summary>The widest window's tap count (for sizing per-line scratch).</summary>
    public int MaxCount { get; }

    public static WeightTable Build(int srcExtent, int dstExtent, ResampleFilter filter)
    {
        var windows = new WeightWindow[dstExtent];

        // Identity passthrough when the axis is unchanged: exact copy, no blur.
        if (srcExtent == dstExtent)
        {
            var ones = new float[dstExtent];
            for (var d = 0; d < dstExtent; d++)
            {
                ones[d] = 1f;
                windows[d] = new WeightWindow(d, 1, d);
            }

            return new WeightTable(windows, ones, 1);
        }

        var scale = (double)srcExtent / dstExtent;     // > 1 when downscaling
        var filterScale = Math.Max(1.0, scale);        // never narrow the kernel (no upscale)
        var support = ResampleKernels.Radius(filter) * filterScale;
        var invScale = 1.0 / filterScale;

        var bound = (int)Math.Ceiling(2.0 * support) + 3;  // upper bound on taps per window
        var scratch = new float[bound];

        // Worst case every window touches the whole source extent (heavy downscale).
        var weights = new List<float>(dstExtent * Math.Min(bound, srcExtent));
        var maxCount = 0;

        for (var d = 0; d < dstExtent; d++)
        {
            var center = ((d + 0.5) * scale) - 0.5;
            var left = (int)Math.Floor(center - support);
            var right = (int)Math.Ceiling(center + support);

            var clampedStart = Math.Clamp(left, 0, srcExtent - 1);
            var clampedEnd = Math.Clamp(right, 0, srcExtent - 1);
            var count = clampedEnd - clampedStart + 1;

            for (var k = 0; k < count; k++)
            {
                scratch[k] = 0f;
            }

            var sum = 0.0;
            for (var i = left; i <= right; i++)
            {
                var t = (i - center) * invScale;
                var w = ResampleKernels.Kernel(filter, (float)t);
                if (w == 0f)
                {
                    continue;
                }

                var ci = i < 0 ? 0 : (i >= srcExtent ? srcExtent - 1 : i);
                scratch[ci - clampedStart] += w;
                sum += w;
            }

            var offset = weights.Count;
            if (sum <= 0.0)
            {
                // Degenerate (e.g. a box kernel whose taps all landed exactly on the
                // 0.5 boundary): fall back to the single nearest source sample.
                var nearest = Math.Clamp((int)Math.Round(center, MidpointRounding.AwayFromZero), 0, srcExtent - 1);
                weights.Add(1f);
                windows[d] = new WeightWindow(nearest, 1, offset);
                if (maxCount < 1)
                {
                    maxCount = 1;
                }

                continue;
            }

            var inv = (float)(1.0 / sum);
            for (var k = 0; k < count; k++)
            {
                weights.Add(scratch[k] * inv);
            }

            windows[d] = new WeightWindow(clampedStart, count, offset);
            if (count > maxCount)
            {
                maxCount = count;
            }
        }

        return new WeightTable(windows, weights.ToArray(), maxCount);
    }
}
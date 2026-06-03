// SPDX-License-Identifier: MIT
// Part of ImgSmush - a clean-room, pure-C# image color quantizer with no code
// derived from the GPL libimagequant/imagequant sources; written solely from the
// specs in docs/port-spec. See LICENSE.

using System.Numerics;

namespace ImgSmush.Internal;

/// <summary>
/// Per-palette-entry accumulator used during a k-means iteration. See Spec 04
/// §3.3.
/// </summary>
internal struct KMeansBucket
{
    /// <summary>Σ weight_i * color_i.</summary>
    public Vector4 WeightedSum;

    /// <summary>Σ weight_i.</summary>
    public float TotalWeight;
}

/// <summary>
/// Runs Lloyd's k-means (Voronoi) iterations over the histogram, refining the
/// palette in-place. Named <c>KMeans</c> per the project contract; corresponds
/// to the spec's <c>KMeansRefinement</c>. See Spec 04 §3.
/// </summary>
internal static class KMeans
{
    /// <summary>
    /// Relative-error change below which iteration stops early. Tunable.
    /// </summary>
    public const float ConvergenceTolerance = 1e-4f;

    /// <summary>
    /// Histogram size below which the assignment loop runs sequentially
    /// (avoids thread-pool overhead). Tunable.
    /// </summary>
    public const int ParallelThreshold = 512;

    /// <summary>
    /// Refines <paramref name="palette"/> using the supplied histogram.
    /// </summary>
    /// <param name="palette">Palette to refine in-place.</param>
    /// <param name="histogram">Weighted histogram items (read-only).</param>
    /// <param name="iterations">Number of Lloyd iterations.</param>
    /// <returns>Total weighted squared error after the final iteration.</returns>
    public static float Run(
        Span<FPixel> palette,
        HistItem[] histogram,
        int iterations)
    {
        int paletteSize = palette.Length;
        if (paletteSize == 0 || histogram.Length == 0 || iterations <= 0)
        {
            // Nothing to refine: compute the current error if we have both, else 0.
            if (paletteSize == 0 || histogram.Length == 0)
            {
                return 0f;
            }

            var map0 = new NearestMap(palette);
            return ComputeError(histogram, map0);
        }

        // Working palette copy so we can recompute the NearestMap each iteration
        // without re-reading the Span (NearestMap snapshots the palette anyway).
        var current = new FPixel[paletteSize];
        palette.CopyTo(current);

        float prevError = float.PositiveInfinity;

        // Track the best (lowest-error) palette seen so iteration never makes
        // the result worse than where it started.
        var bestPalette = new FPixel[paletteSize];
        Array.Copy(current, bestPalette, paletteSize);
        float bestError = float.PositiveInfinity;

        // Reused across iterations: one NearestMap (rebuilt in place each pass)
        // and one global bucket accumulator, so steady-state iteration allocates
        // no per-pass garbage. See NearestMap.Rebuild.
        var map = new NearestMap(current);
        var globalBuckets = new KMeansBucket[paletteSize];

        for (int iter = 0; iter < iterations; iter++)
        {
            if (iter > 0)
            {
                map.Rebuild(current);
            }

            // Assignment + accumulation (Spec 04 §3.1 steps 1-2). The error for
            // THIS palette is measured during the same pass.
            float error = Accumulate(histogram, map, globalBuckets);

            if (error < bestError)
            {
                bestError = error;
                Array.Copy(current, bestPalette, paletteSize);
            }

            // Update step (Spec 04 §3.5): recompute centroids as the
            // WEIGHTED ARITHMETIC (Euclidean) MEAN of the members assigned to
            // each entry; keep unassigned entries unchanged (§3.4).
            //
            // NOTE ON THE DEFAULT METRIC SPLIT (measured-best, not arbitrary):
            // assignment above (NearestMap.Search via Accumulate) uses the
            // default KMeansMetric.Perceptual distance, while this update step is
            // always a plain Euclidean mean. That hybrid -- Perceptual ASSIGNMENT
            // + Euclidean MEAN UPDATE -- is the MEASURED-BEST configuration: in
            // calibration against the oracle, switching the assignment distance to
            // full Euclidean (a fully-consistent Lloyd iteration) regressed the
            // Alpha corpus. Selecting KMeansMetric.Euclidean makes BOTH halves
            // Euclidean and so yields a fully-consistent Lloyd iteration (the mean
            // minimizes the same Euclidean objective the assignment uses); the
            // baked default keeps Perceptual assignment because it scores better
            // overall.
            for (int i = 0; i < paletteSize; i++)
            {
                ref KMeansBucket b = ref globalBuckets[i];
                if (b.TotalWeight > 0f)
                {
                    current[i] = new FPixel(b.WeightedSum / b.TotalWeight);
                }
            }

            // Early termination on relative convergence (Spec 04 §3.2).
            if (prevError != float.PositiveInfinity && prevError > 0f)
            {
                float relChange = MathF.Abs(error - prevError) / prevError;
                if (relChange < ConvergenceTolerance)
                {
                    prevError = error;
                    break;
                }
            }

            prevError = error;
        }

        // After the final update the palette has moved; measure that palette too
        // so we never return a palette whose error we did not actually compute.
        map.Rebuild(current);
        float finalError = ComputeError(histogram, map);
        if (finalError < bestError)
        {
            bestError = finalError;
            Array.Copy(current, bestPalette, paletteSize);
        }

        bestPalette.AsSpan().CopyTo(palette);
        return bestError;
    }

    /// <summary>
    /// Maps Speed (1..10) to a Lloyd iteration count. See Spec 04 §3.2.
    /// </summary>
    /// <param name="speed">Speed setting, 1..10.</param>
    /// <returns>The iteration count.</returns>
    public static int IterationsForSpeed(int speed)
    {
        // Spec 04 §3.2 table. Speed is clamped defensively.
        return Math.Clamp(speed, 1, 10) switch
        {
            1 => 16,
            2 => 12,
            3 => 8,
            4 => 6,
            5 => 4,
            6 => 3,
            7 => 2,
            8 => 2,
            9 => 1,
            _ => 1,
        };
    }

    /// <summary>
    /// Assigns every histogram item to its nearest palette entry, accumulates
    /// weighted color sums into <paramref name="globalBuckets"/> (cleared first),
    /// and returns the total weighted squared error for this palette snapshot.
    /// </summary>
    private static float Accumulate(
        HistItem[] histogram,
        NearestMap map,
        KMeansBucket[] globalBuckets)
    {
        int paletteSize = globalBuckets.Length;
        Array.Clear(globalBuckets);

        if (histogram.Length < ParallelThreshold)
        {
            // Sequential path for small histograms (Spec 04 §4.2).
            double err = 0;
            for (int i = 0; i < histogram.Length; i++)
            {
                ref readonly HistItem item = ref histogram[i];
                (int idx, float dist) = map.Search(item.Color);
                ref KMeansBucket b = ref globalBuckets[idx];
                b.WeightedSum += item.Color.Value * item.Weight;
                b.TotalWeight += item.Weight;
                err += (double)item.Weight * dist;
            }

            return (float)err;
        }

        // Parallel path (Spec 04 §4.2): per-thread accumulators merged once per
        // thread under a single lock. The histogram is captured directly (it is
        // already a heap array), so no per-pass ToArray() copy is needed.
        object lockObj = new();
        double totalError = 0;

        System.Threading.Tasks.Parallel.For(
            0,
            histogram.Length,
            () => (Buckets: new KMeansBucket[paletteSize], Error: 0.0),
            (i, _, local) =>
            {
                ref readonly HistItem item = ref histogram[i];
                (int idx, float dist) = map.Search(item.Color);
                ref KMeansBucket b = ref local.Buckets[idx];
                b.WeightedSum += item.Color.Value * item.Weight;
                b.TotalWeight += item.Weight;
                local.Error += (double)item.Weight * dist;
                return local;
            },
            local =>
            {
                lock (lockObj)
                {
                    for (int i = 0; i < paletteSize; i++)
                    {
                        globalBuckets[i].WeightedSum += local.Buckets[i].WeightedSum;
                        globalBuckets[i].TotalWeight += local.Buckets[i].TotalWeight;
                    }

                    totalError += local.Error;
                }
            });

        return (float)totalError;
    }

    /// <summary>
    /// Computes the total weighted squared error of <paramref name="histogram"/>
    /// against a fixed nearest-color map (single assignment pass, no update).
    /// See Spec 04 §3.6.
    /// </summary>
    internal static float ComputeError(ReadOnlySpan<HistItem> histogram, NearestMap map)
    {
        double err = 0;
        for (int i = 0; i < histogram.Length; i++)
        {
            ref readonly HistItem item = ref histogram[i];
            (_, float dist) = map.Search(item.Color);
            err += (double)item.Weight * dist;
        }

        return (float)err;
    }

    /// <summary>
    /// Computes a total weighted squared error like <see cref="ComputeError"/> but
    /// additionally scales each item's color error by its linear alpha, so that
    /// errors in (near-)transparent regions contribute little. Used ONLY for the
    /// quality SCORE, never for palette selection.
    /// </summary>
    /// <remarks>
    /// CLEAN-ROOM / CALIBRATION NOTE: the engine now selects palettes in straight
    /// (non-premultiplied) RGB, which preserves colour resolution in transparent
    /// regions and closed the heavy-alpha palette-MSE gap against the oracle. A
    /// side effect is that straight-RGB colour errors in fully-transparent pixels
    /// (perceptually invisible) inflate the raw weighted error and so depressed the
    /// reported quality for alpha-heavy images. Weighting each item's error by its
    /// alpha discounts those invisible errors, which by BLACK-BOX comparison
    /// restores the reported quality to within a couple of points of the oracle's
    /// on the alpha corpus while leaving fully-opaque images (alpha == 1) bit-for-
    /// bit unchanged. No oracle source was read; the alpha weighting is the obvious
    /// perceptual discount, validated purely by comparing reported numbers.
    /// </remarks>
    internal static float ComputeAlphaWeightedError(
        ReadOnlySpan<HistItem> histogram, NearestMap map)
    {
        double err = 0;
        for (int i = 0; i < histogram.Length; i++)
        {
            ref readonly HistItem item = ref histogram[i];
            (_, float dist) = map.Search(item.Color);
            err += (double)item.Weight * dist * item.Color.A;
        }

        return (float)err;
    }
}

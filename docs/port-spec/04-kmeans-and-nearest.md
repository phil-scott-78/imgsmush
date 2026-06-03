# Spec 04 — Nearest-Color Search, K-Means/Voronoi Refinement, and Feedback

**Document scope:** This spec covers the second major phase of the managed quantization
pipeline. After Phase 1 (histogram building and median-cut palette generation, spec 03)
produces an initial palette of `FPixel` entries, this phase:

1. Builds a fast nearest-color index (Vantage-Point tree, or brute-force for tiny palettes).
2. Iteratively refines the palette via Voronoi/k-means reassignment.
3. Applies a simple feedback rule — keep the palette with the lowest total weighted error,
   and honor `MinQuality`.

---

## 1. Data model recap

All color math in this engine uses `FPixel` — a `System.Numerics.Vector4` where
components are `(R, G, B, A)` each in `[0, 1]` after perceptual-weight linearization
(described in spec 02).  A "perceptual distance" between two `FPixel` values is the
squared Euclidean distance in this perceptually-weighted space:

```
dist²(a, b) = |a - b|²   // Vector4.DistanceSquared(a.Value, b.Value)
```

A `HistItem` (histogram entry, spec 03) carries a `FPixel Color` and a `float Weight`
(number of original pixels that mapped to this color bucket, normalized to `[0,1]` by
dividing by total pixel count).

---

## 2. NearestMap — Vantage-Point Tree

### 2.1 Purpose

Given a palette of up to 256 `FPixel` entries, `NearestMap` answers
`Search(query FPixel) -> (int paletteIndex, float distanceSquared)` efficiently.  For a
palette of N entries a linear scan is O(N) per query; a Vantage-Point (VP) tree reduces
average-case lookups to O(log N) with radius pruning.  Because N ≤ 256 the tree fits
entirely in L1/L2 cache on any modern CPU.

### 2.2 Brute-force fallback

When `paletteSize <= BruteForceThreshold` (our tunable choice: **8 entries**, tune
against oracle), build no tree; `Search` simply scans all entries linearly.  This avoids
tree-build overhead for tiny palettes and the degenerate case where every node becomes a
leaf.

### 2.3 VP-tree structure

Each tree node holds:
- `int VantageIndex` — index into the palette array of the chosen vantage point.
- `float Radius` — the median distance from the vantage point to all points in this
  node's sub-collection.
- `Node? Inner` — sub-tree for points at distance ≤ Radius from the vantage point.
- `Node? Outer` — sub-tree for points at distance > Radius from the vantage point.
- For leaf nodes, `VantageIndex` identifies the single remaining palette entry; both
  children are null.

### 2.4 Build algorithm

```
BuildNode(indices: int[], palette: FPixel[]) -> Node:
    if indices.Length == 1:
        return LeafNode(indices[0])

    // Pick the vantage point: choose the palette entry with the highest variance
    // of distances to all other entries in this subset (spread-maximizing heuristic).
    // Simpler fallback: pick indices[0]. Either is correct; high-variance is faster.
    vp = ChooseVantagePoint(indices, palette)   // see 2.5
    remaining = indices without vp

    // Compute distance from vp to every remaining point.
    distances = [ dist²(palette[vp], palette[i]) for i in remaining ]

    // Partition at the median distance.
    median = MedianValue(distances)

    innerIndices = [ i for (i, d) in zip(remaining, distances) if d <= median ]
    outerIndices = [ i for (i, d) in zip(remaining, distances) if d >  median ]

    return Node {
        VantageIndex = vp,
        Radius       = median,
        Inner        = innerIndices.Length > 0 ? BuildNode(innerIndices, palette) : null,
        Outer        = outerIndices.Length > 0 ? BuildNode(outerIndices, palette) : null
    }
```

The partition step distributes indices evenly (half ≤ median, half > median by
definition), giving O(N log N) build time.

### 2.5 Choosing the vantage point

A good vantage point maximizes spread. A simple and effective strategy: sample a small
random subset (our tunable choice: **min(indices.Length, 16) candidates**), compute the
variance of pairwise distances within the subset, and pick the index with the highest
mean distance to the others. For palettes of ≤ 16 entries this degenerates to a full
variance check over all entries — still cheap at N ≤ 256.

Fallback (acceptable for simplicity in Phase 1): always pick `indices[0]` (first
element). Correctness is unaffected; query speed may degrade slightly on adversarial
inputs.

### 2.6 Search algorithm

```
Search(query: FPixel, root: Node, palette: FPixel[]) -> (int bestIndex, float bestDist²):
    bestDist = +∞
    bestIndex = -1

    SearchNode(node):
        if node is null: return

        // Distance from query to this node's vantage point.
        d = dist²(query, palette[node.VantageIndex])
        if d < bestDist:
            bestDist = d
            bestIndex = node.VantageIndex

        if node is leaf: return

        // VP-tree pruning: a subtree can be skipped if its entire ball is
        // farther from the query than the current best.
        if d <= node.Radius:
            // Query is inside the vantage ball — inner subtree is closer on average.
            SearchNode(node.Inner)
            // Only visit outer if it can possibly improve the best.
            if sqrt(d) + sqrt(bestDist) >= sqrt(node.Radius):   // triangle-inequality prune
                SearchNode(node.Outer)
        else:
            SearchNode(node.Outer)
            if sqrt(d) - sqrt(node.Radius) <= sqrt(bestDist):
                SearchNode(node.Inner)

    SearchNode(root)
    return (bestIndex, bestDist)
```

**Implementation note:** avoid computing square roots by squaring the prune thresholds.
The triangle-inequality condition in squared form is:

```csharp
// Prune inner branch from outer side:
// dist(query, inner) >= dist(query, vp) - radius
// In squared form with careful algebra:
float sqrtD = MathF.Sqrt(d);
float sqrtBest = MathF.Sqrt(bestDist);
float sqrtR = MathF.Sqrt(node.Radius);
// visit outer if:  sqrtD - sqrtR <= sqrtBest
// visit inner if:  sqrtR - sqrtD <= sqrtBest  (when d < Radius)
```

For correctness these can be left as float square roots; the tree is small (≤ 256
nodes), so the sqrt overhead is acceptable.  A future optimization can eliminate them.

### 2.7 Rebuild policy

The `NearestMap` is rebuilt once after each k-means iteration (palette entries move).
Because N ≤ 256 and build is O(N log N), rebuilding is cheap.

---

## 3. K-Means / Voronoi Iteration

### 3.1 Algorithm overview

This is standard Lloyd's algorithm (Voronoi iteration) in perceptual-FPixel space:

```
Repeat for KMeansIterations(speed) iterations:
    1. Assignment: for each HistItem h, find nearest palette entry via NearestMap.
    2. Accumulation: add h.Weight * h.Color into that entry's accumulator.
    3. Update: new palette[i] = accumulator[i] / totalWeight[i]  (or keep old value if
       no HistItems were assigned to entry i).
    4. Rebuild NearestMap.
    5. Compute total weighted error E = Σ h.Weight * dist²(h.Color, nearest(h.Color)).
```

The result palette at lowest E is retained (see Section 5).

### 3.2 Iteration count from Speed

| Speed | KMeansIterations |
|-------|-----------------|
| 1     | 16              |
| 2     | 12              |
| 3     | 8               |
| 4     | 6               |
| 5     | 4               |
| 6     | 3               |
| 7     | 2               |
| 8     | 2               |
| 9     | 1               |
| 10    | 1               |

(Our tunable choices — tune against oracle. Speed 1 = best quality/slowest, 10 =
fastest/lowest quality. These values follow a roughly logarithmic decay and are
intentionally conservative for correctness; they may be reduced after oracle comparison.)

Early termination: if the change in total error `|E_new - E_prev| / E_prev < 1e-4`
(our tunable choice) between consecutive iterations, stop early regardless of the
iteration budget.  This avoids wasted work when the palette has already converged.

### 3.3 Accumulation data structures

```csharp
// Per-palette-entry accumulator.
struct KMeansBucket
{
    public Vector4 WeightedSum;   // Σ weight_i * color_i
    public float   TotalWeight;   // Σ weight_i
}
```

Allocated as `KMeansBucket[paletteSize]` before each iteration; zeroed at the start of
each iteration.

### 3.4 Unassigned entries

If `bucket[i].TotalWeight == 0` after the assignment pass, palette entry `i` received
no HistItems. In that case keep the old palette value unchanged (do not zero the entry,
as that would shift it to black and waste a palette slot).  If this persists across all
iterations the entry will be dropped during the final palette trim (spec 05).

### 3.5 Update step (C# sketch)

```csharp
for (int i = 0; i < paletteSize; i++)
{
    ref KMeansBucket b = ref buckets[i];
    if (b.TotalWeight > 0f)
        palette[i] = new FPixel(b.WeightedSum / b.TotalWeight);
    // else: leave palette[i] unchanged
}
```

### 3.6 Error metric

```
E = Σ_{h in histogram} h.Weight * dist²(h.Color, palette[nearestIndex(h)])
```

This is a weighted sum of squared distances — the standard k-means objective.  Lower is
better.  The value is returned by `RunKMeans` as `float totalError`.

---

## 4. Parallelism

### 4.1 Hot path

The assignment + accumulation loop (step 1-2 in 3.1) is the hot path when the histogram
is large (up to ~65536 unique colors).  Each HistItem is processed independently given a
fixed `NearestMap` snapshot, so this is embarrassingly parallel.

### 4.2 Implementation pattern

Use `Parallel.For` with thread-local (per-partition) accumulator arrays, merged after
all partitions complete:

```csharp
// Pseudocode — actual implementation will use Parallel.For overload with localInit.
var globalBuckets = new KMeansBucket[paletteSize];
object lockObj = new();

Parallel.For(
    fromInclusive: 0,
    toExclusive: histogram.Length,
    localInit: () => new KMeansBucket[paletteSize],          // thread-local copy
    body: (i, state, localBuckets) =>
    {
        ref HistItem item = ref histogram[i];
        (int idx, float _) = nearestMap.Search(item.Color);
        localBuckets[idx].WeightedSum  += item.Weight * item.Color.Value;
        localBuckets[idx].TotalWeight  += item.Weight;
        return localBuckets;
    },
    localFinally: localBuckets =>
    {
        lock (lockObj)
        {
            for (int i = 0; i < paletteSize; i++)
            {
                globalBuckets[i].WeightedSum += localBuckets[i].WeightedSum;
                globalBuckets[i].TotalWeight += localBuckets[i].TotalWeight;
            }
        }
    }
);
```

**Notes:**
- The `lock` in `localFinally` is called at most once per thread per iteration (not per
  histogram item), so contention is negligible.
- For small histograms (count < ParallelThreshold, our tunable choice: **512 items**),
  skip `Parallel.For` and run a simple sequential loop to avoid thread-pool overhead.
- `NearestMap` read access is lock-free because it is immutable within a single iteration.

---

## 5. Feedback and Quality Gating

### 5.1 Keeping the best palette

The pipeline produces two candidate palettes:
- **Candidate A** — the raw median-cut result (from spec 03), before any k-means
  refinement.  Its error E_A is computed by a single assignment pass with no update.
- **Candidate B** — the result after k-means iteration with the lowest observed error
  across all iterations.

**Rule:** retain whichever candidate has the lower total weighted error E.

```
bestPalette = (E_A <= E_B) ? candidateA : candidateB
bestError   = min(E_A, E_B)
```

In practice k-means should always reduce error; the comparison exists as a safety net
against degenerate inputs (e.g., a 1x1 image).

**Multi-trial / remapping** (deferred to Phase 2): this spec intentionally keeps
feedback simple. Future specs may add palette re-seeding trials and per-color error
tracking.

### 5.2 Quality estimation

Quality is derived from `bestError`.  The mapping from total weighted error to a
`[0, 100]` integer quality score is a **two-parameter curve, calibrated against the
native oracle** (Phase 2):

```
// bestError is a weighted mean of squared perceptual distances; weights sum to 1
// so it lives in [0, 1]. In practice k-means drives it into a narrow low band
// (~1e-4 .. 1e-2), so the bare `1 - error^exp` curve read ~90+ for everything and
// did NOT track the oracle. We therefore SCALE the error up first, then apply the
// power curve, and clamp the result so quality 100 = zero error, quality 0 = the
// worst error the oracle would also call ~0.
float normalizedError = Math.Clamp(bestError, 0f, 1f);
float scaled   = MathF.Pow(normalizedError * QualityErrorScale, QualityExponent);
float qualityF = 1f - Math.Clamp(scaled, 0f, 1f);
int quality    = (int)Math.Round(qualityF * 100f, MidpointRounding.AwayFromZero);
quality        = Math.Clamp(quality, 0, 100);
```

`QualityErrorScale` and `QualityExponent` are tunables.  They were fitted by a grid
search minimizing the mean absolute gap between the managed score and the native
oracle's reported `Quality` over the differential corpus (gradient, noise, two-tone,
alpha) at MaxColors ∈ {256, 128, 64, 32, 16}, **both engines un-dithered** so the
score reflects palette choice, not dithering.  The fitted values are:

| Tunable | Value | Notes |
|---|---|---|
| `QualityErrorScale` | `325f` | re-spreads the narrow k-means error band across [0,100] |
| `QualityExponent` | `0.75f` | controls how steeply quality degrades as error grows |

This lands within **~3 quality points on average** (max ~15, on the noisy image,
where managed reads conservatively *lower* than native — an honest under-report, not
an over-claim).  The old single-parameter `1 - error^0.45` form (no scale) was
replaced because it systematically over-reported quality by ~50 points.

### 5.3 Honoring MinQuality

If `quality < options.MinQuality`, the engine signals failure by throwing
`SmushException` with message `"Quality {quality} is below MinQuality
{options.MinQuality}."` and an inner `QuantizationFailureReason.QualityBelowMinimum`
enum value.

This check is performed **after** all k-means iterations complete, so the reported
quality reflects the best achievable result given `MaxColors` and `Speed`.

### 5.4 Relationship to MaxQuality

`MaxQuality` is not used in this phase; it is consumed upstream in the histogram-
building / palette-sizing logic (spec 03).

---

## 6. Contracts

The following C# types and members are exposed by the code that implements this spec.
All live in the `ImgSmush` project, namespace `ImgSmush`
(or a sub-namespace, e.g. `ImgSmush.Quantization`).

### 6.1 `NearestMap`

```csharp
/// <summary>
/// Nearest-palette-entry lookup structure.  Backed by a VP-tree for palettes
/// larger than <see cref="BruteForceThreshold"/>; brute-force otherwise.
/// </summary>
internal sealed class NearestMap
{
    internal const int BruteForceThreshold = 8; // tunable

    /// <summary>Build from a palette snapshot.</summary>
    public NearestMap(ReadOnlySpan<FPixel> palette);

    /// <summary>
    /// Find the palette entry nearest to <paramref name="query"/> in
    /// perceptual distance.
    /// </summary>
    /// <returns>
    /// Palette index and squared perceptual distance to the nearest entry.
    /// </returns>
    public (int Index, float DistanceSquared) Search(FPixel query);
}
```

### 6.2 `KMeansRefinement`

```csharp
/// <summary>
/// Runs Lloyd's k-means iterations over the histogram, refining the palette
/// in-place and returning the final total weighted error.
/// </summary>
internal static class KMeansRefinement
{
    /// <summary>
    /// Refine <paramref name="palette"/> using the supplied histogram.
    /// </summary>
    /// <param name="palette">
    ///   Palette to refine in-place; length is the current color count.
    /// </param>
    /// <param name="histogram">Weighted histogram items (read-only).</param>
    /// <param name="iterations">
    ///   Number of Lloyd iterations; derived from Speed by the caller.
    /// </param>
    /// <returns>Total weighted squared error after the final iteration.</returns>
    public static float Run(
        Span<FPixel>           palette,
        ReadOnlySpan<HistItem> histogram,
        int                    iterations);

    /// <summary>
    /// Map Speed (1..10) to iteration count.
    /// </summary>
    public static int IterationsForSpeed(int speed);
}
```

### 6.3 `QuantizationFeedback`

```csharp
/// <summary>
/// Selects the best palette from median-cut and k-means candidates, computes
/// quality, and applies the MinQuality gate.
/// </summary>
internal static class QuantizationFeedback
{
    /// <summary>
    /// Compare two candidate palettes by their total weighted error and return
    /// the better one along with its quality score.
    /// </summary>
    /// <exception cref="SmushException">
    /// Thrown when <paramref name="achievedQuality"/> is below
    /// <paramref name="minQuality"/>.
    /// </exception>
    public static (FPixel[] BestPalette, int Quality) SelectBest(
        FPixel[]               medianCutPalette,
        float                  medianCutError,
        FPixel[]               kMeansPalette,
        float                  kMeansError,
        ReadOnlySpan<HistItem> histogram,
        int                    minQuality);
}
```

### 6.4 `SmushException`

```csharp
public sealed class SmushException : Exception
{
    public QuantizationFailureReason Reason { get; }
    // ...
}

public enum QuantizationFailureReason
{
    QualityBelowMinimum,
    // (reserved for future reasons)
}
```

---

## 7. Integration with surrounding phases

```
Phase 1 (spec 03): histogram → median-cut palette (FPixel[]) + HistItem[]
                                          |
                          [this spec]     v
                   NearestMap.Build(medianCutPalette)
                          |
                   Compute E_A (single assignment pass, no update)
                          |
                   KMeansRefinement.Run(palette, histogram, iters)
                          → refined palette + E_B
                          |
                   QuantizationFeedback.SelectBest(...)
                          → bestPalette, quality
                          |
Phase 3 (spec 05): dithering + index assignment + PNG encode
```

---

## 8. Tunable constants summary

| Constant | Location | Value (initial) | Notes |
|---|---|---|---|
| `BruteForceThreshold` | `NearestMap` | 8 | Skip VP-tree for tiny palettes |
| VP vantage candidate sample | `NearestMap.BuildNode` | min(N, 16) | Spread-maximizing VP selection |
| Iteration counts (per speed) | `KMeansRefinement.IterationsForSpeed` | See table §3.2 | Primary quality/speed lever |
| Early-stop relative tolerance | `KMeansRefinement.Run` | 1e-4 | Skip iterations after convergence |
| Parallel histogram threshold | `KMeansRefinement.Run` | 512 items | Avoid thread-pool for small histograms |
| `QualityErrorScale` | `QuantizationFeedback` | 325f | Scales error before the quality curve (Phase-2 calibrated) |
| `QualityExponent` | `QuantizationFeedback` | 0.75f | Power exponent of the quality curve (Phase-2 calibrated) |

All values labeled "(our tunable choice, tune against oracle)"; the two quality
tunables were calibrated against the oracle in Phase 2 (see §5.2).

---

## 9. Out of scope for this spec

- Dithering (Floyd-Steinberg or Riemersma) — covered in spec 05.
- Multi-trial seeding (run k-means from multiple random seeds, keep best) — deferred to
  Phase 2.
- Per-row progress callbacks — can be wired in as an `IProgress<int>` parameter to
  `KMeansRefinement.Run` without touching the algorithm.
- Alpha-channel special handling (fully transparent = black canonical form) — defined in
  spec 02 (FPixel) and already baked into the perceptual distance function.

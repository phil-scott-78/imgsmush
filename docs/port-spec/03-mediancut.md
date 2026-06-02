# Spec 03 — Variance-Weighted Median Cut

**Module:** `PngSmush` — palette generation (phase 1 of 3)
**Depends on:** Spec 01 (FPixel / premultiplied color representation), Spec 02 (histogram building / HistItem)
**Feeds into:** Spec 04 (k-means / Voronoi refinement)

---

## 1. Purpose

Median cut converts a weighted color histogram into an initial palette of at
most `MaxColors` representative entries. The algorithm is deterministic,
requires no random seeds, and produces well-distributed coverage across color
space, making it an excellent warm-start for the k-means refinement that
follows.

This document specifies **variance-weighted** median cut: boxes are split at
the weighted median along the channel with the greatest weighted spread, and
split priority is driven by weighted variance rather than just axis extent. The
result is that large, concentrated clouds of color are split early, while thin,
sparse regions are left together.

---

## 2. Data Representation

### 2.1 HistItem (defined in Spec 02)

Each histogram entry carries a premultiplied floating-point color and its
population weight:

```csharp
// Defined in Spec 02 — shown here for reference only.
struct HistItem
{
    public FPixel Color;   // premultiplied linear RGBA, each channel in [0,1]
    public float  Weight;  // pixel count (or importance-weighted count) > 0
}
```

`FPixel` stores four `float` channels `(R, G, B, A)` in premultiplied linear
light. All variance and centroid arithmetic operates in this premultiplied space
throughout median cut.

### 2.2 ColorBox

A `ColorBox` is a contiguous slice `[Start, Start+Length)` of a **shared**
`HistItem[]` array. The items in the slice are reordered in-place during
splitting; no copies of pixel data are made.

```csharp
struct ColorBox
{
    public int    Start;          // inclusive start index into the shared array
    public int    Length;         // number of HistItems in this box
    public FPixel Centroid;       // weighted mean color (premultiplied)
    public float  WeightedVarR;   // per-channel weighted variance
    public float  WeightedVarG;
    public float  WeightedVarB;
    public float  WeightedVarA;
    public float  TotalWeight;    // sum of HistItem.Weight over the slice
    public float  SplitPriority;  // scalar used to select next box to split
}
```

All `ColorBox` fields are **derived** from the slice content; they are
recomputed after every split (see Section 5.4).

---

## 3. ColorBox Statistics

### 3.1 Total Weight

```
TotalWeight = Σ items[i].Weight   for i in [Start, Start+Length)
```

Boxes with `TotalWeight == 0` are pathological and should never arise if the
histogram is built correctly (Spec 02 guarantees `Weight > 0` for every
`HistItem`). Guard defensively: treat such a box as unsplittable.

### 3.2 Weighted Centroid

The centroid is the weighted mean in premultiplied space:

```
Centroid.R = (Σ items[i].Weight * items[i].Color.R) / TotalWeight
Centroid.G = (Σ items[i].Weight * items[i].Color.G) / TotalWeight
Centroid.B = (Σ items[i].Weight * items[i].Color.B) / TotalWeight
Centroid.A = (Σ items[i].Weight * items[i].Color.A) / TotalWeight
```

Use a single pass with Kahan or pairwise summation if numerical precision is a
concern; for typical palette sizes (≤ 256 unique colors per box) ordinary
`float` accumulation is adequate.

### 3.3 Per-Channel Weighted Variance

Weighted variance for channel *c*:

```
Var_c = (Σ items[i].Weight * (items[i].Color_c - Centroid_c)²) / TotalWeight
```

This is the **population** weighted variance (divide by total weight, not
weight minus one). The centroid needed here is the one computed in 3.2.

C# sketch using `System.Numerics.Vector4` for a simultaneous four-channel pass:

```csharp
static (FPixel centroid, Vector4 variance, float totalWeight)
    ComputeStats(ReadOnlySpan<HistItem> items)
{
    double wR = 0, wG = 0, wB = 0, wA = 0, tw = 0;
    foreach (ref readonly var item in items)
    {
        double w = item.Weight;
        tw += w;
        wR += w * item.Color.R;
        wG += w * item.Color.G;
        wB += w * item.Color.B;
        wA += w * item.Color.A;
    }
    if (tw == 0) return (default, Vector4.Zero, 0f);

    float cR = (float)(wR / tw), cG = (float)(wG / tw),
          cB = (float)(wB / tw), cA = (float)(wA / tw);

    double vR = 0, vG = 0, vB = 0, vA = 0;
    foreach (ref readonly var item in items)
    {
        double w = item.Weight;
        vR += w * Sq(item.Color.R - cR);
        vG += w * Sq(item.Color.G - cG);
        vB += w * Sq(item.Color.B - cB);
        vA += w * Sq(item.Color.A - cA);
    }

    return (
        new FPixel(cR, cG, cB, cA),
        new Vector4((float)(vR/tw), (float)(vG/tw), (float)(vB/tw), (float)(vA/tw)),
        (float)tw
    );
}

static double Sq(double x) => x * x;
```

### 3.4 Split Priority

```
SplitPriority = MaxChannelWeightedVariance * TotalWeight
```

where `MaxChannelWeightedVariance = max(Var_R, Var_G, Var_B, Var_A)`.

**Rationale.** Multiplying by `TotalWeight` biases the queue toward splitting
large, high-variance regions first, which distributes palette entries where
error is highest. A box with many pixels and moderate variance is preferred
over a box with few pixels and slightly higher variance.

**(our tunable choice, tune against oracle)** — The exponent on `TotalWeight`
is implicitly 1.0 here. If oracle comparison reveals over-splitting of sparse
regions, try reducing it to 0.5 (`SplitPriority = MaxVar * sqrt(TotalWeight)`)
or using a straight `MaxVar` with no weight factor. Document the chosen value
in the implementation.

A box is **unsplittable** when `Length == 1` or `SplitPriority == 0` (all
items in the box have identical color after rounding, i.e., zero variance).

---

## 4. Channel Selection for Splitting

When a box is chosen for splitting, pick the channel with the **maximum
weighted variance**:

```
splitChannel = argmax over {R, G, B, A} of Var_c
```

Alpha variance is included because images with large numbers of translucent
colors benefit from splitting in the alpha dimension. If alpha variance is
always zero (fully-opaque image), the max will naturally be one of the RGB
channels.

**(our tunable choice, tune against oracle)** — An alternative is to use the
channel with the maximum axis *range* (max minus min value across the box slice)
instead of variance. Range is cheaper to compute but can be fooled by outliers.
Default to variance; expose a flag for range-based splitting if oracle
comparisons show significant quality differences on specific images.

---

## 5. Splitting a Box at the Weighted Median

### 5.1 Why the Weighted Median, Not the Mean

Splitting at the weighted mean minimizes within-box variance only when the
distribution is symmetric. Splitting at the weighted median ensures each
half carries approximately equal total weight, which tends to produce a more
uniform distribution of palette entries across the pixel population.

### 5.2 In-Place Partition

The `HistItem[]` slice for the chosen box is partitioned **in place** around
the weighted median on the chosen channel. The procedure:

1. Sort (or partial-sort) the slice by the chosen channel value.
2. Walk the sorted slice accumulating weight until the cumulative sum first
   reaches or exceeds `TotalWeight / 2`.
3. The split point `k` is the index where this threshold is crossed; items
   `[Start, Start+k)` form the left child, `[Start+k, Start+Length)` form
   the right child.

The sort need only cover the current box's slice. A full sort is simple and
correct. For large boxes (say, `Length > 512`) an introselect-based
weighted-median-of-medians algorithm can find the split point in O(n), but
a plain `Span<T>.Sort` with a channel-keyed `IComparison` is acceptable for
`MaxColors ≤ 256` since the total number of histogram entries is bounded in
practice.

```csharp
// Pseudocode — sort slice by the chosen channel, then find median split.
static int FindWeightedMedianSplit(
    Span<HistItem> slice, Channel ch, float totalWeight)
{
    slice.Sort((a, b) => GetChannel(a.Color, ch)
                            .CompareTo(GetChannel(b.Color, ch)));

    float half = totalWeight * 0.5f;
    float accumulated = 0f;
    for (int k = 0; k < slice.Length - 1; k++)
    {
        accumulated += slice[k].Weight;
        if (accumulated >= half)
            return k + 1;   // exclusive end of left child
    }
    return slice.Length - 1; // degenerate: all weight in one item
}
```

### 5.3 Degenerate Splits

A split that would produce a child of length 0 must not be emitted. If
`FindWeightedMedianSplit` returns 0 or `slice.Length`, the box should be
marked unsplittable and left in the palette as-is. This can happen when all
items in the box have exactly the same value on the chosen channel (variance
is zero but the argmax still selected it due to floating-point ties). Guard
by checking `SplitPriority == 0` before attempting to split.

### 5.4 Recompute Statistics After Split

After the in-place partition, immediately recompute `ComputeStats` for both
child boxes and store the results back into their `ColorBox` structs. Do not
inherit the parent's centroid or variance — the parent's centroid is not in
general the average of the children's centroids because the weight distribution
may be asymmetric.

---

## 6. Main Algorithm Loop

```
Input:  items[]  — HistItem array (sorted by histogram building)
        maxColors — target palette size (2..256)
Output: boxes[]  — list of ColorBox, one per palette entry

1.  Initialize one box covering the full array [0, items.Length).
    Compute its statistics.

2.  If items.Length <= maxColors:
        Each unique item becomes its own palette entry.
        Return immediately (see Section 7.1).

3.  Insert the initial box into a max-priority queue keyed on SplitPriority.

4.  While box count < maxColors:
    a.  Peek at the highest-priority box.
    b.  If its SplitPriority == 0, stop (all remaining boxes are unsplittable).
    c.  Pop the box from the queue.
    d.  Select split channel = argmax Var_c.
    e.  Compute split index k = FindWeightedMedianSplit(slice, channel, totalWeight).
    f.  Create left child  [Start,   Start+k).
    g.  Create right child [Start+k, Start+Length).
    h.  Compute statistics for both children.
    i.  Push both children onto the priority queue (skip any with SplitPriority==0
        or Length==0, but still count them toward the palette).

5.  Collect all boxes (including those left in the queue) as the palette.
```

The priority queue can be a simple `List<ColorBox>` with a linear scan for
the maximum, or a `PriorityQueue<ColorBox, float>` (.NET 6+) with negated
priority (since `PriorityQueue` is a min-heap). For `MaxColors ≤ 256` and
typical histogram sizes, either approach is fast enough.

---

## 7. Edge Cases

### 7.1 Fewer Unique Colors Than MaxColors

If the number of distinct colors in the histogram (i.e., `items.Length`) is
less than or equal to `MaxColors`, no splitting is needed. Each histogram item
becomes its own palette entry. The centroid of a single-item box is exactly that
item's color, and `SplitPriority == 0`.

### 7.2 Single Color

A single unique color collapses to one box with `Length == 1`. The palette
contains exactly one entry. All pixels map to palette index 0. This is the
correct, trivial result.

### 7.3 Fully Transparent Pixels

Fully transparent pixels (A == 0) have premultiplied `R == G == B == 0`
regardless of their nominal color. If the histogram treats all fully-transparent
entries as a single canonical color `(0, 0, 0, 0)` (which Spec 02 should
specify), they collapse into a single `HistItem` and median cut handles them
naturally.

If the histogram preserves distinct `(r, g, b, 0)` entries (for future
near-transparent color recovery), the alpha channel variance will still drive
them into a low-variance box early on, and the centroid of that box will
correctly reflect `A ≈ 0`. When converting back to RGBA8 (Section 8), pixels
with `A == 0` round to a transparent palette entry.

### 7.4 MaxColors == 1

The algorithm starts with one box covering all items and immediately stops
because `box count == maxColors == 1`. The single palette entry is the
weighted centroid of all pixels — the average color of the image.

### 7.5 MaxColors == 2

One split is performed on the initial box, producing exactly two palette entries.
The split proceeds normally.

---

## 8. Converting a Centroid Back to RGBA8

Each box's `Centroid` is a premultiplied linear-light `FPixel`. The conversion
to a `byte[4]` palette entry proceeds in three steps:

### Step 1 — Un-premultiply

If `Centroid.A > 0`:

```
straight.R = Centroid.R / Centroid.A
straight.G = Centroid.G / Centroid.A
straight.B = Centroid.B / Centroid.A
straight.A = Centroid.A
```

Clamp each straight channel to `[0, 1]` after division to guard against
floating-point overshoot. If `Centroid.A == 0`, output `(0, 0, 0, 0)` — a
fully transparent black.

### Step 2 — Inverse Gamma (linear → sRGB)

Apply the standard sRGB transfer function to each of R, G, B (not A):

```
for each channel c in {R, G, B}:
    if straight_c <= 0.0031308:
        srgb_c = 12.92 * straight_c
    else:
        srgb_c = 1.055 * straight_c^(1/2.4) - 0.055
```

Alpha is already linear (no gamma encoding for alpha in sRGB).

If the caller specified a custom `Gamma` value (not 0), substitute:

```
srgb_c = straight_c ^ (1.0 / Gamma)
```

**(our tunable choice, tune against oracle)** — Use the standard sRGB piecewise
formula as the default. Only switch to a pure power curve when `Gamma != 0`.
The threshold `0.0031308` and the constants `12.92` and `1.055` are specified
by IEC 61966-2-1 (sRGB standard) and are not proprietary.

### Step 3 — Round and Clamp to byte

```
palette[4*i + 0] = (byte) clamp(round(srgb_R * 255), 0, 255)
palette[4*i + 1] = (byte) clamp(round(srgb_G * 255), 0, 255)
palette[4*i + 2] = (byte) clamp(round(srgb_B * 255), 0, 255)
palette[4*i + 3] = (byte) clamp(round(straight_A * 255), 0, 255)
```

Use `MathF.Round(x, MidpointRounding.AwayFromZero)` for reproducibility; plain
`(int)(x + 0.5f)` truncates ties differently across platforms.

---

## 9. Relationship to K-Means Refinement (Spec 04)

The `ColorBox` centroids produced here are the **seed palette** passed to the
Voronoi / k-means refinement stage. Spec 04 will iterate: assign each histogram
item to its nearest palette entry, recompute centroids, repeat until convergence
or iteration limit.

Median cut is not expected to produce a perfect palette; it is expected to
produce a palette that is close enough that k-means converges in few iterations
(typically 3–8 for `MaxColors ≤ 256`).

---

## 10. Contracts — Public and Internal C# Surface

The following types and members are **promised** by this module to callers in
other parts of `PngSmush`. Implementers must match these
signatures exactly so that Spec 04 and the public API layer can compile against
them without modification.

```csharp
namespace PngSmush.Internal;

/// <summary>
/// One bucket in the median-cut tree. Slice [Start, Start+Length) of a shared
/// HistItem[] array. All fields are computed by ColorBox.Compute().
/// </summary>
internal struct ColorBox
{
    public int    Start;
    public int    Length;
    public FPixel Centroid;        // weighted mean, premultiplied linear
    public float  WeightedVarR;
    public float  WeightedVarG;
    public float  WeightedVarB;
    public float  WeightedVarA;
    public float  TotalWeight;
    public float  SplitPriority;

    /// <summary>
    /// (Re)compute all derived fields from the slice of <paramref name="items"/>.
    /// Must be called after every partition.
    /// </summary>
    public static ColorBox Compute(HistItem[] items, int start, int length);

    /// <summary>
    /// Returns true if this box can be split further (SplitPriority > 0 and Length > 1).
    /// </summary>
    public bool IsSplittable { get; }

    /// <summary>
    /// Returns the index of the channel (0=R,1=G,2=B,3=A) with greatest weighted variance.
    /// </summary>
    public int BestSplitChannel { get; }
}

/// <summary>
/// Executes variance-weighted median cut and returns one ColorBox per palette entry.
/// </summary>
internal static class MedianCut
{
    /// <summary>
    /// Partitions <paramref name="items"/> in-place and returns the resulting boxes.
    /// Caller must not modify <paramref name="items"/> while iterating the returned list.
    /// </summary>
    /// <param name="items">Histogram entries, will be reordered in place.</param>
    /// <param name="maxColors">Target palette size, 1..256.</param>
    /// <returns>
    /// List of ColorBox, length in [1, maxColors]. Order is unspecified.
    /// </returns>
    public static List<ColorBox> Cut(HistItem[] items, int maxColors);
}
```

The **public** API layer (`Smush`) converts the list of `ColorBox`
values to `SmushResult.Palette` using the centroid-to-RGBA8
conversion described in Section 8. It does not expose `ColorBox` or `MedianCut`
directly.

---

## 11. Complexity and Performance Notes

| Operation | Complexity |
|---|---|
| Initial statistics | O(N) where N = histogram size |
| Each split (sort-based) | O(k log k) where k = box size at split |
| All splits combined | O(N log N) amortized (similar to quicksort) |
| Priority queue operations | O(P log P) where P = MaxColors ≤ 256 |

For typical inputs (N ≤ 65 536 histogram entries, P ≤ 256) the entire median
cut completes in under 1 ms on modern hardware. No parallelism is needed or
beneficial here; the sort and the statistics recomputation are the hot paths.

Avoid allocating per-box arrays. The items array is shared and mutated in place;
only the `ColorBox` structs themselves (up to 256 of them, each ~48 bytes) are
allocated.

---

## 12. Testing Guidance

Unit tests for this module should cover:

- **Single unique color:** one box, centroid equals that color, palette has 1 entry.
- **Two unique colors, MaxColors=2:** one split, both colors recovered exactly.
- **Uniform grid of colors, MaxColors < grid size:** verify `ColorCount ≤ MaxColors`.
- **Fully transparent image:** palette contains `(0,0,0,0)`, all pixels map to index 0.
- **Mixed alpha:** verify that `A > 0` entries un-premultiply cleanly.
- **MaxColors == 1:** no split, centroid is average color.
- **Oracle comparison:** run `ImageQuant.Quantize` (native) and managed `Smush.Quantize` on the same image; assert palette PSNR ≥ threshold **(our tunable choice, tune against oracle)** and that all pixel indices are valid.

---

*End of Spec 03.*

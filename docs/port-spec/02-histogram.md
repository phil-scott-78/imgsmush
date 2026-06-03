# Spec 02 — Histogram Building

**Series:** ImgSmush clean-room port
**Depends on:** `01-overview.md` (types: `FPixel`, `GammaLut`, `SmushOptions`)
**Consumed by:** `03-median-cut.md`, `04-kmeans.md`

---

## Overview

Before any palette-finding algorithm can run it needs a compact, weighted
description of the colors that appear in the source image. Building that
description — the histogram — is the first concrete computation in the
pipeline. This spec covers:

1. Packing each RGBA8 pixel into a single `uint` key and accumulating counts
   in a dictionary.
2. An optional importance-weighting hook (edge map), stubbed as a no-op in
   Phase 1.
3. Posterization: dropping low-order bits per channel to shrink the
   histogram at higher speed settings.
4. Finalizing the raw counts into a `HistItem[]` array where each entry holds
   a gamma-corrected, premultiplied floating-point color and a pair of weights.

---

## 1. Input Contract

```
Build(ReadOnlySpan<byte> rgba, int width, int height,
      SmushOptions opts)
    -> HistItem[]
```

- `rgba` is tightly-packed `R G B A` bytes, row-major, exactly `width * height * 4` bytes.
- `opts` carries `Speed` (1..10) and `Gamma`.
- The caller has already validated dimensions and buffer length (see
  `Smush.Quantize`).

---

## 2. Packing a Pixel into a `uint` Key

Each pixel is represented as a single 32-bit unsigned integer so it can be
used as a dictionary key without heap allocation.

```
key = (R << 24) | (G << 16) | (B << 8) | A
```

This packing is little-endian-agnostic and is purely an internal detail; no
external API observes the bit layout.

### 2.1 Per-Row Span Slicing

Iterating row-by-row with `MemoryMarshal.Cast` and fixed-size spans avoids
bounds-check overhead and keeps prefetch-friendly access patterns:

```csharp
// Sketch — not the full implementation.
var pixels = MemoryMarshal.Cast<byte, uint>(rgba);  // reinterpret as packed RGBA uint
// Note: the cast treats bytes as little-endian uint on the current platform,
// so key packing must match the platform byte order OR we use explicit byte reads.
```

Because .NET `MemoryMarshal.Cast<byte,uint>` produces values in
*platform byte order*, the safest approach is to read the four bytes
explicitly to guarantee `R` is always in the most-significant byte:

```csharp
// Per-pixel, index i in the original byte span:
uint key = ((uint)rgba[i]     << 24)   // R
         | ((uint)rgba[i + 1] << 16)   // G
         | ((uint)rgba[i + 2] <<  8)   // B
         |  (uint)rgba[i + 3];         // A
```

Even with explicit byte indexing, iterating over a `ReadOnlySpan<byte>`
sliced to each row keeps the JIT's auto-vectorizer happy, because the span
slice communicates the inner-loop trip count.

Recommended loop structure:

```csharp
for (int row = 0; row < height; row++)
{
    var rowSpan = rgba.Slice(row * width * 4, width * 4);
    for (int col = 0; col < rowSpan.Length; col += 4)
    {
        uint key = BuildKey(rowSpan, col, posterizeMask);
        float importance = importanceMap?.GetWeight(row, col / 4) ?? 1f;
        counts.TryGetValue(key, out float existing);
        counts[key] = existing + importance;
    }
}
```

### 2.2 Dictionary Choice

Use `Dictionary<uint, float>` (value = accumulated weight). A `uint` key is
value-type equality; no custom comparer is needed. Pre-allocate with an
estimated capacity to reduce rehashing:

```
initialCapacity = min(width * height, 1 << 20)   // cap at ~1 M entries
```

This is a tunable constant — it trades upfront memory for fewer rehashes.
(our tunable choice, tune against oracle)

---

## 3. Posterization by Speed

At higher speeds the histogram is reduced by zeroing the low-order bits of
each channel before hashing. Colors that differ only in those bits collapse
to the same bucket. This is called *posterization* because it is equivalent
to reducing channel precision.

### 3.1 The Speed-to-Bits-Dropped Mapping

| Speed | Bits dropped per channel | Effective channel precision |
|-------|-------------------------|-----------------------------|
| 1     | 0                       | 8 bits (full)               |
| 2     | 0                       | 8 bits                      |
| 3     | 0                       | 8 bits                      |
| 4     | 1                       | 7 bits                      |
| 5     | 1                       | 7 bits                      |
| 6     | 2                       | 6 bits                      |
| 7     | 2                       | 6 bits                      |
| 8     | 3                       | 5 bits                      |
| 9     | 3                       | 5 bits                      |
| 10    | 4                       | 4 bits                      |

*(our tunable choice, tune against oracle)*

Rationale: speeds 1-3 prioritize quality and pay the full histogram cost.
Speed 4 (the default) drops one bit — a mild trade. Each pair of speed steps
thereafter drops one more bit, reaching 4-bit per channel at speed 10, which
limits the histogram to at most 16^4 = 65 536 buckets regardless of image
size.

### 3.2 Applying the Mask

```csharp
// Precompute once before the pixel loop.
int bitsDropped = BitsDroppedForSpeed(opts.Speed);  // 0..4
byte channelMask = (byte)(0xFF << bitsDropped);     // e.g. 0xF0 for 4 bits dropped

// Inside the pixel loop, before packing the key:
byte r = (byte)(rawR & channelMask);
byte g = (byte)(rawG & channelMask);
byte b = (byte)(rawB & channelMask);
byte a = (byte)(rawA & channelMask);
uint key = ((uint)r << 24) | ((uint)g << 16) | ((uint)b << 8) | a;
```

The posterized key is used *only* for histogram accumulation. The actual
representative color stored in the `HistItem` is the *posterized* value as
well — it is what drives palette selection. When the palette is mapped back
to pixels during remapping, the unmodified original pixels are compared
against the palette entries using their full precision.

---

## 4. Importance Weighting (Phase 1: No-Op Stub)

An importance weight allows certain pixels to count more than others, for
example pixels on edges or highly-saturated regions. This capability is
reserved for a later phase; in Phase 1 every pixel has uniform weight 1.0f.

### 4.1 Interface

```csharp
/// <summary>
/// Supplies a per-pixel importance weight in [0, ∞).
/// A value of 1.0 is neutral (equivalent to not using the map).
/// </summary>
public interface IImportanceMap
{
    /// <param name="row">Zero-based pixel row.</param>
    /// <param name="col">Zero-based pixel column.</param>
    float GetWeight(int row, int col);
}
```

The histogram builder accepts an `IImportanceMap?` parameter. When `null`,
all weights are 1.0f (the no-op stub). The loop above already shows this
pattern with `importanceMap?.GetWeight(...) ?? 1f`.

### 4.2 Phase 1 Behavior

- Pass `null` for the importance map in all Phase 1 call sites.
- The interface is defined now so that future edge-map integration is a
  drop-in; the histogram builder's signature does not need to change.
- Dithering-quality edge maps are **deferred to a later phase**.

---

## 5. Finalizing: `HistItem[]`

After accumulating all pixel weights into the dictionary, convert the raw
entries into the typed `HistItem` array consumed by the palette-finding
algorithms.

### 5.1 `FPixel` — Gamma-Corrected, Premultiplied Color

`FPixel` (defined in `01-overview.md`) is a `System.Numerics.Vector4` where
`(X, Y, Z, W) = (R, G, B, A)` in the **linear-light, premultiplied** color
space used throughout the internal pipeline. The conversion from an 8-bit
posterized RGBA key is:

```
linearR = GammaLut[posterizedR]        // apply gamma expansion
linearG = GammaLut[posterizedG]
linearB = GammaLut[posterizedB]
linearA = posterizedA / 255.0f         // alpha stays linear [0,1]

premultR = linearR * linearA
premultG = linearG * linearA
premultB = linearB * linearA

FPixel = Vector4(premultR, premultG, premultB, linearA)
```

#### 5.1.1 GammaLut

`GammaLut` is a 256-entry `float[]` built once at pipeline startup
(see `01-overview.md`). When `opts.Gamma == 0`, the sRGB transfer function
is used:

```
if (byte_value / 255.0 <= 0.04045)
    linear = byte_value / 255.0 / 12.92
else
    linear = ((byte_value / 255.0 + 0.055) / 1.055) ^ 2.4
```

When `opts.Gamma > 0` it is a simple power curve `(byte_value / 255.0) ^ opts.Gamma`.

The LUT is indexed by the *posterized* byte value (0..255); entries for
values zeroed by the posterization mask are computed but never accessed in
the hot loop — the mask guarantees the low bits are zero before lookup, so
the lookup result is still correct (same as its nearest representable
posterized value).

### 5.2 `HistItem` Structure

```csharp
public struct HistItem
{
    /// <summary>
    /// Gamma-corrected, premultiplied linear-light color.
    /// </summary>
    public FPixel Color;

    /// <summary>
    /// Total pixel weight for this entry (sum of importance weights).
    /// Initialized from the accumulated dictionary count / importance sum.
    /// </summary>
    public float Weight;

    /// <summary>
    /// Adjusted weight used by palette-finding algorithms. Initially equal
    /// to Weight; modified during median-cut and k-means passes (e.g. to
    /// apply gamma-based frequency emphasis or to normalize across the
    /// histogram). Kept separate so the original Weight is always available
    /// for quality scoring.
    /// </summary>
    public float AdjustedWeight;
}
```

### 5.3 Finalization Loop (Pseudocode)

```
histItems = new HistItem[counts.Count]
totalPixels = width * height   // used for weight normalization if desired
i = 0
foreach (kvp in counts)
    key   = kvp.Key
    count = kvp.Value          // accumulated importance sum

    // Unpack posterized channel bytes from key
    r = (byte)(key >> 24)
    g = (byte)(key >> 16)
    b = (byte)(key >>  8)
    a = (byte)(key)

    // Gamma-expand and premultiply
    color = BuildFPixel(r, g, b, a, gammaLut)

    // Normalize weight: raw count as-is in Phase 1.
    // (Normalization by totalPixels is a later option; kept raw for now
    //  so downstream algorithms see absolute frequencies.)
    weight = count

    histItems[i] = HistItem { Color = color, Weight = weight, AdjustedWeight = weight }
    i++

return histItems
```

#### 5.4 Weight Normalization Consideration

Keeping weights as raw pixel counts (not divided by total pixels) means that
a 1000×1000 image has weights summing to ~1 000 000 while a 10×10 image
sums to ~100. The palette algorithms in specs 03 and 04 must therefore
operate on relative weights (they use weighted averages, not absolute sums).
This is the recommended approach; it avoids a division pass and keeps the
count semantics clear. *(our tunable choice, tune against oracle)*

---

## 6. Degenerate Cases

| Situation | Behavior |
|-----------|----------|
| Fully transparent image (all A = 0) | All pixels posterize to the same key when alpha is posterized; the histogram may collapse to a single entry. Finalize normally; palette algorithms must handle a single-entry histogram gracefully. |
| All pixels identical | Dictionary has exactly one entry; `HistItem[]` length 1. |
| Very large image, `Speed = 1` | Up to `width * height` histogram entries. The initial capacity cap (§2.2) limits pre-allocation; the dictionary will grow as needed. |
| `MaxColors` larger than histogram entries | The histogram itself bounds the palette size from above; palette algorithms must not request more clusters than `HistItem[]` length. |

---

## 7. Contracts

The following C# types and methods are introduced by this spec area. Other
spec documents and implementers should align to these names and signatures.

```csharp
namespace ImgSmush;

// Importance weighting interface (Phase 1: always pass null)
public interface IImportanceMap
{
    float GetWeight(int row, int col);
}

// One entry in the finalized histogram
public struct HistItem
{
    public FPixel Color;         // Vector4, linear premultiplied
    public float Weight;
    public float AdjustedWeight;
}

// The histogram builder — sole public surface of this spec area
internal static class HistogramBuilder
{
    /// <summary>
    /// Build a histogram from an RGBA8 image.
    /// </summary>
    /// <param name="rgba">Tightly-packed RGBA8 pixels.</param>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <param name="opts">Quantization options (Speed, Gamma used here).</param>
    /// <param name="gammaLut">Pre-built 256-entry gamma expansion table.</param>
    /// <param name="importanceMap">
    ///     Optional per-pixel weight map; pass null for uniform weights.
    /// </param>
    /// <returns>
    ///     Flat array of unique color entries, ready for median-cut / k-means.
    /// </returns>
    public static HistItem[] Build(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        SmushOptions opts,
        float[] gammaLut,
        IImportanceMap? importanceMap = null);
}
```

### Dependency Notes

- `FPixel` and `GammaLut`-building are owned by `01-overview.md`; this spec
  only *uses* them.
- `HistItem[]` is the exclusive input to `HistogramBuilder` consumers
  (`03-median-cut.md`, `04-kmeans.md`); those specs must not call
  `HistogramBuilder` directly — they receive the array from the orchestrator
  in `Smush`.
- `IImportanceMap` is placed in the public namespace because a future public
  API may expose it; `HistogramBuilder` itself stays `internal`.

---

## 8. Performance Notes

- The hot path (§2) is a tight dictionary insertion loop over a byte span.
  Avoid boxing, LINQ, and heap allocation inside the loop.
- `Dictionary<uint, float>` is preferred over `Dictionary<uint, int>` because
  importance weights are `float`; keeping a single dictionary type avoids
  conversion. When the importance map is null, `1f` additions produce exact
  integer values in float, so count semantics are preserved up to ~16 million
  pixels per bucket (well within float precision).
- If profiling shows dictionary overhead dominates, a flat array + radix sort
  can replace the dictionary for the `Speed >= 8` posterized case (at most
  65 536 buckets), but this optimization is **deferred**; the dictionary
  approach is the baseline.
- `BitsDroppedForSpeed` is a pure function of `Speed`; compute it once before
  entering the row loop.

---

## 9. Testing Guidance

The `HistogramBuilder.Build` method should be covered by unit tests that are
independent of the native oracle. Suggested cases:

1. **1×1 opaque red pixel** — histogram has exactly one entry; color matches
   expected linearized red with full alpha premultiplication.
2. **2×1 pixels, same color** — one entry with `Weight = 2`.
3. **2×1 pixels, distinct colors** — two entries, each weight 1.
4. **Posterization collapse** — two colors differing only in the low bit of R;
   at `Speed = 4` (1 bit dropped) they should merge into one entry with
   weight 2; at `Speed = 1` they should remain two entries.
5. **All-transparent black** — single entry, color = `Vector4(0, 0, 0, 0)`.
6. **Large synthetic image** — verify `HistItem[]` length does not exceed
   `min(width*height, 256^4)` and that weight sum equals `width * height`
   (uniform importance).

Integration tests may run the full managed pipeline against the native oracle
on real images and compare output palette quality (see oracle test harness in
`tests/`).

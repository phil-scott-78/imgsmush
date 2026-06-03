# Spec 07 — VP8 Lossy: Color, Intra Prediction, Transforms, Quantization

**Document status:** design spec for implementers of `src/ImgSmush`, documenting the code that already exists.
**Depends on:** Spec 06 (WebP container / RIFF framing and the VP8 bitstream/boolean-coder layer that consumes the data structures defined here).
**Does not depend on:** any GPL or copyleft source. libwebp, `dwebp`, and ImageSharp are used only as black-box test oracles; none of their source is read or transcribed.

**Clean-room note:** Every algorithm below is written from three public specifications:

- **RFC 6386** — *VP8 Data Format and Decoding Guide* (the VP8 lossy codec). Sections cited inline: §12.2 (intra prediction), §14.1 (dequantization tables), §14.3 (inverse DCT / WHT).
- **WebP Lossless Bitstream Specification** (VP8L) — cited where the lossy and lossless paths share container framing; the transforms in this document are VP8 (lossy), not VP8L.
- **WebP Container Specification** — for how the VP8 chunk produced from these primitives is framed.

The one place where this spec follows an implementation convention rather than a normative spec is the **RGB↔YCbCr integer coefficients**: BT.601 is the normative color model, but the specific Q16 (forward) and Q6 (inverse) fixed-point integer coefficients are libwebp's well-known rounding of BT.601. They are used so our YUV decodes back consistently in *any* conforming decoder; the coefficients are treated as a fixed numeric convention (an interop constant), not copied code. This is called out explicitly in the source headers and again in §2 below.

---

## 1. Scope

This document specifies the four lowest-level numeric primitives of the VP8 lossy encode path, exactly as implemented in:

| Source file | Public surface documented here |
|---|---|
| `src/ImgSmush/Internal/Webp/Vp8Color.cs` | `Vp8YuvImage`, `Vp8Color` — BT.601 RGB↔YCbCr 4:2:0, macroblock-multiple edge padding |
| `src/ImgSmush/Internal/Webp/Vp8Predict.cs` | `Vp8IntraMode`, `Vp8Predict` — whole-block 16×16 luma + 8×8 chroma intra prediction (DC/V/H/TM) |
| `src/ImgSmush/Internal/Webp/Vp8Transform.cs` | `Vp8Transform` — forward/inverse 4×4 DCT and Walsh–Hadamard transform (WHT) |
| `src/ImgSmush/Internal/Webp/Vp8Quant.cs` | `Vp8Quant` — DC/AC q-lookup tables and Y1/Y2/UV step derivation, quantize/dequantize |

These four pieces are pure numeric kernels: no I/O, no bitstream, no boolean coder. They are consumed by the macroblock loop and the boolean-entropy writer specified in Spec 06.

**In scope:**

- BT.601 limited-range RGB→Y, RGB→U/V (subsampled 4:2:0) and inverse YCbCr→RGB using libwebp's integer coefficients.
- Edge replication that pads the visible image out to whole 16×16 macroblocks.
- Whole-block intra prediction for the four whole-block modes (DC, Vertical, Horizontal, TrueMotion) at both block sizes (16 and 8), with the 127/129 border convention.
- The forward and inverse 4×4 DCT, and the forward and inverse 4×4 WHT (the "Y2" luma-DC transform).
- The `dc_qlookup` / `ac_qlookup` tables and derivation of the six step sizes (Y1 DC/AC, Y2 DC/AC, UV DC/AC).
- Round-to-nearest scalar quantize and the decoder-exact `level * step` dequantize.

**Explicitly deferred / out of scope (noted where relevant):**

- **B_PRED** (the per-4×4 luma intra mode, RFC 6386 §12.3) **is implemented** (§4.6): `Vp8Predict.PredictSubBlock` provides the ten 4×4 sub-block modes, and `Vp8Encoder` picks B_PRED versus whole-block 16×16 luma by a rate-distortion decision (Spec 08 §6.4). Chroma prediction remains whole-block 8×8 only.
- Inter prediction / motion (VP8 supports only intra in this encoder — every frame is a key frame).
- The in-loop deblocking filter is signalled only (the decoder applies RFC §15), and the five per-block-type quantizer deltas are left at zero. (**Segmentation is implemented** — up to four activity-based segments with per-segment quantizers, Spec 08 §6.6 — and rate-distortion trellis quantization is layered on the round-to-nearest quantizer, §6.3.)
- The boolean entropy coder, token probabilities, and macroblock header serialization (Spec 06).

---

## 2. Contracts

The C# types and signatures these files expose are copied verbatim from the source so callers and other specs can align. Implementation details follow in §3–§6.

```csharp
namespace ImgSmush.Internal.Webp;

/// <summary>
/// A VP8 planar YCbCr 4:2:0 image: a full-resolution luma plane plus half-resolution
/// chroma planes, padded out to whole 16x16 macroblocks by edge replication so partial
/// macroblocks at the right/bottom edges are always complete. The visible
/// Width/Height are what the decoder crops to.
/// </summary>
internal sealed class Vp8YuvImage
{
    internal Vp8YuvImage(int width, int height);

    internal int Width  { get; }   // visible width
    internal int Height { get; }   // visible height
    internal int MbWidth  { get; } // (width  + 15) / 16
    internal int MbHeight { get; } // (height + 15) / 16
    internal int PaddedWidth  { get; } // MbWidth  * 16
    internal int PaddedHeight { get; } // MbHeight * 16
    internal int ChromaWidth  { get; } // PaddedWidth  / 2
    internal int ChromaHeight { get; } // PaddedHeight / 2
    internal byte[] Y { get; }     // PaddedWidth  x PaddedHeight
    internal byte[] U { get; }     // ChromaWidth  x ChromaHeight (Cb)
    internal byte[] V { get; }     // ChromaWidth  x ChromaHeight (Cr)
}

/// <summary>RGB &lt;-&gt; YCbCr 4:2:0 conversion for the VP8 lossy path (BT.601 limited range).</summary>
internal static class Vp8Color
{
    internal static Vp8YuvImage FromRgba(ReadOnlySpan<byte> rgba, int width, int height);

    internal static int RgbToY(int r, int g, int b);
    internal static int RgbSumToU(int sumR, int sumG, int sumB);
    internal static int RgbSumToV(int sumR, int sumG, int sumB);
    internal static (byte R, byte G, byte B) YuvToRgb(int y, int u, int v);
}

/// <summary>Whole-block intra prediction modes (RFC 6386 §16.1 order).</summary>
internal enum Vp8IntraMode
{
    Dc = 0,
    Vertical = 1,
    Horizontal = 2,
    TrueMotion = 3,
}

/// <summary>VP8 whole-block intra prediction for 16x16 luma and 8x8 chroma blocks (RFC 6386 §12.2).</summary>
internal static class Vp8Predict
{
    internal static void Predict(
        Vp8IntraMode mode,
        int size,                  // 16 for luma, 8 for chroma
        ReadOnlySpan<byte> above,  // size reconstructed pixels above
        ReadOnlySpan<byte> left,   // size reconstructed pixels left
        int aboveLeft,             // above-left corner pixel
        bool hasAbove,             // false at the top edge
        bool hasLeft,              // false at the left edge
        Span<byte> output);        // size x size predicted block, row-major
}

/// <summary>The VP8 4x4 integer transforms (RFC 6386 §14): DCT for residuals, WHT for the Y2 block.</summary>
internal static class Vp8Transform
{
    internal static void ForwardDct(ReadOnlySpan<int> input, Span<int> output);  // encoder choice
    internal static void InverseDct(ReadOnlySpan<int> input, Span<int> output);  // RFC §14.3, decoder-exact
    internal static void ForwardWht(ReadOnlySpan<int> input, Span<int> output);  // encoder choice
    internal static void InverseWht(ReadOnlySpan<int> input, Span<int> output);  // RFC §14.3, decoder-exact
}

/// <summary>VP8 quantization (RFC 6386 §14.1). A base quantizer index in [0,127] selects per-block-type steps.</summary>
internal readonly struct Vp8Quant
{
    internal int Y1Dc { get; }  internal int Y1Ac { get; }
    internal int Y2Dc { get; }  internal int Y2Ac { get; }
    internal int UvDc { get; }  internal int UvAc { get; }

    internal static Vp8Quant ForBaseIndex(int baseQIndex);          // build the six steps
    internal static int Quantize(int coefficient, int step);       // round-to-nearest, encoder choice
    internal static int Dequantize(int level, int step);           // level * step, decoder-exact
}
```

### 2.1 The decoder-exact / encoder-choice split

A recurring design invariant runs through all four files and must be preserved by any reimplementation:

- **Decoder-exact** operations (`InverseDct`, `InverseWht`, `Dequantize`, and the q-lookup tables) are transcribed directly from RFC 6386. They define how a conforming decoder reconstructs pixels, so the encoder *must* reconstruct identically — these are not free to vary.
- **Encoder-choice** operations (`ForwardDct`, `ForwardWht`, `Quantize`, and the exact RGB→YUV rounding) are the encoder's own. Any forward transform / rounding that reconstructs well after `Dequantize` + the spec inverse is a valid encoder. The chosen constants here happen to match libwebp's forward kernels (a quality decision), but correctness depends only on the inverse path matching the spec.

This is why prediction (§4) is described as "byte-identical to the decoder": the encoder predicts from the *reconstructed* neighbours the decoder will see, not from the original pixels, so the prediction residual the encoder transforms is the same residual the decoder adds back.

---

## 3. RGB ↔ YCbCr 4:2:0 — `Vp8Color` and `Vp8YuvImage`

### 3.1 `Vp8YuvImage` — the padded planar container

`Vp8YuvImage` holds one VP8 frame's pixel data as three separate byte planes. The constructor derives all plane geometry from the visible `width`/`height`:

```csharp
MbWidth      = (width  + 15) / 16;   // round up to whole macroblocks
MbHeight     = (height + 15) / 16;
PaddedWidth  = MbWidth  * 16;        // luma plane width,  multiple of 16
PaddedHeight = MbHeight * 16;        // luma plane height, multiple of 16
ChromaWidth  = PaddedWidth  / 2;     // 4:2:0 -> half resolution each axis
ChromaHeight = PaddedHeight / 2;
Y = new byte[PaddedWidth  * PaddedHeight];
U = new byte[ChromaWidth  * ChromaHeight];
V = new byte[ChromaWidth  * ChromaHeight];
```

Key properties:

- **Padding to macroblock multiples.** VP8 codes whole 16×16 macroblocks. A 17×17 image becomes a 32×32 luma plane (2×2 macroblocks); the padded region is filled by edge replication (§3.3) so every macroblock is complete and the transform/prediction kernels never read past plane bounds. `Width`/`Height` remain the *visible* dimensions the container reports and the decoder crops to.
- **4:2:0 chroma subsampling.** One chroma sample (Cb in `U`, Cr in `V`) per 2×2 luma block. Because `PaddedWidth`/`PaddedHeight` are multiples of 16, `ChromaWidth`/`ChromaHeight` are multiples of 8, i.e. exactly the 8×8 chroma block of each macroblock.
- **Plane layout.** Each plane is a flat row-major `byte[]`. Luma pixel `(x, y)` is at `Y[y * PaddedWidth + x]`; chroma sample `(cx, cy)` is at `U[cy * ChromaWidth + cx]` / `V[...]`.

### 3.2 Color model and fixed-point convention

The conversion is **BT.601 limited (studio) range**. BT.601 is the normative authority. The integer coefficients below are libwebp's Q16 (forward) and Q6 (inverse) fixed-point approximations — used verbatim as interop constants so the produced YUV reconstructs identically in any conforming BT.601 decoder.

Fixed-point scales (from the source):

```csharp
private const int YuvFix  = 16;            // RGB->YUV fixed-point fractional bits (Q16)
private const int YuvHalf = 1 << (YuvFix - 1);  // = 32768, rounding half
private const int YuvFix2 = 6;             // YUV->RGB fixed-point fractional bits (Q6)
```

### 3.3 `FromRgba` — packing RGBA into the padded planes

`FromRgba(ReadOnlySpan<byte> rgba, int width, int height)` takes a tightly-packed `R,G,B,A` buffer (`width*height*4` bytes, row-major; alpha is ignored — lossy VP8 has no alpha) and returns a fully populated `Vp8YuvImage`. Two passes:

**Pass 1 — luma, per pixel, edge-replicated.** For every padded luma coordinate `(px, py)` in `[0, PaddedWidth) × [0, PaddedHeight)`:

```
sy = py < height ? py : height - 1      // clamp row into the visible image
sx = px < width  ? px : width  - 1      // clamp col into the visible image
o  = (sy * width + sx) * 4              // source RGBA offset
Y[py * PaddedWidth + px] = RgbToY(rgba[o], rgba[o+1], rgba[o+2])
```

The clamp `sx = min(px, width-1)`, `sy = min(py, height-1)` is the edge replication: padded columns/rows beyond the visible image copy the last visible column/row (the right/bottom edge pixel).

**Pass 2 — chroma, one sample per 2×2 block.** For every chroma coordinate `(cx, cy)` in `[0, ChromaWidth) × [0, ChromaHeight)`, sum the four RGB values of the corresponding 2×2 luma footprint (each of the four positions independently edge-clamped exactly as in pass 1), then convert the **sum** (not the average) to U and V:

```
sumR = sumG = sumB = 0
for dy in {0,1}, dx in {0,1}:
    py = cy*2 + dy ; sy = min(py, height-1)
    px = cx*2 + dx ; sx = min(px, width -1)
    o  = (sy * width + sx) * 4
    sumR += rgba[o] ; sumG += rgba[o+1] ; sumB += rgba[o+2]
U[cy*ChromaWidth + cx] = RgbSumToU(sumR, sumG, sumB)
V[cy*ChromaWidth + cx] = RgbSumToV(sumR, sumG, sumB)
```

The 2×2 average (`>>2`) is folded into the chroma fixed-point rounding rather than computed separately — see `ClipUv` in §3.5. This avoids a separate divide and keeps full precision.

### 3.4 Forward conversion — `RgbToY`, `RgbSumToU`, `RgbSumToV`

**Luma (one pixel, Q16):**

```csharp
internal static int RgbToY(int r, int g, int b)
{
    int luma = (16839 * r) + (33059 * g) + (6420 * b);
    return (luma + YuvHalf + (16 << YuvFix)) >> YuvFix;
}
```

- Coefficients `16839 / 33059 / 6420` are the BT.601 luma weights `(0.2569, 0.5044, 0.0980)` scaled by 2^16 ≈ the studio-range `Y = 16 + 0.257R + 0.504G + 0.098B` form.
- `+ YuvHalf` (= 32768) is round-to-nearest for the `>>16`.
- `+ (16 << YuvFix)` adds the BT.601 luma pedestal (black level 16) in Q16 before the shift, yielding the limited-range `[16, 235]`-nominal Y.

**Chroma (sum of a 2×2 block, Q16):**

```csharp
internal static int RgbSumToU(int sumR, int sumG, int sumB)
{
    int u = (-9719 * sumR) - (19081 * sumG) + (28800 * sumB);
    return ClipUv(u);
}

internal static int RgbSumToV(int sumR, int sumG, int sumB)
{
    int v = (28800 * sumR) - (24116 * sumG) - (4684 * sumB);
    return ClipUv(v);
}
```

- These are the BT.601 `Cb`/`Cr` weights scaled by 2^16, applied to the **summed** RGB of four pixels. Because the input is already the 2×2 sum, the effective per-pixel coefficient is the table value, and the `>>2` average is deferred into `ClipUv`.
- Cb (`U`) uses the standard `(-0.148, -0.291, 0.439)`-style weights; Cr (`V`) uses `(0.439, -0.368, -0.071)`. The `28800` shared by both is the `0.5`-class chroma scale.

### 3.5 Rounding / clipping helpers

```csharp
private static int ClipUv(int uv)
{
    // Average over the 2x2 block (>>2) folded into the fixed-point shift (>>16).
    int result = (uv + (YuvHalf << 2) + (128 << (YuvFix + 2))) >> (YuvFix + 2);
    return result < 0 ? 0 : result > 255 ? 255 : result;
}
```

- The total right shift is `YuvFix + 2 = 18`: `16` undoes the Q16 fixed point, and the extra `+2` divides by 4 — the 2×2 average that pass 2 deliberately did not perform.
- `(YuvHalf << 2)` = `32768 << 2` is the round-to-nearest half scaled to match the 18-bit shift.
- `(128 << (YuvFix + 2))` adds the chroma bias of 128 (neutral grey for Cb/Cr) before the shift.
- Result is clamped to `[0, 255]`.

### 3.6 Inverse conversion — `YuvToRgb` (Q6)

Provided for the test/oracle round-trip path (and any decoder-side reconstruction). This is libwebp's Q6 (`YuvFix2 = 6`) inverse:

```csharp
internal static (byte R, byte G, byte B) YuvToRgb(int y, int u, int v)
{
    int y1 = MultHi(y, 19077);
    int r  = y1 + MultHi(v, 26149) - 14234;
    int g  = y1 - MultHi(u, 6419) - MultHi(v, 13320) + 8708;
    int b  = y1 + MultHi(u, 33050) - 17685;
    return ((byte)Clip8(r), (byte)Clip8(g), (byte)Clip8(b));
}

private static int MultHi(int v, int coeff) => (v * coeff) >> 8;   // high-half fixed mult

private static int Clip8(int v)
{
    int shifted = v >> YuvFix2;        // undo the Q6 scale
    return shifted < 0 ? 0 : shifted > 255 ? 255 : shifted;
}
```

- `MultHi(v, coeff) = (v * coeff) >> 8` is the high-half fixed-point multiply (libwebp's `MULT_HI`).
- The constants `19077 / 26149 / 6419 / 13320 / 33050` are the inverse BT.601 matrix; the additive offsets `-14234 / +8708 / -17685` fold in the limited-range pedestal removal and chroma de-bias.
- `Clip8` applies the final `>> YuvFix2` (= `>>6`) and clamps to a byte.

This inverse is **not** the bit-for-bit inverse of the forward (forward is Q16, inverse is Q6 — different scales). It is libwebp's matching decode-side approximation; it is what the round-trip test uses to bound reconstruction error, and what a conforming decoder produces.

### 3.7 BT.601 / forward-coefficient table

| Direction | Output | Coefficients (× input) | Offset terms | Shift |
|---|---|---|---|---|
| Forward (Q16) | Y | `16839·R + 33059·G + 6420·B` | `+ 32768 + (16<<16)` | `>>16` |
| Forward (Q16) | U/Cb (2×2 sum) | `-9719·ΣR - 19081·ΣG + 28800·ΣB` | `+ (32768<<2) + (128<<18)` | `>>18` |
| Forward (Q16) | V/Cr (2×2 sum) | `28800·ΣR - 24116·ΣG - 4684·ΣB` | `+ (32768<<2) + (128<<18)` | `>>18` |
| Inverse (Q6) | R | `19077·Y' + 26149·V'` | `- 14234`, then `>>6` | `MultHi >>8`, final `>>6` |
| Inverse (Q6) | G | `19077·Y' - 6419·U' - 13320·V'` | `+ 8708`, then `>>6` | as above |
| Inverse (Q6) | B | `19077·Y' + 33050·U'` | `- 17685`, then `>>6` | as above |

(`Y' = MultHi(Y,19077)` etc.; `>>18` = `>>(YuvFix+2)`.)

---

## 4. Whole-block intra prediction — `Vp8Predict` (RFC 6386 §12.2)

### 4.1 Modes and block sizes

`Vp8IntraMode` enumerates the four whole-block prediction modes in RFC 6386 §16.1 order:

| Value | Mode | Meaning |
|---|---|---|
| 0 | `Dc` | Fill the block with one DC (average) value |
| 1 | `Vertical` | Copy the row above down each column |
| 2 | `Horizontal` | Copy the left column across each row |
| 3 | `TrueMotion` | Gradient: `left[r] + above[c] - aboveLeft`, clamped |

`Predict` handles both block sizes through the `size` parameter: **16** for the 16×16 luma block, **8** for each 8×8 chroma (U and V) block. The same four modes serve both; VP8 uses identical whole-block prediction math at both sizes (only the DC normalization shift differs, §4.4).

These four whole-block modes serve all 16×16 luma and 8×8 chroma blocks. The per-4×4 **luma** sub-block modes (`B_DC_PRED`…`B_HU_PRED`) are a separate path, specified in §4.6.

### 4.2 Neighbour inputs and the 127/129 border convention

`Predict` operates on **reconstructed** neighbours — the exact pixels the decoder will have already reconstructed — so encoder and decoder predict identically (the decoder-exact invariant, §2.1). The caller supplies:

- `above` — the `size` reconstructed pixels in the row directly above the block.
- `left` — the `size` reconstructed pixels in the column directly to the left.
- `aboveLeft` — the single reconstructed above-left corner pixel.
- `hasAbove` / `hasLeft` — whether a *real* reconstructed neighbour exists on that side (false at the top / left frame edge).

**Border convention (RFC 6386 §12.2).** At a frame edge there are no reconstructed neighbours, and VP8 defines fixed substitute values:

- the (missing) row **above** reads as **127**,
- the (missing) column **left** reads as **129**.

This convention is **baked into the neighbour arrays by the caller** — i.e. when `hasAbove` is false the caller fills `above[]` (and typically `aboveLeft`) with 127, and when `hasLeft` is false the caller fills `left[]` with 129. `Vp8Predict` itself does **not** synthesize 127/129; it consumes whatever the caller placed in `above`/`left`. The boolean flags `hasAbove`/`hasLeft` inside `Predict` affect **only** the DC average (§4.4) — they select which neighbours contribute to the mean, and gate the all-edge fallback of 128.

This division of labour matters for a reimplementation: V, H, and TM read the arrays directly, so the 127/129 values flow through them automatically via the caller-prepared borders; DC instead branches on the flags.

### 4.3 The four prediction kernels

```csharp
internal static void Predict(
    Vp8IntraMode mode, int size,
    ReadOnlySpan<byte> above, ReadOnlySpan<byte> left, int aboveLeft,
    bool hasAbove, bool hasLeft, Span<byte> output)
{
    switch (mode)
    {
        case Vp8IntraMode.Dc:
            output.Slice(0, size * size).Fill((byte)DcValue(size, above, left, hasAbove, hasLeft));
            break;

        case Vp8IntraMode.Vertical:
            for (int r = 0; r < size; r++)
                above.Slice(0, size).CopyTo(output.Slice(r * size, size));
            break;

        case Vp8IntraMode.Horizontal:
            for (int r = 0; r < size; r++)
                output.Slice(r * size, size).Fill(left[r]);
            break;

        case Vp8IntraMode.TrueMotion:
            for (int r = 0; r < size; r++)
            {
                int rowBase = r * size;
                int leftR = left[r];
                for (int c = 0; c < size; c++)
                {
                    int v = leftR + above[c] - aboveLeft;
                    output[rowBase + c] = (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
                }
            }
            break;

        default:
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown intra mode.");
    }
}
```

- **DC (mode 0):** every output pixel is the single `DcValue(...)` (§4.4); the block is a flat fill.
- **Vertical (mode 1):** each output row is a copy of `above[0..size]`. Column `c` takes `above[c]` regardless of row — the row above is "smeared" downward.
- **Horizontal (mode 2):** each output row `r` is filled with the scalar `left[r]` — the left column is smeared rightward.
- **TrueMotion (mode 3):** `output[r][c] = clamp(left[r] + above[c] - aboveLeft, 0, 255)`. This is the VP8 "TM" predictor: it propagates the gradient implied by the top-left corner, adding the horizontal change (`above[c] - aboveLeft`) to each left-edge pixel. Clamped to a byte.

Output is row-major, `size*size` bytes.

### 4.4 DC value derivation — `DcValue`

```csharp
private static int DcValue(int size, ReadOnlySpan<byte> above, ReadOnlySpan<byte> left, bool hasAbove, bool hasLeft)
{
    int shift = size == 16 ? 4 : 3;   // log2(size)
    if (hasAbove && hasLeft)
    {
        int sum = 0;
        for (int i = 0; i < size; i++) sum += above[i] + left[i];
        return (sum + size) >> (shift + 1);     // average of 2*size samples, rounded
    }
    if (hasAbove)
    {
        int sum = 0;
        for (int i = 0; i < size; i++) sum += above[i];
        return (sum + (size / 2)) >> shift;     // average of size samples, rounded
    }
    if (hasLeft)
    {
        int sum = 0;
        for (int i = 0; i < size; i++) sum += left[i];
        return (sum + (size / 2)) >> shift;     // average of size samples, rounded
    }
    return 128;                                  // no neighbours: mid-grey
}
```

This is RFC 6386 §12.2's DC rule. `shift = log2(size)` (4 for size 16, 3 for size 8). Four cases:

| Neighbours present | Samples averaged | Rounding bias | Final shift |
|---|---|---|---|
| above **and** left | `2 * size` (both edges) | `+ size` | `>> (shift + 1)` |
| above only | `size` | `+ size/2` | `>> shift` |
| left only | `size` | `+ size/2` | `>> shift` |
| neither (top-left corner of frame) | — | — | constant **128** |

The rounding bias is half the divisor (`+size` for a `2·size`-element mean over `2^(shift+1)`; `+size/2` for a `size`-element mean over `2^shift`), giving round-to-nearest. The all-edge fallback returns **128** (mid-grey) — this is the only case where the 127/129 border convention does *not* apply to DC: with no real neighbours, DC uses 128 directly rather than averaging 127/129 borders.

### 4.5 Worked DC examples

| size | hasAbove | hasLeft | Σabove | Σleft | Expression | Result |
|---|---|---|---|---|---|---|
| 16 | true | true | 2048 | 2048 | `(4096 + 16) >> 5` | 128 |
| 16 | true | false | 2048 | — | `(2048 + 8) >> 4` | 128 |
| 8 | false | true | — | 1024 | `(1024 + 4) >> 3` | 128 |
| 16 | false | false | — | — | constant | 128 |

(All four collapse to 128 for uniform 128-valued neighbours, as expected.)

### 4.6 B_PRED 4×4 sub-block prediction — `PredictSubBlock` (RFC 6386 §12.3)

For a B_PRED macroblock each 4×4 luma sub-block is predicted independently with one of **ten** modes. The first four mirror the whole-block modes at 4×4 size (`B_DC_PRED`, `B_TM_PRED`, and smoothed `B_VE_PRED`/`B_HE_PRED`); the other six are diagonal modes unique to sub-blocks (`B_LD/B_RD/B_VR/B_VL/B_HD/B_HU`), which propagate predictor values along ±45°, ±27°, and ±63° lines. All are exact transcriptions of the RFC §12.3 reference code, using the two averaging primitives

```
avg2(x, y)    = (x + y + 1) >> 1            // synthetic pixel between x and y
avg3(x, y, z) = (x + 2y + z + 2) >> 2       // smoothed pixel centered at y
```

`PredictSubBlock` receives the 8-pixel above row `A[0..7]` (the 4 pixels directly above **followed by the 4 above-and-to-the-right**), the corner `P`, and the 4-pixel left column `L[0..3]`; the southeast/horizontal diagonals also use the 9 "edge" pixels `E = {L[3],L[2],L[1],L[0],P,A[0],A[1],A[2],A[3]}`.

**The above-right pixels are the subtle part** (RFC §12.3). Because macroblocks reconstruct in raster order, the four extra pixels above-and-right of a *right-edge* sub-block (indices 3, 7, 11, 15) are not yet constructed; all four right-edge sub-blocks instead reuse the macroblock's `(-1,16..19)` pixels — the four immediately above-right of the whole macroblock. Those use the value at `(-1,15)` replicated for the rightmost macroblock in a row, and `127` for the top macroblock row. `Vp8Encoder` assembles these per sub-block and feeds the serial intra-macroblock reconstruction (Spec 08 §6.4); the reconstruction is **decoder-exact** for the same reason the whole-block path is (§2.1), so the encoder predicts each sub-block from the same already-reconstructed neighbours the decoder will.

Unlike the whole-block path, a B_PRED sub-block keeps its **own DC** (there is no Y2 block): the DC coefficient is quantized with the `Y1Dc` step and the AC with `Y1Ac`, and the residual is entropy-coded as plane 3 (Spec 08 §4.9, §5.2).

---

## 5. The 4×4 transforms — `Vp8Transform` (RFC 6386 §14)

VP8 uses a 4×4 integer DCT for every residual block, plus a 4×4 Walsh–Hadamard transform (WHT) for the 16 luma-DC coefficients collected into the "Y2" block. Each block is a 16-element row-major `int` span (stride 4). The **inverse** transforms are transcribed verbatim from RFC 6386 §14.3 (decoder-exact); the **forward** transforms are the encoder's choice (§2.1).

### 5.1 Inverse DCT — `InverseDct` (RFC 6386 §14.3, decoder-exact)

Two fixed constants from the spec:

```csharp
private const int CosPi8SqrtMinus1 = 20091;   // (cos(pi/8)*sqrt(2) - 1) in Q16
private const int SinPi8Sqrt2      = 35468;   // (sin(pi/8)*sqrt(2))     in Q16
```

The transform runs columns first, then rows (matching the spec's loop order). For each of the four columns:

```csharp
int a1 = ip0 + ip8;
int b1 = ip0 - ip8;
int t1 = (ip4 * SinPi8Sqrt2) >> 16;
int t2 = ip12 + ((ip12 * CosPi8SqrtMinus1) >> 16);
int c1 = t1 - t2;
t1 = ip4 + ((ip4 * CosPi8SqrtMinus1) >> 16);
t2 = (ip12 * SinPi8Sqrt2) >> 16;
int d1 = t1 + t2;
tmp[i + 0]  = a1 + d1;
tmp[i + 12] = a1 - d1;
tmp[i + 4]  = b1 + c1;
tmp[i + 8]  = b1 - c1;
```

Then for each of the four rows, the same butterfly with the final descale `(... + 4) >> 3`:

```csharp
output[o + 0] = (a1 + d1 + 4) >> 3;
output[o + 3] = (a1 - d1 + 4) >> 3;
output[o + 1] = (b1 + c1 + 4) >> 3;
output[o + 2] = (b1 - c1 + 4) >> 3;
```

- `>>16` after each `* coeff` is the Q16 fixed-point multiply for the `cos(π/8)√2` / `sin(π/8)√2` rotations.
- `(x * CosPi8SqrtMinus1) >> 16` plus `x` reconstructs `x * cos(π/8)√2` (the constant is `…-1` precisely so the `+x` completes it without overflow).
- The final `+4` is round-to-nearest for the `>>3` (the `/8` normalization VP8's inverse DCT applies to each output sample).

Because this is the spec's exact integer recipe, encoder and decoder reconstruct bit-identical residuals.

### 5.2 Forward DCT — `ForwardDct` (encoder choice)

The matching forward, rows first then columns:

```csharp
// Pass 1 (rows), scale by 8:
int a1 = (input[o+0] + input[o+3]) * 8;
int b1 = (input[o+1] + input[o+2]) * 8;
int c1 = (input[o+1] - input[o+2]) * 8;
int d1 = (input[o+0] - input[o+3]) * 8;
tmp[o+0] = a1 + b1;
tmp[o+2] = a1 - b1;
tmp[o+1] = ((c1 * 2217) + (d1 * 5352) + 14500) >> 12;
tmp[o+3] = ((d1 * 2217) - (c1 * 5352) +  7500) >> 12;

// Pass 2 (columns), final descale:
int a1 = tmp[i+0] + tmp[i+12];
int b1 = tmp[i+4] + tmp[i+8];
int c1 = tmp[i+4] - tmp[i+8];
int d1 = tmp[i+0] - tmp[i+12];
output[i+0]  = (a1 + b1 + 7) >> 4;
output[i+8]  = (a1 - b1 + 7) >> 4;
output[i+4]  = (((c1 * 2217) + (d1 * 5352) + 12000) >> 16) + (d1 != 0 ? 1 : 0);
output[i+12] =  ((d1 * 2217) - (c1 * 5352) + 51000) >> 16;
```

- The odd-frequency rotations use the `2217 / 5352` constants (the forward `cos`/`sin` pair) with per-pass rounding biases (`14500`/`7500` in pass 1 at `>>12`; `12000`/`51000` in pass 2 at `>>16`).
- The `+ (d1 != 0 ? 1 : 0)` correction on `output[i+4]` is a deliberate forward-bias tweak (matches libwebp's forward DCT). It is part of the *encoder*'s rate/quality tuning, not a correctness requirement — any forward that round-trips well through `Dequantize` + `InverseDct` is valid.
- `>>4` (pass 2 even terms) and `>>16` (odd terms) are the forward normalization; the asymmetric biases nudge rounding.

### 5.3 Inverse WHT — `InverseWht` (RFC 6386 §14.3, decoder-exact)

The WHT inverts the Y2 block (the 16 luma DC coefficients). It is a pure add/subtract butterfly (no multiplies), columns then rows, with a `(... + 3) >> 3` descale:

```csharp
// Pass 1 (columns):
int a1 = input[i+0] + input[i+12];
int b1 = input[i+4] + input[i+8];
int c1 = input[i+4] - input[i+8];
int d1 = input[i+0] - input[i+12];
tmp[i+0]  = a1 + b1;
tmp[i+4]  = c1 + d1;
tmp[i+8]  = a1 - b1;
tmp[i+12] = d1 - c1;

// Pass 2 (rows):
int a1 = tmp[o+0] + tmp[o+3];
int b1 = tmp[o+1] + tmp[o+2];
int c1 = tmp[o+1] - tmp[o+2];
int d1 = tmp[o+0] - tmp[o+3];
int a2 = a1 + b1;  int b2 = c1 + d1;
int c2 = a1 - b1;  int d2 = d1 - c1;
output[o+0] = (a2 + 3) >> 3;
output[o+1] = (b2 + 3) >> 3;
output[o+2] = (c2 + 3) >> 3;
output[o+3] = (d2 + 3) >> 3;
```

`+3` is round-to-nearest for the `>>3` normalization. The reconstructed values are scattered back as the DC term of each of the 16 luma residual blocks.

### 5.4 Forward WHT — `ForwardWht` (encoder choice)

```csharp
// Pass 1 (rows), scale by 4:
int a1 = (input[o+0] + input[o+2]) * 4;
int d1 = (input[o+1] + input[o+3]) * 4;
int c1 = (input[o+1] - input[o+3]) * 4;
int b1 = (input[o+0] - input[o+2]) * 4;
tmp[o+0] = a1 + d1 + (a1 != 0 ? 1 : 0);
tmp[o+1] = b1 + c1;
tmp[o+2] = b1 - c1;
tmp[o+3] = a1 - d1;

// Pass 2 (columns), descale:
int a1 = tmp[i+0] + tmp[i+8];
int b1 = tmp[i+4] + tmp[i+12];
int c1 = tmp[i+4] - tmp[i+12];
int d1 = tmp[i+0] - tmp[i+8];
int a2 = a1 + b1; int b2 = d1 + c1;
int c2 = d1 - c1; int d2 = a1 - b1;
output[i+0]  = (a2 + 3) >> 3;
output[i+4]  = (b2 + 3) >> 3;
output[i+8]  = (c2 + 3) >> 3;
output[i+12] = (d2 + 3) >> 3;
```

The `+ (a1 != 0 ? 1 : 0)` is the forward WHT's DC-rounding tweak (mirrors the libwebp forward WHT). Same principle as §5.2: an encoder-side rounding decision, validated only by the round-trip through `InverseWht`.

### 5.5 Transform constants reference

| Constant | Value | Used by | Meaning |
|---|---|---|---|
| `CosPi8SqrtMinus1` | 20091 | InverseDct | `(cos(π/8)·√2 − 1)` in Q16 |
| `SinPi8Sqrt2` | 35468 | InverseDct | `(sin(π/8)·√2)` in Q16 |
| `2217`, `5352` | — | ForwardDct | forward odd-frequency rotation pair |
| `14500 / 7500` | — | ForwardDct pass 1 | `>>12` rounding biases |
| `12000 / 51000` | — | ForwardDct pass 2 | `>>16` rounding biases |
| scale ×8, ×4 | — | ForwardDct / ForwardWht | pre-scale before fixed-point rotation |
| descale `+4 >>3` | — | InverseDct | `/8` normalization, rounded |
| descale `+3 >>3` | — | Inverse/Forward WHT | `/8` normalization, rounded |

---

## 6. Quantization — `Vp8Quant` (RFC 6386 §14.1)

### 6.1 The q-lookup tables (decoder-exact)

Two 128-entry tables map a quantizer index `q ∈ [0, 127]` to a DC and an AC step size. These are transcribed verbatim from RFC 6386 §14.1 (`dc_qlookup` and `ac_qlookup`). They are decoder-normative: the decoder dequantizes with the *same* tables, so they cannot vary.

`DcQLookup[0..127]`: starts `4, 5, 6, 7, 8, 9, 10, 10, 11, …` and ends `… 148, 151, 154, 157`.
`AcQLookup[0..127]`: starts `4, 5, 6, 7, 8, 9, 10, 11, 12, …` and ends `… 269, 274, 279, 284`.

(Full 128-entry arrays are in `Vp8Quant.cs`; both are monotonically non-decreasing. DC tops out at 157, AC at 284.)

### 6.2 Step derivation — `ForBaseIndex` (RFC 6386 §14.1)

Given a base quantizer index, this derives the six per-block-type steps. The five per-block-type delta offsets are zero, so the (per-segment) base index feeds every lookup directly. `Vp8Encoder` calls this once per **segment** (Spec 08 §6.6) — segmentation supplies the per-segment base index; this function turns each into the six steps:

```csharp
internal static Vp8Quant ForBaseIndex(int baseQIndex)
{
    int q = Math.Clamp(baseQIndex, 0, 127);

    int y1Dc = DcQLookup[q];
    int y1Ac = AcQLookup[q];

    int y2Dc = DcQLookup[q] * 2;             // Y2 DC = 2x luma DC
    int y2Ac = AcQLookup[q] * 155 / 100;     // Y2 AC = 1.55x luma AC ...
    if (y2Ac < 8) y2Ac = 8;                  // ... floored at 8

    int uvDc = DcQLookup[q];
    if (uvDc > 132) uvDc = 132;              // chroma DC capped at 132

    int uvAc = AcQLookup[q];
    return new Vp8Quant(y1Dc, y1Ac, y2Dc, y2Ac, uvDc, uvAc);
}
```

The six steps and their RFC 6386 §14.1 derivation rules:

| Step | Formula | Clamp |
|---|---|---|
| `Y1Dc` (luma DC) | `DcQLookup[q]` | — |
| `Y1Ac` (luma AC) | `AcQLookup[q]` | — |
| `Y2Dc` (luma-DC WHT DC) | `DcQLookup[q] * 2` | — |
| `Y2Ac` (luma-DC WHT AC) | `AcQLookup[q] * 155 / 100` | floor at **8** |
| `UvDc` (chroma DC) | `DcQLookup[q]` | cap at **132** |
| `UvAc` (chroma AC) | `AcQLookup[q]` | — |

These three adjustments (Y2 DC ×2, Y2 AC ×1.55 floored at 8, UV DC capped at 132) are the exact scale/clamp constants from the spec. The base index is clamped to `[0, 127]` to stay within the table bounds.

> **Per-block-type deltas zero.** RFC 6386 also allows separate Y1-DC, Y2-DC, Y2-AC, UV-DC, UV-AC delta offsets in the frame header; the encoder leaves all five at zero, so `ForBaseIndex` is the complete per-type derivation. Per-**segment** quantization (a different mechanism) *is* used — up to four segments, each with its own base index fed through this function (Spec 08 §6.6).

### 6.3 Quantize — `Quantize` (encoder choice)

```csharp
internal static int Quantize(int coefficient, int step)
{
    if (coefficient >= 0)
        return (coefficient + (step / 2)) / step;
    return -((-coefficient + (step / 2)) / step);
}
```

Symmetric round-to-nearest, ties away from zero: add half the step before the integer divide, with sign handled by negating the magnitude path. The bias (`step/2`) is the encoder's choice — the decoder never sees it; it only multiplies the resulting level back by `step`. This is the per-coefficient baseline; the orchestrator then applies **rate-distortion-optimized (trellis) quantization** on top of it (Spec 08 §6.5), refining the chosen mode's levels to minimise `D + λ·R` before reconstruction. Both are pure encoder choices — any integer levels decode.

### 6.4 Dequantize — `Dequantize` (decoder-exact)

```csharp
internal static int Dequantize(int level, int step) => level * step;
```

The decoder reconstruction in one line: the dequantized coefficient is simply `level * step`, exactly as RFC 6386 §14.1 specifies. This is the bit-exact decode operation; the round-trip is `coeff → Quantize → level → Dequantize → level*step`, and the reconstruction error is bounded by the encoder's rounding in `Quantize`.

### 6.5 Worked quantize/dequantize examples

| coefficient | step | `Quantize` | `Dequantize(level)` | round-trip error |
|---|---|---|---|---|
| 100 | 8 | `(100+4)/8 = 13` | `13*8 = 104` | +4 |
| −100 | 8 | `-((100+4)/8) = -13` | `-104` | −4 |
| 3 | 8 | `(3+4)/8 = 0` | `0` | −3 (dead-zone-like) |
| 4 | 8 | `(4+4)/8 = 1` | `8` | +4 |
| 157 | 157 | `(157+78)/157 = 1` | `157` | 0 |

(Round-trip error is always within `±step/2` of the original, by construction of the round-to-nearest bias.)

---

## 7. How these primitives compose (informative)

The macroblock encode loop in Spec 06 wires these four kernels together. For each 16×16 luma macroblock and its two 8×8 chroma blocks:

1. **Color** — `Vp8Color.FromRgba` produces the padded `Vp8YuvImage` once per frame (§3).
2. **Predict** — `Vp8Predict.Predict` builds the predicted block from reconstructed neighbours (§4), with the caller supplying 127/129 borders at frame edges.
3. **Residual** — the encoder subtracts the prediction from the source block (`residual[i] = source[i] − predicted[i]`).
4. **Forward transform** — `Vp8Transform.ForwardDct` on each 4×4 residual; the 16 luma DC coefficients are gathered and passed through `Vp8Transform.ForwardWht` (the Y2 block) (§5).
5. **Quantize** — each coefficient is divided by its per-type step from `Vp8Quant.ForBaseIndex` via `Vp8Quant.Quantize` (§6).
6. **Reconstruct** (so the next block predicts from the same pixels the decoder will) — `Vp8Quant.Dequantize`, then `Vp8Transform.InverseWht` (scatter DC back) and `Vp8Transform.InverseDct`, then add the prediction and clamp. These reconstructed pixels become the `above`/`left` neighbours for the next macroblock.

The decoder-exact halves (steps 5 dequant, 6 inverse transforms, and the prediction in step 2) guarantee the encoder's reconstruction is identical to a conforming decoder's.

---

## 8. Key Decisions Summary

| Decision | Choice | Rationale |
|---|---|---|
| Color model | BT.601 limited range | VP8's defined color space; matches any conforming decoder |
| Forward RGB→YUV coefficients | libwebp Q16 integers (interop constants) | BT.601 is authority; fixed integer rounding for reproducible YUV |
| Inverse YUV→RGB coefficients | libwebp Q6 integers | Standard decode-side approximation; bounds round-trip error |
| Chroma subsampling | 4:2:0, 2×2 RGB **sum** → U/V, average folded into shift | Avoids a separate divide; keeps full precision in `ClipUv` |
| Edge handling | Replicate last visible row/col into padded MB region | Every macroblock complete; kernels never read past plane bounds |
| Padding granularity | Round up to whole 16×16 macroblocks | VP8 codes whole macroblocks; visible W/H reported for crop |
| Intra modes | Whole-block DC/V/H/TM **and B_PRED** (10 × 4×4 luma sub-block modes), chosen per-MB by rate-distortion | Full keyframe intra mode set (RFC §12.2/§12.3); chroma stays whole-block 8×8 |
| 127/129 border | Baked into neighbour arrays by caller; flags gate DC only | Keeps V/H/TM array-driven; matches RFC 6386 §12.2 convention |
| DC all-edge fallback | Constant 128 | RFC 6386 §12.2: no neighbours ⇒ mid-grey, not 127/129 average |
| Inverse DCT / WHT | Verbatim RFC 6386 §14.3 | Decoder-exact; encoder must reconstruct identically |
| Forward DCT / WHT | Encoder's own (libwebp-style biases) | Free choice; validated by round-trip through spec inverse |
| Quantizer tables | Verbatim `dc/ac_qlookup` (RFC §14.1) | Decoder-normative; cannot vary |
| Step derivation | Y2 DC ×2; Y2 AC ×1.55 floor 8; UV DC cap 132 | Exact RFC §14.1 rules; per-segment deltas zero in v1 |
| Quantize rounding | Round-to-nearest, ties away from zero | Simple encoder baseline; bias invisible to decoder |
| Dequantize | `level * step` | Decoder-exact, single multiply per RFC §14.1 |

---

## 9. Verification

These primitives are exercised by the project's xUnit suite (135 tests), which uses **ImageSharp** (Apache-2.0) as an independent decode oracle — never as a code reference.

1. **Color round-trip.** Convert RGBA → `Vp8YuvImage` (`FromRgba`) → back to RGB (`YuvToRgb`) and confirm the per-channel reconstruction error stays within the bound expected for BT.601 4:2:0 with libwebp's Q16/Q6 coefficients. Edge-padding correctness is checked on non-multiple-of-16 dimensions (e.g. 17×17) by verifying the padded plane equals edge replication of the visible image.
2. **Prediction.** Each mode (DC/V/H/TM) at both sizes (16, 8) is checked against the closed-form expectation for crafted neighbour arrays, including the four DC neighbour cases (both / above-only / left-only / none⇒128) and the 127/129 border substitution flowing through V/H/TM.
3. **Transform round-trip.** For random residual blocks, `ForwardDct` → `Quantize` → `Dequantize` → `InverseDct` reconstructs within the quantization bound; with `step = 1` and small coefficients the DCT and WHT round-trip is checked for near-lossless agreement. `InverseDct` / `InverseWht` are additionally checked against RFC 6386 §14.3 reference vectors so the decoder-exact halves are bit-correct.
4. **Quantization.** `ForBaseIndex` is verified across all 128 base indices for the six derived steps including the Y2 ×2 / ×1.55-floor-8 and UV-cap-132 rules; `Quantize`/`Dequantize` round-trip error is asserted ≤ `step/2`.
5. **End-to-end oracle.** Full VP8 lossy WebP files assembled from these primitives (per Spec 06) are decoded with ImageSharp and asserted to reach a bounded PSNR against the source. (Lossless + alpha — the VP8L path, Spec 06 — round-trips exactly; the lossy path documented here is bounded-PSNR by design.)

If a reimplementation diverges, the most load-bearing invariants to recheck first are: the inverse-transform constants (`20091`/`35468`), the q-lookup table contents, and the decoder-exact `Dequantize`/inverse-transform path — any drift there breaks reconstruction in every conforming decoder, not just the oracle.

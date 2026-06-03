# Spec 08 — VP8 Lossy: Boolean Coder, Coefficient Tokens, Headers, Frame Assembly

**Document status:** design spec for implementers of `src/ImgSmush`, documenting the code that already exists.
**Depends on:** Spec 06 (WebP container / RIFF), Spec 07 (VP8L lossless + alpha) for the surrounding pipeline; this spec is self-contained for the VP8 lossy keyframe path.
**Sibling spec (transforms/prediction/quant):** the 4x4 DCT/WHT (`Vp8Transform`), intra prediction (`Vp8Predict`), quantizer lookup (`Vp8Quant`), and RGB→YCbCr conversion (`Vp8Color`) are referenced here but specified in detail elsewhere; this spec owns the entropy layer and frame assembly.
**Does not depend on:** any GPL or copyleft source. **Clean-room note:** every table and algorithm below is transcribed from the published specifications — RFC 6386 (*VP8 Data Format and Decoding Guide*), the WebP Lossless Bitstream Specification (VP8L), and the WebP Container Specification (RFC 9649). `libwebp` / `cwebp` / `dwebp` / ImageSharp are used **only** as black-box verification oracles, never as a source.

---

## 1. Scope

This document specifies the entropy and framing layer of the VP8 lossy keyframe encoder as implemented in:

| File | Responsibility |
|---|---|
| `src/ImgSmush/Internal/Webp/Vp8BoolEncoder.cs` | The boolean arithmetic encoder (RFC 6386 §7.3): `WriteBool`, literals, signed literals, carry propagation, flush. |
| `src/ImgSmush/Internal/Webp/Vp8Tokens.cs` | The DCT coefficient token tree, bands, zig-zag, category bases/probs, keyframe mode trees, and the tree coder. |
| `src/ImgSmush/Internal/Webp/Vp8DefaultProbs.cs` | The `[4][8][3][11]` default coefficient probability table and matching update-probability table (RFC §13.4 / §13.5), verbatim. |
| `src/ImgSmush/Internal/Webp/Vp8Encoder.cs` | The keyframe orchestration: frame header field order, residual coding loop with the non-zero context model, two-partition frame assembly, filter-level derivation. |

It does **not** re-specify the transforms (`Vp8Transform`), intra prediction (`Vp8Predict`), quantizer step tables (`Vp8Quant`), or color conversion (`Vp8Color`); those are cited where the orchestration calls them, with file/line pointers.

**v1 scope of `Vp8Encoder`** (stated verbatim in its file header): whole-block intra modes only (no per-subblock B_PRED), a single segment, the in-loop deblocking filter signalled but with all defaults, default token probabilities (no per-frame update), one DCT partition, and no per-macroblock skip flag.

---

## 2. Contracts

The public-within-assembly surface this area exposes. Signatures are copied verbatim from the source.

### 2.1 `Vp8BoolEncoder` (boolean arithmetic encoder)

```csharp
namespace ImgSmush.Internal.Webp;

internal sealed class Vp8BoolEncoder
{
    internal Vp8BoolEncoder(int initialCapacity = 4096);

    internal int Length { get; }                       // bytes written so far
    internal ReadOnlySpan<byte> WrittenBytes { get; }  // valid after Finish()
    internal byte[] ToArray();

    internal void WriteBool(int prob, int bit);                       // RFC §7.3 write_bool
    internal void WriteFlag(bool value);                              // L(1) at prob 128
    internal void WriteLiteral(uint value, int numBits);              // L(n), MSB first, prob 128
    internal void WriteSignedLiteral(int value, int magnitudeBits);   // L(n) + sign flag
    internal void Finish();                                           // RFC §7.3 flush_bool_encoder
}
```

### 2.2 `Vp8Tokens` (token model + tree coder)

```csharp
internal static class Vp8Tokens
{
    internal const int Dct0 = 0;
    internal const int DctCat1 = 5;
    internal const int DctCat6 = 10;
    internal const int DctEob = 11;
    internal const int NumTokens = 12;

    internal static ReadOnlySpan<sbyte> CoeffTree { get; }        // §13.2 token tree
    internal static ReadOnlySpan<byte>  CoeffBands { get; }       // §13.3 band per zig-zag pos
    internal static ReadOnlySpan<byte>  ZigZag { get; }           // §13 scan order
    internal static ReadOnlySpan<int>   CategoryBase { get; }     // cat1..cat6 magnitude bases
    internal static ReadOnlySpan<byte>  CategoryExtraBits { get; }
    internal static readonly byte[][]   CategoryProbs;            // per-extra-bit probs
    internal static ReadOnlySpan<sbyte> KfYModeTree { get; }      // §11.2
    internal static ReadOnlySpan<byte>  KfYModeProb { get; }
    internal static ReadOnlySpan<sbyte> KfUvModeTree { get; }     // §16.1
    internal static ReadOnlySpan<byte>  KfUvModeProb { get; }

    internal static int  ClassifyToken(int magnitude);
    internal static void WriteCoeffToken(Vp8BoolEncoder bc, ReadOnlySpan<byte> probs, int token, bool skipEob);
    internal static void WriteYMode(Vp8BoolEncoder bc, int mode);
    internal static void WriteUvMode(Vp8BoolEncoder bc, int mode);
}
```

### 2.3 `Vp8DefaultProbs` (probability tables)

```csharp
internal static class Vp8DefaultProbs
{
    internal static int Index(int plane, int band, int context);   // flat offset, *11 stride
    internal static ReadOnlySpan<byte> DefaultCoeffProbs { get; }   // §13.5, flattened [4][8][3][11]
    internal static ReadOnlySpan<byte> CoeffUpdateProbs { get; }    // §13.4, same shape
}
```

### 2.4 `Vp8Encoder` (keyframe orchestrator)

```csharp
internal sealed class Vp8Encoder
{
    internal static byte[] Encode(ReadOnlySpan<byte> rgba, int width, int height, int quality);
    internal static byte[] Encode(ReadOnlySpan<byte> rgba, int width, int height, int quality, int filterLevelOverride);
    internal static int QualityToQIndex(int quality);          // 0..100 -> base qindex 0..127
    internal static int FilterLevelForQIndex(int qIndex);      // -> loop filter level 0..63
}
```

`Encode` returns a **bare VP8 bitstream** — the payload of a `VP8 ` chunk. `WebpContainerWriter.EncodeLossy` (Spec 06) wraps it into a `.webp` file.

---

## 3. The Boolean Arithmetic Encoder (`Vp8BoolEncoder`)

The entire VP8 payload — frame header, per-macroblock modes, and DCT coefficient tokens — is one arithmetic-coded stream. A single mishandled carry corrupts everything written after it, so this is the load-bearing correctness primitive of the lossy path. The implementation is a faithful transcription of the reference encoder in **RFC 6386 §7.3**.

### 3.1 State

| Field | Type | Meaning | Init |
|---|---|---|---|
| `_range` | `uint` | Current coding range, kept in `[128, 255]`. | `255` |
| `_bottom` | `uint` | Bottom of the coding interval. Bits 31..24 hold the pending output byte being assembled. | `0` |
| `_bitCount` | `int` | Shifts remaining before the pending byte commits. | `24` |
| `_out`, `_pos` | `byte[]`, `int` | Growable output buffer and write cursor. | cap≥16, 0 |
| `_finished` | `bool` | Guards against `WriteBool` after `Finish`. | `false` |

Note the state names map exactly onto the RFC reference encoder: `_range`→`range`, `_bottom`→`bottom`, `_bitCount`→`bit_count`.

### 3.2 `WriteBool(prob, bit)` — encode one boolean (RFC §7.3 `write_bool`)

`prob` is the probability **out of 256 that the bit is 0**, constrained to `[1, 255]` (asserted in debug). The split point divides the current range:

```csharp
uint split = 1u + (((_range - 1u) * (uint)prob) >> 8);
if (bit != 0)
{
    _bottom += split;     // take the upper sub-interval
    _range  -= split;
}
else
{
    _range = split;       // take the lower sub-interval
}
```

This is the spec's exact split formula: `split = 1 + (((range - 1) * prob) >> 8)`. A 0-bit keeps the lower interval `[bottom, bottom+split)`; a 1-bit moves to the upper interval `[bottom+split, bottom+range)`.

**Renormalization.** While `_range < 128` the range is doubled and the top bit of `_bottom` is shifted out into the output byte:

```csharp
while (_range < 128u)
{
    _range <<= 1;
    if ((_bottom & 0x8000_0000u) != 0)
    {
        AddOneToOutput();   // a carry rippled into already-written bytes
    }

    _bottom <<= 1;
    if (--_bitCount == 0)
    {
        EnsureCapacity(_pos + 1);
        _out[_pos++] = (byte)(_bottom >> 24);
        _bottom &= (1u << 24) - 1u;     // clear the byte just emitted
        _bitCount = 8;
    }
}
```

Each renorm iteration:
1. Doubles `_range`.
2. **Carry check (the subtle part):** if `_bottom` has bit 31 set *before* the left shift, the earlier `_bottom += split` overflowed past bit 31 — meaning it carried into bytes that were **already written**. `AddOneToOutput` ripples that +1 backward (see §3.3).
3. Shifts `_bottom` left by 1.
4. Decrements `_bitCount`; when it reaches 0, the assembled top byte (`_bottom >> 24`) is committed, the byte is cleared from `_bottom`, and `_bitCount` resets to 8 (the first byte takes 24 shifts because the initial `bit_count` is 24; every subsequent byte takes 8).

### 3.3 `AddOneToOutput` — carry propagation (RFC §7.3 `add_one_to_output`)

```csharp
private void AddOneToOutput()
{
    int q = _pos;
    while (_out[q - 1] == 0xFF)
    {
        _out[q - 1] = 0;
        q--;
    }

    _out[q - 1]++;
}
```

This is ordinary long-addition carry done backward: a run of `0xFF` bytes becomes `0x00` and the first non-`0xFF` byte to the left is incremented. RFC 6386 guarantees the ripple never reaches before the buffer start (the interval arithmetic ensures a real preceding byte always exists to absorb the +1), so no bounds check on `q` is required.

### 3.4 Literals

| Method | Behavior |
|---|---|
| `WriteFlag(bool)` | One bit at prob 128 — RFC `L(1)`. `WriteBool(128, value ? 1 : 0)`. |
| `WriteLiteral(uint value, int numBits)` | `numBits` bits, **MSB first**, each at prob 128 — RFC `L(n)`. Throws `ArgumentOutOfRangeException` if `numBits > 32`. Only the low `numBits` bits are used. |
| `WriteSignedLiteral(int value, int magnitudeBits)` | Magnitude (`magnitudeBits` bits) followed by a sign flag (`1` = negative) — RFC §9.6 `L(n) + L(1)`. |

A prob-128 boolean is a fair coin flip, so a sequence of them is a plain MSB-first binary literal embedded in the arithmetic stream — exactly the RFC's `L(n)` primitive.

### 3.5 `Finish` — flush the interval (RFC §7.3 `flush_bool_encoder`)

`Finish` must be called **exactly once**, after the last `WriteBool`. A second call throws `InvalidOperationException`.

```csharp
int c = _bitCount;
uint v = _bottom;

if ((v & (1u << (32 - c))) != 0)
{
    AddOneToOutput();          // final pending carry
}

v <<= c & 7;                   // align the residual bits to a byte boundary
c >>= 3;
while (--c >= 0)
{
    v <<= 8;
}

c = 4;
while (--c >= 0)               // flush 4 bytes of the remaining interval
{
    EnsureCapacity(_pos + 1);
    _out[_pos++] = (byte)(v >> 24);
    v <<= 8;
}
```

The flush first resolves any outstanding carry (testing the bit at position `32 - bit_count`), then writes out the residual interval bits as up to four trailing bytes. This matches the reference `flush_bool_encoder` byte-for-byte; the encoder emits the minimal trailer the decoder needs to disambiguate the final interval.

### 3.6 Buffer growth

`EnsureCapacity(needed)` doubles `_out.Length` (or grows to `needed`, whichever is larger) via `Array.Resize`. The initial capacity floor is 16 bytes. `Vp8Encoder` over-provisions its two encoders at 8192 bytes each to avoid early reallocations.

---

## 4. The DCT Coefficient Token Model (`Vp8Tokens`)

### 4.1 Token alphabet (RFC §13.2)

There are 12 tokens. The named constants:

| Constant | Value | Meaning |
|---|---|---|
| `Dct0` | 0 | Coefficient value 0 |
| (1..4) | 1..4 | Coefficient values 1, 2, 3, 4 |
| `DctCat1` | 5 | Category 1 (values 5–6) |
| (6..9) | 6..9 | Categories 2–5 |
| `DctCat6` | 10 | Category 6 (values 67+) |
| `DctEob` | 11 | End-of-block |
| `NumTokens` | 12 | Alphabet size |

### 4.2 The coefficient token tree (RFC §13.2)

The tree is a flat `sbyte[]` where **non-negative entries are child node indices** and **non-positive entries are leaves encoding `-token`** (so leaf value `-11` = `DctEob`, `0` = `Dct0`):

```csharp
internal static ReadOnlySpan<sbyte> CoeffTree =>
[
    -DctEob, 2, -Dct0, 4, -1, 6, 8, 12, -2, 10, -3, -4, 14, 16, -DctCat1, -6, 18, 20, -7, -8, -9, -DctCat6,
];
```

Decoded structure (node = array index of its bit-0 entry; `→N` = child node, `leaf X` = token X):

| Node | Bit 0 | Bit 1 |
|---|---|---|
| 0  | leaf EOB (11) | →2 |
| 2  | leaf 0 (`Dct0`) | →4 |
| 4  | leaf 1 | →6 |
| 6  | →8 | →12 |
| 8  | leaf 2 | →10 |
| 10 | leaf 3 | leaf 4 |
| 12 | →14 | →16 |
| 14 | leaf Cat1 (5) | leaf 6 |
| 16 | →18 | →20 |
| 18 | leaf 7 | leaf 8 |
| 20 | leaf 9 | leaf Cat6 (10) |

The probability for the decision at a given node is `probs[node >> 1]`, so the 11-entry context slice supplies one probability per internal node (nodes 0,2,4,…,20 → probs 0..10).

> **Implementer note on reading the tree:** node indices step by 2, and each leaf's path is derived programmatically (see §4.6), so prefer `BuildPaths` over hand-transcribed paths. The key invariant is that **node 0's bit-0 branch is the EOB leaf**, which is why a "skip EOB" start (§4.7) begins at node 2.

### 4.3 Bands and zig-zag scan (RFC §13.3, §13)

```csharp
internal static ReadOnlySpan<byte> CoeffBands =>
    [0, 1, 2, 3, 6, 4, 5, 6, 6, 6, 6, 6, 6, 6, 6, 7];

internal static ReadOnlySpan<byte> ZigZag =>
    [0, 1, 4, 8, 5, 2, 3, 6, 9, 12, 13, 10, 7, 11, 14, 15];
```

- **`ZigZag[i]`** maps scan position `i` (0..15) to the raster index within the 4x4 block. Coefficients are coded in zig-zag (low-frequency-first) order.
- **`CoeffBands[i]`** maps scan position `i` to one of 8 probability *bands*. Bands group scan positions that share statistics, shrinking the probability table from 16 positions to 8 bands.

### 4.4 Category bases, extra bits, and category probabilities (RFC §13.2)

Tokens 5–10 (`DctCat1`..`DctCat6`) represent ranges of magnitudes; the exact magnitude within the range is coded as **extra bits**, MSB first, each with its own fixed probability:

```csharp
internal static ReadOnlySpan<int>  CategoryBase      => [5, 7, 11, 19, 35, 67];
internal static ReadOnlySpan<byte> CategoryExtraBits => [1, 2, 3, 4, 5, 11];

internal static readonly byte[][] CategoryProbs =
{
    new byte[] { 159 },
    new byte[] { 165, 145 },
    new byte[] { 173, 148, 140 },
    new byte[] { 176, 155, 140, 135 },
    new byte[] { 180, 157, 141, 134, 130 },
    new byte[] { 254, 254, 243, 230, 196, 177, 153, 140, 133, 130, 129 },
};
```

For category `catIdx` (0..5), the magnitude is `CategoryBase[catIdx] + extra`, where `extra` is an unsigned `CategoryExtraBits[catIdx]`-bit number coded MSB first using `CategoryProbs[catIdx][j]` for bit `j`. The category ranges:

| Token | catIdx | Base | Extra bits | Magnitude range |
|---|---|---|---|---|
| `DctCat1` (5) | 0 | 5 | 1 | 5–6 |
| 6 | 1 | 7 | 2 | 7–10 |
| 7 | 2 | 11 | 3 | 11–18 |
| 8 | 3 | 19 | 4 | 19–34 |
| 9 | 4 | 35 | 5 | 35–66 |
| `DctCat6` (10) | 5 | 67 | 11 | 67–2114 |

### 4.5 `ClassifyToken` — magnitude → token

```csharp
internal static int ClassifyToken(int magnitude) => magnitude switch
{
    0 => 0, 1 => 1, 2 => 2, 3 => 3, 4 => 4,
    <= 6  => 5,    // Cat1
    <= 10 => 6,    // Cat2
    <= 18 => 7,    // Cat3
    <= 34 => 8,    // Cat4
    <= 66 => 9,    // Cat5
    _     => 10,   // Cat6
};
```

The boundaries are exactly `CategoryBase[next] - 1`. This classifies the **absolute** coefficient value; the sign is coded separately (§5.4).

### 4.6 Path precomputation (`BuildPaths` / `Walk`)

Rather than walk the tree at coding time, the class precomputes, for every token, the list of `(node, bit)` decisions from root to leaf:

```csharp
private static readonly (byte Node, byte Bit)[][] CoeffPaths  = BuildPaths(CoeffTree, NumTokens);
private static readonly (byte Node, byte Bit)[][] YModePaths  = BuildPaths(KfYModeTree, 5);
private static readonly (byte Node, byte Bit)[][] UvModePaths = BuildPaths(KfUvModeTree, 4);
```

`Walk` is a depth-first recursion: for each of the two branches at `node`, it appends `(node, bit)`, and if the branch entry `<= 0` it records `current` as the path for token `-branch`; otherwise it recurses into the child node. The probability index for a node is **`node >> 1`** (nodes step by 2), so the `i`-th tree decision consults `probs[node >> 1]`.

### 4.7 `WriteCoeffToken` — code one token, with optional EOB skip

```csharp
internal static void WriteCoeffToken(Vp8BoolEncoder bc, ReadOnlySpan<byte> probs, int token, bool skipEob)
{
    (byte Node, byte Bit)[] path = CoeffPaths[token];
    int start = skipEob ? 1 : 0; // node 2 is always the second node on every non-EOB path
    for (int k = start; k < path.Length; k++)
    {
        bc.WriteBool(probs[path[k].Node >> 1], path[k].Bit);
    }
}
```

`probs` is the 11-entry context slice for the current `(plane, band, ctx)` (§6). When `skipEob` is true the first decision (the EOB-vs-not branch at node 0) is omitted: after a zero coefficient the next position **cannot** be EOB, so the decoder also skips that branch. Starting at index 1 lands on node 2 (the `Dct0` branch), which is the second node on every non-EOB path — making the skip a simple index offset rather than a separate tree.

### 4.8 Keyframe mode trees (RFC §11.2 luma, §16.1 chroma)

```csharp
internal static ReadOnlySpan<sbyte> KfYModeTree  => [-4, 2, 4, 6, 0, -1, -2, -3];
internal static ReadOnlySpan<byte>  KfYModeProb  => [145, 156, 163, 128];

internal static ReadOnlySpan<sbyte> KfUvModeTree => [0, 2, -1, 4, -2, -3];
internal static ReadOnlySpan<byte>  KfUvModeProb => [142, 114, 183];
```

`WriteYMode`/`WriteUvMode` walk the precomputed path with these probabilities. Luma modes are indexed `0..4` (DC, V, H, TM, B_PRED), chroma `0..3` (DC, V, H, TM); note `KfYModeTree`'s `-4` leaf is B_PRED, which v1 never selects (it only searches modes 0..3, §7.3), but the tree and probabilities are transcribed in full for fidelity.

---

## 5. The Default Probability Tables (`Vp8DefaultProbs`)

### 5.1 Shape and indexing

Both tables are the canonical `[4 plane][8 band][3 context][11 token]` arrays from RFC 6386, **flattened row-major**:

```csharp
internal static int Index(int plane, int band, int context) =>
    (((plane * 8) + band) * 3 + context) * 11;
```

Total size = `4 * 8 * 3 * 11 = 1056` bytes each. The per-context slice handed to the tree coder is therefore `DefaultCoeffProbs.Slice(Index(plane, band, ctx), 11)`.

### 5.2 The four planes

The first table axis is the *plane* (block type), and the implementation uses this convention (set at the call sites in `Vp8Encoder`):

| Plane | Block type | First coded coefficient |
|---|---|---|
| 0 | Luma AC (the 16 luma sub-blocks, DC excluded — it lives in Y2) | index 1 |
| **1** | **Y2** (the Walsh–Hadamard block of the 16 luma DC values) | index 0 |
| 2 | Chroma (U and V sub-blocks) | index 0 |
| 3 | Luma with DC present (B_PRED case) | (unused in v1) |

> **The Y2 = plane 1 convention is the load-bearing detail of the residual loop.** The Y2 block is coded *first* in each macroblock (§6.2) using `plane: 1`; the 16 luma AC blocks use `plane: 0` and start at coefficient index 1 because their DC was hoisted into Y2.

### 5.3 `DefaultCoeffProbs` (RFC §13.5)

Transcribed verbatim as a 1056-byte `ReadOnlySpan<byte>` initializer. The class doc records the checksum **Sum = 174918** as a transcription guard. These are the probabilities actually used to code every coefficient token in v1 (no per-frame update is applied).

### 5.4 `CoeffUpdateProbs` (RFC §13.4)

Also 1056 bytes, **Sum = 268469**. This is the *update probability* table: for each coefficient probability, it gives the probability that the frame header signals a new value. v1 codes "no update" for every entry, but it must do so **using these exact probabilities** so the decoder's arithmetic stays in sync. See §7.2 for how `WriteFrameHeader` consumes this table.

> Both checksums are documentation-level invariants. A test that recomputes the sums catches any single-byte transcription error in either 1056-byte table without needing the oracle.

---

## 6. The Residual Coding Loop and Non-Zero Context Model (RFC §13.3)

### 6.1 Context state

The non-zero ("nz") context model predicts the EOB-vs-coefficient probability at scan position 0 from whether the **left** and **above** neighbouring blocks had any non-zero coefficient. `Vp8Encoder` maintains per-plane context arrays:

```csharp
private readonly byte[] _aboveY;    // 4 * MbWidth  (one per luma sub-block column)
private readonly byte[] _aboveU;    // 2 * MbWidth
private readonly byte[] _aboveV;    // 2 * MbWidth
private readonly byte[] _aboveY2;   // 1 * MbWidth  (one per macroblock column)
private readonly byte[] _leftY  = new byte[4];
private readonly byte[] _leftU  = new byte[2];
private readonly byte[] _leftV  = new byte[2];
private byte _leftY2;
```

- **`_above*`** rows are frame-wide and persist across macroblock rows (the block above a given column is in the previous MB row).
- **`_left*`** columns are reset to 0 at the **start of every macroblock row** (in `Run`), because the leftmost macroblock has no real left neighbour.

Each entry is `0` or `1`: did that neighbouring sub-block code at least one non-zero coefficient.

### 6.2 `CodeResiduals` — per-macroblock dispatch (Y2 first)

```csharp
private void CodeResiduals(int mbX, ReadOnlySpan<int> y2Levels, ReadOnlySpan<int> yAcLevels,
                           ReadOnlySpan<int> uLevels, ReadOnlySpan<int> vLevels)
{
    // Y2 block (plane 1).
    int ctxY2 = _aboveY2[mbX] + _leftY2;
    byte nzY2 = (byte)(CodeBlock(plane: 1, y2Levels, firstCoeff: 0, ctxY2) ? 1 : 0);
    _aboveY2[mbX] = nzY2;
    _leftY2 = nzY2;

    // 16 luma AC blocks (plane 0), raster sub-block order, DC lives in Y2.
    for (int sy = 0; sy < 4; sy++)
    for (int sx = 0; sx < 4; sx++)
    {
        int k = (sy * 4) + sx;
        int aIdx = (mbX * 4) + sx;
        int ctx = _aboveY[aIdx] + _leftY[sy];
        byte nz = (byte)(CodeBlock(plane: 0, yAcLevels.Slice(k * 16, 16), firstCoeff: 1, ctx) ? 1 : 0);
        _aboveY[aIdx] = nz;
        _leftY[sy] = nz;
    }

    CodeChromaResiduals(mbX, _aboveU, _leftU, uLevels);
    CodeChromaResiduals(mbX, _aboveV, _leftV, vLevels);
}
```

Coding order within a macroblock: **Y2 (plane 1, firstCoeff 0) → 16 luma AC blocks (plane 0, firstCoeff 1, raster order) → 4 U blocks (plane 2, firstCoeff 0) → 4 V blocks (plane 2, firstCoeff 0)**. The context for each block is `above + left` (range 0..2), used directly as the third probability-table axis. After coding, the block's nz result writes back into both the `above[column]` and `left[row]` slots.

Chroma uses the same pattern with 2x2 sub-blocks:

```csharp
private void CodeChromaResiduals(int mbX, byte[] above, byte[] left, ReadOnlySpan<int> levels)
{
    for (int sy = 0; sy < 2; sy++)
    for (int sx = 0; sx < 2; sx++)
    {
        int k = (sy * 2) + sx;
        int aIdx = (mbX * 2) + sx;
        int ctx = above[aIdx] + left[sy];
        byte nz = (byte)(CodeBlock(plane: 2, levels.Slice(k * 16, 16), firstCoeff: 0, ctx) ? 1 : 0);
        above[aIdx] = nz;
        left[sy] = nz;
    }
}
```

### 6.3 `CodeBlock` — one transform block (RFC §13.3)

```csharp
private bool CodeBlock(int plane, ReadOnlySpan<int> levels, int firstCoeff, int ctx)
{
    ReadOnlySpan<byte> zigzag  = Vp8Tokens.ZigZag;
    ReadOnlySpan<byte> bands    = Vp8Tokens.CoeffBands;
    ReadOnlySpan<byte> defaults = Vp8DefaultProbs.DefaultCoeffProbs;

    int last = -1;
    for (int i = firstCoeff; i < 16; i++)
        if (levels[zigzag[i]] != 0)
            last = i;

    bool skipEob = false;
    int curCtx = ctx;
    for (int i = firstCoeff; i < 16; i++)
    {
        ReadOnlySpan<byte> probs = defaults.Slice(Vp8DefaultProbs.Index(plane, bands[i], curCtx), 11);
        if (i > last)
        {
            Vp8Tokens.WriteCoeffToken(_tokens, probs, Vp8Tokens.DctEob, skipEob);
            break;
        }

        int level = levels[zigzag[i]];
        int abs   = level < 0 ? -level : level;
        int token = Vp8Tokens.ClassifyToken(abs);
        Vp8Tokens.WriteCoeffToken(_tokens, probs, token, skipEob);

        if (token == Vp8Tokens.Dct0)
        {
            curCtx  = 0;
            skipEob = true;
            continue;
        }

        if (token >= Vp8Tokens.DctCat1)
        {
            int catIdx = token - Vp8Tokens.DctCat1;
            int extra  = abs - Vp8Tokens.CategoryBase[catIdx];
            int nbits  = Vp8Tokens.CategoryExtraBits[catIdx];
            byte[] cp  = Vp8Tokens.CategoryProbs[catIdx];
            for (int j = 0; j < nbits; j++)
            {
                int bit = (extra >> (nbits - 1 - j)) & 1;
                _tokens.WriteBool(cp[j], bit);
            }
        }

        _tokens.WriteBool(128, level < 0 ? 1 : 0); // sign
        curCtx  = abs == 1 ? 1 : 2;
        skipEob = false;
    }

    return last >= 0;
}
```

Step-by-step:

1. **Find `last`:** the highest scan position (in zig-zag order) with a non-zero level. `-1` means the block is all-zero.
2. **Scan positions `firstCoeff..15`:**
   - The probability context slice is `Index(plane, CoeffBands[i], curCtx)` — note the *band* axis uses the **scan position `i`**, while the *context* axis (`curCtx`) evolves from the **previous coefficient's** magnitude.
   - If `i > last`, every remaining coefficient is zero, so code **EOB** and stop.
   - Otherwise classify `abs = |level|`, code the token; if it is `Dct0`, set `curCtx = 0`, set `skipEob = true` (the next position cannot be EOB), and continue without coding a sign.
   - For a category token (`>= DctCat1`), code the extra magnitude bits MSB-first with the per-category probabilities, then the sign.
   - For non-zero tokens, code the **sign** as a prob-128 bit (`1` = negative), update `curCtx` to `1` if `abs == 1` else `2`, and clear `skipEob`.
3. **Return** `last >= 0`: the block's nz flag, fed back into the context arrays.

The **context transition** `curCtx ∈ {0 (zero), 1 (±1), 2 (>1)}` is the within-block context update from RFC §13.3, distinct from the initial inter-block `ctx` that seeds it.

---

## 7. Keyframe Frame Header (RFC §9, §19.2)

### 7.1 Two boolean partitions

`Vp8Encoder` holds two independent boolean encoders:

```csharp
private readonly Vp8BoolEncoder _header = new(8192);   // "first partition"
private readonly Vp8BoolEncoder _tokens = new(8192);   // DCT token partition
```

The **first partition** carries the frame header *and* the per-macroblock modes (`WriteYMode`/`WriteUvMode`). The **token partition** carries all DCT coefficient tokens. v1 uses exactly one token partition (`log2_nbr_of_dct_partitions = 0`).

### 7.2 `WriteFrameHeader` — exact field order

The keyframe header fields are written in this exact order (RFC §9.x; the field-by-field layout is §19.2):

```csharp
_header.WriteFlag(false); // color_space = 0
_header.WriteFlag(false); // clamping_type = 0
_header.WriteFlag(false); // segmentation_enabled = 0
_header.WriteFlag(false); // filter_type = 0 (normal loop filter)
_header.WriteLiteral((uint)_filterLevel, 6); // loop_filter_level
_header.WriteLiteral(0, 3); // sharpness_level = 0
_header.WriteFlag(false); // mb_lf_adjustments: loop_filter_adj_enable = 0
_header.WriteLiteral(0, 2); // log2_nbr_of_dct_partitions = 0

// quant_indices()
_header.WriteLiteral((uint)_qIndex, 7); // y_ac_qi (base index)
_header.WriteFlag(false); // y_dc_delta  not present
_header.WriteFlag(false); // y2_dc_delta not present
_header.WriteFlag(false); // y2_ac_delta not present
_header.WriteFlag(false); // uv_dc_delta not present
_header.WriteFlag(false); // uv_ac_delta not present

_header.WriteFlag(false); // refresh_entropy_probs = 0 (key frame)

// token_prob_update(): code "no update" for every coefficient probability.
ReadOnlySpan<byte> upd = Vp8DefaultProbs.CoeffUpdateProbs;
for (int i = 0; i < upd.Length; i++)
    _header.WriteBool(upd[i], 0);

_header.WriteFlag(false); // mb_no_skip_coeff = 0 (every MB codes its residual)
```

Field-by-field reference:

| # | Field | Coding | Value (v1) | RFC |
|---|---|---|---|---|
| 1 | `color_space` | `L(1)` | 0 (YUV) | §9.2 |
| 2 | `clamping_type` | `L(1)` | 0 (clamp required) | §9.2 |
| 3 | `segmentation_enabled` | `L(1)` | 0 | §9.3, §10 |
| 4 | `filter_type` | `L(1)` | 0 (normal loop filter) | §9.4, §15 |
| 5 | `loop_filter_level` | `L(6)` | `_filterLevel` (0..63) | §9.4 |
| 6 | `sharpness_level` | `L(3)` | 0 | §9.4 |
| 7 | `loop_filter_adj_enable` | `L(1)` | 0 | §9.4 |
| 8 | `log2_nbr_of_dct_partitions` | `L(2)` | 0 (one partition) | §9.5 |
| 9 | `y_ac_qi` (base qindex) | `L(7)` | `_qIndex` (0..127) | §9.6 |
| 10–14 | 5× delta-present flags | `L(1)` each | 0 (no DC/AC deltas) | §9.6 |
| 15 | `refresh_entropy_probs` | `L(1)` | 0 | §9.7 |
| 16 | `token_prob_update` | 1056× `B(p, 0)` | all "no update", `p = CoeffUpdateProbs[i]` | §9.8, §13.4 |
| 17 | `mb_no_skip_coeff` | `L(1)` | 0 | §9.10, §11.1 |

Notes:
- Field 16 is **not** a literal run: each of the 1056 update flags is a *boolean* coded against its own probability `CoeffUpdateProbs[i]`. Coding 0 ("no update") still advances the arithmetic coder by the amount that probability dictates, which the decoder mirrors. This is why `CoeffUpdateProbs` must be byte-exact even though no probability is ever actually updated.
- The quant deltas (fields 10–14) are *present* flags; coding 0 means "delta absent", so the per-block-type quantizers are derived purely from `y_ac_qi` (single segment) — see `Vp8Quant.ForBaseIndex` in `Vp8Quant.cs`.
- `mb_no_skip_coeff = 0` means no per-MB skip flag is coded, so every macroblock codes a full residual (matching v1's no-skip scope).

The keyframe-only fields (`color_space`, `clamping_type`, and the absence of inter-frame reference/probability-update fields) follow RFC §19.2's "if (key_frame)" branch.

### 7.3 Mode coding placement

After computing each macroblock, `EncodeMacroblock` writes its luma and chroma modes into the **header** partition and its residuals into the **token** partition:

```csharp
Vp8Tokens.WriteYMode(_header, yMode);
Vp8Tokens.WriteUvMode(_header, uvMode);
CodeResiduals(mbX, y2Levels, yAcLevels, uLevels, vLevels);
```

So the first partition's byte layout is: `[frame header][MB(0,0) modes][MB(1,0) modes]...` in raster macroblock order, and the token partition is the parallel stream of residuals. The decoder reads modes and tokens from the two partitions in lockstep.

---

## 8. The In-Loop Deblocking Filter (signalled, decoder-applied)

VP8's loop filter smooths block edges in the **reconstructed** frame. Critically, **intra prediction reads pre-filter pixels** — the encoder reconstructs each block exactly as the decoder will *before* filtering, predicts from those unfiltered neighbours, and merely **signals** the filter strength in the header. The decoder applies the filter as a post-process. Because v1's prediction uses pre-filter reconstruction (the `_recY/_recU/_recV` planes are never filtered by the encoder), encoder and decoder stay bit-aligned regardless of the filter level.

### 8.1 `FilterLevelForQIndex`

```csharp
internal static int FilterLevelForQIndex(int qIndex)
{
    int level = (qIndex * 3 / 8) - 1;
    return Math.Clamp(level, 0, 63);
}
```

Rationale (from the method doc): higher quantization produces more blocking artifacts, so it gets a stronger filter; near-lossless frames (small `qIndex`) get little or none. The derivation is a tunable affine map of `qIndex`, clamped to the 6-bit `loop_filter_level` field range `[0, 63]`.

### 8.2 Override hook

The constructor accepts a `filterLevelOverride`; `-1` means "auto from the quantizer", any value `0..63` overrides it (clamped):

```csharp
_filterLevel = filterLevelOverride >= 0
    ? Math.Clamp(filterLevelOverride, 0, 63)
    : FilterLevelForQIndex(qIndex);
```

This is exposed through the second `Encode` overload for tuning and for tests that want to isolate filter behavior.

> **Clean-room / RFC alignment:** the *filter itself* (the edge-limit and high-edge-variance math of RFC §15) is the decoder's responsibility; the encoder only writes `loop_filter_level`, `sharpness_level = 0`, and `loop_filter_adj_enable = 0`. v1 deliberately leaves sharpness and per-segment adjustments off.

---

## 9. Frame Assembly — Two Partitions, Start Code, Frame Tag (RFC §9.1, §19.1)

After all macroblocks are coded, both encoders are flushed and the frame is assembled:

```csharp
private byte[] Run(int width, int height)
{
    WriteFrameHeader();
    for (int mbY = 0; mbY < _img.MbHeight; mbY++)
    {
        Array.Clear(_leftY); Array.Clear(_leftU); Array.Clear(_leftV); _leftY2 = 0;
        for (int mbX = 0; mbX < _img.MbWidth; mbX++)
            EncodeMacroblock(mbX, mbY);
    }
    _header.Finish();
    _tokens.Finish();
    return Assemble(width, height);
}
```

### 9.1 `Assemble`

```csharp
private byte[] Assemble(int width, int height)
{
    int firstPartSize = _header.Length;
    uint tag = 0u                       // key_frame = 0
        | (0u << 1)                     // version = 0
        | (1u << 4)                     // show_frame = 1
        | ((uint)firstPartSize << 5);   // first partition size (19 bits)

    int total = 3 + 7 + _header.Length + _tokens.Length;
    var result = new byte[total];
    result[0] = (byte)(tag & 0xFF);
    result[1] = (byte)((tag >> 8) & 0xFF);
    result[2] = (byte)((tag >> 16) & 0xFF);

    result[3] = 0x9D;
    result[4] = 0x01;
    result[5] = 0x2A;
    BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(6, 2), (ushort)width);
    BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(8, 2), (ushort)height);

    _header.WrittenBytes.CopyTo(result.AsSpan(10));
    _tokens.WrittenBytes.CopyTo(result.AsSpan(10 + _header.Length));
    return result;
}
```

### 9.2 The 3-byte frame tag (RFC §9.1, §19.1)

The keyframe frame tag is a little-endian 24-bit field packed bit-by-bit:

| Bits | Field | v1 value |
|---|---|---|
| 0 | `key_frame` | 0 (**0 = key frame** in VP8's inverted convention) |
| 1–3 | `version` | 0 |
| 4 | `show_frame` | 1 |
| 5–23 | `first_part_size` | `_header.Length` (19 bits) |

The tag is written as three little-endian bytes (`tag & 0xFF`, `tag >> 8`, `tag >> 16`). `first_part_size` is the byte length of the first (header + modes) partition, which the decoder uses to find the boundary between the header partition and the token partition(s).

### 9.3 The keyframe start code and dimensions (RFC §9.1)

Immediately after the 3-byte tag, a keyframe carries:

| Offset | Bytes | Meaning |
|---|---|---|
| 3 | `0x9D 0x01 0x2A` | Keyframe start code (uncompressed, fixed) |
| 6–7 | `width` | 16-bit little-endian (low 14 bits = width; upscale bits 0) |
| 8–9 | `height` | 16-bit little-endian (low 14 bits = height) |

The start code `9D 01 2A` is the mandatory keyframe sync marker. The width/height here are the visible dimensions; the two high bits of each 16-bit field are horizontal/vertical scale (0 = no upscale), left implicitly 0 because `width`/`height` are validated to `[1, 16383]` (14 bits) in `Encode`.

### 9.4 Final layout

```
[0..2]   frame tag (3 bytes, LE)
[3..5]   start code 9D 01 2A
[6..7]   width  (LE16)
[8..9]   height (LE16)
[10..]   first partition  (_header.WrittenBytes)
[10+N..] token partition  (_tokens.WrittenBytes), N = firstPartSize
```

Total length is `3 + 7 + header.Length + tokens.Length` (`3` tag + `7` start-code/dimensions). This bare bitstream is the payload `WebpContainerWriter.EncodeLossy` writes into a `VP8 ` chunk.

---

## 10. Orchestration Glue (for context)

The end-to-end keyframe flow inside `EncodeMacroblock`, for situating the entropy layer. Detailed math lives in the sibling files cited.

1. **Color** — `Vp8Color.FromRgba` (`Vp8Color.cs`) converts RGBA to a padded YCbCr 4:2:0 `Vp8YuvImage`, edge-replicating partial macroblocks.
2. **Predict** — `BestMode`/`BestChromaMode` pick the SSE-minimizing whole-block intra mode among DC/V/H/TM (modes 0..3); `BuildPrediction` calls `Vp8Predict.Predict` (`Vp8Predict.cs`) reading the bordered reconstruction planes (top border 127, left border 129).
3. **Transform** — `Vp8Transform.ForwardDct` per 4x4 sub-block; the 16 luma DCs go through `ForwardWht` to form the Y2 block (`Vp8Transform.cs`).
4. **Quantize** — `Vp8Quant.Quantize` with the per-block-type steps from `Vp8Quant.ForBaseIndex(qIndex)` (`Vp8Quant.cs`).
5. **Reconstruct** — `Vp8Quant.Dequantize` → `InverseWht`/`InverseDct` → `StoreReconstruction`, producing the exact pixels the decoder will, so the next block predicts from decoder-correct neighbours.
6. **Entropy** — modes to `_header`, residuals to `_tokens` (this spec).

`QualityToQIndex` maps quality 0..100 to base qindex 0..127:

```csharp
internal static int QualityToQIndex(int quality)
{
    int q = Math.Clamp(quality, 0, 100);
    return Math.Clamp((int)Math.Round((100 - q) * 1.27), 0, 127);
}
```

---

## 11. Key Decisions Summary

| Decision | Choice | Rationale / source |
|---|---|---|
| Boolean coder | Verbatim transcription of RFC 6386 §7.3 `write_bool` / `add_one_to_output` / `flush_bool_encoder` | One mishandled carry corrupts the whole stream; fidelity to the reference is mandatory |
| Carry propagation | Backward `0xFF`→`0x00` ripple, no lower bound check | RFC guarantees a preceding byte always absorbs the carry |
| Literals `L(n)` | MSB-first prob-128 booleans | Fair-coin booleans = embedded binary literal (RFC §9.1) |
| Token tree representation | Flat `sbyte[]`, leaves `-token`, paths precomputed by DFS | Avoids per-coefficient tree walks; `node >> 1` indexes probs |
| EOB skip after a zero | Start path at index 1 (node 2) | After a 0 coefficient the next position can't be EOB (RFC §13.3) |
| Probability tables | `[4][8][3][11]` flattened, with `Sum` checksums (174918 / 268469) | Verbatim from RFC §13.5 / §13.4; checksums catch transcription errors |
| **Plane convention** | **Y2 = plane 1, luma AC = plane 0 (firstCoeff 1), chroma = plane 2** | RFC §13.3; luma DC is hoisted into the Y2 WHT block |
| Per-frame prob update | None — code "no update" for all 1056 flags against `CoeffUpdateProbs` | v1 keeps defaults; flags still consume coder state to stay in sync (RFC §9.8) |
| DCT partitions | 1 (`log2_nbr_of_dct_partitions = 0`) | Simplest valid layout (RFC §9.5) |
| Quant deltas | All 5 delta-present flags = 0 | Single segment; quantizers from `y_ac_qi` only (RFC §9.6) |
| Skip flag | `mb_no_skip_coeff = 0` | v1 codes every MB's residual (RFC §9.10) |
| Loop filter | Signalled only; intra prediction uses pre-filter pixels | Decoder applies RFC §15; encoder reconstructs unfiltered for prediction |
| Filter level | `(qIndex * 3 / 8) - 1`, clamped `[0,63]`, override hook | Stronger filter at higher quant; tunable (RFC §9.4 / §15) |
| Frame tag | `key_frame=0, version=0, show_frame=1, first_part_size` packed LE | RFC §9.1 / §19.1 |
| Keyframe start code | `9D 01 2A` + LE16 width + LE16 height | Mandatory sync marker (RFC §9.1) |
| Two partitions | Header+modes in `_header`, tokens in `_tokens` | Matches VP8's two-stream layout; sizes recorded in tag |

---

## 12. Verification

The output of this layer is verified end-to-end against an independent oracle. The verification is real, not aspirational: the xUnit suite decodes every encoder output with **ImageSharp** (Apache-2.0), which is a separate clean-room decoder, never consulted as a source.

**What is checked:**

1. **Structural well-formedness.** ImageSharp parses the assembled `VP8 ` chunk: it must find the `9D 01 2A` start code, read the LE16 width/height matching the input, split the first partition at `first_part_size`, and decode both partitions without an arithmetic-coder desync. A single wrong carry, a misordered header field, or a wrong `CoeffUpdateProbs` byte manifests as a decode failure or a corrupt image — so successful decode is a strong end-to-end check of §3, §7, and §9.

2. **Bounded PSNR for lossy.** Each lossy round-trip (RGBA → `Vp8Encoder.Encode` → WebP → ImageSharp decode → RGBA) must decode to a PSNR above a fixed floor versus the source. This confirms the prediction/transform/quant/reconstruct loop and the residual coding agree with a conforming decoder; a token-tree, band, zig-zag, or sign error degrades PSNR below the floor.

3. **Decoder-exact reconstruction.** Because intra prediction reads the same reconstructed neighbours the decoder produces (pre-filter), the encoder's internal reconstruction must match the decoder's; PSNR being *stable* across filter levels (via the override hook) exercises that the filter is decoder-only.

**Transcription guards (no oracle needed):**

- `DefaultCoeffProbs` and `CoeffUpdateProbs` each have a documented byte-sum (174918, 268469); a unit test summing the 1056-byte spans catches any single-byte error.
- `CoeffTree` / `KfYModeTree` / `KfUvModeTree` are validated indirectly: `BuildPaths` must produce exactly `NumTokens` / 5 / 4 complete root-to-leaf paths, or path lookup throws/null-derefs at coding time.

The combined VP8 lossy + alpha path is part of the 135-test suite; lossless+alpha round-trips exactly and lossy decodes to bounded PSNR, with ImageSharp as the independent oracle.

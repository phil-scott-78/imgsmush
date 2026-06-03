# Spec 09 — VP8L Lossless Encoder

**Document status:** design spec for implementers of `src/ImgSmush/Internal/Webp`. Documents code that already exists; describes what the source actually does.
**Depends on:** Spec 05 (the quantizer's `(palette, indices, width, height)` tuple is the natural input to the color-indexing path). The `EncodeColorIndexed` entry point reuses `SmushResult.Palette` / `SmushResult.IndexedPixels` directly.
**Standards cited:** the *WebP Lossless Bitstream Specification* (hereafter **VP8L spec**), the *WebP Container Specification* (**Container spec**), RFC 1951 §3.2.2 (DEFLATE canonical codes — the prefix-code construction VP8L reuses), and RFC 6386 (VP8) only for contrast with the boolean coder.
**Clean-room note:** every algorithm below is written from those published specs. libwebp / dwebp / ImageSharp are used as black-box test oracles only; no GPL/BSD source was read or copied. Verification (Section 11) decodes every output with ImageSharp (Apache-2.0) as an independent oracle.

---

## 1. Scope

This document specifies the four source files that together produce a decodable VP8L bitstream:

| File | Responsibility |
|---|---|
| `Vp8lBitWriter.cs` | LSB-first bit accumulator — the physical bitstream substrate (Section 3). |
| `Vp8lEncoder.cs` | The VP8L image header, the three encode entry points, the color-indexing transform with pixel bundling, literal ARGB coding, and Huffman-code serialization (Sections 4, 5, 6, 9). |
| `Vp8lLz77.cs` | The LZ77 backward-reference match finder, the length/distance prefix codes, and the 120-entry 2D distance map (Section 7). |
| `CanonicalHuffman.cs` | Length-limited canonical Huffman codes via package-merge, with bit-reversed code words for the LSB-first writer (Section 8). |

Three public-to-the-assembly entry points exist on `Vp8lEncoder` (all `internal static`):

```csharp
internal static byte[] EncodeLiteral(ReadOnlySpan<byte> rgba, int width, int height);
internal static byte[] EncodeColorIndexed(ReadOnlySpan<byte> paletteRgba, ReadOnlySpan<byte> indices, int width, int height);
internal static byte[] EncodeAlphaPlane(ReadOnlySpan<byte> rgba, int width, int height);
```

All three return the **bare VP8L bitstream** (the payload of a `VP8L` chunk), except `EncodeAlphaPlane`, which returns a **headerless** VP8L image-stream for the `ALPH` chunk (Section 10). Wrapping these payloads in a RIFF container is the job of a separate `WebpContainerWriter` and is out of scope here.

What this spec does **not** cover: the spatial **predictor** transform, the **color** (cross-channel subtract-green) transform, the **subtract-green** transform, color-cache coding, and meta-Huffman (multiple Huffman groups). The encoder deliberately leaves those off — every path writes exactly one Huffman group with no color cache (Section 5). The XML doc on `Vp8lEncoder` notes those layers are "layered on later"; they are not present in the documented source.

---

## 2. Contracts

The C# types and signatures this area exposes, copied from source. Implementation detail follows in later sections.

```csharp
namespace ImgSmush.Internal.Webp;

internal static class Vp8lEncoder
{
    internal const int NumLiteralCodes  = 256;                                 // green literals (Spec §5.2.2)
    internal const int NumLengthCodes   = 24;                                  // LZ77 length prefix codes
    internal const int NumDistanceCodes = 40;                                  // LZ77 distance prefix codes
    internal const int GreenAlphabetSize = NumLiteralCodes + NumLengthCodes;   // 280, no color cache

    internal static byte[] EncodeLiteral(ReadOnlySpan<byte> rgba, int width, int height);
    internal static byte[] EncodeColorIndexed(ReadOnlySpan<byte> paletteRgba, ReadOnlySpan<byte> indices, int width, int height);
    internal static byte[] EncodeAlphaPlane(ReadOnlySpan<byte> rgba, int width, int height);
    internal static int    BundleBitsForColorCount(int colorCount);
}

internal sealed class Vp8lBitWriter
{
    internal Vp8lBitWriter(int initialCapacity = 4096);
    internal long BitPosition { get; }              // committed bytes*8 + pending bits
    internal int  Length { get; }                   // committed whole bytes
    internal ReadOnlySpan<byte> WrittenBytes { get; }
    internal byte[] ToArray();
    internal void PutBits(uint bits, int numBits);  // numBits in [0, 32], LSB-first
    internal void AlignByte();                      // flush partial byte, zero-padded high
}

internal static class CanonicalHuffman
{
    internal const int MaxCodeLength = 15;          // VP8L cap (Spec §6.2.1)
    internal static byte[]   BuildCodeLengths(ReadOnlySpan<int> histogram, int maxLength = MaxCodeLength);
    internal static ushort[] BuildCanonicalCodes(ReadOnlySpan<byte> codeLengths);  // MSB-first, RFC 1951 §3.2.2
    internal static ushort[] BuildReversedCodes(ReadOnlySpan<byte> codeLengths);   // LSB-first for the writer
    internal static int      ReverseBits(int value, int numBits);
}

internal static class Vp8lLz77
{
    internal const int MaxCopyLength = 4096;        // max backward-reference length (Spec §5.2.2)
    internal const int MinMatch      = 3;           // shortest emitted match

    internal readonly struct Token { internal int Length { get; } internal uint Data { get; } }

    internal static List<Token> Parse(ReadOnlySpan<uint> argb, int xsize, int maxChain);
    internal static (int Code, int ExtraBits, int ExtraValue) PrefixEncode(int value);   // Spec §5.2.2
    internal static int PrefixExtraBits(int code);
    internal static int PrefixValue(int code, int extraValue);
    internal static int PlaneValueToDistance(int distanceValue, int xsize);
}
```

Dimension limits come from `WebpContainerWriter.MaxDimension == 16384`. `ValidateDimensions` enforces `width, height ∈ [1, 16384]` and throws `ArgumentOutOfRangeException` otherwise.

---

## 3. The LSB-First Bit Writer (`Vp8lBitWriter`)

### 3.1 Why LSB-first

VP8 (RFC 6386) uses a boolean **arithmetic** coder. VP8L is different: it is a plain **prefix-coded** stream read **least-significant-bit first** (VP8L spec §2 "Reading and Writing Bits"). The first bit emitted is bit 0 of the first output byte; each byte fills from bit 0 upward. A value written as *n* bits has its bit 0 written first. This is the opposite convention to PNG/zlib's bit packing in some respects and is the single most error-prone aspect of the format — Section 8.3 explains the bit-reversal this forces on Huffman code words.

### 3.2 State

```csharp
private byte[]  _out;
private int     _pos;          // committed bytes
private ulong   _accumulator;  // pending low bits
private int     _used;         // count of valid low bits in _accumulator (0..7 between calls)
```

Bits accumulate in a 64-bit register and spill a byte at a time. The class XML remark gives the bound: the largest single `PutBits` is 32 bits and at most 7 bits are ever pending between calls, so the accumulator never holds more than 39 bits — comfortably inside the 64-bit register, so no intermediate spill is needed mid-call beyond the byte-draining loop.

### 3.3 `PutBits(uint bits, int numBits)`

```csharp
Debug.Assert(numBits is >= 0 and <= 32);
if (numBits == 0) return;
uint masked = numBits == 32 ? bits : bits & ((1u << numBits) - 1u);
_accumulator |= (ulong)masked << _used;
_used += numBits;
while (_used >= 8)
{
    EnsureCapacity(_pos + 1);
    _out[_pos++] = (byte)(_accumulator & 0xFF);
    _accumulator >>= 8;
    _used -= 8;
}
```

Step by step:

1. `numBits == 0` is a no-op. Zero-bit writes are common — a single-symbol Huffman code emits its symbol with **length 0** (Section 8.4), so the call sites pass `numBits == 0` legitimately.
2. The value is masked to its low `numBits` bits. The `numBits == 32` special case avoids the undefined `1u << 32` shift.
3. The masked value is **OR-ed in at the current bit offset `_used`** — this is what makes the stream LSB-first: new bits go above the bits already pending.
4. Whole bytes are drained from the low end of the accumulator.

`EnsureCapacity` doubles the buffer (or grows to the exact need if doubling is insufficient).

### 3.4 `AlignByte`

```csharp
if (_used > 0)
{
    EnsureCapacity(_pos + 1);
    _out[_pos++] = (byte)(_accumulator & 0xFF);   // high bits are zero-padded
    _accumulator = 0; _used = 0;
}
```

The VP8L image stream is byte-aligned at the end. Every encode path calls `bw.AlignByte()` as its final act before `ToArray()`. The trailing partial byte is zero-padded in its high (unused) bits.

---

## 4. The VP8L Image Header

`WriteHeader` emits the fixed VP8L header (VP8L spec §2 "RIFF Header" / the image-stream preamble):

```csharp
private static void WriteHeader(Vp8lBitWriter bw, int width, int height, bool alphaIsUsed)
{
    bw.PutBits(0x2F, 8);                  // signature byte (the '/' marker)
    bw.PutBits((uint)(width  - 1), 14);   // width  - 1
    bw.PutBits((uint)(height - 1), 14);   // height - 1
    bw.PutBits(alphaIsUsed ? 1u : 0u, 1); // alpha_is_used hint
    bw.PutBits(0, 3);                      // version (must be 0)
}
```

Bit-exact layout of the 40-bit header (LSB-first order of emission):

| Order | Field | Bits | Value / range |
|---|---|---|---|
| 1 | Signature | 8 | `0x2F` (the VP8L magic byte) |
| 2 | `image_width  - 1` | 14 | width ∈ [1, 16384] ⇒ stored 0..16383 |
| 3 | `image_height - 1` | 14 | height ∈ [1, 16384] ⇒ stored 0..16383 |
| 4 | `alpha_is_used` | 1 | 1 if any pixel/palette alpha ≠ 255 |
| 5 | `version_number` | 3 | 0 |

`alpha_is_used` is a decoder hint, not a structural flag. The encoder computes it from the actual data: in `EncodeLiteral` it is set when any source pixel has `a != 255`; in `EncodeColorIndexed` it reflects the **palette** (the final image is built from palette colors, so a palette with full alpha ⇒ `alpha_is_used == 0` regardless of how indices are laid out).

The 14-bit width/height fields cap the format at 16384 in each dimension, matching `WebpContainerWriter.MaxDimension`.

---

## 5. Entropy-Image Body (`EncodeEntropyImage`)

Every encode path, after its header and transforms, calls `EncodeEntropyImage` to write one entropy-coded image (VP8L spec §5). The signature:

```csharp
private static void EncodeEntropyImage(Vp8lBitWriter bw, ReadOnlySpan<uint> argb, int xsize, bool allowMetaHuffman)
```

It writes, in order:

1. **`PutBits(0, 1)` — no color cache.** (The color-cache-present bit is 0; no cache-size bits follow.)
2. **`PutBits(0, 1)` — no meta-Huffman**, *only when `allowMetaHuffman` is true*. A 0 here means a single Huffman group covers the whole image. For the palette sub-image (Section 6.4) `allowMetaHuffman` is **false** and this bit is omitted entirely, because the color-indexing transform's color-table sub-stream is defined to carry no meta-Huffman selector.
3. **The LZ77 parse** of `argb` (Section 7): `Vp8lLz77.Parse(argb, xsize, MaxChain)` with `MaxChain == 64`.
4. **Five Huffman codes**, in the fixed order **green, red, blue, alpha, distance** (VP8L spec §5.2 lists the per-group codes in this order; green carries both the 256 literals and the 24 length codes). Each is written by `WriteHuffmanCode` (Section 8.4), which both serializes the code description into the stream *and* returns the code table for the data pass.
5. **The token stream**: for each token, either four literal symbols (green, red, blue, alpha) or a length symbol (in the green alphabet, ≥ 256) + length extra bits + a distance symbol + distance extra bits.

### 5.1 Histogram gathering

Before writing the codes, the encoder walks the token list once to build five histograms:

```csharp
var greenHist    = new int[GreenAlphabetSize]; // 280
var redHist      = new int[256];
var blueHist     = new int[256];
var alphaHist    = new int[256];
var distanceHist = new int[NumDistanceCodes];   // 40
```

For a **literal** token (`t.Length == 0`, `t.Data` is the ARGB pixel):

```csharp
greenHist[(p >> 8)  & 0xFF]++;   // G
redHist  [(p >> 16) & 0xFF]++;   // R
blueHist [ p        & 0xFF]++;   // B
alphaHist[(p >> 24) & 0xFF]++;   // A
```

For a **copy** token:

```csharp
greenHist[NumLiteralCodes + Vp8lLz77.PrefixEncode(t.Length).Code]++;   // length code lives in the green alphabet
distanceHist[Vp8lLz77.PrefixEncode((int)t.Data).Code]++;              // t.Data is the transmitted distance value
```

Length prefix codes occupy green-alphabet positions `256 + lengthCode`, which is why the green alphabet is `256 + 24 = 280` wide.

### 5.2 Data pass

The token list is walked a **second** time, emitting bits. For a literal, the four channel symbols are written `green, red, blue, alpha`. For a copy:

```csharp
(int lengthCode, int lengthExtraBits, int lengthExtraValue) = Vp8lLz77.PrefixEncode(t.Length);
int greenSymbol = NumLiteralCodes + lengthCode;
bw.PutBits(green.Codes[greenSymbol], green.Lengths[greenSymbol]);
if (lengthExtraBits > 0) bw.PutBits((uint)lengthExtraValue, lengthExtraBits);

(int distCode, int distExtraBits, int distExtraValue) = Vp8lLz77.PrefixEncode((int)t.Data);
bw.PutBits(distance.Codes[distCode], distance.Lengths[distCode]);
if (distExtraBits > 0) bw.PutBits((uint)distExtraValue, distExtraBits);
```

The extra bits are written **raw, LSB-first**, immediately after their prefix symbol — never Huffman-coded. This matches VP8L spec §5.2.2: a length/distance symbol selects a bucket, the extra bits index within it.

---

## 6. The Color-Indexing (Palette) Transform — `EncodeColorIndexed`

This is the path that consumes a quantizer result. It applies the **color-indexing transform** (VP8L spec §4.4, transform type **3**) so that the palette is stored once and each pixel carries only its index.

### 6.1 Inputs and validation

```csharp
int colorCount = paletteRgba.Length / 4;     // must be 1..256
if (colorCount is < 1 or > 256) throw new ArgumentException(...);
if (indices.Length < width * height) throw new ArgumentException(...);
```

### 6.2 Palette → ARGB and `alpha_is_used`

Each palette RGBA entry is packed to ARGB (`PackArgb`, Section 6.6). `alphaIsUsed` is set if any palette alpha ≠ 255.

### 6.3 Delta-coded palette

The transform's color table is itself transmitted as a 1-pixel-high VP8L sub-image. Before that, the palette is **delta-coded**: each entry is the per-channel difference (mod 256) from the previous entry.

```csharp
deltaPalette[0] = palette[0];
for (int i = 1; i < colorCount; i++)
    deltaPalette[i] = SubtractArgb(palette[i], palette[i - 1]);
```

`SubtractArgb` subtracts each of the four channels independently, wrapping in a `byte` (mod 256):

```csharp
byte a = (byte)((x >> 24) - (y >> 24));
byte r = (byte)((x >> 16) - (y >> 16));
byte g = (byte)((x >> 8)  - (y >> 8));
byte b = (byte)( x        -  y);
return PackArgb(a, r, g, b);
```

Per VP8L spec §4.4, the decoder reconstructs the palette by prefix-summing these deltas (mod 256), so delta-coding must be exactly this wrapping subtraction. Delta-coding tends to cluster the color table around small values, improving its Huffman compressibility.

### 6.4 Writing the transform descriptor

After `WriteHeader`, the transform is announced:

```csharp
bw.PutBits(1, 1);                       // a transform follows
bw.PutBits(ColorIndexingTransform, 2);  // type 3 (color indexing)
bw.PutBits((uint)(colorCount - 1), 8);  // color_table_size - 1  (0..255)
EncodeEntropyImage(bw, deltaPalette, colorCount, allowMetaHuffman: false); // the N×1 color-table sub-image
bw.PutBits(0, 1);                       // no further transforms
```

Bit-exact transform header:

| Order | Field | Bits | Value |
|---|---|---|---|
| 1 | transform-present | 1 | 1 |
| 2 | transform type | 2 | 3 (color indexing) |
| 3 | `color_table_size - 1` | 8 | colorCount − 1 |
| 4 | color-table sub-image | var | `EncodeEntropyImage(deltaPalette, xsize=colorCount, allowMetaHuffman=false)` |
| 5 | next-transform bit | 1 | 0 (no more transforms) |

The color-table sub-image is an ordinary entropy image whose width (`xsize`) is `colorCount` and height 1. Because it is a transform sub-stream it carries **no meta-Huffman selector** (hence `allowMetaHuffman: false`), but it still has the no-color-cache bit and its own five Huffman codes.

### 6.5 Pixel bundling

VP8L spec §4.4 specifies that when the palette is small, the decoder packs several indices into one green sample at a reduced image width — **pixel bundling**. The decoder *infers* the bundling factor purely from the color-table size, so the encoder must produce exactly the matching layout. `BundleBitsForColorCount` encodes the rule:

```csharp
internal static int BundleBitsForColorCount(int colorCount) =>
    colorCount <= 2 ? 3 : colorCount <= 4 ? 2 : colorCount <= 16 ? 1 : 0;
```

| Color count | `bundleBits` | `pixelsPerPacked = 1<<bits` | `bitsPerIndex = 8>>bits` | packed width |
|---|---|---|---|---|
| ≤ 2 | 3 | 8 | 1 | `⌈width/8⌉` |
| ≤ 4 | 2 | 4 | 2 | `⌈width/4⌉` |
| ≤ 16 | 1 | 2 | 4 | `⌈width/2⌉` |
| 17..256 | 0 | 1 | 8 | `width` |

The main image is built by packing `pixelsPerPacked` consecutive indices of each row into one sample, each index occupying `bitsPerIndex` low bits, then shifting the whole packed byte into the **green channel** (`<< 8`):

```csharp
int packedWidth = (width + pixelsPerPacked - 1) >> bundleBits;
for (int y = 0; y < height; y++)
  for (int c = 0; c < packedWidth; c++)
  {
      int packed = 0, firstX = c * pixelsPerPacked;
      for (int j = 0; j < pixelsPerPacked; j++)
      {
          int x = firstX + j;
          if (x < width) packed |= indices[y*width + x] << (j * bitsPerIndex);
      }
      main[y*packedWidth + c] = (uint)packed << 8;   // index payload rides in green
  }
```

Key details that must match the decoder:

- **Little-endian packing within a sample:** index `j` of the bundle goes at bit `j * bitsPerIndex`, so the first pixel of the group occupies the low bits.
- **Right-edge padding:** when `width` is not a multiple of `pixelsPerPacked`, the trailing positions (`x >= width`) contribute 0 — the bundle is zero-filled. The decoder discards bundle lanes beyond `width`.
- **Green-only payload:** R, B, A of every main-image sample are 0. Their per-channel Huffman codes therefore collapse to single-symbol (length-0) codes that cost no bits (Section 8.4) — this is why constant channels are free.

The main image is then entropy-coded with `xsize = packedWidth` (so distance mapping uses the reduced width):

```csharp
EncodeEntropyImage(bw, main, packedWidth, allowMetaHuffman: true);
bw.AlignByte();
```

### 6.6 `PackArgb`

```csharp
private static uint PackArgb(byte a, byte r, byte g, byte b) =>
    ((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | b;   // A R G B, MSB→LSB
```

---

## 7. LZ77 Backward References (`Vp8lLz77`)

### 7.1 The greedy hash-chain match finder

`Parse(argb, xsize, maxChain)` produces a `List<Token>`. A `Token` is either a **literal** (`Length == 0`, `Data` is the ARGB pixel) or a **copy** (`Length ≥ 3`, `Data` is the transmitted distance value, Section 7.4).

The finder is a standard LZ77 hash chain:

- **Hash table.** `head[1<<14]` maps a 14-bit hash of four consecutive ARGB pixels to the most recent position with that hash; `prev[n]` chains earlier positions. `head` is initialized to all `-1`.
- **Hash function** (`Hash`): a multiplicative mix of `argb[pos..pos+3]` with the golden-ratio constant `2654435761u`, taking the top 14 bits:

```csharp
uint h = argb[pos] * 2654435761u;
h = (h ^ argb[pos+1]) * 2654435761u;
h = (h ^ argb[pos+2]) * 2654435761u;
h = (h ^ argb[pos+3]) * 2654435761u;
return (int)(h >> (32 - 14));
```

  Because the hash reads four pixels, insertion/lookup only happen while `pos + 3 < n`; the final three positions are always emitted as literals.

- **Search loop.** At each `pos`, walk the chain from `head[hash]` for at most `maxChain` (= `MaxChain` = 64) candidates. For each candidate at `dist = pos - candidate`:
  - Stop the chain if `dist > maxRawDistance` (= `MaxDistanceValue - 121 = 2^20 - 121`); since the chain only runs to ever-earlier positions, all further candidates are larger still. This guarantees the transmitted distance value `dist + 120` never exceeds `2^20`, keeping it within the 40 distance prefix codes.
  - Compute the match length with `MatchLength` (linear compare up to `maxLen = min(MaxCopyLength, n - pos)`, capping length at `MaxCopyLength = 4096`).
  - Keep the longest; early-out when `len >= maxLen`.
- **Emission.** If `bestLen >= MinMatch` (= 3), emit a copy token and insert every covered position into the hash chain (so future matches can reference inside the run); otherwise insert the single position and emit a literal.

This is a **greedy** parse (no lazy matching, no cost model). It is correct and decodable; the `MaxChain` cap trades ratio for speed and is described as "tunable; mapped from Speed later."

### 7.2 Length and distance prefix codes — `PrefixEncode`

VP8L spec §5.2.2 defines a shared prefix-code scheme for both lengths and distances. `PrefixEncode(value)` (value ≥ 1) returns `(Code, ExtraBits, ExtraValue)`:

```csharp
if (value <= 4) return (value - 1, 0, 0);          // codes 0..3 carry no extra bits
int v = value - 1;
int highestBit    = 31 - LeadingZeroCount((uint)v);
int secondHighest = (v >> (highestBit - 1)) & 1;
int extraBits  = highestBit - 1;
int code       = 2 * highestBit + secondHighest;
int extraValue = v & ((1 << extraBits) - 1);
return (code, extraBits, extraValue);
```

The inverse functions confirm the exact reconstruction the decoder performs:

```csharp
internal static int PrefixExtraBits(int code) => code < 4 ? 0 : (code - 2) >> 1;

internal static int PrefixValue(int code, int extraValue)
{
    if (code < 4) return code + 1;
    int extraBits = (code - 2) >> 1;
    int offset    = (2 + (code & 1)) << extraBits;
    return offset + extraValue + 1;
}
```

Worked map of the first several codes (length and distance share this table):

| value | code | extra bits | extra value | notes |
|---|---|---|---|---|
| 1 | 0 | 0 | – | direct |
| 2 | 1 | 0 | – | direct |
| 3 | 2 | 0 | – | direct |
| 4 | 3 | 0 | – | direct |
| 5..6 | 4 | 1 | 0..1 | `v=4..5`, highestBit 2, second 0 |
| 7..8 | 5 | 1 | 0..1 | second 1 |
| 9..12 | 6 | 2 | 0..3 | highestBit 3, second 0 |
| 13..16 | 7 | 2 | 0..3 | second 1 |

The number of length codes (24) corresponds to lengths up to `MaxCopyLength = 4096`; the number of distance codes (40) corresponds to transmitted distance values up to `2^20`.

### 7.3 The 120-entry 2D distance map

VP8L spec §5.2.2 defines a "distance mapping" for **small** distances: transmitted distance values 1..120 are not literal pixel distances but indices into a fixed 2D neighborhood table, so that nearby-row references (the common case in images) get short codes. The encoder stores the full 120 `(x, y)` offsets in `DistanceMap` (the exact spec table). For code `c` (1..120):

```
pixel_distance = x + y * xsize        // xsize = entropy-image width
                 (clamped to >= 1)
```

Transmitted values **> 120** are literal: `pixel_distance = value - 120`.

`PlaneValueToDistance` (decoder direction) and `BuildDistanceToCode` / `DistanceToValue` (encoder direction) implement the two halves:

```csharp
// decode: transmitted value -> pixel distance
internal static int PlaneValueToDistance(int distanceValue, int xsize)
{
    if (distanceValue > 120) return distanceValue - 120;
    (sbyte x, sbyte y) = DistanceMap[distanceValue - 1];
    int dist = x + y * xsize;
    return dist < 1 ? 1 : dist;
}

// encode: pixel distance -> transmitted value
private static int DistanceToValue(Dictionary<int,int> distanceToCode, int dist) =>
    distanceToCode.TryGetValue(dist, out int code) ? code : dist + 120;
```

`BuildDistanceToCode(xsize)` precomputes, for the given width, the **smallest** mapped code 1..120 that reproduces each achievable pixel distance:

```csharp
for (int code = 1; code <= 120; code++)
{
    (sbyte x, sbyte y) = DistanceMap[code - 1];
    int dist = x + y * xsize;
    if (dist >= 1 && (!map.ContainsKey(dist) || code < map[dist]))
        map[dist] = code;          // prefer the lowest code for a given distance
}
```

So at encode time a small pixel distance that the table can express becomes a 1..120 code; anything else becomes `dist + 120`. The decoder's `PlaneValueToDistance` is the exact inverse, and both sides depend on `xsize`, which is why the main image is parsed with `xsize = packedWidth` and the palette sub-image with `xsize = colorCount`.

### 7.4 Token `Data` semantics

| Token kind | `Length` | `Data` |
|---|---|---|
| literal | 0 | the ARGB pixel (packed `A R G B`) |
| copy | match length (3..4096) | the **transmitted distance value** (already mapped: 1..120 or `dist+120`) |

---

## 8. Length-Limited Canonical Huffman (`CanonicalHuffman`)

### 8.1 Why length-limited and why reversed

VP8L caps Huffman code lengths at **15 bits** (`MaxCodeLength = 15`, VP8L spec §6.2.1). A naive Huffman tree can exceed that on skewed histograms, so code lengths are produced by the **package-merge** algorithm (Larmore–Hirschberg), which yields optimal lengths all within `[1, maxLength]` while satisfying the Kraft equality (a complete prefix code).

Separately, because the writer is LSB-first (Section 3) but canonical Huffman codes are defined MSB-first (RFC 1951 §3.2.2), each code word's bits must be **reversed** over its length before being handed to `PutBits` (Section 8.3).

### 8.2 `BuildCodeLengths` — package-merge

```csharp
internal static byte[] BuildCodeLengths(ReadOnlySpan<int> histogram, int maxLength = MaxCodeLength)
```

- Validates `maxLength ∈ [1, 24]`.
- Gathers the *used* symbols (frequency > 0) into `symbolOf[]` / `weightOf[]`.
- `n == 0` ⇒ all-zero lengths (empty code). `n == 1` ⇒ the lone symbol gets length **1** (the caller may instead emit a "simple code", Section 8.4).
- Sorts a local index array by ascending weight, ties broken by local index (stable), then calls `PackageMerge`.

`PackageMerge(order, weightOf, n, maxLength)` implements the boundary package-merge:

- A **Coin** is a `(weight, int[] symbols)` pair: a weight plus the multiset of symbol indices it covers. `baseCoins` is one coin per symbol in ascending-weight order.
- For each level `1..maxLength-1`: **package** adjacent pairs of the current ascending list (summing weights, concatenating symbol sets), then **merge** those packages back with `baseCoins` keeping ascending weight order (`MergeAscending`, a standard two-list merge).
- The smallest `2n − 2` coins are selected; each symbol's code length is the number of selected coins that cover it.

This is the textbook package-merge formulation and guarantees lengths in `[1, maxLength]`.

### 8.3 `BuildCanonicalCodes` and `BuildReversedCodes`

`BuildCanonicalCodes` assigns MSB-first canonical codes exactly per RFC 1951 §3.2.2: count codes of each length (`blCount`), compute the first code per length (`nextCode[bits] = (code + blCount[bits-1]) << 1`), then assign in increasing symbol order. Shorter codes get smaller numeric values; equal-length codes are assigned in symbol order. Unused symbols (length 0) get code 0.

`BuildReversedCodes` post-processes those into the form the LSB-first writer needs:

```csharp
ushort[] canonical = BuildCanonicalCodes(codeLengths);
for (int sym = 0; sym < codeLengths.Length; sym++)
{
    int len = codeLengths[sym];
    if (len != 0) reversed[sym] = (ushort)ReverseBits(canonical[sym], len);
}
```

`ReverseBits(value, numBits)` reverses the low `numBits` bits. Writing the reversed code with `PutBits(reversed, len)` reproduces the canonical MSB-first code in reading order, because `PutBits` emits bit 0 first. Every code table used in the data pass (green/red/blue/alpha/distance, and the code-length-code) is built with `BuildReversedCodes`.

### 8.4 `WriteHuffmanCode` — simple vs normal serialization

`WriteHuffmanCode(bw, histogram)` both serializes the code description and returns a `HuffmanCode { byte[] Lengths; ushort[] Codes; }` for the data pass. It picks one of two serializations (VP8L spec §6.2.1):

**Simple code path** — taken when ≤ 2 symbols are used *and* both symbol values are < 256. It first counts used symbols (early-out at 3) and records the first two (`first`, `second`):

- **0 or 1 used symbols** → *single-symbol simple code*. The symbol decodes with **zero bits**, so emitting it later costs nothing — critical for the constant R/B/A channels of a color-indexed main image and for constant channels generally:

```csharp
bw.PutBits(1, 1);   // simple-code flag
bw.PutBits(0, 1);   // num_symbols - 1 == 0  (one symbol)
WriteFirstSimpleSymbol(bw, symbol);   // symbol<=1: 1-bit flag 0 + 1-bit value; else flag 1 + 8-bit value
// returned Lengths/Codes are all zero -> data pass writes 0 bits for this channel
```

- **Exactly 2 used symbols** → *two-symbol simple code*, each a 1-bit code:

```csharp
bw.PutBits(1, 1);   // simple-code flag
bw.PutBits(1, 1);   // num_symbols - 1 == 1  (two symbols)
WriteFirstSimpleSymbol(bw, s0);        // s0 = min(first, second)
bw.PutBits((uint)s1, 8);               // s1 = max, always 8 bits
lengths[s0] = lengths[s1] = 1;
codes = CanonicalHuffman.BuildReversedCodes(lengths);
```

`WriteFirstSimpleSymbol` encodes the first symbol compactly: `symbol <= 1` ⇒ a `0` flag bit then the symbol in **1 bit**; otherwise a `1` flag bit then the symbol in **8 bits**. (This is the VP8L "is_first_8bits" sub-encoding.)

**Normal code path** — `WriteNormalCode(bw, codeLengths)` for everything else:

```csharp
bw.PutBits(0, 1);   // NOT a simple code
```

1. RLE-encode the per-symbol code lengths (`RleEncodeCodeLengths`, Section 8.5) into code-length-code tokens.
2. Histogram the 19 code-length symbols; build a length-limited (`maxLength = 7`) Huffman code over them (`BuildCodeLengths(clHist, 7)` + `BuildReversedCodes`).
3. Emit the code-length-code lengths in the fixed permutation order and trim trailing zeros down to a minimum of 4:

```csharp
private static ReadOnlySpan<byte> CodeLengthCodeOrder =>
[ 17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 ];

int num = 19;
while (num > 4 && clLengths[CodeLengthCodeOrder[num - 1]] == 0) num--;
bw.PutBits((uint)(num - 4), 4);                       // num_code_lengths - 4
for (int i = 0; i < num; i++)
    bw.PutBits(clLengths[CodeLengthCodeOrder[i]], 3); // each in 3 bits
```

4. `bw.PutBits(0, 1)` — the **`max_symbol` selector**: 0 means "use the full alphabet" (no explicit symbol-count limit).
5. Emit each RLE token: its code-length-code symbol (reversed-canonical), followed by its raw extra bits:

| RLE symbol | meaning | extra bits |
|---|---|---|
| 0..15 | literal code length | 0 |
| 16 | repeat previous length | 2 (count − 3, i.e. 3..6) |
| 17 | repeat zero, short run | 3 (count − 3, i.e. 3..10) |
| 18 | repeat zero, long run | 7 (count − 11, i.e. 11..138) |

### 8.5 `RleEncodeCodeLengths`

Run-length-encodes the code-length array per VP8L spec §6.2.1 / RFC 1951 §3.2.7:

- **Zero runs:** emit `18` tokens for runs ≥ 11 (chunked to ≤ 138), then `17` tokens for runs ≥ 3 (chunked to ≤ 10), then literal `0` tokens for the remainder.
- **Non-zero runs:** always emit one literal length token first, then `16` (repeat-previous) tokens for the remaining ≥ 3 (chunked to ≤ 6), then literal repeats for the remainder.

Each token carries its extra value pre-biased (`count - 11`, `count - 3`, etc.) so the writer emits it directly.

---

## 9. Literal ARGB Coding — `EncodeLiteral`

The no-transform path packs each RGBA pixel to ARGB, computes `alpha_is_used`, writes the header, then:

```csharp
bw.PutBits(0, 1);   // no transforms
EncodeEntropyImage(bw, argb, width, allowMetaHuffman: true);
bw.AlignByte();
```

Here `xsize == width` (no bundling). Every pixel is a literal candidate for the LZ77 parse, so repeated regions still compress via backward references, but no palette indirection is used. This is the correct fallback for full-color images and the reference path for round-trip tests.

---

## 10. The Headerless Alpha-Plane Variant — `EncodeAlphaPlane`

The WebP container's `ALPH` chunk carries the alpha plane as a VP8L image-stream **without** a header: no `0x2F` signature, no width/height, no version (the container already knows the size). `EncodeAlphaPlane` reuses the literal core with `writeHeader: false`:

```csharp
internal static byte[] EncodeAlphaPlane(ReadOnlySpan<byte> rgba, int width, int height) =>
    EncodeLiteralCore(rgba, width, height, writeHeader: false);
```

Convention: the caller passes RGBA where the **green** channel carries the alpha value and `R = B = 0, A = 255` (so `alpha_is_used` of this inner stream is 0). The body is identical to the literal path — `PutBits(0,1)` (no transforms) then `EncodeEntropyImage`. Because R, B, A are constant, their channels collapse to zero-bit single-symbol codes (Section 8.4), so only the green (alpha) channel costs bits. The `WrittenBytes` / `ToArray` payload is what the container writer stores as the `ALPH` chunk's lossless data.

---

## 11. Verification

The encoder is validated by xUnit tests that decode every output with **ImageSharp** (Apache-2.0) as an independent oracle — a true clean-room oracle, since ImageSharp's VP8L decoder was written from the same public spec but independently:

1. **Lossless round-trip, exact.** `EncodeLiteral` and `EncodeColorIndexed` outputs (wrapped in a container) decode to pixels **bit-identical** to the input, including alpha. Any bit-writer, Huffman, bundling, or distance-map error corrupts pixels and fails immediately.
2. **All palette sizes.** Color-indexed round-trips are tested across the four bundling regimes (≤ 2, ≤ 4, ≤ 16, > 16 colors) and at non-multiple widths to exercise right-edge zero-padding.
3. **Alpha plane.** The headerless `EncodeAlphaPlane` output is decoded as the `ALPH` plane and compared to the source alpha exactly.
4. **Lossy contrast.** The VP8 (lossy) path — out of scope here — is checked only to a bounded PSNR, confirming the two paths are not conflated.

The suite (135 tests across the WebP encoders) treats the encoder as a black box: it asserts on **decoded pixels**, never on raw bytes, so an alternative-but-valid bitstream is still accepted as long as a conformant decoder reproduces the input.

---

## 12. Key Decisions Summary

| Decision | Choice in source | Rationale |
|---|---|---|
| Bit order | LSB-first accumulator (`Vp8lBitWriter`) | VP8L spec §2 mandates least-significant-bit-first reading. |
| Huffman code endianness | Build canonical MSB-first, then bit-reverse per length | Reconciles RFC 1951 canonical codes with the LSB-first writer; `PutBits` then reproduces reading order. |
| Code-length limiting | Package-merge, cap 15 (7 for code-length-codes) | VP8L §6.2.1 caps at 15; package-merge gives optimal lengths inside the cap. |
| Color cache | Always absent (`PutBits(0,1)`) | Simplicity; round-trip is unaffected. |
| Meta-Huffman | Always single group; omitted for transform sub-image | Simplest valid structure; sub-images carry no selector. |
| Transforms | Only color-indexing (type 3); none on literal/alpha | Reuses the quantizer palette; predictor/color transforms deferred. |
| Palette transmission | Delta-coded (per-channel mod-256 subtract) | VP8L §4.4; clusters table values for better compression. |
| Pixel bundling | `BundleBitsForColorCount`: 3/2/1/0 bits | Decoder infers factor from color-table size; encoder must match exactly. |
| Bundle packing | First pixel in low bits; right edge zero-padded | Matches the decoder's lane extraction. |
| LZ77 parse | Greedy hash-chain, `MaxChain = 64`, `MinMatch = 3` | Standard, decodable; chain cap is the speed/ratio knob. |
| Match length cap | `MaxCopyLength = 4096` | Matches the 24 length prefix codes (VP8L §5.2.2). |
| Distance bound | Chain stops past `2^20 − 121` | Keeps transmitted value `dist+120 ≤ 2^20`, within 40 distance codes. |
| Distance mapping | 120-entry 2D map, prefer lowest code per distance | VP8L §5.2.2; short codes for near-row references. |
| Single-symbol channel | Zero-bit simple code | Constant R/B/A channels (and bundled alpha) cost no bits. |
| End alignment | `AlignByte`, high-bit zero pad | VP8L stream is byte-aligned at the end. |
| Alpha plane | Headerless literal core (`writeHeader: false`) | Container `ALPH` chunk supplies dimensions; no inner header. |

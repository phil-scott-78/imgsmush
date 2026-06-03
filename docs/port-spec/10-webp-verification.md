# Spec 10 — WebP Verification and Oracles

**Document status:** design + verification spec for the WebP encoder test suite (`tests/ImgSmush.Webp.Tests`).
**Depends on:** Spec 06 (VP8/VP8L entropy primitives — boolean coder, canonical Huffman, LSB bit I/O), Spec 07 (WebP container / RIFF), Spec 08 (VP8L lossless + color-indexing + alpha), Spec 09 (VP8 lossy baseline). Also reuses Spec 05's `Smush.Quantize` palette path for the end-to-end lossless gate.
**Does not depend on:** any GPL/LGPL source. ImageSharp v2 (Apache-2.0) is used **only as a black-box decode oracle in test code**; it is never referenced by `src/ImgSmush`, which stays zero-dependency. libwebp/dwebp/cwebp are likewise black-box oracles only (planned, opt-in, out-of-band).

**Clean-room note.** Every encoder under test was written from the public specifications — RFC 6386 (the VP8 Data Format and Decoding Guide), the *WebP Lossless Bitstream Specification* (VP8L), and the *WebP Container Specification* (RIFF). The decoders in this verification suite (`Vp8BoolDecoder`, `Vp8lDecoder`, `Vp8lBitReader`) were **also** written independently from those same specs, not derived from the encoder code. Third-party decoders (ImageSharp, and the planned native libwebp) are consulted only as black boxes: we feed them our bytes and inspect the pixels they return. No third-party *encoder* output is read, copied, or pattern-matched.

---

## 1. Scope

This document specifies the **verification strategy** for the WebP encoders — the test-only decoders, the ground-truth oracle, the corpus, and the pass/fail gates. It documents the code that already exists in `tests/ImgSmush.Webp.Tests`. The encoders themselves are specified in Specs 06–09; here we specify only *how their correctness is proven*.

The suite is built on a two-tier oracle discipline:

1. **Tier 1 — independent self-decoders (in-repo, fast, granular).** Test-only decoders that re-derive each bitstream layer from the spec and round-trip the encoder against them. They isolate a single layer (boolean coder, Huffman, VP8L image stream, container) so a failure points at one component. They are LSB/byte-exact and run in milliseconds.
2. **Tier 2 — ImageSharp ground-truth oracle (third-party, pure-managed, hermetic).** An independent, widely-used managed WebP decoder that proves our files are not just *self-consistent* but *standard*. It is pinned to v2 (`2.1.13`) for license cleanliness (Apache-2.0; v3+ moved to a split/commercial license).
3. **Tier 3 — native libwebp differential (planned, opt-in, out-of-band).** `dwebp`/`cwebp` from a system libwebp, run in a separate non-hermetic test project. Documented here for completeness; see §9.

The whole suite is **135 xUnit tests**, multi-targeted to **net8.0 and net10.0**, with no native dependency, so it runs identically on every OS and in CI.

---

## 2. Verification Contracts (the surfaces under test)

The tests exercise these encoder entry points (signatures copied verbatim from `src/ImgSmush`). They are the *only* production surface the gates touch.

```csharp
// Entropy primitives (Spec 06) — internal
namespace ImgSmush.Internal.Webp;

internal sealed class Vp8BoolEncoder            // RFC 6386 §7 boolean arithmetic encoder
{
    internal Vp8BoolEncoder(int initialCapacity = 4096);
    internal int Length { get; }                 // bytes written so far
    internal ReadOnlySpan<byte> WrittenBytes { get; }
    internal void WriteBool(int prob, int bit);  // prob in 1..255
    internal void WriteFlag(bool value);         // == WriteBool(128, ...)
    internal void WriteLiteral(uint value, int numBits);
    internal void WriteSignedLiteral(int value, int magnitudeBits);
    internal void Finish();                       // flush; throws if called twice
}

internal static class CanonicalHuffman           // length-limited (15-bit) canonical Huffman
{
    internal const int MaxCodeLength = 15;
    internal static byte[] BuildCodeLengths(int[] histogram);
    internal static ushort[] BuildCanonicalCodes(byte[] lengths);
    internal static ushort[] BuildReversedCodes(byte[] lengths);
    internal static int ReverseBits(int value, int length);
}

internal sealed class Vp8lBitWriter { /* PutBits(value,bits); AlignByte(); BitPosition; WrittenBytes; ToArray() */ }

// VP8L lossless (Spec 08) — internal
internal static class Vp8lEncoder
{
    internal static byte[] EncodeLiteral(ReadOnlySpan<byte> rgba, int width, int height);
    internal static byte[] EncodeColorIndexed(ReadOnlySpan<byte> paletteRgba, ReadOnlySpan<byte> indices, int width, int height);
}

// Container (Spec 07) — internal
internal static class WebpContainerWriter
{
    internal static byte[] EncodeLossless(ReadOnlySpan<byte> vp8l, int width, int height);
    internal static byte[] EncodeLossy(ReadOnlySpan<byte> vp8, ReadOnlySpan<byte> alphaChunkPayload, int width, int height);
}

// VP8 lossy (Spec 09) — internal
internal static class Vp8Encoder
{
    internal static byte[] Encode(ReadOnlySpan<byte> rgba, int width, int height, int quality);
    internal static byte[] Encode(ReadOnlySpan<byte> rgba, int width, int height, int quality, int filterLevelOverride);
}
internal static class Vp8Color   { /* RgbToY, RgbSumToU/V, YuvToRgb, FromRgba -> Vp8YuvImage */ }
internal static class Vp8Predict { /* Predict(Vp8IntraMode, size, above, left, corner, hasAbove, hasLeft, output) */ }
internal static class Vp8Transform { /* ForwardDct/InverseDct, ForwardWht/InverseWht */ }
internal static class Vp8Quant   { /* ForBaseIndex(int), Quantize(c,step), Dequantize(level,step) */ }
```

```csharp
// Public surface (Spec 05 + WebP) — the only public WebP entry points the suite covers
namespace ImgSmush;

public static class Smush
{
    public static byte[] ToWebp(ReadOnlySpan<byte> rgba, int width, int height, WebpOptions? options = null);
}

public sealed class WebpOptions
{
    public bool Lossless { get; set; }          // default false (lossy)
    public int  Quality  { get; set; } = 75;    // 0..100, ignored when Lossless
    public WebpOptions Validated();             // clamps Quality to 0..100
}

public sealed class SmushResult
{
    public byte[] EncodeWebpLossless();         // VP8L color-indexed + container
    // ... Palette, IndexedPixels, EncodePng() from Spec 05
}
```

The **test-only** decoders/readers (never shipped) live in `tests/ImgSmush.Webp.Tests/Webp/`:

```csharp
namespace ImgSmush.Webp.Tests.Webp;

internal sealed class Vp8BoolDecoder            // RFC 6386 §7.2 reference decoder
{
    internal Vp8BoolDecoder(ReadOnlySpan<byte> data);
    internal int  ReadBool(int prob);
    internal bool ReadFlag();
    internal uint ReadLiteral(int numBits);
    internal int  ReadSignedLiteral(int magnitudeBits);
}

internal sealed class Vp8lDecoder               // baseline VP8L: literals + color-indexing
{
    internal int Width  { get; }
    internal int Height { get; }
    internal bool AlphaIsUsed { get; }
    internal byte[] Decode(ReadOnlySpan<byte> vp8l);   // -> tightly-packed RGBA
}

internal sealed class Vp8lBitReader             // LSB-first reader + canonical-Huffman decode
{
    internal int  ReadBit();
    internal uint ReadBits(int numBits);
    internal int  DecodeSymbol(IReadOnlyDictionary<int,int> codeToSymbol, ReadOnlySpan<byte> lengths, ushort[] canonical);
    internal static Dictionary<int,int> BuildDecodeTable(ReadOnlySpan<byte> lengths, ushort[] canonical);
}
```

---

## 3. The Two-Tier Oracle Discipline

### 3.1 Why two tiers

A single self-decoder can mask a *shared misreading* of the spec: if the encoder and the in-repo decoder make the same wrong assumption, they agree and the test passes but the file is non-standard. ImageSharp — written by a different team from the same public specs — breaks that symmetry. Conversely, ImageSharp alone is slow and coarse: it only sees finished pixels, so a bug deep in the boolean coder's carry logic surfaces only as "the whole image is garbage." The in-repo decoders give per-layer, byte-exact failure localization that a pixel oracle cannot.

| Tier | Decoder | Where | What it proves | Granularity | Speed |
|---|---|---|---|---|---|
| 1 | `Vp8BoolDecoder` | in-repo | boolean coder round-trips (carry/renorm) | one bit/literal | very fast |
| 1 | `Vp8lBitReader` + `CanonicalHuffman` | in-repo | LSB bit I/O + Huffman round-trip | one symbol | very fast |
| 1 | `Vp8lDecoder` | in-repo | VP8L literal + color-indexing image stream | one pixel | very fast |
| 1 | RIFF re-parser (in `WebpContainerWriterTests`) | in-repo | container byte layout | one chunk/byte | very fast |
| 2 | ImageSharp v2 | NuGet (Apache-2.0) | files decode as *standard* WebP | whole image | fast |
| 3 | dwebp/cwebp | system libwebp (planned) | byte-level parity vs the reference codec | whole image | slow, non-hermetic |

### 3.2 The "black-box oracle" rule

The discipline that keeps the port clean-room:

- The encoders are written from RFC 6386 / VP8L spec / container spec **text**, never from reading libwebp/ImageSharp source.
- Third-party **decoders** are treated as opaque: bytes in, pixels out. We assert on the pixels, never inspect how they were produced.
- Third-party **encoders** are never read for byte patterns. The lossy gate (§7) compares against *our own original input*, not against a reference encoder's output, so we never "fit" our bytes to libwebp's.

---

## 4. Tier-1 Self-Round-Trip Gates

### 4.1 Boolean arithmetic coder — `Vp8BoolCoderTests`

**File:** `tests/ImgSmush.Webp.Tests/Webp/Vp8BoolCoderTests.cs` (and the reference decoder `Vp8BoolDecoder.cs`).
**Spec:** RFC 6386 §7 (encoder), §7.2 (decoder).

This is the **Phase-0 gate** for the entire lossy path. The design review flagged the encoder's carry/flush ripple (`add_one_to_output` in RFC 6386 §7.3) as the #1 correctness risk, so the tests deliberately maximize long `0xFF` byte runs and backward carries.

The round-trip harness `AssertBoolRoundTrip(probs, bits)`:

1. constructs `new Vp8BoolEncoder(64)`, writes each `(prob, bit)` with `WriteBool`, then `Finish()`;
2. constructs `new Vp8BoolDecoder(enc.WrittenBytes)` and re-reads with `ReadBool(prob)`;
3. asserts the decoded bit equals the encoded bit, normalizing the encoder's "any non-zero ⇒ 1" rule: `expected = bits[i] != 0 ? 1 : 0`.

The reference decoder is a faithful RFC 6386 §7.2 implementation: it seeds `value` from the first two bytes, keeps `range ∈ [128,255]`, computes `split = 1 + (((range-1)*prob) >> 8)`, and renormalizes by pulling one input byte every eight left-shifts. Past end-of-buffer it reads zero bytes (the encoder's flush appends enough trailing bytes that valid streams never depend on this).

Cases:

| Test | Volume | Stress target |
|---|---|---|
| `RoundTrip_UniformRandom` (4 seeds) | 200 000 symbols | probs 1..255, bits 0/1 — broad coverage |
| `RoundTrip_ExtremeProb_ForcesCarries` (5 cases) | 500 000 symbols | prob ∈ {255,254,1,2,128}, biased bits — long `0xFF` runs, carry ripple |
| `RoundTrip_MixedProbAndBias` (3 seeds) | 300 000 symbols | wandering prob menu + wandering bias — split/renorm/carry mix |
| `RoundTrip_DegenerateRuns` (6 cases) | 100 000 symbols | constant prob+bit — tiny range, long renorms |
| `RoundTrip_SingleBool` (6 cases) | 1 symbol | minimal stream |
| `RoundTrip_Literals` (2 seeds) | 5 000 × 1–24-bit | `WriteLiteral`/`ReadLiteral` |
| `RoundTrip_SignedLiterals` (2 seeds) | 5 000 × 1–15-bit | `WriteSignedLiteral`; ±0 collapse to 0 |
| `RoundTrip_MixedBoolsLiteralsAndFlags` (2 seeds) | 50 000 ops | scripted bool/literal/flag replay |
| `Finish_OnEmptyEncoder_...` | — | flush always emits ≥1 trailing byte |
| `Finish_CalledTwice_Throws` | — | `InvalidOperationException` on double-flush |

The signed-literal assertion handles the encoding's sign-magnitude `-0 == +0`: it compares both the (zero-collapsed) value and `Math.Abs`.

### 4.2 Canonical Huffman — `CanonicalHuffmanTests`

**File:** `tests/ImgSmush.Webp.Tests/Webp/CanonicalHuffmanTests.cs`.
**Spec:** WebP Lossless §5 (Huffman codes), §6.2.2 (code-length encoding); the 15-bit length limit is mandated by VP8L.

`AssertValidPrefixCode(lengths)` checks three invariants:

- **Length bound:** every non-zero length is in `[1, 15]` (`CanonicalHuffman.MaxCodeLength`).
- **Kraft equality:** for ≥2 used symbols, `Σ 2^-len == 1` exactly (asserted to 12 decimal places) — i.e. the package-merge algorithm produced a *complete* code, not merely a valid prefix code.
- **Prefix-freedom:** no canonical code is a prefix of another (checked pairwise by shifting the longer code down to the shorter's length).

`AssertSymbolStreamRoundTrips(lengths, stream)` does the actual entropy round-trip: it writes symbols with `BuildReversedCodes` via `Vp8lBitWriter.PutBits` (VP8L writes Huffman codes *bit-reversed*, LSB-first), aligns, then decodes with `Vp8lBitReader.DecodeSymbol` against the `BuildCanonicalCodes` table and asserts the stream comes back identical.

Cases:

| Test | What it pins |
|---|---|
| `RandomHistogram_BuildsValidCode_AndRoundTrips` (3 seeds) | mixed-frequency histograms, 2..280 symbols, 3 000-symbol stream |
| `FibonacciFrequencies_AreLengthLimitedTo15_AndRoundTrip` | the classic worst case: unconstrained Huffman would exceed length 15; package-merge must cap at 15 yet stay complete |
| `SingleSymbol_GetsLengthOne_AndRoundTrips` | a lone symbol gets length 1 |
| `TwoSymbols_EachGetOneBit` | two symbols ⇒ both length 1 |
| `ReverseBits_IsItsOwnInverse` | `ReverseBits(ReverseBits(v,len),len) == v` for all `len ≤ 15`, all `v` |

### 4.3 LSB bit writer — `Vp8lBitWriterTests`

**File:** `tests/ImgSmush.Webp.Tests/Webp/Vp8lBitWriterTests.cs`.
**Spec:** WebP Lossless §2 (the bitstream is read/written least-significant-bit first).

Two **byte-exact known-answer** tests lock the LSB-first packing convention:

- `PutBits(0b101,3)` then `PutBits(0b11,2)` ⇒ `{0x1D}` (bits 0..2 = 1,0,1; bits 3..4 = 1,1 ⇒ `0b00011101`).
- `PutBits(0xFFF,12)` then `PutBits(0,4)` ⇒ `{0xFF, 0x0F}` (low 12 bits set across two bytes).

`RoundTrip_RandomWidths` (3 seeds) writes 20 000 variable-width values (0..32 bits) and reads them back with `Vp8lBitReader`. `BitPosition_TracksTotalBits` asserts the running bit counter.

### 4.4 VP8L image stream — `Vp8lEncoderSelfRoundTripTests` and the `Vp8lDecoder`

**Files:** `tests/ImgSmush.Webp.Tests/Webp/Vp8lEncoderSelfRoundTripTests.cs`, decoder `Vp8lDecoder.cs`.
**Spec:** WebP Lossless §2–§6.

`Vp8lDecoder` is a deliberately *minimal* clean-room VP8L decoder covering exactly the baselines the encoder emits: straight ARGB literals and the color-indexing transform. It explicitly **rejects** features the encoder does not yet use, so any accidental emission of an unsupported feature is caught loudly rather than silently mis-decoded:

- bad signature byte (≠ `0x2F`) → throw;
- VP8L `version != 0` → throw;
- color cache present → `NotSupportedException`;
- meta-Huffman present → `NotSupportedException`;
- any transform other than color-indexing (type 3) → `NotSupportedException`.

It parses the 14-bit width/height (`+1`), the alpha-used bit, and the version (§2); reads the optional color-indexing transform (§4.2.3) — including the palette's running ARGB delta accumulation and the **index-bundling** packing (`bundleBits` = 3/2/1/0 for ≤2/≤4/≤16/≤256 colors, with the index carried in the green channel); decodes per-channel canonical Huffman codes for G/R/B/A plus the distance code (§5.2); and runs the LZ77 back-reference loop (§5.2.2) via `Vp8lLz77.PrefixValue`/`PlaneValueToDistance`. The `CanonicalDecoder` inner class supports both the two-symbol "simple code" and the zero-bit "single-symbol" code (§5.2.1).

`AssertExactRoundTrip(rgba, w, h)` encodes with `Vp8lEncoder.EncodeLiteral`, decodes with `Vp8lDecoder`, and asserts:

- decoded `Width`/`Height` match the inputs;
- `rgba.SequenceEqual(decoded)` — **pixel-exact, including RGB hidden under fully transparent pixels**;
- `decoder.AlphaIsUsed` equals whether any input alpha ≠ 255 (the alpha-used header bit is set correctly).

Cases: `FlatColor_RoundTrips` (6 sizes incl. 1×1, 1×7, 17×13), `RandomColors_RoundTrip` (3 seeds, random dims up to 80×80), `GradientWithAlpha_RoundTrips` (2 seeds), `TwoColors_RoundTrips` (exercises the two-symbol simple code on every channel), `FullyTransparent_PreservesHiddenColor` (alpha 0, random RGB must survive).

### 4.5 Container byte layout — `WebpContainerWriterTests`

**File:** `tests/ImgSmush.Webp.Tests/Webp/WebpContainerWriterTests.cs`.
**Spec:** WebP Container Specification (RIFF; VP8X extended header; ALPH chunk).

This gate needs **no decode oracle** — it re-derives the RIFF layout independently and byte-asserts the encoder's output. `ParseRiff(file)` checks:

- the `"RIFF"` FourCC and that the size field equals `file.Length - 8`;
- the `"WEBP"` form;
- each chunk's FourCC + little-endian size, with the payload not overrunning the file;
- **even-byte padding**: an odd payload is followed by a single zero pad byte (RIFF requires chunks to be 2-aligned);
- no trailing garbage (`pos == file.Length` at the end).

Cases:

| Test | Asserts |
|---|---|
| `EncodeLossless_EmitsSingleVp8LChunk` | single `VP8L` chunk; payload preserved; odd payload ⇒ even total length (pad present) |
| `EncodeLossy_Opaque_EmitsSingleVp8Chunk_NoVp8X` | a single `"VP8 "` chunk, **no** VP8X when there's no alpha |
| `EncodeLossy_WithAlpha_EmitsVp8XThenAlphThenVp8_InOrder` | exact chunk order `VP8X`, `ALPH`, `"VP8 "`; the 10-byte VP8X with only the alpha flag (`0x10`) set, reserved bytes zero, and canvas dims stored as 24-bit little-endian `width-1`/`height-1` |
| `InvalidDimensions_Throw` (0 and 16385) | `ArgumentOutOfRangeException` for out-of-range dims on both axes |
| `MaxDimensions_AreAccepted` | 16384×16384 accepted (the VP8L 14-bit max) |

---

## 5. Tier-2 Ground-Truth Oracle: ImageSharp v2

### 5.1 Why ImageSharp v2 specifically

The oracle is `SixLabors.ImageSharp` version **`2.1.13`**, declared in `tests/ImgSmush.Webp.Tests/ImgSmush.Webp.Tests.csproj`. It is chosen because it is:

- **independent** — a separate team's implementation of the same public specs, so it breaks the "shared-misreading" symmetry of §3.1;
- **pure-managed and hermetic** — no native libwebp, so the suite runs identically on every OS and in CI with zero setup;
- **permissively licensed at v2** — ImageSharp v2 is Apache-2.0. v3+ moved to a split/commercial (Six Labors Split) license, so the pin is `>= 2.1, < 3.0` deliberately. `2.1.13` is the latest patched v2. This keeps the *test* dependency graph under a permissive license, matching the core library's MIT, zero-friction stance.

This is strictly a **test-only decoder of our own generated files**. It is never shipped, and `src/ImgSmush` keeps zero dependencies.

### 5.2 The oracle decode shape

Every oracle test follows the same shape: encode → wrap in container → `Image.Load<Rgba32>(webp)` → `CopyPixelDataTo(Rgba32[])` → assert size and pixels. Example (`Decode` helper in `WebpPublicApiTests`):

```csharp
using Image<Rgba32> image = Image.Load<Rgba32>(webp);
Assert.Equal(w, image.Width);
Assert.Equal(h, image.Height);
var px = new Rgba32[w * h];
image.CopyPixelDataTo(px);
```

A broken bitstream (a carry bug, a wrong token/context, a header or padding error) makes `Image.Load` either throw or return garbage pixels — both fail the gate.

---

## 6. Lossless / Alpha Exact-Round-Trip Gates (Tier 2)

Because VP8L is lossless, the gate is **pixel-exact equality**, including alpha and including RGB beneath fully transparent pixels.

### 6.1 VP8L literal path — `Vp8lOracleRoundTripTests`

**File:** `tests/ImgSmush.Webp.Tests/Webp/Vp8lOracleRoundTripTests.cs`.

`AssertOracleExactRoundTrip(rgba, w, h)` runs `Vp8lEncoder.EncodeLiteral` → `WebpContainerWriter.EncodeLossless` → ImageSharp decode, then asserts every R/G/B/A byte equals the original. Cases: `FlatColor_DecodesExactlyInImageSharp` (5 sizes), `RandomColors_DecodeExactlyInImageSharp` (3 seeds, random dims < 70), `GradientWithAlpha_DecodesExactlyInImageSharp`, and `FullyTransparent_HiddenColorSurvivesOracleDecode` (alpha 0, random RGB — proves we don't premultiply/discard hidden color).

### 6.2 VP8L color-indexing path — `Vp8lColorIndexedTests`

**File:** `tests/ImgSmush.Webp.Tests/Webp/Vp8lColorIndexedTests.cs`.

This gate is **double-checked**: it runs *both* tiers. `AssertColorIndexedRoundTrips(palette, indices, w, h)`:

1. computes `expected = ExpandPalette(palette, indices, …)` (the ground-truth `palette[indices]` image);
2. **Tier 1:** `Vp8lEncoder.EncodeColorIndexed` → `new Vp8lDecoder().Decode` → `expected.SequenceEqual(selfDecoded)`;
3. **Tier 2:** wrap with `EncodeLossless` → ImageSharp decode → per-channel equality vs `expected`.

Cases: `SyntheticPalette_RoundTrips` (colorCount ∈ {2,16,73,256} — spans every `bundleBits` regime), `PaletteWithAlpha_RoundTrips` (alpha ramp including 0), `SingleColorPalette_RoundTrips`, and `EndToEnd_QuantizeThenEncodeWebpLossless_DecodesToQuantizedImage`.

The end-to-end case ties the whole stack together: it quantizes a gradient via `Smush.Quantize(... MaxColors=64, DitheringLevel=0)` (Spec 05), encodes with `SmushResult.EncodeWebpLossless()`, decodes with ImageSharp, and asserts the result equals `palette[indices]` exactly. It also asserts `webp.Length <= png.Length` — a size sanity check that the LZ77 path is competitive with the indexed PNG (correctness is the real gate).

### 6.3 Public lossless surface — `WebpPublicApiTests.Lossless_RoundTripsExactly_IncludingAlpha`

**File:** `tests/ImgSmush.Webp.Tests/WebpPublicApiTests.cs`.

Drives the public `Smush.ToWebp(rgba, w, h, new WebpOptions { Lossless = true })` and asserts pixel-exact equality (R/G/B/A) through ImageSharp on a 40×40 image with a full opaque/transparent/mid alpha pattern.

### 6.4 Size-comparison gate — `LosslessSizeComparisonTests`

**File:** `tests/ImgSmush.Webp.Tests/Webp/LosslessSizeComparisonTests.cs`.

`LosslessWebp_IsCompetitiveWithIndexedPng` quantizes three content types (gradient/64, photo-like/256, checkerboard/2), encodes each as both lossless WebP and indexed PNG, and asserts `webp.Length <= png.Length * 1.02` (a 2% margin absorbs cross-runtime palette jitter on incompressible noise). It also writes a `name,colors,webp,png,ratio` CSV to the temp dir for inspection. This is a *quality/regression* gate, not a correctness gate.

---

## 7. Lossy Bounded-PSNR Gates (Tier 2)

The VP8 lossy path cannot round-trip exactly, so its gate is **decode-validity + a PSNR floor**: the file must decode to the right size and be *broadly faithful*. The VP8 path is integer-only and deterministic, so PSNR is identical across runtimes — the floors are hard numbers, not statistical bounds.

### 7.1 VP8 frame path — `Vp8LossyTests`

**File:** `tests/ImgSmush.Webp.Tests/Webp/Vp8LossyTests.cs`.

`EncodeDecodePsnr(rgba, w, h, quality)` runs `Vp8Encoder.Encode` → `WebpContainerWriter.EncodeLossy(vp8, Empty, w, h)` → ImageSharp decode → `Psnr` over RGB. `Psnr` accumulates squared error in a `long`, computes MSE over `w*h*3` samples, and returns `10·log10(255²/MSE)` (clamped to 99 dB when MSE = 0).

| Test | Content | (quality, floor dB) | Rationale |
|---|---|---|---|
| `Gradient_DecodesWithExpectedPsnr` | 96×64 gradient | (95, 41), (75, 35), (50, 33) | floors lock in the in-loop deblocking-filter gains |
| `PhotoLike_DecodesWithExpectedPsnr` | 128×96 noisy | (95, 27), (75, 25), (50, 22) | per-pixel chroma noise is capped by 4:2:0 subsampling regardless of quantizer — "decodes faithfully", not peak fidelity |
| `OddDimensions_DecodeToCorrectSizeAndContent` | 97×63, 16×16, 17×13, 1×1, 3×1, 1×5 @ q80 | PSNR > 19 | exercises macroblock padding + crop on non-16-multiple, single-MB, and degenerate 1-pixel/1-row/1-column images; a padding/crop bug shows as a gross mismatch |

### 7.2 Public lossy surface — `WebpPublicApiTests`

`Lossy_WithAlpha_KeepsAlphaExact_AndRgbClose` (80×64): drives `Smush.ToWebp` (lossy default). Asserts **alpha is exact** (the alpha plane is losslessly compressed → `decoded.A == original.A` for every pixel) while RGB is bounded: PSNR > 28 dB **measured only on at-least-partly-visible pixels** (RGB under fully transparent pixels is excluded, as it is hidden and need not be faithful).

`Lossy_OpaqueImage_OmitsAlphaButStillDecodes` (48×32): a fully opaque image still decodes, and every decoded alpha is 255 — verifying the no-ALPH path of §4.5 produces a valid opaque image.

### 7.3 Bad-input contract — `WebpPublicApiTests.ToWebp_RejectsBadInput`

`Smush.ToWebp(new byte[16], 0, 2)` → `ArgumentOutOfRangeException` (non-positive dimension); `Smush.ToWebp(new byte[4], 10, 10)` → `ArgumentException` (buffer too small for `w*h*4`).

---

## 8. VP8 Component Unit Gates (Tier 1, no oracle)

These RFC 6386 component tests pin the lossy building blocks below the frame level, so a frame-level PSNR miss can be traced to a component.

### 8.1 Color / 4:2:0 — `Vp8ColorTests`

**Spec:** RFC 6386 §2 (YCbCr, BT.601 limited range).

- `RgbToY_MatchesBt601LimitedRange`: black→16, white→235, mid-grey→126.
- `Grayscale_HasNeutralChroma`: `RgbSumToU/V` return 128 for grey (no chroma).
- `Padding_RoundsUpToMacroblocks`: a 17×13 image pads to 2×1 macroblocks, padded luma 32×16, chroma 16×8, with `Y.Length == 32*16` and `U.Length == 16*8`.
- `EdgeReplication_FillsPaddedLumaFromLastColumn`: padded luma replicates the last real column to the MB boundary.
- `FlatColor_RoundTripsAlmostExactly` / `GrayscaleGradient_RoundTripsWithinSmallTolerance`: RGB→YUV→RGB within a small tolerance (rounding only).

### 8.2 Intra prediction — `Vp8PredictTests`

**Spec:** RFC 6386 §12.2 (whole-block intra modes).

`Vp8Predict.Predict(mode, size, above, left, corner, hasAbove, hasLeft, output)` for size 16 and 8:

- `Vertical` copies the above row; `Horizontal` copies the left column.
- `TrueMotion` = `clamp(left[r] + above[c] − corner, 0, 255)`.
- `Dc` with both neighbours = rounded average; with neither = 128; above-only averages only the above row.

### 8.3 Transforms + quantizer — `Vp8TransformTests`

**Spec:** RFC 6386 §14.3 (inverse DCT/WHT) and the quantizer tables.

- `InverseDct_OfDcOnly_IsFlat`: DC-only ⇒ flat block equal to `(dc+4)>>3`.
- `ForwardDct_OfFlatBlock_IsDcDominated`: flat input ⇒ AC residue ≤ 3, DC > 100.
- `Dct_ForwardThenInverse_RoundTripsWithinTwo` / `Wht_…WithinTwo`: 2 000 random blocks each, max abs error ≤ 2.
- `Quant_ForBaseIndex_MatchesSpecAtBoundaries`: pins the exact step values at base index 0 and 127 (e.g. Y2AC = `Y1AC*155/100`, UV-DC capped at 132).
- `Quant_ForBaseIndex_ClampsOutOfRange`: indices clamp to `[0,127]`.
- `Quantize_Dequantize_RoundTripsWithinStep`: error ≤ step, sign preserved.

---

## 9. Tier-3: Planned Native libwebp Differential (opt-in)

The current suite is fully hermetic. The native differential is **planned and intentionally out-of-band**, documented in the csproj comment:

> *"The native libwebp differential lives in a separate, opt-in project so this one stays hermetic and runs on every OS."*

Design intent:

- **`dwebp` (decode oracle):** decode our `.webp` outputs with the *reference* libwebp decoder and compare pixels — exact for lossless/alpha, PSNR-floored for lossy. This is the strongest "is it standard?" check, because dwebp is the canonical implementation.
- **`cwebp` (encoder differential, comparison only):** for telemetry/competitiveness, compare *file sizes and PSNR at matched quality* against the reference encoder. cwebp output bytes are **never** read into the encoder or used to fit our bitstream — it stays a black-box oracle per §3.2.
- **Isolation:** a separate test project so the main suite keeps zero native dependencies, remains license-clean, and runs on every OS/CI without a libwebp install. The native project is opt-in (run only where a system libwebp is available).

---

## 10. Corpus

The corpus is **synthetic and generated in-test** (deterministic, seeded, no binary fixtures in the repo — keeps the tree clean and the tests hermetic). It is engineered to hit the spec's corner cases:

| Generator | Where | Exercises |
|---|---|---|
| Flat color | most files | DC-only blocks; single-symbol Huffman; degenerate ranges |
| Random noise (`rng.NextBytes`) | VP8L tests | incompressible data; full Huffman alphabets; entropy floor |
| Gradient | VP8L/VP8/size tests | smooth content; LZ77 back-references; predictor wins |
| Photo-like (gradient + bounded noise) | VP8/size tests | realistic mid-entropy content |
| Checkerboard | size test | high-frequency 2-color content |
| Alpha patterns (`(x+y)%256`, ramps, all-zero) | alpha/lossless tests | opaque + transparent + mid alpha; hidden-color survival |
| Synthetic palettes (2/16/73/256 colors) | color-indexed test | every index-bundling regime (`bundleBits` 3/2/1/0) |
| **Dimensions:** 1×1, 1×5, 3×1, 16×16, 17×13, 97×63, plus random < 80 | every path | minimal, 1-row/1-column, exact-MB, partial-MB, non-16-multiple padding/crop |

Entropy-coder tests additionally drive **hundreds of thousands** of symbols per case (up to 500 000 for the carry-forcing boolean test, 20 000 for the bit writer, 3 000-symbol Huffman streams) — far past byte-boundary and carry-ripple thresholds.

---

## 11. Test Inventory and Runtime Matrix

- **Total: 135 xUnit tests** (`[Fact]`/`[Theory]` cases), all passing.
- **Target frameworks: `net8.0` and `net10.0`** (multi-targeted; the suite runs on both). The lossy floors are exact across runtimes because the VP8 path is integer-only and deterministic.
- **Dependencies:** `Microsoft.NET.Test.Sdk 17.11.1`, `xunit 2.9.2`, `xunit.runner.visualstudio 2.8.2`, `SixLabors.ImageSharp 2.1.13` (Apache-2.0, test-only). No native dependency.

| File | Gate type | Tier |
|---|---|---|
| `Vp8BoolCoderTests` | boolean coder round-trip (carry/flush) | 1 |
| `CanonicalHuffmanTests` | length-limited Huffman round-trip + invariants | 1 |
| `Vp8lBitWriterTests` | LSB bit I/O round-trip + known-answer | 1 |
| `Vp8lEncoderSelfRoundTripTests` | VP8L literal self-round-trip | 1 |
| `WebpContainerWriterTests` | RIFF/VP8X/ALPH byte layout | 1 |
| `Vp8ColorTests` / `Vp8PredictTests` / `Vp8TransformTests` | VP8 components (color, predict, transform/quant) | 1 |
| `Vp8lOracleRoundTripTests` | VP8L literal exact decode | 2 |
| `Vp8lColorIndexedTests` | VP8L color-indexed exact decode (+self) | 1+2 |
| `WebpPublicApiTests` | public `ToWebp` lossy/lossless/alpha + input contract | 2 |
| `Vp8LossyTests` | VP8 bounded-PSNR | 2 |
| `LosslessSizeComparisonTests` | size competitiveness (regression) | 2 |

---

## 12. Key Decisions Summary

| Decision | Choice | Rationale |
|---|---|---|
| Oracle tiers | in-repo self-decoders + ImageSharp + (planned) libwebp | self-decoders localize faults per layer; third-party decoders break shared-misreading symmetry |
| In-repo decoders | clean-room, spec-derived, reject unsupported features | proves the encoder, not a mirror of it; loud failure on accidental feature use |
| Ground-truth decoder | ImageSharp **v2 `2.1.13`** | independent, pure-managed, hermetic, **Apache-2.0** (v3+ is split-licensed) |
| ImageSharp pin | `>= 2.1, < 3.0` | license cleanliness — match the core's MIT/zero-friction stance |
| Encoder dependencies | zero | ImageSharp/libwebp are **test-only**; `src/ImgSmush` ships nothing extra |
| Lossless gate | pixel-exact incl. alpha + hidden RGB | VP8L is lossless; hidden color must survive (no premultiply/discard) |
| Lossy gate | decode-valid + PSNR floor | VP8 is lossy; integer-deterministic ⇒ hard floors, not statistical bounds |
| Lossy alpha | exact (lossless alpha) + visible-only RGB PSNR | alpha plane is losslessly compressed; hidden RGB excluded from PSNR |
| Container gate | independent RIFF re-parse, byte asserts | no oracle needed; pins chunk order, VP8X flags, even-byte padding |
| Carry stress | up to 500 000 biased extreme-prob symbols | the carry/flush ripple was the #1 flagged correctness risk |
| Huffman worst case | Fibonacci frequencies | forces the 15-bit package-merge length limiter |
| Corpus | synthetic, seeded, in-test | deterministic, hermetic, no binary fixtures; targets spec corner cases |
| Native differential | separate opt-in project (planned) | keeps the main suite hermetic, license-clean, cross-OS |
| Clean-room discipline | encoders from spec text; third parties are black-box decoders only | no third-party *encoder* bytes read or fitted |
| Frameworks | net8.0 + net10.0, 135 tests | broad runtime coverage; deterministic results across both |

---

## 13. Verification of This Spec

This document describes code that exists and passes today. To reproduce:

```sh
dotnet test tests/ImgSmush.Webp.Tests/ImgSmush.Webp.Tests.csproj -f net8.0
dotnet test tests/ImgSmush.Webp.Tests/ImgSmush.Webp.Tests.csproj -f net10.0
```

Expected: `Passed!  - Failed: 0, Passed: 135, Skipped: 0, Total: 135` on each framework. A regression in any encoder layer surfaces as either a Tier-1 self-round-trip mismatch (localized to one component) or a Tier-2 ImageSharp decode failure / PSNR-floor miss (proving the file is non-standard). The two tiers together are the correctness evidence: self-consistency *and* standards-conformance.

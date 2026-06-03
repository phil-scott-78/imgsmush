# Spec 05 — Remap (Non-Dithered) and Pure-Managed Indexed-PNG Encoder

**Document status:** design spec for implementers of `src/ImgSmush`.  
**Depends on:** Spec 01 (color types / FPixel), Spec 02 (median-cut), Spec 03 (k-means), Spec 04 (vantage-point / NearestMap).  
**Does not depend on:** any GPL source; the native DLL is used only as a black-box test oracle.

---

## 1. Scope

This document specifies two coupled responsibilities:

1. **Remap Phase 1 (non-dithered)** — assign each input pixel exactly one palette index by nearest-palette-color lookup. DitheringLevel is accepted but ignored here; Floyd–Steinberg dithering is a separate Phase 2 concern deferred to a later spec.
2. **Pure-managed indexed-PNG encoder** — serialize a `(palette, indices, width, height)` tuple to a standards-compliant indexed-PNG byte stream using only `System.IO.Compression.DeflateStream` and standard .NET primitives.

Together these implement `SmushResult.EncodePng()` and the bottom half of `Smush.Quantize(...)`.

---

## 2. Contracts

The C# types and method signatures this area exposes are listed below so that other specs and callers can align. Full implementation details follow in subsequent sections.

```csharp
namespace ImgSmush;

/// <summary>
/// Options that control managed quantization. Mirrors QuantizationOptions shape.
/// </summary>
public sealed class SmushOptions
{
    public int   MaxColors      { get; set; } = 256;   // 2..256
    public int   MinQuality     { get; set; } = 0;     // 0..100
    public int   MaxQuality     { get; set; } = 100;   // 0..100
    public int   Speed          { get; set; } = 4;     // 1..10
    public float DitheringLevel { get; set; } = 1.0f;  // 0..1  (Phase 1: ignored)
    public double Gamma         { get; set; } = 0.0;
}

/// <summary>
/// Result of managed quantization. Mirrors QuantizationResult shape.
/// </summary>
public sealed class SmushResult
{
    public int    Width         { get; }
    public int    Height        { get; }
    public byte[] Palette       { get; }   // RGBA, 4 bytes/color, length = ColorCount*4
    public byte[] IndexedPixels { get; }   // 1 byte/pixel, length = Width*Height
    public int    ColorCount    => Palette.Length / 4;
    public int    Quality       { get; }   // 0..100

    public byte[] EncodePng();                          // ← this spec
    public void   SavePng(string path);
}

/// <summary>Entry point (top-level orchestration; not fully specified here).</summary>
public static class Smush
{
    // Quantize calls median-cut, k-means, then RemapNoDither (this spec).
    public static SmushResult Quantize(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        SmushOptions? options = null);
}

// Internal helpers (not public API):
internal static class Remapper
{
    // Phase 1 entry point — see Section 3.
    internal static byte[] RemapNoDither(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        NearestMap nearestMap);   // NearestMap from Spec 04
}

internal static class PngEncoder
{
    // Pure-managed PNG serializer — see Section 4.
    internal static byte[] Encode(
        ReadOnlySpan<byte> palette,  // RGBA, 4 bytes/color
        int colorCount,
        ReadOnlySpan<byte> indices,  // 1 byte/pixel, row-major
        int width,
        int height);
}
```

---

## 3. Remap Phase 1 — Non-Dithered Pixel Assignment

### 3.1 Purpose

After the palette has been fixed (by the k-means / Voronoi pass in Spec 03), every input pixel must be assigned the index of its nearest palette entry. Phase 1 performs this assignment independently per pixel — no error diffusion, no neighborhood dependency. The result is a `byte[]` of length `Width * Height`.

### 3.2 DitheringLevel — Accepted but Ignored in Phase 1

`SmushOptions.DitheringLevel` is threaded through the public API so the option shape matches the oracle exactly. In Phase 1 it has **no effect**. The implementer must not conditionally alter nearest-color selection or output based on it.

> **Note to implementer:** If you later implement Phase 2 (Floyd–Steinberg), DitheringLevel becomes active there. Keep the Phase 1 path strictly non-dithered so the oracle comparison can isolate Phase 1 accuracy.

### 3.3 FPixel Construction

Each pixel is read from the input `ReadOnlySpan<byte> rgba` at byte offset `pixelIndex * 4`. It is converted to an `FPixel` (the internal linear-float RGBA type from Spec 01) before the nearest-map search. Spec 01 defines the sRGB-to-linear conversion (or straight pass-through when gamma is 0 / sRGB).

Pseudocode:

```
for row in 0..Height-1:
    for col in 0..Width-1:
        offset = (row * Width + col) * 4
        r, g, b, a = rgba[offset..offset+3]
        fp = FPixel.FromRgba8(r, g, b, a, gamma)   // per Spec 01
        indices[row * Width + col] = nearestMap.Search(fp)  // per Spec 04
```

### 3.4 NearestMap Integration

`NearestMap.Search(FPixel)` returns a `byte` in [0, ColorCount). Spec 04 specifies the vantage-point tree or linear fallback. `RemapNoDither` is purely a consumer of that interface.

### 3.5 Gamma Handling

`SmushOptions.Gamma == 0.0` means "use sRGB defaults" (match the oracle default). The gamma value is threaded into `FPixel.FromRgba8` for consistent color-space treatment. Spec 01 owns the exact conversion math. Phase 1 remap does not need to know the details — it delegates entirely to FPixel construction.

### 3.6 Output Contract

`RemapNoDither` returns `byte[]` of exactly `Width * Height` bytes. The byte at position `row * Width + col` is the zero-based palette index for that pixel. Values are always in `[0, ColorCount)`.

---

## 4. Indexed-PNG Encoder

### 4.1 PNG File Structure Overview

A PNG file is a sequence of **chunks** preceded by an 8-byte signature. Each chunk has the form:

```
[4 bytes: data length, big-endian uint32]
[4 bytes: chunk type, ASCII]
[N bytes: chunk data]
[4 bytes: CRC-32 over type+data, big-endian uint32]
```

For an 8-bit indexed image the required chunk sequence is:

```
PNG Signature  (8 bytes, fixed)
IHDR           (image header)
PLTE           (palette RGB triples)
tRNS           (transparency table; omit when all palette alphas == 255)
IDAT           (one or more compressed scanline data chunks; we emit exactly one)
IEND           (end-of-file marker)
```

This order is mandated by the PNG specification (ISO/IEC 15948:2004). PLTE must come before IDAT; tRNS, if present, must come after PLTE and before IDAT.

### 4.2 PNG Signature

Fixed 8-byte sequence, always the same:

```
0x89 0x50 0x4E 0x47 0x0D 0x0A 0x1A 0x0A
```

### 4.3 IHDR Chunk

Data length: exactly **13 bytes**.

| Bytes | Field          | Value for indexed-8 image                      |
|-------|----------------|------------------------------------------------|
| 0–3   | Width          | big-endian uint32, image width in pixels       |
| 4–7   | Height         | big-endian uint32, image height in pixels      |
| 8     | Bit depth      | `8`                                            |
| 9     | Color type     | `3` (indexed-color; palette used)              |
| 10    | Compression    | `0` (deflate — the only allowed value)         |
| 11    | Filter method  | `0` (adaptive filtering — the only allowed)   |
| 12    | Interlace      | `0` (no interlace; Adam7 not needed for v1)    |

The oracle uses `colortype == 3, bitdepth == 8`. Our output must match exactly.

### 4.4 PLTE Chunk

Contains one RGB triple (3 bytes) per palette entry, in palette-index order.

- Source data: `palette` array in RGBA layout (4 bytes/entry, from `SmushResult.Palette`).
- Extraction: for entry `i`, bytes are `palette[i*4]` (R), `palette[i*4+1]` (G), `palette[i*4+2]` (B). Alpha is **not** written into PLTE.
- PLTE data length: `colorCount * 3` bytes.
- Minimum 1 entry; maximum 256 entries.

```csharp
// Sketch
var plteData = new byte[colorCount * 3];
for (int i = 0; i < colorCount; i++)
{
    plteData[i * 3 + 0] = palette[i * 4 + 0]; // R
    plteData[i * 3 + 1] = palette[i * 4 + 1]; // G
    plteData[i * 3 + 2] = palette[i * 4 + 2]; // B
}
```

### 4.5 tRNS Chunk (conditional)

Written **only** when at least one palette entry has `alpha < 255`.

- Contains one alpha byte per palette entry from index 0 up to and including the last entry whose alpha is not 255. Trailing entries with alpha == 255 **may** be omitted (trimming reduces file size). For v1 simplicity, emit all `colorCount` alpha values without trimming; the PNG spec permits this and the oracle behavior accepts it.
- tRNS data length (no-trim): `colorCount` bytes, one byte per palette entry, value = `palette[i*4 + 3]`.

Pseudocode for the conditional:

```
bool needsTrns = false;
for (int i = 0; i < colorCount; i++)
    if (palette[i * 4 + 3] < 255) { needsTrns = true; break; }

if (needsTrns)
    WriteChunk(writer, "tRNS", tRNSData);
```

### 4.6 IDAT Chunk — Scanline Filtering and Compression

#### 4.6.1 Filtered Scanline Layout

PNG does not compress raw pixel bytes directly. It first prepends a **filter byte** to each scanline:

```
[filter_byte][pixel_0][pixel_1]...[pixel_{Width-1}]
```

For an 8-bit indexed image, each pixel is exactly 1 byte (its palette index). The filtered image buffer is therefore `Height * (1 + Width)` bytes long.

**Filter byte 0 = "None"** — row is stored as-is. This is the only filter type required for v1:

```csharp
// Sketch: build filtered image buffer
var filtered = new byte[height * (1 + width)];
for (int row = 0; row < height; row++)
{
    int destBase = row * (1 + width);
    filtered[destBase] = 0; // filter byte: None
    indices.Slice(row * width, width).CopyTo(filtered.AsSpan(destBase + 1, width));
}
```

> **Tunable choice (our decision, not copied from oracle):** Use filter type 0 (None) for all rows in v1. PNG filter types 1–4 and the adaptive filter selector can improve compression ratios but add implementation complexity. Tune against oracle after correctness is established.

#### 4.6.2 zlib Envelope

The IDAT data is a **zlib-formatted** stream (RFC 1950), which is NOT the same as raw DEFLATE (RFC 1951):

```
[zlib header: 2 bytes]
[DEFLATE-compressed data: variable length]
[Adler-32 checksum of uncompressed data: 4 bytes, big-endian]
```

**zlib header (2 bytes):**

- Byte 0 (`CMF`): `0x78` — deflate compression method (CM=8), window size 32 KB (CINFO=7).
- Byte 1 (`FLG`): must satisfy `(CMF * 256 + FLG) % 31 == 0`. With CMF=0x78=120: `120 * 256 + FLG ≡ 0 (mod 31)` → `30720 + FLG ≡ 0 (mod 31)` → `30720 mod 31 = 30720 - 991*31 = 30720 - 30721 = -1 ≡ 30 (mod 31)` → FLG must add 1 to reach a multiple of 31, so `FLG = 1`. No dictionary flag, default compression level bits → `FLG = 0x01`.

> Fixed zlib header bytes: `{ 0x78, 0x01 }` — our tunable choice for "default compression". The oracle may use `{ 0x78, 0x9C }` (default compression) or `{ 0x78, 0xDA }` (best compression). The PNG decoder only cares about the checksum correctness and deflate data validity, not the exact header bytes — both are standards-compliant. Use `0x78 0x01` for v1; change if matching oracle byte-for-byte matters.

**DEFLATE data:** Use `System.IO.Compression.DeflateStream` in `CompressionMode.Compress` writing into a `MemoryStream`. Write the filtered scanline buffer into the DeflateStream, then flush and close it. Read the compressed bytes from the underlying MemoryStream.

```csharp
// Sketch
byte[] deflateBytes;
using (var ms = new MemoryStream())
using (var ds = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
{
    ds.Write(filtered, 0, filtered.Length);
} // ds.Dispose() flushes
deflateBytes = ms.ToArray();
```

**Adler-32 checksum** over the *uncompressed* filtered scanline buffer:

```
A = 1, B = 0
for each byte b in the uncompressed data:
    A = (A + b) mod 65521
    B = (B + A) mod 65521
result = (B << 16) | A    // big-endian uint32 in the stream
```

65521 is the largest prime ≤ 65536. Accumulating before the mod is efficient; batch every 5552 bytes to avoid overflow of int32 before taking mod.

**IDAT data layout:**

```
[CMF=0x78][FLG=0x01][deflate_bytes...][Adler32_byte3][Adler32_byte2][Adler32_byte1][Adler32_byte0]
```

The final 4 bytes are the Adler-32 in network (big-endian) order: most significant byte first.

#### 4.6.3 Single vs. Multiple IDAT Chunks

PNG allows IDAT data to be split across multiple chunks. For v1, emit exactly **one IDAT chunk** containing the entire zlib stream. This is simpler and always standards-compliant.

### 4.7 IEND Chunk

Data length: 0 bytes (empty). Marks end of file.

```
[0x00 0x00 0x00 0x00]  // length = 0
[0x49 0x45 0x4E 0x44]  // "IEND"
[0xAE 0x42 0x60 0x82]  // CRC-32 of "IEND" (precomputed constant)
```

The CRC-32 of just the type bytes `IEND` with no data is always `0xAE426082`. Hardcoding this constant is acceptable.

### 4.8 CRC-32 Definition

The PNG CRC-32 is standard ISO 3309 / ITU-T V.42 CRC-32 (same polynomial used in Ethernet, PKZIP). Polynomial: `0xEDB88320` (reversed/reflected form).

Algorithm sketch:

```csharp
// Precompute 256-entry lookup table (do once, cache)
static readonly uint[] CrcTable = BuildCrcTable();

static uint[] BuildCrcTable()
{
    var table = new uint[256];
    for (uint n = 0; n < 256; n++)
    {
        uint c = n;
        for (int k = 0; k < 8; k++)
            c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        table[n] = c;
    }
    return table;
}

static uint UpdateCrc(uint crc, ReadOnlySpan<byte> data)
{
    crc = ~crc; // initial XOR
    foreach (byte b in data)
        crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
    return ~crc; // final XOR
}
```

Per-chunk CRC covers `[type bytes (4)] + [data bytes (N)]`. Write as big-endian uint32.

### 4.9 Chunk Writing Helper

A single helper encapsulates the chunk format:

```csharp
// Sketch
static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
{
    // length (4 bytes, big-endian)
    WriteUInt32BE(output, (uint)data.Length);
    // type (4 bytes, ASCII)
    output.Write(type);
    // data
    output.Write(data);
    // CRC-32 over type + data
    uint crc = UpdateCrc(0, type);
    crc = UpdateCrcContinue(crc, data);  // continue from same accumulator
    WriteUInt32BE(output, crc);
}
```

Alternatively, concatenate type+data into a temporary buffer and compute CRC in one call.

### 4.10 Encoder Assembly Pseudocode

```
function Encode(palette, colorCount, indices, width, height) -> byte[]:
    ms = new MemoryStream()

    // 1. PNG signature
    ms.Write([0x89,0x50,0x4E,0x47,0x0D,0x0A,0x1A,0x0A])

    // 2. IHDR
    ihdr = [width_be4, height_be4, 0x08, 0x03, 0x00, 0x00, 0x00]
    WriteChunk(ms, "IHDR", ihdr)

    // 3. PLTE
    plte = [R0,G0,B0, R1,G1,B1, ... R_{n-1},G_{n-1},B_{n-1}]
    WriteChunk(ms, "PLTE", plte)

    // 4. tRNS (conditional)
    if any palette[i*4+3] < 255:
        trns = [palette[0*4+3], palette[1*4+3], ..., palette[(n-1)*4+3]]
        WriteChunk(ms, "tRNS", trns)

    // 5. IDAT
    filtered = BuildFilteredBuffer(indices, width, height)   // filter byte 0 per row
    adler32  = ComputeAdler32(filtered)
    deflated = Deflate(filtered)                             // via DeflateStream
    idat     = [0x78, 0x01] + deflated + BigEndian(adler32)
    WriteChunk(ms, "IDAT", idat)

    // 6. IEND
    WriteChunk(ms, "IEND", [])

    return ms.ToArray()
```

---

## 5. Error Conditions and Contracts

| Condition | Behavior |
|---|---|
| `colorCount < 1 or > 256` | Throw `ArgumentOutOfRangeException` |
| `palette.Length < colorCount * 4` | Throw `ArgumentException` |
| `indices.Length < width * height` | Throw `ArgumentException` |
| `width <= 0 or height <= 0` | Throw `ArgumentOutOfRangeException` |
| `nearestMap.Search` returns value >= colorCount | Implementation bug — `Debug.Assert` in debug builds |

---

## 6. Matching the Oracle Output Shape

The oracle (`ImageQuant.Quantize(...).EncodePng()`) produces a PNG with:

- `IHDR.colortype == 3` (indexed-color)
- `IHDR.bitdepth == 8`
- A PLTE chunk with exactly `ColorCount` entries
- A tRNS chunk when any palette entry has alpha < 255
- IDAT data decompressible to `Height * (1 + Width)` bytes of filter-byte-prefixed scanlines

Our encoder must match these structural properties. The exact compressed bytes in IDAT will differ (different deflate implementation) and that is acceptable — decoders are required to handle any valid zlib/deflate stream.

For oracle comparison testing:
1. Decode both the oracle PNG and our PNG using a reference PNG decoder (e.g., `System.Drawing` or `SkiaSharp` in test code only).
2. Compare the decoded RGBA pixel arrays, not the raw PNG bytes.
3. For the non-dithered remap specifically, measure per-pixel index agreement rate. A target of 95%+ exact index agreement is a reasonable first goal; 99%+ after palette stabilization. **(our tunable choice, tune against oracle)**

---

## 7. Implementation Notes

### 7.1 Memory Allocation Strategy

- `PngEncoder.Encode` should use a `MemoryStream` with a pre-computed capacity hint to avoid excessive resizing. A safe initial capacity: `width * height + height + colorCount * 3 + 200` bytes (raw pixel data + filter bytes + PLTE + chunk overhead).
- The filtered scanline buffer (`Height * (1 + Width)` bytes) is an intermediate allocation. For large images it may be several MB. No pooling is required for v1; consider `ArrayPool<byte>` in a later optimization pass.

### 7.2 DeflateStream and zlib

`System.IO.Compression.DeflateStream` emits raw DEFLATE (RFC 1951) without a zlib envelope. The encoder must manually prepend the 2-byte zlib header and append the 4-byte Adler-32 checksum. `System.IO.Compression.ZLibStream` (available since .NET 6) emits a full zlib stream automatically and would simplify this. Since we target net10.0, **prefer `ZLibStream`** to avoid manual envelope assembly:

```csharp
// Preferred: ZLibStream (net6+, available on net10)
using var ms = new MemoryStream();
using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
    zlib.Write(filtered);
byte[] idatData = ms.ToArray();
```

When using `ZLibStream`, the zlib header and Adler-32 trailer are produced automatically — do **not** add them manually. The WriteChunk call wraps this entire `idatData` as the IDAT chunk data.

> **Decision:** Use `ZLibStream` as the primary path on net10.0. Keep the manual-envelope path documented above as a fallback understanding. Mark the manual-envelope description `(informational; use ZLibStream in implementation)`.

### 7.3 Big-Endian Writes

PNG is big-endian throughout. Use `BinaryPrimitives.WriteUInt32BigEndian(Span<byte>, uint)` from `System.Buffers.Binary` rather than manual byte shifts. This is allocation-free and clear.

```csharp
Span<byte> buf = stackalloc byte[4];
BinaryPrimitives.WriteUInt32BigEndian(buf, value);
stream.Write(buf);
```

### 7.4 Thread Safety

`PngEncoder.Encode` and `RemapNoDither` are pure functions (no shared mutable state). The only stateful object is the CRC-32 lookup table, which is initialized once read-only and safe for concurrent use. Both methods are therefore safe to call concurrently on separate inputs.

---

## 8. Key Decisions Summary

| Decision | Choice | Rationale |
|---|---|---|
| Phase 1 dithering | None (DitheringLevel ignored) | Correctness baseline; FS dithering is Phase 2 |
| PNG filter type | 0 (None) for all rows | Simplest correct implementation for v1 |
| IDAT chunk count | 1 per image | Simplest; always valid per PNG spec |
| zlib implementation | `ZLibStream` (net6+/net10) | Avoids manual envelope; BCL-only, no native |
| tRNS trimming | No trimming (emit all colorCount alpha bytes) | Simpler; valid per PNG spec |
| Adler-32 batchsize | 5552 bytes per mod | Standard recommendation to avoid int32 overflow |
| CRC polynomial | `0xEDB88320` (reflected) | Standard IEEE 802.3 / PNG spec |
| Initial remap quality target | 95%+ exact index agreement vs. oracle | Tunable; tighten after palette convergence tuning |

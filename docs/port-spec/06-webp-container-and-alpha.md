# Spec 06 — WebP RIFF Container and ALPH Alpha Chunk

**Document status:** design spec for implementers of `src/ImgSmush`. Documents code that already exists in `src/ImgSmush/Internal/Webp/WebpContainerWriter.cs` and `src/ImgSmush/Internal/Webp/AlphaEncoder.cs`.
**Depends on:** Spec 05 (the PNG chunk writer this is contrasted against). Conceptually parallels `PngEncoder` but for the WebP/RIFF family.
**Forward references:** the VP8L lossless bitstream (`Vp8lEncoder`) and the VP8 lossy bitstream (`Vp8Encoder`) are produced by sibling encoders and treated here as opaque payloads. The one VP8L detail this spec needs — the *headerless* alpha image-stream — is pinned in §6.3.
**Clean-room note:** written from RFC 6386 (VP8 Data Format and Decoding Guide), the WebP Lossless Bitstream Specification (VP8L), and the WebP Container Specification (RFC 9649). `libwebp` / `dwebp` / `cwebp` / ImageSharp are **black-box test oracles only**; no GPL/BSD source was read. See `LICENSE`.

---

## 1. Scope

This document specifies two coupled responsibilities, both implemented as internal static classes:

1. **`WebpContainerWriter`** — assembles a finished `.webp` file from already-encoded payloads. It owns the RIFF little-endian framing, the optional `VP8X` extended header, the mandated chunk order, even-byte padding, and the simple-vs-extended decision. This is the WebP analogue of Spec 05's `PngEncoder` chunk writer.
2. **`AlphaEncoder`** — builds the `ALPH` chunk payload for a lossy+alpha WebP: the method byte plus a *headerless* VP8L image-stream that carries the 8-bit alpha plane in the green channel.

Together these implement the container half of `Smush.ToWebp(...)`. The lossless path emits a single `VP8L` chunk; the lossy path emits either a single `VP8 ` chunk (opaque) or the three-chunk extended form `VP8X` → `ALPH` → `VP8 ` (alpha present).

**Out of scope:** the contents of the VP8 and VP8L bitstreams (separate specs), color quantization (Specs 01–04), and the `ANIM`/`ANMF`/`ICCP`/`EXIF`/`XMP` chunks (not emitted by this encoder).

### 1.1 Why RIFF differs from PNG (the contrast this spec exists to make)

| Property | PNG (Spec 05) | WebP / RIFF (this spec) |
|---|---|---|
| Multi-byte integer order | **big-endian** throughout | **little-endian** throughout |
| Chunk framing order | length, then type, then data, then CRC | type (FourCC) **first**, then length, then data |
| Per-chunk integrity check | **CRC-32** (ISO 3309) on type+data | **none** — RIFF carries no checksum |
| Alignment / padding | none (byte-packed) | **even-byte**: odd payloads get one `0x00` pad |
| Outer envelope | 8-byte signature | `RIFF` + uint32 file-size + `WEBP` form tag |
| Dimensions location | IHDR (uint32 each) | VP8X uint24 (value−1) **or** inside VP8L/VP8 |

A WebP encoder that mechanically reuses PNG habits (big-endian writes, length-first chunks, a CRC trailer) produces a file no decoder will read. `WebpContainerWriter` is written to make each of these inversions explicit.

---

## 2. Contracts

The two classes and the exact signatures the encoder exposes. Copied verbatim from source; full behavior follows in later sections.

```csharp
namespace ImgSmush.Internal.Webp;

internal static class WebpContainerWriter
{
    /// <summary>Maximum image dimension WebP can encode (14-bit field, value+1).</summary>
    internal const int MaxDimension = 16384;

    internal static byte[] EncodeLossless(ReadOnlySpan<byte> vp8l, int width, int height);

    internal static byte[] EncodeLossy(
        ReadOnlySpan<byte> vp8,
        ReadOnlySpan<byte> alphaChunkPayload,   // empty => opaque (simple form)
        int width,
        int height);
}

internal static class AlphaEncoder
{
    internal static bool   IsOpaque(ReadOnlySpan<byte> rgba, int width, int height);
    internal static byte[] EncodeFromRgba(ReadOnlySpan<byte> rgba, int width, int height);
}
```

The four-character chunk identifiers ("FourCC"s) are held as UTF-8 byte literals; note the trailing **space** in `VP8 ` (a four-byte FourCC must be exactly four bytes):

```csharp
private static ReadOnlySpan<byte> Riff       => "RIFF"u8;
private static ReadOnlySpan<byte> WebpFourCc  => "WEBP"u8;
private static ReadOnlySpan<byte> Vp8FourCc   => "VP8 "u8;   // note trailing space
private static ReadOnlySpan<byte> Vp8LFourCc  => "VP8L"u8;
private static ReadOnlySpan<byte> Vp8XFourCc  => "VP8X"u8;
private static ReadOnlySpan<byte> AlphFourCc  => "ALPH"u8;
```

### 2.1 Call sites (how the container is driven)

From `Smush.ToWebp(...)` (`src/ImgSmush/Smush.cs`), after argument validation:

```csharp
if (opts.Lossless)
{
    byte[] vp8lStream = Vp8lEncoder.EncodeLiteral(rgba, width, height);
    return WebpContainerWriter.EncodeLossless(vp8lStream, width, height);
}

byte[] vp8 = Vp8Encoder.Encode(rgba, width, height, opts.Quality);
byte[] alpha = AlphaEncoder.IsOpaque(rgba, width, height)
    ? Array.Empty<byte>()
    : AlphaEncoder.EncodeFromRgba(rgba, width, height);
return WebpContainerWriter.EncodeLossy(vp8, alpha, width, height);
```

So: the lossless path never carries an `ALPH` chunk (VP8L stores its own alpha); the lossy path consults `AlphaEncoder.IsOpaque` and only builds an `ALPH` payload when at least one pixel is non-opaque.

---

## 3. RIFF Framing

### 3.1 The RIFF / WEBP envelope

A WebP file is a single RIFF chunk whose form type is `WEBP` (WebP Container Spec §2, "RIFF File Format"). The outer layout is:

```
[ 0..3 ] "RIFF"                         (4 bytes, ASCII FourCC)
[ 4..7 ] File Size                      (uint32, LITTLE-endian)
[ 8..11] "WEBP"                         (4 bytes, ASCII form tag)
[12.. ] body: one or more sub-chunks
```

**File Size semantics (the off-by-eight that trips everyone):** the File Size field counts *every byte that follows it* — i.e. the `WEBP` tag (4 bytes) plus the entire body. It does **not** count the leading `RIFF` tag or the size field itself. Equivalently, `FileSize == totalFileLength - 8`.

`AssembleRiff` computes it as `4 + bodyBytes.Length` (the `4` is the `WEBP` tag):

```csharp
private static byte[] AssembleRiff(MemoryStream body)
{
    byte[] bodyBytes = body.ToArray();
    using var ms = new MemoryStream(bodyBytes.Length + 12);
    ms.Write(Riff);

    // File Size field = bytes following it = "WEBP" (4) + body length (WebP Container Spec §2.4).
    Span<byte> sizeField = stackalloc byte[4];
    BinaryPrimitives.WriteUInt32LittleEndian(sizeField, (uint)(4 + bodyBytes.Length));
    ms.Write(sizeField);

    ms.Write(WebpFourCc);
    ms.Write(bodyBytes);
    return ms.ToArray();
}
```

The body is built first into a separate `MemoryStream`, then wrapped — so the size is known exactly before the header is written. The `+ 12` capacity hint is `RIFF`(4) + size(4) + `WEBP`(4).

> **Endianness, stated once for the whole document:** every multi-byte integer in a WebP file — File Size, every chunk size, the VP8X uint24 dimensions — is **little-endian**, written here through `BinaryPrimitives.WriteUInt32LittleEndian` and the hand-rolled `WriteUInt24LittleEndian`. This is the opposite of PNG (Spec 05 §4.3, `WriteUInt32BigEndian`).

### 3.2 Sub-chunk framing and the even-byte pad

Each sub-chunk (WebP Container Spec §2, "RIFF File Format"):

```
[ 0..3 ] FourCC          (4 bytes, ASCII — written FIRST)
[ 4..7 ] Chunk Size      (uint32, little-endian — size of Payload only)
[ 8.. ] Payload          (Chunk Size bytes)
[ pad ]  one 0x00 byte   present iff Chunk Size is ODD
```

Two rules are easy to get wrong and are both enforced in `WriteChunk`:

1. **FourCC precedes size.** PNG writes length first; RIFF writes the type tag first. The inline comment flags this explicitly.
2. **Chunk Size excludes the pad.** The size field is the payload length, *not* the padded length. The pad byte exists to keep every chunk on an even offset (16-bit alignment), but it is invisible to the chunk-size accounting. It *is*, however, included in the outer RIFF File Size (because File Size is just `totalLength − 8`).

```csharp
private static void WriteChunk(Stream output, ReadOnlySpan<byte> fourCc, ReadOnlySpan<byte> payload)
{
    output.Write(fourCc); // FourCC first (unlike PNG, which writes length first)

    Span<byte> sizeField = stackalloc byte[4];
    BinaryPrimitives.WriteUInt32LittleEndian(sizeField, (uint)payload.Length);
    output.Write(sizeField);

    output.Write(payload);

    // Pad to an even size with a single zero byte; the pad is excluded from the
    // chunk size but included in the RIFF file size (WebP Container Spec §2.3).
    if ((payload.Length & 1) == 1)
    {
        output.WriteByte(0);
    }
}
```

**No CRC.** Unlike PNG (Spec 05 §4.8), RIFF defines no per-chunk checksum. `WriteChunk` writes nothing after the payload except the optional pad. A WebP encoder must *not* append a CRC trailer.

---

## 4. The Simple-vs-Extended Decision

WebP has two file shapes (WebP Container Spec §2, "Simple File Format" vs "Extended File Format"). The encoder chooses among three concrete forms, driven entirely by which payloads it was handed:

| Form | Chunks (in order) | When chosen |
|---|---|---|
| Simple lossless | `VP8L` | `EncodeLossless` — always |
| Simple lossy, opaque | `VP8 ` | `EncodeLossy` with empty `alphaChunkPayload` |
| Extended lossy + alpha | `VP8X`, `ALPH`, `VP8 ` | `EncodeLossy` with non-empty `alphaChunkPayload` |

The deciding rule is purely structural: **`VP8X` is emitted if and only if there is an `ALPH` chunk to advertise.** The simple forms carry their own dimensions and (for VP8L) alpha flag inside the codec bitstream, so no `VP8X` is needed; the extended form exists precisely because a `VP8 ` (lossy) stream cannot itself signal that a separate alpha chunk follows.

```csharp
internal static byte[] EncodeLossless(ReadOnlySpan<byte> vp8l, int width, int height)
{
    ValidateDimensions(width, height);
    using var body = new MemoryStream();
    WriteChunk(body, Vp8LFourCc, vp8l);     // single chunk, no VP8X
    return AssembleRiff(body);
}

internal static byte[] EncodeLossy(ReadOnlySpan<byte> vp8, ReadOnlySpan<byte> alphaChunkPayload, int width, int height)
{
    ValidateDimensions(width, height);
    using var body = new MemoryStream();

    bool hasAlpha = alphaChunkPayload.Length > 0;
    if (hasAlpha)
    {
        WriteVp8X(body, hasAlpha: true, width, height);   // VP8X first
        WriteChunk(body, AlphFourCc, alphaChunkPayload);  // then ALPH
    }

    WriteChunk(body, Vp8FourCc, vp8);                     // then VP8
    return AssembleRiff(body);
}
```

**Chunk-order requirement.** When present, `VP8X` must be the first chunk in the body, and `ALPH` must precede `VP8 ` (WebP Container Spec §2, "Extended File Format" — `VP8X` is the canvas/feature header; `ALPH` supplies the alpha for the immediately-following `VP8 ` frame). The structural test `EncodeLossy_WithAlpha_EmitsVp8XThenAlphThenVp8_InOrder` asserts exactly this order.

> **Design note (no opaque-VP8X).** The encoder deliberately never wraps an opaque lossy image in `VP8X`. A bare `VP8 ` is the smallest valid representation of an opaque lossy frame, and adding `VP8X` would cost 18 bytes (chunk header + 10-byte payload) for no feature gained. This matches the "use simple format when possible" guidance in the container spec.

---

## 5. The VP8X Extended Header

`VP8X` is a fixed **10-byte** payload (WebP Container Spec §2, "Extended File Format"). The encoder emits only the alpha feature; all other feature bits and the optional `ICCP`/`ANIM`/`EXIF`/`XMP` chunks are unused.

```csharp
private static void WriteVp8X(Stream output, bool hasAlpha, int width, int height)
{
    // VP8X payload is exactly 10 bytes (WebP Container Spec §2.7).
    Span<byte> payload = stackalloc byte[10];
    payload.Clear();

    // Flags byte, MSB-0 numbering: bit 3 (L) = alpha. Only the alpha bit is set.
    payload[0] = (byte)(hasAlpha ? 0x10 : 0x00);
    // payload[1..3] reserved, must be 0 (already cleared).

    WriteUInt24LittleEndian(payload.Slice(4, 3), (uint)(width - 1));
    WriteUInt24LittleEndian(payload.Slice(7, 3), (uint)(height - 1));

    WriteChunk(output, Vp8XFourCc, payload);
}
```

### 5.1 VP8X payload byte map

| Bytes | Field | Value as emitted |
|---|---|---|
| 0 | Feature flags | `0x10` when alpha present (Alpha "L" bit), else `0x00` |
| 1–3 | Reserved | `0x00 0x00 0x00` (zero-cleared) |
| 4–6 | Canvas Width − 1 | uint24 little-endian, `width − 1` |
| 7–9 | Canvas Height − 1 | uint24 little-endian, `height − 1` |

### 5.2 The flags byte (bit numbering)

The container spec uses **MSB-0** bit numbering for the flags byte: `Rsv(2) | I(1) | L(1) | E(1) | X(1) | A(1) | R(1)` from the high bit down. The Alpha flag is the `L` bit, bit position 3 from the MSB, i.e. mask `0x10`:

```
bit:   7 6 5 4 3 2 1 0
flag:  R R I L E X A R         (R=reserved, I=ICC, L=aLpha, E=Exif, X=XMP, A=Anim)
value: 0 0 0 1 0 0 0 0  = 0x10
```

The encoder sets only `L`. ICC (`I`), EXIF (`E`), XMP (`X`), and Animation (`A`) are all zero because the encoder emits none of those chunks. Setting a feature flag without the corresponding chunk would make the file inconsistent; conversely the `ALPH` chunk *must* be advertised by the `L` flag — a decoder that sees alpha data but no flag may ignore it.

### 5.3 Dimensions: uint24, value minus one

Canvas dimensions are stored as **(value − 1)** in a 24-bit little-endian field (WebP Container Spec §2). The `−1` offset means a 1×1 image stores `0`, and the field's maximum value `0xFFFFFF` would encode `16777216`; WebP caps the canvas at `16384` per side (the 14-bit VP8L size field, `MaxDimension`). `ValidateDimensions` enforces `[1, 16384]` before any bytes are written, so `width − 1` and `height − 1` are always in `[0, 16383]` and fit the low 14 bits of the uint24.

The uint24 writer is hand-rolled because there is no BCL 24-bit primitive:

```csharp
private static void WriteUInt24LittleEndian(Span<byte> destination, uint value)
{
    destination[0] = (byte)value;          // least-significant byte first
    destination[1] = (byte)(value >> 8);
    destination[2] = (byte)(value >> 16);
}
```

This is little-endian to match the rest of the container, and contrasts with PNG's big-endian uint32 IHDR dimensions (Spec 05 §4.3).

---

## 6. The ALPH Alpha Chunk (`AlphaEncoder`)

A lossy (`VP8 `) bitstream encodes only Y/Cb/Cr — it has no alpha channel. WebP carries alpha for a lossy image out-of-band in an `ALPH` chunk (WebP Container Spec, "Alpha"). `AlphaEncoder` builds that chunk's payload.

### 6.1 Opaque short-circuit

`IsOpaque` scans every pixel's alpha byte; if all are `255` the caller passes an empty alpha payload and the file stays in the simple opaque form (no `ALPH`, no `VP8X`):

```csharp
internal static bool IsOpaque(ReadOnlySpan<byte> rgba, int width, int height)
{
    long pixels = (long)width * height;
    for (long i = 0; i < pixels; i++)
    {
        if (rgba[(int)(i * 4) + 3] != 255)
        {
            return false;
        }
    }
    return true;
}
```

Alpha is at byte offset `i*4 + 3` in tightly-packed RGBA. `pixels` is computed as `long` to avoid overflow for large canvases, then indexed via `(int)(i*4)`.

### 6.2 The ALPH payload: method byte + alpha bitstream

```csharp
// ALPH method byte (WebP Container Spec): Rsv(2) | Preprocessing(2) | Filter(2) | Compression(2).
private const byte MethodLosslessNoFilter = 0x01; // P=0, F=0, C=1 (VP8L)

internal static byte[] EncodeFromRgba(ReadOnlySpan<byte> rgba, int width, int height)
{
    long pixels = (long)width * height;

    // A VP8L image carrying alpha in green (R = B = 0, A = 255 so alpha_is_used = 0).
    var greenImage = new byte[pixels * 4];
    for (long i = 0; i < pixels; i++)
    {
        int o = (int)(i * 4);
        greenImage[o + 1] = rgba[o + 3]; // green = alpha
        greenImage[o + 3] = 255;
    }

    byte[] vp8l = Vp8lEncoder.EncodeAlphaPlane(greenImage, width, height);

    var payload = new byte[vp8l.Length + 1];
    payload[0] = MethodLosslessNoFilter;
    Array.Copy(vp8l, 0, payload, 1, vp8l.Length);
    return payload;
}
```

The returned `byte[]` is the **complete `ALPH` chunk payload** (method byte at index 0, then the alpha bitstream). The container writer wraps it via `WriteChunk(body, AlphFourCc, alphaChunkPayload)` — `AlphaEncoder` does not write the `ALPH` FourCC or size; that is `WriteChunk`'s job.

### 6.3 The ALPH method byte (the P / F / C nibbles)

The first byte of the `ALPH` payload is a packed control byte (WebP Container Spec, "Alpha"), with MSB-0 numbering:

```
bit:    7 6 | 5 4 | 3 2 | 1 0
field:  Rsv | P   | F   | C
```

| Field | Bits | Meaning | Value emitted | Encoded as |
|---|---|---|---|---|
| Rsv | 7–6 | Reserved, must be 0 | 0 | `00` |
| P | 5–4 | Pre-processing | none | `00` |
| F | 3–2 | Filtering method | none (no spatial filter) | `00` |
| C | 1–0 | Compression method | **lossless (VP8L)** | `01` |

Packed: `0b00_00_00_01 = 0x01` = `MethodLosslessNoFilter`. The Compression field's value `1` means the alpha bitstream is a **lossless VP8L image-stream** (value `0` would mean uncompressed raw alpha). v1 always uses VP8L with no filter and no preprocessing, so this byte is constant `0x01`.

### 6.4 Alpha-in-green: a HEADERLESS VP8L image-stream

This is the load-bearing subtlety. The alpha plane is compressed as a VP8L lossless image, but with two deliberate departures from a normal `VP8L` chunk:

**(a) Alpha travels in the GREEN channel.** WebP-lossless's predictor/entropy coding is tuned for the green channel (it has the richest set of transforms). To reuse that machinery for a single 8-bit plane, the alpha byte is placed in green and the other channels are neutralized:

```
greenImage[o+0] = 0        (red,   left at default 0)
greenImage[o+1] = alpha    (green, carries the sample)
greenImage[o+2] = 0        (blue,  left at default 0)
greenImage[o+3] = 255      (alpha, forced opaque)
```

Forcing the synthetic image's alpha to `255` makes the VP8L encoder compute `alpha_is_used = 0` for the alpha plane itself, which lets the constant alpha channel collapse to a zero-bit Huffman code (see Spec on VP8L; `Vp8lEncoder.WriteHuffmanCode` emits a single-symbol code that costs nothing). Red and blue are likewise constant `0` and collapse the same way, so essentially all bits go to coding the green/alpha samples.

**(b) The VP8L stream is HEADERLESS.** A standalone `VP8L` chunk begins with the one-byte signature `0x2F`, then a 14-bit width−1, a 14-bit height−1, a 1-bit `alpha_is_used`, and a 3-bit version (`Vp8lEncoder.WriteHeader`). Inside an `ALPH` chunk **none of that is present** — the container already knows the dimensions (from `VP8X`) and that this is alpha. The alpha stream is just the VP8L *image-stream* body: transforms flag, then the entropy-coded image. `AlphaEncoder` obtains this via the dedicated entry point:

```csharp
// Vp8lEncoder.EncodeAlphaPlane — note writeHeader: false
internal static byte[] EncodeAlphaPlane(ReadOnlySpan<byte> rgba, int width, int height) =>
    EncodeLiteralCore(rgba, width, height, writeHeader: false);
```

Compare the two VP8L entry points used by ImgSmush:

| Entry point | Used for | `writeHeader` | Stream starts with |
|---|---|---|---|
| `Vp8lEncoder.EncodeLiteral` | a standalone `VP8L` chunk | `true` | `0x2F` signature + dims + flags |
| `Vp8lEncoder.EncodeAlphaPlane` | the `ALPH` chunk body | **`false`** | the transforms bit (no signature) |

So the `ALPH` payload is `[0x01]` followed by a headerless VP8L image-stream whose decoded green channel *is* the alpha plane. A decoder reads the method byte, sees `C=1`, and feeds the rest to a VP8L image-stream decoder using the canvas size from `VP8X`, extracting alpha from the green output.

---

## 7. End-to-End Byte Layouts

### 7.1 Simple lossless (`EncodeLossless`)

For width `W`, height `H`, VP8L stream `S` of length `L` (`Lpad = L + (L & 1)`):

```
"RIFF"                              4
FileSize = 4 + 4 + 8 + Lpad   (LE)  4   // "WEBP" + VP8L header(8) + padded payload
"WEBP"                              4
  "VP8L"                           4
  L                          (LE)  4
  S                                L
  [pad 0x00 if L odd]              0/1
```

### 7.2 Simple lossy, opaque (`EncodeLossy`, empty alpha)

```
"RIFF" | FileSize(LE) | "WEBP"
  "VP8 " | len(LE) | vp8 bytes | [pad]
```

### 7.3 Extended lossy + alpha (`EncodeLossy`, non-empty alpha)

```
"RIFF" | FileSize(LE) | "WEBP"
  "VP8X" | 0x0000000A (=10, LE) | [10-byte VP8X payload]            // no pad: 10 is even
  "ALPH" | alphaLen(LE) | [0x01 | headerless VP8L image-stream] | [pad if odd]
  "VP8 " | vp8Len(LE)  | vp8 bytes | [pad if odd]
```

VP8X payload (10 bytes), e.g. `width=200, height=100`:

```
10 00 00 00            // flags=0x10 (alpha), reserved 0,0,0
C7 00 00               // width-1  = 199 = 0x0000C7, LE
63 00 00               // height-1 =  99 = 0x000063, LE
```

(These are the exact bytes asserted by `EncodeLossy_WithAlpha_EmitsVp8XThenAlphThenVp8_InOrder`.)

---

## 8. Error Conditions and Contracts

| Condition | Behavior | Source |
|---|---|---|
| `width < 1` or `width > 16384` | `ArgumentOutOfRangeException(nameof(width))` | `ValidateDimensions` |
| `height < 1` or `height > 16384` | `ArgumentOutOfRangeException(nameof(height))` | `ValidateDimensions` |
| `alphaChunkPayload` empty | Simple form; no `VP8X`, no `ALPH` | `EncodeLossy` |
| `alphaChunkPayload` non-empty | Extended form `VP8X`→`ALPH`→`VP8 ` | `EncodeLossy` |
| All pixels opaque | `IsOpaque` returns true; caller passes empty alpha | `Smush.ToWebp` |

`ValidateDimensions` runs **before** any byte is written, so a rejected call produces no partial output. The same `MaxDimension = 16384` bound is shared by `Vp8lEncoder.ValidateDimensions` (it references `WebpContainerWriter.MaxDimension`), keeping the container and the VP8L stream in agreement on the legal range.

---

## 9. Verification

The structural correctness of the container is gated without any external decoder by `tests/ImgSmush.Webp.Tests/Webp/WebpContainerWriterTests.cs`, which independently re-derives the RIFF layout (`ParseRiff`) and byte-asserts:

- **Envelope.** Leading `RIFF`, form tag `WEBP`, and `FileSize == totalLength − 8`.
- **Padding.** Every odd-sized chunk is followed by exactly one `0x00` pad byte, and parsing consumes the file with **no trailing garbage** (`Assert.Equal(file.Length, pos)`).
- **Lossless shape.** A single `VP8L` chunk whose payload is byte-identical to the input; an odd 5-byte stream forces a pad so the total file length is even.
- **Opaque lossy shape.** A single `VP8 ` chunk and **no** `VP8X`.
- **Alpha lossy shape.** Exactly three chunks in order `VP8X`, `ALPH`, `VP8 `; the `VP8X` payload is 10 bytes with `flags == 0x10`, reserved bytes zero, and uint24 LE `width−1` / `height−1` read back exactly.
- **Dimension bounds.** `0` and `16385` throw `ArgumentOutOfRangeException`; `16384 × 16384` is accepted.

Beyond this structural gate, the broader WebP test suite (135 xUnit tests) decodes finished `.webp` outputs with **ImageSharp (Apache-2.0) as an independent oracle**: lossless and lossy+alpha files round-trip the alpha channel exactly (the `ALPH` headerless-VP8L path reproduces the input alpha plane bit-for-bit), and lossy color decodes to a bounded PSNR. Because RIFF has no CRC, the container layer's own integrity rests entirely on (a) correct sizes/offsets and (b) the downstream decoder accepting the framing — both of which the oracle decode exercises end to end.

---

## 10. Key Decisions Summary

| Decision | Choice | Rationale |
|---|---|---|
| Integer endianness | Little-endian everywhere | RIFF requirement; opposite of PNG big-endian (Spec 05) |
| Per-chunk integrity | None | RIFF defines no CRC; PNG's CRC-32 has no RIFF analogue |
| Chunk framing order | FourCC first, then size | RIFF layout; PNG writes length first |
| Padding | One `0x00` byte on odd payloads, excluded from chunk size, included in file size | WebP Container Spec §2 even-byte alignment |
| File Size field | `totalLength − 8` (= `4 + bodyLen`) | Counts bytes after the size field (`WEBP` + body) |
| Simple vs extended | `VP8X` iff an `ALPH` chunk exists | Smallest valid file; opaque/lossless need no canvas header |
| Opaque lossy | Bare `VP8 `, no `VP8X` | Saves 18 bytes; no feature to advertise |
| Chunk order with alpha | `VP8X` → `ALPH` → `VP8 ` | Container spec; ALPH supplies alpha for the following VP8 frame |
| VP8X flags byte | `0x10` (only the `L`/alpha bit) | Only feature emitted; other chunks (ICC/EXIF/XMP/ANIM) absent |
| Canvas dimensions | uint24 LE, value − 1 | Container spec; bounded to [1, 16384] before write |
| ALPH method byte | `0x01` (P=0, F=0, C=1) | v1: lossless VP8L alpha, no filter/preprocessing |
| Alpha carrier | Alpha in green; R=B=0, A=255 | Reuses VP8L green coding; collapses other channels to zero-bit codes |
| Alpha VP8L header | **Headerless** (`EncodeAlphaPlane`, `writeHeader: false`) | Container supplies size; no signature/dims/version inside `ALPH` |
| Opaque detection | `IsOpaque` scans all alpha bytes | Lets fully-opaque lossy images skip `ALPH`/`VP8X` entirely |
| Dimension validation | `[1, 16384]`, before any write | Matches 14-bit VP8L size field; shared `MaxDimension` constant |

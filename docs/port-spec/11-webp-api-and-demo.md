# Spec 11 — WebP Public API and Web Demo

**Document status:** design spec for implementers of `src/ImgSmush` (public WebP surface) and `samples/ImgSmush.WebDemo` (Blazor WASM demo). Documents code that already exists.
**Depends on:** Spec 05 (`SmushResult`, indexed-PNG path, `Smush.Quantize`), Spec 07–10 (VP8 lossy, VP8L lossless, alpha, and the RIFF container writer — the internal encoders this surface delegates to).
**Does not depend on:** any GPL source. The WebP encoders this API exposes were written solely from RFC 6386 (VP8), the WebP Lossless Bitstream Specification (VP8L), and the WebP Container Specification (RFC 9649). libwebp / dwebp / ImageSharp are **black-box oracles only** — used in tests to decode our output, never as a source of code.

---

## 1. Scope

This document specifies the *public, user-facing* WebP surface of ImgSmush and the browser demo that drives it. It does **not** re-specify the bitstream encoders themselves (VP8, VP8L, alpha, RIFF container) — those are owned by Specs 07–10. Here we document the thin orchestration layer and the option/result types that route a caller's request to the correct internal encoder, plus the Blazor demo page that exercises all three output formats end-to-end in WebAssembly.

Three coupled responsibilities:

1. **`Smush.ToWebp(rgba, w, h, WebpOptions)`** — the single public WebP entry point. It branches on `WebpOptions.Lossless` to either (a) a fully lossless VP8L encode of the original RGBA, or (b) a lossy VP8 encode of the original RGBA plus a losslessly-compressed alpha channel when transparency is present.
2. **`WebpOptions`** and **`SmushResult.EncodeWebpLossless()` / `SaveWebpLossless()`** — the option carrier and the *palette-reuse* lossless path that turns an already-quantized `SmushResult` (palette + indices from Spec 05) into a VP8L color-indexed image without re-encoding pixels.
3. **The Blazor web demo** (`Home.razor`) — format selector (PNG / WebP-lossless / WebP-lossy) + quality slider, the encode branch per format, MIME/extension handling, and reliance on the browser's native WebP decoder for previews.

---

## 2. Contracts

The public C# types and signatures, copied verbatim from the source so callers and downstream specs can align. Implementation detail follows in later sections.

```csharp
namespace ImgSmush;

/// <summary>
/// Options for WebP encoding via Smush.ToWebp(...).
/// </summary>
public sealed class WebpOptions
{
    /// When true, encode a lossless WebP (VP8L). When false (the default), encode a
    /// lossy WebP (VP8) with a losslessly-compressed alpha channel when the image has
    /// transparency.
    public bool Lossless { get; set; }

    /// Lossy quality, 0..100 (higher is better quality and larger files). Ignored
    /// when Lossless is set. Default 75.
    public int Quality { get; set; } = 75;

    /// Returns a copy with every field clamped to its valid range.
    public WebpOptions Validated() => new()
    {
        Lossless = Lossless,
        Quality = System.Math.Clamp(Quality, 0, 100),
    };
}

public static class Smush
{
    /// Encodes a tightly-packed RGBA8 image as a WebP file. By default lossy (VP8)
    /// with a losslessly-compressed alpha channel when the image has transparency;
    /// set WebpOptions.Lossless for a fully lossless WebP (VP8L).
    public static byte[] ToWebp(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        WebpOptions? options = null);
}

public sealed class SmushResult
{
    public int    Width         { get; }
    public int    Height        { get; }
    public byte[] Palette       { get; }   // RGBA, 4 bytes/color
    public byte[] IndexedPixels { get; }   // 1 byte/pixel, row-major
    public int    ColorCount    => Palette.Length / 4;
    public int    Quality       { get; }

    // From Spec 05:
    public byte[] EncodePng();
    public void   SavePng(string path);

    // This spec — palette-reuse lossless WebP (VP8L color-indexing transform):
    public byte[] EncodeWebpLossless();
    public void   SaveWebpLossless(string path);
}
```

The internal encoders this surface delegates to (signatures copied from the source; full behavior is in Specs 07–10):

```csharp
namespace ImgSmush.Internal.Webp;

internal static class Vp8lEncoder
{
    // Straight ARGB literals, no transform — the lossy-default lossless path.
    internal static byte[] EncodeLiteral(ReadOnlySpan<byte> rgba, int width, int height);

    // Color-indexing transform (Spec §4.4): palette -> WebP palette, index in green.
    internal static byte[] EncodeColorIndexed(byte[] palette, byte[] indices, int width, int height);
}

internal static class Vp8Encoder
{
    internal static byte[] Encode(ReadOnlySpan<byte> rgba, int width, int height, int quality);
}

internal static class AlphaEncoder
{
    internal static bool   IsOpaque(ReadOnlySpan<byte> rgba, int width, int height);
    internal static byte[] EncodeFromRgba(ReadOnlySpan<byte> rgba, int width, int height);
}

internal static class WebpContainerWriter
{
    internal const int MaxDimension = 16384;
    internal static byte[] EncodeLossless(ReadOnlySpan<byte> vp8l, int width, int height);
    internal static byte[] EncodeLossy(ReadOnlySpan<byte> vp8, ReadOnlySpan<byte> alphaChunkPayload, int width, int height);
}
```

---

## 3. `WebpOptions`

`WebpOptions` (`src/ImgSmush/WebpOptions.cs`) is a `sealed class` with two settable properties and a `Validated()` cloner.

### 3.1 Fields

| Field      | Type   | Default | Meaning |
|------------|--------|---------|---------|
| `Lossless` | `bool` | `false` | Selects VP8L (true) vs. VP8-lossy + alpha (false). |
| `Quality`  | `int`  | `75`    | Lossy quality 0..100; **ignored** when `Lossless` is set. |

The default-constructed `WebpOptions` (also what `ToWebp(..., options: null)` uses) is **lossy at quality 75** — matching the libwebp `cwebp` default quality of 75, used as a black-box reference target only.

### 3.2 `Validated()`

```csharp
public WebpOptions Validated() => new()
{
    Lossless = Lossless,
    Quality = System.Math.Clamp(Quality, 0, 100),
};
```

`Validated()` returns a **copy** (it never mutates the caller's instance) with `Quality` clamped to `[0, 100]`. `Lossless` is a boolean and needs no clamping. `Smush.ToWebp` always calls `Validated()` on the incoming (or default) options before use, so out-of-range `Quality` values silently clamp rather than throw. This mirrors the `SmushOptions.Validated()` discipline in Spec 05.

> **Note to implementer:** `Validated()` is *non-destructive* by design — the demo and tests may reuse a single `WebpOptions` instance across calls. Do not change it to mutate in place.

---

## 4. `Smush.ToWebp` — Public WebP Entry Point

`Smush.ToWebp` (`src/ImgSmush/Smush.cs`) is the sole public method that produces a complete `.webp` file. Full signature:

```csharp
public static byte[] ToWebp(
    ReadOnlySpan<byte> rgba,
    int width,
    int height,
    WebpOptions? options = null)
```

### 4.1 Input Validation

Identical in shape to `Quantize`/`ToPng` (Spec 05):

| Condition | Behavior |
|---|---|
| `width <= 0` | `throw new ArgumentOutOfRangeException(nameof(width), width, "Width must be positive.")` |
| `height <= 0` | `throw new ArgumentOutOfRangeException(nameof(height), height, "Height must be positive.")` |
| `rgba.Length < (long)width * height * 4` | `throw new ArgumentException(...)` naming `rgba`, reporting actual vs. required bytes |

The `required` byte count is computed as `(long)width * height * 4` to avoid 32-bit overflow on large dimensions. Validation runs **before** options are validated.

### 4.2 The Two Branches

After validation, options are resolved with `WebpOptions opts = (options ?? new WebpOptions()).Validated();` and the method branches on `opts.Lossless`:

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

#### 4.2.1 Lossless branch (`opts.Lossless == true`)

- Calls `Vp8lEncoder.EncodeLiteral(rgba, width, height)` — the **straight ARGB-literal** VP8L path (Spec 09 §). It encodes the *original, full-color RGBA pixels* directly as VP8L literals; **no quantization, no palette, no median-cut**. This is fully lossless and preserves alpha exactly.
- Wraps the bare VP8L bitstream in a simple single-chunk WebP via `WebpContainerWriter.EncodeLossless`. VP8L carries its own dimensions and alpha flag, so **no `VP8X` chunk** is emitted (WebP Container Spec — VP8L self-describes; the simple `RIFF/WEBP` + `VP8L` form is used).
- `opts.Quality` is unused here (lossless is exact).

> **Important distinction (Section 6):** This is *not* the palette-reuse path. `ToWebp(Lossless=true)` re-encodes the original RGBA from scratch. The palette-reuse lossless path is `SmushResult.EncodeWebpLossless()` (Section 5).

#### 4.2.2 Lossy branch (`opts.Lossless == false`, the default)

- **Color:** `Vp8Encoder.Encode(rgba, width, height, opts.Quality)` encodes the original RGBA's color planes as a VP8 keyframe (RFC 6386). This operates on the *original RGBA*, not a palette — lossy WebP is a YUV/DCT codec and has no indexed mode.
- **Alpha:** transparency is handled out-of-band by an `ALPH` chunk (the WebP container carries lossy color and lossless alpha separately):
  - `AlphaEncoder.IsOpaque(rgba, width, height)` scans every pixel's A byte; if all are `255`, the image is opaque and `alpha = Array.Empty<byte>()`.
  - Otherwise `AlphaEncoder.EncodeFromRgba(rgba, width, height)` produces the full `ALPH` chunk payload — the alpha plane carried in the green channel of a headerless VP8L image-stream and losslessly compressed (Spec 10). Alpha is therefore **always lossless** even in a lossy WebP.
- `WebpContainerWriter.EncodeLossy(vp8, alpha, width, height)` assembles the file: when `alpha` is empty it emits the simple opaque form (`RIFF/WEBP` + `VP8 `); when `alpha` is non-empty it emits the extended form (`RIFF/WEBP` + `VP8X` + `ALPH` + `VP8 `), with the `VP8X` Alpha flag set (WebP Container Spec §2.7 — the Alpha flag is mandatory when an `ALPH` chunk is present).

### 4.3 Dimension Limits

`Smush.ToWebp` itself only rejects non-positive dimensions. The *upper* bounds are enforced deeper:

| Layer | Limit | Source |
|---|---|---|
| `WebpContainerWriter.ValidateDimensions` | `1 .. 16384` (`MaxDimension`, the 14-bit `value+1` container field) | container, both branches |
| `Vp8Encoder.Encode` | `1 .. 16383` | lossy branch only |

So the lossy path is the stricter of the two: a width or height of `16384` is accepted by the lossless/container layer but rejected by `Vp8Encoder.Encode` with `"VP8 width must be in [1, 16383]."`. The XML doc on `ToWebp` reflects this by documenting `1..16383` for lossy.

---

## 5. `SmushResult.EncodeWebpLossless` — Palette-Reuse Lossless

`SmushResult.EncodeWebpLossless()` (`src/ImgSmush/SmushResult.cs`) is the second lossless path. Unlike `ToWebp(Lossless=true)`, it does **not** touch original pixels — it reuses the quantizer's already-computed `Palette` and `IndexedPixels` (Spec 05) directly.

```csharp
public byte[] EncodeWebpLossless()
{
    byte[] vp8l = Vp8lEncoder.EncodeColorIndexed(Palette, IndexedPixels, Width, Height);
    return WebpContainerWriter.EncodeLossless(vp8l, Width, Height);
}

public void SaveWebpLossless(string path)
{
    ArgumentNullException.ThrowIfNull(path);
    File.WriteAllBytes(path, EncodeWebpLossless());
}
```

### 5.1 Semantics

- `Vp8lEncoder.EncodeColorIndexed(Palette, IndexedPixels, Width, Height)` applies the VP8L **color-indexing transform** (WebP Lossless Bitstream Spec §4.4): the ImgSmush palette becomes the WebP color table, and each pixel's palette index is carried in the green channel of the transformed image. A conforming decoder reconstructs exactly `Palette[IndexedPixels[i]]` for every pixel `i`.
- The result is *lossless relative to the quantized image* — it is a byte-exact representation of `(Palette, IndexedPixels)`. It is **not** lossless relative to the original photo if quantization reduced colors; the loss already happened in `Quantize`. This is the same fidelity as the indexed PNG from Spec 05, in a typically smaller container.
- The bare VP8L stream is wrapped by the same `WebpContainerWriter.EncodeLossless` (simple `RIFF/WEBP` + `VP8L`, no `VP8X`).

### 5.2 Why two lossless paths

| Path | Input | Transform | Colors | Use case |
|---|---|---|---|---|
| `Smush.ToWebp(Lossless=true)` | original RGBA | none (ARGB literals) | full-color, exact | "make a lossless WebP of this image" |
| `SmushResult.EncodeWebpLossless()` | quantized palette+indices | color-indexing (§4.4) | ≤256, post-quantize | "I already quantized for an indexed PNG — give me a smaller WebP of the *same* indexed result" |

`SaveWebpLossless(path)` is the file-writing convenience: it guards `path` with `ArgumentNullException.ThrowIfNull` and writes `EncodeWebpLossless()` via `File.WriteAllBytes`, mirroring `SavePng` (Spec 05).

---

## 6. How Lossy vs. Lossless-from-Palette Differ

This is the load-bearing design point of the WebP surface, summarized:

- **Lossy WebP (`ToWebp`, default)** operates on the **original RGBA**. There is no palette step — VP8 is a full-color DCT codec. Color is lossy; alpha (if any) is encoded losslessly in a separate `ALPH` chunk. Quality is governed by `WebpOptions.Quality`.
- **Lossless WebP from `ToWebp(Lossless=true)`** also operates on the **original RGBA**, encoding it byte-exact as VP8L ARGB literals — no quantizer involvement.
- **Lossless WebP from `SmushResult.EncodeWebpLossless()`** **reuses the quantizer output** (`Palette` + `IndexedPixels`). It performs no new pixel work; it serializes the already-indexed image through the VP8L color-indexing transform. This is the only WebP path that shares the median-cut/k-means quantizer (Specs 02–04) with the PNG path.

The demo exploits exactly this split (Section 7): "WebP · lossy" calls `Smush.ToWebp` on the decoded pixels, while "WebP · lossless" first quantizes (sharing the PNG code path) and then calls `r.EncodeWebpLossless()`.

---

## 7. The Blazor Web Demo (`Home.razor`)

`samples/ImgSmush.WebDemo/Pages/Home.razor` is a Blazor WebAssembly page that runs the entire pipeline client-side. No bytes are uploaded; decoding is delegated to the browser, and quantization + encoding run as pure C# compiled to WASM.

### 7.1 Format selector and conditional controls

The UI binds three razor fields:

```csharp
private int colors = 256;          // max-colors slider (indexed/lossless paths)
private bool dither = true;        // Floyd-Steinberg toggle (indexed/lossless paths)
private string format = "png";     // "png" | "webp-lossless" | "webp-lossy"
private int quality = 75;          // lossy quality slider
```

A `<select @bind="format">` offers the three output formats:

| `<option value>` | Label | Output |
|---|---|---|
| `png` | Indexed PNG | `r.EncodePng()` |
| `webp-lossless` | WebP · lossless | `r.EncodeWebpLossless()` |
| `webp-lossy` | WebP · lossy | `Smush.ToWebp(...)` |

The control panel is conditional on `format`:

- When `format == "webp-lossy"`, the demo shows a **quality slider** (`min=0 max=100 step=1` bound to `quality`, live via `@bind:event="oninput"`). The max-colors slider and the dithering toggle are hidden — they are irrelevant to the lossy path, which never quantizes.
- Otherwise (`png` or `webp-lossless`), it shows the **max-colors slider** (`min=2 max=256` bound to `colors`) and the **Floyd–Steinberg dithering** checkbox (bound to `dither`). Both paths quantize, so both controls apply.

### 7.2 The encode branch

The CPU-heavy work runs off the UI thread via `Task.Run` (a real worker under `WasmEnableThreads`). Locals are captured to avoid passing a `Span` across the lambda boundary:

```csharp
int maxColors = colors;
float ditherLevel = dither ? 1f : 0f;
string fmt = format;
int q = quality;
var outcome = await Task.Run(() =>
{
    var pixels = decoded.AsSpan(8, w * h * 4);
    if (fmt == "webp-lossy")
    {
        // Lossy WebP encodes the original pixels directly (no palette step).
        byte[] data = Smush.ToWebp(pixels, w, h, new WebpOptions { Quality = q });
        return (Data: data, Palette: Array.Empty<byte>(), Colors: 0, Quality: q);
    }

    var r = Smush.Quantize(pixels, w, h,
        new SmushOptions { MaxColors = maxColors, DitheringLevel = ditherLevel });
    byte[] outData = fmt == "webp-lossless" ? r.EncodeWebpLossless() : r.EncodePng();
    return (Data: outData, Palette: r.Palette, Colors: r.ColorCount, Quality: r.Quality);
});
```

Key points the demo demonstrates about the API contract:

- **Lossy** takes the `webp-lossy` early-return branch: it calls `Smush.ToWebp(pixels, w, h, new WebpOptions { Quality = q })` straight on the decoded RGBA. There is **no `Quantize` call**, no palette (`Palette: Array.Empty<byte>()`, `Colors: 0`), and the displayed quality is the requested `q`.
- **PNG and lossless** share a single `Smush.Quantize(...)` call (the dithering level is `1f` when the toggle is on, else `0f` — matching the `DitheringLevel > 0` switch in Spec 05's remap). The only difference is the final encode: `r.EncodeWebpLossless()` vs. `r.EncodePng()`. Both report the real `r.Palette` / `r.ColorCount` / `r.Quality`, so the palette strip and "colors" badge render for these two formats but not for lossy.

### 7.3 MIME and extension handling

The output MIME type and file extension are derived from the format, with WebP-lossless and WebP-lossy collapsing to the single `image/webp` / `.webp` pair (the container is identical; only the inner bitstream differs):

```csharp
string mime = fmt == "png" ? "image/png" : "image/webp";   // preview + download
...
private static string OutName(string name, string format = "png")
{
    var stem = Path.GetFileNameWithoutExtension(name);
    if (string.IsNullOrWhiteSpace(stem)) stem = "image";
    var ext = format == "png" ? "png" : "webp";
    return stem + "." + ext;
}
```

| `format` / `OutputFormat` | MIME | Extension |
|---|---|---|
| `png` | `image/png` | `.png` |
| `webp-lossless` | `image/webp` | `.webp` |
| `webp-lossy` | `image/webp` | `.webp` |

The MIME is used both for the object URL that backs the `<img>` preview (`pngsmush.objectUrl`) and for the download blob (`pngsmush.download`). The `DownloadAll` path zips each job's already-compressed bytes with `CompressionLevel.NoCompression` (the WebP/PNG payloads are incompressible) and downloads `pngsmush.zip` as `application/zip`, deriving each entry name from `OutName(job.Name, job.OutputFormat)` with collision-safe `UniqueName`.

### 7.4 Browser decodes WebP natively for previews

The demo never decodes its own output. The JS interop (`wwwroot/js/interop.js`) delegates *all* decoding to the browser:

```js
async decode(bytes) {
    const bitmap = await createImageBitmap(new Blob([bytes]));
    // ... draw to <canvas>, getImageData -> RGBA ...
}
```

- **Input decode:** `pngsmush.decode` uses `createImageBitmap` + a `<canvas>` `getImageData` to turn *any* browser-supported format (PNG/JPEG/WebP/…) into raw RGBA, returning `[width u32 LE][height u32 LE][R,G,B,A …]`. The C# side reads width/height with `BitConverter.ToInt32(decoded, 0/4)` and slices the pixels at `decoded.AsSpan(8, w*h*4)`.
- **Output preview:** the compressed bytes are wrapped in a `Blob` of the correct MIME via `pngsmush.objectUrl(bytes, mime)` and shown in an `<img>`. For WebP output the browser's **native WebP decoder** renders the preview — ImgSmush only *encodes* WebP; it never needs a WebP decoder of its own. (The 135-test xUnit suite uses ImageSharp as the independent decode oracle for the same reason: our encoder is verified against a third-party decoder, never against itself.)

This means a stale or WebP-incapable browser would fail to *preview* a WebP result even though the bytes are valid; modern evergreen browsers all decode WebP, so this is a non-issue in practice and keeps the C# WASM payload free of any decoder.

---

## 8. Error Conditions and Contracts

| Condition | Behavior | Layer |
|---|---|---|
| `ToWebp` width ≤ 0 | `ArgumentOutOfRangeException("width")` | `Smush.ToWebp` |
| `ToWebp` height ≤ 0 | `ArgumentOutOfRangeException("height")` | `Smush.ToWebp` |
| `ToWebp` `rgba` too small | `ArgumentException("rgba")` with byte counts | `Smush.ToWebp` |
| `Quality` out of `[0,100]` | silently clamped (no throw) | `WebpOptions.Validated()` |
| width/height > 16384 | `ArgumentOutOfRangeException` | `WebpContainerWriter` (both branches) |
| width/height > 16383, lossy | `ArgumentOutOfRangeException` | `Vp8Encoder.Encode` |
| `SaveWebpLossless(null)` | `ArgumentNullException("path")` | `SmushResult.SaveWebpLossless` |
| Demo: decoded `w<=0 || h<=0` or pixels short | `InvalidOperationException("Decoded image had no pixels.")`, surfaced as a job error | `Home.razor.ProcessJob` |

`ToWebp` does not throw for a fully-transparent or single-color image: a degenerate image still produces a valid WebP (the alpha encoder handles all-zero alpha; VP8/VP8L handle uniform color).

---

## 9. Verification

The WebP surface is covered by the project's xUnit suite (135 tests), which decodes **every** encoder output with **ImageSharp (Apache-2.0)** as an independent oracle — our encoders are never decoded by our own code.

- **Lossless (both paths) + alpha:** decoded RGBA must **round-trip exactly**. For `ToWebp(Lossless=true)` that means byte-identical to the original input; for `EncodeWebpLossless()` it means byte-identical to `Palette[IndexedPixels[i]]` for every pixel (and identical to the Spec 05 indexed-PNG decode of the same `SmushResult`).
- **Lossy:** decoded RGBA must reach a **bounded PSNR** against the original (lossy is not exact by construction). Alpha, encoded losslessly even in the lossy path, must still round-trip exactly.
- **Container shape:** the assembled file is the simple `RIFF/WEBP` + (`VP8L` | `VP8 `) form for lossless/opaque-lossy, and the extended `RIFF/WEBP` + `VP8X` + `ALPH` + `VP8 ` form (with the `VP8X` Alpha flag set) for lossy-with-alpha, per the WebP Container Specification.

For the demo specifically, manual verification is "drop a PNG/JPEG/WebP, pick each of the three formats, confirm the preview renders (via the browser's native decoder) and the downloaded `.webp`/`.png` opens in an external viewer." No automated browser test is required for the API correctness, which is already pinned by the encoder unit tests.

---

## 10. Key Decisions Summary

| Decision | Choice | Rationale |
|---|---|---|
| Single public WebP entry point | `Smush.ToWebp(rgba,w,h,WebpOptions?)` | One method, branch on `Lossless`; mirrors `ToPng` shape (Spec 05). |
| Default WebP mode | Lossy, quality 75 | Matches `cwebp` default (oracle reference only); transparency stays lossless via `ALPH`. |
| Lossy operates on original RGBA | No palette step in lossy path | VP8 is a full-color DCT codec; quantization is irrelevant to it. |
| Lossy alpha | Always lossless `ALPH` chunk | WebP carries lossy color + lossless alpha separately (Container Spec). |
| Two lossless paths | `ToWebp(Lossless=true)` (literals) vs. `EncodeWebpLossless()` (color-indexing) | First re-encodes full color; second reuses quantizer palette/indices for a smaller indexed result. |
| Palette reuse | `EncodeWebpLossless` consumes `Palette`+`IndexedPixels` directly | Shares median-cut/k-means with the PNG path; no re-quantization. |
| `WebpOptions.Validated()` | Non-destructive clamp of `Quality` to `[0,100]` | Out-of-range quality clamps silently; instance is reusable. |
| `VP8X` emission | Only when alpha present (lossy-with-alpha) | VP8L/opaque-VP8 self-describe; avoids needless container overhead. |
| Dimension limits | Container ≤16384; VP8 lossy ≤16383 | 14-bit container field (`value+1`); lossy stricter, so `ToWebp` docs say 1..16383. |
| Demo decoding | Browser-native (`createImageBitmap`/`<canvas>`), incl. WebP previews | Keeps WASM payload decoder-free; ImgSmush only *encodes* WebP. |
| Demo lossy vs. quantized split | Lossy → `ToWebp` directly; PNG/lossless → `Quantize` then encode | Hides max-colors/dither for lossy; shows palette strip only for quantized formats. |
| Demo MIME/extension | `webp-lossless` and `webp-lossy` both → `image/webp` / `.webp` | Identical container; only the inner bitstream differs. |
